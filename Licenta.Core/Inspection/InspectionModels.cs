using Licenta.Core.Dataset;

namespace Licenta.Core.Inspection;

/// <summary>The limits of inspection and history (docs/inspectie.md).</summary>
public static class InspectionRules
{
    /// <summary>Most files one run on a folder inspects; the rest of the folder is left out.</summary>
    public const int MaxFolderFiles = 5000;

    /// <summary>Rows of one page of the history list.</summary>
    public const int HistoryPageSize = 200;

    /// <summary>Rows read at a time when the history is exported.</summary>
    public const int ExportPageSize = 500;

    /// <summary>Most rows one export writes; the database keeps at most 10 000 per project anyway.</summary>
    public const int MaxExportRows = 100_000;

    /// <summary>The file name the save dialog of the CSV export suggests: the local time, fixed format.</summary>
    public static string SuggestedExportName(DateTimeOffset localNow) =>
        string.Create(System.Globalization.CultureInfo.InvariantCulture, $"inspections-{localNow:yyyyMMdd-HHmmss}.csv");

    /// <summary>Camera frames in a row that cannot be used before a live run gives up (a camera that only sends rubbish).</summary>
    public const int MaxUnusableFrames = 30;

    /// <summary>The longest interval, in seconds, between two results a camera run records by itself.</summary>
    public const int MaxAutoRecordSeconds = Data.InspectionDbRules.MaxAutoRecordSeconds;

    /// <summary>The working copy of an inspected image and its defect map are far smaller; anything larger is not ours.</summary>
    public const long MaxStoredFileBytes = 8L * 1024 * 1024;

    /// <summary>The largest stored defect map; the same limit as a stored mask of the dataset.</summary>
    public const long MaxStoredMaskBytes = 4L * 1024 * 1024;

    /// <summary>The extensions a folder run takes, the same as the import (the content decides what a file really is).</summary>
    internal static readonly string[] ImageExtensions = [".jpg", ".jpeg", ".png", ".bmp", ".webp"];
}

/// <summary>Why an inspection call did not do its work. <see cref="Done"/> is the only success.</summary>
public enum InspectionStatus
{
    Done,

    /// <summary>No valid session. The database says so too; this is not decided by the client.</summary>
    NotAuthorized,

    /// <summary>The project does not exist any more or is archived.</summary>
    ProjectUnavailable,

    /// <summary>The project has no Champion model.</summary>
    NoChampion,

    /// <summary>The Champion changed twice while one image was being recorded; nothing was recorded.</summary>
    ChampionChanged,

    /// <summary>A file below the data root could not be written. Details are in the log.</summary>
    StorageFailed,

    /// <summary>The folder does not exist or cannot be read.</summary>
    FolderUnavailable,

    /// <summary>The session was closed already (the inspection ended), or the result is not one that can be recorded.</summary>
    SessionClosed,

    /// <summary>The arguments do not describe anything that can be done (a path that cannot be a destination, an empty frame).</summary>
    InvalidInput,
}

/// <summary>Where an inspected image came from; the same numbers as the database.</summary>
public enum InspectionSource
{
    Folder = 1,
    Camera = 2,
}

/// <summary>A project that can be inspected. <see cref="ChampionVersion"/> is null when it has no Champion (an inspection cannot start then).</summary>
public sealed record InspectionProject(
    int ProjectId,
    Guid StorageKey,
    string Name,
    RegionOfInterest? Roi,
    int? ChampionVersion,
    DateTime? ChampionCreatedAtUtc)
{
    public bool HasChampion => ChampionVersion is not null;

    /// <summary>
    /// Seconds between two results a camera run records in the history by itself, as stored with
    /// the project when the list was read; 0 means only when the user asks.
    /// </summary>
    public int AutoRecordSeconds { get; init; }
}

/// <summary>A defect type of the project the model of the session may name.</summary>
public sealed record InspectionDefectType(int ClassIndex, string Name, bool IsActive);

public sealed record InspectionProjectListResult(InspectionStatus Status, IReadOnlyList<InspectionProject> Projects);

/// <summary>The session is set only when <see cref="Status"/> is <see cref="InspectionStatus.Done"/>; the caller disposes it.</summary>
public sealed record InspectionOpenResult(InspectionStatus Status, IInspectionSession? Session);

/// <summary>
/// The answer for one image. An image that cannot be used is a result too (<see cref="Skipped"/>
/// is not <see cref="ImageRejection.None"/>), never an exception. <see cref="Status"/> is not
/// Done only when nothing more can be done (the session ended, the disk failed, the project is gone).
/// </summary>
public sealed record InspectionResult
{
    public InspectionStatus Status { get; init; } = InspectionStatus.Done;

    /// <summary>Why the image was skipped; <see cref="ImageRejection.None"/> when it was inspected.</summary>
    public ImageRejection Skipped { get; init; }

