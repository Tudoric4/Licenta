using Licenta.Core.Auth;
using Licenta.Core.Camera;
using Licenta.Core.Data;
using Licenta.Core.Ui;
using Licenta.Core.ViewModels;
using Licenta.Tests.Fakes;

namespace Licenta.Tests.ViewModels;

public sealed class SettingsViewModelTests : IDisposable
{
    private const string Current = "old password 1";
    private const string New = "new password 22";

    private readonly FakeAuthService _auth = new();
    private readonly FakeUserPreferencesService _preferences = new();
    private readonly FakeLocalizer _localizer = new();
    private readonly FakeAppearanceService _appearance;
    private readonly FakeSessionGuard _guard = new();
    private readonly ManualTimeProvider _time = new();
    private readonly ViewScope _scope = new();
    private readonly ListLoggerProvider _logs = new();
    private readonly List<SettingsViewModel> _created = [];
    private readonly FakeSessionContext _session = new(new AuthenticatedUser(1, "admin", Role.Admin));
    private readonly FakeProjectStore _files = new();
    private readonly FakeSecretProtector _protector = new();
    private readonly FakeCameraService _camera = new();
    private readonly NetworkCameraStore _cameraStore;

    public SettingsViewModelTests()
    {
        _appearance = new FakeAppearanceService(_localizer);
        _cameraStore = new NetworkCameraStore(_files, _protector, _session, _logs.CreateLogger<NetworkCameraStore>());
    }

    public void Dispose()
    {
        foreach (var vm in _created)
        {
            vm.Dispose();
        }

        _scope.Dispose();
        _cameraStore.Dispose();
        _logs.Dispose();
    }

    private SettingsViewModel Create(int autoLockMinutes = 15)
    {
        var vm = new SettingsViewModel(
            _auth,
            _preferences,
            _appearance,
            _guard,
            new InactivityMonitor(_time, TimeSpan.FromMinutes(autoLockMinutes)),
            _session,
            _cameraStore,
            _camera,
            _time,
            _localizer,
            _scope,
            _logs.CreateLogger<SettingsViewModel>());
        _created.Add(vm);
        return vm;
    }

    // ----- Initial state -----

    [Fact]
    public void Initial_choices_come_from_the_current_appearance_without_applying_or_saving_anything()
    {
        _appearance.Current = new UserPreferences(AppLanguage.Romanian, AppTheme.Dark);

        var vm = Create();

        Assert.Equal(AppLanguage.Romanian, vm.Language);
        Assert.Equal(AppTheme.Dark, vm.Theme);
        Assert.Empty(_appearance.Applied);
        Assert.Empty(_preferences.Saved);
        Assert.Equal(AppPage.Settings, vm.Page);
        Assert.True(vm.PendingSave.IsCompleted);
    }

    [Fact]
    public void Languages_and_themes_list_every_value_with_its_localized_name()
    {
        var vm = Create();

        Assert.Equal([AppLanguage.English, AppLanguage.Romanian], vm.Languages.Select(l => l.Value));
        Assert.Equal([TextKeys.LanguageEnglish, TextKeys.LanguageRomanian], vm.Languages.Select(l => l.Name));
        Assert.Equal([AppTheme.Light, AppTheme.Dark], vm.Themes.Select(t => t.Value));
        Assert.Equal([TextKeys.ThemeLight, TextKeys.ThemeDark], vm.Themes.Select(t => t.Name));
    }

    [Theory]
    [InlineData(5)]
    [InlineData(15)]
    [InlineData(60)]
    public void AutoLockText_uses_the_monitor_timeout_in_minutes(int minutes)
    {
        var vm = Create(minutes);

        Assert.Equal($"Settings_AutoLockInfo|{minutes}", vm.AutoLockText);
    }

    // ----- Choosing language and theme -----

    [Fact]
    public async Task Changing_the_language_applies_it_before_the_save_completes_and_then_saves_the_pair()
    {
        var vm = Create();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _preferences.SaveGate = gate;

        vm.Language = AppLanguage.Romanian;

        Assert.Equal(new UserPreferences(AppLanguage.Romanian, AppTheme.Light), Assert.Single(_appearance.Applied));
        Assert.Equal(AppLanguage.Romanian, _appearance.Current.Language);
        Assert.False(vm.PendingSave.IsCompleted);

        gate.SetResult();
        await vm.PendingSave;

        Assert.Equal(new UserPreferences(AppLanguage.Romanian, AppTheme.Light), Assert.Single(_preferences.Saved));
        Assert.Null(vm.PreferencesError);
    }

