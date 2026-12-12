using Licenta.Core.Dataset;
using Licenta.Core.Evaluation;
using Licenta.Core.Ml;

namespace Licenta.Core.Training;

// Training runs and the models they produce (docs/antrenare.md). Every number the page shows
// about a model is recomputed by the application from the four numbers of its confusion matrix
// (TrainingMetrics); the ML server's own proportions are only compared with them.

/// <summary>The settings of one training run.</summary>
/// <param name="Seed">Fixes the folds and the order of the data (0 to 2147483647).</param>
/// <param name="MaxMissRatePermille">
/// Null: the automatic rule, the threshold where missed defects and false rejects together are
/// fewest on the validation predictions. Otherwise the share of defects the decision threshold
/// may miss there, in thousandths (0 to 200).
/// </param>
public sealed record TrainingSettings(int Seed, int? MaxMissRatePermille)
{
    /// <summary>True when the threshold is chosen by the automatic (balanced) rule.</summary>
    public bool IsAutomatic => MaxMissRatePermille is null;
}

/// <summary>How the decision threshold of a model was chosen on the validation predictions.</summary>
public enum ThresholdRule
{
    /// <summary>The highest threshold that misses no more defects than the run's allowed rate.</summary>
    MaxMissRate,

    /// <summary>The automatic rule: missed-defect rate plus false-reject rate is smallest.</summary>
    Balanced,
}

/// <summary>Limits and defaults of a training run; the same as the job (docs/api.md) and the database.</summary>
public static class TrainingRules
{
    public const int MinSeed = 0;
    public const int MaxSeed = int.MaxValue;
    public const int DefaultSeed = 1;

    public const int MinMissRatePermille = 0;
    public const int MaxMissRatePermille = 200;

    /// <summary>Parts of the cross-validation; the application always sends this.</summary>
    public const int Folds = 5;

    /// <summary>Most epochs of one segmentation training; early stopping may end it sooner.</summary>
    public const int MaxEpochs = 60;

    /// <summary>The highest number of epochs the job accepts (a stored report may say up to this).</summary>
    public const int MaxEpochsLimit = 500;

    /// <summary>Most images one training run covers (the same limit as the job).</summary>
    public const int MaxImages = 20_000;

    /// <summary>Most defect types the job accepts.</summary>
    public const int MaxDefectTypes = 32;

    public const int MaxEngineVersionLength = 20;

    /// <summary>Most characters of the stored report (the database column has the same limit).</summary>
    public const int MaxReportLength = 262_144;

    /// <summary>Most misclassified image ids a report lists per kind of mistake.</summary>
    public const int MaxListedIds = 200;

    /// <summary>The confidence level of every interval of a report.</summary>
    public const double ConfidenceLevel = 0.95;

    /// <summary>Bytes of the random lease token of a run (the database keeps only its SHA-256).</summary>
    public const int LeaseTokenLength = 32;

    /// <summary>
    /// How often a running training renews the lease of its run. The database calls a run live
    /// while its lease was renewed in the last 60 seconds (migration 006), so three renewals in a
    /// row have to be lost before another start may take the project.
    /// </summary>
    public static readonly TimeSpan LeaseRenewInterval = TimeSpan.FromSeconds(15);

    /// <summary>
    /// The waits between two attempts to record a finished training whose registration failed
    /// with a transient data-access error (<see cref="Data.DataAccessException.IsTransient"/>):
    /// ten more attempts over about three minutes of waiting, each wait cancellable. Long
    /// enough for a database that restarts or a connection that drops; short enough that the
    /// page does not look busy for ever when the database is gone.
    /// </summary>
    public static IReadOnlyList<TimeSpan> RecordRetryDelays { get; } =
    [
        TimeSpan.FromSeconds(1),
        TimeSpan.FromSeconds(2),
        TimeSpan.FromSeconds(4),
        TimeSpan.FromSeconds(8),
        TimeSpan.FromSeconds(16),
        TimeSpan.FromSeconds(30),
        TimeSpan.FromSeconds(30),
        TimeSpan.FromSeconds(30),
        TimeSpan.FromSeconds(30),
        TimeSpan.FromSeconds(30),
    ];

