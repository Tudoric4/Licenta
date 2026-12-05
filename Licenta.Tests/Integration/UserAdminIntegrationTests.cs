using System.Collections.Concurrent;
using System.Data;
using System.Globalization;
using System.Security.Cryptography;
using Licenta.Core.Auth;
using Licenta.Core.Data;
using Licenta.Core.Security;
using Licenta.Core.Ui;
using Licenta.Core.Users;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Xunit.Abstractions;

namespace Licenta.Tests.Integration;

/// <summary>
/// Migration 002 (docs/auth.md, "Administrarea utilizatorilor și preferințe"): user
/// administration, preferences and the server-side session check. The shared Fixture.Admin is
/// never disabled or reset here; tests that need that create their own accounts.
/// </summary>
[Collection(SqlServerTests.Name)]
public sealed class UserAdminIntegrationTests(SharedDatabaseFixture fixture, ITestOutputHelper output)
{
    private const string Password = "user admin password 01";
    private const string NewPassword = "reset password 0001";
    private const string BcryptAlphabet = "./ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789";

    private static readonly string[] ListColumns = ["UserId", "Username", "Role", "IsActive", "CreatedAt", "LastLoginAt", "PausedSeconds"];

    private readonly BCryptPasswordHasher _hasher = new();

    private SqlTestDatabase Db => fixture.Database;

    // ----- List -----

    [SqlFact]
    public async Task Admin_lists_all_users_with_their_fields()
    {
        var (opName, opId) = await CreateUserAsync(Role.Operator);
        var (admName, admId) = await CreateUserAsync(Role.Admin);
        using var admin = await SignedInAsync(SharedDatabaseFixture.AdminName, SharedDatabaseFixture.AdminPassword);
        var adminId = admin.Session.CurrentUser!.UserId;
        // LastLoginAt is set by this login.
        (await SignedInAsync(opName, Password)).Dispose();

        var result = await admin.Users.ListAsync();

        Assert.True(result.Authorized);
        Assert.Equal(await Db.CountUsersAsync(), result.Users.Count);
        Assert.Equal(result.Users.Select(u => u.Username.ToUpperInvariant()).Order(StringComparer.Ordinal), result.Users.Select(u => u.Username.ToUpperInvariant()));

        var opRow = Assert.Single(result.Users, u => u.UserId == opId);
        Assert.Equal(opName, opRow.Username);
        Assert.Equal(Role.Operator, opRow.Role);
        Assert.True(opRow.IsActive);
        Assert.NotNull(opRow.LastLoginAtUtc);
        Assert.Equal(DateTimeKind.Utc, opRow.CreatedAtUtc.Kind);
        Assert.InRange(opRow.CreatedAtUtc, DateTime.UtcNow.AddMinutes(-5), DateTime.UtcNow.AddMinutes(1));
        Assert.Null(opRow.PausedFor);

        var admRow = Assert.Single(result.Users, u => u.UserId == admId);
        Assert.Equal(admName, admRow.Username);
        Assert.Equal(Role.Admin, admRow.Role);
        Assert.Null(admRow.LastLoginAtUtc);

        Assert.Contains(result.Users, u => u.UserId == adminId && u.Username == SharedDatabaseFixture.AdminName);
    }

    [SqlFact]
    public async Task Operator_and_signed_out_callers_cannot_list()
    {
        var (opName, _) = await CreateUserAsync(Role.Operator);
        using var op = await SignedInAsync(opName, Password);
        using var signedOut = Db.CreateApp();

        Assert.False((await op.Users.ListAsync()).Authorized);
        Assert.Empty((await op.Users.ListAsync()).Users);
        Assert.False((await signedOut.Users.ListAsync()).Authorized);

        // Server check, bypassing the local one with the operator's real token.
        var token = op.SessionInternal.CopyToken()!;
        try
        {
            var record = await op.AdminRepository.ListUsersAsync(token, CancellationToken.None);
            Assert.Equal(ListUsersDbStatus.Unauthorized, record.Status);
            Assert.Empty(record.Users);
        }
        finally
        {
            SessionContext.Zero(token);
        }
    }

    [SqlFact]
    public async Task Direct_list_call_with_random_token_returns_status_1_and_no_list()
    {
        var before = await Db.CountAuditRowsAsync();

        var sets = await Db.CallAsAppAllAsync("app.usp_Users_List", TokenParameter(RandomNumberGenerator.GetBytes(32)));

        var set = Assert.Single(sets);
        var row = Assert.Single(set);
        Assert.Equal((byte)1, (byte)row["Status"]!);
        Assert.Single(row);
        Assert.Equal(before, await Db.CountAuditRowsAsync());

        // Sanity: an admin gets the status row and the list.
        using var admin = await SignedInAsync(SharedDatabaseFixture.AdminName, SharedDatabaseFixture.AdminPassword);
        var token = admin.SessionInternal.CopyToken()!;
        try
        {
            var ok = await Db.CallAsAppAllAsync("app.usp_Users_List", TokenParameter(token));
            Assert.Equal(2, ok.Count);
            Assert.Equal((byte)0, (byte)Assert.Single(ok[0])["Status"]!);
            Assert.NotEmpty(ok[1]);
            Assert.Equal(ListColumns, ok[1][0].Keys);
        }
        finally
        {
            SessionContext.Zero(token);
        }
    }

