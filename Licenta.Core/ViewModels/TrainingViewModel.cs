using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Licenta.Core.Auth;
using Licenta.Core.Data;
using Licenta.Core.Dataset;
using Licenta.Core.Evaluation;
using Licenta.Core.Inspection;
using Licenta.Core.Logging;
using Licenta.Core.Ml;
using Licenta.Core.Retraining;
using Licenta.Core.Storage;
using Licenta.Core.Training;
using Licenta.Core.Ui;
using Microsoft.Extensions.Logging;

namespace Licenta.Core.ViewModels;

/// <summary>
/// One row of the trade-off table of the selected model: what a threshold rule would have cost
/// on the validation predictions. The automatic rule first, then the allowed miss rates.
/// <see cref="IsUsed"/> marks the rule the model was trained with.
/// </summary>
public sealed class TrainingTradeoffRowViewModel
{
    /// <summary>The row of one allowed miss rate.</summary>
    public TrainingTradeoffRowViewModel(ValidationTradeoffRow row, TrainingValidation validation, ILocalizer localizer)
        : this(
            row ?? throw new ArgumentNullException(nameof(row)),
            row.MaxMissRatePermille,
            row.Threshold,
            row.Missed,
            row.FalseRejects,
            validation,
            localizer)
    {
    }

    /// <summary>The row of the automatic (balanced) rule.</summary>
    public TrainingTradeoffRowViewModel(BalancedThreshold balanced, TrainingValidation validation, ILocalizer localizer)
        : this(
            null,
            null,
            (balanced ?? throw new ArgumentNullException(nameof(balanced))).Threshold,
            balanced.Missed,
            balanced.FalseRejects,
            validation,
            localizer)
    {
    }

    private TrainingTradeoffRowViewModel(
        ValidationTradeoffRow? row,
        int? missRatePermille,
        double threshold,
        int missed,
        int falseRejects,
        TrainingValidation validation,
        ILocalizer localizer)
    {
        ArgumentNullException.ThrowIfNull(validation);
        ArgumentNullException.ThrowIfNull(localizer);

        var culture = localizer.Culture;
        Row = row;

        // The automatic row is the used one exactly when the run had no miss rate; a rate row,
        // when its rate is the run's.
        IsUsed = missRatePermille == validation.MaxMissRatePermille;
        RateText = missRatePermille is { } rate
            ? localizer.Format(
                IsUsed ? TextKeys.TrainingTradeoffRateUsed : TextKeys.TrainingTradeoffRate,
                (rate / 10d).ToString("0.#", culture))
            : localizer[IsUsed ? TextKeys.TrainingTradeoffAutomaticUsed : TextKeys.TrainingTradeoffAutomatic];
        MissedText = localizer.Format(TextKeys.TrainingTradeoffCount, missed, validation.Defect);
        FalseRejectsText = localizer.Format(
            TextKeys.TrainingTradeoffCountPercent,
            falseRejects,
            validation.Ok,
            TrainingTexts.Percent(validation.Ok == 0 ? 0 : (double)falseRejects / validation.Ok, culture));
        ThresholdText = TrainingTexts.Score(threshold, culture);
        Name = localizer.Format(TextKeys.TrainingTradeoffRowName, RateText, MissedText, FalseRejectsText, ThresholdText);
    }

    /// <summary>The row of the report this entry shows; null for the row of the automatic rule.</summary>
    public ValidationTradeoffRow? Row { get; }

    /// <summary>True for the row of the automatic (balanced) rule.</summary>
    public bool IsAutomatic => Row is null;

    public bool IsUsed { get; }

    /// <summary>The rule of the row: "Automatic", or the allowed miss rate.</summary>
    public string RateText { get; }

    public string MissedText { get; }

    public string FalseRejectsText { get; }

    public string ThresholdText { get; }

    /// <summary>The whole row in one sentence, for screen readers.</summary>
    public string Name { get; }
}

/// <summary>One stored model in the list of the Training page; every number is recomputed from its confusion matrix.</summary>
public sealed class TrainingModelItemViewModel
{
    public TrainingModelItemViewModel(TrainingModelSummary model, ILocalizer localizer)
    {
        Model = model ?? throw new ArgumentNullException(nameof(model));
        ArgumentNullException.ThrowIfNull(localizer);

        var culture = localizer.Culture;
        var metrics = model.Metrics;
        VersionText = localizer.Format(TextKeys.TrainingModelVersion, model.Version);
        StateText = localizer[TrainingTexts.ModelState(model.State)];
        CreatedText = localizer.Format(
            TextKeys.TrainingModelCreated,
            DateTime.SpecifyKind(model.CreatedAtUtc, DateTimeKind.Utc).ToLocalTime().ToString("g", culture),
            model.CreatedBy);
        TestImagesText = localizer.Format(TextKeys.TrainingModelTestImages, metrics.Images, metrics.Ok, metrics.Defect);
        AccuracyText = metrics.Accuracy is { } accuracy
            ? localizer.Format(TextKeys.TrainingModelAccuracy, TrainingTexts.Percent(accuracy.Value, culture), TrainingTexts.PercentDown(accuracy.Low, culture), TrainingTexts.PercentUp(accuracy.High, culture))
            : localizer[TextKeys.TrainingNotAvailable];
        MissedText = Rate(localizer, TextKeys.TrainingModelMissed, metrics.FalseNegatives, metrics.Defect, metrics.MissRate);
        FalseRejectsText = Rate(localizer, TextKeys.TrainingModelFalseRejects, metrics.FalsePositives, metrics.Ok, metrics.FalseRejectRate);
        AurocText = localizer.Format(
            TextKeys.TrainingModelAuroc,
            model.AurocPermyriad is { } auroc ? TrainingTexts.Score(auroc / 10_000d, culture) : localizer[TextKeys.TrainingNotAvailable]);
        DatasetChangedText = model.DatasetIsCurrent ? null : localizer[TextKeys.TrainingModelDatasetChanged];
        Title = localizer.Format(TextKeys.CommonSentences, VersionText, StateText);
    }

    public TrainingModelSummary Model { get; }

    public long ModelId => Model.ModelId;

    public ModelState State => Model.State;

