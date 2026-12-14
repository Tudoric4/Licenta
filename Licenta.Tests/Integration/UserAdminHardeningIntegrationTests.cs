using System.Collections.Concurrent;
using System.Data;
using System.Security.Cryptography;
using Licenta.Core.Auth;
using Licenta.Core.Security;
using Licenta.Core.Users;
using Microsoft.Data.SqlClient;
using Xunit.Abstractions;

namespace Licenta.Tests.Integration;

/// <summary>
/// Regression tests from the independent review of migration 002. They call the procedures
/// directly, as the low-privilege login: the repository retries a deadlock once, which would
/// hide exactly what the first test looks for.
/// </summary>
[Collection(SqlServerTests.Name)]
public sealed class UserAdminHardeningIntegrationTests(SharedDatabaseFixture fixture, ITestOutputHelper output)
{
    private const string Password = "hardening admin pass 01";
    private const int DeadlockVictim = 1205;
    private const int InsideTransaction = 50002;

    private readonly BCryptPasswordHasher _hasher = new();

    private SqlTestDatabase Db => fixture.Database;

    public static TheoryData<string> AllProcedures => new()
    {
        "app.usp_App_GetState",
        "app.usp_Auth_Begin",
        "app.usp_Auth_Complete",
        "app.usp_Auth_Logout",
        "app.usp_Session_Get",
        "app.usp_Users_CreateFirstAdmin",
        "app.usp_Users_Create",
        "app.usp_Users_SetOwnPassword",
        "app.usp_Users_List",
        "app.usp_Users_SetActive",
        "app.usp_Users_ResetPassword",
        "app.usp_Users_Unlock",
        "app.usp_Preferences_Get",
        "app.usp_Preferences_Set",
        "app.usp_Projects_List",
        "app.usp_Projects_Create",
        "app.usp_Projects_Update",
        "app.usp_Projects_SetArchived",
        "app.usp_Projects_SetRoi",
        "app.usp_DefectTypes_List",
        "app.usp_DefectTypes_Add",
        "app.usp_DefectTypes_Update",
        "app.usp_Images_List",
        "app.usp_Images_Add",
        "app.usp_Images_SetLabel",
        "app.usp_Images_Delete",
        "app.usp_Annotations_Save",
        "app.usp_Annotations_Delete",
        "app.usp_Projects_SetThresholds",
        "app.usp_DatasetEvaluations_GetStamp",
        "app.usp_DatasetEvaluations_Save",
        "app.usp_DatasetEvaluations_List",
        "app.usp_DatasetEvaluations_Get",
        "app.usp_TrainingRuns_Start",
        "app.usp_TrainingRuns_Finish",
        "app.usp_TrainingRuns_Complete",
        "app.usp_TrainingRuns_List",
        "app.usp_Models_List",
        "app.usp_Models_Get",
        "app.usp_Models_SetChampion",
        TrainingTestKit.Heartbeat,
        "app.usp_Inspection_Projects_List",
        "app.usp_Inspection_Champion_Get",
        "app.usp_Inspections_Add",
        "app.usp_Inspections_List",
        InspectionTestKit.AutoRecordSet,
        FeedbackTestKit.Add,
        FeedbackTestKit.QueueList,
        FeedbackTestKit.SetThreshold,
        FeedbackTestKit.Begin,
        FeedbackTestKit.Finish,
        FeedbackTestKit.Complete,
        FeedbackTestKit.List,
        FeedbackTestKit.Undo,
        "app.usp_Remember_Create",
        "app.usp_Remember_Resume",
        "app.usp_Remember_Forget",
    };

    // ----- Lock order -----