    [Fact]
    public async Task Changing_the_theme_applies_it_immediately_and_saves_the_pair()
    {
        var vm = Create();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _preferences.SaveGate = gate;

        vm.Theme = AppTheme.Dark;

        Assert.Equal(new UserPreferences(AppLanguage.English, AppTheme.Dark), Assert.Single(_appearance.Applied));
        Assert.False(vm.PendingSave.IsCompleted);

        gate.SetResult();
        await vm.PendingSave;

        Assert.Equal(new UserPreferences(AppLanguage.English, AppTheme.Dark), Assert.Single(_preferences.Saved));
    }

    [Fact]
    public async Task Setting_the_same_value_again_does_nothing()
    {
        var vm = Create();
        vm.Theme = AppTheme.Dark;
        await vm.PendingSave;

        vm.Theme = AppTheme.Dark;
        vm.Language = AppLanguage.English;
        await vm.PendingSave;

        Assert.Single(_appearance.Applied);
        Assert.Single(_preferences.Saved);
    }

    [Fact]
    public async Task Choosing_what_is_already_applied_does_not_save()
    {
        // The appearance was changed elsewhere (for example by the login screen) to what is chosen here.
        var vm = Create();
        _appearance.Current = new UserPreferences(AppLanguage.English, AppTheme.Dark);

        vm.Theme = AppTheme.Dark;
        await vm.PendingSave;

        Assert.Empty(_appearance.Applied);
        Assert.Empty(_preferences.Saved);
    }

    [Fact]
    public async Task Two_quick_changes_are_saved_in_order_and_the_last_choice_is_what_stays_stored()
    {
        var vm = Create();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _preferences.SaveGate = gate;

        vm.Language = AppLanguage.Romanian;
        vm.Theme = AppTheme.Dark;

        // Both are applied at once; the second save has not started while the first is in flight.
        Assert.Equal(2, _appearance.Applied.Count);
        Assert.Single(_preferences.Saved);

        gate.SetResult();
        await vm.PendingSave;

        Assert.Equal(
            [
                new UserPreferences(AppLanguage.Romanian, AppTheme.Light),
                new UserPreferences(AppLanguage.Romanian, AppTheme.Dark),
            ],
            _preferences.Saved);
        Assert.Equal(new UserPreferences(AppLanguage.Romanian, AppTheme.Dark), _preferences.Stored);
    }

    [Fact]
    public async Task A_save_that_returns_false_shows_session_ended_and_asks_the_guard_but_keeps_the_change_applied()
    {
        var vm = Create();
        _preferences.SaveResult = false;

        vm.Theme = AppTheme.Dark;
        await vm.PendingSave;

        Assert.Equal(TextKeys.ErrorSessionEnded, vm.PreferencesError);
        Assert.Equal(1, _guard.Calls);
        Assert.Equal(AppTheme.Dark, _appearance.Current.Theme);
    }

    [Fact]
    public async Task A_save_that_throws_a_database_error_shows_not_saved_while_the_change_stays_applied()
    {
        var vm = Create();
        _preferences.SaveException = new DataAccessException("db", new InvalidOperationException());

        vm.Language = AppLanguage.Romanian;
        await vm.PendingSave;

        Assert.Equal(TextKeys.SettingsPreferencesNotSaved, vm.PreferencesError);
        Assert.Equal(AppLanguage.Romanian, _appearance.Current.Language);
        Assert.Equal(0, _guard.Calls);
    }

    [Fact]
    public async Task A_later_successful_save_clears_the_preferences_error()
    {
        var vm = Create();
        _preferences.SaveException = new DataAccessException("db", new InvalidOperationException());
        vm.Theme = AppTheme.Dark;
        await vm.PendingSave;
        Assert.NotNull(vm.PreferencesError);

        _preferences.SaveException = null;
        vm.Theme = AppTheme.Light;
        await vm.PendingSave;

        Assert.Null(vm.PreferencesError);
    }

