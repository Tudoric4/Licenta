using Licenta.Core.Dataset;

namespace Licenta.Core.Data;

/// <summary>
/// The answer of an inspection procedure (docs/inspectie.md, migration 007). The procedures use
/// their own numbers for some of these; the repository maps each one, so a value here means the
/// same thing whichever procedure returned it.
/// </summary>
internal enum InspectionDbStatus : byte
{
    Done = 0,

    /// <summary>No valid session (any active user may call these procedures; the role does not matter).</summary>
    Unauthorized = 1,

    /// <summary>A value breaks the rules of <c>dbo.Inspections</c> or of the list's parameters; nothing was written.</summary>
    InvalidInput = 2,

    /// <summary>The project does not exist or is archived (Champion_Get 2, Add 3).</summary>
    ProjectUnavailable = 3,

    /// <summary>The project has no Champion (Champion_Get 3).</summary>
    NoChampion = 4,

    /// <summary>The model that computed the result is not the project's Champion any more (Add 4); nothing was written.</summary>
    NotChampion = 5,

    /// <summary>An inspection with this image key is already recorded (Add 5); nothing was written.</summary>
    AlreadyRecorded = 6,
}

/// <summary>Where an inspected image came from; the database stores 1 and 2.</summary>
internal enum InspectionDbSource : byte
{
    Folder = 1,
    Camera = 2,
}

/// <summary>The limits of migration 007, the same as its constraints and procedures.</summary>
internal static class InspectionDbRules
{
    /// <summary>The newest inspections kept per project; older ones are deleted by the next Add.</summary>
    public const int KeptPerProject = 10_000;

    /// <summary>The longest automatic recording interval of a project, in seconds (CK_Projects_AutoRecordSeconds).</summary>
    public const int MaxAutoRecordSeconds = 3600;

    /// <summary>The largest page of <c>usp_Inspections_List</c>.</summary>
    public const int MaxTake = 500;

    public const int OriginalNameMaxLength = 260;

    /// <summary>512 x 512: every pixel of the map marked.</summary>
    public const int MaxDefectPixels = DatasetRules.WorkSize * DatasetRules.WorkSize;

    /// <summary>The computation time of the ML server, at most 10 minutes.</summary>
    public const int MaxInferenceMs = 600_000;
}

/// <summary>
/// One project of <c>usp_Inspection_Projects_List</c>. The Champion's version and creation time
/// are both null when the project has no Champion (an inspection cannot start then).
/// </summary>
internal sealed record InspectionProjectRow(
    int ProjectId,
    Guid StorageKey,
    string Name,
    bool IsArchived,
    RegionOfInterest? Roi,
    int? ChampionVersion,
    DateTime? ChampionCreatedAtUtc)
{
    /// <summary>Seconds between two results a camera run records by itself; 0 means never (migration 008).</summary>
    public int AutoRecordSeconds { get; init; }
}

/// <summary>Result of <c>usp_Inspection_Projects_List</c>: by name; empty unless Status is Done.</summary>
internal sealed record InspectionProjectListRecord(InspectionDbStatus Status, IReadOnlyList<InspectionProjectRow> Projects);

/// <summary>The Champion of a project: its folder key, version, the SHA-256 and size of its four files.</summary>
internal sealed record ChampionModelRecord(
    Guid ModelKey,
    int Version,
    ModelFileRecord Patchcore,
    ModelFileRecord Segformer,
    ModelFileRecord Unetpp,
    ModelFileRecord Meta,
    string EngineVersion,
    DateTime CreatedAtUtc);

/// <summary>A defect type of the project (active or not: a model may know a type deactivated since).</summary>
internal sealed record InspectionDefectTypeRow(int DefectTypeId, byte ClassIndex, string Name, bool IsActive);

/// <summary>
/// Result of <c>usp_Inspection_Champion_Get</c>. Model is null and the list empty unless Status
/// is Done; the types are in ClassIndex order.
/// </summary>
internal sealed record ChampionRecord(InspectionDbStatus Status, ChampionModelRecord? Model, IReadOnlyList<InspectionDefectTypeRow> DefectTypes);

/// <summary>
/// What <c>usp_Inspections_Add</c> receives. The database copies the model version from the
/// Champion and takes the user from the session. <see cref="DefectClassIndex"/>: the ClassIndex
/// of the predicted type, exactly for a DEFECT verdict with marked pixels.
/// </summary>
internal sealed record NewInspection(
    int ProjectId,
    Guid ImageKey,
    bool HasMask,
    InspectionDbSource Source,
    string? OriginalName,
    Guid ModelKey,
    bool IsDefect,
    double DefectProbability,
    double Threshold,
    byte? DefectClassIndex,
    double PatchcoreScore,
    double SegformerScore,
    double UnetppScore,
    int DefectPixels,
    int InferenceMs);

