using Licenta.Core.Dataset;
using Licenta.Core.Training;

namespace Licenta.Core.Retraining;

// Re-training from feedback (docs/feedback.md): a new model is trained, the Champion is measured
// again on the same fixed test set, and the database applies the promotion rule.

/// <summary>What starts a re-training.</summary>
public enum RetrainingTrigger
{
    /// <summary>The project's threshold of confirmed pictures was reached.</summary>
    Threshold,

    /// <summary>An administrator asked for it.</summary>
    Admin,
}

public enum RetrainingStage
{
    /// <summary>Recording the re-training.</summary>
    Preparing,
    EvaluatingDataset,

    /// <summary>Training the Challenger; <see cref="RetrainingProgress.Training"/> has the details.</summary>
    Training,

    /// <summary>Measuring the Champion on the current test set.</summary>
    MeasuringChampion,

    /// <summary>The database applies the promotion rule.</summary>
    Deciding,
}

/// <summary>How far a re-training is. <see cref="Fraction"/> (0 to 1) is of the current stage; null when unknown.</summary>
public sealed record RetrainingProgress(RetrainingStage Stage, double? Fraction = null, TrainingProgress? Training = null);

public enum RetrainingStatus
{
    /// <summary>The comparison was made and recorded; <see cref="RetrainingResult.Decision"/> says who is the Champion.</summary>
    Done,

    NotAuthorized,
    NotFound,
    Archived,

    /// <summary>The project has no Champion: there is nothing to compare with (train it first).</summary>
    NoChampion,

    /// <summary>An automatic start was refused: the threshold is 0 or not reached.</summary>
    NotDue,

    /// <summary>The project is being trained right now by a running application.</summary>
    AlreadyRunning,

    /// <summary>An inspection is running in this application and holds the graphics card; nothing was written.</summary>
    InspectionRunning,

    /// <summary>The dataset evaluation is red; the re-training was closed as failed.</summary>
    EvaluationRed,

    /// <summary>The dataset evaluation could not be run or stored.</summary>
    EvaluationFailed,

    /// <summary>The training did not produce a Challenger; <see cref="RetrainingResult.Training"/> says why.</summary>
    TrainingFailed,

    /// <summary>The Champion could not be measured: its files are missing or changed, or the ML server's answer was refused.</summary>
    ChampionUnavailable,

    /// <summary>The Champion or the test set changed while the re-training ran; nothing was promoted.</summary>
    Superseded,

    /// <summary>Stopped by the user (or because the window closed).</summary>
    Cancelled,

    /// <summary>The ML server or the database could not be used. Details are in the log.</summary>
    Failed,
}

public enum RetrainingDecision
{
    /// <summary>The Challenger is the new Champion; the old one is archived.</summary>
    Promoted,

    /// <summary>The Champion stays; the new model remains the Challenger.</summary>
    Kept,
}

/// <summary>Why the Champion was kept.</summary>
public enum RetrainingKeptReason
{
    /// <summary>The Challenger misses more defects than the Champion.</summary>
    MoreMissedDefects,

    /// <summary>The Challenger does not classify more test pictures correctly than the Champion.</summary>
    NotBetter,
}

/// <summary>
/// Result of a re-training. The decision and the metrics (both measured on the same test set and
/// recomputed by the application from the confusion matrices) are set only when Status is Done;
/// <see cref="Training"/> only when Status is TrainingFailed.
/// </summary>
public sealed record RetrainingResult(
    RetrainingStatus Status,
    RetrainingDecision? Decision = null,
    RetrainingKeptReason? KeptReason = null,
    int? ChampionVersion = null,
    int? ChallengerVersion = null,
    TestMetrics? Champion = null,
    TestMetrics? Challenger = null,
    TrainingStatus? Training = null);

/// <summary>The feedback queue of one project that has a Champion.</summary>
/// <param name="RetrainThreshold">Confirmed pictures that start a re-training; 0 means never automatically.</param>
/// <param name="PendingCount">Confirmed pictures no re-training has used yet.</param>
/// <param name="IsDue">The database says an automatic re-training may start now.</param>
public sealed record RetrainingQueueItem(int ProjectId, string ProjectName, int RetrainThreshold, int PendingCount, bool IsDue);

public sealed record RetrainingQueueResult(DatasetStatus Status, IReadOnlyList<RetrainingQueueItem> Projects);

public enum RetrainingState
{
    Running,
    Done,
    Failed,
    Cancelled,

    /// <summary>Left running by an application that went away; closed by the next start.</summary>
    Abandoned,
}

/// <summary>
/// One re-training as stored. The versions and metrics of the two models are set only when
/// State is Done; <see cref="ReasonCode"/> is the stable code of a failure.
/// </summary>
public sealed record RetrainingSummary(
    long RetrainingId,
    RetrainingState State,
    RetrainingTrigger Trigger,
    int FeedbackCount,
    DateTime StartedAtUtc,
    DateTime? FinishedAtUtc,
    string StartedBy,
    RetrainingDecision? Decision,
    RetrainingKeptReason? KeptReason,
    string? ReasonCode,
    int ChampionVersion,
    int? ChallengerVersion,
    TestMetrics? Champion,
    TestMetrics? Challenger);

public sealed record RetrainingListResult(DatasetStatus Status, IReadOnlyList<RetrainingSummary> Items);

/// <summary>Limits of the re-training settings; the same as the database.</summary>
public static class RetrainingRules
{
    public const int DefaultThreshold = 50;
    public const int MinThreshold = 0;
    public const int MaxThreshold = 10_000;

    public static bool IsValidThreshold(int threshold) => threshold is >= MinThreshold and <= MaxThreshold;
}

/// <summary>
/// Re-training of a project from the confirmed pictures (administrators only for everything but
/// the queue; every database call is authorized by the database).
/// </summary>
public interface IRetrainingService
{
    /// <summary>The feedback queue of every project that has a Champion, by name. Any signed-in user.</summary>
    Task<RetrainingQueueResult> ListQueueAsync(CancellationToken cancellationToken = default);

    /// <summary>Changes the number of confirmed pictures that starts a re-training (0: never automatically).</summary>
    Task<DatasetStatus> SetThresholdAsync(int projectId, int threshold, CancellationToken cancellationToken = default);

    /// <summary>The stored re-trainings of a project, newest first.</summary>
    Task<RetrainingListResult> ListAsync(int projectId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Runs a re-training from start to decision (docs/feedback.md, "IRetrainingService").
    /// Long-running: reports progress and can be cancelled (status Cancelled; the re-training is
    /// closed as cancelled). <paramref name="renewSession"/> has the meaning it has for
    /// <see cref="ITrainingService.TrainAsync"/>. Does not throw for a failure of the ML server
    /// or of the database: those are statuses.
    /// </summary>
    Task<RetrainingResult> RunAsync(int projectId, RetrainingTrigger trigger, IProgress<RetrainingProgress>? progress = null, Func<CancellationToken, Task<bool>>? renewSession = null, CancellationToken cancellationToken = default);
}

/// <summary>
/// Starts a due re-training by itself when nothing else uses the graphics card in this window.
/// Implemented by the view model of the Training page; called by the shell periodically, and by
/// the Inspection page after an inspection stops or a feedback reaches the threshold.
/// </summary>
public interface IRetrainingTrigger
{
    /// <summary>Asks the queue and starts the first due project, if any and if the window is free. Never throws.</summary>
    Task CheckAsync(CancellationToken cancellationToken = default);
}
