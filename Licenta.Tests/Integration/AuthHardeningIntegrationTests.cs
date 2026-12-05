using System.Data;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Licenta.Core.Auth;
using Licenta.Core.Data;
using Licenta.Core.Security;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Xunit.Abstractions;

namespace Licenta.Tests.Integration;

/// <summary>
/// Regression tests from the adversarial review (docs/auth.md, updated contract). Anything that
/// changes dbo.AuthSettings or needs an empty Users table uses its own database.
/// </summary>
[Collection(SqlServerTests.Name)]
public sealed partial class AuthHardeningIntegrationTests(SharedDatabaseFixture fixture, ITestOutputHelper output)
{
    private const string Password = "hardening password 01";
    private const string BcryptAlphabet = "./ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789";

    private readonly BCryptPasswordHasher _hasher = new();

    // ----- (a) Secrets never reach plans -----

    [SqlFact]
    public async Task Proofs_and_tokens_never_reach_query_store_or_cached_plans()
    {
        await using var database = await SqlTestDatabase.CreateAsync(workFactor: 10);
        await database.EnableQueryStoreAsync();
        CapturingAuthRepository? capture = null;
        using var app = database.CreateApp(services => services.AddSingleton<IAuthRepository>(sp =>
            capture = new CapturingAuthRepository(new SqlAuthRepository(sp.GetRequiredService<SqlConnectionFactory>()))));

        Assert.Equal(CreateUserStatus.Created, await app.Auth.CreateFirstAdminAsync("Qs.Admin", "qs admin password 1"));
        Assert.Equal(LoginStatus.Success, (await app.Auth.LoginAsync("Qs.Admin", "qs admin password 1")).Status);
        Assert.Equal(CreateUserStatus.Created, await app.Auth.CreateUserAsync("Qs.Operator", "qs operator password", Role.Operator));
        Assert.Equal(ChangePasswordStatus.Changed, await app.Auth.ChangeOwnPasswordAsync("qs admin password 1", "qs admin password 2"));
        await app.Auth.LogoutAsync();
        Assert.Equal(LoginStatus.Success, (await app.Auth.LoginAsync("Qs.Operator", "qs operator password")).Status);
        Assert.Equal(ChangePasswordStatus.Changed, await app.Auth.ChangeOwnPasswordAsync("qs operator password", "qs operator password 2"));
        await app.Auth.LogoutAsync();

        await database.FlushQueryStoreAsync();

        // Sanity: each source is populated and searchable, so a zero below is meaningful.
        async Task LoginAgainAsync()
        {
            // Begin, Complete and Logout once more; the new token is captured and searched below.
            Assert.Equal(LoginStatus.Success, (await app.Auth.LoginAsync("Qs.Operator", "qs operator password 2")).Status);
            await app.Auth.LogoutAsync();
        }

        var tables = await database.SearchPlansPopulatedAsync("AuthAttempts", s => s.QueryStorePlans > 0 && s.QueryStoreTexts > 0 && s.CachedPlans > 0, LoginAgainAsync);
        var procedure = await database.SearchPlansPopulatedAsync("usp_Auth_Complete", s => s.CachedSqlTexts > 0, LoginAgainAsync);
        output.WriteLine($"sanity: {tables} / {procedure}");
        Assert.True(tables.QueryStorePlans > 0, "Query Store has no plan mentioning AuthAttempts.");
        Assert.True(tables.QueryStoreTexts > 0, "Query Store has no query text mentioning AuthAttempts.");
        Assert.True(tables.CachedPlans > 0, "The plan cache has no plan mentioning AuthAttempts.");
        Assert.True(procedure.CachedSqlTexts > 0, "The plan cache has no SQL text for usp_Auth_Complete.");

        Assert.NotNull(capture);
        var proofs = capture.Proofs.Distinct(StringComparer.Ordinal).ToList();
        var tokens = capture.TokensHex.Distinct(StringComparer.Ordinal).ToList();
        output.WriteLine($"proofs {capture.Proofs.Count} distinct {proofs.Count}; tokens {capture.TokensHex.Count} distinct {tokens.Count}; {string.Join(" ", proofs.Select(p => p[..10]))}");
        Assert.True(proofs.Count >= 4, $"Expected at least 4 distinct captured proofs (two passwords per account), got {proofs.Count}.");
        Assert.True(tokens.Count >= 2, $"Expected at least 2 captured tokens, got {tokens.Count}.");

        var leaks = new List<string>();
        foreach (var (kind, secret) in proofs.Select(p => ("proof", p)).Concat(tokens.Select(t => ("token", t))))
        {
            var found = await database.SearchPlansAsync(secret);
            if (found.Total > 0)
            {
                leaks.Add($"{kind} found: {found}");
            }
        }

        Assert.Empty(leaks);
    }

