using System.Security.Cryptography;
using System.Text;
using Licenta.Core.Auth;
using Licenta.Core.Data;
using Licenta.Core.Dataset;
using Licenta.Core.Evaluation;
using Licenta.Core.Inspection;
using Licenta.Core.Logging;
using Licenta.Core.Ml;
using Licenta.Core.Storage;
using Licenta.Core.Training;
using Microsoft.Extensions.Logging;

namespace Licenta.Core.Retraining;

/// <summary>
/// Re-training from feedback (docs/feedback.md, "IRetrainingService"): the database records the
/// start and hands out the seed and the miss rate of the Champion's training; the dataset is
/// evaluated if it has to be; a Challenger is trained; the Champion is measured again on the
/// current fixed test set; and the database applies the promotion rule, in one transaction. Every
/// way out after a recorded start closes the re-training, so it never stays <c>running</c>
/// because of this application (unless the database cannot be reached).
/// </summary>
/// <remarks>
/// <see cref="RunAsync"/> resumes on the caller's context (no <c>ConfigureAwait(false)</c> on
/// its path), like the training, so progress reaches the page on the interface thread; what is
/// heavy (building the request, hashing the model files, reading the result, deleting folders)
/// runs on the thread pool. The session token is copied right before each database call and
/// zeroed right after.
/// </remarks>
internal sealed class RetrainingService : IRetrainingService
{
    /// <summary>The code of a re-training closed because the dataset evaluation is red.</summary>
    public const string ReasonEvaluationRed = "evaluation_red";

    /// <summary>The dataset evaluation could not be run or stored.</summary>
    public const string ReasonEvaluationFailed = "evaluation_failed";

    /// <summary>The Champion could not be measured (files, the job, its result).</summary>
    public const string ReasonChampionUnavailable = "champion_unavailable";

    /// <summary>Anything else: the ML server or the database could not be used, or an answer broke its contract.</summary>
    public const string ReasonInternal = "internal_error";

    /// <summary>Prefix of the code of a training that did not produce a Challenger: <c>training_</c> + its status in snake case.</summary>
    public const string ReasonTrainingPrefix = "training_";

    private readonly IFeedbackRepository _feedback;
    private readonly ITrainingRepository _models;
    private readonly IDatasetRepository _dataset;
    private readonly IEvaluationRepository _evaluations;
    private readonly ITrainingService _training;
    private readonly IDatasetEvaluationService _evaluation;
    private readonly IMlClient _ml;
    private readonly IProjectStore _store;
    private readonly SessionContext _session;
    private readonly InspectionActivity _inspection;
    private readonly ILogger<RetrainingService> _logger;

