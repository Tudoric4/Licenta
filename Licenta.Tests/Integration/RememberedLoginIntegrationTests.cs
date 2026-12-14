using System.Collections.Concurrent;
using System.Data;
using System.Security.Cryptography;
using Licenta.Core.Auth;
using Licenta.Core.Data;
using Licenta.Core.Users;
using Microsoft.Data.SqlClient;
using Xunit.Abstractions;

namespace Licenta.Tests.Integration;

/// <summary>
/// Migration 012, the login kept on a computer, against the real procedures: what makes a
/// remembered login valid, what ends it, how much it may grow, and that its token never reaches
/// a plan.
/// </summary>
[Collection(SqlServerTests.Name)]
public sealed class RememberedLoginIntegrationTests(SharedDatabaseFixture fixture, ITestOutputHelper output)
{
    private const string Password = "remembered login pass 1";
    private static readonly CancellationToken None = CancellationToken.None;

    private SqlTestDatabase Db => fixture.Database;

    private static string UniqueName(string prefix) => prefix + "." + Guid.NewGuid().ToString("N")[..12];

    private static IRememberedLoginRepository Remember(TestApp app) => (IRememberedLoginRepository)app.Repository;

    private async Task<TestApp> SignedInAsync(string username, string password)
    {
        var app = Db.CreateApp();
        Assert.Equal(LoginStatus.Success, (await app.Auth.LoginAsync(username, password)).Status);
        return app;
    }

    private async Task<(string Name, int Id)> CreateUserAsync(Role role = Role.Operator)
    {
        using var admin = await SignedInAsync(SharedDatabaseFixture.AdminName, SharedDatabaseFixture.AdminPassword);
        var name = UniqueName(role == Role.Admin ? "radm" : "rop");
        Assert.Equal(CreateUserStatus.Created, await admin.Auth.CreateUserAsync(name, Password, role));
        return (name, await Db.GetUserIdAsync(name));
    }

    /// <summary>Signs the user in and keeps the login; returns the remembered token.</summary>
    private async Task<byte[]> RememberedAsync(string name, string password = Password)
    {
        using var app = await SignedInAsync(name, password);
        var session = app.SessionInternal.CopyToken()!;
        try
        {
            var token = await Remember(app).CreateRememberedLoginAsync(session, None);
            Assert.NotNull(token);
            Assert.Equal(32, token.Length);
            return token;
        }
        finally
        {
            SessionContext.Zero(session);
        }
    }

    private static SqlParameter RememberToken(byte[] token) => new("@RememberToken", SqlDbType.Binary, 32) { Value = token };

    // ----- Create and resume -----

    [SqlFact]
    public async Task A_remembered_login_opens_a_new_valid_session_of_its_account()
    {
        var (name, id) = await CreateUserAsync();
        var token = await RememberedAsync(name);
        Assert.Equal((id, AuthService.MachineName), await Db.GetRememberedLoginAsync(token));
        var audits = await Db.CountAuditEventsAsync("SessionResumed", id);

        using var app = Db.CreateApp();
        var resumed = await Remember(app).ResumeRememberedLoginAsync(token, "station-7", None);

        Assert.NotNull(resumed);
        Assert.Equal(new AuthenticatedUser(id, name, Role.Operator), resumed.User);
        Assert.Equal(32, resumed.SessionToken.Length);
        var session = await app.Repository.GetSessionAsync(resumed.SessionToken, None);
        Assert.NotNull(session);
        Assert.Equal(id, session.User.UserId);
        Assert.Equal(audits + 1, await Db.CountAuditEventsAsync("SessionResumed", id));

        // The same token opens the account again (one per start of the application).
        Assert.NotNull(await Remember(app).ResumeRememberedLoginAsync(token, null, None));
    }

    [SqlFact]
    public async Task A_resumed_session_gets_the_current_role_of_the_account()
    {
        var (name, id) = await CreateUserAsync();
        var token = await RememberedAsync(name);
        await Db.ExecuteAsAdminForTestAsync("UPDATE dbo.Users SET Role = 'Admin' WHERE UserId = @UserId;", id);

        using var app = Db.CreateApp();
        var resumed = await Remember(app).ResumeRememberedLoginAsync(token, null, None);

        Assert.Equal(Role.Admin, resumed!.User.Role);
    }