    /// <summary>
    /// The miss rate offered when the user chooses to limit missed defects: the errors the
    /// project's accuracy target allows (1000 − target, in thousandths), within the allowed
    /// range. 10 (1%) for a 99% target.
    /// </summary>
    public static int DefaultMissRatePermille(QualityThresholds thresholds)
    {
        ArgumentNullException.ThrowIfNull(thresholds);
        return Math.Clamp(1000 - thresholds.TargetAccuracyPermille, MinMissRatePermille, MaxMissRatePermille);
    }

    /// <summary>The settings a project starts with: the default seed and the automatic threshold rule.</summary>
    public static TrainingSettings Default { get; } = new(DefaultSeed, null);

    /// <summary>The share of good parts rejected in validation, in percent, from which the Training page warns.</summary>
    public const int FalseRejectWarningPercent = 10;

    /// <summary>
    /// True when the chosen threshold rejected <see cref="FalseRejectWarningPercent"/>% or more of
    /// the good parts in validation (a few defects the models cannot tell apart pulled it down).
    /// </summary>
    public static bool RejectsManyGoodParts(TrainingValidation validation)
    {
        ArgumentNullException.ThrowIfNull(validation);
        return validation.Ok > 0 && (long)validation.FalseRejects * 100 >= (long)validation.Ok * FalseRejectWarningPercent;
    }

    public static bool IsValid(TrainingSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return settings.Seed is >= MinSeed and <= MaxSeed
            && settings.MaxMissRatePermille is null or (>= MinMissRatePermille and <= MaxMissRatePermille);
    }
}

/// <summary>What a training run is doing right now.</summary>
public enum TrainingStage
{
    /// <summary>Reading the dataset from the database and recording the run.</summary>
    Preparing,

    /// <summary>Waiting for the ML server to start and accept the job.</summary>
    StartingServer,

    ReadingImages,
    LoadingModels,
    PatchcoreFolds,
    SegformerFolds,
    UnetppFolds,
    MetaModel,
    PatchcoreFinal,
    SegformerFinal,
    UnetppFinal,
    Testing,

    /// <summary>The ML server writes the model files.</summary>
    SavingFiles,

    /// <summary>The application checks the files and records the model.</summary>
    Saving,
}

/// <summary>
/// Progress of a running training; <see cref="Fraction"/> is 0 to 1. <see cref="TrainingRunId"/>
/// is the run in the database once it has been recorded.
/// </summary>
public readonly record struct TrainingProgress(TrainingStage Stage, double Fraction, long? TrainingRunId);

/// <summary>How a training run ended.</summary>
public enum TrainingStatus
{
    /// <summary>A model was trained, measured and recorded.</summary>
    Done,

    NotAuthorized,
    NotFound,
    Archived,

    /// <summary>The seed or the miss rate is outside the allowed range.</summary>
    InvalidSettings,

    /// <summary>The project has more images than one training run accepts.</summary>
    TooManyImages,

    /// <summary>The database refused to start: the training gate is closed (no current evaluation, or a red one).</summary>
    GateClosed,

    /// <summary>The database refused to start: the project is being trained right now by another running application.</summary>
    AlreadyRunning,

    /// <summary>An inspection is running in this application and holds the graphics card; nothing was written.</summary>
    InspectionRunning,

    /// <summary>
    /// The run is no longer this application's: its lease was refused. Either it could not be
    /// renewed for longer than the lease time and the project was started again elsewhere, or the
    /// account that started the run is no longer an active Admin. The job was stopped.
    /// </summary>
    Superseded,

    /// <summary>The dataset changed while it was read, or between reading it and starting the run.</summary>
    DatasetChanged,

    /// <summary>Stopped by the user (or because the window closed).</summary>
    Cancelled,

    /// <summary>The data does not meet the minimum conditions of a training run.</summary>
    NotEnoughData,

    /// <summary>An image or a mask is missing or is not the expected file.</summary>
    DatasetUnreadable,

    TorchUnavailable,

    /// <summary>A file of pretrained weights is missing or does not match.</summary>
    WeightsUnavailable,

