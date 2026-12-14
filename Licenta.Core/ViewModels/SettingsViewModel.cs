using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Licenta.Core.Auth;
using Licenta.Core.Data;
using Licenta.Core.Logging;
using Licenta.Core.Ui;
using Microsoft.Extensions.Logging;

namespace Licenta.Core.ViewModels;

/// <summary>
/// Settings of the signed-in user: language, theme, their own password and signing out (the
/// account stays signed in on this computer until then); for an administrator also the ML
/// environment card (<see cref="MlEnvironment"/>). A language or theme choice is applied at once,
/// without a restart, and saved to the user's account.
/// </summary>
public sealed partial class SettingsViewModel : PageViewModel
{
    private readonly IAuthService _auth;
    private readonly IUserPreferencesService _preferences;
    private readonly IAppearanceService _appearance;
    private readonly ISessionGuard _guard;
    private readonly ViewScope _scope;
    private readonly ILogger<SettingsViewModel> _logger;
    private readonly int _autoLockMinutes;
    private readonly IRememberedLoginService? _remembered;
    private readonly IShellCommands? _shell;

    /// <summary>True while the constructor sets the properties; that is not a user choice.</summary>
    private readonly bool _synchronizing;

    public SettingsViewModel(
        IAuthService auth,
        IUserPreferencesService preferences,
        IAppearanceService appearance,
        ISessionGuard guard,
        InactivityMonitor inactivity,
        ILocalizer localizer,
        ViewScope scope,
        ILogger<SettingsViewModel> logger,
        ISessionContext? session = null,
        MlEnvironmentViewModel? mlEnvironment = null,
        IRememberedLoginService? remembered = null,
        IShellCommands? shell = null)
        : base(localizer)
    {
        _remembered = remembered;
        _shell = shell;

        // The ML environment is a concern of administrators only.
        MlEnvironment = session?.IsInRole(Role.Admin) == true ? mlEnvironment : null;
        ArgumentNullException.ThrowIfNull(inactivity);
        _auth = auth ?? throw new ArgumentNullException(nameof(auth));
        _preferences = preferences ?? throw new ArgumentNullException(nameof(preferences));
        _appearance = appearance ?? throw new ArgumentNullException(nameof(appearance));
        _guard = guard ?? throw new ArgumentNullException(nameof(guard));
        _scope = scope ?? throw new ArgumentNullException(nameof(scope));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _autoLockMinutes = (int)Math.Round(inactivity.Timeout.TotalMinutes);

        Languages =
        [
            new(AppLanguage.English, Localizer[TextKeys.LanguageEnglish]),
            new(AppLanguage.Romanian, Localizer[TextKeys.LanguageRomanian]),
        ];
        Themes =
        [
            new(AppTheme.Light, Localizer[TextKeys.ThemeLight]),
            new(AppTheme.Dark, Localizer[TextKeys.ThemeDark]),
        ];
        _synchronizing = true;
        Language = appearance.Current.Language;
        Theme = appearance.Current.Theme;
        _synchronizing = false;
    }

    public override AppPage Page => AppPage.Settings;

    public IReadOnlyList<Choice<AppLanguage>> Languages { get; }

    public IReadOnlyList<Choice<AppTheme>> Themes { get; }

    [ObservableProperty]
    public partial AppLanguage Language { get; set; }

    [ObservableProperty]
    public partial AppTheme Theme { get; set; }

    /// <summary>Set when a choice was applied but could not be saved to the account.</summary>
    [ObservableProperty]
    public partial string? PreferencesError { get; private set; }

    [ObservableProperty]
    public partial bool IsBusy { get; private set; }

    [ObservableProperty]
    public partial string? PasswordError { get; private set; }

    [ObservableProperty]
    public partial string? PasswordInfo { get; private set; }

    public string AutoLockText => Localizer.Format(TextKeys.SettingsAutoLockInfo, _autoLockMinutes);

    /// <summary>The ML environment card; null for a user who is not an administrator.</summary>
    public MlEnvironmentViewModel? MlEnvironment { get; }

    public bool HasMlEnvironment => MlEnvironment is not null;

    /// <summary>Ends the session and stops keeping it on this computer.</summary>
    [RelayCommand]
    public async Task SignOutAsync()
    {
        if (_shell is not null)
        {
            await _shell.SignOutAsync();
        }
    }

    /// <summary>The save started by the latest language or theme choice. Saves run one after another.</summary>
    internal Task PendingSave { get; private set; } = Task.CompletedTask;

