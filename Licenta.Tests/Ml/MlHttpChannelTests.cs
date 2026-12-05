using System.Collections.Concurrent;
using System.Net;
using System.Text;
using Licenta.Core.Ml;
using Licenta.Tests.Fakes;

namespace Licenta.Tests.Ml;

/// <summary>What a request looked like when it reached the (fake) network.</summary>
internal sealed record RecordedRequest(HttpMethod Method, Uri Uri, string? Authorization, string? Body, string? Accept, string? ContentType = null, byte[]? BodyBytes = null);

/// <summary>
/// An <see cref="HttpMessageHandler"/> that records every request and answers from a queue of
/// scripted answers (or, when the queue is empty, from <see cref="Fallback"/>).
/// </summary>
internal sealed class FakeMlHttpHandler : HttpMessageHandler
{
    private readonly ConcurrentQueue<Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>> _answers = new();
    private readonly ConcurrentQueue<RecordedRequest> _requests = new();

    public IReadOnlyList<RecordedRequest> Requests => [.. _requests];

    public int RequestCount => _requests.Count;

    /// <summary>Used when no answer is queued; when null, an unexpected request throws.</summary>
    public Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>? Fallback { get; set; }

    public static HttpResponseMessage Json(HttpStatusCode status, string body, string contentType = "application/json") =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, contentType) };

    public void Enqueue(HttpStatusCode status, string body, string contentType = "application/json") =>
        _answers.Enqueue((_, _) => Task.FromResult(Json(status, body, contentType)));

    public void EnqueueException(Exception exception) =>
        _answers.Enqueue((_, _) => Task.FromException<HttpResponseMessage>(exception));

    /// <summary>The request is never answered; it ends only when its token is cancelled.</summary>
    public void EnqueueNever() =>
        _answers.Enqueue(async (_, token) =>
        {
            await Task.Delay(Timeout.Infinite, token);
            throw new InvalidOperationException("unreachable");
        });

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string? body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        byte[]? bodyBytes = request.Content is null ? null : await request.Content.ReadAsByteArrayAsync(cancellationToken);
        _requests.Enqueue(new RecordedRequest(
            request.Method,
            request.RequestUri!,
            request.Headers.Authorization?.ToString(),
            body,
            request.Headers.Accept.ToString(),
            request.Content?.Headers.ContentType?.ToString(),
            bodyBytes));

        if (_answers.TryDequeue(out var answer))
        {
            return await answer(request, cancellationToken);
        }

        if (Fallback is { } fallback)
        {
            return await fallback(request, cancellationToken);
        }

        throw new InvalidOperationException("Unexpected request " + request.Method + " " + request.RequestUri);
    }
}

/// <summary>Bounded polling for things that happen on thread-pool continuations: never a fixed sleep.</summary>
internal static class TestWait
{
    public static async Task UntilAsync(Func<bool> condition, string what, int timeoutMilliseconds = 10_000)
    {
        long deadline = Environment.TickCount64 + timeoutMilliseconds;
        while (!condition())
        {
            if (Environment.TickCount64 > deadline)
            {
                throw new TimeoutException("Timed out waiting for " + what);
            }

            await Task.Delay(5);
        }
    }
}

public sealed class MlHttpChannelTests : IDisposable
{
    private const string Token = "SECRET0123456789abcdefSECRET0123456789abcdef0123456789abcdef01";
    private const string ValidId = "5f0c0c7e7a7b4f0c9a1d2e3f4a5b6c7d";
    private const string HealthJson = """{"status":"ok","api_version":1,"server_version":"0.3.0","uptime_seconds":12.4,"torch_loaded":false,"active_job_id":null}""";

    private static readonly TimeSpan Generous = TimeSpan.FromSeconds(30);

    private readonly FakeMlHttpHandler _handler = new();
    private readonly ListLoggerProvider _logs = new();
    private readonly MlHttpChannel _channel;
    private readonly MlServerConnection _connection = new(new Uri("http://127.0.0.1:50123/"), Token);

