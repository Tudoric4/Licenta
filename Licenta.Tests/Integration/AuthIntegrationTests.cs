using Licenta.Core.App;
using Licenta.Core.Auth;
using Licenta.Core.Data;
using Microsoft.Data.SqlClient;

namespace Licenta.Tests.Integration;

/// <summary>
/// One shared database for the collection, at BCrypt cost 10 (the minimum the schema allows) so the suite stays fast; tests
/// that need cost 12 or an empty database create their own. Created only when
/// LICENTA_TEST_SQL is set.
/// </summary>
public sealed class SharedDatabaseFixture : IAsyncLifetime
{
    public const string AdminName = "Fixture.Admin";
    public const string AdminPassword = "fixture admin password 1";

    private SqlTestDatabase? _database;

    internal SqlTestDatabase Database => _database ?? throw new InvalidOperationException("SQL Server is not configured.");

    public async Task InitializeAsync()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(SqlFactAttribute.EnvironmentVariable)))
        {
            return;
        }

        _database = await SqlTestDatabase.CreateAsync(workFactor: 10);
        using var app = _database.CreateApp();
        Assert.Equal(CreateUserStatus.Created, await app.Auth.CreateFirstAdminAsync(AdminName, AdminPassword));
    }

    public async Task DisposeAsync()
    {
        if (_database is not null)
        {
            await _database.DisposeAsync();
        }
    }
}

[CollectionDefinition(Name)]
public sealed class SqlServerTests : ICollectionFixture<SharedDatabaseFixture>
{
    public const string Name = "SQL Server";
}

[Collection(SqlServerTests.Name)]
public sealed class AuthIntegrationTests(SharedDatabaseFixture fixture)
{
    private const string Password = "operator password 01";

    private static string UniqueName(string prefix) => prefix + "." + Guid.NewGuid().ToString("N")[..12];

    private async Task<TestApp> SignedInAdminAsync()
    {
        var app = fixture.Database.CreateApp();
        Assert.Equal(LoginStatus.Success, (await app.Auth.LoginAsync(SharedDatabaseFixture.AdminName, SharedDatabaseFixture.AdminPassword)).Status);
        return app;
    }

    private async Task<string> CreateOperatorAsync(string? password = null)
    {
        using var admin = await SignedInAdminAsync();
        var name = UniqueName("op");
        Assert.Equal(CreateUserStatus.Created, await admin.Auth.CreateUserAsync(name, password ?? Password, Role.Operator));
        return name;
    }

    [SqlFact]
    public async Task First_run_then_first_admin_then_ready_at_cost_12()
    {
        await using var database = await SqlTestDatabase.CreateAsync();
        using var app = database.CreateApp();

        Assert.Equal(new DatabaseState(DatabaseStatus.FirstRun, SchemaInfo.ExpectedVersion), await app.AppState.GetDatabaseStateAsync());

        Assert.Equal(CreateUserStatus.Created, await app.Auth.CreateFirstAdminAsync("First.Admin", "first admin password"));
        Assert.Equal(new DatabaseState(DatabaseStatus.Ready, SchemaInfo.ExpectedVersion), await app.AppState.GetDatabaseStateAsync());
        Assert.StartsWith("$2a$12$", await database.GetStoredSaltAsync("First.Admin"), StringComparison.Ordinal);

        Assert.Equal(CreateUserStatus.AlreadyInitialized, await app.Auth.CreateFirstAdminAsync("Second.Admin", "second admin password"));

        var login = await app.Auth.LoginAsync("first.admin", "first admin password");
        Assert.Equal(LoginStatus.Success, login.Status);
        Assert.Equal(Role.Admin, login.User!.Role);
        Assert.DoesNotContain("first admin password", app.Logs.AllText, StringComparison.Ordinal);
        Assert.DoesNotContain("$2a$", app.Logs.AllText, StringComparison.Ordinal);
    }