    public RetrainingService(
        IFeedbackRepository feedback,
        ITrainingRepository models,
        IDatasetRepository dataset,
        IEvaluationRepository evaluations,
        ITrainingService training,
        IDatasetEvaluationService evaluation,
        IMlClient ml,
        IProjectStore store,
        SessionContext session,
        InspectionActivity inspection,
        ILogger<RetrainingService> logger)
    {
        _feedback = feedback ?? throw new ArgumentNullException(nameof(feedback));
        _models = models ?? throw new ArgumentNullException(nameof(models));
        _dataset = dataset ?? throw new ArgumentNullException(nameof(dataset));
        _evaluations = evaluations ?? throw new ArgumentNullException(nameof(evaluations));
        _training = training ?? throw new ArgumentNullException(nameof(training));
        _evaluation = evaluation ?? throw new ArgumentNullException(nameof(evaluation));
        _ml = ml ?? throw new ArgumentNullException(nameof(ml));
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _session = session ?? throw new ArgumentNullException(nameof(session));
        _inspection = inspection ?? throw new ArgumentNullException(nameof(inspection));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<RetrainingQueueResult> ListQueueAsync(CancellationToken cancellationToken = default)
    {
        if (_session.CopySession() is not { } current)
        {
            _logger.FeedbackNotAuthorized(nameof(ListQueueAsync), null);
            return new RetrainingQueueResult(DatasetStatus.NotAuthorized, []);
        }

        try
        {
            var record = await _feedback.ListRetrainingQueueAsync(current.Token, cancellationToken).ConfigureAwait(false);
            var status = ToDatasetStatus(record.Status);
            if (status != DatasetStatus.Done)
            {
                return new RetrainingQueueResult(status, []);
            }

            var items = new List<RetrainingQueueItem>(record.Projects.Count);
            foreach (var row in record.Projects)
            {
                if (!RetrainingRules.IsValidThreshold(row.RetrainThreshold) || row.PendingCount < 0 || string.IsNullOrEmpty(row.Name))
                {
                    throw ContractViolation("A queue row breaks its rules.");
                }

                items.Add(new RetrainingQueueItem(row.ProjectId, row.Name, row.RetrainThreshold, row.PendingCount, row.IsDue));
            }

            return new RetrainingQueueResult(DatasetStatus.Done, items);
        }
        finally
        {
            SessionContext.Zero(current.Token);
        }
    }

    public async Task<DatasetStatus> SetThresholdAsync(int projectId, int threshold, CancellationToken cancellationToken = default)
    {
        if (!RetrainingRules.IsValidThreshold(threshold))
        {
            return DatasetStatus.InvalidInput;
        }

        if (DatasetCalls.CopyAdminSession(_session, _logger, nameof(SetThresholdAsync)) is not { } current)
        {
            return DatasetStatus.NotAuthorized;
        }

        try
        {
            var status = ToDatasetStatus(await _feedback.SetRetrainThresholdAsync(current.Token, projectId, threshold, cancellationToken).ConfigureAwait(false));
            if (status == DatasetStatus.Done)
            {
                _logger.RetrainingThresholdChanged(projectId, threshold, current.User.UserId);
            }
            else if (status == DatasetStatus.InvalidInput)
            {
                _logger.DatasetRejectedValidatedInput(nameof(SetThresholdAsync), status.ToString());
            }

            return status;
        }
        finally
        {
            SessionContext.Zero(current.Token);
        }
    }

    public async Task<RetrainingListResult> ListAsync(int projectId, CancellationToken cancellationToken = default)
    {
        if (DatasetCalls.CopyAdminSession(_session, _logger, nameof(ListAsync)) is not { } current)
        {
            return new RetrainingListResult(DatasetStatus.NotAuthorized, []);
        }

        try
        {
            var record = await _feedback.ListRetrainingsAsync(current.Token, projectId, cancellationToken).ConfigureAwait(false);
            var status = ToDatasetStatus(record.Status);
            if (status != DatasetStatus.Done)
            {
                return new RetrainingListResult(status, []);
            }

            var items = new List<RetrainingSummary>(record.Rows.Count);
            foreach (var row in record.Rows)
            {
                items.Add(ToSummary(row));
            }

            return new RetrainingListResult(DatasetStatus.Done, items);
        }
        finally
        {
            SessionContext.Zero(current.Token);
        }
    }

    public async Task<RetrainingResult> RunAsync(int projectId, RetrainingTrigger trigger, IProgress<RetrainingProgress>? progress = null, Func<CancellationToken, Task<bool>>? renewSession = null, CancellationToken cancellationToken = default)
    {
        if (!Enum.IsDefined(trigger))
        {
            throw new ArgumentOutOfRangeException(nameof(trigger), trigger, "Unknown trigger.");
        }

        // 1. The ML server would refuse the jobs, but only after the start was recorded and the
        // pending pictures were used; asked here, the refusal leaves nothing behind.
        if (_inspection.IsInspecting)
        {
            _logger.RetrainingNotStarted(projectId, "an inspection is running in this application");
            return Ended(RetrainingStatus.InspectionRunning);
        }

        if (cancellationToken.IsCancellationRequested)
        {
            return Ended(RetrainingStatus.Cancelled);
        }

        progress?.Report(new RetrainingProgress(RetrainingStage.Preparing, 0));

        // 2. The start.
        if (DatasetCalls.CopyAdminSession(_session, _logger, nameof(RunAsync)) is not { } starter)
        {
            return Ended(RetrainingStatus.NotAuthorized);
        }

        BeginRetrainingRecord begin;
        try
        {
            // Not cancellable: a start abandoned half-way could leave a re-training nobody knows the id of.
            begin = await _feedback.BeginRetrainingAsync(
                starter.Token,
                projectId,
                trigger == RetrainingTrigger.Threshold ? RetrainingDbTrigger.Threshold : RetrainingDbTrigger.Admin,
                CancellationToken.None);
        }
        catch (DataAccessException ex)
        {
            // Nothing is known about a start that may have been recorded: the next start of the
            // project closes it as abandoned.
            _logger.RetrainingFailed(0, "starting", ex);
            return Ended(RetrainingStatus.Failed);
        }
        finally
        {
            SessionContext.Zero(starter.Token);
        }

        switch (begin.Status)
        {
            case FeedbackDbStatus.Done:
                break;
            case FeedbackDbStatus.Unauthorized:
                return Ended(RetrainingStatus.NotAuthorized);
            case FeedbackDbStatus.NotFound:
                return Ended(RetrainingStatus.NotFound);
            case FeedbackDbStatus.Archived:
                return Ended(RetrainingStatus.Archived);
            case FeedbackDbStatus.Conflict:
                // The database answers 5 both when the project has no Champion and when an
                // automatic start is not due; an administrator's start is never "not due".
                _logger.RetrainingNotStarted(projectId, trigger == RetrainingTrigger.Threshold ? "not due or no Champion" : "no Champion");
                return Ended(trigger == RetrainingTrigger.Threshold ? RetrainingStatus.NotDue : RetrainingStatus.NoChampion);
            case FeedbackDbStatus.InUse:
                _logger.RetrainingNotStarted(projectId, "the project is being trained by a running application");
                return Ended(RetrainingStatus.AlreadyRunning);
            default:
                _logger.DatasetRejectedValidatedInput(nameof(IFeedbackRepository.BeginRetrainingAsync), begin.Status.ToString());
                return Ended(RetrainingStatus.Failed);
        }

        if (begin is not { RetrainingId: { } retrainingId, FeedbackCount: { } feedbackCount, ChampionModelId: { } championId, ChampionVersion: { } championVersion })
        {
            _logger.RetrainingFailed(0, "starting", ContractViolation("The re-training or its Champion is missing."));
            return Ended(RetrainingStatus.Failed);
        }

        var run = new RunContext(retrainingId, projectId, championId, championVersion, renewSession, cancellationToken);
        _logger.RetrainingStarted(retrainingId, projectId, starter.User.UserId, trigger, feedbackCount, championVersion);

        // The settings of the run that produced the Champion. No miss rate means that run used
        // the automatic threshold rule, and so does this one.
        var settings = begin.Seed is { } seed ? new TrainingSettings(seed, begin.MaxMissRatePermille) : null;
        if (settings is null || !TrainingRules.IsValid(settings))
        {
            _logger.RetrainingFailed(retrainingId, "starting", ContractViolation("The settings of the Champion's training are missing or out of range."));
            return await CloseAsync(run, RetrainingDbState.Failed, ReasonInternal, RetrainingStatus.Failed);
        }

        // 3–7. From here on every way out closes the re-training.
        try
        {
            return await RunStartedAsync(run, settings, progress);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return await CloseAsync(run, RetrainingDbState.Cancelled, null, RetrainingStatus.Cancelled);
        }
        catch (Exception ex) when (ex is MlServerException or DataAccessException)
        {
            _logger.RetrainingFailed(retrainingId, "running", ex);
            return await CloseAsync(run, RetrainingDbState.Failed, ReasonInternal, RetrainingStatus.Failed);
        }
        catch (Exception ex)
        {
            // A defect of this application: the re-training is closed all the same, then the
            // exception goes on to whoever can report it.
            _logger.RetrainingFailed(retrainingId, "running", ex);
            await CloseAsync(run, RetrainingDbState.Failed, ReasonInternal, RetrainingStatus.Failed);
            throw;
        }
    }

    /// <summary>The code of a training that ended with <paramref name="status"/>: <c>training_</c> and the name in snake case.</summary>
    internal static string TrainingReason(TrainingStatus status)
    {
        var name = status.ToString();
        var builder = new StringBuilder(ReasonTrainingPrefix, ReasonTrainingPrefix.Length + name.Length + 4);
        for (var i = 0; i < name.Length; i++)
        {
            var c = name[i];
            if (char.IsAsciiLetterUpper(c))
            {
                if (i > 0)
                {
                    builder.Append('_');
                }

                builder.Append(char.ToLowerInvariant(c));
            }
            else
            {
                builder.Append(c);
            }
        }

        return builder.ToString();
    }

    /// <summary>Lower-case ASCII letters, digits and underscores, 1 to 40 of them: the rule of the database column.</summary>
    internal static bool IsReasonCode(string? code)
    {
        if (code is not { Length: > 0 and <= FeedbackDbRules.MaxReasonCodeLength })
        {
            return false;
        }

        foreach (var c in code)
        {
            if (c is not ((>= 'a' and <= 'z') or (>= '0' and <= '9') or '_'))
            {
                return false;
            }
        }

        return true;
    }

    private static RetrainingResult Ended(RetrainingStatus status, TrainingStatus? training = null) => new(status, Training: training);

    private static DataAccessException ContractViolation(string detail) => new(
        "A database call returned a result that does not match the contract.",
        new InvalidDataException(detail));

    private static DatasetStatus ToDatasetStatus(FeedbackDbStatus status) => status switch
    {
        FeedbackDbStatus.Done => DatasetStatus.Done,
        FeedbackDbStatus.Unauthorized => DatasetStatus.NotAuthorized,
        FeedbackDbStatus.InvalidInput => DatasetStatus.InvalidInput,
        FeedbackDbStatus.Duplicate => DatasetStatus.Duplicate,
        FeedbackDbStatus.NotFound => DatasetStatus.NotFound,
        FeedbackDbStatus.Conflict => DatasetStatus.Conflict,
        FeedbackDbStatus.Archived => DatasetStatus.Archived,

        // A live training of the project: the operation does not fit the state, as Conflict.
        FeedbackDbStatus.InUse => DatasetStatus.Conflict,
        _ => throw ContractViolation("Unexpected status."),
    };

    private static RetrainingSummary ToSummary(RetrainingRow row)
    {
        var state = row.State switch
        {
            RetrainingDbState.Running => RetrainingState.Running,
            RetrainingDbState.Done => RetrainingState.Done,
            RetrainingDbState.Failed => RetrainingState.Failed,
            RetrainingDbState.Cancelled => RetrainingState.Cancelled,
            RetrainingDbState.Abandoned => RetrainingState.Abandoned,
            _ => throw ContractViolation("Unexpected re-training state."),
        };

        var trigger = row.Trigger switch
        {
            RetrainingDbTrigger.Threshold => RetrainingTrigger.Threshold,
            RetrainingDbTrigger.Admin => RetrainingTrigger.Admin,
            _ => throw ContractViolation("Unexpected trigger."),
        };

        RetrainingDecision? decision = null;
        RetrainingKeptReason? kept = null;
        TestMetrics? champion = null;
        TestMetrics? challenger = null;
        if (state == RetrainingState.Done)
        {
            decision = row.Decision switch
            {
                RetrainingDbDecision.Promoted => RetrainingDecision.Promoted,
                RetrainingDbDecision.Kept => RetrainingDecision.Kept,
                _ => throw ContractViolation("A finished re-training has no decision."),
            };

            if (decision == RetrainingDecision.Kept)
            {
                kept = ToKeptReason(row.ReasonCode) ?? throw ContractViolation("A kept Champion has no known reason.");
            }

            if (row is not { TestOkCount: { } ok, TestDefectCount: { } defect, ChallengerVersion: not null })
            {
                throw ContractViolation("A finished re-training has no test set.");
            }

            champion = Metrics(row.ChampionTruePositives, row.ChampionFalseNegatives, row.ChampionFalsePositives, row.ChampionTrueNegatives, ok, defect);
            challenger = Metrics(row.ChallengerTruePositives, row.ChallengerFalseNegatives, row.ChallengerFalsePositives, row.ChallengerTrueNegatives, ok, defect);
        }

        if (row.FeedbackCount < 0 || (row.ReasonCode is not null && !IsReasonCode(row.ReasonCode)))
        {
            throw ContractViolation("A re-training breaks its rules.");
        }

        return new RetrainingSummary(
            row.RetrainingId,
            state,
            trigger,
            row.FeedbackCount,
            row.StartedAtUtc,
            row.FinishedAtUtc,
            row.StartedBy,
            decision,
            kept,
            row.ReasonCode,
            row.ChampionVersion,
            row.ChallengerVersion,
            champion,
            challenger);
    }

    /// <summary>The metrics recomputed from a stored confusion matrix whose sums must be the size of the test set.</summary>
    private static TestMetrics Metrics(int? tp, int? fn, int? fp, int? tn, int ok, int defect)
    {
        if (tp is not >= 0 || fn is not >= 0 || fp is not >= 0 || tn is not >= 0
            || tp.Value + fn.Value != defect
            || fp.Value + tn.Value != ok)
        {
            throw ContractViolation("The numbers of a re-training do not add up.");
        }

        return TrainingMetrics.FromConfusion(tp.Value, fn.Value, fp.Value, tn.Value);
    }

    private static RetrainingKeptReason? ToKeptReason(string? code) => code switch
    {
        FeedbackDbRules.ReasonMoreMissedDefects => RetrainingKeptReason.MoreMissedDefects,
        FeedbackDbRules.ReasonNotBetter => RetrainingKeptReason.NotBetter,
        _ => null,
    };

    /// <summary>
    /// Every defect type of the project, active exactly when its class is one the Champion was
    /// trained with (its stored report). Null when the report is not valid or names a class the
    /// project does not have.
    /// </summary>
    internal static IReadOnlyList<DefectType>? ChampionTypes(IReadOnlyList<DefectType> projectTypes, string? championReport)
    {
        if (TrainingReportJson.TryParse(championReport) is not { } report)
        {
            return null;
        }

        var classes = new HashSet<int>();
        foreach (var type in report.Dataset.DefectTypes)
        {
            classes.Add(type.ClassIndex);
        }

        var types = new List<DefectType>(projectTypes.Count);
        foreach (var type in projectTypes)
        {
            types.Add(type with { IsActive = classes.Remove(type.ClassIndex) });
        }

        return classes.Count == 0 ? types : null;
    }

    private static MlModelHashes Hashes(ModelDetailRecord record) => new(
        Convert.ToHexStringLower(record.Patchcore!.Sha256),
        Convert.ToHexStringLower(record.Segformer!.Sha256),
        Convert.ToHexStringLower(record.Unetpp!.Sha256),
        Convert.ToHexStringLower(record.Meta!.Sha256));

    /// <summary>Steps 3 to 7, after a recorded start. A refusal on the way closes the re-training and is returned.</summary>
    private async Task<RetrainingResult> RunStartedAsync(RunContext run, TrainingSettings settings, IProgress<RetrainingProgress>? progress)
    {
        var token = run.CancellationToken;

        // 3. The dataset evaluation, only when the project has no current one.
        if (await EnsureEvaluationAsync(run, progress) is { } stopped)
        {
            return stopped;
        }

        // 4. The Challenger, with the settings of the Champion's training.
        token.ThrowIfCancellationRequested();
        progress?.Report(new RetrainingProgress(RetrainingStage.Training, 0));
        TrainingRunResult trained;
        try
        {
            trained = await _training.TrainAsync(
                run.ProjectId,
                settings,
                progress is null ? null : new TrainingProgressAdapter(progress),
                run.RenewSession,
                token);
        }
        catch (MlServerException ex)
        {
            // The training closed its own run before it threw.
            _logger.RetrainingFailed(run.RetrainingId, "training", ex);
            return await CloseAsync(run, RetrainingDbState.Failed, TrainingReason(TrainingStatus.Failed), RetrainingStatus.TrainingFailed, TrainingStatus.Failed);
        }

        if (trained.Status == TrainingStatus.Cancelled)
        {
            return await CloseAsync(run, RetrainingDbState.Cancelled, null, RetrainingStatus.Cancelled);
        }

        if (trained is not { Status: TrainingStatus.Done, State: ModelState.Challenger, ModelId: { } challengerId, Version: { } challengerVersion, Report: { } challengerReport })
        {
            return await CloseAsync(run, RetrainingDbState.Failed, TrainingReason(trained.Status), RetrainingStatus.TrainingFailed, trained.Status);
        }

        // 5. The Champion on the current fixed test set. From here an interruption leaves the
        // new model as the Challenger and the Champion as it is.
        token.ThrowIfCancellationRequested();
        progress?.Report(new RetrainingProgress(RetrainingStage.MeasuringChampion, 0));
        var (refusal, measurement) = await MeasureChampionAsync(run, progress);
        if (refusal is not null)
        {
            return refusal;
        }

        // 6. The decision. Last moment a cancellation is honoured: once sent, the call is not cancelled.
        token.ThrowIfCancellationRequested();
        progress?.Report(new RetrainingProgress(RetrainingStage.Deciding, 0));
        return await CompleteAsync(run, challengerId, challengerVersion, challengerReport.Test, measurement!);
    }

    /// <summary>Null when the project has a current evaluation that is not red (after running one if needed); otherwise how the re-training ended.</summary>
    private async Task<RetrainingResult?> EnsureEvaluationAsync(RunContext run, IProgress<RetrainingProgress>? progress)
    {
        var token = run.CancellationToken;
        token.ThrowIfCancellationRequested();
        progress?.Report(new RetrainingProgress(RetrainingStage.EvaluatingDataset, 0));

        var history = await _evaluation.ListAsync(run.ProjectId, token);
        if (history.Status != DatasetStatus.Done)
        {
            _logger.RetrainingEnded(run.RetrainingId, run.ProjectId, "failed", "the evaluations could not be read: " + history.Status);
            return await CloseAsync(run, RetrainingDbState.Failed, ReasonEvaluationFailed, RetrainingStatus.EvaluationFailed);
        }

        switch (history.Readiness)
        {
            case TrainingReadiness.Ready or TrainingReadiness.AllowedWithWarnings:
                return null;
            case TrainingReadiness.Blocked:
                return await CloseAsync(run, RetrainingDbState.Failed, ReasonEvaluationRed, RetrainingStatus.EvaluationRed);
        }

        EvaluationRunResult evaluated;
        try
        {
            evaluated = await _evaluation.EvaluateAsync(
                run.ProjectId,
                progress is null ? null : new EvaluationProgressAdapter(progress),
                token);
        }
        catch (MlServerException ex)
        {
            _logger.RetrainingFailed(run.RetrainingId, "evaluating the dataset", ex);
            return await CloseAsync(run, RetrainingDbState.Failed, ReasonEvaluationFailed, RetrainingStatus.EvaluationFailed);
        }

        if (evaluated is not { Status: EvaluationStatus.Done, Report: { } report })
        {
            return await CloseAsync(run, RetrainingDbState.Failed, ReasonEvaluationFailed, RetrainingStatus.EvaluationFailed);
        }

        return report.Verdict == EvaluationVerdict.Red
            ? await CloseAsync(run, RetrainingDbState.Failed, ReasonEvaluationRed, RetrainingStatus.EvaluationRed)
            : null;
    }

    /// <summary>
    /// 5. Reads the current test set and the Champion, checks the Champion's files on disk, runs
    /// the job <c>model_evaluation</c> and reads its result strictly. Either a refusal (the
    /// re-training is closed) or the measurement.
    /// </summary>
    private async Task<(RetrainingResult? Refusal, Measurement? Measurement)> MeasureChampionAsync(RunContext run, IProgress<RetrainingProgress>? progress)
    {
        var token = run.CancellationToken;

        // The dataset as it is now: the test set the database will compare with at the decision.
        if (AdminToken(nameof(MeasureChampionAsync)) is not { } reader)
        {
            return (await CloseAsync(run, RetrainingDbState.Failed, ReasonChampionUnavailable, RetrainingStatus.NotAuthorized), null);
        }

        SnapshotStatus readStatus;
        DatasetSnapshot? snapshot;
        try
        {
            (readStatus, snapshot) = await DatasetSnapshotReader.ReadAsync(_dataset, _evaluations, reader, run.ProjectId, TrainingRules.MaxImages, token);
        }
        finally
        {
            SessionContext.Zero(reader);
        }

        if (snapshot is null)
        {
            _logger.RetrainingChampionUnavailable(run.RetrainingId, "the dataset could not be read: " + readStatus);
            var status = readStatus switch
            {
                SnapshotStatus.NotAuthorized => RetrainingStatus.NotAuthorized,
                SnapshotStatus.NotFound => RetrainingStatus.NotFound,
                SnapshotStatus.Archived => RetrainingStatus.Archived,
                _ => RetrainingStatus.ChampionUnavailable,
            };
            return (await CloseAsync(run, RetrainingDbState.Failed, ReasonChampionUnavailable, status), null);
        }

        var testImages = snapshot.Images.Where(static i => i.Split == DatasetSplit.Test).ToList();
        if (!testImages.Exists(static i => i.Label == ImageLabel.Ok) || !testImages.Exists(static i => i.Label == ImageLabel.Defect))
        {
            // The job refuses a test set without both kinds; so would the comparison.
            _logger.RetrainingChampionUnavailable(run.RetrainingId, "the test set lacks OK or defect pictures");
            return (await CloseAsync(run, RetrainingDbState.Failed, ReasonChampionUnavailable, RetrainingStatus.ChampionUnavailable), null);
        }

        // The Champion of the start, with the hashes and sizes of its files.
        if (AdminToken(nameof(MeasureChampionAsync)) is not { } modelToken)
        {
            return (await CloseAsync(run, RetrainingDbState.Failed, ReasonChampionUnavailable, RetrainingStatus.NotAuthorized), null);
        }

        ModelDetailRecord champion;
        try
        {
            champion = await _models.GetModelAsync(modelToken, run.ChampionModelId, token);
        }
        finally
        {
            SessionContext.Zero(modelToken);
        }

        switch (champion.Status)
        {
            case DatasetDbStatus.Done:
                break;
            case DatasetDbStatus.Unauthorized:
                return (await CloseAsync(run, RetrainingDbState.Failed, ReasonChampionUnavailable, RetrainingStatus.NotAuthorized), null);
            case DatasetDbStatus.NotFound:
                // The model of the start is gone: the Champion has changed since.
                return (await CloseAsync(run, RetrainingDbState.Failed, FeedbackDbRules.ReasonChampionChanged, RetrainingStatus.Superseded), null);
            default:
                _logger.RetrainingChampionUnavailable(run.RetrainingId, "the model could not be read: " + champion.Status);
                return (await CloseAsync(run, RetrainingDbState.Failed, ReasonChampionUnavailable, RetrainingStatus.ChampionUnavailable), null);
        }

        if (champion is not { Model: { } model, ProjectId: { } modelProject, Patchcore: not null, Segformer: not null, Unetpp: not null, Meta: not null }
            || model.ModelId != run.ChampionModelId
            || modelProject != run.ProjectId)
        {
            throw new DataAccessException(
                "Database call app.usp_Models_Get returned a result that does not match the contract.",
                new InvalidDataException("The model or its files are missing."));
        }

        if (model.State != ModelDbState.Champion || model.Version != run.ChampionVersion)
        {
            // Measuring it would be wasted: the database refuses the decision for another Champion.
            return (await CloseAsync(run, RetrainingDbState.Failed, FeedbackDbRules.ReasonChampionChanged, RetrainingStatus.Superseded), null);
        }

        // The classes the Champion was trained with, from its stored report: the job refuses any
        // other set of active classes, whatever the project's types say now.
        var championReport = champion.Report;
        var types = await Task.Run(() => ChampionTypes(snapshot.DefectTypes, championReport), token);
        if (types is null)
        {
            _logger.RetrainingChampionUnavailable(run.RetrainingId, "the stored report of the Champion is not valid or names a class the project does not have");
            return (await CloseAsync(run, RetrainingDbState.Failed, ReasonChampionUnavailable, RetrainingStatus.ChampionUnavailable), null);
        }

        var storageKey = snapshot.Project.StorageKey;
        var hashes = Hashes(champion);
        if (!hashes.IsWellFormed()
            || !await Task.Run(() => FilesMatchAsync(run.RetrainingId, storageKey, model.ModelKey, champion, token), token))
        {
            return (await CloseAsync(run, RetrainingDbState.Failed, ReasonChampionUnavailable, RetrainingStatus.ChampionUnavailable), null);
        }

        // The job, on the test images only.
        using var parameters = await Task.Run(() => ModelEvaluationJson.BuildParameters(storageKey, model.ModelKey, hashes, types, testImages), token);
        var job = await _ml.RunJobAsync(
            MlApi.ModelEvaluationJob,
            parameters.RootElement,
            progress is null ? null : new JobProgressAdapter(progress),
            token);

        switch (job.State)
        {
            case MlJobState.Succeeded:
                break;
            case MlJobState.Cancelled:
                return (await CloseAsync(run, RetrainingDbState.Cancelled, null, RetrainingStatus.Cancelled), null);
            default:
                _logger.RetrainingJobFailed(run.RetrainingId, MlApi.ModelEvaluationJob, job.Error?.Code);
                return (await CloseAsync(run, RetrainingDbState.Failed, ReasonChampionUnavailable, RetrainingStatus.ChampionUnavailable), null);
        }

        var measured = await Task.Run(
            () =>
            {
                var result = ModelEvaluationJson.Read(job.Result, testImages, types);
                return result is null ? null : ModelEvaluationJson.StoredText(result) is { } text ? new Measurement(result, text, storageKey) : null;
            },
            CancellationToken.None);
        if (measured is null)
        {
            _logger.RetrainingChampionUnavailable(run.RetrainingId, "the result of the job does not match the contract or the test set that was sent");
            return (await CloseAsync(run, RetrainingDbState.Failed, ReasonChampionUnavailable, RetrainingStatus.ChampionUnavailable), null);
        }

        return (null, measured);
    }

    /// <summary>Recomputes SHA-256 and size of the Champion's four files on disk and compares them with the database.</summary>
    private async Task<bool> FilesMatchAsync(long retrainingId, Guid storageKey, Guid modelKey, ModelDetailRecord champion, CancellationToken cancellationToken)
    {
        (string Name, ModelFileRecord Recorded)[] files =
        [
            (ProjectPaths.PatchcoreFile, champion.Patchcore!),
            (ProjectPaths.SegformerFile, champion.Segformer!),
            (ProjectPaths.UnetppFile, champion.Unetpp!),
            (ProjectPaths.MetaFile, champion.Meta!),
        ];

        foreach (var (name, recorded) in files)
        {
            FileDigest digest;
            try
            {
                digest = await _store.HashAsync(ProjectPaths.ModelFile(storageKey, modelKey, name), ProjectPaths.MaxModelFileBytes, cancellationToken).ConfigureAwait(false);
            }
            catch (StorageException ex)
            {
                _logger.DatasetStorageFailed(nameof(FilesMatchAsync), ex);
                _logger.RetrainingChampionUnavailable(retrainingId, "a file of the Champion could not be read");
                return false;
            }

            if (digest.Size != recorded.Size || !CryptographicOperations.FixedTimeEquals(digest.Sha256, recorded.Sha256))
            {
                _logger.RetrainingChampionFileMismatch(retrainingId, name, recorded.Size, digest.Size);
                return false;
            }
        }

        return true;
    }

    /// <summary>6. The database decides; at Done the folders of the models it deleted go too.</summary>
    private async Task<RetrainingResult> CompleteAsync(RunContext run, long challengerId, int challengerVersion, TrainingTestResult challengerTest, Measurement measurement)
    {
        var test = measurement.Result.Test;
        var completed = new CompletedRetraining(
            run.RetrainingId,
            challengerId,
            test.TruePositives,
            test.FalseNegatives,
            test.FalsePositives,
            test.TrueNegatives,
            (int)Math.Round(test.Auroc * 10_000, MidpointRounding.AwayFromZero),
            measurement.Text);

        CompleteRetrainingRecord? record = null;
        FeedbackDbStatus? answer;
        try
        {
            answer = await CloseCallAsync(run, nameof(IFeedbackRepository.CompleteRetrainingAsync), async token =>
            {
                // Not cancellable: once sent, its outcome must be known.
                record = await _feedback.CompleteRetrainingAsync(token, completed, CancellationToken.None);
                return record.Status;
            });
        }
        catch (DataAccessException ex)
        {
            // It may have been decided before the connection failed. Closing it is still right:
            // the database refuses to close a re-training that is not running any more.
            _logger.RetrainingCompleteUnknown(run.RetrainingId, ex);
            return await CloseAsync(run, RetrainingDbState.Failed, ReasonInternal, RetrainingStatus.Failed);
        }

        switch (answer)
        {
            case FeedbackDbStatus.Done:
                return await DecidedAsync(run, record!, measurement.StorageKey, challengerVersion, challengerTest, test);

            case FeedbackDbStatus.Conflict:
                // Nothing was written; the reason says why.
                var reason = record!.ReasonCode;
                var status = reason switch
                {
                    FeedbackDbRules.ReasonChampionChanged or FeedbackDbRules.ReasonTestSetChanged or FeedbackDbRules.ReasonNotRunning => RetrainingStatus.Superseded,
                    FeedbackDbRules.ReasonChallengerInvalid => RetrainingStatus.Failed,
                    _ => (RetrainingStatus?)null,
                };
                if (status is null)
                {
                    _logger.RetrainingFailed(run.RetrainingId, "deciding", ContractViolation("Unknown reason of a refused decision."));
                    return await CloseAsync(run, RetrainingDbState.Failed, ReasonInternal, RetrainingStatus.Failed);
                }

                return await CloseAsync(run, RetrainingDbState.Failed, reason, status.Value);

            case null:
                // Signed out, and nobody signed in again: nothing can be decided or closed.
                _logger.RetrainingNotClosed(run.RetrainingId, "signed out", null);
                return Ended(RetrainingStatus.NotAuthorized);

            case FeedbackDbStatus.Unauthorized:
                _logger.RetrainingNotClosed(run.RetrainingId, "not authorized", null);
                return Ended(RetrainingStatus.NotAuthorized);

            case FeedbackDbStatus.NotFound:
                return await CloseAsync(run, RetrainingDbState.Failed, ReasonInternal, RetrainingStatus.NotFound);

            case FeedbackDbStatus.Archived:
                return await CloseAsync(run, RetrainingDbState.Failed, ReasonInternal, RetrainingStatus.Archived);

            default:
                _logger.DatasetRejectedValidatedInput(nameof(IFeedbackRepository.CompleteRetrainingAsync), answer.Value.ToString());
                return await CloseAsync(run, RetrainingDbState.Failed, ReasonInternal, RetrainingStatus.Failed);
        }
    }

    private async Task<RetrainingResult> DecidedAsync(RunContext run, CompleteRetrainingRecord record, Guid storageKey, int challengerVersion, TrainingTestResult challengerTest, TrainingTestResult championTest)
    {
        // The decision is recorded whatever follows. The folders of the models the database
        // deleted go first, so that not even an answer that breaks the contract leaves them
        // behind; a folder that cannot be deleted now only takes up space until the next training
        // of the project sweeps it.
        if (record.DeletedModelKeys.Count > 0)
        {
            await DeleteFoldersAsync(storageKey, record.DeletedModelKeys);
        }

        // An answer that breaks the contract is an error to report, but there is nothing left to close.
        var decision = record.Decision switch
        {
            RetrainingDbDecision.Promoted when record.ReasonCode is null => RetrainingDecision.Promoted,
            RetrainingDbDecision.Kept => RetrainingDecision.Kept,
            _ => throw ContractViolation("The decision is missing or carries a reason it may not have."),
        };

        RetrainingKeptReason? kept = null;
        if (decision == RetrainingDecision.Kept)
        {
            kept = ToKeptReason(record.ReasonCode) ?? throw ContractViolation("A kept Champion has no known reason.");
        }

        var champion = TrainingMetrics.FromConfusion(championTest.TruePositives, championTest.FalseNegatives, championTest.FalsePositives, championTest.TrueNegatives);
        var challenger = TrainingMetrics.FromConfusion(challengerTest.TruePositives, challengerTest.FalseNegatives, challengerTest.FalsePositives, challengerTest.TrueNegatives);
        _logger.RetrainingDecided(
            run.RetrainingId,
            run.ProjectId,
            decision == RetrainingDecision.Promoted ? "promoted" : "kept",
            record.ReasonCode,
            run.ChampionVersion,
            champion.TruePositives,
            champion.FalseNegatives,
            champion.FalsePositives,
            champion.TrueNegatives,
            challengerVersion,
            challenger.TruePositives,
            challenger.FalseNegatives,
            challenger.FalsePositives,
            challenger.TrueNegatives);

        return new RetrainingResult(RetrainingStatus.Done, decision, kept, run.ChampionVersion, challengerVersion, champion, challenger);
    }

    /// <summary>
    /// Closes the re-training (<c>usp_Retraining_Finish</c>) and returns how it ended. Not
    /// cancellable, and it never throws: a re-training that cannot be closed stays running and the
    /// next start of the project closes it as abandoned.
    /// </summary>
    private async Task<RetrainingResult> CloseAsync(RunContext run, RetrainingDbState state, string? reason, RetrainingStatus status, TrainingStatus? training = null)
    {
        _logger.RetrainingEnded(run.RetrainingId, run.ProjectId, state == RetrainingDbState.Cancelled ? "cancelled" : "failed", reason);
        try
        {
            var answer = await CloseCallAsync(
                run,
                nameof(IFeedbackRepository.FinishRetrainingAsync),
                token => _feedback.FinishRetrainingAsync(token, run.RetrainingId, state, reason, CancellationToken.None));
            if (answer != FeedbackDbStatus.Done)
            {
                _logger.RetrainingNotClosed(run.RetrainingId, answer is { } refusal ? "status " + refusal : "signed out", null);
            }
        }
        catch (DataAccessException ex)
        {
            _logger.RetrainingNotClosed(run.RetrainingId, "database error", ex);
        }

        return Ended(status, training);
    }

    /// <summary>
    /// Sends one of the calls that close a re-training (<c>_Complete</c>, <c>_Finish</c>) with the
    /// session in use now, by the rule of the training: when no administrator is signed in or the
    /// database refuses the session, (a) a session other than the refused one in use now is tried
    /// at once; (b) otherwise <c>renewSession</c> is awaited and, if a new session came, the call
    /// is repeated with it; (c) otherwise the refusal stands. A call is repeated only with a
    /// session other than the one just refused, so there is no hot loop.
    /// </summary>
    /// <returns>The answer; Unauthorized when its refusal stands; null when nothing was sent because nobody is signed in.</returns>
    private async Task<FeedbackDbStatus?> CloseCallAsync(RunContext run, string operation, Func<byte[], Task<FeedbackDbStatus>> call)
    {
        while (true)
        {
            byte[]? refused = null;
            var token = AdminToken(operation);
            if (token is not null)
            {
                try
                {
                    var answer = await call(token);
                    if (answer != FeedbackDbStatus.Unauthorized)
                    {
                        return answer;
                    }

                    refused = SHA256.HashData(token);
                }
                finally
                {
                    SessionContext.Zero(token);
                }
            }

            if (SessionReplaced(refused))
            {
                continue;
            }

            await AwaitSessionAsync(run);
            if (SessionReplaced(refused))
            {
                _logger.RetrainingSessionRenewed(run.RetrainingId);
                continue;
            }

            return token is null ? null : FeedbackDbStatus.Unauthorized;
        }
    }

    /// <summary>True when an administrator session other than the refused one is in use now.</summary>
    private bool SessionReplaced(byte[]? refusedTokenHash)
    {
        if (_session.CopySession() is not { } current)
        {
            return false;
        }

        try
        {
            return current.User.Role == Role.Admin
                && (refusedTokenHash is null || !CryptographicOperations.FixedTimeEquals(SHA256.HashData(current.Token), refusedTokenHash));
        }
        finally
        {
            SessionContext.Zero(current.Token);
        }
    }

    /// <summary>
    /// Waits until the user has signed in again or will not, when the caller offers that; at once
    /// when it does not or the re-training was cancelled. Never throws.
    /// </summary>
    private async Task AwaitSessionAsync(RunContext run)
    {
        var token = run.CancellationToken;
        if (run.RenewSession is not { } renewSession || token.IsCancellationRequested)
        {
            return;
        }

        _logger.RetrainingAwaitsSession(run.RetrainingId);
        try
        {
            await renewSession(token);
        }
        catch (OperationCanceledException)
        {
            // The re-training was stopped: nobody is waited for.
        }
        catch (Exception ex)
        {
            // The callback is the caller's code, and it runs where the re-training is being
            // closed, which must never throw: whatever it fails with, nobody signed in again.
            _logger.RetrainingSessionWaitFailed(run.RetrainingId, ex);
        }
    }

    /// <summary>A copy of the session token, read now; the caller zeroes it. Null when no administrator is signed in.</summary>
    private byte[]? AdminToken(string operation) => DatasetCalls.CopyAdminSession(_session, _logger, operation)?.Token;

    /// <summary>Deletes model folders on the thread pool; a folder that cannot be deleted is only logged.</summary>
    private Task DeleteFoldersAsync(Guid storageKey, IReadOnlyList<Guid> modelKeys) => Task.Run(() =>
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

    private sealed record RunContext(
        long RetrainingId,
        int ProjectId,
        long ChampionModelId,
        int ChampionVersion,
        Func<CancellationToken, Task<bool>>? RenewSession,
        CancellationToken CancellationToken);

    /// <summary>The Champion measured on the current test set, the text stored with the decision, and the project's folder.</summary>
    private sealed record Measurement(ModelEvaluationResult Result, string Text, Guid StorageKey);

    private sealed class TrainingProgressAdapter(IProgress<RetrainingProgress> target) : IProgress<TrainingProgress>
    {
        public void Report(TrainingProgress value) => target.Report(new RetrainingProgress(RetrainingStage.Training, value.Fraction, value));
    }

    private sealed class EvaluationProgressAdapter(IProgress<RetrainingProgress> target) : IProgress<EvaluationProgress>
    {
        public void Report(EvaluationProgress value) => target.Report(new RetrainingProgress(RetrainingStage.EvaluatingDataset, value.Fraction));
    }

    private sealed class JobProgressAdapter(IProgress<RetrainingProgress> target) : IProgress<MlJob>
    {
        public void Report(MlJob value)
        {
            if (!value.IsFinished)
            {
                target.Report(new RetrainingProgress(RetrainingStage.MeasuringChampion, value.Progress));
            }
        }
    }
}
