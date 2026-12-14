using Licenta.Core.Auth;
using Licenta.Core.Data;
using Licenta.Core.Storage;
using Licenta.Tests.Fakes;

namespace Licenta.Tests.Auth;

/// <summary>The login kept on this computer: the encrypted file, the server calls and the session it opens.</summary>
public sealed class RememberedLoginServiceTests : IDisposable
{
    private const string Path = RememberedLoginService.RelativePath;

    private readonly FakeRememberedLoginRepository _repository = new();
    private readonly FakeAuthRepository _auth = new();
    private readonly FakeProjectStore _files = new();
    private readonly FakeSecretProtector _protector = new();
    private readonly SessionContext _session = new();
    private readonly ListLoggerProvider _logs = new();
    private readonly RememberedLoginService _service;

    public RememberedLoginServiceTests()
    {
        _service = new RememberedLoginService(_repository, _auth, _files, _protector, _session, _logs.CreateLogger<RememberedLoginService>());
    }

    public void Dispose()
    {
        _service.Dispose();
        _logs.Dispose();
    }

    private byte[] SignIn(AuthenticatedUser? user = null)
    {
        var token = FakeAuthRepository.NewToken();
        _session.SignIn(user ?? new AuthenticatedUser(1, "admin.user", Role.Admin), (byte[])token.Clone());
        return token;
    }

    private byte[] KeptToken()
    {
        var plain = _protector.Unprotect(_files.Files[Path]);
        Assert.NotNull(plain);
        return plain;
    }

    [Fact]
    public void The_constructor_refuses_missing_dependencies()
    {
        var logger = _logs.CreateLogger<RememberedLoginService>();
        Assert.Throws<ArgumentNullException>(() => new RememberedLoginService(null!, _auth, _files, _protector, _session, logger));
        Assert.Throws<ArgumentNullException>(() => new RememberedLoginService(_repository, null!, _files, _protector, _session, logger));
        Assert.Throws<ArgumentNullException>(() => new RememberedLoginService(_repository, _auth, null!, _protector, _session, logger));
        Assert.Throws<ArgumentNullException>(() => new RememberedLoginService(_repository, _auth, _files, null!, _session, logger));
        Assert.Throws<ArgumentNullException>(() => new RememberedLoginService(_repository, _auth, _files, _protector, null!, logger));
        Assert.Throws<ArgumentNullException>(() => new RememberedLoginService(_repository, _auth, _files, _protector, _session, null!));
    }

    [Fact]
    public async Task Without_a_session_nothing_is_kept_and_the_server_is_not_asked()
    {
        await _service.RememberAsync();

        Assert.Empty(_repository.Calls);
        Assert.Empty(_files.Files);
    }

    [Fact]
    public async Task A_kept_login_is_stored_encrypted_and_only_the_token_of_the_server()
    {
        SignIn();

        await _service.RememberAsync();

        var stored = _files.Files[Path];
        var token = KeptToken();
        Assert.Equal(32, token.Length);
        Assert.Contains(FakeRememberedLoginRepository.Key(token), _repository.Known.Keys);
        Assert.False(stored.AsSpan().IndexOf(token) >= 0, "The token must not be stored in plain text.");
        Assert.Empty(_repository.Forgotten);
    }

    [Fact]
    public async Task Keeping_a_new_login_ends_the_previous_one_on_the_server()
    {
        SignIn();
        await _service.RememberAsync();
        var first = KeptToken();

        SignIn(new AuthenticatedUser(2, "operator", Role.Operator));
        await _service.RememberAsync();

        var second = KeptToken();
        Assert.NotEqual(first, second);
        Assert.Single(_repository.Forgotten);
        Assert.Equal(first, _repository.Forgotten[0]);
        Assert.DoesNotContain(FakeRememberedLoginRepository.Key(first), _repository.Known.Keys);
    }

    [Fact]
    public async Task A_session_the_server_refuses_keeps_nothing()
    {
        SignIn();
        _repository.SessionUser = null;

        await _service.RememberAsync();

        Assert.Empty(_files.Files);
    }

