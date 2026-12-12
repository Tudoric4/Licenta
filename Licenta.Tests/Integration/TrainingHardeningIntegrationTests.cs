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
/// Attacks on migrations 005 and 006: authorization, privileges, the constraints that hold
/// whoever writes, the heartbeat that needs no session, races between starts, heartbeats,
/// completions, champion changes and dataset changes, and secrets in plans. Races call the
/// procedures directly, as the low-privilege login: the repository retries a deadlock once,
/// which would hide exactly what these tests look for.
/// </summary>
[Collection(SqlServerTests.Name)]
public sealed class TrainingHardeningIntegrationTests(SharedDatabaseFixture fixture, ITestOutputHelper output)
{
    private const string AdminPassword = "training admin pass 1";

    private const int InsideTransaction = 50002;

    private const string Start = "app.usp_TrainingRuns_Start";
    private const string Finish = "app.usp_TrainingRuns_Finish";
    private const string Complete = "app.usp_TrainingRuns_Complete";
    private const string List = "app.usp_TrainingRuns_List";
    private const string SetChampion = "app.usp_Models_SetChampion";
    private const string Heartbeat = TrainingTestKit.Heartbeat;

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
        Assert.Equal(DatasetDbStatus.Unauthorized, (await Repo.StartTrainingRunAsync(op, TrainingTestKit.Run(projectId, stamp), TrainingTestKit.NewLease(), None)).Status);
        Assert.Equal(DatasetDbStatus.Unauthorized, await Repo.FinishTrainingRunAsync(expired, runId, TrainingRunDbState.Cancelled, null, 1, None));
        Assert.Equal(DatasetDbStatus.Unauthorized, (await Repo.CompleteTrainingRunAsync(disabled, TrainingTestKit.Completed(runId, TrainingTestKit.TrainableCounts), None)).Status);
        Assert.Equal(DatasetDbStatus.Unauthorized, (await Repo.ListTrainingRunsAsync(op, projectId, None)).Status);
        Assert.Equal(DatasetDbStatus.Unauthorized, (await Repo.ListModelsAsync(op, projectId, None)).Status);
        Assert.Equal(DatasetDbStatus.Unauthorized, (await Repo.GetModelAsync(op, modelId, None)).Status);
        Assert.Equal(DatasetDbStatus.Unauthorized, (await Repo.SetChampionAsync(op, modelId, None)).Status);
        Assert.Equal(before, await Kit.SnapshotAsync());

