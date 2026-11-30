using Licenta.Core.Data;
using Licenta.Core.Dataset;

namespace Licenta.Tests.Fakes;

/// <summary>In-memory <see cref="IEvaluationRepository"/> with scripted answers and recorded calls.</summary>
internal sealed class FakeEvaluationRepository : IEvaluationRepository
{
    public FakeEvaluationRepository(List<string>? journal = null) => Journal = journal ?? [];

    /// <summary>Can be shared with <see cref="FakeDatasetRepository"/> to check the order of calls across both.</summary>
    public List<string> Journal { get; }

    /// <summary>The stamp every call returns unless <see cref="StampHandler"/> is set.</summary>
    public byte[]? Stamp { get; set; } = StampOf(1);

    public DatasetDbStatus StampStatus { get; set; } = DatasetDbStatus.Done;

    /// <summary>Answers the n-th (1-based) stamp request; overrides <see cref="Stamp"/>.</summary>
    public Func<int, DatasetStampRecord>? StampHandler { get; set; }

    public DatasetDbStatus ThresholdsStatus { get; set; } = DatasetDbStatus.Done;

    public SaveEvaluationRecord SaveResult { get; set; } = new(DatasetDbStatus.Done, 501);

    public EvaluationListRecord ListResult { get; set; } = new(DatasetDbStatus.Done, []);

    public EvaluationDetailRecord DetailResult { get; set; } = new(DatasetDbStatus.Done, null, null, null, null);

    /// <summary>Thrown by every call, or only by <see cref="ThrowOnCall"/> when that is set.</summary>
    public Exception? Exception { get; set; }

    public string? ThrowOnCall { get; set; }

    /// <summary>Runs when a stamp is requested (before the answer), with the 1-based request number.</summary>
    public Action<int>? OnStamp { get; set; }

    public List<string> Calls { get; } = [];

    /// <summary>The token arrays exactly as received, so a test can check they were zeroed afterwards.</summary>
    public List<byte[]> ReceivedTokens { get; } = [];

    public int StampRequests { get; private set; }

    public List<NewEvaluationRow> Saved { get; } = [];

    public List<(int ProjectId, QualityThresholds Thresholds)> ThresholdChanges { get; } = [];

    public List<int> ListedProjects { get; } = [];

    public List<long> RequestedEvaluations { get; } = [];

    public static byte[] StampOf(byte seed)
    {
        var stamp = new byte[32];
        Array.Fill(stamp, seed);
        return stamp;
    }

    public Task<DatasetDbStatus> SetProjectThresholdsAsync(byte[] sessionToken, int projectId, QualityThresholds thresholds, CancellationToken cancellationToken)
    {
        ThresholdChanges.Add((projectId, thresholds));
        return Run(nameof(SetProjectThresholdsAsync), sessionToken, () => ThresholdsStatus);
    }

    public Task<DatasetStampRecord> GetDatasetStampAsync(byte[] sessionToken, int projectId, CancellationToken cancellationToken)
    {
        var number = ++StampRequests;
        return Run(nameof(GetDatasetStampAsync), sessionToken, () =>
        {
            OnStamp?.Invoke(number);
            return StampHandler is { } handler ? handler(number) : new DatasetStampRecord(StampStatus, Stamp);
        });
    }

    public Task<SaveEvaluationRecord> SaveEvaluationAsync(byte[] sessionToken, NewEvaluationRow evaluation, CancellationToken cancellationToken)
    {
        Saved.Add(evaluation);
        return Run(nameof(SaveEvaluationAsync), sessionToken, () => SaveResult);
    }

    public Task<EvaluationListRecord> ListEvaluationsAsync(byte[] sessionToken, int projectId, CancellationToken cancellationToken)
    {
        ListedProjects.Add(projectId);
        return Run(nameof(ListEvaluationsAsync), sessionToken, () => ListResult);
    }

    public Task<EvaluationDetailRecord> GetEvaluationAsync(byte[] sessionToken, long evaluationId, CancellationToken cancellationToken)
    {
        RequestedEvaluations.Add(evaluationId);
        return Run(nameof(GetEvaluationAsync), sessionToken, () => DetailResult);
    }

    private Task<T> Run<T>(string call, byte[] token, Func<T> answer)
    {
        Calls.Add(call);
        ReceivedTokens.Add(token);
        Journal.Add("evaluations:" + call);
        if (Exception is { } exception && (ThrowOnCall is null || ThrowOnCall == call))
        {
            return Task.FromException<T>(exception);
        }

        return Task.FromResult(answer());
    }
}