    public bool IsChampion => Model.State == ModelState.Champion;

    public string VersionText { get; }

    public string StateText { get; }

    /// <summary>Version and state: the first line of the entry.</summary>
    public string Title { get; }

    public string CreatedText { get; }

    public string TestImagesText { get; }

    public string AccuracyText { get; }

    public string MissedText { get; }

    public string FalseRejectsText { get; }

    public string AurocText { get; }

    /// <summary>Set when the dataset changed after the model was trained.</summary>
    public string? DatasetChangedText { get; }

    public bool IsDatasetChanged => DatasetChangedText is not null;

    /// <summary>Version and state: what assistive technology reads for the row.</summary>
    public override string ToString() => Title;

    private static string Rate(ILocalizer localizer, string key, int count, int of, ProportionInterval? rate)
    {
        var culture = localizer.Culture;
        return rate is { } value
            ? localizer.Format(key, count, of, TrainingTexts.Percent(value.Value, culture), TrainingTexts.PercentDown(value.Low, culture), TrainingTexts.PercentUp(value.High, culture))
            : localizer.Format(key, count, of, localizer[TextKeys.TrainingNotAvailable], localizer[TextKeys.TrainingNotAvailable], localizer[TextKeys.TrainingNotAvailable]);
    }
}

/// <summary>One training run in the history of the Training page.</summary>
public sealed class TrainingRunItemViewModel
{
    /// <param name="own">True for the run the page itself is running right now.</param>
    public TrainingRunItemViewModel(TrainingRunSummary run, bool own, ILocalizer localizer)
    {
        Run = run ?? throw new ArgumentNullException(nameof(run));
        ArgumentNullException.ThrowIfNull(localizer);

        var culture = localizer.Culture;
        var elsewhere = run.State == TrainingRunState.Running && !own;
        IsRunningElsewhere = elsewhere && run.IsLive;
        IsInterrupted = elsewhere && !run.IsLive;
        StateText = localizer[TrainingTexts.RunState(run.State, own, run.IsLive)];
        StartedText = localizer.Format(
            TextKeys.TrainingRunStarted,
            DateTime.SpecifyKind(run.StartedAtUtc, DateTimeKind.Utc).ToLocalTime().ToString("g", culture),
            run.StartedBy);
        DurationText = run.DurationMs is { } ms
            ? localizer.Format(TextKeys.TrainingRunDuration, TrainingTexts.Duration(TimeSpan.FromMilliseconds(ms), culture))
            : null;
        SettingsText = run.MaxMissRatePermille is { } missRate
            ? localizer.Format(TextKeys.TrainingRunSettings, run.Seed, (missRate / 10d).ToString("0.#", culture), run.TestOk + run.TestDefect)
            : localizer.Format(TextKeys.TrainingRunSettingsAutomatic, run.Seed, run.TestOk + run.TestDefect);
        WarningsText = run.EvaluationVerdict == EvaluationVerdict.Yellow
            ? localizer.Format(TextKeys.TrainingRunWarnings, run.EvaluationWarningCount)
            : null;
        ErrorText = run.State == TrainingRunState.Failed ? localizer[TrainingTexts.ErrorCode(run.ErrorCode)] : null;
        ModelText = run.ModelVersion is { } version ? localizer.Format(TextKeys.TrainingRunModel, version) : null;
    }

    public TrainingRunSummary Run { get; }

    public long TrainingRunId => Run.TrainingRunId;

    public TrainingRunState State => Run.State;

    /// <summary>Running in the database, not run by this window, and nobody renews its lease: the application went away during it.</summary>
    public bool IsInterrupted { get; }

    /// <summary>Running right now in another window of the application (its lease is being renewed).</summary>
    public bool IsRunningElsewhere { get; }

    public string StateText { get; }

    public string StartedText { get; }

    public string? DurationText { get; }

    public string SettingsText { get; }

    public string? WarningsText { get; }

    public string? ErrorText { get; }

    public string? ModelText { get; }

    public override string ToString() => StateText;
}

/// <summary>
/// The Training page (administrators only, docs/antrenare.md): the training gate of the chosen
/// project, the settings, Start / Stop with progress, the models with the numbers measured on
/// the fixed test set, making a model champion, and the history of the runs.
/// </summary>
/// <remarks>
/// The view-model lives as long as the main window (one scope per sign-in), so a training keeps
/// running while the user visits other pages or the screen is locked. Closing the window or
/// signing out cancels <see cref="DatasetPageViewModel.ScopeToken"/>, which stops it.
/// </remarks>
public sealed partial class TrainingViewModel : DatasetPageViewModel
{
    /// <summary>How often the elapsed time is refreshed while a training runs.</summary>
    internal static readonly TimeSpan ElapsedRefresh = TimeSpan.FromSeconds(1);

    private readonly IProjectService _projects;
    private readonly IDatasetEvaluationService _evaluation;
    private readonly ITrainingService _training;
    private readonly IDialogService _dialogs;
    private readonly IMlServerHost _server;
    private readonly ISystemAwake _awake;
    private readonly ProjectSelection _selection;
    private readonly TimeProvider _time;
    private readonly SynchronizationContext? _uiContext;
    private readonly Dictionary<int, string> _typeNames = [];

    private CancellationTokenSource? _trainingCancellation;
    private TrainingStage _stage;
    private long _trainingStarted;
    private long? _activeRunId;
    private TrainingReadiness _readiness;
    private TrainingModelDetailResult? _detail;
    private int? _settingsProjectId;
    private int _detailVersion;
    private bool _settingSelection;
    private bool _settingModel;

