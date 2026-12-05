using System.Collections.Concurrent;
using System.Data;
using System.Globalization;
using System.Security.Cryptography;
using Licenta.Core.Auth;
using Licenta.Core.Data;
using Licenta.Core.Dataset;
using Microsoft.Data.SqlClient;
using Xunit.Abstractions;

namespace Licenta.Tests.Integration;

/// <summary>
/// Attacks on migration 005: authorization, privileges, the constraints that hold whoever
/// writes, races between starts, completions, champion changes and dataset changes, and
/// secrets in plans. Races call the procedures directly, as the low-privilege login: the
/// repository retries a deadlock once, which would hide exactly what these tests look for.
/// </summary>
[Collection(SqlServerTests.Name)]
public sealed class TrainingHardeningIntegrationTests(SharedDatabaseFixture fixture, ITestOutputHelper output)
{
    private const string AdminPassword = "training admin pass 1";

    private const string Start = "app.usp_TrainingRuns_Start";
    private const string Complete = "app.usp_TrainingRuns_Complete";
    private const string SetChampion = "app.usp_Models_SetChampion";

    private TrainingTestKit Kit { get; } = new(fixture.Database);

    private ITrainingRepository Repo => Kit.Repository;

    private SqlTestDatabase Db => fixture.Database;

    private static CancellationToken None => CancellationToken.None;

    // ----- Authorization -----

    [SqlFact]
    public async Task Every_new_procedure_refuses_callers_without_a_valid_admin_session_and_writes_nothing()
    {
        var admin = await Kit.Dataset.AdminTokenAsync();
        var projectId = (await Kit.OpenProjectAsync(admin)).ProjectId;
        await Kit.TrainAsync(admin, projectId);
        var modelId = (await Kit.TrainAsync(admin, projectId)).Model.ModelId!.Value;
        var runId = (await Kit.StartAsync(admin, projectId)).TrainingRunId!.Value;
        var stamp = await Kit.StampAsync(admin, projectId);

        var (expiredName, expiredId) = await CreateAdminAsync();
        var expired = await Kit.Dataset.TokenAsync(expiredName, AdminPassword);
        await Db.ExpireSessionsByIdleAsync(expiredId);

        var (disabledName, disabledId) = await CreateAdminAsync();
        var disabled = await Kit.Dataset.TokenAsync(disabledName, AdminPassword);
        await Db.DeactivateUserAsync(disabledId);

        var callers = new (string Name, byte[]? Token)[]
        {
            ("no token", null),
            ("random token", RandomNumberGenerator.GetBytes(32)),
            ("operator", await Kit.Dataset.OperatorTokenAsync()),
            ("expired admin session", expired),
            ("disabled admin", disabled),
        };

        var before = await Kit.SnapshotAsync();
        var failures = new List<string>();
        foreach (var procedure in TrainingTestKit.Procedures)
        {
            foreach (var (name, token) in callers)
            {
                // Valid in every other respect: the current stamp, a running run, an existing model.
                var sets = await Db.CallAsAppAllAsync(procedure, TrainingTestKit.WellFormedParameters(procedure, token, projectId, runId, modelId, stamp));
                if (sets.Count != 1 || sets[0].Count != 1 || (byte)sets[0][0]["Status"]! != 1
                    || sets[0][0].Where(c => c.Key != "Status").Any(c => c.Value is not null))
                {
                    failures.Add($"{procedure}, {name}: {sets.Count} result sets, first {string.Join(";", sets[0].Select(r => string.Join(",", r.Select(c => $"{c.Key}={c.Value}"))))}");
                }
            }
        }

        Assert.Empty(failures);
        Assert.Equal(before, await Kit.SnapshotAsync());

        // Through the repository too: a refusal is a status, never an exception.
        var op = callers[2].Token!;
        Assert.Equal(DatasetDbStatus.Unauthorized, (await Repo.StartTrainingRunAsync(op, TrainingTestKit.Run(projectId, stamp), new byte[32], None)).Status);
        Assert.Equal(DatasetDbStatus.Unauthorized, await Repo.FinishTrainingRunAsync(expired, runId, TrainingRunDbState.Cancelled, null, 1, None));
        Assert.Equal(DatasetDbStatus.Unauthorized, (await Repo.CompleteTrainingRunAsync(disabled, TrainingTestKit.Completed(runId, TrainingTestKit.TrainableCounts), None)).Status);
        Assert.Equal(DatasetDbStatus.Unauthorized, (await Repo.ListTrainingRunsAsync(op, projectId, None)).Status);
        Assert.Equal(DatasetDbStatus.Unauthorized, (await Repo.ListModelsAsync(op, projectId, None)).Status);
        Assert.Equal(DatasetDbStatus.Unauthorized, (await Repo.GetModelAsync(op, modelId, None)).Status);
        Assert.Equal(DatasetDbStatus.Unauthorized, (await Repo.SetChampionAsync(op, modelId, None)).Status);
        Assert.Equal(before, await Kit.SnapshotAsync());

        // Sanity: the same parameters with the admin's token do go through. Finish and Complete
        // each get a run of their own (a start abandons the one before).
        foreach (var procedure in TrainingTestKit.Procedures)
        {
            var running = procedure is "app.usp_TrainingRuns_Finish" or Complete ? (await Kit.StartAsync(admin, projectId)).TrainingRunId!.Value : runId;
            var current = await Kit.StampAsync(admin, projectId);
            Assert.Equal((byte)0, await Kit.Dataset.StatusAsync(procedure, TrainingTestKit.WellFormedParameters(procedure, admin, projectId, running, modelId, current)));
        }

        SessionContext.Zero(admin);
    }

