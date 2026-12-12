using System.Collections.Concurrent;
using Licenta.Core.Data;

namespace Licenta.Tests.Fakes;

/// <summary>In-memory <see cref="ITrainingRepository"/> with scripted answers and recorded calls.</summary>
internal sealed class FakeTrainingRepository : ITrainingRepository
{
    /// <summary>
    /// Every renewal, in order. Written from thread-pool threads (that is where renewals come
    /// from), so it is read only through <see cref="Heartbeats"/> and <see cref="HeartbeatCount"/>.
    /// </summary>
    private readonly List<(long RunId, byte[] Received, byte[] Value, bool Cancellable)> _heartbeats = [];

    public FakeTrainingRepository(List<string>? journal = null) => Journal = journal ?? [];

    /// <summary>Can be shared with the other fakes to check the order of calls across them.</summary>
    public List<string> Journal { get; }

    public StartTrainingRecord StartResult { get; set; } =
        new(DatasetDbStatus.Done, 41, EvaluationDbVerdict.Green, new TrainingSetCounts(0, 0, 0, 0), []);

    public DatasetDbStatus FinishResult { get; set; } = DatasetDbStatus.Done;

    /// <summary>Answers of the next <c>_Finish</c> calls, one each; after them <see cref="FinishResult"/>.</summary>
    public Queue<DatasetDbStatus> FinishScript { get; } = new();

    public CompleteTrainingRecord CompleteResult { get; set; } = new(DatasetDbStatus.Done, 9, 3, ModelDbState.Challenger, []);

    /// <summary>Answers of the next <c>_Complete</c> calls, one each; after them <see cref="CompleteResult"/>.</summary>
    public Queue<CompleteTrainingRecord> CompleteScript { get; } = new();

    /// <summary>
    /// What the next <c>_Complete</c> calls fail with, one each, before any of them answers: a
    /// database that cannot be reached when the result arrives.
    /// </summary>
    public Queue<Exception> CompleteFailures { get; } = new();

    /// <summary>The answer of a renewal that <see cref="HeartbeatScript"/> does not script.</summary>
    public DatasetDbStatus HeartbeatResult { get; set; } = DatasetDbStatus.Done;

    /// <summary>What the next renewals do, one each: answer, or throw.</summary>
    public ConcurrentQueue<Func<DatasetDbStatus>> HeartbeatScript { get; } = new();

    public TrainingRunListRecord RunsResult { get; set; } = new(DatasetDbStatus.Done, []);

    public ModelListRecord ModelsResult { get; set; } = new(DatasetDbStatus.Done, []);

    public ModelDetailRecord DetailResult { get; set; } = new(DatasetDbStatus.NotFound, null, null, null, null, null, null, null);

    public SetChampionRecord ChampionResult { get; set; } = new(DatasetDbStatus.Done, []);

    /// <summary>Thrown by every call, or only by <see cref="ThrowOnCall"/> when that is set.</summary>
    public Exception? Exception { get; set; }

    public string? ThrowOnCall { get; set; }

    /// <summary>Runs before a call answers, with the name of the call.</summary>
    public Action<string>? OnCall { get; set; }

    /// <summary>When set, the call with this name does not answer until <see cref="HeldCallGate"/> is completed.</summary>
    public string? HeldCall { get; set; }