        // Sanity: the same parameters with the admin's token do go through. Finish and Complete
        // each get a run of their own, and a start goes through only over a stale lease.
        foreach (var procedure in TrainingTestKit.Procedures)
        {
            await Kit.AgeRunningLeaseAsync(projectId);
            var running = procedure is Finish or Complete ? (await Kit.StartAsync(admin, projectId)).TrainingRunId!.Value : runId;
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
            "SELECT LeaseHash FROM dbo.TrainingRuns;",
            "UPDATE dbo.TrainingRuns SET HeartbeatAt = SYSUTCDATETIME();",
            "UPDATE dbo.TrainingRuns SET LeaseHash = 0x00, HeartbeatAt = SYSUTCDATETIME() WHERE State = 'running';",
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

            // A lease is whole: a hash and the time of its last renewal, or neither.
            ("CK_TrainingRuns_Lease", "UPDATE dbo.TrainingRuns SET LeaseHash = NULL WHERE TrainingRunId = @RunId;", running),
            ("CK_TrainingRuns_Lease", "UPDATE dbo.TrainingRuns SET HeartbeatAt = NULL WHERE TrainingRunId = @RunId;", running),
            ("CK_TrainingRuns_Lease", "UPDATE dbo.TrainingRuns SET LeaseHash = NULL WHERE TrainingRunId = @RunId;", championRunId),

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

    // ----- The heartbeat: no session, and still nothing to hold on to -----

    /// <summary>
    /// The lease lasts only as long as the right of the account that started the run. A session
    /// that expired does not stop the renewals (a training outlives its session), and what
    /// happens to another administrator's account does not matter; but once the starter is
    /// deactivated, or is no longer an Admin, every heartbeat is refused like any other (5) and
    /// writes nothing, so the lease goes stale and another administrator's start closes the run.
    /// Without this, the application of a deactivated account could hold a project for ever.
    /// </summary>
    [SqlFact]
    public async Task Heartbeat_renews_only_while_the_account_that_started_the_run_is_an_active_admin()
    {
        var admin = await Kit.Dataset.AdminTokenAsync();
        var (starterName, starterId) = await CreateAdminAsync();
        var (_, bystanderId) = await CreateAdminAsync();
        var starter = await Kit.Dataset.TokenAsync(starterName, AdminPassword);
        var projectId = (await Kit.OpenProjectAsync(admin)).ProjectId;
        var lease = TrainingTestKit.NewLease();
        var runId = (await Kit.StartAsync(starter, projectId, lease)).TrainingRunId!.Value;
        Assert.Equal(starterId, (int)(await Kit.RunAsAdminAsync(runId))["StartedByUserId"]!);

        Task<DatasetDbStatus> BeatAsync() => Repo.HeartbeatTrainingRunAsync(runId, lease, None);
        async Task<DateTime> BeatAtAsync() => (DateTime)(await Kit.RunAsAdminAsync(runId))["HeartbeatAt"]!;
        Task<byte> SetActiveAsync(int userId, bool active) => Kit.Dataset.StatusAsync(
            "app.usp_Users_SetActive", DatasetTestKit.Token(admin), DatasetTestKit.Int("@UserId", userId), new SqlParameter("@IsActive", SqlDbType.Bit) { Value = active });
        Task SetRoleAsync(string role) => Kit.Dataset.ExecuteAsAdminAsync(
            "UPDATE dbo.Users SET Role = @Role WHERE UserId = @UserId;",
            new SqlParameter("@Role", SqlDbType.VarChar, 20) { Value = role }, DatasetTestKit.Int("@UserId", starterId));

        // Renewed, and the lease is as old as the test says before every step, so that a renewal shows.
        async Task AssertRenewsAsync()
        {
            await Kit.AgeLeaseAsync(runId, 30);
            var aged = await BeatAtAsync();
            Assert.Equal(DatasetDbStatus.Done, await BeatAsync());
            Assert.True(await BeatAtAsync() > aged.AddSeconds(20));
        }

        // Refused with the status of every other refusal, and nothing at all is written.
        async Task AssertRefusedAsync()
        {
            await Kit.AgeLeaseAsync(runId, 30);
            var before = await Kit.SnapshotAsync();
            Assert.Equal(DatasetDbStatus.Conflict, await BeatAsync());
            Assert.Equal(5, await Kit.Dataset.StatusAsync(Heartbeat, TrainingTestKit.HeartbeatArgs(runId, lease)));
            Assert.Equal(before, await Kit.SnapshotAsync());
        }

        await AssertRenewsAsync();

        // The starter's sessions are over: the starter can no longer close the run, the lease is still renewed.
        await Db.ExpireSessionsAbsoluteAsync(starterId);
        Assert.Equal(DatasetDbStatus.Unauthorized, await Repo.FinishTrainingRunAsync(starter, runId, TrainingRunDbState.Cancelled, null, 1, None));
        await AssertRenewsAsync();

        // Another administrator's account is not the starter's.
        Assert.Equal(0, await SetActiveAsync(bystanderId, false));
        await AssertRenewsAsync();

        // Deactivated through the application's own procedure: refused. Reactivated: renewed again.
        Assert.Equal(0, await SetActiveAsync(starterId, false));
        await AssertRefusedAsync();
        Assert.Equal(0, await SetActiveAsync(starterId, true));
        await AssertRenewsAsync();

        // No longer an Admin (no procedure changes a role, so through the administrator's
        // connection): refused. An Admin again: renewed again.
        await SetRoleAsync("Operator");
        await AssertRefusedAsync();
        await SetRoleAsync("Admin");
        await AssertRenewsAsync();

        // Deactivated for good. While the last renewal is recent the project is still in use;
        // once the lease time has passed, another administrator's start closes the run.
        Assert.Equal(0, await SetActiveAsync(starterId, false));
        Assert.Equal(DatasetDbStatus.Conflict, await BeatAsync());
        var stamp = await Kit.StampAsync(admin, projectId);
        Assert.Equal(DatasetDbStatus.InUse, (await Repo.StartTrainingRunAsync(admin, TrainingTestKit.Run(projectId, stamp), TrainingTestKit.NewLease(), None)).Status);
        await Kit.AgeLeaseAsync(runId, 75);
        Assert.Equal(DatasetDbStatus.Conflict, await BeatAsync());
        var next = await Repo.StartTrainingRunAsync(admin, TrainingTestKit.Run(projectId, stamp), TrainingTestKit.NewLease(), None);
        Assert.Equal(DatasetDbStatus.Done, next.Status);
        Assert.Single(next.AbandonedModelKeys);
        Assert.Equal("abandoned", await Kit.RunStateAsync(runId));
        Assert.Equal(DatasetDbStatus.Conflict, await BeatAsync());
    }

    /// <summary>
    /// The one procedure without a session is guarded like every other: it does not run inside a
    /// caller's transaction (so nobody can keep the lock on a run's row), it leaves none open,
    /// and it writes no audit row, whether it renews or refuses.
    /// </summary>
    [SqlFact]
    public async Task Heartbeat_refuses_to_run_inside_a_callers_transaction_leaves_none_open_and_writes_no_audit_row()
    {
        var token = await Kit.Dataset.AdminTokenAsync();
        var projectId = (await Kit.OpenProjectAsync(token)).ProjectId;
        var lease = TrainingTestKit.NewLease();
        var runId = (await Kit.StartAsync(token, projectId, lease)).TrainingRunId!.Value;
        await Kit.AgeLeaseAsync(runId, 30);
        var before = await Kit.SnapshotAsync();
        var audit = await Db.CountAuditRowsAsync();

        // Inside a transaction: refused, and the lease, although valid, is not renewed.
        var connection = new SqlConnection(Db.AppConnectionString);
        await using (connection.ConfigureAwait(false))
        {
            await connection.OpenAsync();
            var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
            await using (transaction.ConfigureAwait(false))
            {
                using var command = new SqlCommand(Heartbeat, connection, transaction) { CommandType = CommandType.StoredProcedure };
                command.Parameters.AddRange(TrainingTestKit.HeartbeatArgs(runId, lease));

                var ex = await Assert.ThrowsAsync<SqlException>(() => command.ExecuteNonQueryAsync());
                Assert.Equal(InsideTransaction, ex.Number);
            }
        }

        Assert.Equal(before, await Kit.SnapshotAsync());

        // With SET IMPLICIT_TRANSACTIONS ON its UPDATE would open a transaction that survives
        // the procedure and keeps the row locked: it renews, and no transaction is left open.
        connection = new SqlConnection(Db.AppConnectionString);
        await using (connection.ConfigureAwait(false))
        {
            await connection.OpenAsync();
            using (var set = new SqlCommand("SET IMPLICIT_TRANSACTIONS ON;", connection))
            {
                await set.ExecuteNonQueryAsync();
            }

            foreach (var (candidate, expected) in new[] { (lease, (byte)0), (TrainingTestKit.NewLease(), (byte)5) })
            {
                using var command = new SqlCommand(Heartbeat, connection) { CommandType = CommandType.StoredProcedure };
                command.Parameters.AddRange(TrainingTestKit.HeartbeatArgs(runId, candidate));
                Assert.Equal(expected, (byte)(await command.ExecuteScalarAsync())!);

                using var count = new SqlCommand("SELECT @@TRANCOUNT;", connection);
                Assert.Equal(0, (int)(await count.ExecuteScalarAsync())!);
            }
        }

        // The renewal is there, committed; another connection finishes the run without waiting.
        Assert.NotEqual(before, await Kit.SnapshotAsync());
        Assert.Equal(DatasetDbStatus.Done, await Repo.FinishTrainingRunAsync(token, runId, TrainingRunDbState.Cancelled, null, 1, None));

        // No audit row for a call nobody is signed in for, renewed or refused.
        Assert.Equal(audit, await Db.CountAuditRowsAsync());
    }

    // ----- Races -----

    /// <summary>
    /// Several admins start on one project at the same moment. One training per project at a
    /// time: at most one start is accepted and every other one is told the project is in use
    /// (7), with no error and no deadlock. The first round finds no run and the rounds after it
    /// find, in turn, the run of the round before with a stale lease (exactly one start is
    /// accepted; it closes that run and returns its key, once) or still live (every start is
    /// refused and nothing is written).
    /// </summary>
    [SqlFact]
    public async Task Concurrent_starts_on_one_project_start_one_run_and_refuse_every_other_start()
    {
        const int rounds = 9;
        const int starters = 6;
        var token = await Kit.Dataset.AdminTokenAsync();
        var projectId = (await Kit.OpenProjectAsync(token)).ProjectId;
        var stamp = await Kit.StampAsync(token, projectId);
        var failures = new ConcurrentBag<string>();
        Guid? runningKey = null;   // the run the rounds so far left running

        for (var round = 0; round < rounds; round++)
        {
            var roundNumber = round;
            var stale = round % 2 == 1;
            var live = round > 0 && !stale;
            if (stale)
            {
                await Kit.AgeRunningLeaseAsync(projectId);
            }

            var before = live ? await Kit.SnapshotAsync() : null;
            var runsBefore = await Kit.CountRunsAsync(projectId);
            var keys = Enumerable.Range(0, starters).Select(_ => Guid.NewGuid()).ToArray();
            var results = new ConcurrentBag<(Guid Key, byte Status, int Sets, Guid[] Abandoned)>();
            await RaceAsync(failures, roundNumber, keys.Select<Guid, (string, Func<Task>)>(key => ($"start {key}", async () =>
            {
                var sets = await Db.CallAsAppAllAsync(Start, new StartArgs(token, projectId, stamp) { ModelKey = key }.ToParameters());
                results.Add((key, (byte)sets[0][0]["Status"]!, sets.Count, sets.Count > 1 ? sets[1].Select(r => (Guid)r["ModelKey"]!).ToArray() : []));
            })).ToArray());

            // One accepted start, unless the run of the round before is live; every other one is 7,
            // with the status row alone.
            var accepted = results.Where(r => r.Status == 0).ToList();
            var refused = results.Where(r => r.Status == 7).ToList();
            var expectedAccepted = live ? 0 : 1;
            if (results.Count != starters || accepted.Count != expectedAccepted || refused.Count != starters - expectedAccepted || refused.Any(r => r.Sets != 1))
            {
                failures.Add($"round {round}: statuses {string.Join(",", results.Select(r => r.Status))}, result sets {string.Join(",", results.Select(r => r.Sets))}");
            }

            // The accepted start closed the stale run, if there was one, and returned its key.
            Guid[] expectedAbandoned = stale ? [runningKey!.Value] : [];
            if (accepted.Count == 1 && !accepted[0].Abandoned.SequenceEqual(expectedAbandoned))
            {
                failures.Add($"round {round}: abandoned {string.Join(",", accepted[0].Abandoned)}, expected {string.Join(",", expectedAbandoned)}");
            }

            // One running run: the accepted one, or the live one the round found. One new row at most.
            var states = await Kit.Dataset.RowsAsAdminAsync("SELECT ModelKey, State FROM dbo.TrainingRuns WHERE ProjectId = @ProjectId;", DatasetTestKit.Int("@ProjectId", projectId));
            var running = states.Where(s => (string)s[1]! == "running").Select(s => (Guid)s[0]!).ToList();
            var expectedRunning = accepted.Count == 1 ? accepted[0].Key : runningKey;
            if (states.Count != runsBefore + expectedAccepted || running.Count != 1 || running[0] != expectedRunning)
            {
                failures.Add($"round {round}: {states.Count} runs after {runsBefore}, running {string.Join(",", running)}, expected {expectedRunning}");
            }

            if (before is not null && before != await Kit.SnapshotAsync())
            {
                failures.Add($"round {round}: refused starts wrote something");
            }

            runningKey = running.Count == 1 ? running[0] : runningKey;
        }

        Report(failures);
        Assert.Empty(failures);
    }

    /// <summary>
    /// Completions, champion changes and a start on one project at once. Whatever the order, the
    /// project never has two champions, two challengers or two running runs, and a run completes
    /// at most once. While the run's lease is live (even rounds) the start never abandons it:
    /// the completion always wins, and the start is accepted only if it came after it. With a
    /// stale lease (odd rounds) the rule of 005 holds: the start is always accepted, and it
    /// abandons the run exactly when the completion did not win.
    /// </summary>
    [SqlFact]
    public async Task Concurrent_completions_champion_changes_and_starts_keep_one_champion_and_one_challenger()
    {
        const int rounds = 20;
        var token = await Kit.Dataset.AdminTokenAsync();
        var projectId = (await Kit.OpenProjectAsync(token)).ProjectId;
        var stamp = await Kit.StampAsync(token, projectId);
        await Kit.TrainAsync(token, projectId);
        await Kit.TrainAsync(token, projectId);
        var failures = new ConcurrentBag<string>();
        int startedAfter = 0, refusedBefore = 0, completedFirst = 0, abandonedFirst = 0;

        for (var round = 0; round < rounds; round++)
        {
            var roundNumber = round;
            var stale = round % 2 == 1;
            var run = await Kit.StartAsync(token, projectId);
            var runId = run.TrainingRunId!.Value;
            var runKey = (Guid)(await Kit.RunAsAdminAsync(runId))["ModelKey"]!;
            var models = (await Repo.ListModelsAsync(token, projectId, None)).Models.Select(m => m.ModelId).ToArray();
            if (stale)
            {
                await Kit.AgeLeaseAsync(runId);
            }

            var completes = new ConcurrentBag<byte>();
            var champions = new ConcurrentBag<byte>();
            byte startStatus = byte.MaxValue;
            Guid[] abandoned = [];
            var startKey = Guid.NewGuid();
            var racers = new List<(string, Func<Task>)>
            {
                ("complete 1", async () => completes.Add(await Kit.Dataset.StatusAsync(Complete, new CompleteArgs(token, runId).ToParameters()))),
                ("complete 2", async () => completes.Add(await Kit.Dataset.StatusAsync(Complete, new CompleteArgs(token, runId).ToParameters()))),
                ("start", async () =>
                {
                    var sets = await Db.CallAsAppAllAsync(Start, new StartArgs(token, projectId, stamp) { ModelKey = startKey }.ToParameters());
                    abandoned = sets.Count > 1 ? sets[1].Select(r => (Guid)r["ModelKey"]!).ToArray() : [];
                    startStatus = (byte)sets[0][0]["Status"]!;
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

            if (stale)
            {
                // The start is accepted either way; the completion won exactly when the start
                // found nothing to abandon.
                if (startStatus != 0 || (done == 1 ? abandoned.Length != 0 : !abandoned.SequenceEqual([runKey])))
                {
                    failures.Add($"round {round} (stale): start {startStatus}, {done} completions, abandoned {string.Join(",", abandoned)}");
                }

                completedFirst += done;
                abandonedFirst += 1 - done;
            }
            else
            {
                // A live run is never abandoned: it completes, and the start is accepted (it came
                // after the completion) or refused (it came before).
                if (done != 1 || startStatus is not (0 or 7) || abandoned.Length != 0)
                {
                    failures.Add($"round {round} (live): start {startStatus}, {done} completions, abandoned {string.Join(",", abandoned)}");
                }

                startedAfter += startStatus == 0 ? 1 : 0;
                refusedBefore += startStatus == 7 ? 1 : 0;
            }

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
            var expectedRunning = startStatus == 0 ? 1 : 0;
            if (c[0] != 1 || c[1] > 1 || c[2] > 3 || c[3] != expectedRunning || c[4] != done)
            {
                failures.Add($"round {round}: champions {c[0]}, challengers {c[1]}, archived {c[2]}, running {c[3]} (expected {expectedRunning}), models of the run {c[4]}");
            }

            // The run started in this round, if one was, is closed before the next one starts its own.
            if (startStatus == 0)
            {
                var next = await Kit.Dataset.ScalarAsAdminAsync<long>("SELECT TrainingRunId FROM dbo.TrainingRuns WHERE ModelKey = @Key;", DatasetTestKit.UniqueIdentifier("@Key", startKey));
                Assert.Equal(DatasetDbStatus.Done, await Repo.FinishTrainingRunAsync(token, next, TrainingRunDbState.Cancelled, null, 1, None));
            }
        }

        output.WriteLine($"live lease: start accepted after the completion in {startedAfter} rounds, refused before it in {refusedBefore}");
        output.WriteLine($"stale lease: completed first in {completedFirst} rounds, abandoned first in {abandonedFirst}");
        Report(failures);
        Assert.Empty(failures);
    }

    /// <summary>
    /// Migration 010: the application may send the registration of a result again while its first
    /// call is still being applied (the answer was lost, not the call). Six calls with the same
    /// result and two with another one race for each run. Whichever call is applied first makes
    /// the model; every call with that same result is answered with that one model (0, the same
    /// id, version and state), every other call with 5; the run has one model; the keys of
    /// pruned folders are returned once, by the call that pruned them; and nobody deadlocks.
    /// </summary>
    [SqlFact]
    public async Task Concurrent_completions_with_the_same_result_are_answered_with_one_model()
    {
        const int rounds = 12;
        var token = await Kit.Dataset.AdminTokenAsync();
        var projectId = (await Kit.OpenProjectAsync(token)).ProjectId;
        var failures = new ConcurrentBag<string>();
        int sameWon = 0, otherWon = 0;

        for (var round = 0; round < rounds; round++)
        {
            var run = await Kit.StartAsync(token, projectId);
            var runId = run.TrainingRunId!.Value;
            var same = TrainingTestKit.Completed(runId, run.Counts!);
            var other = TrainingTestKit.Completed(runId, run.Counts!);
            var answers = new ConcurrentBag<(bool Same, CompleteTrainingRecord Record)>();
            var racers = new List<(string, Func<Task>)>();
            for (var i = 0; i < 6; i++)
            {
                var duration = 1_000 + i;
                racers.Add(($"same {i}", async () => answers.Add((true, await Repo.CompleteTrainingRunAsync(token, same with { DurationMs = duration }, None)))));
            }

            for (var i = 0; i < 2; i++)
            {
                racers.Add(($"other {i}", async () => answers.Add((false, await Repo.CompleteTrainingRunAsync(token, other, None)))));
            }

            await RaceAsync(failures, round, racers.ToArray());

            var done = answers.Where(a => a.Record.Status == DatasetDbStatus.Done).ToList();
            var winnerIsSame = done.Count > 0 && done[0].Same;
            var expectedDone = winnerIsSame ? 6 : 2;
            if (answers.Any(a => a.Record.Status is not (DatasetDbStatus.Done or DatasetDbStatus.Conflict))
                || done.Count != expectedDone
                || done.Any(a => a.Same != winnerIsSame)
                || done.Select(a => (a.Record.ModelId, a.Record.Version, a.Record.State)).Distinct().Count() != 1)
            {
                failures.Add($"round {round}: {string.Join(", ", answers.Select(a => $"{(a.Same ? "same" : "other")}={a.Record.Status}/{a.Record.ModelId}"))}");
            }

            // From the fifth archived model on each new model prunes one: told by one call only.
            var removed = done.Sum(a => a.Record.RemovedModelKeys.Count);
            var archived = await Kit.Dataset.ScalarAsAdminAsync<int>("SELECT COUNT(*) FROM dbo.Models WHERE ProjectId = @Id AND State = 'archived';", DatasetTestKit.Int("@Id", projectId));
            var expectedRemoved = round >= 5 ? 1 : 0;
            if (removed != expectedRemoved || archived > 3)
            {
                failures.Add($"round {round}: {removed} removed keys returned (expected {expectedRemoved}), {archived} archived models");
            }

            var models = await Kit.Dataset.ScalarAsAdminAsync<int>("SELECT COUNT(*) FROM dbo.Models WHERE TrainingRunId = @Id;", DatasetTestKit.BigInt("@Id", runId));
            var state = await Kit.RunStateAsync(runId);
            var duration1 = (int)(await Kit.RunAsAdminAsync(runId))["DurationMs"]!;
            if (models != 1 || state != "succeeded" || (winnerIsSame ? duration1 is < 1_000 or > 1_005 : duration1 != other.DurationMs))
            {
                failures.Add($"round {round}: {models} models of the run, state {state}, duration {duration1}");
            }

            sameWon += winnerIsSame ? 1 : 0;
            otherWon += winnerIsSame ? 0 : 1;
        }

        // The Champion, the Challenger and three archived models: twelve runs made twelve models, no more.
        Assert.Equal(5, await Kit.CountModelsAsync(projectId));
        Assert.Equal(rounds, await Kit.Dataset.ScalarAsAdminAsync<int>("SELECT MAX(Version) FROM dbo.Models WHERE ProjectId = @Id;", DatasetTestKit.Int("@Id", projectId)));
        output.WriteLine($"the repeated result was applied first in {sameWon} rounds, the other one in {otherWon}");
        Report(failures);
        Assert.Empty(failures);
    }

    /// <summary>
    /// Heartbeats hammer a run while starts, the run's completion or finish and list calls work
    /// on the same project. The heartbeat takes no project lock: it must never be part of a
    /// deadlock (no call may fail, and the lists are read to their last row), and what it
    /// answers must agree with what happened to the run. Once a heartbeat was refused, no later one of the same caller is accepted; a run
    /// that some heartbeat renewed is not abandoned (it is closed by its owner); a run that a
    /// start abandoned was never renewed in that round. In odd rounds the lease is stale when
    /// the race begins, so the heartbeats and the starts race for the run itself; a heartbeat is
    /// much cheaper than a start and would win every time, so in half of those rounds the
    /// heartbeats begin a moment later and it is the run's own close that races the starts (or,
    /// in half of these, the close is late too: the owner was gone and comes back to a run that
    /// a start has abandoned).
    /// </summary>
    [SqlFact]
    public async Task Heartbeats_do_not_deadlock_with_starts_closes_and_lists_and_agree_with_what_happened_to_the_run()
    {
        const int rounds = 32;
        const int hammers = 4;
        const int beatsPerHammer = 20;
        const int listsPerLister = 10;
        const int headStartMs = 150;
        var token = await Kit.Dataset.AdminTokenAsync();
        var projectId = (await Kit.OpenProjectAsync(token)).ProjectId;
        var stamp = await Kit.StampAsync(token, projectId);
        await Kit.TrainAsync(token, projectId);
        var failures = new ConcurrentBag<string>();
        int keptWhenStale = 0, abandonedWhenStale = 0, abandonedBeforeAnyBeat = 0;

        for (var round = 0; round < rounds; round++)
        {
            var roundNumber = round;
            var stale = round % 2 == 1;
            var completes = round % 4 < 2;
            var startsGetAHeadStart = stale && round % 8 >= 4;
            var ownerIsLateToo = startsGetAHeadStart && round % 16 >= 8;

            // Closes whatever the round before left running, and starts this round's run.
            var lease = TrainingTestKit.NewLease();
            var runId = (await Kit.SupersedeAsync(token, projectId, lease)).TrainingRunId!.Value;
            var runKey = (Guid)(await Kit.RunAsAdminAsync(runId))["ModelKey"]!;
            if (stale)
            {
                await Kit.AgeLeaseAsync(runId);
            }

            var beats = new ConcurrentBag<byte[]>();
            var strangers = new ConcurrentBag<byte>();
            var starts = new ConcurrentBag<(byte Status, Guid[] Abandoned)>();
            var closes = new ConcurrentBag<byte>();
            var lists = new ConcurrentBag<byte>();
            var racers = new List<(string, Func<Task>)>();
            racers.AddRange(Enumerable.Range(0, hammers).Select<int, (string, Func<Task>)>(h => ($"heartbeat {h}", async () =>
            {
                if (startsGetAHeadStart)
                {
                    await Task.Delay(headStartMs);
                }

                var sequence = new byte[beatsPerHammer];
                for (var i = 0; i < sequence.Length; i++)
                {
                    sequence[i] = await Kit.Dataset.StatusAsync(Heartbeat, TrainingTestKit.HeartbeatArgs(runId, lease));
                }

                beats.Add(sequence);
            })));
            racers.Add(("heartbeat with a wrong token", async () =>
            {
                for (var i = 0; i < beatsPerHammer; i++)
                {
                    strangers.Add(await Kit.Dataset.StatusAsync(Heartbeat, TrainingTestKit.HeartbeatArgs(runId, TrainingTestKit.NewLease())));
                }
            }));
            racers.AddRange(Enumerable.Range(0, 2).Select<int, (string, Func<Task>)>(s => ($"start {s}", async () =>
            {
                var sets = await Db.CallAsAppAllAsync(Start, new StartArgs(token, projectId, stamp).ToParameters());
                starts.Add(((byte)sets[0][0]["Status"]!, sets.Count > 1 ? sets[1].Select(r => (Guid)r["ModelKey"]!).ToArray() : []));
            })));
            racers.Add((completes ? "complete" : "finish", async () =>
            {
                if (ownerIsLateToo)
                {
                    await Task.Delay(headStartMs);
                }

                closes.Add(completes
                    ? await Kit.Dataset.StatusAsync(Complete, new CompleteArgs(token, runId).ToParameters())
                    : await Kit.Dataset.StatusAsync(Finish, TrainingTestKit.WellFormedParameters(Finish, token, runId: runId)));
            }));
            // The lists are called directly too, and every result set is read to the end: a call
            // that stops at the status row never sees an error raised while the rows are read
            // (that is how a list that was a deadlock victim of a completion went unnoticed).
            racers.AddRange(Enumerable.Range(0, 2).Select<int, (string, Func<Task>)>(l => ($"list {l}", async () =>
            {
                for (var i = 0; i < listsPerLister; i++)
                {
                    var sets = await Db.CallAsAppAllAsync(List, DatasetTestKit.Token(token), DatasetTestKit.Int("@ProjectId", projectId));
                    var row = sets.Count == 2 ? sets[1].SingleOrDefault(r => (long)r["TrainingRunId"]! == runId) : null;

                    // The run of this round is listed; a model only on a succeeded run; live only
                    // while running, and always while it runs on a fresh lease.
                    var state = (string?)row?["State"];
                    var live = row is not null && (bool)row["IsLive"]!;
                    var wrong = (byte)sets[0][0]["Status"]! != 0 || row is null
                        || (row["ModelId"] is not null && state != "succeeded")
                        || (live && state != "running")
                        || (!stale && state == "running" && !live);
                    lists.Add(wrong ? byte.MaxValue : (byte)0);
                }
            })));
            await RaceAsync(failures, roundNumber, racers.ToArray());

            // A heartbeat renews (0) or finds no running run with its lease (5); after the first 5
            // of a caller, never 0 again. A wrong token is always 5. A list always answers, with
            // this round's run in it.
            var renewed = beats.Any(sequence => sequence.Contains((byte)0));
            if (beats.Count != hammers
                || beats.Any(sequence => sequence.Any(status => status is not (0 or 5)) || sequence.SkipWhile(status => status == 0).Any(status => status == 0))
                || strangers.Count != beatsPerHammer || strangers.Any(status => status != 5)
                || lists.Count != 2 * listsPerLister || lists.Any(status => status != 0))
            {
                failures.Add($"round {round}: heartbeats {string.Join(" ", beats.Select(s => string.Concat(s)))}, wrong token {string.Concat(strangers)}, lists {string.Concat(lists)}");
            }

            // One training at a time: at most one start is accepted, the others are 7. Only the
            // run of this round can be abandoned, only when its lease was stale, and only once.
            var abandoned = starts.SelectMany(s => s.Abandoned).ToList();
            var wasAbandoned = abandoned.Count == 1;
            var closed = closes.SingleOrDefault(byte.MaxValue);
            if (starts.Count != 2 || starts.Any(s => s.Status is not (0 or 7)) || starts.Count(s => s.Status == 0) > 1
                || abandoned.Count > 1 || abandoned.Any(key => key != runKey) || (wasAbandoned && !stale))
            {
                failures.Add($"round {round}: starts {string.Join(",", starts.Select(s => s.Status))}, abandoned {string.Join(",", abandoned)}");
            }

            // The run ended in exactly one way: closed by its owner (0) or abandoned by a start
            // (then its close is refused, 5). A run that was renewed is not the abandoned one.
            if (closed is not (0 or 5) || (closed == 0) == wasAbandoned || (wasAbandoned && renewed))
            {
                failures.Add($"round {round} ({(stale ? "stale" : "live")}): close {closed}, abandoned {wasAbandoned}, renewed {renewed}");
            }

            var state = await Kit.RunStateAsync(runId);
            var expectedState = wasAbandoned ? "abandoned" : completes ? "succeeded" : "failed";
            var runningNow = await Kit.ScalarAsAdminAsync<int>("SELECT COUNT(*) FROM dbo.TrainingRuns WHERE ProjectId = @ProjectId AND State = 'running';", DatasetTestKit.Int("@ProjectId", projectId));
            if (state != expectedState || runningNow != starts.Count(s => s.Status == 0))
            {
                failures.Add($"round {round}: the run is {state}, expected {expectedState}; {runningNow} running");
            }

            if (stale)
            {
                keptWhenStale += wasAbandoned ? 0 : 1;
                abandonedWhenStale += wasAbandoned ? 1 : 0;
                abandonedBeforeAnyBeat += wasAbandoned && startsGetAHeadStart ? 1 : 0;
            }
        }

        output.WriteLine($"stale lease: renewed or closed by its owner first in {keptWhenStale} rounds, abandoned by a start first in {abandonedWhenStale} ({abandonedBeforeAnyBeat} of them in rounds where the starts had a head start)");
        Report(failures);
        Assert.Empty(failures);

        // Both ways a stale run can end were seen, or the checks above proved only one of them.
        Assert.True(keptWhenStale > 0, "no stale run was renewed or closed by its owner before a start");
        Assert.True(abandonedWhenStale > 0, "no stale run was abandoned by a start");
    }

    /// <summary>
    /// One heartbeat and one start race for a run whose lease is stale, many times. Exactly one
    /// of them wins: the heartbeat renews the run and the start is refused (7), or the start
    /// abandons the run and the heartbeat is refused (5). A heartbeat that was answered 0 and a
    /// start that abandoned the run all the same would mean the start decided on a lease it had
    /// read before the renewal: it reads the run under an update lock so that it cannot. The
    /// heartbeat is sent a moment after the start, and that moment follows the outcome of the
    /// round before, so the two keep meeting where the outcome turns.
    /// </summary>
    [SqlFact]
    public async Task A_heartbeat_and_a_start_that_race_for_a_stale_run_never_both_win()
    {
        const int rounds = 400;
        const long stepTicks = TimeSpan.TicksPerMillisecond / 20;
        const long maxLeadTicks = 20 * TimeSpan.TicksPerMillisecond;
        var token = await Kit.Dataset.AdminTokenAsync();
        var projectId = (await Kit.OpenProjectAsync(token)).ProjectId;
        var stamp = await Kit.StampAsync(token, projectId);
        var failures = new ConcurrentBag<string>();
        int renewed = 0, abandoned = 0;
        long leadTicks = 0;

        for (var round = 0; round < rounds; round++)
        {
            var lease = TrainingTestKit.NewLease();
            var runId = (await Kit.SupersedeAsync(token, projectId, lease)).TrainingRunId!.Value;
            var runKey = (Guid)(await Kit.RunAsAdminAsync(runId))["ModelKey"]!;
            await Kit.AgeLeaseAsync(runId);

            var lead = TimeSpan.FromTicks(Math.Max(0, leadTicks + Random.Shared.NextInt64(-2 * stepTicks, (2 * stepTicks) + 1)));
            var beat = byte.MaxValue;
            var startStatus = byte.MaxValue;
            Guid[] abandonedKeys = [];
            await RaceAsync(failures, round,
            [
                ("heartbeat", async () =>
                {
                    // Busy waiting: a timer is far too coarse for a lead of a fraction of a millisecond.
                    var waited = System.Diagnostics.Stopwatch.StartNew();
                    while (waited.Elapsed < lead)
                    {
                        Thread.SpinWait(20);
                    }

                    beat = await Kit.Dataset.StatusAsync(Heartbeat, TrainingTestKit.HeartbeatArgs(runId, lease));
                }),
                ("start", async () =>
                {
                    var sets = await Db.CallAsAppAllAsync(Start, new StartArgs(token, projectId, stamp).ToParameters());
                    startStatus = (byte)sets[0][0]["Status"]!;
                    abandonedKeys = sets.Count > 1 ? sets[1].Select(r => (Guid)r["ModelKey"]!).ToArray() : [];
                }),
            ]);

            var state = await Kit.RunStateAsync(runId);
            var heartbeatWon = beat == 0 && startStatus == 7 && abandonedKeys.Length == 0 && state == "running";
            var startWon = beat == 5 && startStatus == 0 && abandonedKeys is [var key] && key == runKey && state == "abandoned";
            if (!heartbeatWon && !startWon)
            {
                failures.Add(string.Create(CultureInfo.InvariantCulture, $"round {round}: heartbeat {beat}, start {startStatus}, abandoned {abandonedKeys.Length}, the run is {state}"));
            }

            renewed += heartbeatWon ? 1 : 0;
            abandoned += startWon ? 1 : 0;

            // The heartbeat won: send the next one later. The start won: send it earlier.
            leadTicks = Math.Clamp(leadTicks + (beat == 0 ? stepTicks : -stepTicks), 0, maxLeadTicks);
        }

        output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"the heartbeat won {renewed} rounds, the start {abandoned}; the last lead was {leadTicks / (double)TimeSpan.TicksPerMillisecond:F2} ms"));
        Report(failures);
        Assert.Empty(failures);

        // Both outcomes were seen, or the two never met.
        Assert.True(renewed > 0, "the heartbeat never won");
        Assert.True(abandoned > 0, "the start never won");
    }

    /// <summary>
    /// The list of runs is read again and again while the project's run is completed (a model
    /// is inserted, old models are pruned, then the run is closed) and the next run is started
    /// (which deletes the project's oldest run). The list is called directly, without the
    /// repository's retry, and every result set is read to the end: an error raised while the
    /// rows are read is not seen by a caller that stops at the status row. No list may be a
    /// deadlock victim (as written in 005 it was: it held the run's row while it waited for
    /// the model the completion had just inserted, and the completion wanted the run's row),
    /// and every row must agree with itself: a model only on a succeeded run, and the run of
    /// the round, once it is listed as succeeded, with its model.
    /// </summary>
    [SqlFact]
    public async Task Run_lists_read_while_a_run_is_completed_are_never_deadlock_victims_and_show_a_model_only_on_a_succeeded_run()
    {
        const int rounds = 120;
        const int listers = 4;
        const int minListsPerLister = 4;
        const int kept = 50;
        var token = await Kit.Dataset.AdminTokenAsync();
        var projectId = (await Kit.OpenProjectAsync(token)).ProjectId;
        var stamp = await Kit.StampAsync(token, projectId);
        var failures = new ConcurrentBag<string>();
        int lists = 0, sawRunning = 0, sawSucceeded = 0;

        // The project keeps the full 50 runs from the first round on, so the start of every
        // round also deletes the oldest run without a model: the lists meet that delete too.
        for (var i = 0; i < kept + 2; i++)
        {
            await Kit.SupersedeAsync(token, projectId);
        }

        long? nextRunId = (await Kit.SupersedeAsync(token, projectId)).TrainingRunId;
        for (var round = 0; round < rounds && nextRunId is not null; round++)
        {
            var roundNumber = round;
            var runId = nextRunId.Value;
            nextRunId = null;
            var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            var racers = new List<(string, Func<Task>)>
            {
                ("complete, then the next start", async () =>
                {
                    try
                    {
                        var status = await Kit.Dataset.StatusAsync(Complete, new CompleteArgs(token, runId).ToParameters());
                        var started = (await Db.CallAsAppAllAsync(Start, new StartArgs(token, projectId, stamp).ToParameters()))[0][0];
                        if (status != 0 || (byte)started["Status"]! != 0)
                        {
                            failures.Add($"round {roundNumber}: complete {status}, the next start {started["Status"]}");
                        }

                        nextRunId = (long?)started["TrainingRunId"];
                    }
                    finally
                    {
                        completed.TrySetResult();
                    }
                }),
            };
            racers.AddRange(Enumerable.Range(0, listers).Select<int, (string, Func<Task>)>(l => ($"list {l}", async () =>
            {
                // Lists for as long as the completion is at work, and a few more.
                for (var i = 0; i < minListsPerLister || !completed.Task.IsCompleted; i++)
                {
                    var sets = await Db.CallAsAppAllAsync(List, DatasetTestKit.Token(token), DatasetTestKit.Int("@ProjectId", projectId));
                    Interlocked.Increment(ref lists);
                    var problem = ListProblem(sets, runId, out var state);
                    if (problem is not null)
                    {
                        failures.Add($"round {roundNumber}, list {l}: {problem}");
                    }

                    Interlocked.Add(ref sawRunning, state == "running" ? 1 : 0);
                    Interlocked.Add(ref sawSucceeded, state == "succeeded" ? 1 : 0);
                }
            })));
            await RaceAsync(failures, roundNumber, racers.ToArray());
        }

        output.WriteLine($"{lists} lists; the run of the round was still running in {sawRunning} of them and succeeded in {sawSucceeded}");
        Report(failures);
        Assert.Empty(failures);

        // The starts did delete old runs while the lists were read: the newest 50 are left, and
        // at most the 5 runs whose models are kept.
        var stored = await Kit.Dataset.ScalarAsAdminAsync<int>("SELECT COUNT(*) FROM dbo.TrainingRuns WHERE ProjectId = @ProjectId;", DatasetTestKit.Int("@ProjectId", projectId));
        Assert.InRange(stored, kept, kept + 5);

        // The lists overlapped the completions, or nothing above was put to the test.
        Assert.True(sawRunning > 0, "no list saw a run before its completion");
        Assert.True(sawSucceeded > 0, "no list saw a completed run");

        // What is wrong with one answer of the list procedure, or null. state: the listed state of the round's run.
        static string? ListProblem(IReadOnlyList<IReadOnlyList<IReadOnlyDictionary<string, object?>>> sets, long runId, out string? state)
        {
            state = null;
            if (sets.Count != 2 || sets[0].Count != 1 || (byte)sets[0][0]["Status"]! != 0)
            {
                return "not a status 0 and a set of rows";
            }

            var rows = sets[1];
            var ids = rows.Select(r => (long)r["TrainingRunId"]!).ToArray();
            if (rows.Count > 50 || !ids.SequenceEqual(ids.OrderDescending()) || ids.Distinct().Count() != ids.Length)
            {
                return "not the newest runs, newest first, each once";
            }

            foreach (var row in rows)
            {
                var id = (long)row["TrainingRunId"]!;
                var rowState = (string)row["State"]!;
                var hasModel = row["ModelId"] is not null;
                if (hasModel != row["ModelVersion"] is not null
                    || (hasModel && rowState != "succeeded")
                    || ((bool)row["IsLive"]! && rowState != "running")
                    || (rowState == "running") != row["FinishedAt"] is null)
                {
                    return string.Create(CultureInfo.InvariantCulture, $"run {id} is {rowState} with model {row["ModelId"] ?? "none"}, live {row["IsLive"]}, finished {row["FinishedAt"] ?? "never"}");
                }

                if (id == runId)
                {
                    state = rowState;

                    // The newest model of a project is its champion or its challenger: it is never pruned.
                    if (rowState is not ("running" or "succeeded") || (rowState == "succeeded" && !hasModel))
                    {
                        return string.Create(CultureInfo.InvariantCulture, $"the run of the round is {rowState} with model {row["ModelId"] ?? "none"}");
                    }
                }
            }

            return state is null ? "the run of the round is not listed" : null;
        }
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
            // The run a project still has from the round before must not decide this one (7).
            await Kit.AgeRunningLeaseAsync(first);
            await Kit.AgeRunningLeaseAsync(second);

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
    /// Several projects at once: starts in two of them while a run of a third is completed and a
    /// fourth changes its champion. The procedures of one project must not wait in a circle on
    /// rows of another (a start once scanned every project's runs and locked a key range of
    /// dbo.Models that another project's completion needed): no call may be a deadlock victim.
    /// Each starting project gets two starts over a run with a stale lease: one closes that run
    /// and inserts its own, the other is told the project is in use.
    /// </summary>
    [SqlFact]
    public async Task Starts_completions_and_champion_changes_of_different_projects_do_not_deadlock()
    {
        const int rounds = 40;
        var token = await Kit.Dataset.AdminTokenAsync();
        var starting = new[] { (await Kit.OpenProjectAsync(token)).ProjectId, (await Kit.OpenProjectAsync(token)).ProjectId };
        var completing = (await Kit.OpenProjectAsync(token)).ProjectId;
        var switching = (await Kit.OpenProjectAsync(token)).ProjectId;
        var startingStamps = new[] { await Kit.StampAsync(token, starting[0]), await Kit.StampAsync(token, starting[1]) };
        await Kit.TrainAsync(token, switching);
        await Kit.TrainAsync(token, switching);
        var failures = new ConcurrentBag<string>();

        for (var round = 0; round < rounds; round++)
        {
            var roundNumber = round;
            foreach (var project in starting)
            {
                await Kit.AgeRunningLeaseAsync(project);
            }

            var runId = (await Kit.StartAsync(token, completing)).TrainingRunId!.Value;
            var challenger = (await Repo.ListModelsAsync(token, switching, None)).Models.Single(m => m.State == ModelDbState.Challenger).ModelId;
            var statuses = new ConcurrentBag<(string Call, byte Status)>();
            var racers = new List<(string, Func<Task>)>
            {
                ("complete", async () => statuses.Add(("complete", await Kit.Dataset.StatusAsync(Complete, new CompleteArgs(token, runId).ToParameters())))),
                ("champion", async () => statuses.Add(("champion", await Kit.Dataset.StatusAsync(
                    SetChampion, DatasetTestKit.Token(token), DatasetTestKit.BigInt("@ModelId", challenger))))),
            };
            racers.AddRange(Enumerable.Range(0, 4).Select<int, (string, Func<Task>)>(i => ($"start {i}", async () =>
                statuses.Add(($"start {i % 2}", await Kit.Dataset.StatusAsync(Start, new StartArgs(token, starting[i % 2], startingStamps[i % 2]).ToParameters()))))));
            await RaceAsync(failures, roundNumber, racers.ToArray());

            // The completion and the champion change go through; in each starting project one
            // start is accepted and the other one refused because of it.
            if (statuses.Count != racers.Count
                || statuses.Any(s => !s.Call.StartsWith("start", StringComparison.Ordinal) && s.Status != 0)
                || Enumerable.Range(0, 2).Any(p => statuses.Where(s => s.Call == $"start {p}").Select(s => s.Status).Order().ToArray() is not [0, 7]))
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
    /// Two projects that already keep the full 50 runs start at once, so every accepted start
    /// also deletes its project's oldest run. A start once held a key range of the ModelKey
    /// index, which runs into rows of other projects: two such starts could each wait for a row
    /// the other was about to delete. No call may be a deadlock victim. Each project gets two
    /// starts over a run with a stale lease: one is accepted, the other finds the project in use.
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
            await Kit.SupersedeAsync(token, projects[0]);
            await Kit.SupersedeAsync(token, projects[1]);
        }

        var failures = new ConcurrentBag<string>();
        for (var round = 0; round < rounds; round++)
        {
            await Kit.AgeRunningLeaseAsync(projects[0]);
            await Kit.AgeRunningLeaseAsync(projects[1]);

            var statuses = new ConcurrentBag<(int Project, byte Status)>();
            await RaceAsync(failures, round, Enumerable.Range(0, 4).Select<int, (string, Func<Task>)>(i => ($"project {i % 2}", async () =>
                statuses.Add((i % 2, await Kit.Dataset.StatusAsync(Start, new StartArgs(token, projects[i % 2], stamps[i % 2]).ToParameters()))))).ToArray());

            if (statuses.Count != 4 || Enumerable.Range(0, 2).Any(p => statuses.Where(s => s.Project == p).Select(s => s.Status).Order().ToArray() is not [0, 7]))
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
    /// images one by one, newest first). No call may fail (deadlock or otherwise). A starter
    /// closes its run as soon as it has one (one training per project at a time), so most starts
    /// are decided by the gate; one that meets another starter's run for that moment gets 7.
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
                var started = await Db.CallAsAppAsync(Start, new StartArgs(token, projectId, await StampDirectAsync()).ToParameters());
                var status = (byte)started!["Status"]!;
                statuses.Add(status);
                if (status == 0)
                {
                    var finished = await Kit.Dataset.StatusAsync(Finish, TrainingTestKit.WellFormedParameters(Finish, token, runId: (long)started["TrainingRunId"]!));
                    if (finished != 0)
                    {
                        failures.Add($"finish {finished}");
                    }
                }
            }

            Interlocked.Decrement(ref startersLeft);
        })));
        await RaceAsync(failures, 0, racers.ToArray());

