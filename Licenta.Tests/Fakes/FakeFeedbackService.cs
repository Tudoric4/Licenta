using Licenta.Core.Feedback;
using Licenta.Core.Inspection;

namespace Licenta.Tests.Fakes;

/// <summary>Scripted <see cref="IFeedbackService"/> that records what it was given.</summary>
internal sealed class FakeFeedbackService : IFeedbackService
{
    public FeedbackResult Result { get; set; } = new(FeedbackStatus.Done, FeedbackOutcome.Added, 1, 0, 501);

    /// <summary>When set, the call does not answer until the test completes it (or the token is cancelled).</summary>
    public TaskCompletionSource? Gate { get; set; }

    public Exception? Exception { get; set; }

    public List<(InspectionProject Project, InspectionResult Result, FeedbackLabel Label, byte[]? Mask)> Submitted { get; } = [];

    // ----- undo

    public FeedbackUndoResult UndoResult { get; set; } = new(FeedbackUndoStatus.Done, true, 0, 0);

    /// <summary>When set, the undo does not answer until the test completes it (or the token is cancelled).</summary>
    public TaskCompletionSource? UndoGate { get; set; }

    public Exception? UndoException { get; set; }

    public List<InspectionResult> Undone { get; } = [];

    /// <summary>The feedback each undo named, in the order of <see cref="Undone"/>.</summary>
    public List<long> UndoneFeedback { get; } = [];

    public async Task<FeedbackUndoResult> UndoAsync(InspectionResult result, long feedbackId, CancellationToken cancellationToken = default)
    {
        Undone.Add(result);
        UndoneFeedback.Add(feedbackId);
        if (UndoGate is { } gate)
        {
            await gate.Task.WaitAsync(cancellationToken);
        }

        cancellationToken.ThrowIfCancellationRequested();
        return UndoException is { } ex ? throw ex : UndoResult;
    }

    public async Task<FeedbackResult> SubmitAsync(InspectionProject project, InspectionResult result, FeedbackLabel label, byte[]? maskPng = null, CancellationToken cancellationToken = default)
    {
        Submitted.Add((project, result, label, maskPng));
        if (Gate is { } gate)
        {
            await gate.Task.WaitAsync(cancellationToken);
        }

        cancellationToken.ThrowIfCancellationRequested();
        return Exception is { } ex ? throw ex : Result;
    }
}
