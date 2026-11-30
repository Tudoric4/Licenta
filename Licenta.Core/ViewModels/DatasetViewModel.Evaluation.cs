using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Licenta.Core.Dataset;
using Licenta.Core.Evaluation;
using Licenta.Core.Logging;
using Licenta.Core.Ml;
using Licenta.Core.Ui;

namespace Licenta.Core.ViewModels;

/// <summary>One thing the evaluation found, as shown in the list of the Evaluation tab.</summary>
public sealed class FindingItemViewModel
{
    public FindingItemViewModel(EvaluationFinding finding, string title, string? advice, string severityText, string? imagesText)
    {
        Finding = finding ?? throw new ArgumentNullException(nameof(finding));
        Title = title ?? throw new ArgumentNullException(nameof(title));
        Advice = advice;
        SeverityText = severityText ?? throw new ArgumentNullException(nameof(severityText));
        ImagesText = imagesText;
    }

    public EvaluationFinding Finding { get; }

    public FindingSeverity Severity => Finding.Severity;

    /// <summary>What was found.</summary>
    public string Title { get; }

    /// <summary>What to do about it; null when there is nothing to recommend.</summary>
    public string? Advice { get; }

    public bool HasAdvice => !string.IsNullOrEmpty(Advice);

    /// <summary>"Error", "Warning" or "Note", for assistive technology (the colour alone says nothing to it).</summary>
    public string SeverityText { get; }

    /// <summary>The caption of the button that shows the images of this finding in the list; null without images.</summary>
    public string? ImagesText { get; }

    public bool HasImages => Finding.ImageIds.Count > 0;

    /// <summary>Severity and title: what assistive technology reads for the row.</summary>
    public override string ToString() => $"{SeverityText}: {Title}";
}

/// <summary>One stored evaluation in the history list.</summary>
public sealed class EvaluationHistoryItemViewModel
{
    public EvaluationHistoryItemViewModel(EvaluationHistoryItem item, string text)
    {
        Item = item ?? throw new ArgumentNullException(nameof(item));
        Text = text ?? throw new ArgumentNullException(nameof(text));
    }

    public EvaluationHistoryItem Item { get; }

    public long EvaluationId => Item.EvaluationId;

    public EvaluationVerdict Verdict => Item.Verdict;

    /// <summary>Date, score, verdict and who ran it, on one line.</summary>
    public string Text { get; }

    public override string ToString() => Text;
}

// The Evaluation tab of the Dataset page (docs/evaluare-dataset.md): run an evaluation with
// progress and cancellation, show the report and the history, and show in the list the images a
// finding is about.
public sealed partial class DatasetViewModel
{
    private readonly IDatasetEvaluationService _evaluation;
    private readonly Dictionary<int, string> _typeNames = [];
    private HashSet<long> _findingImageIds = [];
    private CancellationTokenSource? _evaluationCancellation;
    private EvaluationReport? _report;
    private EvaluationHistoryItem? _reportItem;
    private TrainingReadiness _readiness;
    private EvaluationStage _evaluationStage;
    private bool _datasetChangedSinceList;
    private int _reportVersion;
    private bool _settingEvaluation;

    /// <summary>The stored evaluations of the project, newest first.</summary>
    public ObservableCollection<EvaluationHistoryItemViewModel> EvaluationHistory { get; } = [];

    /// <summary>What the shown evaluation found: errors first, then warnings, then notes.</summary>
    public ObservableCollection<FindingItemViewModel> Findings { get; } = [];

    /// <summary>One line per group of checks: its score, or why it did not run.</summary>
    public ObservableCollection<string> GroupLines { get; } = [];

    /// <summary>The points of the learning curve, one line each; empty when the estimate did not run.</summary>
    public ObservableCollection<string> EstimateLines { get; } = [];

    [ObservableProperty]
    public partial bool IsEvaluating { get; private set; }

    /// <summary>Progress of the running evaluation, 0 to 1.</summary>
    [ObservableProperty]
    public partial double EvaluationProgressValue { get; private set; }

    /// <summary>True in the stages without measurable progress (reading the database, the server starting, saving).</summary>
    public bool IsEvaluationIndeterminate =>
        _evaluationStage is EvaluationStage.Preparing or EvaluationStage.StartingServer or EvaluationStage.Saving;

    public string EvaluationStageText => IsEvaluating ? Localizer[EvaluationTexts.Stage(_evaluationStage)] : string.Empty;

    /// <summary>The evaluation shown; choosing another one from the history loads its report.</summary>
    [ObservableProperty]
    public partial EvaluationHistoryItemViewModel? SelectedEvaluation { get; set; }

    public bool HasReport => _report is not null;

    public bool HasEstimate => EstimateLines.Count > 0;

