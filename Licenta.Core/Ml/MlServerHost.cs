using Licenta.Core.Logging;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Licenta.Core.Ml;

/// <summary>
/// Life cycle of the ML server process (docs/plan.md, step 3).
/// </summary>
/// <remarks>
/// <para>
/// Every decision is taken under one lock (<see cref="_gate"/>) and nothing is awaited while it
/// is held: launching and stopping run as tasks that take the lock again when they finish. The
/// races this closes: two callers starting two processes; the idle timer firing while a new
/// lease is being taken; a new request arriving while the process is being stopped (it waits
/// for the stop and gets a fresh process, never the dying one); a late timer callback stopping
/// a server that was needed again in the meantime (<see cref="_idleVersion"/>).
/// </para>
/// <para>
/// A crash is followed by a restart only while somebody holds a lease. Failed starts and
/// crashes are counted: after <see cref="MaxFailuresInWindow"/> in <see cref="FailureWindow"/>
/// nothing is started until the oldest one leaves the window, so a broken installation cannot
/// turn into a loop of processes.
/// </para>
/// </remarks>
public sealed class MlServerHost : IMlServerHost, IAsyncDisposable, IDisposable
{
    internal const int MaxFailuresInWindow = 3;
    internal static readonly TimeSpan FailureWindow = TimeSpan.FromMinutes(5);

    /// <summary>How long a server may take to exit after an idle shutdown request before it is killed.</summary>
    internal static readonly TimeSpan IdleStopGracePeriod = TimeSpan.FromSeconds(5);

    /// <summary>The same, when the application itself is closing.</summary>
    internal static readonly TimeSpan ExitStopGracePeriod = TimeSpan.FromSeconds(2);

    private readonly IMlServerLauncher _launcher;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<MlServerHost> _logger;
    private readonly TimeSpan _idleShutdown;
    private readonly Lock _gate = new();
    private readonly CancellationTokenSource _shutdown = new();
    private readonly CancellationToken _shutdownToken;
    private readonly Queue<long> _failures = new();

    private MlServerStatus _status = new(MlServerState.Stopped);
    private IMlServerProcess? _process;
    private Task<MlServerConnection>? _startTask;
    private Task? _stopTask;
    private Task? _shutdownTask;
    private ITimer? _idleTimer;
    private int _idleVersion;
    private int _generation;
    private int _leases;
    private bool _closed;

    public MlServerHost(IMlServerLauncher launcher, IOptions<MlOptions> options, TimeProvider timeProvider, ILogger<MlServerHost> logger)
    {
        ArgumentNullException.ThrowIfNull(options);
        _launcher = launcher ?? throw new ArgumentNullException(nameof(launcher));
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _idleShutdown = options.Value.IdleShutdown;

        // Captured once: CancellationTokenSource.Token throws after Dispose, the struct does not.
        _shutdownToken = _shutdown.Token;
    }

    public event EventHandler? StatusChanged;

    public MlServerStatus Status
    {
        get
        {
            lock (_gate)
            {
                return _status;
            }
        }
    }

    /// <summary>Leases currently held. For tests.</summary>
    internal int LeaseCount
    {
        get
        {
            lock (_gate)
            {
                return _leases;
            }
        }
    }

    public async Task<IMlServerLease> AcquireAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        Task<MlServerConnection> start;
        bool changed;
        lock (_gate)
        {
            ThrowIfClosedLocked();
            _leases++;
            CancelIdleTimerLocked();
            start = EnsureStartedLocked(out changed);
        }

        if (changed)
        {
            RaiseStatusChanged();
        }