    // ----- Privileges -----

    [SqlFact]
    public async Task Application_login_cannot_reach_the_training_tables_directly()
    {
        string[] statements =
        [
            "SELECT TOP (1) * FROM dbo.TrainingRuns;",
            "SELECT COUNT(*) FROM dbo.TrainingRuns;",
            "DELETE FROM dbo.TrainingRuns;",
            "UPDATE dbo.TrainingRuns SET State = 'succeeded';",
            "INSERT INTO dbo.TrainingRuns (ProjectId, State, ModelKey, DatasetStamp, EvaluationId, EvaluationVerdict, EvaluationWarningCount, Seed, MaxMissRatePermille, TrainOkCount, TrainDefectCount, TestOkCount, TestDefectCount, StartedByUserId, StartedAt) VALUES (1, 'running', NEWID(), 0x01, 1, 'green', 0, 0, 0, 0, 0, 0, 0, 1, SYSUTCDATETIME());",
            "SELECT TOP (1) * FROM dbo.Models;",
            "SELECT Report FROM dbo.Models;",
            "DELETE FROM dbo.Models;",
            "UPDATE dbo.Models SET State = 'champion';",
        ];

        var failures = new List<string>();
        var connection = new SqlConnection(Db.AppConnectionString);
        await using (connection.ConfigureAwait(false))
        {
            await connection.OpenAsync();
            foreach (var sql in statements)
            {
                using var command = new SqlCommand(sql, connection);
                try
                {
                    await command.ExecuteNonQueryAsync();
                    failures.Add($"allowed: {sql}");
                }
                catch (SqlException ex) when (ex.Number == 229)
                {
                    // The permission was denied: expected.
                }
                catch (SqlException ex)
                {
                    failures.Add($"error {ex.Number} instead of 229: {sql}");
                }
            }
        }

        Assert.Empty(failures);
    }

    // ----- Constraints hold for any writer -----

