using Licenta.Core.Dataset;

namespace Licenta.Tests.Dataset;

/// <summary>Plain data the dataset tests share.</summary>
internal static class TestData
{
    public static ProjectInfo Project(
        int id = 1,
        int testPercent = 20,
        RegionOfInterest? roi = null,
        bool archived = false,
        int images = 0,
        Guid? storageKey = null) =>
        new(
            id,
            "Project " + id,
            null,
            archived,
            storageKey ?? Guid.NewGuid(),
            testPercent,
            roi,
            DateTime.UtcNow,
            new ProjectCounts(images, 0, 0, 0, 0));

    public static DatasetImage Image(
        long id = 1,
        ImageLabel label = ImageLabel.Defect,
        DatasetSplit split = DatasetSplit.Train,
        Guid? maskKey = null,
        int defectPixels = 0,
        string name = "image.png",
        string? sha = null,
        ulong hash = 0,
        Guid? group = null,
        ImageSource source = ImageSource.File,
        Guid? fileKey = null,
        int projectId = 1) =>
        new(
            id,
            projectId,
            fileKey ?? Guid.NewGuid(),
            ImageFormat.Png,
            name,
            label,
            source,
            split,
            sha ?? Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(BitConverter.GetBytes(id))).ToLowerInvariant(),
            hash,
            group ?? Guid.NewGuid(),
            100,
            100,
            DateTime.UtcNow,
            maskKey,
            defectPixels);

    public static DefectType Type(int id, byte classIndex, string name = "Scratch", bool active = true, int projectId = 1) =>
        new(id, projectId, classIndex, name, active);
}

/// <summary>An <see cref="IProgress{T}"/> that records at once, on the calling thread, instead of posting to a context.</summary>
internal sealed class SyncProgress : IProgress<ImportProgress>
{
    public List<ImportProgress> Reports { get; } = [];

    public void Report(ImportProgress value) => Reports.Add(value);
}
