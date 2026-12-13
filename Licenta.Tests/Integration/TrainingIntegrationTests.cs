using System.Data;
using System.Security.Cryptography;
using Licenta.Core.Auth;
using Licenta.Core.Data;
using Licenta.Core.Dataset;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;

namespace Licenta.Tests.Integration;

/// <summary>
/// Migrations 005, 006 and 010 (docs/antrenare.md, "Baza de date"): training runs, the training
/// gate enforced by the database, the lease that allows one training per project at a time,
/// stored models, their versions, states and pruning, the threshold rule of a run and the
/// completion that may be sent again, through <see cref="ITrainingRepository"/> and directly as
/// the low-privilege login.
/// </summary>
[Collection(SqlServerTests.Name)]
public sealed class TrainingIntegrationTests(SharedDatabaseFixture fixture)
{
    private TrainingTestKit Kit { get; } = new(fixture.Database);

    private ITrainingRepository Repo => Kit.Repository;

    private IDatasetRepository Dataset => Kit.Dataset.Repository;

    private IEvaluationRepository Evaluations => Kit.Evaluation.Repository;

    /// <summary>The model versions of the seven runs of the pruning test, newest run first: v2 and v3 were removed.</summary>
    private static readonly int?[] PrunedRunVersions = [7, 6, 5, 4, null, null, 1];

    private static CancellationToken None => CancellationToken.None;

    // ----- Start: what is recorded -----

    [SqlFact]
    public async Task Start_records_a_running_run_with_the_counts_of_the_database()
    {
        var token = await Kit.Dataset.AdminTokenAsync();
        var project = await Kit.Evaluation.TrainableProjectAsync(token);
        var id = project.ProjectId;

        // Beyond the trainable dataset: two OK test images and a defect training image without a
        // mask. The client sends no count at all: what is stored can only be the database's.
        Assert.Equal(DatasetDbStatus.Done, (await Dataset.AddImageAsync(token, DatasetTestKit.NewImage(id, DatasetSplit.Test), None)).Status);
        Assert.Equal(DatasetDbStatus.Done, (await Dataset.AddImageAsync(token, DatasetTestKit.NewImage(id, DatasetSplit.Test), None)).Status);
        Assert.Equal(DatasetDbStatus.Done, (await Dataset.AddImageAsync(token, DatasetTestKit.NewImage(id) with { Label = ImageLabel.Defect }, None)).Status);
        var evaluationId = await Kit.EvaluateAsync(token, id, EvaluationDbVerdict.Green);

        var stamp = await Kit.StampAsync(token, id);
        var key = Guid.NewGuid();
        var lease = TrainingTestKit.NewLease();
        var started = await Repo.StartTrainingRunAsync(token, new NewTrainingRun(id, stamp, key, 1234, 15), lease, None);

        Assert.Equal(DatasetDbStatus.Done, started.Status);
        Assert.True(started.TrainingRunId > 0);
        Assert.Equal(EvaluationDbVerdict.Green, started.EvaluationVerdict);
        Assert.Equal(new TrainingSetCounts(10, 7, 3, 1), started.Counts);
        Assert.Empty(started.AbandonedModelKeys);

        var run = Assert.Single((await Repo.ListTrainingRunsAsync(token, id, None)).Runs);
        Assert.Equal(started.TrainingRunId, run.TrainingRunId);
        Assert.Equal(TrainingRunDbState.Running, run.State);
        Assert.Equal(SharedDatabaseFixture.AdminName, run.StartedBy);
        Assert.Equal(DateTimeKind.Utc, run.StartedAtUtc.Kind);
        Assert.InRange(run.StartedAtUtc, DateTime.UtcNow.AddMinutes(-5), DateTime.UtcNow.AddMinutes(1));
        Assert.Null(run.FinishedAtUtc);
        Assert.Equal((EvaluationDbVerdict.Green, 0, 1234, 15), (run.EvaluationVerdict, run.EvaluationWarningCount, run.Seed, run.MaxMissRatePermille));
        Assert.Equal(new TrainingSetCounts(10, 7, 3, 1), run.Counts);
        Assert.Null(run.DurationMs);
        Assert.Null(run.ErrorCode);
        Assert.Null(run.ModelId);
        Assert.Null(run.ModelVersion);
        Assert.True(run.IsLive);

        // The stored row: the stamp of the state, the evaluation that opened the gate, the key.
        var stored = await Kit.RunAsAdminAsync(started.TrainingRunId!.Value);
        Assert.Equal(stamp, (byte[])stored["DatasetStamp"]!);
        Assert.Equal(evaluationId, stored["EvaluationId"]);
        Assert.Equal(key, stored["ModelKey"]);

        // The lease: only the SHA-256 of the token is stored, and it starts at the start.
        Assert.Equal(SHA256.HashData(lease), (byte[])stored["LeaseHash"]!);
        Assert.Equal(stored["StartedAt"], stored["HeartbeatAt"]);
    }

    [SqlFact]
    public async Task Start_on_a_yellow_evaluation_records_its_warnings()
    {
        var token = await Kit.Dataset.AdminTokenAsync();
        var id = (await Kit.Evaluation.TrainableProjectAsync(token)).ProjectId;
        await Kit.EvaluateAsync(token, id, EvaluationDbVerdict.Yellow, warnings: 3);

        var started = await Kit.StartAsync(token, id);
        Assert.Equal(EvaluationDbVerdict.Yellow, started.EvaluationVerdict);
        Assert.Equal(TrainingTestKit.TrainableCounts, started.Counts);

        var run = Assert.Single((await Repo.ListTrainingRunsAsync(token, id, None)).Runs);
        Assert.Equal((EvaluationDbVerdict.Yellow, 3), (run.EvaluationVerdict, run.EvaluationWarningCount));
    }

    // ----- Start: the training gate -----

    [SqlFact]
    public async Task Start_without_any_evaluation_is_a_conflict_and_writes_nothing()
    {
        var token = await Kit.Dataset.AdminTokenAsync();
        var id = (await Kit.Evaluation.TrainableProjectAsync(token)).ProjectId;

        await Kit.AssertGateClosedAsync(token, id);
    }

    [SqlFact]
    public async Task Start_is_a_conflict_while_the_newest_evaluation_is_red()
    {
        var token = await Kit.Dataset.AdminTokenAsync();
        var id = (await Kit.Evaluation.TrainableProjectAsync(token)).ProjectId;

        await Kit.EvaluateAsync(token, id, EvaluationDbVerdict.Red);
        await Kit.AssertGateClosedAsync(token, id);

        // A green one after it opens the gate; a red one after that closes it again, although an
        // older green evaluation of the same state exists: only the newest one counts.
        await Kit.EvaluateAsync(token, id, EvaluationDbVerdict.Green);
        await Kit.StartAsync(token, id);
        // (The run started above is live: the closed gate is reported, 5, before the live run, 7.)
        await Kit.EvaluateAsync(token, id, EvaluationDbVerdict.Red);
        await Kit.AssertGateClosedAsync(token, id);
        await Kit.EvaluateAsync(token, id, EvaluationDbVerdict.Yellow);
        await Kit.SupersedeAsync(token, id);
    }

    [SqlFact]
    public async Task Start_is_a_conflict_after_any_change_that_makes_the_newest_evaluation_outdated()
    {
        var token = await Kit.Dataset.AdminTokenAsync();
        var project = await Kit.Evaluation.TrainableProjectAsync(token);
        var id = project.ProjectId;
        long added = 0;
        var second = 0;

        var changes = new (string Name, Func<Task> Change)[]
        {
            ("image imported", async () => added = (await Dataset.AddImageAsync(token, DatasetTestKit.NewImage(id), None)).ImageId!.Value),
            ("label changed", async () => Assert.Equal(DatasetDbStatus.Done, (await Dataset.SetImageLabelAsync(token, added, ImageLabel.Defect, None)).Status)),
            ("mask saved", async () => Assert.Equal(DatasetDbStatus.Done, (await Dataset.SaveAnnotationAsync(token, added, Guid.NewGuid(), RandomNumberGenerator.GetBytes(32), 20, None)).Status)),
            ("mask deleted", async () => Assert.Equal(DatasetDbStatus.Done, (await Dataset.DeleteAnnotationAsync(token, added, None)).Status)),
            ("threshold changed", async () => Assert.Equal(DatasetDbStatus.Done, await Evaluations.SetProjectThresholdsAsync(token, id, EvaluationTestKit.TrainableThresholds with { TargetAccuracyPermille = 995 }, None))),
            ("defect type added", async () => second = (await Dataset.AddDefectTypeAsync(token, id, "Dent", None)).DefectTypeId!.Value),
            ("defect type deactivated", async () => Assert.Equal(DatasetDbStatus.Done, await Dataset.UpdateDefectTypeAsync(token, second, "Dent", false, None))),
            ("image deleted", async () => Assert.Equal(DatasetDbStatus.Done, (await Dataset.DeleteImageAsync(token, added, None)).Status)),
        };

        foreach (var (name, change) in changes)
        {
            // The gate is open, then the change closes it, until the next evaluation.
            await Kit.EvaluateAsync(token, id, EvaluationDbVerdict.Green);
            var stamp = await Kit.StampAsync(token, id);
            await change();
            Assert.NotEqual(stamp, await Kit.StampAsync(token, id));

            var before = await Kit.SnapshotAsync();
            var refused = await Repo.StartTrainingRunAsync(token, TrainingTestKit.Run(id, stamp), TrainingTestKit.NewLease(), None);
            Assert.True(refused.Status == DatasetDbStatus.Conflict, $"{name}: {refused.Status} with the old stamp");

            // The current stamp is not enough either: the evaluation is outdated.
            refused = await Repo.StartTrainingRunAsync(token, TrainingTestKit.Run(id, await Kit.StampAsync(token, id)), TrainingTestKit.NewLease(), None);
            Assert.True(refused.Status == DatasetDbStatus.Conflict, $"{name}: {refused.Status} with the current stamp");
            Assert.Null(refused.TrainingRunId);
            Assert.Empty(refused.AbandonedModelKeys);
            Assert.Equal(before, await Kit.SnapshotAsync());
        }

        // A new evaluation of the final state opens it again.
        await Kit.EvaluateAsync(token, id, EvaluationDbVerdict.Green);
        await Kit.StartAsync(token, id);
    }

    [SqlFact]
    public async Task Start_with_a_stamp_other_than_the_current_one_is_a_conflict_even_with_an_open_gate()
    {
        var token = await Kit.Dataset.AdminTokenAsync();
        var id = (await Kit.OpenProjectAsync(token)).ProjectId;
        var other = (await Kit.OpenProjectAsync(token)).ProjectId;
        var stale = await Kit.StampAsync(token, id);

        // The dataset changes and is evaluated again: the gate is open, but not for the old stamp.
        Assert.Equal(DatasetDbStatus.Done, (await Dataset.AddImageAsync(token, DatasetTestKit.NewImage(id), None)).Status);
        await Kit.EvaluateAsync(token, id, EvaluationDbVerdict.Green);

        var before = await Kit.SnapshotAsync();
        foreach (var stamp in new[] { stale, await Kit.StampAsync(token, other), RandomNumberGenerator.GetBytes(32), new byte[32] })
        {
            Assert.Equal(DatasetDbStatus.Conflict, (await Repo.StartTrainingRunAsync(token, TrainingTestKit.Run(id, stamp), TrainingTestKit.NewLease(), None)).Status);
        }

        Assert.Equal(before, await Kit.SnapshotAsync());
        Assert.Equal(new TrainingSetCounts(11, 6, 1, 1), (await Kit.StartAsync(token, id)).Counts);
    }

    [SqlFact]
    public async Task Start_checks_in_the_order_of_the_contract()
    {
        var token = await Kit.Dataset.AdminTokenAsync();
        var id = (await Kit.OpenProjectAsync(token)).ProjectId;
        var stamp = await Kit.StampAsync(token, id);
        var invalid = TrainingTestKit.Run(id, stamp) with { Seed = -1 };

        // 4: a project that does not exist (2 first when the input is invalid too).
        Assert.Equal(DatasetDbStatus.NotFound, (await Repo.StartTrainingRunAsync(token, TrainingTestKit.Run(int.MaxValue, stamp), TrainingTestKit.NewLease(), None)).Status);
        Assert.Equal(DatasetDbStatus.InvalidInput, (await Repo.StartTrainingRunAsync(token, invalid with { ProjectId = int.MaxValue }, TrainingTestKit.NewLease(), None)).Status);

        // 6 before 5: archived, with an open gate and with a stale stamp alike.
        Assert.Equal(DatasetDbStatus.Done, await Dataset.SetProjectArchivedAsync(token, id, true, None));
        var before = await Kit.SnapshotAsync();
        Assert.Equal(DatasetDbStatus.Archived, (await Repo.StartTrainingRunAsync(token, TrainingTestKit.Run(id, stamp), TrainingTestKit.NewLease(), None)).Status);
        Assert.Equal(DatasetDbStatus.Archived, (await Repo.StartTrainingRunAsync(token, TrainingTestKit.Run(id, RandomNumberGenerator.GetBytes(32)), TrainingTestKit.NewLease(), None)).Status);
        Assert.Equal(DatasetDbStatus.InvalidInput, (await Repo.StartTrainingRunAsync(token, invalid, TrainingTestKit.NewLease(), None)).Status);
        Assert.Equal(before, await Kit.SnapshotAsync());

        // Unarchived, it starts.
        Assert.Equal(DatasetDbStatus.Done, await Dataset.SetProjectArchivedAsync(token, id, false, None));
        Assert.Equal(DatasetDbStatus.Done, (await Repo.StartTrainingRunAsync(token, TrainingTestKit.Run(id, stamp), TrainingTestKit.NewLease(), None)).Status);

        // 7 comes last. With that run live: invalid input is still 2, a key already used 2, a
        // stamp that is not the current one 5, and only a start that would otherwise succeed is 7.
        before = await Kit.SnapshotAsync();
        var usedKey = (Guid)(await Kit.RunAsAdminAsync((await Repo.ListTrainingRunsAsync(token, id, None)).Runs[0].TrainingRunId))["ModelKey"]!;
        Assert.Equal(DatasetDbStatus.InUse, (await Repo.StartTrainingRunAsync(token, TrainingTestKit.Run(id, stamp), TrainingTestKit.NewLease(), None)).Status);
        Assert.Equal(DatasetDbStatus.InvalidInput, (await Repo.StartTrainingRunAsync(token, invalid, TrainingTestKit.NewLease(), None)).Status);
        Assert.Equal(DatasetDbStatus.InvalidInput, (await Repo.StartTrainingRunAsync(token, TrainingTestKit.Run(id, stamp, usedKey), TrainingTestKit.NewLease(), None)).Status);
        Assert.Equal(DatasetDbStatus.Conflict, (await Repo.StartTrainingRunAsync(token, TrainingTestKit.Run(id, RandomNumberGenerator.GetBytes(32)), TrainingTestKit.NewLease(), None)).Status);
        Assert.Equal(before, await Kit.SnapshotAsync());

        // 6 before 7 as well: archived with a live run.
        Assert.Equal(DatasetDbStatus.Done, await Dataset.SetProjectArchivedAsync(token, id, true, None));
        Assert.Equal(DatasetDbStatus.Archived, (await Repo.StartTrainingRunAsync(token, TrainingTestKit.Run(id, stamp), TrainingTestKit.NewLease(), None)).Status);
    }

