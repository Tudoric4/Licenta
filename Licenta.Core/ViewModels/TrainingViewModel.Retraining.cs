using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Licenta.Core.Auth;
using Licenta.Core.Data;
using Licenta.Core.Dataset;
using Licenta.Core.Inspection;
using Licenta.Core.Logging;
using Licenta.Core.Ml;
using Licenta.Core.Retraining;
using Licenta.Core.Storage;
using Licenta.Core.Training;
using Licenta.Core.Ui;

namespace Licenta.Core.ViewModels;

/// <summary>The keys of the re-training texts. Every word comes from the resources.</summary>
internal static class RetrainingTexts
{
    public static string Stage(RetrainingStage stage) => stage switch
    {
        RetrainingStage.Preparing => TextKeys.RetrainStagePreparing,
        RetrainingStage.EvaluatingDataset => TextKeys.RetrainStageEvaluating,
        RetrainingStage.Training => TextKeys.RetrainStageTraining,
        RetrainingStage.MeasuringChampion => TextKeys.RetrainStageMeasuring,
        _ => TextKeys.RetrainStageDeciding,
    };

    public static string Trigger(RetrainingTrigger trigger) =>
        trigger == RetrainingTrigger.Threshold ? TextKeys.RetrainTriggerThreshold : TextKeys.RetrainTriggerAdmin;

    public static string KeptReason(RetrainingKeptReason? reason) =>
        reason == RetrainingKeptReason.MoreMissedDefects ? TextKeys.RetrainReasonMoreMissed : TextKeys.RetrainReasonNotBetter;

    /// <summary>The outcome of a stored re-training: its decision when it is done, otherwise its state.</summary>
    public static string Outcome(RetrainingSummary item) => item.State switch
    {
        RetrainingState.Done => item.Decision == RetrainingDecision.Promoted ? TextKeys.RetrainDecisionPromoted : TextKeys.RetrainDecisionKept,
        RetrainingState.Running => TextKeys.RetrainStateRunning,
        RetrainingState.Failed => TextKeys.RetrainStateFailed,
        RetrainingState.Cancelled => TextKeys.RetrainStateCancelled,
        _ => TextKeys.RetrainStateAbandoned,
    };

    /// <summary>Why a stored re-training failed, from the stable code it was closed with.</summary>
    public static string FailureCode(string? code) => code switch
    {
        "evaluation_red" => TextKeys.RetrainErrorEvaluationRed,
        "champion_changed" or "test_set_changed" => TextKeys.RetrainErrorSuperseded,
        not null when code.StartsWith("training_", StringComparison.Ordinal) => TextKeys.RetrainReasonTrainingFailed,
        _ => TextKeys.RetrainErrorFailed,
    };

    /// <summary>The message for a re-training that ended without a decision; null for the statuses the page explains in its own way.</summary>
    public static string? Failure(RetrainingStatus status) => status switch
    {
        RetrainingStatus.NoChampion => TextKeys.RetrainErrorNoChampion,
        RetrainingStatus.NotDue => TextKeys.RetrainErrorNotDue,
        RetrainingStatus.AlreadyRunning => TextKeys.TrainingErrorAlreadyRunning,
        RetrainingStatus.InspectionRunning => TextKeys.RetrainErrorInspectionRunning,
        RetrainingStatus.EvaluationRed => TextKeys.RetrainErrorEvaluationRed,
        RetrainingStatus.EvaluationFailed => TextKeys.RetrainErrorEvaluationFailed,
        RetrainingStatus.ChampionUnavailable => TextKeys.RetrainErrorChampionUnavailable,
        RetrainingStatus.Superseded => TextKeys.RetrainErrorSuperseded,
        RetrainingStatus.Failed => TextKeys.RetrainErrorFailed,
        _ => null,
    };
}