/// <summary>An inspection deleted by the retention: its files are to be deleted (the mask only when <see cref="HasMask"/>).</summary>
internal sealed record RemovedInspection(Guid ImageKey, bool HasMask);

/// <summary>Result of <c>usp_Inspections_Add</c>. Everything but Status is null (and the list empty) unless Status is Done.</summary>
internal sealed record AddInspectionRecord(
    InspectionDbStatus Status,
    long? InspectionId,
    DateTime? CreatedAtUtc,
    IReadOnlyList<RemovedInspection> Removed);

/// <summary>
/// The filters of <c>usp_Inspections_List</c>; null means any. CreatedAt in
/// [<see cref="FromUtc"/>, <see cref="ToUtc"/>) (UTC, millisecond precision: finer parts are
/// dropped), InspectionId below <see cref="BeforeId"/> (keyset paging), at most
/// <see cref="Take"/> (1-500) rows.
/// </summary>
internal sealed record InspectionFilter(
    int? ProjectId,
    bool? IsDefect,
    InspectionDbSource? Source,
    DateTime? FromUtc,
    DateTime? ToUtc,
    long? BeforeId,
    int Take);

/// <summary>One recorded inspection, with the names it refers to (as they are now).</summary>
internal sealed record InspectionRow(
    long InspectionId,
    int ProjectId,
    Guid ImageKey,
    bool HasMask,
    InspectionDbSource Source,
    string? OriginalName,
    Guid ModelKey,
    int ModelVersion,
    bool IsDefect,
    double DefectProbability,
    double Threshold,
    int? DefectTypeId,
    double PatchcoreScore,
    double SegformerScore,
    double UnetppScore,
    int DefectPixels,
    int InferenceMs,
    int UserId,
    DateTime CreatedAtUtc,
    string ProjectName,
    Guid StorageKey,
    string Username,
    string? DefectTypeName,
    byte? DefectClassIndex);

/// <summary>Result of <c>usp_Inspections_List</c>: newest first; empty unless Status is Done.</summary>
internal sealed record InspectionListRecord(InspectionDbStatus Status, IReadOnlyList<InspectionRow> Rows);

/// <summary>
/// The inspection procedures of schema <c>app</c> (docs/inspectie.md, migration 007), one method
/// each. Any active user (Admin or Operator) may call them. Same failure contract as the other
/// repositories: a call that cannot be completed, or whose answer breaks the contract, throws
/// <see cref="DataAccessException"/>; a refusal is a status, never an exception.
/// </summary>
internal interface IInspectionRepository
{
    Task<InspectionProjectListRecord> ListInspectionProjectsAsync(byte[] sessionToken, bool includeArchived, CancellationToken cancellationToken);

    /// <summary>
    /// Stores the automatic recording interval of a project (migration 008). InvalidInput: outside
    /// 0..<see cref="InspectionDbRules.MaxAutoRecordSeconds"/>. ProjectUnavailable: no such project, or it is archived.
    /// </summary>
    Task<InspectionDbStatus> SetAutoRecordAsync(byte[] sessionToken, int projectId, int seconds, CancellationToken cancellationToken);

    /// <summary>ProjectUnavailable: no such project, or it is archived. NoChampion: it has no Champion.</summary>
    Task<ChampionRecord> GetChampionAsync(byte[] sessionToken, int projectId, CancellationToken cancellationToken);

    /// <summary>
    /// Records one inspection. InvalidInput: a value breaks a rule (a probability or score that is
    /// not a finite number is answered so without calling the database, which cannot receive it);
    /// ProjectUnavailable: the project does not exist or is archived; NotChampion: the model is
    /// not the Champion now; AlreadyRecorded: the image key is recorded already. Done may come
    /// with inspections the retention deleted, whose files the caller deletes.
    /// </summary>
    Task<AddInspectionRecord> AddInspectionAsync(byte[] sessionToken, NewInspection inspection, CancellationToken cancellationToken);

    /// <summary>InvalidInput: Take outside 1-500, an unknown source, FromUtc after ToUtc, an id below 1.</summary>
    Task<InspectionListRecord> ListInspectionsAsync(byte[] sessionToken, InspectionFilter filter, CancellationToken cancellationToken);
}
