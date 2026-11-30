using Licenta.Core.Dataset;

namespace Licenta.Core.Data;

/// <summary>Stored verdict of an evaluation; database text <c>red</c> / <c>yellow</c> / <c>green</c>.</summary>
internal enum EvaluationDbVerdict : byte
{
    Red = 0,
    Yellow = 1,
    Green = 2,
}

/// <summary>Result of <c>app.usp_DatasetEvaluations_GetStamp</c>. Stamp is 32 bytes when Status is Done, otherwise null.</summary>
internal sealed record DatasetStampRecord(DatasetDbStatus Status, byte[]? Stamp);

/// <summary>What <c>app.usp_DatasetEvaluations_Save</c> stores. The image counts are counted by the database.</summary>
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

/// <summary>Result of <c>app.usp_DatasetEvaluations_Save</c>. EvaluationId is set only when Status is Done.</summary>
internal sealed record SaveEvaluationRecord(DatasetDbStatus Status, long? EvaluationId);

/// <summary>One stored evaluation. <see cref="IsCurrent"/>: its stamp equals the project's current stamp.</summary>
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

/// <summary>Result of <c>app.usp_DatasetEvaluations_List</c>: newest first, at most 50; empty unless Status is Done.</summary>
internal sealed record EvaluationListRecord(DatasetDbStatus Status, IReadOnlyList<EvaluationRow> Evaluations);

/// <summary>Result of <c>app.usp_DatasetEvaluations_Get</c>. Everything but Status is null unless Status is Done.</summary>
internal sealed record EvaluationDetailRecord(DatasetDbStatus Status, EvaluationRow? Evaluation, int? ProjectId, string? EngineVersion, string? Report);

/// <summary>
/// The dataset evaluation procedures of schema <c>app</c> (docs/evaluare-dataset.md, migration
/// 004), one method each. Same failure contract as <see cref="IDatasetRepository"/>: a call that
/// cannot be completed throws <see cref="DataAccessException"/>; a refusal is a status, never an
/// exception.
/// </summary>
internal interface IEvaluationRepository
{
    Task<DatasetDbStatus> SetProjectThresholdsAsync(byte[] sessionToken, int projectId, QualityThresholds thresholds, CancellationToken cancellationToken);

    Task<DatasetStampRecord> GetDatasetStampAsync(byte[] sessionToken, int projectId, CancellationToken cancellationToken);

    /// <summary>Conflict: the dataset changed since the stamp was read, or a non-red verdict with too few OK images.</summary>
    Task<SaveEvaluationRecord> SaveEvaluationAsync(byte[] sessionToken, NewEvaluationRow evaluation, CancellationToken cancellationToken);

    Task<EvaluationListRecord> ListEvaluationsAsync(byte[] sessionToken, int projectId, CancellationToken cancellationToken);

    Task<EvaluationDetailRecord> GetEvaluationAsync(byte[] sessionToken, long evaluationId, CancellationToken cancellationToken);
}
