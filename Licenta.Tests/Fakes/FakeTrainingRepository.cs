using Licenta.Core.Data;

namespace Licenta.Tests.Fakes;

/// <summary>In-memory <see cref="ITrainingRepository"/> with scripted answers and recorded calls.</summary>
internal sealed class FakeTrainingRepository : ITrainingRepository
{
    public FakeTrainingRepository(List<string>? journal = null) => Journal = journal ?? [];

    /// <summary>Can be shared with the other fakes to check the order of calls across them.</summary>
    public List<string> Journal { get; }

    public StartTrainingRecord StartResult { get; set; } =
        new(DatasetDbStatus.Done, 41, EvaluationDbVerdict.Green, new TrainingSetCounts(0, 0, 0, 0), []);

    public DatasetDbStatus FinishResult { get; set; } = DatasetDbStatus.Done;

    public CompleteTrainingRecord CompleteResult { get; set; } = new(DatasetDbStatus.Done, 9, 3, ModelDbState.Challenger, []);

    public TrainingRunListRecord RunsResult { get; set; } = new(DatasetDbStatus.Done, []);

    public ModelListRecord ModelsResult { get; set; } = new(DatasetDbStatus.Done, []);

    public ModelDetailRecord DetailResult { get; set; } = new(DatasetDbStatus.NotFound, null, null, null, null, null, null, null);

    public SetChampionRecord ChampionResult { get; set; } = new(DatasetDbStatus.Done, []);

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

    public List<NewTrainingRun> Started { get; } = [];

    public List<(long RunId, TrainingRunDbState State, string? ErrorCode, int DurationMs)> Finished { get; } = [];

    public List<CompletedTraining> Completed { get; } = [];

    public List<long> ChampionRequests { get; } = [];

    public Task<DatasetDbStatus> HeartbeatTrainingRunAsync(long trainingRunId, byte[] leaseToken, CancellationToken cancellationToken) =>
        Task.FromResult(DatasetDbStatus.Done);

    public Task<StartTrainingRecord> StartTrainingRunAsync(byte[] sessionToken, NewTrainingRun run, byte[] leaseToken, CancellationToken cancellationToken)
    {
        Started.Add(run);
        return Run(nameof(StartTrainingRunAsync), sessionToken, () => StartResult, cancellationToken);
    }

    public Task<DatasetDbStatus> FinishTrainingRunAsync(byte[] sessionToken, long trainingRunId, TrainingRunDbState state, string? errorCode, int durationMs, CancellationToken cancellationToken)
    {
        Finished.Add((trainingRunId, state, errorCode, durationMs));
        return Run(nameof(FinishTrainingRunAsync), sessionToken, () => FinishResult, cancellationToken);
    }

    public Task<CompleteTrainingRecord> CompleteTrainingRunAsync(byte[] sessionToken, CompletedTraining training, CancellationToken cancellationToken)
    {
        Completed.Add(training);
        return Run(nameof(CompleteTrainingRunAsync), sessionToken, () => CompleteResult, cancellationToken);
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

    private Task<T> Run<T>(string call, byte[] token, Func<T> answer, CancellationToken cancellationToken)
    {
        Calls.Add(call);
        ReceivedTokens.Add(token);
        TokenValues.Add([.. token]);
        Cancellation.Add((call, cancellationToken.CanBeCanceled));
        Journal.Add("training:" + call);
        OnCall?.Invoke(call);
        if (Exception is { } exception && (ThrowOnCall is null || ThrowOnCall == call))
        {
            return Task.FromException<T>(exception);
        }

        return Task.FromResult(answer());
    }
}
