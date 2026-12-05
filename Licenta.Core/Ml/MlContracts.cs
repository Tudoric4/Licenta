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

    /// <summary>
    /// The job of step 8: measures a stored model on a list of test images with exactly the code
    /// the training measures its model with (docs/feedback.md). Its stages are
    /// <see cref="StageLoadingModels"/> and <see cref="StageTesting"/>.
    /// </summary>
    public const string ModelEvaluationJob = "model_evaluation";

    /// <summary>
    /// Code a failed <see cref="ModelEvaluationJob"/> job reports when a file of the model is
    /// missing, differs from its hash or is not valid. The job also fails with
    /// <see cref="ErrorDatasetUnreadable"/>, <see cref="ErrorTorchUnavailable"/>,
    /// <see cref="ErrorOutOfMemory"/> and <see cref="ErrorInternal"/>.
    /// </summary>
    public const string ErrorModelUnavailable = "model_unavailable";

    /// <summary>Largest working copy the server accepts (PNG, 512 x 512), in bytes.</summary>
    public const int MaxInferenceImageBytes = 8 * 1024 * 1024;

    /// <summary>Longest relative path of a working copy sent to <c>predict</c>.</summary>
    public const int MaxInferencePathLength = 1024;

    /// <summary>Largest defect-map PNG (512 x 512, one 8-bit channel) accepted in an answer; the worst case is about 270 KB.</summary>
    public const int MaxMaskBytes = 1024 * 1024;

    /// <summary>Largest <c>ClassIndex</c> of a defect type.</summary>
    public const int MaxClassIndex = 255;

    /// <summary>Pixels of a 512 x 512 working copy: the largest <c>defect_pixels</c>.</summary>
    public const int MaxDefectPixels = 512 * 512;

    /// <summary>Largest <c>inference_ms</c> accepted (the history column has the same limit).</summary>
    public const int MaxInferenceMs = 600_000;

    /// <summary>A job id is 32 lower-case hexadecimal digits; anything else never reaches a URL.</summary>
    public static bool IsValidJobId(string? id) => IsHex32(id);

    /// <summary>An inspection session id has the same form as a job id.</summary>
    public static bool IsValidSessionId(string? id) => IsHex32(id);

    private static bool IsHex32(string? id) => IsLowerHex(id, 32);

    /// <summary>True when <paramref name="value"/> is exactly <paramref name="length"/> lower-case hexadecimal digits.</summary>
    internal static bool IsLowerHex(string? value, int length)
    {
        if (value is null || value.Length != length)
        {
            return false;
        }

        foreach (char c in value)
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
    string? ActiveJobId,
    string? InferenceSessionId = null);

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

/// <summary>The SHA-256 (64 lower-case hex digits) of the four files of a model, as recorded in the database.</summary>
public sealed record MlModelHashes(string Patchcore, string Segformer, string Unetpp, string Meta)
{
    /// <summary>True when every hash is 64 lower-case hexadecimal digits.</summary>
    public bool IsWellFormed() => MlApi.IsLowerHex(Patchcore, 64) && MlApi.IsLowerHex(Segformer, 64) && MlApi.IsLowerHex(Unetpp, 64) && MlApi.IsLowerHex(Meta, 64);
}

/// <summary><c>POST /inference/sessions</c> answer: a model loaded on the server, gated by the contract of <c>docs/api.md</c>.</summary>
/// <param name="SessionId">32 lower-case hex digits.</param>
/// <param name="Device"><c>cuda</c> or <c>cpu</c>.</param>
/// <param name="Classes"><c>ClassIndex</c> of the defect types the model knows.</param>
/// <param name="Threshold">The decision threshold of the model, between 0 and 1.</param>
public sealed record MlInferenceSession(
    string SessionId,
    string Device,
    IReadOnlyList<int> Classes,
    double Threshold,
    int LoadMs,
    int WarmupMs);

/// <summary>The image score of each of the three models of a prediction.</summary>
/// <param name="Patchcore">Anomaly score, 0 or more.</param>
/// <param name="Segformer">Largest defect probability of the network, between 0 and 1.</param>
/// <param name="Unetpp">Largest defect probability of the network, between 0 and 1.</param>
public sealed record MlModelScores(double Patchcore, double Segformer, double Unetpp);

/// <summary>
/// <c>predict</c> answer. Everything in it was checked by the client before it was returned:
/// probability and threshold in [0, 1], <see cref="IsDefect"/> equal to
/// <c>probability >= threshold</c>, a defect type only with a DEFECT verdict and defect pixels,
/// and a defect map that is valid base64 of a PNG, present exactly when there are defect pixels.
/// </summary>
/// <param name="DefectType"><c>ClassIndex</c> of the type with the largest area; null for OK or when no pixel is marked.</param>
/// <param name="DefectPixels">Pixels that are not background in the combined map of the two segmentations.</param>
/// <param name="MaskPng">One-channel 8-bit 512 x 512 PNG (value = <c>ClassIndex</c>, 0 background) in base64; null when <paramref name="DefectPixels"/> is 0.</param>
/// <param name="InferenceMs">The server's compute time only.</param>
public sealed record MlPrediction(
    bool IsDefect,
    double DefectProbability,
    double Threshold,
    int? DefectType,
    MlModelScores Scores,
    int DefectPixels,
    string? MaskPng,
    int InferenceMs)
{
    /// <summary>The defect map as PNG bytes; null when there is none.</summary>
    public byte[]? GetMaskBytes() => MaskPng is null ? null : Convert.FromBase64String(MaskPng);
}

internal sealed record MlInferenceClosed(bool Closed);

internal sealed record MlPredictPathRequest(string Path);

internal sealed record MlOpenSessionRequest(string ModelDir, MlModelHashes Sha256);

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
[JsonSerializable(typeof(MlModelHashes))]
[JsonSerializable(typeof(MlInferenceSession))]
[JsonSerializable(typeof(MlPrediction))]
[JsonSerializable(typeof(MlInferenceClosed))]
[JsonSerializable(typeof(MlPredictPathRequest))]
[JsonSerializable(typeof(MlOpenSessionRequest))]
[JsonSerializable(typeof(MlStartJobRequest))]
[JsonSerializable(typeof(MlShutdownResponse))]
[JsonSerializable(typeof(MlErrorResponse))]
internal sealed partial class MlJsonContext : JsonSerializerContext;
