using System.Data;
using Licenta.Core.Dataset;
using Microsoft.Data.SqlClient;

namespace Licenta.Core.Data;

/// <summary>Projects, defect types, images and annotations (migration 003, docs/dataset.md).</summary>
internal sealed partial class SqlAuthRepository : IDatasetRepository
{
    // Each text parameter is one character longer than its column: SQL Server silently cuts a
    // value longer than its parameter, so a name that is too long would otherwise arrive as a
    // shorter, valid one. With one extra character the procedure sees it is too long (status 2).
    private const int ProjectNameParameterLength = DatasetRules.ProjectNameMaxLength + 1;
    private const int DescriptionParameterLength = DatasetRules.ProjectDescriptionMaxLength + 1;
    private const int DefectTypeNameParameterLength = DatasetRules.DefectTypeNameMaxLength + 1;
    private const int OriginalNameParameterLength = DatasetRules.OriginalNameMaxLength + 1;
    private const int FormatParameterLength = 5;
    private const int LabelParameterLength = 7;
    private const int SourceParameterLength = 9;
    private const int SplitParameterLength = 6;
    private const int Sha256Length = 32;

    /// <summary>512 x 512: every pixel of a mask marked.</summary>
    private const int MaxDefectPixels = DatasetRules.WorkSize * DatasetRules.WorkSize;

    private const string ListProjectsProcedure = "app.usp_Projects_List";
    private const string CreateProjectProcedure = "app.usp_Projects_Create";
    private const string UpdateProjectProcedure = "app.usp_Projects_Update";
    private const string SetProjectArchivedProcedure = "app.usp_Projects_SetArchived";
    private const string SetProjectRoiProcedure = "app.usp_Projects_SetRoi";
    private const string ListDefectTypesProcedure = "app.usp_DefectTypes_List";
    private const string AddDefectTypeProcedure = "app.usp_DefectTypes_Add";
    private const string UpdateDefectTypeProcedure = "app.usp_DefectTypes_Update";
    private const string ListImagesProcedure = "app.usp_Images_List";
    private const string AddImageProcedure = "app.usp_Images_Add";
    private const string SetImageLabelProcedure = "app.usp_Images_SetLabel";
    private const string DeleteImageProcedure = "app.usp_Images_Delete";
    private const string SaveAnnotationProcedure = "app.usp_Annotations_Save";
    private const string DeleteAnnotationProcedure = "app.usp_Annotations_Delete";