    OutOfMemory,

    /// <summary>The output folder already existed or could not be written.</summary>
    OutputUnavailable,

    /// <summary>The job finished but its result was not accepted (report, files on disk). Details are in the log.</summary>
    ResultRejected,

    /// <summary>Anything else; details are in the log.</summary>
    Failed,
}

/// <summary>
/// The stable codes a failed run is recorded with (lower-case letters, digits and underscores;
/// never free text). The first ones come from the job (docs/api.md), the last ones from the application.
/// </summary>
public static class TrainingErrorCodes
{
    public const string NotEnoughData = MlApi.ErrorNotEnoughData;
    public const string DatasetUnreadable = MlApi.ErrorDatasetUnreadable;
    public const string TorchUnavailable = MlApi.ErrorTorchUnavailable;
    public const string WeightsUnavailable = MlApi.ErrorWeightsUnavailable;
    public const string OutOfMemory = MlApi.ErrorOutOfMemory;
    public const string OutputUnavailable = MlApi.ErrorOutputUnavailable;
    public const string Internal = MlApi.ErrorInternal;

    /// <summary>The image counts the database recorded at the start differ from the dataset that was read.</summary>
    public const string DatasetMismatch = "dataset_mismatch";

    /// <summary>The job finished but its report or its files were not accepted.</summary>
    public const string ResultRejected = "result_rejected";

    /// <summary>The ML server could not be used or followed.</summary>
    public const string ServerUnavailable = "server_unavailable";

    /// <summary>The code of a failed job as it is recorded: one of the codes of the contract, otherwise <see cref="Internal"/>.</summary>
    public static string FromJob(string? code) => code switch
    {
        NotEnoughData or DatasetUnreadable or TorchUnavailable or WeightsUnavailable or OutOfMemory or OutputUnavailable => code,
        _ => Internal,
    };

    /// <summary>How a run that failed with <paramref name="code"/> ended, as the page tells it.</summary>
    public static TrainingStatus ToStatus(string? code) => code switch
    {
        NotEnoughData => TrainingStatus.NotEnoughData,
        DatasetUnreadable => TrainingStatus.DatasetUnreadable,
        TorchUnavailable => TrainingStatus.TorchUnavailable,
        WeightsUnavailable => TrainingStatus.WeightsUnavailable,
        OutOfMemory => TrainingStatus.OutOfMemory,
        OutputUnavailable => TrainingStatus.OutputUnavailable,
        DatasetMismatch => TrainingStatus.DatasetChanged,
        ResultRejected => TrainingStatus.ResultRejected,
        _ => TrainingStatus.Failed,
    };
}

/// <summary>State of a stored model.</summary>
public enum ModelState
{
    /// <summary>The model inspections use.</summary>
    Champion,

    /// <summary>The newest model, waiting to be compared with the champion.</summary>
    Challenger,

    Archived,
}

/// <summary>State of a training run as the database records it.</summary>
public enum TrainingRunState
{
    Running,
    Succeeded,
    Failed,
    Cancelled,

    /// <summary>Left running by an application that went away; closed by the next start.</summary>
    Abandoned,
}

/// <summary>A proportion measured on the test set and its exact 95% interval (all 0 to 1).</summary>
public readonly record struct ProportionInterval(double Value, double Low, double High);

/// <summary>
/// What the application computes itself from a confusion matrix (positive means DEFECT).
/// A rate is null when its denominator is 0.
/// </summary>
public sealed record TestMetrics(
    int TruePositives,
    int FalseNegatives,
    int FalsePositives,
    int TrueNegatives,
    ProportionInterval? Accuracy,
    ProportionInterval? MissRate,
    ProportionInterval? FalseRejectRate)
{
    public int Images => TruePositives + FalseNegatives + FalsePositives + TrueNegatives;

    public int Defect => TruePositives + FalseNegatives;

    public int Ok => FalsePositives + TrueNegatives;
}

