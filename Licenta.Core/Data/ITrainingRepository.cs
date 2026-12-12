namespace Licenta.Core.Data;

/// <summary>State of a training run; database text <c>running</c> / <c>succeeded</c> / <c>failed</c> / <c>cancelled</c> / <c>abandoned</c>.</summary>
internal enum TrainingRunDbState : byte
{
    Running = 0,
    Succeeded = 1,
    Failed = 2,
    Cancelled = 3,

    /// <summary>Left <c>running</c> by an application that went away (its lease went stale); closed by the next start.</summary>
    Abandoned = 4,
}

/// <summary>State of a stored model; database text <c>champion</c> / <c>challenger</c> / <c>archived</c>.</summary>
internal enum ModelDbState : byte
{
    Champion = 0,
    Challenger = 1,
    Archived = 2,
}

/// <summary>Image counts of a dataset, counted by the database when a training run starts.</summary>
internal sealed record TrainingSetCounts(int TrainOk, int TrainDefect, int TestOk, int TestDefect);

/// <summary>What <c>app.usp_TrainingRuns_Start</c> receives. <see cref="MaxMissRatePermille"/>: null is the automatic threshold rule.</summary>
internal sealed record NewTrainingRun(int ProjectId, byte[] DatasetStamp, Guid ModelKey, int Seed, int? MaxMissRatePermille);

/// <summary>
/// Result of <c>app.usp_TrainingRuns_Start</c>. Everything but Status is null (and the list
/// empty) unless Status is Done. <see cref="AbandonedModelKeys"/>: output folders of runs this
/// start closed as abandoned; nothing owns them any more.
/// </summary>
internal sealed record StartTrainingRecord(
    DatasetDbStatus Status,
    long? TrainingRunId,
    EvaluationDbVerdict? EvaluationVerdict,
    TrainingSetCounts? Counts,
    IReadOnlyList<Guid> AbandonedModelKeys);

/// <summary>SHA-256 (32 bytes) and size in bytes of one model file.</summary>
internal sealed record ModelFileRecord(byte[] Sha256, long Size);

/// <summary>What <c>app.usp_TrainingRuns_Complete</c> stores for a finished run. Positive means DEFECT.</summary>
internal sealed record CompletedTraining(
    long TrainingRunId,
    int TruePositives,
    int FalseNegatives,
    int FalsePositives,
    int TrueNegatives,
    int? AurocPermyriad,
    ModelFileRecord Patchcore,
    ModelFileRecord Segformer,
    ModelFileRecord Unetpp,
    ModelFileRecord Meta,
    int DurationMs,
    string EngineVersion,
    string Report);

/// <summary>
/// Result of <c>app.usp_TrainingRuns_Complete</c>. <see cref="RemovedModelKeys"/>: folders of
/// archived models the database deleted to keep only the newest ones (none when the call
/// repeated one that had already been applied). <see cref="State"/>: the state of the model now.
/// </summary>
internal sealed record CompleteTrainingRecord(
    DatasetDbStatus Status,
    long? ModelId,
    int? Version,
    ModelDbState? State,
    IReadOnlyList<Guid> RemovedModelKeys);

/// <summary>
/// One row of <c>app.usp_TrainingRuns_List</c>. <see cref="IsLive"/>: the run is running and the
/// application that started it renewed its lease within the lease time (it is alive somewhere).
/// <see cref="MaxMissRatePermille"/>: null for a run that used the automatic threshold rule.
/// </summary>
internal sealed record TrainingRunRow(
    long TrainingRunId,
    TrainingRunDbState State,
    DateTime StartedAtUtc,
    DateTime? FinishedAtUtc,
    string StartedBy,
    EvaluationDbVerdict EvaluationVerdict,
    int EvaluationWarningCount,
    int Seed,
    int? MaxMissRatePermille,
    TrainingSetCounts Counts,
    int? DurationMs,
    string? ErrorCode,
    long? ModelId,
    int? ModelVersion,
    bool IsLive = false);

/// <summary>Result of <c>app.usp_TrainingRuns_List</c>: newest first, at most 50; empty unless Status is Done.</summary>
internal sealed record TrainingRunListRecord(DatasetDbStatus Status, IReadOnlyList<TrainingRunRow> Runs);