    public InspectionSource Source { get; init; }

    /// <summary>The name of the file (folder runs only), without its folder.</summary>
    public string? FileName { get; init; }

    /// <summary>The key of the image in the history; empty until it is recorded (a camera preview) and for a skipped one.</summary>
    public Guid ImageKey { get; init; }

    /// <summary>True once the result is in the history (it was recorded just now, or was already).</summary>
    public bool IsRecorded { get; init; }

    public long? InspectionId { get; init; }

    public Guid ModelKey { get; init; }

    public int ModelVersion { get; init; }

    public bool IsDefect { get; init; }

    /// <summary>Between 0 and 1.</summary>
    public double DefectProbability { get; init; }

    /// <summary>Between 0 and 1; the verdict is DEFECT exactly when the probability reaches it.</summary>
    public double Threshold { get; init; }

    /// <summary><c>ClassIndex</c> of the defect type, only for a DEFECT verdict with marked pixels.</summary>
    public int? DefectClassIndex { get; init; }

    public string? DefectTypeName { get; init; }

    public double PatchcoreScore { get; init; }

    public double SegformerScore { get; init; }

    public double UnetppScore { get; init; }

    public int DefectPixels { get; init; }

    /// <summary>The compute time the ML server reported.</summary>
    public int ServerMs { get; init; }

    /// <summary>What the application measured for this image, from reading it to the answer (without the database).</summary>
    public int TotalMs { get; init; }

    /// <summary>The 512×512 working copy as PNG; null for a skipped image and for a result the list keeps only as text.</summary>
    public byte[]? WorkPng { get; init; }

    /// <summary>The defect map as a one-channel 512×512 PNG (value = <c>ClassIndex</c>); null when no pixel is marked.</summary>
    public byte[]? MaskPng { get; init; }

    /// <summary>True when the image was inspected (it has a verdict).</summary>
    public bool IsInspected => Status == InspectionStatus.Done && Skipped == ImageRejection.None;

    /// <summary>True for a camera result that can still be recorded.</summary>
    public bool CanRecord => IsInspected && Source == InspectionSource.Camera && !IsRecorded && WorkPng is not null;

    internal static InspectionResult Skip(InspectionSource source, string? fileName, ImageRejection reason) =>
        new() { Source = source, FileName = fileName, Skipped = reason };

    internal static InspectionResult Stop(InspectionSource source, string? fileName, InspectionStatus status) =>
        new() { Source = source, FileName = fileName, Status = status };
}

/// <summary>How far a run on a folder is. <see cref="Last"/> is the answer for the file just finished (null before the first).</summary>
public readonly record struct InspectionProgress(int Processed, int Total, InspectionResult? Last);

/// <summary>
/// What a run on a folder did. <see cref="Inspected"/> counts the images with a verdict, of which
/// <see cref="Defects"/> are DEFECT; <see cref="Skipped"/> are the files that could not be used.
/// Cancelling keeps what was recorded.
/// </summary>
public sealed record InspectionBatchResult(InspectionStatus Status, int Inspected, int Defects, int Skipped, bool Cancelled)
{
    public int Ok => Inspected - Defects;
}

/// <summary>What the history list is filtered by; null means any. The dates are UTC: from inclusive, to exclusive.</summary>
public sealed record InspectionHistoryFilter(
    int? ProjectId = null,
    bool? IsDefect = null,
    InspectionSource? Source = null,
    DateTime? FromUtc = null,
    DateTime? ToUtc = null);

/// <summary>One recorded inspection with the names it refers to (as they are now).</summary>
public sealed record InspectionHistoryItem(
    long InspectionId,
    int ProjectId,
    string ProjectName,
    Guid StorageKey,
    Guid ImageKey,
    bool HasMask,
    InspectionSource Source,
    string? OriginalName,
    int ModelVersion,
    bool IsDefect,
    double DefectProbability,
    double Threshold,
    string? DefectTypeName,
    int? DefectClassIndex,
    double PatchcoreScore,
    double SegformerScore,
    double UnetppScore,
    int DefectPixels,
    int InferenceMs,
    string Username,
    DateTime CreatedAtUtc);

/// <summary>A page of the history, newest first. <see cref="HasMore"/> is true when the page is full (there may be older rows).</summary>
public sealed record InspectionHistoryPage(InspectionStatus Status, IReadOnlyList<InspectionHistoryItem> Items, bool HasMore);

/// <summary>What an export did. <see cref="Truncated"/> is true when the cap of rows stopped it.</summary>
public sealed record InspectionExportResult(InspectionStatus Status, int Rows, bool Truncated);