    [SqlFact]
    public async Task Operator_calls_write_at_most_one_unauthorized_row_per_minute()
    {
        var (opName, opId) = await CreateUserAsync(Role.Operator);
        var (targetName, targetId) = await CreateUserAsync(Role.Operator);
        using var op = await SignedInAsync(opName, Password);
        var token = op.SessionInternal.CopyToken()!;
        try
        {
            var before = await Db.CountAuditRowsForUserAsync(opId);
            var beforeTarget = await Db.CountAuditRowsForUserAsync(targetId);
            var salt = Salt(10);
            for (var i = 0; i < 5; i++)
            {
                Assert.Equal(ListUsersDbStatus.Unauthorized, (await op.AdminRepository.ListUsersAsync(token, CancellationToken.None)).Status);
                Assert.Equal(SetUserActiveDbStatus.Unauthorized, await op.AdminRepository.SetUserActiveAsync(token, targetId, false, CancellationToken.None));
                Assert.Equal(ResetPasswordDbStatus.Unauthorized, await op.AdminRepository.ResetPasswordAsync(token, targetId, salt, Proof(salt), CancellationToken.None));
                Assert.Equal(UnlockUserDbStatus.Unauthorized, await op.AdminRepository.UnlockUserAsync(token, targetId, CancellationToken.None));
            }

            Assert.InRange(await Db.CountAuditRowsForUserAsync(opId) - before, 0, 1);
            Assert.InRange(await Db.CountAuditEventsAsync("UnauthorizedCall", actorUserId: opId), 1, 1);
            Assert.Equal(beforeTarget, await Db.CountAuditRowsForUserAsync(targetId));
            Assert.True(await Db.IsUserActiveAsync(targetId));
        }
        finally
        {
            SessionContext.Zero(token);
        }

        // The target was not touched: the old password still works.
        using var check = await SignedInAsync(targetName, Password);
    }

    [SqlFact]
    public async Task List_shows_the_login_pause_until_unlocked()
    {
        var (name, id) = await CreateUserAsync(Role.Operator);
        await PauseAsync(name);
        using var admin = await SignedInAsync(SharedDatabaseFixture.AdminName, SharedDatabaseFixture.AdminPassword);

        var paused = Assert.Single((await admin.Users.ListAsync()).Users, u => u.UserId == id);
        Assert.NotNull(paused.PausedFor);
        Assert.InRange(paused.PausedFor.Value, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(61));

        Assert.Equal(UserAdminStatus.Done, await admin.Users.UnlockAsync(id));

        Assert.Null(Assert.Single((await admin.Users.ListAsync()).Users, u => u.UserId == id).PausedFor);
    }

    // ----- SetActive -----

    [SqlFact]
    public async Task Disabling_ends_the_session_and_blocks_login_until_enabled()
    {
        var (name, id) = await CreateUserAsync(Role.Operator);
        using var user = await SignedInAsync(name, Password);
        var userToken = user.SessionInternal.CopyToken()!;
        using var admin = await SignedInAsync(SharedDatabaseFixture.AdminName, SharedDatabaseFixture.AdminPassword);
        try
        {
            Assert.Equal(SessionCheck.Valid, await user.Auth.CheckSessionAsync());
            var auditBefore = await Db.CountAuditEventsAsync("UserDeactivated", userId: id);

            Assert.Equal(UserAdminStatus.Done, await admin.Users.SetActiveAsync(id, false));

            Assert.False(await Db.IsUserActiveAsync(id));
            Assert.Equal(0, await Db.CountUnrevokedSessionsAsync(id));
            Assert.Equal(auditBefore + 1, await Db.CountAuditEventsAsync("UserDeactivated", userId: id, actorUserId: admin.Session.CurrentUser!.UserId));

            // The user's open application notices and signs out.
            Assert.Equal(SessionCheck.Ended, await user.Auth.CheckSessionAsync());
            Assert.False(user.Session.IsAuthenticated);

            // Login fails exactly like a wrong password.
            using var again = Db.CreateApp();
            Assert.Equal(new LoginResult(LoginStatus.InvalidCredentials, null, null), await again.Auth.LoginAsync(name, Password));
            Assert.Equal(new LoginResult(LoginStatus.InvalidCredentials, null, null), await again.Auth.LoginAsync(name, "not the password"));

            Assert.Equal(UserAdminStatus.Done, await admin.Users.SetActiveAsync(id, true));
            Assert.True(await Db.IsUserActiveAsync(id));
            Assert.Equal(1, await Db.CountAuditEventsAsync("UserActivated", userId: id));

            // The old session stays dead after re-enabling.
            Assert.Null(await user.Repository.GetSessionAsync(userToken, CancellationToken.None));

            // A fresh login works (two failures above are below the limit).
            Assert.Equal(LoginStatus.Success, (await again.Auth.LoginAsync(name, Password)).Status);
        }
        finally
        {
            SessionContext.Zero(userToken);
        }
    }

    [SqlFact]
    public async Task Setting_the_same_value_writes_nothing()
    {
        var (_, id) = await CreateUserAsync(Role.Operator);
        using var admin = await SignedInAsync(SharedDatabaseFixture.AdminName, SharedDatabaseFixture.AdminPassword);

        var before = await Db.CountAuditRowsForUserAsync(id);
        Assert.Equal(UserAdminStatus.Done, await admin.Users.SetActiveAsync(id, true));
        Assert.Equal(before, await Db.CountAuditRowsForUserAsync(id));

        Assert.Equal(UserAdminStatus.Done, await admin.Users.SetActiveAsync(id, false));
        var afterDisable = await Db.CountAuditRowsForUserAsync(id);
        Assert.Equal(before + 1, afterDisable);
        Assert.Equal(UserAdminStatus.Done, await admin.Users.SetActiveAsync(id, false));
        Assert.Equal(afterDisable, await Db.CountAuditRowsForUserAsync(id));
        Assert.False(await Db.IsUserActiveAsync(id));
    }

