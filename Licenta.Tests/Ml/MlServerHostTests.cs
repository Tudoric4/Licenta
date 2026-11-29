using Licenta.Core.Ml;
using Licenta.Tests.Fakes;
using Microsoft.Extensions.Options;

namespace Licenta.Tests.Ml;

/// <summary>
/// Life cycle of the ML server (docs/plan.md, step 3), against a fake launcher and a clock moved
/// by hand. Launch, stop and restart run on the thread pool inside the host, so every assertion
/// about them waits through <see cref="WaitUntilAsync"/> or the task that carries the result.
/// </summary>
public sealed class MlServerHostTests : IAsyncLifetime, IDisposable
{
    private const int IdleMinutes = 10;
    private static readonly TimeSpan Idle = TimeSpan.FromMinutes(IdleMinutes);
    private static readonly TimeSpan Tick = TimeSpan.FromTicks(1);
    private static readonly TimeSpan Ceiling = TimeSpan.FromSeconds(10);

    private readonly FakeMlServerLauncher _launcher = new();
    private readonly ManualTimeProvider _time = new();
    private readonly ListLoggerProvider _logs = new();
    private readonly List<MlServerHost> _hosts = [];

    public Task InitializeAsync() => Task.CompletedTask;

    async Task IAsyncLifetime.DisposeAsync()
    {
        foreach (var host in _hosts)
        {
            await host.DisposeAsync().AsTask().WaitAsync(Ceiling);
        }
    }

    public void Dispose() => _logs.Dispose();

    private MlServerHost CreateHost(TimeProvider? time = null)
    {
        var host = new MlServerHost(
            _launcher,
            Options.Create(new MlOptions { IdleShutdownMinutes = IdleMinutes }),
            time ?? _time,
            _logs.CreateLogger<MlServerHost>());
        _hosts.Add(host);
        return host;
    }

    /// <summary>Polls until the condition holds; fails after 10 s. Only for work the host runs on the thread pool.</summary>
    private static async Task WaitUntilAsync(Func<bool> condition, string what = "condition")
    {
        var deadline = DateTime.UtcNow + Ceiling;
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                Assert.Fail($"Timed out waiting for: {what}.");
            }