    [SqlFact]
    public async Task Only_a_valid_session_gets_a_remembered_login_and_a_refusal_writes_nothing()
    {
        var before = await Db.CountAllRememberedLoginsAsync();

        var row = await Db.CallAsAppAsync("app.usp_Remember_Create", new SqlParameter("@SessionToken", SqlDbType.Binary, 32) { Value = RandomNumberGenerator.GetBytes(32) });
        Assert.Equal((byte)1, row!["Status"]);
        Assert.Equal(DBNull.Value, row["RememberToken"] ?? DBNull.Value);

        // A session that ended.
        var (name, id) = await CreateUserAsync();
        using var app = await SignedInAsync(name, Password);
        var session = app.SessionInternal.CopyToken()!;
        await app.Auth.LogoutAsync();
        Assert.Null(await Remember(app).CreateRememberedLoginAsync(session, None));
        SessionContext.Zero(session);

        Assert.Equal(before, await Db.CountAllRememberedLoginsAsync());
        Assert.Equal(0, await Db.CountRememberedLoginsAsync(id));
    }

    [SqlFact]
    public async Task An_unknown_token_opens_nothing_and_writes_nothing()
    {
        var (_, id) = await CreateUserAsync();
        var audit = await Db.CountAuditRowsAsync();
        var sessions = await Db.CountSessionsAsync(id);

        using var app = Db.CreateApp();
        Assert.Null(await Remember(app).ResumeRememberedLoginAsync(RandomNumberGenerator.GetBytes(32), "x", None));

        Assert.Equal(audit, await Db.CountAuditRowsAsync());
        Assert.Equal(sessions, await Db.CountSessionsAsync(id));
    }

    // ----- What ends a remembered login -----

    [SqlFact]
    public async Task Forget_ends_the_remembered_login()
    {
        var (name, id) = await CreateUserAsync();
        var token = await RememberedAsync(name);

        using var app = Db.CreateApp();
        await Remember(app).ForgetRememberedLoginAsync(token, None);
        await Remember(app).ForgetRememberedLoginAsync(token, None);

        Assert.Null(await Remember(app).ResumeRememberedLoginAsync(token, null, None));
        Assert.Equal(0, await Db.CountRememberedLoginsAsync(id));
    }

    [SqlFact]
    public async Task A_deactivated_account_loses_its_remembered_logins_and_does_not_get_them_back()
    {
        var (name, id) = await CreateUserAsync();
        var token = await RememberedAsync(name);
        using var admin = await SignedInAsync(SharedDatabaseFixture.AdminName, SharedDatabaseFixture.AdminPassword);

        Assert.Equal(UserAdminStatus.Done, await admin.Users.SetActiveAsync(id, false));
        Assert.Equal(0, await Db.CountRememberedLoginsAsync(id));
        Assert.Equal(UserAdminStatus.Done, await admin.Users.SetActiveAsync(id, true));

        using var app = Db.CreateApp();
        Assert.Null(await Remember(app).ResumeRememberedLoginAsync(token, null, None));
    }

    [SqlFact]
    public async Task A_password_reset_by_an_admin_ends_the_remembered_logins()
    {
        var (name, id) = await CreateUserAsync();
        var token = await RememberedAsync(name);
        using var admin = await SignedInAsync(SharedDatabaseFixture.AdminName, SharedDatabaseFixture.AdminPassword);

        Assert.Equal(UserAdminStatus.Done, await admin.Users.ResetPasswordAsync(id, name, "reset by admin 1"));

        using var app = Db.CreateApp();
        Assert.Null(await Remember(app).ResumeRememberedLoginAsync(token, null, None));
        Assert.Equal(0, await Db.CountRememberedLoginsAsync(id));
    }

    [SqlFact]
    public async Task A_password_changed_on_another_computer_ends_the_remembered_logins_and_a_new_one_works()
    {
        var (name, id) = await CreateUserAsync();
        var token = await RememberedAsync(name);

        using var other = await SignedInAsync(name, Password);
        Assert.Equal(ChangePasswordStatus.Changed, await other.Auth.ChangeOwnPasswordAsync(Password, "new own password 2"));

        using var app = Db.CreateApp();
        Assert.Null(await Remember(app).ResumeRememberedLoginAsync(token, null, None));

        // The computer that changed it keeps one again, with the session the change left it.
        var session = other.SessionInternal.CopyToken()!;
        var again = await Remember(other).CreateRememberedLoginAsync(session, None);
        SessionContext.Zero(session);
        Assert.NotNull(again);
        Assert.NotNull(await Remember(app).ResumeRememberedLoginAsync(again, null, None));
        Assert.Equal(1, await Db.CountRememberedLoginsAsync(id));
    }

