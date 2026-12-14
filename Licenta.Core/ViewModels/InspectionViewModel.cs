using System.Collections.ObjectModel;
using System.Globalization;
using System.Threading.Channels;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Licenta.Core.Data;
using Licenta.Core.Dataset;
using Licenta.Core.Feedback;
using Licenta.Core.Inspection;
using Licenta.Core.Logging;
using Licenta.Core.Ml;
using Licenta.Core.Retraining;
using Licenta.Core.Ui;
using Microsoft.Extensions.Logging;

namespace Licenta.Core.ViewModels;

/// <summary>Texts of inspection results, shared by the Inspection and History pages.</summary>
internal static class InspectionTexts
{
    public static string Verdict(ILocalizer localizer, bool isDefect) =>
        localizer[isDefect ? TextKeys.InspectionVerdictDefect : TextKeys.InspectionVerdictOk];

    public static string Percent(double value, CultureInfo culture) => value.ToString("P1", culture);

    public static string Score(double value, CultureInfo culture) => value.ToString("0.000", culture);

    public static string SkipReason(ILocalizer localizer, ImageRejection reason) => localizer[reason switch
    {
        ImageRejection.FileSize => TextKeys.InspectionSkipFileSize,
        ImageRejection.UnknownFormat => TextKeys.InspectionSkipUnknownFormat,
        ImageRejection.Dimensions => TextKeys.InspectionSkipDimensions,
        ImageRejection.Corrupt => TextKeys.InspectionSkipCorrupt,
        ImageRejection.Unreadable => TextKeys.InspectionSkipUnreadable,
        _ => TextKeys.InspectionSkipNotStored,
    }];
}

/// <summary>A project in the project list of the Inspection page; it can only be inspected with a Champion.</summary>
public sealed class InspectionProjectItemViewModel : ObservableObject
{
    private readonly ILocalizer _localizer;

    public InspectionProjectItemViewModel(InspectionProject project, ILocalizer localizer)
    {
        Project = project ?? throw new ArgumentNullException(nameof(project));
        _localizer = localizer ?? throw new ArgumentNullException(nameof(localizer));
        AutoRecordSeconds = project.AutoRecordSeconds;
    }

    public InspectionProject Project { get; }

    public int ProjectId => Project.ProjectId;

    public string Name => Project.Name;

    public bool HasChampion => Project.HasChampion;

    /// <summary>The automatic recording interval stored with the project, as this page last read or wrote it.</summary>
    public int AutoRecordSeconds { get; set; }

    public string DisplayText => Project.ChampionVersion is { } version
        ? _localizer.Format(TextKeys.InspectionProjectChampion, Project.Name, version)
        : _localizer.Format(TextKeys.InspectionProjectNoChampion, Project.Name);

    public void RefreshTexts() => OnPropertyChanged(string.Empty);

    /// <summary>The text of the entry: what assistive technology reads for it.</summary>
    public override string ToString() => DisplayText;
}

/// <summary>One image in the list of results of the Inspection page. Only the newest ones keep their pictures in memory.</summary>
public sealed class InspectionResultItemViewModel : ObservableObject
{
    private readonly ILocalizer _localizer;

    public InspectionResultItemViewModel(InspectionResult result, Guid storageKey, ILocalizer localizer)
    {
        Result = result ?? throw new ArgumentNullException(nameof(result));
        StorageKey = storageKey;
        _localizer = localizer ?? throw new ArgumentNullException(nameof(localizer));
    }

    public InspectionResult Result { get; private set; }

    public Guid StorageKey { get; }

    public bool IsSkipped => !Result.IsInspected;

    public bool IsDefect => Result.IsInspected && Result.IsDefect;

    public string Title => Result.FileName ?? _localizer[TextKeys.HistoryCameraImage];

    public string DetailText => Result.IsInspected
        ? _localizer.Format(
            TextKeys.InspectionItemDetail,
            InspectionTexts.Verdict(_localizer, Result.IsDefect),
            InspectionTexts.Percent(Result.DefectProbability, _localizer.Culture))
        : _localizer.Format(TextKeys.InspectionItemSkipped, InspectionTexts.SkipReason(_localizer, Result.Skipped));

    public bool HasImages => Result.WorkPng is not null;

    /// <summary>A recorded inspection with a verdict: the user may say whether the verdict is right.</summary>
    public bool CanTakeFeedback => Result.IsInspected && Result.IsRecorded && Result.InspectionId is not null;

    /// <summary>True once feedback was given on this result from this window (or the database said it already had one).</summary>
    public bool HasFeedback { get; private set; }

    /// <summary>What the user confirmed; null when nothing was, or when the database already had a feedback from elsewhere.</summary>
    public FeedbackLabel? ConfirmedLabel { get; private set; }

    /// <summary>What was confirmed, as the list shows it; null while nothing was.</summary>
    public string? FeedbackText => !HasFeedback
        ? null
        : _localizer[ConfirmedLabel switch
        {
            FeedbackLabel.Ok => TextKeys.InspectionFeedbackConfirmedOk,
            FeedbackLabel.Defect => TextKeys.InspectionFeedbackConfirmedDefect,
            _ => TextKeys.InspectionFeedbackConfirmedEarlier,
        }];