    public Task<ProjectListRecord> ListProjectsAsync(byte[] sessionToken, bool includeArchived, CancellationToken cancellationToken)
    {
        var tokenParameter = Token(sessionToken);
        return RunReaderAsync(
            ListProjectsProcedure,
            p =>
            {
                p.Add(tokenParameter);
                p.Add(Bit("@IncludeArchived", includeArchived));
            },
            static async (reader, ct) =>
            {
                var status = await ReadListStatusAsync(reader, ct).ConfigureAwait(false);
                if (status != DatasetDbStatus.Done)
                {
                    return new ProjectListRecord(status, []);
                }

                var projectId = reader.GetOrdinal("ProjectId");
                var name = reader.GetOrdinal("Name");
                var description = reader.GetOrdinal("Description");
                var isArchived = reader.GetOrdinal("IsArchived");
                var storageKey = reader.GetOrdinal("StorageKey");
                var testPercent = reader.GetOrdinal("TestPercent");
                var roiX = reader.GetOrdinal("RoiX");
                var roiY = reader.GetOrdinal("RoiY");
                var roiWidth = reader.GetOrdinal("RoiWidth");
                var roiHeight = reader.GetOrdinal("RoiHeight");
                var createdAt = reader.GetOrdinal("CreatedAt");
                var imageCount = reader.GetOrdinal("ImageCount");
                var okCount = reader.GetOrdinal("OkCount");
                var defectCount = reader.GetOrdinal("DefectCount");
                var testCount = reader.GetOrdinal("TestCount");
                var annotatedCount = reader.GetOrdinal("AnnotatedCount");
                var minOkImages = reader.GetOrdinal("MinOkImages");
                var minImagesPerDefectType = reader.GetOrdinal("MinImagesPerDefectType");
                var targetAccuracyPermille = reader.GetOrdinal("TargetAccuracyPermille");

                var projects = new List<ProjectInfo>();
                while (await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    var images = ValidCount(reader.GetInt32(imageCount));
                    var counts = new ProjectCounts(
                        images,
                        ValidCount(reader.GetInt32(okCount), images),
                        ValidCount(reader.GetInt32(defectCount), images),
                        ValidCount(reader.GetInt32(testCount), images),
                        ValidCount(reader.GetInt32(annotatedCount), images));

                    projects.Add(new ProjectInfo(
                        ValidId(reader.GetInt32(projectId)),
                        ValidName(reader.GetString(name), DatasetRules.ProjectNameMaxLength),
                        reader.IsDBNull(description) ? null : ValidName(reader.GetString(description), DatasetRules.ProjectDescriptionMaxLength),
                        reader.GetBoolean(isArchived),
                        ValidKey(reader.GetGuid(storageKey)),
                        ValidTestPercent(reader.GetByte(testPercent)),
                        ReadRoi(reader, roiX, roiY, roiWidth, roiHeight),
                        Utc(reader.GetDateTime(createdAt)),
                        counts)
                    {
                        Thresholds = ValidThresholds(new QualityThresholds(
                            reader.GetInt32(minOkImages),
                            reader.GetInt32(minImagesPerDefectType),
                            reader.GetInt16(targetAccuracyPermille))),
                    });
                }

                return new ProjectListRecord(status, projects);
            },
            cancellationToken);
    }

    public Task<CreateProjectRecord> CreateProjectAsync(byte[] sessionToken, string name, string? description, int testPercent, CancellationToken cancellationToken)
    {
        var tokenParameter = Token(sessionToken);
        ArgumentNullException.ThrowIfNull(name);

        return RunAsync(
            CreateProjectProcedure,
            p =>
            {
                p.Add(tokenParameter);
                p.Add(NVarChar("@Name", ProjectNameParameterLength, name));
                p.Add(NVarChar("@Description", DescriptionParameterLength, description));
                p.Add(TinyIntClamped("@TestPercent", testPercent));
            },
            static reader =>
            {
                var status = ReadStatus(reader);
                if (status != DatasetDbStatus.Done)
                {
                    return new CreateProjectRecord(status, null, null);
                }

                return new CreateProjectRecord(
                    status,
                    ValidId(Required(reader, "ProjectId", static (r, i) => r.GetInt32(i))),
                    ValidKey(Required(reader, "StorageKey", static (r, i) => r.GetGuid(i))));
            },
            RowMode.Required,
            cancellationToken);
    }

    public Task<DatasetDbStatus> UpdateProjectAsync(byte[] sessionToken, int projectId, string name, string? description, CancellationToken cancellationToken)
    {
        var tokenParameter = Token(sessionToken);
        ArgumentNullException.ThrowIfNull(name);

        return RunStatusAsync<DatasetDbStatus>(
            UpdateProjectProcedure,
            p =>
            {
                p.Add(tokenParameter);
                p.Add(Int("@ProjectId", projectId));
                p.Add(NVarChar("@Name", ProjectNameParameterLength, name));
                p.Add(NVarChar("@Description", DescriptionParameterLength, description));
            },
            cancellationToken);
    }

    public async Task<DatasetDbStatus> SetProjectArchivedAsync(byte[] sessionToken, int projectId, bool isArchived, CancellationToken cancellationToken)
    {
        var tokenParameter = Token(sessionToken);
        var status = await RunStatusAsync<DatasetDbStatus>(
            SetProjectArchivedProcedure,
            p =>
            {
                p.Add(tokenParameter);
                p.Add(Int("@ProjectId", projectId));
                p.Add(Bit("@IsArchived", isArchived));
            },
            cancellationToken).ConfigureAwait(false);

        // Archiving is the one change allowed on an archived project: the contract never returns 6 here.
        if (status == DatasetDbStatus.Archived)
        {
            var violation = new InvalidDataException("Status 6 is not allowed here.");
            throw new DataAccessException(FailureMessage(SetProjectArchivedProcedure, violation), violation);
        }

        return status;
    }

