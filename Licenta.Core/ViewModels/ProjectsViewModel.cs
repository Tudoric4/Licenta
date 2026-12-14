using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Licenta.Core.Auth;
using Licenta.Core.Data;
using Licenta.Core.Dataset;
using Licenta.Core.Evaluation;
using Licenta.Core.Logging;
using Licenta.Core.Storage;
using Licenta.Core.Ui;
using Microsoft.Extensions.Logging;

namespace Licenta.Core.ViewModels;

/// <summary>
/// The project the user is working with, shared by the pages of one main window: choosing a
/// project on one page makes it the one the others open with. It is also kept on this computer
/// for the user (<see cref="ILastProjectStore"/>), so the pages open with it after a restart.
/// </summary>
public sealed class ProjectSelection
{
    private readonly ILastProjectStore? _store;
    private readonly int _userId;
    private int? _projectId;
    private bool _loaded;

    /// <summary>A selection that is not kept on disk (tests).</summary>
    public ProjectSelection()
    {
        _loaded = true;
    }

    public ProjectSelection(ILastProjectStore store, ISessionContext session)
    {
        ArgumentNullException.ThrowIfNull(session);
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _userId = session.CurrentUser?.UserId ?? 0;
        _loaded = _userId <= 0;
    }

    /// <summary>
    /// The project chosen in this window; null until one is chosen or loaded with
    /// <see cref="GetProjectIdAsync"/>. Setting a project also keeps it on this computer;
    /// setting null (nothing chosen) keeps the last one.
    /// </summary>
    public int? ProjectId
    {
        get => _projectId;
        set
        {
            if (value == _projectId)
            {
                return;
            }

            _projectId = value;
            if (value is { } id)
            {
                // A choice made in this window wins over whatever is still being loaded.
                _loaded = true;
                _store?.Save(_userId, id);
            }
        }
    }

    /// <summary>The project chosen in this window or, before any, the one kept for the user. Never throws for the file.</summary>
    public async Task<int?> GetProjectIdAsync(CancellationToken cancellationToken)
    {
        if (_loaded || _store is null)
        {
            return _projectId;
        }

        var stored = await _store.LoadAsync(_userId, cancellationToken);
        if (!_loaded)
        {
            _loaded = true;
            _projectId ??= stored;
        }

        return _projectId;
    }
}

/// <summary>
/// What the Projects and Dataset pages share: the busy flag, the two message lines and the
/// handling of the answers every dataset operation can give.
/// </summary>
public abstract partial class DatasetPageViewModel : PageViewModel
{
    private readonly ISessionGuard _guard;
    private readonly ViewScope _scope;

    /// <summary>Completes when the operation that set the busy flag has ended.</summary>
    private Task _idle = Task.CompletedTask;

