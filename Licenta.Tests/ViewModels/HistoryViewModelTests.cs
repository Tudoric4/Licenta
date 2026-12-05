using System.Text.RegularExpressions;
using Licenta.Core.Inspection;
using Licenta.Core.Ui;
using Licenta.Core.ViewModels;
using Licenta.Tests.Fakes;

namespace Licenta.Tests.ViewModels;

public sealed class HistoryViewModelTests : IDisposable
{
    private readonly FakeInspectionService _service = new();
    private readonly FakeSaveFilePicker _picker = new() { Path = @"C:\out\history.csv" };
    private readonly FakeSessionGuard _guard = new();
    private readonly ManualTimeProvider _time = new();
    private readonly FakeLocalizer _localizer = new();
    private readonly ViewScope _scope = new();
    private readonly ListLoggerProvider _logs = new();
    private readonly HistoryViewModel _vm;
    private readonly Guid _storage = Guid.NewGuid();

    public HistoryViewModelTests()
    {
        _service.Projects.Add(new InspectionProject(1, _storage, "Line A", null, 3, DateTime.UtcNow));
        _service.Projects.Add(new InspectionProject(2, Guid.NewGuid(), "Line B", null, null, null));
        _vm = new HistoryViewModel(_service, _picker, _guard, _time, _localizer, _scope, _logs.CreateLogger<HistoryViewModel>());
    }

    public void Dispose()
    {
        _vm.Dispose();
        _scope.Dispose();
        _logs.Dispose();
    }

    private InspectionHistoryItem Item(long id, bool defect = false, InspectionSource source = InspectionSource.Folder, int project = 1, bool mask = false) =>
        new(
            id, project, project == 1 ? "Line A" : "Line B", _storage, Guid.NewGuid(), mask, source,
            source == InspectionSource.Folder ? $"part-{id}.png" : null, 3, defect, defect ? 0.9 : 0.1, 0.5,
            defect ? "Scratch" : null, defect ? 1 : null, 3.5, 0.25, 0.125, defect ? 40 : 0, 38, "op",
            new DateTime(2026, 3, 1, 12, 0, 0, DateTimeKind.Utc).AddSeconds(id));

    private void Seed(int count)
    {
        for (var i = 1; i <= count; i++)
        {
            _service.History.Add(Item(i, defect: i % 2 == 0));
        }
    }

    private static async Task Within(Task task) => await task.WaitAsync(TimeSpan.FromSeconds(30));

    [Fact]
    public async Task Opening_the_page_lists_the_projects_in_the_filter_and_the_newest_inspections()
    {
        Seed(3);

        await _vm.OnNavigatedToAsync();

        Assert.Equal(AppPage.History, _vm.Page);
        Assert.Equal([null, 1, 2], _vm.ProjectFilters.Select(p => p.Value));
        Assert.Equal(TextKeys.HistoryAllProjects, _vm.ProjectFilters[0].Name);
        Assert.Equal([3L, 2L, 1L], _vm.Items.Select(i => i.InspectionId));
        Assert.True(_vm.HasItems);
        Assert.False(_vm.IsEmpty);
        Assert.False(_vm.HasMore);
        Assert.Single(_service.HistoryRequests);
        Assert.Null(_service.HistoryRequests[0].BeforeId);
    }

    [Fact]
    public async Task An_empty_history_says_so()
    {
        await _vm.OnNavigatedToAsync();

        Assert.True(_vm.IsEmpty);
        Assert.False(_vm.HasItems);
    }

    [Fact]
    public async Task A_failing_history_gives_a_message_and_a_lost_session_goes_back_to_the_guard()
    {
        _service.HistoryStatus = InspectionStatus.NotAuthorized;

        await _vm.OnNavigatedToAsync();

        Assert.Equal(TextKeys.ErrorNotAuthorized, _vm.ErrorMessage);
        Assert.Equal(1, _guard.Calls);
        Assert.False(_vm.IsEmpty);
    }

    [Fact]
    public async Task A_database_error_gives_the_generic_message()
    {
        _service.HistoryFailure = new Licenta.Core.Data.DataAccessException("down", new InvalidOperationException("secret"));

        await _vm.OnNavigatedToAsync();

        Assert.Equal(TextKeys.ErrorDatabase, _vm.ErrorMessage);
        Assert.False(_vm.IsBusy);
    }

