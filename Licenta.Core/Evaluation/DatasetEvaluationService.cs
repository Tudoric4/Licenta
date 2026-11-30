using System.Buffers;
using System.Text.Json;
using Licenta.Core.Auth;
using Licenta.Core.Data;
using Licenta.Core.Dataset;
using Licenta.Core.Logging;
using Licenta.Core.Ml;
using Licenta.Core.Storage;
using Microsoft.Extensions.Logging;

namespace Licenta.Core.Evaluation;

/// <summary>
/// Runs a dataset evaluation end to end (docs/evaluare-dataset.md): reads a consistent picture
/// of the dataset from the database, has the ML server evaluate it, validates the report and
/// stores it together with the stamp of the dataset state it describes.
/// </summary>
/// <remarks>
/// <see cref="EvaluateAsync"/> deliberately resumes on the caller's context (no
/// <c>ConfigureAwait(false)</c> on its path), like <see cref="IMlClient.RunJobAsync"/>: progress
/// reaches a view-model on the UI thread without a hop through the thread pool.
/// </remarks>
internal sealed class DatasetEvaluationService : IDatasetEvaluationService
{
    /// <summary>How many times the dataset is read again when it changes while being read.</summary>
    internal const int MaxReadAttempts = 3;

    /// <summary>Image ids kept per finding when the full report would not fit the database column.</summary>
    private const int ReducedFindingImages = 20;

    private readonly IDatasetRepository _dataset;
    private readonly IEvaluationRepository _evaluations;
    private readonly IMlClient _ml;
    private readonly SessionContext _session;
    private readonly ILogger<DatasetEvaluationService> _logger;