    public Task<DatasetDbStatus> SetProjectRoiAsync(byte[] sessionToken, int projectId, RegionOfInterest? roi, CancellationToken cancellationToken)
    {
        var tokenParameter = Token(sessionToken);
        return RunStatusAsync<DatasetDbStatus>(
            SetProjectRoiProcedure,
            p =>
            {
                p.Add(tokenParameter);
                p.Add(Int("@ProjectId", projectId));
                p.Add(NullableInt("@RoiX", roi?.X));
                p.Add(NullableInt("@RoiY", roi?.Y));
                p.Add(NullableInt("@RoiWidth", roi?.Width));
                p.Add(NullableInt("@RoiHeight", roi?.Height));
            },
            cancellationToken);
    }

    public Task<DefectTypeListRecord> ListDefectTypesAsync(byte[] sessionToken, int projectId, CancellationToken cancellationToken)
    {
        var tokenParameter = Token(sessionToken);
        return RunReaderAsync(
            ListDefectTypesProcedure,
            p =>
            {
                p.Add(tokenParameter);
                p.Add(Int("@ProjectId", projectId));
            },
            static async (reader, ct) =>
            {
                var status = await ReadListStatusAsync(reader, ct).ConfigureAwait(false);
                if (status != DatasetDbStatus.Done)
                {
                    return new DefectTypeListRecord(status, []);
                }

                var defectTypeId = reader.GetOrdinal("DefectTypeId");
                var projectIdColumn = reader.GetOrdinal("ProjectId");
                var classIndex = reader.GetOrdinal("ClassIndex");
                var name = reader.GetOrdinal("Name");
                var isActive = reader.GetOrdinal("IsActive");

                var types = new List<DefectType>();
                while (await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    types.Add(new DefectType(
                        ValidId(reader.GetInt32(defectTypeId)),
                        ValidId(reader.GetInt32(projectIdColumn)),
                        ValidClassIndex(reader.GetByte(classIndex)),
                        ValidName(reader.GetString(name), DatasetRules.DefectTypeNameMaxLength),
                        reader.GetBoolean(isActive)));
                }

                return new DefectTypeListRecord(status, types);
            },
            cancellationToken);
    }

    public Task<AddDefectTypeRecord> AddDefectTypeAsync(byte[] sessionToken, int projectId, string name, CancellationToken cancellationToken)
    {
        var tokenParameter = Token(sessionToken);
        ArgumentNullException.ThrowIfNull(name);

        return RunAsync(
            AddDefectTypeProcedure,
            p =>
            {
                p.Add(tokenParameter);
                p.Add(Int("@ProjectId", projectId));
                p.Add(NVarChar("@Name", DefectTypeNameParameterLength, name));
            },
            static reader =>
            {
                var status = ReadStatus(reader);
                if (status != DatasetDbStatus.Done)
                {
                    return new AddDefectTypeRecord(status, null, null);
                }

                return new AddDefectTypeRecord(
                    status,
                    ValidId(Required(reader, "DefectTypeId", static (r, i) => r.GetInt32(i))),
                    ValidClassIndex(Required(reader, "ClassIndex", static (r, i) => r.GetByte(i))));
            },
            RowMode.Required,
            cancellationToken);
    }

    public Task<DatasetDbStatus> UpdateDefectTypeAsync(byte[] sessionToken, int defectTypeId, string name, bool isActive, CancellationToken cancellationToken)
    {
        var tokenParameter = Token(sessionToken);
        ArgumentNullException.ThrowIfNull(name);

        return RunStatusAsync<DatasetDbStatus>(
            UpdateDefectTypeProcedure,
            p =>
            {
                p.Add(tokenParameter);
                p.Add(Int("@DefectTypeId", defectTypeId));
                p.Add(NVarChar("@Name", DefectTypeNameParameterLength, name));
                p.Add(Bit("@IsActive", isActive));
            },
            cancellationToken);
    }