    [SqlFact]
    public async Task A_remembered_login_unused_for_90_days_ends()
    {
        var (name, id) = await CreateUserAsync();
        var token = await RememberedAsync(name);

        await Db.AgeRememberedLoginsAsync(id, 89);
        using var app = Db.CreateApp();
        Assert.NotNull(await Remember(app).ResumeRememberedLoginAsync(token, null, None));

        // Each use moves the window; 90 days without one end it.
        await Db.AgeRememberedLoginsAsync(id, 90);
        Assert.Null(await Remember(app).ResumeRememberedLoginAsync(token, null, None));

        // The next one kept for the account removes the dead row.
        await RememberedAsync(name);
        Assert.Equal(1, await Db.CountRememberedLoginsAsync(id));
    }

    // ----- Growth -----

    [SqlFact]
    public async Task An_account_keeps_at_most_10_remembered_logins_the_newest()
    {
        var (name, id) = await CreateUserAsync();
        using var app = await SignedInAsync(name, Password);
        var session = app.SessionInternal.CopyToken()!;
        var tokens = new List<byte[]>();
        try
        {
            for (var i = 0; i < 13; i++)
            {
                tokens.Add((await Remember(app).CreateRememberedLoginAsync(session, None))!);
            }
        }
        finally
        {
            SessionContext.Zero(session);
        }

        Assert.Equal(10, await Db.CountRememberedLoginsAsync(id));
        for (var i = 0; i < tokens.Count; i++)
        {
            Assert.Equal(i >= 3, await Db.GetRememberedLoginAsync(tokens[i]) is not null);
        }
    }

    // ----- The application's service over the real database -----

    [SqlFact]
    public async Task The_service_keeps_resumes_and_forgets_through_the_real_procedures()
    {
        var (name, id) = await CreateUserAsync();
        var files = new Fakes.FakeProjectStore();
        var protector = new Fakes.FakeSecretProtector();

        using (var first = await SignedInAsync(name, Password))
        {
            using var service = new RememberedLoginService(Remember(first), first.Repository, files, protector, first.SessionInternal, first.Logs.CreateLogger<RememberedLoginService>());
            await service.RememberAsync();
            Assert.Equal(1, await Db.CountRememberedLoginsAsync(id));
            await first.Auth.LogoutAsync();
        }

        // The next start of the application, on the same computer.
        using (var second = Db.CreateApp())
        {
            using var service = new RememberedLoginService(Remember(second), second.Repository, files, protector, second.SessionInternal, second.Logs.CreateLogger<RememberedLoginService>());
            var user = await service.ResumeAsync();
            Assert.Equal(id, user?.UserId);
            Assert.Equal(SessionCheck.Valid, await second.Auth.CheckSessionAsync());

            await service.ForgetAsync();
            Assert.Equal(0, await Db.CountRememberedLoginsAsync(id));
            Assert.Null(await service.ResumeAsync());
        }
    }

    // ----- Lock order -----