    [SqlFact]
    public async Task Set_active_refuses_own_account_unknown_ids_operators_and_bad_input()
    {
        var (opName, opId) = await CreateUserAsync(Role.Operator);
        var (adminName, adminId) = await CreateUserAsync(Role.Admin);
        using var admin = await SignedInAsync(adminName, Password);
        using var op = await SignedInAsync(opName, Password);
        var adminToken = admin.SessionInternal.CopyToken()!;
        try
        {
            // Own account: the service answers locally, the procedure on its own.
            Assert.Equal(UserAdminStatus.OwnAccount, await admin.Users.SetActiveAsync(adminId, false));
            Assert.Equal((byte)3, await CallStatusAsync("app.usp_Users_SetActive", TokenParameter(adminToken), IntParameter("@UserId", adminId), BitParameter("@IsActive", false)));
            Assert.True(await Db.IsUserActiveAsync(adminId));

            var unknown = await Db.GetMaxUserIdAsync() + 1000;
            Assert.Equal(UserAdminStatus.NotFound, await admin.Users.SetActiveAsync(unknown, false));

            Assert.Equal(UserAdminStatus.NotAuthorized, await op.Users.SetActiveAsync(adminId, false));

            // NULL inputs (the service cannot send them): status 4, checked before own account and existence.
            Assert.Equal((byte)4, await CallStatusAsync("app.usp_Users_SetActive", TokenParameter(adminToken), IntParameter("@UserId", opId), BitParameter("@IsActive", null)));
            Assert.Equal((byte)4, await CallStatusAsync("app.usp_Users_SetActive", TokenParameter(adminToken), IntParameter("@UserId", null), BitParameter("@IsActive", false)));
            Assert.Equal((byte)4, await CallStatusAsync("app.usp_Users_SetActive", TokenParameter(adminToken), IntParameter("@UserId", adminId), BitParameter("@IsActive", null)));
            Assert.Equal((byte)2, await CallStatusAsync("app.usp_Users_SetActive", TokenParameter(adminToken), IntParameter("@UserId", unknown), BitParameter("@IsActive", false)));
            // Authorization comes first.
            Assert.Equal((byte)1, await CallStatusAsync("app.usp_Users_SetActive", TokenParameter(RandomNumberGenerator.GetBytes(32)), IntParameter("@UserId", null), BitParameter("@IsActive", null)));

            Assert.True(await Db.IsUserActiveAsync(opId));
            Assert.True(await Db.IsUserActiveAsync(adminId));
        }
        finally
        {
            SessionContext.Zero(adminToken);
        }
    }

    [SqlFact]
    public async Task Two_admins_disabling_each_other_at_once_never_both_succeed()
    {
        var (nameA, idA) = await CreateUserAsync(Role.Admin);
        var (nameB, idB) = await CreateUserAsync(Role.Admin);
        using var fixtureAdmin = await SignedInAsync(SharedDatabaseFixture.AdminName, SharedDatabaseFixture.AdminPassword);
        using var appA = Db.CreateApp();
        using var appB = Db.CreateApp();
        const int iterations = 25;

        var failures = new List<string>();
        for (var i = 0; i < iterations; i++)
        {
            Assert.Equal(UserAdminStatus.Done, await fixtureAdmin.Users.SetActiveAsync(idA, true));
            Assert.Equal(UserAdminStatus.Done, await fixtureAdmin.Users.SetActiveAsync(idB, true));
            Assert.Equal(LoginStatus.Success, (await appA.Auth.LoginAsync(nameA, Password)).Status);
            Assert.Equal(LoginStatus.Success, (await appB.Auth.LoginAsync(nameB, Password)).Status);
            var tokenA = appA.SessionInternal.CopyToken()!;
            var tokenB = appB.SessionInternal.CopyToken()!;
            try
            {
                using var start = new SemaphoreSlim(0);
                var a = Task.Run(async () =>
                {
                    await start.WaitAsync();
                    return await appA.AdminRepository.SetUserActiveAsync(tokenA, idB, false, CancellationToken.None);
                });
                var b = Task.Run(async () =>
                {
                    await start.WaitAsync();
                    return await appB.AdminRepository.SetUserActiveAsync(tokenB, idA, false, CancellationToken.None);
                });
                start.Release(2);

                // A deadlock or any other failure would surface here as an exception.
                var results = await Task.WhenAll(a, b);

                var activeA = await Db.IsUserActiveAsync(idA);
                var activeB = await Db.IsUserActiveAsync(idB);
                if (!activeA && !activeB)
                {
                    failures.Add($"iteration {i}: both disabled ({results[0]}, {results[1]})");
                }

                if (results.Count(r => r == SetUserActiveDbStatus.Done) != 1
                    || results.Count(r => r == SetUserActiveDbStatus.Unauthorized) != 1
                    || activeA == activeB)
                {
                    failures.Add($"iteration {i}: {results[0]}, {results[1]}, active A {activeA}, B {activeB}");
                }
            }
            finally
            {
                SessionContext.Zero(tokenA);
                SessionContext.Zero(tokenB);
            }
        }

        Assert.Empty(failures);
    }

    // ----- ResetPassword -----

    [SqlFact]
    public async Task Reset_password_changes_it_revokes_sessions_and_clears_the_pause()
    {
        var (name, id) = await CreateUserAsync(Role.Operator);
        using var user = await SignedInAsync(name, Password);
        using var admin = await SignedInAsync(SharedDatabaseFixture.AdminName, SharedDatabaseFixture.AdminPassword);
        await PauseAsync(name);

        Assert.Equal(UserAdminStatus.Done, await admin.Users.ResetPasswordAsync(id, name, NewPassword));

        Assert.Equal(0, await Db.CountUnrevokedSessionsAsync(id));
        Assert.Equal(SessionCheck.Ended, await user.Auth.CheckSessionAsync());
        Assert.False(user.Session.IsAuthenticated);
        Assert.Equal(1, await Db.CountAuditEventsAsync("PasswordReset", userId: id, actorUserId: admin.Session.CurrentUser!.UserId));

        using var again = Db.CreateApp();
        Assert.Equal(LoginStatus.InvalidCredentials, (await again.Auth.LoginAsync(name, Password)).Status);
        // Not paused any more, and the new password works.
        Assert.Equal(LoginStatus.Success, (await again.Auth.LoginAsync(name, NewPassword)).Status);
        Assert.DoesNotContain(NewPassword, admin.Logs.AllText, StringComparison.Ordinal);
    }

    [SqlFact]
    public async Task Reset_password_clears_the_pause_at_once()
    {
        var (name, id) = await CreateUserAsync(Role.Operator);
        await PauseAsync(name);
        using var admin = await SignedInAsync(SharedDatabaseFixture.AdminName, SharedDatabaseFixture.AdminPassword);

        Assert.Equal(UserAdminStatus.Done, await admin.Users.ResetPasswordAsync(id, name, NewPassword));

        using var again = Db.CreateApp();
        Assert.Equal(LoginStatus.Success, (await again.Auth.LoginAsync(name, NewPassword)).Status);
    }