    [Fact]
    public async Task A_failed_save_does_not_stop_the_next_one()
    {
        var vm = Create();
        _preferences.SaveException = new DataAccessException("db", new InvalidOperationException());
        vm.Theme = AppTheme.Dark;
        _preferences.SaveException = null;
        vm.Language = AppLanguage.Romanian;

        await vm.PendingSave;

        Assert.Equal(2, _preferences.Saved.Count);
        Assert.Equal(new UserPreferences(AppLanguage.Romanian, AppTheme.Dark), _preferences.Stored);
    }

    // ----- Language change coming from outside -----

    [Fact]
    public async Task Language_change_updates_the_names_in_place_and_does_not_save_again()
    {
        var vm = Create();
        var languages = vm.Languages.ToList();
        var themes = vm.Themes.ToList();
        _localizer.Suffix = "!";

        _localizer.RaiseLanguageChanged();
        await vm.PendingSave;

        Assert.Same(languages[0], vm.Languages[0]);
        Assert.Same(languages[1], vm.Languages[1]);
        Assert.Same(themes[0], vm.Themes[0]);
        Assert.Same(themes[1], vm.Themes[1]);
        Assert.Equal(TextKeys.LanguageEnglish + "!", languages[0].Name);
        Assert.Equal(TextKeys.LanguageRomanian + "!", languages[1].Name);
        Assert.Equal(TextKeys.ThemeLight + "!", themes[0].Name);
        Assert.Equal(TextKeys.ThemeDark + "!", themes[1].Name);
        Assert.Empty(_appearance.Applied);
        Assert.Empty(_preferences.Saved);
    }

    [Fact]
    public async Task Choosing_a_language_saves_once_even_though_applying_it_raises_the_language_event()
    {
        var vm = Create();

        vm.Language = AppLanguage.Romanian;
        await vm.PendingSave;

        Assert.Single(_appearance.Applied);
        Assert.Single(_preferences.Saved);
    }

    [Fact]
    public async Task Language_change_clears_the_password_messages_and_refreshes_the_auto_lock_text()
    {
        var vm = Create();
        await vm.ChangePasswordAsync(Current, New, New);
        Assert.NotNull(vm.PasswordInfo);
        var changed = new List<string?>();
        vm.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        _localizer.RaiseLanguageChanged();

        Assert.Null(vm.PasswordInfo);
        Assert.Null(vm.PasswordError);
        Assert.Contains(nameof(SettingsViewModel.AutoLockText), changed);
    }

    // ----- Changing the password -----

    [Theory]
    [InlineData("", New, New)]
    [InlineData(Current, "", New)]
    [InlineData(Current, New, "")]
    public async Task ChangePasswordAsync_with_an_empty_field_shows_the_message_without_calling_auth(string current, string password, string confirmation)
    {
        var vm = Create();

        var result = await vm.ChangePasswordAsync(current, password, confirmation);

        Assert.False(result);
        Assert.Equal(TextKeys.ValidationEmptyFields, vm.PasswordError);
        Assert.Empty(_auth.ChangePasswordCalls);
    }

    [Fact]
    public async Task ChangePasswordAsync_with_different_new_passwords_shows_the_mismatch_message()
    {
        var vm = Create();

        var result = await vm.ChangePasswordAsync(Current, New, New + "x");

        Assert.False(result);
        Assert.Equal(TextKeys.ValidationPasswordsDoNotMatch, vm.PasswordError);
        Assert.Empty(_auth.ChangePasswordCalls);
    }

    [Fact]
    public async Task ChangePasswordAsync_rejects_null_arguments()
    {
        var vm = Create();

        await Assert.ThrowsAsync<ArgumentNullException>(() => vm.ChangePasswordAsync(null!, New, New));
        await Assert.ThrowsAsync<ArgumentNullException>(() => vm.ChangePasswordAsync(Current, null!, New));
        await Assert.ThrowsAsync<ArgumentNullException>(() => vm.ChangePasswordAsync(Current, New, null!));
    }