    /// <summary>
    /// The feedback this result is marked with, as the database named it; null while there is
    /// none. Taking it back names this one, never "the feedback of the inspection".
    /// </summary>
    public long? FeedbackId { get; private set; }

    /// <summary>
    /// Records that the feedback is given; <paramref name="label"/> is null when it was given
    /// before, elsewhere. <paramref name="feedbackId"/> is the id the database answered with.
    /// </summary>
    public void MarkFeedback(FeedbackLabel? label, long? feedbackId)
    {
        HasFeedback = true;
        ConfirmedLabel = label;
        FeedbackId = feedbackId is > 0 ? feedbackId : null;
        OnPropertyChanged(nameof(HasFeedback));
        OnPropertyChanged(nameof(ConfirmedLabel));
        OnPropertyChanged(nameof(FeedbackId));
        OnPropertyChanged(nameof(FeedbackText));
    }

    /// <summary>The feedback was taken back (or the database has none any more): the result can be confirmed again.</summary>
    public void ClearFeedback()
    {
        HasFeedback = false;
        ConfirmedLabel = null;
        FeedbackId = null;
        OnPropertyChanged(nameof(HasFeedback));
        OnPropertyChanged(nameof(ConfirmedLabel));
        OnPropertyChanged(nameof(FeedbackId));
        OnPropertyChanged(nameof(FeedbackText));
    }

    /// <summary>Lets go of the pictures; they can be read again from the history when the item is selected.</summary>
    public void DropImages()
    {
        if (Result.WorkPng is null && Result.MaskPng is null)
        {
            return;
        }

        Result = Result with { WorkPng = null, MaskPng = null };
        OnPropertyChanged(nameof(HasImages));
    }

    public void Restore(byte[]? workPng, byte[]? maskPng)
    {
        Result = Result with { WorkPng = workPng, MaskPng = maskPng };
        OnPropertyChanged(nameof(HasImages));
    }

    public void RefreshTexts() => OnPropertyChanged(string.Empty);

    public override string ToString() => $"{Title}, {DetailText}";
}

/// <summary>
/// The Inspection page (docs/inspectie.md): choose a project with a Champion model, a folder or a
/// live camera, start, and see the verdict, the defect map and the counters of each image.
/// </summary>
/// <remarks>
/// While an inspection runs it counts as user activity (the window does not lock itself) and the
/// computer does not go to sleep. Leaving the page stops the camera and closes the session; a
/// run on a folder goes on in the background. The session is kept open only for the run.
/// </remarks>
public sealed partial class InspectionViewModel : DatasetPageViewModel
{
    /// <summary>The newest results the list keeps.</summary>
    internal const int MaxListedResults = 500;

    /// <summary>How many of the newest results keep their pictures in memory.</summary>
    internal const int ResultsWithImages = 20;

    private readonly IInspectionService _service;
    private readonly IFeedbackService _feedback;
    private readonly IRetrainingTrigger _retrainingTrigger;
    private readonly IFilePicker _files;
    private readonly IDialogService _dialogs;
    private readonly ICameraService _camera;
    private readonly IMlServerHost _server;
    private readonly ISystemAwake _awake;
    private readonly IUserActivity _activity;
    private readonly InspectionActivity _inspecting;
    private readonly TimeProvider _time;
    private readonly ProjectSelection _selection;

    /// <summary>True while the list is being refilled: a project shown by the reload is not a choice of the user.</summary>
    private bool _reloadingProjects;

    private CancellationTokenSource? _run;
    private Task _runEnded = Task.CompletedTask;
    private IInspectionSession? _session;
    private Guid _runStorageKey;
    private bool _runIsCamera;
    private bool _isRecording;
    private long _lastRecord;
    private int _ok;
    private int _defects;
    private int _skipped;
    private byte[]? _frameBuffer;
    private Task _selectionLoad = Task.CompletedTask;
    private ICameraSession? _previewCamera;

    public InspectionViewModel(
        IInspectionService service,
        IFeedbackService feedback,
        IRetrainingTrigger retrainingTrigger,
        IFilePicker files,
        IDialogService dialogs,
        ICameraService camera,
        IMlServerHost server,
        ISessionGuard guard,
        ISystemAwake awake,
        IUserActivity activity,
        InspectionActivity inspecting,
        TimeProvider time,
        ILocalizer localizer,
        ViewScope scope,
        ILogger<InspectionViewModel> logger,
        ProjectSelection? selection = null)
        : base(localizer, guard, scope, logger)
    {
        _time = time ?? throw new ArgumentNullException(nameof(time));
        _selection = selection ?? new ProjectSelection();
        _service = service ?? throw new ArgumentNullException(nameof(service));
        _feedback = feedback ?? throw new ArgumentNullException(nameof(feedback));
        _retrainingTrigger = retrainingTrigger ?? throw new ArgumentNullException(nameof(retrainingTrigger));
        _files = files ?? throw new ArgumentNullException(nameof(files));
        _dialogs = dialogs ?? throw new ArgumentNullException(nameof(dialogs));
        _camera = camera ?? throw new ArgumentNullException(nameof(camera));
        Camera = new CameraChoiceViewModel(_camera, localizer);
        Camera.PropertyChanged += OnCameraChoiceChanged;
        _server = server ?? throw new ArgumentNullException(nameof(server));
        _awake = awake ?? throw new ArgumentNullException(nameof(awake));
        _activity = activity ?? throw new ArgumentNullException(nameof(activity));
        _inspecting = inspecting ?? throw new ArgumentNullException(nameof(inspecting));
    }

