using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using Licenta.Core.Ml;
using Licenta.Tests.Fakes;

namespace Licenta.Tests.Ml;

/// <summary>Wraps <see cref="ManualTimeProvider"/> and records the timers that were created, so a test knows when a delay is pending.</summary>
internal sealed class CountingTimeProvider(ManualTimeProvider inner) : TimeProvider
{
    private readonly ConcurrentQueue<TimeSpan> _dueTimes = new();

    public int TimerCount => _dueTimes.Count;

    public IReadOnlyList<TimeSpan> DueTimes => [.. _dueTimes];

    public override long TimestampFrequency => inner.TimestampFrequency;

    public override long GetTimestamp() => inner.GetTimestamp();

    public override DateTimeOffset GetUtcNow() => inner.GetUtcNow();

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        ITimer timer = inner.CreateTimer(callback, state, dueTime, period);
        _dueTimes.Enqueue(dueTime);
        return timer;
    }

    public void Advance(TimeSpan by) => inner.Advance(by);
}

/// <summary>Collects reports on the calling thread; <see cref="Progress{T}"/> would post them to the thread pool.</summary>
internal sealed class ListProgress : IProgress<MlJob>
{
    private readonly ConcurrentQueue<MlJob> _reports = new();

    public IReadOnlyList<MlJob> Reports => [.. _reports];

    public void Report(MlJob value) => _reports.Enqueue(value);
}

public sealed class MlClientTests : IDisposable
{
    private const string Id = "5f0c0c7e7a7b4f0c9a1d2e3f4a5b6c7d";
    private const string HealthJson = """{"status":"ok","api_version":1,"server_version":"0.3.0","uptime_seconds":12.4,"torch_loaded":false,"active_job_id":null}""";
    private const string GpuJson = """{"available":false,"reason":"no_device","name":null,"vram_total_mb":null,"vram_free_mb":null,"vram_used_mb":null,"driver_version":null,"cuda_driver_version":null,"temperature_c":null,"utilization_percent":null}""";
    private const string EnvironmentResult = """{"torch_installed":true,"torch_version":"2.15.0+cu130","cuda_available":true,"cuda_version":"13.0","device_name":"GPU","gpu_test_passed":true}""";

    private readonly FakeMlServerHost _host = new();
    private readonly FakeMlHttpHandler _handler = new();
    private readonly ManualTimeProvider _manualTime = new();
    private readonly CountingTimeProvider _time;
    private readonly ListLoggerProvider _logs = new();
    private readonly MlHttpChannel _channel;
    private readonly MlClient _client;

    public MlClientTests()
    {
        _time = new CountingTimeProvider(_manualTime);
        _channel = new MlHttpChannel(_handler, _logs.CreateLogger<MlHttpChannel>());
        _client = new MlClient(_host, _channel, _time, _logs.CreateLogger<MlClient>());
    }

    public void Dispose()
    {
        _channel.Dispose();
        _logs.Dispose();
    }

    private static string JobJson(
        string state = "running",
        string progress = "0.5",
        string stage = "null",
        string id = Id,
        string result = "null",
        string error = "null") =>
        $$"""
        {"id":"{{id}}","kind":"environment_check","state":"{{state}}","progress":{{progress}},"stage":{{stage}},"created_at":"2026-11-30T10:15:00.123Z","started_at":null,"finished_at":null,"result":{{result}},"error":{{error}}}
        """;

    private void Answer(HttpStatusCode status, string body) => _handler.Enqueue(status, body);

    private void AssertNoLeaseLeft() => Assert.Equal(0, _host.ActiveLeases);

    /// <summary>Waits until the client sits in its next poll delay, then lets exactly that much time pass.</summary>
    private async Task PollNowAsync(int timersBefore)
    {
        await TestWait.UntilAsync(() => _time.TimerCount > timersBefore, "the client to wait for its next poll");
        _time.Advance(MlClient.JobPollInterval);
    }

    // ----- single calls

