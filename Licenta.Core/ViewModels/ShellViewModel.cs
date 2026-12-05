using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Licenta.Core.Auth;
using Licenta.Core.Data;
using Licenta.Core.Logging;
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
/// </remarks>
public sealed partial class ShellViewModel : ObservableObject, ISessionGuard, IDisposable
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

    /// <summary>Set once the window is being left (sign-out, session ended, rebuilt): nothing else may start.</summary>
    private bool _leaving;

    /// <summary>How many callers of <see cref="KeepSessionAlive"/> have not disposed their handle yet.</summary>
    private int _keepAlive;

    /// <summary>Counts the unlocks begun; lets a session check know that one overlapped it.</summary>
    private int _unlocks;

    public ShellViewModel(
        IAuthService auth,
        ISessionContext session,
        IAppNavigator navigator,
        IAppearanceService appearance,
        ILocalizer localizer,
        InactivityMonitor inactivity,
        TimeProvider timeProvider,
        ViewScope scope,
        ILogger<ShellViewModel> logger)
    {
        ArgumentNullException.ThrowIfNull(session);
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
        if (IsLocked || _leaving || !_inactivity.IsIdle)
        {
            return false;
        }

        Lock();
        return IsLocked;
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
            LockMessage = _localizer[TextKeys.LockEmptyPassword];
            return false;
        }

        IsBusy = true;
        _unlocks++;
        LockMessage = null;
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
                    return true;

                case LoginStatus.Success:
                    // Same name but different account data (for example another role): the
                    // menu built for the old data must not stay on screen.
                    _leaving = true;
                    _navigator.ShowShell();
                    return true;

                case LoginStatus.Throttled:
                    LockMessage = Messages.Throttled(_localizer, result.RetryAfter);
                    return false;

                default:
                    _logger.ShellUnlockFailed(_user.UserId);
                    LockMessage = _localizer[TextKeys.LockInvalidPassword];
                    return false;
            }
        }
        catch (DataAccessException ex)
        {
            _logger.UiDatabaseError(nameof(UnlockAsync), ex);
            LockMessage = _localizer[TextKeys.ErrorDatabase];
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

    /// <summary>Ends the session and returns to the login screen. Works while locked too.</summary>
    [RelayCommand(CanExecute = nameof(CanSignOut))]
    public async Task SignOutAsync()
    {
        if (!CanSignOut())
        {
            return;
        }

        _leaving = true;
        IsBusy = true;
        try
        {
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
        _leaving = true;
        await LogoutAsync();
    }

    /// <summary>
    /// Runs until cancelled: locks after inactivity and, once a minute while unlocked, asks the
    /// server whether the session is still valid (which also keeps it alive while the user works).
    /// While locked it asks only as long as some work asked for it (<see cref="KeepSessionAlive"/>).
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
            }
        }
    }

    public IDisposable KeepSessionAlive()
    {
        Interlocked.Increment(ref _keepAlive);
        return new KeepAliveHandle(this);
    }

    public async Task VerifySessionAsync(CancellationToken cancellationToken = default)
    {
        if (_leaving)
        {
            return;
        }

        var unlocks = _unlocks;
        SessionCheck check;
        try
        {
            check = await _auth.CheckSessionAsync(cancellationToken);
        }
        catch (DataAccessException ex)
        {
            // The database is unreachable: nothing is known about the session, so nothing changes.
            _logger.UiDatabaseError(nameof(VerifySessionAsync), ex);
            return;
        }

        if (check == SessionCheck.Valid || _leaving)
        {
            return;
        }

        // An unlock replaces the session and the server revokes the old one. An answer asked
        // while that was happening may be about the old session, not about the one in use now:
        // it is ignored, and the next check asks again.
        if (IsBusy || unlocks != _unlocks)
        {
            return;
        }

        _leaving = true;
        _appearance.Apply(_appearance.Defaults);
        _navigator.ShowLogin(LoginNotice.SessionEnded);
    }

    // CONTRACT STUB: see ISessionGuard.RenewSessionAsync.
    public Task<bool> RenewSessionAsync(CancellationToken cancellationToken = default) => Task.FromResult(false);

    public void Dispose() => _localizer.LanguageChanged -= OnLanguageChanged;

    private bool CanLock() => !IsLocked && !_leaving;

    private bool CanSignOut() => !IsBusy && !_leaving;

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
