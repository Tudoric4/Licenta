using Licenta.Core.Auth;
using Licenta.Core.Data;
using Licenta.Core.Users;
using Licenta.Tests.Fakes;

namespace Licenta.Tests.Users;

public sealed class UserAdminServiceTests : IDisposable
{
    private const string GoodPassword = "a long enough password";
    private static readonly AuthenticatedUser Admin = new(1, "Admin.User", Role.Admin);

    private readonly FakeUserAdminRepository _repository = new();
    private readonly FakeAuthRepository _authRepository = new();
    private readonly FakePasswordHasher _hasher = new();
    private readonly SessionContext _session = new();
    private readonly ListLoggerProvider _logs = new();
    private readonly UserAdminService _service;

    public void Dispose() => _logs.Dispose();

    public UserAdminServiceTests()
    {
        _service = new UserAdminService(_repository, _authRepository, _hasher, _session, _logs.CreateLogger<UserAdminService>());
    }

    private byte[] SignIn(AuthenticatedUser? user = null)
    {
        var token = FakeAuthRepository.NewToken();
        _session.SignIn(user ?? Admin, token);
        return token;
    }

    private void AssertTokensZeroed()
    {
        Assert.NotEmpty(_repository.ReceivedTokens);
        Assert.All(_repository.ReceivedTokens, token => Assert.All(token, b => Assert.Equal(0, b)));
    }

    // ----- Authorization done locally -----

    [Fact]
    public async Task ListAsync_when_signed_out_is_not_authorized_and_skips_the_repository()
    {
        var result = await _service.ListAsync();

        Assert.False(result.Authorized);
        Assert.Empty(result.Users);
        Assert.Empty(_repository.Calls);
    }

    [Fact]
    public async Task ListAsync_as_operator_is_not_authorized_and_skips_the_repository()
    {
        SignIn(new AuthenticatedUser(2, "op", Role.Operator));

        var result = await _service.ListAsync();

        Assert.False(result.Authorized);
        Assert.Empty(result.Users);
        Assert.Empty(_repository.Calls);
    }

    [Fact]
    public async Task Every_write_operation_without_an_admin_session_returns_not_authorized_without_calling_anything()
    {
        // Signed out first, then as an operator.
        foreach (var user in new AuthenticatedUser?[] { null, new AuthenticatedUser(2, "op", Role.Operator) })
        {
            if (user is not null)
            {
                SignIn(user);
            }

            Assert.Equal(UserAdminStatus.NotAuthorized, await _service.SetActiveAsync(5, false));
            Assert.Equal(UserAdminStatus.NotAuthorized, await _service.ResetPasswordAsync(5, "target", GoodPassword));
            Assert.Equal(UserAdminStatus.NotAuthorized, await _service.UnlockAsync(5));
        }

        Assert.Empty(_repository.Calls);
        Assert.Empty(_authRepository.Calls);
    }

    [Fact]
    public async Task Operator_attempt_is_logged_as_not_authorized()
    {
        SignIn(new AuthenticatedUser(2, "op", Role.Operator));

        await _service.UnlockAsync(5);

        Assert.True(_logs.Contains(1050));
    }

    // ----- List -----

    [Fact]
    public async Task ListAsync_maps_rows_to_summaries()
    {
        SignIn();
        var created = new DateTime(2026, 2, 1, 8, 0, 0, DateTimeKind.Utc);
        var login = new DateTime(2026, 3, 1, 9, 0, 0, DateTimeKind.Utc);
        _repository.ListResult = new UserListRecord(
            ListUsersDbStatus.Ok,
            [
                new UserRow(1, "Admin.User", Role.Admin, true, created, login, null),
                new UserRow(2, "op", Role.Operator, false, created, null, 90),
            ]);

        var result = await _service.ListAsync();

        Assert.True(result.Authorized);
        Assert.Equal(2, result.Users.Count);
        Assert.Equal(new UserSummary(1, "Admin.User", Role.Admin, true, created, login, null), result.Users[0]);
        Assert.Equal(new UserSummary(2, "op", Role.Operator, false, created, null, TimeSpan.FromSeconds(90)), result.Users[1]);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(0)]
    [InlineData(-5)]
    public async Task ListAsync_gives_no_pause_for_null_or_non_positive_seconds(int? seconds)
    {
        SignIn();
        _repository.ListResult = new UserListRecord(
            ListUsersDbStatus.Ok,
            [new UserRow(2, "op", Role.Operator, true, DateTime.UnixEpoch, null, seconds)]);

        var result = await _service.ListAsync();

        Assert.Null(Assert.Single(result.Users).PausedFor);
    }

    [Fact]
    public async Task ListAsync_gives_a_pause_for_one_second()
    {
        SignIn();
        _repository.ListResult = new UserListRecord(
            ListUsersDbStatus.Ok,
            [new UserRow(2, "op", Role.Operator, true, DateTime.UnixEpoch, null, 1)]);

        var result = await _service.ListAsync();

        Assert.Equal(TimeSpan.FromSeconds(1), Assert.Single(result.Users).PausedFor);
    }