    /// <param name="dataset">The Dataset page of the same window: an evaluation it runs keeps an automatic re-training from starting.</param>
    public TrainingViewModel(
        IProjectService projects,
        IDatasetEvaluationService evaluation,
        ITrainingService training,
        IRetrainingService retraining,
        IDialogService dialogs,
        IMlServerHost server,
        ISessionGuard guard,
        ISystemAwake awake,
        ISessionContext session,
        InspectionActivity inspection,
        DatasetViewModel dataset,
        ProjectSelection selection,
        TimeProvider time,
        ILocalizer localizer,
        ViewScope scope,
        ILogger<TrainingViewModel> logger)
        : base(localizer, guard, scope, logger)
    {
        _projects = projects ?? throw new ArgumentNullException(nameof(projects));
        _evaluation = evaluation ?? throw new ArgumentNullException(nameof(evaluation));
        _training = training ?? throw new ArgumentNullException(nameof(training));
        _retraining = retraining ?? throw new ArgumentNullException(nameof(retraining));
        _session = session ?? throw new ArgumentNullException(nameof(session));
        _inspection = inspection ?? throw new ArgumentNullException(nameof(inspection));
        _dataset = dataset ?? throw new ArgumentNullException(nameof(dataset));
        _dialogs = dialogs ?? throw new ArgumentNullException(nameof(dialogs));
        _server = server ?? throw new ArgumentNullException(nameof(server));
        _awake = awake ?? throw new ArgumentNullException(nameof(awake));
        _selection = selection ?? throw new ArgumentNullException(nameof(selection));
        _time = time ?? throw new ArgumentNullException(nameof(time));

        // The view-model is created on the UI thread; the training service may ask for a new
        // session from another thread, and the session guard belongs to the UI thread.
        _uiContext = SynchronizationContext.Current;

        ApplyDefaultSettings(QualityThresholds.Default);
    }

    public override AppPage Page => AppPage.Training;

    public ObservableCollection<ProjectInfo> Projects { get; } = [];

    /// <summary>The models of the project, highest version first.</summary>
    public ObservableCollection<TrainingModelItemViewModel> Models { get; } = [];

    /// <summary>The training runs of the project, newest first.</summary>
    public ObservableCollection<TrainingRunItemViewModel> Runs { get; } = [];

    /// <summary>One line per active defect type of the selected model: how it did on the test set.</summary>
    public ObservableCollection<string> DefectTypeLines { get; } = [];

    /// <summary>The validation numbers of the selected model (out-of-fold, on the training part).</summary>
    public ObservableCollection<string> ValidationLines { get; } = [];

