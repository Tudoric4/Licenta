using Licenta.Core.Auth;
using Licenta.Core.Data;
using Licenta.Core.Logging;
using Licenta.Core.Ui;
using Microsoft.Extensions.Logging;

namespace Licenta.Core.ViewModels;

/// <summary>
/// At start-up: signs in from the login kept on this computer (<see cref="IRememberedLoginService"/>)
/// and applies the user's language and theme, so the main window opens without the login screen.
/// </summary>
public sealed class StartupSignIn
{
    private readonly IRememberedLoginService _remembered;
    private readonly IUserPreferencesService _preferences;
    private readonly IAppearanceService _appearance;
    private readonly ILogger<StartupSignIn> _logger;

    public StartupSignIn(
        IRememberedLoginService remembered,
        IUserPreferencesService preferences,
        IAppearanceService appearance,
        ILogger<StartupSignIn> logger)
    {
        _remembered = remembered ?? throw new ArgumentNullException(nameof(remembered));
        _preferences = preferences ?? throw new ArgumentNullException(nameof(preferences));
        _appearance = appearance ?? throw new ArgumentNullException(nameof(appearance));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <summary>
    /// True when a user is signed in and the appearance is theirs: the caller opens the main
    /// window. False: the login screen. Never throws, except for cancellation. UI thread (the
    /// appearance is applied here).
    /// </summary>
    public async Task<bool> TryAsync(CancellationToken cancellationToken)
    {
        try
        {
            if (await _remembered.ResumeAsync(cancellationToken) is null)
            {
                return false;
            }
        }
        catch (DataAccessException ex)
        {
            _logger.UiDatabaseError(nameof(StartupSignIn), ex);
            return false;
        }

        UserPreferences? preferences = null;
        try
        {
            preferences = await _preferences.LoadAsync(cancellationToken);
        }
        catch (DataAccessException ex)
        {
            _logger.UiPreferencesLoadFailed(ex);
        }

        _appearance.Apply(preferences ?? _appearance.Defaults);
        return true;
    }
}
