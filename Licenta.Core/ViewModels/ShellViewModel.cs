using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Licenta.Core.Auth;
using Licenta.Core.Data;
using Licenta.Core.Logging;
using Licenta.Core.Retraining;
using Licenta.Core.Ui;
using Microsoft.Extensions.Logging;

namespace Licenta.Core.ViewModels;

/// <summary>
/// The main window: which pages the signed-in user may open, the lock after inactivity, the
/// periodic check that the session is still valid on the server, and sign-out.
/// </summary>
/// <remarks>
/// Locking is an interface feature: it hides the content and asks for the password again, but
/// the session stays open on the server (docs/auth.md). Unlocking is a fresh login with the same
/// username, subject to the same attempt limits, and it replaces the old session.
/// <para>
/// A session that ends (its absolute lifetime, or it was revoked) takes the user back to the
/// login screen, which cancels everything the window was doing. The exception is work that holds
/// <see cref="KeepSessionAlive"/> (a training): the window is then locked instead, the work goes
/// on, and the next unlock, being a fresh login, gives it the session it needs to record its
/// result (<see cref="RenewSessionAsync"/>).
/// </para>
/// <para>
/// Everything here runs on the UI thread, except the count of keep-alive handles, which may be
/// disposed from anywhere.
/// </para>
/// </remarks>
public sealed partial class ShellViewModel : ObservableObject, ISessionGuard, IUserActivity, IShellCommands, IDisposable
{
    /// <summary>How often the inactivity is evaluated.</summary>
    internal static readonly TimeSpan WatchInterval = TimeSpan.FromSeconds(5);

    /// <summary>The server is asked about the session every this many watch ticks (once a minute).</summary>
    internal const int SessionCheckEveryTicks = 12;

    private static readonly TimeSpan LogoutTimeout = TimeSpan.FromSeconds(10);

    private readonly IAuthService _auth;
    private readonly IAppNavigator _navigator;
    private readonly IAppearanceService _appearance;
    private readonly ILocalizer _localizer;
    private readonly InactivityMonitor _inactivity;
    private readonly TimeProvider _timeProvider;
    private readonly ViewScope _scope;
    private readonly ILogger<ShellViewModel> _logger;
    private readonly AuthenticatedUser _user;
    private readonly IRememberedLoginService? _remembered;

    /// <summary>Set once the window is being left (sign-out, session ended, rebuilt): nothing else may start.</summary>
    private bool _leaving;

    /// <summary>How many callers of <see cref="KeepSessionAlive"/> have not disposed their handle yet.</summary>
    private int _keepAlive;

    /// <summary>How many callers of <see cref="HoldActive"/> have not disposed their handle yet.</summary>
    private int _activeHolds;

    /// <summary>Counts the unlocks begun; lets a session check know that one overlapped it.</summary>
    private int _unlocks;

    /// <summary>The unlock in progress, if any; completes when it has ended, however it ended.</summary>
    private TaskCompletionSource? _unlock;

    /// <summary>Counts the unlocks and resumes that brought a new session for the same account.</summary>
    private int _sessions;

    /// <summary>The resume from the login kept on this computer that is running, if any (UI thread only).</summary>
    private Task<ResumeOutcome>? _resume;

    /// <summary>
    /// Not null while the session has ended under work that held <see cref="KeepSessionAlive"/>:
    /// the window is locked and there is no session until the user unlocks it. Completes with true
    /// when the user did, with false when the window is left instead.
    /// </summary>
    private TaskCompletionSource<bool>? _renewal;

    /// <summary>True while <see cref="LockMessage"/> is the session-ended explanation and nothing else.</summary>
    private bool _plainSessionEndedMessage;

    /// <summary>Completed when the window is left or disposed: whoever waits to ask about the session again stops waiting.</summary>
    private readonly TaskCompletionSource _gone = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Set by <see cref="Dispose"/>: the window is gone, nobody will unlock it any more.</summary>
    private bool _disposed;