    /// <summary>
    /// What each threshold rule would have cost in validation: the automatic rule, then each
    /// allowed miss rate. Empty for reports that do not carry it.
    /// </summary>
    public ObservableCollection<TrainingTradeoffRowViewModel> TradeoffRows { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasProject), nameof(ReadinessText), nameof(ShowRetraining))]
    public partial ProjectInfo? SelectedProject { get; set; }

    public bool HasProject => SelectedProject is not null;

    /// <summary>False while something is running: the training belongs to the project it started on.</summary>
    public bool CanSelectProject => !IsBusy && !IsTraining;

    /// <summary>Whether the project may be trained, as its newest evaluation says.</summary>
    public TrainingReadiness Readiness => _readiness;

    public string ReadinessText => SelectedProject is null ? string.Empty : Localizer[EvaluationTexts.Readiness(_readiness)];

    /// <summary>The seed of the next run; a value the field could not read arrives as <see cref="int.MinValue"/>.</summary>
    [ObservableProperty]
    public partial int Seed { get; set; }

    /// <summary>
    /// How the threshold of the next run is chosen: false (the default) by the automatic rule,
    /// true by limiting the missed defects to <see cref="MaxMissRatePercent"/>.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsAutomaticThreshold), nameof(CanEditMissRate))]
    public partial bool IsMissRateLimited { get; set; }

    /// <summary>The other side of <see cref="IsMissRateLimited"/>, for the option that chooses it.</summary>
    public bool IsAutomaticThreshold
    {
        get => !IsMissRateLimited;
        set => IsMissRateLimited = !value;
    }

    /// <summary>
    /// The missed defects allowed when choosing the threshold, in percent with one decimal (1.0).
    /// Used only when <see cref="IsMissRateLimited"/>; kept while the automatic rule is chosen.
    /// </summary>
    [ObservableProperty]
    public partial double MaxMissRatePercent { get; set; }

    /// <summary>The rate can be typed only when it is used, and not while a training runs.</summary>
    public bool CanEditMissRate => IsMissRateLimited && !IsTraining;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSelectProject), nameof(TrainingStageText), nameof(ElapsedText), nameof(CanEditMissRate))]
    [NotifyCanExecuteChangedFor(nameof(CancelTrainingCommand))]
    public partial bool IsTraining { get; private set; }

    /// <summary>Progress of the running training, 0 to 1.</summary>
    [ObservableProperty]
    public partial double TrainingProgressValue { get; private set; }

    /// <summary>True in the stages without measurable progress (reading the database, the server starting, recording).</summary>
    public bool IsTrainingIndeterminate => _retrainingStage is { } stage && stage != RetrainingStage.Training
        ? _retrainingFraction is null
        : _stage is TrainingStage.Preparing or TrainingStage.StartingServer or TrainingStage.Saving;

    /// <summary>The stage of the training, or of the re-training, that runs in this window.</summary>
    public string TrainingStageText => !IsTraining
        ? string.Empty
        : _retrainingStage is { } stage
            ? RetrainingStageText(stage)
            : Localizer[TrainingTexts.Stage(_stage)];

    /// <summary>Time since the training started; computed when read, refreshed every second by a timer.</summary>
    public string ElapsedText => IsTraining
        ? Localizer.Format(TextKeys.TrainingElapsed, TrainingTexts.Duration(_time.GetElapsedTime(_trainingStarted), Localizer.Culture))
        : string.Empty;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(MakeChampionCommand))]
    public partial TrainingModelItemViewModel? SelectedModel { get; set; }

    public bool HasModels => Models.Count > 0;

    public bool HasRuns => Runs.Count > 0;

    public bool HasModelDetail => _detail?.Model is not null;

    /// <summary>The numbers of the selected model on the fixed test set (recomputed by the application).</summary>
    public string ModelTitleText => DetailItem?.Title ?? string.Empty;

    public string ModelCreatedText => DetailItem?.CreatedText ?? string.Empty;

    public string ModelTestImagesText => DetailItem?.TestImagesText ?? string.Empty;

    public string ModelAccuracyText => DetailItem?.AccuracyText ?? string.Empty;

    public string ModelMissedText => DetailItem?.MissedText ?? string.Empty;

    public string ModelFalseRejectsText => DetailItem?.FalseRejectsText ?? string.Empty;

    public string ModelAurocText => DetailItem?.AurocText ?? string.Empty;

    public string? ModelDatasetChangedText => DetailItem?.DatasetChangedText;

    /// <summary>
    /// What the measurement says about the target of the project. It says "met" only when the
    /// lower bound of the accuracy interval reaches the target; otherwise it gives the measured
    /// accuracy and why the test set cannot support the target yet.
    /// </summary>
    public string ModelTargetText => TargetStatement().Text;

    /// <summary>True only when the lower bound of the accuracy interval reaches the target.</summary>
    public bool IsTargetMet => TargetStatement().Met;

    public bool HasReport => _detail?.Report is not null;

    public string ModelThresholdText { get; private set; } = string.Empty;

    /// <summary>
    /// Set when the threshold of the selected model rejected many good parts in validation
    /// (<see cref="TrainingRules.RejectsManyGoodParts"/>); null otherwise.
    /// </summary>
    public string? FalseRejectWarningText { get; private set; }

    public bool HasTradeoff => TradeoffRows.Count > 0;

    private TrainingModelItemViewModel? DetailItem =>
        _detail?.Model is { } model ? new TrainingModelItemViewModel(model, Localizer) : null;

    public override async Task OnNavigatedToAsync()
    {
        // Whoever opens this page is about to need the ML server: it starts in the background
        // while the user chooses the settings, and stops again by itself if nothing is run.
        _server.Prestart();

        // A running training keeps the page as it is; it reloads everything when it ends.
        if (IsTraining)
        {
            return;
        }

        ClearMessages();
        await RunAsync(nameof(OnNavigatedToAsync), ReloadProjectsAsync);
    }

    [RelayCommand(CanExecute = nameof(CanRefresh))]
    public Task RefreshAsync()
    {
        ClearMessages();
        return RunAsync(nameof(RefreshAsync), ReloadProjectsAsync);
    }

    [RelayCommand(CanExecute = nameof(CanStartTraining))]
    public async Task StartTrainingAsync()
    {
        if (!CanStartTraining() || SelectedProject is not { } project)
        {
            return;
        }

        ClearMessages();
        if (ReadSettings() is not { } settings)
        {
            ErrorMessage = InvalidSettingsText();
            return;
        }

        // A yellow gate allows training, but the user decides with the warning in front of them.
        if (_readiness == TrainingReadiness.AllowedWithWarnings && !await _dialogs.ConfirmAsync(
                Localizer[TextKeys.TrainingConfirmWarningsTitle],
                Localizer[TextKeys.TrainingConfirmWarningsMessage],
                Localizer[TextKeys.TrainingConfirmWarningsConfirm],
                Localizer[TextKeys.CommonCancel],
                ScopeToken))
        {
            return;
        }

        if (IsTraining || IsBusy)
        {
            return;
        }

        // A training can outlast the time a session may stay idle, and the window may be locked
        // long before it ends: the session is kept alive until the result has been recorded. If
        // the session ends anyway, the window is locked instead of being left, and the training
        // waits for the next unlock to record its result (RenewSessionFromAnyThreadAsync).
        // Both handles are released as soon as the training has ended (below); "using" is only
        // the net under a path that never gets there.
        using var keepAlive = KeepSessionAlive();

        // It runs as long as it needs, usually unattended: the computer must not go to sleep under it.
        using var awake = _awake.KeepAwake();
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(ScopeToken);
        using var stopTimer = CancellationTokenSource.CreateLinkedTokenSource(cancellation.Token);
        _trainingCancellation = cancellation;
        _activeRunId = null;
        _trainingStarted = _time.GetTimestamp();
        TrainingProgressValue = 0;
        SetStage(TrainingStage.Preparing);
        IsTraining = true;
        OnBusyChanged();
        var timer = RefreshElapsedAsync(stopTimer.Token);

        // How the training itself failed, kept apart from the messages of the page: what a click
        // on a model or a refresh of the history said meanwhile is not the outcome of the training.
        TrainingRunResult? result = null;
        string? failure = null;
        var reload = Task.CompletedTask;
        try
        {
            result = await _training.TrainAsync(project.ProjectId, settings, new ProgressSink(this), RenewSessionFromAnyThreadAsync, cancellation.Token);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            result = new TrainingRunResult(TrainingStatus.Cancelled, null, null, null, null);
        }
        catch (MlServerException ex)
        {
            Logger.TrainingFailed(ex.Kind, ex);
            failure = Localizer[TextKeys.ForMlError(ex.Kind)];
        }
        catch (DataAccessException ex)
        {
            Logger.UiDatabaseError(nameof(StartTrainingAsync), ex);
            failure = Localizer[TextKeys.ErrorDatabase];
        }
        catch (StorageException ex)
        {
            Logger.DatasetStorageFailed(nameof(StartTrainingAsync), ex);
            failure = Localizer[TextKeys.DatasetErrorStorage];
        }
        finally
        {
            await stopTimer.CancelAsync();
            await timer;

            // The details of a model clicked during the training may still be loading. The page
            // stays "training" until they are done; then, in one step, the training ends and the
            // lists are read again (a new model, a new run in the history). In one step, so that
            // the reload is never skipped as busy and nothing else can be started in between.
            await WhenIdleAsync(() =>
            {
                _trainingCancellation = null;
                _activeRunId = null;
                IsTraining = false;
                TrainingProgressValue = 0;
                OnPropertyChanged(nameof(IsTrainingIndeterminate));
                OnBusyChanged();

                // The training has ended: nothing holds the session or keeps the computer awake
                // any more. Released in this step and not when the method returns: what follows
                // (the reload, the message about how it ended) may ask the session guard about
                // the session, and a session that has ended must then take the user to the login
                // screen, not lock the window for work that is over.
                keepAlive.Dispose();
                awake.Dispose();

                // A closing window shows nothing any more.
                if (!ScopeToken.IsCancellationRequested)
                {
                    reload = RunAsync(nameof(StartTrainingAsync), token => LoadProjectDataAsync(project, token, result?.ModelId));
                }
            });
        }

        await reload;
        if (ScopeToken.IsCancellationRequested)
        {
            return;
        }

        // How the training ended: shown even if the reload failed, and over whatever it said.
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
                await ShowTrainingResultAsync(result, ScopeToken);
            }
            catch (OperationCanceledException)
            {
                // The window closed meanwhile.
            }
        }
    }

    [RelayCommand(CanExecute = nameof(IsTraining))]
    public void CancelTraining() => _trainingCancellation?.Cancel();

    [RelayCommand(CanExecute = nameof(CanMakeChampion))]
    public async Task MakeChampionAsync()
    {
        if (!CanMakeChampion() || SelectedProject is not { } project || SelectedModel is not { } model)
        {
            return;
        }

        ClearMessages();
        await RunAsync(nameof(MakeChampionAsync), async token =>
        {
            if (!await _dialogs.ConfirmAsync(
                    Localizer[TextKeys.TrainingChampionConfirmTitle],
                    Localizer.Format(TextKeys.TrainingChampionConfirmMessage, model.Model.Version),
                    Localizer[TextKeys.TrainingMakeChampion],
                    Localizer[TextKeys.CommonCancel],
                    token))
            {
                return;
            }

            var status = await _training.SetChampionAsync(project.ProjectId, model.ModelId, token);
            if (status == DatasetStatus.Done)
            {
                await LoadProjectDataAsync(project, token, model.ModelId);
                InfoMessage = Localizer.Format(TextKeys.TrainingMessageChampion, model.Model.Version);
            }
            else
            {
                await ShowFailureAsync(status, nameof(MakeChampionAsync), token);
            }
        });
    }

    protected override void OnBusyChanged()
    {
        OnPropertyChanged(nameof(CanSelectProject));
        RefreshCommand.NotifyCanExecuteChanged();
        StartTrainingCommand.NotifyCanExecuteChanged();
        MakeChampionCommand.NotifyCanExecuteChanged();
        RetrainNowCommand.NotifyCanExecuteChanged();
        SaveRetrainThresholdCommand.NotifyCanExecuteChanged();
    }

    protected override void OnUiLanguageChanged()
    {
        RebuildModelItems();
        RebuildRunItems();
        RebuildDetailTexts();
        RebuildRetrainingItems();
        OnPropertyChanged(nameof(ReadinessText));
        OnPropertyChanged(nameof(TrainingStageText));
        OnPropertyChanged(nameof(ElapsedText));

        // Messages already on screen were built in the previous language.
        ClearMessages();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            // The window is going away: a training still running must not outlive it.
            _trainingCancellation?.Cancel();
        }

        base.Dispose(disposing);
    }

    private bool CanRefresh() => !IsBusy && !IsTraining;

    private bool CanStartTraining() =>
        !IsBusy && !IsTraining && SelectedProject is { IsArchived: false } && TrainingGate.AllowsTraining(_readiness);

    private bool CanMakeChampion() =>
        !IsBusy && !IsTraining && SelectedProject is { IsArchived: false } && SelectedModel is { IsChampion: false };

    /// <summary>
    /// What is wrong with the settings, in the words of the mode: with the automatic rule only
    /// the seed can be, so the miss rate (which is not used) is not mentioned.
    /// </summary>
    private string InvalidSettingsText() => IsMissRateLimited
        ? Localizer.Format(
            TextKeys.TrainingErrorInvalidSettings,
            TrainingRules.MinSeed,
            TrainingRules.MaxSeed,
            (TrainingRules.MinMissRatePermille / 10d).ToString("0.#", Localizer.Culture),
            (TrainingRules.MaxMissRatePermille / 10d).ToString("0.#", Localizer.Culture))
        : Localizer.Format(TextKeys.TrainingErrorInvalidSeed, TrainingRules.MinSeed, TrainingRules.MaxSeed);

    /// <summary>The settings chosen on the page, or null when they are outside the allowed ranges.</summary>
    private TrainingSettings? ReadSettings()
    {
        if (!IsMissRateLimited)
        {
            // The automatic rule: whatever the rate field holds is not used, so it is not judged.
            var automatic = new TrainingSettings(Seed, null);
            return TrainingRules.IsValid(automatic) ? automatic : null;
        }

        if (!double.IsFinite(MaxMissRatePercent) || MaxMissRatePercent is < 0 or > 100)
        {
            return null;
        }

        // One decimal at most: 1.25% is not silently changed into another number.
        var tenths = MaxMissRatePercent * 10;
        var permille = (int)Math.Round(tenths, MidpointRounding.AwayFromZero);
        if (Math.Abs(tenths - permille) > 1e-6)
        {
            return null;
        }

        var settings = new TrainingSettings(Seed, permille);
        return TrainingRules.IsValid(settings) ? settings : null;
    }

    /// <summary>
    /// The settings a project starts with: the default seed and the automatic rule. The rate
    /// field is filled with what the project's accuracy target allows, ready for a user who
    /// chooses to limit the missed defects instead.
    /// </summary>
    private void ApplyDefaultSettings(QualityThresholds thresholds)
    {
        var defaults = TrainingRules.Default;
        Seed = defaults.Seed;
        IsMissRateLimited = !defaults.IsAutomatic;
        MaxMissRatePercent = (defaults.MaxMissRatePermille ?? TrainingRules.DefaultMissRatePermille(thresholds)) / 10d;
    }

    private async Task ShowTrainingResultAsync(TrainingRunResult result, CancellationToken token)
    {
        switch (result.Status)
        {
            case TrainingStatus.Done:
                InfoMessage = Localizer.Format(
                    TextKeys.TrainingMessageDone,
                    result.Version ?? 0,
                    Localizer[TrainingTexts.ModelState(result.State ?? ModelState.Challenger)]);
                break;
            case TrainingStatus.Cancelled:
                InfoMessage = Localizer[TextKeys.TrainingMessageCancelled];
                break;
            case TrainingStatus.NotAuthorized:
                await ShowCommonFailureAsync(DatasetStatus.NotAuthorized, token);
                break;
            case TrainingStatus.NotFound:
                await ShowCommonFailureAsync(DatasetStatus.NotFound, token);
                break;
            case TrainingStatus.Archived:
                await ShowCommonFailureAsync(DatasetStatus.Archived, token);
                break;
            case TrainingStatus.InvalidSettings:
                ErrorMessage = InvalidSettingsText();
                break;
            case TrainingStatus.TooManyImages:
                ErrorMessage = Localizer.Format(TextKeys.TrainingErrorTooManyImages, TrainingRules.MaxImages);
                break;
            default:
                ErrorMessage = Localizer[TrainingTexts.Failure(result.Status) ?? TextKeys.TrainingErrorFailed];
                break;
        }
    }

    private async Task ShowFailureAsync(DatasetStatus status, string operation, CancellationToken token)
    {
        if (await ShowCommonFailureAsync(status, token))
        {
            return;
        }

        Logger.UiUnexpectedStatus(operation, status.ToString());
        ErrorMessage = Localizer[TextKeys.ErrorGeneric];
    }

    private async Task ReloadProjectsAsync(CancellationToken token)
    {
        // Archived projects are listed too, so their models can still be looked at.
        var result = await _projects.ListAsync(includeArchived: true, token);
        if (result.Status != DatasetStatus.Done)
        {
            ReplaceProjects([]);
            SetProject(null);
            await ShowFailureAsync(result.Status, nameof(ReloadProjectsAsync), token);
            return;
        }

        var wantedId = await _selection.GetProjectIdAsync(token) ?? SelectedProject?.ProjectId;
        ReplaceProjects(result.Projects);
        var selected = result.Projects.FirstOrDefault(p => p.ProjectId == wantedId)
            ?? (result.Projects.Count == 1 ? result.Projects[0] : null);
        _selection.ProjectId = selected?.ProjectId ?? _selection.ProjectId;
        SetProject(selected);
        if (selected is not null)
        {
            await LoadProjectDataAsync(selected, token);
        }
    }

    /// <summary>Replaces the list of projects without taking the cleared selection of a bound list for a choice of the user.</summary>
    private void ReplaceProjects(IReadOnlyList<ProjectInfo> projects)
    {
        _settingSelection = true;
        try
        {
            Projects.Clear();
            foreach (var project in projects)
            {
                Projects.Add(project);
            }
        }
        finally
        {
            _settingSelection = false;
        }
    }

    /// <summary>Sets the selection without starting the load the property setter starts.</summary>
    private void SetProject(ProjectInfo? project)
    {
        _settingSelection = true;
        try
        {
            SelectedProject = project;
        }
        finally
        {
            _settingSelection = false;
        }

        if (project is null || project.ProjectId != _settingsProjectId)
        {
            ClearProjectData();
        }

        OnBusyChanged();
    }

    private void ClearProjectData()
    {
        _detailVersion++;
        _typeNames.Clear();
        _readiness = TrainingReadiness.NotEvaluated;
        _settingModel = true;
        try
        {
            Models.Clear();
            SelectedModel = null;
        }
        finally
        {
            _settingModel = false;
        }

        Runs.Clear();
        ShowDetail(null);
        ClearRetrainingData();
        OnPropertyChanged(nameof(Readiness));
        OnPropertyChanged(nameof(ReadinessText));
        OnPropertyChanged(nameof(HasModels));
        OnPropertyChanged(nameof(HasRuns));
    }

    /// <summary>
    /// Reads the gate, the defect type names, the models and the runs of the project, and shows
    /// the details of <paramref name="selectModelId"/> (or of the model selected before, or of the champion).
    /// </summary>
    private async Task LoadProjectDataAsync(ProjectInfo project, CancellationToken token, long? selectModelId = null)
    {
        if (project.ProjectId != _settingsProjectId)
        {
            // A project chosen anew starts with its own defaults.
            _settingsProjectId = project.ProjectId;
            ApplyDefaultSettings(project.Thresholds);
        }

        var history = await _evaluation.ListAsync(project.ProjectId, token);
        if (SelectedProject?.ProjectId != project.ProjectId)
        {
            return;
        }

        if (history.Status != DatasetStatus.Done)
        {
            ClearProjectData();
            await ShowFailureAsync(history.Status, nameof(LoadProjectDataAsync), token);
            return;
        }

        _readiness = history.Readiness;
        OnPropertyChanged(nameof(Readiness));
        OnPropertyChanged(nameof(ReadinessText));
        OnBusyChanged();

        var types = await _projects.ListDefectTypesAsync(project.ProjectId, token);
        _typeNames.Clear();
        if (types.Status == DatasetStatus.Done)
        {
            foreach (var type in types.Types)
            {
                _typeNames[type.ClassIndex] = type.Name;
            }
        }

        var runs = await _training.ListRunsAsync(project.ProjectId, token);
        var models = await _training.ListModelsAsync(project.ProjectId, token);
        if (SelectedProject?.ProjectId != project.ProjectId)
        {
            return;
        }

        _runs = runs.Status == DatasetStatus.Done ? runs.Runs : [];
        RebuildRunItems();

        var wanted = selectModelId ?? SelectedModel?.ModelId;
        _models = models.Status == DatasetStatus.Done ? models.Models : [];
        RebuildModelItems(wanted, preferChampion: true);

        if (runs.Status != DatasetStatus.Done || models.Status != DatasetStatus.Done)
        {
            ShowDetail(null);
            await ShowFailureAsync(runs.Status != DatasetStatus.Done ? runs.Status : models.Status, nameof(LoadProjectDataAsync), token);
            return;
        }

        if (SelectedModel is { } selected)
        {
            await LoadDetailAsync(selected.ModelId, ++_detailVersion, token);
        }
        else
        {
            ShowDetail(null);
        }

        await LoadRetrainingDataAsync(project, token);
    }

    private IReadOnlyList<TrainingRunSummary> _runs = [];
    private IReadOnlyList<TrainingModelSummary> _models = [];

    private void RebuildRunItems()
    {
        Runs.Clear();
        foreach (var run in _runs)
        {
            // At most one run of a project is running; it is ours only while this window runs it.
            // Otherwise it runs in another window (its lease is renewed) or was interrupted.
            var own = IsTraining && run.TrainingRunId == _activeRunId;
            Runs.Add(new TrainingRunItemViewModel(run, own, Localizer));
        }

        OnPropertyChanged(nameof(HasRuns));
    }

    private void RebuildModelItems(long? wantedId = null, bool preferChampion = false)
    {
        wantedId ??= SelectedModel?.ModelId;
        TrainingModelItemViewModel? selected = null;
        _settingModel = true;
        try
        {
            Models.Clear();
            foreach (var model in _models)
            {
                var item = new TrainingModelItemViewModel(model, Localizer);
                Models.Add(item);
                if (model.ModelId == wantedId)
                {
                    selected = item;
                }
            }

            if (selected is null && preferChampion)
            {
                selected = Models.FirstOrDefault(m => m.IsChampion) ?? Models.FirstOrDefault();
            }

            SelectedModel = selected;
        }
        finally
        {
            _settingModel = false;
        }

        OnPropertyChanged(nameof(HasModels));
        OnChampionKnown();
    }

    private async Task LoadDetailAsync(long modelId, int version, CancellationToken token)
    {
        var detail = await _training.GetModelAsync(modelId, token);
        if (version != _detailVersion)
        {
            return;
        }

        if (detail.Status != DatasetStatus.Done)
        {
            ShowDetail(null);
            await ShowFailureAsync(detail.Status, nameof(LoadDetailAsync), token);
            return;
        }

        ShowDetail(detail);
        if (detail.Report is null)
        {
            ErrorMessage = Localizer[TextKeys.TrainingErrorReportUnreadable];
        }
    }

    private void ShowDetail(TrainingModelDetailResult? detail)
    {
        _detail = detail;
        RebuildDetailTexts();
    }

    /// <summary>Everything of the selected model that is text: rebuilt when the model or the language changes.</summary>
    private void RebuildDetailTexts()
    {
        DefectTypeLines.Clear();
        ValidationLines.Clear();
        TradeoffRows.Clear();
        ModelThresholdText = string.Empty;
        FalseRejectWarningText = null;
        var culture = Localizer.Culture;
        if (_detail?.Report is { } report)
        {
            foreach (var type in report.Test.DefectTypes)
            {
                var name = _typeNames.TryGetValue(type.ClassIndex, out var known)
                    ? known
                    : Localizer.Format(TextKeys.EvalUnknownType, type.ClassIndex);
                DefectTypeLines.Add(Localizer.Format(
                    TextKeys.TrainingDefectTypeLine,
                    name,
                    type.Images,
                    type.Detected,
                    type.TypeCorrect,
                    type.Iou is { } iou ? TrainingTexts.Score(iou, culture) : Localizer[TextKeys.TrainingNotAvailable]));
            }

            var validation = report.Validation;
            ValidationLines.Add(Localizer.Format(TextKeys.TrainingValidationImages, validation.Images, validation.Ok, validation.Defect, validation.Folds));
            ValidationLines.Add(Localizer.Format(
                TextKeys.TrainingValidationAuroc,
                TrainingTexts.Score(validation.Auroc, culture),
                TrainingTexts.Score(validation.ModelAuroc.Patchcore, culture),
                TrainingTexts.Score(validation.ModelAuroc.Segformer, culture),
                TrainingTexts.Score(validation.ModelAuroc.Unetpp, culture)));
            ModelThresholdText = validation.MaxMissRatePermille is { } missRate
                ? Localizer.Format(
                    TextKeys.TrainingValidationThreshold,
                    TrainingTexts.Score(validation.Threshold, culture),
                    (missRate / 10d).ToString("0.#", culture),
                    validation.Missed,
                    validation.FalseRejects)
                : Localizer.Format(
                    TextKeys.TrainingValidationThresholdAutomatic,
                    TrainingTexts.Score(validation.Threshold, culture),
                    validation.Missed,
                    validation.FalseRejects);

            if (TrainingRules.RejectsManyGoodParts(validation))
            {
                FalseRejectWarningText = Localizer.Format(
                    TrainingTexts.FalseRejectWarning(validation.MaxMissRatePermille),
                    validation.FalseRejects,
                    validation.Ok,
                    TrainingTexts.Percent((double)validation.FalseRejects / validation.Ok, culture));
            }

            // The automatic rule first (reports from engine 0.10.0 on carry it), then the rates.
            if (validation is { Tradeoff: not null, Balanced: { } balanced })
            {
                TradeoffRows.Add(new TrainingTradeoffRowViewModel(balanced, validation, Localizer));
            }

            foreach (var row in validation.Tradeoff ?? [])
            {
                TradeoffRows.Add(new TrainingTradeoffRowViewModel(row, validation, Localizer));
            }
        }

        OnPropertyChanged(nameof(HasModelDetail));
        OnPropertyChanged(nameof(HasReport));
        OnPropertyChanged(nameof(ModelTitleText));
        OnPropertyChanged(nameof(ModelCreatedText));
        OnPropertyChanged(nameof(ModelTestImagesText));
        OnPropertyChanged(nameof(ModelAccuracyText));
        OnPropertyChanged(nameof(ModelMissedText));
        OnPropertyChanged(nameof(ModelFalseRejectsText));
        OnPropertyChanged(nameof(ModelAurocText));
        OnPropertyChanged(nameof(ModelDatasetChangedText));
        OnPropertyChanged(nameof(ModelTargetText));
        OnPropertyChanged(nameof(IsTargetMet));
        OnPropertyChanged(nameof(ModelThresholdText));
        OnPropertyChanged(nameof(FalseRejectWarningText));
        OnPropertyChanged(nameof(HasTradeoff));
    }

    private (string Text, bool Met) TargetStatement()
    {
        if (_detail?.Model is not { } model || model.Metrics.Accuracy is not { } accuracy)
        {
            return (string.Empty, false);
        }

        var culture = Localizer.Culture;
        var targetPermille = (SelectedProject?.Thresholds ?? QualityThresholds.Default).TargetAccuracyPermille;
        var target = TrainingTexts.Target(targetPermille, culture);
        if (TrainingMetrics.TargetSupported(accuracy.Low, targetPermille))
        {
            return (Localizer.Format(TextKeys.TrainingTargetMet, target, TrainingTexts.PercentDown(accuracy.Low, culture)), true);
        }

        var needed = TrainingMetrics.MinTestImagesForTarget(targetPermille);
        var images = model.Metrics.Images;
        if (images < needed)
        {
            return (Localizer.Format(
                TextKeys.TrainingTargetTestSetTooSmall,
                target,
                TrainingTexts.Percent(accuracy.Value, culture),
                TrainingTexts.PercentDown(accuracy.Low, culture),
                TrainingTexts.PercentUp(accuracy.High, culture),
                images,
                needed), false);
        }

        return (Localizer.Format(
            TextKeys.TrainingTargetNotSupported,
            target,
            TrainingTexts.Percent(accuracy.Value, culture),
            TrainingTexts.PercentDown(accuracy.Low, culture)), false);
    }

    private void SetStage(TrainingStage stage)
    {
        _stage = stage;
        OnPropertyChanged(nameof(TrainingStageText));
        OnPropertyChanged(nameof(IsTrainingIndeterminate));
    }

    private void OnTrainingProgress(TrainingProgress progress)
    {
        TrainingProgressValue = Math.Clamp(progress.Fraction, 0d, 1d);
        if (progress.Stage != _stage)
        {
            SetStage(progress.Stage);
        }

        if (progress.TrainingRunId is { } runId && _activeRunId != runId)
        {
            // The run is recorded: the history now has it as running, and the one before it as abandoned.
            _activeRunId = runId;
            if (SelectedProject is { } project)
            {
                _ = RefreshRunsOfTrainingAsync(project.ProjectId, runId);
            }
        }
    }

    /// <summary>
    /// Reads the history again while a training runs. Outside the busy flag and without messages:
    /// a failure here is only logged, since it says nothing about the training, and everything is
    /// read again when the training ends. Never throws.
    /// </summary>
    private async Task RefreshRunsOfTrainingAsync(int projectId, long runId)
    {
        try
        {
            var runs = await _training.ListRunsAsync(projectId, ScopeToken);

            // Only while that training is still the one running: an answer that arrives later
            // would put an older list over the one read at the end.
            if (runs.Status == DatasetStatus.Done && IsTraining && _activeRunId == runId && SelectedProject?.ProjectId == projectId)
            {
                _runs = runs.Runs;
                RebuildRunItems();
            }
        }
        catch (DataAccessException ex)
        {
            Logger.UiDatabaseError(nameof(RefreshRunsOfTrainingAsync), ex);
        }
        catch (OperationCanceledException)
        {
            // The window was closed meanwhile.
        }
    }

    /// <summary>
    /// What the training service awaits when its result was refused for want of a valid session
    /// (<see cref="ITrainingService.TrainAsync"/>): true once the user has signed in again. The
    /// service may call it from any thread; the session guard is asked on the UI thread, where it
    /// lives. A cancelled wait is false. The guard promises not to throw; if it does, the service
    /// hears of it and takes it for "nobody signed in again".
    /// </summary>
    private async Task<bool> RenewSessionFromAnyThreadAsync(CancellationToken token)
    {
        try
        {
            if (_uiContext is not { } context)
            {
                // No context to go back to (a test without one): the calling thread is as good as any.
                return await RenewSessionAsync(token).ConfigureAwait(false);
            }

            var answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            context.Post(_ => _ = ForwardRenewalAsync(answer, token), null);

            // The token is watched here too: a window that is going away may never run what was posted.
            return await answer.Task.WaitAsync(token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    /// <summary>Asks the session guard on the thread it was posted to and hands the answer over. Never throws.</summary>
    private async Task ForwardRenewalAsync(TaskCompletionSource<bool> answer, CancellationToken token)
    {
        try
        {
            answer.TrySetResult(await RenewSessionAsync(token));
        }
        catch (OperationCanceledException)
        {
            answer.TrySetResult(false);
        }
        catch (Exception ex)
        {
            // The guard promises not to throw; whoever waits for the answer must hear of it if it does.
            answer.TrySetException(ex);
        }
    }

    /// <summary>Raises the change of <see cref="ElapsedText"/> once a second until stopped. Never throws.</summary>
    private async Task RefreshElapsedAsync(CancellationToken stop)
    {
        try
        {
            using var timer = new PeriodicTimer(ElapsedRefresh, _time);
            while (await timer.WaitForNextTickAsync(stop))
            {
                OnPropertyChanged(nameof(ElapsedText));
            }
        }
        catch (OperationCanceledException)
        {
            // The training ended.
        }
    }

    partial void OnIsTrainingChanged(bool value) => RebuildRunItems();

    partial void OnSelectedProjectChanged(ProjectInfo? value)
    {
        if (_settingSelection)
        {
            return;
        }

        // Chosen by the user from the list of projects: remembered for the other pages too.
        _selection.ProjectId = value?.ProjectId;
        ClearProjectData();
        OnBusyChanged();
        if (value is not null)
        {
            ClearMessages();
            _ = RunAsync(nameof(OnSelectedProjectChanged), token => LoadProjectDataAsync(value, token));
        }
    }

    partial void OnSelectedModelChanged(TrainingModelItemViewModel? value)
    {
        if (_settingModel || value is null)
        {
            return;
        }

        // Chosen by the user from the list of models.
        var version = ++_detailVersion;
        ErrorMessage = null;
        _ = LoadChosenDetailAsync(value.ModelId, version);
    }

    /// <summary>
    /// Loads the details of the model the user chose, after whatever the page is doing: the choice
    /// is not dropped because the page was busy. A newer choice or a reload replaces it. Never throws.
    /// </summary>
    private async Task LoadChosenDetailAsync(long modelId, int version)
    {
        var load = Task.CompletedTask;
        await WhenIdleAsync(() =>
        {
            if (version == _detailVersion)
            {
                load = RunAsync(nameof(LoadDetailAsync), token => LoadDetailAsync(modelId, version, token));
            }
        });
        await load;
    }

    /// <summary>Reports on the calling thread, which is the UI thread: the service resumes on the caller's context.</summary>
    private sealed class ProgressSink(TrainingViewModel owner) : IProgress<TrainingProgress>
    {
        public void Report(TrainingProgress value) => owner.OnTrainingProgress(value);
    }
}
