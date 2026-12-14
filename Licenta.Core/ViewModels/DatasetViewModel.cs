using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Licenta.Core.Data;
using Licenta.Core.Dataset;
using Licenta.Core.Evaluation;
using Licenta.Core.Logging;
using Licenta.Core.Storage;
using Licenta.Core.Ui;
using Microsoft.Extensions.Logging;

namespace Licenta.Core.ViewModels;

/// <summary>Which images the list of the Dataset page shows.</summary>
public enum ImageFilter
{
    All,
    Ok,
    Defect,
    Test,

    /// <summary>Labelled as defect but with nothing marked yet.</summary>
    NotAnnotated,

    /// <summary>The images a finding of the evaluation is about (chosen in the Evaluation tab).</summary>
    Finding,
}

/// <summary>One image in the list of the Dataset page.</summary>
public sealed class ImageItemViewModel : ObservableObject
{
    private readonly ILocalizer _localizer;
    private readonly Func<DatasetImage, CancellationToken, Task<byte[]?>> _readWorkImage;

    public ImageItemViewModel(DatasetImage image, ILocalizer localizer, Func<DatasetImage, CancellationToken, Task<byte[]?>> readWorkImage)
    {
        Image = image ?? throw new ArgumentNullException(nameof(image));
        _localizer = localizer ?? throw new ArgumentNullException(nameof(localizer));
        _readWorkImage = readWorkImage ?? throw new ArgumentNullException(nameof(readWorkImage));
    }

    public DatasetImage Image { get; private set; }

    public long ImageId => Image.ImageId;

    public string Name => Image.OriginalName;

    public bool IsDefect => Image.Label == ImageLabel.Defect;

    public bool IsTest => Image.Split == DatasetSplit.Test;

    public bool IsAnnotated => Image.MaskKey is not null;

    public string LabelText => _localizer[IsDefect ? TextKeys.DatasetLabelDefect : TextKeys.DatasetLabelOk];

    public string SplitText => _localizer[IsTest ? TextKeys.DatasetSplitTest : TextKeys.DatasetSplitTrain];

    /// <summary>Label, part and whether something is marked, on one line.</summary>
    public string DetailText => IsDefect
        ? _localizer.Format(TextKeys.DatasetDetailDefect, LabelText, SplitText, _localizer[IsAnnotated ? TextKeys.DatasetMarked : TextKeys.DatasetNotMarked])
        : _localizer.Format(TextKeys.DatasetDetailOk, LabelText, SplitText);

    /// <summary>The 512×512 working copy as PNG bytes, or null when it cannot be read. For the thumbnail and the editor.</summary>
    public Task<byte[]?> ReadWorkImageAsync(CancellationToken cancellationToken = default) => _readWorkImage(Image, cancellationToken);

    public void Update(DatasetImage image)
    {
        Image = image ?? throw new ArgumentNullException(nameof(image));
        OnPropertyChanged(string.Empty);
    }

    public void RefreshTexts() => OnPropertyChanged(string.Empty);

    /// <summary>The name: what assistive technology reads for the row.</summary>
    public override string ToString() => Name;
}

/// <summary>
/// The Dataset page (administrators only): choose a project, add images from files, a folder
/// or the camera, and mark defects on an image with the Brush tool. The mask being edited lives
/// in <see cref="Mask"/>; the view draws on it directly and this class saves it.
/// </summary>
public sealed partial class DatasetViewModel : DatasetPageViewModel
{
    private readonly IProjectService _projects;
    private readonly IDatasetService _dataset;
    private readonly ICameraService _camera;
    private readonly IFilePicker _files;
    private readonly IDialogService _dialogs;
    private readonly ProjectSelection _selection;

    private readonly List<ImageItemViewModel> _allImages = [];
    private CancellationTokenSource? _importCancellation;
    private ICameraSession? _cameraSession;

    /// <summary>Cancels an open that is still on its way; null when none is.</summary>
    private CancellationTokenSource? _cameraOpening;
    private int _editorVersion;
    private bool _settingSelection;

    // True once the types of the selected project were read and none of them is active.
    private bool _noActiveTypes;

