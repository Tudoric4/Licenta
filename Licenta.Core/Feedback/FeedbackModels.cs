using Licenta.Core.Inspection;

namespace Licenta.Core.Feedback;

// The operator's feedback on a recorded inspection (docs/feedback.md). A confirmed picture is
// copied into the project's dataset, always into the training part; the database decides that.

/// <summary>What the user says the product really is.</summary>
public enum FeedbackLabel
{
    Ok,
    Defect,
}

public enum FeedbackStatus
{
    /// <summary>The feedback was recorded; <see cref="FeedbackResult.Outcome"/> says what happened to the picture.</summary>
    Done,

    NotAuthorized,

    /// <summary>The result is not a recorded inspection, or the mask breaks a rule (size, a value that is not an active defect type).</summary>
    InvalidInput,

    /// <summary>The inspection is not in the history any more.</summary>
    NotFound,

    /// <summary>The project is archived or does not exist any more.</summary>
    ProjectUnavailable,

    /// <summary>The inspection already has a feedback.</summary>
    AlreadyGiven,

    /// <summary>The project has reached the image limit of a training run.</summary>
    DatasetFull,

    /// <summary>The stored picture of the inspection is missing or is not a valid working copy.</summary>
    ImageUnavailable,

    /// <summary>A file below the data root could not be read or written. Details are in the log.</summary>
    StorageFailed,
}

/// <summary>What happened to the confirmed picture.</summary>
public enum FeedbackOutcome
{
    /// <summary>It is now a training image of the project.</summary>
    Added,

    /// <summary>Not added: the project already has a picture with the same content.</summary>
    SameContent,

    /// <summary>Not added: it is nearly identical to a picture of the fixed test set.</summary>
    NearTestImage,
}

/// <summary>
/// Result of a feedback. <see cref="Outcome"/>, <see cref="PendingCount"/> and
/// <see cref="RetrainThreshold"/> are set only when Status is Done. The re-training is due when
/// the threshold is above 0 and the pending count has reached it. <see cref="FeedbackId"/> names
/// the feedback the inspection now has: the one just recorded (Done) or the one it already had
/// (AlreadyGiven); it is what <see cref="IFeedbackService.UndoAsync"/> takes back.
/// </summary>
public sealed record FeedbackResult(
    FeedbackStatus Status,
    FeedbackOutcome? Outcome = null,
    int? PendingCount = null,
    int? RetrainThreshold = null,
    long? FeedbackId = null)
{
    public bool RetrainingDue => RetrainThreshold is > 0 && PendingCount >= RetrainThreshold;
}

/// <summary>How taking back a feedback ended (docs/feedback.md, migration 011).</summary>
public enum FeedbackUndoStatus
{
    /// <summary>The feedback is gone; the inspection can receive a feedback again.</summary>
    Done,

    NotAuthorized,

    /// <summary>The result is not a recorded inspection, or no feedback was named.</summary>
    InvalidInput,

    /// <summary>The feedback named does not exist (any more): there is nothing to take back.</summary>
    NoFeedback,

    /// <summary>The feedback was given by another user; only that user or an administrator may take it back.</summary>
    NotOwner,

    /// <summary>The project is archived.</summary>
    ProjectUnavailable,

    /// <summary>A model may already have learned from the confirmed picture (a training or a re-training used it); an administrator corrects it on the Dataset page.</summary>
    AlreadyUsed,

    /// <summary>A training or a re-training of the project is in progress; try again when it has ended.</summary>
    TrainingRunning,
}

/// <summary>
/// Result of taking back a feedback. <see cref="PictureRemoved"/>, <see cref="PendingCount"/> and
/// <see cref="RetrainThreshold"/> are set only when Status is Done; <see cref="PictureRemoved"/>
/// says whether a picture left the dataset (the feedback had added one and it was still there).
/// </summary>
public sealed record FeedbackUndoResult(
    FeedbackUndoStatus Status,
    bool PictureRemoved = false,
    int? PendingCount = null,
    int? RetrainThreshold = null);

/// <summary>Feedback on recorded inspections. Any signed-in user may give it; the database decides for every call.</summary>
public interface IFeedbackService
{
    /// <summary>
    /// Records what the user says about a recorded inspection and copies its picture into the
    /// training part of the dataset (docs/feedback.md, "IFeedbackService"). <paramref name="maskPng"/>
    /// is the marked defect (one-channel 512×512 PNG, value = <c>ClassIndex</c>), allowed only with
    /// <see cref="FeedbackLabel.Defect"/>; null or a mask without any marked pixel means "not marked".
    /// Runs on a background thread; once sent, the database call is not cancelled.
    /// </summary>
    Task<FeedbackResult> SubmitAsync(InspectionProject project, InspectionResult result, FeedbackLabel label, byte[]? maskPng = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Takes back one feedback of a recorded inspection (docs/feedback.md, "IFeedbackService"):
    /// the one named by <paramref name="feedbackId"/> (<see cref="FeedbackResult.FeedbackId"/>),
    /// never a feedback given on the same inspection since. The database decides who may (the
    /// user who gave it, or an administrator) and until when (not after a training or a
    /// re-training used the picture, not while one is in progress). The row goes first; the files
    /// of the removed picture are deleted only after the database said so. A call whose answer
    /// was lost can be sent again: it is answered as the same success and deletes the files.
    /// Runs on a background thread; once sent, the database call is not cancelled.
    /// </summary>
    Task<FeedbackUndoResult> UndoAsync(InspectionResult result, long feedbackId, CancellationToken cancellationToken = default);
}
