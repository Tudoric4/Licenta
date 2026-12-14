using Licenta.Core.Auth;
using Licenta.Core.Data;
using Licenta.Core.Ui;
using Licenta.Core.ViewModels;
using Licenta.Tests.Fakes;

namespace Licenta.Tests.ViewModels;

public sealed class LoginViewModelTests : IDisposable
{
    private const string Password = "correct horse battery";

    private readonly List<string> _journal = [];
    private readonly FakeAuthService _auth = new();
    private readonly FakeUserPreferencesService _preferences = new();
    private readonly FakeAppearanceService _appearance;
    private readonly FakeNavigator _navigator;
    private readonly FakeLocalizer _localizer = new();
    private readonly ViewScope _scope = new();
    private readonly ListLoggerProvider _logs = new();
    private readonly LoginViewModel _vm;

    public LoginViewModelTests()
    {
        _appearance = new FakeAppearanceService(journal: _journal);
        _navigator = new FakeNavigator(_journal);
        _vm = new LoginViewModel(_auth, _preferences, _appearance, _navigator, _localizer, _scope, _logs.CreateLogger<LoginViewModel>());
    }

    public void Dispose()
    {
        _scope.Dispose();
        _logs.Dispose();
    }

    // ----- Validation -----

    [Fact]
    public async Task SignInAsync_with_empty_username_shows_the_empty_fields_message_and_focuses_the_username()
    {
        _vm.Username = string.Empty;

        var result = await _vm.SignInAsync(Password);

        Assert.False(result);
        Assert.Equal(TextKeys.LoginEmptyFields, _vm.ErrorMessage);
        Assert.Equal(FormField.Username, _vm.FocusField);
        Assert.Empty(_auth.LoginCalls);
    }

    [Fact]
    public async Task SignInAsync_with_blank_username_counts_as_empty()
    {
        _vm.Username = "   ";

        var result = await _vm.SignInAsync(Password);

        Assert.False(result);
        Assert.Equal(TextKeys.LoginEmptyFields, _vm.ErrorMessage);
        Assert.Equal(FormField.Username, _vm.FocusField);
        Assert.Empty(_auth.LoginCalls);
    }

    [Fact]
    public async Task SignInAsync_with_empty_password_shows_the_empty_fields_message_and_focuses_the_password()
    {
        _vm.Username = "someone";

        var result = await _vm.SignInAsync(string.Empty);

        Assert.False(result);
        Assert.Equal(TextKeys.LoginEmptyFields, _vm.ErrorMessage);
        Assert.Equal(FormField.Password, _vm.FocusField);
        Assert.Empty(_auth.LoginCalls);
    }

    [Fact]
    public async Task SignInAsync_rejects_a_null_password()
    {
        await Assert.ThrowsAsync<ArgumentNullException>(() => _vm.SignInAsync(null!));
    }

    // ----- Success -----

    [Fact]
    public async Task SignInAsync_success_applies_the_stored_preferences_then_opens_the_shell_once()
    {
        _vm.Username = "someone";
        var stored = new UserPreferences(AppLanguage.Romanian, AppTheme.Dark);
        _preferences.Stored = stored;

        var result = await _vm.SignInAsync(Password);

        Assert.True(result);
        Assert.Equal(stored, Assert.Single(_appearance.Applied));
        Assert.Equal(1, _navigator.ShowShellCount);
        Assert.Equal(["Apply", "ShowShell"], _journal);
        Assert.Null(_vm.ErrorMessage);
    }

    [Fact]
    public async Task SignInAsync_success_keeps_the_login_on_this_computer()
    {
        var remembered = new FakeRememberedLoginService();
        var vm = new LoginViewModel(_auth, _preferences, _appearance, _navigator, _localizer, _scope, _logs.CreateLogger<LoginViewModel>(), remembered);
        vm.Username = "someone";

        Assert.True(await vm.SignInAsync(Password));

        Assert.Equal(1, remembered.Remembers);
    }

    [Fact]
    public async Task SignInAsync_failure_keeps_nothing()
    {
        var remembered = new FakeRememberedLoginService();
        var vm = new LoginViewModel(_auth, _preferences, _appearance, _navigator, _localizer, _scope, _logs.CreateLogger<LoginViewModel>(), remembered);
        vm.Username = "someone";
        _auth.LoginResult = new LoginResult(LoginStatus.InvalidCredentials, null, null);

        Assert.False(await vm.SignInAsync(Password));

        Assert.Equal(0, remembered.Remembers);
    }

