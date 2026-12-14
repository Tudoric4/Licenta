using Licenta.Core.Camera;

namespace Licenta.Core.Dataset;

/// <summary>Outcome of a project or dataset operation, as the interface needs it.</summary>
public enum DatasetStatus
{
    Done,

    /// <summary>No administrator session. The database says so too; this is not decided by the client.</summary>
    NotAuthorized,
    InvalidInput,

    /// <summary>The name is taken, or the project already has this exact image.</summary>
    Duplicate,
    NotFound,

    /// <summary>The operation does not fit the current state; what that means is documented on each method.</summary>
    Conflict,
    Archived,

    /// <summary>A file below the data root could not be read, written or deleted. Details are in the log.</summary>
    StorageFailed,
}

public sealed record ProjectListResult(DatasetStatus Status, IReadOnlyList<ProjectInfo> Projects);

public sealed record CreateProjectResult(DatasetStatus Status, int? ProjectId);

public sealed record DefectTypeListResult(DatasetStatus Status, IReadOnlyList<DefectType> Types);

public sealed record ImageListResult(DatasetStatus Status, IReadOnlyList<DatasetImage> Images);

/// <summary>How far an import is: files looked at so far, out of the total.</summary>
public readonly record struct ImportProgress(int Processed, int Total);

/// <summary>
/// What an import did. <see cref="Status"/> is Done unless the import had to stop (session
/// ended, project archived or gone, data root unusable); the counts are valid either way.
/// </summary>
public sealed record ImportResult(
    DatasetStatus Status,
    int Imported,
    int Test,
    int NearDuplicates,
    int Duplicates,
    int Rejected,
    bool Cancelled)
{
    /// <summary>The reason the first few rejected files were refused, for the summary shown to the user.</summary>
    public IReadOnlyList<ImageRejection> RejectionReasons { get; init; } = [];
}

/// <summary>Result of a change to one image; <see cref="Image"/> is the image as it is now, when Status is Done.</summary>
public sealed record ImageUpdateResult(DatasetStatus Status, DatasetImage? Image);

/// <summary>The mask of an image for the editor. <see cref="Pixels"/> is all zero when nothing was stored.</summary>
public sealed record MaskResult(DatasetStatus Status, byte[] Pixels);

/// <summary>Projects and their defect types (administrators only; every call is authorized by the database).</summary>
public interface IProjectService
{
    Task<ProjectListResult> ListAsync(bool includeArchived, CancellationToken cancellationToken = default);

    Task<CreateProjectResult> CreateAsync(string name, string? description, int testPercent, CancellationToken cancellationToken = default);

    Task<DatasetStatus> UpdateAsync(int projectId, string name, string? description, CancellationToken cancellationToken = default);

    /// <summary>An archived project is kept as it is: nothing in it can be changed until it is restored.</summary>
    Task<DatasetStatus> SetArchivedAsync(int projectId, bool isArchived, CancellationToken cancellationToken = default);

    /// <summary>Sets or removes the region of interest. Conflict: the project already has images or a model.</summary>
    Task<DatasetStatus> SetRoiAsync(int projectId, RegionOfInterest? roi, CancellationToken cancellationToken = default);

    Task<DefectTypeListResult> ListDefectTypesAsync(int projectId, CancellationToken cancellationToken = default);

    /// <summary>Conflict: the project already has <see cref="DatasetRules.MaxDefectTypesPerProject"/> types.</summary>
    Task<DatasetStatus> AddDefectTypeAsync(int projectId, string name, CancellationToken cancellationToken = default);

    Task<DatasetStatus> UpdateDefectTypeAsync(int defectTypeId, string name, bool isActive, CancellationToken cancellationToken = default);
}

/// <summary>The images of a project, their files and their masks (administrators only).</summary>
public interface IDatasetService
{
    /// <summary>Every image of the project, oldest first.</summary>
    Task<ImageListResult> ListImagesAsync(int projectId, CancellationToken cancellationToken = default);

    /// <summary>
    /// The image files directly in a folder and in its sub-folders, in a stable order. Links are
    /// not followed. At most <see cref="MaxFilesPerImport"/> are returned.
    /// </summary>
    Task<IReadOnlyList<string>> FindImageFilesAsync(string folder, CancellationToken cancellationToken = default);

