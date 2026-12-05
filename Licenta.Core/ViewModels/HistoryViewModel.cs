using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Licenta.Core.Data;
using Licenta.Core.Dataset;
using Licenta.Core.Inspection;
using Licenta.Core.Logging;
using Licenta.Core.Ui;
using Microsoft.Extensions.Logging;

namespace Licenta.Core.ViewModels;

/// <summary>One recorded inspection in the list of the History page.</summary>
public sealed class HistoryItemViewModel : ObservableObject
{
    private readonly ILocalizer _localizer;

    public HistoryItemViewModel(InspectionHistoryItem item, ILocalizer localizer)
    {
        Item = item ?? throw new ArgumentNullException(nameof(item));
        _localizer = localizer ?? throw new ArgumentNullException(nameof(localizer));
    }

    public InspectionHistoryItem Item { get; }

    public long InspectionId => Item.InspectionId;

    public bool IsDefect => Item.IsDefect;

    public string Title => Item.OriginalName ?? _localizer[TextKeys.HistoryCameraImage];

    public string DetailText => Item.DefectTypeName is { } type
        ? _localizer.Format(TextKeys.InspectionItemDetail, InspectionTexts.Verdict(_localizer, Item.IsDefect), $"{type}, {InspectionTexts.Percent(Item.DefectProbability, _localizer.Culture)}")
        : _localizer.Format(TextKeys.InspectionItemDetail, InspectionTexts.Verdict(_localizer, Item.IsDefect), InspectionTexts.Percent(Item.DefectProbability, _localizer.Culture));

    public string InfoText => _localizer.Format(
        TextKeys.HistoryRowInfo,
        DateTime.SpecifyKind(Item.CreatedAtUtc, DateTimeKind.Utc).ToLocalTime().ToString("g", _localizer.Culture),
        Item.ProjectName,
        Item.Username);

    public void RefreshTexts() => OnPropertyChanged(string.Empty);

    public override string ToString() => $"{Title}, {DetailText}";
}

/// <summary>
/// The History page (docs/inspectie.md): the recorded inspections, newest first, filtered by
/// project, result, source and date, with the picture and defect map of the chosen one, and
/// export to CSV. Every user sees the whole history (the database decides what a role may read).
/// </summary>
public sealed partial class HistoryViewModel : DatasetPageViewModel
{
    private readonly IInspectionService _service;
    private readonly ISaveFilePicker _savePicker;
    private readonly TimeProvider _time;

    private InspectionHistoryFilter _activeFilter = new();
    private CancellationTokenSource? _exportCancellation;
    private Task _reload = Task.CompletedTask;
    private Task _detailLoad = Task.CompletedTask;
    private int _detailVersion;
    private bool _suppressReload;

    public HistoryViewModel(
        IInspectionService service,
        ISaveFilePicker savePicker,
        ISessionGuard guard,
        TimeProvider time,
        ILocalizer localizer,
        ViewScope scope,
        ILogger<HistoryViewModel> logger)
        : base(localizer, guard, scope, logger)
    {
        _service = service ?? throw new ArgumentNullException(nameof(service));
        _savePicker = savePicker ?? throw new ArgumentNullException(nameof(savePicker));
        _time = time ?? throw new ArgumentNullException(nameof(time));

        VerdictFilters =
        [
            new Choice<bool?>(null, Localizer[TextKeys.HistoryAllVerdicts]),
            new Choice<bool?>(false, Localizer[TextKeys.InspectionVerdictOk]),
            new Choice<bool?>(true, Localizer[TextKeys.InspectionVerdictDefect]),
        ];
        SourceFilters =
        [
            new Choice<InspectionSource?>(null, Localizer[TextKeys.HistoryAllSources]),
            new Choice<InspectionSource?>(InspectionSource.Folder, Localizer[TextKeys.HistorySourceFolder]),
            new Choice<InspectionSource?>(InspectionSource.Camera, Localizer[TextKeys.HistorySourceCamera]),
        ];
        ProjectFilters = [new Choice<int?>(null, Localizer[TextKeys.HistoryAllProjects])];
        _suppressReload = true;
        SelectedProjectFilter = ProjectFilters[0];
        SelectedVerdictFilter = VerdictFilters[0];
        SelectedSourceFilter = SourceFilters[0];
        _suppressReload = false;
    }

    public override AppPage Page => AppPage.History;

