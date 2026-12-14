using Licenta.Core.Auth;
using Licenta.Core.Data;
using Licenta.Core.Ui;
using Licenta.Core.ViewModels;
using Licenta.Tests.Fakes;

namespace Licenta.Tests.ViewModels;

/// <summary>The sign-in from the login kept on this computer, at start-up.</summary>
public sealed class StartupSignInTests : IDisposable
{
    private readonly FakeRememberedLoginService _remembered = new();
    private readonly FakeUserPreferencesService _preferences = new();
    private readonly FakeAppearanceService _appearance = new(new FakeLocalizer());
    private readonly ListLoggerProvider _logs = new();
    private readonly StartupSignIn _startup;

    public StartupSignInTests()
    {
        _startup = new StartupSignIn(_remembered, _preferences, _appearance, _logs.CreateLogger<StartupSignIn>());
    }

    public void Dispose() => _logs.Dispose();

    [Fact]
    public async Task Nothing_kept_means_the_login_screen_and_nothing_applied()
    {
        Assert.False(await _startup.TryAsync(CancellationToken.None));

        Assert.Empty(_appearance.Applied);
        Assert.Equal(0, _preferences.LoadCount);
    }

    [Fact]
    public async Task A_kept_login_applies_the_users_appearance()
    {
        _remembered.ResumeResult = new AuthenticatedUser(2, "operator", Role.Operator);
        _preferences.Stored = new UserPreferences(AppLanguage.Romanian, AppTheme.Dark);

        Assert.True(await _startup.TryAsync(CancellationToken.None));

        Assert.Equal(_preferences.Stored, Assert.Single(_appearance.Applied));
    }

    [Fact]
    public async Task Preferences_that_cannot_be_read_fall_back_to_the_defaults()
    {
        _remembered.ResumeResult = new AuthenticatedUser(2, "operator", Role.Operator);
        _preferences.LoadException = new DataAccessException("db", new InvalidOperationException());

        Assert.True(await _startup.TryAsync(CancellationToken.None));

        Assert.Equal(_appearance.Defaults, Assert.Single(_appearance.Applied));
    }

    [Fact]
    public async Task A_database_that_cannot_be_reached_means_the_login_screen()
    {
        _remembered.ResumeException = new DataAccessException("db", new InvalidOperationException());

        Assert.False(await _startup.TryAsync(CancellationToken.None));

        Assert.Empty(_appearance.Applied);
    }

    [Fact]
    public void The_constructor_refuses_missing_dependencies()
    {
        var logger = _logs.CreateLogger<StartupSignIn>();
        Assert.Throws<ArgumentNullException>(() => new StartupSignIn(null!, _preferences, _appearance, logger));
        Assert.Throws<ArgumentNullException>(() => new StartupSignIn(_remembered, null!, _appearance, logger));
        Assert.Throws<ArgumentNullException>(() => new StartupSignIn(_remembered, _preferences, null!, logger));
        Assert.Throws<ArgumentNullException>(() => new StartupSignIn(_remembered, _preferences, _appearance, null!));
    }
}
