using CommunityToolkit.Mvvm.ComponentModel;
using Licenta.Core.Auth;
using Licenta.Core.Data;
using Licenta.Core.Logging;
using Licenta.Core.Ui;
using Microsoft.Extensions.Logging;

namespace Licenta.Core.ViewModels;

/// <summary>
/// The sign-in screen. The password is never stored here: the view hands it to
/// <see cref="SignInAsync"/> and clears its own input afterwards.
/// </summary>
public sealed partial class LoginViewModel : ObservableObject
{
    private static readonly TimeSpan OrphanLogoutTimeout = TimeSpan.FromSeconds(5);

    private readonly IAuthService _auth;
    private readonly IUserPreferencesService _preferences;
    private readonly IAppearanceService _appearance;
    private readonly IAppNavigator _navigator;
    private readonly ILocalizer _localizer;
    private readonly ViewScope _scope;
    private readonly ILogger<LoginViewModel> _logger;
    private readonly IRememberedLoginService? _remembered;

    public LoginViewModel(
        IAuthService auth,
        IUserPreferencesService preferences,
        IAppearanceService appearance,
        IAppNavigator navigator,
        ILocalizer localizer,
        ViewScope scope,
        ILogger<LoginViewModel> logger,
        IRememberedLoginService? remembered = null)
    {
        _remembered = remembered;
        _auth = auth ?? throw new ArgumentNullException(nameof(auth));
        _preferences = preferences ?? throw new ArgumentNullException(nameof(preferences));
        _appearance = appearance ?? throw new ArgumentNullException(nameof(appearance));
        _navigator = navigator ?? throw new ArgumentNullException(nameof(navigator));
        _localizer = localizer ?? throw new ArgumentNullException(nameof(localizer));
        _scope = scope ?? throw new ArgumentNullException(nameof(scope));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        Username = string.Empty;
    }

    [ObservableProperty]
    public partial string Username { get; set; }

    [ObservableProperty]
    public partial bool IsBusy { get; private set; }

    [ObservableProperty]
    public partial string? ErrorMessage { get; private set; }

    /// <summary>Why the screen is shown (session ended, administrator created); null when there is nothing to say.</summary>
    [ObservableProperty]
    public partial string? NoticeMessage { get; private set; }

    /// <summary>The input to focus after a failed attempt.</summary>
    public FormField FocusField { get; private set; } = FormField.Username;

    public void ShowNotice(LoginNotice notice)
    {
        NoticeMessage = notice switch
        {
            LoginNotice.SessionEnded => _localizer[TextKeys.LoginNoticeSessionEnded],
            LoginNotice.AdministratorCreated => _localizer[TextKeys.LoginNoticeAdministratorCreated],
            LoginNotice.AlreadyInitialized => _localizer[TextKeys.LoginNoticeAlreadyInitialized],
            _ => null,
        };
    }

    /// <summary>Returns true when the user was signed in and the main window was opened.</summary>
    public async Task<bool> SignInAsync(string password)
    {
        ArgumentNullException.ThrowIfNull(password);
        if (IsBusy)
        {
            return false;
        }

        var username = Username.Trim();
        if (username.Length == 0 || password.Length == 0)
        {
            ErrorMessage = _localizer[TextKeys.LoginEmptyFields];
            FocusField = username.Length == 0 ? FormField.Username : FormField.Password;
            return false;
        }

        IsBusy = true;
        ErrorMessage = null;
        NoticeMessage = null;
        FocusField = FormField.Password;
        try
        {
            var result = await _auth.LoginAsync(username, password, _scope.Token);
            if (result.Status != LoginStatus.Success)
            {
                // Same text whether or not the account exists.
                ErrorMessage = result.Status == LoginStatus.Throttled
                    ? Messages.Throttled(_localizer, result.RetryAfter)
                    : _localizer[TextKeys.LoginInvalidCredentials];
                return false;
            }

            // The account stays signed in on this computer, also after a restart, until sign-out.
            if (_remembered is not null && !_scope.Token.IsCancellationRequested)
            {
                await _remembered.RememberAsync(_scope.Token);
            }

            var preferences = _scope.Token.IsCancellationRequested ? null : await LoadPreferencesAsync();
            if (_scope.Token.IsCancellationRequested)
            {
                // The screen closed while the login or the preferences were in flight: do not
                // leave the session open and do not open the main window.
                await EndOrphanedSessionAsync();
                return false;
            }

            _appearance.Apply(preferences ?? _appearance.Defaults);
            _navigator.ShowShell();
            return true;
        }
        catch (DataAccessException ex)
        {
            _logger.UiDatabaseError(nameof(SignInAsync), ex);
            ErrorMessage = _localizer[TextKeys.ErrorDatabase];
            return false;
        }
        catch (OperationCanceledException)
        {
            // The screen was closed while the call was running.
            return false;
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>The user's own language and theme; null means the installation defaults. Never fails the sign-in.</summary>
    private async Task<UserPreferences?> LoadPreferencesAsync()
    {
        try
        {
            return await _preferences.LoadAsync(_scope.Token);
        }
        catch (Exception ex) when (ex is DataAccessException or OperationCanceledException)
        {
            _logger.UiPreferencesLoadFailed(ex);
            return null;
        }
    }

    private async Task EndOrphanedSessionAsync()
    {
        try
        {
            using var timeout = new CancellationTokenSource(OrphanLogoutTimeout);
            await _auth.LogoutAsync(timeout.Token);
        }
        catch (Exception ex) when (ex is DataAccessException or OperationCanceledException)
        {
            _logger.UiLogoutFailed(ex);
        }
    }
}