    [Fact]
    public async Task GetHealth_sends_get_health_with_the_hosts_token()
    {
        Answer(HttpStatusCode.OK, HealthJson);

        MlHealth health = await _client.GetHealthAsync();

        Assert.Equal("0.3.0", health.ServerVersion);
        RecordedRequest request = Assert.Single(_handler.Requests);
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal("http://127.0.0.1:50123/health", request.Uri.ToString());
        Assert.Equal("Bearer " + new string('a', 64), request.Authorization);
        Assert.Equal(1, _host.AcquireCalls);
        AssertNoLeaseLeft();
    }

    [Fact]
    public async Task The_connection_of_the_lease_decides_the_address()
    {
        _host.Connection = new MlServerConnection(new Uri("http://127.0.0.1:60001/"), new string('b', 64));
        Answer(HttpStatusCode.OK, HealthJson);

        await _client.GetHealthAsync();

        RecordedRequest request = Assert.Single(_handler.Requests);
        Assert.Equal("http://127.0.0.1:60001/health", request.Uri.ToString());
        Assert.Equal("Bearer " + new string('b', 64), request.Authorization);
    }

    [Fact]
    public async Task GetGpu_sends_get_gpu()
    {
        Answer(HttpStatusCode.OK, GpuJson);

        MlGpuInfo gpu = await _client.GetGpuAsync();

        Assert.False(gpu.Available);
        Assert.Equal("no_device", gpu.Reason);
        RecordedRequest request = Assert.Single(_handler.Requests);
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal("/gpu", request.Uri.AbsolutePath);
        AssertNoLeaseLeft();
    }

    [Fact]
    public async Task StartJob_posts_the_kind_without_params()
    {
        Answer(HttpStatusCode.Accepted, JobJson("queued", "0"));

        MlJob job = await _client.StartJobAsync("environment_check");

        Assert.Equal(MlJobState.Queued, job.State);
        RecordedRequest request = Assert.Single(_handler.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("/jobs", request.Uri.AbsolutePath);
        Assert.Equal("""{"kind":"environment_check"}""", request.Body);
        AssertNoLeaseLeft();
    }

    [Fact]
    public async Task StartJob_posts_the_params_when_given()
    {
        Answer(HttpStatusCode.Accepted, JobJson("queued", "0"));
        using JsonDocument parameters = JsonDocument.Parse("""{"epochs":3}""");

        await _client.StartJobAsync("training", parameters.RootElement);

        Assert.Equal("""{"kind":"training","params":{"epochs":3}}""", Assert.Single(_handler.Requests).Body);
    }

    [Fact]
    public async Task GetJob_sends_get_jobs_id()
    {
        Answer(HttpStatusCode.OK, JobJson());

        MlJob job = await _client.GetJobAsync(Id);

        Assert.Equal(Id, job.Id);
        RecordedRequest request = Assert.Single(_handler.Requests);
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal("/jobs/" + Id, request.Uri.AbsolutePath);
        AssertNoLeaseLeft();
    }

    [Fact]
    public async Task CancelJob_sends_delete_jobs_id()
    {
        Answer(HttpStatusCode.Accepted, JobJson("running"));

        MlJob job = await _client.CancelJobAsync(Id);

        Assert.Equal(Id, job.Id);
        RecordedRequest request = Assert.Single(_handler.Requests);
        Assert.Equal(HttpMethod.Delete, request.Method);
        Assert.Equal("/jobs/" + Id, request.Uri.AbsolutePath);
        AssertNoLeaseLeft();
    }

    [Fact]
    public async Task An_unknown_job_is_a_not_found_exception()
    {
        Answer(HttpStatusCode.NotFound, """{"error":{"code":"job_not_found","message":"x"}}""");

        var ex = await Assert.ThrowsAsync<MlServerException>(() => _client.GetJobAsync(Id));

        Assert.Equal(MlErrorKind.NotFound, ex.Kind);
        AssertNoLeaseLeft();
    }

    [Fact]
    public async Task A_busy_server_is_reported_when_a_job_is_started()
    {
        Answer(HttpStatusCode.Conflict, """{"error":{"code":"gpu_busy","message":"x"}}""");

        var ex = await Assert.ThrowsAsync<MlServerException>(() => _client.StartJobAsync("environment_check"));

        Assert.Equal(MlErrorKind.Busy, ex.Kind);
        AssertNoLeaseLeft();
    }

    [Fact]
    public async Task The_lease_is_released_when_the_request_fails()
    {
        Answer(HttpStatusCode.InternalServerError, """{"error":{"code":"internal_error","message":"x"}}""");
        _handler.EnqueueException(new HttpRequestException("down"));
        _handler.Enqueue(HttpStatusCode.OK, "{ not json");

        await Assert.ThrowsAsync<MlServerException>(() => _client.GetHealthAsync());
        AssertNoLeaseLeft();
        await Assert.ThrowsAsync<MlServerException>(() => _client.GetGpuAsync());
        AssertNoLeaseLeft();
        await Assert.ThrowsAsync<MlServerException>(() => _client.GetJobAsync(Id));
        AssertNoLeaseLeft();
        Assert.Equal(3, _host.AcquireCalls);
    }

    [Fact]
    public async Task The_lease_is_released_when_the_call_is_cancelled()
    {
        _handler.EnqueueNever();
        using var cts = new CancellationTokenSource();

        Task<MlHealth> call = _client.GetHealthAsync(cts.Token);
        await TestWait.UntilAsync(() => _handler.RequestCount == 1, "the request to be sent");
        Assert.Equal(1, _host.ActiveLeases);
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call);
        AssertNoLeaseLeft();
    }

