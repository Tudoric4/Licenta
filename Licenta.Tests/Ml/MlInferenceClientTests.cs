using System.Globalization;
using System.Net;
using System.Text.Json;
using Licenta.Core.Ml;
using Licenta.Tests.Fakes;

namespace Licenta.Tests.Ml;

/// <summary>The inspection-session calls of <see cref="MlClient"/> against the fake HTTP server (docs/api.md, "Inferența (Pasul 7)").</summary>
public sealed class MlInferenceClientTests : IDisposable
{
    private const string SessionId = "5f0c0c7e7a7b4f0c9a1d2e3f4a5b6c7d";
    private const string ModelDir = "projects/0f8fad5bd9cb469fa16570867728950e/models/7a0f8fad5bd9cb469fa1657086772895";
    private const string SessionJson = """{"session_id":"5f0c0c7e7a7b4f0c9a1d2e3f4a5b6c7d","device":"cuda","classes":[1,2],"threshold":0.8956,"load_ms":2140,"warmup_ms":380}""";

    // A real one-pixel PNG, base64: it starts with the PNG signature.
    private const string PngBase64 = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAAAAAA6fptVAAAACklEQVR4nGNgAAAAAgABSK+kcQAAAABJRU5ErkJggg==";

    private static readonly MlModelHashes Hashes = new(new string('a', 64), new string('b', 64), new string('c', 64), new string('d', 64));

    private readonly FakeMlServerHost _host = new();
    private readonly FakeMlHttpHandler _handler = new();
    private readonly ListLoggerProvider _logs = new();
    private readonly MlHttpChannel _channel;
    private readonly MlClient _client;

    public MlInferenceClientTests()
    {
        _channel = new MlHttpChannel(_handler, _logs.CreateLogger<MlHttpChannel>());
        _client = new MlClient(_host, _channel, new ManualTimeProvider(), _logs.CreateLogger<MlClient>());
    }

    public void Dispose()
    {
        _channel.Dispose();
        _logs.Dispose();
    }

    private static string PredictionJson(
        string isDefect = "true",
        string probability = "0.9731",
        string threshold = "0.8956",
        string defectType = "2",
        string scores = """{"patchcore":31.42,"segformer":0.998,"unetpp":0.991}""",
        string defectPixels = "1840",
        string mask = "\"" + PngBase64 + "\"",
        string inferenceMs = "46") =>
        $$$"""{"is_defect":{{{isDefect}}},"defect_probability":{{{probability}}},"threshold":{{{threshold}}},"defect_type":{{{defectType}}},"scores":{{{scores}}},"defect_pixels":{{{defectPixels}}},"mask_png":{{{mask}}},"inference_ms":{{{inferenceMs}}}}""";

    private static string OkJson() =>
        PredictionJson(isDefect: "false", probability: "0.12", defectType: "null", defectPixels: "0", mask: "null");

    private static string ErrorJson(string code) => $$$"""{"error":{"code":"{{{code}}}","message":"details that must never be shown"}}""";

    private void Answer(HttpStatusCode status, string body) => _handler.Enqueue(status, body);

    private void AssertNoLeaseLeft() => Assert.Equal(0, _host.ActiveLeases);

    // ----- open