    public override AppPage Page => AppPage.Inspection;

    public ObservableCollection<InspectionProjectItemViewModel> Projects { get; } = [];

    /// <summary>
    /// The newest results first, at most <see cref="MaxListedResults"/>. The chosen row stays in
    /// the list while it is chosen, however many results come after it.
    /// </summary>
    public ObservableCollection<InspectionResultItemViewModel> Results { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasProject))]
    [NotifyCanExecuteChangedFor(nameof(StartCommand))]
    public partial InspectionProjectItemViewModel? SelectedProject { get; set; }

    public bool HasProject => SelectedProject is not null;

    // The interval belongs to the project: choosing another project shows that project's own.
    // A project the user chooses becomes the one the other pages open with, also after a restart.
    partial void OnSelectedProjectChanged(InspectionProjectItemViewModel? value)
    {
        AutoRecordSeconds = value?.AutoRecordSeconds ?? 0;
        if (value is not null && !_reloadingProjects)
        {
            _selection.ProjectId = value.ProjectId;
        }
    }

    public bool HasProjects => Projects.Count > 0;

    /// <summary>False while an inspection runs: it belongs to the project and the source it started with.</summary>
    public bool CanChangeSettings => !IsRunning;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsFolderSource))]
    [NotifyCanExecuteChangedFor(nameof(StartCommand), nameof(ChooseFolderCommand))]
    public partial bool IsCameraSource { get; set; }

    public bool IsFolderSource
    {
        get => !IsCameraSource;
        set => IsCameraSource = !value;
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FolderText), nameof(HasFolder))]
    [NotifyCanExecuteChangedFor(nameof(StartCommand))]
    public partial string? FolderPath { get; private set; }

    public bool HasFolder => !string.IsNullOrEmpty(FolderPath);

    public string FolderText => HasFolder ? FolderPath! : Localizer[TextKeys.InspectionNoFolder];

    /// <summary>The camera to inspect from: a local or a network one, picked from a list of names.</summary>
    public CameraChoiceViewModel Camera { get; }

    /// <summary>
    /// Seconds between two results that a camera run records in the history by itself; 0 (the
    /// default) records only when the user asks. It is the selected project's stored value until
    /// the user changes it; a camera run reads it when it starts and stores it with the project first.
    /// </summary>
    [ObservableProperty]
    public partial int AutoRecordSeconds { get; set; }

    partial void OnAutoRecordSecondsChanged(int value)
    {
        var allowed = Math.Clamp(value, 0, InspectionRules.MaxAutoRecordSeconds);
        if (allowed != value)
        {
            AutoRecordSeconds = allowed;
        }
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanChangeSettings), nameof(IsFolderRunning))]
    [NotifyCanExecuteChangedFor(nameof(StartCommand), nameof(StopCommand), nameof(ChooseFolderCommand), nameof(RecordCommand))]
    public partial bool IsRunning { get; private set; }

    /// <summary>True while a folder is being inspected: the progress bar is shown then.</summary>
    public bool IsFolderRunning => IsRunning && !_runIsCamera;

    /// <summary>
    /// True while the camera only shows its picture: the project has no trained model yet (or
    /// none is chosen), so nothing is inspected or recorded. The view draws the frames itself
    /// (<see cref="CameraFrameAvailable"/>, <see cref="GetCameraPreviewFrame"/>).
    /// </summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RecordCommand))]
    public partial bool IsPreviewOnly { get; private set; }

    /// <summary>Raised on a background thread when the camera shown in <see cref="IsPreviewOnly"/> has a new frame.</summary>
    public event EventHandler? CameraFrameAvailable;

    /// <summary>The newest frame of the camera shown in <see cref="IsPreviewOnly"/>; null when there is none.</summary>
    public CameraFrame? GetCameraPreviewFrame(byte[]? buffer) => _previewCamera?.GetLatestFrame(buffer);

    [ObservableProperty]
    public partial double ProgressDone { get; private set; }

    [ObservableProperty]
    public partial double ProgressTotal { get; private set; }

    public string ProgressText => ProgressTotal > 0
        ? Localizer.Format(TextKeys.InspectionProgress, ((int)ProgressDone).ToString("N0", Localizer.Culture), ((int)ProgressTotal).ToString("N0", Localizer.Culture))
        : string.Empty;

    public string CountersText => Localizer.Format(
        TextKeys.InspectionCounters,
        _ok.ToString("N0", Localizer.Culture),
        _defects.ToString("N0", Localizer.Culture),
        _skipped.ToString("N0", Localizer.Culture));

    /// <summary>Shows the defect map over the picture.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(OverlayMask))]
    public partial bool ShowMask { get; set; } = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(
        nameof(HasResult),
        nameof(IsDefectVerdict),
        nameof(IsOkVerdict),
        nameof(VerdictText),
        nameof(DefectTypeText),
        nameof(ProbabilityText),
        nameof(ScoresText),
        nameof(InferenceTimeText),
        nameof(ModelVersionText),
        nameof(RecordedText),
        nameof(HasMask),
        nameof(OverlayImage),
        nameof(OverlayMask))]
    [NotifyCanExecuteChangedFor(nameof(RecordCommand))]
    public partial InspectionResult? CurrentResult { get; private set; }

    [ObservableProperty]
    public partial InspectionResultItemViewModel? SelectedResult { get; set; }

    public bool HasResult => CurrentResult is { IsInspected: true };

    public bool IsDefectVerdict => HasResult && CurrentResult!.IsDefect;

    public bool IsOkVerdict => HasResult && !CurrentResult!.IsDefect;

    public string VerdictText => HasResult
        ? InspectionTexts.Verdict(Localizer, CurrentResult!.IsDefect)
        : Localizer[TextKeys.InspectionNoResult];

    public string DefectTypeText => !IsDefectVerdict
        ? string.Empty
        : CurrentResult!.DefectTypeName is { } name
            ? Localizer.Format(TextKeys.InspectionDefectType, name)
            : Localizer[TextKeys.InspectionDefectTypeUnknown];

    public string ProbabilityText => HasResult
        ? Localizer.Format(
            TextKeys.InspectionProbability,
            InspectionTexts.Percent(CurrentResult!.DefectProbability, Localizer.Culture),
            InspectionTexts.Percent(CurrentResult.Threshold, Localizer.Culture))
        : string.Empty;

    public string ScoresText => HasResult
        ? Localizer.Format(
            TextKeys.InspectionScores,
            InspectionTexts.Score(CurrentResult!.PatchcoreScore, Localizer.Culture),
            InspectionTexts.Score(CurrentResult.SegformerScore, Localizer.Culture),
            InspectionTexts.Score(CurrentResult.UnetppScore, Localizer.Culture))
        : string.Empty;

    public string InferenceTimeText => HasResult
        ? Localizer.Format(TextKeys.InspectionTimes, CurrentResult!.ServerMs.ToString("N0", Localizer.Culture), CurrentResult.TotalMs.ToString("N0", Localizer.Culture))
        : string.Empty;

    public string ModelVersionText => HasResult
        ? Localizer.Format(TextKeys.InspectionModelVersion, CurrentResult!.ModelVersion)
        : string.Empty;

    /// <summary>Whether the result shown is in the history (a camera result is, only after Record).</summary>
    public string RecordedText => !HasResult
        ? string.Empty
        : Localizer[CurrentResult!.IsRecorded ? TextKeys.InspectionRecorded : TextKeys.InspectionNotRecorded];

    public bool HasMask => CurrentResult?.MaskPng is not null;

    /// <summary>The 512×512 picture of the result shown, as PNG.</summary>
    public byte[]? OverlayImage => CurrentResult?.WorkPng;

    /// <summary>The defect map drawn over the picture; null when it is switched off or there is none.</summary>
    public byte[]? OverlayMask => ShowMask ? CurrentResult?.MaskPng : null;

    public override async Task OnNavigatedToAsync()
    {
        // Whoever opens this page is about to need the ML server: it starts in the background
        // while the user chooses the settings, and stops again by itself if nothing is run.
        _server.Prestart();

        // A running inspection keeps the page as it is.
        if (IsRunning)
        {
            return;
        }

        ClearMessages();
        await Camera.RefreshAsync(ScopeToken);
        await RunAsync(nameof(OnNavigatedToAsync), ReloadProjectsAsync);
    }

    /// <summary>Called by the view when the page is hidden: the camera must not stay on behind another page. A run on a folder goes on.</summary>
    public async Task OnNavigatedFromAsync()
    {
        if (_run is { } run && _runIsCamera)
        {
            await run.CancelAsync();
            await _runEnded;
        }
    }

    [RelayCommand(CanExecute = nameof(CanChooseFolder))]
    public async Task ChooseFolderAsync()
    {
        if (!CanChooseFolder())
        {
            return;
        }

        ClearMessages();
        var folder = await _files.PickFolderAsync(ScopeToken);
        if (folder is not null)
        {
            FolderPath = folder;
        }
    }

    [RelayCommand(CanExecute = nameof(CanStart))]
    public async Task StartAsync()
    {
        if (!CanStart())
        {
            return;
        }

        // Without a trained model the camera can still be watched: its picture only.
        if (IsCameraSource && SelectedProject is not { HasChampion: true })
        {
            await RunPreviewAsync();
            return;
        }

        if (SelectedProject is not { } item)
        {
            return;
        }

        ClearMessages();
        ResetRun(item.Project);

        // Before the first await: a second click finds the page running.
        _runIsCamera = IsCameraSource;
        IsRunning = true;
        var cancellation = CancellationTokenSource.CreateLinkedTokenSource(ScopeToken);
        _run = cancellation;
        var ended = new TaskCompletionSource();
        _runEnded = ended.Task;
        var folder = FolderPath;

        // An inspection nobody touches for a while is still being watched: no locking, no sleep.
        using var active = _activity.HoldActive();

        // Marked from the first step, not only once the session opens: an automatic re-training
        // asked for while the run is still starting must find the graphics card taken.
        using var inspecting = _inspecting.Enter();
        using var awake = _awake.KeepAwake();
        IInspectionSession? session = null;
        try
        {
            // A camera run records at the interval it has just stored, never at another one.
            var recordEvery = 0;
            if (_runIsCamera)
            {
                if (await SaveAutoRecordAsync(item, cancellation.Token) is not { } stored)
                {
                    return;
                }

                recordEvery = stored;
            }

            var open = await _service.OpenAsync(item.Project, cancellation.Token);
            if (open.Session is null)
            {
                await ShowStatusAsync(open.Status);
                return;
            }

            session = open.Session;
            _session = session;
            _runDefectTypes = session.DefectTypes;
            if (_runIsCamera)
            {
                await RunCameraAsync(session, recordEvery, cancellation.Token);
            }
            else
            {
                await RunFolderAsync(session, folder!, cancellation.Token);
            }
        }
        catch (MlServerException ex)
        {
            Logger.InspectionServerFailed(ex.Kind);
            ErrorMessage = Localizer[TextKeys.ForMlError(ex.Kind)];
        }
        catch (DataAccessException ex)
        {
            Logger.UiDatabaseError(nameof(StartAsync), ex);
            ErrorMessage = Localizer[TextKeys.ErrorDatabase];
        }
        catch (OperationCanceledException)
        {
            // Stopped, or the window was closed.
        }
        finally
        {
            _session = null;
            if (session is not null)
            {
                await session.DisposeAsync();
            }

            _run = null;
            cancellation.Dispose();
            IsRunning = false;
            ended.SetResult();

            // The page shows the chosen row again (the run showed every picture as it came), and
            // the feedback card follows the rule of a page that is not running.
            if (SelectedResult is { } chosen)
            {
                _selectionLoad = ShowSelectedAsync(chosen);
            }

            UpdateFeedbackTarget();

            // The graphics card is free again: a re-training that is due may start now. The mark
            // of this run ends first, or the check would find an inspection still going.
            inspecting.Dispose();
            StartRetrainingCheck();
        }
    }

    [RelayCommand(CanExecute = nameof(CanStop))]
    public void Stop() => _run?.Cancel();

    [RelayCommand(CanExecute = nameof(CanRecord))]
    public async Task RecordAsync()
    {
        if (!CanRecord() || _session is not { } session || CurrentResult is not { } preview)
        {
            return;
        }

        ClearMessages();
        _isRecording = true;
        RecordCommand.NotifyCanExecuteChanged();
        try
        {
            var result = await session.RecordAsync(preview, ScopeToken);
            if (result.Status != InspectionStatus.Done)
            {
                await ShowStatusAsync(result.Status);
            }
            else if (!result.IsRecorded)
            {
                ErrorMessage = Localizer[TextKeys.InspectionSkipNotStored];
            }
            else
            {
                InfoMessage = Localizer[TextKeys.InspectionRecorded];
                _lastRecord = _time.GetTimestamp();
                if (ReferenceEquals(CurrentResult, preview))
                {
                    CurrentResult = result;
                }

                AddRecorded(result);
            }
        }
        catch (MlServerException ex)
        {
            Logger.InspectionServerFailed(ex.Kind);
            ErrorMessage = Localizer[TextKeys.ForMlError(ex.Kind)];
        }
        catch (DataAccessException ex)
        {
            Logger.UiDatabaseError(nameof(RecordAsync), ex);
            ErrorMessage = Localizer[TextKeys.ErrorDatabase];
        }
        catch (OperationCanceledException)
        {
            // The window was closed.
        }
        finally
        {
            _isRecording = false;
            RecordCommand.NotifyCanExecuteChanged();
        }
    }

    /// <summary>The last picture load started by choosing an entry of the list; for tests.</summary>
    internal Task SelectionLoad => _selectionLoad;

    protected override void OnBusyChanged()
    {
        StartCommand.NotifyCanExecuteChanged();
        ChooseFolderCommand.NotifyCanExecuteChanged();
    }

    protected override void OnUiLanguageChanged()
    {
        Camera.RefreshTexts();
        foreach (var project in Projects)
        {
            project.RefreshTexts();
        }

        foreach (var result in Results)
        {
            result.RefreshTexts();
        }

        // Messages are in the old language and only say what happened a moment ago.
        ClearMessages();
        OnPropertyChanged(string.Empty);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _run?.Cancel();
            Camera.PropertyChanged -= OnCameraChoiceChanged;
        }

        base.Dispose(disposing);
    }

    private void OnCameraChoiceChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(CameraChoiceViewModel.SelectedOption))
        {
            StartCommand.NotifyCanExecuteChanged();
        }
    }

    partial void OnShowMaskChanged(bool value) => OnPropertyChanged(nameof(OverlayMask));

    partial void OnSelectedResultChanged(InspectionResultItemViewModel? value)
    {
        // While the camera is live, the live result is what the page shows.
        if (value is not null && !(IsRunning && _runIsCamera))
        {
            _selectionLoad = ShowSelectedAsync(value);
        }

        UpdateFeedbackTarget();
    }

    private bool CanChooseFolder() => !IsRunning && !IsBusy && IsFolderSource;

    // A camera starts with or without a model (without one it only shows its picture); a folder needs a model.
    private bool CanStart() =>
        !IsRunning && !IsBusy && (IsCameraSource ? Camera.SelectedOption is not null : HasFolder && SelectedProject is { HasChampion: true });

    private bool CanStop() => IsRunning;

    private bool CanRecord() => IsRunning && _runIsCamera && !IsPreviewOnly && !_isRecording && CurrentResult is { CanRecord: true };

    private void ResetRun(InspectionProject project)
    {
        CloseBrush();
        _runProject = project;
        _runDefectTypes = [];
        _runStorageKey = project.StorageKey;
        _ok = 0;
        _defects = 0;
        _skipped = 0;
        ProgressDone = 0;
        ProgressTotal = 0;
        Results.Clear();
        SelectedResult = null;
        CurrentResult = null;
        NotifyCounters();
        UpdateFeedbackTarget();
    }

    private void NotifyCounters()
    {
        OnPropertyChanged(nameof(CountersText));
        OnPropertyChanged(nameof(ProgressText));
    }

    /// <summary>
    /// Stores the interval on the page with the project and returns it. Always, also when it is the
    /// value the list came with: another computer may have stored a different one since, and the
    /// run must use what the project holds. Null: it could not be stored and the reason is on the page.
    /// </summary>
    private async Task<int?> SaveAutoRecordAsync(InspectionProjectItemViewModel item, CancellationToken token)
    {
        var seconds = Math.Clamp(AutoRecordSeconds, 0, InspectionRules.MaxAutoRecordSeconds);
        var status = await _service.SetAutoRecordAsync(item.Project, seconds, token);
        if (status != InspectionStatus.Done)
        {
            await ShowStatusAsync(status);
            return null;
        }

        item.AutoRecordSeconds = seconds;
        return seconds;
    }

    private async Task ReloadProjectsAsync(CancellationToken token)
    {
        // The project last worked with (on any page, or before a restart) comes first.
        var previous = await _selection.GetProjectIdAsync(token) ?? SelectedProject?.ProjectId;

        // An interval typed but not stored yet (no camera run started since) outlives the reload.
        int? typed = SelectedProject is { } shown && AutoRecordSeconds != shown.AutoRecordSeconds ? AutoRecordSeconds : null;
        var list = await _service.ListProjectsAsync(token);
        if (list.Status != InspectionStatus.Done)
        {
            await ShowStatusAsync(list.Status);
            return;
        }

        _reloadingProjects = true;
        try
        {
            Projects.Clear();
            foreach (var project in list.Projects)
            {
                Projects.Add(new InspectionProjectItemViewModel(project, Localizer));
            }

            OnPropertyChanged(nameof(HasProjects));
            SelectedProject = Projects.FirstOrDefault(p => p.ProjectId == previous)
                ?? Projects.FirstOrDefault(p => p.HasChampion)
                ?? Projects.FirstOrDefault();
        }
        finally
        {
            _reloadingProjects = false;
        }

        if (typed is { } seconds && SelectedProject?.ProjectId == previous)
        {
            AutoRecordSeconds = seconds;
        }
    }

    /// <summary>
    /// Shows the live picture of the chosen camera, without a model: nothing is sent to the ML
    /// server, inspected or recorded. Runs until Stop, the page is left, or the camera is lost.
    /// </summary>
    private async Task RunPreviewAsync()
    {
        ClearMessages();
        _runIsCamera = true;
        IsRunning = true;
        var cancellation = CancellationTokenSource.CreateLinkedTokenSource(ScopeToken);
        _run = cancellation;
        var ended = new TaskCompletionSource();
        _runEnded = ended.Task;

        // Somebody watching the camera is using the window: no locking, no sleep.
        using var active = _activity.HoldActive();
        using var awake = _awake.KeepAwake();
        ICameraSession? camera = null;
        try
        {
            if (Camera.ToSource() is not { } source)
            {
                return;
            }

            var opened = await _camera.OpenAsync(source, cancellation.Token);
            if (opened.Session is null)
            {
                ErrorMessage = Camera.ErrorText(opened.Status);
                return;
            }

            camera = opened.Session;
            camera.FrameAvailable += OnPreviewFrame;
            Camera.Watch(camera);
            _previewCamera = camera;
            IsPreviewOnly = true;
            InfoMessage = Localizer[SelectedProject is null ? TextKeys.InspectionPreviewNoProject : TextKeys.InspectionPreviewNoModel];

            // Until Stop (or the page is left), or the camera stops by itself.
            var stopped = Task.Delay(Timeout.Infinite, cancellation.Token);
            if (await Task.WhenAny(stopped, camera.Lost) != stopped)
            {
                InfoMessage = null;
                ErrorMessage = Camera.LostText;
            }
        }
        catch (OperationCanceledException)
        {
            // Stopped, or the window was closed.
        }
        finally
        {
            IsPreviewOnly = false;
            _previewCamera = null;
            if (camera is not null)
            {
                camera.FrameAvailable -= OnPreviewFrame;
                Camera.Unwatch();
                await camera.DisposeAsync();
            }

            if (InfoMessage is not null && ErrorMessage is null)
            {
                InfoMessage = null;
            }

            _run = null;
            cancellation.Dispose();
            IsRunning = false;
            ended.SetResult();
        }
    }

    private void OnPreviewFrame(object? sender, EventArgs e) => CameraFrameAvailable?.Invoke(this, EventArgs.Empty);

    private async Task RunFolderAsync(IInspectionSession session, string folder, CancellationToken token)
    {
        var batch = await session.InspectFolderAsync(folder, new ProgressSink(this), token);
        if (batch.Status != InspectionStatus.Done)
        {
            await ShowStatusAsync(batch.Status);
            return;
        }

        if (!batch.Cancelled && batch.Inspected + batch.Skipped == 0)
        {
            ErrorMessage = Localizer[TextKeys.InspectionErrorNoImages];
            return;
        }

        InfoMessage = Localizer.Format(
            batch.Cancelled ? TextKeys.InspectionStopped : TextKeys.InspectionDone,
            batch.Inspected,
            batch.Defects,
            batch.Skipped);
    }

    private async Task RunCameraAsync(IInspectionSession session, int autoRecordSeconds, CancellationToken token)
    {
        if (Camera.ToSource() is not { } source)
        {
            return;
        }

        var opened = await _camera.OpenAsync(source, token);
        if (opened.Session is not { } camera)
        {
            ErrorMessage = Camera.ErrorText(opened.Status);
            return;
        }

        // At most one wake-up is waiting: frames that arrive while one is being inspected are
        // dropped, and the next round takes the newest one.
        var signal = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite, SingleReader = true });
        void OnFrame(object? sender, EventArgs e) => signal.Writer.TryWrite(true);
        camera.FrameAvailable += OnFrame;
        Camera.Watch(camera);

        // A camera that stops by itself (unplugged, the network stream gone for good) ends the
        // wait below instead of leaving the last picture on the screen for ever.
        _ = camera.Lost.ContinueWith(
            static (_, state) => ((ChannelWriter<bool>)state!).TryComplete(),
            signal.Writer,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        try
        {
            signal.Writer.TryWrite(true);
            var unusable = 0;
            var recordEvery = TimeSpan.FromSeconds(autoRecordSeconds);
            _lastRecord = _time.GetTimestamp();
            while (true)
            {
                await signal.Reader.ReadAsync(token);
                if (camera.GetLatestFrame(_frameBuffer) is not { } frame)
                {
                    continue;
                }

                _frameBuffer = frame.Bgra;
                var result = await session.PreviewAsync(frame, token);

                // One bad frame is skipped; a camera that sends nothing else ends the run.
                if (result.Status == InspectionStatus.InvalidInput || (result.Status == InspectionStatus.Done && !result.IsInspected))
                {
                    if (++unusable >= InspectionRules.MaxUnusableFrames)
                    {
                        ErrorMessage = Localizer[TextKeys.DatasetErrorCamera];
                        return;
                    }

                    continue;
                }

                if (result.Status != InspectionStatus.Done)
                {
                    await ShowStatusAsync(result.Status);
                    return;
                }

                unusable = 0;
                CurrentResult = result;

                // The interval is counted from the last result recorded, by the user or here, so
                // a recording the user has just asked for is not doubled.
                if (recordEvery > TimeSpan.Zero && !_isRecording && result.CanRecord && _time.GetElapsedTime(_lastRecord) >= recordEvery)
                {
                    _lastRecord = _time.GetTimestamp();
                    if (!await RecordAutomaticallyAsync(session, result, token))
                    {
                        return;
                    }
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // Stopped.
        }
        catch (ChannelClosedException)
        {
            ErrorMessage = Camera.LostText;
        }
        finally
        {
            camera.FrameAvailable -= OnFrame;
            Camera.Unwatch();
            signal.Writer.TryComplete();
            _frameBuffer = null;
            await camera.DisposeAsync();
        }
    }

    /// <summary>
    /// Records the frame just shown, without a message for each one. False when the run must end:
    /// a failure of the disk or of the database, which would repeat at every interval, is shown
    /// once. A result the database does not accept is only reported, until the next one is recorded.
    /// </summary>
    private async Task<bool> RecordAutomaticallyAsync(IInspectionSession session, InspectionResult preview, CancellationToken token)
    {
        ClearMessages();
        _isRecording = true;
        RecordCommand.NotifyCanExecuteChanged();
        try
        {
            var result = await session.RecordAsync(preview, token);
            if (result.Status != InspectionStatus.Done)
            {
                await ShowStatusAsync(result.Status);
                return false;
            }

            if (!result.IsRecorded)
            {
                ErrorMessage = Localizer[TextKeys.InspectionSkipNotStored];
                return true;
            }

            if (ReferenceEquals(CurrentResult, preview))
            {
                CurrentResult = result;
            }

            AddRecorded(result);
            return true;
        }
        finally
        {
            _isRecording = false;
            RecordCommand.NotifyCanExecuteChanged();
        }
    }

    private void OnProgress(InspectionProgress progress)
    {
        ProgressTotal = progress.Total;
        ProgressDone = progress.Processed;
        if (progress.Last is { Status: InspectionStatus.Done } result)
        {
            if (result.IsInspected)
            {
                _ok += result.IsDefect ? 0 : 1;
                _defects += result.IsDefect ? 1 : 0;
                CurrentResult = result;
            }
            else
            {
                _skipped++;
            }

            AddResult(result);
        }

        NotifyCounters();
    }

    /// <summary>A camera result that reached the history: listed and counted, like one of a folder.</summary>
    private void AddRecorded(InspectionResult result)
    {
        _ok += result.IsDefect ? 0 : 1;
        _defects += result.IsDefect ? 1 : 0;
        AddResult(result);
        NotifyCounters();
    }

    private void AddResult(InspectionResult result)
    {
        Results.Insert(0, new InspectionResultItemViewModel(result, _runStorageKey, Localizer));
        if (Results.Count > MaxListedResults)
        {
            RemoveOldestResult();
        }

        // The newest results keep their pictures; the others can be read from the history when chosen.
        if (Results.Count > ResultsWithImages)
        {
            Results[ResultsWithImages].DropImages();
        }

        UpdateFeedbackTarget();
    }

    /// <summary>
    /// Takes the oldest row out of the list, but never the chosen row nor the one being marked in
    /// the quick Brush: a row the user is working on must not vanish under his hand (the
    /// selection, and with it the feedback card, would go without a word). The limit applies to
    /// the other rows, so the list still holds at most <see cref="MaxListedResults"/>.
    /// </summary>
    private void RemoveOldestResult()
    {
        for (var i = Results.Count - 1; i >= 0; i--)
        {
            var item = Results[i];
            if (!ReferenceEquals(item, SelectedResult) && !ReferenceEquals(item, _brushItem))
            {
                Results.RemoveAt(i);
                return;
            }
        }
    }

    /// <summary>Pictures read again for an old result stay only while it is the chosen one.</summary>
    private void DropPicturesOutsideWindow()
    {
        for (var i = ResultsWithImages; i < Results.Count; i++)
        {
            if (!ReferenceEquals(Results[i], SelectedResult))
            {
                Results[i].DropImages();
            }
        }
    }

    private async Task ShowSelectedAsync(InspectionResultItemViewModel item)
    {
        if (!item.Result.IsInspected)
        {
            DropPicturesOutsideWindow();
            return;
        }

        try
        {
            if (!item.HasImages && item.Result.IsRecorded && item.Result.ImageKey != Guid.Empty)
            {
                var image = await _service.ReadImageAsync(item.StorageKey, item.Result.ImageKey, ScopeToken);
                var mask = item.Result.DefectPixels > 0 ? await _service.ReadMaskAsync(item.StorageKey, item.Result.ImageKey, ScopeToken) : null;
                item.Restore(image, mask);
            }
        }
        catch (OperationCanceledException)
        {
            return;
        }

        DropPicturesOutsideWindow();

        if (ReferenceEquals(SelectedResult, item) && !(IsRunning && _runIsCamera))
        {
            CurrentResult = item.Result;
        }
    }

    private async Task ShowStatusAsync(InspectionStatus status)
    {
        switch (status)
        {
            case InspectionStatus.Done:
                return;
            case InspectionStatus.NotAuthorized:
                await ShowCommonFailureAsync(DatasetStatus.NotAuthorized, ScopeToken);
                return;
            case InspectionStatus.ProjectUnavailable:
                await ShowCommonFailureAsync(DatasetStatus.NotFound, ScopeToken);
                return;
            case InspectionStatus.StorageFailed:
                await ShowCommonFailureAsync(DatasetStatus.StorageFailed, ScopeToken);
                return;
            case InspectionStatus.NoChampion:
                ErrorMessage = Localizer[TextKeys.InspectionErrorNoChampion];
                return;
            case InspectionStatus.ChampionChanged:
                ErrorMessage = Localizer[TextKeys.InspectionErrorChampionChanged];
                return;
            case InspectionStatus.SessionClosed:
                ErrorMessage = Localizer[TextKeys.InspectionErrorSessionEnded];
                return;
            case InspectionStatus.FolderUnavailable:
                ErrorMessage = Localizer[TextKeys.InspectionErrorFolder];
                return;
            default:
                ErrorMessage = Localizer[TextKeys.ErrorGeneric];
                return;
        }
    }

    /// <summary>Gets the progress of a run on a folder on the UI thread (the service resumes on the caller's context).</summary>
    private sealed class ProgressSink(InspectionViewModel owner) : IProgress<InspectionProgress>
    {
        public void Report(InspectionProgress value) => owner.OnProgress(value);
    }
}