        try
        {
            MlServerConnection connection = await start.WaitAsync(cancellationToken).ConfigureAwait(false);
            return new Lease(this, connection);
        }
        catch
        {
            Release();
            throw;
        }
    }

    public void Prestart()
    {
        Task<MlServerConnection> start;
        bool changed;
        lock (_gate)
        {
            if (_closed)
            {
                return;
            }

            if (_status.State == MlServerState.Running)
            {
                // Somebody is about to need the server: an idle countdown starts over.
                if (_leases == 0)
                {
                    ArmIdleTimerLocked();
                }

                return;
            }

            start = EnsureStartedLocked(out changed);
        }

        if (changed)
        {
            RaiseStatusChanged();
        }

        Observe(start);
    }

    /// <summary>
    /// Stops the server for good, when the application exits: a launch in progress is aborted,
    /// a running process is asked to stop and then killed. The host cannot be used afterwards.
    /// </summary>
    public Task ShutdownAsync(CancellationToken cancellationToken = default)
    {
        Task shutdown;
        lock (_gate)
        {
            shutdown = _shutdownTask ??= BeginShutdownLocked();
        }

        return shutdown.WaitAsync(cancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        await ShutdownAsync().ConfigureAwait(false);
        _shutdown.Dispose();
    }

    public void Dispose()
    {
        // On a pool thread: the caller may be the UI thread, and nothing in the stop path may need it.
        Task.Run(() => ShutdownAsync()).GetAwaiter().GetResult();
        _shutdown.Dispose();
    }

    private static void Observe(Task task) =>
        task.ContinueWith(static t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

    private void ThrowIfClosedLocked()
    {
        if (_closed)
        {
            throw new MlServerException(MlErrorKind.HostStopped);
        }
    }

    /// <summary>Under the lock. Returns the task that completes with the connection of a running server.</summary>
    private Task<MlServerConnection> EnsureStartedLocked(out bool statusChanged)
    {
        statusChanged = false;
        switch (_status.State)
        {
            case MlServerState.Running:
            case MlServerState.Starting:
                return _startTask!;

            case MlServerState.Stopping:
                // The process being stopped is not reused: a new one follows as soon as it is gone.
                return _startTask ??= RestartAfterStopAsync(_stopTask!);

            default:
                MlServerStatus before = _status;
                Task<MlServerConnection> start = BeginStartLocked();
                statusChanged = _status != before;
                return start;
        }
    }

    /// <summary>
    /// Under the lock. Moves to <see cref="MlServerState.Starting"/> and launches a process, or to
    /// <see cref="MlServerState.Faulted"/> when the failure limit is reached.
    /// </summary>
    private Task<MlServerConnection> BeginStartLocked()
    {
        if (IsFailureLimitReachedLocked())
        {
            _startTask = null;
            _status = new MlServerStatus(MlServerState.Faulted, MlErrorKind.RestartLimit);
            _logger.MlServerRestartLimit(MaxFailuresInWindow, (int)FailureWindow.TotalMinutes);
            return Task.FromException<MlServerConnection>(new MlServerException(MlErrorKind.RestartLimit));
        }

        int generation = ++_generation;
        _status = new MlServerStatus(MlServerState.Starting);

        // Task.Run: the launch must not run under the lock, not even its synchronous part. Its
        // final step takes the lock, so it cannot overtake the assignment below.
        Task<MlServerConnection> start = Task.Run(() => StartCoreAsync(generation));
        _startTask = start;
        return start;
    }

    private async Task<MlServerConnection> StartCoreAsync(int generation)
    {
        long startedAt = _timeProvider.GetTimestamp();
        _logger.MlServerStarting();

        IMlServerProcess process;
        try
        {
            process = await _launcher.StartAsync(_shutdownToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            MlServerException failure = ex switch
            {
                MlServerException known => known,
                OperationCanceledException when _shutdownToken.IsCancellationRequested => new MlServerException(MlErrorKind.HostStopped, ex),
                _ => new MlServerException(MlErrorKind.StartFailed, ex),
            };

            bool changed = false;
            lock (_gate)
            {
                if (generation == _generation && !_closed)
                {
                    _startTask = null;
                    if (failure.Kind != MlErrorKind.NotInstalled)
                    {
                        // A missing installation is not a failing process: asking again costs nothing.
                        _failures.Enqueue(_timeProvider.GetTimestamp());
                    }

                    _status = new MlServerStatus(MlServerState.Faulted, failure.Kind);
                    changed = true;
                }
            }

            if (changed)
            {
                _logger.MlServerStartFailed(failure.Kind, ex);
                RaiseStatusChanged();
            }

            throw failure;
        }

        bool accepted;
        lock (_gate)
        {
            accepted = generation == _generation && !_closed;
            if (accepted)
            {
                _process = process;
                _status = new MlServerStatus(MlServerState.Running);
                if (_leases == 0)
                {
                    ArmIdleTimerLocked();
                }
            }
        }

        if (!accepted)
        {
            // The application began to exit while the process was starting.
            await StopAndDisposeAsync(process, TimeSpan.Zero).ConfigureAwait(false);
            throw new MlServerException(MlErrorKind.HostStopped);
        }

        long elapsedMs = (long)_timeProvider.GetElapsedTime(startedAt).TotalMilliseconds;
        _logger.MlServerStarted(elapsedMs);
        RaiseStatusChanged();
        _ = WatchExitAsync(process);
        return process.Connection;
    }

    private async Task<MlServerConnection> RestartAfterStopAsync(Task stop)
    {
        // StopCoreAsync never faults.
        await stop.ConfigureAwait(false);

        Task<MlServerConnection> start;
        lock (_gate)
        {
            ThrowIfClosedLocked();
            start = BeginStartLocked();
        }

        RaiseStatusChanged();
        return await start.ConfigureAwait(false);
    }

    /// <summary>Notices a process that exits without having been told to.</summary>
    private async Task WatchExitAsync(IMlServerProcess process)
    {
        try
        {
            await process.Exited.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // The contract says Exited never faults; treat a violation as an exit.
            _logger.MlServerStopFailed(ex);
        }

        Task<MlServerConnection>? restart = null;
        bool needed;
        lock (_gate)
        {
            if (!ReferenceEquals(_process, process))
            {
                // Stopped on purpose: BeginStopLocked or the shutdown already took it over.
                return;
            }

            _process = null;
            _startTask = null;
            CancelIdleTimerLocked();
            _failures.Enqueue(_timeProvider.GetTimestamp());

            needed = _leases > 0;
            if (needed)
            {
                restart = BeginStartLocked();
            }
            else
            {
                _status = new MlServerStatus(MlServerState.Stopped);
            }
        }

        _logger.MlServerCrashed(needed);
        RaiseStatusChanged();
        if (restart is not null)
        {
            Observe(restart);
        }

        await DisposeProcessAsync(process).ConfigureAwait(false);
    }

    /// <summary>Under the lock. Starts (or restarts) the countdown to the idle shutdown.</summary>
    private void ArmIdleTimerLocked()
    {
        _idleTimer?.Dispose();
        int version = ++_idleVersion;
        _idleTimer = _timeProvider.CreateTimer(OnIdleTimer, version, _idleShutdown, Timeout.InfiniteTimeSpan);
    }

    private void CancelIdleTimerLocked()
    {
        // The version also defeats a callback that was already queued when the timer was disposed.
        _idleVersion++;
        _idleTimer?.Dispose();
        _idleTimer = null;
    }

    private void OnIdleTimer(object? state)
    {
        lock (_gate)
        {
            if (_closed || state is not int version || version != _idleVersion || _status.State != MlServerState.Running || _leases > 0)
            {
                return;
            }

            _logger.MlServerIdleShutdown((int)_idleShutdown.TotalMinutes);
            BeginStopLocked();
        }

        RaiseStatusChanged();
    }

    /// <summary>Under the lock, in <see cref="MlServerState.Running"/> only.</summary>
    private void BeginStopLocked()
    {
        IMlServerProcess process = _process!;
        _process = null;
        _startTask = null;
        CancelIdleTimerLocked();
        _status = new MlServerStatus(MlServerState.Stopping);
        _stopTask = Task.Run(() => StopCoreAsync(process));
    }

    private async Task StopCoreAsync(IMlServerProcess process)
    {
        await StopAndDisposeAsync(process, IdleStopGracePeriod).ConfigureAwait(false);

        bool changed = false;
        lock (_gate)
        {
            _stopTask = null;

            // A non-null start task means somebody asked for the server meanwhile: the state
            // stays Stopping until RestartAfterStopAsync moves it to Starting.
            if (!_closed && _status.State == MlServerState.Stopping && _startTask is null)
            {
                _status = new MlServerStatus(MlServerState.Stopped);
                changed = true;
            }
        }

        if (changed)
        {
            _logger.MlServerStopped();
            RaiseStatusChanged();
        }
    }

    /// <summary>Under the lock, once.</summary>
    private Task BeginShutdownLocked()
    {
        _closed = true;
        _generation++;
        CancelIdleTimerLocked();

        IMlServerProcess? process = _process;
        Task? stop = _stopTask;
        Task<MlServerConnection>? start = _startTask;
        _process = null;
        _startTask = null;
        bool changed = _status.State != MlServerState.Stopped;
        _status = new MlServerStatus(MlServerState.Stopped);

        return Task.Run(() => ShutdownCoreAsync(process, stop, start, changed));
    }

    private async Task ShutdownCoreAsync(IMlServerProcess? process, Task? stop, Task<MlServerConnection>? start, bool statusChanged)
    {
        // Aborts a launch in progress: the launcher kills what it started.
        await _shutdown.CancelAsync().ConfigureAwait(false);

        if (process is not null)
        {
            await StopAndDisposeAsync(process, ExitStopGracePeriod).ConfigureAwait(false);
        }

        if (stop is not null)
        {
            await stop.ConfigureAwait(false);
        }

        if (start is not null)
        {
            try
            {
                // Waited for so that no process outlives this method: a launch that completed
                // just now sees the host closed and kills its process before it returns.
                await start.ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is MlServerException or OperationCanceledException)
            {
                // Expected: the launch was aborted, or it had already failed.
            }
        }

        if (statusChanged)
        {
            _logger.MlServerStopped();
            RaiseStatusChanged();
        }
    }

    private async Task StopAndDisposeAsync(IMlServerProcess process, TimeSpan gracePeriod)
    {
        try
        {
            await process.StopAsync(gracePeriod).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.MlServerStopFailed(ex);
        }

        await DisposeProcessAsync(process).ConfigureAwait(false);
    }

    private async Task DisposeProcessAsync(IMlServerProcess process)
    {
        try
        {
            await process.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.MlServerStopFailed(ex);
        }
    }

    /// <summary>Under the lock. Forgets failures older than the window, then compares with the limit.</summary>
    private bool IsFailureLimitReachedLocked()
    {
        while (_failures.TryPeek(out long oldest) && _timeProvider.GetElapsedTime(oldest) >= FailureWindow)
        {
            _failures.Dequeue();
        }

        return _failures.Count >= MaxFailuresInWindow;
    }

    private void Release()
    {
        lock (_gate)
        {
            _leases--;
            if (_leases == 0 && !_closed && _status.State == MlServerState.Running)
            {
                ArmIdleTimerLocked();
            }
        }
    }

    private void RaiseStatusChanged()
    {
        try
        {
            StatusChanged?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            // A failing listener must not break the life cycle of the process.
            _logger.MlServerListenerFailed(ex);
        }
    }

    private sealed class Lease(MlServerHost owner, MlServerConnection connection) : IMlServerLease
    {
        private int _released;

        public MlServerConnection Connection { get; } = connection;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                owner.Release();
            }
        }
    }
}