    [Fact]
    public async Task Open_posts_the_model_and_its_hashes_and_returns_the_session()
    {
        Answer(HttpStatusCode.Created, SessionJson);

        MlInferenceSession session = await _client.OpenInferenceAsync(ModelDir, Hashes);

        Assert.Equal((SessionId, "cuda", 0.8956, 2140, 380), (session.SessionId, session.Device, session.Threshold, session.LoadMs, session.WarmupMs));
        Assert.Equal([1, 2], session.Classes);
        RecordedRequest request = Assert.Single(_handler.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("/inference/sessions", request.Uri.AbsolutePath);
        Assert.Equal("Bearer " + new string('a', 64), request.Authorization);
        using JsonDocument body = JsonDocument.Parse(request.Body!);
        JsonElement root = body.RootElement;
        Assert.Equal(["model_dir", "sha256"], root.EnumerateObject().Select(p => p.Name).Order());
        Assert.Equal(ModelDir, root.GetProperty("model_dir").GetString());
        JsonElement sha = root.GetProperty("sha256");
        Assert.Equal(["meta", "patchcore", "segformer", "unetpp"], sha.EnumerateObject().Select(p => p.Name).Order());
        Assert.Equal(new string('a', 64), sha.GetProperty("patchcore").GetString());
        Assert.Equal(new string('b', 64), sha.GetProperty("segformer").GetString());
        Assert.Equal(new string('c', 64), sha.GetProperty("unetpp").GetString());
        Assert.Equal(new string('d', 64), sha.GetProperty("meta").GetString());
        AssertNoLeaseLeft();
    }

    [Fact]
    public async Task Open_logs_the_device_and_times_but_not_the_model()
    {
        Answer(HttpStatusCode.Created, SessionJson);

        await _client.OpenInferenceAsync(ModelDir, Hashes);

        Assert.True(_logs.Contains(6050));
        string text = _logs.AllText;
        Assert.Contains("cuda", text);
        Assert.DoesNotContain(new string('a', 64), text);
        Assert.DoesNotContain(ModelDir, text);
        Assert.DoesNotContain(new string('a', 64), text);
    }

    [Theory]
    [InlineData("")]
    [InlineData("projects/0f8fad5bd9cb469fa16570867728950e/models/../0f8fad5bd9cb469fa16570867728950e")]
    [InlineData("projects/0F8FAD5BD9CB469FA16570867728950E/models/7a0f8fad5bd9cb469fa1657086772895")]
    [InlineData("projects/0f8fad5bd9cb469fa16570867728950e/models/7a0f8fad5bd9cb469fa165708677289")]
    [InlineData("projects/0f8fad5bd9cb469fa16570867728950e/work/7a0f8fad5bd9cb469fa1657086772895")]
    [InlineData("C:/data/projects/0f8fad5bd9cb469fa16570867728950e/models/7a0f8fad5bd9cb469fa1657086772895")]
    public async Task Open_refuses_a_model_folder_that_is_not_the_contract_form(string modelDir)
    {
        await Assert.ThrowsAsync<ArgumentException>(() => _client.OpenInferenceAsync(modelDir, Hashes));
        Assert.Empty(_handler.Requests);
        Assert.Equal(0, _host.AcquireCalls);
    }

    [Fact]
    public async Task Open_refuses_null_arguments()
    {
        await Assert.ThrowsAsync<ArgumentException>(() => _client.OpenInferenceAsync(null!, Hashes));
        await Assert.ThrowsAsync<ArgumentNullException>(() => _client.OpenInferenceAsync(ModelDir, null!));
        Assert.Empty(_handler.Requests);
    }

    [Theory]
    [InlineData("")]
    [InlineData("abc")]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    [InlineData("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    [InlineData("gaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    public async Task Open_refuses_a_hash_that_is_not_sha256_in_lower_hex(string bad)
    {
        foreach (MlModelHashes hashes in new[]
        {
            Hashes with { Patchcore = bad }, Hashes with { Segformer = bad }, Hashes with { Unetpp = bad }, Hashes with { Meta = bad },
        })
        {
            await Assert.ThrowsAsync<ArgumentException>(() => _client.OpenInferenceAsync(ModelDir, hashes));
        }

        Assert.Empty(_handler.Requests);
    }

    [Theory]
    [InlineData("""{"session_id":"nothex","device":"cuda","classes":[1],"threshold":0.5,"load_ms":1,"warmup_ms":1}""")]
    [InlineData("""{"session_id":"5F0C0C7E7A7B4F0C9A1D2E3F4A5B6C7D","device":"cuda","classes":[1],"threshold":0.5,"load_ms":1,"warmup_ms":1}""")]
    [InlineData("""{"session_id":"5f0c0c7e7a7b4f0c9a1d2e3f4a5b6c7d","device":"tpu","classes":[1],"threshold":0.5,"load_ms":1,"warmup_ms":1}""")]
    [InlineData("""{"session_id":"5f0c0c7e7a7b4f0c9a1d2e3f4a5b6c7d","device":"cuda","classes":[],"threshold":0.5,"load_ms":1,"warmup_ms":1}""")]
    [InlineData("""{"session_id":"5f0c0c7e7a7b4f0c9a1d2e3f4a5b6c7d","device":"cuda","classes":[0],"threshold":0.5,"load_ms":1,"warmup_ms":1}""")]
    [InlineData("""{"session_id":"5f0c0c7e7a7b4f0c9a1d2e3f4a5b6c7d","device":"cuda","classes":[256],"threshold":0.5,"load_ms":1,"warmup_ms":1}""")]
    [InlineData("""{"session_id":"5f0c0c7e7a7b4f0c9a1d2e3f4a5b6c7d","device":"cuda","classes":[1,1],"threshold":0.5,"load_ms":1,"warmup_ms":1}""")]
    [InlineData("""{"session_id":"5f0c0c7e7a7b4f0c9a1d2e3f4a5b6c7d","device":"cuda","classes":[1],"threshold":1.01,"load_ms":1,"warmup_ms":1}""")]
    [InlineData("""{"session_id":"5f0c0c7e7a7b4f0c9a1d2e3f4a5b6c7d","device":"cuda","classes":[1],"threshold":-0.01,"load_ms":1,"warmup_ms":1}""")]
    [InlineData("""{"session_id":"5f0c0c7e7a7b4f0c9a1d2e3f4a5b6c7d","device":"cuda","classes":[1],"threshold":0.5,"load_ms":-1,"warmup_ms":1}""")]
    [InlineData("""{"session_id":"5f0c0c7e7a7b4f0c9a1d2e3f4a5b6c7d","device":"cuda","classes":[1],"threshold":0.5,"load_ms":1,"warmup_ms":-1}""")]
    [InlineData("""{"session_id":"5f0c0c7e7a7b4f0c9a1d2e3f4a5b6c7d","device":"cuda","classes":[1],"threshold":0.5,"load_ms":1}""")]
    [InlineData("""{"device":"cuda","classes":[1],"threshold":0.5,"load_ms":1,"warmup_ms":1}""")]
    [InlineData("""{"session_id":"5f0c0c7e7a7b4f0c9a1d2e3f4a5b6c7d","device":"cuda","classes":null,"threshold":0.5,"load_ms":1,"warmup_ms":1}""")]
    [InlineData("""{"session_id":"5f0c0c7e7a7b4f0c9a1d2e3f4a5b6c7d","device":"cuda","classes":["1"],"threshold":0.5,"load_ms":1,"warmup_ms":1}""")]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("not json")]
    public async Task Open_rejects_an_answer_that_breaks_the_contract(string json)
    {
        Answer(HttpStatusCode.Created, json);

        MlServerException ex = await Assert.ThrowsAsync<MlServerException>(() => _client.OpenInferenceAsync(ModelDir, Hashes));

        Assert.Equal(MlErrorKind.InvalidResponse, ex.Kind);
        AssertNoLeaseLeft();
    }

    [Fact]
    public async Task Open_accepts_a_session_on_the_processor_with_all_255_classes()
    {
        string classes = string.Join(',', Enumerable.Range(1, 255));
        Answer(HttpStatusCode.Created, $$"""{"session_id":"{{SessionId}}","device":"cpu","classes":[{{classes}}],"threshold":0,"load_ms":0,"warmup_ms":0}""");

        MlInferenceSession session = await _client.OpenInferenceAsync(ModelDir, Hashes);

        Assert.Equal("cpu", session.Device);
        Assert.Equal(255, session.Classes.Count);
    }

    [Fact]
    public async Task Open_is_given_three_minutes_and_a_prediction_one()
    {
        await Task.CompletedTask;
        Assert.Equal(TimeSpan.FromSeconds(180), MlClient.OpenInferenceTimeout);
        Assert.Equal(TimeSpan.FromSeconds(60), MlClient.PredictTimeout);
        Assert.Equal(TimeSpan.FromSeconds(15), MlClient.CallTimeout);
    }

    [Fact]
    public async Task Open_is_not_abandoned_when_cancelled_after_it_was_sent_and_the_session_that_results_is_closed()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool sendTokenWasCancellable = true;
        _handler.Fallback = async (request, token) =>
        {
            if (request.Method == HttpMethod.Post)
            {
                // The channel's own timer only; the caller's token must not reach the request.
                sendTokenWasCancellable = token.CanBeCanceled;
                await release.Task;
                return FakeMlHttpHandler.Json(HttpStatusCode.Created, SessionJson);
            }

            return FakeMlHttpHandler.Json(HttpStatusCode.OK, """{"closed":true}""");
        };
        using var cancellation = new CancellationTokenSource();

        Task<MlInferenceSession> open = _client.OpenInferenceAsync(ModelDir, Hashes, cancellation.Token);
        await TestWait.UntilAsync(() => _handler.RequestCount == 1, "the request to be sent");
        await cancellation.CancelAsync();
        await Task.Delay(50);
        Assert.False(open.IsCompleted);
        release.SetResult();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => open);

        Assert.True(sendTokenWasCancellable); // the channel's timeout, linked to a token that is never cancelled
        Assert.Equal([HttpMethod.Post, HttpMethod.Delete], _handler.Requests.Select(r => r.Method));
        Assert.Equal("/inference/sessions/" + SessionId, _handler.Requests[1].Uri.AbsolutePath);
        AssertNoLeaseLeft();
    }

