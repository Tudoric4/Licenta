using Licenta.Core.Dataset;
using Licenta.Core.Retraining;

namespace Licenta.Tests.Fakes;

/// <summary>Scripted <see cref="IRetrainingService"/> that records what it was asked.</summary>
internal sealed class FakeRetrainingService : IRetrainingService
{
    public RetrainingQueueResult QueueResult { get; set; } = new(DatasetStatus.Done, []);

    public RetrainingListResult ListResult { get; set; } = new(DatasetStatus.Done, []);

    public DatasetStatus ThresholdStatus { get; set; } = DatasetStatus.Done;

    public RetrainingResult RunResult { get; set; } = new(RetrainingStatus.Done, RetrainingDecision.Promoted, null, 1, 2);

    /// <summary>Reported, in order, before <see cref="RunAsync"/> waits for <see cref="RunGate"/> or answers.</summary>
    public List<RetrainingProgress> ProgressScript { get; } = [];

    /// <summary>When set, the re-training does not answer until the test completes it (or the token is cancelled).</summary>
    public TaskCompletionSource? RunGate { get; set; }

    /// <summary>When set, the queue does not answer until the test completes it.</summary>
    public TaskCompletionSource? QueueGate { get; set; }

    /// <summary>Completed when <see cref="RunAsync"/> has reported its progress and reached the gate.</summary>
    public TaskCompletionSource RunStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Thrown by the calls (all of them, or only <see cref="ThrowOnCall"/> when that is set).</summary>
    public Exception? Exception { get; set; }

    public string? ThrowOnCall { get; set; }

    public int QueueCalls { get; private set; }

    public List<(int ProjectId, int Threshold)> Thresholds { get; } = [];

    public List<(int ProjectId, RetrainingTrigger Trigger)> Runs { get; } = [];

    public List<Func<CancellationToken, Task<bool>>?> RenewCallbacks { get; } = [];

    public async Task<RetrainingQueueResult> ListQueueAsync(CancellationToken cancellationToken = default)
    {
        QueueCalls++;
        Throw(nameof(ListQueueAsync));
        if (QueueGate is { } gate)
        {
            await gate.Task.WaitAsync(cancellationToken);
        }

        cancellationToken.ThrowIfCancellationRequested();
        return QueueResult;
    }

    public Task<DatasetStatus> SetThresholdAsync(int projectId, int threshold, CancellationToken cancellationToken = default)
    {
        Thresholds.Add((projectId, threshold));
        Throw(nameof(SetThresholdAsync));
        return Task.FromResult(ThresholdStatus);
    }

    public Task<RetrainingListResult> ListAsync(int projectId, CancellationToken cancellationToken = default)
    {
        Throw(nameof(ListAsync));
        return Task.FromResult(ListResult);
    }

    public async Task<RetrainingResult> RunAsync(int projectId, RetrainingTrigger trigger, IProgress<RetrainingProgress>? progress = null, Func<CancellationToken, Task<bool>>? renewSession = null, CancellationToken cancellationToken = default)
    {
        Runs.Add((projectId, trigger));
        RenewCallbacks.Add(renewSession);
        Throw(nameof(RunAsync));
        foreach (var step in ProgressScript)
        {
            progress?.Report(step);
        }

        RunStarted.TrySetResult();
        if (RunGate is { } gate)
        {
            await gate.Task.WaitAsync(cancellationToken);
        }

        cancellationToken.ThrowIfCancellationRequested();
        return RunResult;
    }

    private void Throw(string call)
    {
        if (Exception is { } ex && (ThrowOnCall is null || ThrowOnCall == call))
        {
            throw ex;
        }
    }
}

/// <summary>Records the checks it was asked for.</summary>
internal sealed class FakeRetrainingTrigger : IRetrainingTrigger
{
    public int Calls { get; private set; }

    public Exception? Exception { get; set; }

    /// <summary>Called at every check, before it answers.</summary>
    public Action? OnCheck { get; set; }

    public Task CheckAsync(CancellationToken cancellationToken = default)
    {
        Calls++;
        OnCheck?.Invoke();
        return Exception is { } ex ? Task.FromException(ex) : Task.CompletedTask;
    }
}