    [Fact]
    public async Task When_the_server_cannot_be_acquired_no_request_is_sent_and_the_exception_propagates()
    {
        _host.AcquireFailure = new MlServerException(MlErrorKind.NotInstalled);

        var ex = await Assert.ThrowsAsync<MlServerException>(() => _client.GetHealthAsync());

        Assert.Equal(MlErrorKind.NotInstalled, ex.Kind);
        Assert.Equal(0, _handler.RequestCount);
        AssertNoLeaseLeft();
    }

    [Fact]
    public async Task Every_call_asks_the_host_before_sending()
    {
        _host.AcquireFailure = new MlServerException(MlErrorKind.RestartLimit);

        await Assert.ThrowsAsync<MlServerException>(() => _client.GetGpuAsync());
        await Assert.ThrowsAsync<MlServerException>(() => _client.GetJobAsync(Id));
        await Assert.ThrowsAsync<MlServerException>(() => _client.CancelJobAsync(Id));
        await Assert.ThrowsAsync<MlServerException>(() => _client.StartJobAsync("environment_check"));

        Assert.Equal(4, _host.AcquireCalls);
        Assert.Equal(0, _handler.RequestCount);
    }

    [Theory]
    [InlineData("")]
    [InlineData("../shutdown")]
    [InlineData("5F0C0C7E7A7B4F0C9A1D2E3F4A5B6C7D")]
    [InlineData("5f0c0c7e7a7b4f0c9a1d2e3f4a5b6c7")]
    [InlineData("5f0c0c7e7a7b4f0c9a1d2e3f4a5b6c7d/../../health")]
    [InlineData("zzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzz")]
    public async Task An_invalid_job_id_throws_and_sends_nothing(string id)
    {
        await Assert.ThrowsAsync<ArgumentException>(() => _client.GetJobAsync(id));
        await Assert.ThrowsAsync<ArgumentException>(() => _client.CancelJobAsync(id));

        Assert.Equal(0, _handler.RequestCount);
        Assert.Equal(0, _host.AcquireCalls);
    }

