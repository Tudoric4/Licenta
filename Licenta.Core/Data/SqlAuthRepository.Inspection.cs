using System.Data;
using Licenta.Core.Auth;
using Licenta.Core.Dataset;
using Microsoft.Data.SqlClient;

namespace Licenta.Core.Data;

/// <summary>Inspections: the Champion of a project and the inspection history (migrations 007 and 008, docs/inspectie.md).</summary>
internal sealed partial class SqlAuthRepository : IInspectionRepository
{
    // One character longer than the column (see SqlAuthRepository.Dataset): a longer name
    // reaches the procedure whole and is refused, instead of being cut to a valid one.
    private const int InspectionOriginalNameParameterLength = InspectionDbRules.OriginalNameMaxLength + 1;

    private const string InspectionProjectsListProcedure = "app.usp_Inspection_Projects_List";
    private const string ChampionGetProcedure = "app.usp_Inspection_Champion_Get";
    private const string InspectionsAddProcedure = "app.usp_Inspections_Add";
    private const string InspectionsListProcedure = "app.usp_Inspections_List";
    private const string AutoRecordSetProcedure = "app.usp_Inspection_AutoRecord_Set";

    // The status each procedure returns, by its number (docs/inspectie.md). A number outside
    // its table is a contract violation.
    internal static readonly InspectionDbStatus[] ProjectsListStatuses =
        [InspectionDbStatus.Done, InspectionDbStatus.Unauthorized, InspectionDbStatus.InvalidInput];

    internal static readonly InspectionDbStatus[] ChampionGetStatuses =
        [InspectionDbStatus.Done, InspectionDbStatus.Unauthorized, InspectionDbStatus.ProjectUnavailable, InspectionDbStatus.NoChampion];

    internal static readonly InspectionDbStatus[] AddStatuses =
    [
        InspectionDbStatus.Done, InspectionDbStatus.Unauthorized, InspectionDbStatus.InvalidInput,
        InspectionDbStatus.ProjectUnavailable, InspectionDbStatus.NotChampion, InspectionDbStatus.AlreadyRecorded,
    ];

    internal static readonly InspectionDbStatus[] ListStatuses =
        [InspectionDbStatus.Done, InspectionDbStatus.Unauthorized, InspectionDbStatus.InvalidInput];

    internal static readonly InspectionDbStatus[] AutoRecordSetStatuses =
        [InspectionDbStatus.Done, InspectionDbStatus.Unauthorized, InspectionDbStatus.InvalidInput, InspectionDbStatus.ProjectUnavailable];

    public Task<InspectionProjectListRecord> ListInspectionProjectsAsync(byte[] sessionToken, bool includeArchived, CancellationToken cancellationToken)
    {
        var tokenParameter = Token(sessionToken);
        return RunReaderAsync(
            InspectionProjectsListProcedure,
            p =>
            {
                p.Add(tokenParameter);
                p.Add(Bit("@IncludeArchived", includeArchived));
            },
            async (reader, ct) =>
            {
                var status = await ReadInspectionStatusAsync(reader, ProjectsListStatuses, ct).ConfigureAwait(false);
                if (status != InspectionDbStatus.Done)
                {
                    return new InspectionProjectListRecord(status, []);
                }

                await MoveToRowsAsync(reader, ct).ConfigureAwait(false);
                var projectId = reader.GetOrdinal("ProjectId");
                var storageKey = reader.GetOrdinal("StorageKey");
                var name = reader.GetOrdinal("Name");
                var isArchived = reader.GetOrdinal("IsArchived");
                var roiX = reader.GetOrdinal("RoiX");
                var roiY = reader.GetOrdinal("RoiY");
                var roiWidth = reader.GetOrdinal("RoiWidth");
                var roiHeight = reader.GetOrdinal("RoiHeight");
                var autoRecord = reader.GetOrdinal("AutoRecordSeconds");
                var version = reader.GetOrdinal("ChampionVersion");
                var createdAt = reader.GetOrdinal("ChampionCreatedAt");

                var projects = new List<InspectionProjectRow>();
                while (await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    projects.Add(new InspectionProjectRow(
                        reader.GetInt32(projectId),
                        reader.GetGuid(storageKey),
                        reader.GetString(name),
                        reader.GetBoolean(isArchived),
                        ReadRoi(reader, roiX, roiY, roiWidth, roiHeight),
                        reader.IsDBNull(version) ? null : reader.GetInt32(version),
                        reader.IsDBNull(createdAt) ? null : Utc(reader.GetDateTime(createdAt)))
                    {
                        AutoRecordSeconds = reader.GetInt32(autoRecord),
                    });
                }

                CheckInspectionProjects(projects, includeArchived);
                return new InspectionProjectListRecord(status, projects);
            },
            cancellationToken);
    }

