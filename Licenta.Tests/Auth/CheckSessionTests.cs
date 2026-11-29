using Licenta.Core.Auth;
using Licenta.Core.Data;
using Licenta.Tests.Fakes;

namespace Licenta.Tests.Auth;

/// <summary>Tests of <see cref="AuthService.CheckSessionAsync"/> and <see cref="SessionContext.SignOutIfCurrent"/>.</summary>
public sealed class CheckSessionTests : IDisposable
{
    private static readonly AuthenticatedUser Admin = new(1, "Admin.User", Role.Admin);

    private readonly FakeAuthRepository _repository = new();
    private readonly SessionContext _session = new();
    private readonly ListLoggerProvider _logs = new();
    private readonly AuthService _service;

    public void Dispose() => _logs.Dispose();

    public CheckSessionTests()
    {
        _service = new AuthService(_repository, new FakePasswordHasher(), _session, _logs.CreateLogger<AuthService>());
    }

    private static SessionRecord Record(AuthenticatedUser user) => new(user, FakePasswordHasher.SaltFor(12));

    // ----- CheckSessionAsync -----

    [Fact]
    public async Task CheckSessionAsync_when_signed_out_returns_not_signed_in_without_calling_the_server()
    {
        var result = await _service.CheckSessionAsync();

        Assert.Equal(SessionCheck.NotSignedIn, result);
        Assert.Empty(_repository.Calls);
    }

    [Fact]
    public async Task CheckSessionAsync_same_user_on_the_server_is_valid_and_keeps_the_session()
    {
        var token = FakeAuthRepository.NewToken();
        _session.SignIn(Admin, token);
        _repository.Session = Record(Admin);
        var changed = 0;
        _session.Changed += (_, _) => changed++;

        var result = await _service.CheckSessionAsync();

        Assert.Equal(SessionCheck.Valid, result);
        Assert.Equal(Admin, _session.CurrentUser);
        Assert.Equal(0, changed);
        Assert.Equal(nameof(FakeAuthRepository.GetSessionAsync), Assert.Single(_repository.Calls));
        Assert.Empty(_repository.LogoutTokens);
    }

    [Fact]
    public async Task CheckSessionAsync_leaves_the_sessions_own_token_intact()
    {
        var token = FakeAuthRepository.NewToken();
        var expected = (byte[])token.Clone();
        _session.SignIn(Admin, token);
        _repository.Session = Record(Admin);

        await _service.CheckSessionAsync();

        Assert.Equal(expected, _session.CopyToken());
        Assert.Equal(expected, token);
    }

    [Fact]
    public async Task CheckSessionAsync_when_the_server_does_not_know_the_session_ends_it_locally()
    {
        var token = FakeAuthRepository.NewToken();
        _session.SignIn(Admin, token);
        _repository.Session = null;
        var changed = 0;
        _session.Changed += (_, _) => changed++;

        var result = await _service.CheckSessionAsync();

        Assert.Equal(SessionCheck.Ended, result);
        Assert.False(_session.IsAuthenticated);
        Assert.Null(_session.CurrentUser);
        Assert.Null(_session.CopyToken());
        Assert.Equal(1, changed);
        Assert.All(token, b => Assert.Equal(0, b));
        Assert.Empty(_repository.LogoutTokens);
        Assert.True(_logs.Contains(1060));
    }

    [Fact]
    public async Task CheckSessionAsync_when_the_role_differs_ends_the_session_and_revokes_the_token_on_the_server()
    {
        var token = FakeAuthRepository.NewToken();
        var original = (byte[])token.Clone();
        _session.SignIn(Admin, token);
        _repository.Session = Record(Admin with { Role = Role.Operator });

        var result = await _service.CheckSessionAsync();

        Assert.Equal(SessionCheck.Ended, result);
        Assert.False(_session.IsAuthenticated);
        Assert.Equal(original, Assert.Single(_repository.LogoutTokens));
        Assert.All(token, b => Assert.Equal(0, b));
    }

    [Fact]
    public async Task CheckSessionAsync_when_the_username_differs_ends_the_session_too()
    {
        _session.SignIn(Admin, FakeAuthRepository.NewToken());
        _repository.Session = Record(Admin with { Username = "Renamed" });

        Assert.Equal(SessionCheck.Ended, await _service.CheckSessionAsync());
        Assert.Single(_repository.LogoutTokens);
    }

    [Fact]
    public async Task CheckSessionAsync_still_ends_the_session_when_revoking_on_the_server_fails()
    {
        _session.SignIn(Admin, FakeAuthRepository.NewToken());
        _repository.Session = Record(Admin with { Role = Role.Operator });
        _repository.LogoutException = new DataAccessException("db", new InvalidOperationException());

        var result = await _service.CheckSessionAsync();

        Assert.Equal(SessionCheck.Ended, result);
        Assert.False(_session.IsAuthenticated);
    }

    [Fact]
    public async Task CheckSessionAsync_propagates_database_errors_and_keeps_the_session()
    {
        var token = FakeAuthRepository.NewToken();
        var expected = (byte[])token.Clone();
        _session.SignIn(Admin, token);
        var throwing = new SessionThrowingRepository(new DataAccessException("db", new InvalidOperationException()));
        var service = new AuthService(throwing, new FakePasswordHasher(), _session, _logs.CreateLogger<AuthService>());

        await Assert.ThrowsAsync<DataAccessException>(() => service.CheckSessionAsync());

        Assert.Equal(Admin, _session.CurrentUser);
        Assert.Equal(expected, _session.CopyToken());
        Assert.All(throwing.ReceivedTokens, t => Assert.All(t, b => Assert.Equal(0, b)));
    }