    [SqlFact]
    public async Task Start_refuses_invalid_input_and_reused_keys()
    {
        var token = await Kit.Dataset.AdminTokenAsync();
        var id = (await Kit.OpenProjectAsync(token)).ProjectId;
        var other = (await Kit.OpenProjectAsync(token)).ProjectId;
        var stamp = await Kit.StampAsync(token, id);

        // A key already used: by an abandoned run, by a run that produced a model, in another project.
        var running = await Kit.StartAsync(token, other);
        var usedByRunning = (await Kit.RunAsAdminAsync(running.TrainingRunId!.Value))["ModelKey"] as Guid?;
        await Kit.AgeRunningLeaseAsync(other);
        var (trained, _) = await Kit.TrainAsync(token, other);
        Assert.Equal("abandoned", await Kit.RunStateAsync(running.TrainingRunId!.Value));
        var usedByModel = (await Kit.RunAsAdminAsync(trained.TrainingRunId!.Value))["ModelKey"] as Guid?;

        var good = TrainingTestKit.Run(id, stamp);
        var cases = new (string Label, NewTrainingRun Run)[]
        {
            ("zero key", good with { ModelKey = Guid.Empty }),
            ("key of an abandoned run", good with { ModelKey = usedByRunning!.Value }),
            ("key of a model", good with { ModelKey = usedByModel!.Value }),
            ("negative seed", good with { Seed = -1 }),
            ("minimum seed", good with { Seed = int.MinValue }),
            ("negative miss rate", good with { MaxMissRatePermille = -1 }),
            ("miss rate 201", good with { MaxMissRatePermille = 201 }),
            ("miss rate beyond smallint", good with { MaxMissRatePermille = 70_000 }),
            ("miss rate below smallint", good with { MaxMissRatePermille = -70_000 }),
        };

        var before = await Kit.SnapshotAsync();
        var failures = new List<string>();
        foreach (var c in cases)
        {
            var result = await Repo.StartTrainingRunAsync(token, c.Run, TrainingTestKit.NewLease(), None);
            if (result != new StartTrainingRecord(DatasetDbStatus.InvalidInput, null, null, null, result.AbandonedModelKeys) || result.AbandonedModelKeys.Count != 0)
            {
                failures.Add($"{c.Label}: {result.Status}");
            }
        }

        var nulls = new[]
        {
            new StartArgs(token, null, stamp),
            new StartArgs(token, id, null),
            new StartArgs(token, id, stamp) with { ModelKey = null },
            new StartArgs(token, id, stamp) with { Seed = null },
            new StartArgs(token, id, stamp) with { LeaseToken = null },
        };
        for (var i = 0; i < nulls.Length; i++)
        {
            var status = await Kit.Dataset.StatusAsync("app.usp_TrainingRuns_Start", nulls[i].ToParameters());
            if (status != 2)
            {
                failures.Add($"null case {i}: {status}");
            }
        }

        Assert.True(failures.Count == 0, string.Join("\n", failures));
        Assert.Equal(before, await Kit.SnapshotAsync());

        // A lease token that is missing or not 32 bytes never reaches the database.
        await Assert.ThrowsAsync<ArgumentNullException>(() => Repo.StartTrainingRunAsync(token, good, null!, None));
        await Assert.ThrowsAsync<ArgumentException>(() => Repo.StartTrainingRunAsync(token, good, new byte[31], None));
        await Assert.ThrowsAsync<ArgumentException>(() => Repo.StartTrainingRunAsync(token, good, new byte[33], None));
        Assert.Equal(before, await Kit.SnapshotAsync());

        // The limits are accepted (each start after the first, over the run before it once its
        // lease is stale), and so is no miss rate at all: the automatic rule (migration 010).
        foreach (var run in new[]
        {
            good with { Seed = 0, MaxMissRatePermille = 0 },
            good with { Seed = int.MaxValue, MaxMissRatePermille = 200 },
            good with { Seed = 7, MaxMissRatePermille = null },
        })
        {
            await Kit.AgeRunningLeaseAsync(id);
            var started = await Repo.StartTrainingRunAsync(token, run with { ModelKey = Guid.NewGuid() }, TrainingTestKit.NewLease(), None);
            Assert.Equal(DatasetDbStatus.Done, started.Status);
        }

        var runs = (await Repo.ListTrainingRunsAsync(token, id, None)).Runs;
        Assert.Equal(new (int, int?)[] { (7, null), (int.MaxValue, 200), (0, 0) }, runs.Select(r => (r.Seed, r.MaxMissRatePermille)));
    }

    // ----- The automatic threshold rule: no miss rate (migration 010) -----

    [SqlFact]
    public async Task A_run_without_a_miss_rate_is_stored_listed_and_completed_like_any_other()
    {
        var token = await Kit.Dataset.AdminTokenAsync();
        var id = (await Kit.OpenProjectAsync(token)).ProjectId;
        var stamp = await Kit.StampAsync(token, id);

        // Directly, as any client of the application login could call it: NULL is a value here.
        var sets = await fixture.Database.CallAsAppAllAsync("app.usp_TrainingRuns_Start", (new StartArgs(token, id, stamp) with { Seed = 9, MaxMissRatePermille = null }).ToParameters());
        Assert.Equal((byte)0, sets[0][0]["Status"]);
        var runId = (long)sets[0][0]["TrainingRunId"]!;

        // Stored as NULL, not as some number that stands for it.
        var stored = await Kit.RunAsAdminAsync(runId);
        Assert.Null(stored["MaxMissRatePermille"]);
        Assert.Equal(9, stored["Seed"]);

        var listed = Assert.Single((await Repo.ListTrainingRunsAsync(token, id, None)).Runs);
        Assert.Equal((runId, TrainingRunDbState.Running, 9, (int?)null), (listed.TrainingRunId, listed.State, listed.Seed, listed.MaxMissRatePermille));

        // The raw list too: the column is there, and NULL.
        var raw = await fixture.Database.CallAsAppAllAsync("app.usp_TrainingRuns_List", DatasetTestKit.Token(token), DatasetTestKit.Int("@ProjectId", id));
        var row = Assert.Single(raw[1]);
        Assert.True(row.ContainsKey("MaxMissRatePermille"));
        Assert.Null(row["MaxMissRatePermille"]);

        var completed = await Repo.CompleteTrainingRunAsync(token, TrainingTestKit.Completed(runId, TrainingTestKit.TrainableCounts), None);
        Assert.Equal((DatasetDbStatus.Done, 1, ModelDbState.Champion), (completed.Status, completed.Version, completed.State));
        listed = Assert.Single((await Repo.ListTrainingRunsAsync(token, id, None)).Runs);
        Assert.Equal((TrainingRunDbState.Succeeded, (int?)null, completed.ModelId), (listed.State, listed.MaxMissRatePermille, listed.ModelId));

        // A run with a rate next to it: each keeps its own.
        var limited = await Kit.StartAsync(token, id);
        Assert.Equal(
            new (long, int?)[] { (limited.TrainingRunId!.Value, 20), (runId, null) },
            (await Repo.ListTrainingRunsAsync(token, id, None)).Runs.Select(r => (r.TrainingRunId, r.MaxMissRatePermille)));

        // The table still refuses a rate outside the range, from any writer.
        foreach (var rate in new[] { -1, 201 })
        {
            var ex = await Assert.ThrowsAsync<SqlException>(() => Kit.Dataset.ExecuteAsAdminAsync(
                "UPDATE dbo.TrainingRuns SET MaxMissRatePermille = @Rate WHERE TrainingRunId = @Id;",
                DatasetTestKit.Int("@Rate", rate),
                DatasetTestKit.BigInt("@Id", runId)));
            Assert.Contains("CK_TrainingRuns_MaxMissRatePermille", ex.Message, StringComparison.Ordinal);
        }
    }

    // ----- The lease: one training per project at a time (migration 006) -----

    [SqlFact]
    public async Task A_second_start_while_the_first_run_is_live_is_refused_and_writes_nothing()
    {
        var token = await Kit.Dataset.AdminTokenAsync();
        var id = (await Kit.OpenProjectAsync(token)).ProjectId;
        var stamp = await Kit.StampAsync(token, id);

        var first = await Repo.StartTrainingRunAsync(token, TrainingTestKit.Run(id, stamp), TrainingTestKit.NewLease(), None);
        Assert.Equal(DatasetDbStatus.Done, first.Status);
        Assert.Empty(first.AbandonedModelKeys);
        var firstId = first.TrainingRunId!.Value;

        // The same session and another Admin session are refused alike: no new row, no key.
        var before = await Kit.SnapshotAsync();
        var refused = await Repo.StartTrainingRunAsync(token, TrainingTestKit.Run(id, stamp), TrainingTestKit.NewLease(), None);
        Assert.Equal(new StartTrainingRecord(DatasetDbStatus.InUse, null, null, null, refused.AbandonedModelKeys), refused);
        Assert.Empty(refused.AbandonedModelKeys);
        var otherSession = await Kit.Dataset.AdminTokenAsync();
        Assert.Equal(DatasetDbStatus.InUse, (await Repo.StartTrainingRunAsync(otherSession, TrainingTestKit.Run(id, stamp), TrainingTestKit.NewLease(), None)).Status);

        // The direct call: one result set, the status row with NULLs, no list of keys.
        var sets = await fixture.Database.CallAsAppAllAsync("app.usp_TrainingRuns_Start", new StartArgs(token, id, stamp).ToParameters());
        var row = Assert.Single(Assert.Single(sets));
        Assert.Equal((byte)7, row["Status"]);
        Assert.Equal(7, row.Count);
        Assert.All(row.Where(c => c.Key != "Status"), c => Assert.Null(c.Value));
        Assert.Equal(before, await Kit.SnapshotAsync());

        // Another project is not in use because this one is.
        var other = (await Kit.OpenProjectAsync(token)).ProjectId;
        await Kit.StartAsync(token, other);

        // The first run is untouched: still running, alone, live, and it can still be completed.
        var run = Assert.Single((await Repo.ListTrainingRunsAsync(token, id, None)).Runs);
        Assert.Equal((firstId, TrainingRunDbState.Running, true), (run.TrainingRunId, run.State, run.IsLive));
        Assert.Equal(DatasetDbStatus.Done, (await Repo.CompleteTrainingRunAsync(token, TrainingTestKit.Completed(firstId, first.Counts!), None)).Status);

        // Closed, it no longer stands in the way, and a start after it abandons nothing.
        Assert.Empty((await Kit.StartAsync(token, id)).AbandonedModelKeys);
    }

    [SqlFact]
    public async Task A_start_over_a_stale_lease_abandons_the_run_which_can_then_neither_heartbeat_finish_nor_complete()
    {
        var token = await Kit.Dataset.AdminTokenAsync();
        var id = (await Kit.OpenProjectAsync(token)).ProjectId;
        var stamp = await Kit.StampAsync(token, id);

        var firstKey = Guid.NewGuid();
        var firstLease = TrainingTestKit.NewLease();
        var first = await Repo.StartTrainingRunAsync(token, TrainingTestKit.Run(id, stamp, firstKey), firstLease, None);
        Assert.Equal(DatasetDbStatus.Done, first.Status);
        var firstId = first.TrainingRunId!.Value;

        // Its application stops renewing the lease: the run is still recorded as running, but it is not live.
        Assert.Equal(DatasetDbStatus.InUse, (await Repo.StartTrainingRunAsync(token, TrainingTestKit.Run(id, stamp), TrainingTestKit.NewLease(), None)).Status);
        await Kit.AgeLeaseAsync(firstId);
        var stale = Assert.Single((await Repo.ListTrainingRunsAsync(token, id, None)).Runs);
        Assert.Equal((TrainingRunDbState.Running, false), (stale.State, stale.IsLive));

        // The start goes through, closes it as abandoned and returns its key.
        var secondLease = TrainingTestKit.NewLease();
        var second = await Repo.StartTrainingRunAsync(token, TrainingTestKit.Run(id, stamp), secondLease, None);
        Assert.Equal(DatasetDbStatus.Done, second.Status);
        Assert.Equal([firstKey], second.AbandonedModelKeys);

        var runs = (await Repo.ListTrainingRunsAsync(token, id, None)).Runs;
        Assert.Equal([second.TrainingRunId!.Value, firstId], runs.Select(r => r.TrainingRunId));
        Assert.Equal([TrainingRunDbState.Running, TrainingRunDbState.Abandoned], runs.Select(r => r.State));
        Assert.Equal([true, false], runs.Select(r => r.IsLive));
        Assert.NotNull(runs[1].FinishedAtUtc);
        Assert.Null(runs[1].DurationMs);

        // The abandoned run cannot renew its lease, be finished or be completed, and nothing is
        // written by trying.
        var before = await Kit.SnapshotAsync();
        Assert.Equal(DatasetDbStatus.Conflict, await Repo.HeartbeatTrainingRunAsync(firstId, firstLease, None));
        Assert.Equal(DatasetDbStatus.Conflict, await Repo.FinishTrainingRunAsync(token, firstId, TrainingRunDbState.Failed, "out_of_memory", 10, None));
        Assert.Equal(DatasetDbStatus.Conflict, await Repo.FinishTrainingRunAsync(token, firstId, TrainingRunDbState.Cancelled, null, 10, None));
        Assert.Equal(new CompleteTrainingRecord(DatasetDbStatus.Conflict, null, null, null, []), await Repo.CompleteTrainingRunAsync(token, TrainingTestKit.Completed(firstId, first.Counts!), None));
        Assert.Equal(before, await Kit.SnapshotAsync());

        // The running one can do all of it; a start after that abandons nothing.
        Assert.Equal(DatasetDbStatus.Done, await Repo.HeartbeatTrainingRunAsync(second.TrainingRunId!.Value, secondLease, None));
        Assert.Equal(DatasetDbStatus.Done, await Repo.FinishTrainingRunAsync(token, second.TrainingRunId!.Value, TrainingRunDbState.Cancelled, null, 500, None));
        Assert.Empty((await Kit.StartAsync(token, id)).AbandonedModelKeys);

        // A start abandons the stale run of its own project only. Another project's run, stale
        // as well, stays running, and can still be completed: closing a run needs a session,
        // not a fresh lease.
        var other = (await Kit.OpenProjectAsync(token)).ProjectId;
        var otherRun = await Kit.StartAsync(token, other);
        await Kit.AgeRunningLeaseAsync(other);
        Assert.Single((await Kit.SupersedeAsync(token, id)).AbandonedModelKeys);
        var otherListed = Assert.Single((await Repo.ListTrainingRunsAsync(token, other, None)).Runs);
        Assert.Equal((TrainingRunDbState.Running, false), (otherListed.State, otherListed.IsLive));
        Assert.Equal(DatasetDbStatus.Done, (await Repo.CompleteTrainingRunAsync(token, TrainingTestKit.Completed(otherRun.TrainingRunId!.Value, otherRun.Counts!), None)).Status);
    }

