using Licenta.Core.Ml;

namespace Licenta.Tests.Fakes;

/// <summary>
/// An <see cref="IMlServerLauncher"/> without Python: every launch is recorded and completes
/// when the test says so, with a <see cref="FakeMlServerProcess"/> the test can crash.
/// </summary>
internal sealed class FakeMlServerLauncher : IMlServerLauncher
{
    private readonly Lock _gate = new();
    private readonly List<Launch> _launches = [];
    private int _maxAliveAtLaunch;

    /// <summary>True: a launch completes at once. False: it waits for <see cref="Launch.Complete"/> or <see cref="Launch.Fail"/>.</summary>
    public bool AutoComplete { get; set; } = true;

    /// <summary>
    /// True: a pending launch ignores the host's cancellation token and completes only when the
    /// test says so, like a process that answered just as the application began to exit.
    /// </summary>
    public bool IgnoreCancellation { get; set; }

    /// <summary>
    /// The largest number of earlier processes that had not exited yet when a new launch was
    /// requested. Anything above zero means two server processes were alive at the same time.
    /// </summary>
    public int MaxAliveAtLaunch
    {
        get
        {
            lock (_gate)
            {
                return _maxAliveAtLaunch;
            }
        }
    }

    /// <summary>Thrown by every launch while set (after the launch was recorded).</summary>
    public Exception? Failure { get; set; }

    /// <summary>Every launch so far, in order.</summary>
    public IReadOnlyList<Launch> Launches
    {
        get
        {
            lock (_gate)
            {
                return [.. _launches];
            }
        }
    }

    public int LaunchCount => Launches.Count;

    /// <summary>The processes that reached "running", in order.</summary>
    public IReadOnlyList<FakeMlServerProcess> Processes => [.. Launches.Select(l => l.Process).OfType<FakeMlServerProcess>()];

    public async Task<IMlServerProcess> StartAsync(CancellationToken cancellationToken)
    {
        var launch = new Launch(cancellationToken);
        int number;
        lock (_gate)
        {
            // A process only goes from alive to exited, so one seen alive here overlaps the new launch.
            int alive = _launches.Count(l => l.Process is { HasExited: false });
            _maxAliveAtLaunch = Math.Max(_maxAliveAtLaunch, alive);
            _launches.Add(launch);
            number = _launches.Count;
        }

        if (Failure is { } failure)
        {
            throw failure;
        }

        if (AutoComplete)
        {
            launch.Complete(number);
        }

        return IgnoreCancellation ? await launch.Task : await launch.Task.WaitAsync(cancellationToken);
    }

    /// <summary>Waits until at least <paramref name="count"/> launches were requested.</summary>
    public async Task WaitForLaunchesAsync(int count)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (LaunchCount < count)
        {
            await Task.Delay(5, timeout.Token);
        }
    }

    internal sealed class Launch(CancellationToken cancellationToken)
    {
        private readonly TaskCompletionSource<IMlServerProcess> _source = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>The token the host passed; cancelled when the host shuts down.</summary>
        public CancellationToken CancellationToken { get; } = cancellationToken;

        public FakeMlServerProcess? Process { get; private set; }

        public Task<IMlServerProcess> Task => _source.Task;

        /// <summary>The process "answered": the launch succeeds. <paramref name="number"/> makes the port and token distinct.</summary>
        public FakeMlServerProcess Complete(int number = 1)
        {
            var process = new FakeMlServerProcess(number);
            Process = process;
            _source.TrySetResult(process);
            return process;
        }

        public void Fail(Exception exception) => _source.TrySetException(exception);
    }
}

/// <summary>A server process that exists only as state: the test makes it exit, tests read how it was stopped.</summary>
internal sealed class FakeMlServerProcess(int number) : IMlServerProcess
{
    private readonly TaskCompletionSource _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public MlServerConnection Connection { get; } = new(new Uri($"http://127.0.0.1:{50000 + number}/"), number.ToString("x64", System.Globalization.CultureInfo.InvariantCulture));

    public Task Exited => _exited.Task;

    /// <summary>Grace periods of the <see cref="StopAsync"/> calls, in order.</summary>
    public List<TimeSpan> StopCalls { get; } = [];

    public bool Disposed { get; private set; }

    /// <summary>When set, <see cref="StopAsync"/> does not return until the test completes it.</summary>
    public TaskCompletionSource? StopGate { get; set; }

    public bool HasExited => _exited.Task.IsCompleted;

    /// <summary>The process exits by itself (a crash, from the host's point of view, unless it was asked to stop).</summary>
    public void Exit() => _exited.TrySetResult();

    public async Task StopAsync(TimeSpan gracePeriod)
    {
        lock (StopCalls)
        {
            StopCalls.Add(gracePeriod);
        }

        if (StopGate is { } gate)
        {
            await gate.Task;
        }

        _exited.TrySetResult();
    }

    public ValueTask DisposeAsync()
    {
        Disposed = true;
        _exited.TrySetResult();
        return ValueTask.CompletedTask;
    }
}