    protected DatasetPageViewModel(ILocalizer localizer, ISessionGuard guard, ViewScope scope, ILogger logger)
        : base(localizer)
    {
        _guard = guard ?? throw new ArgumentNullException(nameof(guard));
        _scope = scope ?? throw new ArgumentNullException(nameof(scope));
        Logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    [ObservableProperty]
    public partial bool IsBusy { get; private set; }

    [ObservableProperty]
    public partial string? ErrorMessage { get; protected set; }

    /// <summary>What the last successful operation did.</summary>
    [ObservableProperty]
    public partial string? InfoMessage { get; protected set; }

    protected ILogger Logger { get; }

    /// <summary>Cancelled when the main window closes.</summary>
    protected CancellationToken ScopeToken => _scope.Token;

    protected bool IsIdle() => !IsBusy;

    /// <summary>See <see cref="ISessionGuard.IsLocked"/>.</summary>
    protected bool IsWindowLocked => _guard.IsLocked;

    /// <summary>See <see cref="ISessionGuard.KeepSessionAlive"/>.</summary>
    protected IDisposable KeepSessionAlive() => _guard.KeepSessionAlive();

    /// <summary>See <see cref="ISessionGuard.RenewSessionAsync"/>. UI thread only, like the guard itself.</summary>
    protected Task<bool> RenewSessionAsync(CancellationToken cancellationToken) => _guard.RenewSessionAsync(cancellationToken);

    protected void ClearMessages()
    {
        ErrorMessage = null;
        InfoMessage = null;
    }

    /// <summary>Called when <see cref="IsBusy"/> changed, to refresh what the commands allow.</summary>
    protected abstract void OnBusyChanged();

    /// <summary>
    /// Shows the message for an answer that is not Done and that means the same everywhere.
    /// Returns false for the answers whose meaning depends on the operation (invalid input,
    /// duplicate, conflict): the caller shows its own message for those.
    /// </summary>
    protected async Task<bool> ShowCommonFailureAsync(DatasetStatus status, CancellationToken token)
    {
        switch (status)
        {
            case DatasetStatus.NotAuthorized:
                ErrorMessage = Localizer[TextKeys.ErrorNotAuthorized];

                // If the session has ended, this takes the user back to the login screen.
                await _guard.VerifySessionAsync(token);
                return true;
            case DatasetStatus.NotFound:
                ErrorMessage = Localizer[TextKeys.DatasetErrorNotFound];
                return true;
            case DatasetStatus.Archived:
                ErrorMessage = Localizer[TextKeys.DatasetErrorArchived];
                return true;
            case DatasetStatus.StorageFailed:
                ErrorMessage = Localizer[TextKeys.DatasetErrorStorage];
                return true;
            default:
                return false;
        }
    }

    /// <summary>
    /// Runs one operation with the busy flag set; database and file errors become a generic message.
    /// Does nothing while another operation is running: work that must not be lost waits with
    /// <see cref="WhenIdleAsync"/> first.
    /// </summary>
    protected async Task RunAsync(string operation, Func<CancellationToken, Task> action)
    {
        ArgumentNullException.ThrowIfNull(action);
        if (IsBusy)
        {
            return;
        }

        // Set before the flag: whoever sees the page busy can already wait for this operation.
        var idle = new TaskCompletionSource();
        _idle = idle.Task;
        IsBusy = true;
        try
        {
            await action(_scope.Token);
        }
        catch (DataAccessException ex)
        {
            Logger.UiDatabaseError(operation, ex);
            ErrorMessage = Localizer[TextKeys.ErrorDatabase];
        }
        catch (StorageException ex)
        {
            Logger.DatasetStorageFailed(operation, ex);
            ErrorMessage = Localizer[TextKeys.DatasetErrorStorage];
        }
        catch (OperationCanceledException)
        {
            // The window was closed while the call was running.
        }
        finally
        {
            IsBusy = false;
            idle.SetResult();
        }
    }

    /// <summary>
    /// Waits until no operation started by <see cref="RunAsync"/> is running, then calls
    /// <paramref name="then"/> in the same step in which the page was found idle. Nothing else
    /// can make the page busy in between, so a <see cref="RunAsync"/> started by
    /// <paramref name="then"/> is never skipped. (A caller that awaits this method and only then
    /// starts something has no such guarantee: its continuation may run after another waiter's.)
    /// Called on the UI thread, like everything else here; the waiting itself never throws.
    /// </summary>
    protected async Task WhenIdleAsync(Action then)
    {
        ArgumentNullException.ThrowIfNull(then);

        // A loop: another waiter may have started the next operation before this one resumed.
        while (IsBusy)
        {
            await _idle;
        }

        then();
    }

    partial void OnIsBusyChanged(bool value) => OnBusyChanged();
}

/// <summary>One project in the list of the Projects page.</summary>
public sealed class ProjectItemViewModel : ObservableObject
{
    private readonly ILocalizer _localizer;

    public ProjectItemViewModel(ProjectInfo project, ILocalizer localizer)
    {
        Project = project ?? throw new ArgumentNullException(nameof(project));
        _localizer = localizer ?? throw new ArgumentNullException(nameof(localizer));
    }

    public ProjectInfo Project { get; }

    public int ProjectId => Project.ProjectId;

    public string Name => Project.Name;

    public bool IsArchived => Project.IsArchived;

    public string StatusText => _localizer[Project.IsArchived ? TextKeys.ProjectsStatusArchived : TextKeys.ProjectsStatusActive];

    public string ImagesText => Project.Counts.Images.ToString("N0", _localizer.Culture);

    public string OkText => Project.Counts.Ok.ToString("N0", _localizer.Culture);

    public string DefectText => Project.Counts.Defect.ToString("N0", _localizer.Culture);

