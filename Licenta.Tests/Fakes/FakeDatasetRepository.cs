using Licenta.Core.Data;
using Licenta.Core.Dataset;

namespace Licenta.Tests.Fakes;

/// <summary>In-memory <see cref="IDatasetRepository"/> with scripted answers and recorded calls.</summary>
internal sealed class FakeDatasetRepository : IDatasetRepository
{
    private long _nextImageId = 1;

    public FakeDatasetRepository(List<string>? journal = null) => Journal = journal ?? [];

    /// <summary>Shared with <see cref="FakeProjectStore"/> so a test can check the order of file and row operations.</summary>
    public List<string> Journal { get; }

    public ProjectListRecord ProjectsResult { get; set; } = new(DatasetDbStatus.Done, []);

    public CreateProjectRecord CreateResult { get; set; } = new(DatasetDbStatus.Done, 7, Guid.NewGuid());

    public DatasetDbStatus UpdateStatus { get; set; } = DatasetDbStatus.Done;

    public DatasetDbStatus ArchivedStatus { get; set; } = DatasetDbStatus.Done;

    public DatasetDbStatus RoiStatus { get; set; } = DatasetDbStatus.Done;

    public DefectTypeListRecord DefectTypesResult { get; set; } = new(DatasetDbStatus.Done, []);

    public AddDefectTypeRecord AddTypeResult { get; set; } = new(DatasetDbStatus.Done, 1, 1);

    public DatasetDbStatus UpdateTypeStatus { get; set; } = DatasetDbStatus.Done;

    /// <summary>The images the paged listing serves, in the order of their ids. Ignored when <see cref="ListImagesHandler"/> is set.</summary>
    public List<DatasetImage> Images { get; } = [];

    public DatasetDbStatus ImagesStatus { get; set; } = DatasetDbStatus.Done;

    public Func<long, int, ImagePageRecord>? ListImagesHandler { get; set; }

    /// <summary>Answer to AddImage; the default stores nothing and returns a new id.</summary>
    public Func<NewImageRow, AddImageRecord>? AddHandler { get; set; }

    public MaskChangeRecord SetLabelResult { get; set; } = new(DatasetDbStatus.Done, null);

    public DeleteImageRecord DeleteResult { get; set; } = new(DatasetDbStatus.Done, null, null, null, null);

    public MaskChangeRecord SaveAnnotationResult { get; set; } = new(DatasetDbStatus.Done, null);

    public MaskChangeRecord DeleteAnnotationResult { get; set; } = new(DatasetDbStatus.Done, null);

    /// <summary>Thrown by every call (or only by <see cref="ThrowOnCall"/> when that is set).</summary>
    public Exception? Exception { get; set; }

    public string? ThrowOnCall { get; set; }

    /// <summary>Runs after each AddImage answer was produced, with the number of rows added so far; lets a test cancel mid-import.</summary>
    public Action<int>? AfterAdd { get; set; }

    public List<string> Calls { get; } = [];

    /// <summary>The token arrays exactly as received (not copies), so a test can check they were zeroed afterwards.</summary>
    public List<byte[]> ReceivedTokens { get; } = [];

    public List<NewImageRow> AddedRows { get; } = [];

    public List<(long AfterId, int PageSize)> PageRequests { get; } = [];

    public (string Name, string? Description, int TestPercent)? LastCreate { get; private set; }

    public (int ProjectId, string Name, string? Description)? LastUpdate { get; private set; }

    public (int ProjectId, bool IsArchived)? LastArchived { get; private set; }

    public (int ProjectId, RegionOfInterest? Roi)? LastRoi { get; private set; }

    public (int ProjectId, string Name)? LastAddType { get; private set; }

    public (int TypeId, string Name, bool IsActive)? LastUpdateType { get; private set; }

    public (long ImageId, Guid MaskKey, byte[] Sha, int Pixels)? LastSave { get; private set; }

    public (long ImageId, ImageLabel Label)? LastLabel { get; private set; }

    public bool? LastIncludeArchived { get; private set; }

    public Task<ProjectListRecord> ListProjectsAsync(byte[] sessionToken, bool includeArchived, CancellationToken cancellationToken)
    {
        LastIncludeArchived = includeArchived;
        return Run(nameof(ListProjectsAsync), sessionToken, () => ProjectsResult);
    }

    public Task<CreateProjectRecord> CreateProjectAsync(byte[] sessionToken, string name, string? description, int testPercent, CancellationToken cancellationToken)
    {
        LastCreate = (name, description, testPercent);
        return Run(nameof(CreateProjectAsync), sessionToken, () => CreateResult);
    }

