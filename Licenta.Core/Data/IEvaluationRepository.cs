using Licenta.Core.Dataset;

namespace Licenta.Core.Data;

// Placeholder with the agreed shape; replaced by the version that comes with migration 004.

internal enum EvaluationDbVerdict : byte
{
    Red = 0,
    Yellow = 1,
    Green = 2,
}

internal sealed record DatasetStampRecord(DatasetDbStatus Status, byte[]? Stamp);

internal sealed record NewEvaluationRow(
    int ProjectId,
    byte[] DatasetStamp,
    int Score,
    EvaluationDbVerdict Verdict,
    int ErrorCount,
    int WarningCount,
    int DurationMs,
    string EngineVersion,
    string Report);

internal sealed record SaveEvaluationRecord(DatasetDbStatus Status, long? EvaluationId);

internal sealed record EvaluationRow(
    long EvaluationId,
    DateTime CreatedAtUtc,
    string CreatedBy,
    int Score,
    EvaluationDbVerdict Verdict,
    int ErrorCount,
    int WarningCount,
    int ImageCount,
    int OkCount,
    int DefectCount,
    int TestCount,
    int DurationMs,
    bool IsCurrent);

internal sealed record EvaluationListRecord(DatasetDbStatus Status, IReadOnlyList<EvaluationRow> Evaluations);

internal sealed record EvaluationDetailRecord(DatasetDbStatus Status, EvaluationRow? Evaluation, int? ProjectId, string? EngineVersion, string? Report);

internal interface IEvaluationRepository
{
    Task<DatasetDbStatus> SetProjectThresholdsAsync(byte[] sessionToken, int projectId, QualityThresholds thresholds, CancellationToken cancellationToken);

    Task<DatasetStampRecord> GetDatasetStampAsync(byte[] sessionToken, int projectId, CancellationToken cancellationToken);

    Task<SaveEvaluationRecord> SaveEvaluationAsync(byte[] sessionToken, NewEvaluationRow evaluation, CancellationToken cancellationToken);

    Task<EvaluationListRecord> ListEvaluationsAsync(byte[] sessionToken, int projectId, CancellationToken cancellationToken);

    Task<EvaluationDetailRecord> GetEvaluationAsync(byte[] sessionToken, long evaluationId, CancellationToken cancellationToken);
}