    [SqlFact]
    public async Task Reset_password_refuses_own_account_operators_and_unknown_ids()
    {
        var (opName, opId) = await CreateUserAsync(Role.Operator);
        var (adminName, adminId) = await CreateUserAsync(Role.Admin);
        using var admin = await SignedInAsync(adminName, Password);
        using var op = await SignedInAsync(opName, Password);
        var adminToken = admin.SessionInternal.CopyToken()!;
        try
        {
            Assert.Equal(UserAdminStatus.OwnAccount, await admin.Users.ResetPasswordAsync(adminId, adminName, NewPassword));

            var salt = _hasher.GenerateSalt(10);
            var proof = await _hasher.ComputeProofAsync(NewPassword, salt, CancellationToken.None);
            Assert.Equal((byte)3, await CallResetAsync(adminToken, adminId, salt, proof));

            Assert.Equal(UserAdminStatus.NotAuthorized, await op.Users.ResetPasswordAsync(adminId, adminName, NewPassword));
            Assert.Equal(UserAdminStatus.NotFound, await admin.Users.ResetPasswordAsync(await Db.GetMaxUserIdAsync() + 1000, "nobody.here", NewPassword));
            Assert.Equal(UserAdminStatus.InvalidPassword, await admin.Users.ResetPasswordAsync(opId, opName, "short"));
        }
        finally
        {
            SessionContext.Zero(adminToken);
        }

        // Nothing changed: both old passwords still work.
        using var checkAdmin = await SignedInAsync(adminName, Password);
        using var checkOp = await SignedInAsync(opName, Password);
        Assert.Equal(0, await Db.CountAuditEventsAsync("PasswordReset", userId: adminId));
        Assert.Equal(0, await Db.CountAuditEventsAsync("PasswordReset", userId: opId));
    }

    [SqlFact]
    public async Task Direct_reset_calls_with_bad_salt_or_proof_are_rejected()
    {
        var (name, id) = await CreateUserAsync(Role.Operator);
        using var admin = await SignedInAsync(SharedDatabaseFixture.AdminName, SharedDatabaseFixture.AdminPassword);
        var adminId = admin.Session.CurrentUser!.UserId;
        var token = admin.SessionInternal.CopyToken()!;
        var storedSalt = await Db.GetStoredSaltAsync(name);
        try
        {
            var good = Salt(10);
            var cases = new (string Label, int? UserId, string? Salt, string? Proof)[]
            {
                ("salt cost 9", id, Salt(9), Proof(Salt(9))),
                ("salt cost 12 != BcryptWorkFactor 10", id, Salt(12), Proof(Salt(12))),
                ("salt cost 17", id, Salt(17), Proof(Salt(17))),
                ("salt with a bad character", id, good[..28] + "!", Proof(good[..28] + "!")),
                ("salt prefix $2x$", id, "$2x$" + good[4..], Proof("$2x$" + good[4..])),
                ("salt too short", id, good[..28], good[..28] + RandomAlphabet(32)),
                ("NULL salt", id, null, Proof(good)),
                ("proof not starting with its salt", id, good, Proof(Salt(10))),
                ("proof too short", id, good, Proof(good)[..59]),
                ("proof too long", id, good, Proof(good) + "a"),
                ("proof with a bad character", id, good, Proof(good)[..59] + "!"),
                ("NULL proof", id, good, null),
                ("NULL user id", null, good, Proof(good)),
                ("own account with a bad salt (input first)", adminId, Salt(12), Proof(Salt(12))),
            };

            var failures = new List<string>();
            foreach (var c in cases)
            {
                var status = await CallResetAsync(token, c.UserId, c.Salt, c.Proof);
                if (status != 4)
                {
                    failures.Add($"{c.Label}: status {status}");
                }
            }

            Assert.Empty(failures);
            Assert.Equal(storedSalt, await Db.GetStoredSaltAsync(name));
            Assert.Equal(0, await Db.CountAuditEventsAsync("PasswordReset", userId: id));

            // Authorization comes before input validity.
            Assert.Equal((byte)1, await CallResetAsync(RandomNumberGenerator.GetBytes(32), id, Salt(12), null));
        }
        finally
        {
            SessionContext.Zero(token);
        }

        using var check = await SignedInAsync(name, Password);
    }

    [SqlFact]
    public async Task Reset_works_for_a_disabled_account_which_stays_disabled()
    {
        var (name, id) = await CreateUserAsync(Role.Operator);
        using var admin = await SignedInAsync(SharedDatabaseFixture.AdminName, SharedDatabaseFixture.AdminPassword);
        Assert.Equal(UserAdminStatus.Done, await admin.Users.SetActiveAsync(id, false));

        Assert.Equal(UserAdminStatus.Done, await admin.Users.ResetPasswordAsync(id, name, NewPassword));
        Assert.False(await Db.IsUserActiveAsync(id));

        using var user = Db.CreateApp();
        Assert.Equal(LoginStatus.InvalidCredentials, (await user.Auth.LoginAsync(name, NewPassword)).Status);

        Assert.Equal(UserAdminStatus.Done, await admin.Users.SetActiveAsync(id, true));
        Assert.Equal(LoginStatus.Success, (await user.Auth.LoginAsync(name, NewPassword)).Status);
    }

    // ----- Unlock -----

    [SqlFact]
    public async Task Unlock_ends_the_pause_and_is_logged_only_when_something_was_cleared()
    {
        var (name, id) = await CreateUserAsync(Role.Operator);
        using var admin = await SignedInAsync(SharedDatabaseFixture.AdminName, SharedDatabaseFixture.AdminPassword);

        // Nothing to clear: done, no audit row.
        Assert.Equal(UserAdminStatus.Done, await admin.Users.UnlockAsync(id));
        Assert.Equal(0, await Db.CountAuditEventsAsync("UserUnlocked", userId: id));

        await PauseAsync(name);
        using var user = Db.CreateApp();
        Assert.Equal(LoginStatus.Throttled, (await user.Auth.LoginAsync(name, Password)).Status);

        Assert.Equal(UserAdminStatus.Done, await admin.Users.UnlockAsync(id));
        Assert.Equal(1, await Db.CountAuditEventsAsync("UserUnlocked", userId: id, actorUserId: admin.Session.CurrentUser!.UserId));

        Assert.Equal(LoginStatus.Success, (await user.Auth.LoginAsync(name, Password)).Status);

        // The successful login cleared the counter: a second unlock has nothing to clear.
        Assert.Equal(UserAdminStatus.Done, await admin.Users.UnlockAsync(id));
        Assert.Equal(1, await Db.CountAuditEventsAsync("UserUnlocked", userId: id));
    }