        if (statuses.Any(s => s is not (0 or 5 or 7)))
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

        output.WriteLine($"started {statuses.Count(s => s == 0)}, gate closed {statuses.Count(s => s == 5)}, in use {statuses.Count(s => s == 7)}");
        Report(failures);
        Assert.Empty(failures);

        // The race was real: some starts met a closed gate, others did not.
        Assert.True(statuses.Any(s => s == 0), "No run was started.");
        Assert.True(statuses.Any(s => s == 5), "No start met a closed gate: the test did not exercise the race.");
    }

    // ----- Secrets never reach plans -----

    [SqlFact]
    public async Task Session_and_lease_tokens_used_by_the_training_procedures_never_reach_query_store_or_cached_plans()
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
        Assert.Equal(DatasetDbStatus.Conflict, (await repo.StartTrainingRunAsync(admin, TrainingTestKit.Run(projectId, RandomNumberGenerator.GetBytes(32)), TrainingTestKit.NewLease(), None)).Status);
        Assert.Equal(DatasetDbStatus.InvalidInput, (await repo.StartTrainingRunAsync(admin, TrainingTestKit.Run(projectId, stamp) with { Seed = -1 }, TrainingTestKit.NewLease(), None)).Status);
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

        // Migration 010: a start with the automatic rule (no miss rate), and a completion sent
        // again: recognised (the branch that reads the model), and refused with other values.
        var automatic = await repo.StartTrainingRunAsync(admin, TrainingTestKit.Run(projectId, stamp) with { MaxMissRatePermille = null }, TrainingTestKit.NewLease(), None);
        Assert.Equal(DatasetDbStatus.Done, automatic.Status);
        var sent = TrainingTestKit.Completed(automatic.TrainingRunId!.Value, automatic.Counts!);
        Assert.Equal(DatasetDbStatus.Done, (await repo.CompleteTrainingRunAsync(admin, sent, None)).Status);
        Assert.Equal(DatasetDbStatus.Done, (await repo.CompleteTrainingRunAsync(admin, sent, None)).Status);
        Assert.Equal(DatasetDbStatus.Conflict, (await repo.CompleteTrainingRunAsync(admin, sent with { AurocPermyriad = 1 }, None)).Status);
        Assert.Equal(DatasetDbStatus.Unauthorized, (await repo.CompleteTrainingRunAsync(op, sent, None)).Status);

        // The lease token is a secret too: a start that stores its hash, a start refused because
        // of it, and heartbeats that renew, are refused and are malformed.
        var lease = TrainingTestKit.NewLease();
        var refusedLease = TrainingTestKit.NewLease();
        var wrongLease = TrainingTestKit.NewLease();
        var running = await kit.StartAsync(admin, projectId, lease);
        Assert.Equal(DatasetDbStatus.InUse, (await repo.StartTrainingRunAsync(admin, TrainingTestKit.Run(projectId, stamp), refusedLease, None)).Status);
        Assert.Equal(DatasetDbStatus.Done, await repo.HeartbeatTrainingRunAsync(running.TrainingRunId!.Value, lease, None));
        Assert.Equal(DatasetDbStatus.Done, await repo.HeartbeatTrainingRunAsync(running.TrainingRunId!.Value, lease, None));
        Assert.Equal(DatasetDbStatus.Conflict, await repo.HeartbeatTrainingRunAsync(running.TrainingRunId!.Value, wrongLease, None));
        Assert.Equal(DatasetDbStatus.Conflict, await repo.HeartbeatTrainingRunAsync(long.MaxValue, lease, None));
        Assert.Equal((byte)2, await kit.Dataset.StatusAsync(TrainingTestKit.Heartbeat, TrainingTestKit.HeartbeatArgs(null, lease)));
        Assert.Equal(DatasetDbStatus.Done, (await repo.ListTrainingRunsAsync(admin, projectId, None)).Status);
        Assert.Equal(DatasetDbStatus.Done, await kit.Dataset.Repository.SetProjectArchivedAsync(admin, projectId, true, None));
        Assert.Equal(DatasetDbStatus.Archived, (await repo.StartTrainingRunAsync(admin, TrainingTestKit.Run(projectId, stamp), TrainingTestKit.NewLease(), None)).Status);
        Assert.Equal(DatasetDbStatus.Archived, await repo.FinishTrainingRunAsync(admin, running.TrainingRunId!.Value, TrainingRunDbState.Cancelled, null, 1, None));
        Assert.Equal(DatasetDbStatus.Archived, (await repo.CompleteTrainingRunAsync(admin, TrainingTestKit.Completed(running.TrainingRunId!.Value, running.Counts!), None)).Status);
        Assert.Equal(DatasetDbStatus.Archived, (await repo.SetChampionAsync(admin, champion.ModelId!.Value, None)).Status);
        async Task CallEveryProcedureAsync()
        {
            foreach (var procedure in TrainingTestKit.Procedures)
            {
                await database.CallAsAppAllAsync(procedure, TrainingTestKit.WellFormedParameters(procedure, op, projectId, running.TrainingRunId!.Value, champion.ModelId!.Value, stamp));
            }
        }

        await CallEveryProcedureAsync();

        await database.FlushQueryStoreAsync();

        // Sanity: each source is populated and searchable, so a zero below is meaningful.
        var table = await database.SearchPlansPopulatedAsync("TrainingRuns", s => s.QueryStorePlans > 0 && s.QueryStoreTexts > 0 && s.CachedPlans > 0, CallEveryProcedureAsync);
        // For the text of one procedure only that procedure is called again: its plan is searched
        // right after it is made, not after fourteen other procedures have run.
        Task CallOnlyAsync(string procedure) =>
            database.CallAsAppAllAsync(procedure, TrainingTestKit.WellFormedParameters(procedure, op, projectId, running.TrainingRunId!.Value, champion.ModelId!.Value, stamp));

        var procedureText = await database.SearchPlansPopulatedAsync("usp_TrainingRuns_Start", s => s.CachedSqlTexts > 0, () => CallOnlyAsync("app.usp_TrainingRuns_Start"));
        output.WriteLine($"sanity: {table} / {procedureText}");
        Assert.True(table.QueryStorePlans > 0, "Query Store has no plan mentioning TrainingRuns.");
        Assert.True(table.QueryStoreTexts > 0, "Query Store has no query text mentioning TrainingRuns.");
        Assert.True(table.CachedPlans > 0, "The plan cache has no plan mentioning TrainingRuns.");
        Assert.True(procedureText.CachedSqlTexts > 0, "The plan cache has no SQL text for usp_TrainingRuns_Start.");
        var heartbeatText = await database.SearchPlansPopulatedAsync("usp_TrainingRuns_Heartbeat", s => s.CachedSqlTexts > 0,
            () => database.CallAsAppAllAsync(TrainingTestKit.Heartbeat, TrainingTestKit.HeartbeatArgs(running.TrainingRunId!.Value, wrongLease)));
        var leaseColumn = await database.SearchPlansPopulatedAsync("LeaseHash", s => s.QueryStorePlans > 0 && s.CachedPlans > 0, CallEveryProcedureAsync);
        output.WriteLine($"sanity (lease): {heartbeatText} / {leaseColumn}");
        Assert.True(heartbeatText.CachedSqlTexts > 0, "The plan cache has no SQL text for usp_TrainingRuns_Heartbeat.");
        Assert.True(leaseColumn.QueryStorePlans > 0, "Query Store has no plan mentioning LeaseHash.");
        Assert.True(leaseColumn.CachedPlans > 0, "The plan cache has no plan mentioning LeaseHash.");

        var leaks = new List<string>();
        foreach (var (kind, token) in new[]
        {
            ("admin token", admin), ("operator token", op),
            ("lease token", lease), ("lease token of a refused start", refusedLease), ("wrong lease token", wrongLease),
        })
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