    /// <summary>
    /// An administrator deactivates or resets the account while its computers keep and resume
    /// its login. Every call takes the account's locks in the same order (012 header): no deadlock.
    /// </summary>
    [SqlFact]
    public async Task Remembered_logins_do_not_deadlock_with_the_admin_operations_of_the_account()
    {
        const int iterations = 30;
        var (name, id) = await CreateUserAsync();
        using var admin = await SignedInAsync(SharedDatabaseFixture.AdminName, SharedDatabaseFixture.AdminPassword);
        var errors = new ConcurrentBag<string>();

        for (var i = 0; i < iterations; i++)
        {
            Assert.Equal(UserAdminStatus.Done, await admin.Users.SetActiveAsync(id, true));
            if (i % 2 == 1)
            {
                // The previous iteration reset it to the same password.
                Assert.Equal(UserAdminStatus.Done, await admin.Users.ResetPasswordAsync(id, name, Password));
            }

            var kept = await RememberedAsync(name);
            using var target = await SignedInAsync(name, Password);
            var session = target.SessionInternal.CopyToken()!;
            using var start = new SemaphoreSlim(0);

            Task Run(string label, Func<Task> call) => Task.Run(async () =>
            {
                await start.WaitAsync();
                try
                {
                    await call();
                }
                catch (DataAccessException ex) when (ex.InnerException is SqlException sql)
                {
                    errors.Add($"iteration {i}, {label}: SQL error {sql.Number}");
                }
                catch (SqlException ex)
                {
                    errors.Add($"iteration {i}, {label}: SQL error {ex.Number}");
                }
            });

            var iteration = i;
            Task[] calls =
            [
                iteration % 2 == 0
                    ? Run("SetActive", () => admin.Users.SetActiveAsync(id, false))
                    : Run("ResetPassword", () => admin.Users.ResetPasswordAsync(id, name, Password)),
                Run("Resume 1", () => Remember(target).ResumeRememberedLoginAsync(kept, null, None)),
                Run("Resume 2", () => Remember(target).ResumeRememberedLoginAsync(kept, null, None)),
                Run("Create", () => Remember(target).CreateRememberedLoginAsync(session, None)),
                Run("Session_Get", () => target.Repository.GetSessionAsync(session, None)),
                Run("Forget", () => Remember(target).ForgetRememberedLoginAsync(RandomNumberGenerator.GetBytes(32), None)),
            ];
            start.Release(calls.Length);
            await Task.WhenAll(calls);
            SessionContext.Zero(session);
        }

        Assert.Equal(UserAdminStatus.Done, await admin.Users.SetActiveAsync(id, true));
        output.WriteLine($"errors: {errors.Count}");
        Assert.Empty(errors);
    }

    // ----- Secrets never reach plans -----

    [SqlFact]
    public async Task Remembered_and_session_tokens_never_reach_query_store_or_cached_plans()
    {
        await using var database = await SqlTestDatabase.CreateAsync(workFactor: 10);
        await database.EnableQueryStoreAsync();
        using var app = database.CreateApp();
        Assert.Equal(CreateUserStatus.Created, await app.Auth.CreateFirstAdminAsync("Rq.Admin", "remember qs admin pass 1"));
        Assert.Equal(LoginStatus.Success, (await app.Auth.LoginAsync("Rq.Admin", "remember qs admin pass 1")).Status);
        var session = app.SessionInternal.CopyToken()!;
        var stranger = RandomNumberGenerator.GetBytes(32);
        var tokens = new List<(string Kind, byte[] Token)> { ("session", session), ("unknown", stranger) };

        async Task CallEveryProcedureAsync()
        {
            var kept = await Remember(app).CreateRememberedLoginAsync(session, None);
            Assert.NotNull(kept);
            tokens.Add(("remembered", kept));
            var resumed = await Remember(app).ResumeRememberedLoginAsync(kept, null, None);
            Assert.NotNull(resumed);
            tokens.Add(("resumed session", resumed.SessionToken));
            await Remember(app).ForgetRememberedLoginAsync(kept, None);
            Assert.Null(await Remember(app).ResumeRememberedLoginAsync(kept, null, None));
            Assert.Null(await Remember(app).ResumeRememberedLoginAsync(stranger, null, None));
            Assert.Null(await Remember(app).CreateRememberedLoginAsync(stranger, None));
        }

        await CallEveryProcedureAsync();
        await database.FlushQueryStoreAsync();

        // Sanity: each source is populated and searchable, so a zero below is meaningful.
        var table = await database.SearchPlansPopulatedAsync("RememberedLogins", s => s.QueryStorePlans > 0 && s.QueryStoreTexts > 0 && s.CachedPlans > 0, CallEveryProcedureAsync);
        var text = await database.SearchPlansPopulatedAsync("usp_Remember_Resume", s => s.CachedSqlTexts > 0, CallEveryProcedureAsync);
        output.WriteLine($"sanity: {table} / {text}");
        Assert.True(table.QueryStorePlans > 0, "Query Store has no plan mentioning RememberedLogins.");
        Assert.True(table.QueryStoreTexts > 0, "Query Store has no query text mentioning RememberedLogins.");
        Assert.True(table.CachedPlans > 0, "The plan cache has no plan mentioning RememberedLogins.");
        Assert.True(text.CachedSqlTexts > 0, "The plan cache has no SQL text for usp_Remember_Resume.");

        var leaks = new List<string>();
        foreach (var (kind, token) in tokens)
        {
            var found = await database.SearchPlansAsync(Convert.ToHexString(token));
            if (found.Total > 0)
            {
                leaks.Add($"{kind} token found: {found}");
            }
        }

        Assert.Empty(leaks);
        SessionContext.Zero(session);
    }