    [SqlFact]
    public async Task A_heartbeat_makes_an_aged_run_live_again_and_the_lease_time_is_one_minute()
    {
        var token = await Kit.Dataset.AdminTokenAsync();
        var id = (await Kit.OpenProjectAsync(token)).ProjectId;
        var stamp = await Kit.StampAsync(token, id);
        var lease = TrainingTestKit.NewLease();
        var runId = (await Kit.StartAsync(token, id, lease)).TrainingRunId!.Value;

        async Task<bool> IsLiveAsync() => Assert.Single((await Repo.ListTrainingRunsAsync(token, id, None)).Runs, r => r.TrainingRunId == runId).IsLive;
        async Task<DatasetDbStatus> StartStatusAsync() => (await Repo.StartTrainingRunAsync(token, TrainingTestKit.Run(id, stamp), TrainingTestKit.NewLease(), None)).Status;

        // 45 seconds without a renewal: still live. 75 seconds: stale. (The lease time is 60.)
        await Kit.AgeLeaseAsync(runId, 45);
        Assert.True(await IsLiveAsync());
        Assert.Equal(DatasetDbStatus.InUse, await StartStatusAsync());
        await Kit.AgeLeaseAsync(runId, 75);
        Assert.False(await IsLiveAsync());

        // One renewal: live again, and a start is refused again. Only HeartbeatAt changed.
        var aged = await Kit.RunAsAdminAsync(runId);
        Assert.Equal(DatasetDbStatus.Done, await Repo.HeartbeatTrainingRunAsync(runId, lease, None));
        var renewed = await Kit.RunAsAdminAsync(runId);
        Assert.True((DateTime)renewed["HeartbeatAt"]! > ((DateTime)aged["HeartbeatAt"]!).AddSeconds(60));
        Assert.Equal(
            aged.Where(c => c.Key != "HeartbeatAt").Select(c => (c.Key, Text(c.Value))),
            renewed.Where(c => c.Key != "HeartbeatAt").Select(c => (c.Key, Text(c.Value))));
        Assert.True(await IsLiveAsync());
        var before = await Kit.SnapshotAsync();
        Assert.Equal(DatasetDbStatus.InUse, await StartStatusAsync());
        Assert.Equal(before, await Kit.SnapshotAsync());

        // Without renewals it goes stale again; then the start goes through and the old lease is over.
        await Kit.AgeLeaseAsync(runId);
        Assert.Equal(DatasetDbStatus.Done, await StartStatusAsync());
        Assert.Equal("abandoned", await Kit.RunStateAsync(runId));
        Assert.Equal(DatasetDbStatus.Conflict, await Repo.HeartbeatTrainingRunAsync(runId, lease, None));

        // The start uses the same limit as the list: 75 seconds without a renewal, and the run is
        // abandoned (45 seconds, above: refused).
        var edge = (await Kit.OpenProjectAsync(token)).ProjectId;
        var edgeStamp = await Kit.StampAsync(token, edge);
        var edgeRun = (await Kit.StartAsync(token, edge)).TrainingRunId!.Value;
        await Kit.AgeLeaseAsync(edgeRun, 75);
        var overEdge = await Repo.StartTrainingRunAsync(token, TrainingTestKit.Run(edge, edgeStamp), TrainingTestKit.NewLease(), None);
        Assert.Equal(DatasetDbStatus.Done, overEdge.Status);
        Assert.Single(overEdge.AbandonedModelKeys);
        Assert.Equal("abandoned", await Kit.RunStateAsync(edgeRun));

        static string? Text(object? value) => value is byte[] bytes ? Convert.ToHexString(bytes) : value?.ToString();
    }

    [SqlFact]
    public async Task Heartbeat_renews_only_a_running_run_and_only_with_its_own_lease_token()
    {
        var token = await Kit.Dataset.AdminTokenAsync();
        var id = (await Kit.OpenProjectAsync(token)).ProjectId;
        var other = (await Kit.OpenProjectAsync(token)).ProjectId;
        var lease = TrainingTestKit.NewLease();
        var otherLease = TrainingTestKit.NewLease();
        var runId = (await Kit.StartAsync(token, id, lease)).TrainingRunId!.Value;
        var otherRunId = (await Kit.StartAsync(token, other, otherLease)).TrainingRunId!.Value;

        // Half a minute old, so that a renewal that should not have happened would be seen.
        await Kit.AgeLeaseAsync(runId, 30);
        await Kit.AgeLeaseAsync(otherRunId, 30);

        var wrong = new (string Label, long RunId, byte[] Lease)[]
        {
            ("a random token", runId, TrainingTestKit.NewLease()),
            ("the token of another run", runId, otherLease),
            ("this token for another run", otherRunId, lease),
            ("the stored hash instead of the token", runId, SHA256.HashData(lease)),
            ("the session token", runId, token),
            ("an all-zero token", runId, new byte[32]),
            ("the token with one bit changed", runId, [(byte)(lease[0] ^ 1), .. lease[1..]]),
            ("an unknown run", long.MaxValue, lease),
            ("run zero", 0, lease),
            ("a negative run", -1, lease),
        };

        var before = await Kit.SnapshotAsync();
        var failures = new List<string>();
        foreach (var (label, wrongRunId, wrongLease) in wrong)
        {
            var status = await Repo.HeartbeatTrainingRunAsync(wrongRunId, wrongLease, None);
            if (status != DatasetDbStatus.Conflict)
            {
                failures.Add($"{label}: {status}");
            }
        }

        // NULLs: only from a direct call.
        foreach (var (label, parameters) in new[]
        {
            ("null run", TrainingTestKit.HeartbeatArgs(null, lease)),
            ("null token", TrainingTestKit.HeartbeatArgs(runId, null)),
            ("both null", TrainingTestKit.HeartbeatArgs(null, null)),
        })
        {
            var status = await Kit.Dataset.StatusAsync(TrainingTestKit.Heartbeat, parameters);
            if (status != 2)
            {
                failures.Add($"{label}: {status}");
            }
        }

        Assert.True(failures.Count == 0, string.Join("\n", failures));

        // Nothing was written: the snapshot includes HeartbeatAt of every run.
        Assert.Equal(before, await Kit.SnapshotAsync());

        // A token that is missing or not 32 bytes never reaches the database.
        await Assert.ThrowsAsync<ArgumentNullException>(() => Repo.HeartbeatTrainingRunAsync(runId, null!, None));
        await Assert.ThrowsAsync<ArgumentException>(() => Repo.HeartbeatTrainingRunAsync(runId, lease[..31], None));
        await Assert.ThrowsAsync<ArgumentException>(() => Repo.HeartbeatTrainingRunAsync(runId, [.. lease, 0], None));

        // The right pair renews, that run only. The direct call answers with one Status row.
        var otherBeat = await Kit.HeartbeatAtAsync(otherRunId);
        var beat = await Kit.HeartbeatAtAsync(runId);
        Assert.Equal(DatasetDbStatus.Done, await Repo.HeartbeatTrainingRunAsync(runId, lease, None));
        Assert.True(await Kit.HeartbeatAtAsync(runId) > beat!.Value.AddSeconds(20));
        Assert.Equal(otherBeat, await Kit.HeartbeatAtAsync(otherRunId));
        var sets = await fixture.Database.CallAsAppAllAsync(TrainingTestKit.Heartbeat, TrainingTestKit.HeartbeatArgs(runId, lease));
        var row = Assert.Single(Assert.Single(sets));
        Assert.Equal(new KeyValuePair<string, object?>("Status", (byte)0), Assert.Single(row));

        // A closed run is refused, however it was closed: failed, cancelled, completed, abandoned.
        Assert.Equal(DatasetDbStatus.Done, await Repo.FinishTrainingRunAsync(token, runId, TrainingRunDbState.Failed, "out_of_memory", 10, None));
        var cancelledLease = TrainingTestKit.NewLease();
        var cancelled = (await Kit.StartAsync(token, id, cancelledLease)).TrainingRunId!.Value;
        Assert.Equal(DatasetDbStatus.Done, await Repo.FinishTrainingRunAsync(token, cancelled, TrainingRunDbState.Cancelled, null, 10, None));
        var completedLease = TrainingTestKit.NewLease();
        var completed = await Kit.StartAsync(token, id, completedLease);
        Assert.Equal(DatasetDbStatus.Done, (await Repo.CompleteTrainingRunAsync(token, TrainingTestKit.Completed(completed.TrainingRunId!.Value, completed.Counts!), None)).Status);
        await Kit.SupersedeAsync(token, other);

        before = await Kit.SnapshotAsync();
        var closed = new (string Label, long RunId, byte[] Lease)[]
        {
            ("failed", runId, lease),
            ("cancelled", cancelled, cancelledLease),
            ("completed", completed.TrainingRunId!.Value, completedLease),
            ("abandoned", otherRunId, otherLease),
        };
        foreach (var (label, closedRunId, closedLease) in closed)
        {
            var status = await Repo.HeartbeatTrainingRunAsync(closedRunId, closedLease, None);
            Assert.True(status == DatasetDbStatus.Conflict, $"{label}: {status}");
        }

        Assert.Equal(before, await Kit.SnapshotAsync());
    }

    [SqlFact]
    public async Task Heartbeat_needs_no_session_and_outlives_the_session_that_started_the_run()
    {
        var token = await Kit.Dataset.AdminTokenAsync();
        var id = (await Kit.OpenProjectAsync(token)).ProjectId;
        var stamp = await Kit.StampAsync(token, id);
        var lease = TrainingTestKit.NewLease();
        var started = await Kit.StartAsync(token, id, lease);
        var runId = started.TrainingRunId!.Value;

        // The session the run was started in ends.
        await fixture.Database.CallAsAppAsync("app.usp_Auth_Logout", DatasetTestKit.Token(token));
        Assert.Equal(DatasetDbStatus.Unauthorized, (await Repo.ListTrainingRunsAsync(token, id, None)).Status);

        // The lease is renewed all the same: the call carries no session at all.
        await Kit.AgeLeaseAsync(runId, 30);
        var beat = await Kit.HeartbeatAtAsync(runId);
        Assert.Equal(DatasetDbStatus.Done, await Repo.HeartbeatTrainingRunAsync(runId, lease, None));
        Assert.True(await Kit.HeartbeatAtAsync(runId) > beat!.Value.AddSeconds(20));

        // And it keeps the project for its run: another session cannot start over it.
        var newSession = await Kit.Dataset.AdminTokenAsync();
        Assert.Equal(DatasetDbStatus.InUse, (await Repo.StartTrainingRunAsync(newSession, TrainingTestKit.Run(id, stamp), TrainingTestKit.NewLease(), None)).Status);

        // Closing the run does need a session: the ended one is refused, a new one completes it.
        Assert.Equal(DatasetDbStatus.Unauthorized, await Repo.FinishTrainingRunAsync(token, runId, TrainingRunDbState.Cancelled, null, 1, None));
        Assert.Equal(DatasetDbStatus.Unauthorized, (await Repo.CompleteTrainingRunAsync(token, TrainingTestKit.Completed(runId, started.Counts!), None)).Status);
        Assert.Equal(DatasetDbStatus.Done, (await Repo.CompleteTrainingRunAsync(newSession, TrainingTestKit.Completed(runId, started.Counts!), None)).Status);
    }

    [SqlFact]
    public async Task Run_list_says_which_run_is_live()
    {
        var token = await Kit.Dataset.AdminTokenAsync();
        var id = (await Kit.OpenProjectAsync(token)).ProjectId;
        var lease = TrainingTestKit.NewLease();
        var runId = (await Kit.StartAsync(token, id, lease)).TrainingRunId!.Value;

        async Task<(TrainingRunDbState State, bool IsLive)[]> ListedAsync() =>
            (await Repo.ListTrainingRunsAsync(token, id, None)).Runs.Select(r => (r.State, r.IsLive)).ToArray();

        // Just started: live. Lease not renewed for five minutes: running, not live. Renewed: live.
        Assert.Equal([(TrainingRunDbState.Running, true)], await ListedAsync());
        await Kit.AgeLeaseAsync(runId);
        Assert.Equal([(TrainingRunDbState.Running, false)], await ListedAsync());
        Assert.Equal(DatasetDbStatus.Done, await Repo.HeartbeatTrainingRunAsync(runId, lease, None));
        Assert.Equal([(TrainingRunDbState.Running, true)], await ListedAsync());

        // A run recorded before leases existed (no lease at all): running, not live, not renewable.
        await Kit.Dataset.ExecuteAsAdminAsync("UPDATE dbo.TrainingRuns SET LeaseHash = NULL, HeartbeatAt = NULL WHERE TrainingRunId = @Id;", DatasetTestKit.BigInt("@Id", runId));
        Assert.Equal([(TrainingRunDbState.Running, false)], await ListedAsync());
        Assert.Equal(DatasetDbStatus.Conflict, await Repo.HeartbeatTrainingRunAsync(runId, lease, None));

        // A closed run is never live, although its lease was renewed a moment ago.
        var second = await Kit.StartAsync(token, id);
        Assert.Equal([(TrainingRunDbState.Running, true), (TrainingRunDbState.Abandoned, false)], await ListedAsync());
        Assert.Equal(DatasetDbStatus.Done, (await Repo.CompleteTrainingRunAsync(token, TrainingTestKit.Completed(second.TrainingRunId!.Value, second.Counts!), None)).Status);
        var third = (await Kit.StartAsync(token, id)).TrainingRunId!.Value;
        Assert.Equal(DatasetDbStatus.Done, await Repo.FinishTrainingRunAsync(token, third, TrainingRunDbState.Failed, "out_of_memory", 1, None));
        Assert.Equal(
            [(TrainingRunDbState.Failed, false), (TrainingRunDbState.Succeeded, false), (TrainingRunDbState.Abandoned, false)],
            await ListedAsync());
        Assert.Equal(2, await Kit.ScalarAsAdminAsync<int>(
            "SELECT COUNT(*) FROM dbo.TrainingRuns WHERE ProjectId = @ProjectId AND State <> 'running' AND HeartbeatAt > DATEADD(second, -60, SYSUTCDATETIME());",
            DatasetTestKit.Int("@ProjectId", id)));
    }

    // ----- Finish -----

    [SqlFact]
    public async Task Finish_closes_a_running_run_as_failed_or_cancelled_once()
    {
        var token = await Kit.Dataset.AdminTokenAsync();
        var id = (await Kit.OpenProjectAsync(token)).ProjectId;

        var failed = (await Kit.StartAsync(token, id)).TrainingRunId!.Value;
        var code = new string('z', 39) + "9";
        Assert.Equal(DatasetDbStatus.Done, await Repo.FinishTrainingRunAsync(token, failed, TrainingRunDbState.Failed, code, 4321, None));
        var run = Assert.Single((await Repo.ListTrainingRunsAsync(token, id, None)).Runs);
        Assert.Equal((TrainingRunDbState.Failed, code, 4321), (run.State, run.ErrorCode, run.DurationMs));
        Assert.NotNull(run.FinishedAtUtc);
        Assert.Equal(DateTimeKind.Utc, run.FinishedAtUtc!.Value.Kind);

        // A second finish, of either kind, and a completion are conflicts.
        var before = await Kit.SnapshotAsync();
        Assert.Equal(DatasetDbStatus.Conflict, await Repo.FinishTrainingRunAsync(token, failed, TrainingRunDbState.Failed, "again", 1, None));
        Assert.Equal(DatasetDbStatus.Conflict, await Repo.FinishTrainingRunAsync(token, failed, TrainingRunDbState.Cancelled, null, 1, None));
        Assert.Equal(DatasetDbStatus.Conflict, (await Repo.CompleteTrainingRunAsync(token, TrainingTestKit.Completed(failed, TrainingTestKit.TrainableCounts), None)).Status);
        Assert.Equal(before, await Kit.SnapshotAsync());

        var cancelled = (await Kit.StartAsync(token, id)).TrainingRunId!.Value;
        Assert.Equal(DatasetDbStatus.Done, await Repo.FinishTrainingRunAsync(token, cancelled, TrainingRunDbState.Cancelled, null, 0, None));
        run = (await Repo.ListTrainingRunsAsync(token, id, None)).Runs[0];
        Assert.Equal((cancelled, TrainingRunDbState.Cancelled, (string?)null, (int?)0), (run.TrainingRunId, run.State, run.ErrorCode, run.DurationMs));

        // A completed run cannot be finished.
        var (completed, _) = await Kit.TrainAsync(token, id);
        Assert.Equal(DatasetDbStatus.Conflict, await Repo.FinishTrainingRunAsync(token, completed.TrainingRunId!.Value, TrainingRunDbState.Failed, "late", 1, None));

        // Unknown runs.
        Assert.Equal(DatasetDbStatus.NotFound, await Repo.FinishTrainingRunAsync(token, long.MaxValue, TrainingRunDbState.Failed, "x", 1, None));
        Assert.Equal(DatasetDbStatus.NotFound, await Repo.FinishTrainingRunAsync(token, 0, TrainingRunDbState.Cancelled, null, 1, None));
    }

