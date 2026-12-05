using System.Buffers;
using System.Text.Json;
using Licenta.Core.Auth;
using Licenta.Core.Data;
using Licenta.Core.Dataset;
using Licenta.Core.Evaluation;
using Licenta.Core.Logging;
using Licenta.Core.Ml;
using Licenta.Core.Storage;
using Microsoft.Extensions.Logging;

namespace Licenta.Core.Training;

/// <summary>
/// Trains the models of a project end to end (docs/antrenare.md, "Partea C#"): reads a
/// consistent state of the dataset, has the database record the run (it checks the training
/// gate itself), runs the <c>training</c> job, checks its report and the files it wrote, and
/// records the model. A run that does not end with a model is closed in the database and its
/// output folder is deleted.
/// </summary>
/// <remarks>
/// <para>
/// The session token is copied from <see cref="SessionContext"/> right before each database call
/// and zeroed right after: a training lasts long, and unlocking the screen meanwhile replaces the
/// token. Signing out leaves no token: the run then stays <c>running</c> in the database and is
/// shown as interrupted until the next start closes it.
/// </para>
/// <para>
/// <see cref="TrainAsync"/> resumes on the caller's context (no <c>ConfigureAwait(false)</c> on
/// its path), like the dataset evaluation, so progress reaches the page on the UI thread; what is
/// heavy (building the parameters, reading the report, hashing the files, deleting folders) runs
/// on the thread pool.
/// </para>
/// </remarks>
internal sealed class TrainingService : ITrainingService
{
    private readonly ITrainingRepository _training;
    private readonly IDatasetRepository _dataset;
    private readonly IEvaluationRepository _evaluations;
    private readonly IMlClient _ml;
    private readonly IProjectStore _store;
    private readonly SessionContext _session;
    private readonly TimeProvider _time;
    private readonly ILogger<TrainingService> _logger;

