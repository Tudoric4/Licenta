using Licenta.Core.Dataset;
using Licenta.Core.Evaluation;

namespace Licenta.Tests.Fakes;

/// <summary>Scripted <see cref="IDatasetEvaluationService"/> that records what it was asked.</summary>
internal sealed class FakeDatasetEvaluationService : IDatasetEvaluationService
{
    public EvaluationRunResult EvaluateResult { get; set; } = new(EvaluationStatus.Failed, null, null);

    /// <summary>Reported, in order, before <see cref="EvaluateAsync"/> waits for <see cref="EvaluateGate"/> or answers.</summary>
    public List<EvaluationProgress> ProgressScript { get; } = [];

    /// <summary>When set, the evaluation does not answer until the test completes it (or the token is cancelled).</summary>
    public TaskCompletionSource? EvaluateGate { get; set; }

    /// <summary>Completed when <see cref="EvaluateAsync"/> has reported its progress and reached the gate.</summary>
    public TaskCompletionSource EvaluateStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public EvaluationHistoryResult ListResult { get; set; } = new(DatasetStatus.Done, []);

    /// <summary>The answer of every GetAsync not found in <see cref="Details"/>.</summary>
    public EvaluationDetailResult DetailResult { get; set; } = new(DatasetStatus.NotFound, null, null);

    public Dictionary<long, EvaluationDetailResult> Details { get; } = [];

    public DatasetStatus ThresholdsStatus { get; set; } = DatasetStatus.Done;

    /// <summary>Thrown by the calls (all of them, or only <see cref="ThrowOnCall"/> when that is set).</summary>
    public Exception? Exception { get; set; }

    public string? ThrowOnCall { get; set; }

    /// <summary>Runs after the history was answered; lets a test change the next answer.</summary>
    public Action? AfterList { get; set; }

    public List<string> Calls { get; } = [];

    public List<int> EvaluatedProjects { get; } = [];

    public List<int> ListedProjects { get; } = [];

    public List<long> RequestedDetails { get; } = [];

    public List<(int ProjectId, QualityThresholds Thresholds)> ThresholdChanges { get; } = [];

    public CancellationToken LastEvaluateToken { get; private set; }

    public async Task<EvaluationRunResult> EvaluateAsync(int projectId, IProgress<EvaluationProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        Calls.Add(nameof(EvaluateAsync));
        EvaluatedProjects.Add(projectId);
        LastEvaluateToken = cancellationToken;
        if (Throws(nameof(EvaluateAsync)))
        {
            throw Exception!;
        }

        cancellationToken.ThrowIfCancellationRequested();
        foreach (var step in ProgressScript)
        {
            progress?.Report(step);
        }

        EvaluateStarted.TrySetResult();
        if (EvaluateGate is { } gate)
        {
            await gate.Task.WaitAsync(cancellationToken);
        }

        return EvaluateResult;
    }

    public Task<EvaluationHistoryResult> ListAsync(int projectId, CancellationToken cancellationToken = default)
    {
        Calls.Add(nameof(ListAsync));
        ListedProjects.Add(projectId);
        if (Throws(nameof(ListAsync)))
        {
            return Task.FromException<EvaluationHistoryResult>(Exception!);
        }

        var result = ListResult;
        AfterList?.Invoke();
        return Task.FromResult(result);
    }

    public Task<EvaluationDetailResult> GetAsync(long evaluationId, CancellationToken cancellationToken = default)
    {
        Calls.Add(nameof(GetAsync));
        RequestedDetails.Add(evaluationId);
        if (Throws(nameof(GetAsync)))
        {
            return Task.FromException<EvaluationDetailResult>(Exception!);
        }

        return Task.FromResult(Details.TryGetValue(evaluationId, out var detail) ? detail : DetailResult);
    }

    public Task<DatasetStatus> SetThresholdsAsync(int projectId, QualityThresholds thresholds, CancellationToken cancellationToken = default)
    {
        Calls.Add(nameof(SetThresholdsAsync));
        ThresholdChanges.Add((projectId, thresholds));
        return Throws(nameof(SetThresholdsAsync))
            ? Task.FromException<DatasetStatus>(Exception!)
            : Task.FromResult(ThresholdsStatus);
    }

    private bool Throws(string call) => Exception is not null && (ThrowOnCall is null || ThrowOnCall == call);
}