    [SqlFact]
    public async Task Constraints_hold_even_for_a_writer_that_bypasses_the_procedures()
    {
        var token = await Kit.Dataset.AdminTokenAsync();
        var projectId = (await Kit.OpenProjectAsync(token)).ProjectId;
        var (championRun, _) = await Kit.TrainAsync(token, projectId);
        var (challengerRun, _) = await Kit.TrainAsync(token, projectId);
        var running = (await Kit.StartAsync(token, projectId)).TrainingRunId!.Value;
        var championRunId = championRun.TrainingRunId!.Value;
        var challengerRunId = challengerRun.TrainingRunId!.Value;

        // Each statement must be refused by the named index or constraint.
        var cases = new (string Name, string Sql, long? RunId)[]
        {
            // A second running run, champion, challenger.
            ("UQ_TrainingRuns_Running", InsertRun("'running'", "NULL", "NULL", "NULL", "NULL"), null),
            ("UQ_Models_Champion", "UPDATE dbo.Models SET State = 'champion' WHERE TrainingRunId = @RunId;", challengerRunId),
            ("UQ_Models_Challenger", "UPDATE dbo.Models SET State = 'challenger' WHERE TrainingRunId = @RunId;", championRunId),

            // The run's own rules.
            // An unknown state also breaks the state-dependent checks; SQL Server names whichever it evaluates first.
            ("CK_TrainingRuns_State|CK_TrainingRuns_Finished|CK_TrainingRuns_Duration", InsertRun("'Running'", "NULL", "NULL", "NULL", "NULL"), null),
            ("CK_TrainingRuns_State", "UPDATE dbo.TrainingRuns SET State = 'running ' WHERE TrainingRunId = @RunId;", running),
            ("CK_TrainingRuns_State", InsertRun("'failed '", "SYSUTCDATETIME()", "1", "'oom'", "NULL"), null),
            ("CK_TrainingRuns_Finished", InsertRun("'failed'", "NULL", "1", "'oom'", "NULL"), null),
            ("CK_TrainingRuns_Finished", "UPDATE dbo.TrainingRuns SET FinishedAt = SYSUTCDATETIME() WHERE TrainingRunId = @RunId;", running),
            ("CK_TrainingRuns_Duration", InsertRun("'cancelled'", "SYSUTCDATETIME()", "NULL", "NULL", "NULL"), null),
            ("CK_TrainingRuns_Duration", InsertRun("'abandoned'", "SYSUTCDATETIME()", "5", "NULL", "NULL"), null),
            ("CK_TrainingRuns_ErrorCode", InsertRun("'failed'", "SYSUTCDATETIME()", "1", "NULL", "NULL"), null),
            ("CK_TrainingRuns_ErrorCode", InsertRun("'cancelled'", "SYSUTCDATETIME()", "1", "'user'", "NULL"), null),
            ("CK_TrainingRuns_ErrorCodeFormat", InsertRun("'failed'", "SYSUTCDATETIME()", "1", "'Out_of_memory'", "NULL"), null),
            ("CK_TrainingRuns_ErrorCodeFormat", InsertRun("'failed'", "SYSUTCDATETIME()", "1", "'out of memory'", "NULL"), null),
            ("CK_TrainingRuns_ErrorCodeFormat", InsertRun("'failed'", "SYSUTCDATETIME()", "1", "''", "NULL"), null),
            ("CK_TrainingRuns_EngineVersion", InsertRun("'succeeded'", "SYSUTCDATETIME()", "1", "NULL", "NULL"), null),
            ("CK_TrainingRuns_EngineVersion", InsertRun("'failed'", "SYSUTCDATETIME()", "1", "'oom'", "'0.6.0'"), null),
            ("CK_TrainingRuns_EngineVersionFormat", InsertRun("'succeeded'", "SYSUTCDATETIME()", "1", "NULL", "'0.6 0'"), null),
            ("CK_TrainingRuns_EvaluationVerdict", "UPDATE dbo.TrainingRuns SET EvaluationVerdict = 'red' WHERE TrainingRunId = @RunId;", running),
            ("CK_TrainingRuns_MaxMissRatePermille", "UPDATE dbo.TrainingRuns SET MaxMissRatePermille = 201 WHERE TrainingRunId = @RunId;", running),
            ("CK_TrainingRuns_Seed", "UPDATE dbo.TrainingRuns SET Seed = -1 WHERE TrainingRunId = @RunId;", running),
            ("CK_TrainingRuns_ModelKey", "UPDATE dbo.TrainingRuns SET ModelKey = '00000000-0000-0000-0000-000000000000' WHERE TrainingRunId = @RunId;", running),

            // A model is tied to its run: project, key, stamp and test counts; the matrix covers the test set.
            ("FK_Models_TrainingRuns", "UPDATE dbo.Models SET TestOkCount = TestOkCount + 1, TrueNegatives = TrueNegatives + 1 WHERE TrainingRunId = @RunId;", championRunId),
            ("FK_Models_TrainingRuns", "UPDATE dbo.Models SET ModelKey = NEWID() WHERE TrainingRunId = @RunId;", championRunId),
            ("FK_Models_TrainingRuns", "UPDATE dbo.Models SET DatasetStamp = CAST(CRYPT_GEN_RANDOM(32) AS binary(32)) WHERE TrainingRunId = @RunId;", championRunId),
            ("FK_Models_TrainingRuns", "UPDATE dbo.Models SET TrainingRunId = (SELECT MAX(TrainingRunId) FROM dbo.TrainingRuns WHERE ProjectId = @ProjectId) WHERE TrainingRunId = @RunId;", championRunId),
            ("FK_Models_TrainingRuns", "UPDATE dbo.TrainingRuns SET TestDefectCount = TestDefectCount + 1 WHERE TrainingRunId = @RunId;", championRunId),
            ("FK_Models_TrainingRuns", "DELETE FROM dbo.TrainingRuns WHERE TrainingRunId = @RunId;", championRunId),
            ("CK_Models_Confusion", "UPDATE dbo.Models SET TruePositives = TruePositives + 1 WHERE TrainingRunId = @RunId;", championRunId),
            ("CK_Models_Confusion", "UPDATE dbo.Models SET FalsePositives = FalsePositives + 1, FalseNegatives = FalseNegatives + 1, TruePositives = TruePositives - 1 WHERE TrainingRunId = @RunId;", championRunId),
            ("CK_Models_State", "UPDATE dbo.Models SET State = 'Archived' WHERE TrainingRunId = @RunId;", championRunId),
            ("CK_Models_AurocPermyriad", "UPDATE dbo.Models SET AurocPermyriad = 10001 WHERE TrainingRunId = @RunId;", championRunId),
            ("CK_Models_PatchcoreSize", "UPDATE dbo.Models SET PatchcoreSize = 2147483649 WHERE TrainingRunId = @RunId;", championRunId),
            ("CK_Models_MetaSize", "UPDATE dbo.Models SET MetaSize = 0 WHERE TrainingRunId = @RunId;", championRunId),
            ("CK_Models_Report", "UPDATE dbo.Models SET Report = N'not json' WHERE TrainingRunId = @RunId;", championRunId),
            ("CK_Models_Version", "UPDATE dbo.Models SET Version = 0 WHERE TrainingRunId = @RunId;", championRunId),
            ("UQ_Models_Project_Version", "UPDATE dbo.Models SET Version = 1 WHERE TrainingRunId = @RunId;", challengerRunId),
        };

        var before = await Kit.SnapshotAsync();
        var failures = new List<string>();
        foreach (var (name, sql, runId) in cases)
        {
            try
            {
                await Kit.Dataset.ExecuteAsAdminAsync(sql, DatasetTestKit.Int("@ProjectId", projectId), DatasetTestKit.BigInt("@RunId", runId));
                failures.Add($"accepted: {sql}");
            }
            catch (SqlException ex) when (ex.Number is 547 or 2601 or 2627 && name.Split('|').Any(n => ex.Message.Contains(n, StringComparison.Ordinal)))
            {
                // Refused by the expected constraint.
            }
            catch (SqlException ex)
            {
                failures.Add($"{name}: error {ex.Number} {ex.Message}");
            }
        }

        Assert.Empty(failures);
        Assert.Equal(before, await Kit.SnapshotAsync());

        string InsertRun(string state, string finishedAt, string duration, string errorCode, string engineVersion) =>
            $"""
            INSERT INTO dbo.TrainingRuns (ProjectId, State, ModelKey, DatasetStamp, EvaluationId, EvaluationVerdict, EvaluationWarningCount,
                                          Seed, MaxMissRatePermille, TrainOkCount, TrainDefectCount, TestOkCount, TestDefectCount,
                                          StartedByUserId, StartedAt, FinishedAt, DurationMs, ErrorCode, EngineVersion)
            VALUES (@ProjectId, {state}, NEWID(), CAST(CRYPT_GEN_RANDOM(32) AS binary(32)), 1, 'green', 0,
                    0, 0, 0, 0, 0, 0, (SELECT MIN(UserId) FROM dbo.Users), SYSUTCDATETIME(), {finishedAt}, {duration}, {errorCode}, {engineVersion});
            """;
    }