    public Task<InspectionDbStatus> SetAutoRecordAsync(byte[] sessionToken, int projectId, int seconds, CancellationToken cancellationToken)
    {
        var tokenParameter = Token(sessionToken);
        return RunReaderAsync(
            AutoRecordSetProcedure,
            p =>
            {
                p.Add(tokenParameter);
                p.Add(Int("@ProjectId", projectId));
                p.Add(Int("@Seconds", seconds));
            },
            static (reader, ct) => ReadInspectionStatusAsync(reader, AutoRecordSetStatuses, ct),
            cancellationToken);
    }

    public Task<ChampionRecord> GetChampionAsync(byte[] sessionToken, int projectId, CancellationToken cancellationToken)
    {
        var tokenParameter = Token(sessionToken);
        return RunReaderAsync(
            ChampionGetProcedure,
            p =>
            {
                p.Add(tokenParameter);
                p.Add(Int("@ProjectId", projectId));
            },
            static async (reader, ct) =>
            {
                var status = await ReadInspectionStatusAsync(reader, ChampionGetStatuses, ct).ConfigureAwait(false);
                if (status != InspectionDbStatus.Done)
                {
                    return new ChampionRecord(status, null, []);
                }

                await MoveToRowsAsync(reader, ct).ConfigureAwait(false);
                if (!await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    throw new InvalidDataException("The Champion row is missing.");
                }

                var model = new ChampionModelRecord(
                    ValidKey(Required(reader, "ModelKey", static (r, i) => r.GetGuid(i))),
                    ValidVersion(Required(reader, "Version", static (r, i) => r.GetInt32(i))),
                    ReadFile(reader, "Patchcore"),
                    ReadFile(reader, "Segformer"),
                    ReadFile(reader, "Unetpp"),
                    ReadFile(reader, "Meta"),
                    ValidEngineVersion(Required(reader, "EngineVersion", static (r, i) => r.GetString(i))),
                    Utc(Required(reader, "CreatedAt", static (r, i) => r.GetDateTime(i))));

                // A project has one Champion at most (UQ of migration 005).
                if (await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    throw new InvalidDataException("More than one Champion was returned.");
                }

                if (!await reader.NextResultAsync(ct).ConfigureAwait(false))
                {
                    throw new InvalidDataException("The defect types are missing.");
                }

                var id = reader.GetOrdinal("DefectTypeId");
                var classIndex = reader.GetOrdinal("ClassIndex");
                var name = reader.GetOrdinal("Name");
                var isActive = reader.GetOrdinal("IsActive");
                var types = new List<InspectionDefectTypeRow>();
                while (await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    types.Add(new InspectionDefectTypeRow(reader.GetInt32(id), reader.GetByte(classIndex), reader.GetString(name), reader.GetBoolean(isActive)));
                }

                CheckDefectTypes(types);
                return new ChampionRecord(status, model, types);
            },
            cancellationToken);
    }