    [SqlFact]
    public async Task Unlock_refuses_operators_unknown_ids_and_the_callers_own_account()
    {
        var (opName, opId) = await CreateUserAsync(Role.Operator);
        var (adminName, adminId) = await CreateUserAsync(Role.Admin);
        var (otherOpName, _) = await CreateUserAsync(Role.Operator);
        await PauseAsync(opName);
        using var paused = Db.CreateApp();
        using var admin = await SignedInAsync(adminName, Password);
        using var otherOp = await SignedInAsync(otherOpName, Password);

        // An operator cannot unlock, neither through the service nor directly.
        Assert.Equal(UserAdminStatus.NotAuthorized, await otherOp.Users.UnlockAsync(opId));
        var opToken = otherOp.SessionInternal.CopyToken()!;
        try
        {
            Assert.Equal(UnlockUserDbStatus.Unauthorized, await otherOp.AdminRepository.UnlockUserAsync(opToken, opId, CancellationToken.None));
        }
        finally
        {
            SessionContext.Zero(opToken);
        }

        Assert.Equal((byte)1, await CallStatusAsync("app.usp_Users_Unlock", TokenParameter(RandomNumberGenerator.GetBytes(32)), IntParameter("@UserId", opId)));
        Assert.Equal(LoginStatus.Throttled, (await paused.Auth.LoginAsync(opName, Password)).Status);
        Assert.Equal(0, await Db.CountAuditEventsAsync("UserUnlocked", userId: opId));

        Assert.Equal(UserAdminStatus.NotFound, await admin.Users.UnlockAsync(await Db.GetMaxUserIdAsync() + 1000));
        Assert.Equal((byte)2, await CallUnlockAsync(admin, null));

        // Not on the caller's own account: the attempt limit protects it against its own stolen token.
        Assert.Equal(UserAdminStatus.OwnAccount, await admin.Users.UnlockAsync(adminId));
        Assert.Equal((byte)3, await CallUnlockAsync(admin, adminId));
        Assert.Equal(0, await Db.CountAuditEventsAsync("UserUnlocked", userId: adminId));
    }

    // ----- Preferences -----

    [SqlFact]
    public async Task Preferences_round_trip_for_both_roles_with_one_row_per_user()
    {
        var (opName, opId) = await CreateUserAsync(Role.Operator);
        var (adminName, adminId) = await CreateUserAsync(Role.Admin);
        using var op = await SignedInAsync(opName, Password);
        using var admin = await SignedInAsync(adminName, Password);

        Assert.Null(await op.Preferences.LoadAsync());
        Assert.Null(await admin.Preferences.LoadAsync());

        Assert.True(await op.Preferences.SaveAsync(new UserPreferences(AppLanguage.Romanian, AppTheme.Dark)));
        Assert.True(await admin.Preferences.SaveAsync(new UserPreferences(AppLanguage.English, AppTheme.Dark)));
        Assert.Equal(new UserPreferences(AppLanguage.Romanian, AppTheme.Dark), await op.Preferences.LoadAsync());
        Assert.Equal(new UserPreferences(AppLanguage.English, AppTheme.Dark), await admin.Preferences.LoadAsync());

        Assert.True(await op.Preferences.SaveAsync(new UserPreferences(AppLanguage.English, AppTheme.Light)));
        Assert.Equal(new UserPreferences(AppLanguage.English, AppTheme.Light), await op.Preferences.LoadAsync());
        Assert.Equal(1, await Db.CountPreferencesRowsAsync(opId));
        Assert.Equal(1, await Db.CountPreferencesRowsAsync(adminId));

        // A new login of the same user sees the stored values.
        using var opAgain = await SignedInAsync(opName, Password);
        Assert.Equal(new UserPreferences(AppLanguage.English, AppTheme.Light), await opAgain.Preferences.LoadAsync());

        using var signedOut = Db.CreateApp();
        Assert.Null(await signedOut.Preferences.LoadAsync());
        Assert.False(await signedOut.Preferences.SaveAsync(new UserPreferences(AppLanguage.English, AppTheme.Light)));
    }

    [SqlFact]
    public async Task Preferences_belong_to_the_session_user_only()
    {
        var (nameA, idA) = await CreateUserAsync(Role.Operator);
        var (nameB, idB) = await CreateUserAsync(Role.Operator);
        using var a = await SignedInAsync(nameA, Password);
        using var b = await SignedInAsync(nameB, Password);

        Assert.True(await a.Preferences.SaveAsync(new UserPreferences(AppLanguage.Romanian, AppTheme.Dark)));
        Assert.Null(await b.Preferences.LoadAsync());

        Assert.True(await b.Preferences.SaveAsync(new UserPreferences(AppLanguage.English, AppTheme.Light)));
        Assert.Equal(new UserPreferences(AppLanguage.Romanian, AppTheme.Dark), await a.Preferences.LoadAsync());
        Assert.Equal(new UserPreferences(AppLanguage.English, AppTheme.Light), await b.Preferences.LoadAsync());
        Assert.Equal(1, await Db.CountPreferencesRowsAsync(idA));
        Assert.Equal(1, await Db.CountPreferencesRowsAsync(idB));
    }