    [Fact]
    public async Task Open_cancelled_before_it_is_sent_sends_nothing()
    {
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _client.OpenInferenceAsync(ModelDir, Hashes, cancellation.Token));

        Assert.Empty(_handler.Requests);
        AssertNoLeaseLeft();
    }

    [Fact]
    public async Task A_failed_close_of_an_abandoned_session_is_logged_and_does_not_hide_the_cancellation()
    {
        using var cancellation = new CancellationTokenSource();
        _handler.Fallback = async (request, _) =>
        {
            if (request.Method == HttpMethod.Post)
            {
                await cancellation.CancelAsync();
                return FakeMlHttpHandler.Json(HttpStatusCode.Created, SessionJson);
            }

            return FakeMlHttpHandler.Json(HttpStatusCode.InternalServerError, ErrorJson("internal_error"));
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _client.OpenInferenceAsync(ModelDir, Hashes, cancellation.Token));

        Assert.True(_logs.Contains(6051));
    }

    // ----- error mapping (one table for every inspection call)

    public static TheoryData<HttpStatusCode, string, MlErrorKind> ErrorMapping => new()
    {
        { HttpStatusCode.Conflict, "gpu_busy", MlErrorKind.Busy },
        { HttpStatusCode.NotFound, "session_not_found", MlErrorKind.SessionNotFound },
        { HttpStatusCode.UnprocessableEntity, "invalid_image", MlErrorKind.InvalidImage },
        { HttpStatusCode.UnprocessableEntity, "model_unavailable", MlErrorKind.ModelUnavailable },
        { HttpStatusCode.ServiceUnavailable, "pytorch_unavailable", MlErrorKind.TorchUnavailable },
        { HttpStatusCode.GatewayTimeout, "load_timeout", MlErrorKind.Timeout },
        { HttpStatusCode.InsufficientStorage, "out_of_memory", MlErrorKind.OutOfMemory },
        { HttpStatusCode.ServiceUnavailable, "shutting_down", MlErrorKind.Unavailable },
        { HttpStatusCode.UnprocessableEntity, "invalid_request", MlErrorKind.Rejected },
        { HttpStatusCode.UnprocessableEntity, "invalid_path", MlErrorKind.Rejected },
        { HttpStatusCode.UnsupportedMediaType, "unsupported_media_type", MlErrorKind.Rejected },
        { HttpStatusCode.InternalServerError, "internal_error", MlErrorKind.ServerError },
        { HttpStatusCode.NotFound, "not_found", MlErrorKind.Rejected },
    };

    [Theory]
    [MemberData(nameof(ErrorMapping))]
    public async Task Open_maps_every_error_of_the_contract(HttpStatusCode status, string code, MlErrorKind kind)
    {
        Answer(status, ErrorJson(code));

        MlServerException ex = await Assert.ThrowsAsync<MlServerException>(() => _client.OpenInferenceAsync(ModelDir, Hashes));

        Assert.Equal(kind, ex.Kind);
        Assert.Equal(code, ex.ErrorCode);
        Assert.DoesNotContain("details", ex.Message);
        AssertNoLeaseLeft();
    }

    [Theory]
    [MemberData(nameof(ErrorMapping))]
    public async Task Predict_maps_every_error_of_the_contract(HttpStatusCode status, string code, MlErrorKind kind)
    {
        Answer(status, ErrorJson(code));
        Answer(status, ErrorJson(code));

        MlServerException byPath = await Assert.ThrowsAsync<MlServerException>(() => _client.PredictPathAsync(SessionId, "projects/a/inspections/b.png"));
        MlServerException byImage = await Assert.ThrowsAsync<MlServerException>(() => _client.PredictImageAsync(SessionId, new byte[] { 1, 2, 3 }));

        Assert.Equal((kind, kind), (byPath.Kind, byImage.Kind));
        AssertNoLeaseLeft();
    }

    [Fact]
    public async Task Close_maps_session_not_found()
    {
        Answer(HttpStatusCode.NotFound, ErrorJson("session_not_found"));

        MlServerException ex = await Assert.ThrowsAsync<MlServerException>(() => _client.CloseInferenceAsync(SessionId));

        Assert.Equal(MlErrorKind.SessionNotFound, ex.Kind);
    }

    [Fact]
    public async Task A_status_with_an_unknown_or_missing_code_falls_back_on_the_status_alone()
    {
        Answer(HttpStatusCode.NotFound, "<html>nope</html>");
        Answer(HttpStatusCode.InsufficientStorage, ErrorJson("Out Of Memory!"));
        Answer(HttpStatusCode.ServiceUnavailable, ErrorJson("something_else"));

        MlServerException first = await Assert.ThrowsAsync<MlServerException>(() => _client.PredictPathAsync(SessionId, "a"));
        MlServerException second = await Assert.ThrowsAsync<MlServerException>(() => _client.PredictPathAsync(SessionId, "a"));
        MlServerException third = await Assert.ThrowsAsync<MlServerException>(() => _client.PredictPathAsync(SessionId, "a"));

        Assert.Equal(MlErrorKind.Rejected, first.Kind);
        Assert.Equal(MlErrorKind.ServerError, second.Kind);
        Assert.Null(second.ErrorCode);
        Assert.Equal(MlErrorKind.Unavailable, third.Kind);
    }

    // ----- predict by path

    [Fact]
    public async Task PredictPath_posts_the_path_as_json_and_returns_the_validated_prediction()
    {
        Answer(HttpStatusCode.OK, PredictionJson());

        MlPrediction prediction = await _client.PredictPathAsync(SessionId, "projects/0f8fad5bd9cb469fa16570867728950e/inspections/ab.png");

        Assert.True(prediction.IsDefect);
        Assert.Equal((0.9731, 0.8956, 2, 1840, 46), (prediction.DefectProbability, prediction.Threshold, prediction.DefectType, prediction.DefectPixels, prediction.InferenceMs));
        Assert.Equal(new MlModelScores(31.42, 0.998, 0.991), prediction.Scores);
        Assert.Equal(PngBase64, prediction.MaskPng);
        Assert.Equal(Convert.FromBase64String(PngBase64), prediction.GetMaskBytes());
        RecordedRequest request = Assert.Single(_handler.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal($"/inference/sessions/{SessionId}/predict", request.Uri.AbsolutePath);
        Assert.StartsWith("application/json", request.ContentType, StringComparison.Ordinal);
        using JsonDocument body = JsonDocument.Parse(request.Body!);
        Assert.Equal(["path"], body.RootElement.EnumerateObject().Select(p => p.Name));
        Assert.Equal("projects/0f8fad5bd9cb469fa16570867728950e/inspections/ab.png", body.RootElement.GetProperty("path").GetString());
        AssertNoLeaseLeft();
    }

    [Fact]
    public async Task An_ok_verdict_has_no_type_and_no_map()
    {
        Answer(HttpStatusCode.OK, OkJson());

        MlPrediction prediction = await _client.PredictPathAsync(SessionId, "a/b.png");

        Assert.False(prediction.IsDefect);
        Assert.Null(prediction.DefectType);
        Assert.Null(prediction.MaskPng);
        Assert.Null(prediction.GetMaskBytes());
        Assert.Equal(0, prediction.DefectPixels);
    }

    [Fact]
    public async Task A_probability_equal_to_the_threshold_is_a_defect_and_a_defect_without_a_type_is_accepted()
    {
        Answer(HttpStatusCode.OK, PredictionJson(isDefect: "true", probability: "0.5", threshold: "0.5", defectType: "null"));

        MlPrediction atThreshold = await _client.PredictPathAsync(SessionId, "a/b.png");

        Assert.True(atThreshold.IsDefect);
        Assert.Null(atThreshold.DefectType);
    }

    [Fact]
    public async Task A_probability_equal_to_the_threshold_that_is_called_ok_is_refused()
    {
        Answer(HttpStatusCode.OK, PredictionJson(isDefect: "false", probability: "0.5", threshold: "0.5", defectType: "null"));

        MlServerException ex = await Assert.ThrowsAsync<MlServerException>(() => _client.PredictPathAsync(SessionId, "a/b.png"));

        Assert.Equal(MlErrorKind.InvalidResponse, ex.Kind);
    }

    [Fact]
    public async Task An_ok_verdict_may_still_carry_a_map()
    {
        Answer(HttpStatusCode.OK, PredictionJson(isDefect: "false", probability: "0.1", defectType: "null", defectPixels: "9"));

        MlPrediction prediction = await _client.PredictPathAsync(SessionId, "a/b.png");

        Assert.False(prediction.IsDefect);
        Assert.NotNull(prediction.MaskPng);
        Assert.Equal(9, prediction.DefectPixels);
    }

    [Theory]
    [InlineData("")]
    [InlineData("nothex")]
    [InlineData("5F0C0C7E7A7B4F0C9A1D2E3F4A5B6C7D")]
    [InlineData("5f0c0c7e7a7b4f0c9a1d2e3f4a5b6c7d/../jobs")]
    [InlineData("5f0c0c7e7a7b4f0c9a1d2e3f4a5b6c7d?x=1")]
    [InlineData("../5f0c0c7e7a7b4f0c9a1d2e3f4a5b6c7")]
    public async Task A_session_id_that_is_not_32_lower_hex_never_reaches_a_url(string sessionId)
    {
        await Assert.ThrowsAsync<ArgumentException>(() => _client.PredictPathAsync(sessionId, "a/b.png"));
        await Assert.ThrowsAsync<ArgumentException>(() => _client.PredictImageAsync(sessionId, new byte[] { 1 }));
        await Assert.ThrowsAsync<ArgumentException>(() => _client.CloseInferenceAsync(sessionId));
        await Assert.ThrowsAsync<ArgumentException>(() => _client.PredictPathAsync(null!, "a/b.png"));
        Assert.Empty(_handler.Requests);
        Assert.Equal(0, _host.AcquireCalls);
    }

    [Fact]
    public async Task A_path_that_is_empty_or_too_long_is_refused_before_it_is_sent()
    {
        await Assert.ThrowsAsync<ArgumentException>(() => _client.PredictPathAsync(SessionId, ""));
        await Assert.ThrowsAsync<ArgumentException>(() => _client.PredictPathAsync(SessionId, null!));
        await Assert.ThrowsAsync<ArgumentException>(() => _client.PredictPathAsync(SessionId, new string('a', 1025)));
        Assert.Empty(_handler.Requests);

        Answer(HttpStatusCode.OK, OkJson());
        await _client.PredictPathAsync(SessionId, new string('a', 1024));
        Assert.Single(_handler.Requests);
    }

    // ----- predict by image

    [Fact]
    public async Task PredictImage_sends_the_bytes_as_image_png()
    {
        Answer(HttpStatusCode.OK, PredictionJson());
        byte[] png = [.. Convert.FromBase64String(PngBase64)];

        MlPrediction prediction = await _client.PredictImageAsync(SessionId, png);

        Assert.True(prediction.IsDefect);
        RecordedRequest request = Assert.Single(_handler.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal($"/inference/sessions/{SessionId}/predict", request.Uri.AbsolutePath);
        Assert.Equal("image/png", request.ContentType);
        Assert.Equal(png, request.BodyBytes);
        Assert.Equal("Bearer " + new string('a', 64), request.Authorization);
        AssertNoLeaseLeft();
    }

    [Fact]
    public async Task PredictImage_sends_a_slice_of_a_larger_buffer_as_it_is()
    {
        Answer(HttpStatusCode.OK, OkJson());
        byte[] buffer = [9, 9, 1, 2, 3, 9];

        await _client.PredictImageAsync(SessionId, buffer.AsMemory(2, 3));

        Assert.Equal([1, 2, 3], _handler.Requests[0].BodyBytes);
    }

    [Fact]
    public async Task PredictImage_refuses_an_empty_image_or_one_over_8_MiB_without_sending()
    {
        await Assert.ThrowsAsync<ArgumentException>(() => _client.PredictImageAsync(SessionId, ReadOnlyMemory<byte>.Empty));
        await Assert.ThrowsAsync<ArgumentException>(() => _client.PredictImageAsync(SessionId, new byte[(8 * 1024 * 1024) + 1]));
        Assert.Empty(_handler.Requests);
        Assert.Equal(0, _host.AcquireCalls);

        Answer(HttpStatusCode.OK, OkJson());
        await _client.PredictImageAsync(SessionId, new byte[8 * 1024 * 1024]);
        Assert.Equal(8 * 1024 * 1024, _handler.Requests[0].BodyBytes!.Length);
    }

    [Fact]
    public async Task A_cancelled_prediction_is_not_reported_as_a_server_failure()
    {
        _handler.EnqueueNever();
        using var cancellation = new CancellationTokenSource();

        Task<MlPrediction> predict = _client.PredictImageAsync(SessionId, new byte[] { 1 }, cancellation.Token);
        await TestWait.UntilAsync(() => _handler.RequestCount == 1, "the request to be sent");
        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => predict);
        AssertNoLeaseLeft();
    }

    [Fact]
    public async Task Predict_when_the_server_cannot_be_reached_is_unavailable()
    {
        _handler.EnqueueException(new HttpRequestException("connection refused"));

        MlServerException ex = await Assert.ThrowsAsync<MlServerException>(() => _client.PredictPathAsync(SessionId, "a/b.png"));

        Assert.Equal(MlErrorKind.Unavailable, ex.Kind);
    }

    // ----- validation of a prediction

    public static TheoryData<string, string> BrokenPredictions
    {
        get
        {
            string big = Convert.ToBase64String([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, .. new byte[1024 * 1024]]);
            return new TheoryData<string, string>
            {
                { "probability above 1", PredictionJson(probability: "1.0001") },
                { "probability below 0", PredictionJson(probability: "-0.0001") },
                { "threshold above 1", PredictionJson(threshold: "1.5", isDefect: "false") },
                { "threshold below 0", PredictionJson(threshold: "-0.5") },
                { "defect verdict under the threshold", PredictionJson(probability: "0.5", threshold: "0.8", isDefect: "true") },
                { "ok verdict over the threshold", PredictionJson(probability: "0.9", threshold: "0.8", isDefect: "false", defectType: "null") },
                { "negative patchcore score", PredictionJson(scores: """{"patchcore":-1,"segformer":0.5,"unetpp":0.5}""") },
                { "segformer score above 1", PredictionJson(scores: """{"patchcore":1,"segformer":1.5,"unetpp":0.5}""") },
                { "unetpp score below 0", PredictionJson(scores: """{"patchcore":1,"segformer":0.5,"unetpp":-0.5}""") },
                { "missing unetpp score", PredictionJson(scores: """{"patchcore":1,"segformer":0.5}""") },
                { "null scores", PredictionJson(scores: "null") },
                { "scores as a number", PredictionJson(scores: "3") },
                { "negative defect pixels", PredictionJson(defectPixels: "-1", mask: "null", defectType: "null") },
                { "more defect pixels than the image has", PredictionJson(defectPixels: "262145") },
                { "negative inference time", PredictionJson(inferenceMs: "-1") },
                { "inference time over 600000", PredictionJson(inferenceMs: "600001") },
                { "defect type 0", PredictionJson(defectType: "0") },
                { "defect type 256", PredictionJson(defectType: "256") },
                { "defect type on an ok verdict", PredictionJson(isDefect: "false", probability: "0.1", defectType: "2") },
                { "defect type without pixels", PredictionJson(defectType: "2", defectPixels: "0", mask: "null") },
                { "pixels without a map", PredictionJson(mask: "null") },
                { "a map without pixels", PredictionJson(defectPixels: "0", defectType: "null") },
                { "an empty map", PredictionJson(mask: "\"\"") },
                { "a map that is not base64", PredictionJson(mask: "\"***not base64***\"") },
                { "a map that is base64 of something else", PredictionJson(mask: "\"" + Convert.ToBase64String("hello world"u8) + "\"") },
                { "a map over the size cap", PredictionJson(mask: "\"" + big + "\"") },
                { "a map that is a number", PredictionJson(mask: "5") },
                { "a map of the right length without the PNG signature", PredictionJson(mask: "\"" + Convert.ToBase64String(new byte[200]) + "\"") },
                { "a map with the signature cut short", PredictionJson(mask: "\"" + Convert.ToBase64String([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A]) + "\"") },
                { "a map one byte over the cap", PredictionJson(mask: "\"" + Convert.ToBase64String([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, .. new byte[1024 * 1024 - 7]]) + "\"") },
                { "a map with spaces inside the base64", PredictionJson(mask: "\"" + PngBase64.Insert(4, " ") + "\"") },
                { "no is_defect", """{"defect_probability":0.9,"threshold":0.8,"defect_type":null,"scores":{"patchcore":1,"segformer":0.5,"unetpp":0.5},"defect_pixels":0,"mask_png":null,"inference_ms":1}""" },
                { "no inference_ms", """{"is_defect":false,"defect_probability":0.1,"threshold":0.8,"defect_type":null,"scores":{"patchcore":1,"segformer":0.5,"unetpp":0.5},"defect_pixels":0,"mask_png":null}""" },
                { "no defect_type field", """{"is_defect":false,"defect_probability":0.1,"threshold":0.8,"scores":{"patchcore":1,"segformer":0.5,"unetpp":0.5},"defect_pixels":0,"mask_png":null,"inference_ms":1}""" },
                { "a string probability", PredictionJson(probability: "\"0.9\"") },
                { "null", "null" },
                { "an array", "[]" },
                { "not json", "not json" },
            };
        }
    }

    [Theory]
    [MemberData(nameof(BrokenPredictions))]
    public async Task A_prediction_that_breaks_the_contract_is_an_invalid_response(string what, string json)
    {
        Assert.NotEmpty(what);
        Answer(HttpStatusCode.OK, json);
        Answer(HttpStatusCode.OK, json);

        MlServerException byPath = await Assert.ThrowsAsync<MlServerException>(() => _client.PredictPathAsync(SessionId, "a/b.png"));
        MlServerException byImage = await Assert.ThrowsAsync<MlServerException>(() => _client.PredictImageAsync(SessionId, new byte[] { 1 }));

        Assert.Equal((MlErrorKind.InvalidResponse, MlErrorKind.InvalidResponse), (byPath.Kind, byImage.Kind));
        AssertNoLeaseLeft();
    }

    [Fact]
    public async Task A_prediction_in_a_content_type_other_than_json_is_an_invalid_response()
    {
        _handler.Enqueue(HttpStatusCode.OK, PredictionJson(), "text/plain");

        MlServerException ex = await Assert.ThrowsAsync<MlServerException>(() => _client.PredictPathAsync(SessionId, "a/b.png"));

        Assert.Equal(MlErrorKind.InvalidResponse, ex.Kind);
    }

    [Fact]
    public async Task The_biggest_map_the_cap_allows_is_accepted()
    {
        // A worst-case PNG of a 512 x 512 one-channel image is about 270 KB; the cap is 1 MiB.
        string mask = Convert.ToBase64String([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, .. new byte[(1024 * 1024) - 8]]);
        Answer(HttpStatusCode.OK, PredictionJson(mask: "\"" + mask + "\""));

        MlPrediction prediction = await _client.PredictPathAsync(SessionId, "a/b.png");

        Assert.Equal(1024 * 1024, prediction.GetMaskBytes()!.Length);
    }

    [Fact]
    public async Task Numbers_in_a_prediction_are_read_with_the_invariant_culture()
    {
        CultureInfo previous = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = new CultureInfo("ro-RO");
        try
        {
            Answer(HttpStatusCode.OK, PredictionJson(probability: "0.9731"));

            MlPrediction prediction = await _client.PredictPathAsync(SessionId, "a/b.png");

            Assert.Equal(0.9731, prediction.DefectProbability);
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    // ----- close

    [Fact]
    public async Task Close_sends_delete_and_accepts_closed_true()
    {
        Answer(HttpStatusCode.OK, """{"closed":true}""");

        await _client.CloseInferenceAsync(SessionId);

        RecordedRequest request = Assert.Single(_handler.Requests);
        Assert.Equal(HttpMethod.Delete, request.Method);
        Assert.Equal($"/inference/sessions/{SessionId}", request.Uri.AbsolutePath);
        Assert.Null(request.Body);
        AssertNoLeaseLeft();
    }

    [Theory]
    [InlineData("""{"closed":false}""")]
    [InlineData("""{}""")]
    [InlineData("""{"closed":null}""")]
    [InlineData("null")]
    public async Task Close_rejects_an_answer_that_is_not_closed_true(string json)
    {
        Answer(HttpStatusCode.OK, json);

        MlServerException ex = await Assert.ThrowsAsync<MlServerException>(() => _client.CloseInferenceAsync(SessionId));

        Assert.Equal(MlErrorKind.InvalidResponse, ex.Kind);
    }

    // ----- the rest of the contract that changed

    [Fact]
    public async Task Health_reads_the_inspection_session_id_and_still_reads_an_answer_without_it()
    {
        Answer(HttpStatusCode.OK, $$"""{"status":"ok","api_version":1,"server_version":"0.7.0","uptime_seconds":1.5,"torch_loaded":true,"active_job_id":null,"inference_session_id":"{{SessionId}}"}""");
        Answer(HttpStatusCode.OK, """{"status":"ok","api_version":1,"server_version":"0.7.0","uptime_seconds":1.5,"torch_loaded":true,"active_job_id":null,"inference_session_id":null}""");
        Answer(HttpStatusCode.OK, """{"status":"ok","api_version":1,"server_version":"0.6.0","uptime_seconds":1.5,"torch_loaded":false,"active_job_id":null}""");

        Assert.Equal(SessionId, (await _client.GetHealthAsync()).InferenceSessionId);
        Assert.Null((await _client.GetHealthAsync()).InferenceSessionId);
        Assert.Null((await _client.GetHealthAsync()).InferenceSessionId);
    }

    [Fact]
    public void The_hashes_are_well_formed_only_when_every_one_is_64_lower_hex()
    {
        Assert.True(Hashes.IsWellFormed());
        Assert.False((Hashes with { Meta = new string('A', 64) }).IsWellFormed());
        Assert.False((Hashes with { Meta = null! }).IsWellFormed());
        Assert.False((Hashes with { Unetpp = new string('a', 63) }).IsWellFormed());
    }

    [Fact]
    public void Session_ids_have_the_form_of_job_ids()
    {
        Assert.True(MlApi.IsValidSessionId(SessionId));
        Assert.False(MlApi.IsValidSessionId(SessionId.ToUpperInvariant()));
        Assert.False(MlApi.IsValidSessionId(null));
        Assert.False(MlApi.IsValidSessionId(SessionId + "0"));
    }
}