    [Fact]
    public async Task ChangePasswordAsync_changed_reports_success()
    {
        var vm = Create();

        var result = await vm.ChangePasswordAsync(Current, New, New);

        Assert.True(result);
        Assert.Equal(TextKeys.SettingsPasswordChanged, vm.PasswordInfo);
        Assert.Null(vm.PasswordError);
        Assert.Equal((Current, New), Assert.Single(_auth.ChangePasswordCalls));
        Assert.False(vm.IsBusy);
    }

    [Theory]
    [InlineData(ChangePasswordStatus.InvalidCurrentPassword, TextKeys.SettingsPasswordWrongCurrent)]
    [InlineData(ChangePasswordStatus.InvalidNewPassword, TextKeys.ValidationInvalidPassword)]
    [InlineData(ChangePasswordStatus.Throttled, TextKeys.ThrottledGeneric)]
    public async Task ChangePasswordAsync_failure_shows_the_matching_message(ChangePasswordStatus status, string expectedKey)
    {
        var vm = Create();
        _auth.ChangePasswordResult = status;

        var result = await vm.ChangePasswordAsync(Current, New, New);

        Assert.False(result);
        Assert.Equal(expectedKey, vm.PasswordError);
        Assert.Null(vm.PasswordInfo);
        Assert.Equal(0, _guard.Calls);
    }

    [Fact]
    public async Task ChangePasswordAsync_not_authorized_shows_session_ended_and_asks_the_guard()
    {
        var vm = Create();
        _auth.ChangePasswordResult = ChangePasswordStatus.NotAuthorized;

        var result = await vm.ChangePasswordAsync(Current, New, New);

        Assert.False(result);
        Assert.Equal(TextKeys.ErrorSessionEnded, vm.PasswordError);
        Assert.Equal(1, _guard.Calls);
    }

    [Fact]
    public async Task ChangePasswordAsync_database_error_shows_the_generic_database_message()
    {
        var vm = Create();
        _auth.ChangePasswordException = new DataAccessException("secret", new InvalidOperationException());

        var result = await vm.ChangePasswordAsync(Current, New, New);

        Assert.False(result);
        Assert.Equal(TextKeys.ErrorDatabase, vm.PasswordError);
        Assert.False(vm.IsBusy);
    }

    [Fact]
    public async Task ChangePasswordAsync_is_busy_during_the_call_and_ignores_a_second_one()
    {
        var vm = Create();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _auth.Gate = gate;

        var first = vm.ChangePasswordAsync(Current, New, New);
        Assert.True(vm.IsBusy);
        var second = await vm.ChangePasswordAsync(Current, New, New);
        gate.SetResult();
        var firstResult = await first;

        Assert.False(second);
        Assert.True(firstResult);
        Assert.False(vm.IsBusy);
        Assert.Single(_auth.ChangePasswordCalls);
    }

    [Fact]
    public async Task ChangePasswordAsync_clears_an_earlier_success_message_when_the_next_attempt_fails_validation()
    {
        var vm = Create();
        await vm.ChangePasswordAsync(Current, New, New);

        await vm.ChangePasswordAsync(Current, New, "different");

        Assert.Null(vm.PasswordInfo);
        Assert.Equal(TextKeys.ValidationPasswordsDoNotMatch, vm.PasswordError);
    }

    [Fact]
    public async Task OnNavigatedToAsync_clears_the_password_messages()
    {
        var vm = Create();
        await vm.ChangePasswordAsync(Current, New, New);

        await vm.OnNavigatedToAsync();

        Assert.Null(vm.PasswordInfo);
        Assert.Null(vm.PasswordError);
    }

    [Fact]
    public async Task ChangePasswordAsync_does_not_log_any_password()
    {
        var vm = Create();
        _auth.ChangePasswordException = new DataAccessException("db", new InvalidOperationException());
        await vm.ChangePasswordAsync(Current, New, New);
        _auth.ChangePasswordException = null;
        _auth.ChangePasswordResult = ChangePasswordStatus.InvalidCurrentPassword;
        await vm.ChangePasswordAsync(Current, New, New);

        Assert.DoesNotContain(Current, _logs.AllText, StringComparison.Ordinal);
        Assert.DoesNotContain(New, _logs.AllText, StringComparison.Ordinal);
    }

    // ----- Network camera (administrators only) -----