    [SqlFact]
    public async Task Finish_refuses_invalid_input_and_an_archived_project()
    {
        var token = await Kit.Dataset.AdminTokenAsync();
        var id = (await Kit.OpenProjectAsync(token)).ProjectId;
        var runId = (await Kit.StartAsync(token, id)).TrainingRunId!.Value;

        var cases = new (string Label, TrainingRunDbState State, string? Code, int Duration)[]
        {
            ("running", TrainingRunDbState.Running, null, 1),
            ("succeeded", TrainingRunDbState.Succeeded, null, 1),
            ("abandoned", TrainingRunDbState.Abandoned, null, 1),
            ("failed without a code", TrainingRunDbState.Failed, null, 1),
            ("failed with an empty code", TrainingRunDbState.Failed, "", 1),
            ("upper-case code", TrainingRunDbState.Failed, "Out_of_memory", 1),
            ("code with a space", TrainingRunDbState.Failed, "out of_memory", 1),
            ("code with a trailing space", TrainingRunDbState.Failed, "oom ", 1),
            ("code with a hyphen", TrainingRunDbState.Failed, "out-of-memory", 1),
            ("code with a dot", TrainingRunDbState.Failed, "oom.1", 1),
            ("non-ASCII code", TrainingRunDbState.Failed, "eroare_ă", 1),
            ("41-character code", TrainingRunDbState.Failed, new string('a', 41), 1),
            ("much too long code", TrainingRunDbState.Failed, new string('a', 500), 1),
            ("cancelled with a code", TrainingRunDbState.Cancelled, "user", 1),
            ("negative duration", TrainingRunDbState.Failed, "oom", -1),
        };

        var before = await Kit.SnapshotAsync();
        var failures = new List<string>();
        foreach (var c in cases)
        {
            var status = await Repo.FinishTrainingRunAsync(token, runId, c.State, c.Code, c.Duration, None);
            if (status != DatasetDbStatus.InvalidInput)
            {
                failures.Add($"{c.Label}: {status}");
            }
        }

        // State text and NULLs: only from a direct call.
        foreach (var state in new[] { "Failed", "FAILED", "failed ", " failed", "cancelled\0", "canceled", "", "fail" })
        {
            var status = await Kit.Dataset.StatusAsync("app.usp_TrainingRuns_Finish", FinishArgs(token, runId, state, state.StartsWith('c') ? null : "oom", 1));
            if (status != 2)
            {
                failures.Add($"state '{state}': {status}");
            }
        }

        foreach (var (label, parameters) in new[]
        {
            ("null run", FinishArgs(token, null, "failed", "oom", 1)),
            ("null state", FinishArgs(token, runId, null, "oom", 1)),
            ("null duration", FinishArgs(token, runId, "cancelled", null, null)),
        })
        {
            var status = await Kit.Dataset.StatusAsync("app.usp_TrainingRuns_Finish", parameters);
            if (status != 2)
            {
                failures.Add($"{label}: {status}");
            }
        }

        Assert.True(failures.Count == 0, string.Join("\n", failures));
        Assert.Equal(before, await Kit.SnapshotAsync());

        // Input is checked before existence; an archived project is refused before the state.
        Assert.Equal(DatasetDbStatus.InvalidInput, await Repo.FinishTrainingRunAsync(token, long.MaxValue, TrainingRunDbState.Failed, null, 1, None));
        Assert.Equal(DatasetDbStatus.Done, await Dataset.SetProjectArchivedAsync(token, id, true, None));
        Assert.Equal(DatasetDbStatus.Archived, await Repo.FinishTrainingRunAsync(token, runId, TrainingRunDbState.Failed, "oom", 1, None));
        Assert.Equal(DatasetDbStatus.InvalidInput, await Repo.FinishTrainingRunAsync(token, runId, TrainingRunDbState.Failed, "OOM", 1, None));
        Assert.Equal(TrainingRunDbState.Running, Assert.Single((await Repo.ListTrainingRunsAsync(token, id, None)).Runs).State);
    }

    // ----- Complete -----

    [SqlFact]
    public async Task Complete_stores_the_first_model_as_champion_and_the_next_as_challenger()
    {
        var token = await Kit.Dataset.AdminTokenAsync();
        var id = (await Kit.OpenProjectAsync(token)).ProjectId;

        var run1 = await Kit.StartAsync(token, id);
        var first = await Repo.CompleteTrainingRunAsync(token, TrainingTestKit.Completed(run1.TrainingRunId!.Value, run1.Counts!) with { DurationMs = 98_765, EngineVersion = "0.6.0" }, None);
        Assert.Equal(DatasetDbStatus.Done, first.Status);
        Assert.Equal((1, ModelDbState.Champion), (first.Version, first.State));
        Assert.Empty(first.RemovedModelKeys);

        // The run is succeeded, with its model; the model has the run's key, stamp and counts.
        var run = Assert.Single((await Repo.ListTrainingRunsAsync(token, id, None)).Runs);
        Assert.Equal((TrainingRunDbState.Succeeded, 98_765, first.ModelId, (int?)1), (run.State, run.DurationMs, run.ModelId, run.ModelVersion));
        Assert.Equal("0.6.0", (await Kit.RunAsAdminAsync(run.TrainingRunId))["EngineVersion"]);
        var model = Assert.Single((await Repo.ListModelsAsync(token, id, None)).Models);
        Assert.Equal((first.ModelId!.Value, 1, ModelDbState.Champion, run1.TrainingRunId!.Value), (model.ModelId, model.Version, model.State, model.TrainingRunId));
        Assert.Equal((await Kit.RunAsAdminAsync(run.TrainingRunId))["ModelKey"], model.ModelKey);
        Assert.Equal((1, 1), (model.TestOkCount, model.TestDefectCount));
        Assert.True(model.DatasetIsCurrent);

        var second = await Kit.TrainAsync(token, id);
        Assert.Equal((2, ModelDbState.Challenger), (second.Model.Version, second.Model.State));

        // A third one replaces the challenger, which is archived.
        var third = await Kit.TrainAsync(token, id);
        Assert.Equal((3, ModelDbState.Challenger), (third.Model.Version, third.Model.State));
        Assert.Equal(
            [(3, ModelDbState.Challenger), (2, ModelDbState.Archived), (1, ModelDbState.Champion)],
            (await Repo.ListModelsAsync(token, id, None)).Models.Select(m => (m.Version, m.State)));
    }

    [SqlFact]
    public async Task Complete_refuses_a_confusion_matrix_that_does_not_cover_the_runs_test_set()
    {
        var token = await Kit.Dataset.AdminTokenAsync();
        var project = await Kit.Evaluation.TrainableProjectAsync(token);
        var id = project.ProjectId;

        // 3 OK and 2 defect images in test.
        for (var i = 0; i < 2; i++)
        {
            Assert.Equal(DatasetDbStatus.Done, (await Dataset.AddImageAsync(token, DatasetTestKit.NewImage(id, DatasetSplit.Test), None)).Status);
        }

        Assert.Equal(DatasetDbStatus.Done, (await Dataset.AddImageAsync(token, DatasetTestKit.NewImage(id, DatasetSplit.Test) with { Label = ImageLabel.Defect }, None)).Status);
        await Kit.EvaluateAsync(token, id, EvaluationDbVerdict.Green);
        var started = await Kit.StartAsync(token, id);
        Assert.Equal(new TrainingSetCounts(10, 6, 3, 2), started.Counts);
        var runId = started.TrainingRunId!.Value;

        var good = TrainingTestKit.Completed(runId, started.Counts!) with { TruePositives = 1, FalseNegatives = 1, FalsePositives = 1, TrueNegatives = 2 };
        var cases = new (string Label, CompletedTraining Row)[]
        {
            ("one defect missing", good with { FalseNegatives = 0 }),
            ("one defect too many", good with { TruePositives = 2 }),
            ("one OK missing", good with { TrueNegatives = 1 }),
            ("one OK too many", good with { FalsePositives = 2 }),
            ("labels swapped", good with { TruePositives = 2, FalseNegatives = 1, FalsePositives = 0, TrueNegatives = 2 }),
            ("everything zero", good with { TruePositives = 0, FalseNegatives = 0, FalsePositives = 0, TrueNegatives = 0 }),
            ("sums that overflow int", good with { TruePositives = int.MaxValue, FalseNegatives = int.MaxValue }),
        };

        var before = await Kit.SnapshotAsync();
        foreach (var (label, row) in cases)
        {
            var result = await Repo.CompleteTrainingRunAsync(token, row, None);
            Assert.True(result == new CompleteTrainingRecord(DatasetDbStatus.InvalidInput, null, null, null, result.RemovedModelKeys) && result.RemovedModelKeys.Count == 0, $"{label}: {result.Status}");
        }

        Assert.Equal(before, await Kit.SnapshotAsync());

        // The run is still running, and the right numbers complete it.
        var completed = await Repo.CompleteTrainingRunAsync(token, good, None);
        Assert.Equal(DatasetDbStatus.Done, completed.Status);
        var model = Assert.Single((await Repo.ListModelsAsync(token, id, None)).Models);
        Assert.Equal((3, 2, 1, 1, 1, 2), (model.TestOkCount, model.TestDefectCount, model.TruePositives, model.FalseNegatives, model.FalsePositives, model.TrueNegatives));
    }

    [SqlFact]
    public async Task Complete_keeps_the_runs_dataset_stamp_even_when_the_dataset_changed_during_training()
    {
        var token = await Kit.Dataset.AdminTokenAsync();
        var id = (await Kit.OpenProjectAsync(token)).ProjectId;
        var stamp = await Kit.StampAsync(token, id);
        var started = await Kit.StartAsync(token, id);

        // Images added while training: the counts and the stamp of the run do not change.
        Assert.Equal(DatasetDbStatus.Done, (await Dataset.AddImageAsync(token, DatasetTestKit.NewImage(id, DatasetSplit.Test), None)).Status);

        var completed = await Repo.CompleteTrainingRunAsync(token, TrainingTestKit.Completed(started.TrainingRunId!.Value, started.Counts!) with { AurocPermyriad = null }, None);
        Assert.Equal(DatasetDbStatus.Done, completed.Status);
        Assert.Equal(stamp, await Kit.ScalarAsAdminAsync<byte[]>("SELECT DatasetStamp FROM dbo.Models WHERE ModelId = @Id;", DatasetTestKit.BigInt("@Id", completed.ModelId)));

        var model = Assert.Single((await Repo.ListModelsAsync(token, id, None)).Models);
        Assert.False(model.DatasetIsCurrent);
        Assert.Null(model.AurocPermyriad);
        Assert.Equal((1, 1), (model.TestOkCount, model.TestDefectCount));
    }

    [SqlFact]
    public async Task Complete_refuses_invalid_input()
    {
        var token = await Kit.Dataset.AdminTokenAsync();
        var id = (await Kit.OpenProjectAsync(token)).ProjectId;
        var started = await Kit.StartAsync(token, id);
        var runId = started.TrainingRunId!.Value;
        var good = TrainingTestKit.Completed(runId, started.Counts!);

        var cases = new (string Label, CompletedTraining Row)[]
        {
            ("negative true positives", good with { TruePositives = -1, FalseNegatives = 2 }),
            ("negative false negatives", good with { TruePositives = 2, FalseNegatives = -1 }),
            ("negative false positives", good with { FalsePositives = -1, TrueNegatives = 2 }),
            ("negative true negatives", good with { FalsePositives = 2, TrueNegatives = -1 }),
            ("AUROC above 10000", good with { AurocPermyriad = 10_001 }),
            ("negative AUROC", good with { AurocPermyriad = -1 }),
            ("AUROC beyond smallint", good with { AurocPermyriad = 100_000 }),
            ("AUROC below smallint", good with { AurocPermyriad = int.MinValue }),
            ("empty PatchCore file", good with { Patchcore = new ModelFileRecord(RandomNumberGenerator.GetBytes(32), 0) }),
            ("PatchCore file over 2 GiB", good with { Patchcore = new ModelFileRecord(RandomNumberGenerator.GetBytes(32), 2_147_483_649) }),
            ("negative SegFormer size", good with { Segformer = new ModelFileRecord(RandomNumberGenerator.GetBytes(32), -1) }),
            ("U-Net++ file over 2 GiB", good with { Unetpp = new ModelFileRecord(RandomNumberGenerator.GetBytes(32), long.MaxValue) }),
            ("empty meta file", good with { Meta = new ModelFileRecord(RandomNumberGenerator.GetBytes(32), 0) }),
            ("negative duration", good with { DurationMs = -1 }),
            ("empty engine version", good with { EngineVersion = "" }),
            ("21-character engine version", good with { EngineVersion = new string('1', 21) }),
            ("engine version with a space", good with { EngineVersion = "0.6 0" }),
            ("engine version with a trailing space", good with { EngineVersion = "0.6.0 " }),
            ("engine version with a slash", good with { EngineVersion = "../0.6" }),
            // Both would become plain ASCII ("0.6.0a", "0.6.0") if the value were converted to varchar unchecked.
            ("engine version with a letter outside ASCII", good with { EngineVersion = "0.6.0ă" }),
            ("engine version with a full-width digit", good with { EngineVersion = "0.6.０" }),
            ("report that is not JSON", good with { Report = "not json" }),
            ("empty report", good with { Report = "" }),
            ("truncated JSON", good with { Report = "{\"a\":" }),
            ("report one character too long", good with { Report = EvaluationTestKit.JsonOfLength(262_145) }),
            ("much too long report", good with { Report = EvaluationTestKit.JsonOfLength(3_000_000) }),
        };

        var before = await Kit.SnapshotAsync();
        var failures = new List<string>();
        foreach (var c in cases)
        {
            var result = await Repo.CompleteTrainingRunAsync(token, c.Row, None);
            if (result.Status != DatasetDbStatus.InvalidInput || result.ModelId is not null || result.RemovedModelKeys.Count != 0)
            {
                failures.Add($"{c.Label}: {result.Status}");
            }
        }

        // NULLs: only from a direct call. (The AUROC may be NULL.)
        string[] required =
        [
            "@TrainingRunId", "@TruePositives", "@FalseNegatives", "@FalsePositives", "@TrueNegatives",
            "@PatchcoreSha256", "@PatchcoreSize", "@SegformerSha256", "@SegformerSize", "@UnetppSha256", "@UnetppSize",
            "@MetaSha256", "@MetaSize", "@DurationMs", "@EngineVersion", "@Report",
        ];
        foreach (var name in required)
        {
            var status = await Kit.Dataset.StatusAsync("app.usp_TrainingRuns_Complete", new CompleteArgs(token, runId) { NullParameter = name }.ToParameters());
            if (status != 2)
            {
                failures.Add($"null {name}: {status}");
            }
        }

        Assert.True(failures.Count == 0, string.Join("\n", failures));
        Assert.Equal(before, await Kit.SnapshotAsync());

        // The limits: the longest report and engine version, the largest files, AUROC 0 and 10000.
        var largest = new ModelFileRecord(RandomNumberGenerator.GetBytes(32), 2_147_483_648);
        var limits = good with
        {
            Report = EvaluationTestKit.JsonOfLength(262_144),
            EngineVersion = "1.2.3-rc.4+cu132_abc",
            Patchcore = largest,
            Segformer = new ModelFileRecord(RandomNumberGenerator.GetBytes(32), 1),
            Unetpp = largest,
            Meta = new ModelFileRecord(RandomNumberGenerator.GetBytes(32), 1),
            AurocPermyriad = 10_000,
            DurationMs = int.MaxValue,
        };
        Assert.Equal(DatasetDbStatus.Done, (await Repo.CompleteTrainingRunAsync(token, limits, None)).Status);

        var again = await Kit.StartAsync(token, id);
        Assert.Equal((byte)0, await Kit.Dataset.StatusAsync("app.usp_TrainingRuns_Complete", new CompleteArgs(token, again.TrainingRunId!.Value) { AurocPermyriad = 0 }.ToParameters()));

        // A malformed hash never reaches the database.
        await Assert.ThrowsAsync<ArgumentException>(() => Repo.CompleteTrainingRunAsync(token, good with { Meta = new ModelFileRecord(new byte[31], 10) }, None));
        await Assert.ThrowsAsync<ArgumentNullException>(() => Repo.CompleteTrainingRunAsync(token, good with { Meta = null! }, None));
    }

