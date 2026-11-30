using Licenta.Core.Dataset;

namespace Licenta.Tests.Fakes;

/// <summary>Scripted <see cref="IProjectService"/> that records what it was asked.</summary>
internal sealed class FakeProjectService : IProjectService
{
    public ProjectListResult ListResult { get; set; } = new(DatasetStatus.Done, []);

    public CreateProjectResult CreateResult { get; set; } = new(DatasetStatus.Done, 100);

    public DatasetStatus UpdateStatus { get; set; } = DatasetStatus.Done;

    public DatasetStatus ArchivedStatus { get; set; } = DatasetStatus.Done;

    public DatasetStatus RoiStatus { get; set; } = DatasetStatus.Done;

    public DefectTypeListResult TypesResult { get; set; } = new(DatasetStatus.Done, []);

    public DatasetStatus AddTypeStatus { get; set; } = DatasetStatus.Done;

    public DatasetStatus UpdateTypeStatus { get; set; } = DatasetStatus.Done;

    public Exception? Exception { get; set; }

    /// <summary>When set, ListAsync does not answer until the test completes it: the page is busy meanwhile.</summary>
    public TaskCompletionSource? ListGate { get; set; }

    public List<string> Calls { get; } = [];

    public bool? LastIncludeArchived { get; private set; }

    public (string Name, string? Description, int TestPercent)? LastCreate { get; private set; }

    public (int ProjectId, string Name, string? Description)? LastUpdate { get; private set; }

    public (int ProjectId, bool IsArchived)? LastArchived { get; private set; }

    public (int ProjectId, RegionOfInterest? Roi)? LastRoi { get; private set; }

    public (int ProjectId, string Name)? LastAddType { get; private set; }

    public (int TypeId, string Name, bool IsActive)? LastUpdateType { get; private set; }

    public async Task<ProjectListResult> ListAsync(bool includeArchived, CancellationToken cancellationToken = default)
    {
        LastIncludeArchived = includeArchived;
        if (ListGate is { } gate)
        {
            Calls.Add(nameof(ListAsync));
            await gate.Task;
            return ListResult;
        }

        return await Run(nameof(ListAsync), () => ListResult);
    }

    public Task<CreateProjectResult> CreateAsync(string name, string? description, int testPercent, CancellationToken cancellationToken = default)
    {
        LastCreate = (name, description, testPercent);
        return Run(nameof(CreateAsync), () => CreateResult);
    }

    public Task<DatasetStatus> UpdateAsync(int projectId, string name, string? description, CancellationToken cancellationToken = default)
    {
        LastUpdate = (projectId, name, description);
        return Run(nameof(UpdateAsync), () => UpdateStatus);
    }

    public Task<DatasetStatus> SetArchivedAsync(int projectId, bool isArchived, CancellationToken cancellationToken = default)
    {
        LastArchived = (projectId, isArchived);
        return Run(nameof(SetArchivedAsync), () => ArchivedStatus);
    }

    public Task<DatasetStatus> SetRoiAsync(int projectId, RegionOfInterest? roi, CancellationToken cancellationToken = default)
    {
        LastRoi = (projectId, roi);
        return Run(nameof(SetRoiAsync), () => RoiStatus);
    }

    public Task<DefectTypeListResult> ListDefectTypesAsync(int projectId, CancellationToken cancellationToken = default) =>
        Run(nameof(ListDefectTypesAsync), () => TypesResult);

    public Task<DatasetStatus> AddDefectTypeAsync(int projectId, string name, CancellationToken cancellationToken = default)
    {
        LastAddType = (projectId, name);
        return Run(nameof(AddDefectTypeAsync), () => AddTypeStatus);
    }

    public Task<DatasetStatus> UpdateDefectTypeAsync(int defectTypeId, string name, bool isActive, CancellationToken cancellationToken = default)
    {
        LastUpdateType = (defectTypeId, name, isActive);
        return Run(nameof(UpdateDefectTypeAsync), () => UpdateTypeStatus);
    }

    private Task<T> Run<T>(string call, Func<T> answer)
    {
        Calls.Add(call);
        return Exception is { } exception ? Task.FromException<T>(exception) : Task.FromResult(answer());
    }
}