    // ----- Races -----

    /// <summary>
    /// Several admins start on one project at once. Every start is accepted, exactly one run is
    /// left running, and every other run was abandoned by exactly one start, which returned its key.
    /// </summary>
    [SqlFact]
    public async Task Concurrent_starts_leave_one_running_run_and_return_each_abandoned_key_once()
    {
        const int rounds = 5;
        const int starters = 6;
        var token = await Kit.Dataset.AdminTokenAsync();
        var projectId = (await Kit.OpenProjectAsync(token)).ProjectId;
        var stamp = await Kit.StampAsync(token, projectId);
        var failures = new ConcurrentBag<string>();

        for (var round = 0; round < rounds; round++)
        {
            var roundNumber = round;
            var keys = Enumerable.Range(0, starters).Select(_ => Guid.NewGuid()).ToArray();
            var results = new ConcurrentBag<(byte Status, Guid[] Abandoned)>();
            await RaceAsync(failures, roundNumber, keys.Select<Guid, (string, Func<Task>)>(key => ($"start {key}", async () =>
            {
                var sets = await Db.CallAsAppAllAsync(Start, new StartArgs(token, projectId, stamp) { ModelKey = key }.ToParameters());
                results.Add(((byte)sets[0][0]["Status"]!, sets.Count > 1 ? sets[1].Select(r => (Guid)r["ModelKey"]!).ToArray() : []));
            })).ToArray());

            if (results.Any(r => r.Status != 0))
            {
                failures.Add($"round {round}: statuses {string.Join(",", results.Select(r => r.Status))}");
            }

            var states = await Kit.Dataset.RowsAsAdminAsync(
                "SELECT ModelKey, State FROM dbo.TrainingRuns WHERE ProjectId = @ProjectId AND ModelKey IN (SELECT value FROM OPENJSON(@Keys) WITH (value uniqueidentifier '$'));",
                DatasetTestKit.Int("@ProjectId", projectId),
                DatasetTestKit.NVarChar("@Keys", "[" + string.Join(",", keys.Select(k => $"\"{k}\"")) + "]"));
            var runningKeys = states.Where(s => (string)s[1]! == "running").Select(s => (Guid)s[0]!).ToList();
            var abandoned = results.SelectMany(r => r.Abandoned).Where(keys.Contains).ToList();
            if (states.Count != starters || runningKeys.Count != 1 || abandoned.Count != starters - 1 || abandoned.Distinct().Count() != starters - 1 || abandoned.Contains(runningKeys[0]))
            {
                failures.Add($"round {round}: {states.Count} runs, {runningKeys.Count} running, {abandoned.Count} abandoned keys returned");
            }
        }

        Report(failures);
        Assert.Empty(failures);
    }