    [SqlFact]
    public async Task Complete_checks_in_the_order_of_the_contract()
    {
        var token = await Kit.Dataset.AdminTokenAsync();
        var id = (await Kit.OpenProjectAsync(token)).ProjectId;
        var started = await Kit.StartAsync(token, id);
        var good = TrainingTestKit.Completed(started.TrainingRunId!.Value, started.Counts!);
        var wrongSums = good with { TrueNegatives = 5 };

        Assert.Equal(DatasetDbStatus.NotFound, (await Repo.CompleteTrainingRunAsync(token, good with { TrainingRunId = long.MaxValue }, None)).Status);
        Assert.Equal(DatasetDbStatus.InvalidInput, (await Repo.CompleteTrainingRunAsync(token, good with { TrainingRunId = long.MaxValue, Report = "x" }, None)).Status);

        // Archived meanwhile: 6, but sums that do not match the run are 2 before that.
        Assert.Equal(DatasetDbStatus.Done, await Dataset.SetProjectArchivedAsync(token, id, true, None));
        var before = await Kit.SnapshotAsync();
        Assert.Equal(DatasetDbStatus.Archived, (await Repo.CompleteTrainingRunAsync(token, good, None)).Status);
        Assert.Equal(DatasetDbStatus.InvalidInput, (await Repo.CompleteTrainingRunAsync(token, wrongSums, None)).Status);
        Assert.Equal(before, await Kit.SnapshotAsync());

        Assert.Equal(DatasetDbStatus.Done, await Dataset.SetProjectArchivedAsync(token, id, false, None));
        Assert.Equal(DatasetDbStatus.Done, (await Repo.CompleteTrainingRunAsync(token, good, None)).Status);

        // Completed: another result for it is 5, and the same one again never makes two models
        // (it is recognised, see below).
        Assert.Equal(DatasetDbStatus.Conflict, (await Repo.CompleteTrainingRunAsync(token, good with { AurocPermyriad = 9499 }, None)).Status);
        Assert.Equal(DatasetDbStatus.Done, (await Repo.CompleteTrainingRunAsync(token, good, None)).Status);
        Assert.Equal(1, await Kit.CountModelsAsync(id));

        // The matrix is checked against the run before anything about the model: 2, not 5.
        Assert.Equal(DatasetDbStatus.InvalidInput, (await Repo.CompleteTrainingRunAsync(token, wrongSums, None)).Status);
    }

    // ----- Complete, sent again (migration 010) -----

    /// <summary>
    /// The application sends the registration again when the answer of the first call was lost.
    /// The same result for a run that already succeeded is answered as the first call was, with
    /// the model it made, and writes nothing; anything else about that run stays a conflict.
    /// </summary>
    [SqlFact]
    public async Task A_completion_sent_again_with_the_same_values_is_answered_with_the_same_model_and_writes_nothing()
    {
        var token = await Kit.Dataset.AdminTokenAsync();
        var id = (await Kit.OpenProjectAsync(token)).ProjectId;
        var started = await Kit.StartAsync(token, id);
        var runId = started.TrainingRunId!.Value;
        var sent = TrainingTestKit.Completed(runId, started.Counts!) with { DurationMs = 5_000, EngineVersion = "0.6.0-rc" };

        var first = await Repo.CompleteTrainingRunAsync(token, sent, None);
        Assert.Equal((DatasetDbStatus.Done, 1, ModelDbState.Champion), (first.Status, first.Version, first.State));

        // Again, as the service repeats it: everything the same but the duration, which is read anew.
        var before = await Kit.SnapshotAsync();
        for (var i = 0; i < 3; i++)
        {
            var again = await Repo.CompleteTrainingRunAsync(token, sent with { DurationMs = 9_000 + i }, None);
            Assert.Equal((first.Status, first.ModelId, first.Version, first.State), (again.Status, again.ModelId, again.Version, again.State));
            Assert.Empty(again.RemovedModelKeys);
        }

        // Nothing was written: one model, the duration and the times of the first call.
        Assert.Equal(before, await Kit.SnapshotAsync());
        Assert.Equal(1, await Kit.CountModelsAsync(id));
        Assert.Equal(5_000, Assert.Single((await Repo.ListTrainingRunsAsync(token, id, None)).Runs).DurationMs);

        // One value that differs is another result: a conflict, as before 010. (The sums of the
        // matrix still match the run: one that does not is refused as invalid input before this.)
        var other = RandomNumberGenerator.GetBytes(32);
        var different = new (string Label, CompletedTraining Row)[]
        {
            ("another matrix", sent with { TruePositives = sent.TruePositives - 1, FalseNegatives = sent.FalseNegatives + 1 }),
            ("another AUROC", sent with { AurocPermyriad = sent.AurocPermyriad - 1 }),
            ("no AUROC", sent with { AurocPermyriad = null }),
            ("another PatchCore hash", sent with { Patchcore = sent.Patchcore with { Sha256 = other } }),
            ("another PatchCore size", sent with { Patchcore = sent.Patchcore with { Size = sent.Patchcore.Size + 1 } }),
            ("another SegFormer hash", sent with { Segformer = sent.Segformer with { Sha256 = other } }),
            ("another SegFormer size", sent with { Segformer = sent.Segformer with { Size = sent.Segformer.Size + 1 } }),
            ("another U-Net++ hash", sent with { Unetpp = sent.Unetpp with { Sha256 = other } }),
            ("another U-Net++ size", sent with { Unetpp = sent.Unetpp with { Size = sent.Unetpp.Size + 1 } }),
            ("another meta hash", sent with { Meta = sent.Meta with { Sha256 = other } }),
            ("another meta size", sent with { Meta = sent.Meta with { Size = sent.Meta.Size + 1 } }),
            ("the files in another order", sent with { Patchcore = sent.Segformer, Segformer = sent.Patchcore }),
            ("another engine version", sent with { EngineVersion = "0.6.1" }),
            ("an engine version that differs only in case", sent with { EngineVersion = "0.6.0-RC" }),
            ("a longer engine version", sent with { EngineVersion = "0.6.0-rc1" }),
            ("another report of the same length", sent with { Report = sent.Report.Replace("\"schema\":1", "\"schema\":2", StringComparison.Ordinal) }),
            ("a longer report", sent with { Report = sent.Report.Replace("{}", "{ }", StringComparison.Ordinal) }),
            ("a report that differs only in case", sent with { Report = sent.Report.Replace("schema", "Schema", StringComparison.Ordinal) }),
        };
        var failures = new List<string>();
        foreach (var (label, row) in different)
        {
            var result = await Repo.CompleteTrainingRunAsync(token, row, None);
            if (result != new CompleteTrainingRecord(DatasetDbStatus.Conflict, null, null, null, result.RemovedModelKeys) || result.RemovedModelKeys.Count != 0)
            {
                failures.Add($"{label}: {result.Status}");
            }
        }

        Assert.True(failures.Count == 0, string.Join("\n", failures));
        Assert.Equal(before, await Kit.SnapshotAsync());

        // Only an administrator's session is answered, the repeated call too: nothing about the
        // model is told to anyone else.
        foreach (var caller in new[] { RandomNumberGenerator.GetBytes(32), await Kit.Dataset.OperatorTokenAsync() })
        {
            var refused = await Repo.CompleteTrainingRunAsync(caller, sent, None);
            Assert.Equal(new CompleteTrainingRecord(DatasetDbStatus.Unauthorized, null, null, null, refused.RemovedModelKeys), refused);
            Assert.Empty(refused.RemovedModelKeys);
        }

        Assert.Equal(before, await Kit.SnapshotAsync());
    }

    [SqlFact]
    public async Task A_completion_sent_again_is_answered_with_the_state_the_model_has_now_even_in_an_archived_project()
    {
        var token = await Kit.Dataset.AdminTokenAsync();
        var id = (await Kit.OpenProjectAsync(token)).ProjectId;
        var started = await Kit.StartAsync(token, id);
        var sent = TrainingTestKit.Completed(started.TrainingRunId!.Value, started.Counts!);
        var first = await Repo.CompleteTrainingRunAsync(token, sent, None);
        Assert.Equal((DatasetDbStatus.Done, 1, ModelDbState.Champion), (first.Status, first.Version, first.State));

        // Two more models, and the newest made Champion: the first one is archived now.
        await Kit.TrainAsync(token, id);
        var (_, newest) = await Kit.TrainAsync(token, id);
        Assert.Equal(DatasetDbStatus.Done, (await Repo.SetChampionAsync(token, newest.ModelId!.Value, None)).Status);

        var before = await Kit.SnapshotAsync();
        var again = await Repo.CompleteTrainingRunAsync(token, sent, None);
        Assert.Equal((DatasetDbStatus.Done, first.ModelId, 1, ModelDbState.Archived), (again.Status, again.ModelId, again.Version, again.State));
        Assert.Empty(again.RemovedModelKeys);
        Assert.Equal(before, await Kit.SnapshotAsync());

        // A run that a later start is running does not change the answer about the old one.
        var running = await Kit.StartAsync(token, id);
        Assert.Equal(DatasetDbStatus.Done, (await Repo.CompleteTrainingRunAsync(token, sent, None)).Status);
        Assert.Equal("running", await Kit.RunStateAsync(running.TrainingRunId!.Value));

        // Archived meanwhile: the model was recorded, and that is what the repeated call is told;
        // anything else about a run of an archived project is refused as before.
        Assert.Equal(DatasetDbStatus.Done, await Dataset.SetProjectArchivedAsync(token, id, true, None));
        before = await Kit.SnapshotAsync();
        again = await Repo.CompleteTrainingRunAsync(token, sent, None);
        Assert.Equal((DatasetDbStatus.Done, first.ModelId, 1, ModelDbState.Archived), (again.Status, again.ModelId, again.Version, again.State));
        Assert.Equal(DatasetDbStatus.Archived, (await Repo.CompleteTrainingRunAsync(token, sent with { AurocPermyriad = 1 }, None)).Status);
        Assert.Equal(DatasetDbStatus.Archived, (await Repo.CompleteTrainingRunAsync(token, TrainingTestKit.Completed(running.TrainingRunId!.Value, running.Counts!), None)).Status);
        Assert.Equal(before, await Kit.SnapshotAsync());
    }

    [SqlFact]
    public async Task A_completion_sent_again_for_a_run_that_did_not_succeed_or_whose_model_was_pruned_is_a_conflict()
    {
        var token = await Kit.Dataset.AdminTokenAsync();
        var id = (await Kit.OpenProjectAsync(token)).ProjectId;

        // The run another start closed as abandoned while the database could not be reached:
        // its result is lost, and the repeated call is told so.
        var abandoned = await Kit.StartAsync(token, id);
        var lost = TrainingTestKit.Completed(abandoned.TrainingRunId!.Value, abandoned.Counts!);
        var next = await Kit.SupersedeAsync(token, id);
        Assert.Equal("abandoned", await Kit.RunStateAsync(abandoned.TrainingRunId!.Value));
        var before = await Kit.SnapshotAsync();
        Assert.Equal(DatasetDbStatus.Conflict, (await Repo.CompleteTrainingRunAsync(token, lost, None)).Status);
        Assert.Equal(DatasetDbStatus.Conflict, (await Repo.CompleteTrainingRunAsync(token, lost, None)).Status);
        Assert.Equal(before, await Kit.SnapshotAsync());

        // Failed and cancelled runs: the same.
        Assert.Equal(DatasetDbStatus.Done, await Repo.FinishTrainingRunAsync(token, next.TrainingRunId!.Value, TrainingRunDbState.Failed, "oom", 1, None));
        Assert.Equal(DatasetDbStatus.Conflict, (await Repo.CompleteTrainingRunAsync(token, TrainingTestKit.Completed(next.TrainingRunId!.Value, next.Counts!), None)).Status);

        // A model that pruning removed is not brought back by the call that made it: the run
        // has no model any more, so there is nothing to answer with. (A Champion first: the
        // model of this run is a Challenger, archived by the next one and pruned after four.)
        await Kit.TrainAsync(token, id);
        var first = await Kit.StartAsync(token, id);
        var sent = TrainingTestKit.Completed(first.TrainingRunId!.Value, first.Counts!);
        var model = await Repo.CompleteTrainingRunAsync(token, sent, None);
        Assert.Equal(DatasetDbStatus.Done, model.Status);
        for (var i = 0; i < 6; i++)
        {
            await Kit.TrainAsync(token, id);
        }

        Assert.DoesNotContain((await Repo.ListModelsAsync(token, id, None)).Models, m => m.ModelId == model.ModelId);
        before = await Kit.SnapshotAsync();
        Assert.Equal(DatasetDbStatus.Conflict, (await Repo.CompleteTrainingRunAsync(token, sent, None)).Status);
        Assert.Equal(before, await Kit.SnapshotAsync());
    }

    // ----- Versions and pruning -----

    [SqlFact]
    public async Task Pruning_keeps_the_champion_the_challenger_and_the_newest_three_archived_and_versions_are_never_reused()
    {
        var token = await Kit.Dataset.AdminTokenAsync();
        var id = (await Kit.OpenProjectAsync(token)).ProjectId;
        var other = (await Kit.OpenProjectAsync(token)).ProjectId;
        var otherModel = (await Kit.TrainAsync(token, other)).Model;

        var keys = new Dictionary<int, Guid>();
        var removedAt = new Dictionary<int, IReadOnlyList<Guid>>();
        for (var v = 1; v <= 7; v++)
        {
            var (run, model) = await Kit.TrainAsync(token, id);
            Assert.Equal(v, model.Version);
            keys[v] = (Guid)(await Kit.RunAsAdminAsync(run.TrainingRunId!.Value))["ModelKey"]!;
            removedAt[v] = model.RemovedModelKeys;
        }

        // v1 champion; v7 challenger; v2..v6 archived in turn, the oldest removed past three.
        Assert.All(Enumerable.Range(1, 5), v => Assert.Empty(removedAt[v]));
        Assert.Equal([keys[2]], removedAt[6]);
        Assert.Equal([keys[3]], removedAt[7]);
        Assert.Equal(
            [(7, ModelDbState.Challenger), (6, ModelDbState.Archived), (5, ModelDbState.Archived), (4, ModelDbState.Archived), (1, ModelDbState.Champion)],
            (await Repo.ListModelsAsync(token, id, None)).Models.Select(m => (m.Version, m.State)));

        // The runs of the removed models stay, without a model.
        var runs = (await Repo.ListTrainingRunsAsync(token, id, None)).Runs;
        Assert.Equal(7, runs.Count);
        Assert.All(runs, r => Assert.Equal(TrainingRunDbState.Succeeded, r.State));
        Assert.Equal(PrunedRunVersions, runs.Select(r => r.ModelVersion));

        // The next version is 8: removed versions are not reused. The other project is untouched.
        Assert.Equal(8, (await Kit.TrainAsync(token, id)).Model.Version);
        Assert.Equal(otherModel.ModelId, Assert.Single((await Repo.ListModelsAsync(token, other, None)).Models).ModelId);
    }

