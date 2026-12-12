using Licenta.Core.Training;

namespace Licenta.Core.Dataset;

/// <summary>What an image shows, as decided by the person who added it.</summary>
public enum ImageLabel
{
    Ok,
    Defect,
}

/// <summary>Where an image came from.</summary>
public enum ImageSource
{
    File,
    Camera,

    /// <summary>Confirmed by an operator during inspection (step 8). Always in the training part.</summary>
    Feedback,
}

/// <summary>
/// The part of the dataset an image belongs to. Decided once, when the image is added, and
/// never changed: the test part must stay out of training for the measured accuracy to mean
/// anything.
/// </summary>
public enum DatasetSplit
{
    Train,
    Test,
}

/// <summary>The file formats accepted at import, detected from the content and never from the file name.</summary>
public enum ImageFormat
{
    Jpeg,
    Png,
    Bmp,
    Webp,
}

/// <summary>
/// The part of every image a project works with, in ten-thousandths of the image width and
/// height, so it does not depend on the resolution. Rules: <see cref="DatasetRules.IsValid(RegionOfInterest)"/>.
/// </summary>
public readonly record struct RegionOfInterest(int X, int Y, int Width, int Height)
{
    /// <summary>The whole side of the image, in the unit of this type.</summary>
    public const int Full = 10_000;
}

/// <summary>How many images a project has, by kind.</summary>
public sealed record ProjectCounts(int Images, int Ok, int Defect, int Test, int Annotated);

/// <summary>
/// What a project asks of its dataset before training (docs/evaluare-dataset.md). Rules:
/// <see cref="DatasetRules.IsValid(QualityThresholds)"/>.
/// </summary>
/// <param name="MinOkImages">How many OK pictures the project needs.</param>
/// <param name="MinImagesPerDefectType">How many pictures must show each active defect type.</param>
/// <param name="TargetAccuracyPermille">The accuracy the project aims for, in thousandths (990 is 99.0%).</param>
public sealed record QualityThresholds(int MinOkImages, int MinImagesPerDefectType, int TargetAccuracyPermille)
{
    public static QualityThresholds Default { get; } = new(100, 30, 990);

    /// <summary>
    /// Size of the test part the target needs: the smallest number of pictures for which the
    /// lower bound of the exact 95% interval of the accuracy reaches the target when every one
    /// of them is judged right. 368 for 99%. It is the very number the Training page uses to
    /// say "the test set is too small for the target" (<see cref="TrainingMetrics.MinTestImagesForTarget"/>),
    /// so the dataset evaluation and the model report cannot disagree. A target outside
    /// 0.1%–99.9% is not valid; it is read as the nearest end so that this never throws.
    /// </summary>
    public int MinTestImages => TrainingMetrics.MinTestImagesForTarget(Math.Clamp(TargetAccuracyPermille, 1, 999));
}

/// <summary>One project: a product, line or station with its own dataset and models.</summary>
public sealed record ProjectInfo(
    int ProjectId,
    string Name,
    string? Description,
    bool IsArchived,
    Guid StorageKey,
    int TestPercent,
    RegionOfInterest? Roi,
    DateTime CreatedAtUtc,
    ProjectCounts Counts)
{
    public QualityThresholds Thresholds { get; init; } = QualityThresholds.Default;
}

/// <summary>
/// A kind of defect defined by the user. <see cref="ClassIndex"/> is the value its pixels have
/// in a mask (1–255; 0 is background); it is assigned once and never reused.
/// </summary>
public sealed record DefectType(int DefectTypeId, int ProjectId, byte ClassIndex, string Name, bool IsActive);

/// <summary>One image of a dataset. <see cref="MaskKey"/> is null while nothing is marked on it.</summary>
public sealed record DatasetImage(
    long ImageId,
    int ProjectId,
    Guid FileKey,
    ImageFormat Format,
    string OriginalName,
    ImageLabel Label,
    ImageSource Source,
    DatasetSplit Split,
    string Sha256,
    ulong PerceptualHash,
    Guid GroupKey,
    int Width,
    int Height,
    DateTime CreatedAtUtc,
    Guid? MaskKey,
    int DefectPixels);