    [Fact]
    public async Task ListAsync_returns_not_authorized_when_the_database_refuses()
    {
        SignIn();
        _repository.ListResult = new UserListRecord(ListUsersDbStatus.Unauthorized, []);

        var result = await _service.ListAsync();

        Assert.False(result.Authorized);
        Assert.Empty(result.Users);
        Assert.True(_logs.Contains(1050));
    }

    // ----- Own account -----

    [Fact]
    public async Task SetActiveAsync_on_the_callers_own_id_returns_own_account_without_calling_the_repository()
    {
        SignIn();

        var status = await _service.SetActiveAsync(Admin.UserId, false);

        Assert.Equal(UserAdminStatus.OwnAccount, status);
        Assert.Empty(_repository.Calls);
    }

    [Fact]
    public async Task ResetPasswordAsync_on_the_callers_own_id_returns_own_account_without_hashing_or_calling_the_repository()
    {
        SignIn();

        var status = await _service.ResetPasswordAsync(Admin.UserId, Admin.Username, GoodPassword);

        Assert.Equal(UserAdminStatus.OwnAccount, status);
        Assert.Empty(_repository.Calls);
        Assert.Empty(_authRepository.Calls);
        Assert.Equal(0, _hasher.ProofCount);
    }

    // ----- Status mapping -----

    [Theory]
    [InlineData((int)SetUserActiveDbStatus.Done, UserAdminStatus.Done)]
    [InlineData((int)SetUserActiveDbStatus.Unauthorized, UserAdminStatus.NotAuthorized)]
    [InlineData((int)SetUserActiveDbStatus.NotFound, UserAdminStatus.NotFound)]
    [InlineData((int)SetUserActiveDbStatus.OwnAccount, UserAdminStatus.OwnAccount)]
    public async Task SetActiveAsync_maps_the_database_status(int db, UserAdminStatus expected)
    {
        SignIn();
        _repository.SetActiveStatus = (SetUserActiveDbStatus)db;

        var status = await _service.SetActiveAsync(5, false);

        Assert.Equal(expected, status);
        Assert.Equal((5, false), _repository.LastSetActive);
    }

    [Fact]
    public async Task SetActiveAsync_passes_the_requested_state()
    {
        SignIn();

        await _service.SetActiveAsync(5, true);

        Assert.Equal((5, true), _repository.LastSetActive);
    }

    [Fact]
    public async Task SetActiveAsync_invalid_input_from_the_database_is_a_contract_violation()
    {
        SignIn();
        _repository.SetActiveStatus = SetUserActiveDbStatus.InvalidInput;

        await Assert.ThrowsAsync<DataAccessException>(() => _service.SetActiveAsync(5, false));
        AssertTokensZeroed();
    }

    [Theory]
    [InlineData((int)ResetPasswordDbStatus.Done, UserAdminStatus.Done)]
    [InlineData((int)ResetPasswordDbStatus.Unauthorized, UserAdminStatus.NotAuthorized)]
    [InlineData((int)ResetPasswordDbStatus.NotFound, UserAdminStatus.NotFound)]
    [InlineData((int)ResetPasswordDbStatus.OwnAccount, UserAdminStatus.OwnAccount)]
    [InlineData((int)ResetPasswordDbStatus.InvalidInput, UserAdminStatus.InvalidPassword)]
    public async Task ResetPasswordAsync_maps_the_database_status(int db, UserAdminStatus expected)
    {
        SignIn();
        _repository.ResetStatus = (ResetPasswordDbStatus)db;

        var status = await _service.ResetPasswordAsync(5, "target", GoodPassword);

        Assert.Equal(expected, status);
    }

    [Theory]
    [InlineData((int)UnlockUserDbStatus.Done, UserAdminStatus.Done)]
    [InlineData((int)UnlockUserDbStatus.Unauthorized, UserAdminStatus.NotAuthorized)]
    [InlineData((int)UnlockUserDbStatus.NotFound, UserAdminStatus.NotFound)]
    public async Task UnlockAsync_maps_the_database_status(int db, UserAdminStatus expected)
    {
        SignIn();
        _repository.UnlockStatus = (UnlockUserDbStatus)db;

        var status = await _service.UnlockAsync(5);

        Assert.Equal(expected, status);
        Assert.Equal(5, _repository.LastUnlockUserId);
    }

    [Fact]
    public async Task UnlockAsync_on_the_callers_own_id_is_refused_without_calling_the_repository()
    {
        SignIn();

        var status = await _service.UnlockAsync(Admin.UserId);

        Assert.Equal(UserAdminStatus.OwnAccount, status);
        Assert.Null(_repository.LastUnlockUserId);
    }

    // ----- Password reset -----