/// <summary>
/// One stored model with the numbers measured on the fixed test set.
/// <see cref="DatasetIsCurrent"/>: the dataset has not changed since the model was trained.
/// </summary>
internal sealed record ModelRow(
    long ModelId,
    int Version,
    ModelDbState State,
    Guid ModelKey,
    long TrainingRunId,
    DateTime CreatedAtUtc,
    string CreatedBy,
    int TestOkCount,
    int TestDefectCount,
    int TruePositives,
    int FalseNegatives,
    int FalsePositives,
    int TrueNegatives,
    int? AurocPermyriad,
    string EngineVersion,
    bool DatasetIsCurrent);

/// <summary>Result of <c>app.usp_Models_List</c>: highest version first; empty unless Status is Done.</summary>
internal sealed record ModelListRecord(DatasetDbStatus Status, IReadOnlyList<ModelRow> Models);

/// <summary>Result of <c>app.usp_Models_Get</c>. Everything but Status is null unless Status is Done.</summary>
internal sealed record ModelDetailRecord(
    DatasetDbStatus Status,
    ModelRow? Model,
    int? ProjectId,
    ModelFileRecord? Patchcore,
    ModelFileRecord? Segformer,
    ModelFileRecord? Unetpp,
    ModelFileRecord? Meta,
    string? Report);

/// <summary>Result of <c>app.usp_Models_SetChampion</c>; the keys are folders of models the database deleted.</summary>
internal sealed record SetChampionRecord(DatasetDbStatus Status, IReadOnlyList<Guid> RemovedModelKeys);

/// <summary>
/// The training procedures of schema <c>app</c> (docs/antrenare.md, migrations 005, 006 and 010), one
/// method each. Same failure contract as <see cref="IDatasetRepository"/>: a call that cannot be
/// completed throws <see cref="DataAccessException"/>; a refusal is a status, never an exception.
/// </summary>
internal interface ITrainingRepository
{
    /// <summary>
    /// Conflict: the training gate is closed (no evaluation, the newest one is outdated or red)
    /// or the dataset changed since the stamp was read. InUse: the project has a running run whose
    /// lease is fresh (one training per project at a time); nothing is written. A running run
    /// whose lease is stale is closed as abandoned. <paramref name="leaseToken"/>: 32 random
    /// bytes chosen by the caller, a secret like the session token (the database keeps only its
    /// SHA-256); it proves, without a session, that a later heartbeat comes from this start.
    /// </summary>
    Task<StartTrainingRecord> StartTrainingRunAsync(byte[] sessionToken, NewTrainingRun run, byte[] leaseToken, CancellationToken cancellationToken);

    /// <summary>
    /// Renews the lease of a running run (<c>app.usp_TrainingRuns_Heartbeat</c>). Needs no session:
    /// a training outlives the session it was started in. Done: renewed. Conflict: there is no
    /// running run with this id and this lease (it was closed, or abandoned by another start).
    /// </summary>
    Task<DatasetDbStatus> HeartbeatTrainingRunAsync(long trainingRunId, byte[] leaseToken, CancellationToken cancellationToken);

    /// <summary>
    /// Closes a run without a model. <paramref name="state"/> is <see cref="TrainingRunDbState.Failed"/>
    /// (with an error code) or <see cref="TrainingRunDbState.Cancelled"/> (without). Conflict: the run is no longer running.
    /// </summary>
    Task<DatasetDbStatus> FinishTrainingRunAsync(byte[] sessionToken, long trainingRunId, TrainingRunDbState state, string? errorCode, int durationMs, CancellationToken cancellationToken);

    /// <summary>
    /// Records the model of a run. Safe to repeat with the same values (migration 010): a call
    /// for a run whose model already holds exactly these values is answered Done with that model
    /// and writes nothing. Conflict: the run is not running and this call does not repeat the one
    /// that recorded its model (the run was closed without a model, or abandoned by another start).
    /// </summary>
    Task<CompleteTrainingRecord> CompleteTrainingRunAsync(byte[] sessionToken, CompletedTraining training, CancellationToken cancellationToken);

    Task<TrainingRunListRecord> ListTrainingRunsAsync(byte[] sessionToken, int projectId, CancellationToken cancellationToken);

    Task<ModelListRecord> ListModelsAsync(byte[] sessionToken, int projectId, CancellationToken cancellationToken);

    Task<ModelDetailRecord> GetModelAsync(byte[] sessionToken, long modelId, CancellationToken cancellationToken);

    Task<SetChampionRecord> SetChampionAsync(byte[] sessionToken, long modelId, CancellationToken cancellationToken);
}