    // ----- SetChampion -----

    [SqlFact]
    public async Task SetChampion_swaps_the_champion_is_idempotent_and_prunes()
    {
        var token = await Kit.Dataset.AdminTokenAsync();
        var id = (await Kit.OpenProjectAsync(token)).ProjectId;
        var v1 = (await Kit.TrainAsync(token, id)).Model.ModelId!.Value;
        var v2 = (await Kit.TrainAsync(token, id)).Model.ModelId!.Value;

        // The challenger becomes champion; the champion is archived (UpdatedAt changes with the
        // state); there is no challenger left.
        var updatedBefore = await Kit.ModelUpdatedAtAsync(v1);
        await Task.Delay(20);
        var swapped = await Repo.SetChampionAsync(token, v2, None);
        Assert.Equal(DatasetDbStatus.Done, swapped.Status);
        Assert.Empty(swapped.RemovedModelKeys);
        Assert.Equal([(2, ModelDbState.Champion), (1, ModelDbState.Archived)], (await Repo.ListModelsAsync(token, id, None)).Models.Select(m => (m.Version, m.State)));
        Assert.True(await Kit.ModelUpdatedAtAsync(v1) > updatedBefore);

        // Already champion: done, nothing written.
        var before = await Kit.SnapshotAsync();
        await Task.Delay(20);
        var same = await Repo.SetChampionAsync(token, v2, None);
        Assert.Equal(DatasetDbStatus.Done, same.Status);
        Assert.Empty(same.RemovedModelKeys);
        Assert.Equal(before, await Kit.SnapshotAsync());

        // An archived model can be made champion again.
        Assert.Equal(DatasetDbStatus.Done, (await Repo.SetChampionAsync(token, v1, None)).Status);
        Assert.Equal([(2, ModelDbState.Archived), (1, ModelDbState.Champion)], (await Repo.ListModelsAsync(token, id, None)).Models.Select(m => (m.Version, m.State)));

        // v3 challenger, v4 challenger (v3 archived), v5 challenger (v4 archived): archived v2, v3, v4.
        await Kit.TrainAsync(token, id);
        await Kit.TrainAsync(token, id);
        var v5 = (await Kit.TrainAsync(token, id)).Model.ModelId!.Value;
        Assert.Equal(
            [(5, ModelDbState.Challenger), (4, ModelDbState.Archived), (3, ModelDbState.Archived), (2, ModelDbState.Archived), (1, ModelDbState.Champion)],
            (await Repo.ListModelsAsync(token, id, None)).Models.Select(m => (m.Version, m.State)));

        // The challenger promoted: v1 is archived, a fourth archived model, so v1 (the oldest
        // version, although archived last) is removed.
        var v1Key = await Kit.ModelKeyAsync(v1);
        var promoted = await Repo.SetChampionAsync(token, v5, None);
        Assert.Equal(DatasetDbStatus.Done, promoted.Status);
        Assert.Equal([v1Key], promoted.RemovedModelKeys);
        Assert.Equal(
            [(5, ModelDbState.Champion), (4, ModelDbState.Archived), (3, ModelDbState.Archived), (2, ModelDbState.Archived)],
            (await Repo.ListModelsAsync(token, id, None)).Models.Select(m => (m.Version, m.State)));

        // The removed model is gone.
        Assert.Equal(DatasetDbStatus.NotFound, (await Repo.SetChampionAsync(token, v1, None)).Status);
        Assert.Equal(DatasetDbStatus.NotFound, (await Repo.GetModelAsync(token, v1, None)).Status);
    }

    [SqlFact]
    public async Task SetChampion_refuses_unknown_models_and_archived_projects()
    {
        var token = await Kit.Dataset.AdminTokenAsync();
        var id = (await Kit.OpenProjectAsync(token)).ProjectId;
        var v1 = (await Kit.TrainAsync(token, id)).Model.ModelId!.Value;
        var v2 = (await Kit.TrainAsync(token, id)).Model.ModelId!.Value;

        Assert.Equal(new SetChampionRecord(DatasetDbStatus.NotFound, []), await Repo.SetChampionAsync(token, long.MaxValue, None));
        Assert.Equal(DatasetDbStatus.NotFound, (await Repo.SetChampionAsync(token, 0, None)).Status);
        Assert.Equal((byte)2, await Kit.Dataset.StatusAsync("app.usp_Models_SetChampion", DatasetTestKit.Token(token), DatasetTestKit.BigInt("@ModelId", null)));

        Assert.Equal(DatasetDbStatus.Done, await Dataset.SetProjectArchivedAsync(token, id, true, None));
        var before = await Kit.SnapshotAsync();
        Assert.Equal(DatasetDbStatus.Archived, (await Repo.SetChampionAsync(token, v2, None)).Status);
        Assert.Equal(DatasetDbStatus.Archived, (await Repo.SetChampionAsync(token, v1, None)).Status);
        Assert.Equal(before, await Kit.SnapshotAsync());

        // Reading an archived project still works.
        Assert.Equal(2, (await Repo.ListModelsAsync(token, id, None)).Models.Count);
        Assert.Equal(DatasetDbStatus.Done, (await Repo.GetModelAsync(token, v1, None)).Status);
        Assert.Equal(2, (await Repo.ListTrainingRunsAsync(token, id, None)).Runs.Count);
    }

    // ----- Lists and details -----

    [SqlFact]
    public async Task Run_list_is_newest_first_per_project_and_keeps_the_newest_50_and_the_runs_with_a_model()
    {
        var token = await Kit.Dataset.AdminTokenAsync();
        var id = (await Kit.OpenProjectAsync(token)).ProjectId;
        var other = (await Kit.OpenProjectAsync(token)).ProjectId;
        Assert.Empty((await Repo.ListTrainingRunsAsync(token, id, None)).Runs);
        var otherRun = (await Kit.StartAsync(token, other)).TrainingRunId!.Value;

        // The first run produces the champion: it is kept whatever its age.
        var (championRun, champion) = await Kit.TrainAsync(token, id);

        // Each start finds the run before it with a stale lease and closes it as abandoned.
        var started = new List<long>();
        for (var i = 0; i < 55; i++)
        {
            started.Add((await Kit.SupersedeAsync(token, id)).TrainingRunId!.Value);
            Assert.Equal(Math.Min(i + 2, 50) + (i + 2 > 50 ? 1 : 0), await Kit.CountRunsAsync(id));
        }

        var runs = (await Repo.ListTrainingRunsAsync(token, id, None)).Runs;
        Assert.Equal(started.Skip(5).Reverse(), runs.Select(r => r.TrainingRunId));
        Assert.Equal((TrainingRunDbState.Running, true), (runs[0].State, runs[0].IsLive));
        Assert.All(runs.Skip(1), r => Assert.Equal((TrainingRunDbState.Abandoned, false), (r.State, r.IsLive)));

        // The champion's run is still stored (beyond the listed 50), the model still has it.
        Assert.Equal("succeeded", (await Kit.RunAsAdminAsync(championRun.TrainingRunId!.Value))["State"]);
        Assert.Equal(championRun.TrainingRunId, Assert.Single((await Repo.ListModelsAsync(token, id, None)).Models).TrainingRunId);
        Assert.Equal(champion.ModelId, (await Repo.GetModelAsync(token, champion.ModelId!.Value, None)).Model!.ModelId);

        // The other project's run is untouched and not listed here.
        Assert.Equal(otherRun, Assert.Single((await Repo.ListTrainingRunsAsync(token, other, None)).Runs).TrainingRunId);

        var missing = await Repo.ListTrainingRunsAsync(token, int.MaxValue, None);
        Assert.Equal(new TrainingRunListRecord(DatasetDbStatus.NotFound, missing.Runs), missing);
        Assert.Empty(missing.Runs);
        Assert.Equal((byte)2, await Kit.Dataset.StatusAsync("app.usp_TrainingRuns_List", DatasetTestKit.Token(token), DatasetTestKit.Int("@ProjectId", null)));
    }

    [SqlFact]
    public async Task Model_list_and_details_return_what_was_stored_and_whether_the_dataset_is_current()
    {
        var token = await Kit.Dataset.AdminTokenAsync();
        var id = (await Kit.OpenProjectAsync(token)).ProjectId;
        Assert.Empty((await Repo.ListModelsAsync(token, id, None)).Models);

        // Non-ASCII text, a character outside the BMP, escapes and white space inside the JSON.
        const string report = "{\n  \"schema\": 1,\n  \"note\": \"Zgârietură — 名前 🙂 \\\"quoted\\\" \\u0001\",\n  \"values\": [1, 2.5, -3e2, true, null]\n}";
        ModelFileRecord[] files =
        [
            new(RandomNumberGenerator.GetBytes(32), 11),
            new(RandomNumberGenerator.GetBytes(32), 22),
            new(RandomNumberGenerator.GetBytes(32), 2_147_483_648),
            new(RandomNumberGenerator.GetBytes(32), 44),
        ];
        var started = await Kit.StartAsync(token, id);
        var completed = await Repo.CompleteTrainingRunAsync(token, TrainingTestKit.Completed(started.TrainingRunId!.Value, started.Counts!) with
        {
            TruePositives = 0,
            FalseNegatives = 1,
            FalsePositives = 1,
            TrueNegatives = 0,
            AurocPermyriad = 4321,
            Patchcore = files[0],
            Segformer = files[1],
            Unetpp = files[2],
            Meta = files[3],
            EngineVersion = "0.6.1+cpu",
            Report = report,
        }, None);
        Assert.Equal(DatasetDbStatus.Done, completed.Status);

        var detail = await Repo.GetModelAsync(token, completed.ModelId!.Value, None);
        Assert.Equal(DatasetDbStatus.Done, detail.Status);
        Assert.Equal(id, detail.ProjectId);
        Assert.Equal(report, detail.Report);
        Assert.Equal(files[0].Sha256, detail.Patchcore!.Sha256);
        Assert.Equal(files.Select(f => f.Size), new[] { detail.Patchcore!, detail.Segformer!, detail.Unetpp!, detail.Meta! }.Select(f => f.Size));
        Assert.Equal(files[1].Sha256, detail.Segformer!.Sha256);
        Assert.Equal(files[2].Sha256, detail.Unetpp!.Sha256);
        Assert.Equal(files[3].Sha256, detail.Meta!.Sha256);

        var row = detail.Model!;
        Assert.Equal((completed.ModelId!.Value, 1, ModelDbState.Champion, started.TrainingRunId!.Value), (row.ModelId, row.Version, row.State, row.TrainingRunId));
        Assert.Equal((0, 1, 1, 0, (int?)4321, "0.6.1+cpu"), (row.TruePositives, row.FalseNegatives, row.FalsePositives, row.TrueNegatives, row.AurocPermyriad, row.EngineVersion));
        Assert.Equal(SharedDatabaseFixture.AdminName, row.CreatedBy);
        Assert.Equal(DateTimeKind.Utc, row.CreatedAtUtc.Kind);
        Assert.True(row.DatasetIsCurrent);
        Assert.Equal(row, Assert.Single((await Repo.ListModelsAsync(token, id, None)).Models));

        // A change of the dataset: no longer current, in the list and in the details.
        Assert.Equal(DatasetDbStatus.Done, await Evaluations.SetProjectThresholdsAsync(token, id, new QualityThresholds(10, 5, 990), None));
        Assert.False(Assert.Single((await Repo.ListModelsAsync(token, id, None)).Models).DatasetIsCurrent);
        Assert.False((await Repo.GetModelAsync(token, completed.ModelId!.Value, None)).Model!.DatasetIsCurrent);

        // Models of other projects are not listed; unknown ids.
        var other = (await Kit.OpenProjectAsync(token)).ProjectId;
        await Kit.TrainAsync(token, other);
        Assert.Single((await Repo.ListModelsAsync(token, id, None)).Models);
        Assert.Equal(new ModelDetailRecord(DatasetDbStatus.NotFound, null, null, null, null, null, null, null), await Repo.GetModelAsync(token, long.MaxValue, None));
        Assert.Equal(DatasetDbStatus.NotFound, (await Repo.ListModelsAsync(token, int.MaxValue, None)).Status);
        Assert.Equal((byte)2, await Kit.Dataset.StatusAsync("app.usp_Models_List", DatasetTestKit.Token(token), DatasetTestKit.Int("@ProjectId", null)));
        Assert.Equal((byte)2, await Kit.Dataset.StatusAsync("app.usp_Models_Get", DatasetTestKit.Token(token), DatasetTestKit.BigInt("@ModelId", null)));
    }

    // ----- Upgrade -----

    /// <summary>
    /// A database at schema 4 that already holds projects, images, masks and evaluations is
    /// brought to 5 by applying migration 005 alone, in its own transaction, as db/setup.ps1 does.
    /// </summary>
    [SqlFact]
    public async Task Migration_005_upgrades_a_populated_version_4_database()
    {
        await using var database = await SqlTestDatabase.CreateAsync(workFactor: 10, upToMigration: 4);
        using (var setup = database.CreateApp())
        {
            Assert.Equal(CreateUserStatus.Created, await setup.Auth.CreateFirstAdminAsync("Upg5.Admin", "upgrade five admin pass"));
        }

        var kit = new TrainingTestKit(database);
        var token = await kit.Dataset.TokenAsync("Upg5.Admin", "upgrade five admin pass");
        var project = await kit.Evaluation.TrainableProjectAsync(token);
        var evaluationId = await kit.EvaluateAsync(token, project.ProjectId, EvaluationDbVerdict.Yellow, warnings: 2);
        var archived = await kit.Dataset.CreateProjectAsync(token);
        Assert.Equal(DatasetDbStatus.Done, await kit.Dataset.Repository.SetProjectArchivedAsync(token, archived, true, CancellationToken.None));

        Assert.Equal(4, await kit.ScalarAsAdminAsync<int>("SELECT MAX(Version) FROM dbo.SchemaVersion;"));

        // 006 needs 005: on a version 4 database it is refused, and changes nothing.
        var early = await Assert.ThrowsAsync<SqlException>(() => database.ApplyMigrationAsync(6));
        Assert.Contains("requires migration 005", early.Message, StringComparison.Ordinal);
        Assert.Equal(4, await kit.ScalarAsAdminAsync<int>("SELECT MAX(Version) FROM dbo.SchemaVersion;"));

        await database.ApplyMigrationAsync(5);
        Assert.Equal(5, await kit.ScalarAsAdminAsync<int>("SELECT MAX(Version) FROM dbo.SchemaVersion;"));

        // The old data is intact, the evaluation saved under 4 opens the gate under 5. Start and
        // List are called directly, in the shape they have at version 5: 006 changes both.
        var evaluation = Assert.Single((await kit.Evaluation.Repository.ListEvaluationsAsync(token, project.ProjectId, CancellationToken.None)).Evaluations);
        Assert.Equal((evaluationId, true), (evaluation.EvaluationId, evaluation.IsCurrent));
        var stamp = await kit.StampAsync(token, project.ProjectId);
        var started = await database.CallAsAppAsync("app.usp_TrainingRuns_Start", new StartArgs(token, project.ProjectId, stamp).ToVersion5Parameters());
        Assert.NotNull(started);
        Assert.Equal(
            ((byte)0, "yellow", 10, 6, 1, 1),
            ((byte)started["Status"]!, (string)started["EvaluationVerdict"]!, (int)started["TrainOkCount"]!, (int)started["TrainDefectCount"]!, (int)started["TestOkCount"]!, (int)started["TestDefectCount"]!));
        var completed = await kit.Repository.CompleteTrainingRunAsync(token, TrainingTestKit.Completed((long)started["TrainingRunId"]!, TrainingTestKit.TrainableCounts), CancellationToken.None);
        Assert.Equal((DatasetDbStatus.Done, 1, ModelDbState.Champion), (completed.Status, completed.Version, completed.State));
        var listed = await database.CallAsAppAllAsync("app.usp_TrainingRuns_List", DatasetTestKit.Token(token), DatasetTestKit.Int("@ProjectId", project.ProjectId));
        Assert.Equal(2, (int)Assert.Single(listed[1])["EvaluationWarningCount"]!);
        Assert.Equal((byte)6, await kit.Dataset.StatusAsync("app.usp_TrainingRuns_Start", new StartArgs(token, archived, await kit.StampAsync(token, archived)).ToVersion5Parameters()));

        // This build is written against a later schema: it reports a version 5 database as not up to date.
        using (var app = database.CreateApp())
        {
            Assert.Equal(new Core.App.DatabaseState(Core.App.DatabaseStatus.SchemaMismatch, 5), await app.AppState.GetDatabaseStateAsync());
        }

        // Applying it again is refused, and changes nothing.
        var ex = await Assert.ThrowsAsync<SqlException>(() => database.ApplyMigrationAsync(5));
        Assert.Contains("already been applied", ex.Message, StringComparison.Ordinal);
        Assert.Equal(5, await kit.ScalarAsAdminAsync<int>("SELECT MAX(Version) FROM dbo.SchemaVersion;"));
    }