    /// <summary>True when an evaluation is shown and it found nothing at all.</summary>
    public bool ShowNoFindings => _report is not null && Findings.Count == 0;

    /// <summary>The verdict of the shown evaluation; null while none is shown. The view colours the banner by it.</summary>
    public EvaluationVerdict? ReportVerdict => _report?.Verdict;

    public string ReportVerdictText => _report is { } report ? Localizer[EvaluationTexts.Verdict(report.Verdict)] : string.Empty;

    public string ReportScoreText => _report is { } report ? Localizer.Format(TextKeys.EvalScore, report.Score) : string.Empty;

    /// <summary>When, by whom, on how many images, and whether the dataset changed since.</summary>
    public string ReportHeaderText
    {
        get
        {
            if (_report is null || _reportItem is not { } item)
            {
                return string.Empty;
            }

            var header = Localizer.Format(
                TextKeys.EvalReportHeader,
                DateTime.SpecifyKind(item.CreatedAtUtc, DateTimeKind.Utc).ToLocalTime().ToString("g", Localizer.Culture),
                item.CreatedBy,
                item.ImageCount);
            var current = item.IsCurrent && !(_datasetChangedSinceList && IsNewest(item));
            return Localizer.Format(TextKeys.CommonSentences, header, Localizer[current ? TextKeys.EvalStateCurrent : TextKeys.EvalStateOutdated]);
        }
    }

    public string EstimateTargetText => _report?.Estimate is { } estimate
        ? Localizer.Format(TextKeys.EvalEstimateTarget, (estimate.Target * 100).ToString("0.#", Localizer.Culture))
        : string.Empty;

    /// <summary>Whether the project may be trained, as its newest evaluation says.</summary>
    public TrainingReadiness Readiness => _readiness;

    public string ReadinessText => SelectedProject is null ? string.Empty : Localizer[EvaluationTexts.Readiness(_readiness)];

    [RelayCommand(CanExecute = nameof(CanEvaluate))]
    public async Task EvaluateAsync()
    {
        if (!CanEvaluate() || SelectedProject is not { } project)
        {
            return;
        }

        ClearMessages();
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(ScopeToken);
        _evaluationCancellation = cancellation;
        EvaluationProgressValue = 0;
        SetEvaluationStage(EvaluationStage.Preparing);
        IsEvaluating = true;
        try
        {
            await RunAsync(nameof(EvaluateAsync), async token =>
            {
                // The evaluation reads the masks from disk: what is drawn but not saved would be ignored.
                if (Mask is { IsDirty: true } && SelectedImage is { IsDefect: true } && !await SaveCurrentMaskAsync(token))
                {
                    return;
                }

                EvaluationRunResult result;
                try
                {
                    result = await _evaluation.EvaluateAsync(project.ProjectId, new EvaluationProgressSink(this), cancellation.Token);
                }
                catch (OperationCanceledException) when (!ScopeToken.IsCancellationRequested)
                {
                    InfoMessage = Localizer[TextKeys.EvalMessageCancelled];
                    return;
                }
                catch (MlServerException ex)
                {
                    Logger.EvaluationFailed(ex.Kind, ex);
                    ErrorMessage = Localizer[TextKeys.ForMlError(ex.Kind)];
                    return;
                }

                await ShowEvaluationResultAsync(project, result, token);
            });
        }
        finally
        {
            IsEvaluating = false;
            _evaluationCancellation = null;
            EvaluationProgressValue = 0;
            OnPropertyChanged(nameof(EvaluationStageText));
        }
    }

    [RelayCommand]
    public void CancelEvaluation() => _evaluationCancellation?.Cancel();

    /// <summary>Shows in the list only the images the finding is about.</summary>
    [RelayCommand]
    public void ShowFindingImages(FindingItemViewModel? finding)
    {
        if (finding is not { HasImages: true })
        {
            return;
        }

        _findingImageIds = [.. finding.Finding.ImageIds];
        if (Filter == ImageFilter.Finding)
        {
            ApplyFilter(SelectedImage?.ImageId);
        }
        else
        {
            Filter = ImageFilter.Finding;
        }
    }

    private bool CanEvaluate() => !IsBusy && !IsImporting && CanChangeProject;

    private bool IsNewest(EvaluationHistoryItem item) => EvaluationHistory.Count > 0 && EvaluationHistory[0].EvaluationId == item.EvaluationId;

