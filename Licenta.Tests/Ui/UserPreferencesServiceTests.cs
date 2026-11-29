using Licenta.Core.Auth;
using Licenta.Core.Data;
using Licenta.Core.Ui;
using Licenta.Tests.Fakes;

namespace Licenta.Tests.Ui;

public sealed class UserPreferencesServiceTests : IDisposable
{
    private readonly FakePreferencesRepository _repository = new();
    private readonly SessionContext _session = new();
    private readonly ListLoggerProvider _logs = new();
    private readonly UserPreferencesService _service;

    public void Dispose() => _logs.Dispose();

    public UserPreferencesServiceTests()
    {
        _service = new UserPreferencesService(_repository, _session, _logs.CreateLogger<UserPreferencesService>());
    }

    private byte[] SignIn()
    {
        var token = FakeAuthRepository.NewToken();
        _session.SignIn(new AuthenticatedUser(3, "someone", Role.Operator), token);
        return token;
    }

    [Fact]
    public async Task LoadAsync_when_signed_out_returns_null_without_calling_the_repository()
    {
        var result = await _service.LoadAsync();

        Assert.Null(result);
        Assert.Empty(_repository.Calls);
    }

    [Fact]
    public async Task LoadAsync_returns_null_when_the_repository_says_the_session_is_not_valid()
    {
        SignIn();
        _repository.GetResult = null;

        Assert.Null(await _service.LoadAsync());
    }

    [Fact]
    public async Task LoadAsync_returns_null_when_nothing_is_stored()
    {
        SignIn();
        _repository.GetResult = new PreferencesRecord(null);

        Assert.Null(await _service.LoadAsync());
        Assert.Single(_repository.Calls);
    }

    [Fact]
    public async Task LoadAsync_returns_the_stored_preferences()
    {
        SignIn();
        var stored = new UserPreferences(AppLanguage.Romanian, AppTheme.Dark);
        _repository.GetResult = new PreferencesRecord(stored);

        Assert.Equal(stored, await _service.LoadAsync());
    }

    [Fact]
    public async Task LoadAsync_passes_a_copy_of_the_token_and_zeroes_that_copy_afterwards()
    {
        var token = SignIn();
        var expected = (byte[])token.Clone();
        byte[]? seen = null;
        _repository.GetResult = new PreferencesRecord(null);

        await _service.LoadAsync();

        seen = Assert.Single(_repository.ReceivedTokens);
        Assert.NotSame(token, seen);
        Assert.All(seen, b => Assert.Equal(0, b));
        Assert.Equal(expected, _session.CopyToken());
    }

    [Fact]
    public async Task LoadAsync_zeroes_the_token_copy_when_the_repository_throws()
    {
        SignIn();
        _repository.Exception = new DataAccessException("db", new InvalidOperationException());

        await Assert.ThrowsAsync<DataAccessException>(() => _service.LoadAsync());

        Assert.All(Assert.Single(_repository.ReceivedTokens), b => Assert.Equal(0, b));
    }

    [Fact]
    public async Task SaveAsync_when_signed_out_returns_false_without_calling_the_repository()
    {
        var saved = await _service.SaveAsync(new UserPreferences(AppLanguage.English, AppTheme.Light));

        Assert.False(saved);
        Assert.Empty(_repository.Calls);
    }

    [Theory]
    [InlineData((int)SetPreferencesDbStatus.Saved, true)]
    [InlineData((int)SetPreferencesDbStatus.Unauthorized, false)]
    [InlineData((int)SetPreferencesDbStatus.InvalidInput, false)]
    public async Task SaveAsync_maps_the_database_status(int status, bool expected)
    {
        SignIn();
        _repository.SetStatus = (SetPreferencesDbStatus)status;
        var choice = new UserPreferences(AppLanguage.Romanian, AppTheme.Dark);

        var saved = await _service.SaveAsync(choice);

        Assert.Equal(expected, saved);
        Assert.Equal(choice, Assert.Single(_repository.Saved));
    }

    [Fact]
    public async Task SaveAsync_logs_when_the_session_is_not_authorized()
    {
        SignIn();
        _repository.SetStatus = SetPreferencesDbStatus.Unauthorized;

        await _service.SaveAsync(new UserPreferences(AppLanguage.English, AppTheme.Dark));

        Assert.True(_logs.Contains(1061));
    }

    [Theory]
    [InlineData(99, 0)]
    [InlineData(0, 99)]
    public async Task SaveAsync_rejects_an_undefined_language_or_theme_without_calling_the_repository(int language, int theme)
    {
        SignIn();

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => _service.SaveAsync(new UserPreferences((AppLanguage)language, (AppTheme)theme)));

        Assert.Empty(_repository.Calls);
    }

    [Fact]
    public async Task SaveAsync_rejects_null()
    {
        await Assert.ThrowsAsync<ArgumentNullException>(() => _service.SaveAsync(null!));
    }

    [Fact]
    public async Task SaveAsync_zeroes_the_token_copy_after_the_call()
    {
        SignIn();

        await _service.SaveAsync(new UserPreferences(AppLanguage.English, AppTheme.Dark));

        Assert.All(Assert.Single(_repository.ReceivedTokens), b => Assert.Equal(0, b));
    }

    [Fact]
    public async Task SaveAsync_zeroes_the_token_copy_when_the_repository_throws()
    {
        SignIn();
        _repository.Exception = new DataAccessException("db", new InvalidOperationException());

        await Assert.ThrowsAsync<DataAccessException>(() => _service.SaveAsync(new UserPreferences(AppLanguage.English, AppTheme.Dark)));

        Assert.All(Assert.Single(_repository.ReceivedTokens), b => Assert.Equal(0, b));
    }
}