    /// <summary>
    /// Completions, champion changes and starts on one project at once. Whatever the order, the
    /// project never has two champions, two challengers or two running runs, a run completes at
    /// most once, and a start abandons the running run exactly when the completion did not win.
    /// </summary>
    [SqlFact]
    public async Task Concurrent_completions_champion_changes_and_starts_keep_one_champion_and_one_challenger()
    {
        const int rounds = 15;
        var token = await Kit.Dataset.AdminTokenAsync();
        var projectId = (await Kit.OpenProjectAsync(token)).ProjectId;
        var stamp = await Kit.StampAsync(token, projectId);
        await Kit.TrainAsync(token, projectId);
        await Kit.TrainAsync(token, projectId);
        var failures = new ConcurrentBag<string>();
        int completedRounds = 0, abandonedRounds = 0;

        for (var round = 0; round < rounds; round++)
        {
            var roundNumber = round;
            var run = await Kit.StartAsync(token, projectId);
            var runId = run.TrainingRunId!.Value;
            var runKey = (Guid)(await Kit.RunAsAdminAsync(runId))["ModelKey"]!;
            var models = (await Repo.ListModelsAsync(token, projectId, None)).Models.Select(m => m.ModelId).ToArray();

            var completes = new ConcurrentBag<byte>();
            var champions = new ConcurrentBag<byte>();
            Guid[] abandoned = [];
            var startKey = Guid.NewGuid();
            var racers = new List<(string, Func<Task>)>
            {
                ("complete 1", async () => completes.Add(await Kit.Dataset.StatusAsync(Complete, new CompleteArgs(token, runId).ToParameters()))),
                ("complete 2", async () => completes.Add(await Kit.Dataset.StatusAsync(Complete, new CompleteArgs(token, runId).ToParameters()))),
                ("start", async () =>
                {
                    var sets = await Db.CallAsAppAllAsync(Start, new StartArgs(token, projectId, stamp) { ModelKey = startKey }.ToParameters());
                    if ((byte)sets[0][0]["Status"]! != 0)
                    {
                        failures.Add($"round {roundNumber}: start returned {sets[0][0]["Status"]}");
                    }

                    abandoned = sets.Count > 1 ? sets[1].Select(r => (Guid)r["ModelKey"]!).ToArray() : [];
                }),
            };
            racers.AddRange(models.Select<long, (string, Func<Task>)>(m => ($"champion {m}", async () =>
                champions.Add(await Kit.Dataset.StatusAsync(SetChampion, DatasetTestKit.Token(token), DatasetTestKit.BigInt("@ModelId", m))))));
            await RaceAsync(failures, roundNumber, racers.ToArray());

            // A champion change may meet a model pruned a moment before (4); nothing else.
            if (champions.Any(s => s is not (0 or 4)))
            {
                failures.Add($"round {round}: set champion returned {string.Join(",", champions)}");
            }

            var done = completes.Count(s => s == 0);
            if (completes.Any(s => s is not (0 or 5)) || done > 1)
            {
                failures.Add($"round {round}: completions returned {string.Join(",", completes)}");
            }

            // The completion won exactly when the start found nothing to abandon.
            if (done == 1 ? abandoned.Length != 0 : !abandoned.SequenceEqual([runKey]))
            {
                failures.Add($"round {round}: {done} completions, abandoned {string.Join(",", abandoned)}");
            }

            completedRounds += done;
            abandonedRounds += 1 - done;

            var counts = await Kit.Dataset.RowsAsAdminAsync(
                """
                SELECT (SELECT COUNT(*) FROM dbo.Models WHERE ProjectId = @ProjectId AND State = 'champion'),
                       (SELECT COUNT(*) FROM dbo.Models WHERE ProjectId = @ProjectId AND State = 'challenger'),
                       (SELECT COUNT(*) FROM dbo.Models WHERE ProjectId = @ProjectId AND State = 'archived'),
                       (SELECT COUNT(*) FROM dbo.TrainingRuns WHERE ProjectId = @ProjectId AND State = 'running'),
                       (SELECT COUNT(*) FROM dbo.Models WHERE TrainingRunId = @RunId);
                """,
                DatasetTestKit.Int("@ProjectId", projectId),
                DatasetTestKit.BigInt("@RunId", runId));
            var c = counts[0].Select(v => (int)v!).ToArray();
            if (c[0] != 1 || c[1] > 1 || c[2] > 3 || c[3] != 1 || c[4] != done)
            {
                failures.Add($"round {round}: champions {c[0]}, challengers {c[1]}, archived {c[2]}, running {c[3]}, models of the run {c[4]}");
            }

            // The run started in this round is closed before the next one starts its own.
            var next = await Kit.Dataset.ScalarAsAdminAsync<long>("SELECT TrainingRunId FROM dbo.TrainingRuns WHERE ModelKey = @Key;", DatasetTestKit.UniqueIdentifier("@Key", startKey));
            Assert.Equal(DatasetDbStatus.Done, await Repo.FinishTrainingRunAsync(token, next, TrainingRunDbState.Cancelled, null, 1, None));
        }

        output.WriteLine($"completed first in {completedRounds} rounds, abandoned first in {abandonedRounds}");
        Report(failures);
        Assert.Empty(failures);
    }

    /// <summary>Two projects start with one ModelKey at once: one run is created, the other start gets 2, never an error.</summary>
    [SqlFact]
    public async Task Concurrent_starts_with_one_model_key_in_two_projects_create_one_run()
    {
        const int rounds = 10;
        var token = await Kit.Dataset.AdminTokenAsync();
        var first = (await Kit.OpenProjectAsync(token)).ProjectId;
        var second = (await Kit.OpenProjectAsync(token)).ProjectId;
        var stamps = new[] { await Kit.StampAsync(token, first), await Kit.StampAsync(token, second) };
        var projects = new[] { first, second };
        var failures = new ConcurrentBag<string>();

        for (var round = 0; round < rounds; round++)
        {
            var key = Guid.NewGuid();
            var statuses = new ConcurrentBag<byte>();
            await RaceAsync(failures, round, Enumerable.Range(0, 2).Select<int, (string, Func<Task>)>(i => ($"project {i}", async () =>
                statuses.Add(await Kit.Dataset.StatusAsync(Start, new StartArgs(token, projects[i], stamps[i]) { ModelKey = key }.ToParameters())))).ToArray());

            if (statuses.Order().ToArray() is not [0, 2])
            {
                failures.Add($"round {round}: statuses {string.Join(",", statuses)}");
            }

            var stored = await Kit.Dataset.ScalarAsAdminAsync<int>("SELECT COUNT(*) FROM dbo.TrainingRuns WHERE ModelKey = @Key;", DatasetTestKit.UniqueIdentifier("@Key", key));
            if (stored != 1)
            {
                failures.Add($"round {round}: {stored} runs with the key");
            }
        }

        Report(failures);
        Assert.Empty(failures);
    }

