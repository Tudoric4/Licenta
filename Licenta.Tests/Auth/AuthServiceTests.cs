using Licenta.Core.Auth;
using Licenta.Core.Data;
using Licenta.Tests.Fakes;

namespace Licenta.Tests.Auth;

public sealed class AuthServiceTests : IDisposable
{
    private const string Password = "correct horse battery";

    private readonly FakeAuthRepository _repository = new();
    private readonly FakePasswordHasher _hasher = new();
    private readonly SessionContext _session = new();
    private readonly ListLoggerProvider _logs = new();
    private readonly AuthService _service;

    public AuthServiceTests()
    {
        _service = new AuthService(_repository, _hasher, _session, _logs.CreateLogger<AuthService>());
    }

    // ----- Login -----

    [Fact]
    public async Task Login_success_sets_session_with_user_from_database()
    {
        var user = new AuthenticatedUser(7, "Stored.Name", Role.Operator);
        _repository.Complete = FakeAuthRepository.Success(user);
        var changed = 0;
        _session.Changed += (_, _) => changed++;

        var result = await _service.LoginAsync("  stored.NAME ", Password);

        Assert.Equal(LoginStatus.Success, result.Status);
        Assert.Equal(user, result.User);
        Assert.Null(result.RetryAfter);
        Assert.Equal(user, _session.CurrentUser);
        Assert.True(_session.IsAuthenticated);
        Assert.True(_session.IsInRole(Role.Operator));
        Assert.False(_session.IsInRole(Role.Admin));
        Assert.Equal(1, changed);
        Assert.Equal("stored.NAME", _repository.LastBeginUsername);
        Assert.Equal(FakePasswordHasher.ProofFor(Password, _repository.Begin.Salt!), _repository.LastCompleteProof);
        Assert.Equal(1, _hasher.ProofCount);
    }

    [Fact]
    public async Task Login_wrong_password_returns_invalid_credentials_without_session()
    {
        _repository.Complete = new CompleteLoginRecord(CompleteLoginStatus.Failed, null, null, false, null);

        var result = await _service.LoginAsync("someone", Password);

        Assert.Equal(new LoginResult(LoginStatus.InvalidCredentials, null, null), result);
        Assert.False(_session.IsAuthenticated);
        Assert.Equal(1, _hasher.ProofCount);
        Assert.True(_logs.Contains(1002));
    }

    [Fact]
    public async Task Login_failure_that_starts_a_pause_reports_retry_after()
    {
        _repository.Complete = new CompleteLoginRecord(CompleteLoginStatus.Failed, null, null, false, 60);

        var result = await _service.LoginAsync("someone", Password);

        Assert.Equal(LoginStatus.InvalidCredentials, result.Status);
        Assert.Equal(TimeSpan.FromSeconds(60), result.RetryAfter);
    }

    [Fact]
    public async Task Login_throttled_skips_verification_and_reports_retry_after()
    {
        _repository.Begin = new BeginLoginRecord(BeginLoginStatus.Throttled, null, null, 120);

        var result = await _service.LoginAsync("someone", Password);

        Assert.Equal(LoginStatus.Throttled, result.Status);
        Assert.Null(result.User);
        Assert.Equal(TimeSpan.FromSeconds(120), result.RetryAfter);
        Assert.Equal(0, _hasher.ProofCount);
        Assert.DoesNotContain(nameof(IAuthRepository.CompleteLoginAsync), _repository.Calls);
        Assert.True(_logs.Contains(1003));
    }

    [Fact]
    public async Task Login_rejected_by_server_validation_is_invalid_credentials()
    {
        _repository.Begin = new BeginLoginRecord(BeginLoginStatus.InvalidInput, null, null, null);

        var result = await _service.LoginAsync("someone", Password);

        Assert.Equal(new LoginResult(LoginStatus.InvalidCredentials, null, null), result);
        Assert.Equal(0, _hasher.ProofCount);
    }

