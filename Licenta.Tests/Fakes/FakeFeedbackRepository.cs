using Licenta.Core.Data;

namespace Licenta.Tests.Fakes;

/// <summary>
/// In-memory <see cref="IFeedbackRepository"/> with recorded calls. Re-trainings follow the rules
/// of docs/feedback.md: a started re-training is running until it is finished or decided, a
/// closed one cannot be closed again (Conflict / <c>not_running</c>), and the decision applies the
/// promotion rule of <c>usp_Retraining_Complete</c> to the Challenger's stored numbers and the
/// Champion's measured ones, changing the Champion only when it promotes.
/// </summary>
internal sealed class FakeFeedbackRepository : IFeedbackRepository
{
    private readonly HashSet<long> _running = [];
    private long _nextRetrainingId = 77;

    public FakeFeedbackRepository(List<string>? journal = null) => Journal = journal ?? [];

    /// <summary>Can be shared with the other fakes to check the order of calls across them.</summary>
    public List<string> Journal { get; }

    /// <summary>Sessions (token in hex) the database refuses: every call made with one answers Unauthorized.</summary>
    public HashSet<string> RefusedSessions { get; } = new(StringComparer.Ordinal);

    // ----- feedback

    public AddFeedbackRecord AddResult { get; set; } = new(FeedbackDbStatus.Done, 501, FeedbackDbOutcome.Added, 9001, 1, 50);

    public List<NewFeedback> AddedFeedback { get; } = [];

    /// <summary>What an undo answers; by default a feedback without a picture in the dataset.</summary>
    public UndoFeedbackRecord UndoResult { get; set; } = new(FeedbackDbStatus.Done, PendingCount: 0, RetrainThreshold: 50);

    public List<long> UndoneInspections { get; } = [];

    /// <summary>The feedback each undo named, in the order of <see cref="UndoneInspections"/>.</summary>
    public List<long> UndoneFeedback { get; } = [];

    // ----- queue and threshold

    public RetrainingQueueRecord QueueResult { get; set; } = new(FeedbackDbStatus.Done, []);

    public FeedbackDbStatus ThresholdResult { get; set; } = FeedbackDbStatus.Done;

    public List<(int ProjectId, int Threshold)> Thresholds { get; } = [];

    // ----- re-trainings

    /// <summary>The project's Champion as the database sees it; the decision changes it when it promotes.</summary>
    public long ChampionModelId { get; set; } = 30;

    public int ChampionVersion { get; set; } = 3;

    public int Seed { get; set; } = 5;

    /// <summary>The miss rate of the Champion's training; null when it used the automatic threshold rule.</summary>
    public int? MaxMissRatePermille { get; set; } = 20;

    public int PendingFeedback { get; set; } = 12;

    /// <summary>When set, the start answers this instead of starting.</summary>
    public BeginRetrainingRecord? BeginRefusal { get; set; }

    public List<(int ProjectId, RetrainingDbTrigger Trigger)> Begun { get; } = [];

    /// <summary>The Challenger's test numbers as stored with its model (TP, FN, FP, TN), by model id.</summary>
    public Dictionary<long, (int Tp, int Fn, int Fp, int Tn)> ModelTests { get; } = [];

    /// <summary>When set, the decision is refused with this reason and nothing is written.</summary>
    public string? CompleteConflict { get; set; }

    /// <summary>When set, the decision answers this (after recording the call) instead of deciding.</summary>
    public CompleteRetrainingRecord? CompleteOverride { get; set; }

    /// <summary>The folders the database reports as deleted when it promotes.</summary>
    public List<Guid> DeletedOnPromotion { get; } = [];

    public List<CompletedRetraining> Completed { get; } = [];

    public List<(long RetrainingId, RetrainingDbState State, string? ReasonCode)> Finished { get; } = [];

    /// <summary>Answers of the next <c>_Finish</c> calls, one each, instead of the rule.</summary>
    public Queue<FeedbackDbStatus> FinishScript { get; } = new();