    /// <summary>Starts a due re-training by itself; set once the window is shown (<see cref="UseRetrainingTrigger"/>).</summary>
    private IRetrainingTrigger? _retrainingTrigger;

    public ShellViewModel(
        IAuthService auth,
        ISessionContext session,
        IAppNavigator navigator,
        IAppearanceService appearance,
        ILocalizer localizer,
        InactivityMonitor inactivity,
        TimeProvider timeProvider,
        ViewScope scope,
        ILogger<ShellViewModel> logger,
        IRememberedLoginService? remembered = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        _remembered = remembered;
        _auth = auth ?? throw new ArgumentNullException(nameof(auth));
        _navigator = navigator ?? throw new ArgumentNullException(nameof(navigator));
        _appearance = appearance ?? throw new ArgumentNullException(nameof(appearance));
        _localizer = localizer ?? throw new ArgumentNullException(nameof(localizer));
        _inactivity = inactivity ?? throw new ArgumentNullException(nameof(inactivity));
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _scope = scope ?? throw new ArgumentNullException(nameof(scope));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));

        _user = session.CurrentUser ?? throw new InvalidOperationException("The main window needs a signed-in user.");
        Pages = NavigationPolicy.PagesFor(_user.Role);
        CurrentPage = NavigationPolicy.StartPage;
        _inactivity.RecordActivity();
        _localizer.LanguageChanged += OnLanguageChanged;
    }

    /// <summary>The pages this user may open, in menu order.</summary>
    public IReadOnlyList<AppPage> Pages { get; }

    public string Username => _user.Username;

    public string RoleName => _localizer[TextKeys.ForRole(_user.Role)];

    /// <summary>Text of the lock screen; names the account whose password is expected.</summary>
    public string LockExplanation => _localizer.Format(TextKeys.LockExplanation, _user.Username);

    [ObservableProperty]
    public partial AppPage CurrentPage { get; private set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(LockCommand))]
    public partial bool IsLocked { get; private set; }

    /// <summary>True while unlocking or signing out.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SignOutCommand))]
    public partial bool IsBusy { get; private set; }

    [ObservableProperty]
    public partial string? LockMessage { get; private set; }

    public bool CanNavigateTo(AppPage page) => !IsLocked && !_leaving && NavigationPolicy.CanAccess(_user.Role, page);

    /// <summary>Makes <paramref name="page"/> current if the user may open it. Returns false otherwise.</summary>
    public bool NavigateTo(AppPage page)
    {
        if (!CanNavigateTo(page))
        {
            return false;
        }

        CurrentPage = page;
        return true;
    }

    /// <summary>Raised when a page asks for another page (<see cref="OpenPage"/>); the view shows it.</summary>
    public event EventHandler<AppPage>? PageRequested;

    public bool OpenPage(AppPage page)
    {
        if (!CanNavigateTo(page))
        {
            return false;
        }

        PageRequested?.Invoke(this, page);
        return true;
    }

    /// <summary>Called by the view for every real keyboard or mouse input.</summary>
    public void RecordActivity()
    {
        if (!IsLocked)
        {
            _inactivity.RecordActivity();
        }
    }

    [RelayCommand(CanExecute = nameof(CanLock))]
    public void Lock()
    {
        if (!CanLock())
        {
            return;
        }

        LockMessage = null;
        IsLocked = true;
        _logger.ShellLocked(_user.UserId);
    }

    /// <summary>Locks when there was no input for the configured time. Returns true if it locked.</summary>
    public bool LockIfIdle()
    {
        // Work the user is watching (an inspection) counts as activity.
        if (IsLocked || _leaving || Volatile.Read(ref _activeHolds) > 0 || !_inactivity.IsIdle)
        {
            return false;
        }

        Lock();
        return IsLocked;
    }

    public IDisposable HoldActive()
    {
        Interlocked.Increment(ref _activeHolds);
        return new ActiveHold(this);
    }

    /// <summary>Returns true when the window was unlocked (or rebuilt for changed account data).</summary>
    public async Task<bool> UnlockAsync(string password)
    {
        ArgumentNullException.ThrowIfNull(password);
        if (!IsLocked || IsBusy || _leaving)
        {
            return false;
        }

        if (password.Length == 0)
        {
            ShowLockMessage(_localizer[TextKeys.LockEmptyPassword]);
            return false;
        }

        IsBusy = true;
        _unlocks++;
        var attempt = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _unlock = attempt;
        ShowLockMessage(null);
        try
        {
            // A fresh login: the server verifies the password and counts the attempt. Only a
            // success touches the current session (it is replaced and the old one revoked).
            var result = await _auth.LoginAsync(_user.Username, password, _scope.Token);
            if (result.Status == LoginStatus.Success && (_leaving || _scope.Token.IsCancellationRequested))
            {
                // The window was closed or left while the password was being checked: the session
                // this login just opened must not stay behind on the server.
                await LogoutAsync();
                return false;
            }

            switch (result.Status)
            {
                case LoginStatus.Success when result.User == _user:
                    _inactivity.RecordActivity();
                    IsLocked = false;
                    _logger.ShellUnlocked(_user.UserId);

                    // The login kept on this computer is renewed with the new session (a login
                    // may re-hash the password, which ends the kept one).
                    if (_remembered is not null)
                    {
                        await _remembered.RememberAsync(_scope.Token);
                    }

                    // A new session is in use: work that waited for one goes on.
                    _sessions++;
                    EndRenewal(renewed: true);
                    ShowLockMessage(null);
                    return true;

                case LoginStatus.Success:
                    // Same name but different account data (for example another role): the
                    // menu built for the old data must not stay on screen.
                    Leave();
                    _navigator.ShowShell();
                    return true;

                case LoginStatus.Throttled:
                    ShowLockMessage(Messages.Throttled(_localizer, result.RetryAfter));
                    return false;

                default:
                    _logger.ShellUnlockFailed(_user.UserId);
                    ShowLockMessage(_localizer[TextKeys.LockInvalidPassword]);
                    return false;
            }
        }
        catch (DataAccessException ex)
        {
            _logger.UiDatabaseError(nameof(UnlockAsync), ex);
            ShowLockMessage(_localizer[TextKeys.ErrorDatabase]);
            return false;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        finally
        {
            IsBusy = false;
            _unlock = null;
            attempt.TrySetResult();
        }
    }

    /// <summary>
    /// Ends the session, stops keeping it on this computer (the next start shows the login
    /// screen) and returns to the login screen. Works while locked too.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanSignOut))]
    public async Task SignOutAsync()
    {
        if (!CanSignOut())
        {
            return;
        }

        Leave();
        IsBusy = true;
        try
        {
            if (_remembered is not null)
            {
                using var timeout = new CancellationTokenSource(LogoutTimeout);
                await _remembered.ForgetAsync(timeout.Token);
            }

            await LogoutAsync();
        }
        finally
        {
            IsBusy = false;
        }

        _appearance.Apply(_appearance.Defaults);
        _navigator.ShowLogin();
    }

    /// <summary>Ends the session without opening another screen; used when the window is closed.</summary>
    public async Task EndSessionAsync()
    {
        Leave();
        await LogoutAsync();
    }

    /// <summary>
    /// Runs until cancelled: locks after inactivity and, once a minute while unlocked, asks the
    /// server whether the session is still valid (which also keeps it alive while the user works).
    /// While locked it asks only as long as some work asked for it (<see cref="KeepSessionAlive"/>),
    /// and not at all once the session has ended under such work: there is no session to ask about
    /// until the user unlocks the window.
    /// </summary>
    public async Task RunWatchAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(WatchInterval, _timeProvider);
        var ticks = 0;
        while (await timer.WaitForNextTickAsync(cancellationToken))
        {
            if (_leaving)
            {
                return;
            }

            if (_renewal is not null)
            {
                // The window stays locked for as long as it takes, also when the work that held
                // the session has ended meanwhile: nothing is left from a background path.
                continue;
            }

            // While locked the server is not contacted: an abandoned session must be able to expire.
            // The exception is work that asked to keep it alive: a training left to run with the
            // window locked would otherwise find its session expired when it has a model to record.
            if ((IsLocked || LockIfIdle()) && Volatile.Read(ref _keepAlive) == 0)
            {
                continue;
            }

            if (++ticks >= SessionCheckEveryTicks)
            {
                ticks = 0;
                await VerifySessionAsync(cancellationToken);
                await CheckRetrainingAsync(cancellationToken);
            }
        }
    }

    /// <summary>
    /// Gives the shell what starts a due re-training once a minute. Not a constructor argument:
    /// the Training page that implements it depends on this view-model, as its session guard.
    /// </summary>
    public void UseRetrainingTrigger(IRetrainingTrigger trigger) =>
        _retrainingTrigger = trigger ?? throw new ArgumentNullException(nameof(trigger));

    /// <summary>
    /// Asks for a due re-training: only for an administrator, with the window unlocked and its
    /// session not being renewed. The trigger decides whether this window is free for it. Never throws.
    /// </summary>
    private async Task CheckRetrainingAsync(CancellationToken cancellationToken)
    {
        if (_retrainingTrigger is not { } trigger || _user.Role != Role.Admin || IsLocked || _leaving || _disposed || _renewal is not null
            || cancellationToken.IsCancellationRequested)
        {
            return;
        }

        try
        {
            await trigger.CheckAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            // The window is closing.
        }
    }

    public IDisposable KeepSessionAlive()
    {
        Interlocked.Increment(ref _keepAlive);
        return new KeepAliveHandle(this);
    }

    public Task VerifySessionAsync(CancellationToken cancellationToken = default) => AskSessionAsync(cancellationToken);

    public async Task<bool> RenewSessionAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var sessions = _sessions;
            while (true)
            {
                if (_leaving || _disposed)
                {
                    return false;
                }

                if (sessions != _sessions)
                {
                    // An unlock brought a new session after the question was put: that is the one to try with.
                    return true;
                }

                if (_renewal is { } renewal)
                {
                    // The session has ended and the window is locked: until the user unlocks it.
                    return await renewal.Task.WaitAsync(cancellationToken);
                }

                if (_unlock is { } unlock)
                {
                    // An unlock is replacing the session right now, so an answer about the session
                    // would be ignored: first see how it ends.
                    await unlock.Task.WaitAsync(cancellationToken);
                    continue;
                }

                var unlocks = _unlocks;
                switch (await AskSessionAsync(cancellationToken))
                {
                    case SessionAnswer.Valid when unlocks == _unlocks:
                        // The session in use is valid: whatever was refused, it was not for the session.
                        return false;

                    case SessionAnswer.Unknown:
                        // "Unknown" is not "no": whoever asks has a result that a later login could
                        // still record, and would throw it away on a "no". Asked again, at the pace
                        // of the watch loop, until the answer is known.
                        await WaitToAskAgainAsync(cancellationToken);
                        break;

                    default:
                        // Ended (the window is locked and waits, or was left), an answer that an
                        // unlock overlapped (it may be about the old session), or a state that
                        // changed before the question was put: all seen at the top of the loop.
                        break;
                }
            }
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    public void Dispose()
    {
        _localizer.LanguageChanged -= OnLanguageChanged;

        // The window is gone: nobody will unlock it any more.
        _disposed = true;
        EndRenewal(renewed: false);
        _gone.TrySetResult();
    }

    private bool CanLock() => !IsLocked && !_leaving;

    private bool CanSignOut() => !IsBusy && !_leaving;

    /// <summary>
    /// Asks the server about the session and acts on a session that has ended: the window is left
    /// for the login screen, or locked when some work holds <see cref="KeepSessionAlive"/>.
    /// When the database cannot be reached nothing is known, and nothing changes.
    /// </summary>
    private async Task<SessionAnswer> AskSessionAsync(CancellationToken cancellationToken)
    {
        // Nothing to ask while the window waits for a fresh login: there is no session.
        if (_leaving || _renewal is not null)
        {
            return SessionAnswer.NotAsked;
        }

        var unlocks = _unlocks;
        var sessions = _sessions;
        SessionCheck check;
        try
        {
            check = await _auth.CheckSessionAsync(cancellationToken);
        }
        catch (DataAccessException ex)
        {
            // The database is unreachable: nothing is known about the session, so nothing changes.
            _logger.UiDatabaseError(nameof(VerifySessionAsync), ex);
            return SessionAnswer.Unknown;
        }

        if (_leaving || _renewal is not null)
        {
            return SessionAnswer.NotAsked;
        }

        if (check == SessionCheck.Valid)
        {
            return SessionAnswer.Valid;
        }

        // An unlock replaces the session and the server revokes the old one. An answer asked
        // while that was happening may be about the old session, not about the one in use now:
        // it is ignored, and the next check asks again.
        if (IsBusy || unlocks != _unlocks)
        {
            return SessionAnswer.Overlapped;
        }

        // The login kept on this computer opens a new session by itself: an ended session does not
        // take the user to the login screen, and work waiting for a session goes on.
        if (sessions != _sessions)
        {
            // Another check already replaced the session that ended (from the kept login): the
            // answer was about the old one.
            return SessionAnswer.Resumed;
        }

        // One resume at a time: a second check that finds the same session ended waits for the
        // first one's result instead of opening (and so revoking) another session.
        var resume = _resume ??= TryResumeAsync(cancellationToken);
        ResumeOutcome outcome;
        try
        {
            outcome = await resume;
        }
        finally
        {
            if (ReferenceEquals(_resume, resume) && resume.IsCompleted)
            {
                _resume = null;
            }
        }

        switch (outcome)
        {
            case ResumeOutcome.SameAccount:
                return SessionAnswer.Resumed;
            case ResumeOutcome.WindowRebuilt:
                return SessionAnswer.Ended;
        }

        if (_leaving || _renewal is not null)
        {
            // Another check got here first and already acted on the ended session.
            return SessionAnswer.Ended;
        }

        if (Volatile.Read(ref _keepAlive) > 0)
        {
            // Leaving would cancel work that must not be stopped by a time limit (a training).
            // The window is locked instead: unlocking it is a fresh login, and the work goes on.
            _renewal = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            IsLocked = true;
            ShowLockMessage(null);
            _logger.ShellSessionEndedLocked(_user.UserId);
            return SessionAnswer.Ended;
        }

        Leave();
        _appearance.Apply(_appearance.Defaults);
        _navigator.ShowLogin(LoginNotice.SessionEnded);
        return SessionAnswer.Ended;
    }

    /// <summary>
    /// A new session from the login kept on this computer, after the one in use has ended. Never
    /// throws, except for cancellation.
    /// </summary>
    private async Task<ResumeOutcome> TryResumeAsync(CancellationToken cancellationToken)
    {
        if (_remembered is null)
        {
            return ResumeOutcome.None;
        }

        AuthenticatedUser? resumed;
        try
        {
            resumed = await _remembered.ResumeAsync(cancellationToken);
        }
        catch (DataAccessException ex)
        {
            _logger.UiDatabaseError(nameof(TryResumeAsync), ex);
            return ResumeOutcome.None;
        }

        if (resumed is null)
        {
            return ResumeOutcome.None;
        }

        if (_leaving || _disposed)
        {
            // Nobody is left to use it.
            await LogoutAsync();
            return ResumeOutcome.WindowRebuilt;
        }

        if (resumed.UserId != _user.UserId)
        {
            // The login kept here is of another account: it never takes over this window. Its
            // session is ended and the user signs in again.
            Leave();
            await LogoutAsync();
            _appearance.Apply(_appearance.Defaults);
            _navigator.ShowLogin(LoginNotice.SessionEnded);
            return ResumeOutcome.WindowRebuilt;
        }

        if (resumed == _user)
        {
            // A new session is in use: work that waited for one goes on.
            _sessions++;
            return ResumeOutcome.SameAccount;
        }

        // The same account with other data (for example another role): the menu built for the
        // old data must not stay on screen.
        Leave();
        _navigator.ShowShell();
        return ResumeOutcome.WindowRebuilt;
    }

    /// <summary>
    /// Waits one <see cref="WatchInterval"/> before the session is asked about again; less when
    /// the window is left or disposed meanwhile. Throws when <paramref name="cancellationToken"/>
    /// is cancelled.
    /// </summary>
    private async Task WaitToAskAgainAsync(CancellationToken cancellationToken)
    {
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var pause = Task.Delay(WatchInterval, _timeProvider, wait.Token);
        await Task.WhenAny(pause, _gone.Task);

        // The timer of a pause cut short is given back at once.
        await wait.CancelAsync();
        cancellationToken.ThrowIfCancellationRequested();
    }

    /// <summary>
    /// Sets the text under the password box of the lock screen. While the window waits for a
    /// fresh login because the session has ended, the explanation of that is always there, after
    /// whatever an attempt failed with: the user must not be left wondering why work is waiting.
    /// </summary>
    private void ShowLockMessage(string? failure)
    {
        if (_renewal is null)
        {
            _plainSessionEndedMessage = false;
            LockMessage = failure;
            return;
        }

        var ended = _localizer[TextKeys.LockSessionEnded];
        _plainSessionEndedMessage = failure is null;
        LockMessage = failure is null ? ended : failure + " " + ended;
    }

    /// <summary>The window is being left: nothing else may start, and whoever waits for a new session gets none.</summary>
    private void Leave()
    {
        _leaving = true;
        EndRenewal(renewed: false);
        _gone.TrySetResult();
    }

    private void EndRenewal(bool renewed)
    {
        var renewal = _renewal;
        _renewal = null;
        renewal?.TrySetResult(renewed);
    }

    private async Task LogoutAsync()
    {
        try
        {
            using var timeout = new CancellationTokenSource(LogoutTimeout);
            await _auth.LogoutAsync(timeout.Token);
        }
        catch (Exception ex) when (ex is DataAccessException or OperationCanceledException)
        {
            // The local session is already cleared; the server-side one expires by itself.
            _logger.UiLogoutFailed(ex);
        }
    }

    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        OnPropertyChanged(nameof(RoleName));
        OnPropertyChanged(nameof(LockExplanation));

        // The explanation of a session that ended may stay on screen for hours: it follows the language.
        if (_renewal is not null && _plainSessionEndedMessage)
        {
            ShowLockMessage(null);
        }
    }

    /// <summary>What <see cref="AskSessionAsync"/> learned.</summary>
    private enum SessionAnswer
    {
        /// <summary>The window is being left, or already waits for a fresh login: there is nothing to ask.</summary>
        NotAsked,

        /// <summary>The database could not be reached.</summary>
        Unknown,

        Valid,

        /// <summary>An unlock was replacing the session while the server answered: the answer may be about the old one.</summary>
        Overlapped,

        /// <summary>The session has ended: the window was left, or locked until a fresh login.</summary>
        Ended,

        /// <summary>The session had ended and the login kept on this computer opened a new one for the same account.</summary>
        Resumed,
    }

    /// <summary>What <see cref="TryResumeAsync"/> did.</summary>
    private enum ResumeOutcome
    {
        /// <summary>Nothing kept, not valid any more, or the database could not be reached.</summary>
        None,

        SameAccount,

        /// <summary>The window is being left (or was already): nothing else to do here.</summary>
        WindowRebuilt,
    }

    /// <summary>One request not to lock for inactivity; releasing it counts as activity, and disposing it twice counts once.</summary>
    private sealed class ActiveHold(ShellViewModel owner) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                Interlocked.Decrement(ref owner._activeHolds);

                // The idle time starts when the watched work ends, not when the user last touched anything.
                owner._inactivity.RecordActivity();
            }
        }
    }

    /// <summary>One request to keep the session alive; disposing it twice counts once.</summary>
    private sealed class KeepAliveHandle(ShellViewModel owner) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                Interlocked.Decrement(ref owner._keepAlive);
            }
        }
    }
}