    [SqlFact]
    public async Task Direct_preference_calls_accept_only_exact_values_and_need_a_session()
    {
        var (name, id) = await CreateUserAsync(Role.Operator);
        using var user = await SignedInAsync(name, Password);
        var token = user.SessionInternal.CopyToken()!;
        try
        {
            var cases = new (string? Language, string? Theme)[]
            {
                ("EN", "Light"), ("en ", "Light"), (" en", "Light"), ("fr", "Light"), (null, "Light"), ("", "Light"),
                ("en", "dark"), ("en", "Dark "), ("en", "LIGHT"), ("en", null), ("en", ""), ("en", "Blue"),
            };

            var failures = new List<string>();
            foreach (var (language, theme) in cases)
            {
                var status = await CallStatusAsync("app.usp_Preferences_Set", TokenParameter(token), VarChar("@Language", 5, language), VarChar("@Theme", 10, theme));
                if (status != 2)
                {
                    failures.Add($"'{language ?? "NULL"}' / '{theme ?? "NULL"}': status {status}");
                }
            }

            Assert.Empty(failures);
            Assert.Equal(0, await Db.CountPreferencesRowsAsync(id));

            // Sanity: exact values are accepted.
            Assert.Equal((byte)0, await CallStatusAsync("app.usp_Preferences_Set", TokenParameter(token), VarChar("@Language", 5, "ro"), VarChar("@Theme", 10, "Dark")));
            var row = await Db.CallAsAppAsync("app.usp_Preferences_Get", TokenParameter(token));
            Assert.NotNull(row);
            Assert.Equal("ro", row["Language"]);
            Assert.Equal("Dark", row["Theme"]);
        }
        finally
        {
            SessionContext.Zero(token);
        }

        // A random token: no row from Get, status 1 from Set, nothing written.
        var invented = RandomNumberGenerator.GetBytes(32);
        var rowsBefore = await Db.CountPreferencesRowsAsync();
        var auditBefore = await Db.CountAuditRowsAsync();
        var sets = await Db.CallAsAppAllAsync("app.usp_Preferences_Get", TokenParameter(invented));
        Assert.Empty(Assert.Single(sets));
        Assert.Equal((byte)1, await CallStatusAsync("app.usp_Preferences_Set", TokenParameter(invented), VarChar("@Language", 5, "en"), VarChar("@Theme", 10, "Light")));
        Assert.Equal(rowsBefore, await Db.CountPreferencesRowsAsync());
        Assert.Equal(auditBefore, await Db.CountAuditRowsAsync());
    }

    [SqlFact]
    public async Task Preferences_of_an_ended_session_are_refused()
    {
        var (name, id) = await CreateUserAsync(Role.Operator);
        using var user = await SignedInAsync(name, Password);
        Assert.True(await user.Preferences.SaveAsync(new UserPreferences(AppLanguage.Romanian, AppTheme.Dark)));

        await Db.ExpireSessionsByIdleAsync(id);

        Assert.Null(await user.Preferences.LoadAsync());
        Assert.False(await user.Preferences.SaveAsync(new UserPreferences(AppLanguage.English, AppTheme.Light)));
    }

    // ----- Privileges -----

    [SqlFact]
    public async Task Application_login_cannot_touch_preferences_table_or_internal_procedures()
    {
        var connection = new SqlConnection(Db.AppConnectionString);
        await using (connection.ConfigureAwait(false))
        {
            await connection.OpenAsync();
            foreach (var sql in new[]
            {
                "SELECT TOP (1) * FROM dbo.UserPreferences;",
                "UPDATE dbo.UserPreferences SET Theme = 'Dark';",
                "INSERT INTO dbo.UserPreferences (UserId, Language, Theme, UpdatedAt) VALUES (1, 'en', 'Dark', SYSUTCDATETIME());",
                "DECLARE @Id int, @Key varchar(50); DECLARE @Now datetime2(3) = SYSUTCDATETIME(); EXEC internal.usp_Session_RequireAdmin 0x00, @Now, @Id OUTPUT, @Key OUTPUT;",
            })
            {
                using var command = new SqlCommand(sql, connection);
                var ex = await Assert.ThrowsAsync<SqlException>(() => command.ExecuteNonQueryAsync());
                Assert.Equal(229, ex.Number);
            }
        }
    }

    // ----- CheckSessionAsync -----

    [SqlFact]
    public async Task Check_session_keeps_a_live_session_alive()
    {
        var (name, id) = await CreateUserAsync(Role.Operator);
        using var user = await SignedInAsync(name, Password);
        var idle = await Db.GetSessionIdleMinutesAsync();
        await Db.SetSessionsLastSeenMinutesAgoAsync(id, idle - 1);

        Assert.Equal(SessionCheck.Valid, await user.Auth.CheckSessionAsync());
        Assert.True(user.Session.IsAuthenticated);
        Assert.InRange(await Db.SecondsSinceLastSeenAsync(id), 0, 60);

        using var signedOut = Db.CreateApp();
        Assert.Equal(SessionCheck.NotSignedIn, await signedOut.Auth.CheckSessionAsync());
    }

    public enum SessionEnd
    {
        Revoked,
        Disabled,
        IdleExpired,
    }

    [SqlTheory]
    [InlineData(SessionEnd.Revoked)]
    [InlineData(SessionEnd.Disabled)]
    [InlineData(SessionEnd.IdleExpired)]
    public async Task Check_session_signs_out_when_the_server_ended_it(SessionEnd how)
    {
        var (name, id) = await CreateUserAsync(Role.Operator);
        using var user = await SignedInAsync(name, Password);
        var changed = 0;
        user.Session.Changed += (_, _) => Interlocked.Increment(ref changed);

        switch (how)
        {
            case SessionEnd.Revoked:
                using (var admin = await SignedInAsync(SharedDatabaseFixture.AdminName, SharedDatabaseFixture.AdminPassword))
                {
                    Assert.Equal(UserAdminStatus.Done, await admin.Users.ResetPasswordAsync(id, name, NewPassword));
                }

                break;
            case SessionEnd.Disabled:
                await Db.DeactivateUserAsync(id);
                break;
            default:
                await Db.ExpireSessionsByIdleAsync(id);
                break;
        }

        Assert.Equal(SessionCheck.Ended, await user.Auth.CheckSessionAsync());
        Assert.False(user.Session.IsAuthenticated);
        Assert.Null(user.Session.CurrentUser);
        Assert.Equal(1, changed);
        Assert.Equal(SessionCheck.NotSignedIn, await user.Auth.CheckSessionAsync());
    }

    // ----- Secrets never reach plans -----