    [Fact]
    public async Task SignInAsync_success_without_stored_preferences_applies_the_defaults()
    {
        _vm.Username = "someone";
        _appearance.Defaults = new UserPreferences(AppLanguage.Romanian, AppTheme.Light);
        _preferences.Stored = null;

        var result = await _vm.SignInAsync(Password);

        Assert.True(result);
        Assert.Equal(_appearance.Defaults, Assert.Single(_appearance.Applied));
        Assert.Equal(1, _navigator.ShowShellCount);
    }

    [Fact]
    public async Task SignInAsync_success_applies_the_defaults_when_loading_preferences_fails()
    {
        _vm.Username = "someone";
        _appearance.Defaults = new UserPreferences(AppLanguage.Romanian, AppTheme.Dark);
        _preferences.LoadException = new DataAccessException("db", new InvalidOperationException());

        var result = await _vm.SignInAsync(Password);

        Assert.True(result);
        Assert.Equal(_appearance.Defaults, Assert.Single(_appearance.Applied));
        Assert.Equal(["Apply", "ShowShell"], _journal);
        Assert.Null(_vm.ErrorMessage);
    }

    [Fact]
    public async Task SignInAsync_trims_the_username_before_sending_it()
    {
        _vm.Username = "  someone  ";

        await _vm.SignInAsync(Password);

        Assert.Equal(("someone", Password), Assert.Single(_auth.LoginCalls));
    }

    // ----- Failures -----

    [Fact]
    public async Task SignInAsync_invalid_credentials_shows_the_generic_message_and_does_not_navigate()
    {
        _vm.Username = "someone";
        _auth.LoginResult = new LoginResult(LoginStatus.InvalidCredentials, null, null);

        var result = await _vm.SignInAsync(Password);

        Assert.False(result);
        Assert.Equal(TextKeys.LoginInvalidCredentials, _vm.ErrorMessage);
        Assert.Equal(FormField.Password, _vm.FocusField);
        Assert.Equal(0, _navigator.ShowShellCount);
        Assert.Empty(_appearance.Applied);
        Assert.Equal(0, _preferences.LoadCount);
    }

    [Theory]
    [InlineData(1, "Throttled_Seconds|1")]
    [InlineData(59, "Throttled_Seconds|59")]
    [InlineData(60, "Throttled_Minutes|1")]
    [InlineData(61, "Throttled_Minutes|2")]
    [InlineData(900, "Throttled_Minutes|15")]
    public async Task SignInAsync_throttled_shows_the_waiting_time(int seconds, string expected)
    {
        _vm.Username = "someone";
        _auth.LoginResult = new LoginResult(LoginStatus.Throttled, null, TimeSpan.FromSeconds(seconds));

        var result = await _vm.SignInAsync(Password);

        Assert.False(result);
        Assert.Equal(expected, _vm.ErrorMessage);
        Assert.Equal(0, _navigator.ShowShellCount);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(0)]
    [InlineData(-3)]
    public async Task SignInAsync_throttled_without_a_usable_time_shows_the_generic_throttle_message(int? seconds)
    {
        _vm.Username = "someone";
        TimeSpan? retry = seconds is { } s ? TimeSpan.FromSeconds(s) : null;
        _auth.LoginResult = new LoginResult(LoginStatus.Throttled, null, retry);

        await _vm.SignInAsync(Password);

        Assert.Equal(TextKeys.ThrottledGeneric, _vm.ErrorMessage);
    }

    [Fact]
    public async Task SignInAsync_database_error_shows_the_generic_database_message()
    {
        _vm.Username = "someone";
        _auth.LoginException = new DataAccessException("secret detail", new InvalidOperationException());

        var result = await _vm.SignInAsync(Password);

        Assert.False(result);
        Assert.Equal(TextKeys.ErrorDatabase, _vm.ErrorMessage);
        Assert.False(_vm.IsBusy);
        Assert.Equal(0, _navigator.ShowShellCount);
    }

    [Fact]
    public async Task SignInAsync_does_not_log_the_password_or_the_typed_username()
    {
        _vm.Username = "Typed.Name.Xyz";
        _auth.LoginException = new DataAccessException("db", new InvalidOperationException());
        await _vm.SignInAsync(Password);

        _auth.LoginException = null;
        _auth.LoginResult = new LoginResult(LoginStatus.InvalidCredentials, null, null);
        await _vm.SignInAsync(Password);

        Assert.DoesNotContain(Password, _logs.AllText, StringComparison.Ordinal);
        Assert.DoesNotContain("Typed.Name.Xyz", _logs.AllText, StringComparison.OrdinalIgnoreCase);
    }