/// <summary>One re-training in the history of the Training page.</summary>
public sealed class RetrainingItemViewModel
{
    public RetrainingItemViewModel(RetrainingSummary item, ILocalizer localizer)
    {
        Item = item ?? throw new ArgumentNullException(nameof(item));
        ArgumentNullException.ThrowIfNull(localizer);

        Title = localizer.Format(TextKeys.RetrainItemTitle, localizer[RetrainingTexts.Trigger(item.Trigger)], localizer[RetrainingTexts.Outcome(item)]);
        ReasonText = item.State switch
        {
            RetrainingState.Done when item.Decision == RetrainingDecision.Kept => localizer[RetrainingTexts.KeptReason(item.KeptReason)],
            RetrainingState.Failed => localizer[RetrainingTexts.FailureCode(item.ReasonCode)],
            _ => null,
        };
        StartedText = localizer.Format(
            TextKeys.RetrainItemStarted,
            DateTime.SpecifyKind(item.StartedAtUtc, DateTimeKind.Utc).ToLocalTime().ToString("g", localizer.Culture),
            item.StartedBy);
        FeedbackText = localizer.Format(TextKeys.RetrainItemFeedback, item.FeedbackCount);
        ChampionText = Counts(localizer, TextKeys.RetrainItemChampion, item.ChampionVersion, item.Champion);
        ChallengerText = item.ChallengerVersion is { } version ? Counts(localizer, TextKeys.RetrainItemChallenger, version, item.Challenger) : null;
    }

    public RetrainingSummary Item { get; }

    public bool IsPromoted => Item.State == RetrainingState.Done && Item.Decision == RetrainingDecision.Promoted;

    public bool IsFailed => Item.State == RetrainingState.Failed;

    /// <summary>How it was started and how it ended: the first line of the entry.</summary>
    public string Title { get; }

    /// <summary>Why the Champion was kept, or why the re-training failed; null otherwise.</summary>
    public string? ReasonText { get; }

    public string StartedText { get; }

    public string FeedbackText { get; }

    /// <summary>Correct and missed on the test set for the Champion; null when it was not measured.</summary>
    public string? ChampionText { get; }

    public string? ChallengerText { get; }

    public override string ToString() => Title;

    private static string? Counts(ILocalizer localizer, string key, int version, TestMetrics? metrics) => metrics is { } m
        ? localizer.Format(key, version, m.TruePositives + m.TrueNegatives, m.Images, m.FalseNegatives, m.Defect)
        : null;
}

/// <summary>
/// The re-training part of the Training page (docs/feedback.md, "Paginile" and "Pornirea
/// automată"): the queue and the threshold of the selected project, "Retrain now", the history,
/// and the automatic start, which the shell and the Inspection page ask for.
/// </summary>
/// <remarks>
/// A re-training uses the progress area, the Stop button, the session keep-alive and the
/// keep-awake of a training, and <see cref="IsTraining"/> is true while it runs: a manual
/// training and a re-training exclude each other in this window. The automatic start depends on
/// nothing the page loads: it works when the page was never opened.
/// </remarks>
public sealed partial class TrainingViewModel : IRetrainingTrigger
{
    private readonly IRetrainingService _retraining;
    private readonly ISessionContext _session;
    private readonly InspectionActivity _inspection;
    private readonly DatasetViewModel _dataset;

    /// <summary>Projects whose automatic start was refused or failed, with their pending count at that moment.</summary>
    private readonly Dictionary<int, int> _automaticRefused = [];

    private IReadOnlyList<RetrainingSummary> _retrainings = [];
    private RetrainingQueueItem? _queue;
    private RetrainingStage? _retrainingStage;
    private double? _retrainingFraction;
    private int? _retrainingProjectId;
    private bool _checkingQueue;

    /// <summary>The re-trainings of the selected project, newest first.</summary>
    public ObservableCollection<RetrainingItemViewModel> Retrainings { get; } = [];

    /// <summary>True while a re-training runs in this window (then <see cref="IsTraining"/> is true too).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowRetraining))]
    public partial bool IsRetraining { get; private set; }

    /// <summary>The number of confirmed pictures that starts a re-training, as typed; a value the field could not read is <see cref="int.MinValue"/>.</summary>
    [ObservableProperty]
    public partial int RetrainThreshold { get; set; } = RetrainingRules.DefaultThreshold;

    /// <summary>True when the selected project has a Champion: only then it can be re-trained.</summary>
    public bool HasChampion => Models.Any(m => m.IsChampion);

    /// <summary>The re-training card is shown for a project with a Champion (and while it is re-trained).</summary>
    public bool ShowRetraining => SelectedProject is { } project && (HasChampion || (IsRetraining && _retrainingProjectId == project.ProjectId));