    private const string CameraAddress = "rtsp://192.168.1.50:8554/live";
    private const string CameraPassword = "Tr1cky-P@ss:word";

    private async Task<SettingsViewModel> CreateWithCameraAsync(string? userName = "operator1", string? password = CameraPassword)
    {
        Assert.Equal(NetworkCameraSaveStatus.Saved, await _cameraStore.SaveAsync(CameraAddress, userName, password));
        var vm = Create();
        await vm.OnNavigatedToAsync();
        return vm;
    }

    [Fact]
    public async Task An_administrator_sees_the_camera_card_empty_until_a_camera_is_saved()
    {
        var vm = Create();

        await vm.OnNavigatedToAsync();

        Assert.True(vm.IsAdministrator);
        Assert.Equal(string.Empty, vm.CameraAddress);
        Assert.Equal(string.Empty, vm.CameraUserName);
        Assert.False(vm.HasNetworkCamera);
        Assert.False(vm.CameraHasPassword);
        Assert.Equal(TextKeys.SettingsCameraPasswordNone, vm.CameraPasswordHint);
        Assert.True(vm.CanEditCamera);
        Assert.False(vm.TestCameraCommand.CanExecute(null));
        Assert.False(vm.RemoveCameraCommand.CanExecute(null));
    }

    [Fact]
    public async Task Saving_stores_the_camera_and_shows_it_without_the_password()
    {
        var vm = Create();
        await vm.OnNavigatedToAsync();
        vm.CameraAddress = " RTSP://192.168.1.50:8554/live ";
        vm.CameraUserName = "operator1";

        Assert.True(await vm.SaveCameraAsync(CameraPassword));

        Assert.Equal(TextKeys.SettingsCameraSaved, vm.CameraInfo);
        Assert.Null(vm.CameraError);
        Assert.Equal(CameraAddress, vm.CameraAddress);
        Assert.Equal("operator1", vm.CameraUserName);
        Assert.True(vm.HasNetworkCamera);
        Assert.True(vm.CameraHasPassword);
        Assert.Equal(TextKeys.SettingsCameraPasswordKept, vm.CameraPasswordHint);
        Assert.False(vm.IsCameraBusy);
        Assert.True(vm.TestCameraCommand.CanExecute(null));
        Assert.True(vm.RemoveCameraCommand.CanExecute(null));
        Assert.Equal(CameraPassword, (await _cameraStore.GetSettingsAsync())!.Password);
        Assert.DoesNotContain(CameraPassword, _logs.AllText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_empty_password_box_keeps_the_saved_password_for_the_same_camera()
    {
        var vm = await CreateWithCameraAsync();
        vm.CameraAddress = "rtsp://192.168.1.50:8554/other";

        Assert.True(await vm.SaveCameraAsync(string.Empty));

        Assert.Equal(TextKeys.SettingsCameraSaved, vm.CameraInfo);
        Assert.True(vm.CameraHasPassword);
        Assert.Equal(CameraPassword, (await _cameraStore.GetSettingsAsync())!.Password);
    }

    [Fact]
    public async Task Changing_the_host_without_typing_the_password_drops_it_and_says_so()
    {
        var vm = await CreateWithCameraAsync();
        vm.CameraAddress = "rtsp://192.168.1.99:8554/live";

        Assert.True(await vm.SaveCameraAsync(string.Empty));

        Assert.Equal(TextKeys.SettingsCameraSavedPasswordDropped, vm.CameraInfo);
        Assert.False(vm.CameraHasPassword);
        Assert.Null((await _cameraStore.GetSettingsAsync())!.Password);
    }

    [Theory]
    [InlineData("http://192.168.1.50/stream", "", "", TextKeys.SettingsCameraErrorAddress)]
    [InlineData("C:\\clip.mp4", "", "", TextKeys.SettingsCameraErrorAddress)]
    [InlineData("rtsp://u:p@192.168.1.50/stream", "", "", TextKeys.SettingsCameraErrorAddress)]
    [InlineData("rtsp://192.168.1.50/stream", "", "secret", TextKeys.SettingsCameraErrorCredentials)]
    [InlineData("rtsp://192.168.1.50/stream", "a b", "secret", TextKeys.SettingsCameraErrorCredentials)]
    public async Task Input_that_cannot_be_used_is_refused_with_its_message(string address, string userName, string password, string message)
    {
        var vm = Create();
        await vm.OnNavigatedToAsync();
        vm.CameraAddress = address;
        vm.CameraUserName = userName;

        Assert.False(await vm.SaveCameraAsync(password));

        Assert.Equal(message, vm.CameraError);
        Assert.Null(vm.CameraInfo);
        Assert.False(vm.HasNetworkCamera);
        Assert.Equal(address, vm.CameraAddress);
        Assert.Empty(_files.Files);
    }

    [Fact]
    public async Task A_disk_failure_is_reported_as_such()
    {
        var vm = Create();
        await vm.OnNavigatedToAsync();
        vm.CameraAddress = CameraAddress;
        _files.FailWritesAfter = 0;

        Assert.False(await vm.SaveCameraAsync(string.Empty));

        Assert.Equal(TextKeys.SettingsCameraErrorStorage, vm.CameraError);
        Assert.False(vm.IsCameraBusy);
    }

    [Fact]
    public async Task An_operator_has_no_camera_card_and_cannot_use_its_actions()
    {
        await _cameraStore.SaveAsync(CameraAddress, "operator1", CameraPassword);
        _session.CurrentUser = new AuthenticatedUser(2, "worker", Role.Operator);
        var vm = Create();

        await vm.OnNavigatedToAsync();
        vm.CameraAddress = "rtsp://evil.example/x";

        Assert.False(vm.IsAdministrator);
        Assert.False(vm.HasNetworkCamera);
        Assert.False(await vm.SaveCameraAsync(string.Empty));
        Assert.False(vm.TestCameraCommand.CanExecute(null));
        Assert.False(vm.RemoveCameraCommand.CanExecute(null));
        await vm.TestCameraCommand.ExecuteAsync(null);
        await vm.RemoveCameraCommand.ExecuteAsync(null);
        Assert.Empty(_camera.Sources);
        Assert.Equal(CameraAddress, (await _cameraStore.GetInfoAsync())!.Address);
    }

    [Fact]
    public async Task A_session_that_stopped_being_an_administrator_is_refused_by_the_store_and_checked()
    {
        var vm = await CreateWithCameraAsync();
        _session.CurrentUser = new AuthenticatedUser(2, "worker", Role.Operator);
        vm.CameraAddress = "rtsp://evil.example/x";

        Assert.False(await vm.SaveCameraAsync(string.Empty));
        Assert.Equal(TextKeys.ErrorNotAuthorized, vm.CameraError);
        Assert.Equal(1, _guard.Calls);

        vm.CameraAddress = CameraAddress;
        await vm.RemoveCameraCommand.ExecuteAsync(null);
        Assert.Equal(TextKeys.ErrorNotAuthorized, vm.CameraError);
        Assert.Equal(2, _guard.Calls);
        Assert.Equal(CameraAddress, (await _cameraStore.GetInfoAsync())!.Address);
    }

    [Fact]
    public async Task Removing_forgets_the_camera_and_empties_the_card()
    {
        var vm = await CreateWithCameraAsync();

        await vm.RemoveCameraCommand.ExecuteAsync(null);

        Assert.Equal(TextKeys.SettingsCameraRemoved, vm.CameraInfo);
        Assert.Equal(string.Empty, vm.CameraAddress);
        Assert.Equal(string.Empty, vm.CameraUserName);
        Assert.False(vm.HasNetworkCamera);
        Assert.False(vm.CameraHasPassword);
        Assert.Null(await _cameraStore.GetInfoAsync());
        Assert.False(vm.RemoveCameraCommand.CanExecute(null));
    }

    [Fact]
    public async Task The_test_is_offered_only_while_the_fields_show_what_is_saved()
    {
        var vm = await CreateWithCameraAsync();
        Assert.True(vm.TestCameraCommand.CanExecute(null));

        vm.CameraAddress = "rtsp://192.168.1.99/live";
        Assert.False(vm.TestCameraCommand.CanExecute(null));

        vm.CameraAddress = CameraAddress;
        vm.CameraUserName = "someone";
        Assert.False(vm.TestCameraCommand.CanExecute(null));

        vm.CameraUserName = "operator1";
        Assert.True(vm.TestCameraCommand.CanExecute(null));
    }

    [Fact]
    public async Task Testing_opens_the_saved_camera_reports_the_picture_size_and_closes_it()
    {
        var vm = await CreateWithCameraAsync();
        _camera.Session!.Frame = new Licenta.Core.Dataset.CameraFrame(1920, 1080, []);

        await vm.TestCameraCommand.ExecuteAsync(null);

        Assert.Equal([CameraSource.Network], _camera.Sources);
        Assert.Equal(TextKeys.SettingsCameraTestOk + "|1920|1080", vm.CameraInfo);
        Assert.Null(vm.CameraError);
        Assert.True(_camera.Session.IsDisposed);
        Assert.Equal(0, _camera.Session.Subscribers);
        Assert.False(vm.IsCameraBusy);
    }

    [Fact]
    public async Task Testing_waits_for_the_first_picture()
    {
        var vm = await CreateWithCameraAsync();
        var session = _camera.Session!;
        session.Frame = null;

        var testing = vm.TestCameraCommand.ExecuteAsync(null);
        await WaitUntilAsync(() => session.Subscribers == 1);
        Assert.True(vm.IsCameraBusy);
        Assert.False(vm.CanEditCamera);
        Assert.False(vm.RemoveCameraCommand.CanExecute(null));
        session.Frame = new Licenta.Core.Dataset.CameraFrame(640, 480, []);
        session.RaiseFrameAvailable();
        await testing.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(TextKeys.SettingsCameraTestOk + "|640|480", vm.CameraInfo);
        Assert.True(session.IsDisposed);
    }

    [Fact]
    public async Task A_camera_that_opens_but_sends_nothing_in_time_is_reported_and_closed()
    {
        var vm = await CreateWithCameraAsync();
        var session = _camera.Session!;
        session.Frame = null;

        var testing = vm.TestCameraCommand.ExecuteAsync(null);
        await WaitUntilAsync(() => _time.ActiveTimers >= 1 && session.Subscribers == 1);
        _time.Advance(SettingsViewModel.CameraTestTimeout);
        await testing.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(TextKeys.SettingsCameraTestNoPicture, vm.CameraError);
        Assert.Null(vm.CameraInfo);
        Assert.True(session.IsDisposed);
        Assert.Equal(0, session.Subscribers);
    }

    [Fact]
    public async Task A_camera_that_stops_during_the_test_is_reported_and_closed()
    {
        var vm = await CreateWithCameraAsync();
        var session = _camera.Session!;
        session.Frame = null;

        var testing = vm.TestCameraCommand.ExecuteAsync(null);
        await WaitUntilAsync(() => session.Subscribers == 1);
        session.Lose();
        await testing.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(TextKeys.SettingsCameraTestNoPicture, vm.CameraError);
        Assert.True(session.IsDisposed);
    }

    [Theory]
    [InlineData(CameraOpenStatus.Unreachable, TextKeys.CameraErrorUnreachable)]
    [InlineData(CameraOpenStatus.NotConfigured, TextKeys.CameraErrorNotConfigured)]
    public async Task A_camera_that_does_not_open_in_the_test_says_why(CameraOpenStatus status, string message)
    {
        var vm = await CreateWithCameraAsync();
        _camera.Session = null;
        _camera.FailureStatus = status;

        await vm.TestCameraCommand.ExecuteAsync(null);

        Assert.Equal(message, vm.CameraError);
        Assert.Null(vm.CameraInfo);
        Assert.False(vm.IsCameraBusy);
    }

    [Fact]
    public async Task Coming_back_to_the_page_shows_what_is_saved_and_clears_the_camera_messages()
    {
        var vm = await CreateWithCameraAsync();
        vm.CameraAddress = "rtsp://typed.but/not-saved";
        await vm.TestCameraCommand.ExecuteAsync(null);
        await vm.RemoveCameraCommand.ExecuteAsync(null);
        Assert.NotNull(vm.CameraInfo);
        await _cameraStore.SaveAsync(CameraAddress, null, null);

        await vm.OnNavigatedToAsync();

        Assert.Null(vm.CameraInfo);
        Assert.Null(vm.CameraError);
        Assert.Equal(CameraAddress, vm.CameraAddress);
        Assert.True(vm.HasNetworkCamera);
    }

    [Fact]
    public async Task The_camera_hint_follows_the_language_and_the_messages_are_cleared()
    {
        var vm = await CreateWithCameraAsync();
        await vm.SaveCameraAsync(string.Empty);
        _localizer.Suffix = "!";

        _localizer.RaiseLanguageChanged();

        Assert.Equal(TextKeys.SettingsCameraPasswordKept + "!", vm.CameraPasswordHint);
        Assert.Null(vm.CameraInfo);
        Assert.Null(vm.CameraError);
    }

    [Fact]
    public async Task A_closed_window_ends_the_camera_calls_quietly()
    {
        var vm = await CreateWithCameraAsync();
        _scope.Dispose();

        Assert.False(await vm.SaveCameraAsync(string.Empty));
        await vm.RemoveCameraCommand.ExecuteAsync(null);
        await vm.OnNavigatedToAsync();

        Assert.False(vm.IsCameraBusy);
        Assert.Equal(CameraAddress, (await _cameraStore.GetInfoAsync())!.Address);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var until = DateTime.UtcNow.AddSeconds(15);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < until, "The condition did not become true in time.");
            await Task.Delay(5);
        }
    }