    [Theory]
    [InlineData("ab")]
    [InlineData("ștefan")]
    [InlineData("my secret password")]
    public async Task Login_with_locally_invalid_username_does_not_contact_database_or_log_the_value(string username)
    {
        var result = await _service.LoginAsync(username, Password);

        Assert.Equal(new LoginResult(LoginStatus.InvalidCredentials, null, null), result);
        Assert.Empty(_repository.Calls);
        Assert.Equal(0, _hasher.ProofCount);
        Assert.True(_logs.Contains(1004));
        Assert.DoesNotContain(username, _logs.AllText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Login_begin_continue_without_salt_is_a_data_error()
    {
        _repository.Begin = new BeginLoginRecord(BeginLoginStatus.Continue, null, null, null);

        await Assert.ThrowsAsync<DataAccessException>(() => _service.LoginAsync("someone", Password));
    }

    [Fact]
    public async Task Login_never_logs_password_salt_proof_or_token()
    {
        _repository.Complete = FakeAuthRepository.Success(new AuthenticatedUser(1, "someone", Role.Admin), needsRehash: true);
        var token = Convert.ToHexString(_repository.Complete.SessionToken!);

        await _service.LoginAsync("someone", Password);

        var logs = _logs.AllText;
        Assert.Contains("someone", logs, StringComparison.Ordinal);
        Assert.DoesNotContain(Password, logs, StringComparison.Ordinal);
        Assert.DoesNotContain("$2a$", logs, StringComparison.Ordinal);
        Assert.DoesNotContain(token, logs, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Login_with_needs_rehash_resets_password_with_current_work_factor()
    {
        _repository.Begin = new BeginLoginRecord(BeginLoginStatus.Continue, Guid.NewGuid(), FakePasswordHasher.SaltFor(10), null);
        _repository.Complete = FakeAuthRepository.Success(new AuthenticatedUser(3, "someone", Role.Operator), needsRehash: true);
        _repository.State = new AppStateRecord(1, true, 13);

        var result = await _service.LoginAsync("someone", Password);

        Assert.Equal(LoginStatus.Success, result.Status);
        var call = Assert.NotNull(_repository.LastSetOwnPassword);
        Assert.Equal(FakePasswordHasher.ProofFor(Password, FakePasswordHasher.SaltFor(10)), call.CurrentProof);
        Assert.Equal(FakePasswordHasher.SaltFor(13), call.NewSalt);
        Assert.Equal(FakePasswordHasher.ProofFor(Password, call.NewSalt), call.NewProof);
        Assert.Equal([13], _hasher.SaltWorkFactors);
        Assert.True(_logs.Contains(1005));
    }

    [Fact]
    public async Task Login_without_needs_rehash_does_not_touch_password()
    {
        await _service.LoginAsync("someone", Password);

        Assert.Null(_repository.LastSetOwnPassword);
        Assert.Equal(1, _hasher.ProofCount);
    }

    [Fact]
    public async Task Rehash_failure_does_not_fail_the_login()
    {
        _repository.Complete = FakeAuthRepository.Success(new AuthenticatedUser(3, "someone", Role.Operator), needsRehash: true);
        _repository.SetOwnPasswordException = new DataAccessException("Database call failed.", new InvalidOperationException());

        var result = await _service.LoginAsync("someone", Password);

        Assert.Equal(LoginStatus.Success, result.Status);
        Assert.True(_session.IsAuthenticated);
        Assert.True(_logs.Contains(1007));
    }

    [Theory]
    [InlineData((byte)SetOwnPasswordDbStatus.InvalidInput)]
    [InlineData((byte)SetOwnPasswordDbStatus.Paused)]
    [InlineData((byte)SetOwnPasswordDbStatus.Unauthorized)]
    [InlineData((byte)SetOwnPasswordDbStatus.WrongCurrentPassword)]
    public async Task Rehash_rejected_by_server_does_not_fail_the_login(byte status)
    {
        _repository.Complete = FakeAuthRepository.Success(new AuthenticatedUser(3, "someone", Role.Operator), needsRehash: true);
        _repository.SetOwnPasswordStatus = (SetOwnPasswordDbStatus)status;
        _repository.SetOwnPasswordRetryAfterSeconds = 60;

        var result = await _service.LoginAsync("someone", Password);

        Assert.Equal(LoginStatus.Success, result.Status);
        Assert.True(_logs.Contains(1006));
    }

    [Fact]
    public async Task Second_login_revokes_and_zeroes_the_previous_session_token()
    {
        var first = FakeAuthRepository.Success(new AuthenticatedUser(1, "first", Role.Admin));
        var firstToken = first.SessionToken!;
        var firstCopy = (byte[])firstToken.Clone();
        _repository.Complete = first;
        await _service.LoginAsync("first", Password);

        _repository.Complete = FakeAuthRepository.Success(new AuthenticatedUser(2, "second", Role.Operator));
        await _service.LoginAsync("second", Password);

        Assert.Equal("second", _session.CurrentUser!.Username);
        Assert.Equal(firstCopy, Assert.Single(_repository.LogoutTokens));
        Assert.All(firstToken, b => Assert.Equal(0, b));
    }

    [Fact]
    public async Task Failed_and_throttled_logins_do_not_log_the_typed_username()
    {
        const string typed = "Typed.Name.Xyz";
        _repository.Complete = new CompleteLoginRecord(CompleteLoginStatus.Failed, null, null, false, 60);
        await _service.LoginAsync(typed, Password);

        _repository.Begin = new BeginLoginRecord(BeginLoginStatus.Throttled, null, null, 60);
        await _service.LoginAsync(typed, Password);

        _repository.Begin = new BeginLoginRecord(BeginLoginStatus.InvalidInput, null, null, null);
        await _service.LoginAsync(typed, Password);

        Assert.True(_logs.Contains(1002));
        Assert.True(_logs.Contains(1003));
        Assert.DoesNotContain(typed, _logs.AllText, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Successful_login_logs_the_username_from_the_database_not_the_typed_one()
    {
        _repository.Complete = FakeAuthRepository.Success(new AuthenticatedUser(4, "Stored.Name", Role.Operator));

        await _service.LoginAsync("stored.NAME", Password);

        Assert.Contains("Stored.Name", _logs.AllText, StringComparison.Ordinal);
        Assert.DoesNotContain("stored.NAME", _logs.AllText, StringComparison.Ordinal);
    }

    // ----- Logout -----

    [Fact]
    public async Task Logout_ends_server_session_clears_context_and_zeroes_token()
    {
        var success = FakeAuthRepository.Success(new AuthenticatedUser(1, "someone", Role.Admin));
        var token = success.SessionToken!;
        var copy = (byte[])token.Clone();
        _repository.Complete = success;
        await _service.LoginAsync("someone", Password);
        var changed = 0;
        _session.Changed += (_, _) => changed++;

        await _service.LogoutAsync();

        Assert.False(_session.IsAuthenticated);
        Assert.Null(_session.CurrentUser);
        Assert.Null(_session.CopyToken());
        Assert.Equal(copy, Assert.Single(_repository.LogoutTokens));
        Assert.All(token, b => Assert.Equal(0, b));
        Assert.Equal(1, changed);
    }

    [Fact]
    public async Task Logout_when_signed_out_does_nothing()
    {
        var changed = 0;
        _session.Changed += (_, _) => changed++;

        await _service.LogoutAsync();

        Assert.Empty(_repository.Calls);
        Assert.Equal(0, changed);
    }

    [Fact]
    public async Task Logout_clears_session_even_if_server_is_unreachable()
    {
        var success = FakeAuthRepository.Success(new AuthenticatedUser(1, "someone", Role.Admin));
        var token = success.SessionToken!;
        _repository.Complete = success;
        await _service.LoginAsync("someone", Password);
        _repository.LogoutException = new DataAccessException("Database call failed.", new InvalidOperationException());

        await _service.LogoutAsync();

        Assert.False(_session.IsAuthenticated);
        Assert.All(token, b => Assert.Equal(0, b));
        Assert.True(_logs.Contains(1011));
    }

    // ----- First admin -----

    [Theory]
    [InlineData((byte)CreateFirstAdminDbStatus.Created, CreateUserStatus.Created)]
    [InlineData((byte)CreateFirstAdminDbStatus.UsersExist, CreateUserStatus.AlreadyInitialized)]
    [InlineData((byte)CreateFirstAdminDbStatus.InvalidInput, CreateUserStatus.InvalidUsername)]
    public async Task CreateFirstAdmin_maps_status(byte dbStatus, CreateUserStatus expected)
    {
        _repository.State = new AppStateRecord(1, false, 12);
        _repository.FirstAdminStatus = (CreateFirstAdminDbStatus)dbStatus;

        Assert.Equal(expected, await _service.CreateFirstAdminAsync("admin", Password));
        Assert.Equal([12], _hasher.SaltWorkFactors);
        Assert.False(_session.IsAuthenticated);
    }

    [Fact]
    public async Task CreateFirstAdmin_when_users_exist_does_not_hash()
    {
        _repository.State = new AppStateRecord(1, true, 12);

        Assert.Equal(CreateUserStatus.AlreadyInitialized, await _service.CreateFirstAdminAsync("admin", Password));
        Assert.Equal(0, _hasher.ProofCount);
        Assert.DoesNotContain(nameof(IAuthRepository.CreateFirstAdminAsync), _repository.Calls);
    }

    [Theory]
    [InlineData("ab", Password, CreateUserStatus.InvalidUsername)]
    [InlineData("admin", "", CreateUserStatus.InvalidPassword)]
    public async Task CreateFirstAdmin_validates_locally(string username, string password, CreateUserStatus expected)
    {
        Assert.Equal(expected, await _service.CreateFirstAdminAsync(username, password));
        Assert.Empty(_repository.Calls);
    }

    // ----- Create user -----

    [Fact]
    public async Task CreateUser_without_session_is_not_authorized_and_does_not_contact_database()
    {
        Assert.Equal(CreateUserStatus.NotAuthorized, await _service.CreateUserAsync("newuser", Password, Role.Operator));
        Assert.Empty(_repository.Calls);
        Assert.Equal(0, _hasher.ProofCount);
    }

    [Fact]
    public async Task CreateUser_as_operator_is_not_authorized_locally()
    {
        _repository.Complete = FakeAuthRepository.Success(new AuthenticatedUser(2, "operator", Role.Operator));
        await _service.LoginAsync("operator", Password);
        _repository.Calls.Clear();

        Assert.Equal(CreateUserStatus.NotAuthorized, await _service.CreateUserAsync("newuser", Password, Role.Operator));
        Assert.Empty(_repository.Calls);
    }

    [Theory]
    [InlineData((byte)CreateUserDbStatus.Created, CreateUserStatus.Created)]
    [InlineData((byte)CreateUserDbStatus.Unauthorized, CreateUserStatus.NotAuthorized)]
    [InlineData((byte)CreateUserDbStatus.UsernameExists, CreateUserStatus.UsernameTaken)]
    [InlineData((byte)CreateUserDbStatus.InvalidInput, CreateUserStatus.InvalidUsername)]
    public async Task CreateUser_as_admin_maps_status(byte dbStatus, CreateUserStatus expected)
    {
        await SignInAsAdminAsync();
        _repository.CreateUserStatus = (CreateUserDbStatus)dbStatus;

        Assert.Equal(expected, await _service.CreateUserAsync(" new.user ", Password, Role.Operator));

        var call = Assert.NotNull(_repository.LastCreateUser);
        Assert.Equal("new.user", call.Username);
        Assert.Equal(Role.Operator, call.Role);
        Assert.Equal(FakePasswordHasher.ProofFor(Password, call.Salt), call.Proof);
    }

    [Theory]
    [InlineData("x", Password, CreateUserStatus.InvalidUsername)]
    [InlineData("new.user", "", CreateUserStatus.InvalidPassword)]
    public async Task CreateUser_validates_locally(string username, string password, CreateUserStatus expected)
    {
        await SignInAsAdminAsync();

        Assert.Equal(expected, await _service.CreateUserAsync(username, password, Role.Operator));
        Assert.DoesNotContain(nameof(IAuthRepository.CreateUserAsync), _repository.Calls);
    }

    [Fact]
    public async Task CreateUser_rejects_undefined_role()
    {
        await SignInAsAdminAsync();

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => _service.CreateUserAsync("new.user", Password, (Role)42));
    }

    // ----- Change own password -----

    [Fact]
    public async Task ChangePassword_without_session_is_not_authorized()
    {
        Assert.Equal(ChangePasswordStatus.NotAuthorized, await _service.ChangeOwnPasswordAsync(Password, "new password 123"));
        Assert.Empty(_repository.Calls);
    }

    [Theory]
    [InlineData((byte)SetOwnPasswordDbStatus.Changed, ChangePasswordStatus.Changed)]
    [InlineData((byte)SetOwnPasswordDbStatus.Unauthorized, ChangePasswordStatus.NotAuthorized)]
    [InlineData((byte)SetOwnPasswordDbStatus.WrongCurrentPassword, ChangePasswordStatus.InvalidCurrentPassword)]
    [InlineData((byte)SetOwnPasswordDbStatus.InvalidInput, ChangePasswordStatus.InvalidNewPassword)]
    [InlineData((byte)SetOwnPasswordDbStatus.Paused, ChangePasswordStatus.Throttled)]
    public async Task ChangePassword_maps_status(byte dbStatus, ChangePasswordStatus expected)
    {
        var user = await SignInAsAdminAsync();
        var storedSalt = FakePasswordHasher.SaltFor(11);
        _repository.Session = new SessionRecord(user, storedSalt);
        _repository.State = new AppStateRecord(1, true, 12);
        _repository.SetOwnPasswordStatus = (SetOwnPasswordDbStatus)dbStatus;

        Assert.Equal(expected, await _service.ChangeOwnPasswordAsync(Password, "brand new password"));

        var call = Assert.NotNull(_repository.LastSetOwnPassword);
        Assert.Equal(FakePasswordHasher.ProofFor(Password, storedSalt), call.CurrentProof);
        Assert.Equal(FakePasswordHasher.SaltFor(12), call.NewSalt);
        Assert.Equal(FakePasswordHasher.ProofFor("brand new password", call.NewSalt), call.NewProof);
    }

    [Fact]
    public async Task ChangePassword_with_expired_server_session_is_not_authorized()
    {
        await SignInAsAdminAsync();
        _repository.Session = null;

        Assert.Equal(ChangePasswordStatus.NotAuthorized, await _service.ChangeOwnPasswordAsync(Password, "brand new password"));
        Assert.Null(_repository.LastSetOwnPassword);
    }

    private const string TooLongMarker = "<too long>";

    [Fact]
    public async Task CreateUser_refuses_a_password_over_the_limit_locally()
    {
        await SignInAsAdminAsync();

        Assert.Equal(CreateUserStatus.InvalidPassword, await _service.CreateUserAsync("new.user", new string('p', PasswordRules.MaxLength + 1), Role.Operator));
        Assert.DoesNotContain(nameof(IAuthRepository.CreateUserAsync), _repository.Calls);
    }

    [Theory]
    [InlineData("1")]
    [InlineData("admin.user")]
    public async Task CreateUser_accepts_any_short_password_even_the_username(string password)
    {
        await SignInAsAdminAsync();

        Assert.Equal(CreateUserStatus.Created, await _service.CreateUserAsync("admin.user2", password, Role.Operator));
        Assert.Contains(nameof(IAuthRepository.CreateUserAsync), _repository.Calls);
    }

    [Theory]
    [InlineData("")]
    [InlineData(TooLongMarker)]
    public async Task ChangePassword_validates_new_password_locally(string newPassword)
    {
        await SignInAsAdminAsync();
        _repository.Calls.Clear();

        if (newPassword == TooLongMarker)
        {
            newPassword = new string('p', PasswordRules.MaxLength + 1);
        }

        Assert.Equal(ChangePasswordStatus.InvalidNewPassword, await _service.ChangeOwnPasswordAsync(Password, newPassword));
        Assert.Empty(_repository.Calls);
    }

    private async Task<AuthenticatedUser> SignInAsAdminAsync()
    {
        var admin = new AuthenticatedUser(1, "admin.user", Role.Admin);
        _repository.Complete = FakeAuthRepository.Success(admin);
        Assert.Equal(LoginStatus.Success, (await _service.LoginAsync("admin.user", Password)).Status);
        return admin;
    }

    public void Dispose() => _logs.Dispose();
}