    // ----- The upgrade -----

    /// <summary>
    /// A database at version 11 that already holds data is brought to 12 by applying 012 alone,
    /// as db/setup.ps1 does: no row changes, the new table is empty and the application login has
    /// no right on it. 012 is refused before 011 and a second time.
    /// </summary>
    [SqlFact]
    public async Task Migration_012_upgrades_a_populated_version_11_database_and_is_refused_before_011_and_twice()
    {
        await using var database = await SqlTestDatabase.CreateAsync(workFactor: 10, upToMigration: 10);
        using (var setup = database.CreateApp())
        {
            Assert.Equal(CreateUserStatus.Created, await setup.Auth.CreateFirstAdminAsync("Upg12.Admin", "upgrade twelve admin pass"));
            Assert.Equal(LoginStatus.Success, (await setup.Auth.LoginAsync("Upg12.Admin", "upgrade twelve admin pass")).Status);
            Assert.Equal(CreateUserStatus.Created, await setup.Auth.CreateUserAsync("Upg12.Operator", "upgrade twelve operator pass", Role.Operator));
        }

        var early = await Assert.ThrowsAsync<SqlException>(() => database.ApplyMigrationAsync(12));
        Assert.Contains("requires migration 011", early.Message, StringComparison.Ordinal);
        Assert.Equal(10, await database.ScalarAsAdminForTestAsync<int>("SELECT MAX(Version) FROM dbo.SchemaVersion;"));

        await database.ApplyMigrationAsync(11);
        const string everything = """
            SELECT CONCAT(
              (SELECT CONCAT(COUNT_BIG(*), ':', CHECKSUM_AGG(BINARY_CHECKSUM(*))) FROM dbo.Users), '|',
              (SELECT CONCAT(COUNT_BIG(*), ':', CHECKSUM_AGG(BINARY_CHECKSUM(*))) FROM dbo.Sessions), '|',
              (SELECT CONCAT(COUNT_BIG(*), ':', CHECKSUM_AGG(BINARY_CHECKSUM(*))) FROM dbo.AuthAudit), '|',
              (SELECT CONCAT(COUNT_BIG(*), ':', CHECKSUM_AGG(BINARY_CHECKSUM(*))) FROM dbo.UserPreferences));
            """;
        var before = await database.ScalarAsAdminForTestAsync<string>(everything);
        using (var app = database.CreateApp())
        {
            Assert.Equal(new Core.App.DatabaseState(Core.App.DatabaseStatus.SchemaMismatch, 11), await app.AppState.GetDatabaseStateAsync());
        }

        await database.ApplyMigrationAsync(12);

        Assert.Equal(12, await database.ScalarAsAdminForTestAsync<int>("SELECT MAX(Version) FROM dbo.SchemaVersion;"));
        Assert.Equal(before, await database.ScalarAsAdminForTestAsync<string>(everything));
        Assert.Equal(0, await database.CountAllRememberedLoginsAsync());
        Assert.Equal(0, await database.ScalarAsAdminForTestAsync<int>(
            "SELECT COUNT(*) FROM sys.database_permissions WHERE class = 1 AND major_id = OBJECT_ID(N'dbo.RememberedLogins');"));
        using (var app = database.CreateApp())
        {
            Assert.Equal(new Core.App.DatabaseState(Core.App.DatabaseStatus.Ready, 12), await app.AppState.GetDatabaseStateAsync());

            // The accounts made before the upgrade keep and resume a login.
            Assert.Equal(LoginStatus.Success, (await app.Auth.LoginAsync("Upg12.Operator", "upgrade twelve operator pass")).Status);
            var session = app.SessionInternal.CopyToken()!;
            var kept = await Remember(app).CreateRememberedLoginAsync(session, None);
            SessionContext.Zero(session);
            Assert.NotNull(await Remember(app).ResumeRememberedLoginAsync(kept!, null, None));
        }

        // The application login cannot read or write the table directly.
        var direct = await Assert.ThrowsAsync<SqlException>(() => database.CallAsAppTextAsync("SELECT COUNT(*) FROM dbo.RememberedLogins;"));
        Assert.Equal(229, direct.Number);

        var twice = await Assert.ThrowsAsync<SqlException>(() => database.ApplyMigrationAsync(12));
        Assert.Contains("already been applied", twice.Message, StringComparison.Ordinal);
    }
}