    // ----- (b) Attempts are single use and expire -----

    [SqlFact]
    public async Task Attempt_cannot_be_used_twice_and_expires()
    {
        await using var database = await SqlTestDatabase.CreateAsync(workFactor: 10);
        using var app = database.CreateApp();
        Assert.Equal(CreateUserStatus.Created, await app.Auth.CreateFirstAdminAsync("Attempt.Admin", Password));

        var (attemptId, proof) = await BeginWithProofAsync(app, "Attempt.Admin");
        var first = await app.Repository.CompleteLoginAsync(attemptId, proof, null, CancellationToken.None);
        Assert.Equal(CompleteLoginStatus.Succeeded, first.Status);
        SessionContext.Zero(first.SessionToken);

        var reuse = await app.Repository.CompleteLoginAsync(attemptId, proof, null, CancellationToken.None);
        Assert.Equal(CompleteLoginStatus.Failed, reuse.Status);
        Assert.Null(reuse.SessionToken);

        await database.SetAttemptLifetimeSecondsAsync(1);
        var (expiredId, expiredProof) = await BeginWithProofAsync(app, "Attempt.Admin");
        await Task.Delay(TimeSpan.FromSeconds(2.5));
        Assert.Equal(CompleteLoginStatus.Failed, (await app.Repository.CompleteLoginAsync(expiredId, expiredProof, null, CancellationToken.None)).Status);

        // The same password still works with a fresh attempt: the failure above was the expiry.
        var (freshId, freshProof) = await BeginWithProofAsync(app, "Attempt.Admin");
        var fresh = await app.Repository.CompleteLoginAsync(freshId, freshProof, null, CancellationToken.None);
        Assert.Equal(CompleteLoginStatus.Succeeded, fresh.Status);
        SessionContext.Zero(fresh.SessionToken);
    }

    // ----- (c) Session expiry and deactivation -----

    public enum SessionInvalidation
    {
        Idle,
        Absolute,
        Deactivated,
    }

    [SqlTheory]
    [InlineData(SessionInvalidation.Idle)]
    [InlineData(SessionInvalidation.Absolute)]
    [InlineData(SessionInvalidation.Deactivated)]
    public async Task Invalidated_session_is_refused(SessionInvalidation how)
    {
        var name = await CreateUserAsync(Role.Admin);
        using var app = fixture.Database.CreateApp();
        var login = await app.Auth.LoginAsync(name, Password);
        Assert.Equal(LoginStatus.Success, login.Status);
        var userId = login.User!.UserId;

        // The session works before it is invalidated.
        Assert.Equal(CreateUserStatus.UsernameTaken, await app.Auth.CreateUserAsync(SharedDatabaseFixture.AdminName, Password, Role.Operator));

        switch (how)
        {
            case SessionInvalidation.Idle:
                await fixture.Database.ExpireSessionsByIdleAsync(userId);
                break;
            case SessionInvalidation.Absolute:
                await fixture.Database.ExpireSessionsAbsoluteAsync(userId);
                break;
            default:
                await fixture.Database.DeactivateUserAsync(userId);
                break;
        }

        Assert.Equal(CreateUserStatus.NotAuthorized, await app.Auth.CreateUserAsync(UniqueName("x"), Password, Role.Operator));
        Assert.Equal(ChangePasswordStatus.NotAuthorized, await app.Auth.ChangeOwnPasswordAsync(Password, "another password 9"));
    }

    // ----- (d) Concurrent first-admin creation -----