    public string TestText => Project.Counts.Test.ToString("N0", _localizer.Culture);

    public string CreatedText => DateTime.SpecifyKind(Project.CreatedAtUtc, DateTimeKind.Utc).ToLocalTime().ToString("d", _localizer.Culture);

    public void RefreshTexts() => OnPropertyChanged(string.Empty);

    /// <summary>The name: what assistive technology reads for the row.</summary>
    public override string ToString() => Name;
}

/// <summary>One defect type of the selected project.</summary>
public sealed class DefectTypeItemViewModel : ObservableObject
{
    private readonly ILocalizer _localizer;

    public DefectTypeItemViewModel(DefectType type, ILocalizer localizer)
    {
        Type = type ?? throw new ArgumentNullException(nameof(type));
        _localizer = localizer ?? throw new ArgumentNullException(nameof(localizer));
    }

    public DefectType Type { get; }

    public string Name => Type.Name;

    public int ClassIndex => Type.ClassIndex;

    public bool IsActive => Type.IsActive;

    public string StatusText => _localizer[Type.IsActive ? TextKeys.DefectTypesStatusActive : TextKeys.DefectTypesStatusInactive];

    public void RefreshTexts() => OnPropertyChanged(string.Empty);

    public override string ToString() => Name;
}

/// <summary>
/// The Projects page (administrators only): create, rename, archive and restore projects, set
/// the optional region of interest, and define the defect types of a project. Every operation
/// is authorized by the database.
/// </summary>
public sealed partial class ProjectsViewModel : DatasetPageViewModel
{
    private readonly IProjectService _projects;
    private readonly IDatasetEvaluationService _evaluation;
    private readonly IDialogService _dialogs;
    private readonly ProjectSelection _selection;

    public ProjectsViewModel(
        IProjectService projects,
        IDatasetEvaluationService evaluation,
        IDialogService dialogs,
        ISessionGuard guard,
        ProjectSelection selection,
        ILocalizer localizer,
        ViewScope scope,
        ILogger<ProjectsViewModel> logger)
        : base(localizer, guard, scope, logger)
    {
        _projects = projects ?? throw new ArgumentNullException(nameof(projects));
        _evaluation = evaluation ?? throw new ArgumentNullException(nameof(evaluation));
        _dialogs = dialogs ?? throw new ArgumentNullException(nameof(dialogs));
        _selection = selection ?? throw new ArgumentNullException(nameof(selection));

        FormName = string.Empty;
        FormDescription = string.Empty;
        FormTestPercent = DatasetRules.DefaultTestPercent;
        NewTypeName = string.Empty;
        TypeName = string.Empty;
        ResetRoiFields(null);
        ResetThresholdFields(QualityThresholds.Default);
    }

    public override AppPage Page => AppPage.Projects;

    public ObservableCollection<ProjectItemViewModel> Projects { get; } = [];

    public ObservableCollection<DefectTypeItemViewModel> DefectTypes { get; } = [];