            await Task.Delay(2);
        }
    }

    private static Task<T> Within<T>(Task<T> task) => task.WaitAsync(Ceiling);

    private static Task Within(Task task) => task.WaitAsync(Ceiling);

    private static List<MlServerState> RecordStates(MlServerHost host)
    {
        var states = new List<MlServerState>();
        host.StatusChanged += (_, _) =>
        {
            lock (states)
            {
                states.Add(host.Status.State);
            }
        };
        return states;
    }

    private static MlServerState[] Snapshot(List<MlServerState> states)
    {
        lock (states)
        {
            return [.. states];
        }
    }

    private async Task<FakeMlServerProcess> StartRunningAsync(MlServerHost host)
    {
        using (await Within(host.AcquireAsync()))
        {
        }

        return _launcher.Processes[^1];
    }

    private static async Task<MlServerException> AssertMlErrorAsync(MlErrorKind kind, Task task)
    {
        var error = await Assert.ThrowsAsync<MlServerException>(() => Within(task));
        Assert.Equal(kind, error.Kind);
        return error;
    }

    // 1. Initial state.

    [Fact]
    public void A_new_host_is_stopped_and_launches_nothing()
    {
        var host = CreateHost();

        _time.Advance(TimeSpan.FromHours(5));

        Assert.Equal(new MlServerStatus(MlServerState.Stopped), host.Status);
        Assert.Equal(0, _launcher.LaunchCount);
        Assert.Equal(0, host.LeaseCount);
    }

    // 2. Start on demand.

    [Fact]
    public async Task Acquire_starts_the_server_through_Starting_to_Running_and_exposes_its_connection()
    {
        _launcher.AutoComplete = false;
        var host = CreateHost();
        var states = RecordStates(host);

        var acquire = host.AcquireAsync();
        await _launcher.WaitForLaunchesAsync(1);

        Assert.Equal(new MlServerStatus(MlServerState.Starting), host.Status);
        Assert.False(acquire.IsCompleted);

        var process = _launcher.Launches[0].Complete(1);
        using var lease = await Within(acquire);

        Assert.Same(process.Connection, lease.Connection);
        Assert.Equal(new MlServerStatus(MlServerState.Running), host.Status);
        Assert.Equal([MlServerState.Starting, MlServerState.Running], Snapshot(states));
        Assert.Equal(1, host.LeaseCount);
    }

    // 3. Concurrent callers during a launch.

    [Fact]
    public async Task Many_callers_arriving_while_the_server_starts_share_one_launch()
    {
        const int Callers = 32;
        _launcher.AutoComplete = false;
        var host = CreateHost();

        var acquires = Enumerable.Range(0, Callers).Select(_ => Task.Run(() => host.AcquireAsync())).ToArray();
        await WaitUntilAsync(() => host.LeaseCount == Callers, "every caller holds a lease");

        Assert.Equal(1, _launcher.LaunchCount);
        Assert.All(acquires, a => Assert.False(a.IsCompleted));

        var process = _launcher.Launches[0].Complete(1);
        var leases = await Within(Task.WhenAll(acquires));

        Assert.Equal(1, _launcher.LaunchCount);
        Assert.All(leases, l => Assert.Same(process.Connection, l.Connection));
        Assert.Equal(MlServerState.Running, host.Status.State);

        foreach (var lease in leases)
        {
            lease.Dispose();
        }

        Assert.Equal(0, host.LeaseCount);
    }

    // 4. Running server is reused.

    [Fact]
    public async Task Acquire_while_running_does_not_launch_again()
    {
        var host = CreateHost();
        using var first = await Within(host.AcquireAsync());

        using var second = await Within(host.AcquireAsync());
        using var third = await Within(host.AcquireAsync());

        Assert.Equal(1, _launcher.LaunchCount);
        Assert.Same(first.Connection, second.Connection);
        Assert.Same(first.Connection, third.Connection);
        Assert.Equal(3, host.LeaseCount);
    }

    // 5. Idle timer.

    [Fact]
    public async Task Idle_timer_does_not_run_while_a_lease_is_held()
    {
        var time = new RecordingTimeProvider();
        var host = CreateHost(time);
        using var lease = await Within(host.AcquireAsync());
        var process = _launcher.Processes[0];

        // Not merely harmless when it fires: no countdown exists at all.
        Assert.Equal(0, time.ActiveTimers);

        time.Inner.Advance(TimeSpan.FromDays(30));

        Assert.Equal(0, time.ActiveTimers);
        Assert.Equal(MlServerState.Running, host.Status.State);
        Assert.Empty(process.StopCalls);
        Assert.False(process.Disposed);
    }

    [Fact]
    public async Task Idle_timer_starts_only_with_the_last_release_and_stops_the_server_exactly_on_time()
    {
        var time = new RecordingTimeProvider();
        var host = CreateHost(time);
        var first = await Within(host.AcquireAsync());
        var second = await Within(host.AcquireAsync());
        var process = _launcher.Processes[0];

        first.Dispose();
        Assert.Equal(0, time.ActiveTimers);
        time.Inner.Advance(Idle * 3);
        Assert.Equal(MlServerState.Running, host.Status.State);

        second.Dispose();
        Assert.Equal(1, time.ActiveTimers);
        time.Inner.Advance(Idle - Tick);
        Assert.Equal(MlServerState.Running, host.Status.State);
        Assert.Empty(process.StopCalls);

        time.Inner.Advance(Tick);
        Assert.True(host.Status.State is MlServerState.Stopping or MlServerState.Stopped, $"State {host.Status.State} at the deadline.");

        await WaitUntilAsync(() => host.Status.State == MlServerState.Stopped, "idle stop finished");
        Assert.Equal([MlServerHost.IdleStopGracePeriod], process.StopCalls);
        Assert.True(process.Disposed);
        Assert.Equal(1, _launcher.LaunchCount);
    }

    // 6. A new lease cancels the countdown.

    [Fact]
    public async Task A_lease_taken_before_the_idle_time_cancels_the_countdown_and_the_next_release_starts_from_zero()
    {
        var host = CreateHost();
        var process = await StartRunningAsync(host);

        _time.Advance(Idle - TimeSpan.FromMinutes(1));
        var lease = await Within(host.AcquireAsync());
        _time.Advance(TimeSpan.FromMinutes(5));
        lease.Dispose();

        // Well past the deadline of the first countdown, short of the second.
        _time.Advance(Idle - Tick);
        Assert.Equal(MlServerState.Running, host.Status.State);
        Assert.Empty(process.StopCalls);

        _time.Advance(Tick);
        await WaitUntilAsync(() => host.Status.State == MlServerState.Stopped, "idle stop finished");
        Assert.Single(process.StopCalls);
        Assert.Equal(1, _launcher.LaunchCount);
    }

    // 7. Double dispose of a lease.

    [Fact]
    public async Task Disposing_a_lease_twice_releases_it_once()
    {
        var host = CreateHost();
        var first = await Within(host.AcquireAsync());
        using var second = await Within(host.AcquireAsync());

        first.Dispose();
        first.Dispose();

        Assert.Equal(1, host.LeaseCount);

        // The second lease still holds the server: no countdown was armed by the extra dispose.
        _time.Advance(Idle * 10);
        Assert.Equal(MlServerState.Running, host.Status.State);
        Assert.Empty(_launcher.Processes[0].StopCalls);
    }

    [Fact]
    public async Task Disposing_the_last_lease_twice_does_not_make_the_count_negative()
    {
        var host = CreateHost();
        var lease = await Within(host.AcquireAsync());

        lease.Dispose();
        lease.Dispose();

        Assert.Equal(0, host.LeaseCount);

        // A new lease must keep the server running: with a negative count it would not.
        using var again = await Within(host.AcquireAsync());
        Assert.Equal(1, host.LeaseCount);
        _time.Advance(Idle * 3);
        Assert.Equal(MlServerState.Running, host.Status.State);
    }

    // 8. Prestart.

    [Fact]
    public async Task Prestart_starts_the_server_without_a_lease_and_it_stops_after_the_idle_time()
    {
        var host = CreateHost();

        host.Prestart();
        await WaitUntilAsync(() => host.Status.State == MlServerState.Running, "running");

        Assert.Equal(0, host.LeaseCount);
        Assert.Equal(1, _launcher.LaunchCount);

        _time.Advance(Idle - Tick);
        Assert.Equal(MlServerState.Running, host.Status.State);

        _time.Advance(Tick);
        await WaitUntilAsync(() => host.Status.State == MlServerState.Stopped, "idle stop finished");
        Assert.Equal([MlServerHost.IdleStopGracePeriod], _launcher.Processes[0].StopCalls);
        Assert.True(_launcher.Processes[0].Disposed);
    }

    [Fact]
    public async Task Prestart_never_throws_when_the_launch_fails()
    {
        var host = CreateHost();

        _launcher.Failure = new InvalidOperationException("boom");
        host.Prestart();
        await WaitUntilAsync(() => host.Status.State == MlServerState.Faulted, "faulted");
        Assert.Equal(MlErrorKind.StartFailed, host.Status.Error);

        _launcher.Failure = new MlServerException(MlErrorKind.NotInstalled);
        host.Prestart();
        await WaitUntilAsync(() => host.Status.Error == MlErrorKind.NotInstalled, "not installed");

        // Up to and beyond the restart limit: still no exception from Prestart.
        _launcher.Failure = new MlServerException(MlErrorKind.StartFailed);
        for (int i = 0; i < MlServerHost.MaxFailuresInWindow + 2; i++)
        {
            int before = _launcher.LaunchCount;
            host.Prestart();
            await WaitUntilAsync(
                () => host.Status.State == MlServerState.Faulted && (_launcher.LaunchCount > before || host.Status.Error == MlErrorKind.RestartLimit),
                "attempt settled");
        }

        Assert.Equal(new MlServerStatus(MlServerState.Faulted, MlErrorKind.RestartLimit), host.Status);
        Assert.Equal(0, host.LeaseCount);
    }

    [Fact]
    public async Task Prestart_while_running_without_leases_restarts_the_idle_countdown()
    {
        var host = CreateHost();
        host.Prestart();
        await WaitUntilAsync(() => host.Status.State == MlServerState.Running, "running");

        _time.Advance(Idle - TimeSpan.FromMinutes(1));
        host.Prestart();

        _time.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(MlServerState.Running, host.Status.State);

        _time.Advance(Idle - TimeSpan.FromMinutes(1) - Tick);
        Assert.Equal(MlServerState.Running, host.Status.State);

        _time.Advance(Tick);
        await WaitUntilAsync(() => host.Status.State == MlServerState.Stopped, "idle stop finished");
        Assert.Equal(1, _launcher.LaunchCount);
    }

    [Fact]
    public async Task Prestart_while_running_with_a_lease_changes_nothing()
    {
        var host = CreateHost();
        using var lease = await Within(host.AcquireAsync());
        var states = RecordStates(host);

        host.Prestart();
        _time.Advance(Idle * 3);

        Assert.Equal(MlServerState.Running, host.Status.State);
        Assert.Equal(1, _launcher.LaunchCount);
        Assert.Equal(1, host.LeaseCount);
        Assert.Empty(_launcher.Processes[0].StopCalls);
        Assert.Empty(Snapshot(states));
    }

    // 9. Stop versus a new request.

    [Fact]
    public async Task A_request_during_an_idle_stop_waits_for_it_and_gets_a_new_process()
    {
        var host = CreateHost();
        var old = await StartRunningAsync(host);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        old.StopGate = gate;

        _time.Advance(Idle);
        Assert.Equal(MlServerState.Stopping, host.Status.State);
        await WaitUntilAsync(() => old.StopCalls.Count == 1, "stop requested");
        var states = RecordStates(host);

        var acquire = host.AcquireAsync();

        // The stop cannot finish until the gate opens, so neither can the request.
        Assert.False(acquire.IsCompleted);
        Assert.Equal(1, _launcher.LaunchCount);
        Assert.Equal(MlServerState.Stopping, host.Status.State);

        gate.SetResult();
        using var lease = await Within(acquire);

        Assert.Equal(2, _launcher.LaunchCount);
        var fresh = _launcher.Processes[1];
        Assert.Same(fresh.Connection, lease.Connection);
        Assert.NotEqual(old.Connection.BaseAddress, lease.Connection.BaseAddress);
        Assert.Equal([MlServerHost.IdleStopGracePeriod], old.StopCalls);
        Assert.True(old.Disposed);
        Assert.Equal(MlServerState.Running, host.Status.State);
        Assert.Equal([MlServerState.Starting, MlServerState.Running], Snapshot(states));
        Assert.Equal(0, _launcher.MaxAliveAtLaunch);
    }

    [Fact]
    public async Task Two_requests_during_an_idle_stop_share_one_new_launch()
    {
        var host = CreateHost();
        var old = await StartRunningAsync(host);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        old.StopGate = gate;

        _time.Advance(Idle);
        Assert.Equal(MlServerState.Stopping, host.Status.State);

        var first = host.AcquireAsync();
        var second = Task.Run(() => host.AcquireAsync());
        await WaitUntilAsync(() => host.LeaseCount == 2, "both requests hold a lease");

        gate.SetResult();
        using var a = await Within(first);
        using var b = await Within(second);

        Assert.Equal(2, _launcher.LaunchCount);
        Assert.Same(a.Connection, b.Connection);
        Assert.Same(_launcher.Processes[1].Connection, a.Connection);
        Assert.Equal(0, _launcher.MaxAliveAtLaunch);
    }

    // 10. Crashes.

    [Fact]
    public async Task A_crash_while_a_lease_is_held_restarts_the_server()
    {
        var host = CreateHost();
        using var lease = await Within(host.AcquireAsync());
        var crashed = _launcher.Processes[0];

        crashed.Exit();
        await WaitUntilAsync(() => _launcher.Processes.Count == 2 && host.Status.State == MlServerState.Running, "restarted");

        using var after = await Within(host.AcquireAsync());
        Assert.Equal(2, _launcher.LaunchCount);
        Assert.Same(_launcher.Processes[1].Connection, after.Connection);
        Assert.NotSame(crashed.Connection, after.Connection);
        Assert.Same(crashed.Connection, lease.Connection);
        await WaitUntilAsync(() => crashed.Disposed, "crashed process disposed");
        Assert.Empty(crashed.StopCalls);
    }

    [Fact]
    public async Task A_crash_without_a_lease_leaves_the_server_stopped_and_a_later_acquire_starts_it()
    {
        var time = new RecordingTimeProvider();
        var host = CreateHost(time);
        var crashed = await StartRunningAsync(host);
        Assert.Equal(1, time.ActiveTimers);

        crashed.Exit();
        await WaitUntilAsync(() => crashed.Disposed, "crash handled");

        Assert.Equal(new MlServerStatus(MlServerState.Stopped), host.Status);
        Assert.Equal(1, _launcher.LaunchCount);

        // The countdown of the dead process is gone too.
        Assert.Equal(0, time.ActiveTimers);
        time.Inner.Advance(Idle * 2);
        Assert.Equal(1, _launcher.LaunchCount);
        Assert.Empty(crashed.StopCalls);

        using var lease = await Within(host.AcquireAsync());
        Assert.Equal(2, _launcher.LaunchCount);
        Assert.Same(_launcher.Processes[1].Connection, lease.Connection);
        Assert.Equal(MlServerState.Running, host.Status.State);
    }

    // 11. Restart limit.

    [Fact]
    public async Task Repeated_crashes_with_a_lease_hit_the_restart_limit_and_stop_restarting()
    {
        var host = CreateHost();
        using var lease = await Within(host.AcquireAsync());

        for (int crash = 1; crash < MlServerHost.MaxFailuresInWindow; crash++)
        {
            _launcher.Processes[^1].Exit();
            await WaitUntilAsync(() => _launcher.Processes.Count == crash + 1 && host.Status.State == MlServerState.Running, $"restart {crash}");
        }

        var last = _launcher.Processes[^1];
        last.Exit();
        await WaitUntilAsync(() => host.Status.State == MlServerState.Faulted, "faulted");

        Assert.Equal(MlErrorKind.RestartLimit, host.Status.Error);
        Assert.Equal(MlServerHost.MaxFailuresInWindow, _launcher.LaunchCount);
        await WaitUntilAsync(() => last.Disposed, "last crash handled");

        await AssertMlErrorAsync(MlErrorKind.RestartLimit, host.AcquireAsync());
        Assert.Equal(MlServerHost.MaxFailuresInWindow, _launcher.LaunchCount);
        Assert.Equal(1, host.LeaseCount);

        _time.Advance(MlServerHost.FailureWindow);
        using var again = await Within(host.AcquireAsync());
        Assert.Equal(MlServerHost.MaxFailuresInWindow + 1, _launcher.LaunchCount);
        Assert.Equal(MlServerState.Running, host.Status.State);
    }

    [Fact]
    public async Task Repeated_failed_starts_hit_the_restart_limit_until_the_window_passes()
    {
        var host = CreateHost();
        _launcher.Failure = new MlServerException(MlErrorKind.StartFailed);

        for (int i = 0; i < MlServerHost.MaxFailuresInWindow; i++)
        {
            await AssertMlErrorAsync(MlErrorKind.StartFailed, host.AcquireAsync());
        }

        Assert.Equal(MlServerHost.MaxFailuresInWindow, _launcher.LaunchCount);
        _launcher.Failure = null;

        await AssertMlErrorAsync(MlErrorKind.RestartLimit, host.AcquireAsync());
        Assert.Equal(new MlServerStatus(MlServerState.Faulted, MlErrorKind.RestartLimit), host.Status);
        Assert.Equal(MlServerHost.MaxFailuresInWindow, _launcher.LaunchCount);
        Assert.Equal(0, host.LeaseCount);

        _time.Advance(MlServerHost.FailureWindow - Tick);
        await AssertMlErrorAsync(MlErrorKind.RestartLimit, host.AcquireAsync());
        Assert.Equal(MlServerHost.MaxFailuresInWindow, _launcher.LaunchCount);

        _time.Advance(Tick);
        using var lease = await Within(host.AcquireAsync());
        Assert.Equal(MlServerHost.MaxFailuresInWindow + 1, _launcher.LaunchCount);
        Assert.Equal(MlServerState.Running, host.Status.State);
    }

    [Fact]
    public async Task Failed_starts_and_a_crash_count_together_and_the_crash_that_hits_the_limit_does_not_restart()
    {
        var host = CreateHost();
        _launcher.Failure = new MlServerException(MlErrorKind.StartFailed);
        for (int i = 0; i < MlServerHost.MaxFailuresInWindow - 1; i++)
        {
            await AssertMlErrorAsync(MlErrorKind.StartFailed, host.AcquireAsync());
        }

        _launcher.Failure = null;
        using var lease = await Within(host.AcquireAsync());
        var process = _launcher.Processes[0];
        int launches = _launcher.LaunchCount;

        process.Exit();
        await WaitUntilAsync(() => process.Disposed, "crash handled");

        Assert.Equal(new MlServerStatus(MlServerState.Faulted, MlErrorKind.RestartLimit), host.Status);
        Assert.Equal(launches, _launcher.LaunchCount);
    }

    // 12. Failed starts.

    [Fact]
    public async Task A_failed_start_fails_every_waiter_releases_their_leases_and_a_later_acquire_retries()
    {
        _launcher.AutoComplete = false;
        var host = CreateHost();
        var states = RecordStates(host);

        var waiters = Enumerable.Range(0, 3).Select(_ => host.AcquireAsync()).ToArray();
        await _launcher.WaitForLaunchesAsync(1);
        Assert.Equal(3, host.LeaseCount);

        _launcher.Launches[0].Fail(new MlServerException(MlErrorKind.StartFailed));
        foreach (var waiter in waiters)
        {
            await AssertMlErrorAsync(MlErrorKind.StartFailed, waiter);
        }

        Assert.Equal(new MlServerStatus(MlServerState.Faulted, MlErrorKind.StartFailed), host.Status);
        Assert.Equal(0, host.LeaseCount);
        Assert.Equal(1, _launcher.LaunchCount);
        Assert.Equal([MlServerState.Starting, MlServerState.Faulted], Snapshot(states));

        _launcher.AutoComplete = true;
        using var lease = await Within(host.AcquireAsync());
        Assert.Equal(2, _launcher.LaunchCount);
        Assert.Equal(MlServerState.Running, host.Status.State);
    }

    [Fact]
    public async Task An_unexpected_launcher_exception_is_reported_as_StartFailed()
    {
        var host = CreateHost();
        var cause = new InvalidOperationException("unexpected");
        _launcher.Failure = cause;

        var error = await AssertMlErrorAsync(MlErrorKind.StartFailed, host.AcquireAsync());

        Assert.Same(cause, error.InnerException);
        Assert.Equal(new MlServerStatus(MlServerState.Faulted, MlErrorKind.StartFailed), host.Status);
        Assert.Equal(0, host.LeaseCount);
    }

    [Fact]
    public async Task NotInstalled_is_reported_and_does_not_count_toward_the_restart_limit()
    {
        var host = CreateHost();
        _launcher.Failure = new MlServerException(MlErrorKind.NotInstalled);
        int attempts = (MlServerHost.MaxFailuresInWindow * 2) + 1;

        for (int i = 0; i < attempts; i++)
        {
            await AssertMlErrorAsync(MlErrorKind.NotInstalled, host.AcquireAsync());
        }

        Assert.Equal(new MlServerStatus(MlServerState.Faulted, MlErrorKind.NotInstalled), host.Status);
        Assert.Equal(attempts, _launcher.LaunchCount);

        _launcher.Failure = null;
        using var lease = await Within(host.AcquireAsync());
        Assert.Equal(attempts + 1, _launcher.LaunchCount);
        Assert.Equal(MlServerState.Running, host.Status.State);
    }

    // 13. Cancellation of a waiter.

    [Fact]
    public async Task Cancelling_one_waiter_does_not_abort_the_launch_for_the_others()
    {
        _launcher.AutoComplete = false;
        var host = CreateHost();
        using var cts = new CancellationTokenSource();

        var cancelled = host.AcquireAsync(cts.Token);
        var other = host.AcquireAsync();
        await _launcher.WaitForLaunchesAsync(1);

        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Within(cancelled));

        Assert.Equal(1, host.LeaseCount);
        Assert.False(_launcher.Launches[0].CancellationToken.IsCancellationRequested);
        Assert.Equal(MlServerState.Starting, host.Status.State);

        var process = _launcher.Launches[0].Complete(1);
        using var lease = await Within(other);
        Assert.Same(process.Connection, lease.Connection);
        Assert.Equal(1, _launcher.LaunchCount);
        Assert.Equal(1, host.LeaseCount);
    }

    [Fact]
    public async Task Cancelling_the_only_waiter_lets_the_server_start_and_then_stop_when_idle()
    {
        _launcher.AutoComplete = false;
        var host = CreateHost();
        using var cts = new CancellationTokenSource();

        var cancelled = host.AcquireAsync(cts.Token);
        await _launcher.WaitForLaunchesAsync(1);
        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Within(cancelled));
        Assert.Equal(0, host.LeaseCount);

        var process = _launcher.Launches[0].Complete(1);
        await WaitUntilAsync(() => host.Status.State == MlServerState.Running, "running");

        _time.Advance(Idle - Tick);
        Assert.Equal(MlServerState.Running, host.Status.State);
        _time.Advance(Tick);
        await WaitUntilAsync(() => host.Status.State == MlServerState.Stopped, "idle stop finished");
        Assert.Equal([MlServerHost.IdleStopGracePeriod], process.StopCalls);
        Assert.True(process.Disposed);
    }

    [Fact]
    public async Task An_already_cancelled_token_takes_no_lease_and_launches_nothing()
    {
        var host = CreateHost();
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => host.AcquireAsync(cts.Token));

        Assert.Equal(0, host.LeaseCount);
        Assert.Equal(0, _launcher.LaunchCount);
    }

    // 14. Shutdown.

    public enum ShutdownMode
    {
        ShutdownAsync,
        DisposeAsync,
        Dispose,
    }

    [Theory]
    [InlineData(ShutdownMode.ShutdownAsync)]
    [InlineData(ShutdownMode.DisposeAsync)]
    [InlineData(ShutdownMode.Dispose)]
    public async Task Shutdown_stops_a_running_process_and_closes_the_host(ShutdownMode mode)
    {
        var host = CreateHost();
        using var lease = await Within(host.AcquireAsync());
        var process = _launcher.Processes[0];

        switch (mode)
        {
            case ShutdownMode.ShutdownAsync:
                await Within(host.ShutdownAsync());
                break;
            case ShutdownMode.DisposeAsync:
                await Within(host.DisposeAsync().AsTask());
                break;
            default:
                await Within(Task.Run(host.Dispose));
                break;
        }

        Assert.Equal([MlServerHost.ExitStopGracePeriod], process.StopCalls);
        Assert.True(process.Disposed);
        Assert.Equal(new MlServerStatus(MlServerState.Stopped), host.Status);

        await AssertMlErrorAsync(MlErrorKind.HostStopped, host.AcquireAsync());
        host.Prestart();
        Assert.Equal(1, _launcher.LaunchCount);
        Assert.Equal(new MlServerStatus(MlServerState.Stopped), host.Status);
    }

    [Fact]
    public async Task Shutdown_twice_is_harmless()
    {
        var host = CreateHost();
        var process = await StartRunningAsync(host);

        await Within(host.ShutdownAsync());
        await Within(host.ShutdownAsync());
        await Within(host.DisposeAsync().AsTask());

        Assert.Single(process.StopCalls);
        Assert.Equal(MlServerState.Stopped, host.Status.State);
    }

    [Fact]
    public async Task Shutdown_of_a_stopped_host_launches_nothing_and_closes_it()
    {
        var host = CreateHost();

        await Within(host.ShutdownAsync());

        host.Prestart();
        await AssertMlErrorAsync(MlErrorKind.HostStopped, host.AcquireAsync());
        Assert.Equal(0, _launcher.LaunchCount);
    }

    [Fact]
    public async Task Shutdown_during_a_launch_cancels_it_and_a_process_that_arrives_late_never_becomes_current()
    {
        _launcher.AutoComplete = false;
        _launcher.IgnoreCancellation = true;
        var host = CreateHost();
        var acquire = host.AcquireAsync();
        await _launcher.WaitForLaunchesAsync(1);
        var launch = _launcher.Launches[0];
        var states = RecordStates(host);

        var shutdown = host.ShutdownAsync();
        await WaitUntilAsync(() => launch.CancellationToken.IsCancellationRequested, "launch token cancelled");

        // The shutdown waits for the launch, which only completes when the test says so.
        Assert.False(shutdown.IsCompleted);
        Assert.Equal(MlServerState.Stopped, host.Status.State);

        var late = launch.Complete(1);
        await Within(shutdown);

        Assert.Equal([TimeSpan.Zero], late.StopCalls);
        Assert.True(late.Disposed);
        Assert.Equal(new MlServerStatus(MlServerState.Stopped), host.Status);
        Assert.DoesNotContain(MlServerState.Running, Snapshot(states));
        await AssertMlErrorAsync(MlErrorKind.HostStopped, acquire);
        Assert.Equal(0, host.LeaseCount);
        Assert.Equal(1, _launcher.LaunchCount);
    }

    [Fact]
    public async Task Shutdown_during_a_launch_that_honours_cancellation_fails_the_waiter_with_HostStopped()
    {
        _launcher.AutoComplete = false;
        var host = CreateHost();
        var acquire = host.AcquireAsync();
        await _launcher.WaitForLaunchesAsync(1);

        await Within(host.ShutdownAsync());

        Assert.True(_launcher.Launches[0].CancellationToken.IsCancellationRequested);
        await AssertMlErrorAsync(MlErrorKind.HostStopped, acquire);
        Assert.Equal(new MlServerStatus(MlServerState.Stopped), host.Status);
        Assert.Equal(0, host.LeaseCount);
    }

    [Fact]
    public async Task Shutdown_during_an_idle_stop_waits_for_it()
    {
        var host = CreateHost();
        var process = await StartRunningAsync(host);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        process.StopGate = gate;

        _time.Advance(Idle);
        Assert.Equal(MlServerState.Stopping, host.Status.State);
        await WaitUntilAsync(() => process.StopCalls.Count == 1, "stop requested");

        var shutdown = host.ShutdownAsync();
        Assert.False(shutdown.IsCompleted);

        gate.SetResult();
        await Within(shutdown);

        Assert.True(process.Disposed);
        Assert.Equal([MlServerHost.IdleStopGracePeriod], process.StopCalls);
        Assert.Equal(new MlServerStatus(MlServerState.Stopped), host.Status);
        Assert.Equal(1, _launcher.LaunchCount);
    }

    [Fact]
    public async Task Shutdown_during_an_idle_stop_with_a_request_waiting_fails_the_request_and_launches_nothing()
    {
        var host = CreateHost();
        var process = await StartRunningAsync(host);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        process.StopGate = gate;
        _time.Advance(Idle);
        var acquire = host.AcquireAsync();

        var shutdown = host.ShutdownAsync();
        gate.SetResult();
        await Within(shutdown);

        await AssertMlErrorAsync(MlErrorKind.HostStopped, acquire);
        Assert.Equal(1, _launcher.LaunchCount);
        Assert.Equal(0, host.LeaseCount);
        Assert.Equal(MlServerState.Stopped, host.Status.State);
    }

    [Fact]
    public async Task The_idle_timer_never_fires_after_shutdown()
    {
        var time = new RecordingTimeProvider();
        var host = CreateHost(time);
        var process = await StartRunningAsync(host);
        Assert.NotEmpty(time.Callbacks);

        await Within(host.ShutdownAsync());
        time.Inner.Advance(Idle * 5);
        time.InvokeAll();

        Assert.Equal([MlServerHost.ExitStopGracePeriod], process.StopCalls);
        Assert.Equal(new MlServerStatus(MlServerState.Stopped), host.Status);
        Assert.Equal(1, _launcher.LaunchCount);
    }

    // 15. Listener failure.

    [Fact]
    public async Task A_throwing_StatusChanged_handler_does_not_break_the_host()
    {
        var host = CreateHost();
        int calls = 0;
        host.StatusChanged += (_, _) =>
        {
            Interlocked.Increment(ref calls);
            throw new InvalidOperationException("listener bug");
        };

        using (var lease = await Within(host.AcquireAsync()))
        {
            Assert.Equal(MlServerState.Running, host.Status.State);
        }

        _time.Advance(Idle);
        await WaitUntilAsync(() => host.Status.State == MlServerState.Stopped, "idle stop finished");

        using var again = await Within(host.AcquireAsync());
        Assert.Equal(2, _launcher.LaunchCount);
        Assert.Equal(MlServerState.Running, host.Status.State);
        Assert.True(Volatile.Read(ref calls) >= 5);
        Assert.Contains("listener bug", _logs.AllText, StringComparison.Ordinal);
    }

    // 16. Late timer callback.

    [Fact]
    public async Task A_late_idle_timer_callback_does_not_stop_a_server_that_was_needed_again()
    {
        var time = new RecordingTimeProvider();
        var host = CreateHost(time);
        var process = await StartRunningAsync(host);
        var stale = time.Callbacks[^1];

        // The old countdown is cancelled by a lease taken just before its deadline.
        time.Inner.Advance(Idle - TimeSpan.FromMinutes(1));
        var lease = await Within(host.AcquireAsync());

        // Fired as if it had been queued just before the cancellation, while the lease is held...
        stale.Invoke();
        Assert.Equal(MlServerState.Running, host.Status.State);

        // ...and after the release armed a new countdown, at the old deadline.
        lease.Dispose();
        time.Inner.Advance(TimeSpan.FromMinutes(1));
        stale.Invoke();

        Assert.Equal(MlServerState.Running, host.Status.State);
        Assert.Empty(process.StopCalls);

        // The current countdown still works.
        time.Inner.Advance(Idle - TimeSpan.FromMinutes(1));
        await WaitUntilAsync(() => host.Status.State == MlServerState.Stopped, "idle stop finished");
        Assert.Single(process.StopCalls);
    }

    // 17. Stress.

    [Fact]
    public async Task Random_concurrent_use_never_runs_two_processes_at_once_and_ends_stopped()
    {
        const int Workers = 6;
        const int Iterations = 200;
        var host = CreateHost();
        int maxAliveSampled = 0;

        var workers = Enumerable.Range(0, Workers).Select(w => Task.Run(async () =>
        {
            var random = new Random(4242 + w);
            var held = new List<IMlServerLease>();
            for (int i = 0; i < Iterations; i++)
            {
                switch (random.Next(5))
                {
                    case 0:
                    case 1:
                        held.Add(await host.AcquireAsync());
                        break;
                    case 2:
                    case 3:
                        if (held.Count > 0)
                        {
                            int k = random.Next(held.Count);
                            held[k].Dispose();
                            held.RemoveAt(k);
                        }

                        break;
                    default:
                        host.Prestart();
                        break;
                }

                if (random.Next(4) == 0)
                {
                    await Task.Yield();
                }
            }

            foreach (var lease in held)
            {
                lease.Dispose();
            }
        })).ToArray();

        // The clock moves while the workers run, so idle stops race with new requests.
        var all = Task.WhenAll(workers);
        var deadline = DateTime.UtcNow + Ceiling;
        while (!all.IsCompleted && DateTime.UtcNow < deadline)
        {
            _time.Advance(Idle);
            maxAliveSampled = Math.Max(maxAliveSampled, _launcher.Processes.Count(p => !p.HasExited));
            await Task.Delay(1);
        }

        await Within(all);
        Assert.Equal(0, host.LeaseCount);

        // Let every pending start finish and the last countdown expire.
        var end = DateTime.UtcNow + Ceiling;
        while (!(host.Status.State == MlServerState.Stopped && _launcher.Processes.Count == _launcher.LaunchCount && _launcher.Processes.All(p => p.Disposed)))
        {
            Assert.True(DateTime.UtcNow < end, $"Did not settle; state {host.Status.State}.");
            if (host.Status.State == MlServerState.Running)
            {
                _time.Advance(Idle);
            }

            await Task.Delay(2);
        }

        Assert.True(_launcher.LaunchCount >= 1);
        Assert.Equal(0, _launcher.MaxAliveAtLaunch);
        Assert.True(maxAliveSampled <= 1, $"{maxAliveSampled} processes alive at a sampled point.");
        Assert.All(_launcher.Processes, p =>
        {
            Assert.True(p.HasExited);
            Assert.True(p.Disposed);
            Assert.Equal([MlServerHost.IdleStopGracePeriod], p.StopCalls);
        });
        Assert.Equal(0, host.LeaseCount);
        Assert.Equal(new MlServerStatus(MlServerState.Stopped), host.Status);
    }

    /// <summary>
    /// A <see cref="ManualTimeProvider"/> that also remembers every timer callback, so a test can
    /// run one after its timer was cancelled, as a real timer callback already queued could.
    /// </summary>
    private sealed class RecordingTimeProvider : TimeProvider
    {
        private readonly List<StaleCallback> _callbacks = [];
        private int _active;

        public ManualTimeProvider Inner { get; } = new();

        /// <summary>Timers created and not disposed yet.</summary>
        public int ActiveTimers => Volatile.Read(ref _active);

        public IReadOnlyList<StaleCallback> Callbacks
        {
            get
            {
                lock (_callbacks)
                {
                    return [.. _callbacks];
                }
            }
        }

        public override long TimestampFrequency => Inner.TimestampFrequency;

        public override long GetTimestamp() => Inner.GetTimestamp();

        public override DateTimeOffset GetUtcNow() => Inner.GetUtcNow();

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            lock (_callbacks)
            {
                _callbacks.Add(new StaleCallback(callback, state));
            }

            Interlocked.Increment(ref _active);
            return new CountedTimer(this, Inner.CreateTimer(callback, state, dueTime, period));
        }

        public void InvokeAll()
        {
            foreach (var callback in Callbacks)
            {
                callback.Invoke();
            }
        }

        private sealed class CountedTimer(RecordingTimeProvider owner, ITimer inner) : ITimer
        {
            private int _disposed;

            public bool Change(TimeSpan dueTime, TimeSpan period) => inner.Change(dueTime, period);

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, 1) == 0)
                {
                    Interlocked.Decrement(ref owner._active);
                }

                inner.Dispose();
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }

    private sealed record StaleCallback(TimerCallback Callback, object? State)
    {
        public void Invoke() => Callback(State);
    }
}