    public DatasetEvaluationService(
        IDatasetRepository dataset,
        IEvaluationRepository evaluations,
        IMlClient ml,
        SessionContext session,
        ILogger<DatasetEvaluationService> logger)
    {
        _dataset = dataset ?? throw new ArgumentNullException(nameof(dataset));
        _evaluations = evaluations ?? throw new ArgumentNullException(nameof(evaluations));
        _ml = ml ?? throw new ArgumentNullException(nameof(ml));
        _session = session ?? throw new ArgumentNullException(nameof(session));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<EvaluationRunResult> EvaluateAsync(int projectId, IProgress<EvaluationProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        if (DatasetCalls.CopyAdminSession(_session, _logger, nameof(EvaluateAsync)) is not { } current)
        {
            return Ended(EvaluationStatus.NotAuthorized);
        }

        try
        {
            progress?.Report(new EvaluationProgress(EvaluationStage.Preparing, 0));
            var (status, snapshot) = await ReadDatasetAsync(current.Token, projectId, cancellationToken);
            if (snapshot is null)
            {
                return Ended(status);
            }

            // Several megabytes of JSON for a large project: built off the caller's thread.
            using var parameters = await Task.Run(() => BuildParameters(snapshot), cancellationToken);

            progress?.Report(new EvaluationProgress(EvaluationStage.StartingServer, 0));
            var job = await _ml.RunJobAsync(
                MlApi.DatasetEvaluationJob,
                parameters.RootElement,
                progress is null ? null : new JobProgress(progress),
                cancellationToken);

            if (job.State != MlJobState.Succeeded || job.Result is not { } result)
            {
                _logger.EvaluationJobNotSucceeded(projectId, job.State, job.Error?.Code);
                return Ended(EvaluationStatus.Failed);
            }

            if (EvaluationReportJson.TryParse(result) is not { } report || report.Summary.Images != snapshot.Images.Count)
            {
                _logger.EvaluationReportInvalid(projectId);
                throw new MlServerException(MlErrorKind.InvalidResponse);
            }

            progress?.Report(new EvaluationProgress(EvaluationStage.Saving, 1));
            if (StoredText(report) is not { } text)
            {
                _logger.EvaluationNotStored(projectId, "report too large");
                return Ended(EvaluationStatus.Failed);
            }

            var row = new NewEvaluationRow(
                projectId,
                snapshot.Stamp,
                report.Score,
                ToDb(report.Verdict),
                report.ErrorCount,
                report.WarningCount,
                (int)Math.Min(int.MaxValue, Math.Round(report.DurationSeconds * 1000)),
                report.EngineVersion,
                text);
            var saved = await _evaluations.SaveEvaluationAsync(current.Token, row, cancellationToken);
            switch (saved.Status)
            {
                case DatasetDbStatus.Done when saved.EvaluationId is { } evaluationId:
                    _logger.EvaluationStored(projectId, current.User.UserId, report.Score, report.Verdict, report.ErrorCount, report.WarningCount, snapshot.Images.Count);
                    return new EvaluationRunResult(EvaluationStatus.Done, report, evaluationId);
                case DatasetDbStatus.Done:
                    throw new DataAccessException(
                        "Database call app.usp_DatasetEvaluations_Save returned a result that does not match the contract.",
                        new InvalidDataException("The evaluation id is missing."));
                case DatasetDbStatus.Conflict:
                    _logger.EvaluationNotStored(projectId, "the dataset changed during the evaluation");
                    return Ended(EvaluationStatus.DatasetChanged);
                case DatasetDbStatus.Unauthorized:
                    return Ended(EvaluationStatus.NotAuthorized);
                case DatasetDbStatus.NotFound:
                    return Ended(EvaluationStatus.NotFound);
                case DatasetDbStatus.Archived:
                    return Ended(EvaluationStatus.Archived);
                default:
                    _logger.DatasetRejectedValidatedInput(nameof(EvaluateAsync), saved.Status.ToString());
                    return Ended(EvaluationStatus.Failed);
            }
        }
        finally
        {
            SessionContext.Zero(current.Token);
        }
    }

    public async Task<EvaluationHistoryResult> ListAsync(int projectId, CancellationToken cancellationToken = default)
    {
        if (DatasetCalls.CopyAdminSession(_session, _logger, nameof(ListAsync)) is not { } current)
        {
            return new EvaluationHistoryResult(DatasetStatus.NotAuthorized, []);
        }

        try
        {
            var record = await _evaluations.ListEvaluationsAsync(current.Token, projectId, cancellationToken).ConfigureAwait(false);
            var status = DatasetCalls.ToStatus(record.Status);
            if (status != DatasetStatus.Done)
            {
                return new EvaluationHistoryResult(status, []);
            }

            var items = new List<EvaluationHistoryItem>(record.Evaluations.Count);
            foreach (var row in record.Evaluations)
            {
                items.Add(ToItem(row));
            }

            return new EvaluationHistoryResult(DatasetStatus.Done, items);
        }
        finally
        {
            SessionContext.Zero(current.Token);
        }
    }

    public async Task<EvaluationDetailResult> GetAsync(long evaluationId, CancellationToken cancellationToken = default)
    {
        if (DatasetCalls.CopyAdminSession(_session, _logger, nameof(GetAsync)) is not { } current)
        {
            return new EvaluationDetailResult(DatasetStatus.NotAuthorized, null, null);
        }

        try
        {
            var record = await _evaluations.GetEvaluationAsync(current.Token, evaluationId, cancellationToken).ConfigureAwait(false);
            var status = DatasetCalls.ToStatus(record.Status);
            if (status != DatasetStatus.Done)
            {
                return new EvaluationDetailResult(status, null, null);
            }

            if (record.Evaluation is not { } row)
            {
                throw new DataAccessException(
                    "Database call app.usp_DatasetEvaluations_Get returned a result that does not match the contract.",
                    new InvalidDataException("The evaluation row is missing."));
            }

            // Stored text is input like any other: an older or damaged report is shown as "not readable".
            var report = EvaluationReportJson.TryParse(record.Report);
            if (report is null)
            {
                _logger.EvaluationStoredReportInvalid(evaluationId);
            }

            return new EvaluationDetailResult(DatasetStatus.Done, ToItem(row), report);
        }
        finally
        {
            SessionContext.Zero(current.Token);
        }
    }

    public async Task<DatasetStatus> SetThresholdsAsync(int projectId, QualityThresholds thresholds, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(thresholds);
        if (!DatasetRules.IsValid(thresholds))
        {
            return DatasetStatus.InvalidInput;
        }

        if (DatasetCalls.CopyAdminSession(_session, _logger, nameof(SetThresholdsAsync)) is not { } current)
        {
            return DatasetStatus.NotAuthorized;
        }

        try
        {
            var status = DatasetCalls.ToStatus(
                await _evaluations.SetProjectThresholdsAsync(current.Token, projectId, thresholds, cancellationToken).ConfigureAwait(false));
            if (status == DatasetStatus.Done)
            {
                _logger.ProjectChanged(projectId, "thresholds", current.User.UserId);
            }
            else if (status == DatasetStatus.InvalidInput)
            {
                _logger.DatasetRejectedValidatedInput(nameof(SetThresholdsAsync), status.ToString());
            }

            return status;
        }
        finally
        {
            SessionContext.Zero(current.Token);
        }
    }

    /// <summary>
    /// The job parameters of docs/api.md. Paths are built here from keys, never read from the
    /// database, so they cannot leave the project folder whatever the database returned.
    /// </summary>
    internal static JsonDocument BuildParameters(DatasetSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        var project = snapshot.Project;
        var buffer = new ArrayBufferWriter<byte>(Math.Max(4096, snapshot.Images.Count * 320));
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();

            writer.WriteStartObject("thresholds");
            writer.WriteNumber("min_ok_images", project.Thresholds.MinOkImages);
            writer.WriteNumber("min_images_per_defect_type", project.Thresholds.MinImagesPerDefectType);
            writer.WriteNumber("min_test_images", project.Thresholds.MinTestImages);
            writer.WriteNumber("target_permille", project.Thresholds.TargetAccuracyPermille);
            writer.WriteEndObject();

            writer.WriteStartArray("defect_types");
            foreach (var type in snapshot.DefectTypes)
            {
                writer.WriteStartObject();
                writer.WriteNumber("class_index", type.ClassIndex);
                writer.WriteBoolean("active", type.IsActive);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();

            // Near-duplicate groups as small numbers: the server only needs to know which
            // images belong together (it keeps a group in one fold of its cross-validation).
            var groups = new Dictionary<Guid, int>();

            writer.WriteStartArray("images");
            foreach (var image in snapshot.Images)
            {
                var layout = ImageProcessor.Layout(project.Roi, image.Width, image.Height);
                if (!groups.TryGetValue(image.GroupKey, out var group))
                {
                    group = groups.Count + 1;
                    groups.Add(image.GroupKey, group);
                }

                writer.WriteStartObject();
                writer.WriteNumber("id", image.ImageId);
                writer.WriteString("path", ProjectPaths.Work(project.StorageKey, image.FileKey));
                writer.WriteString("label", image.Label == ImageLabel.Defect ? "defect" : "ok");
                writer.WriteString("split", image.Split == DatasetSplit.Test ? "test" : "train");
                if (image is { Label: ImageLabel.Defect, MaskKey: { } maskKey })
                {
                    writer.WriteString("mask_path", ProjectPaths.Mask(project.StorageKey, maskKey));
                }
                else
                {
                    writer.WriteNull("mask_path");
                }

                writer.WriteNumber("source_width", Math.Clamp(layout.SourceWidth, 1, DatasetRules.MaxImageSide));
                writer.WriteNumber("source_height", Math.Clamp(layout.SourceHeight, 1, DatasetRules.MaxImageSide));
                writer.WriteStartArray("content");
                writer.WriteNumberValue(layout.X);
                writer.WriteNumberValue(layout.Y);
                writer.WriteNumberValue(layout.Width);
                writer.WriteNumberValue(layout.Height);
                writer.WriteEndArray();
                writer.WriteNumber("group", group);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        return JsonDocument.Parse(buffer.WrittenMemory);
    }

    private static EvaluationRunResult Ended(EvaluationStatus status) => new(status, null, null);

    private static EvaluationDbVerdict ToDb(EvaluationVerdict verdict) => verdict switch
    {
        EvaluationVerdict.Red => EvaluationDbVerdict.Red,
        EvaluationVerdict.Yellow => EvaluationDbVerdict.Yellow,
        _ => EvaluationDbVerdict.Green,
    };

    private static EvaluationHistoryItem ToItem(EvaluationRow row) => new(
        row.EvaluationId,
        row.CreatedAtUtc,
        row.CreatedBy,
        row.Score,
        row.Verdict switch
        {
            EvaluationDbVerdict.Red => EvaluationVerdict.Red,
            EvaluationDbVerdict.Yellow => EvaluationVerdict.Yellow,
            EvaluationDbVerdict.Green => EvaluationVerdict.Green,
            _ => throw new DataAccessException(
                "A database call returned a result that does not match the contract.",
                new InvalidDataException("Unexpected verdict.")),
        },
        row.ErrorCount,
        row.WarningCount,
        row.ImageCount,
        row.OkCount,
        row.DefectCount,
        row.TestCount,
        row.DurationMs,
        row.IsCurrent);

    /// <summary>
    /// The report as stored. When the lists of images make it longer than the column allows,
    /// each finding keeps only its first few image ids (the counts stay right); null when even
    /// that does not fit.
    /// </summary>
    private static string? StoredText(EvaluationReport report)
    {
        var text = EvaluationReportJson.Serialize(report);
        if (text.Length <= EvaluationLimits.MaxReportLength)
        {
            return text;
        }

        var reduced = new List<EvaluationFinding>(report.Findings.Count);
        foreach (var finding in report.Findings)
        {
            reduced.Add(finding.ImageIds.Count > ReducedFindingImages
                ? finding with { ImageIds = [.. finding.ImageIds.Take(ReducedFindingImages)] }
                : finding);
        }

        text = EvaluationReportJson.Serialize(report with { Findings = reduced });
        return text.Length <= EvaluationLimits.MaxReportLength ? text : null;
    }

    private static EvaluationStatus ToEvaluationStatus(DatasetDbStatus status) => status switch
    {
        DatasetDbStatus.Unauthorized => EvaluationStatus.NotAuthorized,
        DatasetDbStatus.NotFound => EvaluationStatus.NotFound,
        DatasetDbStatus.Archived => EvaluationStatus.Archived,
        _ => EvaluationStatus.Failed,
    };

    /// <summary>
    /// Reads the project, its defect types and its images between two readings of the dataset
    /// stamp. Equal stamps mean nothing changed in between, so what was read is one state of the
    /// dataset and the stamp names it.
    /// </summary>
    private async Task<(EvaluationStatus Status, DatasetSnapshot? Snapshot)> ReadDatasetAsync(byte[] token, int projectId, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < MaxReadAttempts; attempt++)
        {
            var before = await _evaluations.GetDatasetStampAsync(token, projectId, cancellationToken);
            if (before.Status != DatasetDbStatus.Done)
            {
                return (ToEvaluationStatus(before.Status), null);
            }

            var projects = await _dataset.ListProjectsAsync(token, includeArchived: true, cancellationToken);
            if (projects.Status != DatasetDbStatus.Done)
            {
                return (ToEvaluationStatus(projects.Status), null);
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
                return (EvaluationStatus.NotFound, null);
            }

            if (project.IsArchived)
            {
                return (EvaluationStatus.Archived, null);
            }

            if (project.Counts.Images > EvaluationLimits.MaxImages)
            {
                return (EvaluationStatus.TooManyImages, null);
            }

            var types = await _dataset.ListDefectTypesAsync(token, projectId, cancellationToken);
            if (types.Status != DatasetDbStatus.Done)
            {
                return (ToEvaluationStatus(types.Status), null);
            }

            var images = new List<DatasetImage>(project.Counts.Images);
            long after = 0;
            while (true)
            {
                var page = await _dataset.ListImagesAsync(token, projectId, after, DatasetRules.ImagePageSize, cancellationToken);
                if (page.Status != DatasetDbStatus.Done)
                {
                    return (ToEvaluationStatus(page.Status), null);
                }

                images.AddRange(page.Images);
                if (images.Count > EvaluationLimits.MaxImages)
                {
                    return (EvaluationStatus.TooManyImages, null);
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

            var afterRead = await _evaluations.GetDatasetStampAsync(token, projectId, cancellationToken);
            if (afterRead.Status != DatasetDbStatus.Done)
            {
                return (ToEvaluationStatus(afterRead.Status), null);
            }

            if (before.Stamp is { Length: 32 } first && afterRead.Stamp is { Length: 32 } second)
            {
                if (first.AsSpan().SequenceEqual(second))
                {
                    return (EvaluationStatus.Done, new DatasetSnapshot(project, types.Types, images, first));
                }
            }
            else
            {
                throw new DataAccessException(
                    "Database call app.usp_DatasetEvaluations_GetStamp returned a result that does not match the contract.",
                    new InvalidDataException("The stamp is missing or has the wrong length."));
            }
        }

        _logger.EvaluationNotStored(projectId, "the dataset kept changing while it was read");
        return (EvaluationStatus.DatasetChanged, null);
    }

    /// <summary>Turns what the job reports into the stages the interface knows.</summary>
    private sealed class JobProgress(IProgress<EvaluationProgress> target) : IProgress<MlJob>
    {
        private EvaluationStage _stage = EvaluationStage.StartingServer;

        public void Report(MlJob value)
        {
            if (value.IsFinished)
            {
                return;
            }

            _stage = value.Stage switch
            {
                MlApi.StageReadingImages => EvaluationStage.ReadingImages,
                MlApi.StageChecking => EvaluationStage.Checking,
                MlApi.StageLoadingModel => EvaluationStage.LoadingModel,
                MlApi.StageExtractingFeatures => EvaluationStage.ExtractingFeatures,
                MlApi.StageCheckingDiversity => EvaluationStage.CheckingDiversity,
                MlApi.StageEstimating => EvaluationStage.Estimating,
                _ => _stage,
            };
            target.Report(new EvaluationProgress(_stage, value.Progress));
        }
    }
}

/// <summary>One consistent state of a project's dataset, and the stamp the database gives it.</summary>
internal sealed record DatasetSnapshot(ProjectInfo Project, IReadOnlyList<DefectType> DefectTypes, IReadOnlyList<DatasetImage> Images, byte[] Stamp);