    public override Task OnNavigatedToAsync()
    {
        PasswordError = null;
        PasswordInfo = null;
        return Task.CompletedTask;
    }

    /// <summary>Returns true when the password was changed.</summary>
    public async Task<bool> ChangePasswordAsync(string currentPassword, string newPassword, string confirmation)
    {
        ArgumentNullException.ThrowIfNull(currentPassword);
        ArgumentNullException.ThrowIfNull(newPassword);
        ArgumentNullException.ThrowIfNull(confirmation);
        if (IsBusy)
        {
            return false;
        }

        PasswordInfo = null;
        if (currentPassword.Length == 0 || newPassword.Length == 0 || confirmation.Length == 0)
        {
            PasswordError = Localizer[TextKeys.ValidationEmptyFields];
            return false;
        }

        if (!string.Equals(newPassword, confirmation, StringComparison.Ordinal))
        {
            PasswordError = Localizer[TextKeys.ValidationPasswordsDoNotMatch];
            return false;
        }

        IsBusy = true;
        PasswordError = null;
        try
        {
            var status = await _auth.ChangeOwnPasswordAsync(currentPassword, newPassword, _scope.Token);
            switch (status)
            {
                case ChangePasswordStatus.Changed:
                    PasswordInfo = Localizer[TextKeys.SettingsPasswordChanged];

                    // A new password ends the login kept on this computer (docs/auth.md): kept again.
                    if (_remembered is not null)
                    {
                        await _remembered.RememberAsync(_scope.Token);
                    }

                    return true;
                case ChangePasswordStatus.InvalidCurrentPassword:
                    PasswordError = Localizer[TextKeys.SettingsPasswordWrongCurrent];
                    return false;
                case ChangePasswordStatus.InvalidNewPassword:
                    PasswordError = Localizer[TextKeys.ValidationInvalidPassword];
                    return false;
                case ChangePasswordStatus.Throttled:
                    PasswordError = Localizer[TextKeys.ThrottledGeneric];
                    return false;
                case ChangePasswordStatus.NotAuthorized:
                    PasswordError = Localizer[TextKeys.ErrorSessionEnded];
                    await _guard.VerifySessionAsync(_scope.Token);
                    return false;
                default:
                    _logger.UiUnexpectedStatus(nameof(ChangePasswordAsync), status.ToString());
                    PasswordError = Localizer[TextKeys.ErrorGeneric];
                    return false;
            }
        }
        catch (DataAccessException ex)
        {
            _logger.UiDatabaseError(nameof(ChangePasswordAsync), ex);
            PasswordError = Localizer[TextKeys.ErrorDatabase];
            return false;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        finally
        {
            IsBusy = false;
        }
    }

    protected override void OnUiLanguageChanged()
    {
        foreach (var language in Languages)
        {
            language.Name = Localizer[TextKeys.ForLanguage(language.Value)];
        }

        foreach (var theme in Themes)
        {
            theme.Name = Localizer[TextKeys.ForTheme(theme.Value)];
        }

        OnPropertyChanged(nameof(AutoLockText));
        PasswordError = null;
        PasswordInfo = null;
    }

    partial void OnLanguageChanged(AppLanguage value) => OnChoiceChanged();

    partial void OnThemeChanged(AppTheme value) => OnChoiceChanged();

    private void OnChoiceChanged()
    {
        if (_synchronizing || !Enum.IsDefined(Language) || !Enum.IsDefined(Theme))
        {
            return;
        }

        var choice = new UserPreferences(Language, Theme);
        if (choice == _appearance.Current)
        {
            return;
        }

        // Applied first and synchronously: the interface changes even if saving fails.
        _appearance.Apply(choice);
        PendingSave = SaveAsync(PendingSave, choice);
    }

    private async Task SaveAsync(Task previous, UserPreferences choice)
    {
        // One save at a time, in the order of the choices, so the last choice is what stays stored.
        // An earlier save that failed unexpectedly must not stop the later ones.
        await previous.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);

        try
        {
            if (await _preferences.SaveAsync(choice, _scope.Token))
            {
                PreferencesError = null;
                return;
            }

            PreferencesError = Localizer[TextKeys.ErrorSessionEnded];
            await _guard.VerifySessionAsync(_scope.Token);
        }
        catch (DataAccessException ex)
        {
            _logger.UiDatabaseError(nameof(SaveAsync), ex);
            PreferencesError = Localizer[TextKeys.SettingsPreferencesNotSaved];
        }
        catch (OperationCanceledException)
        {
            // The window was closed while the call was running.
        }
    }
}