    public Task<ImagePageRecord> ListImagesAsync(byte[] sessionToken, int projectId, long afterImageId, int pageSize, CancellationToken cancellationToken)
    {
        var tokenParameter = Token(sessionToken);
        return RunReaderAsync(
            ListImagesProcedure,
            p =>
            {
                p.Add(tokenParameter);
                p.Add(Int("@ProjectId", projectId));
                p.Add(BigInt("@AfterImageId", afterImageId));
                p.Add(Int("@PageSize", pageSize));
            },
            async (reader, ct) =>
            {
                var status = await ReadListStatusAsync(reader, ct).ConfigureAwait(false);
                if (status != DatasetDbStatus.Done)
                {
                    return new ImagePageRecord(status, []);
                }

                var imageId = reader.GetOrdinal("ImageId");
                var projectIdColumn = reader.GetOrdinal("ProjectId");
                var fileKey = reader.GetOrdinal("FileKey");
                var format = reader.GetOrdinal("Format");
                var originalName = reader.GetOrdinal("OriginalName");
                var label = reader.GetOrdinal("Label");
                var source = reader.GetOrdinal("Source");
                var split = reader.GetOrdinal("Split");
                var sha256 = reader.GetOrdinal("Sha256");
                var perceptualHash = reader.GetOrdinal("PerceptualHash");
                var groupKey = reader.GetOrdinal("GroupKey");
                var width = reader.GetOrdinal("Width");
                var height = reader.GetOrdinal("Height");
                var createdAt = reader.GetOrdinal("CreatedAt");
                var maskKey = reader.GetOrdinal("MaskKey");
                var defectPixels = reader.GetOrdinal("DefectPixels");

                var images = new List<DatasetImage>();
                var previousId = afterImageId;
                while (await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    var id = reader.GetInt64(imageId);

                    // Keyset paging relies on strictly increasing ids above the requested one.
                    if (id <= previousId || images.Count >= pageSize)
                    {
                        throw new InvalidDataException("The image page is not in the requested order or range.");
                    }

                    previousId = id;

                    var rowProjectId = reader.GetInt32(projectIdColumn);
                    if (rowProjectId != projectId)
                    {
                        throw new InvalidDataException("An image of another project was returned.");
                    }

                    var imageWidth = reader.GetInt32(width);
                    var imageHeight = reader.GetInt32(height);
                    if (!DatasetRules.IsValidImageSize(imageWidth, imageHeight))
                    {
                        throw new InvalidDataException("Image size is out of range.");
                    }

                    var hasMask = !reader.IsDBNull(maskKey);
                    if (hasMask == reader.IsDBNull(defectPixels))
                    {
                        throw new InvalidDataException("MaskKey and DefectPixels must be both set or both null.");
                    }

                    images.Add(new DatasetImage(
                        id,
                        rowProjectId,
                        ValidKey(reader.GetGuid(fileKey)),
                        ParseFormat(reader.GetString(format)),
                        ValidOriginalName(reader.GetString(originalName)),
                        ParseLabel(reader.GetString(label)),
                        ParseSource(reader.GetString(source)),
                        ParseSplit(reader.GetString(split)),
                        Sha256Hex(reader.GetFieldValue<byte[]>(sha256)),
                        unchecked((ulong)reader.GetInt64(perceptualHash)),
                        ValidKey(reader.GetGuid(groupKey)),
                        imageWidth,
                        imageHeight,
                        Utc(reader.GetDateTime(createdAt)),
                        hasMask ? ValidKey(reader.GetGuid(maskKey)) : null,
                        hasMask ? ValidDefectPixels(reader.GetInt32(defectPixels)) : 0));
                }

                return new ImagePageRecord(status, images);
            },
            cancellationToken);
    }