    public Task<AddInspectionRecord> AddInspectionAsync(byte[] sessionToken, NewInspection inspection, CancellationToken cancellationToken)
    {
        var tokenParameter = Token(sessionToken);
        ArgumentNullException.ThrowIfNull(inspection);

        // A float parameter cannot carry NaN or an infinity (SqlClient refuses it before sending):
        // such a value breaks the rules like any other, and is answered the same way.
        if (!HasFiniteValues(inspection))
        {
            return Task.FromResult(new AddInspectionRecord(InspectionDbStatus.InvalidInput, null, null, []));
        }

        var imageKey = inspection.ImageKey;

        // A deadlock victim is run once more (RunReaderAsync), with the same image key. That is
        // right: the victim's transaction was rolled back whole, so the second attempt cannot meet
        // the first one's row as "already recorded".
        return RunReaderAsync(
            InspectionsAddProcedure,
            p =>
            {
                p.Add(tokenParameter);
                p.Add(Int("@ProjectId", inspection.ProjectId));
                p.Add(UniqueIdentifier("@ImageKey", inspection.ImageKey));
                p.Add(Bit("@HasMask", inspection.HasMask));

                // An unknown source is sent as its number and refused by the procedure (2).
                p.Add(new SqlParameter("@Source", SqlDbType.TinyInt) { Value = (byte)inspection.Source });
                p.Add(NVarChar("@OriginalName", InspectionOriginalNameParameterLength, inspection.OriginalName));
                p.Add(UniqueIdentifier("@ModelKey", inspection.ModelKey));
                p.Add(Bit("@IsDefect", inspection.IsDefect));
                p.Add(Float("@DefectProbability", inspection.DefectProbability));
                p.Add(Float("@Threshold", inspection.Threshold));
                p.Add(new SqlParameter("@DefectClassIndex", SqlDbType.TinyInt) { Value = (object?)inspection.DefectClassIndex ?? DBNull.Value });
                p.Add(Float("@PatchcoreScore", inspection.PatchcoreScore));
                p.Add(Float("@SegformerScore", inspection.SegformerScore));
                p.Add(Float("@UnetppScore", inspection.UnetppScore));
                p.Add(Int("@DefectPixels", inspection.DefectPixels));
                p.Add(Int("@InferenceMs", inspection.InferenceMs));
            },
            async (reader, ct) =>
            {
                var status = await ReadInspectionStatusAsync(reader, AddStatuses, ct).ConfigureAwait(false);
                var idOrdinal = reader.GetOrdinal("InspectionId");
                var createdOrdinal = reader.GetOrdinal("CreatedAt");
                if (status != InspectionDbStatus.Done)
                {
                    if (!reader.IsDBNull(idOrdinal) || !reader.IsDBNull(createdOrdinal))
                    {
                        throw new InvalidDataException("A refused inspection came with an identifier.");
                    }

                    return new AddInspectionRecord(status, null, null, []);
                }

                var inspectionId = ValidInspectionId(Required(reader, "InspectionId", static (r, i) => r.GetInt64(i)));
                var createdAt = Utc(Required(reader, "CreatedAt", static (r, i) => r.GetDateTime(i)));

                await MoveToRowsAsync(reader, ct).ConfigureAwait(false);
                var keyOrdinal = reader.GetOrdinal("ImageKey");
                var maskOrdinal = reader.GetOrdinal("HasMask");
                var removed = new List<RemovedInspection>();
                while (await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    removed.Add(new RemovedInspection(reader.GetGuid(keyOrdinal), reader.GetBoolean(maskOrdinal)));
                }

                CheckRemoved(removed, imageKey);
                return new AddInspectionRecord(status, inspectionId, createdAt, removed);
            },
            cancellationToken);
    }

    public Task<InspectionListRecord> ListInspectionsAsync(byte[] sessionToken, InspectionFilter filter, CancellationToken cancellationToken)
    {
        var tokenParameter = Token(sessionToken);
        ArgumentNullException.ThrowIfNull(filter);

        // The bounds as the database compares them (datetime2(3)); the page is checked against these.
        var sent = filter with { FromUtc = ToDatabaseTime(filter.FromUtc, nameof(filter)), ToUtc = ToDatabaseTime(filter.ToUtc, nameof(filter)) };

        return RunReaderAsync(
            InspectionsListProcedure,
            p =>
            {
                p.Add(tokenParameter);
                p.Add(NullableInt("@ProjectId", sent.ProjectId));
                p.Add(new SqlParameter("@IsDefect", SqlDbType.Bit) { Value = (object?)sent.IsDefect ?? DBNull.Value });
                p.Add(new SqlParameter("@Source", SqlDbType.TinyInt) { Value = sent.Source is { } source ? (byte)source : (object)DBNull.Value });
                p.Add(DateTime2("@FromUtc", sent.FromUtc));
                p.Add(DateTime2("@ToUtc", sent.ToUtc));
                p.Add(new SqlParameter("@BeforeId", SqlDbType.BigInt) { Value = (object?)sent.BeforeId ?? DBNull.Value });
                p.Add(Int("@Take", sent.Take));
            },
            async (reader, ct) =>
            {
                var status = await ReadInspectionStatusAsync(reader, ListStatuses, ct).ConfigureAwait(false);
                if (status != InspectionDbStatus.Done)
                {
                    return new InspectionListRecord(status, []);
                }

                await MoveToRowsAsync(reader, ct).ConfigureAwait(false);
                var c = InspectionColumns.Of(reader);
                var rows = new List<InspectionRow>();
                while (await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    // Never more than asked for: a broken page is not read to its end.
                    if (rows.Count >= InspectionDbRules.MaxTake)
                    {
                        throw new InvalidDataException("The inspection list is longer than any page.");
                    }

                    rows.Add(ReadInspection(reader, c));
                }

                CheckInspectionPage(rows, sent);
                return new InspectionListRecord(status, rows);
            },
            cancellationToken);
    }