    [SqlFact]
    public async Task Admin_and_preference_secrets_never_reach_query_store_or_cached_plans()
    {
        await using var database = await SqlTestDatabase.CreateAsync(workFactor: 10);
        await database.EnableQueryStoreAsync();
        CapturingAuthRepository? authCapture = null;
        var adminCapture = new CapturingAdminRepository();
        using var app = database.CreateApp(services =>
        {
            services.AddSingleton<IAuthRepository>(sp =>
                authCapture = new CapturingAuthRepository(new SqlAuthRepository(sp.GetRequiredService<SqlConnectionFactory>())));
            services.AddSingleton<IUserAdminRepository>(sp =>
                adminCapture.Wrap(new SqlAuthRepository(sp.GetRequiredService<SqlConnectionFactory>())));
            services.AddSingleton<IPreferencesRepository>(sp =>
                adminCapture.Wrap(new SqlAuthRepository(sp.GetRequiredService<SqlConnectionFactory>())));
        });
        using var operatorApp = database.CreateApp();

        Assert.Equal(CreateUserStatus.Created, await app.Auth.CreateFirstAdminAsync("Qs2.Admin", "qs2 admin password 1"));
        Assert.Equal(LoginStatus.Success, (await app.Auth.LoginAsync("Qs2.Admin", "qs2 admin password 1")).Status);
        Assert.Equal(CreateUserStatus.Created, await app.Auth.CreateUserAsync("Qs2.Operator", "qs2 operator password", Role.Operator));
        var operatorId = (await app.Users.ListAsync()).Users.Single(u => u.Username == "Qs2.Operator").UserId;

        // Pause the operator so that List and Unlock have a throttle row to find.
        for (var i = 0; i < 6; i++)
        {
            await operatorApp.Auth.LoginAsync("Qs2.Operator", "not the password");
        }

        var listed = await app.Users.ListAsync();
        Assert.NotNull(listed.Users.Single(u => u.UserId == operatorId).PausedFor);
        Assert.Equal(UserAdminStatus.Done, await app.Users.UnlockAsync(operatorId));
        Assert.Equal(UserAdminStatus.Done, await app.Users.SetActiveAsync(operatorId, false));
        Assert.Equal(UserAdminStatus.Done, await app.Users.SetActiveAsync(operatorId, true));
        Assert.Equal(UserAdminStatus.Done, await app.Users.ResetPasswordAsync(operatorId, "Qs2.Operator", "qs2 operator password 2"));
        Assert.Null(await app.Preferences.LoadAsync());
        Assert.True(await app.Preferences.SaveAsync(new UserPreferences(AppLanguage.Romanian, AppTheme.Dark)));
        Assert.True(await app.Preferences.SaveAsync(new UserPreferences(AppLanguage.English, AppTheme.Light)));
        Assert.Equal(new UserPreferences(AppLanguage.English, AppTheme.Light), await app.Preferences.LoadAsync());
        Assert.Equal(SessionCheck.Valid, await app.Auth.CheckSessionAsync());

        // The operator: the unauthorized path of the admin check, and preferences for another role.
        Assert.Equal(LoginStatus.Success, (await operatorApp.Auth.LoginAsync("Qs2.Operator", "qs2 operator password 2")).Status);
        var operatorToken = operatorApp.SessionInternal.CopyToken()!;
        try
        {
            adminCapture.TokensHex.Add(Convert.ToHexString(operatorToken));
            Assert.Equal(ListUsersDbStatus.Unauthorized, (await operatorApp.AdminRepository.ListUsersAsync(operatorToken, CancellationToken.None)).Status);
            Assert.True(await operatorApp.Preferences.SaveAsync(new UserPreferences(AppLanguage.Romanian, AppTheme.Light)));
        }
        finally
        {
            SessionContext.Zero(operatorToken);
        }

        await app.Auth.LogoutAsync();
        await database.FlushQueryStoreAsync();

        // Sanity: each source is populated and searchable, so a zero below is meaningful.
        async Task CallAgainAsync()
        {
            // Refused calls (nobody's token): enough to put both procedures' plans back in the cache.
            await database.CallAsAppAsync("app.usp_Preferences_Get", TokenParameter(RandomNumberGenerator.GetBytes(32)));
            await database.CallAsAppAsync(
                "app.usp_Users_ResetPassword",
                TokenParameter(RandomNumberGenerator.GetBytes(32)),
                IntParameter("@UserId", int.MaxValue),
                VarChar("@Salt", 29, "$2a$10$" + new string('a', 22)),
                VarChar("@Proof", 100, "$2a$10$" + new string('a', 22) + new string('b', 31)));
        }

        var table = await database.SearchPlansPopulatedAsync("UserPreferences", s => s.QueryStorePlans > 0 && s.QueryStoreTexts > 0 && s.CachedPlans > 0, CallAgainAsync);
        var throttle = await database.SearchPlansPopulatedAsync("LoginThrottle", s => s.QueryStorePlans > 0, CallAgainAsync);
        var procedure = await database.SearchPlansPopulatedAsync("usp_Users_ResetPassword", s => s.CachedSqlTexts > 0, CallAgainAsync);
        output.WriteLine($"sanity: {table} / {throttle} / {procedure}");
        Assert.True(table.QueryStorePlans > 0, "Query Store has no plan mentioning UserPreferences.");
        Assert.True(table.QueryStoreTexts > 0, "Query Store has no query text mentioning UserPreferences.");
        Assert.True(table.CachedPlans > 0, "The plan cache has no plan mentioning UserPreferences.");
        Assert.True(throttle.QueryStorePlans > 0, "Query Store has no plan mentioning LoginThrottle.");
        Assert.True(procedure.CachedSqlTexts > 0, "The plan cache has no SQL text for usp_Users_ResetPassword.");

        Assert.NotNull(authCapture);
        var proofs = adminCapture.Proofs.Distinct(StringComparer.Ordinal).ToList();
        var tokens = adminCapture.TokensHex.Concat(authCapture.TokensHex).Distinct(StringComparer.Ordinal).ToList();
        output.WriteLine($"reset proofs {proofs.Count}; tokens {tokens.Count}");
        Assert.Single(proofs);
        Assert.True(adminCapture.TokensHex.Distinct(StringComparer.Ordinal).Count() >= 2, "Expected the admin's and the operator's tokens.");

        var secrets = proofs.Select(p => ("reset proof", p))
            .Concat(tokens.Select(t => ("token", t)))
            .Append(("EnumerationSecret", await database.GetEnumerationSecretHexAsync()));

        var leaks = new List<string>();
        foreach (var (kind, secret) in secrets)
        {
            var found = await database.SearchPlansAsync(secret);
            if (found.Total > 0)
            {
                leaks.Add($"{kind} found: {found}");
            }
        }

        Assert.Empty(leaks);
    }