    [SqlFact]
    public async Task Login_success_uses_stored_username_case_and_sets_session()
    {
        using var app = fixture.Database.CreateApp();

        var result = await app.Auth.LoginAsync("  fIXTURE.aDMIN ", SharedDatabaseFixture.AdminPassword);

        Assert.Equal(LoginStatus.Success, result.Status);
        Assert.Equal(SharedDatabaseFixture.AdminName, result.User!.Username);
        Assert.Equal(result.User, app.Session.CurrentUser);
        Assert.True(app.Session.IsInRole(Role.Admin));
    }

    [SqlFact]
    public async Task Wrong_password_and_unknown_user_look_the_same()
    {
        var name = await CreateOperatorAsync();
        using var app = fixture.Database.CreateApp();

        var wrong = await app.Auth.LoginAsync(name, "not the password");
        var unknown = await app.Auth.LoginAsync(UniqueName("ghost"), "not the password");

        Assert.Equal(new LoginResult(LoginStatus.InvalidCredentials, null, null), wrong);
        Assert.Equal(new LoginResult(LoginStatus.InvalidCredentials, null, null), unknown);
        Assert.False(app.Session.IsAuthenticated);
    }

    [SqlFact]
    public async Task Throttled_after_five_failures_even_with_right_password()
    {
        var name = await CreateOperatorAsync();
        using var app = fixture.Database.CreateApp();

        for (var i = 0; i < 5; i++)
        {
            Assert.Equal(LoginStatus.InvalidCredentials, (await app.Auth.LoginAsync(name, "not the password")).Status);
        }

        var throttled = await app.Auth.LoginAsync(name, "not the password");
        Assert.Equal(LoginStatus.Throttled, throttled.Status);
        Assert.NotNull(throttled.RetryAfter);
        Assert.True(throttled.RetryAfter > TimeSpan.Zero);

        var right = await app.Auth.LoginAsync(name, Password);
        Assert.Equal(LoginStatus.Throttled, right.Status);
        Assert.False(app.Session.IsAuthenticated);
    }

    [SqlFact]
    public async Task Unknown_user_is_throttled_like_a_real_one()
    {
        var name = UniqueName("ghost");
        using var app = fixture.Database.CreateApp();

        for (var i = 0; i < 5; i++)
        {
            Assert.Equal(LoginStatus.InvalidCredentials, (await app.Auth.LoginAsync(name, "not the password")).Status);
        }

        Assert.Equal(LoginStatus.Throttled, (await app.Auth.LoginAsync(name, "not the password")).Status);
    }