    [Fact]
    public async Task A_full_page_offers_more_and_load_more_continues_after_the_oldest_row_shown()
    {
        Seed(250);
        _service.PageSize = 200;
        await _vm.OnNavigatedToAsync();
        Assert.True(_vm.HasMore);
        Assert.True(_vm.LoadMoreCommand.CanExecute(null));
        Assert.Equal(200, _vm.Items.Count);

        await _vm.LoadMoreCommand.ExecuteAsync(null);

        Assert.Equal(250, _vm.Items.Count);
        Assert.Equal(51L, _service.HistoryRequests[^1].BeforeId);
        Assert.False(_vm.HasMore);
        Assert.False(_vm.LoadMoreCommand.CanExecute(null));
        Assert.Equal(250, _vm.Items.Select(i => i.InspectionId).Distinct().Count());
    }

    [Fact]
    public async Task Changing_a_filter_reloads_the_list_with_that_filter()
    {
        Seed(4);
        await _vm.OnNavigatedToAsync();

        _vm.SelectedVerdictFilter = _vm.VerdictFilters[2];
        await Within(_vm.PendingReload);

        Assert.Equal([4L, 2L], _vm.Items.Select(i => i.InspectionId));
        Assert.Equal(true, _service.HistoryRequests[^1].Filter.IsDefect);

        _vm.SelectedSourceFilter = _vm.SourceFilters[2];
        await Within(_vm.PendingReload);

        Assert.Empty(_vm.Items);
        Assert.Equal(InspectionSource.Camera, _service.HistoryRequests[^1].Filter.Source);
        Assert.True(_vm.IsEmpty);
    }

    [Fact]
    public async Task The_project_filter_uses_the_project_id()
    {
        Seed(2);
        _service.History.Add(Item(10, project: 2));
        await _vm.OnNavigatedToAsync();

        _vm.SelectedProjectFilter = _vm.ProjectFilters.Single(p => p.Value == 2);
        await Within(_vm.PendingReload);

        Assert.Equal([10L], _vm.Items.Select(i => i.InspectionId));
        Assert.Equal(2, _service.HistoryRequests[^1].Filter.ProjectId);
    }

    [Fact]
    public async Task The_last_day_of_the_date_filter_is_shown_completely()
    {
        await _vm.OnNavigatedToAsync();
        var from = new DateTime(2026, 3, 1);
        var to = new DateTime(2026, 3, 10);

        _vm.FromDate = from;
        await Within(_vm.PendingReload);
        _vm.ToDate = to;
        await Within(_vm.PendingReload);

        var filter = _service.HistoryRequests[^1].Filter;
        Assert.Equal(DateTime.SpecifyKind(from, DateTimeKind.Local).ToUniversalTime(), filter.FromUtc);
        Assert.Equal(DateTime.SpecifyKind(to.AddDays(1), DateTimeKind.Local).ToUniversalTime(), filter.ToUtc);
    }

    [Fact]
    public async Task Refresh_reads_the_first_page_again()
    {
        Seed(2);
        await _vm.OnNavigatedToAsync();
        _service.History.Add(Item(3));

        await _vm.RefreshCommand.ExecuteAsync(null);

        Assert.Equal(3, _vm.Items.Count);
        Assert.Equal(3L, _vm.Items[0].InspectionId);
    }

    // ===== the chosen inspection =====

    [Fact]
    public async Task Choosing_an_inspection_shows_its_facts_picture_and_map()
    {
        var defect = Item(5, defect: true, mask: true);
        _service.History.Add(defect);
        _service.Images[(_storage, defect.ImageKey)] = [1, 2];
        _service.Masks[(_storage, defect.ImageKey)] = [3];
        await _vm.OnNavigatedToAsync();

        _vm.SelectedItem = _vm.Items[0];
        await Within(_vm.DetailLoad);

        Assert.True(_vm.HasSelection);
        Assert.Equal([1, 2], _vm.DetailImage);
        Assert.Equal([3], _vm.OverlayMask);
        Assert.True(_vm.HasMask);
        Assert.False(_vm.ImageMissing);
        Assert.Contains(TextKeys.InspectionVerdictDefect, _vm.DetailLines);
        Assert.Contains($"{TextKeys.InspectionDefectType}|Scratch", _vm.DetailLines);

        _vm.ShowMask = false;
        Assert.Null(_vm.OverlayMask);
    }