    /// <summary>
    /// A database at schema 5 that holds a model and a run left running, both recorded by the
    /// procedures of 005 (no lease), is brought to 6 by applying migration 006 alone. The old
    /// running run has no lease, so it is not live: the next start abandons it, as 005 would.
    /// </summary>
    [SqlFact]
    public async Task Migration_006_upgrades_a_version_5_database_that_holds_a_running_run()
    {
        const string start = "app.usp_TrainingRuns_Start";
        await using var database = await SqlTestDatabase.CreateAsync(workFactor: 10, upToMigration: 5);
        using (var setup = database.CreateApp())
        {
            Assert.Equal(CreateUserStatus.Created, await setup.Auth.CreateFirstAdminAsync("Upg6.Admin", "upgrade six admin pass 1"));
        }

        var kit = new TrainingTestKit(database);
        var repo = kit.Repository;
        var token = await kit.Dataset.TokenAsync("Upg6.Admin", "upgrade six admin pass 1");
        var id = (await kit.OpenProjectAsync(token)).ProjectId;
        var stamp = await kit.StampAsync(token, id);

        // Under 005: a completed run with its model, then a run that is left running.
        var trained = await database.CallAsAppAsync(start, new StartArgs(token, id, stamp).ToVersion5Parameters());
        var trainedRunId = (long)trained!["TrainingRunId"]!;
        Assert.Equal(DatasetDbStatus.Done, (await repo.CompleteTrainingRunAsync(token, TrainingTestKit.Completed(trainedRunId, TrainingTestKit.TrainableCounts), CancellationToken.None)).Status);
        var oldKey = Guid.NewGuid();
        var old = await database.CallAsAppAsync(start, new StartArgs(token, id, stamp) { ModelKey = oldKey }.ToVersion5Parameters());
        Assert.Equal((byte)0, old!["Status"]);
        var oldRunId = (long)old["TrainingRunId"]!;

        Assert.Equal(5, await kit.ScalarAsAdminAsync<int>("SELECT MAX(Version) FROM dbo.SchemaVersion;"));
        await database.ApplyMigrationAsync(6);
        Assert.Equal(6, await kit.ScalarAsAdminAsync<int>("SELECT MAX(Version) FROM dbo.SchemaVersion;"));

        // The runs recorded under 005 are intact and have no lease; the one left running is not live.
        var runs = (await repo.ListTrainingRunsAsync(token, id, CancellationToken.None)).Runs;
        Assert.Equal(
            [(oldRunId, TrainingRunDbState.Running, false), (trainedRunId, TrainingRunDbState.Succeeded, false)],
            runs.Select(r => (r.TrainingRunId, r.State, r.IsLive)));
        Assert.Equal(0, await kit.ScalarAsAdminAsync<int>("SELECT COUNT(*) FROM dbo.TrainingRuns WHERE LeaseHash IS NOT NULL OR HeartbeatAt IS NOT NULL;"));
        Assert.Equal(trainedRunId, Assert.Single((await repo.ListModelsAsync(token, id, CancellationToken.None)).Models).TrainingRunId);

        // Nobody holds a lease on the old run: no token renews it.
        foreach (var guess in new[] { TrainingTestKit.NewLease(), new byte[32], token })
        {
            Assert.Equal(DatasetDbStatus.Conflict, await repo.HeartbeatTrainingRunAsync(oldRunId, guess, CancellationToken.None));
        }

        // The next start abandons it and returns its key, exactly as before 006.
        var lease = TrainingTestKit.NewLease();
        var started = await repo.StartTrainingRunAsync(token, TrainingTestKit.Run(id, stamp), lease, CancellationToken.None);
        Assert.Equal(DatasetDbStatus.Done, started.Status);
        Assert.Equal([oldKey], started.AbandonedModelKeys);
        Assert.Equal("abandoned", await kit.RunStateAsync(oldRunId));

        // The new run has a lease: it can be renewed, it keeps a second start away, it completes.
        Assert.Equal(DatasetDbStatus.Done, await repo.HeartbeatTrainingRunAsync(started.TrainingRunId!.Value, lease, CancellationToken.None));
        Assert.Equal(DatasetDbStatus.InUse, (await repo.StartTrainingRunAsync(token, TrainingTestKit.Run(id, stamp), TrainingTestKit.NewLease(), CancellationToken.None)).Status);
        var completed = await repo.CompleteTrainingRunAsync(token, TrainingTestKit.Completed(started.TrainingRunId!.Value, started.Counts!), CancellationToken.None);
        Assert.Equal((DatasetDbStatus.Done, 2, ModelDbState.Challenger), (completed.Status, completed.Version, completed.State));

        // This build is written against 007: it reports a version 6 database as not up to date.
        using (var app = database.CreateApp())
        {
            Assert.Equal(new Core.App.DatabaseState(Core.App.DatabaseStatus.SchemaMismatch, 6), await app.AppState.GetDatabaseStateAsync());
        }

        // Applying it again is refused, and changes nothing.
        var ex = await Assert.ThrowsAsync<SqlException>(() => database.ApplyMigrationAsync(6));
        Assert.Contains("already been applied", ex.Message, StringComparison.Ordinal);
        Assert.Equal(6, await kit.ScalarAsAdminAsync<int>("SELECT MAX(Version) FROM dbo.SchemaVersion;"));
    }

    /// <summary>
    /// A database at schema 8 refuses migration 010; brought to 9 and holding a model and a run
    /// left running, both recorded by the procedures as they were at 9, it is brought to 10 by
    /// applying 010 alone, as db/setup.ps1 does: no row changes, the runs keep their miss rate,
    /// and what 010 adds works on the old data.
    /// </summary>
    [SqlFact]
    public async Task Migration_010_upgrades_a_populated_version_9_database_and_is_refused_before_009()
    {
        const string nullable = "SELECT is_nullable FROM sys.columns WHERE object_id = OBJECT_ID(N'dbo.TrainingRuns') AND name = N'MaxMissRatePermille';";
        const string version = "SELECT MAX(Version) FROM dbo.SchemaVersion;";
        await using var database = await SqlTestDatabase.CreateAsync(workFactor: 10, upToMigration: 8);
        using (var setup = database.CreateApp())
        {
            Assert.Equal(CreateUserStatus.Created, await setup.Auth.CreateFirstAdminAsync("Upg10.Admin", "upgrade ten admin pass 1"));
        }

        var kit = new TrainingTestKit(database);
        var repo = kit.Repository;
        var token = await kit.Dataset.TokenAsync("Upg10.Admin", "upgrade ten admin pass 1");

        // 010 is refused before 009, and changes nothing.
        var early = await Assert.ThrowsAsync<SqlException>(() => database.ApplyMigrationAsync(10));
        Assert.Contains("requires migration 009", early.Message, StringComparison.Ordinal);
        Assert.Equal(8, await kit.ScalarAsAdminAsync<int>(version));
        Assert.False(await kit.ScalarAsAdminAsync<bool>(nullable));

        await database.ApplyMigrationAsync(9);
        var id = (await kit.OpenProjectAsync(token)).ProjectId;
        var stamp = await kit.StampAsync(token, id);

        // Under 9: a model, kept together with the result that made it, and a run left running.
        var trained = await kit.StartAsync(token, id);
        var sent = TrainingTestKit.Completed(trained.TrainingRunId!.Value, trained.Counts!);
        var model = await repo.CompleteTrainingRunAsync(token, sent, None);
        Assert.Equal((DatasetDbStatus.Done, 1, ModelDbState.Champion), (model.Status, model.Version, model.State));
        var lease = TrainingTestKit.NewLease();
        var running = await kit.StartAsync(token, id, lease);

        // What 9 answers: the same result again is a conflict, and a start needs a miss rate.
        Assert.Equal(DatasetDbStatus.Conflict, (await repo.CompleteTrainingRunAsync(token, sent, None)).Status);
        Assert.Equal((byte)2, await kit.Dataset.StatusAsync("app.usp_TrainingRuns_Start", (new StartArgs(token, id, stamp) with { MaxMissRatePermille = null }).ToParameters()));

        // This build is written against 10: it reports a version 9 database as not up to date.
        using (var app = database.CreateApp())
        {
            Assert.Equal(new Core.App.DatabaseState(Core.App.DatabaseStatus.SchemaMismatch, 9), await app.AppState.GetDatabaseStateAsync());
        }

        var before = await kit.SnapshotAsync();
        await database.ApplyMigrationAsync(10);
        Assert.Equal(10, await kit.ScalarAsAdminAsync<int>(version));

        // This build is written against a later schema: a version 10 database is not up to date either.
        using (var app = database.CreateApp())
        {
            Assert.Equal(new Core.App.DatabaseState(Core.App.DatabaseStatus.SchemaMismatch, 10), await app.AppState.GetDatabaseStateAsync());
        }

        // No row changed. The column takes NULL now, and its range is still checked and trusted.
        Assert.Equal(before, await kit.SnapshotAsync());
        Assert.True(await kit.ScalarAsAdminAsync<bool>(nullable));
        Assert.Equal(1, await kit.ScalarAsAdminAsync<int>(
            "SELECT COUNT(*) FROM sys.check_constraints WHERE name = N'CK_TrainingRuns_MaxMissRatePermille' AND parent_object_id = OBJECT_ID(N'dbo.TrainingRuns') AND is_disabled = 0 AND is_not_trusted = 0;"));

        // The runs recorded under 9 keep the rate they were started with; the running one is still live.
        var runs = (await repo.ListTrainingRunsAsync(token, id, None)).Runs;
        Assert.Equal(
            new (long, TrainingRunDbState, int?, bool)[]
            {
                (running.TrainingRunId!.Value, TrainingRunDbState.Running, 20, true),
                (trained.TrainingRunId!.Value, TrainingRunDbState.Succeeded, 20, false),
            },
            runs.Select(r => (r.TrainingRunId, r.State, r.MaxMissRatePermille, r.IsLive)));

        // The result that made the model under 9, sent again under 10, is recognised: the same
        // model, and nothing written. Another result for that run is still a conflict.
        var again = await repo.CompleteTrainingRunAsync(token, sent, None);
        Assert.Equal((DatasetDbStatus.Done, model.ModelId, 1, ModelDbState.Champion), (again.Status, again.ModelId, again.Version, again.State));
        Assert.Empty(again.RemovedModelKeys);
        Assert.Equal(DatasetDbStatus.Conflict, (await repo.CompleteTrainingRunAsync(token, sent with { AurocPermyriad = 1 }, None)).Status);
        Assert.Equal(before, await kit.SnapshotAsync());

        // The run left running under 9 is renewed and completed under 10; a live run still keeps
        // a second start away, and then a start without a miss rate is accepted.
        Assert.Equal(DatasetDbStatus.Done, await repo.HeartbeatTrainingRunAsync(running.TrainingRunId!.Value, lease, None));
        Assert.Equal(DatasetDbStatus.InUse, (await repo.StartTrainingRunAsync(token, TrainingTestKit.Run(id, stamp) with { MaxMissRatePermille = null }, TrainingTestKit.NewLease(), None)).Status);
        var completed = await repo.CompleteTrainingRunAsync(token, TrainingTestKit.Completed(running.TrainingRunId!.Value, running.Counts!), None);
        Assert.Equal((DatasetDbStatus.Done, 2, ModelDbState.Challenger), (completed.Status, completed.Version, completed.State));
        var automatic = await repo.StartTrainingRunAsync(token, TrainingTestKit.Run(id, stamp) with { MaxMissRatePermille = null }, TrainingTestKit.NewLease(), None);
        Assert.Equal(DatasetDbStatus.Done, automatic.Status);
        var newest = (await repo.ListTrainingRunsAsync(token, id, None)).Runs[0];
        Assert.Equal((automatic.TrainingRunId!.Value, (int?)null), (newest.TrainingRunId, newest.MaxMissRatePermille));

        // Applying it again is refused, and changes nothing.
        var ex = await Assert.ThrowsAsync<SqlException>(() => database.ApplyMigrationAsync(10));
        Assert.Contains("already been applied", ex.Message, StringComparison.Ordinal);
        Assert.Equal(10, await kit.ScalarAsAdminAsync<int>(version));
    }

    private static SqlParameter[] FinishArgs(byte[] token, long? runId, string? state, string? code, int? duration) =>
    [
        DatasetTestKit.Token(token),
        DatasetTestKit.BigInt("@TrainingRunId", runId),
        DatasetTestKit.VarChar("@State", state),
        DatasetTestKit.VarChar("@ErrorCode", code),
        DatasetTestKit.Int("@DurationMs", duration),
    ];
}

/// <summary>
/// Direct-call arguments of <c>app.usp_TrainingRuns_Start</c>; null sends NULL. Every instance
/// gets a lease token of its own unless one is given.
/// </summary>
internal sealed record StartArgs(byte[]? SessionToken, int? ProjectId, byte[]? DatasetStamp)
{
    public Guid? ModelKey { get; init; } = Guid.NewGuid();

    public int? Seed { get; init; } = 42;

    public short? MaxMissRatePermille { get; init; } = 20;

    public byte[]? LeaseToken { get; init; } = TrainingTestKit.NewLease();

    public SqlParameter[] ToParameters() => [.. ToVersion5Parameters(), DatasetTestKit.Binary("@LeaseToken", LeaseToken)];

    /// <summary>The parameters the procedure had before migration 006: no lease token.</summary>
    public SqlParameter[] ToVersion5Parameters() =>
    [
        DatasetTestKit.Token(SessionToken),
        DatasetTestKit.Int("@ProjectId", ProjectId),
        DatasetTestKit.Binary("@DatasetStamp", DatasetStamp),
        DatasetTestKit.UniqueIdentifier("@ModelKey", ModelKey),
        DatasetTestKit.Int("@Seed", Seed),
        EvaluationTestKit.SmallInt("@MaxMissRatePermille", MaxMissRatePermille),
    ];
}

