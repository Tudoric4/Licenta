using System.ComponentModel;
using Licenta.Core.Auth;
using Licenta.Core.Data;
using Licenta.Core.Ui;
using Licenta.Core.ViewModels;
using Licenta.Tests.Fakes;

namespace Licenta.Tests.ViewModels;

public sealed class ShellViewModelTests : IDisposable
{
    private const string Password = "correct horse battery";
    private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(5);
    private static readonly AuthenticatedUser Admin = new(1, "Admin.User", Role.Admin);
    private static readonly AuthenticatedUser Operator = new(2, "Op.User", Role.Operator);

    private readonly List<string> _journal = [];
    private readonly FakeAuthService _auth = new();
    private readonly FakeNavigator _navigator;
    private readonly FakeLocalizer _localizer = new();
    private readonly FakeAppearanceService _appearance;
    private readonly ManualTimeProvider _time = new();
    private readonly InactivityMonitor _monitor;
    private readonly ViewScope _scope = new();
    private readonly ListLoggerProvider _logs = new();
    private readonly List<ShellViewModel> _created = [];

    public ShellViewModelTests()
    {
        _navigator = new FakeNavigator(_journal);
        _appearance = new FakeAppearanceService(journal: _journal);
        _monitor = new InactivityMonitor(_time, Timeout);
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

    private ShellViewModel Create(AuthenticatedUser? user = null)
    {
        var vm = new ShellViewModel(
            _auth,
            new FakeSessionContext(user ?? Admin),
            _navigator,
            _appearance,
            _localizer,
            _monitor,
            _time,
            _scope,
            _logs.CreateLogger<ShellViewModel>());
        _created.Add(vm);
        return vm;
    }

    // ----- Construction and pages -----

    [Fact]
    public void Constructor_without_a_signed_in_user_throws()
    {
        Assert.Throws<InvalidOperationException>(() => new ShellViewModel(
            _auth,
            new FakeSessionContext(),
            _navigator,
            _appearance,
            _localizer,
            _monitor,
            _time,
            _scope,
            _logs.CreateLogger<ShellViewModel>()));
    }

    [Theory]
    [InlineData(Role.Admin)]
    [InlineData(Role.Operator)]
    public void Pages_equal_the_navigation_policy_for_the_role(Role role)
    {
        var vm = Create(new AuthenticatedUser(5, "someone", role));

        Assert.Equal(NavigationPolicy.PagesFor(role), vm.Pages);
    }

    [Fact]
    public void A_new_shell_starts_on_the_dashboard_unlocked_and_not_busy()
    {
        var vm = Create();

        Assert.Equal(AppPage.Dashboard, vm.CurrentPage);
        Assert.False(vm.IsLocked);
        Assert.False(vm.IsBusy);
        Assert.Equal("Admin.User", vm.Username);
        Assert.Equal(TextKeys.RoleAdmin, vm.RoleName);
        Assert.Equal("Lock_Explanation|Admin.User", vm.LockExplanation);
    }

    // ----- Navigation -----

    [Fact]
    public void NavigateTo_an_allowed_page_changes_the_current_page()
    {
        var vm = Create(Operator);

        Assert.True(vm.CanNavigateTo(AppPage.History));
        Assert.True(vm.NavigateTo(AppPage.History));

        Assert.Equal(AppPage.History, vm.CurrentPage);
    }

    [Theory]
    [InlineData(AppPage.Users)]
    [InlineData(AppPage.Projects)]
    [InlineData(AppPage.Dataset)]
    [InlineData(AppPage.Training)]
    public void NavigateTo_a_page_the_operator_may_not_open_is_refused(AppPage page)
    {
        var vm = Create(Operator);
        vm.NavigateTo(AppPage.Inspection);

        Assert.False(vm.CanNavigateTo(page));
        Assert.False(vm.NavigateTo(page));

        Assert.Equal(AppPage.Inspection, vm.CurrentPage);
    }

    [Fact]
    public void NavigateTo_every_page_works_for_an_admin()
    {
        var vm = Create(Admin);

        foreach (var page in Enum.GetValues<AppPage>())
        {
            Assert.True(vm.NavigateTo(page));
            Assert.Equal(page, vm.CurrentPage);
        }
    }

    [Fact]
    public void NavigateTo_an_undefined_page_is_refused()
    {
        var vm = Create(Admin);

        Assert.False(vm.NavigateTo((AppPage)99));
        Assert.Equal(AppPage.Dashboard, vm.CurrentPage);
    }

    [Fact]
    public void NavigateTo_is_refused_while_locked()
    {
        var vm = Create(Admin);
        vm.Lock();

        Assert.False(vm.CanNavigateTo(AppPage.History));
        Assert.False(vm.NavigateTo(AppPage.History));

        Assert.Equal(AppPage.Dashboard, vm.CurrentPage);
    }

    // ----- Locking -----

    [Fact]
    public void Lock_sets_the_locked_flag_and_disables_the_lock_command()
    {
        var vm = Create();
        Assert.True(vm.LockCommand.CanExecute(null));

        vm.Lock();

        Assert.True(vm.IsLocked);
        Assert.False(vm.LockCommand.CanExecute(null));
        Assert.Null(vm.LockMessage);
    }

    [Fact]
    public void LockIfIdle_does_not_lock_before_the_timeout()
    {
        var vm = Create();
        _time.Advance(Timeout - TimeSpan.FromSeconds(1));

        Assert.False(vm.LockIfIdle());
        Assert.False(vm.IsLocked);
    }

    [Fact]
    public void LockIfIdle_locks_after_the_timeout()
    {
        var vm = Create();
        _time.Advance(Timeout);

        Assert.True(vm.LockIfIdle());
        Assert.True(vm.IsLocked);
    }

    [Fact]
    public void RecordActivity_postpones_the_lock()
    {
        var vm = Create();
        _time.Advance(Timeout - TimeSpan.FromSeconds(1));

        vm.RecordActivity();
        _time.Advance(Timeout - TimeSpan.FromSeconds(1));

        Assert.False(vm.LockIfIdle());
        _time.Advance(TimeSpan.FromSeconds(1));
        Assert.True(vm.LockIfIdle());
    }

    [Fact]
    public void RecordActivity_while_locked_is_ignored()
    {
        var vm = Create();
        _time.Advance(Timeout);
        vm.LockIfIdle();
        Assert.True(_monitor.IsIdle);

        vm.RecordActivity();

        Assert.True(_monitor.IsIdle);
        Assert.True(vm.IsLocked);
    }

    [Fact]
    public void LockIfIdle_when_already_locked_returns_false()
    {
        var vm = Create();
        vm.Lock();
        _time.Advance(Timeout);

        Assert.False(vm.LockIfIdle());
    }

    // ----- Unlock -----

    [Fact]
    public async Task UnlockAsync_when_not_locked_returns_false_without_calling_auth()
    {
        var vm = Create();

        Assert.False(await vm.UnlockAsync(Password));
        Assert.Empty(_auth.LoginCalls);
    }

    [Fact]
    public async Task UnlockAsync_with_an_empty_password_shows_the_message_and_does_not_call_auth()
    {
        var vm = Create();
        vm.Lock();

        var result = await vm.UnlockAsync(string.Empty);

        Assert.False(result);
        Assert.True(vm.IsLocked);
        Assert.Equal(TextKeys.LockEmptyPassword, vm.LockMessage);
        Assert.Empty(_auth.LoginCalls);
    }

    [Fact]
    public async Task UnlockAsync_with_the_right_password_unlocks_and_logs_in_as_the_current_user()
    {
        var vm = Create(Admin);
        vm.Lock();
        _auth.LoginResult = new LoginResult(LoginStatus.Success, Admin, null);
        _time.Advance(Timeout * 2);

        var result = await vm.UnlockAsync(Password);

        Assert.True(result);
        Assert.False(vm.IsLocked);
        Assert.Null(vm.LockMessage);
        Assert.Equal((Admin.Username, Password), Assert.Single(_auth.LoginCalls));
        Assert.False(_monitor.IsIdle);
        Assert.Equal(0, _navigator.ShowShellCount);
        Assert.False(vm.IsBusy);
    }

    [Fact]
    public async Task UnlockAsync_with_a_wrong_password_stays_locked_with_the_invalid_password_message()
    {
        var vm = Create();
        vm.Lock();
        _auth.LoginResult = new LoginResult(LoginStatus.InvalidCredentials, null, null);

        var result = await vm.UnlockAsync(Password);

        Assert.False(result);
        Assert.True(vm.IsLocked);
        Assert.Equal(TextKeys.LockInvalidPassword, vm.LockMessage);
        Assert.False(vm.IsBusy);
    }

    [Theory]
    [InlineData(30, "Throttled_Seconds|30")]
    [InlineData(120, "Throttled_Minutes|2")]
    public async Task UnlockAsync_when_throttled_stays_locked_with_a_throttle_message(int seconds, string expected)
    {
        var vm = Create();
        vm.Lock();
        _auth.LoginResult = new LoginResult(LoginStatus.Throttled, null, TimeSpan.FromSeconds(seconds));

        var result = await vm.UnlockAsync(Password);

        Assert.False(result);
        Assert.True(vm.IsLocked);
        Assert.Equal(expected, vm.LockMessage);
    }

    [Fact]
    public async Task UnlockAsync_with_changed_account_data_rebuilds_the_window()
    {
        var vm = Create(Admin);
        vm.Lock();
        _auth.LoginResult = new LoginResult(LoginStatus.Success, Admin with { Role = Role.Operator }, null);

        var result = await vm.UnlockAsync(Password);

        Assert.True(result);
        Assert.Equal(1, _navigator.ShowShellCount);
        Assert.False(vm.NavigateTo(AppPage.Users));
    }

    [Fact]
    public async Task UnlockAsync_database_error_stays_locked_with_the_database_message()
    {
        var vm = Create();
        vm.Lock();
        _auth.LoginException = new DataAccessException("db", new InvalidOperationException());

        var result = await vm.UnlockAsync(Password);

        Assert.False(result);
        Assert.True(vm.IsLocked);
        Assert.Equal(TextKeys.ErrorDatabase, vm.LockMessage);
        Assert.False(vm.IsBusy);
    }

    [Fact]
    public async Task UnlockAsync_is_busy_during_the_call_and_ignores_a_second_attempt()
    {
        var vm = Create();
        vm.Lock();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _auth.Gate = gate;

        var first = vm.UnlockAsync(Password);
        Assert.True(vm.IsBusy);
        var second = await vm.UnlockAsync(Password);
        gate.SetResult();
        var firstResult = await first;

        Assert.False(second);
        Assert.True(firstResult);
        Assert.Single(_auth.LoginCalls);
        Assert.False(vm.IsBusy);
    }

    [Fact]
    public async Task UnlockAsync_does_not_log_the_password()
    {
        var vm = Create();
        vm.Lock();
        _auth.LoginResult = new LoginResult(LoginStatus.InvalidCredentials, null, null);

        await vm.UnlockAsync(Password);

        Assert.DoesNotContain(Password, _logs.AllText, StringComparison.Ordinal);
    }

    // ----- Sign-out -----

    [Fact]
    public async Task SignOutAsync_logs_out_applies_the_defaults_and_shows_the_login_screen()
    {
        var vm = Create();
        _appearance.Defaults = new UserPreferences(AppLanguage.Romanian, AppTheme.Dark);

        await vm.SignOutAsync();

        Assert.Equal(1, _auth.LogoutCount);
        Assert.Equal(_appearance.Defaults, Assert.Single(_appearance.Applied));
        Assert.Equal(LoginNotice.None, Assert.Single(_navigator.LoginCalls));
        Assert.Equal(["Apply", "ShowLogin"], _journal);
        Assert.False(vm.IsBusy);
    }

    [Fact]
    public async Task SignOutAsync_gives_the_logout_call_a_cancellable_timeout_token()
    {
        var vm = Create();

        await vm.SignOutAsync();

        Assert.True(Assert.Single(_auth.LogoutTokens).CanBeCanceled);
    }

    [Fact]
    public async Task SignOutAsync_works_while_locked()
    {
        var vm = Create();
        vm.Lock();

        await vm.SignOutAsync();

        Assert.Equal(1, _auth.LogoutCount);
        Assert.Single(_navigator.LoginCalls);
    }

    [Fact]
    public async Task SignOutAsync_still_shows_the_login_screen_when_the_logout_fails()
    {
        var vm = Create();
        _auth.LogoutException = new DataAccessException("db", new InvalidOperationException());

        await vm.SignOutAsync();

        Assert.Equal(LoginNotice.None, Assert.Single(_navigator.LoginCalls));
        Assert.False(vm.IsBusy);
    }

    [Fact]
    public async Task SignOutAsync_still_shows_the_login_screen_when_the_logout_times_out()
    {
        var vm = Create();
        _auth.LogoutException = new OperationCanceledException();

        await vm.SignOutAsync();

        Assert.Equal(LoginNotice.None, Assert.Single(_navigator.LoginCalls));
    }

    [Fact]
    public async Task SignOutAsync_is_busy_during_the_call_and_runs_only_once()
    {
        var vm = Create();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _auth.Gate = gate;

        var first = vm.SignOutAsync();
        Assert.True(vm.IsBusy);
        Assert.False(vm.SignOutCommand.CanExecute(null));
        await vm.SignOutAsync();
        gate.SetResult();
        await first;

        Assert.Equal(1, _auth.LogoutCount);
        Assert.Single(_navigator.LoginCalls);
    }

    [Fact]
    public async Task After_sign_out_the_shell_is_inert()
    {
        var vm = Create();
        await vm.SignOutAsync();

        await vm.VerifySessionAsync();
        var navigated = vm.NavigateTo(AppPage.History);
        _time.Advance(Timeout);
        var locked = vm.LockIfIdle();

        Assert.Equal(0, _auth.CheckSessionCount);
        Assert.False(navigated);
        Assert.False(locked);
        Assert.Single(_navigator.LoginCalls);
    }

    [Fact]
    public async Task EndSessionAsync_logs_out_without_opening_another_screen()
    {
        var vm = Create();

        await vm.EndSessionAsync();
        await vm.VerifySessionAsync();

        Assert.Equal(1, _auth.LogoutCount);
        Assert.Empty(_navigator.LoginCalls);
        Assert.Equal(0, _navigator.ShowShellCount);
        Assert.Equal(0, _auth.CheckSessionCount);
    }

    // ----- Session verification -----

    [Fact]
    public async Task VerifySessionAsync_valid_session_changes_nothing()
    {
        var vm = Create();
        _auth.CheckResult = SessionCheck.Valid;

        await vm.VerifySessionAsync();

        Assert.Equal(1, _auth.CheckSessionCount);
        Assert.Empty(_navigator.LoginCalls);
        Assert.Empty(_appearance.Applied);
        Assert.True(vm.NavigateTo(AppPage.History));
    }

    [Theory]
    [InlineData(SessionCheck.Ended)]
    [InlineData(SessionCheck.NotSignedIn)]
    public async Task VerifySessionAsync_ended_session_applies_the_defaults_and_shows_the_login_screen(SessionCheck check)
    {
        var vm = Create();
        _auth.CheckResult = check;
        _appearance.Defaults = new UserPreferences(AppLanguage.Romanian, AppTheme.Light);

        await vm.VerifySessionAsync();

        Assert.Equal(_appearance.Defaults, Assert.Single(_appearance.Applied));
        Assert.Equal(LoginNotice.SessionEnded, Assert.Single(_navigator.LoginCalls));
    }

    [Fact]
    public async Task VerifySessionAsync_called_twice_shows_the_login_screen_only_once()
    {
        var vm = Create();
        _auth.CheckResult = SessionCheck.Ended;

        await vm.VerifySessionAsync();
        await vm.VerifySessionAsync();

        Assert.Single(_navigator.LoginCalls);
        Assert.Single(_appearance.Applied);
        Assert.Equal(1, _auth.CheckSessionCount);
    }

    [Fact]
    public async Task VerifySessionAsync_database_error_changes_nothing_and_a_later_check_still_works()
    {
        var vm = Create();
        _auth.CheckSessionException = new DataAccessException("db", new InvalidOperationException());

        await vm.VerifySessionAsync();

        Assert.Empty(_navigator.LoginCalls);
        Assert.Empty(_appearance.Applied);
        Assert.True(vm.NavigateTo(AppPage.History));

        _auth.CheckSessionException = null;
        _auth.CheckResult = SessionCheck.Ended;
        await vm.VerifySessionAsync();

        Assert.Equal(LoginNotice.SessionEnded, Assert.Single(_navigator.LoginCalls));
    }

    [Fact]
    public async Task VerifySessionAsync_works_as_the_session_guard_while_locked()
    {
        var vm = Create();
        vm.Lock();
        _auth.CheckResult = SessionCheck.Ended;

        await ((ISessionGuard)vm).VerifySessionAsync();

        Assert.Equal(LoginNotice.SessionEnded, Assert.Single(_navigator.LoginCalls));
    }

    // ----- Watch loop -----

    [Fact]
    public async Task RunWatchAsync_locks_the_window_once_the_user_has_been_idle_for_the_timeout()
    {
        var vm = Create();
        var locked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ShellViewModel.IsLocked) && vm.IsLocked)
            {
                locked.TrySetResult();
            }
        };
        using var cts = new CancellationTokenSource();

        var run = vm.RunWatchAsync(cts.Token);
        _time.Advance(Timeout + ShellViewModel.WatchInterval);
        await locked.Task.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.True(vm.IsLocked);
        Assert.Equal(0, _auth.CheckSessionCount);

        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
    }

    [Fact]
    public async Task RunWatchAsync_checks_the_session_once_a_minute_and_not_at_all_while_locked()
    {
        var vm = Create();
        using var cts = new CancellationTokenSource();
        var run = vm.RunWatchAsync(cts.Token);

        // One tick per advance; the short real delay lets the loop consume it.
        var ticks = 0;
        while (_auth.CheckSessionCount == 0 && ticks < 400)
        {
            vm.RecordActivity();
            _time.Advance(ShellViewModel.WatchInterval);
            ticks++;
            await Task.Delay(15);
        }

        Assert.Equal(1, _auth.CheckSessionCount);
        Assert.True(ticks >= ShellViewModel.SessionCheckEveryTicks, $"The session was checked after only {ticks} ticks.");

        vm.Lock();
        for (var i = 0; i < 3 * ShellViewModel.SessionCheckEveryTicks; i++)
        {
            _time.Advance(ShellViewModel.WatchInterval);
            await Task.Delay(15);
        }

        // While locked the server is not contacted, so an abandoned session can expire.
        Assert.Equal(1, _auth.CheckSessionCount);

        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
    }

    [Fact]
    public async Task RunWatchAsync_keeps_checking_the_session_while_locked_for_work_that_asked_for_it()
    {
        var vm = Create();
        using var cts = new CancellationTokenSource();
        var run = vm.RunWatchAsync(cts.Token);
        vm.Lock();
        var handle = ((ISessionGuard)vm).KeepSessionAlive();

        var ticks = 0;
        while (_auth.CheckSessionCount == 0 && ticks < 400)
        {
            _time.Advance(ShellViewModel.WatchInterval);
            ticks++;
            await Task.Delay(15);
        }

        // The session is asked about (and so kept from expiring as idle), and the window stays locked.
        Assert.Equal(1, _auth.CheckSessionCount);
        Assert.True(ticks >= ShellViewModel.SessionCheckEveryTicks, $"The session was checked after only {ticks} ticks.");
        Assert.True(vm.IsLocked);

        // Once the work is over (a second Dispose changes nothing) a locked window is silent again.
        handle.Dispose();
        handle.Dispose();
        for (var i = 0; i < 3 * ShellViewModel.SessionCheckEveryTicks; i++)
        {
            _time.Advance(ShellViewModel.WatchInterval);
            await Task.Delay(15);
        }

        Assert.Equal(1, _auth.CheckSessionCount);

        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
    }

    [Fact]
    public async Task Two_requests_to_keep_the_session_alive_end_only_when_both_are_disposed()
    {
        var vm = Create();
        using var cts = new CancellationTokenSource();
        var run = vm.RunWatchAsync(cts.Token);
        vm.Lock();
        var first = vm.KeepSessionAlive();
        var second = vm.KeepSessionAlive();
        first.Dispose();
        first.Dispose();

        var ticks = 0;
        while (_auth.CheckSessionCount == 0 && ticks < 400)
        {
            _time.Advance(ShellViewModel.WatchInterval);
            ticks++;
            await Task.Delay(15);
        }

        Assert.Equal(1, _auth.CheckSessionCount);
        second.Dispose();

        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
    }

    [Fact]
    public async Task A_session_check_that_overlapped_an_unlock_does_not_end_the_new_session()
    {
        var vm = Create();
        vm.Lock();

        // The check is asked about the old session; the unlock replaces it before the answer
        // arrives, and the server already calls the old one ended.
        var gate = new TaskCompletionSource();
        _auth.Gate = gate;
        _auth.CheckResult = SessionCheck.Ended;
        var check = vm.VerifySessionAsync();
        _auth.Gate = null;
        Assert.True(await vm.UnlockAsync(Password));
        gate.SetResult();
        await check;

        Assert.False(vm.IsLocked);
        Assert.Empty(_navigator.LoginCalls);

        // The next check is about the session in use, and is believed.
        await vm.VerifySessionAsync();
        Assert.Equal(LoginNotice.SessionEnded, Assert.Single(_navigator.LoginCalls));
    }

    [Fact]
    public async Task A_session_check_answered_while_an_unlock_is_in_progress_is_ignored()
    {
        var vm = Create();
        vm.Lock();
        var gate = new TaskCompletionSource();
        _auth.Gate = gate;
        var unlock = vm.UnlockAsync(Password);

        _auth.Gate = null;
        _auth.CheckResult = SessionCheck.Ended;
        await vm.VerifySessionAsync();
        Assert.Empty(_navigator.LoginCalls);

        _auth.CheckResult = SessionCheck.Valid;
        gate.SetResult();
        Assert.True(await unlock);
        Assert.False(vm.IsLocked);
    }

    [Fact]
    public async Task UnlockAsync_that_succeeds_after_the_window_closed_ends_the_new_session()
    {
        var vm = Create();
        vm.Lock();
        _auth.OnLogin = _scope.Dispose;

        var unlocked = await vm.UnlockAsync(Password);

        Assert.False(unlocked);
        Assert.Equal(1, _auth.LogoutCount);
        Assert.DoesNotContain(_journal, entry => entry.Contains("ShowShell", StringComparison.Ordinal));
    }

    // ----- Language -----

    [Fact]
    public void Language_change_raises_property_changed_for_role_name_and_lock_explanation()
    {
        var vm = Create();
        var changed = new List<string?>();
        ((INotifyPropertyChanged)vm).PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        _localizer.RaiseLanguageChanged();

        Assert.Contains(nameof(ShellViewModel.RoleName), changed);
        Assert.Contains(nameof(ShellViewModel.LockExplanation), changed);
    }

    [Fact]
    public void Dispose_unsubscribes_from_language_changes()
    {
        var vm = Create();
        var changed = new List<string?>();
        ((INotifyPropertyChanged)vm).PropertyChanged += (_, e) => changed.Add(e.PropertyName);
        var subscribers = _localizer.Subscribers;

        vm.Dispose();
        _localizer.RaiseLanguageChanged();

        Assert.Empty(changed);
        Assert.Equal(subscribers - 1, _localizer.Subscribers);
    }
}