    private async Task ShowEvaluationResultAsync(ProjectInfo project, EvaluationRunResult result, CancellationToken token)
    {
        switch (result.Status)
        {
            case EvaluationStatus.Done when result.Report is { } report:
                await LoadEvaluationsAsync(project, token, report);
                InfoMessage = Localizer.Format(TextKeys.EvalMessageDone, report.Score, Localizer[EvaluationTexts.Verdict(report.Verdict)]);
                break;
            case EvaluationStatus.NotAuthorized:
                await ShowCommonFailureAsync(DatasetStatus.NotAuthorized, token);
                break;
            case EvaluationStatus.NotFound:
                await ShowCommonFailureAsync(DatasetStatus.NotFound, token);
                break;
            case EvaluationStatus.Archived:
                await ShowCommonFailureAsync(DatasetStatus.Archived, token);
                break;
            case EvaluationStatus.DatasetChanged:
                ErrorMessage = Localizer[TextKeys.EvalErrorDatasetChanged];
                break;
            case EvaluationStatus.TooManyImages:
                ErrorMessage = Localizer.Format(TextKeys.EvalErrorTooManyImages, EvaluationLimits.MaxImages);
                break;
            default:
                ErrorMessage = Localizer[TextKeys.EvalErrorFailed];
                break;
        }
    }

    /// <summary>
    /// Reads the history of the project and shows its newest evaluation. <paramref name="newest"/>
    /// is the report of the evaluation that just finished, when there is one, so it is not read back.
    /// </summary>
    private async Task LoadEvaluationsAsync(ProjectInfo project, CancellationToken token, EvaluationReport? newest = null)
    {
        var history = await _evaluation.ListAsync(project.ProjectId, token);
        if (SelectedProject?.ProjectId != project.ProjectId)
        {
            return;
        }

        _datasetChangedSinceList = false;
        var items = history.Status == DatasetStatus.Done ? history.Evaluations : [];
        _readiness = TrainingGate.From(items);

        var version = ++_reportVersion;
        _settingEvaluation = true;
        try
        {
            EvaluationHistory.Clear();
            foreach (var item in items)
            {
                EvaluationHistory.Add(new EvaluationHistoryItemViewModel(item, HistoryText(item)));
            }

            SelectedEvaluation = EvaluationHistory.Count > 0 ? EvaluationHistory[0] : null;
        }
        finally
        {
            _settingEvaluation = false;
        }

        if (history.Status != DatasetStatus.Done)
        {
            ShowReport(null, null);
            await ShowFailureAsync(history.Status, nameof(LoadEvaluationsAsync), token);
            return;
        }

        if (items.Count == 0)
        {
            ShowReport(null, null);
            return;
        }

        if (newest is not null)
        {
            ShowReport(items[0], newest);
            return;
        }

        await LoadReportAsync(items[0], version, token);
    }

    private async Task LoadReportAsync(EvaluationHistoryItem item, int version, CancellationToken token)
    {
        var detail = await _evaluation.GetAsync(item.EvaluationId, token);
        if (version != _reportVersion)
        {
            return;
        }

        if (detail.Status != DatasetStatus.Done)
        {
            ShowReport(null, null);
            await ShowFailureAsync(detail.Status, nameof(LoadReportAsync), token);
            return;
        }

        ShowReport(item, detail.Report);
        if (detail.Report is null)
        {
            ErrorMessage = Localizer[TextKeys.EvalErrorReportUnreadable];
        }
    }

    private void ShowReport(EvaluationHistoryItem? item, EvaluationReport? report)
    {
        _reportItem = report is null ? null : item;
        _report = report;
        RebuildReportTexts();
    }

    /// <summary>Everything of the report that is text: rebuilt when the report or the language changes.</summary>
    private void RebuildReportTexts()
    {
        Findings.Clear();
        GroupLines.Clear();
        EstimateLines.Clear();

        if (_report is { } report)
        {
            var testPercent = SelectedProject?.TestPercent ?? DatasetRules.DefaultTestPercent;
            foreach (var finding in report.Findings)
            {
                var (title, advice) = EvaluationTexts.Describe(finding, Localizer, TypeName, testPercent);
                string? imagesText = null;
                if (finding.ImageIds.Count > 0)
                {
                    imagesText = finding.ImageCount > finding.ImageIds.Count
                        ? Localizer.Format(TextKeys.EvalShowImagesPartial, finding.ImageIds.Count, finding.ImageCount)
                        : Localizer.Format(TextKeys.EvalShowImages, finding.ImageIds.Count);
                }

                Findings.Add(new FindingItemViewModel(finding, title, advice, Localizer[EvaluationTexts.Severity(finding.Severity)], imagesText));
            }

            foreach (var group in report.Groups)
            {
                var name = Localizer[EvaluationTexts.Group(group.Group)];
                GroupLines.Add(group.Ran
                    ? Localizer.Format(TextKeys.EvalGroupScore, name, group.Score ?? 0)
                    : Localizer.Format(TextKeys.EvalGroupNotRun, name, Localizer[EvaluationTexts.SkipReason(group.SkipReason)]));
            }

            if (report.Estimate is { } estimate)
            {
                foreach (var point in estimate.Points)
                {
                    EstimateLines.Add(Localizer.Format(
                        TextKeys.EvalEstimatePoint,
                        point.OkTrainImages,
                        (point.Value * 100).ToString("0.0", Localizer.Culture)));
                }
            }
        }

        OnPropertyChanged(nameof(HasReport));
        OnPropertyChanged(nameof(HasEstimate));
        OnPropertyChanged(nameof(ShowNoFindings));
        OnPropertyChanged(nameof(ReportVerdict));
        OnPropertyChanged(nameof(ReportVerdictText));
        OnPropertyChanged(nameof(ReportScoreText));
        OnPropertyChanged(nameof(ReportHeaderText));
        OnPropertyChanged(nameof(EstimateTargetText));
        OnPropertyChanged(nameof(Readiness));
        OnPropertyChanged(nameof(ReadinessText));
    }

