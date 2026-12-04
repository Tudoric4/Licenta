namespace Licenta.Core.Data;

/// <summary>Training runs and models (migration 005, docs/antrenare.md).</summary>
/// <remarks>Placeholder written with the contract; the real implementation replaces this file.</remarks>
internal sealed partial class SqlAuthRepository : ITrainingRepository
{
    public Task<StartTrainingRecord> StartTrainingRunAsync(byte[] sessionToken, NewTrainingRun run, CancellationToken cancellationToken) =>
        throw new NotSupportedException();

    public Task<DatasetDbStatus> FinishTrainingRunAsync(byte[] sessionToken, long trainingRunId, TrainingRunDbState state, string? errorCode, int durationMs, CancellationToken cancellationToken) =>
        throw new NotSupportedException();

    public Task<CompleteTrainingRecord> CompleteTrainingRunAsync(byte[] sessionToken, CompletedTraining training, CancellationToken cancellationToken) =>
        throw new NotSupportedException();

    public Task<TrainingRunListRecord> ListTrainingRunsAsync(byte[] sessionToken, int projectId, CancellationToken cancellationToken) =>
        throw new NotSupportedException();

    public Task<ModelListRecord> ListModelsAsync(byte[] sessionToken, int projectId, CancellationToken cancellationToken) =>
        throw new NotSupportedException();

    public Task<ModelDetailRecord> GetModelAsync(byte[] sessionToken, long modelId, CancellationToken cancellationToken) =>
        throw new NotSupportedException();

    public Task<SetChampionRecord> SetChampionAsync(byte[] sessionToken, long modelId, CancellationToken cancellationToken) =>
        throw new NotSupportedException();
}
