using System.Text.Json;
using System.Text.Json.Serialization;

namespace Licenta.Core.Ml;

// The types of docs/api.md. Field names are snake_case on the wire (see MlJsonContext).

/// <summary>Constants of the contract.</summary>
public static class MlApi
{
    /// <summary>The contract version this build speaks; a server with another one is refused.</summary>
    public const int Version = 1;

    /// <summary>The only job kind of step 3: verifies that PyTorch is installed and can use the GPU.</summary>
    public const string EnvironmentCheckJob = "environment_check";

    /// <summary>Stages reported by the <see cref="EnvironmentCheckJob"/> job.</summary>
    public const string StageLoadingTorch = "loading_torch";
    public const string StageCheckingCuda = "checking_cuda";
    public const string StageTestingGpu = "testing_gpu";

    /// <summary>The job of step 5: evaluates the dataset of a project (docs/evaluare-dataset.md).</summary>
    public const string DatasetEvaluationJob = "dataset_evaluation";

    /// <summary>Stages reported by the <see cref="DatasetEvaluationJob"/> job.</summary>
    public const string StageReadingImages = "reading_images";
    public const string StageChecking = "checking";
    public const string StageLoadingModel = "loading_model";
    public const string StageExtractingFeatures = "extracting_features";
    public const string StageCheckingDiversity = "checking_diversity";
    public const string StageEstimating = "estimating";

    /// <summary>The job of step 6: trains the models of a project and measures them on its fixed test set (docs/antrenare.md).</summary>
    public const string TrainingJob = "training";

    /// <summary>Stages reported by the <see cref="TrainingJob"/> job, in order (it starts with <see cref="StageReadingImages"/>).</summary>
    public const string StageLoadingModels = "loading_models";
    public const string StagePatchcoreFolds = "patchcore_folds";
    public const string StageSegformerFolds = "segformer_folds";
    public const string StageUnetppFolds = "unetpp_folds";
    public const string StageMetaModel = "meta_model";
    public const string StagePatchcoreFinal = "patchcore_final";
    public const string StageSegformerFinal = "segformer_final";
    public const string StageUnetppFinal = "unetpp_final";
    public const string StageTesting = "testing";
    public const string StageSaving = "saving";

    /// <summary>Codes a failed <see cref="TrainingJob"/> job reports in <c>error.code</c>.</summary>
    public const string ErrorNotEnoughData = "not_enough_data";
    public const string ErrorDatasetUnreadable = "dataset_unreadable";
    public const string ErrorTorchUnavailable = "torch_unavailable";
    public const string ErrorWeightsUnavailable = "weights_unavailable";
    public const string ErrorOutOfMemory = "out_of_memory";
    public const string ErrorOutputUnavailable = "output_unavailable";
    public const string ErrorInternal = "internal_error";

    /// <summary>A job id is 32 lower-case hexadecimal digits; anything else never reaches a URL.</summary>
    public static bool IsValidJobId(string? id)
    {
        if (id is not { Length: 32 })
        {
            return false;
        }

        foreach (char c in id)
        {
            if (c is not ((>= '0' and <= '9') or (>= 'a' and <= 'f')))
            {
                return false;
            }
        }

        return true;
    }
}

/// <summary><c>GET /health</c>.</summary>
public sealed record MlHealth(
    string Status,
    int ApiVersion,
    string ServerVersion,
    double UptimeSeconds,
    bool TorchLoaded,
    string? ActiveJobId);

/// <summary><c>GET /gpu</c>: the first NVIDIA card, read through NVML. Everything but <see cref="Available"/> is null without one.</summary>
public sealed record MlGpuInfo(
    bool Available,
    string? Reason,
    string? Name,
    int? VramTotalMb,
    int? VramFreeMb,
    int? VramUsedMb,
    string? DriverVersion,
    string? CudaDriverVersion,
    int? TemperatureC,
    int? UtilizationPercent);

[JsonConverter(typeof(MlJobStateConverter))]
public enum MlJobState
{
    [JsonStringEnumMemberName("queued")]
    Queued,

    [JsonStringEnumMemberName("running")]
    Running,

    [JsonStringEnumMemberName("succeeded")]
    Succeeded,

    [JsonStringEnumMemberName("failed")]
    Failed,

    [JsonStringEnumMemberName("cancelled")]
    Cancelled,
}

/// <summary>
/// Reads a job state only from one of the five names of the contract. The stock converter also
/// accepts numbers, which would let an undefined state through as "not finished".
/// </summary>
internal sealed class MlJobStateConverter() : JsonStringEnumConverter<MlJobState>(namingPolicy: null, allowIntegerValues: false);

/// <summary>Error of a failed job or of a refused request. Only <see cref="Code"/> is stable; the message is for the log.</summary>
public sealed record MlError(string Code, string Message);

/// <summary>A long-running operation of the server.</summary>
public sealed record MlJob(
    string Id,
    string Kind,
    MlJobState State,
    double Progress,
    string? Stage,
    DateTimeOffset CreatedAt,
    DateTimeOffset? StartedAt,
    DateTimeOffset? FinishedAt,
    JsonElement? Result,
    MlError? Error)
{
    /// <summary>True in the final states: succeeded, failed, cancelled.</summary>
    [JsonIgnore]
    public bool IsFinished => State is MlJobState.Succeeded or MlJobState.Failed or MlJobState.Cancelled;

    /// <summary>The result of a succeeded <see cref="MlApi.EnvironmentCheckJob"/> job; null for anything else.</summary>
    public MlEnvironmentReport? ReadEnvironmentReport()
    {
        if (State != MlJobState.Succeeded || Kind != MlApi.EnvironmentCheckJob || Result is not { ValueKind: JsonValueKind.Object } result)
        {
            return null;
        }

        try
        {
            return result.Deserialize(MlJsonContext.Default.MlEnvironmentReport);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

/// <summary>Result of the <see cref="MlApi.EnvironmentCheckJob"/> job.</summary>
public sealed record MlEnvironmentReport(
    bool TorchInstalled,
    string? TorchVersion,
    bool? CudaAvailable,
    string? CudaVersion,
    string? DeviceName,
    bool GpuTestPassed);

internal sealed record MlStartJobRequest(string Kind, JsonElement? Params);

internal sealed record MlShutdownResponse(string Status);

internal sealed record MlErrorResponse(MlError Error);

/// <summary>
/// Source-generated (no reflection) JSON for the contract. A response that lacks a field of the
/// contract, or has null where the contract has a value, is rejected instead of being filled
/// with defaults.
/// </summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    RespectRequiredConstructorParameters = true,
    RespectNullableAnnotations = true)]
[JsonSerializable(typeof(MlHealth))]
[JsonSerializable(typeof(MlGpuInfo))]
[JsonSerializable(typeof(MlJob))]
[JsonSerializable(typeof(MlEnvironmentReport))]
[JsonSerializable(typeof(MlStartJobRequest))]
[JsonSerializable(typeof(MlShutdownResponse))]
[JsonSerializable(typeof(MlErrorResponse))]
internal sealed partial class MlJsonContext : JsonSerializerContext;