    /// <summary>
    /// Two projects at once: starts in one while runs of the other are completed, with a third
    /// project changing its champion. The procedures of one project must not wait in a circle on
    /// rows of another (a start once scanned every project's runs and locked a key range of
    /// dbo.Models that another project's completion needed): no call may be a deadlock victim.
    /// </summary>
    [SqlFact]
    public async Task Starts_completions_and_champion_changes_of_different_projects_do_not_deadlock()
    {
        const int rounds = 40;
        var token = await Kit.Dataset.AdminTokenAsync();
        var starting = (await Kit.OpenProjectAsync(token)).ProjectId;
        var completing = (await Kit.OpenProjectAsync(token)).ProjectId;
        var switching = (await Kit.OpenProjectAsync(token)).ProjectId;
        var startingStamp = await Kit.StampAsync(token, starting);
        await Kit.TrainAsync(token, switching);
        await Kit.TrainAsync(token, switching);
        var failures = new ConcurrentBag<string>();

        for (var round = 0; round < rounds; round++)
        {
            var roundNumber = round;
            var runId = (await Kit.StartAsync(token, completing)).TrainingRunId!.Value;
            var challenger = (await Repo.ListModelsAsync(token, switching, None)).Models.Single(m => m.State == ModelDbState.Challenger).ModelId;
            var statuses = new ConcurrentBag<(string Call, byte Status)>();
            var racers = new List<(string, Func<Task>)>
            {
                ("complete", async () => statuses.Add(("complete", await Kit.Dataset.StatusAsync(Complete, new CompleteArgs(token, runId).ToParameters())))),
                ("champion", async () => statuses.Add(("champion", await Kit.Dataset.StatusAsync(
                    SetChampion, DatasetTestKit.Token(token), DatasetTestKit.BigInt("@ModelId", challenger))))),
            };
            racers.AddRange(Enumerable.Range(0, 3).Select<int, (string, Func<Task>)>(i => ($"start {i}", async () =>
                statuses.Add(("start", await Kit.Dataset.StatusAsync(Start, new StartArgs(token, starting, startingStamp) { ModelKey = Guid.NewGuid() }.ToParameters()))))));
            await RaceAsync(failures, roundNumber, racers.ToArray());

            if (statuses.Count != racers.Count || statuses.Any(s => s.Status != 0))
            {
                failures.Add($"round {round}: {string.Join(", ", statuses.Select(s => $"{s.Call} {s.Status}"))}");
            }

            // The third project gets a challenger again for the next round.
            await Kit.TrainAsync(token, switching);
        }

        Report(failures);
        Assert.Empty(failures);
    }

    /// <summary>
    /// Two projects that already keep the full 50 runs start at once, so every start also deletes
    /// its project's oldest run. A start once held a key range of the ModelKey index, which runs
    /// into rows of other projects: two such starts could each wait for a row the other was
    /// about to delete. No call may be a deadlock victim.
    /// </summary>
    [SqlFact]
    public async Task Starts_of_two_projects_that_prune_old_runs_do_not_deadlock()
    {
        const int rounds = 30;
        const int kept = 50;
        var token = await Kit.Dataset.AdminTokenAsync();
        var projects = new[] { (await Kit.OpenProjectAsync(token)).ProjectId, (await Kit.OpenProjectAsync(token)).ProjectId };
        var stamps = new[] { await Kit.StampAsync(token, projects[0]), await Kit.StampAsync(token, projects[1]) };

        // Interleaved, so that neighbours in the key index belong to different projects.
        for (var i = 0; i < kept + 2; i++)
        {
            await Kit.StartAsync(token, projects[0]);
            await Kit.StartAsync(token, projects[1]);
        }

        var failures = new ConcurrentBag<string>();
        for (var round = 0; round < rounds; round++)
        {
            var statuses = new ConcurrentBag<byte>();
            await RaceAsync(failures, round, Enumerable.Range(0, 4).Select<int, (string, Func<Task>)>(i => ($"project {i % 2}", async () =>
                statuses.Add(await Kit.Dataset.StatusAsync(Start, new StartArgs(token, projects[i % 2], stamps[i % 2]) { ModelKey = Guid.NewGuid() }.ToParameters())))).ToArray());

            if (statuses.Count != 4 || statuses.Any(status => status != 0))
            {
                failures.Add($"round {round}: statuses {string.Join(",", statuses)}");
            }
        }

        foreach (var project in projects)
        {
            var stored = await Kit.Dataset.ScalarAsAdminAsync<int>("SELECT COUNT(*) FROM dbo.TrainingRuns WHERE ProjectId = @ProjectId;", DatasetTestKit.Int("@ProjectId", project));
            if (stored != kept)
            {
                failures.Add($"project {project}: {stored} runs kept");
            }
        }

        Report(failures);
        Assert.Empty(failures);
    }