    // ----- Reading -----

    /// <summary>The status row, mapped through the procedure's table.</summary>
    private static async Task<InspectionDbStatus> ReadInspectionStatusAsync(SqlDataReader reader, InspectionDbStatus[] table, CancellationToken cancellationToken)
    {
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            throw new InvalidDataException("The procedure returned no row.");
        }

        return MapInspectionStatus(Required(reader, "Status", static (r, i) => r.GetByte(i)), table);
    }

    /// <summary>The status of the procedure's number <paramref name="value"/>; a number it cannot return is a contract violation.</summary>
    internal static InspectionDbStatus MapInspectionStatus(byte value, InspectionDbStatus[] table) =>
        value < table.Length ? table[value] : throw new InvalidDataException("The procedure returned a status its contract does not have.");

    private readonly record struct InspectionColumns(
        int InspectionId, int ProjectId, int ImageKey, int HasMask, int Source, int OriginalName, int ModelKey, int ModelVersion,
        int IsDefect, int DefectProbability, int Threshold, int DefectTypeId, int PatchcoreScore, int SegformerScore, int UnetppScore,
        int DefectPixels, int InferenceMs, int UserId, int CreatedAt, int ProjectName, int StorageKey, int Username,
        int DefectTypeName, int DefectClassIndex)
    {
        public static InspectionColumns Of(SqlDataReader reader) => new(
            reader.GetOrdinal("InspectionId"),
            reader.GetOrdinal("ProjectId"),
            reader.GetOrdinal("ImageKey"),
            reader.GetOrdinal("HasMask"),
            reader.GetOrdinal("Source"),
            reader.GetOrdinal("OriginalName"),
            reader.GetOrdinal("ModelKey"),
            reader.GetOrdinal("ModelVersion"),
            reader.GetOrdinal("IsDefect"),
            reader.GetOrdinal("DefectProbability"),
            reader.GetOrdinal("Threshold"),
            reader.GetOrdinal("DefectTypeId"),
            reader.GetOrdinal("PatchcoreScore"),
            reader.GetOrdinal("SegformerScore"),
            reader.GetOrdinal("UnetppScore"),
            reader.GetOrdinal("DefectPixels"),
            reader.GetOrdinal("InferenceMs"),
            reader.GetOrdinal("UserId"),
            reader.GetOrdinal("CreatedAt"),
            reader.GetOrdinal("ProjectName"),
            reader.GetOrdinal("StorageKey"),
            reader.GetOrdinal("Username"),
            reader.GetOrdinal("DefectTypeName"),
            reader.GetOrdinal("DefectClassIndex"));
    }

    private static InspectionRow ReadInspection(SqlDataReader reader, InspectionColumns c) => CheckInspection(new InspectionRow(
        reader.GetInt64(c.InspectionId),
        reader.GetInt32(c.ProjectId),
        reader.GetGuid(c.ImageKey),
        reader.GetBoolean(c.HasMask),
        (InspectionDbSource)reader.GetByte(c.Source),
        reader.IsDBNull(c.OriginalName) ? null : reader.GetString(c.OriginalName),
        reader.GetGuid(c.ModelKey),
        reader.GetInt32(c.ModelVersion),
        reader.GetBoolean(c.IsDefect),
        reader.GetDouble(c.DefectProbability),
        reader.GetDouble(c.Threshold),
        reader.IsDBNull(c.DefectTypeId) ? null : reader.GetInt32(c.DefectTypeId),
        reader.GetDouble(c.PatchcoreScore),
        reader.GetDouble(c.SegformerScore),
        reader.GetDouble(c.UnetppScore),
        reader.GetInt32(c.DefectPixels),
        reader.GetInt32(c.InferenceMs),
        reader.GetInt32(c.UserId),
        Utc(reader.GetDateTime(c.CreatedAt)),
        reader.GetString(c.ProjectName),
        reader.GetGuid(c.StorageKey),
        reader.GetString(c.Username),
        reader.IsDBNull(c.DefectTypeName) ? null : reader.GetString(c.DefectTypeName),
        reader.IsDBNull(c.DefectClassIndex) ? null : reader.GetByte(c.DefectClassIndex)));

    // ----- Checks of what the database returned (internal: unit-tested) -----

    /// <summary>One inspection, with every rule of the table's constraints verified again.</summary>
    internal static InspectionRow CheckInspection(InspectionRow row)
    {
        ArgumentNullException.ThrowIfNull(row);
        ValidInspectionId(row.InspectionId);
        ValidId(row.ProjectId);
        ValidKey(row.ImageKey);
        ValidKey(row.ModelKey);
        ValidVersion(row.ModelVersion);
        ValidId(row.UserId);
        ValidKey(row.StorageKey);

        var markedPixels = row.DefectPixels > 0;
        var typed = row.DefectTypeId.HasValue;
        if (!IsProbability(row.DefectProbability)
            || !IsProbability(row.Threshold)
            || !IsProbability(row.SegformerScore)
            || !IsProbability(row.UnetppScore)
            || !(row.PatchcoreScore >= 0 && double.IsFinite(row.PatchcoreScore))
            || row.DefectPixels is < 0 or > InspectionDbRules.MaxDefectPixels
            || row.InferenceMs is < 0 or > InspectionDbRules.MaxInferenceMs)
        {
            throw new InvalidDataException("A value of an inspection is out of range.");
        }

        if (row.IsDefect != (row.DefectProbability >= row.Threshold)
            || row.HasMask != markedPixels
            || typed != (row.IsDefect && markedPixels)
            || typed != row.DefectTypeName is not null
            || typed != row.DefectClassIndex.HasValue)
        {
            throw new InvalidDataException("The verdict of an inspection disagrees with its other values.");
        }

        if (typed)
        {
            ValidId(row.DefectTypeId!.Value);
            ValidClassIndex(row.DefectClassIndex!.Value);
            ValidText(row.DefectTypeName!, DatasetRules.DefectTypeNameMaxLength);
        }

        switch (row.Source)
        {
            case InspectionDbSource.Folder when row.OriginalName is { } name && IsFileName(name):
            case InspectionDbSource.Camera when row.OriginalName is null:
                break;
            default:
                throw new InvalidDataException("The source of an inspection disagrees with its file name.");
        }

        ValidText(row.ProjectName, DatasetRules.ProjectNameMaxLength);
        ValidText(row.Username, UsernameRules.MaxLength);
        return row;
    }

    /// <summary>
    /// A page of <c>usp_Inspections_List</c>: newest first, each inspection once, at most Take,
    /// and every row inside the filters it was asked with.
    /// </summary>
    internal static void CheckInspectionPage(IReadOnlyList<InspectionRow> rows, InspectionFilter filter)
    {
        ArgumentNullException.ThrowIfNull(rows);
        ArgumentNullException.ThrowIfNull(filter);
        if (rows.Count > filter.Take)
        {
            throw new InvalidDataException("The inspection list is longer than the page asked for.");
        }

        var previousId = filter.BeforeId ?? long.MaxValue;
        foreach (var row in rows)
        {
            CheckInspection(row);
            var outside = row.InspectionId >= previousId
                || (filter.ProjectId is { } projectId && row.ProjectId != projectId)
                || (filter.IsDefect is { } isDefect && row.IsDefect != isDefect)
                || (filter.Source is { } source && row.Source != source)
                || (filter.FromUtc is { } from && row.CreatedAtUtc < from)
                || (filter.ToUtc is { } to && row.CreatedAtUtc >= to);
            if (outside)
            {
                throw new InvalidDataException("The inspection list is not in the contract's order or filters.");
            }

            previousId = row.InspectionId;
        }
    }

    /// <summary>The projects an inspection can run on: each once, archived ones only when asked for.</summary>
    internal static void CheckInspectionProjects(IReadOnlyList<InspectionProjectRow> projects, bool includeArchived)
    {
        ArgumentNullException.ThrowIfNull(projects);
        var seen = new HashSet<int>();
        foreach (var project in projects)
        {
            ValidId(project.ProjectId);
            ValidKey(project.StorageKey);
            ValidText(project.Name, DatasetRules.ProjectNameMaxLength);
            if (!seen.Add(project.ProjectId) || (project.IsArchived && !includeArchived))
            {
                throw new InvalidDataException("The project list breaks the contract.");
            }

            if (project.Roi is { } roi && !DatasetRules.IsValid(roi))
            {
                throw new InvalidDataException("The region of interest is out of range.");
            }

            if (project.AutoRecordSeconds is < 0 or > InspectionDbRules.MaxAutoRecordSeconds)
            {
                throw new InvalidDataException("The automatic recording interval is out of range.");
            }

            if (project.ChampionVersion.HasValue != project.ChampionCreatedAtUtc.HasValue)
            {
                throw new InvalidDataException("A Champion must have both a version and a creation time.");
            }

            if (project.ChampionVersion is { } version)
            {
                ValidVersion(version);
            }
        }
    }

    /// <summary>The defect types of a project: by ClassIndex, each type and each index once, at most 32.</summary>
    internal static void CheckDefectTypes(IReadOnlyList<InspectionDefectTypeRow> types)
    {
        ArgumentNullException.ThrowIfNull(types);
        if (types.Count > DatasetRules.MaxDefectTypesPerProject)
        {
            throw new InvalidDataException("A project has more defect types than the contract allows.");
        }

        var ids = new HashSet<int>();
        var previous = 0;
        foreach (var type in types)
        {
            ValidId(type.DefectTypeId);
            ValidClassIndex(type.ClassIndex);
            ValidText(type.Name, DatasetRules.DefectTypeNameMaxLength);
            if (type.ClassIndex <= previous || !ids.Add(type.DefectTypeId))
            {
                throw new InvalidDataException("The defect types are not in the contract's order.");
            }

            previous = type.ClassIndex;
        }
    }

    /// <summary>The inspections the retention deleted: each key once, never the one just recorded.</summary>
    internal static void CheckRemoved(IReadOnlyList<RemovedInspection> removed, Guid recordedKey)
    {
        ArgumentNullException.ThrowIfNull(removed);
        var keys = new HashSet<Guid>();
        foreach (var item in removed)
        {
            if (!keys.Add(ValidKey(item.ImageKey)) || item.ImageKey == recordedKey)
            {
                throw new InvalidDataException("The retention returned a key twice or the new one.");
            }
        }
    }

    /// <summary>Whether every probability and score can be sent (SQL float has no NaN or infinity).</summary>
    internal static bool HasFiniteValues(NewInspection inspection) =>
        double.IsFinite(inspection.DefectProbability)
        && double.IsFinite(inspection.Threshold)
        && double.IsFinite(inspection.PatchcoreScore)
        && double.IsFinite(inspection.SegformerScore)
        && double.IsFinite(inspection.UnetppScore);

    /// <summary>
    /// A filter bound as datetime2(3) holds it: UTC, whole milliseconds (finer parts dropped).
    /// A local time is a programming error: the history is in UTC.
    /// </summary>
    internal static DateTime? ToDatabaseTime(DateTime? value, string parameterName)
    {
        if (value is not { } time)
        {
            return null;
        }

        if (time.Kind == DateTimeKind.Local)
        {
            throw new ArgumentException("The filter times must be UTC.", parameterName);
        }

        return new DateTime(time.Ticks - (time.Ticks % TimeSpan.TicksPerMillisecond), DateTimeKind.Utc);
    }

    private static bool IsProbability(double value) => value is >= 0 and <= 1;

    /// <summary>The rule of CK_Inspections_OriginalName: 1-260 characters, no control character, no folder.</summary>
    private static bool IsFileName(string value) =>
        IsValidText(value, InspectionDbRules.OriginalNameMaxLength) && value.IndexOfAny(['\\', '/']) < 0;

    /// <summary>The rule of internal.ufn_IsValidText (without the trimming): 1-max characters, none a control character.</summary>
    private static bool IsValidText(string value, int maxLength) =>
        value.Length >= 1 && value.Length <= maxLength && !value.Any(char.IsControl);

    private static string ValidText(string value, int maxLength) =>
        IsValidText(value, maxLength) ? value : throw new InvalidDataException("A text value is out of range.");

    private static long ValidInspectionId(long value) =>
        value > 0 ? value : throw new InvalidDataException("An inspection identifier is out of range.");

    // ----- Parameters -----

    private static SqlParameter Float(string name, double value) => new(name, SqlDbType.Float) { Value = value };

    private static SqlParameter DateTime2(string name, DateTime? value) =>
        new(name, SqlDbType.DateTime2) { Scale = 3, Value = (object?)value ?? DBNull.Value };
}