/// <summary>
/// Direct-call arguments of <c>app.usp_TrainingRuns_Complete</c>, valid for a run with one OK and
/// one defect image in test; <see cref="NullParameter"/> sends that one parameter as NULL.
/// </summary>
internal sealed record CompleteArgs(byte[]? SessionToken, long TrainingRunId)
{
    public string? NullParameter { get; init; }

    public short? AurocPermyriad { get; init; } = 9000;

    public SqlParameter[] ToParameters()
    {
        SqlParameter[] parameters =
        [
            DatasetTestKit.Token(SessionToken),
            DatasetTestKit.BigInt("@TrainingRunId", TrainingRunId),
            DatasetTestKit.Int("@TruePositives", 1),
            DatasetTestKit.Int("@FalseNegatives", 0),
            DatasetTestKit.Int("@FalsePositives", 0),
            DatasetTestKit.Int("@TrueNegatives", 1),
            EvaluationTestKit.SmallInt("@AurocPermyriad", AurocPermyriad),
            DatasetTestKit.Binary("@PatchcoreSha256", RandomNumberGenerator.GetBytes(32)),
            DatasetTestKit.BigInt("@PatchcoreSize", 100),
            DatasetTestKit.Binary("@SegformerSha256", RandomNumberGenerator.GetBytes(32)),
            DatasetTestKit.BigInt("@SegformerSize", 200),
            DatasetTestKit.Binary("@UnetppSha256", RandomNumberGenerator.GetBytes(32)),
            DatasetTestKit.BigInt("@UnetppSize", 300),
            DatasetTestKit.Binary("@MetaSha256", RandomNumberGenerator.GetBytes(32)),
            DatasetTestKit.BigInt("@MetaSize", 400),
            DatasetTestKit.Int("@DurationMs", 10),
            DatasetTestKit.VarChar("@EngineVersion", "0.6.0"),
            new SqlParameter("@Report", SqlDbType.NVarChar, -1) { Value = "{}" },
        ];

        foreach (var p in parameters.Where(p => p.ParameterName == NullParameter))
        {
            p.Value = DBNull.Value;
        }

        return parameters;
    }
}

/// <summary>Shared by the training tests: the repository under test, helpers and inspection as the server administrator.</summary>
internal sealed class TrainingTestKit
{
    /// <summary>
    /// The seven training procedures that need an Admin session (migration 005; Start and List
    /// were re-created by 006). <see cref="Heartbeat"/> is not among them: it takes no session.
    /// </summary>
    public static readonly string[] Procedures =
    [
        "app.usp_TrainingRuns_Start",
        "app.usp_TrainingRuns_Finish",
        "app.usp_TrainingRuns_Complete",
        "app.usp_TrainingRuns_List",
        "app.usp_Models_List",
        "app.usp_Models_Get",
        "app.usp_Models_SetChampion",
    ];

    /// <summary>The procedure of migration 006 that renews a lease, without a session.</summary>
    public const string Heartbeat = "app.usp_TrainingRuns_Heartbeat";

    /// <summary>Longer than the lease time of the contract (60 seconds) by a wide margin.</summary>
    public const int StaleSeconds = 300;

    public TrainingTestKit(SqlTestDatabase db)
    {
        Evaluation = new EvaluationTestKit(db);
        Repository = new SqlAuthRepository(new SqlConnectionFactory(Options.Create(new DatabaseOptions { ConnectionString = db.AppConnectionString })));
    }

    public EvaluationTestKit Evaluation { get; }

    public DatasetTestKit Dataset => Evaluation.Dataset;

    internal ITrainingRepository Repository { get; }

    /// <summary>The counts of <see cref="EvaluationTestKit.TrainableProjectAsync"/>: OK / defect x train / test.</summary>
    public static TrainingSetCounts TrainableCounts { get; } = new(10, 6, 1, 1);

    public async Task<byte[]> StampAsync(byte[] token, int projectId)
    {
        var stamp = await Evaluation.Repository.GetDatasetStampAsync(token, projectId, CancellationToken.None);
        Assert.Equal(DatasetDbStatus.Done, stamp.Status);
        return stamp.Stamp!;
    }

    /// <summary>Saves an evaluation of the current state with the given verdict and returns its id.</summary>
    public async Task<long> EvaluateAsync(byte[] token, int projectId, EvaluationDbVerdict verdict, int? warnings = null)
    {
        var stamp = await StampAsync(token, projectId);
        var saved = await Evaluation.Repository.SaveEvaluationAsync(token, EvaluationTestKit.Row(projectId, stamp, verdict, warnings: warnings), CancellationToken.None);
        Assert.Equal(DatasetDbStatus.Done, saved.Status);
        return saved.EvaluationId!.Value;
    }

    /// <summary>A trainable project (<see cref="EvaluationTestKit.TrainableProjectAsync"/>) whose newest evaluation opens the gate.</summary>
    public async Task<TrainableProject> OpenProjectAsync(byte[] token, EvaluationDbVerdict verdict = EvaluationDbVerdict.Green)
    {
        var project = await Evaluation.TrainableProjectAsync(token);
        await EvaluateAsync(token, project.ProjectId, verdict);
        return project;
    }

    internal static NewTrainingRun Run(int projectId, byte[] stamp, Guid? key = null) => new(projectId, stamp, key ?? Guid.NewGuid(), 42, 20);

    /// <summary>A lease token as the application chooses one: 32 random bytes, new for every start.</summary>
    public static byte[] NewLease() => RandomNumberGenerator.GetBytes(SqlAuthRepository.LeaseTokenLength);

    /// <summary>
    /// Starts a run with the current stamp; it must be accepted, so the project must have no
    /// live run (see <see cref="SupersedeAsync"/>). A test that will renew the lease passes its
    /// own <paramref name="lease"/> and keeps it; otherwise the run gets a token nobody knows.
    /// <para>
    /// It returns only when the server's clock has moved past the run's <c>StartedAt</c>: the
    /// clock can stand still for several milliseconds, and what a test does next must be later
    /// than the start for the rules that compare the two times (the undo of a feedback, 011: a
    /// picture given at the very instant of a start counts as read by that run).
    /// </para>
    /// </summary>
    internal async Task<StartTrainingRecord> StartAsync(byte[] token, int projectId, byte[]? lease = null)
    {
        var started = await Repository.StartTrainingRunAsync(token, Run(projectId, await StampAsync(token, projectId)), lease ?? NewLease(), CancellationToken.None);
        Assert.Equal(DatasetDbStatus.Done, started.Status);
        await Dataset.ExecuteAsAdminAsync(
            """
            DECLARE @Started datetime2(3) = (SELECT StartedAt FROM dbo.TrainingRuns WHERE TrainingRunId = @Id);
            WHILE CAST(SYSUTCDATETIME() AS datetime2(3)) <= @Started WAITFOR DELAY '00:00:00.002';
            """,
            DatasetTestKit.BigInt("@Id", started.TrainingRunId!.Value));
        return started;
    }

    /// <summary>
    /// Starts a run over the one the project may still have running, as a start does after the
    /// application that owned that run went away: the old lease is made stale first.
    /// </summary>
    internal async Task<StartTrainingRecord> SupersedeAsync(byte[] token, int projectId, byte[]? lease = null)
    {
        await AgeRunningLeaseAsync(projectId);
        return await StartAsync(token, projectId, lease);
    }

    /// <summary>
    /// Makes the lease of a run look last renewed <paramref name="seconds"/> ago, through the
    /// administrator's connection, so that no test waits for a lease to go stale.
    /// </summary>
    public Task AgeLeaseAsync(long runId, int seconds = StaleSeconds) => Dataset.ExecuteAsAdminAsync(
        "UPDATE dbo.TrainingRuns SET HeartbeatAt = DATEADD(second, -@Seconds, SYSUTCDATETIME()) WHERE TrainingRunId = @Id;",
        DatasetTestKit.BigInt("@Id", runId),
        DatasetTestKit.Int("@Seconds", seconds));

    /// <summary>Makes the lease of the project's running run, if it has one, stale (<see cref="StaleSeconds"/>).</summary>
    public Task AgeRunningLeaseAsync(int projectId) => Dataset.ExecuteAsAdminAsync(
        "UPDATE dbo.TrainingRuns SET HeartbeatAt = DATEADD(second, -@Seconds, SYSUTCDATETIME()) WHERE ProjectId = @ProjectId AND State = 'running';",
        DatasetTestKit.Int("@ProjectId", projectId),
        DatasetTestKit.Int("@Seconds", StaleSeconds));

    /// <summary>Direct-call arguments of <c>app.usp_TrainingRuns_Heartbeat</c>; null sends NULL.</summary>
    public static SqlParameter[] HeartbeatArgs(long? runId, byte[]? lease) =>
        [DatasetTestKit.BigInt("@TrainingRunId", runId), DatasetTestKit.Binary("@LeaseToken", lease)];

    /// <summary>A valid completion of a run with the given test counts: every defect found, one OK image rejected if there is one.</summary>
    internal static CompletedTraining Completed(long runId, TrainingSetCounts counts)
    {
        var falsePositives = counts.TestOk > 0 ? 1 : 0;
        return new CompletedTraining(
            runId,
            counts.TestDefect,
            0,
            falsePositives,
            counts.TestOk - falsePositives,
            9500,
            new ModelFileRecord(RandomNumberGenerator.GetBytes(32), 1_000),
            new ModelFileRecord(RandomNumberGenerator.GetBytes(32), 2_000),
            new ModelFileRecord(RandomNumberGenerator.GetBytes(32), 3_000),
            new ModelFileRecord(RandomNumberGenerator.GetBytes(32), 4_000),
            60_000,
            "0.6.0",
            """{"schema":1,"metrics":{}}""");
    }

    /// <summary>Starts and completes a run; both must be accepted.</summary>
    internal async Task<(StartTrainingRecord Run, CompleteTrainingRecord Model)> TrainAsync(byte[] token, int projectId)
    {
        var run = await StartAsync(token, projectId);
        var model = await Repository.CompleteTrainingRunAsync(token, Completed(run.TrainingRunId!.Value, run.Counts!), CancellationToken.None);
        Assert.Equal(DatasetDbStatus.Done, model.Status);
        return (run, model);
    }

    /// <summary>
    /// With the current stamp, a start is refused with 5 and writes nothing, and the running
    /// run, if any, is not abandoned. (5 also when that run is live: the gate is checked first.)
    /// </summary>
    public async Task AssertGateClosedAsync(byte[] token, int projectId)
    {
        var before = await SnapshotAsync();
        var refused = await Repository.StartTrainingRunAsync(token, Run(projectId, await StampAsync(token, projectId)), NewLease(), CancellationToken.None);
        Assert.Equal(DatasetDbStatus.Conflict, refused.Status);
        Assert.Null(refused.TrainingRunId);
        Assert.Null(refused.EvaluationVerdict);
        Assert.Null(refused.Counts);
        Assert.Empty(refused.AbandonedModelKeys);
        Assert.Equal(before, await SnapshotAsync());
    }

    /// <summary>Parameters of the right types and shapes for each procedure, with the given token.</summary>
    public static SqlParameter[] WellFormedParameters(string procedure, byte[]? token, int projectId = int.MaxValue, long runId = long.MaxValue, long modelId = long.MaxValue, byte[]? stamp = null) => procedure switch
    {
        "app.usp_TrainingRuns_Start" => new StartArgs(token, projectId, stamp ?? RandomNumberGenerator.GetBytes(32)).ToParameters(),
        "app.usp_TrainingRuns_Finish" =>
        [
            DatasetTestKit.Token(token), DatasetTestKit.BigInt("@TrainingRunId", runId), DatasetTestKit.VarChar("@State", "failed"),
            DatasetTestKit.VarChar("@ErrorCode", "out_of_memory"), DatasetTestKit.Int("@DurationMs", 10),
        ],
        "app.usp_TrainingRuns_Complete" => new CompleteArgs(token, runId).ToParameters(),
        "app.usp_TrainingRuns_List" or "app.usp_Models_List" => [DatasetTestKit.Token(token), DatasetTestKit.Int("@ProjectId", projectId)],
        "app.usp_Models_Get" or "app.usp_Models_SetChampion" => [DatasetTestKit.Token(token), DatasetTestKit.BigInt("@ModelId", modelId)],
        _ => throw new ArgumentOutOfRangeException(nameof(procedure), procedure, "Unknown procedure."),
    };

    // ----- Inspection as the server administrator -----

    private static readonly string[] SnapshotTables = ["dbo.Projects", "dbo.DatasetEvaluations", "dbo.TrainingRuns", "dbo.Models"];

    /// <summary>Every row of the project, evaluation, run and model tables, as JSON: equal snapshots mean nothing was written there.</summary>
    public async Task<string> SnapshotAsync()
    {
        var parts = new List<string>();
        foreach (var table in SnapshotTables)
        {
            // Table names come from the fixed list above.
            parts.Add(await ScalarAsAdminAsync<string>($"SELECT ISNULL((SELECT * FROM {table} ORDER BY 1 FOR JSON PATH, INCLUDE_NULL_VALUES), N'[]');"));
        }

        return string.Join("\n", parts);
    }

    public Task<T> ScalarAsAdminAsync<T>(string sql, params SqlParameter[] parameters) => Dataset.ScalarAsAdminAsync<T>(sql, parameters);

    public Task<int> CountRunsAsync(int projectId) =>
        ScalarAsAdminAsync<int>("SELECT COUNT(*) FROM dbo.TrainingRuns WHERE ProjectId = @ProjectId;", DatasetTestKit.Int("@ProjectId", projectId));

    public Task<int> CountModelsAsync(int projectId) =>
        ScalarAsAdminAsync<int>("SELECT COUNT(*) FROM dbo.Models WHERE ProjectId = @ProjectId;", DatasetTestKit.Int("@ProjectId", projectId));

    public Task<Guid> ModelKeyAsync(long modelId) =>
        ScalarAsAdminAsync<Guid>("SELECT ModelKey FROM dbo.Models WHERE ModelId = @Id;", DatasetTestKit.BigInt("@Id", modelId));

    public Task<DateTime> ModelUpdatedAtAsync(long modelId) =>
        ScalarAsAdminAsync<DateTime>("SELECT UpdatedAt FROM dbo.Models WHERE ModelId = @Id;", DatasetTestKit.BigInt("@Id", modelId));

    /// <summary>When the lease of a run was last renewed; null for a run without a lease.</summary>
    public async Task<DateTime?> HeartbeatAtAsync(long runId) => (DateTime?)(await RunAsAdminAsync(runId))["HeartbeatAt"];

    /// <summary>The state of a run as stored.</summary>
    public async Task<string> RunStateAsync(long runId) => (string)(await RunAsAdminAsync(runId))["State"]!;

    /// <summary>The stored row of a run, by column name.</summary>
    public async Task<IReadOnlyDictionary<string, object?>> RunAsAdminAsync(long runId)
    {
        var connection = new SqlConnection(Dataset.AdminConnectionString);
        await using (connection.ConfigureAwait(false))
        {
            await connection.OpenAsync();
            using var command = new SqlCommand("SELECT * FROM dbo.TrainingRuns WHERE TrainingRunId = @Id;", connection);
            command.Parameters.Add(DatasetTestKit.BigInt("@Id", runId));
            using var reader = await command.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync(), "The run does not exist.");
            var row = new Dictionary<string, object?>(StringComparer.Ordinal);
            for (var i = 0; i < reader.FieldCount; i++)
            {
                row[reader.GetName(i)] = reader.IsDBNull(i) ? null : reader.GetValue(i);
            }

            return row;
        }
    }
}