    public MlHttpChannelTests()
    {
        _channel = new MlHttpChannel(_handler, _logs.CreateLogger<MlHttpChannel>());
    }

    public void Dispose()
    {
        _channel.Dispose();
        _logs.Dispose();
    }

    private static string ErrorBody(string code, string message) =>
        "{\"error\":{\"code\":\"" + code + "\",\"message\":\"" + message + "\"}}";

    private Task<MlHealth> GetHealthAsync(TimeSpan? timeout = null, CancellationToken cancellationToken = default) =>
        _channel.SendAsync(_connection, HttpMethod.Get, "health", null, MlJsonContext.Default.MlHealth, timeout ?? Generous, cancellationToken);

    private async Task<MlServerException> FailureAsync()
    {
        var ex = await Assert.ThrowsAsync<MlServerException>(() => GetHealthAsync());
        return ex;
    }

    [Fact]
    public async Task A_200_body_is_deserialised()
    {
        _handler.Enqueue(HttpStatusCode.OK, HealthJson);

        MlHealth health = await GetHealthAsync();

        Assert.Equal(new MlHealth("ok", 1, "0.3.0", 12.4, false, null), health);
    }

    [Theory]
    [InlineData("text/html")]
    [InlineData("text/plain")]
    [InlineData("application/octet-stream")]
    public async Task A_200_answer_that_is_not_declared_as_json_is_an_invalid_response(string contentType)
    {
        // Valid JSON in the body, but the contract answers only as application/json.
        _handler.Enqueue(HttpStatusCode.OK, HealthJson, contentType);

        MlServerException ex = await FailureAsync();

        Assert.Equal(MlErrorKind.InvalidResponse, ex.Kind);
    }