    [Fact]
    public async Task An_inspection_whose_files_are_gone_says_the_picture_is_missing()
    {
        Seed(1);
        await _vm.OnNavigatedToAsync();

        _vm.SelectedItem = _vm.Items[0];
        await Within(_vm.DetailLoad);

        Assert.True(_vm.ImageMissing);
        Assert.Null(_vm.DetailImage);
        Assert.NotEmpty(_vm.DetailLines);
    }

    [Fact]
    public async Task An_ok_inspection_never_asks_for_a_map()
    {
        var ok = Item(1);
        _service.History.Add(ok);
        _service.Images[(_storage, ok.ImageKey)] = [1];
        await _vm.OnNavigatedToAsync();

        _vm.SelectedItem = _vm.Items[0];
        await Within(_vm.DetailLoad);

        Assert.Null(_vm.DetailMask);
        Assert.False(_vm.HasMask);
        Assert.Single(_service.ReadRequests);
    }

    [Fact]
    public async Task Clearing_the_choice_clears_the_detail_and_a_reload_clears_the_choice()
    {
        Seed(2);
        await _vm.OnNavigatedToAsync();
        _vm.SelectedItem = _vm.Items[0];
        await Within(_vm.DetailLoad);

        await _vm.RefreshCommand.ExecuteAsync(null);

        Assert.Null(_vm.SelectedItem);
        Assert.Empty(_vm.DetailLines);
        Assert.Null(_vm.DetailImage);
        Assert.False(_vm.ImageMissing);
    }

    [Fact]
    public async Task Changing_the_language_renames_the_filters_and_rewrites_the_facts()
    {
        Seed(1);
        await _vm.OnNavigatedToAsync();
        _vm.SelectedItem = _vm.Items[0];
        await Within(_vm.DetailLoad);
        _localizer.Suffix = "!";

        _localizer.RaiseLanguageChanged();

        Assert.Equal(TextKeys.HistoryAllProjects + "!", _vm.ProjectFilters[0].Name);
        Assert.Equal(TextKeys.InspectionVerdictOk + "!", _vm.VerdictFilters[1].Name);
        Assert.Contains(TextKeys.InspectionVerdictOk + "!", _vm.DetailLines);
    }

    // ===== export =====

    [Fact]
    public void Export_asks_for_a_name_and_reports_the_rows_written() => DispatcherLikeContext.Run(async () =>
    {
        _service.ExportResult = new InspectionExportResult(InspectionStatus.Done, 42, false);
        _service.ExportProgress.AddRange([10, 42]);
        await _vm.OnNavigatedToAsync();
        _vm.SelectedVerdictFilter = _vm.VerdictFilters[2];
        await Within(_vm.PendingReload);

        await _vm.ExportCsvCommand.ExecuteAsync(null);

        Assert.Matches(new Regex(@"^inspections-\d{8}-\d{6}\.csv$"), Assert.Single(_picker.Suggested));
        var export = Assert.Single(_service.Exports);
        Assert.Equal(@"C:\out\history.csv", export.Path);
        Assert.Equal(true, export.Filter.IsDefect);
        Assert.Equal($"{TextKeys.HistoryExported}|42", _vm.InfoMessage);
        Assert.False(_vm.IsExporting);
        Assert.Null(_vm.ExportProgressText);
        Assert.Null(_vm.ErrorMessage);
    });

    [Fact]
    public async Task A_truncated_export_says_so()
    {
        _service.ExportResult = new InspectionExportResult(InspectionStatus.Done, 100_000, true);
        await _vm.OnNavigatedToAsync();

        await _vm.ExportCsvCommand.ExecuteAsync(null);

        Assert.Equal($"{TextKeys.HistoryExportedTruncated}|100,000", _vm.InfoMessage);
    }