    /// <summary>Decisions taken, by re-training.</summary>
    public Dictionary<long, (RetrainingDbDecision Decision, string? Reason)> Decisions { get; } = [];

    public RetrainingListRecord ListResult { get; set; } = new(FeedbackDbStatus.Done, []);

    // ----- common

    /// <summary>Thrown by every call, or only by <see cref="ThrowOnCall"/> when that is set.</summary>
    public Exception? Exception { get; set; }

    public string? ThrowOnCall { get; set; }

    /// <summary>Runs before a call answers, with the name of the call.</summary>
    public Action<string>? OnCall { get; set; }

    public List<string> Calls { get; } = [];

    /// <summary>The token arrays exactly as received, so a test can check they were zeroed afterwards.</summary>
    public List<byte[]> ReceivedTokens { get; } = [];

    /// <summary>A copy of each token taken when it arrived, to check which session it came from.</summary>
    public List<byte[]> TokenValues { get; } = [];

    /// <summary>Whether each call could still be cancelled by the caller.</summary>
    public List<(string Call, bool Cancellable)> Cancellation { get; } = [];

    /// <summary>The managed thread each call arrived on.</summary>
    public List<int> CallThreads { get; } = [];

    /// <summary>The re-trainings still running.</summary>
    public IReadOnlyCollection<long> Running => _running;

    public Task<AddFeedbackRecord> AddFeedbackAsync(byte[] sessionToken, NewFeedback feedback, CancellationToken cancellationToken)
    {
        AddedFeedback.Add(feedback);
        return Run(nameof(AddFeedbackAsync), sessionToken, () => AddResult, new AddFeedbackRecord(FeedbackDbStatus.Unauthorized), cancellationToken);
    }

    public Task<UndoFeedbackRecord> UndoFeedbackAsync(byte[] sessionToken, long inspectionId, long feedbackId, CancellationToken cancellationToken)
    {
        UndoneInspections.Add(inspectionId);
        UndoneFeedback.Add(feedbackId);
        return Run(nameof(UndoFeedbackAsync), sessionToken, () => UndoResult, new UndoFeedbackRecord(FeedbackDbStatus.Unauthorized), cancellationToken);
    }

    public Task<RetrainingQueueRecord> ListRetrainingQueueAsync(byte[] sessionToken, CancellationToken cancellationToken) =>
        Run(nameof(ListRetrainingQueueAsync), sessionToken, () => QueueResult, new RetrainingQueueRecord(FeedbackDbStatus.Unauthorized, []), cancellationToken);

    public Task<FeedbackDbStatus> SetRetrainThresholdAsync(byte[] sessionToken, int projectId, int threshold, CancellationToken cancellationToken)
    {
        Thresholds.Add((projectId, threshold));
        return Run(nameof(SetRetrainThresholdAsync), sessionToken, () => ThresholdResult, FeedbackDbStatus.Unauthorized, cancellationToken);
    }

    public Task<BeginRetrainingRecord> BeginRetrainingAsync(byte[] sessionToken, int projectId, RetrainingDbTrigger trigger, CancellationToken cancellationToken)
    {
        Begun.Add((projectId, trigger));
        return Run(nameof(BeginRetrainingAsync), sessionToken, () =>
        {
            if (BeginRefusal is { } refusal)
            {
                return refusal;
            }

            var id = _nextRetrainingId++;
            _running.Add(id);
            return new BeginRetrainingRecord(FeedbackDbStatus.Done, id, PendingFeedback, ChampionModelId, ChampionVersion, Seed, MaxMissRatePermille);
        }, new BeginRetrainingRecord(FeedbackDbStatus.Unauthorized), cancellationToken);
    }

