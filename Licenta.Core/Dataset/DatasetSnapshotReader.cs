using Licenta.Core.Data;

namespace Licenta.Core.Dataset;

/// <summary>One consistent state of a project's dataset, and the stamp the database gives it.</summary>
internal sealed record DatasetSnapshot(ProjectInfo Project, IReadOnlyList<DefectType> DefectTypes, IReadOnlyList<DatasetImage> Images, byte[] Stamp);

/// <summary>How reading a snapshot ended; everything but Done comes without one.</summary>
internal enum SnapshotStatus
{
    Done,
    NotAuthorized,
    NotFound,
    Archived,

    /// <summary>The project has more images than the caller accepts.</summary>
    TooManyImages,

    /// <summary>The dataset kept changing while it was read, every attempt.</summary>
    DatasetChanged,

    /// <summary>The database refused a call for another reason.</summary>
    Failed,
}

/// <summary>
/// Reads the project, its defect types and its images between two readings of the dataset stamp
/// (docs/evaluare-dataset.md). Equal stamps mean nothing changed in between, so what was read is
/// one state of the dataset and the stamp names it. Shared by the dataset evaluation and the
/// training: both send the ML server exactly the state the database will later compare with.
/// </summary>
internal static class DatasetSnapshotReader
{
    /// <summary>How many times the dataset is read again when it changes while being read.</summary>
    public const int MaxReadAttempts = 3;

    public static async Task<(SnapshotStatus Status, DatasetSnapshot? Snapshot)> ReadAsync(
        IDatasetRepository dataset,
        IEvaluationRepository evaluations,
        byte[] token,
        int projectId,
        int maxImages,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(dataset);
        ArgumentNullException.ThrowIfNull(evaluations);
        ArgumentNullException.ThrowIfNull(token);

        // Resumes on the caller's context like the services that use it (no ConfigureAwait(false)).
        for (var attempt = 0; attempt < MaxReadAttempts; attempt++)
        {
            var before = await evaluations.GetDatasetStampAsync(token, projectId, cancellationToken);
            if (before.Status != DatasetDbStatus.Done)
            {
                return (ToStatus(before.Status), null);
            }

            var projects = await dataset.ListProjectsAsync(token, includeArchived: true, cancellationToken);
            if (projects.Status != DatasetDbStatus.Done)
            {
                return (ToStatus(projects.Status), null);
            }

            ProjectInfo? project = null;
            foreach (var candidate in projects.Projects)
            {
                if (candidate.ProjectId == projectId)
                {
                    project = candidate;
                    break;
                }
            }

            if (project is null)
            {
                return (SnapshotStatus.NotFound, null);
            }

            if (project.IsArchived)
            {
                return (SnapshotStatus.Archived, null);
            }

            if (project.Counts.Images > maxImages)
            {
                return (SnapshotStatus.TooManyImages, null);
            }

            var types = await dataset.ListDefectTypesAsync(token, projectId, cancellationToken);
            if (types.Status != DatasetDbStatus.Done)
            {
                return (ToStatus(types.Status), null);
            }

            var images = new List<DatasetImage>(project.Counts.Images);
            long after = 0;
            while (true)
            {
                var page = await dataset.ListImagesAsync(token, projectId, after, DatasetRules.ImagePageSize, cancellationToken);
                if (page.Status != DatasetDbStatus.Done)
                {
                    return (ToStatus(page.Status), null);
                }

                images.AddRange(page.Images);
                if (images.Count > maxImages)
                {
                    return (SnapshotStatus.TooManyImages, null);
                }

                if (page.Images.Count < DatasetRules.ImagePageSize)
                {
                    break;
                }

                var last = page.Images[^1].ImageId;
                if (last <= after)
                {
                    throw new DataAccessException(
                        "Database call app.usp_Images_List returned a result that does not match the contract.",
                        new InvalidDataException("The page is not ordered by image id."));
                }

                after = last;
            }

            var afterRead = await evaluations.GetDatasetStampAsync(token, projectId, cancellationToken);
            if (afterRead.Status != DatasetDbStatus.Done)
            {
                return (ToStatus(afterRead.Status), null);
            }

            if (before.Stamp is { Length: 32 } first && afterRead.Stamp is { Length: 32 } second)
            {
                if (first.AsSpan().SequenceEqual(second))
                {
                    return (SnapshotStatus.Done, new DatasetSnapshot(project, types.Types, images, first));
                }
            }
            else
            {
                throw new DataAccessException(
                    "Database call app.usp_DatasetEvaluations_GetStamp returned a result that does not match the contract.",
                    new InvalidDataException("The stamp is missing or has the wrong length."));
            }
        }

        return (SnapshotStatus.DatasetChanged, null);
    }

    private static SnapshotStatus ToStatus(DatasetDbStatus status) => status switch
    {
        DatasetDbStatus.Unauthorized => SnapshotStatus.NotAuthorized,
        DatasetDbStatus.NotFound => SnapshotStatus.NotFound,
        DatasetDbStatus.Archived => SnapshotStatus.Archived,
        _ => SnapshotStatus.Failed,
    };
}