    public DatasetViewModel(
        IProjectService projects,
        IDatasetService dataset,
        IDatasetEvaluationService evaluation,
        ICameraService camera,
        IFilePicker files,
        IDialogService dialogs,
        ISessionGuard guard,
        ProjectSelection selection,
        ILocalizer localizer,
        ViewScope scope,
        ILogger<DatasetViewModel> logger)
        : base(localizer, guard, scope, logger)
    {
        _projects = projects ?? throw new ArgumentNullException(nameof(projects));
        _dataset = dataset ?? throw new ArgumentNullException(nameof(dataset));
        _evaluation = evaluation ?? throw new ArgumentNullException(nameof(evaluation));
        _camera = camera ?? throw new ArgumentNullException(nameof(camera));
        Camera = new CameraChoiceViewModel(_camera, localizer);
        Camera.PropertyChanged += OnCameraChoiceChanged;
        _files = files ?? throw new ArgumentNullException(nameof(files));
        _dialogs = dialogs ?? throw new ArgumentNullException(nameof(dialogs));
        _selection = selection ?? throw new ArgumentNullException(nameof(selection));

        Labels =
        [
            new(ImageLabel.Ok, Localizer[TextKeys.DatasetLabelOk]),
            new(ImageLabel.Defect, Localizer[TextKeys.DatasetLabelDefect]),
        ];
        Filters =
        [
            new(ImageFilter.All, Localizer[TextKeys.DatasetFilterAll]),
            new(ImageFilter.Ok, Localizer[TextKeys.DatasetLabelOk]),
            new(ImageFilter.Defect, Localizer[TextKeys.DatasetLabelDefect]),
            new(ImageFilter.Test, Localizer[TextKeys.DatasetSplitTest]),
            new(ImageFilter.NotAnnotated, Localizer[TextKeys.DatasetNotMarked]),
            new(ImageFilter.Finding, Localizer[TextKeys.DatasetFilterFinding]),
        ];
        ImportLabel = ImageLabel.Ok;
        Filter = ImageFilter.All;
        BrushRadius = 8;
        SummaryText = string.Empty;
        ImportProgressText = string.Empty;
    }

    /// <summary>Raised on a background thread when the camera has a newer picture for the preview.</summary>
    public event EventHandler? CameraFrameAvailable;

    public override AppPage Page => AppPage.Dataset;

    public ObservableCollection<ProjectInfo> Projects { get; } = [];

    /// <summary>The images of the project that pass the filter.</summary>
    public ObservableCollection<ImageItemViewModel> Images { get; } = [];

    /// <summary>The defect types the brush can paint: the active ones of the project.</summary>
    public ObservableCollection<DefectType> DefectTypes { get; } = [];

    /// <summary>
    /// Shown at the top of the page, whether or not an image is selected: the project can be
    /// changed but has no active defect type, so nothing can be marked on any of its images.
    /// Empty otherwise, and until the types of the selected project have been read.
    /// </summary>
    public string DefectTypesWarning =>
        _noActiveTypes && CanChangeProject ? Localizer[TextKeys.DatasetWarningNoDefectTypes] : string.Empty;

    public IReadOnlyList<Choice<ImageLabel>> Labels { get; }