    /// <summary>
    /// Admins start training while another one keeps adding images and evaluating them again.
    /// Every run that was accepted must describe a state that existed when it was committed and
    /// that its evaluation described: the run's stamp is its evaluation's stamp and the stamp of
    /// the dataset with exactly the images it counted (rebuilt afterwards by removing the added
    /// images one by one, newest first). No call may fail (deadlock or otherwise).
    /// </summary>
    [SqlFact]
    public async Task Concurrent_starts_and_dataset_changes_never_start_a_run_on_an_unevaluated_state()
    {
        // The changer keeps changing the dataset until every starter is done (at least minAdds times),
        // so the starts overlap the changes even on a loaded machine.
        const int minAdds = 4;
        const int maxAdds = 60;
        const int starters = 4;
        const int startsPerStarter = 10;
        var token = await Kit.Dataset.AdminTokenAsync();
        var projectId = (await Kit.OpenProjectAsync(token)).ProjectId;
        var failures = new ConcurrentBag<string>();
        var statuses = new ConcurrentBag<byte>();
        var startersLeft = starters;
        var adds = 0;

        async Task<byte[]> StampDirectAsync() =>
            (byte[])(await Db.CallAsAppAsync("app.usp_DatasetEvaluations_GetStamp", DatasetTestKit.Token(token), DatasetTestKit.Int("@ProjectId", projectId)))!["DatasetStamp"]!;

        var racers = new List<(string, Func<Task>)>
        {
            ("changer", async () =>
            {
                while (adds < maxAdds && (adds < minAdds || Volatile.Read(ref startersLeft) > 0))
                {
                    adds++;
                    var added = await Kit.Dataset.StatusAsync("app.usp_Images_Add", new AddImageArgs(token, projectId) { Label = "ok", Split = "train" }.ToParameters());
                    var saved = await Kit.Dataset.StatusAsync(
                        "app.usp_DatasetEvaluations_Save",
                        new SaveArgs(token, projectId, await StampDirectAsync()) { Verdict = "green", Score = 95, ErrorCount = 0 }.ToParameters());
                    if (added != 0 || saved is not (0 or 5))
                    {
                        failures.Add($"add {added}, save {saved}");
                    }
                }
            }),
        };
        racers.AddRange(Enumerable.Range(0, starters).Select<int, (string, Func<Task>)>(s => ($"starter {s}", async () =>
        {
            for (var m = 0; m < startsPerStarter; m++)
            {
                statuses.Add(await Kit.Dataset.StatusAsync(Start, new StartArgs(token, projectId, await StampDirectAsync()).ToParameters()));
            }

            Interlocked.Decrement(ref startersLeft);
        })));
        await RaceAsync(failures, 0, racers.ToArray());

        if (statuses.Any(s => s is not (0 or 5)))
        {
            failures.Add($"statuses {string.Join(",", statuses)}");
        }

        var runs = await Kit.Dataset.RowsAsAdminAsync(
            """
            SELECT r.TrainingRunId, r.TrainOkCount, r.DatasetStamp, e.DatasetStamp, e.Verdict
            FROM dbo.TrainingRuns AS r
            LEFT JOIN dbo.DatasetEvaluations AS e ON e.EvaluationId = r.EvaluationId
            WHERE r.ProjectId = @ProjectId
            ORDER BY r.TrainingRunId;
            """,
            DatasetTestKit.Int("@ProjectId", projectId));
        if (runs.Count != statuses.Count(s => s == 0))
        {
            failures.Add($"{runs.Count} runs stored, {statuses.Count(s => s == 0)} reported");
        }

        // The stamp of every state the dataset went through, newest first.
        var stampByAdded = new Dictionary<int, string>();
        for (var count = adds; count >= 0; count--)
        {
            stampByAdded[count] = Convert.ToHexString((await Kit.Evaluation.StampAsAdminAsync(projectId))!);
            if (count > 0)
            {
                await Kit.Dataset.ExecuteAsAdminAsync(
                    "DELETE FROM dbo.Images WHERE ImageId = (SELECT MAX(ImageId) FROM dbo.Images WHERE ProjectId = @ProjectId);",
                    DatasetTestKit.Int("@ProjectId", projectId));
            }
        }

        foreach (var run in runs)
        {
            var runStamp = Convert.ToHexString((byte[])run[2]!);
            var added = (int)run[1]! - TrainingTestKit.TrainableCounts.TrainOk;
            if (run[3] is not byte[] evaluationStamp || Convert.ToHexString(evaluationStamp) != runStamp || (string)run[4]! == "red")
            {
                failures.Add($"run {run[0]}: its evaluation does not describe its state");
            }

            if (!stampByAdded.TryGetValue(added, out var expected) || expected != runStamp)
            {
                failures.Add($"run {run[0]}: the stamp is not the stamp of the state with {added} added images");
            }
        }

        output.WriteLine($"started {statuses.Count(s => s == 0)}, refused {statuses.Count(s => s == 5)}");
        Report(failures);
        Assert.Empty(failures);

        // The race was real: some starts met a closed gate, others did not.
        Assert.True(statuses.Any(s => s == 0), "No run was started.");
        Assert.True(statuses.Any(s => s == 5), "No start met a closed gate: the test did not exercise the race.");
    }

    // ----- Secrets never reach plans -----