    [Fact]
    public async Task A_failure_while_keeping_is_logged_and_does_not_touch_the_session()
    {
        SignIn();
        _repository.CreateException = new DataAccessException("down", new InvalidOperationException());

        await _service.RememberAsync();

        Assert.True(_session.IsAuthenticated);
        Assert.Empty(_files.Files);
        Assert.Contains(_logs.Entries, e => e.EventId.Id == 8205);
    }

    [Fact]
    public async Task A_failed_keep_still_removes_the_login_kept_before_here_and_on_the_server()
    {
        SignIn();
        await _service.RememberAsync();
        var first = KeptToken();

        SignIn(new AuthenticatedUser(2, "operator", Role.Operator));
        _repository.CreateException = new DataAccessException("down", new InvalidOperationException());
        await _service.RememberAsync();

        // The computer never falls back to the account kept before.
        Assert.False(_files.Files.ContainsKey(Path));
        Assert.Equal(first, Assert.Single(_repository.Forgotten));
        _session.SignOut();
        Assert.Null(await _service.ResumeAsync());
    }

    [Fact]
    public async Task A_sign_out_during_a_keep_keeps_nothing()
    {
        SignIn();
        Task? forgetting = null;
        _repository.OnCreate = () => forgetting = _service.ForgetAsync();

        await _service.RememberAsync();
        await forgetting!.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.False(_files.Files.ContainsKey(Path));
        Assert.Empty(_repository.Known);
        Assert.DoesNotContain(_logs.Entries, e => e.EventId.Id == 8200);
    }

    [Fact]
    public async Task A_keep_for_a_session_that_was_replaced_meanwhile_keeps_nothing()
    {
        SignIn();
        _repository.OnCreate = () => SignIn(new AuthenticatedUser(2, "operator", Role.Operator));

        await _service.RememberAsync();

        Assert.False(_files.Files.ContainsKey(Path));
        Assert.Empty(_repository.Known);
    }

    [Fact]
    public async Task Forgetting_removes_the_file_even_when_it_cannot_be_read()
    {
        SignIn();
        await _service.RememberAsync();
        _files.FailReadsOf = [Path];

        await _service.ForgetAsync();

        Assert.False(_files.Files.ContainsKey(Path));
    }

    [Fact]
    public async Task Nothing_kept_resumes_nothing()
    {
        Assert.Null(await _service.ResumeAsync());
        Assert.Empty(_repository.Calls);
        Assert.False(_session.IsAuthenticated);
    }

    [Fact]
    public async Task A_kept_login_opens_a_new_session_of_its_account()
    {
        var user = new AuthenticatedUser(2, "operator", Role.Operator);
        _repository.SessionUser = user;
        SignIn(user);
        await _service.RememberAsync();
        _session.SignOut();

        var resumed = await _service.ResumeAsync();

        Assert.Equal(user, resumed);
        Assert.Equal(user, _session.CurrentUser);
        Assert.Equal(_repository.SessionTokens.Single(), _session.CopyToken());
        Assert.Equal(AuthService.MachineName, _repository.LastMachine);
        Assert.True(_files.Files.ContainsKey(Path));
    }

    [Fact]
    public async Task Resuming_over_a_session_ends_the_old_one_on_the_server()
    {
        var old = SignIn();
        await _service.RememberAsync();

        await _service.ResumeAsync();

        Assert.Equal(old, Assert.Single(_auth.LogoutTokens));
    }

    [Fact]
    public async Task A_login_the_server_no_longer_knows_is_removed_from_this_computer()
    {
        SignIn();
        await _service.RememberAsync();
        _session.SignOut();
        _repository.Known.Clear();

        Assert.Null(await _service.ResumeAsync());

        Assert.False(_session.IsAuthenticated);
        Assert.False(_files.Files.ContainsKey(Path));
        Assert.Contains(_logs.Entries, e => e.EventId.Id == 8202);
    }