    /// <summary>
    /// An administrator disables a user or resets the password while that user's own window
    /// checks its session, saves a preference and signs out. Before the fix this deadlocked in
    /// roughly one iteration out of five (two different lock cycles).
    /// </summary>
    [SqlFact]
    public async Task Admin_operations_do_not_deadlock_with_the_targets_own_calls()
    {
        const int iterations = 60;
        var (targetName, targetId) = await CreateUserAsync(Role.Operator);
        using var admin = await SignedInAsync(SharedDatabaseFixture.AdminName, SharedDatabaseFixture.AdminPassword);
        using var target = Db.CreateApp();
        var adminToken = admin.SessionInternal.CopyToken()!;

        // Resetting to the same password keeps the next iteration's login simple.
        var salt = _hasher.GenerateSalt(10);
        var proof = await _hasher.ComputeProofAsync(Password, salt, CancellationToken.None);

        var errors = new ConcurrentBag<string>();
        try
        {
            for (var i = 0; i < iterations; i++)
            {
                Assert.Equal(LoginStatus.Success, (await target.Auth.LoginAsync(targetName, Password)).Status);
                var targetToken = target.SessionInternal.CopyToken()!;
                var reset = i % 2 == 1;
                using var start = new SemaphoreSlim(0);

                Task Run(string name, Func<Task> call) => Task.Run(async () =>
                {
                    await start.WaitAsync();
                    try
                    {
                        await call();
                    }
                    catch (SqlException ex)
                    {
                        errors.Add($"iteration {i}, {name}: SQL error {ex.Number}");
                    }
                });

                Task[] calls =
                [
                    reset
                        ? Run("ResetPassword", () => Db.CallAsAppAsync("app.usp_Users_ResetPassword", Token(adminToken), Int("@UserId", targetId), VarChar("@Salt", 29, salt), VarChar("@Proof", 100, proof)))
                        : Run("SetActive", () => Db.CallAsAppAsync("app.usp_Users_SetActive", Token(adminToken), Int("@UserId", targetId), Bit("@IsActive", false))),
                    Run("Session_Get 1", () => Db.CallAsAppAsync("app.usp_Session_Get", Token(targetToken))),
                    Run("Session_Get 2", () => Db.CallAsAppAsync("app.usp_Session_Get", Token(targetToken))),
                    Run("Preferences_Set", () => Db.CallAsAppAsync("app.usp_Preferences_Set", Token(targetToken), VarChar("@Language", 5, "ro"), VarChar("@Theme", 10, "Dark"))),
                    Run("Logout", () => Db.CallAsAppAsync("app.usp_Auth_Logout", Token(targetToken))),
                    Run("admin Session_Get", () => Db.CallAsAppAsync("app.usp_Session_Get", Token(adminToken))),
                ];
                start.Release(calls.Length);
                await Task.WhenAll(calls);

                SessionContext.Zero(targetToken);
                await target.Auth.LogoutAsync();
                Assert.Equal(UserAdminStatus.Done, await admin.Users.SetActiveAsync(targetId, true));
            }
        }
        finally
        {
            SessionContext.Zero(adminToken);
        }

        output.WriteLine($"errors: {errors.Count}");
        Assert.Empty(errors);
        Assert.DoesNotContain(errors, e => e.Contains(DeadlockVictim.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal));
    }

    // ----- No procedure inside a caller's transaction -----

    [SqlTheory]
    [MemberData(nameof(AllProcedures))]
    public async Task Procedure_refuses_to_run_inside_a_callers_transaction(string procedure)
    {
        using var admin = await SignedInAsync(SharedDatabaseFixture.AdminName, SharedDatabaseFixture.AdminPassword);
        var token = admin.SessionInternal.CopyToken()!;
        try
        {
            var connection = new SqlConnection(Db.AppConnectionString);
            await using (connection.ConfigureAwait(false))
            {
                await connection.OpenAsync();
                var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
                await using (transaction.ConfigureAwait(false))
                {
                    using var command = new SqlCommand(procedure, connection, transaction) { CommandType = CommandType.StoredProcedure };
                    command.Parameters.AddRange(ParametersFor(procedure, token));

                    var ex = await Assert.ThrowsAsync<SqlException>(() => command.ExecuteNonQueryAsync());
                    Assert.Equal(InsideTransaction, ex.Number);
                }
            }
        }
        finally
        {
            SessionContext.Zero(token);
        }
    }

    /// <summary>
    /// With SET IMPLICIT_TRANSACTIONS ON the first statement that reads a table would open a
    /// transaction that survives the procedure, keeping its locks. The procedures switch the
    /// option off for themselves.
    /// </summary>
    [SqlTheory]
    [MemberData(nameof(AllProcedures))]
    public async Task Procedure_leaves_no_transaction_open_under_implicit_transactions(string procedure)
    {
        using var admin = await SignedInAsync(SharedDatabaseFixture.AdminName, SharedDatabaseFixture.AdminPassword);
        var token = admin.SessionInternal.CopyToken()!;
        try
        {
            var connection = new SqlConnection(Db.AppConnectionString);
            await using (connection.ConfigureAwait(false))
            {
                await connection.OpenAsync();
                using (var set = new SqlCommand("SET IMPLICIT_TRANSACTIONS ON;", connection))
                {
                    await set.ExecuteNonQueryAsync();
                }

                using (var command = new SqlCommand(procedure, connection) { CommandType = CommandType.StoredProcedure })
                {
                    command.Parameters.AddRange(ParametersFor(procedure, token));
                    await command.ExecuteNonQueryAsync();
                }

                using var count = new SqlCommand("SELECT @@TRANCOUNT;", connection);
                Assert.Equal(0, (int)(await count.ExecuteScalarAsync())!);
            }
        }
        finally
        {
            SessionContext.Zero(token);
        }
    }

