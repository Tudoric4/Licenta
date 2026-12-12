namespace Licenta.Tests.Fakes;

/// <summary>
/// A clock the test moves by hand. Timers created from it fire (at most once per
/// <see cref="Advance"/> call, like a coalescing periodic timer) when the clock passes their due time.
/// </summary>
internal sealed class ManualTimeProvider : TimeProvider
{
    private readonly List<ManualTimer> _timers = [];
    private long _ticks;
    private int _created;
    private int _fired;

    /// <summary>Timers created and not disposed yet: nothing else can ever fire.</summary>
    public int ActiveTimers
    {
        get
        {
            lock (_timers)
            {
                return _timers.Count;
            }
        }
    }

    /// <summary>How many timers were ever created from this clock.</summary>
    public int TimersCreated => Volatile.Read(ref _created);

    /// <summary>How many times a timer of this clock has fired.</summary>
    public int TimersFired => Volatile.Read(ref _fired);

    /// <summary>The zone local time is read in: the one of the machine unless a test sets its own.</summary>
    public TimeZoneInfo Zone { get; set; } = TimeZoneInfo.Local;

    public override TimeZoneInfo LocalTimeZone => Zone;

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override long GetTimestamp() => Interlocked.Read(ref _ticks);

    public override DateTimeOffset GetUtcNow() =>
        new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero).AddTicks(Interlocked.Read(ref _ticks));

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new ManualTimer(this, callback, state);
        Interlocked.Increment(ref _created);
        timer.Change(dueTime, period);
        lock (_timers)
        {
            _timers.Add(timer);
        }

        return timer;
    }

    public void Advance(TimeSpan by)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(by, TimeSpan.Zero);
        var now = Interlocked.Add(ref _ticks, by.Ticks);
        ManualTimer[] snapshot;
        lock (_timers)
        {
            snapshot = [.. _timers];
        }

        foreach (var timer in snapshot)
        {
            timer.FireIfDue(now);
        }
    }

    private void Remove(ManualTimer timer)
    {
        lock (_timers)
        {
            _timers.Remove(timer);
        }
    }

    private sealed class ManualTimer : ITimer
    {
        private readonly ManualTimeProvider _owner;
        private readonly TimerCallback _callback;
        private readonly object? _state;
        private long _nextDue = long.MaxValue;
        private long _period = long.MaxValue;

        public ManualTimer(ManualTimeProvider owner, TimerCallback callback, object? state)
        {
            _owner = owner;
            _callback = callback;
            _state = state;
        }

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            var now = Interlocked.Read(ref _owner._ticks);
            _nextDue = dueTime == Timeout.InfiniteTimeSpan ? long.MaxValue : now + dueTime.Ticks;
            _period = period == Timeout.InfiniteTimeSpan ? long.MaxValue : period.Ticks;
            return true;
        }

        public void FireIfDue(long now)
        {
            if (now < _nextDue)
            {
                return;
            }

            _nextDue = _period == long.MaxValue ? long.MaxValue : now + _period;
            Interlocked.Increment(ref _owner._fired);
            _callback(_state);
        }

        public void Dispose()
        {
            _nextDue = long.MaxValue;
            _owner.Remove(this);
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