    [Fact]
    public async Task A_null_job_id_throws_and_sends_nothing()
    {
        await Assert.ThrowsAsync<ArgumentException>(() => _client.GetJobAsync(null!));
        await Assert.ThrowsAsync<ArgumentException>(() => _client.CancelJobAsync(null!));

        Assert.Equal(0, _handler.RequestCount);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public async Task StartJob_with_no_kind_throws_and_sends_nothing(string? kind)
    {
        await Assert.ThrowsAnyAsync<ArgumentException>(() => _client.StartJobAsync(kind!));

        Assert.Equal(0, _handler.RequestCount);
        Assert.Equal(0, _host.AcquireCalls);
    }

    // ----- what the server sends is checked

    [Theory]
    [InlineData("../x")]
    [InlineData("5F0C0C7E7A7B4F0C9A1D2E3F4A5B6C7D")]
    [InlineData("short")]
    public async Task A_job_with_a_malformed_id_is_an_invalid_response(string id)
    {
        Answer(HttpStatusCode.OK, JobJson(id: id));
        Answer(HttpStatusCode.Accepted, JobJson(id: id));
        Answer(HttpStatusCode.Accepted, JobJson(id: id));

        var get = await Assert.ThrowsAsync<MlServerException>(() => _client.GetJobAsync(Id));
        var start = await Assert.ThrowsAsync<MlServerException>(() => _client.StartJobAsync("environment_check"));
        var cancel = await Assert.ThrowsAsync<MlServerException>(() => _client.CancelJobAsync(Id));

        Assert.Equal(MlErrorKind.InvalidResponse, get.Kind);
        Assert.Equal(MlErrorKind.InvalidResponse, start.Kind);
        Assert.Equal(MlErrorKind.InvalidResponse, cancel.Kind);
        AssertNoLeaseLeft();
    }

    [Fact]
    public async Task A_progress_that_is_not_a_finite_number_is_an_invalid_response()
    {
        // 1e999 overflows a double: it is either refused while parsing or by the client's own check.
        Answer(HttpStatusCode.OK, JobJson(progress: "1e999"));

        var ex = await Assert.ThrowsAsync<MlServerException>(() => _client.GetJobAsync(Id));

        Assert.Equal(MlErrorKind.InvalidResponse, ex.Kind);
    }

    [Theory]
    [InlineData("1.5", 1.0)]
    [InlineData("100", 1.0)]
    [InlineData("-0.25", 0.0)]
    [InlineData("-1e30", 0.0)]
    [InlineData("0.25", 0.25)]
    [InlineData("0", 0.0)]
    [InlineData("1", 1.0)]
    public async Task Progress_is_clamped_to_zero_one(string progress, double expected)
    {
        Answer(HttpStatusCode.OK, JobJson(progress: progress));

        MlJob job = await _client.GetJobAsync(Id);

        Assert.Equal(expected, job.Progress);
    }

    // ----- RunJobAsync

    [Fact]
    public async Task RunJob_follows_the_job_to_its_end_and_reports_every_state()
    {
        Answer(HttpStatusCode.Accepted, JobJson("queued", "0"));
        Answer(HttpStatusCode.OK, JobJson("running", "0.5", "\"loading_torch\""));
        Answer(HttpStatusCode.OK, JobJson("succeeded", "1", result: EnvironmentResult));
        var progress = new ListProgress();

        Task<MlJob> run = _client.RunJobAsync(MlApi.EnvironmentCheckJob, null, progress);

        await TestWait.UntilAsync(() => _time.TimerCount == 1, "the first poll delay");
        Assert.Equal(1, _host.ActiveLeases);
        Assert.Equal([MlJobState.Queued], progress.Reports.Select(r => r.State));
        _time.Advance(MlClient.JobPollInterval);

        await TestWait.UntilAsync(() => _time.TimerCount == 2, "the second poll delay");
        Assert.Equal(1, _host.ActiveLeases);
        _time.Advance(MlClient.JobPollInterval);

        MlJob last = await run;

        Assert.Equal(MlJobState.Succeeded, last.State);
        Assert.NotNull(last.ReadEnvironmentReport());
        Assert.Equal([MlJobState.Queued, MlJobState.Running, MlJobState.Succeeded], progress.Reports.Select(r => r.State));
        Assert.Equal([0d, 0.5d, 1d], progress.Reports.Select(r => r.Progress));
        Assert.Equal("loading_torch", progress.Reports[1].Stage);
        Assert.Equal(["POST", "GET", "GET"], _handler.Requests.Select(r => r.Method.Method));
        Assert.Equal("""{"kind":"environment_check"}""", _handler.Requests[0].Body);
        Assert.All(_handler.Requests.Skip(1), r => Assert.Equal("/jobs/" + Id, r.Uri.AbsolutePath));
        AssertNoLeaseLeft();
    }

    [Fact]
    public async Task RunJob_polls_at_the_documented_interval_on_the_injected_clock()
    {
        Answer(HttpStatusCode.Accepted, JobJson("queued", "0"));
        Answer(HttpStatusCode.OK, JobJson("succeeded", "1", result: EnvironmentResult));

        Task<MlJob> run = _client.RunJobAsync(MlApi.EnvironmentCheckJob);
        await TestWait.UntilAsync(() => _time.TimerCount == 1, "the first poll delay");

        Assert.Equal(TimeSpan.FromMilliseconds(500), Assert.Single(_time.DueTimes));

        // Time that has not reached the interval does not trigger a poll.
        _time.Advance(TimeSpan.FromMilliseconds(499));
        Assert.Equal(1, _handler.RequestCount);
        Assert.False(run.IsCompleted);

        _time.Advance(TimeSpan.FromMilliseconds(1));
        await run;

        Assert.Equal(2, _handler.RequestCount);
    }

    [Fact]
    public async Task RunJob_returns_at_once_when_the_started_job_is_already_finished()
    {
        Answer(HttpStatusCode.Accepted, JobJson("succeeded", "1", result: EnvironmentResult));
        var progress = new ListProgress();

        MlJob job = await _client.RunJobAsync(MlApi.EnvironmentCheckJob, null, progress);

        Assert.Equal(MlJobState.Succeeded, job.State);
        Assert.Equal(1, _handler.RequestCount);
        Assert.Equal(0, _time.TimerCount);
        Assert.Single(progress.Reports);
        AssertNoLeaseLeft();
    }

    [Theory]
    [InlineData("failed")]
    [InlineData("cancelled")]
    public async Task RunJob_returns_a_job_that_ended_unsuccessfully_without_throwing(string state)
    {
        Answer(HttpStatusCode.Accepted, JobJson("queued", "0"));
        Answer(HttpStatusCode.OK, JobJson(state, "0.3", error: state == "failed" ? """{"code":"internal_error","message":"x"}""" : "null"));

        Task<MlJob> run = _client.RunJobAsync(MlApi.EnvironmentCheckJob);
        await PollNowAsync(0);
        MlJob job = await run;

        Assert.True(job.IsFinished);
        Assert.Equal(state == "failed" ? MlJobState.Failed : MlJobState.Cancelled, job.State);
        AssertNoLeaseLeft();
    }

    [Fact]
    public async Task RunJob_works_without_a_progress_receiver()
    {
        Answer(HttpStatusCode.Accepted, JobJson("queued", "0"));
        Answer(HttpStatusCode.OK, JobJson("succeeded", "1", result: EnvironmentResult));

        Task<MlJob> run = _client.RunJobAsync(MlApi.EnvironmentCheckJob);
        await PollNowAsync(0);

        Assert.Equal(MlJobState.Succeeded, (await run).State);
    }

    [Fact]
    public async Task RunJob_holds_one_lease_for_the_whole_run()
    {
        Answer(HttpStatusCode.Accepted, JobJson("queued", "0"));
        Answer(HttpStatusCode.OK, JobJson("running", "0.2"));
        Answer(HttpStatusCode.OK, JobJson("running", "0.6"));
        Answer(HttpStatusCode.OK, JobJson("succeeded", "1", result: EnvironmentResult));

        Task<MlJob> run = _client.RunJobAsync(MlApi.EnvironmentCheckJob);
        for (int poll = 0; poll < 3; poll++)
        {
            await TestWait.UntilAsync(() => _time.TimerCount == poll + 1, "a poll delay");
            Assert.Equal(1, _host.ActiveLeases);
            _time.Advance(MlClient.JobPollInterval);
        }

        await run;

        AssertNoLeaseLeft();
    }

    [Fact]
    public async Task Cancelling_while_waiting_cancels_the_job_on_the_server()
    {
        Answer(HttpStatusCode.Accepted, JobJson("queued", "0"));
        Answer(HttpStatusCode.Accepted, JobJson("running", "0.1"));
        using var cts = new CancellationTokenSource();

        Task<MlJob> run = _client.RunJobAsync(MlApi.EnvironmentCheckJob, null, null, cts.Token);
        await TestWait.UntilAsync(() => _time.TimerCount == 1, "the first poll delay");
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);

        Assert.Equal(["POST", "DELETE"], _handler.Requests.Select(r => r.Method.Method));
        Assert.Equal("/jobs/" + Id, _handler.Requests[1].Uri.AbsolutePath);
        AssertNoLeaseLeft();
        Assert.Empty(_logs.Entries);
    }