    public Task<DatasetDbStatus> UpdateProjectAsync(byte[] sessionToken, int projectId, string name, string? description, CancellationToken cancellationToken)
    {
        LastUpdate = (projectId, name, description);
        return Run(nameof(UpdateProjectAsync), sessionToken, () => UpdateStatus);
    }

    public Task<DatasetDbStatus> SetProjectArchivedAsync(byte[] sessionToken, int projectId, bool isArchived, CancellationToken cancellationToken)
    {
        LastArchived = (projectId, isArchived);
        return Run(nameof(SetProjectArchivedAsync), sessionToken, () => ArchivedStatus);
    }

    public Task<DatasetDbStatus> SetProjectRoiAsync(byte[] sessionToken, int projectId, RegionOfInterest? roi, CancellationToken cancellationToken)
    {
        LastRoi = (projectId, roi);
        return Run(nameof(SetProjectRoiAsync), sessionToken, () => RoiStatus);
    }

    public Task<DefectTypeListRecord> ListDefectTypesAsync(byte[] sessionToken, int projectId, CancellationToken cancellationToken) =>
        Run(nameof(ListDefectTypesAsync), sessionToken, () => DefectTypesResult);

    public Task<AddDefectTypeRecord> AddDefectTypeAsync(byte[] sessionToken, int projectId, string name, CancellationToken cancellationToken)
    {
        LastAddType = (projectId, name);
        return Run(nameof(AddDefectTypeAsync), sessionToken, () => AddTypeResult);
    }

    public Task<DatasetDbStatus> UpdateDefectTypeAsync(byte[] sessionToken, int defectTypeId, string name, bool isActive, CancellationToken cancellationToken)
    {
        LastUpdateType = (defectTypeId, name, isActive);
        return Run(nameof(UpdateDefectTypeAsync), sessionToken, () => UpdateTypeStatus);
    }

    public Task<ImagePageRecord> ListImagesAsync(byte[] sessionToken, int projectId, long afterImageId, int pageSize, CancellationToken cancellationToken)
    {
        PageRequests.Add((afterImageId, pageSize));
        return Run(nameof(ListImagesAsync), sessionToken, () =>
        {
            if (ListImagesHandler is { } handler)
            {
                return handler(afterImageId, pageSize);
            }

            if (ImagesStatus != DatasetDbStatus.Done)
            {
                return new ImagePageRecord(ImagesStatus, []);
            }

            return new ImagePageRecord(
                DatasetDbStatus.Done,
                [.. Images.Where(i => i.ImageId > afterImageId).OrderBy(i => i.ImageId).Take(pageSize)]);
        });
    }

    /// <summary>The cancellation token each <see cref="AddImageAsync"/> call received.</summary>
    public List<CancellationToken> AddImageTokens { get; } = [];

    public Task<AddImageRecord> AddImageAsync(byte[] sessionToken, NewImageRow image, CancellationToken cancellationToken)
    {
        AddImageTokens.Add(cancellationToken);
        AddedRows.Add(image);
        return Run(nameof(AddImageAsync), sessionToken, () =>
        {
            var answer = AddHandler is { } handler ? handler(image) : new AddImageRecord(DatasetDbStatus.Done, _nextImageId++);
            AfterAdd?.Invoke(AddedRows.Count);
            return answer;
        });
    }

    public Task<MaskChangeRecord> SetImageLabelAsync(byte[] sessionToken, long imageId, ImageLabel label, CancellationToken cancellationToken)
    {
        LastLabel = (imageId, label);
        return Run(nameof(SetImageLabelAsync), sessionToken, () => SetLabelResult);
    }

    public Task<DeleteImageRecord> DeleteImageAsync(byte[] sessionToken, long imageId, CancellationToken cancellationToken) =>
        Run(nameof(DeleteImageAsync), sessionToken, () => DeleteResult);

    public Task<MaskChangeRecord> SaveAnnotationAsync(byte[] sessionToken, long imageId, Guid maskKey, byte[] maskSha256, int defectPixels, CancellationToken cancellationToken)
    {
        LastSave = (imageId, maskKey, maskSha256, defectPixels);
        return Run(nameof(SaveAnnotationAsync), sessionToken, () => SaveAnnotationResult);
    }

    public Task<MaskChangeRecord> DeleteAnnotationAsync(byte[] sessionToken, long imageId, CancellationToken cancellationToken) =>
        Run(nameof(DeleteAnnotationAsync), sessionToken, () => DeleteAnnotationResult);

    private Task<T> Run<T>(string call, byte[] token, Func<T> answer)
    {
        Calls.Add(call);
        ReceivedTokens.Add(token);
        Journal.Add("repo:" + call);
        if (Exception is { } exception && (ThrowOnCall is null || ThrowOnCall == call))
        {
            return Task.FromException<T>(exception);
        }

        return Task.FromResult(answer());
    }
}