    [SqlTheory]
    [InlineData(2)]
    [InlineData(10)]
    public async Task Concurrent_first_admin_creation_creates_exactly_one(int callers)
    {
        await using var database = await SqlTestDatabase.CreateAsync(workFactor: 10);
        var apps = Enumerable.Range(0, callers).Select(_ => database.CreateApp()).ToList();
        try
        {
            using var start = new SemaphoreSlim(0);
            var tasks = apps.Select((app, i) => Task.Run(async () =>
            {
                await start.WaitAsync();
                return await app.Auth.CreateFirstAdminAsync(string.Create(CultureInfo.InvariantCulture, $"Race.Admin{i}"), Password);
            })).ToList();
            start.Release(callers);
            var results = await Task.WhenAll(tasks);

            Assert.Equal(1, results.Count(r => r == CreateUserStatus.Created));
            Assert.All(results, r => Assert.Contains(r, new[] { CreateUserStatus.Created, CreateUserStatus.AlreadyInitialized }));
            Assert.Equal(1, await database.CountUsersAsync());
            Assert.Equal(1, await database.CountAdminsAsync());
        }
        finally
        {
            apps.ForEach(a => a.Dispose());
        }
    }

    // ----- (e) Password change revokes the other sessions only -----

    [SqlFact]
    public async Task Password_change_revokes_other_sessions_and_keeps_the_callers()
    {
        var name = await CreateUserAsync(Role.Operator);
        using var caller = fixture.Database.CreateApp();
        using var other = fixture.Database.CreateApp();
        Assert.Equal(LoginStatus.Success, (await caller.Auth.LoginAsync(name, Password)).Status);
        Assert.Equal(LoginStatus.Success, (await other.Auth.LoginAsync(name, Password)).Status);

        Assert.Equal(ChangePasswordStatus.Changed, await caller.Auth.ChangeOwnPasswordAsync(Password, "changed password 01"));

        Assert.True(await HasValidSessionAsync(caller));
        Assert.False(await HasValidSessionAsync(other));
        Assert.Equal(ChangePasswordStatus.NotAuthorized, await other.Auth.ChangeOwnPasswordAsync("changed password 01", "changed password 02"));
        Assert.Equal(ChangePasswordStatus.Changed, await caller.Auth.ChangeOwnPasswordAsync("changed password 01", "changed password 02"));
    }

    // ----- (f) Direct procedure calls with bad input -----

    [SqlFact]
    public async Task Direct_create_user_calls_with_bad_input_are_rejected()
    {
        using var admin = await SignedInAsync(SharedDatabaseFixture.AdminName, SharedDatabaseFixture.AdminPassword);
        var adminToken = admin.SessionInternal.CopyToken()!;
        var operatorName = await CreateUserAsync(Role.Operator);
        using var op = await SignedInAsync(operatorName, Password);
        var operatorToken = op.SessionInternal.CopyToken()!;
        var invented = RandomNumberGenerator.GetBytes(32);

        try
        {
            var cases = new (string Label, byte[] Token, string Role, string Salt, bool ProofMatchesSalt, byte Expected)[]
            {
                ("role 'Admin ' (trailing space)", adminToken, "Admin ", Salt(10), true, 3),
                ("role 'admin'", adminToken, "admin", Salt(10), true, 3),
                ("role 'Operator '", adminToken, "Operator ", Salt(10), true, 3),
                ("salt cost 9", adminToken, "Operator", Salt(9), true, 3),
                ("salt cost 17", adminToken, "Operator", Salt(17), true, 3),
                ("salt cost 31", adminToken, "Operator", Salt(31), true, 3),
                ("salt cost 12 != BcryptWorkFactor 10", adminToken, "Operator", Salt(12), true, 3),
                ("proof not starting with its salt", adminToken, "Operator", Salt(10), false, 3),
                ("invented token", invented, "Operator", Salt(10), true, 1),
                ("operator's token", operatorToken, "Operator", Salt(10), true, 1),
            };

            var failures = new List<string>();
            foreach (var c in cases)
            {
                var username = UniqueName("direct");
                var row = await CallCreateUserAsync(c.Token, username, c.Role, c.Salt, c.ProofMatchesSalt ? Proof(c.Salt) : Proof(Salt(10)));
                var status = (byte)row["Status"]!;
                if (status != c.Expected || await fixture.Database.CountUsersNamedAsync(username) != 0)
                {
                    failures.Add($"{c.Label}: status {status}, expected {c.Expected}");
                }
            }

            Assert.Empty(failures);

            // Sanity: the same call with valid input succeeds, so the rejections above are about the input.
            var valid = UniqueName("direct");
            var salt = Salt(10);
            Assert.Equal((byte)0, (byte)(await CallCreateUserAsync(adminToken, valid, "Operator", salt, Proof(salt)))["Status"]!);
            Assert.Equal(1, await fixture.Database.CountUsersNamedAsync(valid));
        }
        finally
        {
            SessionContext.Zero(adminToken);
            SessionContext.Zero(operatorToken);
        }
    }

