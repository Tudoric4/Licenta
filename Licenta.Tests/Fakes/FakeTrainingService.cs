using Licenta.Core.Dataset;
using Licenta.Core.Training;

namespace Licenta.Tests.Fakes;

/// <summary>Scripted <see cref="ITrainingService"/> that records what it was asked.</summary>
internal sealed class FakeTrainingService : ITrainingService
{
    public TrainingRunResult TrainResult { get; set; } = new(TrainingStatus.Failed, null, null, null, null);

    /// <summary>Reported, in order, before <see cref="TrainAsync"/> waits for <see cref="TrainGate"/> or answers.</summary>
    public List<TrainingProgress> ProgressScript { get; } = [];

    /// <summary>When set, the training does not answer until the test completes it (or the token is cancelled).</summary>
    public TaskCompletionSource? TrainGate { get; set; }

    /// <summary>Completed when <see cref="TrainAsync"/> has reported its progress and reached the gate.</summary>
    public TaskCompletionSource TrainStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public TrainingRunListResult RunsResult { get; set; } = new(DatasetStatus.Done, []);

    public TrainingModelListResult ModelsResult { get; set; } = new(DatasetStatus.Done, []);

    /// <summary>The answer of every GetModelAsync not found in <see cref="Details"/>.</summary>
    public TrainingModelDetailResult DetailResult { get; set; } = new(DatasetStatus.NotFound, null, null);

    public Dictionary<long, TrainingModelDetailResult> Details { get; } = [];

    /// <summary>When set, the next GetModelAsync does not answer until the test completes it.</summary>
    public TaskCompletionSource? DetailGate { get; set; }

    public DatasetStatus ChampionStatus { get; set; } = DatasetStatus.Done;

    /// <summary>Runs when a champion is made, before the answer (lets a test change the lists).</summary>
    public Action? OnChampion { get; set; }

    /// <summary>Thrown by the calls (all of them, or only <see cref="ThrowOnCall"/> when that is set).</summary>
    public Exception? Exception { get; set; }

    public string? ThrowOnCall { get; set; }

    public List<string> Calls { get; } = [];

    public List<(int ProjectId, TrainingSettings Settings)> Trained { get; } = [];

    public List<long> RequestedModels { get; } = [];

    public List<(int ProjectId, long ModelId)> Champions { get; } = [];

    public CancellationToken LastTrainToken { get; private set; }

    /// <summary>The callback each <see cref="TrainAsync"/> call was given for waiting for a new session.</summary>
    public List<Func<CancellationToken, Task<bool>>?> RenewCallbacks { get; } = [];

    /// <summary>
    /// Runs inside <see cref="TrainAsync"/> after the progress was reported, with the callback
    /// and the token of the call: what the real service does when its result is refused.
    /// </summary>
    public Func<Func<CancellationToken, Task<bool>>?, CancellationToken, Task>? DuringTraining { get; set; }

    public async Task<TrainingRunResult> TrainAsync(int projectId, TrainingSettings settings, IProgress<TrainingProgress>? progress = null, Func<CancellationToken, Task<bool>>? renewSession = null, CancellationToken cancellationToken = default)
    {
        Calls.Add(nameof(TrainAsync));
        Trained.Add((projectId, settings));
        RenewCallbacks.Add(renewSession);
        LastTrainToken = cancellationToken;
        if (Throws(nameof(TrainAsync)))
        {
            throw Exception!;
        }

        cancellationToken.ThrowIfCancellationRequested();
        foreach (var step in ProgressScript)
        {
            progress?.Report(step);
        }

        if (DuringTraining is { } during)
        {
            await during(renewSession, cancellationToken);
        }

        TrainStarted.TrySetResult();
        if (TrainGate is { } gate)
        {
            await gate.Task.WaitAsync(cancellationToken);
        }

        return TrainResult;
    }

    public Task<TrainingRunListResult> ListRunsAsync(int projectId, CancellationToken cancellationToken = default) =>
        Run(nameof(ListRunsAsync), () => RunsResult);

    public Task<TrainingModelListResult> ListModelsAsync(int projectId, CancellationToken cancellationToken = default) =>
        Run(nameof(ListModelsAsync), () => ModelsResult);

    public async Task<TrainingModelDetailResult> GetModelAsync(long modelId, CancellationToken cancellationToken = default)
    {
        RequestedModels.Add(modelId);
        if (DetailGate is { } gate)
        {
            // One call only: the next ones answer at once.
            DetailGate = null;
            await gate.Task.WaitAsync(cancellationToken);
        }

        return await Run(nameof(GetModelAsync), () => Details.TryGetValue(modelId, out var detail) ? detail : DetailResult);
    }

    public Task<DatasetStatus> SetChampionAsync(int projectId, long modelId, CancellationToken cancellationToken = default)
    {
        Champions.Add((projectId, modelId));
        return Run(nameof(SetChampionAsync), () =>
        {
            OnChampion?.Invoke();
            return ChampionStatus;
        });
    }

    private Task<T> Run<T>(string call, Func<T> answer)
    {
        Calls.Add(call);
        return Throws(call) ? Task.FromException<T>(Exception!) : Task.FromResult(answer());
    }

    private bool Throws(string call) => Exception is not null && (ThrowOnCall is null || ThrowOnCall == call);
}