    // ----- helpers -----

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
        var name = UniqueName(role == Role.Admin ? "uadm" : "uop");
        Assert.Equal(CreateUserStatus.Created, await admin.Auth.CreateUserAsync(name, Password, role));
        return (name, await Db.GetUserIdAsync(name));
    }

    /// <summary>Five wrong passwords, then the sixth attempt starts the pause.</summary>
    private async Task PauseAsync(string username)
    {
        using var attacker = Db.CreateApp();
        for (var i = 0; i < 5; i++)
        {
            Assert.Equal(LoginStatus.InvalidCredentials, (await attacker.Auth.LoginAsync(username, "not the password")).Status);
        }

        Assert.Equal(LoginStatus.Throttled, (await attacker.Auth.LoginAsync(username, "not the password")).Status);
    }

    private async Task<byte> CallStatusAsync(string procedure, params SqlParameter[] parameters)
    {
        var row = await Db.CallAsAppAsync(procedure, parameters);
        Assert.NotNull(row);
        return (byte)row["Status"]!;
    }

    private Task<byte> CallResetAsync(byte[] token, int? userId, string? salt, string? proof) =>
        CallStatusAsync(
            "app.usp_Users_ResetPassword",
            TokenParameter(token),
            IntParameter("@UserId", userId),
            VarChar("@Salt", 29, salt),
            VarChar("@Proof", 100, proof));

    private async Task<byte> CallUnlockAsync(TestApp admin, int? userId)
    {
        var token = admin.SessionInternal.CopyToken()!;
        try
        {
            return await CallStatusAsync("app.usp_Users_Unlock", TokenParameter(token), IntParameter("@UserId", userId));
        }
        finally
        {
            SessionContext.Zero(token);
        }
    }

    /// <summary>A salt of the right shape with any two-digit cost (BCrypt never runs on it).</summary>
    private static string Salt(int cost) =>
        string.Create(CultureInfo.InvariantCulture, $"$2a${cost:D2}$") + RandomAlphabet(22);

    /// <summary>A proof of the right shape for <paramref name="salt"/> (the server only checks the shape).</summary>
    private static string Proof(string salt) => salt + RandomAlphabet(31);

    private static string RandomAlphabet(int length) =>
        new(Enumerable.Range(0, length).Select(_ => BcryptAlphabet[RandomNumberGenerator.GetInt32(BcryptAlphabet.Length)]).ToArray());

    private static SqlParameter TokenParameter(byte[] token) => new("@SessionToken", SqlDbType.Binary, 32) { Value = token };

    private static SqlParameter IntParameter(string name, int? value) => new(name, SqlDbType.Int) { Value = (object?)value ?? DBNull.Value };

    private static SqlParameter BitParameter(string name, bool? value) => new(name, SqlDbType.Bit) { Value = (object?)value ?? DBNull.Value };

    private static SqlParameter VarChar(string name, int size, string? value) => new(name, SqlDbType.VarChar, size) { Value = (object?)value ?? DBNull.Value };

    /// <summary>
    /// Records every session token sent to the admin and preference procedures, and every reset
    /// proof (as hex / text, before the services zero their copies).
    /// </summary>
    private sealed class CapturingAdminRepository
    {
        public ConcurrentBag<string> Proofs { get; } = [];

        public ConcurrentBag<string> TokensHex { get; } = [];

        public Decorator Wrap(SqlAuthRepository inner) => new(inner, this);

        internal sealed class Decorator(SqlAuthRepository inner, CapturingAdminRepository capture) : IUserAdminRepository, IPreferencesRepository
        {
            public Task<UserListRecord> ListUsersAsync(byte[] sessionToken, CancellationToken cancellationToken)
            {
                capture.TokensHex.Add(Convert.ToHexString(sessionToken));
                return inner.ListUsersAsync(sessionToken, cancellationToken);
            }

            public Task<SetUserActiveDbStatus> SetUserActiveAsync(byte[] sessionToken, int userId, bool isActive, CancellationToken cancellationToken)
            {
                capture.TokensHex.Add(Convert.ToHexString(sessionToken));
                return inner.SetUserActiveAsync(sessionToken, userId, isActive, cancellationToken);
            }

            public Task<ResetPasswordDbStatus> ResetPasswordAsync(byte[] sessionToken, int userId, string salt, string proof, CancellationToken cancellationToken)
            {
                capture.TokensHex.Add(Convert.ToHexString(sessionToken));
                capture.Proofs.Add(proof);
                return inner.ResetPasswordAsync(sessionToken, userId, salt, proof, cancellationToken);
            }

            public Task<UnlockUserDbStatus> UnlockUserAsync(byte[] sessionToken, int userId, CancellationToken cancellationToken)
            {
                capture.TokensHex.Add(Convert.ToHexString(sessionToken));
                return inner.UnlockUserAsync(sessionToken, userId, cancellationToken);
            }

            public Task<PreferencesRecord?> GetPreferencesAsync(byte[] sessionToken, CancellationToken cancellationToken)
            {
                capture.TokensHex.Add(Convert.ToHexString(sessionToken));
                return inner.GetPreferencesAsync(sessionToken, cancellationToken);
            }

            public Task<SetPreferencesDbStatus> SetPreferencesAsync(byte[] sessionToken, UserPreferences preferences, CancellationToken cancellationToken)
            {
                capture.TokensHex.Add(Convert.ToHexString(sessionToken));
                return inner.SetPreferencesAsync(sessionToken, preferences, cancellationToken);
            }
        }
    }
}
