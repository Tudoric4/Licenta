using Licenta.Core.Ui;
using Licenta.Tests.Fakes;

namespace Licenta.Tests.Ui;

public sealed class InactivityMonitorTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(5);

    private readonly ManualTimeProvider _time = new();

    [Fact]
    public void IsIdle_is_false_right_after_creation()
    {
        var monitor = new InactivityMonitor(_time, Timeout);

        Assert.False(monitor.IsIdle);
    }

    [Fact]
    public void IsIdle_is_false_just_before_the_timeout()
    {
        var monitor = new InactivityMonitor(_time, Timeout);

        _time.Advance(Timeout - TimeSpan.FromTicks(1));

        Assert.False(monitor.IsIdle);
    }

    [Fact]
    public void IsIdle_is_true_exactly_at_the_timeout()
    {
        var monitor = new InactivityMonitor(_time, Timeout);

        _time.Advance(Timeout);

        Assert.True(monitor.IsIdle);
    }

    [Fact]
    public void RecordActivity_restarts_the_countdown()
    {
        var monitor = new InactivityMonitor(_time, Timeout);
        _time.Advance(Timeout - TimeSpan.FromSeconds(1));

        monitor.RecordActivity();
        _time.Advance(Timeout - TimeSpan.FromSeconds(1));

        Assert.False(monitor.IsIdle);
        _time.Advance(TimeSpan.FromSeconds(1));
        Assert.True(monitor.IsIdle);
    }

    [Fact]
    public void RecordActivity_makes_an_idle_monitor_active_again()
    {
        var monitor = new InactivityMonitor(_time, Timeout);
        _time.Advance(Timeout * 2);
        Assert.True(monitor.IsIdle);

        monitor.RecordActivity();

        Assert.False(monitor.IsIdle);
    }

    [Fact]
    public void Timeout_returns_the_configured_value()
    {
        Assert.Equal(Timeout, new InactivityMonitor(_time, Timeout).Timeout);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void Constructor_rejects_a_non_positive_timeout(int seconds)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new InactivityMonitor(_time, TimeSpan.FromSeconds(seconds)));
    }

    [Fact]
    public void Constructor_rejects_a_null_time_provider()
    {
        Assert.Throws<ArgumentNullException>(() => new InactivityMonitor(null!, Timeout));
    }
}