    [ObservableProperty]
    public partial bool ShowArchived { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ArchiveText), nameof(HasSelection), nameof(DefectTypesTitle))]
    [NotifyCanExecuteChangedFor(nameof(OpenEditFormCommand), nameof(ToggleArchivedCommand), nameof(AddTypeCommand))]
    public partial ProjectItemViewModel? SelectedProject { get; set; }

    public bool HasSelection => SelectedProject is not null;

    /// <summary>"Archive" or "Restore", depending on the selected project.</summary>
    public string ArchiveText => Localizer[SelectedProject is { IsArchived: true } ? TextKeys.ProjectsRestore : TextKeys.ProjectsArchive];

    public string DefectTypesTitle => SelectedProject is { } project ? Localizer.Format(TextKeys.DefectTypesTitle, project.Name) : string.Empty;

    // ----- create / edit form -----

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsCreating))]
    public partial bool IsFormOpen { get; private set; }

    /// <summary>The project being edited; null while a new one is created.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsCreating), nameof(IsEditing), nameof(FormTitle))]
    public partial ProjectItemViewModel? EditTarget { get; private set; }

    public bool IsCreating => IsFormOpen && EditTarget is null;

    public bool IsEditing => EditTarget is not null;

    public string FormTitle => Localizer[EditTarget is null ? TextKeys.ProjectsFormCreateTitle : TextKeys.ProjectsFormEditTitle];

    [ObservableProperty]
    public partial string FormName { get; set; }

    [ObservableProperty]
    public partial string FormDescription { get; set; }

    [ObservableProperty]
    public partial int FormTestPercent { get; set; }

    /// <summary>False once the project has images: the region can no longer change.</summary>
    [ObservableProperty]
    public partial bool CanEditRoi { get; private set; }

    [ObservableProperty]
    public partial bool UseRoi { get; set; }

    /// <summary>The region of interest in percent of the image width and height.</summary>
    [ObservableProperty]
    public partial double RoiLeft { get; set; }

    [ObservableProperty]
    public partial double RoiTop { get; set; }

    [ObservableProperty]
    public partial double RoiWidth { get; set; }

    [ObservableProperty]
    public partial double RoiHeight { get; set; }

    // What the project asks of its dataset before training (shown only while editing).

    [ObservableProperty]
    public partial int FormMinOkImages { get; set; }

    [ObservableProperty]
    public partial int FormMinPerDefectType { get; set; }

    /// <summary>The target accuracy in percent, with one decimal (99.0).</summary>
    [ObservableProperty]
    public partial double FormTargetAccuracy { get; set; }

    // ----- defect types -----

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(AddTypeCommand))]
    public partial string NewTypeName { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TypeActiveText))]
    [NotifyCanExecuteChangedFor(nameof(RenameTypeCommand), nameof(ToggleTypeActiveCommand))]
    public partial DefectTypeItemViewModel? SelectedType { get; set; }

    /// <summary>The name typed for the selected defect type.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RenameTypeCommand))]
    public partial string TypeName { get; set; }

    public string TypeActiveText => Localizer[SelectedType is { IsActive: false } ? TextKeys.DefectTypesActivate : TextKeys.DefectTypesDeactivate];

    public override Task OnNavigatedToAsync()
    {
        ClearMessages();
        return RunAsync(nameof(OnNavigatedToAsync), ReloadAsync);
    }

    [RelayCommand(CanExecute = nameof(IsIdle))]
    public Task RefreshAsync()
    {
        ClearMessages();
        return RunAsync(nameof(RefreshAsync), ReloadAsync);
    }

    [RelayCommand(CanExecute = nameof(IsIdle))]
    public void OpenCreateForm()
    {
        ClearMessages();
        EditTarget = null;
        FormName = string.Empty;
        FormDescription = string.Empty;
        FormTestPercent = DatasetRules.DefaultTestPercent;
        ResetRoiFields(null);
        ResetThresholdFields(QualityThresholds.Default);
        CanEditRoi = false;
        IsFormOpen = true;
    }

    [RelayCommand(CanExecute = nameof(CanChangeSelected))]
    public void OpenEditForm()
    {
        if (!CanChangeSelected() || SelectedProject is not { } target)
        {
            return;
        }

        ClearMessages();
        EditTarget = target;
        FormName = target.Project.Name;
        FormDescription = target.Project.Description ?? string.Empty;
        FormTestPercent = target.Project.TestPercent;
        ResetRoiFields(target.Project.Roi);
        ResetThresholdFields(target.Project.Thresholds);
        CanEditRoi = target.Project.Counts.Images == 0 && !target.Project.IsArchived;
        IsFormOpen = true;
    }

    [RelayCommand]
    public void CloseForm()
    {
        IsFormOpen = false;
        EditTarget = null;
        ErrorMessage = null;
    }

    [RelayCommand(CanExecute = nameof(IsIdle))]
    public async Task SaveFormAsync()
    {
        if (!IsFormOpen)
        {
            return;
        }

        InfoMessage = null;
        var name = DatasetRules.NormalizeName(FormName, DatasetRules.ProjectNameMaxLength);
        var description = DatasetRules.NormalizeDescription(FormDescription, out var descriptionValid);
        if (name is null)
        {
            ErrorMessage = Localizer[TextKeys.ProjectsErrorInvalidName];
            return;
        }

        if (!descriptionValid)
        {
            ErrorMessage = Localizer[TextKeys.ProjectsErrorInvalidDescription];
            return;
        }

        if (EditTarget is null && !DatasetRules.IsValidTestPercent(FormTestPercent))
        {
            ErrorMessage = Localizer.Format(TextKeys.ProjectsErrorInvalidTestPercent, DatasetRules.MinTestPercent, DatasetRules.MaxTestPercent);
            return;
        }

        RegionOfInterest? roi = null;
        if (EditTarget is not null && CanEditRoi && UseRoi)
        {
            roi = ReadRoiFields();
            if (roi is null)
            {
                ErrorMessage = Localizer[TextKeys.ProjectsErrorInvalidRoi];
                return;
            }
        }

        QualityThresholds? thresholds = null;
        if (EditTarget is not null)
        {
            thresholds = ReadThresholdFields();
            if (thresholds is null)
            {
                ErrorMessage = ThresholdsMessage();
                return;
            }
        }

        ErrorMessage = null;
        var target = EditTarget;
        var testPercent = FormTestPercent;
        var roiEditable = CanEditRoi;

        await RunAsync(nameof(SaveFormAsync), async token =>
        {
            DatasetStatus status;
            int? selectId;
            var thresholdsRefused = false;
            if (target is null)
            {
                var created = await _projects.CreateAsync(name, description, testPercent, token);
                status = created.Status;
                selectId = created.ProjectId;
            }
            else
            {
                selectId = target.ProjectId;
                status = await _projects.UpdateAsync(target.ProjectId, name, description, token);
                if (status == DatasetStatus.Done && roiEditable && roi != target.Project.Roi)
                {
                    status = await _projects.SetRoiAsync(target.ProjectId, roi, token);
                    if (status == DatasetStatus.Conflict)
                    {
                        // Images were added since the form was opened, or the project has a model
                        // (the page does not know about models; the database does).
                        await ReloadAsync(token);
                        ErrorMessage = Localizer[TextKeys.ProjectsErrorRoiLocked];
                        return;
                    }
                }

                if (status == DatasetStatus.Done && thresholds is not null && thresholds != target.Project.Thresholds)
                {
                    status = await _evaluation.SetThresholdsAsync(target.ProjectId, thresholds, token);
                    thresholdsRefused = status == DatasetStatus.InvalidInput;
                }
            }

            switch (status)
            {
                case DatasetStatus.Done:
                    IsFormOpen = false;
                    EditTarget = null;
                    // A project that was just created becomes the selected one.
                    await ReloadAsync(selectId, token);
                    InfoMessage = Localizer.Format(target is null ? TextKeys.ProjectsMessageCreated : TextKeys.ProjectsMessageSaved, name);
                    break;
                case DatasetStatus.Duplicate:
                    ErrorMessage = Localizer[TextKeys.ProjectsErrorNameTaken];
                    break;
                case DatasetStatus.InvalidInput when thresholdsRefused:
                    // The name and the region were stored; only the requirements were refused.
                    await ReloadAsync(selectId, token);
                    ErrorMessage = ThresholdsMessage();
                    break;
                case DatasetStatus.InvalidInput:
                    ErrorMessage = Localizer[TextKeys.ProjectsErrorInvalidName];
                    break;
                default:
                    await ShowFailureAsync(status, nameof(SaveFormAsync), token);
                    break;
            }
        });
    }

    [RelayCommand(CanExecute = nameof(CanChangeSelected))]
    public async Task ToggleArchivedAsync()
    {
        if (!CanChangeSelected() || SelectedProject is not { } target)
        {
            return;
        }

        ClearMessages();
        var archive = !target.IsArchived;
        await RunAsync(nameof(ToggleArchivedAsync), async token =>
        {
            if (archive && !await _dialogs.ConfirmAsync(
                    Localizer[TextKeys.ProjectsArchiveConfirmTitle],
                    Localizer.Format(TextKeys.ProjectsArchiveConfirmMessage, target.Name),
                    Localizer[TextKeys.ProjectsArchive],
                    Localizer[TextKeys.CommonCancel],
                    token))
            {
                return;
            }

            var status = await _projects.SetArchivedAsync(target.ProjectId, archive, token);
            if (status == DatasetStatus.Done)
            {
                // An archived project disappears from the list unless archived ones are shown.
                await ReloadAsync(token);
                InfoMessage = Localizer.Format(archive ? TextKeys.ProjectsMessageArchived : TextKeys.ProjectsMessageRestored, target.Name);
            }
            else
            {
                await ShowFailureAsync(status, nameof(ToggleArchivedAsync), token);
            }
        });
    }

    [RelayCommand(CanExecute = nameof(CanAddType))]
    public async Task AddTypeAsync()
    {
        if (!CanAddType() || SelectedProject is not { } project)
        {
            return;
        }

        ClearMessages();
        var name = DatasetRules.NormalizeName(NewTypeName, DatasetRules.DefectTypeNameMaxLength);
        if (name is null)
        {
            ErrorMessage = Localizer[TextKeys.DefectTypesErrorInvalidName];
            return;
        }

        await RunAsync(nameof(AddTypeAsync), async token =>
        {
            var status = await _projects.AddDefectTypeAsync(project.ProjectId, name, token);
            switch (status)
            {
                case DatasetStatus.Done:
                    NewTypeName = string.Empty;
                    await LoadDefectTypesAsync(project.ProjectId, token);
                    InfoMessage = Localizer.Format(TextKeys.DefectTypesMessageAdded, name);
                    break;
                case DatasetStatus.Conflict:
                    ErrorMessage = Localizer.Format(TextKeys.DefectTypesErrorLimit, DatasetRules.MaxDefectTypesPerProject);
                    break;
                default:
                    await ShowTypeFailureAsync(status, nameof(AddTypeAsync), token);
                    break;
            }
        });
    }

    [RelayCommand(CanExecute = nameof(CanRenameType))]
    public Task RenameTypeAsync() => ChangeTypeAsync(nameof(RenameTypeAsync), rename: true);

    [RelayCommand(CanExecute = nameof(CanChangeType))]
    public Task ToggleTypeActiveAsync() => ChangeTypeAsync(nameof(ToggleTypeActiveAsync), rename: false);

    protected override void OnBusyChanged()
    {
        RefreshCommand.NotifyCanExecuteChanged();
        OpenCreateFormCommand.NotifyCanExecuteChanged();
        OpenEditFormCommand.NotifyCanExecuteChanged();
        SaveFormCommand.NotifyCanExecuteChanged();
        ToggleArchivedCommand.NotifyCanExecuteChanged();
        AddTypeCommand.NotifyCanExecuteChanged();
        RenameTypeCommand.NotifyCanExecuteChanged();
        ToggleTypeActiveCommand.NotifyCanExecuteChanged();
    }

    protected override void OnUiLanguageChanged()
    {
        foreach (var project in Projects)
        {
            project.RefreshTexts();
        }

        foreach (var type in DefectTypes)
        {
            type.RefreshTexts();
        }

        OnPropertyChanged(nameof(ArchiveText));
        OnPropertyChanged(nameof(DefectTypesTitle));
        OnPropertyChanged(nameof(FormTitle));
        OnPropertyChanged(nameof(TypeActiveText));

        // Messages already on screen were built in the previous language.
        ClearMessages();
    }

    private static double ToPercent(int tenThousandths) => tenThousandths / 100.0;

    private bool CanChangeSelected() => !IsBusy && SelectedProject is not null;

    private bool CanAddType() => !IsBusy && SelectedProject is { IsArchived: false } && !string.IsNullOrWhiteSpace(NewTypeName);

    private bool CanChangeType() => !IsBusy && SelectedProject is { IsArchived: false } && SelectedType is not null;

    private bool CanRenameType() => CanChangeType() && !string.IsNullOrWhiteSpace(TypeName);

    private void ResetRoiFields(RegionOfInterest? roi)
    {
        UseRoi = roi is not null;
        var region = roi ?? new RegionOfInterest(0, 0, RegionOfInterest.Full, RegionOfInterest.Full);
        RoiLeft = ToPercent(region.X);
        RoiTop = ToPercent(region.Y);
        RoiWidth = ToPercent(region.Width);
        RoiHeight = ToPercent(region.Height);
    }

    /// <summary>What the dataset requirements may be, for the message shown when they are refused.</summary>
    private string ThresholdsMessage() => Localizer.Format(
        TextKeys.ProjectsErrorInvalidThresholds,
        DatasetRules.MinOkImagesLowest,
        DatasetRules.MinImagesPerDefectTypeLowest,
        DatasetRules.ThresholdImagesHighest,
        DatasetRules.MinTargetAccuracyPermille / 10d,
        DatasetRules.MaxTargetAccuracyPermille / 10d);

    private void ResetThresholdFields(QualityThresholds thresholds)
    {
        FormMinOkImages = thresholds.MinOkImages;
        FormMinPerDefectType = thresholds.MinImagesPerDefectType;
        FormTargetAccuracy = thresholds.TargetAccuracyPermille / 10d;
    }

    /// <summary>The thresholds typed in the form, or null when they are outside the allowed ranges.</summary>
    private QualityThresholds? ReadThresholdFields()
    {
        if (!double.IsFinite(FormTargetAccuracy) || FormTargetAccuracy is < 0 or > 100)
        {
            return null;
        }

        var thresholds = new QualityThresholds(
            FormMinOkImages,
            FormMinPerDefectType,
            (int)Math.Round(FormTargetAccuracy * 10, MidpointRounding.AwayFromZero));
        return DatasetRules.IsValid(thresholds) ? thresholds : null;
    }

    /// <summary>The region typed in the form, or null when the numbers do not describe a valid one.</summary>
    private RegionOfInterest? ReadRoiFields()
    {
        if (!double.IsFinite(RoiLeft) || !double.IsFinite(RoiTop) || !double.IsFinite(RoiWidth) || !double.IsFinite(RoiHeight)
            || Math.Abs(RoiLeft) > 100 || Math.Abs(RoiTop) > 100 || Math.Abs(RoiWidth) > 100 || Math.Abs(RoiHeight) > 100)
        {
            return null;
        }

        var region = new RegionOfInterest(
            (int)Math.Round(RoiLeft * 100, MidpointRounding.AwayFromZero),
            (int)Math.Round(RoiTop * 100, MidpointRounding.AwayFromZero),
            (int)Math.Round(RoiWidth * 100, MidpointRounding.AwayFromZero),
            (int)Math.Round(RoiHeight * 100, MidpointRounding.AwayFromZero));
        return DatasetRules.IsValid(region) ? region : null;
    }

    private async Task ChangeTypeAsync(string operation, bool rename)
    {
        if (!CanChangeType() || SelectedProject is not { } project || SelectedType is not { } type)
        {
            return;
        }

        ClearMessages();
        var name = rename ? DatasetRules.NormalizeName(TypeName, DatasetRules.DefectTypeNameMaxLength) : type.Name;
        if (name is null)
        {
            ErrorMessage = Localizer[TextKeys.DefectTypesErrorInvalidName];
            return;
        }

        var active = rename ? type.IsActive : !type.IsActive;
        await RunAsync(operation, async token =>
        {
            var status = await _projects.UpdateDefectTypeAsync(type.Type.DefectTypeId, name, active, token);
            if (status == DatasetStatus.Done)
            {
                await LoadDefectTypesAsync(project.ProjectId, token);
                InfoMessage = Localizer.Format(TextKeys.DefectTypesMessageSaved, name);
            }
            else
            {
                await ShowTypeFailureAsync(status, operation, token);
            }
        });
    }

    private async Task ShowTypeFailureAsync(DatasetStatus status, string operation, CancellationToken token)
    {
        switch (status)
        {
            case DatasetStatus.Duplicate:
                ErrorMessage = Localizer[TextKeys.DefectTypesErrorNameTaken];
                break;
            case DatasetStatus.InvalidInput:
                ErrorMessage = Localizer[TextKeys.DefectTypesErrorInvalidName];
                break;
            default:
                await ShowFailureAsync(status, operation, token);
                break;
        }
    }

    private async Task ShowFailureAsync(DatasetStatus status, string operation, CancellationToken token)
    {
        if (await ShowCommonFailureAsync(status, token))
        {
            if (status is DatasetStatus.NotFound or DatasetStatus.Archived)
            {
                // The list on screen is out of date.
                var message = ErrorMessage;
                await ReloadAsync(token);
                ErrorMessage = message;
            }

            return;
        }

        Logger.UiUnexpectedStatus(operation, status.ToString());
        ErrorMessage = Localizer[TextKeys.ErrorGeneric];
    }

    private Task ReloadAsync(CancellationToken token) => ReloadAsync(null, token);

    /// <summary>Reads the list again; selects <paramref name="selectId"/> when given, otherwise keeps the selection.</summary>
    private async Task ReloadAsync(int? selectId, CancellationToken token)
    {
        var result = await _projects.ListAsync(ShowArchived, token);
        if (result.Status != DatasetStatus.Done)
        {
            _loadingSelection = true;
            try
            {
                Projects.Clear();
                SelectedProject = null;
            }
            finally
            {
                _loadingSelection = false;
            }

            DefectTypes.Clear();
            if (!await ShowCommonFailureAsync(result.Status, token))
            {
                Logger.UiUnexpectedStatus(nameof(ReloadAsync), result.Status.ToString());
                ErrorMessage = Localizer[TextKeys.ErrorGeneric];
            }

            return;
        }

        // The project chosen last, on any page of the window (or the start page), wins over the
        // one this page showed before: the pages agree on one project.
        var wantedId = selectId ?? await _selection.GetProjectIdAsync(token) ?? SelectedProject?.ProjectId;
        ProjectItemViewModel? selected = null;

        // A list control bound to the collection clears its selection when the collection is
        // emptied, and writes that back here. That is not the user choosing "nothing".
        _loadingSelection = true;
        try
        {
            Projects.Clear();
            foreach (var project in result.Projects)
            {
                var item = new ProjectItemViewModel(project, Localizer);
                Projects.Add(item);
                if (project.ProjectId == wantedId)
                {
                    selected = item;
                }
            }

            SelectedProject = selected;
        }
        finally
        {
            _loadingSelection = false;
        }

        _selection.ProjectId = selected?.ProjectId ?? _selection.ProjectId;
        if (selected is null)
        {
            DefectTypes.Clear();
            SelectedType = null;
        }
        else
        {
            await LoadDefectTypesAsync(selected.ProjectId, token);
        }
    }

    private bool _loadingSelection;

    private async Task LoadDefectTypesAsync(int projectId, CancellationToken token)
    {
        var result = await _projects.ListDefectTypesAsync(projectId, token);
        if (SelectedProject?.ProjectId != projectId)
        {
            // The selection moved on while the call was running.
            return;
        }

        // Read before the list is emptied: the bound control clears its selection at that moment.
        var selectedId = SelectedType?.Type.DefectTypeId;
        DefectTypes.Clear();
        DefectTypeItemViewModel? selected = null;
        if (result.Status == DatasetStatus.Done)
        {
            foreach (var type in result.Types)
            {
                var item = new DefectTypeItemViewModel(type, Localizer);
                DefectTypes.Add(item);
                if (type.DefectTypeId == selectedId)
                {
                    selected = item;
                }
            }
        }
        else if (!await ShowCommonFailureAsync(result.Status, token))
        {
            Logger.UiUnexpectedStatus(nameof(LoadDefectTypesAsync), result.Status.ToString());
            ErrorMessage = Localizer[TextKeys.ErrorGeneric];
        }

        SelectedType = selected;
    }

    partial void OnShowArchivedChanged(bool value) => _ = RunAsync(nameof(OnShowArchivedChanged), ReloadAsync);

    partial void OnSelectedTypeChanged(DefectTypeItemViewModel? value) => TypeName = value?.Name ?? string.Empty;

    partial void OnSelectedProjectChanged(ProjectItemViewModel? value)
    {
        if (_loadingSelection)
        {
            return;
        }

        // Chosen by the user: remember it for the Dataset page and show its defect types.
        _selection.ProjectId = value?.ProjectId;
        DefectTypes.Clear();
        SelectedType = null;
        if (value is not null)
        {
            _ = LoadTypesForSelectionAsync(value.ProjectId);
        }
    }

    private async Task LoadTypesForSelectionAsync(int projectId)
    {
        try
        {
            await LoadDefectTypesAsync(projectId, ScopeToken);
        }
        catch (DataAccessException ex)
        {
            Logger.UiDatabaseError(nameof(LoadTypesForSelectionAsync), ex);
            ErrorMessage = Localizer[TextKeys.ErrorDatabase];
        }
        catch (OperationCanceledException)
        {
            // The window was closed.
        }
    }
}
