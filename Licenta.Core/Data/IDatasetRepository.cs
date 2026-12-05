using Licenta.Core.Dataset;

namespace Licenta.Core.Data;

/// <summary>
/// Status returned by every procedure of migration 003. The numbers are the contract in
/// docs/dataset.md; what <see cref="Conflict"/> means is said there for each procedure.
/// </summary>
internal enum DatasetDbStatus : byte
{
    Done = 0,
    Unauthorized = 1,
    InvalidInput = 2,

    /// <summary>The name is taken, or the project already has an image with the same content.</summary>
    Duplicate = 3,
    NotFound = 4,
    Conflict = 5,

    /// <summary>The project is archived: nothing in it can be changed.</summary>
    Archived = 6,

    /// <summary>Only <c>app.usp_TrainingRuns_Start</c>: the project is being trained by an application that is alive.</summary>
    InUse = 7,
}

/// <summary>Result of <c>app.usp_Projects_List</c>. Projects is empty unless Status is Done.</summary>
internal sealed record ProjectListRecord(DatasetDbStatus Status, IReadOnlyList<ProjectInfo> Projects);

/// <summary>Result of <c>app.usp_Projects_Create</c>. The identifiers are set only when Status is Done.</summary>
internal sealed record CreateProjectRecord(DatasetDbStatus Status, int? ProjectId, Guid? StorageKey);

/// <summary>Result of <c>app.usp_DefectTypes_List</c>, ordered by class index.</summary>
internal sealed record DefectTypeListRecord(DatasetDbStatus Status, IReadOnlyList<DefectType> Types);

/// <summary>Result of <c>app.usp_DefectTypes_Add</c>.</summary>
internal sealed record AddDefectTypeRecord(DatasetDbStatus Status, int? DefectTypeId, byte? ClassIndex);

/// <summary>One page of <c>app.usp_Images_List</c>, ordered by image id.</summary>
internal sealed record ImagePageRecord(DatasetDbStatus Status, IReadOnlyList<DatasetImage> Images);

/// <summary>What <c>app.usp_Images_Add</c> stores for a new image.</summary>
internal sealed record NewImageRow(
    int ProjectId,
    Guid FileKey,
    ImageFormat Format,
    string OriginalName,
    ImageLabel Label,
    ImageSource Source,
    DatasetSplit Split,
    byte[] Sha256,
    ulong PerceptualHash,
    Guid GroupKey,
    int Width,
    int Height,
    long FileSize);

/// <summary>Result of <c>app.usp_Images_Add</c>.</summary>
internal sealed record AddImageRecord(DatasetDbStatus Status, long? ImageId);

/// <summary>
/// Result of the procedures that may leave a mask file without a row: the caller deletes the
/// file named by <see cref="MaskKey"/> when it is not null.
/// </summary>
internal sealed record MaskChangeRecord(DatasetDbStatus Status, Guid? MaskKey);

/// <summary>Result of <c>app.usp_Images_Delete</c>: the files the caller has to delete.</summary>
internal sealed record DeleteImageRecord(DatasetDbStatus Status, Guid? StorageKey, Guid? FileKey, ImageFormat? Format, Guid? MaskKey);

/// <summary>
/// The project and dataset procedures of schema <c>app</c> (docs/dataset.md), one method each.
/// Same failure contract as <see cref="IAuthRepository"/>: a call that cannot be completed
/// throws <see cref="DataAccessException"/>; a refusal is a status, never an exception.
/// </summary>
internal interface IDatasetRepository
{
    Task<ProjectListRecord> ListProjectsAsync(byte[] sessionToken, bool includeArchived, CancellationToken cancellationToken);

    Task<CreateProjectRecord> CreateProjectAsync(byte[] sessionToken, string name, string? description, int testPercent, CancellationToken cancellationToken);

    Task<DatasetDbStatus> UpdateProjectAsync(byte[] sessionToken, int projectId, string name, string? description, CancellationToken cancellationToken);

    Task<DatasetDbStatus> SetProjectArchivedAsync(byte[] sessionToken, int projectId, bool isArchived, CancellationToken cancellationToken);

    /// <summary>A null region removes the region of interest.</summary>
    Task<DatasetDbStatus> SetProjectRoiAsync(byte[] sessionToken, int projectId, RegionOfInterest? roi, CancellationToken cancellationToken);

    Task<DefectTypeListRecord> ListDefectTypesAsync(byte[] sessionToken, int projectId, CancellationToken cancellationToken);

    Task<AddDefectTypeRecord> AddDefectTypeAsync(byte[] sessionToken, int projectId, string name, CancellationToken cancellationToken);

    Task<DatasetDbStatus> UpdateDefectTypeAsync(byte[] sessionToken, int defectTypeId, string name, bool isActive, CancellationToken cancellationToken);

    /// <summary>Images with an id greater than <paramref name="afterImageId"/>, at most <paramref name="pageSize"/> of them.</summary>
    Task<ImagePageRecord> ListImagesAsync(byte[] sessionToken, int projectId, long afterImageId, int pageSize, CancellationToken cancellationToken);

    Task<AddImageRecord> AddImageAsync(byte[] sessionToken, NewImageRow image, CancellationToken cancellationToken);

    /// <summary>Changing the label to OK removes the annotation; its mask key is returned.</summary>
    Task<MaskChangeRecord> SetImageLabelAsync(byte[] sessionToken, long imageId, ImageLabel label, CancellationToken cancellationToken);

    Task<DeleteImageRecord> DeleteImageAsync(byte[] sessionToken, long imageId, CancellationToken cancellationToken);

    /// <summary>Returns the key of the mask that was replaced, if there was one.</summary>
    Task<MaskChangeRecord> SaveAnnotationAsync(byte[] sessionToken, long imageId, Guid maskKey, byte[] maskSha256, int defectPixels, CancellationToken cancellationToken);

    Task<MaskChangeRecord> DeleteAnnotationAsync(byte[] sessionToken, long imageId, CancellationToken cancellationToken);
}