    [Fact]
    public async Task CheckSessionAsync_passes_a_copy_of_the_token_and_zeroes_that_copy()
    {
        var token = FakeAuthRepository.NewToken();
        _session.SignIn(Admin, token);
        var inspecting = new SessionThrowingRepository(null) { Session = Record(Admin) };
        var service = new AuthService(inspecting, new FakePasswordHasher(), _session, _logs.CreateLogger<AuthService>());

        await service.CheckSessionAsync();

        var received = Assert.Single(inspecting.ReceivedTokens);
        Assert.NotSame(token, received);
        Assert.All(received, b => Assert.Equal(0, b));
    }

    [Fact]
    public async Task CheckSessionAsync_does_not_drop_a_session_that_a_new_login_installed_meanwhile()
    {
        var oldToken = FakeAuthRepository.NewToken();
        _session.SignIn(Admin, oldToken);
        var newUser = new AuthenticatedUser(2, "Second", Role.Operator);
        var newToken = FakeAuthRepository.NewToken();
        var repository = new SessionThrowingRepository(null)
        {
            Session = null,
            OnGetSession = () => _session.SignIn(newUser, newToken),
        };
        var service = new AuthService(repository, new FakePasswordHasher(), _session, _logs.CreateLogger<AuthService>());

        var result = await service.CheckSessionAsync();

        Assert.Equal(SessionCheck.Valid, result);
        Assert.Equal(newUser, _session.CurrentUser);
        Assert.Equal(newToken, _session.CopyToken());
    }

    // ----- SessionContext.SignOutIfCurrent -----

    [Fact]
    public void SignOutIfCurrent_with_the_current_token_clears_the_session_and_returns_the_token()
    {
        var token = FakeAuthRepository.NewToken();
        var copy = (byte[])token.Clone();
        _session.SignIn(Admin, token);
        var changed = 0;
        _session.Changed += (_, _) => changed++;

        var removed = _session.SignOutIfCurrent(copy);

        Assert.Same(token, removed);
        Assert.False(_session.IsAuthenticated);
        Assert.Null(_session.CopyToken());
        Assert.Equal(1, changed);
    }

    [Fact]
    public void SignOutIfCurrent_with_another_token_returns_null_and_changes_nothing()
    {
        var token = FakeAuthRepository.NewToken();
        var expected = (byte[])token.Clone();
        _session.SignIn(Admin, token);
        var other = FakeAuthRepository.NewToken();
        other[1] ^= 0xFF;
        var changed = 0;
        _session.Changed += (_, _) => changed++;

        var removed = _session.SignOutIfCurrent(other);

        Assert.Null(removed);
        Assert.Equal(Admin, _session.CurrentUser);
        Assert.Equal(expected, _session.CopyToken());
        Assert.Equal(0, changed);
    }

    [Fact]
    public void SignOutIfCurrent_when_signed_out_returns_null_and_raises_nothing()
    {
        var changed = 0;
        _session.Changed += (_, _) => changed++;

        var removed = _session.SignOutIfCurrent(FakeAuthRepository.NewToken());

        Assert.Null(removed);
        Assert.Equal(0, changed);
    }

    [Fact]
    public void SignOutIfCurrent_with_a_token_of_another_length_returns_null()
    {
        _session.SignIn(Admin, FakeAuthRepository.NewToken());

        Assert.Null(_session.SignOutIfCurrent(new byte[5]));
        Assert.True(_session.IsAuthenticated);
    }

    /// <summary>An <see cref="IAuthRepository"/> that only answers <see cref="GetSessionAsync"/>.</summary>
    private sealed class SessionThrowingRepository : IAuthRepository
    {
        private readonly Exception? _exception;

        public SessionThrowingRepository(Exception? exception) => _exception = exception;

        public SessionRecord? Session { get; set; }

        public Action? OnGetSession { get; set; }

        public List<byte[]> ReceivedTokens { get; } = [];

        public Task<SessionRecord?> GetSessionAsync(byte[] sessionToken, CancellationToken cancellationToken)
        {
            ReceivedTokens.Add(sessionToken);
            OnGetSession?.Invoke();
            return _exception is null ? Task.FromResult(Session) : Task.FromException<SessionRecord?>(_exception);
        }

        public Task LogoutAsync(byte[] sessionToken, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task<AppStateRecord> GetAppStateAsync(CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<BeginLoginRecord> BeginLoginAsync(string username, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<CompleteLoginRecord> CompleteLoginAsync(Guid attemptId, string proof, string? machine, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<CreateFirstAdminDbStatus> CreateFirstAdminAsync(string username, string salt, string proof, string? machine, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<CreateUserDbStatus> CreateUserAsync(byte[] sessionToken, string username, Role role, string salt, string proof, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<SetOwnPasswordRecord> SetOwnPasswordAsync(byte[] sessionToken, string currentProof, string newSalt, string newProof, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }
}
