namespace Licenta.Core.Ui;

/// <summary>
/// Tracks the time since the last user input. The view reports input; the shell asks
/// <see cref="IsIdle"/> on a timer. Thread-safe; uses the monotonic clock of the
/// <see cref="TimeProvider"/>, so changing the system time cannot unlock or lock anything.
/// </summary>
public sealed class InactivityMonitor
{
    private readonly TimeProvider _timeProvider;
    private long _lastActivity;

    public InactivityMonitor(TimeProvider timeProvider, TimeSpan timeout)
    {
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(timeout, TimeSpan.Zero);

        _timeProvider = timeProvider;
        Timeout = timeout;
        _lastActivity = timeProvider.GetTimestamp();
    }

    public TimeSpan Timeout { get; }

    /// <summary>True when no activity was recorded for at least <see cref="Timeout"/>.</summary>
    public bool IsIdle => _timeProvider.GetElapsedTime(Interlocked.Read(ref _lastActivity)) >= Timeout;

    /// <summary>Called for every real keyboard or mouse input; cheap enough for that.</summary>
    public void RecordActivity() => Interlocked.Exchange(ref _lastActivity, _timeProvider.GetTimestamp());
}