    /// <summary>
    /// Adds the files to the project one by one: checks each, stores the original and the 512×512
    /// working copy, decides its part (training or test) and records it. A file that cannot be
    /// used is counted and skipped; it does not stop the others. Cancelling keeps what was added.
    /// </summary>
    Task<ImportResult> ImportFilesAsync(
        ProjectInfo project,
        IReadOnlyList<string> files,
        ImageLabel label,
        IProgress<ImportProgress>? progress = null,
        CancellationToken cancellationToken = default);

    /// <summary>Adds one picture taken with the camera.</summary>
    Task<ImportResult> ImportFrameAsync(ProjectInfo project, CameraFrame frame, ImageLabel label, CancellationToken cancellationToken = default);

    /// <summary>Changing the label to OK removes what was marked on the image.</summary>
    Task<ImageUpdateResult> SetLabelAsync(ProjectInfo project, DatasetImage image, ImageLabel label, CancellationToken cancellationToken = default);

    Task<DatasetStatus> DeleteImageAsync(ProjectInfo project, DatasetImage image, CancellationToken cancellationToken = default);

    /// <summary>The working copy as PNG bytes, or null when it cannot be read.</summary>
    Task<byte[]?> ReadWorkImageAsync(ProjectInfo project, DatasetImage image, CancellationToken cancellationToken = default);

    Task<MaskResult> LoadMaskAsync(ProjectInfo project, DatasetImage image, CancellationToken cancellationToken = default);

    /// <summary>
    /// Stores the mask (512×512 values); a mask with nothing marked removes the stored one.
    /// Conflict: the image is labelled OK.
    /// </summary>
    Task<ImageUpdateResult> SaveMaskAsync(ProjectInfo project, DatasetImage image, ReadOnlyMemory<byte> pixels, CancellationToken cancellationToken = default);

    /// <summary>Largest number of files one import accepts.</summary>
    public const int MaxFilesPerImport = 5000;
}

/// <summary>A camera the application can take pictures with. Implemented by the Windows application.</summary>
public interface ICameraService
{
    /// <summary>
    /// Opens the camera and starts reading pictures on a background thread. A local camera is
    /// opened by its index; a network camera is one stored for this station
    /// (<see cref="INetworkCameraStore"/>), by its identifier, opened within a time limit. The
    /// status says why no session is returned. Cancelling returns at once; whatever was being
    /// opened is closed in the background.
    /// </summary>
    Task<CameraOpenResult> OpenAsync(CameraSource source, CancellationToken cancellationToken = default);

    /// <summary>
    /// The network cameras set on this station, without passwords, ordered by name; empty when
    /// none is set (or what is stored cannot be read by this Windows account).
    /// </summary>
    Task<IReadOnlyList<NetworkCameraInfo>> ListNetworkCamerasAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// The cameras of this computer as Windows names them, in the order of their index; empty
    /// when there is none. Null when Windows could not be asked: the pages then offer the first
    /// index under a generic name.
    /// </summary>
    Task<IReadOnlyList<LocalCameraInfo>?> ListLocalCamerasAsync(CancellationToken cancellationToken = default);
}

/// <summary>An open camera. Disposing it stops the capture and releases the device.</summary>
public interface ICameraSession : IAsyncDisposable
{
    /// <summary>Raised on a background thread when a newer picture is available. Pictures nobody took are dropped.</summary>
    event EventHandler? FrameAvailable;

    /// <summary>
    /// A copy of the most recent picture, or null before the first one arrived. When
    /// <paramref name="buffer"/> has exactly the size the picture needs, it is filled and used
    /// instead of a new array: the preview passes the same array again and again.
    /// </summary>
    CameraFrame? GetLatestFrame(byte[]? buffer = null);

    /// <summary>
    /// Completes when the camera stopped delivering pictures by itself: it was unplugged, or the
    /// network stream ended and could not be opened again. No more pictures arrive after that;
    /// the session still has to be disposed. Never completes for a session that is disposed
    /// while it works.
    /// </summary>
    Task Lost { get; }

    /// <summary>
    /// True while the stream of a network camera is broken and is being opened again. The last
    /// picture stays available meanwhile, so a page has to say that it is not a live one.
    /// </summary>
    bool IsReconnecting { get; }

    /// <summary>
    /// Completes when <see cref="IsReconnecting"/> changes next; a new task takes its place then.
    /// To miss no change: take the task first, read the state after it, then wait for the task.
    /// </summary>
    Task ReconnectingChanged { get; }
}