    [SqlFact]
    public async Task Parallel_wrong_logins_cannot_exceed_the_limit()
    {
        var name = await CreateOperatorAsync();
        using var app = fixture.Database.CreateApp();

        var results = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => app.Auth.LoginAsync(name, "not the password")));

        var verified = results.Count(r => r.Status == LoginStatus.InvalidCredentials);
        var throttled = results.Count(r => r.Status == LoginStatus.Throttled);
        Assert.InRange(verified, 1, 5);
        Assert.Equal(20 - verified, throttled);
    }

    [SqlFact]
    public async Task Admin_creates_operator_and_operator_cannot_create_users()
    {
        var name = await CreateOperatorAsync();
        using var op = fixture.Database.CreateApp();
        var login = await op.Auth.LoginAsync(name, Password);
        Assert.Equal(new AuthenticatedUser(login.User!.UserId, name, Role.Operator), login.User);

        // Local check.
        Assert.Equal(CreateUserStatus.NotAuthorized, await op.Auth.CreateUserAsync(UniqueName("x"), Password, Role.Admin));

        // Server check, bypassing the local one with the operator's real session token.
        var token = op.SessionInternal.CopyToken()!;
        try
        {
            Assert.Equal(
                CreateUserDbStatus.Unauthorized,
                await op.Repository.CreateUserAsync(token, UniqueName("x"), Role.Admin, "$2a$04$abcdefghijklmnopqrstuv", "$2a$04$abcdefghijklmnopqrstuvabcdefghijklmnopqrstuvwxyz01234", CancellationToken.None));
        }
        finally
        {
            SessionContext.Zero(token);
        }
    }

    [SqlFact]
    public async Task Duplicate_username_is_taken_ignoring_case()
    {
        var name = await CreateOperatorAsync();
        using var admin = await SignedInAdminAsync();

        Assert.Equal(CreateUserStatus.UsernameTaken, await admin.Auth.CreateUserAsync(name.ToUpperInvariant(), Password, Role.Operator));
    }

    [SqlFact]
    public async Task Change_own_password()
    {
        var name = await CreateOperatorAsync();
        using var app = fixture.Database.CreateApp();
        Assert.Equal(LoginStatus.Success, (await app.Auth.LoginAsync(name, Password)).Status);

        Assert.Equal(ChangePasswordStatus.InvalidCurrentPassword, await app.Auth.ChangeOwnPasswordAsync("not the password", "a new password 02"));
        Assert.Equal(ChangePasswordStatus.Changed, await app.Auth.ChangeOwnPasswordAsync(Password, "a new password 02"));
        await app.Auth.LogoutAsync();

        Assert.Equal(LoginStatus.InvalidCredentials, (await app.Auth.LoginAsync(name, Password)).Status);
        Assert.Equal(LoginStatus.Success, (await app.Auth.LoginAsync(name, "a new password 02")).Status);
        Assert.DoesNotContain("a new password 02", app.Logs.AllText, StringComparison.Ordinal);
    }

    [SqlFact]
    public async Task Logout_invalidates_the_session_on_the_server()
    {
        using var app = await SignedInAdminAsync();
        var token = app.SessionInternal.CopyToken()!;
        try
        {
            Assert.NotNull(await app.Repository.GetSessionAsync(token, CancellationToken.None));

            await app.Auth.LogoutAsync();

            Assert.False(app.Session.IsAuthenticated);
            Assert.Null(await app.Repository.GetSessionAsync(token, CancellationToken.None));
        }
        finally
        {
            SessionContext.Zero(token);
        }
    }

    [SqlFact]
    public async Task Login_rehashes_when_work_factor_changes()
    {
        await using var database = await SqlTestDatabase.CreateAsync(workFactor: 10);
        using var app = database.CreateApp();
        Assert.Equal(CreateUserStatus.Created, await app.Auth.CreateFirstAdminAsync("Rehash.Admin", "rehash admin password"));
        Assert.StartsWith("$2a$10$", await database.GetStoredSaltAsync("Rehash.Admin"), StringComparison.Ordinal);

        await database.SetWorkFactorAsync(12);
        Assert.Equal(LoginStatus.Success, (await app.Auth.LoginAsync("Rehash.Admin", "rehash admin password")).Status);

        Assert.StartsWith("$2a$12$", await database.GetStoredSaltAsync("Rehash.Admin"), StringComparison.Ordinal);
        Assert.True(app.Logs.Contains(1005));
        await app.Auth.LogoutAsync();
        Assert.Equal(LoginStatus.Success, (await app.Auth.LoginAsync("Rehash.Admin", "rehash admin password")).Status);
    }

    [SqlFact]
    public async Task Application_login_cannot_read_tables_directly()
    {
        // The only inline SQL outside the fixture: proves licenta_app has no rights on the tables.
        var connection = new SqlConnection(fixture.Database.AppConnectionString);
        await using (connection.ConfigureAwait(false))
        {
            await connection.OpenAsync();
            foreach (var table in new[] { "dbo.Users", "dbo.Sessions" })
            {
                using var command = new SqlCommand($"SELECT TOP (1) * FROM {table};", connection);
                var ex = await Assert.ThrowsAsync<SqlException>(() => command.ExecuteScalarAsync());
                Assert.Equal(229, ex.Number);
            }
        }
    }
}