    [SqlFact]
    public async Task Direct_set_own_password_calls_with_bad_new_salt_or_proof_are_rejected()
    {
        var name = await CreateUserAsync(Role.Operator);
        using var app = await SignedInAsync(name, Password);
        var token = app.SessionInternal.CopyToken()!;
        try
        {
            var session = await app.Repository.GetSessionAsync(token, CancellationToken.None);
            var currentProof = await _hasher.ComputeProofAsync(Password, session!.PasswordSalt, CancellationToken.None);

            foreach (var (newSalt, proofMatches) in new[] { (Salt(9), true), (Salt(12), true), (Salt(17), true), (Salt(31), true), (Salt(10), false) })
            {
                var newProof = proofMatches ? Proof(newSalt) : Proof(Salt(10));
                var row = await fixture.Database.CallAsAppAsync(
                    "app.usp_Users_SetOwnPassword",
                    TokenParameter(token),
                    VarChar("@CurrentProof", 100, currentProof),
                    VarChar("@NewSalt", 29, newSalt),
                    VarChar("@NewProof", 100, newProof));
                Assert.Equal((byte)3, (byte)row!["Status"]!);
            }
        }
        finally
        {
            SessionContext.Zero(token);
        }

        // The password was not changed by any of the rejected calls.
        using var check = fixture.Database.CreateApp();
        Assert.Equal(LoginStatus.Success, (await check.Auth.LoginAsync(name, Password)).Status);
    }

    // ----- (g) Password change while paused -----

    [SqlFact]
    public async Task Password_change_while_paused_after_failed_logins_is_throttled()
    {
        var name = await CreateUserAsync(Role.Operator);
        using var app = await SignedInAsync(name, Password);
        using var attacker = fixture.Database.CreateApp();
        for (var i = 0; i < 5; i++)
        {
            Assert.Equal(LoginStatus.InvalidCredentials, (await attacker.Auth.LoginAsync(name, "not the password")).Status);
        }

        Assert.Equal(LoginStatus.Throttled, (await attacker.Auth.LoginAsync(name, "not the password")).Status);

        Assert.Equal(ChangePasswordStatus.Throttled, await app.Auth.ChangeOwnPasswordAsync(Password, "while paused 0001"));
    }

    [SqlFact]
    public async Task Password_change_after_five_wrong_current_passwords_is_throttled()
    {
        var name = await CreateUserAsync(Role.Operator);
        using var app = await SignedInAsync(name, Password);
        for (var i = 0; i < 5; i++)
        {
            Assert.Equal(ChangePasswordStatus.InvalidCurrentPassword, await app.Auth.ChangeOwnPasswordAsync("not the password", "while paused 0002"));
        }

        Assert.Equal(ChangePasswordStatus.Throttled, await app.Auth.ChangeOwnPasswordAsync(Password, "while paused 0002"));
        using var other = fixture.Database.CreateApp();
        Assert.Equal(LoginStatus.Throttled, (await other.Auth.LoginAsync(name, Password)).Status);
    }

    // ----- (h) Unknown and existing names are indistinguishable -----