    public TrainingService(
        ITrainingRepository training,
        IDatasetRepository dataset,
        IEvaluationRepository evaluations,
        IMlClient ml,
        IProjectStore store,
        SessionContext session,
        TimeProvider time,
        ILogger<TrainingService> logger)
    {
        _training = training ?? throw new ArgumentNullException(nameof(training));
        _dataset = dataset ?? throw new ArgumentNullException(nameof(dataset));
        _evaluations = evaluations ?? throw new ArgumentNullException(nameof(evaluations));
        _ml = ml ?? throw new ArgumentNullException(nameof(ml));
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _session = session ?? throw new ArgumentNullException(nameof(session));
        _time = time ?? throw new ArgumentNullException(nameof(time));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<TrainingRunResult> TrainAsync(int projectId, TrainingSettings settings, IProgress<TrainingProgress>? progress = null, Func<CancellationToken, Task<bool>>? renewSession = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (!TrainingRules.IsValid(settings))
        {
            return Ended(TrainingStatus.InvalidSettings);
        }

        // 1. A consistent state of the dataset (stamp, project, types, images, stamp again).
        if (DatasetCalls.CopyAdminSession(_session, _logger, nameof(TrainAsync)) is not { } reader)
        {
            return Ended(TrainingStatus.NotAuthorized);
        }

        var started = _time.GetTimestamp();
        var userId = reader.User.UserId;
        progress?.Report(new TrainingProgress(TrainingStage.Preparing, 0, null));
        SnapshotStatus readStatus;
        DatasetSnapshot? snapshot;
        try
        {
            (readStatus, snapshot) = await DatasetSnapshotReader.ReadAsync(_dataset, _evaluations, reader.Token, projectId, TrainingRules.MaxImages, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return Ended(TrainingStatus.Cancelled);
        }
        finally
        {
            SessionContext.Zero(reader.Token);
        }

        if (snapshot is null)
        {
            if (readStatus == SnapshotStatus.DatasetChanged)
            {
                _logger.TrainingNotStarted(projectId, "the dataset kept changing while it was read");
            }

            return Ended(readStatus switch
            {
                SnapshotStatus.NotAuthorized => TrainingStatus.NotAuthorized,
                SnapshotStatus.NotFound => TrainingStatus.NotFound,
                SnapshotStatus.Archived => TrainingStatus.Archived,
                SnapshotStatus.TooManyImages => TrainingStatus.TooManyImages,
                SnapshotStatus.DatasetChanged => TrainingStatus.DatasetChanged,
                _ => TrainingStatus.Failed,
            });
        }

        // The job refuses a request without images or defect types before it exists.
        if (snapshot.Images.Count == 0 || snapshot.DefectTypes.Count is 0 or > TrainingRules.MaxDefectTypes)
        {
            _logger.TrainingNotStarted(projectId, "no images or no defect types");
            return Ended(TrainingStatus.NotEnoughData);
        }

        if (cancellationToken.IsCancellationRequested)
        {
            return Ended(TrainingStatus.Cancelled);
        }

        // 2. The database records the run; it checks the training gate and counts the images itself.
        var storageKey = snapshot.Project.StorageKey;
        var modelKey = NewModelKey();
        if (Token(nameof(ITrainingRepository.StartTrainingRunAsync)) is not { } startToken)
        {
            return Ended(TrainingStatus.NotAuthorized);
        }

        StartTrainingRecord start;
        try
        {
            // Not cancellable: a start abandoned half-way could leave a run nobody knows the id of.
            start = await _training.StartTrainingRunAsync(
                startToken,
                new NewTrainingRun(projectId, snapshot.Stamp, modelKey, settings.Seed, settings.MaxMissRatePermille),
                new byte[32],   // CONTRACT STUB: a random lease token, renewed while the job runs
                CancellationToken.None);
        }
        finally
        {
            SessionContext.Zero(startToken);
        }

        switch (start.Status)
        {
            case DatasetDbStatus.Done:
                break;
            case DatasetDbStatus.Conflict:
                _logger.TrainingNotStarted(projectId, "the training gate is closed");
                return Ended(TrainingStatus.GateClosed);
            case DatasetDbStatus.Unauthorized:
                return Ended(TrainingStatus.NotAuthorized);
            case DatasetDbStatus.NotFound:
                return Ended(TrainingStatus.NotFound);
            case DatasetDbStatus.Archived:
                return Ended(TrainingStatus.Archived);
            default:
                _logger.DatasetRejectedValidatedInput(nameof(ITrainingRepository.StartTrainingRunAsync), start.Status.ToString());
                return Ended(TrainingStatus.Failed);
        }

        if (start.TrainingRunId is not { } runId || start.Counts is not { } counted)
        {
            throw new DataAccessException(
                "Database call app.usp_TrainingRuns_Start returned a result that does not match the contract.",
                new InvalidDataException("The run id or the counts are missing."));
        }

        var run = new RunContext(runId, projectId, storageKey, modelKey, started);
        _logger.TrainingStarted(runId, projectId, userId, settings.Seed, settings.MaxMissRatePermille, snapshot.Images.Count);
        progress?.Report(new TrainingProgress(TrainingStage.Preparing, 0, runId));

        // 3. Folders of runs this start closed as abandoned belong to nobody any more.
        await DeleteFoldersAsync(storageKey, start.AbandonedModelKeys);

        // So do folders no row answers for: a run closed as failed while its job was still
        // writing, or an application that stopped between a database call and the deletion.
        await SweepModelFoldersAsync(projectId, storageKey, modelKey);

        var expected = Count(snapshot.Images);
        if (counted != expected)
        {
            // The images the database counted are not the ones that would be sent.
            await CloseAsync(run, TrainingRunDbState.Failed, TrainingErrorCodes.DatasetMismatch);
            return Ended(TrainingStatus.DatasetChanged);
        }

        // 4. The job.
        MlJob job;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();

            // Several megabytes of JSON for a large project: built off the caller's thread.
            using var parameters = await Task.Run(() => BuildParameters(snapshot, settings, modelKey), cancellationToken);
            progress?.Report(new TrainingProgress(TrainingStage.StartingServer, 0, runId));
            job = await _ml.RunJobAsync(
                MlApi.TrainingJob,
                parameters.RootElement,
                progress is null ? null : new JobProgress(progress, runId),
                cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await CloseAsync(run, TrainingRunDbState.Cancelled, null);
            return Ended(TrainingStatus.Cancelled);
        }
        catch (MlServerException)
        {
            await CloseAsync(run, TrainingRunDbState.Failed, TrainingErrorCodes.ServerUnavailable);
            throw;
        }

        switch (job.State)
        {
            case MlJobState.Succeeded:
                break;
            case MlJobState.Cancelled:
                await CloseAsync(run, TrainingRunDbState.Cancelled, null);
                return Ended(TrainingStatus.Cancelled);
            default:
                var code = TrainingErrorCodes.FromJob(job.Error?.Code);
                await CloseAsync(run, TrainingRunDbState.Failed, code);
                return Ended(TrainingErrorCodes.ToStatus(code));
        }

        // 5. The result: the report read strictly, matched with what was sent, the files checked on disk.
        progress?.Report(new TrainingProgress(TrainingStage.Saving, 1, runId));
        var checkedResult = await Task.Run(() => ReadReport(job.Result, snapshot, settings), CancellationToken.None);
        if (checkedResult is not { } accepted)
        {
            _logger.TrainingResultRejected(runId, "the report does not match the contract or the dataset that was sent");
            await CloseAsync(run, TrainingRunDbState.Failed, TrainingErrorCodes.ResultRejected);
            return Ended(TrainingStatus.ResultRejected);
        }

        bool filesMatch;
        try
        {
            filesMatch = await Task.Run(() => FilesMatchAsync(run, accepted.Report.Models, cancellationToken), cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await CloseAsync(run, TrainingRunDbState.Cancelled, null);
            return Ended(TrainingStatus.Cancelled);
        }

        if (!filesMatch)
        {
            await CloseAsync(run, TrainingRunDbState.Failed, TrainingErrorCodes.ResultRejected);
            return Ended(TrainingStatus.ResultRejected);
        }

        return await CompleteAsync(run, accepted.Report, accepted.Text);
    }

    public async Task<TrainingRunListResult> ListRunsAsync(int projectId, CancellationToken cancellationToken = default)
    {
        if (Token(nameof(ListRunsAsync)) is not { } token)
        {
            return new TrainingRunListResult(DatasetStatus.NotAuthorized, []);
        }

        try
        {
            var record = await _training.ListTrainingRunsAsync(token, projectId, cancellationToken).ConfigureAwait(false);
            var status = DatasetCalls.ToStatus(record.Status);
            if (status != DatasetStatus.Done)
            {
                return new TrainingRunListResult(status, []);
            }

            var runs = new List<TrainingRunSummary>(record.Runs.Count);
            foreach (var row in record.Runs)
            {
                runs.Add(ToSummary(row));
            }

            return new TrainingRunListResult(DatasetStatus.Done, runs);
        }
        finally
        {
            SessionContext.Zero(token);
        }
    }

    public async Task<TrainingModelListResult> ListModelsAsync(int projectId, CancellationToken cancellationToken = default)
    {
        if (Token(nameof(ListModelsAsync)) is not { } token)
        {
            return new TrainingModelListResult(DatasetStatus.NotAuthorized, []);
        }

        try
        {
            var record = await _training.ListModelsAsync(token, projectId, cancellationToken).ConfigureAwait(false);
            var status = DatasetCalls.ToStatus(record.Status);
            if (status != DatasetStatus.Done)
            {
                return new TrainingModelListResult(status, []);
            }

            var models = new List<TrainingModelSummary>(record.Models.Count);
            foreach (var row in record.Models)
            {
                models.Add(ToSummary(row));
            }

            return new TrainingModelListResult(DatasetStatus.Done, models);
        }
        finally
        {
            SessionContext.Zero(token);
        }
    }

    public async Task<TrainingModelDetailResult> GetModelAsync(long modelId, CancellationToken cancellationToken = default)
    {
        if (Token(nameof(GetModelAsync)) is not { } token)
        {
            return new TrainingModelDetailResult(DatasetStatus.NotAuthorized, null, null);
        }

        try
        {
            var record = await _training.GetModelAsync(token, modelId, cancellationToken).ConfigureAwait(false);
            var status = DatasetCalls.ToStatus(record.Status);
            if (status != DatasetStatus.Done)
            {
                return new TrainingModelDetailResult(status, null, null);
            }

            if (record.Model is not { } row)
            {
                throw new DataAccessException(
                    "Database call app.usp_Models_Get returned a result that does not match the contract.",
                    new InvalidDataException("The model row is missing."));
            }

            var model = ToSummary(row);

            // Stored text is input like any other; a report that disagrees with the row is not shown either.
            var report = TrainingReportJson.TryParse(record.Report);
            if (report is not null && !SameMatrix(report.Test, model.Metrics))
            {
                report = null;
            }

            if (report is null)
            {
                _logger.TrainingStoredReportInvalid(modelId);
            }

            return new TrainingModelDetailResult(DatasetStatus.Done, model, report);
        }
        finally
        {
            SessionContext.Zero(token);
        }
    }

    public async Task<DatasetStatus> SetChampionAsync(int projectId, long modelId, CancellationToken cancellationToken = default)
    {
        if (DatasetCalls.CopyAdminSession(_session, _logger, nameof(SetChampionAsync)) is not { } current)
        {
            return DatasetStatus.NotAuthorized;
        }

        SetChampionRecord record;
        try
        {
            // Not cancellable once sent: the answer carries the folders to delete and says
            // whether the champion changed.
            cancellationToken.ThrowIfCancellationRequested();
            record = await _training.SetChampionAsync(current.Token, modelId, CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            SessionContext.Zero(current.Token);
        }

        var status = DatasetCalls.ToStatus(record.Status);
        if (status != DatasetStatus.Done)
        {
            if (status == DatasetStatus.InvalidInput)
            {
                _logger.DatasetRejectedValidatedInput(nameof(SetChampionAsync), status.ToString());
            }

            return status;
        }

        _logger.ModelMadeChampion(modelId, projectId, current.User.UserId);
        if (record.RemovedModelKeys.Count > 0)
        {
            // The champion has changed whatever happens here: a folder that cannot be found or
            // deleted now only takes up space until the next training of the project.
            try
            {
                if (await FindStorageKeyAsync(projectId).ConfigureAwait(false) is { } storageKey)
                {
                    await DeleteFoldersAsync(storageKey, record.RemovedModelKeys).ConfigureAwait(false);
                }
            }
            catch (DataAccessException ex)
            {
                _logger.ModelFoldersNotSwept(projectId, "the project could not be read", ex);
            }
        }

        return DatasetStatus.Done;
    }

    /// <summary>
    /// The parameters of the job (docs/api.md, "Tipul training"). Paths are built here from keys,
    /// never read from the database, so they cannot leave the project folder.
    /// </summary>
    internal static JsonDocument BuildParameters(DatasetSnapshot snapshot, TrainingSettings settings, Guid modelKey) =>
        BuildParameters(snapshot, settings, modelKey, TrainingRules.Folds, TrainingRules.MaxEpochs);

    /// <summary>
    /// The same with the number of folds and of epochs chosen by the caller: the application
    /// always sends its own two constants; a test of the real job uses small ones to stay short.
    /// </summary>
    internal static JsonDocument BuildParameters(DatasetSnapshot snapshot, TrainingSettings settings, Guid modelKey, int folds, int maxEpochs)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(settings);

        var project = snapshot.Project;
        var buffer = new ArrayBufferWriter<byte>(Math.Max(4096, snapshot.Images.Count * 256));
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteNumber("seed", settings.Seed);
            writer.WriteNumber("max_miss_rate_permille", settings.MaxMissRatePermille);
            writer.WriteNumber("folds", folds);
            writer.WriteNumber("max_epochs", maxEpochs);
            writer.WriteString("output_dir", ProjectPaths.ModelFolder(project.StorageKey, modelKey));

            writer.WriteStartArray("defect_types");
            foreach (var type in snapshot.DefectTypes)
            {
                writer.WriteStartObject();
                writer.WriteNumber("class_index", type.ClassIndex);
                writer.WriteBoolean("active", type.IsActive);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();

            // Near-duplicate groups as small numbers, as for the evaluation: the key itself never
            // leaves the application. The server keeps a group in one fold.
            var groups = new Dictionary<Guid, int>();

            writer.WriteStartArray("images");
            foreach (var image in snapshot.Images)
            {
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

                writer.WriteNumber("group", group);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        return JsonDocument.Parse(buffer.WrittenMemory);
    }

    /// <summary>The image counts the database records for a run, computed from the images that are sent.</summary>
    internal static TrainingSetCounts Count(IReadOnlyList<DatasetImage> images)
    {
        int trainOk = 0, trainDefect = 0, testOk = 0, testDefect = 0;
        foreach (var image in images)
        {
            var test = image.Split == DatasetSplit.Test;
            if (image.Label == ImageLabel.Defect)
            {
                if (test)
                {
                    testDefect++;
                }
                else
                {
                    trainDefect++;
                }
            }
            else if (test)
            {
                testOk++;
            }
            else
            {
                trainOk++;
            }
        }

        return new TrainingSetCounts(trainOk, trainDefect, testOk, testDefect);
    }

    /// <summary>
    /// The report, when it follows the contract and describes exactly the job that was asked for:
    /// the same seed, folds and miss rate, the same images and defect types. Also the text to
    /// store; null when either is not acceptable.
    /// </summary>
    internal static (TrainingReport Report, string Text)? ReadReport(JsonElement? result, DatasetSnapshot snapshot, TrainingSettings settings)
    {
        if (result is not { ValueKind: JsonValueKind.Object } element || TrainingReportJson.TryParse(element) is not { } report)
        {
            return null;
        }

        var counts = Count(snapshot.Images);
        var annotated = 0;
        foreach (var image in snapshot.Images)
        {
            if (image is { Label: ImageLabel.Defect, Split: DatasetSplit.Train, MaskKey: not null })
            {
                annotated++;
            }
        }

        var activeTypes = snapshot.DefectTypes.Where(t => t.IsActive).Select(t => (int)t.ClassIndex).Order();
        var dataset = report.Dataset;
        var matches = report.Seed == settings.Seed
            && report.Validation.Folds == TrainingRules.Folds
            && report.Validation.MaxMissRatePermille == settings.MaxMissRatePermille
            && report.Models.SegformerEpochs <= TrainingRules.MaxEpochs
            && report.Models.UnetppEpochs <= TrainingRules.MaxEpochs
            && dataset.TrainOk == counts.TrainOk
            && dataset.TrainDefect == counts.TrainDefect
            && dataset.TestOk == counts.TestOk
            && dataset.TestDefect == counts.TestDefect
            && dataset.TrainDefectAnnotated == annotated
            && dataset.DefectTypes.Select(t => t.ClassIndex).SequenceEqual(activeTypes)
            && dataset.DefectTypes.Select(t => (t.ClassIndex, t.Test)).SequenceEqual(report.Test.DefectTypes.Select(t => (t.ClassIndex, t.Images)))
            && AreTestImages(report.Test.FalseNegativeIds, snapshot.Images, ImageLabel.Defect)
            && AreTestImages(report.Test.FalsePositiveIds, snapshot.Images, ImageLabel.Ok);
        if (!matches)
        {
            return null;
        }

        return TrainingReportJson.StoredText(report) is { } text ? (report, text) : null;
    }

    /// <summary>True when every id is an image of the fixed test set that carries the given label.</summary>
    private static bool AreTestImages(IReadOnlyList<long> ids, IReadOnlyList<DatasetImage> images, ImageLabel label)
    {
        if (ids.Count == 0)
        {
            return true;
        }

        var allowed = new HashSet<long>();
        foreach (var image in images)
        {
            if (image.Split == DatasetSplit.Test && image.Label == label)
            {
                allowed.Add(image.ImageId);
            }
        }

        foreach (var id in ids)
        {
            if (!allowed.Contains(id))
            {
                return false;
            }
        }

        return true;
    }

    private static TrainingRunResult Ended(TrainingStatus status) => new(status, null, null, null, null);

    private static Guid NewModelKey()
    {
        // The database refuses the zero key; a random one is never zero in practice, but checked.
        var key = Guid.NewGuid();
        while (key == Guid.Empty)
        {
            key = Guid.NewGuid();
        }

        return key;
    }

    private static string Hex(byte[] bytes) => Convert.ToHexStringLower(bytes);

    private static byte[] FromHex(string hex) => Convert.FromHexString(hex);

    private static bool SameMatrix(TrainingTestResult test, TestMetrics metrics) =>
        test.TruePositives == metrics.TruePositives
        && test.FalseNegatives == metrics.FalseNegatives
        && test.FalsePositives == metrics.FalsePositives
        && test.TrueNegatives == metrics.TrueNegatives;

    private static DataAccessException ContractViolation(string detail) => new(
        "A database call returned a result that does not match the contract.",
        new InvalidDataException(detail));

    private static TrainingModelSummary ToSummary(ModelRow row)
    {
        if (row.TruePositives < 0 || row.FalseNegatives < 0 || row.FalsePositives < 0 || row.TrueNegatives < 0
            || row.TruePositives + row.FalseNegatives != row.TestDefectCount
            || row.FalsePositives + row.TrueNegatives != row.TestOkCount
            || row.AurocPermyriad is < 0 or > 10_000)
        {
            throw ContractViolation("The numbers of a model do not add up.");
        }

        return new TrainingModelSummary(
            row.ModelId,
            row.Version,
            row.State switch
            {
                ModelDbState.Champion => ModelState.Champion,
                ModelDbState.Challenger => ModelState.Challenger,
                ModelDbState.Archived => ModelState.Archived,
                _ => throw ContractViolation("Unexpected model state."),
            },
            row.TrainingRunId,
            row.CreatedAtUtc,
            row.CreatedBy,
            TrainingMetrics.FromConfusion(row.TruePositives, row.FalseNegatives, row.FalsePositives, row.TrueNegatives),
            row.AurocPermyriad,
            row.EngineVersion,
            row.DatasetIsCurrent);
    }

    private static TrainingRunSummary ToSummary(TrainingRunRow row) => new(
        row.TrainingRunId,
        row.State switch
        {
            TrainingRunDbState.Running => TrainingRunState.Running,
            TrainingRunDbState.Succeeded => TrainingRunState.Succeeded,
            TrainingRunDbState.Failed => TrainingRunState.Failed,
            TrainingRunDbState.Cancelled => TrainingRunState.Cancelled,
            TrainingRunDbState.Abandoned => TrainingRunState.Abandoned,
            _ => throw ContractViolation("Unexpected run state."),
        },
        row.StartedAtUtc,
        row.FinishedAtUtc,
        row.StartedBy,
        row.EvaluationVerdict switch
        {
            EvaluationDbVerdict.Red => EvaluationVerdict.Red,
            EvaluationDbVerdict.Yellow => EvaluationVerdict.Yellow,
            EvaluationDbVerdict.Green => EvaluationVerdict.Green,
            _ => throw ContractViolation("Unexpected verdict."),
        },
        row.EvaluationWarningCount,
        row.Seed,
        row.MaxMissRatePermille,
        row.Counts.TrainOk,
        row.Counts.TrainDefect,
        row.Counts.TestOk,
        row.Counts.TestDefect,
        row.DurationMs,
        row.ErrorCode,
        row.ModelId,
        row.ModelVersion);

    /// <summary>A copy of the session token, read now; the caller zeroes it. Null when no administrator is signed in.</summary>
    private byte[]? Token(string operation) => DatasetCalls.CopyAdminSession(_session, _logger, operation)?.Token;

    private int ElapsedMs(long started) => (int)Math.Min(int.MaxValue, _time.GetElapsedTime(started).TotalMilliseconds);

    /// <summary>Recomputes SHA-256 and size of the four files on disk and compares them with the report.</summary>
    private async Task<bool> FilesMatchAsync(RunContext run, TrainingModelFiles files, CancellationToken cancellationToken)
    {
        foreach (var file in files.All)
        {
            FileDigest digest;
            try
            {
                digest = await _store.HashAsync(
                    ProjectPaths.ModelFile(run.StorageKey, run.ModelKey, file.FileName),
                    ProjectPaths.MaxModelFileBytes,
                    cancellationToken).ConfigureAwait(false);
            }
            catch (StorageException ex)
            {
                _logger.DatasetStorageFailed(nameof(FilesMatchAsync), ex);
                _logger.TrainingResultRejected(run.TrainingRunId, "a model file could not be read");
                return false;
            }

            var sha = Hex(digest.Sha256);
            if (digest.Size != file.Size || !string.Equals(sha, file.Sha256, StringComparison.Ordinal))
            {
                _logger.TrainingFileMismatch(run.TrainingRunId, file.FileName, file.Sha256, file.Size, sha, digest.Size);
                return false;
            }
        }

        return true;
    }

    /// <summary>6–7. Records the model; on a refusal the files belong to nothing and are deleted.</summary>
    private async Task<TrainingRunResult> CompleteAsync(RunContext run, TrainingReport report, string text)
    {
        var test = report.Test;
        var models = report.Models;
        var completed = new CompletedTraining(
            run.TrainingRunId,
            test.TruePositives,
            test.FalseNegatives,
            test.FalsePositives,
            test.TrueNegatives,
            (int)Math.Round(test.Auroc * 10_000, MidpointRounding.AwayFromZero),
            new ModelFileRecord(FromHex(models.Patchcore.Sha256), models.Patchcore.Size),
            new ModelFileRecord(FromHex(models.Segformer.Sha256), models.Segformer.Size),
            new ModelFileRecord(FromHex(models.Unetpp.Sha256), models.Unetpp.Size),
            new ModelFileRecord(FromHex(models.Meta.Sha256), models.Meta.Size),
            ElapsedMs(run.Started),
            report.EngineVersion,
            text);

        if (Token(nameof(ITrainingRepository.CompleteTrainingRunAsync)) is not { } token)
        {
            // Signed out meanwhile: nothing can be recorded, so nothing refers to the files.
            _logger.TrainingRunNotClosed(run.TrainingRunId, "signed out", null);
            await DeleteFolderAsync(run.StorageKey, run.ModelKey);
            return Ended(TrainingStatus.NotAuthorized);
        }

        CompleteTrainingRecord record;
        try
        {
            // Not cancellable: once sent, its outcome must be known.
            record = await _training.CompleteTrainingRunAsync(token, completed, CancellationToken.None);
        }
        catch (DataAccessException ex)
        {
            // It may have been recorded before the connection failed: the files may belong to a model.
            _logger.TrainingCompleteUnknown(run.TrainingRunId, ex);
            throw;
        }
        finally
        {
            SessionContext.Zero(token);
        }

        switch (record.Status)
        {
            case DatasetDbStatus.Done when record is { ModelId: { } modelId, Version: { } version, State: { } state }:
                var modelState = state switch
                {
                    ModelDbState.Champion => ModelState.Champion,
                    ModelDbState.Challenger => ModelState.Challenger,
                    _ => ModelState.Archived,
                };
                _logger.TrainingCompleted(run.TrainingRunId, run.ProjectId, modelId, version, modelState, test.TruePositives, test.FalseNegatives, test.FalsePositives, test.TrueNegatives);
                await DeleteFoldersAsync(run.StorageKey, record.RemovedModelKeys);
                return new TrainingRunResult(TrainingStatus.Done, modelId, version, modelState, report);
            case DatasetDbStatus.Done:
                throw new DataAccessException(
                    "Database call app.usp_TrainingRuns_Complete returned a result that does not match the contract.",
                    new InvalidDataException("The model is missing."));
            case DatasetDbStatus.Unauthorized:
                _logger.TrainingRunNotClosed(run.TrainingRunId, "not authorized", null);
                await DeleteFolderAsync(run.StorageKey, run.ModelKey);
                return Ended(TrainingStatus.NotAuthorized);
            case DatasetDbStatus.NotFound:
                await DeleteFolderAsync(run.StorageKey, run.ModelKey);
                return Ended(TrainingStatus.NotFound);
            case DatasetDbStatus.Archived:
                _logger.TrainingRunNotClosed(run.TrainingRunId, "the project was archived", null);
                await DeleteFolderAsync(run.StorageKey, run.ModelKey);
                return Ended(TrainingStatus.Archived);
            case DatasetDbStatus.Conflict:
                // Another start closed this run as abandoned meanwhile.
                _logger.TrainingEnded(run.TrainingRunId, run.ProjectId, "abandoned", null);
                await DeleteFolderAsync(run.StorageKey, run.ModelKey);
                return Ended(TrainingStatus.Failed);
            default:
                _logger.DatasetRejectedValidatedInput(nameof(ITrainingRepository.CompleteTrainingRunAsync), record.Status.ToString());
                await CloseAsync(run, TrainingRunDbState.Failed, TrainingErrorCodes.ResultRejected);
                return Ended(TrainingStatus.ResultRejected);
        }
    }

    /// <summary>
    /// 6. Closes a run without a model and deletes its output folder. Not cancellable, and it never
    /// throws: a run that cannot be closed stays running and the next start closes it.
    /// </summary>
    private async Task CloseAsync(RunContext run, TrainingRunDbState state, string? errorCode)
    {
        var stateName = state == TrainingRunDbState.Cancelled ? "cancelled" : "failed";
        _logger.TrainingEnded(run.TrainingRunId, run.ProjectId, stateName, errorCode);
        if (Token(nameof(ITrainingRepository.FinishTrainingRunAsync)) is not { } token)
        {
            _logger.TrainingRunNotClosed(run.TrainingRunId, "signed out", null);
        }
        else
        {
            try
            {
                var status = await _training.FinishTrainingRunAsync(token, run.TrainingRunId, state, errorCode, ElapsedMs(run.Started), CancellationToken.None);
                if (status != DatasetDbStatus.Done)
                {
                    _logger.TrainingRunNotClosed(run.TrainingRunId, "status " + status, null);
                }
            }
            catch (DataAccessException ex)
            {
                _logger.TrainingRunNotClosed(run.TrainingRunId, "database error", ex);
            }
            finally
            {
                SessionContext.Zero(token);
            }
        }

        await DeleteFolderAsync(run.StorageKey, run.ModelKey);
    }

    private Task DeleteFolderAsync(Guid storageKey, Guid modelKey) => DeleteFoldersAsync(storageKey, [modelKey]);

    /// <summary>
    /// Deletes the model folders of a project that belong neither to a model in the database nor
    /// to the run just started. Called right after a start: the start closed every other running
    /// run of the project, so no folder that exists now can still become a model. The folders are
    /// listed first and the models read after: a folder created later is never judged, and one
    /// whose model is recorded meanwhile is found among the models. Never throws; when either
    /// list cannot be read nothing is deleted.
    /// </summary>
    private async Task SweepModelFoldersAsync(int projectId, Guid storageKey, Guid currentKey)
    {
        List<Guid> candidates;
        try
        {
            candidates = await Task.Run(() => _store.ListModelFolders(storageKey).Where(key => key != currentKey).ToList());
        }
        catch (StorageException ex)
        {
            _logger.ModelFoldersNotSwept(projectId, "the folder could not be read", ex);
            return;
        }

        if (candidates.Count == 0)
        {
            // The usual case: nothing to ask the database about.
            return;
        }

        if (Token(nameof(SweepModelFoldersAsync)) is not { } token)
        {
            return;
        }

        ModelListRecord models;
        try
        {
            models = await _training.ListModelsAsync(token, projectId, CancellationToken.None);
        }
        catch (DataAccessException ex)
        {
            _logger.ModelFoldersNotSwept(projectId, "the models could not be listed", ex);
            return;
        }
        finally
        {
            SessionContext.Zero(token);
        }

        if (models.Status != DatasetDbStatus.Done)
        {
            _logger.ModelFoldersNotSwept(projectId, models.Status.ToString(), null);
            return;
        }

        var keep = new HashSet<Guid>();
        foreach (var model in models.Models)
        {
            keep.Add(model.ModelKey);
        }

        await Task.Run(() =>
        {
            foreach (var key in candidates)
            {
                if (keep.Contains(key))
                {
                    continue;
                }

                try
                {
                    _store.DeleteModelFolder(storageKey, key);
                    _logger.OrphanModelFolderDeleted(key, projectId);
                }
                catch (StorageException ex)
                {
                    _logger.ModelFolderNotDeleted(key, ex);
                }
            }
        });
    }

    /// <summary>Deletes model folders on the thread pool; a folder that cannot be deleted is only logged.</summary>
    private Task DeleteFoldersAsync(Guid storageKey, IReadOnlyList<Guid> modelKeys)
    {
        if (modelKeys.Count == 0)
        {
            return Task.CompletedTask;
        }

        return Task.Run(() =>
        {
            foreach (var key in modelKeys)
            {
                try
                {
                    _store.DeleteModelFolder(storageKey, key);
                }
                catch (StorageException ex)
                {
                    _logger.ModelFolderNotDeleted(key, ex);
                }
            }
        });
    }

    private async Task<Guid?> FindStorageKeyAsync(int projectId)
    {
        if (Token(nameof(FindStorageKeyAsync)) is not { } token)
        {
            return null;
        }

        try
        {
            var projects = await _dataset.ListProjectsAsync(token, includeArchived: true, CancellationToken.None).ConfigureAwait(false);
            if (projects.Status == DatasetDbStatus.Done)
            {
                foreach (var project in projects.Projects)
                {
                    if (project.ProjectId == projectId)
                    {
                        return project.StorageKey;
                    }
                }
            }

            return null;
        }
        finally
        {
            SessionContext.Zero(token);
        }
    }

    private sealed record RunContext(long TrainingRunId, int ProjectId, Guid StorageKey, Guid ModelKey, long Started);

    /// <summary>Turns what the job reports into the stages the interface knows.</summary>
    private sealed class JobProgress(IProgress<TrainingProgress> target, long runId) : IProgress<MlJob>
    {
        private TrainingStage _stage = TrainingStage.StartingServer;

        public void Report(MlJob value)
        {
            if (value.IsFinished)
            {
                return;
            }

            _stage = value.Stage switch
            {
                MlApi.StageReadingImages => TrainingStage.ReadingImages,
                MlApi.StageLoadingModels => TrainingStage.LoadingModels,
                MlApi.StagePatchcoreFolds => TrainingStage.PatchcoreFolds,
                MlApi.StageSegformerFolds => TrainingStage.SegformerFolds,
                MlApi.StageUnetppFolds => TrainingStage.UnetppFolds,
                MlApi.StageMetaModel => TrainingStage.MetaModel,
                MlApi.StagePatchcoreFinal => TrainingStage.PatchcoreFinal,
                MlApi.StageSegformerFinal => TrainingStage.SegformerFinal,
                MlApi.StageUnetppFinal => TrainingStage.UnetppFinal,
                MlApi.StageTesting => TrainingStage.Testing,
                MlApi.StageSaving => TrainingStage.SavingFiles,
                _ => _stage,
            };
            target.Report(new TrainingProgress(_stage, value.Progress, runId));
        }
    }
}
