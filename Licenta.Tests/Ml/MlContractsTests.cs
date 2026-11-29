using System.Text.Json;
using Licenta.Core.Ml;

namespace Licenta.Tests.Ml;

/// <summary>The JSON samples of docs/api.md against the records of the client, through the source-generated context.</summary>
public sealed class MlContractsTests
{
    private const string ValidId = "5f0c0c7e7a7b4f0c9a1d2e3f4a5b6c7d";

    private static T Read<T>(string json, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> info) =>
        JsonSerializer.Deserialize(json, info) ?? throw new InvalidOperationException("null body");

    private static JsonElement Parse(string json)
    {
        using JsonDocument document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    private static string JobJson(
        string state = "running",
        string kind = "environment_check",
        string id = ValidId,
        string progress = "0.5",
        string stage = "\"loading_torch\"",
        string startedAt = "\"2026-11-30T10:15:00.130Z\"",
        string finishedAt = "null",
        string result = "null",
        string error = "null") =>
        $$"""
        {
          "id": "{{id}}",
          "kind": "{{kind}}",
          "state": "{{state}}",
          "progress": {{progress}},
          "stage": {{stage}},
          "created_at": "2026-11-30T10:15:00.123Z",
          "started_at": {{startedAt}},
          "finished_at": {{finishedAt}},
          "result": {{result}},
          "error": {{error}}
        }
        """;

    private static MlJob JobWith(MlJobState state, string kind = "environment_check", string result = "null") =>
        Read(JobJson(state: StateName(state), kind: kind, result: result), MlJsonContext.Default.MlJob);

    private static string StateName(MlJobState state) => state switch
    {
        MlJobState.Queued => "queued",
        MlJobState.Running => "running",
        MlJobState.Succeeded => "succeeded",
        MlJobState.Failed => "failed",
        MlJobState.Cancelled => "cancelled",
        _ => throw new ArgumentOutOfRangeException(nameof(state)),
    };

    // ----- /health

    [Fact]
    public void Health_sample_of_the_documentation_is_read()
    {
        const string json = """
            {
              "status": "ok",
              "api_version": 1,
              "server_version": "0.3.0",
              "uptime_seconds": 12.4,
              "torch_loaded": false,
              "active_job_id": null
            }
            """;

        MlHealth health = Read(json, MlJsonContext.Default.MlHealth);

        Assert.Equal(new MlHealth("ok", 1, "0.3.0", 12.4, false, null), health);
    }

    [Fact]
    public void Health_with_an_active_job_keeps_its_id()
    {
        const string json = """{"status":"ok","api_version":1,"server_version":"0.3.0","uptime_seconds":1,"torch_loaded":true,"active_job_id":"5f0c0c7e7a7b4f0c9a1d2e3f4a5b6c7d"}""";

        MlHealth health = Read(json, MlJsonContext.Default.MlHealth);

        Assert.True(health.TorchLoaded);
        Assert.Equal(ValidId, health.ActiveJobId);
    }

    [Fact]
    public void Health_without_the_api_version_is_rejected()
    {
        const string json = """{"status":"ok","server_version":"0.3.0","uptime_seconds":12.4,"torch_loaded":false,"active_job_id":null}""";

        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize(json, MlJsonContext.Default.MlHealth));
    }