    [Fact]
    public async Task The_request_goes_to_the_base_address_plus_the_relative_path()
    {
        _handler.Enqueue(HttpStatusCode.OK, HealthJson);

        await _channel.SendAsync(_connection, HttpMethod.Get, "jobs/" + ValidId, null, MlJsonContext.Default.MlHealth, Generous, CancellationToken.None);

        RecordedRequest request = Assert.Single(_handler.Requests);
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal(new Uri("http://127.0.0.1:50123/jobs/" + ValidId), request.Uri);
        Assert.Contains("application/json", request.Accept, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Every_request_carries_the_bearer_token()
    {
        _handler.Fallback = (_, _) => Task.FromResult(FakeMlHttpHandler.Json(HttpStatusCode.OK, HealthJson));

        await GetHealthAsync();
        await _channel.SendAsync(_connection, HttpMethod.Delete, "jobs/" + ValidId, null, MlJsonContext.Default.MlHealth, Generous, CancellationToken.None);
        using var content = new StringContent("""{"kind":"x"}""", Encoding.UTF8, "application/json");
        await _channel.SendAsync(_connection, HttpMethod.Post, "jobs", content, MlJsonContext.Default.MlHealth, Generous, CancellationToken.None);

        Assert.Equal(3, _handler.RequestCount);
        Assert.All(_handler.Requests, r => Assert.Equal("Bearer " + Token, r.Authorization));
    }

    [Fact]
    public async Task The_body_and_method_of_a_post_reach_the_server()
    {
        _handler.Enqueue(HttpStatusCode.OK, HealthJson);
        using var content = new StringContent("""{"kind":"environment_check"}""", Encoding.UTF8, "application/json");

        await _channel.SendAsync(_connection, HttpMethod.Post, "jobs", content, MlJsonContext.Default.MlHealth, Generous, CancellationToken.None);

        RecordedRequest request = Assert.Single(_handler.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("""{"kind":"environment_check"}""", request.Body);
    }

    [Fact]
    public async Task A_request_without_content_has_no_body()
    {
        _handler.Enqueue(HttpStatusCode.OK, HealthJson);

        await GetHealthAsync();

        Assert.Null(Assert.Single(_handler.Requests).Body);
    }

    [Fact]
    public async Task Send_rejects_a_null_connection()
    {
        await Assert.ThrowsAsync<ArgumentNullException>(() =>
            _channel.SendAsync(null!, HttpMethod.Get, "health", null, MlJsonContext.Default.MlHealth, Generous, CancellationToken.None));
    }

    [Theory]
    [InlineData(409, """{"error":{"code":"gpu_busy","message":"busy"}}""", MlErrorKind.Busy, "gpu_busy")]
    [InlineData(404, """{"error":{"code":"job_not_found","message":"x"}}""", MlErrorKind.NotFound, "job_not_found")]
    [InlineData(404, """{"error":{"code":"not_found","message":"x"}}""", MlErrorKind.Rejected, "not_found")]
    [InlineData(401, """{"error":{"code":"unauthorized","message":"x"}}""", MlErrorKind.Rejected, "unauthorized")]
    [InlineData(422, """{"error":{"code":"invalid_request","message":"x"}}""", MlErrorKind.Rejected, "invalid_request")]
    [InlineData(422, """{"error":{"code":"unknown_job_kind","message":"x"}}""", MlErrorKind.Rejected, "unknown_job_kind")]
    [InlineData(400, """{"error":{"code":"bad_host","message":"x"}}""", MlErrorKind.Rejected, "bad_host")]
    [InlineData(413, """{"error":{"code":"payload_too_large","message":"x"}}""", MlErrorKind.Rejected, "payload_too_large")]
    [InlineData(405, """{"error":{"code":"method_not_allowed","message":"x"}}""", MlErrorKind.Rejected, "method_not_allowed")]
    [InlineData(503, """{"error":{"code":"shutting_down","message":"x"}}""", MlErrorKind.Unavailable, "shutting_down")]
    [InlineData(500, """{"error":{"code":"internal_error","message":"x"}}""", MlErrorKind.ServerError, "internal_error")]
    [InlineData(504, """{"error":{"code":"load_timeout","message":"x"}}""", MlErrorKind.Timeout, "load_timeout")]
    [InlineData(502, """{"error":{"code":"bad_gateway","message":"x"}}""", MlErrorKind.ServerError, "bad_gateway")]
    public async Task Error_statuses_map_to_a_kind_and_keep_the_code(int status, string body, MlErrorKind kind, string code)
    {
        _handler.Enqueue((HttpStatusCode)status, body);

        MlServerException ex = await FailureAsync();

        Assert.Equal(kind, ex.Kind);
        Assert.Equal(code, ex.ErrorCode);
    }

    [Theory]
    [InlineData(409, MlErrorKind.Busy)]
    [InlineData(404, MlErrorKind.Rejected)]
    [InlineData(401, MlErrorKind.Rejected)]
    [InlineData(422, MlErrorKind.Rejected)]
    [InlineData(503, MlErrorKind.Unavailable)]
    [InlineData(500, MlErrorKind.ServerError)]
    public async Task An_error_body_that_is_not_the_contract_decides_by_status_alone(int status, MlErrorKind kind)
    {
        _handler.Enqueue((HttpStatusCode)status, "<html><body>Internal Server Error</body></html>", "text/html");

        MlServerException ex = await FailureAsync();

        Assert.Equal(kind, ex.Kind);
        Assert.Null(ex.ErrorCode);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json at all")]
    [InlineData("{}")]
    [InlineData("""{"error":null}""")]
    [InlineData("""{"error":{"message":"no code"}}""")]
    [InlineData("""{"error":{"code":null,"message":"x"}}""")]
    public async Task A_json_content_type_with_an_unusable_error_body_gives_no_code(string body)
    {
        _handler.Enqueue(HttpStatusCode.InternalServerError, body);

        MlServerException ex = await FailureAsync();

        Assert.Equal(MlErrorKind.ServerError, ex.Kind);
        Assert.Null(ex.ErrorCode);
    }

    [Theory]
    [InlineData("Upper_Case")]
    [InlineData("with-dash")]
    [InlineData("with space")]
    [InlineData("dot.ted")]
    [InlineData("new\\nline")]
    [InlineData("<script>")]
    [InlineData("")]
    public async Task A_code_with_unexpected_characters_is_dropped(string code)
    {
        _handler.Enqueue(HttpStatusCode.UnprocessableEntity, ErrorBody(code, "x"));

        MlServerException ex = await FailureAsync();

        Assert.Equal(MlErrorKind.Rejected, ex.Kind);
        Assert.Null(ex.ErrorCode);
    }

    [Fact]
    public async Task A_code_of_64_characters_is_kept_and_65_is_dropped()
    {
        string max = new('a', 64);
        string tooLong = new('a', 65);
        _handler.Enqueue(HttpStatusCode.UnprocessableEntity, ErrorBody(max, "x"));
        _handler.Enqueue(HttpStatusCode.UnprocessableEntity, ErrorBody(tooLong, "x"));

        MlServerException kept = await FailureAsync();
        MlServerException dropped = await FailureAsync();

        Assert.Equal(max, kept.ErrorCode);
        Assert.Null(dropped.ErrorCode);
    }

    [Fact]
    public async Task A_huge_error_body_is_not_read_and_the_status_decides()
    {
        string padding = new('x', 20 * 1024);
        _handler.Enqueue(HttpStatusCode.InternalServerError, ErrorBody("internal_error", padding));

        MlServerException ex = await FailureAsync();

        Assert.Equal(MlErrorKind.ServerError, ex.Kind);
        Assert.Null(ex.ErrorCode);
    }

    [Fact]
    public async Task A_network_failure_is_unavailable()
    {
        _handler.EnqueueException(new HttpRequestException("connection refused"));

        MlServerException ex = await FailureAsync();

        Assert.Equal(MlErrorKind.Unavailable, ex.Kind);
        Assert.IsType<HttpRequestException>(ex.InnerException);
    }

    [Fact]
    public async Task An_io_failure_is_unavailable()
    {
        _handler.EnqueueException(new IOException("pipe broken"));

        MlServerException ex = await FailureAsync();

        Assert.Equal(MlErrorKind.Unavailable, ex.Kind);
    }

    [Fact]
    public async Task A_server_that_never_answers_times_out()
    {
        _handler.EnqueueNever();

        var ex = await Assert.ThrowsAsync<MlServerException>(() => GetHealthAsync(TimeSpan.FromMilliseconds(50)));

        Assert.Equal(MlErrorKind.Timeout, ex.Kind);
        Assert.IsAssignableFrom<OperationCanceledException>(ex.InnerException);
    }

    [Fact]
    public async Task Cancelling_the_callers_token_throws_operation_canceled_not_an_ml_exception()
    {
        _handler.EnqueueNever();
        using var cts = new CancellationTokenSource();

        Task<MlHealth> call = GetHealthAsync(cancellationToken: cts.Token);
        await TestWait.UntilAsync(() => _handler.RequestCount == 1, "the request to reach the handler");
        await cts.CancelAsync();

        var ex = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call);
        Assert.IsNotType<MlServerException>(ex);
    }

    [Fact]
    public async Task A_token_cancelled_before_the_call_throws_operation_canceled()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => GetHealthAsync(cancellationToken: cts.Token));
    }

    [Fact]
    public async Task A_cancelled_call_is_not_logged_as_a_failure()
    {
        _handler.EnqueueNever();
        using var cts = new CancellationTokenSource();

        Task<MlHealth> call = GetHealthAsync(cancellationToken: cts.Token);
        await TestWait.UntilAsync(() => _handler.RequestCount == 1, "the request to reach the handler");
        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call);

        Assert.Empty(_logs.Entries);
    }