    // ----- Busy state -----

    [Fact]
    public async Task SignInAsync_is_busy_only_while_the_call_is_in_flight()
    {
        _vm.Username = "someone";
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _auth.Gate = gate;
        Assert.False(_vm.IsBusy);

        var pending = _vm.SignInAsync(Password);

        Assert.True(_vm.IsBusy);
        gate.SetResult();
        Assert.True(await pending);
        Assert.False(_vm.IsBusy);
    }

    [Fact]
    public async Task SignInAsync_clears_the_busy_flag_after_an_exception()
    {
        _vm.Username = "someone";
        _auth.LoginException = new DataAccessException("db", new InvalidOperationException());

        await _vm.SignInAsync(Password);

        Assert.False(_vm.IsBusy);
    }

    [Fact]
    public async Task SignInAsync_second_call_while_busy_does_nothing()
    {
        _vm.Username = "someone";
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _auth.Gate = gate;
        var first = _vm.SignInAsync(Password);

        var second = await _vm.SignInAsync(Password);

        Assert.False(second);
        gate.SetResult();
        await first;
        Assert.Single(_auth.LoginCalls);
        Assert.Equal(1, _navigator.ShowShellCount);
    }

    // ----- Notices -----

    [Theory]
    [InlineData(LoginNotice.SessionEnded, TextKeys.LoginNoticeSessionEnded)]
    [InlineData(LoginNotice.AdministratorCreated, TextKeys.LoginNoticeAdministratorCreated)]
    [InlineData(LoginNotice.AlreadyInitialized, TextKeys.LoginNoticeAlreadyInitialized)]
    public void ShowNotice_maps_each_notice_to_its_text(LoginNotice notice, string expectedKey)
    {
        _vm.ShowNotice(notice);

        Assert.Equal(expectedKey, _vm.NoticeMessage);
    }

    [Fact]
    public void ShowNotice_none_leaves_no_message()
    {
        _vm.ShowNotice(LoginNotice.SessionEnded);

        _vm.ShowNotice(LoginNotice.None);

        Assert.Null(_vm.NoticeMessage);
    }

    [Fact]
    public async Task A_sign_in_attempt_clears_the_notice()
    {
        _vm.Username = "someone";
        _vm.ShowNotice(LoginNotice.SessionEnded);
        _auth.LoginResult = new LoginResult(LoginStatus.InvalidCredentials, null, null);

        await _vm.SignInAsync(Password);

        Assert.Null(_vm.NoticeMessage);
    }

    // ----- Screen closed during the call -----

    [Fact]
    public async Task SignInAsync_closed_while_the_preferences_load_logs_out_and_does_not_open_the_shell()
    {
        _vm.Username = "someone";
        _preferences.OnLoad = _scope.Dispose;

        var signedIn = await _vm.SignInAsync(Password);

        Assert.False(signedIn);
        Assert.Equal(1, _auth.LogoutCount);
        Assert.Equal(0, _navigator.ShowShellCount);
        Assert.Empty(_appearance.Applied);
    }

    [Fact]
    public async Task SignInAsync_success_after_the_scope_was_disposed_logs_out_and_does_not_open_the_shell()
    {
        _vm.Username = "someone";
        _auth.OnLogin = _scope.Dispose;

        var result = await _vm.SignInAsync(Password);

        Assert.False(result);
        Assert.Equal(1, _auth.LogoutCount);
        Assert.Equal(0, _navigator.ShowShellCount);
        Assert.Empty(_appearance.Applied);
        Assert.Equal(0, _preferences.LoadCount);
        Assert.False(_vm.IsBusy);
    }

    [Fact]
    public async Task SignInAsync_orphan_logout_failure_is_swallowed()
    {
        _vm.Username = "someone";
        _auth.OnLogin = _scope.Dispose;
        _auth.LogoutException = new DataAccessException("db", new InvalidOperationException());

        var result = await _vm.SignInAsync(Password);

        Assert.False(result);
        Assert.Equal(1, _auth.LogoutCount);
        Assert.Equal(0, _navigator.ShowShellCount);
    }

    [Fact]
    public async Task SignInAsync_cancelled_call_returns_false_without_an_error_message()
    {
        _vm.Username = "someone";
        _auth.LoginException = new OperationCanceledException();

        var result = await _vm.SignInAsync(Password);

        Assert.False(result);
        Assert.Null(_vm.ErrorMessage);
        Assert.False(_vm.IsBusy);
    }
}