    [SqlFact]
    public async Task Session_tokens_used_by_the_training_procedures_never_reach_query_store_or_cached_plans()
    {
        await using var database = await SqlTestDatabase.CreateAsync(workFactor: 10);
        await database.EnableQueryStoreAsync();
        using (var setup = database.CreateApp())
        {
            Assert.Equal(CreateUserStatus.Created, await setup.Auth.CreateFirstAdminAsync("Trq.Admin", "training qs admin pass 1"));
            Assert.Equal(LoginStatus.Success, (await setup.Auth.LoginAsync("Trq.Admin", "training qs admin pass 1")).Status);
            Assert.Equal(CreateUserStatus.Created, await setup.Auth.CreateUserAsync("Trq.Operator", "training qs operator pass", Role.Operator));
        }

        var kit = new TrainingTestKit(database);
        var repo = kit.Repository;
        var admin = await kit.Dataset.TokenAsync("Trq.Admin", "training qs admin pass 1");
        var op = await kit.Dataset.TokenAsync("Trq.Operator", "training qs operator pass");

        // Every procedure, with the success path and the refused paths.
        var projectId = (await kit.OpenProjectAsync(admin)).ProjectId;
        var stamp = await kit.StampAsync(admin, projectId);
        Assert.Equal(DatasetDbStatus.Conflict, (await repo.StartTrainingRunAsync(admin, TrainingTestKit.Run(projectId, RandomNumberGenerator.GetBytes(32)), new byte[32], None)).Status);
        Assert.Equal(DatasetDbStatus.InvalidInput, (await repo.StartTrainingRunAsync(admin, TrainingTestKit.Run(projectId, stamp) with { Seed = -1 }, new byte[32], None)).Status);
        var (_, champion) = await kit.TrainAsync(admin, projectId);
        var (_, challenger) = await kit.TrainAsync(admin, projectId);
        var failed = await kit.StartAsync(admin, projectId);
        Assert.Equal(DatasetDbStatus.InvalidInput, await repo.FinishTrainingRunAsync(admin, failed.TrainingRunId!.Value, TrainingRunDbState.Failed, null, 1, None));
        Assert.Equal(DatasetDbStatus.Done, await repo.FinishTrainingRunAsync(admin, failed.TrainingRunId!.Value, TrainingRunDbState.Failed, "oom", 1, None));
        Assert.Equal(DatasetDbStatus.Conflict, (await repo.CompleteTrainingRunAsync(admin, TrainingTestKit.Completed(failed.TrainingRunId!.Value, failed.Counts!), None)).Status);
        Assert.Equal(DatasetDbStatus.Done, (await repo.ListTrainingRunsAsync(admin, projectId, None)).Status);
        Assert.Equal(DatasetDbStatus.Done, (await repo.ListModelsAsync(admin, projectId, None)).Status);
        Assert.Equal(DatasetDbStatus.Done, (await repo.GetModelAsync(admin, champion.ModelId!.Value, None)).Status);
        Assert.Equal(DatasetDbStatus.Done, (await repo.SetChampionAsync(admin, challenger.ModelId!.Value, None)).Status);
        Assert.Equal(DatasetDbStatus.Done, (await repo.SetChampionAsync(admin, challenger.ModelId!.Value, None)).Status);
        var running = await kit.StartAsync(admin, projectId);
        Assert.Equal(DatasetDbStatus.Done, await kit.Dataset.Repository.SetProjectArchivedAsync(admin, projectId, true, None));
        Assert.Equal(DatasetDbStatus.Archived, (await repo.StartTrainingRunAsync(admin, TrainingTestKit.Run(projectId, stamp), new byte[32], None)).Status);
        Assert.Equal(DatasetDbStatus.Archived, await repo.FinishTrainingRunAsync(admin, running.TrainingRunId!.Value, TrainingRunDbState.Cancelled, null, 1, None));
        Assert.Equal(DatasetDbStatus.Archived, (await repo.CompleteTrainingRunAsync(admin, TrainingTestKit.Completed(running.TrainingRunId!.Value, running.Counts!), None)).Status);
        Assert.Equal(DatasetDbStatus.Archived, (await repo.SetChampionAsync(admin, champion.ModelId!.Value, None)).Status);
        foreach (var procedure in TrainingTestKit.Procedures)
        {
            await database.CallAsAppAllAsync(procedure, TrainingTestKit.WellFormedParameters(procedure, op, projectId, running.TrainingRunId!.Value, champion.ModelId!.Value, stamp));
        }

        await database.FlushQueryStoreAsync();

        // Sanity: each source is populated and searchable, so a zero below is meaningful.
        var table = await database.SearchPlansAsync("TrainingRuns");
        var procedureText = await database.SearchPlansAsync("usp_TrainingRuns_Start");
        output.WriteLine($"sanity: {table} / {procedureText}");
        Assert.True(table.QueryStorePlans > 0, "Query Store has no plan mentioning TrainingRuns.");
        Assert.True(table.QueryStoreTexts > 0, "Query Store has no query text mentioning TrainingRuns.");
        Assert.True(table.CachedPlans > 0, "The plan cache has no plan mentioning TrainingRuns.");
        Assert.True(procedureText.CachedSqlTexts > 0, "The plan cache has no SQL text for usp_TrainingRuns_Start.");

        var leaks = new List<string>();
        foreach (var (kind, token) in new[] { ("admin token", admin), ("operator token", op) })
        {
            var found = await database.SearchPlansAsync(Convert.ToHexString(token));
            if (found.Total > 0)
            {
                leaks.Add($"{kind} found: {found}");
            }
        }

        Assert.Empty(leaks);
        SessionContext.Zero(admin);
        SessionContext.Zero(op);
    }

    // ----- Helpers -----

    private async Task<(string Name, int Id)> CreateAdminAsync()
    {
        var name = "tradm." + Guid.NewGuid().ToString("N")[..12];
        using (var app = Db.CreateApp())
        {
            Assert.Equal(LoginStatus.Success, (await app.Auth.LoginAsync(SharedDatabaseFixture.AdminName, SharedDatabaseFixture.AdminPassword)).Status);
            Assert.Equal(CreateUserStatus.Created, await app.Auth.CreateUserAsync(name, AdminPassword, Role.Admin));
        }

        return (name, await Db.GetUserIdAsync(name));
    }

    /// <summary>Runs the racers at the same moment; a SQL error of any of them (a deadlock included) is a failure.</summary>
    private static async Task RaceAsync(ConcurrentBag<string> failures, int round, (string Name, Func<Task> Body)[] racers)
    {
        using var start = new SemaphoreSlim(0);
        var tasks = racers.Select(racer => Task.Run(async () =>
        {
            await start.WaitAsync();
            try
            {
                await racer.Body();
            }
            catch (SqlException ex)
            {
                failures.Add(string.Create(CultureInfo.InvariantCulture, $"round {round}, {racer.Name}: SQL error {ex.Number}"));
            }
        })).ToArray();

        start.Release(tasks.Length);
        await Task.WhenAll(tasks);
    }

    private void Report(ConcurrentBag<string> failures)
    {
        foreach (var failure in failures.Take(100))
        {
            output.WriteLine(failure);
        }
    }
}