    [Theory]
    [InlineData("short")]
    [InlineData("123456789")]
    [InlineData("")]
    public async Task ResetPasswordAsync_rejects_a_too_short_password_before_hashing(string password)
    {
        SignIn();

        var status = await _service.ResetPasswordAsync(5, "target", password);

        Assert.Equal(UserAdminStatus.InvalidPassword, status);
        Assert.Equal(0, _hasher.ProofCount);
        Assert.Empty(_hasher.SaltWorkFactors);
        Assert.Empty(_repository.Calls);
        Assert.Empty(_authRepository.Calls);
    }

    [Theory]
    [InlineData("target.account", "TARGET.ACCOUNT")]
    [InlineData("Target.Account", "target.account")]
    public async Task ResetPasswordAsync_rejects_a_password_equal_to_the_username_ignoring_case(string username, string password)
    {
        SignIn();

        var status = await _service.ResetPasswordAsync(5, username, password);

        Assert.Equal(UserAdminStatus.InvalidPassword, status);
        Assert.Equal(0, _hasher.ProofCount);
        Assert.Empty(_repository.Calls);
    }

    [Fact]
    public async Task ResetPasswordAsync_rejects_a_too_long_password_before_hashing()
    {
        SignIn();

        var status = await _service.ResetPasswordAsync(5, "target", new string('x', PasswordRules.MaxLength + 1));

        Assert.Equal(UserAdminStatus.InvalidPassword, status);
        Assert.Equal(0, _hasher.ProofCount);
    }

    [Fact]
    public async Task ResetPasswordAsync_uses_the_work_factor_of_the_app_state_and_sends_salt_and_proof()
    {
        SignIn();
        _authRepository.State = new AppStateRecord(1, true, 13);

        var status = await _service.ResetPasswordAsync(5, "target", GoodPassword);

        Assert.Equal(UserAdminStatus.Done, status);
        Assert.Equal(13, Assert.Single(_hasher.SaltWorkFactors));
        var expectedSalt = FakePasswordHasher.SaltFor(13);
        var reset = _repository.LastReset!.Value;
        Assert.Equal(5, reset.UserId);
        Assert.Equal(expectedSalt, reset.Salt);
        Assert.Equal(FakePasswordHasher.ProofFor(GoodPassword, expectedSalt), reset.Proof);
        Assert.Equal(1, _hasher.ProofCount);
    }

    [Fact]
    public async Task ResetPasswordAsync_does_not_log_the_password()
    {
        SignIn();

        await _service.ResetPasswordAsync(5, "target", GoodPassword);

        Assert.DoesNotContain(GoodPassword, _logs.AllText, StringComparison.Ordinal);
        Assert.True(_logs.Contains(1052));
    }

    [Fact]
    public async Task ResetPasswordAsync_rejects_null_arguments()
    {
        await Assert.ThrowsAsync<ArgumentNullException>(() => _service.ResetPasswordAsync(5, null!, GoodPassword));
        await Assert.ThrowsAsync<ArgumentNullException>(() => _service.ResetPasswordAsync(5, "target", null!));
    }

    // ----- Token handling -----

    [Fact]
    public async Task Every_operation_zeroes_the_token_copy_it_used()
    {
        SignIn();

        await _service.ListAsync();
        await _service.SetActiveAsync(5, false);
        await _service.ResetPasswordAsync(5, "target", GoodPassword);
        await _service.UnlockAsync(5);

        Assert.Equal(4, _repository.ReceivedTokens.Count);
        AssertTokensZeroed();
    }

    [Fact]
    public async Task Operations_leave_the_sessions_own_token_intact()
    {
        var token = SignIn();
        var expected = (byte[])token.Clone();

        await _service.ListAsync();
        await _service.UnlockAsync(5);

        Assert.Equal(expected, _session.CopyToken());
    }

    [Fact]
    public async Task Token_copies_are_zeroed_when_the_repository_throws()
    {
        SignIn();
        _repository.Exception = new DataAccessException("db", new InvalidOperationException());

        await Assert.ThrowsAsync<DataAccessException>(() => _service.ListAsync());
        await Assert.ThrowsAsync<DataAccessException>(() => _service.SetActiveAsync(5, false));
        await Assert.ThrowsAsync<DataAccessException>(() => _service.ResetPasswordAsync(5, "target", GoodPassword));
        await Assert.ThrowsAsync<DataAccessException>(() => _service.UnlockAsync(5));

        Assert.Equal(4, _repository.ReceivedTokens.Count);
        AssertTokensZeroed();
    }

    [Fact]
    public async Task Token_copy_is_zeroed_when_the_work_factor_lookup_throws()
    {
        var token = SignIn();
        var expected = (byte[])token.Clone();
        _authRepository.GetStateException = new DataAccessException("db", new InvalidOperationException());

        await Assert.ThrowsAsync<DataAccessException>(() => _service.ResetPasswordAsync(5, "target", GoodPassword));

        // The repository was never reached; the session's own token is untouched.
        Assert.Empty(_repository.Calls);
        Assert.Equal(expected, _session.CopyToken());
    }
}