    public IReadOnlyList<Choice<ImageFilter>> Filters { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasProject), nameof(CanChangeProject), nameof(DefectTypesWarning))]
    public partial ProjectInfo? SelectedProject { get; set; }

    public bool HasProject => SelectedProject is not null;

    /// <summary>False while something is running: a project chosen then would not be loaded.</summary>
    public bool CanSelectProject => !IsBusy && !IsImporting;

    /// <summary>False while a project's dataset cannot be changed (archived).</summary>
    public bool CanChangeProject => SelectedProject is { IsArchived: false };

    [ObservableProperty]
    public partial string SummaryText { get; private set; }

    [ObservableProperty]
    public partial ImageFilter Filter { get; set; }

    /// <summary>The label given to the images that are imported next.</summary>
    [ObservableProperty]
    public partial ImageLabel ImportLabel { get; set; }

    [ObservableProperty]
    public partial bool IsImporting { get; private set; }

    [ObservableProperty]
    public partial int ImportProcessed { get; private set; }

    [ObservableProperty]
    public partial int ImportTotal { get; private set; }

    [ObservableProperty]
    public partial string ImportProgressText { get; private set; }

    // ----- editor -----

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasImage), nameof(LabelToggleText), nameof(CanPaint), nameof(EditorHint))]
    public partial ImageItemViewModel? SelectedImage { get; set; }

    public bool HasImage => SelectedImage is not null;

    /// <summary>The working copy of the selected image as PNG bytes; null while none is loaded.</summary>
    [ObservableProperty]
    public partial byte[]? EditorImage { get; private set; }

    /// <summary>The mask of the selected image; null while none is loaded.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanPaint), nameof(EditorHint))]
    public partial MaskDocument? Mask { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ActiveClassIndex), nameof(CanPaint), nameof(EditorHint))]
    public partial DefectType? ActiveType { get; set; }

    /// <summary>The value the brush paints: the class index of <see cref="ActiveType"/>, 0 when there is none.</summary>
    public byte ActiveClassIndex => ActiveType?.ClassIndex ?? 0;

    [ObservableProperty]
    public partial int BrushRadius { get; set; }

    [ObservableProperty]
    public partial bool IsEraser { get; set; }

    /// <summary>True when drawing on the selected image is possible: a defect image of an active project, with a defect type chosen.</summary>
    public bool CanPaint => Mask is not null && CanChangeProject && SelectedImage is { IsDefect: true } && ActiveType is not null;

    /// <summary>Why the brush is not available, when it is not.</summary>
    public string EditorHint
    {
        get
        {
            if (SelectedImage is not { } image)
            {
                return Localizer[TextKeys.DatasetHintSelectImage];
            }

            if (!CanChangeProject)
            {
                return Localizer[TextKeys.DatasetErrorArchived];
            }

            if (!image.IsDefect)
            {
                return Localizer[TextKeys.DatasetHintOkImage];
            }

            return ActiveType is null ? Localizer[TextKeys.DatasetHintNoDefectTypes] : string.Empty;
        }
    }

    /// <summary>"Mark as defect" or "Mark as OK", depending on the selected image.</summary>
    public string LabelToggleText => Localizer[SelectedImage is { IsDefect: true } ? TextKeys.DatasetMarkAsOk : TextKeys.DatasetMarkAsDefect];

    // ----- camera -----

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CaptureCommand), nameof(OpenCameraCommand))]
    public partial bool IsCameraOpen { get; private set; }

    /// <summary>The camera to open: a local or a network one, picked from a list of names.</summary>
    public CameraChoiceViewModel Camera { get; }

    /// <summary>The most recent picture of the open camera, for the preview; <paramref name="buffer"/> is reused when it fits.</summary>
    public CameraFrame? GetCameraPreviewFrame(byte[]? buffer) => _cameraSession?.GetLatestFrame(buffer);

    public override async Task OnNavigatedToAsync()
    {
        ClearMessages();
        await Camera.RefreshAsync(ScopeToken);
        await RunAsync(nameof(OnNavigatedToAsync), ReloadProjectsAsync);
    }

    /// <summary>Called by the view when the page is hidden: the camera must not stay on behind another page.</summary>
    public Task OnNavigatedFromAsync()
    {
        // A network camera can take seconds to answer: an open still on its way is given up,
        // or it would finish behind the other page and nothing would close it.
        _cameraOpening?.Cancel();
        return CloseCameraAsync();
    }

    [RelayCommand(CanExecute = nameof(IsIdle))]
    public Task RefreshAsync()
    {
        ClearMessages();
        return RunAsync(nameof(RefreshAsync), ReloadProjectsAsync);
    }

    [RelayCommand(CanExecute = nameof(CanImport))]
    public async Task ImportFilesAsync()
    {
        if (!CanImport())
        {
            return;
        }

        ClearMessages();
        var files = await _files.PickImageFilesAsync(ScopeToken);
        if (files.Count > 0)
        {
            await ImportAsync(files);
        }
    }

    [RelayCommand(CanExecute = nameof(CanImport))]
    public async Task ImportFolderAsync()
    {
        if (!CanImport())
        {
            return;
        }

        ClearMessages();
        var folder = await _files.PickFolderAsync(ScopeToken);
        if (folder is null)
        {
            return;
        }

        IReadOnlyList<string> files = [];
        await RunAsync(nameof(ImportFolderAsync), async token => files = await _dataset.FindImageFilesAsync(folder, token));
        if (files.Count == 0)
        {
            ErrorMessage ??= Localizer[TextKeys.DatasetErrorNoImagesInFolder];
            return;
        }

        await ImportAsync(files);
    }

    [RelayCommand]
    public void CancelImport() => _importCancellation?.Cancel();

    [RelayCommand(CanExecute = nameof(CanOpenCamera))]
    public async Task OpenCameraAsync()
    {
        if (!CanOpenCamera())
        {
            return;
        }

        ClearMessages();
        await RunAsync(nameof(OpenCameraAsync), async token =>
        {
            if (Camera.ToSource() is not { } source)
            {
                return;
            }

            using var opening = CancellationTokenSource.CreateLinkedTokenSource(token);
            _cameraOpening = opening;
            Licenta.Core.Camera.CameraOpenResult opened;

            try
            {
                opened = await _camera.OpenAsync(source, opening.Token);
            }
            finally
            {
                _cameraOpening = null;
            }

            if (opened.Session is not { } session)
            {
                ErrorMessage = Camera.ErrorText(opened.Status);
                return;
            }

            if (opening.IsCancellationRequested)
            {
                // The page was left just as the camera answered.
                await session.DisposeAsync();
                return;
            }

            _cameraSession = session;
            session.FrameAvailable += OnCameraFrame;
            IsCameraOpen = true;
            Camera.Watch(session);
            _ = WatchCameraAsync(session);
        });
    }

    /// <summary>Closes the camera with a message when it stops delivering pictures by itself.</summary>
    private async Task WatchCameraAsync(ICameraSession session)
    {
        await session.Lost;
        if (ReferenceEquals(_cameraSession, session))
        {
            await CloseCameraAsync();
            ErrorMessage = Camera.LostText;
        }
    }

    [RelayCommand]
    public async Task CloseCameraAsync()
    {
        if (_cameraSession is not { } session)
        {
            return;
        }

        _cameraSession = null;
        IsCameraOpen = false;
        Camera.Unwatch();
        session.FrameAvailable -= OnCameraFrame;
        await session.DisposeAsync();
    }

    [RelayCommand(CanExecute = nameof(CanCapture))]
    public async Task CaptureAsync()
    {
        if (!CanCapture() || SelectedProject is not { } project || _cameraSession?.GetLatestFrame() is not { } frame)
        {
            return;
        }

        ClearMessages();
        var label = ImportLabel;
        await RunAsync(nameof(CaptureAsync), async token =>
        {
            var result = await _dataset.ImportFrameAsync(project, frame, label, token);
            await ShowImportResultAsync(result, token);
        });
    }

    [RelayCommand(CanExecute = nameof(CanUndo))]
    public void Undo() => Mask?.Undo();

    [RelayCommand(CanExecute = nameof(CanRedo))]
    public void Redo() => Mask?.Redo();

    [RelayCommand(CanExecute = nameof(CanClearMask))]
    public void ClearMask() => Mask?.Clear();

    [RelayCommand(CanExecute = nameof(CanSaveMask))]
    public async Task SaveMaskAsync()
    {
        if (!CanSaveMask())
        {
            return;
        }

        ClearMessages();
        await RunAsync(nameof(SaveMaskAsync), async token =>
        {
            if (await SaveCurrentMaskAsync(token))
            {
                InfoMessage = Localizer[TextKeys.DatasetMessageMaskSaved];
            }
        });
    }

    [RelayCommand(CanExecute = nameof(CanChangeImage))]
    public async Task ToggleLabelAsync()
    {
        if (!CanChangeImage() || SelectedProject is not { } project || SelectedImage is not { } item)
        {
            return;
        }

        ClearMessages();
        var toOk = item.IsDefect;
        await RunAsync(nameof(ToggleLabelAsync), async token =>
        {
            // Marking a defect image as OK throws away what was drawn on it.
            if (toOk && (item.IsAnnotated || Mask is { IsDirty: true }) && !await _dialogs.ConfirmAsync(
                    Localizer[TextKeys.DatasetMarkOkConfirmTitle],
                    Localizer[TextKeys.DatasetMarkOkConfirmMessage],
                    Localizer[TextKeys.DatasetMarkAsOk],
                    Localizer[TextKeys.CommonCancel],
                    token))
            {
                return;
            }

            var result = await _dataset.SetLabelAsync(project, item.Image, toOk ? ImageLabel.Ok : ImageLabel.Defect, token);
            if (result.Status != DatasetStatus.Done || result.Image is null)
            {
                await ShowFailureAsync(result.Status, nameof(ToggleLabelAsync), token);
                return;
            }

            item.Update(result.Image);
            if (toOk)
            {
                // What was drawn is gone with the label; the editor starts again from an empty mask.
                ReplaceMask(new MaskDocument());
            }

            RefreshAfterImageChange();
        });
    }

    [RelayCommand(CanExecute = nameof(CanChangeImage))]
    public async Task DeleteImageAsync()
    {
        if (!CanChangeImage() || SelectedProject is not { } project || SelectedImage is not { } item)
        {
            return;
        }

        ClearMessages();
        await RunAsync(nameof(DeleteImageAsync), async token =>
        {
            if (!await _dialogs.ConfirmAsync(
                    Localizer[TextKeys.DatasetDeleteConfirmTitle],
                    Localizer.Format(item.IsTest ? TextKeys.DatasetDeleteConfirmTestMessage : TextKeys.DatasetDeleteConfirmMessage, item.Name),
                    Localizer[TextKeys.DatasetDelete],
                    Localizer[TextKeys.CommonCancel],
                    token))
            {
                return;
            }

            var status = await _dataset.DeleteImageAsync(project, item.Image, token);
            if (status is not (DatasetStatus.Done or DatasetStatus.NotFound))
            {
                await ShowFailureAsync(status, nameof(DeleteImageAsync), token);
                return;
            }

            // Gone either way; the editor must not offer to save a mask for it.
            DropEditor();
            _allImages.Remove(item);
            ApplyFilter(null);
            UpdateSummary();
            MarkEvaluationOutdated();
            InfoMessage = Localizer.Format(TextKeys.DatasetMessageDeleted, item.Name);
        });
    }

    protected override void OnBusyChanged()
    {
        OnPropertyChanged(nameof(CanSelectProject));
        RefreshCommand.NotifyCanExecuteChanged();
        ImportFilesCommand.NotifyCanExecuteChanged();
        ImportFolderCommand.NotifyCanExecuteChanged();
        OpenCameraCommand.NotifyCanExecuteChanged();
        CaptureCommand.NotifyCanExecuteChanged();
        EvaluateCommand.NotifyCanExecuteChanged();
        NotifyEditorCommands();
    }

    protected override void OnUiLanguageChanged()
    {
        Camera.RefreshTexts();
        Labels[0].Name = Localizer[TextKeys.DatasetLabelOk];
        Labels[1].Name = Localizer[TextKeys.DatasetLabelDefect];
        Filters[0].Name = Localizer[TextKeys.DatasetFilterAll];
        Filters[1].Name = Localizer[TextKeys.DatasetLabelOk];
        Filters[2].Name = Localizer[TextKeys.DatasetLabelDefect];
        Filters[3].Name = Localizer[TextKeys.DatasetSplitTest];
        Filters[4].Name = Localizer[TextKeys.DatasetNotMarked];
        Filters[5].Name = Localizer[TextKeys.DatasetFilterFinding];

        foreach (var image in _allImages)
        {
            image.RefreshTexts();
        }

        UpdateSummary();
        RefreshEvaluationTexts();
        OnPropertyChanged(nameof(LabelToggleText));
        OnPropertyChanged(nameof(EditorHint));
        OnPropertyChanged(nameof(DefectTypesWarning));
        ClearMessages();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _importCancellation?.Cancel();
            _importCancellation?.Dispose();
            _importCancellation = null;

            // The evaluation owns its source (a using in EvaluateAsync); here it is only asked to stop.
            _evaluationCancellation?.Cancel();
            if (Mask is { } mask)
            {
                mask.Changed -= OnMaskChanged;
            }

            if (_cameraSession is { } session)
            {
                _cameraSession = null;
                Camera.Unwatch();
                Camera.PropertyChanged -= OnCameraChoiceChanged;
                session.FrameAvailable -= OnCameraFrame;

                // Releases the device; nothing waits for it.
                _ = session.DisposeAsync().AsTask();
            }
        }

        base.Dispose(disposing);
    }

    private bool Matches(ImageItemViewModel item, ImageFilter filter) => filter switch
    {
        ImageFilter.Ok => !item.IsDefect,
        ImageFilter.Defect => item.IsDefect,
        ImageFilter.Test => item.IsTest,
        ImageFilter.NotAnnotated => item.IsDefect && !item.IsAnnotated,
        ImageFilter.Finding => _findingImageIds.Contains(item.ImageId),
        _ => true,
    };

    private bool CanImport() => !IsBusy && !IsImporting && CanChangeProject;

    private bool CanOpenCamera() => CanImport() && !IsCameraOpen && Camera.SelectedOption is not null;

    // Not while the stream is being reopened: the picture shown then is an old one.
    private bool CanCapture() => CanImport() && IsCameraOpen && !Camera.IsReconnecting;

    private void OnCameraChoiceChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(CameraChoiceViewModel.IsReconnecting))
        {
            CaptureCommand.NotifyCanExecuteChanged();
        }
        else if (e.PropertyName == nameof(CameraChoiceViewModel.SelectedOption))
        {
            OpenCameraCommand.NotifyCanExecuteChanged();
        }
    }

    private bool CanChangeImage() => !IsBusy && !IsImporting && CanChangeProject && SelectedImage is not null && Mask is not null;

    private bool CanUndo() => !IsBusy && Mask is { CanUndo: true };

    private bool CanRedo() => !IsBusy && Mask is { CanRedo: true };

    private bool CanClearMask() => !IsBusy && CanPaint;

    private bool CanSaveMask() => !IsBusy && CanChangeProject && SelectedImage is { IsDefect: true } && Mask is { IsDirty: true };

    private void NotifyEditorCommands()
    {
        UndoCommand.NotifyCanExecuteChanged();
        RedoCommand.NotifyCanExecuteChanged();
        ClearMaskCommand.NotifyCanExecuteChanged();
        SaveMaskCommand.NotifyCanExecuteChanged();
        ToggleLabelCommand.NotifyCanExecuteChanged();
        DeleteImageCommand.NotifyCanExecuteChanged();
    }

    private void OnMaskChanged(object? sender, EventArgs e) => NotifyEditorCommands();

    private void OnCameraFrame(object? sender, EventArgs e) => CameraFrameAvailable?.Invoke(this, EventArgs.Empty);

    private async Task ImportAsync(IReadOnlyList<string> files)
    {
        if (SelectedProject is not { } project)
        {
            return;
        }

        if (files.Count > IDatasetService.MaxFilesPerImport)
        {
            ErrorMessage = Localizer.Format(TextKeys.DatasetErrorTooManyFiles, IDatasetService.MaxFilesPerImport);
            return;
        }

        var label = ImportLabel;
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(ScopeToken);
        _importCancellation = cancellation;
        ImportProcessed = 0;
        ImportTotal = files.Count;
        ImportProgressText = Localizer.Format(TextKeys.DatasetImportProgress, 0, files.Count);
        IsImporting = true;
        try
        {
            // Progress is delivered on this (UI) thread by Progress<T>.
            var progress = new Progress<ImportProgress>(p =>
            {
                ImportProcessed = p.Processed;
                ImportProgressText = Localizer.Format(TextKeys.DatasetImportProgress, p.Processed, p.Total);
            });

            await RunAsync(nameof(ImportAsync), async token =>
            {
                var result = await _dataset.ImportFilesAsync(project, files, label, progress, cancellation.Token);
                await ShowImportResultAsync(result, token);
            });
        }
        finally
        {
            IsImporting = false;
            _importCancellation = null;
        }
    }

    private async Task ShowImportResultAsync(ImportResult result, CancellationToken token)
    {
        // Whatever happened, the list shows what is in the project now.
        if (result.Imported > 0 && SelectedProject is { } project)
        {
            await LoadImagesAsync(project, token);
            MarkEvaluationOutdated();
        }

        if (result.Status != DatasetStatus.Done)
        {
            await ShowFailureAsync(result.Status, nameof(ImportAsync), token);
            if (result.Imported == 0)
            {
                return;
            }
        }

        var summary = Localizer.Format(TextKeys.DatasetImportSummary, result.Imported, result.Test, result.Duplicates, result.Rejected);
        if (result.NearDuplicates > 0)
        {
            summary = Localizer.Format(TextKeys.CommonSentences, summary, Localizer.Format(TextKeys.DatasetImportNearDuplicates, result.NearDuplicates));
        }

        if (result.Cancelled)
        {
            summary = Localizer.Format(TextKeys.CommonSentences, summary, Localizer[TextKeys.DatasetImportCancelled]);
        }

        if (result.Rejected > 0 || result.Imported == 0)
        {
            ErrorMessage ??= result.Rejected > 0
                ? Localizer.Format(TextKeys.CommonSentences, summary, Localizer[TextKeys.DatasetImportRejectedHint])
                : summary;
        }
        else
        {
            InfoMessage = summary;
        }
    }

    private async Task ReloadProjectsAsync(CancellationToken token)
    {
        // Archived projects are listed too, so their datasets can still be looked at.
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
        ProjectInfo? selected = null;
        foreach (var project in result.Projects)
        {
            if (project.ProjectId == wantedId)
            {
                selected = project;
            }
        }

        selected ??= result.Projects.Count == 1 ? result.Projects[0] : null;
        _selection.ProjectId = selected?.ProjectId ?? _selection.ProjectId;
        SetProject(selected);
        if (selected is not null)
        {
            await LoadProjectAsync(selected, token);
        }
    }

    /// <summary>
    /// Replaces the list of projects. A list control bound to the collection clears its selection
    /// when the collection is emptied and writes that back here; that is not the user choosing
    /// "no project", so it is ignored. The caller sets the selection afterwards.
    /// </summary>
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

        if (project is null)
        {
            DropEditor();
            _allImages.Clear();
            Images.Clear();
            DefectTypes.Clear();
            ActiveType = null;
            SetNoActiveTypes(false);
            UpdateSummary();
            ClearEvaluation();
        }

        OnBusyChanged();
    }

    private async Task LoadProjectAsync(ProjectInfo project, CancellationToken token)
    {
        var types = await _projects.ListDefectTypesAsync(project.ProjectId, token);
        if (SelectedProject?.ProjectId != project.ProjectId)
        {
            return;
        }

        // Read before the list is emptied: the bound control clears its selection at that moment.
        var activeId = ActiveType?.DefectTypeId;
        DefectTypes.Clear();
        _typeNames.Clear();
        if (types.Status == DatasetStatus.Done)
        {
            foreach (var type in types.Types)
            {
                // Inactive types too: an older evaluation may name them.
                _typeNames[type.ClassIndex] = type.Name;
                if (type.IsActive)
                {
                    DefectTypes.Add(type);
                }
            }
        }

        ActiveType = DefectTypes.FirstOrDefault(t => t.DefectTypeId == activeId) ?? DefectTypes.FirstOrDefault();

        // Only when the list was read: after a failed read nothing is known about the types.
        SetNoActiveTypes(types.Status == DatasetStatus.Done && DefectTypes.Count == 0);
        await LoadImagesAsync(project, token);
        if (SelectedProject?.ProjectId == project.ProjectId)
        {
            await LoadEvaluationsAsync(project, token);
        }
    }

    private async Task LoadImagesAsync(ProjectInfo project, CancellationToken token)
    {
        var result = await _dataset.ListImagesAsync(project.ProjectId, token);
        if (SelectedProject?.ProjectId != project.ProjectId)
        {
            return;
        }

        if (result.Status != DatasetStatus.Done)
        {
            DropEditor();
            _allImages.Clear();
            Images.Clear();
            UpdateSummary();
            await ShowFailureAsync(result.Status, nameof(LoadImagesAsync), token);
            return;
        }

        var selectedId = SelectedImage?.ImageId;
        _allImages.Clear();
        foreach (var image in result.Images)
        {
            _allImages.Add(new ImageItemViewModel(image, Localizer, (i, ct) => _dataset.ReadWorkImageAsync(project, i, ct)));
        }

        ApplyFilter(selectedId);
        UpdateSummary();
    }

    /// <summary>Rebuilds the visible list; keeps the image with <paramref name="keepSelectedId"/> selected if it is still shown.</summary>
    private void ApplyFilter(long? keepSelectedId)
    {
        var current = SelectedImage;
        ImageItemViewModel? selected = null;

        // The bound list clears its selection when the collection is emptied and writes that
        // back here. It must not close the editor: the selection is decided below.
        _settingSelection = true;
        try
        {
            Images.Clear();
            foreach (var item in _allImages)
            {
                if (Matches(item, Filter))
                {
                    Images.Add(item);
                    if (item.ImageId == keepSelectedId)
                    {
                        selected = item;
                    }
                }
            }

            SelectedImage = selected;
        }
        finally
        {
            _settingSelection = false;
        }

        // The same image stays in the editor untouched, even when the list was rebuilt around it.
        if (selected is not null && current is not null && selected.ImageId == current.ImageId && Mask is not null)
        {
            return;
        }

        if (current is not null || selected is not null)
        {
            HandleSelectedImageChanged(current, selected);
        }
    }

    private void UpdateSummary()
    {
        if (SelectedProject is null)
        {
            SummaryText = string.Empty;
            return;
        }

        int ok = 0, defect = 0, test = 0;
        foreach (var item in _allImages)
        {
            if (item.IsDefect)
            {
                defect++;
            }
            else
            {
                ok++;
            }

            if (item.IsTest)
            {
                test++;
            }
        }

        SummaryText = Localizer.Format(TextKeys.DatasetSummary, _allImages.Count, ok, defect, test);
    }

    private void RefreshAfterImageChange()
    {
        UpdateSummary();
        MarkEvaluationOutdated();
        OnPropertyChanged(nameof(LabelToggleText));
        OnPropertyChanged(nameof(CanPaint));
        OnPropertyChanged(nameof(EditorHint));
        NotifyEditorCommands();
    }

    /// <summary>Stores the mask in the editor. Returns false after showing why it could not.</summary>
    private async Task<bool> SaveCurrentMaskAsync(CancellationToken token)
    {
        if (SelectedProject is not { } project || SelectedImage is not { } item || Mask is not { } mask)
        {
            return false;
        }

        // The copy and its version are taken together: strokes drawn while the copy is being
        // stored are not part of it and must still count as unsaved afterwards.
        var version = mask.Version;
        var pixels = mask.Pixels.ToArray();
        var result = await _dataset.SaveMaskAsync(project, item.Image, pixels, token);
        if (result.Status != DatasetStatus.Done || result.Image is null)
        {
            await ShowFailureAsync(result.Status, nameof(SaveMaskAsync), token);
            return false;
        }

        mask.MarkSaved(version);
        item.Update(result.Image);
        RefreshAfterImageChange();
        return true;
    }

    /// <summary>Puts another mask in the editor, following its changes instead of the old one's.</summary>
    private void ReplaceMask(MaskDocument? mask)
    {
        if (Mask is { } old)
        {
            old.Changed -= OnMaskChanged;
        }

        if (mask is not null)
        {
            mask.Changed += OnMaskChanged;
        }

        Mask = mask;
        NotifyEditorCommands();
    }

    private void DropEditor()
    {
        _editorVersion++;
        if (Mask is { } mask)
        {
            mask.Changed -= OnMaskChanged;
        }

        Mask = null;
        EditorImage = null;
        _settingSelection = true;
        try
        {
            SelectedImage = null;
        }
        finally
        {
            _settingSelection = false;
        }

        NotifyEditorCommands();
    }

    /// <summary>Loads the picture and the mask of the newly selected image into the editor.</summary>
    private async Task OpenEditorAsync(ImageItemViewModel? previous, MaskDocument? previousMask, byte[]? previousPicture, ImageItemViewModel? item)
    {
        var version = ++_editorVersion;
        try
        {
            // Unsaved drawing on the image being left: ask before it is lost.
            if (previous is not null && previousMask is { IsDirty: true } && SelectedProject is { IsArchived: false } project && previous.IsDefect
                && await _dialogs.ConfirmAsync(
                    Localizer[TextKeys.DatasetUnsavedTitle],
                    Localizer.Format(TextKeys.DatasetUnsavedMessage, previous.Name),
                    Localizer[TextKeys.DatasetSaveMask],
                    Localizer[TextKeys.DatasetDiscard],
                    ScopeToken))
            {
                ImageUpdateResult saved;
                try
                {
                    saved = await _dataset.SaveMaskAsync(project, previous.Image, previousMask.Pixels.ToArray(), ScopeToken);
                }
                catch (Exception ex) when (ex is DataAccessException or StorageException)
                {
                    // The drawing was not stored: it must not be lost with the move to another image.
                    RestoreEditor(version, previous, previousMask, previousPicture);
                    throw;
                }

                if (saved.Status == DatasetStatus.Done && saved.Image is not null)
                {
                    previous.Update(saved.Image);
                    UpdateSummary();
                    MarkEvaluationOutdated();
                }
                else
                {
                    await ShowFailureAsync(saved.Status, nameof(SaveMaskAsync), ScopeToken);
                    RestoreEditor(version, previous, previousMask, previousPicture);
                    return;
                }
            }

            if (version != _editorVersion || item is null || SelectedProject is not { } current)
            {
                return;
            }

            var picture = await item.ReadWorkImageAsync(ScopeToken);
            var mask = await _dataset.LoadMaskAsync(current, item.Image, ScopeToken);
            if (version != _editorVersion)
            {
                return;
            }

            if (picture is null)
            {
                ErrorMessage = Localizer[TextKeys.DatasetErrorImageUnreadable];
            }
            else if (mask.Status == DatasetStatus.StorageFailed)
            {
                ErrorMessage = Localizer[TextKeys.DatasetErrorMaskUnreadable];
            }

            EditorImage = picture;
            ReplaceMask(new MaskDocument(mask.Pixels));
        }
        catch (DataAccessException ex)
        {
            Logger.UiDatabaseError(nameof(OpenEditorAsync), ex);
            ErrorMessage = Localizer[TextKeys.ErrorDatabase];
        }
        catch (StorageException ex)
        {
            Logger.DatasetStorageFailed(nameof(OpenEditorAsync), ex);
            ErrorMessage = Localizer[TextKeys.DatasetErrorStorage];
        }
        catch (OperationCanceledException)
        {
            // The window was closed.
        }
    }

    /// <summary>
    /// Goes back to the image the user was leaving, with its unsaved drawing, after saving that
    /// drawing failed. Nothing happens if the selection has moved on again in the meantime.
    /// </summary>
    private void RestoreEditor(int version, ImageItemViewModel image, MaskDocument mask, byte[]? picture)
    {
        if (version != _editorVersion)
        {
            return;
        }

        _settingSelection = true;
        try
        {
            SelectedImage = image;
        }
        finally
        {
            _settingSelection = false;
        }

        EditorImage = picture;
        ReplaceMask(mask);
    }

    private async Task ShowFailureAsync(DatasetStatus status, string operation, CancellationToken token)
    {
        if (await ShowCommonFailureAsync(status, token))
        {
            return;
        }

        if (status == DatasetStatus.Conflict)
        {
            ErrorMessage = Localizer[TextKeys.DatasetHintOkImage];
            return;
        }

        Logger.UiUnexpectedStatus(operation, status.ToString());
        ErrorMessage = Localizer[TextKeys.ErrorGeneric];
    }

    private async Task LoadSelectedProjectAsync(ProjectInfo project)
    {
        ClearMessages();
        await RunAsync(nameof(LoadSelectedProjectAsync), token => LoadProjectAsync(project, token));
    }

    partial void OnFilterChanged(ImageFilter value) => ApplyFilter(SelectedImage?.ImageId);

    partial void OnIsImportingChanged(bool value) => OnBusyChanged();

    partial void OnSelectedProjectChanged(ProjectInfo? value)
    {
        if (_settingSelection)
        {
            return;
        }

        // Chosen by the user from the list of projects.
        _selection.ProjectId = value?.ProjectId;
        DropEditor();
        _allImages.Clear();
        Images.Clear();
        DefectTypes.Clear();
        ActiveType = null;
        SetNoActiveTypes(false);
        UpdateSummary();
        ClearEvaluation();
        OnBusyChanged();
        if (value is not null)
        {
            _ = LoadSelectedProjectAsync(value);
        }
    }

    partial void OnSelectedImageChanged(ImageItemViewModel? oldValue, ImageItemViewModel? newValue)
    {
        if (!_settingSelection)
        {
            HandleSelectedImageChanged(oldValue, newValue);
        }
    }

    /// <summary>Closes the editor for the image that was selected and opens it for the new one.</summary>
    private void HandleSelectedImageChanged(ImageItemViewModel? oldValue, ImageItemViewModel? newValue)
    {
        var previousMask = Mask;
        var previousPicture = EditorImage;
        ReplaceMask(null);
        EditorImage = null;
        _ = OpenEditorAsync(oldValue, previousMask, previousPicture, newValue);
    }

    partial void OnActiveTypeChanged(DefectType? value) => NotifyEditorCommands();

    private void SetNoActiveTypes(bool value)
    {
        if (_noActiveTypes == value)
        {
            return;
        }

        _noActiveTypes = value;
        OnPropertyChanged(nameof(DefectTypesWarning));
    }
}
