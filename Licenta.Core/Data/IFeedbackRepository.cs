using Licenta.Core.Dataset;

namespace Licenta.Core.Data;

/// <summary>
/// The answer of a feedback or re-training procedure (docs/feedback.md, migrations 009 and
/// 011). The numbers are the ones the procedures return.
/// </summary>
internal enum FeedbackDbStatus : byte
{
    Done = 0,

    /// <summary>No valid session with the role the procedure asks for.</summary>
    Unauthorized = 1,
    InvalidInput = 2,

    /// <summary>The inspection already has a feedback.</summary>
    Duplicate = 3,
    NotFound = 4,

    /// <summary>The operation does not fit the current state; documented on each method.</summary>
    Conflict = 5,
    Archived = 6,

    /// <summary>The project has a live training run (for an undo, also a running re-training or a run that may still learn from the picture).</summary>
    InUse = 7,

    /// <summary>Only <c>usp_Feedback_Undo</c>: the feedback is another user's and the session is not an Admin's.</summary>
    NotOwner = 8,
}

/// <summary>What <c>usp_Feedback_Add</c> did with the confirmed picture; the database stores these numbers.</summary>
internal enum FeedbackDbOutcome : byte
{
    /// <summary>The picture is now a training image of the project.</summary>
    Added = 1,

    /// <summary>Not added: the project already has a picture with the same content.</summary>
    SameContent = 2,

    /// <summary>Not added: it is nearly identical to a test picture of the project.</summary>
    NearTestImage = 3,
}

/// <summary>What starts a re-training; the database stores these numbers.</summary>
internal enum RetrainingDbTrigger : byte
{
    Threshold = 1,
    Admin = 2,
}

internal enum RetrainingDbState : byte
{
    Running,
    Done,
    Failed,
    Cancelled,
    Abandoned,
}

internal enum RetrainingDbDecision : byte
{
    Promoted,
    Kept,
}

/// <summary>The limits of migration 009, the same as its constraints and procedures.</summary>
internal static class FeedbackDbRules
{
    public const int DefaultRetrainThreshold = 50;

    /// <summary>The highest threshold; 0 means no automatic re-training.</summary>
    public const int MaxRetrainThreshold = 10_000;

    /// <summary>The largest working copy a feedback may add (bytes).</summary>
    public const long MaxFileSize = 8L * 1024 * 1024;

    /// <summary>Most characters of the stored Champion report.</summary>
    public const int MaxReportLength = 262_144;

    public const int MaxReasonCodeLength = 40;

    /// <summary>Most rows <c>usp_Retraining_List</c> returns.</summary>
    public const int ListedRetrainings = 20;

    // The reasons usp_Retraining_Complete answers with status Conflict.
    public const string ReasonNotRunning = "not_running";
    public const string ReasonChallengerInvalid = "challenger_invalid";
    public const string ReasonChampionChanged = "champion_changed";
    public const string ReasonTestSetChanged = "test_set_changed";

    // The reasons of a decision "kept".
    public const string ReasonMoreMissedDefects = "more_missed_defects";
    public const string ReasonNotBetter = "not_better";
}

/// <summary>
/// One feedback to record. The mask fields are all null (no mask) or all set; a mask goes only
/// with <paramref name="IsDefect"/> true.
/// </summary>
internal sealed record NewFeedback(
    long InspectionId,
    bool IsDefect,
    Guid FileKey,
    byte[] Sha256,
    long PerceptualHash,
    long FileSize,
    Guid? MaskKey,
    byte[]? MaskSha256,
    int? DefectPixels);

/// <summary>
/// Result of <c>usp_Feedback_Add</c>; everything but Status is set only when Status is Done,
/// except <see cref="FeedbackId"/>, which is also set when Status is Duplicate: the feedback the
/// inspection already has.
/// </summary>
internal sealed record AddFeedbackRecord(
    FeedbackDbStatus Status,
    long? FeedbackId = null,
    FeedbackDbOutcome? Outcome = null,
    long? ImageId = null,
    int? PendingCount = null,
    int? RetrainThreshold = null);

/// <summary>
/// Result of <c>usp_Feedback_Undo</c>; everything but Status is set only when Status is Done.
/// <see cref="StorageKey"/>, <see cref="FileKey"/> and <see cref="Format"/> are set exactly when a
/// picture was removed from the dataset (its files are then deleted by the caller);
/// <see cref="MaskKey"/> only if that picture had a mask. The same undo sent again is answered
/// Done with the same keys (nothing is written), so files whose first answer was lost can still
/// be deleted.
/// </summary>
internal sealed record UndoFeedbackRecord(
    FeedbackDbStatus Status,
    Guid? StorageKey = null,
    Guid? FileKey = null,
    ImageFormat? Format = null,
    Guid? MaskKey = null,
    int? PendingCount = null,
    int? RetrainThreshold = null)
{
    /// <summary>True when the undo removed the picture the feedback had added.</summary>
    public bool PictureRemoved => FileKey.HasValue;
}

/// <summary>One project of <c>usp_Retraining_Queue_List</c> (only projects with a Champion, not archived).</summary>
internal sealed record RetrainingQueueRow(int ProjectId, string Name, int RetrainThreshold, int PendingCount, bool IsDue);

internal sealed record RetrainingQueueRecord(FeedbackDbStatus Status, IReadOnlyList<RetrainingQueueRow> Projects);

/// <summary>Result of <c>usp_Retraining_Begin</c>; everything but Status is set only when Status is Done.</summary>
internal sealed record BeginRetrainingRecord(
    FeedbackDbStatus Status,
    long? RetrainingId = null,
    int? FeedbackCount = null,
    long? ChampionModelId = null,
    int? ChampionVersion = null,
    int? Seed = null,
    int? MaxMissRatePermille = null);