    /// <summary>The attack the guard exists for: a held transaction must not block other logins.</summary>
    [SqlFact]
    public async Task A_caller_cannot_hold_locks_that_block_other_logins()
    {
        var connection = new SqlConnection(Db.AppConnectionString);
        await using (connection.ConfigureAwait(false))
        {
            await connection.OpenAsync();
            var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
            await using (transaction.ConfigureAwait(false))
            {
                using var command = new SqlCommand("app.usp_Auth_Begin", connection, transaction) { CommandType = CommandType.StoredProcedure };
                command.Parameters.Add(new SqlParameter("@Username", SqlDbType.NVarChar, 100) { Value = UniqueName("blocker") });
                await Assert.ThrowsAsync<SqlException>(() => command.ExecuteNonQueryAsync());

                // The first connection is still open: another name must go through at once.
                var row = await Db.CallAsAppAsync("app.usp_Auth_Begin", new SqlParameter("@Username", SqlDbType.NVarChar, 100) { Value = UniqueName("other") });
                Assert.NotNull(row);
                Assert.Equal((byte)0, row["Status"]);
            }
        }
    }

    // ----- A stolen Admin token and the attempt limit -----

    [SqlFact]
    public async Task Admin_cannot_clear_the_attempt_limit_of_its_own_account()
    {
        var (adminName, adminId) = await CreateUserAsync(Role.Admin);
        using var admin = await SignedInAsync(adminName, Password);
        var token = admin.SessionInternal.CopyToken()!;
        try
        {
            // Through the service (which answers locally) and directly.
            Assert.Equal(UserAdminStatus.OwnAccount, await admin.Users.UnlockAsync(adminId));
            Assert.Equal((byte)3, await StatusAsync("app.usp_Users_Unlock", Token(token), Int("@UserId", adminId)));

            // Wrong current passwords until the account is paused; unlocking itself must not help.
            var paused = false;
            for (var attempt = 0; attempt < 8 && !paused; attempt++)
            {
                var status = await admin.Auth.ChangeOwnPasswordAsync("wrong current password " + attempt, "another new password 01");
                paused = status == ChangePasswordStatus.Throttled;
                Assert.Equal((byte)3, await StatusAsync("app.usp_Users_Unlock", Token(token), Int("@UserId", adminId)));
            }

            Assert.True(paused, "The account was never paused although its own token kept calling Unlock.");
            Assert.Equal(ChangePasswordStatus.Throttled, await admin.Auth.ChangeOwnPasswordAsync(Password, "another new password 01"));
            Assert.Equal(0, await Db.CountAuditEventsAsync("UserUnlocked", userId: adminId));
        }
        finally
        {
            SessionContext.Zero(token);
        }
    }

    // ----- Helpers -----

    private static string UniqueName(string prefix) => prefix + "." + Guid.NewGuid().ToString("N")[..12];

    private async Task<TestApp> SignedInAsync(string username, string password)
    {
        var app = Db.CreateApp();
        Assert.Equal(LoginStatus.Success, (await app.Auth.LoginAsync(username, password)).Status);
        return app;
    }

    private async Task<(string Name, int Id)> CreateUserAsync(Role role)
    {
        using var admin = await SignedInAsync(SharedDatabaseFixture.AdminName, SharedDatabaseFixture.AdminPassword);
        var name = UniqueName(role == Role.Admin ? "hadm" : "hop");
        Assert.Equal(CreateUserStatus.Created, await admin.Auth.CreateUserAsync(name, Password, role));
        return (name, await Db.GetUserIdAsync(name));
    }

    private async Task<byte> StatusAsync(string procedure, params SqlParameter[] parameters)
    {
        var row = await Db.CallAsAppAsync(procedure, parameters);
        Assert.NotNull(row);
        return (byte)row["Status"]!;
    }