    public bool HasRetrainings => Retrainings.Count > 0;

    /// <summary>The confirmed pictures waiting and the threshold of the selected project.</summary>
    public string RetrainQueueText => _queue is not { } queue
        ? string.Empty
        : queue.RetrainThreshold > 0
            ? Localizer.Format(TextKeys.RetrainQueue, queue.PendingCount, queue.RetrainThreshold)
            : Localizer.Format(TextKeys.RetrainQueueOff, queue.PendingCount);

    /// <summary>The last re-training started in this window, by hand or by itself; for tests.</summary>
    internal Task RetrainingRun { get; private set; } = Task.CompletedTask;

    private bool IsAdmin => _session.IsInRole(Role.Admin);

    /// <summary>
    /// Starts the first due re-training when this window is free for it: an administrator is
    /// signed in, the window is not locked, and nothing here uses the graphics card (no training,
    /// evaluation, re-training or inspection). Returns once it started (or did not); the
    /// re-training goes on in the background. A start that was refused or failed is not repeated
    /// for that project until its queue changes. Never throws.
    /// </summary>
    public async Task CheckAsync(CancellationToken cancellationToken = default)
    {
        if (_checkingQueue || !IsFreeForAutomaticStart(cancellationToken))
        {
            return;
        }

        _checkingQueue = true;
        RetrainingQueueResult queue;
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, ScopeToken);
            queue = await _retraining.ListQueueAsync(linked.Token);
        }
        catch (DataAccessException ex)
        {
            Logger.UiDatabaseError(nameof(CheckAsync), ex);
            return;
        }
        catch (OperationCanceledException)
        {
            return;
        }
        finally
        {
            _checkingQueue = false;
        }

        if (queue.Status != DatasetStatus.Done)
        {
            Logger.UiUnexpectedStatus(nameof(CheckAsync), queue.Status.ToString());
            return;
        }

        // A project whose queue moved since its refusal may be tried again.
        foreach (var item in queue.Projects)
        {
            if (_automaticRefused.TryGetValue(item.ProjectId, out var pending) && pending != item.PendingCount)
            {
                _automaticRefused.Remove(item.ProjectId);
            }
        }

        var due = queue.Projects.FirstOrDefault(p => p.IsDue && !_automaticRefused.ContainsKey(p.ProjectId));

        // Asked again after the wait: something else may have started meanwhile.
        if (due is null || !IsFreeForAutomaticStart(cancellationToken))
        {
            return;
        }

        ErrorMessage = null;
        InfoMessage = Localizer.Format(TextKeys.RetrainAutoStarted, due.ProjectName, due.PendingCount, due.RetrainThreshold);
        RetrainingRun = RunRetrainingAsync(due.ProjectId, RetrainingTrigger.Threshold, due.PendingCount);
    }

    [RelayCommand(CanExecute = nameof(CanRetrainNow))]
    public async Task RetrainNowAsync()
    {
        if (!CanRetrainNow() || SelectedProject is not { } project)
        {
            return;
        }

        ClearMessages();
        bool confirmed;
        try
        {
            confirmed = await _dialogs.ConfirmAsync(
                Localizer[TextKeys.RetrainConfirmTitle],
                Localizer.Format(TextKeys.RetrainConfirmMessage, project.Name),
                Localizer[TextKeys.RetrainConfirmConfirm],
                Localizer[TextKeys.CommonCancel],
                ScopeToken);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        // Something may have started while the question was open.
        if (!confirmed || !CanRetrainNow() || SelectedProject?.ProjectId != project.ProjectId)
        {
            return;
        }

        RetrainingRun = RunRetrainingAsync(project.ProjectId, RetrainingTrigger.Admin, _queue?.PendingCount ?? 0);
        await RetrainingRun;
    }

    [RelayCommand(CanExecute = nameof(CanSaveRetrainThreshold))]
    public async Task SaveRetrainThresholdAsync()
    {
        if (!CanSaveRetrainThreshold() || SelectedProject is not { } project)
        {
            return;
        }

        ClearMessages();
        var threshold = RetrainThreshold;
        if (!RetrainingRules.IsValidThreshold(threshold))
        {
            ErrorMessage = Localizer.Format(TextKeys.RetrainErrorThreshold, RetrainingRules.MinThreshold, RetrainingRules.MaxThreshold);
            return;
        }

        await RunAsync(nameof(SaveRetrainThresholdAsync), async token =>
        {
            var status = await _retraining.SetThresholdAsync(project.ProjectId, threshold, token);
            if (status == DatasetStatus.Done)
            {
                await LoadRetrainingDataAsync(project, token);
                InfoMessage = Localizer.Format(TextKeys.RetrainThresholdSaved, threshold);
            }
            else if (status == DatasetStatus.InvalidInput)
            {
                ErrorMessage = Localizer.Format(TextKeys.RetrainErrorThreshold, RetrainingRules.MinThreshold, RetrainingRules.MaxThreshold);
            }
            else
            {
                await ShowFailureAsync(status, nameof(SaveRetrainThresholdAsync), token);
            }
        });
    }

    private bool CanRetrainNow() => !IsBusy && !IsTraining && SelectedProject is { IsArchived: false } && HasChampion;

    private bool CanSaveRetrainThreshold() => !IsBusy && SelectedProject is { IsArchived: false } && HasChampion;

    private bool IsFreeForAutomaticStart(CancellationToken cancellationToken) =>
        !cancellationToken.IsCancellationRequested
        && !ScopeToken.IsCancellationRequested
        && IsAdmin
        && !IsWindowLocked
        && !IsTraining
        && !IsBusy
        && !_inspection.IsInspecting
        && !_dataset.IsEvaluating;

    private string RetrainingStageText(RetrainingStage stage) => stage == RetrainingStage.Training
        ? Localizer.Format(TextKeys.RetrainStageTraining, Localizer[TrainingTexts.Stage(_stage)])
        : Localizer[RetrainingTexts.Stage(stage)];

    /// <summary>
    /// Runs a re-training with the progress area, the Stop button, the session keep-alive and the
    /// keep-awake of a training, then reloads the page and says how it ended. Called on the UI
    /// thread with nothing running; sets <see cref="IsTraining"/> before its first await, so
    /// nothing else can start on top of it. Never throws.
    /// </summary>
    private async Task RunRetrainingAsync(int projectId, RetrainingTrigger trigger, int pendingAtStart)
    {
        // As for a training (StartTrainingAsync): released as soon as the re-training has ended;
        // "using" is only the net under a path that never gets there.
        using var keepAlive = KeepSessionAlive();
        using var awake = _awake.KeepAwake();
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(ScopeToken);
        using var stopTimer = CancellationTokenSource.CreateLinkedTokenSource(cancellation.Token);
        _trainingCancellation = cancellation;
        _activeRunId = null;
        _trainingStarted = _time.GetTimestamp();
        _retrainingProjectId = projectId;
        _retrainingFraction = null;
        _stage = TrainingStage.Preparing;
        _retrainingStage = RetrainingStage.Preparing;
        TrainingProgressValue = 0;
        IsRetraining = true;
        IsTraining = true;
        OnPropertyChanged(nameof(TrainingStageText));
        OnPropertyChanged(nameof(IsTrainingIndeterminate));
        OnBusyChanged();
        var timer = RefreshElapsedAsync(stopTimer.Token);

        RetrainingResult? result = null;
        string? failure = null;
        var reload = Task.CompletedTask;
        try
        {
            result = await _retraining.RunAsync(projectId, trigger, new RetrainingProgressSink(this), RenewSessionFromAnyThreadAsync, cancellation.Token);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            result = new RetrainingResult(RetrainingStatus.Cancelled);
        }
        catch (MlServerException ex)
        {
            Logger.TrainingFailed(ex.Kind, ex);
            failure = Localizer[TextKeys.ForMlError(ex.Kind)];
        }
        catch (DataAccessException ex)
        {
            Logger.UiDatabaseError(nameof(RunRetrainingAsync), ex);
            failure = Localizer[TextKeys.ErrorDatabase];
        }
        catch (StorageException ex)
        {
            Logger.DatasetStorageFailed(nameof(RunRetrainingAsync), ex);
            failure = Localizer[TextKeys.DatasetErrorStorage];
        }
        catch (OperationCanceledException)
        {
            // Cancelled by something other than Stop or the closing window.
            result = new RetrainingResult(RetrainingStatus.Cancelled);
        }
        catch (Exception ex)
        {
            // A defect of the application (the service has closed the re-training). An automatic
            // start is awaited by nobody, so nothing may leave this method: the page says it failed.
            Logger.UiUnexpectedFailure(nameof(RunRetrainingAsync), ex);
            failure = Localizer[TextKeys.RetrainErrorFailed];
        }
        finally
        {
            await stopTimer.CancelAsync();
            await timer;

            // As for a training: in one step the re-training ends and the lists are read again.
            await WhenIdleAsync(() =>
            {
                _trainingCancellation = null;
                _activeRunId = null;
                _retrainingStage = null;
                _retrainingFraction = null;
                _retrainingProjectId = null;
                IsRetraining = false;
                IsTraining = false;
                TrainingProgressValue = 0;
                OnPropertyChanged(nameof(IsTrainingIndeterminate));
                OnBusyChanged();
                keepAlive.Dispose();
                awake.Dispose();

                // Not started again by itself for this project until its queue changes.
                if (trigger == RetrainingTrigger.Threshold && result?.Status != RetrainingStatus.Done)
                {
                    _automaticRefused[projectId] = pendingAtStart;
                }

                if (!ScopeToken.IsCancellationRequested && SelectedProject is { } selected)
                {
                    reload = RunAsync(nameof(RunRetrainingAsync), token => LoadProjectDataAsync(selected, token));
                }
            });
        }

        await reload;
        if (ScopeToken.IsCancellationRequested)
        {
            return;
        }

        // How the re-training ended: shown even if the reload failed, and over whatever it said.
        if (failure is not null)
        {
            ErrorMessage = failure;
            InfoMessage = null;
        }
        else if (result is not null)
        {
            ClearMessages();
            try
            {
                await ShowRetrainingResultAsync(result, ScopeToken);
            }
            catch (OperationCanceledException)
            {
                // The window closed meanwhile.
            }
        }
    }

    private async Task ShowRetrainingResultAsync(RetrainingResult result, CancellationToken token)
    {
        switch (result.Status)
        {
            case RetrainingStatus.Done when result.Decision == RetrainingDecision.Promoted:
                InfoMessage = Localizer.Format(TextKeys.RetrainPromoted, result.ChallengerVersion ?? 0, result.ChampionVersion ?? 0);
                break;
            case RetrainingStatus.Done:
                InfoMessage = Localizer.Format(
                    TextKeys.RetrainKept,
                    result.ChampionVersion ?? 0,
                    Localizer[RetrainingTexts.KeptReason(result.KeptReason)],
                    result.ChallengerVersion ?? 0);
                break;
            case RetrainingStatus.Cancelled:
                InfoMessage = Localizer[TextKeys.RetrainCancelled];
                break;
            case RetrainingStatus.NotAuthorized:
                await ShowCommonFailureAsync(DatasetStatus.NotAuthorized, token);
                break;
            case RetrainingStatus.NotFound:
                await ShowCommonFailureAsync(DatasetStatus.NotFound, token);
                break;
            case RetrainingStatus.Archived:
                await ShowCommonFailureAsync(DatasetStatus.Archived, token);
                break;
            case RetrainingStatus.TrainingFailed:
                ErrorMessage = Localizer.Format(
                    TextKeys.RetrainErrorTraining,
                    Localizer[(result.Training is { } training ? TrainingTexts.Failure(training) : null) ?? TextKeys.TrainingErrorFailed]);
                break;
            default:
                ErrorMessage = Localizer[RetrainingTexts.Failure(result.Status) ?? TextKeys.RetrainErrorFailed];
                break;
        }
    }

    /// <summary>Reads the queue and the history of the project for the re-training card.</summary>
    private async Task LoadRetrainingDataAsync(ProjectInfo project, CancellationToken token)
    {
        var queue = await _retraining.ListQueueAsync(token);
        var history = await _retraining.ListAsync(project.ProjectId, token);
        if (SelectedProject?.ProjectId != project.ProjectId)
        {
            return;
        }

        _queue = queue.Status == DatasetStatus.Done ? queue.Projects.FirstOrDefault(p => p.ProjectId == project.ProjectId) : null;
        RetrainThreshold = _queue?.RetrainThreshold ?? RetrainingRules.DefaultThreshold;
        _retrainings = history.Status == DatasetStatus.Done ? history.Items : [];
        RebuildRetrainingItems();

        if (queue.Status != DatasetStatus.Done || history.Status != DatasetStatus.Done)
        {
            await ShowFailureAsync(queue.Status != DatasetStatus.Done ? queue.Status : history.Status, nameof(LoadRetrainingDataAsync), token);
        }
    }

    private void ClearRetrainingData()
    {
        _queue = null;
        _retrainings = [];
        RetrainThreshold = RetrainingRules.DefaultThreshold;
        RebuildRetrainingItems();
    }

    private void RebuildRetrainingItems()
    {
        Retrainings.Clear();
        foreach (var item in _retrainings)
        {
            Retrainings.Add(new RetrainingItemViewModel(item, Localizer));
        }

        OnPropertyChanged(nameof(HasRetrainings));
        OnPropertyChanged(nameof(RetrainQueueText));
    }

    /// <summary>The models were read again: whether the project has a Champion may have changed.</summary>
    private void OnChampionKnown()
    {
        OnPropertyChanged(nameof(HasChampion));
        OnPropertyChanged(nameof(ShowRetraining));
        RetrainNowCommand.NotifyCanExecuteChanged();
        SaveRetrainThresholdCommand.NotifyCanExecuteChanged();
    }

    private void OnRetrainingProgress(RetrainingProgress progress)
    {
        if (progress.Stage == RetrainingStage.Training && progress.Training is { } training)
        {
            SetRetrainingStage(RetrainingStage.Training, null);

            // A re-training started by itself may be of another project than the one on the page:
            // its run is then not looked for in the history shown.
            OnTrainingProgress(_retrainingProjectId == SelectedProject?.ProjectId ? training : training with { TrainingRunId = null });
            return;
        }

        TrainingProgressValue = Math.Clamp(progress.Fraction ?? 0, 0d, 1d);
        SetRetrainingStage(progress.Stage, progress.Fraction);
    }

    private void SetRetrainingStage(RetrainingStage stage, double? fraction)
    {
        var previous = _retrainingStage;
        var changed = previous != stage;
        _retrainingStage = stage;
        _retrainingFraction = fraction;
        if (changed)
        {
            OnPropertyChanged(nameof(TrainingStageText));

            // The re-training has just been recorded: it has used the waiting pictures and is in
            // the list. The card of its project shows that while it runs; the rest of the page is
            // read again when it ends, as for a training.
            if (previous == RetrainingStage.Preparing && _retrainingProjectId is { } projectId && projectId == SelectedProject?.ProjectId)
            {
                RetrainingCardRefresh = RefreshRetrainingCardAsync(projectId);
            }
        }

        OnPropertyChanged(nameof(IsTrainingIndeterminate));
    }

    /// <summary>The last refresh of the card asked for by a running re-training; for tests.</summary>
    internal Task RetrainingCardRefresh { get; private set; } = Task.CompletedTask;

    /// <summary>Reads the queue and the list of the card again, without touching the threshold being edited. Never throws.</summary>
    private async Task RefreshRetrainingCardAsync(int projectId)
    {
        try
        {
            var queue = await _retraining.ListQueueAsync(ScopeToken);
            var history = await _retraining.ListAsync(projectId, ScopeToken);
            if (SelectedProject?.ProjectId != projectId || queue.Status != DatasetStatus.Done || history.Status != DatasetStatus.Done)
            {
                return;
            }

            _queue = queue.Projects.FirstOrDefault(p => p.ProjectId == projectId);
            _retrainings = history.Items;
            RebuildRetrainingItems();
        }
        catch (DataAccessException ex)
        {
            Logger.UiDatabaseError(nameof(RefreshRetrainingCardAsync), ex);
        }
        catch (OperationCanceledException)
        {
            // The window was closed.
        }
    }

    /// <summary>Reports on the calling thread, which is the UI thread: the service resumes on the caller's context.</summary>
    private sealed class RetrainingProgressSink(TrainingViewModel owner) : IProgress<RetrainingProgress>
    {
        public void Report(RetrainingProgress value) => owner.OnRetrainingProgress(value);
    }
}