    private string HistoryText(EvaluationHistoryItem item) => Localizer.Format(
        TextKeys.EvalHistoryItem,
        DateTime.SpecifyKind(item.CreatedAtUtc, DateTimeKind.Utc).ToLocalTime().ToString("g", Localizer.Culture),
        item.Score,
        Localizer[EvaluationTexts.Verdict(item.Verdict)],
        item.CreatedBy);

    private string? TypeName(int classIndex) => _typeNames.GetValueOrDefault(classIndex);

    /// <summary>
    /// Called after anything that changes the dataset from this page: the newest evaluation no
    /// longer describes it. The database decides this again whenever the history is read.
    /// </summary>
    private void MarkEvaluationOutdated()
    {
        if (EvaluationHistory.Count == 0)
        {
            return;
        }

        _datasetChangedSinceList = true;
        _readiness = TrainingReadiness.Outdated;
        OnPropertyChanged(nameof(Readiness));
        OnPropertyChanged(nameof(ReadinessText));
        OnPropertyChanged(nameof(ReportHeaderText));
    }

    private void ClearEvaluation()
    {
        _reportVersion++;
        _typeNames.Clear();
        _findingImageIds = [];
        _datasetChangedSinceList = false;
        _readiness = TrainingReadiness.NotEvaluated;
        _settingEvaluation = true;
        try
        {
            EvaluationHistory.Clear();
            SelectedEvaluation = null;
        }
        finally
        {
            _settingEvaluation = false;
        }

        ShowReport(null, null);
    }

    private void RefreshEvaluationTexts()
    {
        // Entries are replaced, so the selection is put back by id.
        var selectedId = SelectedEvaluation?.EvaluationId;
        _settingEvaluation = true;
        try
        {
            for (var i = 0; i < EvaluationHistory.Count; i++)
            {
                var item = EvaluationHistory[i].Item;
                EvaluationHistory[i] = new EvaluationHistoryItemViewModel(item, HistoryText(item));
            }

            SelectedEvaluation = EvaluationHistory.FirstOrDefault(e => e.EvaluationId == selectedId);
        }
        finally
        {
            _settingEvaluation = false;
        }

        RebuildReportTexts();
        OnPropertyChanged(nameof(EvaluationStageText));
    }

    private void SetEvaluationStage(EvaluationStage stage)
    {
        _evaluationStage = stage;
        OnPropertyChanged(nameof(EvaluationStageText));
        OnPropertyChanged(nameof(IsEvaluationIndeterminate));
    }

    private void OnEvaluationProgress(EvaluationProgress progress)
    {
        EvaluationProgressValue = Math.Clamp(progress.Fraction, 0d, 1d);
        if (progress.Stage != _evaluationStage)
        {
            SetEvaluationStage(progress.Stage);
        }
    }

    partial void OnIsEvaluatingChanged(bool value)
    {
        OnPropertyChanged(nameof(EvaluationStageText));
        OnBusyChanged();
    }

    partial void OnSelectedEvaluationChanged(EvaluationHistoryItemViewModel? value)
    {
        if (_settingEvaluation || value is null || IsBusy)
        {
            return;
        }

        // Chosen by the user from the history.
        var version = ++_reportVersion;
        ClearMessages();
        _ = RunAsync(nameof(LoadReportAsync), token => LoadReportAsync(value.Item, version, token));
    }

    /// <summary>Reports on the calling thread, which is the UI thread: the service resumes on the caller's context.</summary>
    private sealed class EvaluationProgressSink(DatasetViewModel owner) : IProgress<EvaluationProgress>
    {
        public void Report(EvaluationProgress value) => owner.OnEvaluationProgress(value);
    }
}