    [SqlFact]
    public async Task Begin_looks_the_same_for_unknown_and_existing_names()
    {
        var existing = await CreateUserAsync(Role.Operator);
        var unknown = UniqueName("ghost");
        using var app = fixture.Database.CreateApp();

        var existingSequence = await BeginSequenceAsync(app, existing);
        var unknownSequence = await BeginSequenceAsync(app, unknown);

        foreach (var sequence in new[] { existingSequence, unknownSequence })
        {
            Assert.Equal(
                new[] { BeginLoginStatus.Continue, BeginLoginStatus.Continue, BeginLoginStatus.Continue, BeginLoginStatus.Continue, BeginLoginStatus.Continue, BeginLoginStatus.Throttled },
                sequence.Select(r => r.Status));
            var granted = sequence.Take(5).ToList();
            Assert.All(granted, r =>
            {
                Assert.NotNull(r.AttemptId);
                Assert.Matches(SaltRegex(), r.Salt!);
            });
            Assert.Single(granted.Select(r => r.Salt).Distinct(StringComparer.Ordinal)); // stable across calls
            Assert.Null(sequence[5].AttemptId);
            Assert.Null(sequence[5].Salt);
            Assert.True(sequence[5].RetryAfterSeconds > 0);
        }

        Assert.Equal(existingSequence.Select(r => r.RetryAfterSeconds is null), unknownSequence.Select(r => r.RetryAfterSeconds is null));

        Assert.Equal(existingSequence[0].Salt![..7], unknownSequence[0].Salt![..7]); // same prefix and cost
        Assert.InRange(Math.Abs(existingSequence[5].RetryAfterSeconds!.Value - unknownSequence[5].RetryAfterSeconds!.Value), 0, 2);
    }

    // ----- (i) The audit table does not grow under rejected calls -----

    [SqlFact]
    public async Task Rejected_calls_do_not_grow_the_audit_table()
    {
        using var app = fixture.Database.CreateApp();
        var repository = app.Repository;
        var invented = RandomNumberGenerator.GetBytes(32);
        var before = await fixture.Database.CountAuditRowsAsync();

        for (var i = 0; i < 5; i++)
        {
            var salt = Salt(10);
            Assert.Equal(CompleteLoginStatus.Failed, (await repository.CompleteLoginAsync(Guid.NewGuid(), Proof(salt), "x", CancellationToken.None)).Status);
            Assert.Equal(CreateFirstAdminDbStatus.UsersExist, await repository.CreateFirstAdminAsync(UniqueName("late"), salt, Proof(salt), "x", CancellationToken.None));
            Assert.Equal(CreateUserDbStatus.Unauthorized, await repository.CreateUserAsync(invented, UniqueName("x"), Role.Admin, salt, Proof(salt), CancellationToken.None));
            Assert.Equal(SetOwnPasswordDbStatus.Unauthorized, (await repository.SetOwnPasswordAsync(invented, Proof(salt), salt, Proof(salt), CancellationToken.None)).Status);
            Assert.Equal(LoginStatus.InvalidCredentials, (await app.Auth.LoginAsync(UniqueName("ghost"), "not the password")).Status);
        }

        // A nonexistent name, including the pause and calls rejected during it.
        var ghost = UniqueName("ghost");
        for (var i = 0; i < 8; i++)
        {
            await app.Auth.LoginAsync(ghost, "not the password");
        }

        Assert.Equal(before, await fixture.Database.CountAuditRowsAsync());

        // A signed-in Operator calling usp_Users_Create repeatedly: at most one UnauthorizedCall row.
        var operatorName = await CreateUserAsync(Role.Operator);
        using var op = await SignedInAsync(operatorName, Password);
        var token = op.SessionInternal.CopyToken()!;
        try
        {
            var beforeOperator = await fixture.Database.CountAuditRowsAsync();
            var beforeUnauthorized = await fixture.Database.CountAuditRowsAsync("UnauthorizedCall");
            for (var i = 0; i < 10; i++)
            {
                var salt = Salt(10);
                Assert.Equal(CreateUserDbStatus.Unauthorized, await repository.CreateUserAsync(token, UniqueName("x"), Role.Admin, salt, Proof(salt), CancellationToken.None));
            }

            Assert.InRange(await fixture.Database.CountAuditRowsAsync() - beforeOperator, 0, 1);
            Assert.InRange(await fixture.Database.CountAuditRowsAsync("UnauthorizedCall") - beforeUnauthorized, 0, 1);
        }
        finally
        {
            SessionContext.Zero(token);
        }
    }

    // ----- (j) No typed name at rest or in the client log -----

