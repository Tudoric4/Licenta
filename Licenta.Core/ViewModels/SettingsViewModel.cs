using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Licenta.Core.Auth;
using Licenta.Core.Camera;
using Licenta.Core.Data;
using Licenta.Core.Dataset;
using Licenta.Core.Logging;
using Licenta.Core.Ui;
using Microsoft.Extensions.Logging;

namespace Licenta.Core.ViewModels;

/// <summary>
/// Settings of the signed-in user: language, theme and their own password. A language or theme
/// choice is applied at once, without a restart, and saved to the user's account. An
/// administrator also sets the network camera of this station here (docs/camera-retea.md).
/// </summary>
public sealed partial class SettingsViewModel : PageViewModel
{
    /// <summary>How long "Test connection" waits for the first picture of a camera that did open.</summary>
    internal static readonly TimeSpan CameraTestTimeout = TimeSpan.FromSeconds(10);

    private readonly INetworkCameraStore _networkCamera;
    private readonly ICameraService _camera;
    private readonly TimeProvider _time;

    // What is stored now; the test button works on that, so it is offered only while the fields show it.
    private string _storedCameraAddress = string.Empty;
    private string _storedCameraUserName = string.Empty;
    private readonly IAuthService _auth;
    private readonly IUserPreferencesService _preferences;
    private readonly IAppearanceService _appearance;
    private readonly ISessionGuard _guard;
    private readonly ViewScope _scope;
    private readonly ILogger<SettingsViewModel> _logger;
    private readonly int _autoLockMinutes;

    /// <summary>True while the constructor sets the properties; that is not a user choice.</summary>
    private readonly bool _synchronizing;

    public SettingsViewModel(
        IAuthService auth,
        IUserPreferencesService preferences,
        IAppearanceService appearance,
        ISessionGuard guard,
        InactivityMonitor inactivity,
        ISessionContext session,
        INetworkCameraStore networkCamera,
        ICameraService camera,
        TimeProvider time,
        ILocalizer localizer,
        ViewScope scope,
        ILogger<SettingsViewModel> logger)
        : base(localizer)
    {
        ArgumentNullException.ThrowIfNull(inactivity);
        ArgumentNullException.ThrowIfNull(session);
        _networkCamera = networkCamera ?? throw new ArgumentNullException(nameof(networkCamera));
        _camera = camera ?? throw new ArgumentNullException(nameof(camera));
        _time = time ?? throw new ArgumentNullException(nameof(time));
        IsAdministrator = session.IsInRole(Role.Admin);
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

    /// <summary>The save started by the latest language or theme choice. Saves run one after another.</summary>
    internal Task PendingSave { get; private set; } = Task.CompletedTask;

    // ----- network camera (administrators only) -----

    /// <summary>
    /// Decides whether the network camera card is shown. The store checks the role again on
    /// every change; this only keeps the card away from who cannot use it.
    /// </summary>
    public bool IsAdministrator { get; }

    /// <summary>As typed: <c>rtsp://host[:port]/path</c>, without user name and password.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(TestCameraCommand))]
    public partial string CameraAddress { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(TestCameraCommand))]
    public partial string CameraUserName { get; set; } = string.Empty;

    /// <summary>True when a camera is stored for this station.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(TestCameraCommand), nameof(RemoveCameraCommand))]
    public partial bool HasNetworkCamera { get; private set; }

    /// <summary>True when the stored camera has a password. The password itself is never read back.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CameraPasswordHint))]
    public partial bool CameraHasPassword { get; private set; }

