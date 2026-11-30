using Licenta.Core.Dataset;

namespace Licenta.Core.Evaluation;

// The report of a dataset evaluation (docs/evaluare-dataset.md, docs/api.md). The ML server
// sends codes and numbers only; every text shown to the user is composed from resources.

/// <summary>Red blocks training, yellow allows it with a recorded warning, green allows it.</summary>
public enum EvaluationVerdict
{
    Red,
    Yellow,
    Green,
}

public enum FindingSeverity
{
    Error,
    Warning,
    Info,
}

/// <summary>The four groups of checks, plus the environment (a group of findings only, never scored).</summary>
public enum EvaluationGroup
{
    Quantity,
    Quality,
    Diversity,
    Estimate,
    Environment,
}

/// <summary>Why a group of checks did not run.</summary>
public enum GroupSkipReason
{
    None,
    TorchUnavailable,
    BackboneUnavailable,
    NotEnoughData,
}

/// <summary>Where the learning curve is heading.</summary>
public enum EstimateTrend
{
    /// <summary>The target is already met with the images the project has.</summary>
    Reached,

    /// <summary>More images of the same kind are expected to help.</summary>
    Improving,

    /// <summary>More images of the same kind are not expected to help.</summary>
    Flat,
}

/// <summary>One group of checks: its score when it ran, the reason when it did not.</summary>
public sealed record EvaluationGroupResult(EvaluationGroup Group, bool Ran, GroupSkipReason SkipReason, int? Score);

/// <summary>
/// One thing the evaluation found. <see cref="Code"/> is stable (the list is in
/// docs/evaluare-dataset.md); a code this build does not know is kept and shown generically.
/// <see cref="ImageIds"/> holds at most <see cref="EvaluationLimits.MaxFindingImages"/> ids;
/// <see cref="ImageCount"/> is the real number.
/// </summary>
public sealed record EvaluationFinding(
    string Code,
    EvaluationGroup Group,
    FindingSeverity Severity,
    int? ClassIndex,
    IReadOnlyDictionary<string, long> Values,
    IReadOnlyList<long> ImageIds,
    int ImageCount)
{
    /// <summary>The value with the given name, or null when the finding has none.</summary>
    public long? Value(string name) => Values.TryGetValue(name, out var value) ? value : null;
}

/// <summary>How many images show one defect type (counted from the masks).</summary>
public sealed record DefectTypeCount(int ClassIndex, int Images, int Train, int Test);

/// <summary>What the evaluated dataset contained.</summary>
public sealed record EvaluationSummary(
    int Images,
    int Ok,
    int Defect,
    int Train,
    int Test,
    int Annotated,
    IReadOnlyList<DefectTypeCount> DefectTypes);

/// <summary>One point of the learning curve: OK training images used and the separation reached (0–1).</summary>
public sealed record EstimatePoint(int OkTrainImages, double Value, double Spread);

/// <summary>
/// The learning curve of the simplified model. It is an estimate of how well defects separate
/// from OK pictures, made on training images only; it is never the accuracy of the final model.
/// </summary>
public sealed record EvaluationEstimate(double Target, IReadOnlyList<EstimatePoint> Points, EstimateTrend Trend, int? OkTrainNeeded);

/// <summary>The whole report of one evaluation, already validated.</summary>
public sealed record EvaluationReport(
    string EngineVersion,
    int Score,
    EvaluationVerdict Verdict,
    double DurationSeconds,
    string? Device,
    EvaluationSummary Summary,
    IReadOnlyList<EvaluationGroupResult> Groups,
    IReadOnlyList<EvaluationFinding> Findings,
    EvaluationEstimate? Estimate)
{
    public int ErrorCount => Count(FindingSeverity.Error);

    public int WarningCount => Count(FindingSeverity.Warning);

    private int Count(FindingSeverity severity)
    {
        var count = 0;
        foreach (var finding in Findings)
        {
            if (finding.Severity == severity)
            {
                count++;
            }
        }

        return count;
    }
}

/// <summary>Limits a report must respect to be accepted; the same on the way in from the server and out of the database.</summary>
public static class EvaluationLimits
{
    /// <summary>Most images one evaluation covers (the same limit as the job).</summary>
    public const int MaxImages = 20_000;

    public const int MaxFindings = 400;
    public const int MaxFindingImages = 200;
    public const int MaxFindingValues = 16;
    public const int MaxEstimatePoints = 8;
    public const int MaxEngineVersionLength = 20;

    /// <summary>Most characters of the stored report (the database column has the same limit).</summary>
    public const int MaxReportLength = 262_144;

    /// <summary>The highest score a verdict allows: 49 for red, 89 for yellow.</summary>
    public static int ScoreCap(EvaluationVerdict verdict) => verdict switch
    {
        EvaluationVerdict.Red => 49,
        EvaluationVerdict.Yellow => 89,
        _ => 100,
    };
}

