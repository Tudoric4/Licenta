namespace Licenta.Core.Ml;

public enum MlServerState
{
    /// <summary>No process. The normal state while nobody needs the server.</summary>
    Stopped,

    /// <summary>A process was launched and has not answered yet.</summary>
    Starting,

    Running,

    /// <summary>The process was told to stop and has not exited yet.</summary>
    Stopping,

    /// <summary>The last start failed, or the process kept failing. See <see cref="MlServerStatus.Error"/>.</summary>
    Faulted,
}

/// <summary>State of the server process; <see cref="Error"/> is set only in <see cref="MlServerState.Faulted"/>.</summary>
public readonly record struct MlServerStatus(MlServerState State, MlErrorKind? Error = null);

/// <summary>
/// Where the current server process listens and the token it accepts. Both change with every
/// process. Deliberately not a record: the token must never end up in a log through ToString.
/// </summary>
public sealed class MlServerConnection
{
    public MlServerConnection(Uri baseAddress, string token)
    {
        ArgumentNullException.ThrowIfNull(baseAddress);
        ArgumentException.ThrowIfNullOrEmpty(token);
        BaseAddress = baseAddress;
        Token = token;
    }

    public Uri BaseAddress { get; }

    internal string Token { get; }

    public override string ToString() => BaseAddress.ToString();
}

/// <summary>
/// A reason to keep the server running (a job in progress, an open inspection session, one
/// request). Taken from <see cref="IMlServerHost.AcquireAsync"/>; disposing it gives the reason
/// up, also on errors and cancellation. When the last one is gone the idle timer starts.
/// </summary>
public interface IMlServerLease : IDisposable
{
    /// <summary>The process that was running when the lease was taken. After a crash and restart it is out of date.</summary>
    MlServerConnection Connection { get; }
}

/// <summary>
/// Owns the ML server process: started on demand, stopped after a period without any lease and
/// when the application exits, restarted after a crash only while somebody needs it.
/// </summary>
public interface IMlServerHost
{
    MlServerStatus Status { get; }

    /// <summary>
    /// Raised after <see cref="Status"/> changed, on an arbitrary thread. Handlers read
    /// <see cref="Status"/> for the current value; notifications may arrive late.
    /// </summary>
    event EventHandler? StatusChanged;

    /// <summary>
    /// Takes a lease and waits until the server answers, starting it if needed. Callers that
    /// arrive while it starts wait for the same process.
    /// </summary>
    /// <exception cref="MlServerException">The server could not be started.</exception>
    Task<IMlServerLease> AcquireAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Starts the server in the background, without waiting and without keeping it: if nobody
    /// takes a lease, it stops again after the idle period. Never throws; a failure shows in
    /// <see cref="Status"/>.
    /// </summary>
    void Prestart();
}

/// <summary>Starts server processes. Injected into <see cref="MlServerHost"/> so its life cycle can be tested without Python.</summary>
public interface IMlServerLauncher
{
    /// <summary>
    /// Launches a new process with a new token and returns once it answered its first request.
    /// When this fails or is cancelled, nothing it started is left running.
    /// </summary>
    /// <exception cref="MlServerException">The process could not be started.</exception>
    Task<IMlServerProcess> StartAsync(CancellationToken cancellationToken);
}

/// <summary>One running server process.</summary>
public interface IMlServerProcess : IAsyncDisposable
{
    MlServerConnection Connection { get; }

    /// <summary>Completes (never faults) when the process has exited, for whatever reason.</summary>
    Task Exited { get; }

    /// <summary>
    /// Asks the server to shut down and waits up to <paramref name="gracePeriod"/>; then kills the
    /// whole process tree. Returns when the process is gone. With a zero grace period it kills
    /// straight away.
    /// </summary>
    Task StopAsync(TimeSpan gracePeriod);
}