    [Fact]
    public void Export_progress_reported_from_a_pool_thread_changes_properties_on_the_page_thread() => DispatcherLikeContext.Run(async () =>
    {
        _service.ExportResult = new InspectionExportResult(InspectionStatus.Done, 42, false);
        _service.ExportProgress.AddRange([10, 42]);
        _service.ReportExportFromPool = true;
        await _vm.OnNavigatedToAsync();
        var pageThread = Environment.CurrentManagedThreadId;
        var threads = new List<int>();
        _vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(HistoryViewModel.ExportProgressText))
            {
                threads.Add(Environment.CurrentManagedThreadId);
            }
        };

        await _vm.ExportCsvCommand.ExecuteAsync(null);

        Assert.NotEmpty(threads);
        Assert.All(threads, t => Assert.Equal(pageThread, t));
        Assert.Equal($"{TextKeys.HistoryExported}|42", _vm.InfoMessage);
    });

    [Fact]
    public async Task Cancelling_the_save_dialog_exports_nothing()
    {
        _picker.Path = null;
        await _vm.OnNavigatedToAsync();

        await _vm.ExportCsvCommand.ExecuteAsync(null);

        Assert.Empty(_service.Exports);
        Assert.Null(_vm.InfoMessage);
        Assert.Null(_vm.ErrorMessage);
    }

    [Theory]
    [InlineData(InspectionStatus.StorageFailed)]
    [InlineData(InspectionStatus.InvalidInput)]
    public async Task An_export_that_fails_gives_the_export_message(InspectionStatus status)
    {
        _service.ExportResult = new InspectionExportResult(status, 0, false);
        await _vm.OnNavigatedToAsync();

        await _vm.ExportCsvCommand.ExecuteAsync(null);

        Assert.Equal(TextKeys.HistoryExportFailed, _vm.ErrorMessage);
        Assert.Null(_vm.InfoMessage);
    }

    [Fact]
    public async Task An_export_that_loses_the_session_goes_to_the_guard()
    {
        _service.ExportResult = new InspectionExportResult(InspectionStatus.NotAuthorized, 0, false);
        await _vm.OnNavigatedToAsync();

        await _vm.ExportCsvCommand.ExecuteAsync(null);

        Assert.Equal(TextKeys.ErrorNotAuthorized, _vm.ErrorMessage);
        Assert.Equal(1, _guard.Calls);
    }

    [Fact]
    public async Task An_export_can_be_cancelled_and_leaves_no_message()
    {
        _service.ExportGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await _vm.OnNavigatedToAsync();

        var running = _vm.ExportCsvCommand.ExecuteAsync(null);
        for (var i = 0; i < 2_000 && !_vm.IsExporting; i++)
        {
            await Task.Delay(5);
        }

        Assert.True(_vm.IsExporting);
        Assert.True(_vm.CancelExportCommand.CanExecute(null));
        Assert.False(_vm.ExportCsvCommand.CanExecute(null));

        _vm.CancelExportCommand.Execute(null);
        await Within(running);

        Assert.False(_vm.IsExporting);
        Assert.Null(_vm.InfoMessage);
        Assert.Null(_vm.ErrorMessage);
        Assert.False(_vm.CancelExportCommand.CanExecute(null));
    }

    [Fact]
    public void Missing_parts_are_rejected()
    {
        Assert.Throws<ArgumentNullException>(() => new HistoryViewModel(null!, _picker, _guard, _time, _localizer, _scope, _logs.CreateLogger<HistoryViewModel>()));
        Assert.Throws<ArgumentNullException>(() => new HistoryViewModel(_service, null!, _guard, _time, _localizer, _scope, _logs.CreateLogger<HistoryViewModel>()));
        Assert.Throws<ArgumentNullException>(() => new HistoryViewModel(_service, _picker, _guard, null!, _localizer, _scope, _logs.CreateLogger<HistoryViewModel>()));
    }

    [Fact]
    public void Disposing_the_page_stops_it_listening_to_language_changes()
    {
        Assert.Equal(1, _localizer.Subscribers);

        _vm.Dispose();

        Assert.Equal(0, _localizer.Subscribers);
    }
}