    [Fact]
    public void Health_with_null_for_a_required_text_is_rejected()
    {
        const string json = """{"status":null,"api_version":1,"server_version":"0.3.0","uptime_seconds":12.4,"torch_loaded":false,"active_job_id":null}""";

        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize(json, MlJsonContext.Default.MlHealth));
    }

    [Fact]
    public void Health_with_null_for_a_required_number_is_rejected()
    {
        const string json = """{"status":"ok","api_version":null,"server_version":"0.3.0","uptime_seconds":12.4,"torch_loaded":false,"active_job_id":null}""";

        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize(json, MlJsonContext.Default.MlHealth));
    }

    [Fact]
    public void Health_with_a_camel_case_name_is_not_accepted()
    {
        // "apiVersion" is not "api_version": the required field is missing.
        const string json = """{"status":"ok","apiVersion":1,"server_version":"0.3.0","uptime_seconds":12.4,"torch_loaded":false,"active_job_id":null}""";

        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize(json, MlJsonContext.Default.MlHealth));
    }

    [Fact]
    public void Health_is_written_with_snake_case_names()
    {
        string json = JsonSerializer.Serialize(new MlHealth("ok", 1, "0.3.0", 1.5, true, null), MlJsonContext.Default.MlHealth);

        using JsonDocument document = JsonDocument.Parse(json);
        JsonElement root = document.RootElement;
        Assert.Equal(1, root.GetProperty("api_version").GetInt32());
        Assert.Equal("0.3.0", root.GetProperty("server_version").GetString());
        Assert.Equal(1.5, root.GetProperty("uptime_seconds").GetDouble());
        Assert.True(root.GetProperty("torch_loaded").GetBoolean());
        Assert.False(root.TryGetProperty("active_job_id", out _), "null values are not written");
    }

    // ----- /gpu

    [Fact]
    public void Gpu_sample_of_the_documentation_is_read()
    {
        const string json = """
            {
              "available": true,
              "reason": null,
              "name": "NVIDIA GeForce RTX 4060 Laptop GPU",
              "vram_total_mb": 8188,
              "vram_free_mb": 7116,
              "vram_used_mb": 841,
              "driver_version": "617.42",
              "cuda_driver_version": "13.0",
              "temperature_c": 47,
              "utilization_percent": 3
            }
            """;

        MlGpuInfo gpu = Read(json, MlJsonContext.Default.MlGpuInfo);

        Assert.Equal(
            new MlGpuInfo(true, null, "NVIDIA GeForce RTX 4060 Laptop GPU", 8188, 7116, 841, "617.42", "13.0", 47, 3),
            gpu);
    }

    [Theory]
    [InlineData("nvml_unavailable")]
    [InlineData("no_device")]
    public void Gpu_without_a_card_has_nulls_everywhere_but_the_reason(string reason)
    {
        string json = $$"""
            {
              "available": false,
              "reason": "{{reason}}",
              "name": null,
              "vram_total_mb": null,
              "vram_free_mb": null,
              "vram_used_mb": null,
              "driver_version": null,
              "cuda_driver_version": null,
              "temperature_c": null,
              "utilization_percent": null
            }
            """;

        MlGpuInfo gpu = Read(json, MlJsonContext.Default.MlGpuInfo);

        Assert.Equal(new MlGpuInfo(false, reason, null, null, null, null, null, null, null, null), gpu);
    }

    [Fact]
    public void Gpu_may_lack_temperature_and_utilization()
    {
        const string json = """
            {"available":true,"reason":null,"name":"GPU","vram_total_mb":8188,"vram_free_mb":7000,"vram_used_mb":1188,"driver_version":"1","cuda_driver_version":"13.0","temperature_c":null,"utilization_percent":null}
            """;

        MlGpuInfo gpu = Read(json, MlJsonContext.Default.MlGpuInfo);

        Assert.True(gpu.Available);
        Assert.Null(gpu.TemperatureC);
        Assert.Null(gpu.UtilizationPercent);
        Assert.Equal(8188, gpu.VramTotalMb);
    }

    [Fact]
    public void Gpu_without_the_available_flag_is_rejected()
    {
        const string json = """{"reason":null,"name":null,"vram_total_mb":null,"vram_free_mb":null,"vram_used_mb":null,"driver_version":null,"cuda_driver_version":null,"temperature_c":null,"utilization_percent":null}""";

        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize(json, MlJsonContext.Default.MlGpuInfo));
    }

    [Fact]
    public void Gpu_with_null_available_is_rejected()
    {
        const string json = """{"available":null,"reason":null,"name":null,"vram_total_mb":null,"vram_free_mb":null,"vram_used_mb":null,"driver_version":null,"cuda_driver_version":null,"temperature_c":null,"utilization_percent":null}""";

        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize(json, MlJsonContext.Default.MlGpuInfo));
    }

    // ----- jobs

    [Fact]
    public void Job_sample_of_the_documentation_is_read()
    {
        const string json = """
            {
              "id": "5f0c0c7e7a7b4f0c9a1d2e3f4a5b6c7d",
              "kind": "environment_check",
              "state": "running",
              "progress": 0.5,
              "stage": "loading_torch",
              "created_at": "2026-11-30T10:15:00.123Z",
              "started_at": "2026-11-30T10:15:00.130Z",
              "finished_at": null,
              "result": null,
              "error": null
            }
            """;

        MlJob job = Read(json, MlJsonContext.Default.MlJob);

        Assert.Equal(ValidId, job.Id);
        Assert.Equal("environment_check", job.Kind);
        Assert.Equal(MlJobState.Running, job.State);
        Assert.Equal(0.5, job.Progress);
        Assert.Equal("loading_torch", job.Stage);
        Assert.Equal(new DateTimeOffset(2026, 11, 30, 10, 15, 0, 123, TimeSpan.Zero), job.CreatedAt);
        Assert.Equal(new DateTimeOffset(2026, 11, 30, 10, 15, 0, 130, TimeSpan.Zero), job.StartedAt);
        Assert.Null(job.FinishedAt);
        Assert.Null(job.Result);
        Assert.Null(job.Error);
    }

    [Fact]
    public void A_queued_job_has_no_start_time_and_no_stage()
    {
        MlJob job = Read(JobJson(state: "queued", progress: "0", stage: "null", startedAt: "null"), MlJsonContext.Default.MlJob);

        Assert.Equal(MlJobState.Queued, job.State);
        Assert.Null(job.StartedAt);
        Assert.Null(job.Stage);
    }

    [Fact]
    public void A_succeeded_job_carries_its_result_object()
    {
        MlJob job = Read(
            JobJson(
                state: "succeeded",
                progress: "1",
                stage: "null",
                finishedAt: "\"2026-11-30T10:15:05.000Z\"",
                result: """{"torch_installed":true,"torch_version":"2.15.0+cu130","cuda_available":true,"cuda_version":"13.0","device_name":"GPU","gpu_test_passed":true}"""),
            MlJsonContext.Default.MlJob);

        Assert.Equal(MlJobState.Succeeded, job.State);
        Assert.Equal(new DateTimeOffset(2026, 11, 30, 10, 15, 5, TimeSpan.Zero), job.FinishedAt);
        Assert.NotNull(job.Result);
        Assert.Equal(JsonValueKind.Object, job.Result!.Value.ValueKind);
        Assert.True(job.Result.Value.GetProperty("torch_installed").GetBoolean());
    }

    [Fact]
    public void A_failed_job_carries_its_error()
    {
        MlJob job = Read(
            JobJson(
                state: "failed",
                progress: "0.4",
                stage: "null",
                finishedAt: "\"2026-11-30T10:15:05.000Z\"",
                error: """{"code":"internal_error","message":"The job failed."}"""),
            MlJsonContext.Default.MlJob);

        Assert.Equal(MlJobState.Failed, job.State);
        Assert.Equal(new MlError("internal_error", "The job failed."), job.Error);
        Assert.Null(job.Result);
    }

    [Fact]
    public void A_cancelled_job_is_read()
    {
        MlJob job = Read(JobJson(state: "cancelled", finishedAt: "\"2026-11-30T10:15:05.000Z\""), MlJsonContext.Default.MlJob);

        Assert.Equal(MlJobState.Cancelled, job.State);
    }

    [Theory]
    [InlineData("queued", MlJobState.Queued)]
    [InlineData("running", MlJobState.Running)]
    [InlineData("succeeded", MlJobState.Succeeded)]
    [InlineData("failed", MlJobState.Failed)]
    [InlineData("cancelled", MlJobState.Cancelled)]
    public void Job_state_strings_map_to_the_enum(string text, MlJobState expected)
    {
        Assert.Equal(expected, Read(JobJson(state: text), MlJsonContext.Default.MlJob).State);
    }

    [Theory]
    [InlineData("Running")]
    [InlineData("RUNNING")]
    [InlineData("canceled")]
    [InlineData("done")]
    [InlineData("")]
    public void An_unknown_state_string_is_rejected(string text)
    {
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize(JobJson(state: text), MlJsonContext.Default.MlJob));
    }

    [Theory]
    [InlineData("1")]
    [InlineData("99")]
    [InlineData("\"1\"")]
    [InlineData("null")]
    public void A_state_that_is_a_number_is_rejected(string rawJsonValue)
    {
        string json = JobJson(state: "running").Replace("\"running\"", rawJsonValue, StringComparison.Ordinal);

        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize(json, MlJsonContext.Default.MlJob));
    }

    [Fact]
    public void Job_states_are_written_as_their_documented_strings()
    {
        foreach (MlJobState state in Enum.GetValues<MlJobState>())
        {
            string json = JsonSerializer.Serialize(JobWith(state), MlJsonContext.Default.MlJob);

            using JsonDocument document = JsonDocument.Parse(json);
            Assert.Equal(StateName(state), document.RootElement.GetProperty("state").GetString());
            Assert.False(document.RootElement.TryGetProperty("is_finished", out _));
            Assert.True(document.RootElement.TryGetProperty("created_at", out _));
        }
    }

    [Fact]
    public void A_job_without_an_id_is_rejected()
    {
        string json = JobJson().Replace($"\"id\": \"{ValidId}\",", string.Empty, StringComparison.Ordinal);

        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize(json, MlJsonContext.Default.MlJob));
    }

    [Fact]
    public void A_job_with_a_null_id_is_rejected()
    {
        string json = JobJson().Replace($"\"id\": \"{ValidId}\"", "\"id\": null", StringComparison.Ordinal);

        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize(json, MlJsonContext.Default.MlJob));
    }

    [Fact]
    public void A_job_with_a_null_progress_is_rejected()
    {
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize(JobJson(progress: "null"), MlJsonContext.Default.MlJob));
    }

    [Fact]
    public void A_job_with_a_text_progress_is_rejected()
    {
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize(JobJson(progress: "\"half\""), MlJsonContext.Default.MlJob));
    }

    [Fact]
    public void A_job_with_a_malformed_date_is_rejected()
    {
        string json = JobJson().Replace("2026-11-30T10:15:00.123Z", "yesterday", StringComparison.Ordinal);

        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize(json, MlJsonContext.Default.MlJob));
    }

    [Theory]
    [InlineData("queued", false)]
    [InlineData("running", false)]
    [InlineData("succeeded", true)]
    [InlineData("failed", true)]
    [InlineData("cancelled", true)]
    public void IsFinished_is_true_only_in_the_final_states(string state, bool expected)
    {
        Assert.Equal(expected, Read(JobJson(state: state), MlJsonContext.Default.MlJob).IsFinished);
    }

    // ----- environment_check result

    [Fact]
    public void Environment_report_installed_sample_is_read()
    {
        const string result = """
            {
              "torch_installed": true,
              "torch_version": "2.15.0+cu130",
              "cuda_available": true,
              "cuda_version": "13.0",
              "device_name": "NVIDIA GeForce RTX 4060 Laptop GPU",
              "gpu_test_passed": true
            }
            """;

        MlEnvironmentReport? report = JobWith(MlJobState.Succeeded, result: result).ReadEnvironmentReport();

        Assert.Equal(
            new MlEnvironmentReport(true, "2.15.0+cu130", true, "13.0", "NVIDIA GeForce RTX 4060 Laptop GPU", true),
            report);
    }

    [Fact]
    public void Environment_report_without_torch_is_read_with_nulls()
    {
        const string result = """
            {
              "torch_installed": false,
              "torch_version": null,
              "cuda_available": null,
              "cuda_version": null,
              "device_name": null,
              "gpu_test_passed": false
            }
            """;

        MlEnvironmentReport? report = JobWith(MlJobState.Succeeded, result: result).ReadEnvironmentReport();

        Assert.Equal(new MlEnvironmentReport(false, null, null, null, null, false), report);
    }

    [Fact]
    public void Environment_report_with_cpu_only_torch_is_read()
    {
        const string result = """{"torch_installed":true,"torch_version":"2.15.0+cpu","cuda_available":false,"cuda_version":null,"device_name":null,"gpu_test_passed":false}""";

        MlEnvironmentReport? report = JobWith(MlJobState.Succeeded, result: result).ReadEnvironmentReport();

        Assert.NotNull(report);
        Assert.True(report.TorchInstalled);
        Assert.False(report.CudaAvailable);
    }

    [Theory]
    [InlineData(MlJobState.Queued)]
    [InlineData(MlJobState.Running)]
    [InlineData(MlJobState.Failed)]
    [InlineData(MlJobState.Cancelled)]
    public void Environment_report_is_null_for_a_job_that_did_not_succeed(MlJobState state)
    {
        const string result = """{"torch_installed":true,"torch_version":"1","cuda_available":true,"cuda_version":"13.0","device_name":"GPU","gpu_test_passed":true}""";

        Assert.Null(JobWith(state, result: result).ReadEnvironmentReport());
    }

    [Fact]
    public void Environment_report_is_null_for_another_job_kind()
    {
        const string result = """{"torch_installed":true,"torch_version":"1","cuda_available":true,"cuda_version":"13.0","device_name":"GPU","gpu_test_passed":true}""";

        Assert.Null(JobWith(MlJobState.Succeeded, kind: "training", result: result).ReadEnvironmentReport());
    }

    [Fact]
    public void Environment_report_is_null_without_a_result()
    {
        Assert.Null(JobWith(MlJobState.Succeeded).ReadEnvironmentReport());
    }

    [Theory]
    [InlineData("[1,2,3]")]
    [InlineData("\"text\"")]
    [InlineData("42")]
    [InlineData("true")]
    public void Environment_report_is_null_when_the_result_is_not_an_object(string result)
    {
        Assert.Null(JobWith(MlJobState.Succeeded, result: result).ReadEnvironmentReport());
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"torch_installed":"yes","torch_version":null,"cuda_available":null,"cuda_version":null,"device_name":null,"gpu_test_passed":false}""")]
    [InlineData("""{"torch_installed":null,"torch_version":null,"cuda_available":null,"cuda_version":null,"device_name":null,"gpu_test_passed":false}""")]
    [InlineData("""{"torch_installed":true,"torch_version":"1","cuda_available":true,"cuda_version":"13.0","device_name":"GPU"}""")]
    public void Environment_report_is_null_when_the_result_is_malformed(string result)
    {
        Assert.Null(JobWith(MlJobState.Succeeded, result: result).ReadEnvironmentReport());
    }

    // ----- job ids

    [Theory]
    [InlineData("5f0c0c7e7a7b4f0c9a1d2e3f4a5b6c7d")]
    [InlineData("00000000000000000000000000000000")]
    [InlineData("ffffffffffffffffffffffffffffffff")]
    [InlineData("0123456789abcdef0123456789abcdef")]
    public void Valid_job_ids_are_accepted(string id)
    {
        Assert.True(MlApi.IsValidJobId(id));
    }

    [Theory]
    [InlineData("5F0C0C7E7A7B4F0C9A1D2E3F4A5B6C7D")]
    [InlineData("5f0c0c7e7a7b4f0c9a1d2e3f4a5b6c7")]
    [InlineData("5f0c0c7e7a7b4f0c9a1d2e3f4a5b6c7d0")]
    [InlineData("5f0c0c7e7a7b4f0c9a1d2e3f4a5b6c7g")]
    [InlineData("5f0c0c7e7a7b4f0c9a1d2e3f4a5b6c7 ")]
    [InlineData("")]
    [InlineData("../x")]
    [InlineData("..%2f..%2fshutdown")]
    [InlineData("5f0c0c7e7a7b4f0c/../../shutdown")]
    [InlineData("5f0c0c7e7a7b4f0c9a1d2e3f4a5b6c7\n")]
    [InlineData("５f0c0c7e7a7b4f0c9a1d2e3f4a5b6c7d")]
    public void Invalid_job_ids_are_rejected(string id)
    {
        Assert.False(MlApi.IsValidJobId(id));
    }

    [Fact]
    public void A_null_job_id_is_rejected()
    {
        Assert.False(MlApi.IsValidJobId(null));
    }

    // ----- requests

    [Fact]
    public void A_start_request_without_params_has_no_params_property()
    {
        string json = JsonSerializer.Serialize(new MlStartJobRequest("environment_check", null), MlJsonContext.Default.MlStartJobRequest);

        Assert.Equal("""{"kind":"environment_check"}""", json);
    }

    [Fact]
    public void A_start_request_with_params_writes_them_under_params()
    {
        JsonElement parameters = Parse("""{"epochs":3,"name":"x"}""");

        string json = JsonSerializer.Serialize(new MlStartJobRequest("training", parameters), MlJsonContext.Default.MlStartJobRequest);

        Assert.Equal("""{"kind":"training","params":{"epochs":3,"name":"x"}}""", json);
    }

    [Fact]
    public void A_start_request_with_empty_params_still_writes_the_object()
    {
        string json = JsonSerializer.Serialize(new MlStartJobRequest("training", Parse("{}")), MlJsonContext.Default.MlStartJobRequest);

        Assert.Equal("""{"kind":"training","params":{}}""", json);
    }

    // ----- error body and shutdown

    [Fact]
    public void The_error_body_of_the_documentation_is_read()
    {
        const string json = """{ "error": { "code": "job_not_found", "message": "The job does not exist." } }""";

        MlErrorResponse response = Read(json, MlJsonContext.Default.MlErrorResponse);

        Assert.Equal(new MlError("job_not_found", "The job does not exist."), response.Error);
    }

    [Fact]
    public void An_error_body_without_a_code_is_rejected()
    {
        const string json = """{ "error": { "message": "The job does not exist." } }""";

        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize(json, MlJsonContext.Default.MlErrorResponse));
    }

    [Fact]
    public void The_shutdown_answer_of_the_documentation_is_read()
    {
        Assert.Equal("shutting_down", Read("""{ "status": "shutting_down" }""", MlJsonContext.Default.MlShutdownResponse).Status);
    }

    [Fact]
    public void Contract_version_is_one_and_the_check_job_has_its_documented_names()
    {
        Assert.Equal(1, MlApi.Version);
        Assert.Equal("environment_check", MlApi.EnvironmentCheckJob);
        Assert.Equal("loading_torch", MlApi.StageLoadingTorch);
        Assert.Equal("checking_cuda", MlApi.StageCheckingCuda);
        Assert.Equal("testing_gpu", MlApi.StageTestingGpu);
    }
}