    [Fact]
    public async Task A_database_that_cannot_be_reached_throws_and_keeps_the_file()
    {
        SignIn();
        await _service.RememberAsync();
        _session.SignOut();
        _repository.ResumeException = new DataAccessException("down", new InvalidOperationException());

        await Assert.ThrowsAsync<DataAccessException>(() => _service.ResumeAsync());

        Assert.True(_files.Files.ContainsKey(Path));
        Assert.False(_session.IsAuthenticated);
    }

    [Fact]
    public async Task A_file_that_cannot_be_read_now_resumes_nothing_and_stays()
    {
        _files.Files[Path] = _protector.Protect(FakeAuthRepository.NewToken());
        _files.FailReadsOf = [Path];

        Assert.Null(await _service.ResumeAsync());

        Assert.True(_files.Files.ContainsKey(Path));
        Assert.Empty(_repository.Calls);
    }

    [Fact]
    public async Task A_file_of_another_windows_account_is_removed_without_asking_the_server()
    {
        _files.Files[Path] = _protector.Protect(FakeAuthRepository.NewToken());
        _protector.Account = 1;

        Assert.Null(await _service.ResumeAsync());

        Assert.False(_files.Files.ContainsKey(Path));
        Assert.Empty(_repository.Calls);
        Assert.Contains(_logs.Entries, e => e.EventId.Id == 8204);
    }

    [Theory]
    [InlineData(16)]
    [InlineData(33)]
    public async Task A_file_with_unexpected_content_is_removed(int length)
    {
        _files.Files[Path] = _protector.Protect(new byte[length]);

        Assert.Null(await _service.ResumeAsync());

        Assert.False(_files.Files.ContainsKey(Path));
        Assert.Empty(_repository.Calls);
    }

    [Fact]
    public async Task A_file_over_the_limit_is_removed()
    {
        _files.Files[Path] = new byte[RememberedLoginService.MaxFileBytes + 1];

        Assert.Null(await _service.ResumeAsync());

        Assert.False(_files.Files.ContainsKey(Path));
        Assert.Empty(_repository.Calls);
    }

    [Fact]
    public async Task Forgetting_removes_the_file_first_then_the_login_on_the_server()
    {
        SignIn();
        await _service.RememberAsync();
        var token = KeptToken();
        _files.Journal.Clear();

        await _service.ForgetAsync();

        Assert.False(_files.Files.ContainsKey(Path));
        Assert.Equal(token, Assert.Single(_repository.Forgotten));
        Assert.Empty(_repository.Known);
        Assert.Equal(["read:" + Path, "delete:" + Path], _files.Journal);
    }

    [Fact]
    public async Task Forgetting_with_the_server_down_still_removes_the_file()
    {
        SignIn();
        await _service.RememberAsync();
        _repository.ForgetException = new DataAccessException("down", new InvalidOperationException());

        await _service.ForgetAsync();

        Assert.False(_files.Files.ContainsKey(Path));
        Assert.Contains(_logs.Entries, e => e.EventId.Id == 8205);
    }

    [Fact]
    public async Task Forgetting_with_nothing_kept_does_not_ask_the_server()
    {
        await _service.ForgetAsync();

        Assert.Empty(_repository.Calls);
    }

    [Fact]
    public async Task Forgetting_with_its_time_already_up_still_removes_the_file_and_does_not_throw()
    {
        SignIn();
        await _service.RememberAsync();

        await _service.ForgetAsync(new CancellationToken(canceled: true));

        Assert.False(_files.Files.ContainsKey(Path));
    }

    [Fact]
    public async Task No_token_is_written_to_the_log()
    {
        SignIn();
        await _service.RememberAsync();
        var token = KeptToken();
        _session.SignOut();
        await _service.ResumeAsync();
        await _service.ForgetAsync();

        var text = _logs.AllText;
        Assert.DoesNotContain(Convert.ToHexString(token), text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(Convert.ToBase64String(token), text, StringComparison.Ordinal);
    }
}