    public Task<AddImageRecord> AddImageAsync(byte[] sessionToken, NewImageRow image, CancellationToken cancellationToken)
    {
        var tokenParameter = Token(sessionToken);
        ArgumentNullException.ThrowIfNull(image);
        ArgumentNullException.ThrowIfNull(image.OriginalName);
        var format = FormatToDatabase(image.Format);
        var label = LabelToDatabase(image.Label);
        var source = SourceToDatabase(image.Source);
        var split = SplitToDatabase(image.Split);
        var sha256 = Sha256Parameter("@Sha256", image.Sha256);

        return RunAsync(
            AddImageProcedure,
            p =>
            {
                p.Add(tokenParameter);
                p.Add(Int("@ProjectId", image.ProjectId));
                p.Add(UniqueIdentifier("@FileKey", image.FileKey));
                p.Add(VarChar("@Format", FormatParameterLength, format));
                p.Add(NVarChar("@OriginalName", OriginalNameParameterLength, image.OriginalName));
                p.Add(VarChar("@Label", LabelParameterLength, label));
                p.Add(VarChar("@Source", SourceParameterLength, source));
                p.Add(VarChar("@Split", SplitParameterLength, split));
                p.Add(sha256);
                p.Add(BigInt("@PerceptualHash", unchecked((long)image.PerceptualHash)));
                p.Add(UniqueIdentifier("@GroupKey", image.GroupKey));
                p.Add(Int("@Width", image.Width));
                p.Add(Int("@Height", image.Height));
                p.Add(BigInt("@FileSize", image.FileSize));
            },
            static reader =>
            {
                var status = ReadStatus(reader);
                return status != DatasetDbStatus.Done
                    ? new AddImageRecord(status, null)
                    : new AddImageRecord(status, ValidImageId(Required(reader, "ImageId", static (r, i) => r.GetInt64(i))));
            },
            RowMode.Required,
            cancellationToken);
    }

    public Task<MaskChangeRecord> SetImageLabelAsync(byte[] sessionToken, long imageId, ImageLabel label, CancellationToken cancellationToken)
    {
        var tokenParameter = Token(sessionToken);
        var labelText = LabelToDatabase(label);

        return RunAsync(
            SetImageLabelProcedure,
            p =>
            {
                p.Add(tokenParameter);
                p.Add(BigInt("@ImageId", imageId));
                p.Add(VarChar("@Label", LabelParameterLength, labelText));
            },
            ReadMaskChange,
            RowMode.Required,
            cancellationToken);
    }

    public Task<DeleteImageRecord> DeleteImageAsync(byte[] sessionToken, long imageId, CancellationToken cancellationToken)
    {
        var tokenParameter = Token(sessionToken);
        return RunAsync(
            DeleteImageProcedure,
            p =>
            {
                p.Add(tokenParameter);
                p.Add(BigInt("@ImageId", imageId));
            },
            static reader =>
            {
                var status = ReadStatus(reader);
                if (status != DatasetDbStatus.Done)
                {
                    return new DeleteImageRecord(status, null, null, null, null);
                }

                return new DeleteImageRecord(
                    status,
                    ValidKey(Required(reader, "StorageKey", static (r, i) => r.GetGuid(i))),
                    ValidKey(Required(reader, "FileKey", static (r, i) => r.GetGuid(i))),
                    ParseFormat(Required(reader, "Format", static (r, i) => r.GetString(i))),
                    OptionalKey(reader, "MaskKey"));
            },
            RowMode.Required,
            cancellationToken);
    }

    public Task<MaskChangeRecord> SaveAnnotationAsync(byte[] sessionToken, long imageId, Guid maskKey, byte[] maskSha256, int defectPixels, CancellationToken cancellationToken)
    {
        var tokenParameter = Token(sessionToken);
        var shaParameter = Sha256Parameter("@MaskSha256", maskSha256);

        return RunAsync(
            SaveAnnotationProcedure,
            p =>
            {
                p.Add(tokenParameter);
                p.Add(BigInt("@ImageId", imageId));
                p.Add(UniqueIdentifier("@MaskKey", maskKey));
                p.Add(shaParameter);
                p.Add(Int("@DefectPixels", defectPixels));
            },
            ReadMaskChange,
            RowMode.Required,
            cancellationToken);
    }