    [Theory]
    [InlineData("{not json")]
    [InlineData("""{"status":"ok"}""")]
    [InlineData("""{"status":null,"api_version":1,"server_version":"x","uptime_seconds":1,"torch_loaded":false,"active_job_id":null}""")]
    [InlineData("[]")]
    [InlineData("")]
    public async Task A_200_body_that_breaks_the_contract_is_an_invalid_response(string body)
    {
        _handler.Enqueue(HttpStatusCode.OK, body);

        MlServerException ex = await FailureAsync();

        Assert.Equal(MlErrorKind.InvalidResponse, ex.Kind);
    }

    [Fact]
    public async Task A_json_null_body_is_an_invalid_response()
    {
        _handler.Enqueue(HttpStatusCode.OK, "null");

        MlServerException ex = await FailureAsync();

        Assert.Equal(MlErrorKind.InvalidResponse, ex.Kind);
    }

    [Fact]
    public async Task The_token_never_reaches_the_log_or_the_exception()
    {
        // A hostile or buggy server that echoes the token in every place it can.
        _handler.Enqueue(HttpStatusCode.InternalServerError, ErrorBody("internal_error", Token));
        _handler.EnqueueException(new HttpRequestException("failed for Bearer " + Token));
        _handler.Enqueue(HttpStatusCode.OK, "{ \"" + Token);
        _handler.EnqueueNever();

        var exceptions = new List<MlServerException>
        {
            await FailureAsync(),
            await FailureAsync(),
            await FailureAsync(),
            await Assert.ThrowsAsync<MlServerException>(() => GetHealthAsync(TimeSpan.FromMilliseconds(30))),
        };

        Assert.Equal(4, exceptions.Count);
        Assert.NotEmpty(_logs.Entries);
        Assert.DoesNotContain(Token, _logs.AllText, StringComparison.Ordinal);
        Assert.DoesNotContain("SECRET0123456789", _logs.AllText, StringComparison.Ordinal);

        foreach (MlServerException ex in exceptions)
        {
            Assert.DoesNotContain(Token, ex.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("SECRET0123456789", ex.Message, StringComparison.Ordinal);
        }

        // The message of the exception itself is generic and never carries server text.
        Assert.All(exceptions, ex => Assert.StartsWith("ML server operation failed (", ex.Message, StringComparison.Ordinal));
        Assert.DoesNotContain(Token, exceptions[0].ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_failure_is_logged_with_method_path_kind_and_code_only()
    {
        _handler.Enqueue(HttpStatusCode.Conflict, """{"error":{"code":"gpu_busy","message":"busy"}}""");

        await FailureAsync();

        var entry = Assert.Single(_logs.Entries);
        Assert.Contains("GET", entry.Text, StringComparison.Ordinal);
        Assert.Contains("health", entry.Text, StringComparison.Ordinal);
        Assert.Contains("Busy", entry.Text, StringComparison.Ordinal);
        Assert.Contains("gpu_busy", entry.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void The_connection_text_never_contains_the_token()
    {
        Assert.DoesNotContain(Token, _connection.ToString(), StringComparison.Ordinal);
        Assert.Equal("http://127.0.0.1:50123/", _connection.ToString());
    }

    [Fact]
    public void A_connection_needs_an_address_and_a_token()
    {
        Assert.Throws<ArgumentNullException>(() => new MlServerConnection(null!, Token));
        Assert.Throws<ArgumentNullException>(() => new MlServerConnection(new Uri("http://127.0.0.1:1/"), null!));
        Assert.Throws<ArgumentException>(() => new MlServerConnection(new Uri("http://127.0.0.1:1/"), string.Empty));
    }

    [Fact]
    public void The_exception_with_a_kind_has_a_generic_message_and_the_code()
    {
        var ex = new MlServerException(MlErrorKind.Busy, null, "gpu_busy");

        Assert.Equal(MlErrorKind.Busy, ex.Kind);
        Assert.Equal("gpu_busy", ex.ErrorCode);
        Assert.Equal("ML server operation failed (Busy).", ex.Message);
    }

    [Fact]
    public void The_channel_needs_a_handler_and_a_logger()
    {
        using var handler = new FakeMlHttpHandler();
        Assert.Throws<ArgumentNullException>(() => new MlHttpChannel(null!, _logs.CreateLogger<MlHttpChannel>()));
        Assert.Throws<ArgumentNullException>(() => new MlHttpChannel(handler, null!));
    }
}
