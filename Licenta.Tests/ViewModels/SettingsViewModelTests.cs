using Licenta.Core.Auth;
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

    public SettingsViewModelTests()
    {
        _appearance = new FakeAppearanceService(_localizer);
    }

    public void Dispose()
    {
        foreach (var vm in _created)
        {
            vm.Dispose();
        }

        _scope.Dispose();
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
            _localizer,
            _scope,
            _logs.CreateLogger<SettingsViewModel>());
        _created.Add(vm);
        return vm;
    }

    private SettingsViewModel CreateFull(Role role, FakeRememberedLoginService remembered, FakeShellCommands shell, MlEnvironmentViewModel? ml = null)
    {
        var vm = new SettingsViewModel(
            _auth,
            _preferences,
            _appearance,
            _guard,
            new InactivityMonitor(_time, TimeSpan.FromMinutes(15)),
            _localizer,
            _scope,
            _logs.CreateLogger<SettingsViewModel>(),
            new FakeSessionContext(new AuthenticatedUser(1, "someone", role)),
            ml,
            remembered,
            shell);
        _created.Add(vm);
        return vm;
    }

    // ----- Account and ML environment cards -----

    [Theory]
    [InlineData(Role.Admin, true)]
    [InlineData(Role.Operator, false)]
    public void Only_an_administrator_gets_the_ml_environment_card(Role role, bool expected)
    {
        using var ml = new MlEnvironmentViewModel(
            _localizer,
            new FakeMlServerHost(),
            new FakeMlClient(),
            Microsoft.Extensions.Options.Options.Create(new Licenta.Core.Ml.MlOptions { IdleShutdownMinutes = 10 }),
            _time,
            _scope,
            _logs.CreateLogger<MlEnvironmentViewModel>());

        var vm = CreateFull(role, new FakeRememberedLoginService(), new FakeShellCommands(), ml);

        Assert.Equal(expected, vm.HasMlEnvironment);
        Assert.Equal(expected ? ml : null, vm.MlEnvironment);
    }

    [Fact]
    public void Without_the_ml_environment_registered_there_is_no_card()
    {
        Assert.False(Create().HasMlEnvironment);
    }

    [Fact]
    public async Task Sign_out_goes_through_the_shell()
    {
        var shell = new FakeShellCommands();
        var vm = CreateFull(Role.Operator, new FakeRememberedLoginService(), shell);

        await vm.SignOutCommand.ExecuteAsync(null);

        Assert.Equal(1, shell.SignOuts);
    }

    [Fact]
    public async Task A_changed_password_keeps_the_login_on_this_computer_again()
    {
        var remembered = new FakeRememberedLoginService();
        var vm = CreateFull(Role.Operator, remembered, new FakeShellCommands());

        Assert.True(await vm.ChangePasswordAsync(Current, New, New));

        Assert.Equal(1, remembered.Remembers);
    }

    [Fact]
    public async Task A_refused_password_change_keeps_nothing()
    {
        var remembered = new FakeRememberedLoginService();
        _auth.ChangePasswordResult = ChangePasswordStatus.InvalidCurrentPassword;
        var vm = CreateFull(Role.Operator, remembered, new FakeShellCommands());

        Assert.False(await vm.ChangePasswordAsync(Current, New, New));

        Assert.Equal(0, remembered.Remembers);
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
}