    public Task<MaskChangeRecord> DeleteAnnotationAsync(byte[] sessionToken, long imageId, CancellationToken cancellationToken)
    {
        var tokenParameter = Token(sessionToken);
        return RunAsync(
            DeleteAnnotationProcedure,
            p =>
            {
                p.Add(tokenParameter);
                p.Add(BigInt("@ImageId", imageId));
            },
            ReadMaskChange,
            RowMode.Required,
            cancellationToken);
    }

    // ----- Reading -----

    private static DatasetDbStatus ReadStatus(SqlDataReader reader) =>
        ToEnum<DatasetDbStatus>(Required(reader, "Status", static (r, i) => r.GetByte(i)));

    /// <summary>The status row of a list procedure; for Done, also moves to the result set with the rows.</summary>
    private static async Task<DatasetDbStatus> ReadListStatusAsync(SqlDataReader reader, CancellationToken cancellationToken)
    {
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            throw new InvalidDataException("The procedure returned no row.");
        }

        var status = ReadStatus(reader);
        if (status == DatasetDbStatus.Done && !await reader.NextResultAsync(cancellationToken).ConfigureAwait(false))
        {
            throw new InvalidDataException("The list is missing.");
        }

        return status;
    }

    private static MaskChangeRecord ReadMaskChange(SqlDataReader reader)
    {
        var status = ReadStatus(reader);
        return new MaskChangeRecord(status, status == DatasetDbStatus.Done ? OptionalKey(reader, "MaskKey") : null);
    }

    private static Guid? OptionalKey(SqlDataReader reader, string column)
    {
        var ordinal = reader.GetOrdinal(column);
        return reader.IsDBNull(ordinal) ? null : ValidKey(reader.GetGuid(ordinal));
    }

    private static RegionOfInterest? ReadRoi(SqlDataReader reader, int x, int y, int width, int height)
    {
        var nulls = (reader.IsDBNull(x) ? 1 : 0) + (reader.IsDBNull(y) ? 1 : 0) + (reader.IsDBNull(width) ? 1 : 0) + (reader.IsDBNull(height) ? 1 : 0);
        if (nulls == 4)
        {
            return null;
        }

        if (nulls != 0)
        {
            throw new InvalidDataException("The region of interest must have all four values or none.");
        }

        var roi = new RegionOfInterest(reader.GetInt32(x), reader.GetInt32(y), reader.GetInt32(width), reader.GetInt32(height));
        return DatasetRules.IsValid(roi) ? roi : throw new InvalidDataException("The region of interest is out of range.");
    }

    private static int ValidId(int value) =>
        value > 0 ? value : throw new InvalidDataException("An identifier is out of range.");

    private static long ValidImageId(long value) =>
        value > 0 ? value : throw new InvalidDataException("An image identifier is out of range.");

    private static Guid ValidKey(Guid value) =>
        value != Guid.Empty ? value : throw new InvalidDataException("A storage key is empty.");

    private static int ValidCount(int value, int max = int.MaxValue) =>
        value >= 0 && value <= max ? value : throw new InvalidDataException("A count is out of range.");

    private static int ValidTestPercent(byte value) =>
        DatasetRules.IsValidTestPercent(value) ? value : throw new InvalidDataException("TestPercent is out of range.");

    private static QualityThresholds ValidThresholds(QualityThresholds value) =>
        DatasetRules.IsValid(value) ? value : throw new InvalidDataException("The quality thresholds are out of range.");

    private static byte ValidClassIndex(byte value) =>
        value >= 1 ? value : throw new InvalidDataException("ClassIndex is out of range.");

    private static int ValidDefectPixels(int value) =>
        value is >= 1 and <= MaxDefectPixels ? value : throw new InvalidDataException("DefectPixels is out of range.");

    private static string ValidName(string value, int maxLength) =>
        value.Length > 0 && value.Length <= maxLength ? value : throw new InvalidDataException("A name is out of range.");

    private static string ValidOriginalName(string value) => ValidName(value, DatasetRules.OriginalNameMaxLength);

    private static string Sha256Hex(byte[] value) =>
        value.Length == Sha256Length ? Convert.ToHexString(value) : throw new InvalidDataException("Sha256 has the wrong length.");

    // ----- Text values: exact, ordinal (docs/dataset.md, "Valori text") -----

    private static ImageFormat ParseFormat(string value) => value switch
    {
        "jpg" => ImageFormat.Jpeg,
        "png" => ImageFormat.Png,
        "bmp" => ImageFormat.Bmp,
        "webp" => ImageFormat.Webp,
        _ => throw new InvalidDataException("Unknown image format in the database."),
    };

    private static ImageLabel ParseLabel(string value) => value switch
    {
        "ok" => ImageLabel.Ok,
        "defect" => ImageLabel.Defect,
        _ => throw new InvalidDataException("Unknown label in the database."),
    };

    private static ImageSource ParseSource(string value) => value switch
    {
        "file" => ImageSource.File,
        "camera" => ImageSource.Camera,
        "feedback" => ImageSource.Feedback,
        _ => throw new InvalidDataException("Unknown image source in the database."),
    };

    private static DatasetSplit ParseSplit(string value) => value switch
    {
        "train" => DatasetSplit.Train,
        "test" => DatasetSplit.Test,
        _ => throw new InvalidDataException("Unknown split in the database."),
    };

    private static string FormatToDatabase(ImageFormat value) => value switch
    {
        ImageFormat.Jpeg => "jpg",
        ImageFormat.Png => "png",
        ImageFormat.Bmp => "bmp",
        ImageFormat.Webp => "webp",
        _ => throw new ArgumentOutOfRangeException(nameof(value), value, "Unknown image format."),
    };

    private static string LabelToDatabase(ImageLabel value) => value switch
    {
        ImageLabel.Ok => "ok",
        ImageLabel.Defect => "defect",
        _ => throw new ArgumentOutOfRangeException(nameof(value), value, "Unknown label."),
    };

    private static string SourceToDatabase(ImageSource value) => value switch
    {
        ImageSource.File => "file",
        ImageSource.Camera => "camera",
        ImageSource.Feedback => "feedback",
        _ => throw new ArgumentOutOfRangeException(nameof(value), value, "Unknown image source."),
    };

    private static string SplitToDatabase(DatasetSplit value) => value switch
    {
        DatasetSplit.Train => "train",
        DatasetSplit.Test => "test",
        _ => throw new ArgumentOutOfRangeException(nameof(value), value, "Unknown split."),
    };

    // ----- Parameters -----

    private static SqlParameter Bit(string name, bool value) => new(name, SqlDbType.Bit) { Value = value };

    private static SqlParameter BigInt(string name, long value) => new(name, SqlDbType.BigInt) { Value = value };

    private static SqlParameter NullableInt(string name, int? value) =>
        new(name, SqlDbType.Int) { Value = (object?)value ?? DBNull.Value };

    private static SqlParameter UniqueIdentifier(string name, Guid value) => new(name, SqlDbType.UniqueIdentifier) { Value = value };

    /// <summary>
    /// A tinyint parameter; a value outside 0-255 is sent as 0 or 255 rather than thrown on, so the
    /// procedure answers it with InvalidInput like any other value outside the rules.
    /// </summary>
    private static SqlParameter TinyIntClamped(string name, int value) =>
        new(name, SqlDbType.TinyInt) { Value = (byte)Math.Clamp(value, byte.MinValue, byte.MaxValue) };

    private static SqlParameter Sha256Parameter(string name, byte[] value)
    {
        ArgumentNullException.ThrowIfNull(value, name);

        // A binary(32) parameter would silently pad a shorter value with zeros.
        if (value.Length != Sha256Length)
        {
            throw new ArgumentException("A SHA-256 value must be 32 bytes.", name);
        }

        return new SqlParameter(name, SqlDbType.Binary, Sha256Length) { Value = value };
    }
}