/// <summary>What <c>usp_Retraining_Complete</c> receives: the Champion measured on the current test set.</summary>
internal sealed record CompletedRetraining(
    long RetrainingId,
    long ChallengerModelId,
    int ChampionTruePositives,
    int ChampionFalseNegatives,
    int ChampionFalsePositives,
    int ChampionTrueNegatives,
    int? ChampionAurocPermyriad,
    string ChampionReport);

/// <summary>
/// Result of <c>usp_Retraining_Complete</c>. Done: <see cref="Decision"/> is set, <see cref="ReasonCode"/>
/// only for Kept, and <see cref="DeletedModelKeys"/> are the folders to delete. Conflict:
/// <see cref="ReasonCode"/> says why and nothing was written.
/// </summary>
internal sealed record CompleteRetrainingRecord(
    FeedbackDbStatus Status,
    RetrainingDbDecision? Decision,
    string? ReasonCode,
    IReadOnlyList<Guid> DeletedModelKeys);

/// <summary>One row of <c>usp_Retraining_List</c>. The model numbers are set only when State is Done.</summary>
internal sealed record RetrainingRow(
    long RetrainingId,
    RetrainingDbState State,
    RetrainingDbTrigger Trigger,
    int FeedbackCount,
    DateTime StartedAtUtc,
    DateTime? FinishedAtUtc,
    string StartedBy,
    RetrainingDbDecision? Decision,
    string? ReasonCode,
    int ChampionVersion,
    int? ChallengerVersion,
    int? TestOkCount,
    int? TestDefectCount,
    int? ChampionTruePositives,
    int? ChampionFalseNegatives,
    int? ChampionFalsePositives,
    int? ChampionTrueNegatives,
    int? ChallengerTruePositives,
    int? ChallengerFalseNegatives,
    int? ChallengerFalsePositives,
    int? ChallengerTrueNegatives);

internal sealed record RetrainingListRecord(FeedbackDbStatus Status, IReadOnlyList<RetrainingRow> Rows);

/// <summary>
/// The feedback and re-training procedures of schema <c>app</c> (docs/feedback.md, migrations
/// 009 and 011), one method each. Same failure contract as the other repositories: a call that cannot be
/// completed, or whose answer breaks the contract, throws <see cref="DataAccessException"/>; a
/// refusal is a status, never an exception. Every row received is checked again.
/// </summary>
internal interface IFeedbackRepository
{
    /// <summary>
    /// Any active user. InvalidInput: a value breaks a rule; NotFound: no such inspection;
    /// Archived; Duplicate: the inspection already has a feedback (its id comes with the answer);
    /// Conflict: the project has reached the image limit of a training run.
    /// </summary>
    Task<AddFeedbackRecord> AddFeedbackAsync(byte[] sessionToken, NewFeedback feedback, CancellationToken cancellationToken);

    /// <summary>
    /// Any active user; the database decides whether the feedback is theirs to take back (the
    /// user who gave it, or an Admin). The call names one feedback, by its id and its inspection:
    /// a feedback given later on the same inspection is never touched. InvalidInput; NotFound:
    /// that feedback does not exist (any more); NotOwner; Archived; Conflict: a model may have
    /// learned from the picture (a re-training took it, or a training run that succeeded started
    /// after the feedback was given); InUse: a re-training of the project is running, a training
    /// run is live, or a run that started after the feedback is still running. Done is also the
    /// answer to the repetition of an undo already applied, by the same user or an Admin.
    /// </summary>
    Task<UndoFeedbackRecord> UndoFeedbackAsync(byte[] sessionToken, long inspectionId, long feedbackId, CancellationToken cancellationToken);

    /// <summary>Any active user.</summary>
    Task<RetrainingQueueRecord> ListRetrainingQueueAsync(byte[] sessionToken, CancellationToken cancellationToken);

    /// <summary>Admin. InvalidInput: outside 0..<see cref="FeedbackDbRules.MaxRetrainThreshold"/>; NotFound; Archived.</summary>
    Task<FeedbackDbStatus> SetRetrainThresholdAsync(byte[] sessionToken, int projectId, int threshold, CancellationToken cancellationToken);

    /// <summary>
    /// Admin. Conflict: the project has no Champion, or the trigger is Threshold and the
    /// re-training is not due. InUse: the project has a live training run.
    /// </summary>
    Task<BeginRetrainingRecord> BeginRetrainingAsync(byte[] sessionToken, int projectId, RetrainingDbTrigger trigger, CancellationToken cancellationToken);

    /// <summary>
    /// Admin. <paramref name="state"/> is Failed (with a reason code) or Cancelled (without).
    /// Conflict: the re-training is not running any more.
    /// </summary>
    Task<FeedbackDbStatus> FinishRetrainingAsync(byte[] sessionToken, long retrainingId, RetrainingDbState state, string? reasonCode, CancellationToken cancellationToken);

    /// <summary>Admin. The database decides and, when it promotes, changes the Champion in the same transaction.</summary>
    Task<CompleteRetrainingRecord> CompleteRetrainingAsync(byte[] sessionToken, CompletedRetraining retraining, CancellationToken cancellationToken);

    /// <summary>Admin. Newest first, at most <see cref="FeedbackDbRules.ListedRetrainings"/>.</summary>
    Task<RetrainingListRecord> ListRetrainingsAsync(byte[] sessionToken, int projectId, CancellationToken cancellationToken);
}