    [SqlFact]
    public async Task Typed_unknown_name_is_not_stored_or_logged()
    {
        var typed = "Zq7Typed." + Guid.NewGuid().ToString("N")[..10];
        using var app = fixture.Database.CreateApp();
        for (var i = 0; i < 7; i++)
        {
            await app.Auth.LoginAsync(i % 2 == 0 ? typed : typed.ToUpperInvariant(), "not the password");
        }

        foreach (var table in new[] { "dbo.LoginThrottle", "dbo.AuthAttempts", "dbo.AuthAudit" })
        {
            Assert.Equal(0, await fixture.Database.CountRowsContainingAsync(table, typed));
        }

        Assert.DoesNotContain(typed, app.Logs.AllText, StringComparison.OrdinalIgnoreCase);

        // Sanity: the search does find a name that is legitimately stored (an existing account in the audit).
        Assert.True(await fixture.Database.CountRowsContainingAsync("dbo.AuthAudit", SharedDatabaseFixture.AdminName) > 0);
    }

    // ----- helpers -----

    private static string UniqueName(string prefix) => prefix + "." + Guid.NewGuid().ToString("N")[..12];

    private async Task<TestApp> SignedInAsync(string username, string password)
    {
        var app = fixture.Database.CreateApp();
        Assert.Equal(LoginStatus.Success, (await app.Auth.LoginAsync(username, password)).Status);
        return app;
    }

    private async Task<string> CreateUserAsync(Role role)
    {
        using var admin = await SignedInAsync(SharedDatabaseFixture.AdminName, SharedDatabaseFixture.AdminPassword);
        var name = UniqueName(role == Role.Admin ? "adm" : "op");
        Assert.Equal(CreateUserStatus.Created, await admin.Auth.CreateUserAsync(name, Password, role));
        return name;
    }

    private async Task<(Guid AttemptId, string Proof)> BeginWithProofAsync(TestApp app, string username)
    {
        var begin = await app.Repository.BeginLoginAsync(username, CancellationToken.None);
        Assert.Equal(BeginLoginStatus.Continue, begin.Status);
        return (begin.AttemptId!.Value, await _hasher.ComputeProofAsync(Password, begin.Salt!, CancellationToken.None));
    }

    private static async Task<List<BeginLoginRecord>> BeginSequenceAsync(TestApp app, string username)
    {
        var results = new List<BeginLoginRecord>();
        for (var i = 0; i < 6; i++)
        {
            results.Add(await app.Repository.BeginLoginAsync(username, CancellationToken.None));
        }

        return results;
    }

    private static async Task<bool> HasValidSessionAsync(TestApp app)
    {
        var token = app.SessionInternal.CopyToken()!;
        try
        {
            return await app.Repository.GetSessionAsync(token, CancellationToken.None) is not null;
        }
        finally
        {
            SessionContext.Zero(token);
        }
    }

    private async Task<IReadOnlyDictionary<string, object?>> CallCreateUserAsync(byte[] token, string username, string role, string salt, string proof) =>
        (await fixture.Database.CallAsAppAsync(
            "app.usp_Users_Create",
            TokenParameter(token),
            new SqlParameter("@Username", SqlDbType.NVarChar, 100) { Value = username },
            VarChar("@Role", 20, role),
            VarChar("@Salt", 29, salt),
            VarChar("@Proof", 100, proof)))!;

    /// <summary>A salt of the right shape with any two-digit cost (BCrypt never runs on it).</summary>
    private static string Salt(int cost) =>
        string.Create(CultureInfo.InvariantCulture, $"$2a${cost:D2}$") + RandomAlphabet(22);

    /// <summary>A proof of the right shape for <paramref name="salt"/> (the server only checks the shape).</summary>
    private static string Proof(string salt) => salt + RandomAlphabet(31);

    private static string RandomAlphabet(int length) =>
        new(Enumerable.Range(0, length).Select(_ => BcryptAlphabet[RandomNumberGenerator.GetInt32(BcryptAlphabet.Length)]).ToArray());

    private static SqlParameter TokenParameter(byte[] token) => new("@SessionToken", SqlDbType.Binary, 32) { Value = token };

    private static SqlParameter VarChar(string name, int size, string value) => new(name, SqlDbType.VarChar, size) { Value = value };

    [GeneratedRegex(@"^\$2[aby]\$1[0-6]\$[./A-Za-z0-9]{22}$")]
    private static partial Regex SaltRegex();
}