/// <summary>
/// Inspection of the products of a project with its Champion model, and the history of what was
/// inspected (docs/inspectie.md). Any signed-in user (Admin or Operator) may use it; the database
/// decides for every call.
/// </summary>
public interface IInspectionService
{
    /// <summary>The projects that are not archived, by name; those without a Champion cannot start an inspection.</summary>
    Task<InspectionProjectListResult> ListProjectsAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Loads the Champion of the project on the ML server and keeps the server running until the
    /// session is disposed. Statuses: <see cref="InspectionStatus.NoChampion"/>,
    /// <see cref="InspectionStatus.ProjectUnavailable"/>, <see cref="InspectionStatus.NotAuthorized"/>.
    /// </summary>
    /// <exception cref="Ml.MlServerException">The server could not be used: busy (a training or an evaluation runs), the model cannot be loaded, out of memory, not available.</exception>
    Task<InspectionOpenResult> OpenAsync(InspectionProject project, CancellationToken cancellationToken = default);

    /// <summary>
    /// Stores with the project the seconds between two results a camera run records by itself
    /// (0: never), for every user and every computer. Statuses: <see cref="InspectionStatus.InvalidInput"/>
    /// (outside 0..<see cref="InspectionRules.MaxAutoRecordSeconds"/>; nothing is sent to the database),
    /// <see cref="InspectionStatus.ProjectUnavailable"/>, <see cref="InspectionStatus.NotAuthorized"/>.
    /// </summary>
    Task<InspectionStatus> SetAutoRecordAsync(InspectionProject project, int seconds, CancellationToken cancellationToken = default);

    /// <summary>One page of the history, newest first; <paramref name="beforeId"/> is the id of the last row of the page before.</summary>
    Task<InspectionHistoryPage> ListHistoryAsync(InspectionHistoryFilter filter, long? beforeId, CancellationToken cancellationToken = default);

    /// <summary>The working copy of a recorded inspection as PNG bytes, or null when it cannot be read.</summary>
    Task<byte[]?> ReadImageAsync(Guid storageKey, Guid imageKey, CancellationToken cancellationToken = default);

    /// <summary>The defect map of a recorded inspection as PNG bytes, or null when there is none or it cannot be read.</summary>
    Task<byte[]?> ReadMaskAsync(Guid storageKey, Guid imageKey, CancellationToken cancellationToken = default);

    /// <summary>
    /// Writes the rows the filter selects (at most <see cref="InspectionRules.MaxExportRows"/>) to a CSV
    /// file. The file appears under its name only when complete; on a failure or a cancellation
    /// (then <see cref="OperationCanceledException"/>) nothing is left behind. <paramref name="progress"/>
    /// gets the number of rows written so far.
    /// </summary>
    Task<InspectionExportResult> ExportCsvAsync(InspectionHistoryFilter filter, string destinationPath, IProgress<int>? progress = null, CancellationToken cancellationToken = default);
}

/// <summary>
/// An inspection in progress: the Champion model loaded on the ML server. One call at a time is
/// served (the others wait). Disposing it always closes the server session and gives up the
/// server, also after errors and cancellations.
/// </summary>
public interface IInspectionSession : IAsyncDisposable
{
    InspectionProject Project { get; }

    /// <summary>The version of the Champion in use now (it changes when a new Champion is taken over).</summary>
    int ModelVersion { get; }

    /// <summary>
    /// The defect types of the project as they were read with the Champion in use now, by class
    /// index; empty until the Champion is loaded. A feedback mask may only use the active ones.
    /// </summary>
    IReadOnlyList<InspectionDefectType> DefectTypes { get; }

    /// <summary>
    /// Inspects one image file and records the result: a copy of 512×512, the prediction, the map,
    /// then the row. A file that cannot be used is a result with <see cref="InspectionResult.Skipped"/>;
    /// this method does not throw for it.
    /// </summary>
    /// <exception cref="Ml.MlServerException">The server failed (busy, out of memory, not available, an answer that breaks the contract).</exception>
    Task<InspectionResult> InspectFileAsync(string path, CancellationToken cancellationToken = default);

    /// <summary>
    /// Inspects the image files of the first level of a folder, by name, at most
    /// <see cref="InspectionRules.MaxFolderFiles"/>, one after the other, recording each once.
    /// <paramref name="progress"/> is called after each file, on the caller's context. Cancelling
    /// keeps what was recorded and ends with <see cref="InspectionBatchResult.Cancelled"/>.
    /// </summary>
    Task<InspectionBatchResult> InspectFolderAsync(string folder, IProgress<InspectionProgress>? progress = null, CancellationToken cancellationToken = default);

    /// <summary>The verdict for a camera frame; nothing is written, nothing is recorded.</summary>
    Task<InspectionResult> PreviewAsync(CameraFrame frame, CancellationToken cancellationToken = default);

    /// <summary>Records a result of <see cref="PreviewAsync"/> in the history (source camera), without another prediction.</summary>
    Task<InspectionResult> RecordAsync(InspectionResult preview, CancellationToken cancellationToken = default);
}