    [Fact]
    public async Task Cancelling_during_a_poll_cancels_the_job_on_the_server()
    {
        Answer(HttpStatusCode.Accepted, JobJson("queued", "0"));
        _handler.EnqueueNever();
        Answer(HttpStatusCode.Accepted, JobJson("running", "0.1"));
        using var cts = new CancellationTokenSource();

        Task<MlJob> run = _client.RunJobAsync(MlApi.EnvironmentCheckJob, null, null, cts.Token);
        await PollNowAsync(0);
        await TestWait.UntilAsync(() => _handler.RequestCount == 2, "the poll request");
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);

        Assert.Equal(["POST", "GET", "DELETE"], _handler.Requests.Select(r => r.Method.Method));
        AssertNoLeaseLeft();
    }

    [Theory]
    [InlineData(500)]
    [InlineData(404)]
    [InlineData(503)]
    public async Task A_failing_cancel_request_is_swallowed_and_the_cancellation_still_surfaces(int status)
    {
        Answer(HttpStatusCode.Accepted, JobJson("queued", "0"));
        Answer((HttpStatusCode)status, """{"error":{"code":"job_not_found","message":"x"}}""");
        using var cts = new CancellationTokenSource();

        Task<MlJob> run = _client.RunJobAsync(MlApi.EnvironmentCheckJob, null, null, cts.Token);
        await TestWait.UntilAsync(() => _time.TimerCount == 1, "the first poll delay");
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);

        Assert.Equal(["POST", "DELETE"], _handler.Requests.Select(r => r.Method.Method));
        Assert.True(_logs.Contains(4021), "the failed cancel is logged");
        AssertNoLeaseLeft();
    }

    [Fact]
    public async Task A_cancel_request_that_cannot_connect_is_swallowed()
    {
        Answer(HttpStatusCode.Accepted, JobJson("queued", "0"));
        _handler.EnqueueException(new HttpRequestException("gone"));
        using var cts = new CancellationTokenSource();

        Task<MlJob> run = _client.RunJobAsync(MlApi.EnvironmentCheckJob, null, null, cts.Token);
        await TestWait.UntilAsync(() => _time.TimerCount == 1, "the first poll delay");
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);

        Assert.True(_logs.Contains(4021));
        AssertNoLeaseLeft();
    }

    [Fact]
    public async Task A_cancel_that_cannot_get_the_server_is_swallowed()
    {
        Answer(HttpStatusCode.Accepted, JobJson("queued", "0"));
        using var cts = new CancellationTokenSource();

        Task<MlJob> run = _client.RunJobAsync(MlApi.EnvironmentCheckJob, null, null, cts.Token);
        await TestWait.UntilAsync(() => _time.TimerCount == 1, "the first poll delay");
        _host.AcquireFailure = new MlServerException(MlErrorKind.HostStopped);
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);

        Assert.Equal(["POST"], _handler.Requests.Select(r => r.Method.Method));
        AssertNoLeaseLeft();
    }

    [Fact]
    public async Task A_token_cancelled_before_the_start_throws_without_a_request()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _client.RunJobAsync(MlApi.EnvironmentCheckJob, null, null, cts.Token));

        Assert.Equal(0, _handler.RequestCount);
        AssertNoLeaseLeft();
    }

    [Fact]
    public async Task Cancelling_while_the_start_request_is_in_flight_still_cancels_the_job_the_server_created()
    {
        // The server answers the POST only after the caller has given up: the job exists, and
        // without its id nobody could cancel it. RunJobAsync must wait for the id and cancel by it.
        var answer = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        _handler.Fallback = (request, _) => request.Method == HttpMethod.Post
            ? answer.Task
            : Task.FromResult(FakeMlHttpHandler.Json(HttpStatusCode.Accepted, JobJson("cancelled", "0")));
        using var cts = new CancellationTokenSource();

        Task<MlJob> run = _client.RunJobAsync(MlApi.EnvironmentCheckJob, null, null, cts.Token);
        await TestWait.UntilAsync(() => _handler.RequestCount == 1, "the start request");
        await cts.CancelAsync();
        Assert.False(run.IsCompleted, "The start request must not be abandoned once it was sent.");
        answer.SetResult(FakeMlHttpHandler.Json(HttpStatusCode.Accepted, JobJson("queued", "0")));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);

        Assert.Equal(["POST", "DELETE"], _handler.Requests.Select(r => r.Method.Method));
        Assert.EndsWith("/jobs/" + Id, _handler.Requests[1].Uri.AbsolutePath, StringComparison.Ordinal);
        AssertNoLeaseLeft();
    }

    [Fact]
    public async Task A_token_cancelled_before_the_start_sends_nothing()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _client.RunJobAsync(MlApi.EnvironmentCheckJob, null, null, cts.Token));

        Assert.Equal(0, _handler.RequestCount);
        AssertNoLeaseLeft();
    }

    [Fact]
    public async Task A_job_state_outside_the_contract_is_an_invalid_response_not_an_endless_poll()
    {
        // A number instead of one of the five names would otherwise read as "not finished" for ever.
        Answer(HttpStatusCode.Accepted, JobJson("queued", "0").Replace("\"queued\"", "99", StringComparison.Ordinal));

        var ex = await Assert.ThrowsAsync<MlServerException>(() => _client.StartJobAsync(MlApi.EnvironmentCheckJob));

        Assert.Equal(MlErrorKind.InvalidResponse, ex.Kind);
        AssertNoLeaseLeft();
    }

    [Fact]
    public async Task A_poll_that_fails_cancels_the_job_then_propagates_and_releases_the_lease()
    {
        // The job cannot be followed any more; it must not stay behind holding the GPU.
        Answer(HttpStatusCode.Accepted, JobJson("queued", "0"));
        Answer(HttpStatusCode.InternalServerError, """{"error":{"code":"internal_error","message":"x"}}""");
        Answer(HttpStatusCode.Accepted, JobJson("cancelled", "0"));

        Task<MlJob> run = _client.RunJobAsync(MlApi.EnvironmentCheckJob);
        await PollNowAsync(0);

        var ex = await Assert.ThrowsAsync<MlServerException>(() => run);

        Assert.Equal(MlErrorKind.ServerError, ex.Kind);
        Assert.Equal(["POST", "GET", "DELETE"], _handler.Requests.Select(r => r.Method.Method));
        Assert.EndsWith("/jobs/" + Id, _handler.Requests[2].Uri.AbsolutePath, StringComparison.Ordinal);
        AssertNoLeaseLeft();
    }

    [Fact]
    public async Task A_poll_that_fails_still_reports_its_own_error_when_the_cancel_fails_too()
    {
        Answer(HttpStatusCode.Accepted, JobJson("queued", "0"));
        _handler.EnqueueException(new HttpRequestException("connection refused"));
        _handler.EnqueueException(new HttpRequestException("connection refused"));

        Task<MlJob> run = _client.RunJobAsync(MlApi.EnvironmentCheckJob);
        await PollNowAsync(0);

        var ex = await Assert.ThrowsAsync<MlServerException>(() => run);

        Assert.Equal(MlErrorKind.Unavailable, ex.Kind);
        Assert.Equal(["POST", "GET", "DELETE"], _handler.Requests.Select(r => r.Method.Method));
        AssertNoLeaseLeft();
    }

    [Fact]
    public async Task A_job_the_server_forgot_is_reported_as_not_found()
    {
        Answer(HttpStatusCode.Accepted, JobJson("queued", "0"));
        Answer(HttpStatusCode.NotFound, """{"error":{"code":"job_not_found","message":"x"}}""");

        Task<MlJob> run = _client.RunJobAsync(MlApi.EnvironmentCheckJob);
        await PollNowAsync(0);

        var ex = await Assert.ThrowsAsync<MlServerException>(() => run);

        Assert.Equal(MlErrorKind.NotFound, ex.Kind);
        AssertNoLeaseLeft();
    }

    [Fact]
    public async Task A_busy_server_stops_the_run_before_it_starts()
    {
        Answer(HttpStatusCode.Conflict, """{"error":{"code":"gpu_busy","message":"x"}}""");

        var ex = await Assert.ThrowsAsync<MlServerException>(() => _client.RunJobAsync(MlApi.EnvironmentCheckJob));

        Assert.Equal(MlErrorKind.Busy, ex.Kind);
        Assert.Equal(0, _time.TimerCount);
        AssertNoLeaseLeft();
    }

    [Fact]
    public async Task RunJob_propagates_a_server_that_cannot_be_acquired()
    {
        _host.AcquireFailure = new MlServerException(MlErrorKind.StartFailed);

        var ex = await Assert.ThrowsAsync<MlServerException>(() => _client.RunJobAsync(MlApi.EnvironmentCheckJob));

        Assert.Equal(MlErrorKind.StartFailed, ex.Kind);
        Assert.Equal(0, _handler.RequestCount);
        AssertNoLeaseLeft();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public async Task RunJob_without_a_kind_throws_and_sends_nothing(string? kind)
    {
        await Assert.ThrowsAnyAsync<ArgumentException>(() => _client.RunJobAsync(kind!));

        Assert.Equal(0, _handler.RequestCount);
        AssertNoLeaseLeft();
    }

    [Fact]
    public async Task RunJob_with_a_malformed_start_answer_is_an_invalid_response()
    {
        Answer(HttpStatusCode.Accepted, JobJson("queued", "0", id: "../x"));

        var ex = await Assert.ThrowsAsync<MlServerException>(() => _client.RunJobAsync(MlApi.EnvironmentCheckJob));

        Assert.Equal(MlErrorKind.InvalidResponse, ex.Kind);
        AssertNoLeaseLeft();
    }

    [Fact]
    public void The_constructor_rejects_null_arguments()
    {
        var logger = _logs.CreateLogger<MlClient>();
        Assert.Throws<ArgumentNullException>(() => new MlClient(null!, _channel, _time, logger));
        Assert.Throws<ArgumentNullException>(() => new MlClient(_host, null!, _time, logger));
        Assert.Throws<ArgumentNullException>(() => new MlClient(_host, _channel, null!, logger));
        Assert.Throws<ArgumentNullException>(() => new MlClient(_host, _channel, _time, null!));
    }
}