    [Fact]
    public async Task The_saved_password_can_be_removed_without_removing_the_camera()
    {
        var vm = await CreateWithCameraAsync();
        vm.ClearCameraPassword = true;

        Assert.True(await vm.SaveCameraAsync(string.Empty));

        // Asked for, so it is a plain "saved", not the notice about a password that was dropped.
        Assert.Equal(TextKeys.SettingsCameraSaved, vm.CameraInfo);
        Assert.False(vm.CameraHasPassword);
        Assert.False(vm.ClearCameraPassword);
        Assert.Equal("operator1", vm.CameraUserName);
        var settings = await _cameraStore.GetSettingsAsync();
        Assert.Equal("operator1", settings!.UserName);
        Assert.Null(settings.Password);
    }

    [Fact]
    public async Task A_typed_password_wins_over_the_request_to_remove_the_saved_one()
    {
        var vm = await CreateWithCameraAsync();
        vm.ClearCameraPassword = true;

        Assert.True(await vm.SaveCameraAsync("a new one"));

        Assert.True(vm.CameraHasPassword);
        Assert.False(vm.ClearCameraPassword);
        Assert.Equal("a new one", (await _cameraStore.GetSettingsAsync())!.Password);
    }

    [Fact]
    public async Task The_request_to_remove_the_password_does_not_survive_a_reload_of_the_card()
    {
        var vm = await CreateWithCameraAsync();
        vm.ClearCameraPassword = true;

        await vm.OnNavigatedToAsync();

        Assert.False(vm.ClearCameraPassword);
        Assert.Equal(CameraPassword, (await _cameraStore.GetSettingsAsync())!.Password);
    }

    [Fact]
    public async Task The_session_is_checked_with_the_database_before_the_camera_is_changed()
    {
        var vm = await CreateWithCameraAsync();
        var before = _guard.Calls;

        // The account stopped being an administrator in the database: the check ends the session.
        _guard.OnVerify = () => _session.CurrentUser = null;
        vm.CameraAddress = "rtsp://evil.example/x";
        Assert.False(await vm.SaveCameraAsync(string.Empty));
        Assert.Equal(TextKeys.ErrorNotAuthorized, vm.CameraError);
        Assert.Equal(before + 1, _guard.Calls);

        _session.CurrentUser = new AuthenticatedUser(1, "admin", Role.Admin);
        vm.CameraAddress = CameraAddress;
        _guard.OnVerify = () => _session.CurrentUser = null;
        await vm.RemoveCameraCommand.ExecuteAsync(null);
        Assert.Equal(TextKeys.ErrorNotAuthorized, vm.CameraError);
        Assert.Equal(before + 2, _guard.Calls);

        _guard.OnVerify = null;
        Assert.Equal(CameraAddress, (await _cameraStore.GetInfoAsync())!.Address);
    }
}