    /// <summary>Ticked to store the camera without the password it has now; offered only when it has one.</summary>
    [ObservableProperty]
    public partial bool ClearCameraPassword { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanEditCamera))]
    [NotifyCanExecuteChangedFor(nameof(TestCameraCommand), nameof(RemoveCameraCommand))]
    public partial bool IsCameraBusy { get; private set; }

    [ObservableProperty]
    public partial string? CameraError { get; private set; }

    [ObservableProperty]
    public partial string? CameraInfo { get; private set; }

    public bool CanEditCamera => !IsCameraBusy;

    public string CameraPasswordHint => Localizer[CameraHasPassword ? TextKeys.SettingsCameraPasswordKept : TextKeys.SettingsCameraPasswordNone];

    public override async Task OnNavigatedToAsync()
    {
        PasswordError = null;
        PasswordInfo = null;
        CameraError = null;
        CameraInfo = null;
        if (IsAdministrator && !IsCameraBusy)
        {
            try
            {
                await LoadCameraAsync(_scope.Token);
            }
            catch (OperationCanceledException)
            {
                // The window was closed meanwhile.
            }
        }
    }

    /// <summary>
    /// Stores the camera as typed. An empty <paramref name="password"/> keeps the stored one, which
    /// the store allows only for the same host, port and user name, unless
    /// <see cref="ClearCameraPassword"/> asks for none. Returns true when it was stored.
    /// </summary>
    public async Task<bool> SaveCameraAsync(string password)
    {
        ArgumentNullException.ThrowIfNull(password);
        if (!IsAdministrator || IsCameraBusy)
        {
            return false;
        }

        IsCameraBusy = true;
        CameraError = null;
        CameraInfo = null;
        try
        {
            // The role is the one the database knows now, not the one of the login: a session that
            // was revoked or whose account changed ends here, and the store then refuses.
            await _guard.VerifySessionAsync(_scope.Token);
            var hadPassword = CameraHasPassword;
            var clear = ClearCameraPassword && password.Length == 0;
            var status = await _networkCamera.SaveAsync(
                CameraAddress,
                CameraUserName,
                password.Length != 0 ? password : clear ? string.Empty : null,
                _scope.Token);
            switch (status)
            {
                case NetworkCameraSaveStatus.Saved:
                    await LoadCameraAsync(_scope.Token);

                    // Said in words: a camera that suddenly asks for its password again would
                    // otherwise look like a fault.
                    var dropped = hadPassword && password.Length == 0 && !clear && !CameraHasPassword && CameraUserName.Length != 0;
                    CameraInfo = Localizer[dropped ? TextKeys.SettingsCameraSavedPasswordDropped : TextKeys.SettingsCameraSaved];
                    return true;
                case NetworkCameraSaveStatus.InvalidAddress:
                    CameraError = Localizer[TextKeys.SettingsCameraErrorAddress];
                    return false;
                case NetworkCameraSaveStatus.InvalidCredentials:
                    CameraError = Localizer[TextKeys.SettingsCameraErrorCredentials];
                    return false;
                case NetworkCameraSaveStatus.NotAuthorized:
                    CameraError = Localizer[TextKeys.ErrorNotAuthorized];
                    return false;
                default:
                    CameraError = Localizer[TextKeys.SettingsCameraErrorStorage];
                    return false;
            }
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        finally
        {
            IsCameraBusy = false;
        }
    }

    /// <summary>Opens the stored camera, waits for one picture and says what arrived.</summary>
    [RelayCommand(CanExecute = nameof(CanTestCamera))]
    public async Task TestCameraAsync()
    {
        if (!CanTestCamera())
        {
            return;
        }

        IsCameraBusy = true;
        CameraError = null;
        CameraInfo = null;
        try
        {
            var opened = await _camera.OpenAsync(CameraSource.Network, _scope.Token);
            if (opened.Session is not { } session)
            {
                CameraError = Localizer[opened.Status == CameraOpenStatus.NotConfigured
                    ? TextKeys.CameraErrorNotConfigured
                    : TextKeys.CameraErrorUnreachable];
                return;
            }

            await using (session)
            {
                if (await WaitForPictureAsync(session, _scope.Token) is { } frame)
                {
                    CameraInfo = Localizer.Format(TextKeys.SettingsCameraTestOk, frame.Width, frame.Height);
                }
                else
                {
                    CameraError = Localizer[TextKeys.SettingsCameraTestNoPicture];
                }
            }
        }
        catch (OperationCanceledException)
        {
            // The window was closed while the camera was answering.
        }
        finally
        {
            IsCameraBusy = false;
        }
    }

    /// <summary>Forgets the stored camera and its credentials.</summary>
    [RelayCommand(CanExecute = nameof(CanRemoveCamera))]
    public async Task RemoveCameraAsync()
    {
        if (!CanRemoveCamera())
        {
            return;
        }

        IsCameraBusy = true;
        CameraError = null;
        CameraInfo = null;
        try
        {
            await _guard.VerifySessionAsync(_scope.Token);
            var status = await _networkCamera.RemoveAsync(_scope.Token);
            switch (status)
            {
                case NetworkCameraSaveStatus.Saved:
                    await LoadCameraAsync(_scope.Token);
                    CameraInfo = Localizer[TextKeys.SettingsCameraRemoved];
                    break;
                case NetworkCameraSaveStatus.NotAuthorized:
                    CameraError = Localizer[TextKeys.ErrorNotAuthorized];
                    break;
                default:
                    CameraError = Localizer[TextKeys.SettingsCameraErrorStorage];
                    break;
            }
        }
        catch (OperationCanceledException)
        {
            // The window was closed meanwhile.
        }
        finally
        {
            IsCameraBusy = false;
        }
    }

    private bool CanTestCamera() =>
        IsAdministrator
        && HasNetworkCamera
        && !IsCameraBusy
        && string.Equals(CameraAddress.Trim(), _storedCameraAddress, StringComparison.Ordinal)
        && string.Equals(CameraUserName.Trim(), _storedCameraUserName, StringComparison.Ordinal);

    private bool CanRemoveCamera() => IsAdministrator && HasNetworkCamera && !IsCameraBusy;

    private async Task LoadCameraAsync(CancellationToken token)
    {
        var info = await _networkCamera.GetInfoAsync(token);
        _storedCameraAddress = info?.Address ?? string.Empty;
        _storedCameraUserName = info?.UserName ?? string.Empty;
        CameraAddress = _storedCameraAddress;
        CameraUserName = _storedCameraUserName;
        CameraHasPassword = info?.HasPassword ?? false;
        ClearCameraPassword = false;
        HasNetworkCamera = info is not null;
        TestCameraCommand.NotifyCanExecuteChanged();
    }

    /// <summary>The first picture of the session, or null when none arrived in time or the camera stopped.</summary>
    private async Task<CameraFrame?> WaitForPictureAsync(ICameraSession session, CancellationToken token)
    {
        var arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnFrame(object? sender, EventArgs e) => arrived.TrySetResult();
        session.FrameAvailable += OnFrame;
        try
        {
            if (session.GetLatestFrame() is { } ready)
            {
                return ready;
            }

            using var waiting = CancellationTokenSource.CreateLinkedTokenSource(token);
            var timeout = Task.Delay(CameraTestTimeout, _time, waiting.Token);
            var first = await Task.WhenAny(arrived.Task, session.Lost, timeout);
            await waiting.CancelAsync();
            token.ThrowIfCancellationRequested();
            return ReferenceEquals(first, arrived.Task) ? session.GetLatestFrame() : null;
        }
        finally
        {
            session.FrameAvailable -= OnFrame;
        }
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
        OnPropertyChanged(nameof(CameraPasswordHint));
        PasswordError = null;
        PasswordInfo = null;
        CameraError = null;
        CameraInfo = null;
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