    public TaskCompletionSource HeldCallGate { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public List<string> Calls { get; } = [];

    /// <summary>The token arrays exactly as received, so a test can check they were zeroed afterwards.</summary>
    public List<byte[]> ReceivedTokens { get; } = [];

    /// <summary>A copy of each token taken when it arrived, to check which session it came from.</summary>
    public List<byte[]> TokenValues { get; } = [];

    /// <summary>Whether each call could still be cancelled by the caller.</summary>
    public List<(string Call, bool Cancellable)> Cancellation { get; } = [];

    public List<NewTrainingRun> Started { get; } = [];

    /// <summary>The lease token of each start: the array exactly as received, and a copy of its value on arrival.</summary>
    public List<(byte[] Received, byte[] Value)> StartLeases { get; } = [];

    public List<(long RunId, TrainingRunDbState State, string? ErrorCode, int DurationMs)> Finished { get; } = [];

    public List<CompletedTraining> Completed { get; } = [];

    public List<long> ChampionRequests { get; } = [];

    /// <summary>
    /// Every renewal so far, in order: the run, the lease token array exactly as received, a copy
    /// of its value on arrival, and whether the caller could still cancel the call.
    /// </summary>
    public IReadOnlyList<(long RunId, byte[] Received, byte[] Value, bool Cancellable)> Heartbeats
    {
        get
        {
            lock (_heartbeats)
            {
                return [.. _heartbeats];
            }
        }
    }

    public int HeartbeatCount
    {
        get
        {
            lock (_heartbeats)
            {
                return _heartbeats.Count;
            }
        }
    }

    /// <summary>
    /// Not written to <see cref="Calls"/> or to the journal: renewals come from another thread at
    /// moments of their own, and those lists hold the order of what the training itself does.
    /// </summary>
    public Task<DatasetDbStatus> HeartbeatTrainingRunAsync(long trainingRunId, byte[] leaseToken, CancellationToken cancellationToken)
    {
        lock (_heartbeats)
        {
            _heartbeats.Add((trainingRunId, leaseToken, [.. leaseToken], cancellationToken.CanBeCanceled));
        }

        try
        {
            return Task.FromResult(HeartbeatScript.TryDequeue(out var scripted) ? scripted() : HeartbeatResult);
        }
        catch (DataAccessException ex)
        {
            return Task.FromException<DatasetDbStatus>(ex);
        }
    }

    public Task<StartTrainingRecord> StartTrainingRunAsync(byte[] sessionToken, NewTrainingRun run, byte[] leaseToken, CancellationToken cancellationToken)
    {
        Started.Add(run);
        StartLeases.Add((leaseToken, [.. leaseToken]));
        return Run(nameof(StartTrainingRunAsync), sessionToken, () => StartResult, cancellationToken);
    }

    public Task<DatasetDbStatus> FinishTrainingRunAsync(byte[] sessionToken, long trainingRunId, TrainingRunDbState state, string? errorCode, int durationMs, CancellationToken cancellationToken)
    {
        Finished.Add((trainingRunId, state, errorCode, durationMs));
        return Run(nameof(FinishTrainingRunAsync), sessionToken, () => FinishScript.TryDequeue(out var scripted) ? scripted : FinishResult, cancellationToken);
    }

    public Task<CompleteTrainingRecord> CompleteTrainingRunAsync(byte[] sessionToken, CompletedTraining training, CancellationToken cancellationToken)
    {
        Completed.Add(training);
        CompleteFailures.TryDequeue(out var failure);
        return Run(
            nameof(CompleteTrainingRunAsync),
            sessionToken,
            () => CompleteScript.TryDequeue(out var scripted) ? scripted : CompleteResult,
            cancellationToken,
            failure);
    }

    public Task<TrainingRunListRecord> ListTrainingRunsAsync(byte[] sessionToken, int projectId, CancellationToken cancellationToken) =>
        Run(nameof(ListTrainingRunsAsync), sessionToken, () => RunsResult, cancellationToken);

    public Task<ModelListRecord> ListModelsAsync(byte[] sessionToken, int projectId, CancellationToken cancellationToken) =>
        Run(nameof(ListModelsAsync), sessionToken, () => ModelsResult, cancellationToken);

    public Task<ModelDetailRecord> GetModelAsync(byte[] sessionToken, long modelId, CancellationToken cancellationToken) =>
        Run(nameof(GetModelAsync), sessionToken, () => DetailResult, cancellationToken);

    public Task<SetChampionRecord> SetChampionAsync(byte[] sessionToken, long modelId, CancellationToken cancellationToken)
    {
        ChampionRequests.Add(modelId);
        return Run(nameof(SetChampionAsync), sessionToken, () => ChampionResult, cancellationToken);
    }

    private Task<T> Run<T>(string call, byte[] token, Func<T> answer, CancellationToken cancellationToken, Exception? failure = null)
    {
        Calls.Add(call);
        ReceivedTokens.Add(token);
        TokenValues.Add([.. token]);
        Cancellation.Add((call, cancellationToken.CanBeCanceled));
        Journal.Add("training:" + call);
        OnCall?.Invoke(call);
        if (failure is not null)
        {
            return Task.FromException<T>(failure);
        }

        if (Exception is { } exception && (ThrowOnCall is null || ThrowOnCall == call))
        {
            return Task.FromException<T>(exception);
        }

        return HeldCall == call ? HeldAsync(answer) : Task.FromResult(answer());
    }

    private async Task<T> HeldAsync<T>(Func<T> answer)
    {
        await HeldCallGate.Task;
        return answer();
    }
}