/// <summary>
/// The limits and formats shared by the client and the database (docs/dataset.md). The
/// database checks every one of them again.
/// </summary>
public static class DatasetRules
{
    public const int ProjectNameMaxLength = 100;
    public const int ProjectDescriptionMaxLength = 500;
    public const int DefectTypeNameMaxLength = 60;
    public const int MaxDefectTypesPerProject = 32;
    public const int OriginalNameMaxLength = 150;

    public const int DefaultTestPercent = 20;
    public const int MinTestPercent = 5;
    public const int MaxTestPercent = 50;

    /// <summary>Smallest width or height of a region of interest: 5% of the image side.</summary>
    public const int MinRoiSide = 500;

    public const int MinImageSide = 16;
    public const int MaxImageSide = 12_000;

    /// <summary>
    /// Bounds the memory one import uses: four bytes per pixel when decoded (160 MB at the
    /// limit), about a third more for the scaled-down copies used to shrink the picture, plus what
    /// the decoder itself needs (the most for a progressive JPEG). Images are processed one at a time.
    /// </summary>
    public const long MaxImagePixels = 40_000_000;

    public const long MaxImageFileBytes = 50L * 1024 * 1024;

    /// <summary>Side of the square working copy every model and every mask uses.</summary>
    public const int WorkSize = 512;

    public const int ImagePageSize = 500;

    public const int MinOkImagesLowest = 10;
    public const int MinImagesPerDefectTypeLowest = 5;

    /// <summary>Upper bound of both image-count thresholds.</summary>
    public const int ThresholdImagesHighest = 100_000;

    public const int MinTargetAccuracyPermille = 900;
    public const int MaxTargetAccuracyPermille = 999;

    /// <summary>The trimmed name when it is acceptable, otherwise null.</summary>
    public static string? NormalizeName(string? value, int maxLength)
    {
        if (value is null)
        {
            return null;
        }

        var trimmed = value.Trim();
        return trimmed.Length is > 0 && trimmed.Length <= maxLength && !HasControlCharacters(trimmed) ? trimmed : null;
    }

    /// <summary>
    /// The trimmed description, null for an empty one. <paramref name="valid"/> is false when the
    /// text is too long or contains control characters.
    /// </summary>
    public static string? NormalizeDescription(string? value, out bool valid)
    {
        var trimmed = value?.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            valid = true;
            return null;
        }

        valid = trimmed.Length <= ProjectDescriptionMaxLength && !HasControlCharacters(trimmed);
        return valid ? trimmed : null;
    }

    public static bool IsValidTestPercent(int value) => value is >= MinTestPercent and <= MaxTestPercent;

    public static bool IsValid(RegionOfInterest roi) =>
        roi.X >= 0
        && roi.Y >= 0
        && roi.Width >= MinRoiSide
        && roi.Height >= MinRoiSide
        && roi.X <= RegionOfInterest.Full - roi.Width
        && roi.Y <= RegionOfInterest.Full - roi.Height;

    public static bool IsValid(QualityThresholds thresholds) =>
        thresholds is not null
        && thresholds.MinOkImages is >= MinOkImagesLowest and <= ThresholdImagesHighest
        && thresholds.MinImagesPerDefectType is >= MinImagesPerDefectTypeLowest and <= ThresholdImagesHighest
        && thresholds.TargetAccuracyPermille is >= MinTargetAccuracyPermille and <= MaxTargetAccuracyPermille;

    public static bool IsValidImageSize(int width, int height) =>
        width is >= MinImageSide and <= MaxImageSide
        && height is >= MinImageSide and <= MaxImageSide
        && (long)width * height <= MaxImagePixels;

    private static bool HasControlCharacters(string value)
    {
        foreach (var c in value)
        {
            if (char.IsControl(c))
            {
                return true;
            }
        }

        return false;
    }
}
