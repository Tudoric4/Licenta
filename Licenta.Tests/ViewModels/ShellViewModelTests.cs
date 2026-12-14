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

    private ShellViewModel CreateRemembering(FakeRememberedLoginService remembered, AuthenticatedUser? user = null)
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
            _logs.CreateLogger<ShellViewModel>(),
            remembered);
        _created.Add(vm);
        return vm;
    }

    // ----- The login kept on this computer -----

    [Fact]
    public async Task Sign_out_stops_keeping_the_login_before_the_session_ends()
    {
        var remembered = new FakeRememberedLoginService();
        var vm = CreateRemembering(remembered);

        await vm.SignOutAsync();

        Assert.Equal(1, remembered.Forgets);
        Assert.Equal(1, _auth.LogoutCount);
        Assert.Equal(LoginNotice.None, Assert.Single(_navigator.LoginCalls));
    }

    [Fact]
    public async Task An_ended_session_is_replaced_by_the_kept_login_of_the_same_account()
    {
        var remembered = new FakeRememberedLoginService { ResumeResult = Admin };
        var vm = CreateRemembering(remembered);
        _auth.CheckResult = SessionCheck.Ended;

        await vm.VerifySessionAsync();

        Assert.Equal(1, remembered.Resumes);
        Assert.Empty(_navigator.LoginCalls);
        Assert.Equal(0, _navigator.ShowShellCount);
        Assert.Empty(_appearance.Applied);
        Assert.True(vm.NavigateTo(AppPage.History));
    }

    [Fact]
    public async Task A_kept_login_of_other_account_data_rebuilds_the_window()
    {
        var remembered = new FakeRememberedLoginService { ResumeResult = new AuthenticatedUser(1, "Admin.User", Role.Operator) };
        var vm = CreateRemembering(remembered);
        _auth.CheckResult = SessionCheck.Ended;

        await vm.VerifySessionAsync();

        Assert.Equal(1, _navigator.ShowShellCount);
        Assert.Empty(_navigator.LoginCalls);
    }

    [Fact]
    public async Task A_kept_login_of_another_account_never_takes_over_the_window()
    {
        var remembered = new FakeRememberedLoginService { ResumeResult = new AuthenticatedUser(9, "someone.else", Role.Admin) };
        var vm = CreateRemembering(remembered, new AuthenticatedUser(5, "op", Role.Operator));
        _auth.CheckResult = SessionCheck.Ended;

        await vm.VerifySessionAsync();

        Assert.Equal(0, _navigator.ShowShellCount);
        Assert.Equal(LoginNotice.SessionEnded, Assert.Single(_navigator.LoginCalls));
        Assert.Equal(1, _auth.LogoutCount);
        Assert.Equal(_appearance.Defaults, Assert.Single(_appearance.Applied));
    }

    [Fact]
    public async Task Two_checks_that_find_the_session_ended_resume_it_once()
    {
        var remembered = new FakeRememberedLoginService
        {
            ResumeResult = Admin,
            ResumeGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
        };
        var vm = CreateRemembering(remembered);
        _auth.CheckResult = SessionCheck.Ended;

        var first = vm.VerifySessionAsync();
        var second = vm.VerifySessionAsync();
        var until = DateTime.UtcNow.AddSeconds(15);
        while (_auth.CheckSessionCount < 2)
        {
            Assert.True(DateTime.UtcNow < until);
            await Task.Delay(5);
        }

        remembered.ResumeGate.SetResult();
        await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(1, remembered.Resumes);
        Assert.Empty(_navigator.LoginCalls);
        Assert.True(vm.NavigateTo(AppPage.History));
    }

    [Fact]
    public async Task Without_a_valid_kept_login_an_ended_session_shows_the_login_screen()
    {
        var remembered = new FakeRememberedLoginService();
        var vm = CreateRemembering(remembered);
        _auth.CheckResult = SessionCheck.Ended;

        await vm.VerifySessionAsync();

        Assert.Equal(1, remembered.Resumes);
        Assert.Equal(LoginNotice.SessionEnded, Assert.Single(_navigator.LoginCalls));
    }

    [Fact]
    public async Task A_database_error_while_resuming_shows_the_login_screen()
    {
        var remembered = new FakeRememberedLoginService { ResumeException = new DataAccessException("db", new InvalidOperationException()) };
        var vm = CreateRemembering(remembered);
        _auth.CheckResult = SessionCheck.Ended;

        await vm.VerifySessionAsync();

        Assert.Equal(LoginNotice.SessionEnded, Assert.Single(_navigator.LoginCalls));
    }

    [Fact]
    public async Task A_successful_unlock_keeps_the_login_with_the_new_session()
    {
        var remembered = new FakeRememberedLoginService();
        var vm = CreateRemembering(remembered);
        vm.Lock();
        _auth.LoginResult = new LoginResult(LoginStatus.Success, Admin, null);

        Assert.True(await vm.UnlockAsync(Password));

        Assert.Equal(1, remembered.Remembers);
    }

    [Fact]
    public void OpenPage_raises_the_request_for_an_allowed_page_only()
    {
        var vm = Create(new AuthenticatedUser(5, "op", Role.Operator));
        var requested = new List<AppPage>();
        vm.PageRequested += (_, page) => requested.Add(page);

        Assert.True(vm.OpenPage(AppPage.Inspection));
        Assert.False(vm.OpenPage(AppPage.Training));

        Assert.Equal([AppPage.Inspection], requested);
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

    // ----- Work that counts as activity (an inspection) -----

    [Fact]
    public void HoldActive_keeps_the_window_from_locking_however_long_nobody_touches_it()
    {
        var vm = Create();
        using var hold = ((IUserActivity)vm).HoldActive();

        _time.Advance(Timeout * 3);

        Assert.False(vm.LockIfIdle());
        Assert.False(vm.IsLocked);
    }

    [Fact]
    public void Releasing_the_hold_starts_the_idle_time_from_that_moment()
    {
        var vm = Create();
        var hold = vm.HoldActive();
        _time.Advance(Timeout * 3);

        hold.Dispose();

        Assert.False(vm.LockIfIdle());
        _time.Advance(Timeout - TimeSpan.FromSeconds(1));
        Assert.False(vm.LockIfIdle());
        _time.Advance(TimeSpan.FromSeconds(1));
        Assert.True(vm.LockIfIdle());
    }

    [Fact]
    public void Every_hold_has_to_be_released_and_releasing_one_twice_counts_once()
    {
        var vm = Create();
        var first = vm.HoldActive();
        var second = vm.HoldActive();
        _time.Advance(Timeout * 2);

        first.Dispose();
        first.Dispose();
        Assert.False(vm.LockIfIdle());

        second.Dispose();
        _time.Advance(Timeout);
        Assert.True(vm.LockIfIdle());
    }

    [Fact]
    public void A_hold_does_not_unlock_a_window_that_was_locked_by_hand()
    {
        var vm = Create();
        using var hold = vm.HoldActive();

        vm.Lock();

        Assert.True(vm.IsLocked);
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

    // ----- A session that ends under work that must not be stopped -----

    private static async Task<T> Soon<T>(Task<T> task) => await task.WaitAsync(TimeSpan.FromSeconds(10));

    /// <summary>Lets the watch loop see <paramref name="ticks"/> ticks, one at a time.</summary>
    private async Task TickAsync(int ticks)
    {
        for (var i = 0; i < ticks; i++)
        {
            _time.Advance(ShellViewModel.WatchInterval);
            await Task.Delay(15);
        }
    }

    [Theory]
    [InlineData(SessionCheck.Ended, false)]
    [InlineData(SessionCheck.Ended, true)]
    [InlineData(SessionCheck.NotSignedIn, false)]
    public async Task A_session_that_ends_under_work_that_holds_it_locks_the_window_instead_of_leaving_it(SessionCheck check, bool alreadyLocked)
    {
        var vm = Create();
        using var handle = vm.KeepSessionAlive();
        if (alreadyLocked)
        {
            vm.Lock();
        }

        _auth.CheckResult = check;

        await vm.VerifySessionAsync();

        Assert.True(vm.IsLocked);
        Assert.Equal(TextKeys.LockSessionEnded, vm.LockMessage);
        Assert.Empty(_navigator.LoginCalls);
        Assert.Empty(_appearance.Applied);
        Assert.Equal(0, _auth.LogoutCount);
        Assert.False(vm.NavigateTo(AppPage.History));

        // Logged with the user id only.
        Assert.True(_logs.Contains(3013));
        Assert.DoesNotContain(Admin.Username, _logs.AllText, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Without_work_that_holds_the_session_an_ended_session_still_leaves_the_window()
    {
        var vm = Create();
        var handle = vm.KeepSessionAlive();
        handle.Dispose();
        _auth.CheckResult = SessionCheck.Ended;

        Assert.False(await Soon(vm.RenewSessionAsync()));

        Assert.Equal(LoginNotice.SessionEnded, Assert.Single(_navigator.LoginCalls));
        Assert.False(vm.IsLocked);
        Assert.False(_logs.Contains(3013));
    }

    [Fact]
    public async Task While_the_window_waits_for_a_fresh_login_the_server_is_not_asked_about_the_session()
    {
        var vm = Create();
        using var handle = vm.KeepSessionAlive();
        using var cts = new CancellationTokenSource();
        var run = vm.RunWatchAsync(cts.Token);
        _auth.CheckResult = SessionCheck.Ended;
        await vm.VerifySessionAsync();
        Assert.Equal(1, _auth.CheckSessionCount);

        // Neither on request nor from the watch loop: there is no session to ask about.
        await vm.VerifySessionAsync();
        await TickAsync(3 * ShellViewModel.SessionCheckEveryTicks);

        Assert.Equal(1, _auth.CheckSessionCount);
        Assert.True(vm.IsLocked);
        Assert.Empty(_navigator.LoginCalls);

        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
    }

    [Fact]
    public async Task Unlocking_ends_the_wait_with_a_new_session_and_the_periodic_checks_resume()
    {
        var vm = Create();
        using var handle = vm.KeepSessionAlive();
        using var cts = new CancellationTokenSource();
        var run = vm.RunWatchAsync(cts.Token);
        _auth.CheckResult = SessionCheck.Ended;
        await vm.VerifySessionAsync();

        // Two pieces of work may wait for the same unlock.
        var first = vm.RenewSessionAsync();
        var second = ((ISessionGuard)vm).RenewSessionAsync();
        await Task.Delay(50);
        Assert.False(first.IsCompleted);
        Assert.False(second.IsCompleted);
        Assert.Equal(1, _auth.CheckSessionCount);

        _auth.CheckResult = SessionCheck.Valid;
        Assert.True(await vm.UnlockAsync(Password));

        Assert.True(await Soon(first));
        Assert.True(await Soon(second));
        Assert.False(vm.IsLocked);
        Assert.Null(vm.LockMessage);
        Assert.Equal(("Admin.User", Password), Assert.Single(_auth.LoginCalls));
        Assert.Empty(_navigator.LoginCalls);

        // The new session is watched like any other.
        var ticks = 0;
        while (_auth.CheckSessionCount == 1 && ticks < 400)
        {
            vm.RecordActivity();
            _time.Advance(ShellViewModel.WatchInterval);
            ticks++;
            await Task.Delay(15);
        }

        Assert.Equal(2, _auth.CheckSessionCount);

        // And a later question about it is answered at once: it is valid.
        Assert.False(await Soon(vm.RenewSessionAsync()));

        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
    }

    [Fact]
    public async Task RenewSessionAsync_finds_out_itself_that_the_session_ended_and_waits_for_the_unlock()
    {
        var vm = Create();
        using var handle = vm.KeepSessionAlive();
        _auth.CheckResult = SessionCheck.Ended;

        var renewal = vm.RenewSessionAsync();
        await Task.Delay(50);

        Assert.False(renewal.IsCompleted);
        Assert.True(vm.IsLocked);
        Assert.Equal(TextKeys.LockSessionEnded, vm.LockMessage);
        Assert.Empty(_navigator.LoginCalls);

        Assert.True(await vm.UnlockAsync(Password));
        Assert.True(await Soon(renewal));
    }

    [Fact]
    public async Task RenewSessionAsync_is_false_at_once_when_the_session_is_valid()
    {
        var vm = Create();
        using var handle = vm.KeepSessionAlive();

        Assert.False(await Soon(vm.RenewSessionAsync()));

        Assert.Equal(1, _auth.CheckSessionCount);
        Assert.False(vm.IsLocked);
        Assert.Null(vm.LockMessage);
    }

    // "Unknown" is not "no": whoever asks has a result that a later login could still record.

    private static DataAccessException Unreachable() => new("db", new InvalidOperationException());

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        for (var i = 0; i < 500 && !condition(); i++)
        {
            await Task.Delay(10);
        }

        Assert.True(condition());
    }

    /// <summary>
    /// Moves the clock one watch interval at a time while the database cannot be reached, and
    /// waits each time for the one question the interval brings. Returns how often the server
    /// was asked by then.
    /// </summary>
    private async Task<int> AskedOncePerIntervalAsync(int intervals)
    {
        var asked = _auth.CheckSessionCount;
        for (var i = 0; i < intervals; i++)
        {
            var pauses = _time.TimersCreated;
            _time.Advance(ShellViewModel.WatchInterval);
            asked++;

            // Asked, and waiting on the clock again (the pause after the question has its timer):
            // only then does the next move of the clock mean anything.
            await WaitUntilAsync(() => _auth.CheckSessionCount >= asked && _time.TimersCreated > pauses);

            // Exactly one: a loop that did not wait for the clock would be far ahead by now.
            Assert.Equal(asked, _auth.CheckSessionCount);
            Assert.Equal(pauses + 1, _time.TimersCreated);
        }

        return asked;
    }

    [Fact]
    public async Task While_nothing_is_known_about_the_session_RenewSessionAsync_keeps_asking_once_per_interval()
    {
        var vm = Create();
        using var handle = vm.KeepSessionAlive();
        _auth.CheckSessionException = Unreachable();

        var renewal = vm.RenewSessionAsync();

        // Asked once at once; then only when the clock says so, however long it takes.
        Assert.Equal(1, _auth.CheckSessionCount);
        _time.Advance(ShellViewModel.WatchInterval - TimeSpan.FromMilliseconds(1));

        // The clock fires its timers inside Advance: none fired, so nothing can be on its way to ask.
        Assert.Equal(0, _time.TimersFired);
        Assert.Equal(1, _auth.CheckSessionCount);
        _time.Advance(TimeSpan.FromMilliseconds(1));
        await WaitUntilAsync(() => _auth.CheckSessionCount == 2 && _time.TimersCreated == 2);
        Assert.Equal(31, await AskedOncePerIntervalAsync(29));

        // Nothing is decided meanwhile: no answer, no lock, no login screen.
        Assert.False(renewal.IsCompleted);
        Assert.False(vm.IsLocked);
        Assert.Null(vm.LockMessage);
        Assert.Empty(_navigator.LoginCalls);
    }

    [Fact]
    public async Task A_session_found_ended_once_the_database_answers_again_is_waited_for_until_the_unlock()
    {
        var vm = Create();
        using var handle = vm.KeepSessionAlive();
        _auth.CheckSessionException = Unreachable();
        var renewal = vm.RenewSessionAsync();
        await AskedOncePerIntervalAsync(3);
        Assert.False(vm.IsLocked);

        _auth.CheckSessionException = null;
        _auth.CheckResult = SessionCheck.Ended;
        _time.Advance(ShellViewModel.WatchInterval);
        await WaitUntilAsync(() => vm.IsLocked);

        Assert.False(renewal.IsCompleted);
        Assert.Equal(TextKeys.LockSessionEnded, vm.LockMessage);
        Assert.Equal(5, _auth.CheckSessionCount);

        // Locked and waiting: the clock asks nothing more (it has no timer left to fire).
        var fired = _time.TimersFired;
        _time.Advance(ShellViewModel.WatchInterval);
        _time.Advance(ShellViewModel.WatchInterval);
        Assert.Equal(fired, _time.TimersFired);
        Assert.True(await vm.UnlockAsync(Password));
        Assert.True(await Soon(renewal));
        Assert.Equal(5, _auth.CheckSessionCount);
        Assert.Empty(_navigator.LoginCalls);
    }

    [Fact]
    public async Task A_session_found_valid_once_the_database_answers_again_is_no_new_session()
    {
        var vm = Create();
        using var handle = vm.KeepSessionAlive();
        _auth.CheckSessionException = Unreachable();
        var renewal = vm.RenewSessionAsync();
        await AskedOncePerIntervalAsync(3);

        _auth.CheckSessionException = null;
        _time.Advance(ShellViewModel.WatchInterval);

        Assert.False(await Soon(renewal));
        Assert.Equal(5, _auth.CheckSessionCount);
        Assert.False(vm.IsLocked);
        Assert.Empty(_navigator.LoginCalls);
    }

    [Fact]
    public async Task An_unlock_while_nothing_is_known_about_the_session_brings_the_new_session()
    {
        var vm = Create();
        using var handle = vm.KeepSessionAlive();
        vm.Lock();
        _auth.CheckSessionException = Unreachable();
        var renewal = vm.RenewSessionAsync();
        await AskedOncePerIntervalAsync(2);

        // The login reaches the database although the check did not: a fresh session.
        Assert.True(await vm.UnlockAsync(Password));
        _time.Advance(ShellViewModel.WatchInterval);

        Assert.True(await Soon(renewal));
        Assert.Equal(3, _auth.CheckSessionCount);
    }

    [Theory]
    [InlineData("cancelled")]
    [InlineData("sign out")]
    [InlineData("window closed")]
    [InlineData("disposed")]
    public async Task The_asking_about_an_unknown_session_ends_without_one_when_nobody_waits_any_more(string how)
    {
        var vm = Create();
        using var handle = vm.KeepSessionAlive();
        _auth.CheckSessionException = Unreachable();
        using var cts = new CancellationTokenSource();
        var renewal = vm.RenewSessionAsync(cts.Token);
        var asked = await AskedOncePerIntervalAsync(40);

        switch (how)
        {
            case "cancelled":
                await cts.CancelAsync();
                break;
            case "sign out":
                await vm.SignOutAsync();
                break;
            case "window closed":
                await vm.EndSessionAsync();
                break;
            default:
                vm.Dispose();
                break;
        }

        // At once, not at the next interval; and the server is not asked again.
        Assert.False(await Soon(renewal));
        Assert.Equal(asked, _auth.CheckSessionCount);

        // The pause that was running gave its timer back: the clock has nothing to fire, so
        // nothing can ask later either.
        var fired = _time.TimersFired;
        _time.Advance(ShellViewModel.WatchInterval);
        _time.Advance(ShellViewModel.WatchInterval);
        Assert.Equal(fired, _time.TimersFired);
        Assert.Equal(asked, _auth.CheckSessionCount);
        Assert.False(vm.IsLocked);
    }

    [Fact]
    public async Task The_periodic_check_still_changes_nothing_when_the_database_cannot_be_reached()
    {
        var vm = Create();
        using var handle = vm.KeepSessionAlive();
        _auth.CheckSessionException = Unreachable();

        // It returns at once and asks once: the watch loop asks again in its own time.
        await vm.VerifySessionAsync().WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(1, _auth.CheckSessionCount);
        _time.Advance(ShellViewModel.WatchInterval);
        Assert.Equal(1, _auth.CheckSessionCount);
        Assert.False(vm.IsLocked);
        Assert.Empty(_navigator.LoginCalls);
    }

    // The lock screen keeps saying why the window waits.

    public static TheoryData<string, string> FailedUnlocks => new()
    {
        { "wrong password", TextKeys.LockInvalidPassword },
        { "throttled", TextKeys.ThrottledGeneric },
        { "database", TextKeys.ErrorDatabase },
        { "empty", TextKeys.LockEmptyPassword },
    };

    [Theory]
    [MemberData(nameof(FailedUnlocks))]
    public async Task A_failed_unlock_of_a_window_whose_session_ended_says_why_it_failed_and_still_why_it_waits(string failure, string failureText)
    {
        var vm = Create();
        using var handle = vm.KeepSessionAlive();
        _auth.CheckResult = SessionCheck.Ended;
        await vm.VerifySessionAsync();
        Assert.Equal(TextKeys.LockSessionEnded, vm.LockMessage);

        var password = "wrong";
        switch (failure)
        {
            case "wrong password":
                _auth.LoginResult = new LoginResult(LoginStatus.InvalidCredentials, null, null);
                break;
            case "throttled":
                _auth.LoginResult = new LoginResult(LoginStatus.Throttled, null, null);
                break;
            case "database":
                _auth.LoginException = Unreachable();
                break;
            default:
                password = string.Empty;
                break;
        }

        Assert.False(await vm.UnlockAsync(password));

        Assert.Equal(failureText + " " + TextKeys.LockSessionEnded, vm.LockMessage);
        Assert.True(vm.IsLocked);

        // The next attempt starts from the explanation alone, and a success clears everything.
        _auth.LoginException = null;
        _auth.LoginResult = new LoginResult(LoginStatus.Success, Admin, null);
        var gate = new TaskCompletionSource();
        _auth.Gate = gate;
        var unlock = vm.UnlockAsync(Password);
        Assert.Equal(TextKeys.LockSessionEnded, vm.LockMessage);
        gate.SetResult();
        Assert.True(await unlock);
        Assert.Null(vm.LockMessage);
    }

    [Fact]
    public async Task A_failed_unlock_of_a_window_that_was_only_locked_says_only_why_it_failed()
    {
        var vm = Create();
        using var handle = vm.KeepSessionAlive();
        vm.Lock();
        _auth.LoginResult = new LoginResult(LoginStatus.InvalidCredentials, null, null);

        Assert.False(await vm.UnlockAsync("wrong"));

        Assert.Equal(TextKeys.LockInvalidPassword, vm.LockMessage);
    }

    [Fact]
    public async Task The_explanation_of_a_session_that_ended_follows_the_language()
    {
        var vm = Create();
        using var handle = vm.KeepSessionAlive();
        _auth.CheckResult = SessionCheck.Ended;
        await vm.VerifySessionAsync();
        var changes = new List<string?>();
        vm.PropertyChanged += (_, e) => changes.Add(e.PropertyName);

        _localizer.Suffix = " (ro)";
        _localizer.RaiseLanguageChanged();

        Assert.Equal(TextKeys.LockSessionEnded + " (ro)", vm.LockMessage);
        Assert.Contains(nameof(ShellViewModel.LockMessage), changes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_language_change_leaves_every_other_lock_message_as_it_is(bool sessionEnded)
    {
        var vm = Create();
        using var handle = vm.KeepSessionAlive();
        if (sessionEnded)
        {
            _auth.CheckResult = SessionCheck.Ended;
            await vm.VerifySessionAsync();
        }
        else
        {
            vm.Lock();
        }

        _auth.LoginResult = new LoginResult(LoginStatus.InvalidCredentials, null, null);
        Assert.False(await vm.UnlockAsync("wrong"));
        var shown = vm.LockMessage;

        _localizer.Suffix = " (ro)";
        _localizer.RaiseLanguageChanged();

        Assert.Equal(shown, vm.LockMessage);
    }

    [Fact]
    public void A_language_change_does_not_invent_a_lock_message()
    {
        var vm = Create();
        vm.Lock();

        _localizer.Suffix = " (ro)";
        _localizer.RaiseLanguageChanged();

        Assert.Null(vm.LockMessage);
    }

    [Fact]
    public async Task A_wrong_password_keeps_the_window_waiting_for_a_fresh_login()
    {
        var vm = Create();
        using var handle = vm.KeepSessionAlive();
        _auth.CheckResult = SessionCheck.Ended;
        var renewal = vm.RenewSessionAsync();
        await Task.Delay(20);

        _auth.LoginResult = new LoginResult(LoginStatus.InvalidCredentials, null, null);
        Assert.False(await vm.UnlockAsync("wrong"));
        await Task.Delay(50);

        Assert.False(renewal.IsCompleted);
        Assert.True(vm.IsLocked);
        Assert.Equal(1, _auth.CheckSessionCount);

        _auth.LoginResult = new LoginResult(LoginStatus.Success, Admin, null);
        Assert.True(await vm.UnlockAsync(Password));
        Assert.True(await Soon(renewal));
    }

    [Theory]
    [InlineData("sign out")]
    [InlineData("window closed")]
    [InlineData("account changed")]
    [InlineData("disposed")]
    public async Task Leaving_the_window_ends_the_wait_without_a_session(string how)
    {
        var vm = Create();
        using var handle = vm.KeepSessionAlive();
        _auth.CheckResult = SessionCheck.Ended;
        var renewal = vm.RenewSessionAsync();
        await Task.Delay(20);
        Assert.False(renewal.IsCompleted);

        switch (how)
        {
            case "sign out":
                await vm.SignOutAsync();
                break;
            case "window closed":
                await vm.EndSessionAsync();
                break;
            case "account changed":
                // The same name signs in, but as an operator now: the window is rebuilt.
                _auth.LoginResult = new LoginResult(LoginStatus.Success, Admin with { Role = Role.Operator }, null);
                Assert.True(await vm.UnlockAsync(Password));
                Assert.Equal(1, _navigator.ShowShellCount);
                break;
            default:
                vm.Dispose();
                break;
        }

        Assert.False(await Soon(renewal));

        // And nobody is made to wait afterwards.
        if (how != "disposed")
        {
            Assert.False(await Soon(vm.RenewSessionAsync()));
            Assert.Equal(1, _auth.CheckSessionCount);
        }
    }

    [Fact]
    public async Task RenewSessionAsync_after_sign_out_is_false_without_asking_the_server()
    {
        var vm = Create();
        using var handle = vm.KeepSessionAlive();
        await vm.SignOutAsync();

        Assert.False(await Soon(vm.RenewSessionAsync()));

        Assert.Equal(0, _auth.CheckSessionCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_cancelled_wait_for_a_new_session_is_false_and_never_throws(bool cancelledBefore)
    {
        var vm = Create();
        using var handle = vm.KeepSessionAlive();
        _auth.CheckResult = SessionCheck.Ended;
        await vm.VerifySessionAsync();
        using var cts = new CancellationTokenSource();
        if (cancelledBefore)
        {
            await cts.CancelAsync();
        }

        var renewal = vm.RenewSessionAsync(cts.Token);
        await cts.CancelAsync();

        Assert.False(await Soon(renewal));

        // The window still waits for its user: a later unlock serves whoever asks then.
        Assert.True(vm.IsLocked);
        var later = vm.RenewSessionAsync();
        Assert.True(await vm.UnlockAsync(Password));
        Assert.True(await Soon(later));
    }

    [Fact]
    public async Task When_the_work_ends_while_the_window_waits_it_stays_locked_until_the_user_decides()
    {
        var vm = Create();
        var handle = vm.KeepSessionAlive();
        using var cts = new CancellationTokenSource();
        var run = vm.RunWatchAsync(cts.Token);
        _auth.CheckResult = SessionCheck.Ended;
        await vm.VerifySessionAsync();

        // The training ended some other way: nothing holds the session any more.
        handle.Dispose();
        await TickAsync(3 * ShellViewModel.SessionCheckEveryTicks);

        // Nothing leaves the window from a background path, and nothing asks the server.
        Assert.True(vm.IsLocked);
        Assert.Empty(_navigator.LoginCalls);
        Assert.Equal(1, _auth.CheckSessionCount);

        _auth.CheckResult = SessionCheck.Valid;
        Assert.True(await vm.UnlockAsync(Password));
        Assert.False(vm.IsLocked);

        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
    }

    [Fact]
    public async Task RenewSessionAsync_waits_for_an_unlock_in_progress_and_takes_its_new_session()
    {
        var vm = Create();
        using var handle = vm.KeepSessionAlive();
        vm.Lock();
        var gate = new TaskCompletionSource();
        _auth.Gate = gate;
        var unlock = vm.UnlockAsync(Password);

        // The server would call the old session ended; asked now, the answer would be ignored
        // (it overlaps the unlock) and the work would be told there is no session.
        _auth.Gate = null;
        _auth.CheckResult = SessionCheck.Ended;
        var renewal = vm.RenewSessionAsync();
        await Task.Delay(50);
        Assert.False(renewal.IsCompleted);
        Assert.Equal(0, _auth.CheckSessionCount);

        _auth.CheckResult = SessionCheck.Valid;
        gate.SetResult();
        Assert.True(await unlock);

        Assert.True(await Soon(renewal));
        Assert.Equal(0, _auth.CheckSessionCount);
        Assert.Empty(_navigator.LoginCalls);
    }

    [Fact]
    public async Task RenewSessionAsync_asks_about_the_session_after_an_unlock_in_progress_failed()
    {
        var vm = Create();
        using var handle = vm.KeepSessionAlive();
        vm.Lock();
        var gate = new TaskCompletionSource();
        _auth.Gate = gate;
        _auth.LoginResult = new LoginResult(LoginStatus.InvalidCredentials, null, null);
        var unlock = vm.UnlockAsync("wrong");
        _auth.Gate = null;
        var renewal = vm.RenewSessionAsync();

        gate.SetResult();
        Assert.False(await unlock);

        // The old session is still the one in use, and it is valid.
        Assert.False(await Soon(renewal));
        Assert.Equal(1, _auth.CheckSessionCount);
        Assert.True(vm.IsLocked);
    }

    [Fact]
    public async Task RenewSessionAsync_overlapped_by_an_unlock_answers_with_the_session_the_unlock_brought()
    {
        var vm = Create();
        using var handle = vm.KeepSessionAlive();
        vm.Lock();

        // The question is about the old session; the unlock replaces it before the answer arrives.
        var gate = new TaskCompletionSource();
        _auth.Gate = gate;
        _auth.CheckResult = SessionCheck.Ended;
        var renewal = vm.RenewSessionAsync();
        _auth.Gate = null;
        Assert.True(await vm.UnlockAsync(Password));
        gate.SetResult();

        Assert.True(await Soon(renewal));
        Assert.False(vm.IsLocked);
        Assert.Empty(_navigator.LoginCalls);
        Assert.Equal(1, _auth.CheckSessionCount);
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

    // ----- The automatic re-training -----

    /// <summary>Lets the watch loop run for the given number of minutes of the fake clock, the user active.</summary>
    private async Task WatchMinutesAsync(ShellViewModel vm, int minutes, bool active = true)
    {
        for (var i = 0; i < minutes * ShellViewModel.SessionCheckEveryTicks; i++)
        {
            if (active)
            {
                vm.RecordActivity();
            }

            _time.Advance(ShellViewModel.WatchInterval);
            await Task.Delay(15);
        }
    }

    [Fact]
    public async Task For_an_administrator_the_watch_asks_for_a_due_re_training_once_a_minute()
    {
        var vm = Create(Admin);
        var trigger = new FakeRetrainingTrigger();
        vm.UseRetrainingTrigger(trigger);
        using var cts = new CancellationTokenSource();
        var run = vm.RunWatchAsync(cts.Token);

        await WatchMinutesAsync(vm, 2);

        Assert.InRange(trigger.Calls, 1, 2);
        Assert.Equal(_auth.CheckSessionCount, trigger.Calls);

        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
    }

    [Fact]
    public async Task For_an_operator_the_watch_never_asks_for_a_re_training()
    {
        var vm = Create(Operator);
        var trigger = new FakeRetrainingTrigger();
        vm.UseRetrainingTrigger(trigger);
        using var cts = new CancellationTokenSource();
        var run = vm.RunWatchAsync(cts.Token);

        await WatchMinutesAsync(vm, 2);

        Assert.True(_auth.CheckSessionCount >= 1);
        Assert.Equal(0, trigger.Calls);

        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
    }

    [Fact]
    public async Task A_locked_window_never_asks_for_a_re_training_even_while_work_keeps_the_session()
    {
        var vm = Create(Admin);
        var trigger = new FakeRetrainingTrigger();
        vm.UseRetrainingTrigger(trigger);
        using var cts = new CancellationTokenSource();
        var run = vm.RunWatchAsync(cts.Token);
        vm.Lock();
        using var handle = vm.KeepSessionAlive();

        await WatchMinutesAsync(vm, 2, active: false);

        Assert.True(_auth.CheckSessionCount >= 1);
        Assert.Equal(0, trigger.Calls);

        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
    }

    [Fact]
    public async Task A_cancelled_check_does_not_stop_the_watch()
    {
        var vm = Create(Admin);
        var trigger = new FakeRetrainingTrigger { Exception = new OperationCanceledException() };
        vm.UseRetrainingTrigger(trigger);
        using var cts = new CancellationTokenSource();
        var run = vm.RunWatchAsync(cts.Token);

        await WatchMinutesAsync(vm, 3);

        Assert.True(trigger.Calls >= 2, $"Asked only {trigger.Calls} times.");
        Assert.False(run.IsCompleted);

        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
    }

    [Fact]
    public void The_retraining_trigger_is_required()
    {
        var vm = Create(Admin);

        Assert.Throws<ArgumentNullException>(() => vm.UseRetrainingTrigger(null!));
    }
}