/// <summary>One stored evaluation, without its report. <see cref="IsCurrent"/>: the dataset has not changed since.</summary>
public sealed record EvaluationHistoryItem(
    long EvaluationId,
    DateTime CreatedAtUtc,
    string CreatedBy,
    int Score,
    EvaluationVerdict Verdict,
    int ErrorCount,
    int WarningCount,
    int ImageCount,
    int OkCount,
    int DefectCount,
    int TestCount,
    int DurationMs,
    bool IsCurrent);

/// <summary>Whether a project may be trained, as its newest evaluation says (docs/evaluare-dataset.md, "Poarta antrenării").</summary>
public enum TrainingReadiness
{
    NotEvaluated,

    /// <summary>The dataset changed after the newest evaluation.</summary>
    Outdated,

    /// <summary>Red verdict.</summary>
    Blocked,

    /// <summary>Yellow verdict: allowed, and the warning is recorded when training starts.</summary>
    AllowedWithWarnings,
    Ready,
}

public static class TrainingGate
{
    /// <param name="newestFirst">The evaluations of the project, newest first.</param>
    public static TrainingReadiness From(IReadOnlyList<EvaluationHistoryItem> newestFirst)
    {
        ArgumentNullException.ThrowIfNull(newestFirst);
        if (newestFirst.Count == 0)
        {
            return TrainingReadiness.NotEvaluated;
        }

        var newest = newestFirst[0];
        if (!newest.IsCurrent)
        {
            return TrainingReadiness.Outdated;
        }

        return newest.Verdict switch
        {
            EvaluationVerdict.Red => TrainingReadiness.Blocked,
            EvaluationVerdict.Yellow => TrainingReadiness.AllowedWithWarnings,
            _ => TrainingReadiness.Ready,
        };
    }

    public static bool AllowsTraining(TrainingReadiness readiness) =>
        readiness is TrainingReadiness.Ready or TrainingReadiness.AllowedWithWarnings;
}

/// <summary>What an evaluation is doing right now.</summary>
public enum EvaluationStage
{
    Preparing,
    StartingServer,
    ReadingImages,
    Checking,
    LoadingModel,
    ExtractingFeatures,
    CheckingDiversity,
    Estimating,
    Saving,
}

/// <summary>Progress of a running evaluation; <see cref="Fraction"/> is 0 to 1.</summary>
public readonly record struct EvaluationProgress(EvaluationStage Stage, double Fraction);

/// <summary>How an evaluation ended.</summary>
public enum EvaluationStatus
{
    Done,
    NotAuthorized,
    NotFound,
    Archived,

    /// <summary>The dataset changed while it was being read or evaluated; the result was not stored.</summary>
    DatasetChanged,

    /// <summary>The project has more images than one evaluation accepts.</summary>
    TooManyImages,

    /// <summary>The job did not finish, or the database refused the report. Details are in the log.</summary>
    Failed,
}

/// <summary>Result of running an evaluation. The report and the history entry are set only when Status is Done.</summary>
public sealed record EvaluationRunResult(EvaluationStatus Status, EvaluationReport? Report, long? EvaluationId);

public sealed record EvaluationHistoryResult(DatasetStatus Status, IReadOnlyList<EvaluationHistoryItem> Evaluations)
{
    public TrainingReadiness Readiness => TrainingGate.From(Evaluations);
}

/// <summary>A stored evaluation with its report; Report is null when the stored text is not a valid report.</summary>
public sealed record EvaluationDetailResult(DatasetStatus Status, EvaluationHistoryItem? Evaluation, EvaluationReport? Report);

/// <summary>Dataset evaluation (administrators only; every database call is authorized by the database).</summary>
public interface IDatasetEvaluationService
{
    /// <summary>
    /// Evaluates the dataset of a project on the ML server and stores the report. Long-running:
    /// reports progress and can be cancelled (the job is cancelled on the server too, and
    /// <see cref="OperationCanceledException"/> is thrown).
    /// </summary>
    /// <exception cref="Ml.MlServerException">The ML server could not be used.</exception>
    Task<EvaluationRunResult> EvaluateAsync(int projectId, IProgress<EvaluationProgress>? progress = null, CancellationToken cancellationToken = default);

    /// <summary>The stored evaluations of a project, newest first.</summary>
    Task<EvaluationHistoryResult> ListAsync(int projectId, CancellationToken cancellationToken = default);

    Task<EvaluationDetailResult> GetAsync(long evaluationId, CancellationToken cancellationToken = default);

    /// <summary>Changes what the project asks of its dataset; evaluations made before become outdated.</summary>
    Task<DatasetStatus> SetThresholdsAsync(int projectId, QualityThresholds thresholds, CancellationToken cancellationToken = default);
}
