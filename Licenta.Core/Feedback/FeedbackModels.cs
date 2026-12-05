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
/// the threshold is above 0 and the pending count has reached it.
/// </summary>
public sealed record FeedbackResult(
    FeedbackStatus Status,
    FeedbackOutcome? Outcome = null,
    int? PendingCount = null,
    int? RetrainThreshold = null)
{
    public bool RetrainingDue => RetrainThreshold is > 0 && PendingCount >= RetrainThreshold;
}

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
}