/// <summary>One stored model, with the numbers recomputed from its confusion matrix.</summary>
/// <param name="AurocPermyriad">Per-image AUROC on the test set × 10000; null when unknown.</param>
/// <param name="DatasetIsCurrent">False once the dataset changed after the model was trained.</param>
public sealed record TrainingModelSummary(
    long ModelId,
    int Version,
    ModelState State,
    long TrainingRunId,
    DateTime CreatedAtUtc,
    string CreatedBy,
    TestMetrics Metrics,
    int? AurocPermyriad,
    string EngineVersion,
    bool DatasetIsCurrent);

/// <summary>
/// One training run; <see cref="ErrorCode"/> is a stable code, set only when it failed.
/// <see cref="IsLive"/>: it is running in an application that is alive (this one or another).
/// <see cref="MaxMissRatePermille"/> is null for a run that used the automatic threshold rule.
/// </summary>
public sealed record TrainingRunSummary(
    long TrainingRunId,
    TrainingRunState State,
    DateTime StartedAtUtc,
    DateTime? FinishedAtUtc,
    string StartedBy,
    EvaluationVerdict EvaluationVerdict,
    int EvaluationWarningCount,
    int Seed,
    int? MaxMissRatePermille,
    int TrainOk,
    int TrainDefect,
    int TestOk,
    int TestDefect,
    int? DurationMs,
    string? ErrorCode,
    long? ModelId,
    int? ModelVersion,
    bool IsLive = false);

/// <summary>Result of a training run. The model fields are set only when Status is Done.</summary>
public sealed record TrainingRunResult(
    TrainingStatus Status,
    long? ModelId,
    int? Version,
    ModelState? State,
    TrainingReport? Report);

public sealed record TrainingRunListResult(DatasetStatus Status, IReadOnlyList<TrainingRunSummary> Runs);

public sealed record TrainingModelListResult(DatasetStatus Status, IReadOnlyList<TrainingModelSummary> Models);

/// <summary>A stored model with its report; Report is null when the stored text is not a valid report.</summary>
public sealed record TrainingModelDetailResult(DatasetStatus Status, TrainingModelSummary? Model, TrainingReport? Report);

/// <summary>Training of the models of a project (administrators only; every database call is authorized by the database).</summary>
public interface ITrainingService
{
    /// <summary>
    /// Trains the models of a project on the ML server, checks the result and records the model
    /// (docs/antrenare.md, "Partea C#"). Long-running: reports progress and can be cancelled (the
    /// job is cancelled on the server too, and the status is <see cref="TrainingStatus.Cancelled"/>).
    /// </summary>
    /// <remarks>
    /// A training is never stopped by a time limit. While it runs, the run's lease is renewed
    /// without a session. When the database refuses to record the result because the session
    /// ended meanwhile, <paramref name="renewSession"/> is awaited: true means the user signed in
    /// again and the call is repeated with the new session; false (or no callback) means the
    /// refusal stands. The model files are kept until then. When the database cannot be reached
    /// at that moment, the registration is repeated for a few minutes
    /// (<see cref="TrainingRules.RecordRetryDelays"/>); the database recognises a repetition of
    /// a call it had already applied. If it still fails, or the training is cancelled while it
    /// waits, the <see cref="Data.DataAccessException"/> is thrown and the files are kept.
    /// </remarks>
    /// <exception cref="Ml.MlServerException">The ML server could not be used; the run is closed as failed.</exception>
    Task<TrainingRunResult> TrainAsync(int projectId, TrainingSettings settings, IProgress<TrainingProgress>? progress = null, Func<CancellationToken, Task<bool>>? renewSession = null, CancellationToken cancellationToken = default);

    /// <summary>The training runs of a project, newest first (at most 50).</summary>
    Task<TrainingRunListResult> ListRunsAsync(int projectId, CancellationToken cancellationToken = default);

    /// <summary>The models of a project, highest version first.</summary>
    Task<TrainingModelListResult> ListModelsAsync(int projectId, CancellationToken cancellationToken = default);

    Task<TrainingModelDetailResult> GetModelAsync(long modelId, CancellationToken cancellationToken = default);

    /// <summary>Makes a model of the project its champion; the previous champion is archived.</summary>
    Task<DatasetStatus> SetChampionAsync(int projectId, long modelId, CancellationToken cancellationToken = default);
}