    /// <summary>Well-formed parameters for each procedure; the values do not matter for these tests.</summary>
    private static SqlParameter[] ParametersFor(string procedure, byte[] token)
    {
        var salt = "$2a$10$" + new string('a', 22);
        var proof = salt + new string('b', 31);
        return procedure switch
        {
            "app.usp_App_GetState" => [],
            "app.usp_Auth_Begin" => [new SqlParameter("@Username", SqlDbType.NVarChar, 100) { Value = UniqueName("nobody") }],
            "app.usp_Auth_Complete" => [new SqlParameter("@AttemptId", SqlDbType.UniqueIdentifier) { Value = Guid.NewGuid() }, VarChar("@Proof", 100, proof)],
            "app.usp_Auth_Logout" or "app.usp_Session_Get" or "app.usp_Preferences_Get" => [Token(RandomNumberGenerator.GetBytes(32))],
            "app.usp_Users_CreateFirstAdmin" => [new SqlParameter("@Username", SqlDbType.NVarChar, 100) { Value = UniqueName("first") }, VarChar("@Salt", 29, salt), VarChar("@Proof", 100, proof)],
            "app.usp_Users_Create" => [Token(token), new SqlParameter("@Username", SqlDbType.NVarChar, 100) { Value = "x" }, VarChar("@Role", 20, "Operator"), VarChar("@Salt", 29, salt), VarChar("@Proof", 100, proof)],
            "app.usp_Users_SetOwnPassword" => [Token(RandomNumberGenerator.GetBytes(32)), VarChar("@CurrentProof", 100, proof), VarChar("@NewSalt", 29, salt), VarChar("@NewProof", 100, proof)],
            "app.usp_Users_List" => [Token(token)],
            "app.usp_Users_SetActive" => [Token(token), Int("@UserId", int.MaxValue), Bit("@IsActive", true)],
            "app.usp_Users_ResetPassword" => [Token(token), Int("@UserId", int.MaxValue), VarChar("@Salt", 29, salt), VarChar("@Proof", 100, proof)],
            "app.usp_Users_Unlock" => [Token(token), Int("@UserId", int.MaxValue)],
            "app.usp_Preferences_Set" => [Token(RandomNumberGenerator.GetBytes(32)), VarChar("@Language", 5, "en"), VarChar("@Theme", 10, "Light")],

            // Migration 003: the Admin's token, ids that do not exist (a create gets a unique name).
            _ when DatasetTestKit.Procedures.Contains(procedure) => DatasetTestKit.WellFormedParameters(procedure, token),

            // Migration 004, likewise.
            _ when EvaluationTestKit.Procedures.Contains(procedure) => EvaluationTestKit.WellFormedParameters(procedure, token),

            // Migration 005, likewise.
            _ when TrainingTestKit.Procedures.Contains(procedure) => TrainingTestKit.WellFormedParameters(procedure, token),

            // Migration 006: no session token; a run that does not exist and a lease nobody holds.
            TrainingTestKit.Heartbeat => TrainingTestKit.HeartbeatArgs(long.MaxValue, RandomNumberGenerator.GetBytes(32)),

            // Migration 007: any session; a project that does not exist.
            _ when InspectionTestKit.Procedures.Contains(procedure) => InspectionTestKit.WellFormedParameters(procedure, token),

            // Migration 009: ids that do not exist.
            _ when FeedbackTestKit.Procedures.Contains(procedure) => FeedbackTestKit.WellFormedParameters(procedure, token),

            // Migration 012: tokens nobody holds.
            "app.usp_Remember_Create" => [Token(RandomNumberGenerator.GetBytes(32))],
            "app.usp_Remember_Resume" => [new SqlParameter("@RememberToken", SqlDbType.Binary, 32) { Value = RandomNumberGenerator.GetBytes(32) }, new SqlParameter("@Machine", SqlDbType.NVarChar, 64) { Value = DBNull.Value }],
            "app.usp_Remember_Forget" => [new SqlParameter("@RememberToken", SqlDbType.Binary, 32) { Value = RandomNumberGenerator.GetBytes(32) }],
            _ => throw new ArgumentOutOfRangeException(nameof(procedure), procedure, "Unknown procedure."),
        };
    }

    private static SqlParameter Token(byte[] token) => new("@SessionToken", SqlDbType.Binary, 32) { Value = token };

    private static SqlParameter Int(string name, int value) => new(name, SqlDbType.Int) { Value = value };

    private static SqlParameter Bit(string name, bool value) => new(name, SqlDbType.Bit) { Value = value };

    private static SqlParameter VarChar(string name, int size, string value) => new(name, SqlDbType.VarChar, size) { Value = value };
}
