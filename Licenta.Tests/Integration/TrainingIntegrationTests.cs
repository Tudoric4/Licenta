using System.Data;
using System.Security.Cryptography;
using Licenta.Core.Auth;
using Licenta.Core.Data;
using Licenta.Core.Dataset;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;

namespace Licenta.Tests.Integration;

/// <summary>
/// Migration 005 (docs/antrenare.md, "Baza de date"): training runs, the training gate enforced
/// by the database, stored models, their versions, states and pruning, through
/// <see cref="ITrainingRepository"/> and directly as the low-privilege login.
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
        var started = await Repo.StartTrainingRunAsync(token, new NewTrainingRun(id, stamp, key, 1234, 15), new byte[32], None);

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

        // The stored row: the stamp of the state, the evaluation that opened the gate, the key.
        var stored = await Kit.RunAsAdminAsync(started.TrainingRunId!.Value);
        Assert.Equal(stamp, (byte[])stored["DatasetStamp"]!);
        Assert.Equal(evaluationId, stored["EvaluationId"]);
        Assert.Equal(key, stored["ModelKey"]);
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
        await Kit.EvaluateAsync(token, id, EvaluationDbVerdict.Red);
        await Kit.AssertGateClosedAsync(token, id);
        await Kit.EvaluateAsync(token, id, EvaluationDbVerdict.Yellow);
        await Kit.StartAsync(token, id);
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
            var refused = await Repo.StartTrainingRunAsync(token, TrainingTestKit.Run(id, stamp), new byte[32], None);
            Assert.True(refused.Status == DatasetDbStatus.Conflict, $"{name}: {refused.Status} with the old stamp");

            // The current stamp is not enough either: the evaluation is outdated.
            refused = await Repo.StartTrainingRunAsync(token, TrainingTestKit.Run(id, await Kit.StampAsync(token, id)), new byte[32], None);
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
            Assert.Equal(DatasetDbStatus.Conflict, (await Repo.StartTrainingRunAsync(token, TrainingTestKit.Run(id, stamp), new byte[32], None)).Status);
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
        Assert.Equal(DatasetDbStatus.NotFound, (await Repo.StartTrainingRunAsync(token, TrainingTestKit.Run(int.MaxValue, stamp), new byte[32], None)).Status);
        Assert.Equal(DatasetDbStatus.InvalidInput, (await Repo.StartTrainingRunAsync(token, invalid with { ProjectId = int.MaxValue }, new byte[32], None)).Status);

        // 6 before 5: archived, with an open gate and with a stale stamp alike.
        Assert.Equal(DatasetDbStatus.Done, await Dataset.SetProjectArchivedAsync(token, id, true, None));
        var before = await Kit.SnapshotAsync();
        Assert.Equal(DatasetDbStatus.Archived, (await Repo.StartTrainingRunAsync(token, TrainingTestKit.Run(id, stamp), new byte[32], None)).Status);
        Assert.Equal(DatasetDbStatus.Archived, (await Repo.StartTrainingRunAsync(token, TrainingTestKit.Run(id, RandomNumberGenerator.GetBytes(32)), new byte[32], None)).Status);
        Assert.Equal(DatasetDbStatus.InvalidInput, (await Repo.StartTrainingRunAsync(token, invalid, new byte[32], None)).Status);
        Assert.Equal(before, await Kit.SnapshotAsync());

        // Unarchived, it starts.
        Assert.Equal(DatasetDbStatus.Done, await Dataset.SetProjectArchivedAsync(token, id, false, None));
        Assert.Equal(DatasetDbStatus.Done, (await Repo.StartTrainingRunAsync(token, TrainingTestKit.Run(id, stamp), new byte[32], None)).Status);
    }

    [SqlFact]
    public async Task Start_refuses_invalid_input_and_reused_keys()
    {
        var token = await Kit.Dataset.AdminTokenAsync();
        var id = (await Kit.OpenProjectAsync(token)).ProjectId;
        var other = (await Kit.OpenProjectAsync(token)).ProjectId;
        var stamp = await Kit.StampAsync(token, id);

        // A key already used: by a running run, by a run that produced a model, in another project.
        var running = await Kit.StartAsync(token, other);
        var usedByRunning = (await Kit.RunAsAdminAsync(running.TrainingRunId!.Value))["ModelKey"] as Guid?;
        var (trained, _) = await Kit.TrainAsync(token, other);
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
            var result = await Repo.StartTrainingRunAsync(token, c.Run, new byte[32], None);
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
            new StartArgs(token, id, stamp) with { MaxMissRatePermille = null },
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

        // The limits are accepted.
        foreach (var run in new[] { good with { Seed = 0, MaxMissRatePermille = 0 }, good with { Seed = int.MaxValue, MaxMissRatePermille = 200 } })
        {
            var started = await Repo.StartTrainingRunAsync(token, run with { ModelKey = Guid.NewGuid() }, new byte[32], None);
            Assert.Equal(DatasetDbStatus.Done, started.Status);
        }

        var runs = (await Repo.ListTrainingRunsAsync(token, id, None)).Runs;
        Assert.Equal([(int.MaxValue, 200), (0, 0)], runs.Select(r => (r.Seed, r.MaxMissRatePermille)));
    }

    // ----- Abandoned runs -----

    [SqlFact]
    public async Task A_second_start_abandons_the_running_run_which_can_then_neither_finish_nor_complete()
    {
        var token = await Kit.Dataset.AdminTokenAsync();
        var id = (await Kit.OpenProjectAsync(token)).ProjectId;
        var stamp = await Kit.StampAsync(token, id);

        var firstKey = Guid.NewGuid();
        var first = await Repo.StartTrainingRunAsync(token, TrainingTestKit.Run(id, stamp, firstKey), new byte[32], None);
        Assert.Equal(DatasetDbStatus.Done, first.Status);
        Assert.Empty(first.AbandonedModelKeys);

        var second = await Repo.StartTrainingRunAsync(token, TrainingTestKit.Run(id, stamp), new byte[32], None);
        Assert.Equal(DatasetDbStatus.Done, second.Status);
        Assert.Equal([firstKey], second.AbandonedModelKeys);

        var runs = (await Repo.ListTrainingRunsAsync(token, id, None)).Runs;
        Assert.Equal([second.TrainingRunId!.Value, first.TrainingRunId!.Value], runs.Select(r => r.TrainingRunId));
        Assert.Equal([TrainingRunDbState.Running, TrainingRunDbState.Abandoned], runs.Select(r => r.State));
        Assert.NotNull(runs[1].FinishedAtUtc);
        Assert.Null(runs[1].DurationMs);

        // The abandoned run cannot be finished or completed, and nothing is written by trying.
        var firstId = first.TrainingRunId!.Value;
        var before = await Kit.SnapshotAsync();
        Assert.Equal(DatasetDbStatus.Conflict, await Repo.FinishTrainingRunAsync(token, firstId, TrainingRunDbState.Failed, "out_of_memory", 10, None));
        Assert.Equal(DatasetDbStatus.Conflict, await Repo.FinishTrainingRunAsync(token, firstId, TrainingRunDbState.Cancelled, null, 10, None));
        Assert.Equal(new CompleteTrainingRecord(DatasetDbStatus.Conflict, null, null, null, []), await Repo.CompleteTrainingRunAsync(token, TrainingTestKit.Completed(firstId, first.Counts!), None));
        Assert.Equal(before, await Kit.SnapshotAsync());

        // The running one can; a start after that abandons nothing.
        Assert.Equal(DatasetDbStatus.Done, await Repo.FinishTrainingRunAsync(token, second.TrainingRunId!.Value, TrainingRunDbState.Cancelled, null, 500, None));
        Assert.Empty((await Kit.StartAsync(token, id)).AbandonedModelKeys);

        // Another project's running run is not touched.
        var other = (await Kit.OpenProjectAsync(token)).ProjectId;
        var otherRun = await Kit.StartAsync(token, other);
        Assert.Single((await Kit.StartAsync(token, id)).AbandonedModelKeys);
        Assert.Equal(TrainingRunDbState.Running, Assert.Single((await Repo.ListTrainingRunsAsync(token, other, None)).Runs).State);
        Assert.Equal(DatasetDbStatus.Done, (await Repo.CompleteTrainingRunAsync(token, TrainingTestKit.Completed(otherRun.TrainingRunId!.Value, otherRun.Counts!), None)).Status);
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

        // Completed: 5, and twice the same never makes two models.
        Assert.Equal(DatasetDbStatus.Conflict, (await Repo.CompleteTrainingRunAsync(token, good, None)).Status);
        Assert.Equal(1, await Kit.CountModelsAsync(id));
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

        var started = new List<long>();
        for (var i = 0; i < 55; i++)
        {
            started.Add((await Kit.StartAsync(token, id)).TrainingRunId!.Value);
            Assert.Equal(Math.Min(i + 2, 50) + (i + 2 > 50 ? 1 : 0), await Kit.CountRunsAsync(id));
        }

        var runs = (await Repo.ListTrainingRunsAsync(token, id, None)).Runs;
        Assert.Equal(started.Skip(5).Reverse(), runs.Select(r => r.TrainingRunId));
        Assert.Equal(TrainingRunDbState.Running, runs[0].State);
        Assert.All(runs.Skip(1), r => Assert.Equal(TrainingRunDbState.Abandoned, r.State));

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
        await database.ApplyMigrationAsync(5);
        Assert.Equal(5, await kit.ScalarAsAdminAsync<int>("SELECT MAX(Version) FROM dbo.SchemaVersion;"));

        // The old data is intact, the evaluation saved under 4 opens the gate under 5.
        var evaluation = Assert.Single((await kit.Evaluation.Repository.ListEvaluationsAsync(token, project.ProjectId, CancellationToken.None)).Evaluations);
        Assert.Equal((evaluationId, true), (evaluation.EvaluationId, evaluation.IsCurrent));
        var started = await kit.StartAsync(token, project.ProjectId);
        Assert.Equal((EvaluationDbVerdict.Yellow, TrainingTestKit.TrainableCounts), (started.EvaluationVerdict, started.Counts));
        var completed = await kit.Repository.CompleteTrainingRunAsync(token, TrainingTestKit.Completed(started.TrainingRunId!.Value, started.Counts!), CancellationToken.None);
        Assert.Equal((DatasetDbStatus.Done, 1, ModelDbState.Champion), (completed.Status, completed.Version, completed.State));
        Assert.Equal(2, Assert.Single((await kit.Repository.ListTrainingRunsAsync(token, project.ProjectId, CancellationToken.None)).Runs).EvaluationWarningCount);
        Assert.Equal(DatasetDbStatus.Archived, (await kit.Repository.StartTrainingRunAsync(token, TrainingTestKit.Run(archived, await kit.StampAsync(token, archived)), new byte[32], CancellationToken.None)).Status);

        // The application reports the database as ready.
        using (var app = database.CreateApp())
        {
            Assert.Equal(new Core.App.DatabaseState(Core.App.DatabaseStatus.Ready, 5), await app.AppState.GetDatabaseStateAsync());
        }

        // Applying it again is refused, and changes nothing.
        var ex = await Assert.ThrowsAsync<SqlException>(() => database.ApplyMigrationAsync(5));
        Assert.Contains("already been applied", ex.Message, StringComparison.Ordinal);
        Assert.Equal(5, await kit.ScalarAsAdminAsync<int>("SELECT MAX(Version) FROM dbo.SchemaVersion;"));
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

/// <summary>Direct-call arguments of <c>app.usp_TrainingRuns_Start</c>; null sends NULL.</summary>
internal sealed record StartArgs(byte[]? SessionToken, int? ProjectId, byte[]? DatasetStamp)
{
    public Guid? ModelKey { get; init; } = Guid.NewGuid();

    public int? Seed { get; init; } = 42;

    public short? MaxMissRatePermille { get; init; } = 20;

    public SqlParameter[] ToParameters() =>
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
    /// <summary>The seven procedures of migration 005.</summary>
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

    /// <summary>Starts a run with the current stamp; it must be accepted.</summary>
    internal async Task<StartTrainingRecord> StartAsync(byte[] token, int projectId)
    {
        var started = await Repository.StartTrainingRunAsync(token, Run(projectId, await StampAsync(token, projectId)), new byte[32], CancellationToken.None);
        Assert.Equal(DatasetDbStatus.Done, started.Status);
        return started;
    }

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
    /// run, if any, is not abandoned.
    /// </summary>
    public async Task AssertGateClosedAsync(byte[] token, int projectId)
    {
        var before = await SnapshotAsync();
        var refused = await Repository.StartTrainingRunAsync(token, Run(projectId, await StampAsync(token, projectId)), new byte[32], CancellationToken.None);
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