    public Task<FeedbackDbStatus> FinishRetrainingAsync(byte[] sessionToken, long retrainingId, RetrainingDbState state, string? reasonCode, CancellationToken cancellationToken) =>
        Run(nameof(FinishRetrainingAsync), sessionToken, () =>
        {
            Finished.Add((retrainingId, state, reasonCode));
            if (FinishScript.TryDequeue(out var scripted))
            {
                return scripted;
            }

            if ((state == RetrainingDbState.Failed) != (reasonCode is not null) || state is not (RetrainingDbState.Failed or RetrainingDbState.Cancelled))
            {
                return FeedbackDbStatus.InvalidInput;
            }

            return _running.Remove(retrainingId) ? FeedbackDbStatus.Done : FeedbackDbStatus.Conflict;
        }, FeedbackDbStatus.Unauthorized, cancellationToken);

    public Task<CompleteRetrainingRecord> CompleteRetrainingAsync(byte[] sessionToken, CompletedRetraining retraining, CancellationToken cancellationToken) =>
        Run(nameof(CompleteRetrainingAsync), sessionToken, () =>
        {
            Completed.Add(retraining);
            if (CompleteOverride is { } scripted)
            {
                return scripted;
            }

            if (!_running.Contains(retraining.RetrainingId))
            {
                return Conflict(FeedbackDbRules.ReasonNotRunning);
            }

            if (CompleteConflict is { } reason)
            {
                return Conflict(reason);
            }

            if (!ModelTests.TryGetValue(retraining.ChallengerModelId, out var challenger))
            {
                return Conflict(FeedbackDbRules.ReasonChallengerInvalid);
            }

            if (retraining.ChampionTruePositives + retraining.ChampionFalseNegatives != challenger.Tp + challenger.Fn
                || retraining.ChampionFalsePositives + retraining.ChampionTrueNegatives != challenger.Fp + challenger.Tn)
            {
                return new CompleteRetrainingRecord(FeedbackDbStatus.InvalidInput, null, null, []);
            }

            // The rule of usp_Retraining_Complete.
            _running.Remove(retraining.RetrainingId);
            if (challenger.Fn <= retraining.ChampionFalseNegatives
                && challenger.Tp + challenger.Tn > retraining.ChampionTruePositives + retraining.ChampionTrueNegatives)
            {
                ChampionModelId = retraining.ChallengerModelId;
                ChampionVersion++;
                Decisions[retraining.RetrainingId] = (RetrainingDbDecision.Promoted, null);
                return new CompleteRetrainingRecord(FeedbackDbStatus.Done, RetrainingDbDecision.Promoted, null, [.. DeletedOnPromotion]);
            }

            var kept = challenger.Fn > retraining.ChampionFalseNegatives ? FeedbackDbRules.ReasonMoreMissedDefects : FeedbackDbRules.ReasonNotBetter;
            Decisions[retraining.RetrainingId] = (RetrainingDbDecision.Kept, kept);
            return new CompleteRetrainingRecord(FeedbackDbStatus.Done, RetrainingDbDecision.Kept, kept, []);
        }, new CompleteRetrainingRecord(FeedbackDbStatus.Unauthorized, null, null, []), cancellationToken);

    public Task<RetrainingListRecord> ListRetrainingsAsync(byte[] sessionToken, int projectId, CancellationToken cancellationToken) =>
        Run(nameof(ListRetrainingsAsync), sessionToken, () => ListResult, new RetrainingListRecord(FeedbackDbStatus.Unauthorized, []), cancellationToken);

    private static CompleteRetrainingRecord Conflict(string reason) => new(FeedbackDbStatus.Conflict, null, reason, []);

    private Task<T> Run<T>(string call, byte[] token, Func<T> answer, T unauthorized, CancellationToken cancellationToken)
    {
        Calls.Add(call);
        ReceivedTokens.Add(token);
        TokenValues.Add([.. token]);
        Cancellation.Add((call, cancellationToken.CanBeCanceled));
        CallThreads.Add(Environment.CurrentManagedThreadId);
        Journal.Add("feedback:" + call);
        OnCall?.Invoke(call);
        if (Exception is { } exception && (ThrowOnCall is null || ThrowOnCall == call))
        {
            return Task.FromException<T>(exception);
        }

        return Task.FromResult(RefusedSessions.Contains(Convert.ToHexString(token)) ? unauthorized : answer());
    }
}