    public ObservableCollection<Choice<int?>> ProjectFilters { get; }

    public ObservableCollection<Choice<bool?>> VerdictFilters { get; }

    public ObservableCollection<Choice<InspectionSource?>> SourceFilters { get; }

    /// <summary>The inspections that match the filters, newest first.</summary>
    public ObservableCollection<HistoryItemViewModel> Items { get; } = [];

    /// <summary>The facts of the chosen inspection, one line each.</summary>
    public ObservableCollection<string> DetailLines { get; } = [];

    [ObservableProperty]
    public partial Choice<int?>? SelectedProjectFilter { get; set; }

    [ObservableProperty]
    public partial Choice<bool?>? SelectedVerdictFilter { get; set; }

    [ObservableProperty]
    public partial Choice<InspectionSource?>? SelectedSourceFilter { get; set; }

    /// <summary>First day shown (local date); null for no limit.</summary>
    [ObservableProperty]
    public partial DateTime? FromDate { get; set; }

    /// <summary>Last day shown, included (local date); null for no limit.</summary>
    [ObservableProperty]
    public partial DateTime? ToDate { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasItems), nameof(IsEmpty))]
    public partial bool HasLoaded { get; private set; }

    public bool HasItems => Items.Count > 0;

    public bool IsEmpty => HasLoaded && Items.Count == 0;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(LoadMoreCommand))]
    public partial bool HasMore { get; private set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CancelExportCommand))]
    public partial bool IsExporting { get; private set; }

    [ObservableProperty]
    public partial string? ExportProgressText { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelection))]
    public partial HistoryItemViewModel? SelectedItem { get; set; }

    public bool HasSelection => SelectedItem is not null;

    /// <summary>The 512×512 picture of the chosen inspection, as PNG; null when there is none.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasImage), nameof(ImageMissing), nameof(OverlayMask))]
    public partial byte[]? DetailImage { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasMask), nameof(OverlayMask))]
    public partial byte[]? DetailMask { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(OverlayMask))]
    public partial bool ShowMask { get; set; } = true;

    public bool HasImage => DetailImage is not null;

    public bool HasMask => DetailMask is not null;

    /// <summary>The map drawn over the picture; null when it is switched off or there is none.</summary>
    public byte[]? OverlayMask => ShowMask ? DetailMask : null;

    /// <summary>True when an inspection is chosen but its files are not on this computer.</summary>
    public bool ImageMissing => HasSelection && !_detailLoading && DetailImage is null;

    private bool _detailLoading;

    public override async Task OnNavigatedToAsync()
    {
        ClearMessages();
        await RunAsync(nameof(OnNavigatedToAsync), async token =>
        {
            await ReloadProjectFiltersAsync(token);
            await ReloadAsync(token);
        });
    }

    [RelayCommand(CanExecute = nameof(IsIdle))]
    public Task RefreshAsync()
    {
        ClearMessages();
        return RunAsync(nameof(RefreshAsync), ReloadAsync);
    }

    [RelayCommand(CanExecute = nameof(CanLoadMore))]
    public Task LoadMoreAsync()
    {
        if (!CanLoadMore())
        {
            return Task.CompletedTask;
        }

        ClearMessages();
        return RunAsync(nameof(LoadMoreAsync), async token =>
        {
            var before = Items[^1].InspectionId;
            var page = await _service.ListHistoryAsync(_activeFilter, before, token);
            if (page.Status != InspectionStatus.Done)
            {
                await ShowStatusAsync(page.Status);
                return;
            }

            foreach (var item in page.Items)
            {
                Items.Add(new HistoryItemViewModel(item, Localizer));
            }

            HasMore = page.HasMore;
            NotifyItems();
        });
    }

    [RelayCommand(CanExecute = nameof(IsIdle))]
    public async Task ExportCsvAsync()
    {
        if (IsBusy)
        {
            return;
        }

        ClearMessages();
        var name = InspectionRules.SuggestedExportName(_time.GetLocalNow());
        var path = await _savePicker.PickCsvSavePathAsync(name, ScopeToken);
        if (path is null)
        {
            return;
        }

        var filter = BuildFilter();

        // Created here, on the interface's context: the service reports from a pool thread, and
        // Progress<T> brings every report back to this context before it touches a property.
        var progress = new Progress<int>(rows =>
        {
            if (IsExporting)
            {
                ExportProgressText = Localizer.Format(TextKeys.HistoryExporting, FormatCount(rows));
            }
        });
        await RunAsync(nameof(ExportCsvAsync), async token =>
        {
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
            _exportCancellation = cancellation;
            IsExporting = true;
            ExportProgressText = Localizer.Format(TextKeys.HistoryExporting, FormatCount(0));
            try
            {
                var result = await _service.ExportCsvAsync(filter, path, progress, cancellation.Token);
                switch (result.Status)
                {
                    case InspectionStatus.Done:
                        InfoMessage = Localizer.Format(result.Truncated ? TextKeys.HistoryExportedTruncated : TextKeys.HistoryExported, FormatCount(result.Rows));
                        break;
                    case InspectionStatus.NotAuthorized:
                        await ShowStatusAsync(result.Status);
                        break;
                    default:
                        ErrorMessage = Localizer[TextKeys.HistoryExportFailed];
                        break;
                }
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                // Cancelled by the user: nothing was written.
            }
            finally
            {
                _exportCancellation = null;
                IsExporting = false;
                ExportProgressText = null;
            }
        });
    }

    [RelayCommand(CanExecute = nameof(IsExporting))]
    public void CancelExport() => _exportCancellation?.Cancel();

    /// <summary>The reload started by the last change of a filter; for tests.</summary>
    internal Task PendingReload => _reload;

    /// <summary>The picture load started by choosing an inspection; for tests.</summary>
    internal Task DetailLoad => _detailLoad;

    protected override void OnBusyChanged()
    {
        RefreshCommand.NotifyCanExecuteChanged();
        ExportCsvCommand.NotifyCanExecuteChanged();
        LoadMoreCommand.NotifyCanExecuteChanged();
    }

    protected override void OnUiLanguageChanged()
    {
        ProjectFilters[0].Name = Localizer[TextKeys.HistoryAllProjects];
        VerdictFilters[0].Name = Localizer[TextKeys.HistoryAllVerdicts];
        VerdictFilters[1].Name = Localizer[TextKeys.InspectionVerdictOk];
        VerdictFilters[2].Name = Localizer[TextKeys.InspectionVerdictDefect];
        SourceFilters[0].Name = Localizer[TextKeys.HistoryAllSources];
        SourceFilters[1].Name = Localizer[TextKeys.HistorySourceFolder];
        SourceFilters[2].Name = Localizer[TextKeys.HistorySourceCamera];
        foreach (var item in Items)
        {
            item.RefreshTexts();
        }

        ClearMessages();
        if (SelectedItem is not null)
        {
            FillDetailLines(SelectedItem.Item);
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _exportCancellation?.Cancel();
        }

        base.Dispose(disposing);
    }

    partial void OnSelectedProjectFilterChanged(Choice<int?>? value) => QueueReload();

    partial void OnSelectedVerdictFilterChanged(Choice<bool?>? value) => QueueReload();

    partial void OnSelectedSourceFilterChanged(Choice<InspectionSource?>? value) => QueueReload();

    partial void OnFromDateChanged(DateTime? value) => QueueReload();

    partial void OnToDateChanged(DateTime? value) => QueueReload();

    partial void OnSelectedItemChanged(HistoryItemViewModel? value)
    {
        var version = ++_detailVersion;
        DetailImage = null;
        DetailMask = null;
        DetailLines.Clear();
        if (value is null)
        {
            _detailLoad = Task.CompletedTask;
            OnPropertyChanged(nameof(ImageMissing));
            return;
        }

        FillDetailLines(value.Item);
        _detailLoading = true;
        OnPropertyChanged(nameof(ImageMissing));
        _detailLoad = LoadDetailAsync(value.Item, version);
    }

    private bool CanLoadMore() => HasMore && !IsBusy && Items.Count > 0;

    private void QueueReload()
    {
        if (_suppressReload)
        {
            return;
        }

        _reload = QueueReloadAsync();
    }

    private async Task QueueReloadAsync()
    {
        Task? started = null;
        await WhenIdleAsync(() => started = RunAsync(nameof(QueueReload), ReloadAsync));
        if (started is not null)
        {
            await started;
        }
    }

    private InspectionHistoryFilter BuildFilter()
    {
        DateTime? from = FromDate is { } first
            ? DateTime.SpecifyKind(first.Date, DateTimeKind.Local).ToUniversalTime()
            : null;

        // The last day is shown completely: up to the start of the next one.
        DateTime? to = ToDate is { } last
            ? DateTime.SpecifyKind(last.Date.AddDays(1), DateTimeKind.Local).ToUniversalTime()
            : null;

        return new InspectionHistoryFilter(
            SelectedProjectFilter?.Value,
            SelectedVerdictFilter?.Value,
            SelectedSourceFilter?.Value,
            from,
            to);
    }

    private async Task ReloadProjectFiltersAsync(CancellationToken token)
    {
        var list = await _service.ListProjectsAsync(token);
        if (list.Status != InspectionStatus.Done)
        {
            await ShowStatusAsync(list.Status);
            return;
        }

        var previous = SelectedProjectFilter?.Value;
        _suppressReload = true;
        try
        {
            while (ProjectFilters.Count > 1)
            {
                ProjectFilters.RemoveAt(ProjectFilters.Count - 1);
            }

            foreach (var project in list.Projects)
            {
                ProjectFilters.Add(new Choice<int?>(project.ProjectId, project.Name));
            }

            SelectedProjectFilter = ProjectFilters.FirstOrDefault(c => c.Value == previous) ?? ProjectFilters[0];
        }
        finally
        {
            _suppressReload = false;
        }
    }

    private async Task ReloadAsync(CancellationToken token)
    {
        var filter = BuildFilter();
        var page = await _service.ListHistoryAsync(filter, null, token);
        if (page.Status != InspectionStatus.Done)
        {
            await ShowStatusAsync(page.Status);
            return;
        }

        _activeFilter = filter;
        SelectedItem = null;
        Items.Clear();
        foreach (var item in page.Items)
        {
            Items.Add(new HistoryItemViewModel(item, Localizer));
        }

        HasMore = page.HasMore;
        HasLoaded = true;
        NotifyItems();
    }

    private void NotifyItems()
    {
        OnPropertyChanged(nameof(HasItems));
        OnPropertyChanged(nameof(IsEmpty));
        LoadMoreCommand.NotifyCanExecuteChanged();
    }

    private void FillDetailLines(InspectionHistoryItem item)
    {
        var culture = Localizer.Culture;
        DetailLines.Clear();
        DetailLines.Add(InspectionTexts.Verdict(Localizer, item.IsDefect));
        if (item.IsDefect)
        {
            DetailLines.Add(item.DefectTypeName is { } name
                ? Localizer.Format(TextKeys.InspectionDefectType, name)
                : Localizer[TextKeys.InspectionDefectTypeUnknown]);
        }

        DetailLines.Add(Localizer.Format(TextKeys.InspectionProbability, InspectionTexts.Percent(item.DefectProbability, culture), InspectionTexts.Percent(item.Threshold, culture)));
        DetailLines.Add(Localizer.Format(
            TextKeys.InspectionScores,
            InspectionTexts.Score(item.PatchcoreScore, culture),
            InspectionTexts.Score(item.SegformerScore, culture),
            InspectionTexts.Score(item.UnetppScore, culture)));
        DetailLines.Add(Localizer.Format(TextKeys.HistoryInferenceTime, item.InferenceMs.ToString("N0", culture)));
        DetailLines.Add(Localizer.Format(TextKeys.InspectionModelVersion, item.ModelVersion));
        DetailLines.Add(Localizer.Format(
            TextKeys.HistoryRowInfo,
            DateTime.SpecifyKind(item.CreatedAtUtc, DateTimeKind.Utc).ToLocalTime().ToString("g", culture),
            item.ProjectName,
            item.Username));
    }

    private async Task LoadDetailAsync(InspectionHistoryItem item, int version)
    {
        byte[]? image = null;
        byte[]? mask = null;
        try
        {
            image = await _service.ReadImageAsync(item.StorageKey, item.ImageKey, ScopeToken);
            if (image is not null && item.HasMask)
            {
                mask = await _service.ReadMaskAsync(item.StorageKey, item.ImageKey, ScopeToken);
            }
        }
        catch (OperationCanceledException)
        {
            return;
        }

        // Another inspection was chosen meanwhile.
        if (version != _detailVersion)
        {
            return;
        }

        _detailLoading = false;
        DetailImage = image;
        DetailMask = mask;
        OnPropertyChanged(nameof(ImageMissing));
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
            default:
                ErrorMessage = Localizer[TextKeys.ErrorGeneric];
                return;
        }
    }

    private string FormatCount(int value) => value.ToString("N0", Localizer.Culture);
}
