using Licenta.Core.Ml;

namespace Licenta.Tests.Fakes;

/// <summary>
/// An <see cref="IMlServerHost"/> for view-model and client tests: it never starts anything,
/// counts leases and pre-starts, and fails or waits when the test tells it to.
/// </summary>
internal sealed class FakeMlServerHost : IMlServerHost
{
    private MlServerStatus _status = new(MlServerState.Stopped);
    private int _activeLeases;

    public MlServerConnection Connection { get; set; } = new(new Uri("http://127.0.0.1:50123/"), new string('a', 64));

    /// <summary>Thrown by the next and every later <see cref="AcquireAsync"/> while set.</summary>
    public Exception? AcquireFailure { get; set; }

    /// <summary>When set, <see cref="AcquireAsync"/> waits for it (and for the caller's token) before it answers.</summary>
    public TaskCompletionSource? AcquireGate { get; set; }

    /// <summary>What the status becomes when a lease is granted; null leaves it alone.</summary>
    public MlServerState? StateOnAcquire { get; set; } = MlServerState.Running;

    public int AcquireCalls { get; private set; }

    public int PrestartCalls { get; private set; }

    /// <summary>Leases taken and not yet disposed.</summary>
    public int ActiveLeases => Volatile.Read(ref _activeLeases);

    /// <summary>Handlers subscribed to <see cref="StatusChanged"/> right now.</summary>
    public int Subscribers => StatusChanged?.GetInvocationList().Length ?? 0;

    public MlServerStatus Status => _status;

    public event EventHandler? StatusChanged;

    /// <summary>Changes the status and notifies, like the real host does.</summary>
    public void SetStatus(MlServerState state, MlErrorKind? error = null)
    {
        _status = new MlServerStatus(state, error);
        StatusChanged?.Invoke(this, EventArgs.Empty);
    }

    public async Task<IMlServerLease> AcquireAsync(CancellationToken cancellationToken = default)
    {
        AcquireCalls++;
        cancellationToken.ThrowIfCancellationRequested();

        if (AcquireGate is { } gate)
        {
            await gate.Task.WaitAsync(cancellationToken);
        }

        if (AcquireFailure is { } failure)
        {
            throw failure;
        }

        if (StateOnAcquire is { } state && state != _status.State)
        {
            SetStatus(state);
        }

        Interlocked.Increment(ref _activeLeases);
        return new Lease(this, Connection);
    }

    public void Prestart() => PrestartCalls++;

    private sealed class Lease(FakeMlServerHost owner, MlServerConnection connection) : IMlServerLease
    {
        private int _released;

        public MlServerConnection Connection { get; } = connection;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                Interlocked.Decrement(ref owner._activeLeases);
            }
        }
    }
}
