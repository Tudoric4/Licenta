using Licenta.Core.Camera;
using Licenta.Core.Data;
using Licenta.Core.Dataset;
using Licenta.Core.Storage;
using Licenta.Core.Ui;
using Licenta.Core.ViewModels;
using Licenta.Tests.Dataset;
using Licenta.Tests.Fakes;

namespace Licenta.Tests.ViewModels;

public sealed class DatasetViewModelTests : IDisposable
{
    private readonly FakeProjectService _projects = new();
    private readonly FakeDatasetService _dataset = new();
    private readonly FakeDatasetEvaluationService _evaluation = new();
    private readonly FakeCameraService _camera = new();
    private readonly FakeFilePicker _picker = new();
    private readonly FakeDialogService _dialogs = new();
    private readonly FakeSessionGuard _guard = new();
    private readonly FakeLocalizer _localizer = new();
    private readonly ProjectSelection _selection = new();
    private readonly ViewScope _scope = new();
    private readonly ListLoggerProvider _logs = new();
    private readonly DatasetViewModel _vm;

    public DatasetViewModelTests()
    {
        _vm = new DatasetViewModel(_projects, _dataset, _evaluation, _camera, _picker, _dialogs, _guard, _selection, _localizer, _scope, _logs.CreateLogger<DatasetViewModel>());
    }

    public void Dispose()
    {
        _vm.Dispose();
        _scope.Dispose();
        _logs.Dispose();
    }

    // ----- helpers -----

    private async Task OpenAsync(ProjectInfo? project = null, DatasetImage[]? images = null, params DefectType[] types)
    {
        project ??= TestData.Project(1);
        _projects.ListResult = new ProjectListResult(DatasetStatus.Done, [project]);
        _projects.TypesResult = new DefectTypeListResult(DatasetStatus.Done, types.Length == 0 ? [TestData.Type(1, 1, "Scratch")] : types);
        _dataset.ListResult = new ImageListResult(DatasetStatus.Done, images ?? []);
        await _vm.OnNavigatedToAsync();
    }

    private void Select(long imageId) => _vm.SelectedImage = _vm.Images.First(i => i.ImageId == imageId);

    private void Paint(byte value = 1, double x = 100, double y = 100)
    {
        Assert.NotNull(_vm.Mask);
        _vm.Mask.BeginStroke(value, 5);
        _vm.Mask.StrokeTo(x, y);
        _vm.Mask.EndStroke();
    }

    private static List<string?> Changes(System.ComponentModel.INotifyPropertyChanged source)
    {
        var names = new List<string?>();
        source.PropertyChanged += (_, e) => names.Add(e.PropertyName);
        return names;
    }

    private static ImportResult Result(
        int imported = 0,
        int test = 0,
        int near = 0,
        int duplicates = 0,
        int rejected = 0,
        bool cancelled = false,
        DatasetStatus status = DatasetStatus.Done) =>
        new(status, imported, test, near, duplicates, rejected, cancelled);

    private static string[] Files(int count) => [.. Enumerable.Range(1, count).Select(i => $"C:\\pics\\{i}.png")];

    // ===== loading =====

    [Fact]
    public async Task Opening_the_page_lists_every_project_even_archived_ones()
    {
        await OpenAsync(TestData.Project(1, archived: true));

        Assert.True(_projects.LastIncludeArchived);
        Assert.Single(_vm.Projects);
        Assert.Equal(AppPage.Dataset, _vm.Page);
    }

    [Fact]
    public async Task A_single_project_is_selected_at_once_and_its_types_and_images_are_loaded()
    {
        await OpenAsync(
            TestData.Project(1),
            [TestData.Image(1, ImageLabel.Ok), TestData.Image(2, ImageLabel.Defect, DatasetSplit.Test), TestData.Image(3, ImageLabel.Defect)],
            TestData.Type(1, 1, "Scratch"),
            TestData.Type(2, 2, "Dent", active: false),
            TestData.Type(3, 3, "Crack"));

        Assert.Equal(1, _vm.SelectedProject?.ProjectId);
        Assert.True(_vm.HasProject);
        Assert.True(_vm.CanChangeProject);
        Assert.Equal(["Scratch", "Crack"], _vm.DefectTypes.Select(t => t.Name));
        Assert.Equal("Scratch", _vm.ActiveType?.Name);
        Assert.Equal((byte)1, _vm.ActiveClassIndex);
        Assert.Equal([1L, 2L, 3L], _vm.Images.Select(i => i.ImageId));
        Assert.Equal($"{TextKeys.DatasetSummary}|3|1|2|1", _vm.SummaryText);
        Assert.False(_vm.IsBusy);
    }

    [Fact]
    public async Task With_several_projects_none_is_selected_until_the_shared_selection_or_the_user_chooses()
    {
        _projects.ListResult = new ProjectListResult(DatasetStatus.Done, [TestData.Project(1), TestData.Project(2)]);

        await _vm.OnNavigatedToAsync();

        Assert.Null(_vm.SelectedProject);
        Assert.Empty(_vm.Images);
        Assert.Equal(string.Empty, _vm.SummaryText);
        Assert.DoesNotContain("ListImagesAsync", _dataset.Calls);

        _selection.ProjectId = 2;
        _dataset.ListResult = new ImageListResult(DatasetStatus.Done, [TestData.Image(7, projectId: 2)]);
        await _vm.OnNavigatedToAsync();

        Assert.Equal(2, _vm.SelectedProject?.ProjectId);
        Assert.Equal([7L], _vm.Images.Select(i => i.ImageId));
    }

    [Fact]
    public async Task The_project_chosen_on_the_projects_page_is_the_one_this_page_opens()
    {
        var projectsPage = new ProjectsViewModel(_projects, _evaluation, _dialogs, _guard, _selection, _localizer, _scope, _logs.CreateLogger<ProjectsViewModel>());
        using var _ = projectsPage;
        _projects.ListResult = new ProjectListResult(DatasetStatus.Done, [TestData.Project(1), TestData.Project(2)]);
        await projectsPage.OnNavigatedToAsync();
        projectsPage.SelectedProject = projectsPage.Projects[1];

        await _vm.OnNavigatedToAsync();

        Assert.Equal(2, _vm.SelectedProject?.ProjectId);
    }

    [Fact]
    public async Task Choosing_a_project_remembers_it_clears_the_old_list_and_loads_the_new_one()
    {
        _projects.ListResult = new ProjectListResult(DatasetStatus.Done, [TestData.Project(1), TestData.Project(2)]);
        _projects.TypesResult = new DefectTypeListResult(DatasetStatus.Done, [TestData.Type(1, 1, "Scratch")]);
        _dataset.ListResult = new ImageListResult(DatasetStatus.Done, [TestData.Image(1, ImageLabel.Defect)]);
        await _vm.OnNavigatedToAsync();
        _vm.SelectedProject = _vm.Projects[0];
        Assert.Single(_vm.Images);
        Select(1);
        _dataset.ListResult = new ImageListResult(DatasetStatus.Done, [TestData.Image(10, projectId: 2), TestData.Image(11, projectId: 2)]);

        _vm.SelectedProject = _vm.Projects[1];

        Assert.Equal(2, _selection.ProjectId);
        Assert.Equal([10L, 11L], _vm.Images.Select(i => i.ImageId));
        Assert.Null(_vm.SelectedImage);
        Assert.Null(_vm.Mask);
        Assert.Null(_vm.EditorImage);
    }

    [Theory]
    [InlineData(DatasetStatus.NotAuthorized, TextKeys.ErrorNotAuthorized)]
    [InlineData(DatasetStatus.StorageFailed, TextKeys.DatasetErrorStorage)]
    [InlineData(DatasetStatus.InvalidInput, TextKeys.ErrorGeneric)]
    public async Task A_failed_project_list_shows_the_message_and_empties_the_page(DatasetStatus status, string key)
    {
        await OpenAsync(images: [TestData.Image(1)]);
        _projects.ListResult = new ProjectListResult(status, []);

        await _vm.RefreshAsync();

        Assert.Equal(key, _vm.ErrorMessage);
        Assert.Empty(_vm.Projects);
        Assert.Null(_vm.SelectedProject);
        Assert.Empty(_vm.Images);
        Assert.Equal(status == DatasetStatus.NotAuthorized ? 1 : 0, _guard.Calls);
    }

    [Theory]
    [InlineData(DatasetStatus.NotFound, TextKeys.DatasetErrorNotFound)]
    [InlineData(DatasetStatus.Archived, TextKeys.DatasetErrorArchived)]
    [InlineData(DatasetStatus.NotAuthorized, TextKeys.ErrorNotAuthorized)]
    public async Task A_failed_image_list_shows_the_message_and_empties_the_list(DatasetStatus status, string key)
    {
        _dataset.ListResult = new ImageListResult(status, []);
        _projects.ListResult = new ProjectListResult(DatasetStatus.Done, [TestData.Project(1)]);
        _projects.TypesResult = new DefectTypeListResult(DatasetStatus.Done, []);

        await _vm.OnNavigatedToAsync();

        Assert.Equal(key, _vm.ErrorMessage);
        Assert.Empty(_vm.Images);
        Assert.Equal($"{TextKeys.DatasetSummary}|0|0|0|0", _vm.SummaryText);
    }

    [Fact]
    public async Task A_database_error_is_shown_generically_and_the_page_stays_usable()
    {
        _projects.Exception = new DataAccessException("secret", new InvalidOperationException());

        await _vm.OnNavigatedToAsync();

        Assert.Equal(TextKeys.ErrorDatabase, _vm.ErrorMessage);
        Assert.False(_vm.IsBusy);
        Assert.True(_vm.RefreshCommand.CanExecute(null));
    }

    [Fact]
    public async Task A_cancelled_load_shows_nothing()
    {
        _projects.Exception = new OperationCanceledException();

        await _vm.OnNavigatedToAsync();

        Assert.Null(_vm.ErrorMessage);
        Assert.False(_vm.IsBusy);
    }

    [Fact]
    public async Task Only_active_defect_types_can_be_painted_and_the_first_is_active_by_default()
    {
        await OpenAsync(types: [TestData.Type(1, 1, "Off", active: false), TestData.Type(2, 2, "On")]);

        Assert.Equal(["On"], _vm.DefectTypes.Select(t => t.Name));
        Assert.Equal((byte)2, _vm.ActiveClassIndex);
    }

    [Fact]
    public async Task Without_any_active_type_the_brush_value_is_zero()
    {
        await OpenAsync(types: [TestData.Type(1, 1, "Off", active: false)]);

        Assert.Empty(_vm.DefectTypes);
        Assert.Null(_vm.ActiveType);
        Assert.Equal((byte)0, _vm.ActiveClassIndex);
    }

    [Fact]
    public async Task The_chosen_type_stays_chosen_after_a_refresh()
    {
        await OpenAsync(types: [TestData.Type(1, 1, "A"), TestData.Type(2, 2, "B")]);
        _vm.ActiveType = _vm.DefectTypes[1];

        await _vm.RefreshAsync();

        Assert.Equal(2, _vm.ActiveType?.DefectTypeId);
    }

    // ===== filter =====

    private static DatasetImage[] MixedImages() =>
    [
        TestData.Image(1, ImageLabel.Ok, DatasetSplit.Train),
        TestData.Image(2, ImageLabel.Ok, DatasetSplit.Test),
        TestData.Image(3, ImageLabel.Defect, DatasetSplit.Train),
        TestData.Image(4, ImageLabel.Defect, DatasetSplit.Test, maskKey: Guid.NewGuid()),
        TestData.Image(5, ImageLabel.Defect, DatasetSplit.Train, maskKey: Guid.NewGuid()),
    ];

    [Theory]
    [InlineData(ImageFilter.All, new long[] { 1, 2, 3, 4, 5 })]
    [InlineData(ImageFilter.Ok, new long[] { 1, 2 })]
    [InlineData(ImageFilter.Defect, new long[] { 3, 4, 5 })]
    [InlineData(ImageFilter.Test, new long[] { 2, 4 })]
    [InlineData(ImageFilter.NotAnnotated, new long[] { 3 })]
    public async Task The_filter_decides_which_images_are_listed(ImageFilter filter, long[] expected)
    {
        await OpenAsync(images: MixedImages());

        _vm.Filter = filter;

        Assert.Equal(expected, _vm.Images.Select(i => i.ImageId));
        Assert.Equal($"{TextKeys.DatasetSummary}|5|2|3|2", _vm.SummaryText);
    }

    [Fact]
    public async Task A_filter_that_still_shows_the_selected_image_keeps_it_in_the_editor()
    {
        await OpenAsync(images: MixedImages());
        Select(3);
        var mask = _vm.Mask;

        _vm.Filter = ImageFilter.Defect;

        Assert.Equal(3, _vm.SelectedImage?.ImageId);
        Assert.Same(mask, _vm.Mask);
    }

    [Fact]
    public async Task A_filter_that_hides_the_selected_image_clears_the_editor()
    {
        await OpenAsync(images: MixedImages());
        Select(3);

        _vm.Filter = ImageFilter.Ok;

        Assert.Null(_vm.SelectedImage);
        Assert.Null(_vm.Mask);
        Assert.Null(_vm.EditorImage);
        Assert.False(_vm.HasImage);
    }

    [Fact]
    public void The_filter_and_label_choices_list_every_value_with_localized_names()
    {
        Assert.Equal(
            [ImageFilter.All, ImageFilter.Ok, ImageFilter.Defect, ImageFilter.Test, ImageFilter.NotAnnotated, ImageFilter.Finding],
            _vm.Filters.Select(f => f.Value));
        Assert.Equal([ImageLabel.Ok, ImageLabel.Defect], _vm.Labels.Select(l => l.Value));
        Assert.Equal(TextKeys.DatasetFilterAll, _vm.Filters[0].Name);
        Assert.Equal(TextKeys.DatasetLabelDefect, _vm.Labels[1].Name);
        Assert.Equal(ImageLabel.Ok, _vm.ImportLabel);
        Assert.Equal(ImageFilter.All, _vm.Filter);
    }

    [Fact]
    public async Task An_image_row_describes_its_label_part_and_marking()
    {
        await OpenAsync(images: MixedImages());

        Assert.Equal($"{TextKeys.DatasetDetailOk}|{TextKeys.DatasetLabelOk}|{TextKeys.DatasetSplitTrain}", _vm.Images[0].DetailText);
        Assert.Equal($"{TextKeys.DatasetDetailOk}|{TextKeys.DatasetLabelOk}|{TextKeys.DatasetSplitTest}", _vm.Images[1].DetailText);
        Assert.Equal($"{TextKeys.DatasetDetailDefect}|{TextKeys.DatasetLabelDefect}|{TextKeys.DatasetSplitTrain}|{TextKeys.DatasetNotMarked}", _vm.Images[2].DetailText);
        Assert.Equal($"{TextKeys.DatasetDetailDefect}|{TextKeys.DatasetLabelDefect}|{TextKeys.DatasetSplitTest}|{TextKeys.DatasetMarked}", _vm.Images[3].DetailText);
        Assert.Equal("image.png", _vm.Images[0].ToString());
    }

    // ===== import from files =====

    [Fact]
    public async Task Importing_files_needs_a_project_that_can_change_and_an_idle_page()
    {
        Assert.False(_vm.ImportFilesCommand.CanExecute(null));
        Assert.False(_vm.ImportFolderCommand.CanExecute(null));
        Assert.False(_vm.OpenCameraCommand.CanExecute(null));

        await OpenAsync(TestData.Project(1, archived: true));
        Assert.False(_vm.ImportFilesCommand.CanExecute(null));
        Assert.False(_vm.ImportFolderCommand.CanExecute(null));
        Assert.False(_vm.OpenCameraCommand.CanExecute(null));
        Assert.False(_vm.CanChangeProject);

        await OpenAsync(TestData.Project(1));
        Assert.True(_vm.ImportFilesCommand.CanExecute(null));
        Assert.True(_vm.ImportFolderCommand.CanExecute(null));
        Assert.True(_vm.OpenCameraCommand.CanExecute(null));
    }

    [Fact]
    public async Task A_cancelled_file_dialog_imports_nothing()
    {
        await OpenAsync();
        _picker.Files = [];

        await _vm.ImportFilesAsync();

        Assert.Equal(1, _picker.FilePicks);
        Assert.DoesNotContain("ImportFilesAsync", _dataset.Calls);
        Assert.Null(_vm.ErrorMessage);
        Assert.Null(_vm.InfoMessage);
        Assert.False(_vm.IsImporting);
    }

    [Fact]
    public async Task Importing_does_nothing_for_an_archived_project_even_when_called_directly()
    {
        await OpenAsync(TestData.Project(1, archived: true));
        _picker.Files = Files(2);

        await _vm.ImportFilesAsync();
        await _vm.ImportFolderAsync();

        Assert.Equal(0, _picker.FilePicks);
        Assert.Equal(0, _picker.FolderPicks);
    }

    [Fact]
    public async Task The_chosen_files_are_imported_with_the_chosen_label_and_the_list_is_reloaded()
    {
        await OpenAsync();
        _picker.Files = Files(3);
        _vm.ImportLabel = ImageLabel.Defect;
        _dataset.ImportResult = Result(imported: 3, test: 1);
        _dataset.ListResult = new ImageListResult(DatasetStatus.Done, [TestData.Image(1), TestData.Image(2), TestData.Image(3)]);
        var listCalls = _dataset.Calls.Count(c => c == "ListImagesAsync");

        await _vm.ImportFilesAsync();

        var (files, label) = Assert.Single(_dataset.Imports);
        Assert.Equal(Files(3), files);
        Assert.Equal(ImageLabel.Defect, label);
        Assert.Equal(listCalls + 1, _dataset.Calls.Count(c => c == "ListImagesAsync"));
        Assert.Equal(3, _vm.Images.Count);
        Assert.Equal($"{TextKeys.DatasetImportSummary}|3|1|0|0", _vm.InfoMessage);
        Assert.Null(_vm.ErrorMessage);
        Assert.False(_vm.IsImporting);
        Assert.False(_vm.IsBusy);
        Assert.Equal($"{TextKeys.DatasetSummary}|3|0|3|0", _vm.SummaryText);
    }

    [Fact]
    public async Task Near_duplicates_and_a_cancellation_are_added_to_the_summary()
    {
        await OpenAsync();
        _picker.Files = Files(2);
        _dataset.ImportResult = Result(imported: 2, test: 1, near: 2, cancelled: true);

        await _vm.ImportFilesAsync();

        // Each part is joined to the text before it through the "two sentences" resource.
        var withNearDuplicates = $"{TextKeys.CommonSentences}|{TextKeys.DatasetImportSummary}|2|1|0|0|{TextKeys.DatasetImportNearDuplicates}|2";
        Assert.Equal($"{TextKeys.CommonSentences}|{withNearDuplicates}|{TextKeys.DatasetImportCancelled}", _vm.InfoMessage);
        Assert.Null(_vm.ErrorMessage);
    }

    [Fact]
    public async Task Rejected_files_make_the_summary_an_error_line_with_a_hint()
    {
        await OpenAsync();
        _picker.Files = Files(3);
        _dataset.ImportResult = Result(imported: 1, rejected: 2);

        await _vm.ImportFilesAsync();

        Assert.Equal($"{TextKeys.CommonSentences}|{TextKeys.DatasetImportSummary}|1|0|0|2|{TextKeys.DatasetImportRejectedHint}", _vm.ErrorMessage);
        Assert.Null(_vm.InfoMessage);
    }

    [Fact]
    public async Task An_import_that_added_nothing_is_reported_as_an_error_line_without_the_hint_when_nothing_was_rejected()
    {
        await OpenAsync();
        _picker.Files = Files(2);
        _dataset.ImportResult = Result(duplicates: 2);

        await _vm.ImportFilesAsync();

        Assert.Equal($"{TextKeys.DatasetImportSummary}|0|0|2|0", _vm.ErrorMessage);
        Assert.Null(_vm.InfoMessage);
        Assert.DoesNotContain(_dataset.Calls.Skip(2), c => c == "ListImagesAsync");
    }

    [Theory]
    [InlineData(DatasetStatus.NotAuthorized, TextKeys.ErrorNotAuthorized)]
    [InlineData(DatasetStatus.Archived, TextKeys.DatasetErrorArchived)]
    [InlineData(DatasetStatus.NotFound, TextKeys.DatasetErrorNotFound)]
    [InlineData(DatasetStatus.StorageFailed, TextKeys.DatasetErrorStorage)]
    [InlineData(DatasetStatus.InvalidInput, TextKeys.ErrorGeneric)]
    public async Task An_import_that_had_to_stop_shows_why_and_nothing_else_when_nothing_was_added(DatasetStatus status, string key)
    {
        await OpenAsync();
        _picker.Files = Files(3);
        _dataset.ImportResult = Result(status: status);

        await _vm.ImportFilesAsync();

        Assert.Equal(key, _vm.ErrorMessage);
        Assert.Null(_vm.InfoMessage);
        Assert.Equal(status == DatasetStatus.NotAuthorized ? 1 : 0, _guard.Calls);
    }

    [Fact]
    public async Task An_import_that_stopped_after_adding_some_keeps_the_reason_and_reloads_the_list()
    {
        await OpenAsync();
        _picker.Files = Files(5);
        _dataset.ImportResult = Result(imported: 2, status: DatasetStatus.StorageFailed);
        _dataset.ListResult = new ImageListResult(DatasetStatus.Done, [TestData.Image(1), TestData.Image(2)]);

        await _vm.ImportFilesAsync();

        Assert.Equal(2, _vm.Images.Count);
        Assert.Equal(TextKeys.DatasetErrorStorage, _vm.ErrorMessage);
        Assert.Equal($"{TextKeys.DatasetImportSummary}|2|0|0|0", _vm.InfoMessage);
    }

    [Fact]
    public async Task Too_many_files_chosen_are_refused_before_importing()
    {
        await OpenAsync();
        _picker.Files = Files(IDatasetService.MaxFilesPerImport + 1);

        await _vm.ImportFilesAsync();

        Assert.Equal($"{TextKeys.DatasetErrorTooManyFiles}|{IDatasetService.MaxFilesPerImport}", _vm.ErrorMessage);
        Assert.Empty(_dataset.Imports);
        Assert.False(_vm.IsImporting);
    }

    [Fact]
    public async Task A_database_error_during_the_import_is_shown_and_the_page_is_idle_again()
    {
        await OpenAsync();
        _picker.Files = Files(2);
        _dataset.ImportHandler = (_, _, _) => throw new DataAccessException("x", new InvalidOperationException());

        await _vm.ImportFilesAsync();

        Assert.Equal(TextKeys.ErrorDatabase, _vm.ErrorMessage);
        Assert.False(_vm.IsImporting);
        Assert.False(_vm.IsBusy);
        Assert.True(_vm.ImportFilesCommand.CanExecute(null));
    }

    [Fact]
    public async Task The_page_reports_the_progress_of_an_import_and_blocks_other_commands_meanwhile()
    {
        await OpenAsync(images: [TestData.Image(1, ImageLabel.Defect)]);
        _picker.Files = Files(3);
        var progressSeen = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        _vm.PropertyChanged += (_, e) =>
        {
            // The text is the last thing the progress callback sets.
            if (e.PropertyName == nameof(DatasetViewModel.ImportProgressText) && _vm.ImportProgressText.EndsWith("|2|3", StringComparison.Ordinal))
            {
                progressSeen.TrySetResult();
            }
        };
        _dataset.ImportHandler = async (_, progress, _) =>
        {
            progress!.Report(new ImportProgress(2, 3));
            await release.Task;
            return Result(imported: 3);
        };

        var import = _vm.ImportFilesCommand.ExecuteAsync(null);
        await progressSeen.Task.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.True(_vm.IsImporting);
        Assert.True(_vm.IsBusy);
        Assert.Equal(3, _vm.ImportTotal);
        Assert.Equal(2, _vm.ImportProcessed);
        Assert.Equal($"{TextKeys.DatasetImportProgress}|2|3", _vm.ImportProgressText);
        Assert.False(_vm.ImportFilesCommand.CanExecute(null));
        Assert.False(_vm.ImportFolderCommand.CanExecute(null));
        Assert.False(_vm.OpenCameraCommand.CanExecute(null));
        Assert.False(_vm.RefreshCommand.CanExecute(null));

        release.SetResult();
        await import;

        Assert.False(_vm.IsImporting);
        Assert.True(_vm.ImportFilesCommand.CanExecute(null));
    }

    [Fact]
    public async Task The_progress_text_starts_at_zero_of_the_total()
    {
        await OpenAsync();
        _picker.Files = Files(4);
        string? first = null;
        _vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(DatasetViewModel.ImportProgressText) && first is null)
            {
                first = _vm.ImportProgressText;
            }
        };

        await _vm.ImportFilesAsync();

        Assert.Equal($"{TextKeys.DatasetImportProgress}|0|4", first);
    }

    [Fact]
    public async Task The_cancel_command_cancels_the_import_in_progress_and_the_result_says_so()
    {
        await OpenAsync();
        _picker.Files = Files(10);
        var started = new TaskCompletionSource();
        _dataset.ImportHandler = async (_, _, token) =>
        {
            var cancelled = new TaskCompletionSource();
            await using var registration = token.Register(() => cancelled.TrySetResult());
            started.SetResult();
            await cancelled.Task;
            return Result(imported: 4, cancelled: true);
        };

        var import = _vm.ImportFilesCommand.ExecuteAsync(null);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True(_vm.IsImporting);

        _vm.CancelImportCommand.Execute(null);
        await import;

        Assert.False(_vm.IsImporting);
        Assert.Equal($"{TextKeys.CommonSentences}|{TextKeys.DatasetImportSummary}|4|0|0|0|{TextKeys.DatasetImportCancelled}", _vm.InfoMessage);
    }

    [Fact]
    public async Task Cancelling_when_nothing_is_running_does_nothing()
    {
        await OpenAsync();

        _vm.CancelImportCommand.Execute(null);

        Assert.False(_vm.IsImporting);
        Assert.Null(_vm.ErrorMessage);
    }

    [Fact]
    public async Task Closing_the_window_cancels_an_import_in_progress()
    {
        await OpenAsync();
        _picker.Files = Files(10);
        var started = new TaskCompletionSource();
        CancellationToken seen = default;
        _dataset.ImportHandler = async (_, _, token) =>
        {
            seen = token;
            var cancelled = new TaskCompletionSource();
            await using var registration = token.Register(() => cancelled.TrySetResult());
            started.SetResult();
            await cancelled.Task;
            return Result(imported: 1, cancelled: true);
        };

        var import = _vm.ImportFilesCommand.ExecuteAsync(null);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(30));
        _scope.Dispose();
        await import;

        Assert.True(seen.IsCancellationRequested);
        Assert.False(_vm.IsImporting);
    }

    // ===== import from a folder =====

    [Fact]
    public async Task A_cancelled_folder_dialog_does_nothing()
    {
        await OpenAsync();
        _picker.Folder = null;

        await _vm.ImportFolderAsync();

        Assert.Equal(1, _picker.FolderPicks);
        Assert.Empty(_dataset.FoundIn);
        Assert.Null(_vm.ErrorMessage);
    }

    [Fact]
    public async Task The_images_found_in_the_chosen_folder_are_imported()
    {
        await OpenAsync();
        _picker.Folder = @"C:\photos";
        _dataset.FoundFiles = Files(4);
        _dataset.ImportResult = Result(imported: 4, test: 1);

        await _vm.ImportFolderAsync();

        Assert.Equal([@"C:\photos"], _dataset.FoundIn);
        Assert.Equal(Files(4), Assert.Single(_dataset.Imports).Files);
        Assert.Equal($"{TextKeys.DatasetImportSummary}|4|1|0|0", _vm.InfoMessage);
    }

    [Fact]
    public async Task A_folder_without_images_says_so_and_imports_nothing()
    {
        await OpenAsync();
        _picker.Folder = @"C:\empty";
        _dataset.FoundFiles = [];

        await _vm.ImportFolderAsync();

        Assert.Equal(TextKeys.DatasetErrorNoImagesInFolder, _vm.ErrorMessage);
        Assert.Empty(_dataset.Imports);
    }

    [Fact]
    public async Task A_failure_searching_the_folder_is_not_reported_as_an_empty_folder()
    {
        await OpenAsync();
        _picker.Folder = @"C:\photos";
        _dataset.Exception = new StorageException("x");

        await _vm.ImportFolderAsync();

        Assert.Equal(TextKeys.DatasetErrorStorage, _vm.ErrorMessage);
        Assert.Empty(_dataset.Imports);
    }

    [Fact]
    public async Task A_folder_with_more_than_the_maximum_files_is_refused()
    {
        await OpenAsync();
        _picker.Folder = @"C:\huge";
        _dataset.FoundFiles = Files(IDatasetService.MaxFilesPerImport + 1);

        await _vm.ImportFolderAsync();

        Assert.Equal($"{TextKeys.DatasetErrorTooManyFiles}|{IDatasetService.MaxFilesPerImport}", _vm.ErrorMessage);
        Assert.Empty(_dataset.Imports);
    }

    // ===== camera =====

    [Fact]
    public async Task Opening_the_camera_starts_the_preview_and_allows_taking_pictures()
    {
        _camera.LocalCameras = [new(0, "A"), new(1, "B"), new(2, "C")];
        await OpenAsync();
        _vm.Camera.SelectedOption = _vm.Camera.Options[2];

        await _vm.OpenCameraAsync();

        Assert.Equal([2], _camera.Opened);
        Assert.True(_vm.IsCameraOpen);
        Assert.Equal(1, _camera.Session!.Subscribers);
        Assert.False(_vm.OpenCameraCommand.CanExecute(null));
        Assert.True(_vm.CaptureCommand.CanExecute(null));
        Assert.Same(_camera.Session.Frame, _vm.GetCameraPreviewFrame(null));
    }

    [Fact]
    public async Task Without_a_camera_to_pick_nothing_can_be_opened()
    {
        _camera.LocalCameras = [];
        await OpenAsync();

        Assert.Null(_vm.Camera.SelectedOption);
        Assert.False(_vm.OpenCameraCommand.CanExecute(null));
        await _vm.OpenCameraAsync();

        Assert.Empty(_camera.Sources);
        Assert.False(_vm.IsCameraOpen);
    }

    [Fact]
    public async Task A_camera_that_cannot_be_opened_shows_a_message_and_stays_closed()
    {
        await OpenAsync();
        _camera.Session = null;

        await _vm.OpenCameraAsync();

        Assert.Equal(TextKeys.DatasetErrorCamera, _vm.ErrorMessage);
        Assert.False(_vm.IsCameraOpen);
        Assert.False(_vm.CaptureCommand.CanExecute(null));
        Assert.Null(_vm.GetCameraPreviewFrame(null));
    }

    [Fact]
    public async Task A_new_frame_of_the_camera_is_announced_to_the_view()
    {
        await OpenAsync();
        await _vm.OpenCameraAsync();
        var raised = 0;
        _vm.CameraFrameAvailable += (_, _) => raised++;

        _camera.Session!.RaiseFrameAvailable();
        _camera.Session.RaiseFrameAvailable();

        Assert.Equal(2, raised);
    }

    [Fact]
    public async Task Capturing_imports_the_latest_frame_with_the_chosen_label_and_reports_like_an_import()
    {
        await OpenAsync();
        await _vm.OpenCameraAsync();
        _vm.ImportLabel = ImageLabel.Defect;
        _dataset.ImportResult = Result(imported: 1, test: 1);

        await _vm.CaptureAsync();

        var (frame, label) = Assert.Single(_dataset.Frames);
        Assert.Same(_camera.Session!.Frame, frame);
        Assert.Equal(ImageLabel.Defect, label);
        Assert.Equal($"{TextKeys.DatasetImportSummary}|1|1|0|0", _vm.InfoMessage);
    }

    [Fact]
    public async Task Capturing_before_the_first_frame_arrived_does_nothing()
    {
        await OpenAsync();
        await _vm.OpenCameraAsync();
        _camera.Session!.Frame = null;

        await _vm.CaptureAsync();

        Assert.Empty(_dataset.Frames);
        Assert.Null(_vm.ErrorMessage);
    }

    [Fact]
    public async Task Capturing_without_an_open_camera_does_nothing()
    {
        await OpenAsync();

        await _vm.CaptureAsync();

        Assert.Empty(_dataset.Frames);
    }

    [Fact]
    public async Task A_picture_the_database_already_has_is_reported_as_an_error_line()
    {
        await OpenAsync();
        await _vm.OpenCameraAsync();
        _dataset.ImportResult = Result(duplicates: 1);

        await _vm.CaptureAsync();

        Assert.Equal($"{TextKeys.DatasetImportSummary}|0|0|1|0", _vm.ErrorMessage);
    }

    [Fact]
    public async Task Closing_the_camera_stops_the_session_and_the_preview()
    {
        await OpenAsync();
        await _vm.OpenCameraAsync();
        var session = _camera.Session!;

        await _vm.CloseCameraAsync();

        Assert.False(_vm.IsCameraOpen);
        Assert.True(session.IsDisposed);
        Assert.Equal(0, session.Subscribers);
        Assert.Null(_vm.GetCameraPreviewFrame(null));
        Assert.True(_vm.OpenCameraCommand.CanExecute(null));
        Assert.False(_vm.CaptureCommand.CanExecute(null));
    }

    [Fact]
    public async Task Closing_a_camera_that_is_not_open_does_nothing()
    {
        await OpenAsync();

        await _vm.CloseCameraAsync();

        Assert.False(_vm.IsCameraOpen);
    }

    [Fact]
    public async Task Leaving_the_page_closes_the_camera()
    {
        await OpenAsync();
        await _vm.OpenCameraAsync();
        var session = _camera.Session!;

        await _vm.OnNavigatedFromAsync();

        Assert.True(session.IsDisposed);
        Assert.False(_vm.IsCameraOpen);
    }

    [Fact]
    public async Task Disposing_the_page_closes_the_camera_and_stops_listening_to_it()
    {
        await OpenAsync();
        await _vm.OpenCameraAsync();
        var session = _camera.Session!;

        _vm.Dispose();

        Assert.True(session.IsDisposed);
        Assert.Equal(0, session.Subscribers);
        Assert.Equal(0, _localizer.Subscribers);
    }

    // ===== editor =====

    [Fact]
    public async Task Selecting_an_image_loads_its_picture_and_mask_into_the_editor()
    {
        var maskKey = Guid.NewGuid();
        var pixels = new byte[MaskDocument.Size * MaskDocument.Size];
        pixels[1000] = 1;
        pixels[1001] = 1;
        _dataset.WorkImage = [9, 8, 7];
        _dataset.MaskHandler = _ => new MaskResult(DatasetStatus.Done, pixels);
        await OpenAsync(images: [TestData.Image(1, ImageLabel.Defect, maskKey: maskKey, defectPixels: 2)]);

        Select(1);

        Assert.True(_vm.HasImage);
        Assert.Equal([9, 8, 7], _vm.EditorImage);
        Assert.NotNull(_vm.Mask);
        Assert.Equal(2, _vm.Mask.CountDefectPixels());
        Assert.False(_vm.Mask.IsDirty);
        Assert.Null(_vm.ErrorMessage);
        Assert.True(_vm.CanPaint);
        Assert.Equal(string.Empty, _vm.EditorHint);
    }

    [Fact]
    public async Task Nothing_is_loaded_until_an_image_is_selected_and_the_hint_says_so()
    {
        await OpenAsync(images: [TestData.Image(1)]);

        Assert.Null(_vm.Mask);
        Assert.Null(_vm.EditorImage);
        Assert.False(_vm.CanPaint);
        Assert.Equal(TextKeys.DatasetHintSelectImage, _vm.EditorHint);
        Assert.False(_vm.UndoCommand.CanExecute(null));
        Assert.False(_vm.SaveMaskCommand.CanExecute(null));
        Assert.False(_vm.ToggleLabelCommand.CanExecute(null));
        Assert.False(_vm.DeleteImageCommand.CanExecute(null));
    }

    [Fact]
    public async Task A_picture_that_cannot_be_read_is_reported_and_the_editor_still_opens_without_it()
    {
        _dataset.WorkImage = null;
        await OpenAsync(images: [TestData.Image(1)]);

        Select(1);

        Assert.Equal(TextKeys.DatasetErrorImageUnreadable, _vm.ErrorMessage);
        Assert.Null(_vm.EditorImage);
        Assert.NotNull(_vm.Mask);
    }

    [Fact]
    public async Task A_mask_that_cannot_be_read_is_reported_and_the_editor_starts_empty()
    {
        _dataset.MaskHandler = _ => new MaskResult(DatasetStatus.StorageFailed, new byte[MaskDocument.Size * MaskDocument.Size]);
        await OpenAsync(images: [TestData.Image(1, maskKey: Guid.NewGuid())]);

        Select(1);

        Assert.Equal(TextKeys.DatasetErrorMaskUnreadable, _vm.ErrorMessage);
        Assert.NotNull(_vm.Mask);
        Assert.Equal(0, _vm.Mask.CountDefectPixels());
    }

    [Fact]
    public async Task A_database_error_while_opening_the_editor_is_shown_generically()
    {
        await OpenAsync(images: [TestData.Image(1)]);
        _dataset.Exception = new DataAccessException("x", new InvalidOperationException());

        Select(1);

        Assert.Equal(TextKeys.ErrorDatabase, _vm.ErrorMessage);
        Assert.Null(_vm.Mask);
    }

    [Fact]
    public async Task A_storage_error_while_opening_the_editor_is_shown_generically()
    {
        await OpenAsync(images: [TestData.Image(1)]);
        _dataset.Exception = new StorageException("x");

        Select(1);

        Assert.Equal(TextKeys.DatasetErrorStorage, _vm.ErrorMessage);
    }

    [Fact]
    public async Task The_brush_can_paint_only_on_a_defect_image_of_an_active_project_with_a_type_chosen()
    {
        await OpenAsync(images: [TestData.Image(1, ImageLabel.Defect), TestData.Image(2, ImageLabel.Ok)]);

        Select(1);
        Assert.True(_vm.CanPaint);
        Assert.Equal(string.Empty, _vm.EditorHint);

        Select(2);
        Assert.False(_vm.CanPaint);
        Assert.Equal(TextKeys.DatasetHintOkImage, _vm.EditorHint);

        Select(1);
        _vm.ActiveType = null;
        Assert.False(_vm.CanPaint);
        Assert.Equal(TextKeys.DatasetHintNoDefectTypes, _vm.EditorHint);
        Assert.False(_vm.ClearMaskCommand.CanExecute(null));
    }

    [Fact]
    public async Task An_archived_project_never_allows_painting_and_says_why()
    {
        await OpenAsync(TestData.Project(1, archived: true), [TestData.Image(1, ImageLabel.Defect)]);

        Select(1);

        Assert.False(_vm.CanPaint);
        Assert.Equal(TextKeys.DatasetErrorArchived, _vm.EditorHint);
        Assert.False(_vm.SaveMaskCommand.CanExecute(null));
        Assert.False(_vm.ToggleLabelCommand.CanExecute(null));
        Assert.False(_vm.DeleteImageCommand.CanExecute(null));
    }

    [Fact]
    public async Task A_project_without_active_types_warns_at_the_top_of_the_page_before_any_image_is_selected()
    {
        var changes = new List<string?>();
        _vm.PropertyChanged += (_, e) => changes.Add(e.PropertyName);

        await OpenAsync(images: [TestData.Image(1, ImageLabel.Defect)], types: [TestData.Type(1, 1, "Off", active: false)]);

        Assert.Null(_vm.SelectedImage);
        Assert.Equal(TextKeys.DatasetWarningNoDefectTypes, _vm.DefectTypesWarning);
        Assert.Contains(nameof(DatasetViewModel.DefectTypesWarning), changes);
    }

    [Fact]
    public async Task A_project_with_an_active_type_has_no_warning()
    {
        await OpenAsync(images: [TestData.Image(1, ImageLabel.Defect)]);

        Assert.Equal(string.Empty, _vm.DefectTypesWarning);
    }

    [Fact]
    public async Task The_warning_goes_away_when_the_page_is_opened_again_after_a_type_was_added()
    {
        await OpenAsync(types: [TestData.Type(1, 1, "Off", active: false)]);
        Assert.Equal(TextKeys.DatasetWarningNoDefectTypes, _vm.DefectTypesWarning);

        var changes = new List<string?>();
        _vm.PropertyChanged += (_, e) => changes.Add(e.PropertyName);
        await OpenAsync(types: [TestData.Type(1, 1, "Off", active: false), TestData.Type(2, 2, "Scratch")]);

        Assert.Equal(string.Empty, _vm.DefectTypesWarning);
        Assert.Contains(nameof(DatasetViewModel.DefectTypesWarning), changes);
        Assert.Equal("Scratch", _vm.ActiveType?.Name);
    }

    [Fact]
    public async Task An_archived_project_without_types_has_no_warning_because_nothing_can_be_marked_anyway()
    {
        await OpenAsync(TestData.Project(1, archived: true), types: [TestData.Type(1, 1, "Off", active: false)]);

        Assert.Equal(string.Empty, _vm.DefectTypesWarning);
    }

    [Fact]
    public async Task Types_that_could_not_be_read_do_not_claim_that_the_project_has_none()
    {
        _projects.ListResult = new ProjectListResult(DatasetStatus.Done, [TestData.Project(1)]);
        _projects.TypesResult = new DefectTypeListResult(DatasetStatus.NotAuthorized, []);
        _dataset.ListResult = new ImageListResult(DatasetStatus.Done, []);

        await _vm.OnNavigatedToAsync();

        Assert.Equal(string.Empty, _vm.DefectTypesWarning);
    }

    [Fact]
    public async Task The_warning_is_dropped_when_no_project_is_selected_any_more()
    {
        await OpenAsync(types: [TestData.Type(1, 1, "Off", active: false)]);
        Assert.Equal(TextKeys.DatasetWarningNoDefectTypes, _vm.DefectTypesWarning);

        _vm.SelectedProject = null;

        Assert.Equal(string.Empty, _vm.DefectTypesWarning);
    }

    [Fact]
    public async Task A_project_without_active_types_asks_for_one()
    {
        await OpenAsync(images: [TestData.Image(1, ImageLabel.Defect)], types: [TestData.Type(1, 1, "Off", active: false)]);

        Select(1);

        Assert.False(_vm.CanPaint);
        Assert.Equal(TextKeys.DatasetHintNoDefectTypes, _vm.EditorHint);
    }

    [Fact]
    public async Task The_active_class_follows_the_chosen_type()
    {
        await OpenAsync(images: [TestData.Image(1)], types: [TestData.Type(1, 1, "A"), TestData.Type(2, 7, "B")]);

        _vm.ActiveType = _vm.DefectTypes[1];

        Assert.Equal((byte)7, _vm.ActiveClassIndex);
    }

    [Fact]
    public async Task Save_is_enabled_only_when_the_mask_has_unsaved_changes()
    {
        await OpenAsync(images: [TestData.Image(1, ImageLabel.Defect)]);
        Select(1);
        Assert.False(_vm.SaveMaskCommand.CanExecute(null));
        var raised = 0;
        _vm.SaveMaskCommand.CanExecuteChanged += (_, _) => raised++;

        Paint();

        Assert.True(_vm.Mask!.IsDirty);
        Assert.True(_vm.SaveMaskCommand.CanExecute(null));
        Assert.True(raised > 0);
    }

    [Fact]
    public async Task Undo_redo_and_clear_follow_the_mask()
    {
        await OpenAsync(images: [TestData.Image(1, ImageLabel.Defect)]);
        Select(1);
        Assert.False(_vm.UndoCommand.CanExecute(null));
        Assert.False(_vm.RedoCommand.CanExecute(null));

        Paint();
        Assert.True(_vm.UndoCommand.CanExecute(null));
        Assert.False(_vm.RedoCommand.CanExecute(null));
        Assert.True(_vm.ClearMaskCommand.CanExecute(null));

        _vm.UndoCommand.Execute(null);
        Assert.Equal(0, _vm.Mask!.CountDefectPixels());
        Assert.False(_vm.UndoCommand.CanExecute(null));
        Assert.True(_vm.RedoCommand.CanExecute(null));

        _vm.RedoCommand.Execute(null);
        Assert.True(_vm.Mask.CountDefectPixels() > 0);

        _vm.ClearMaskCommand.Execute(null);
        Assert.Equal(0, _vm.Mask.CountDefectPixels());
        Assert.True(_vm.UndoCommand.CanExecute(null));
    }

    [Fact]
    public async Task Saving_sends_the_mask_updates_the_row_and_marks_the_mask_clean()
    {
        await OpenAsync(images: [TestData.Image(1, ImageLabel.Defect)]);
        Select(1);
        Paint(value: 1);
        var expected = _vm.Mask!.Pixels.ToArray();

        await _vm.SaveMaskAsync();

        var (image, sent) = Assert.Single(_dataset.SavedMasks);
        Assert.Equal(1, image.ImageId);
        Assert.Equal(expected, sent);
        Assert.False(_vm.Mask.IsDirty);
        Assert.False(_vm.SaveMaskCommand.CanExecute(null));
        Assert.True(_vm.SelectedImage!.IsAnnotated);
        Assert.Equal(TextKeys.DatasetMessageMaskSaved, _vm.InfoMessage);
        Assert.Equal($"{TextKeys.DatasetDetailDefect}|{TextKeys.DatasetLabelDefect}|{TextKeys.DatasetSplitTrain}|{TextKeys.DatasetMarked}", _vm.SelectedImage.DetailText);
    }

    [Theory]
    [InlineData(DatasetStatus.Conflict, TextKeys.DatasetHintOkImage)]
    [InlineData(DatasetStatus.NotAuthorized, TextKeys.ErrorNotAuthorized)]
    [InlineData(DatasetStatus.Archived, TextKeys.DatasetErrorArchived)]
    [InlineData(DatasetStatus.NotFound, TextKeys.DatasetErrorNotFound)]
    [InlineData(DatasetStatus.StorageFailed, TextKeys.DatasetErrorStorage)]
    [InlineData(DatasetStatus.InvalidInput, TextKeys.ErrorGeneric)]
    public async Task A_failed_save_shows_the_message_and_keeps_the_mask_dirty(DatasetStatus status, string key)
    {
        await OpenAsync(images: [TestData.Image(1, ImageLabel.Defect)]);
        Select(1);
        Paint();
        _dataset.SaveMaskResult = new ImageUpdateResult(status, null);

        await _vm.SaveMaskAsync();

        Assert.Equal(key, _vm.ErrorMessage);
        Assert.Null(_vm.InfoMessage);
        Assert.True(_vm.Mask!.IsDirty);
        Assert.True(_vm.SaveMaskCommand.CanExecute(null));
        Assert.False(_vm.SelectedImage!.IsAnnotated);
    }

    [Fact]
    public async Task A_database_error_while_saving_is_shown_and_the_mask_stays_dirty()
    {
        await OpenAsync(images: [TestData.Image(1, ImageLabel.Defect)]);
        Select(1);
        Paint();
        _dataset.Exception = new DataAccessException("x", new InvalidOperationException());

        await _vm.SaveMaskAsync();

        Assert.Equal(TextKeys.ErrorDatabase, _vm.ErrorMessage);
        Assert.True(_vm.Mask!.IsDirty);
        Assert.False(_vm.IsBusy);
    }

    [Fact]
    public async Task Saving_without_changes_does_nothing()
    {
        await OpenAsync(images: [TestData.Image(1, ImageLabel.Defect)]);
        Select(1);

        await _vm.SaveMaskAsync();

        Assert.Empty(_dataset.SavedMasks);
    }

    // ===== unsaved changes =====

    [Fact]
    public async Task Leaving_an_image_with_unsaved_drawing_asks_and_saving_stores_it_before_the_next_one_opens()
    {
        await OpenAsync(images: [TestData.Image(1, ImageLabel.Defect, name: "first.png"), TestData.Image(2, ImageLabel.Defect, name: "second.png")]);
        Select(1);
        Paint();
        var expected = _vm.Mask!.Pixels.ToArray();
        _dialogs.Answer = true;

        Select(2);

        var call = Assert.Single(_dialogs.Calls);
        Assert.Equal(TextKeys.DatasetUnsavedTitle, call.Title);
        Assert.Equal($"{TextKeys.DatasetUnsavedMessage}|first.png", call.Message);
        Assert.Equal(TextKeys.DatasetSaveMask, call.ConfirmText);
        Assert.Equal(TextKeys.DatasetDiscard, call.CancelText);
        var (saved, pixels) = Assert.Single(_dataset.SavedMasks);
        Assert.Equal(1, saved.ImageId);
        Assert.Equal(expected, pixels);
        Assert.True(_vm.Images.First(i => i.ImageId == 1).IsAnnotated);
        Assert.Equal(2, _vm.SelectedImage?.ImageId);
        Assert.NotNull(_vm.Mask);
        Assert.False(_vm.Mask.IsDirty);
        Assert.Equal(["SaveMaskAsync", "ReadWorkImageAsync", "LoadMaskAsync"], _dataset.Calls.SkipWhile(c => c != "SaveMaskAsync"));
    }

    [Fact]
    public async Task Choosing_to_discard_drops_the_drawing_without_saving()
    {
        await OpenAsync(images: [TestData.Image(1, ImageLabel.Defect), TestData.Image(2, ImageLabel.Defect)]);
        Select(1);
        Paint();
        _dialogs.Answer = false;

        Select(2);

        Assert.Single(_dialogs.Calls);
        Assert.Empty(_dataset.SavedMasks);
        Assert.False(_vm.Images.First(i => i.ImageId == 1).IsAnnotated);
        Assert.Equal(2, _vm.SelectedImage?.ImageId);
        Assert.False(_vm.Mask!.IsDirty);
    }

    [Fact]
    public async Task No_question_is_asked_when_nothing_changed_or_the_image_is_ok()
    {
        await OpenAsync(images: [TestData.Image(1, ImageLabel.Defect), TestData.Image(2, ImageLabel.Ok), TestData.Image(3, ImageLabel.Defect)]);

        Select(1);
        Select(2);
        Select(3);
        Paint();
        _vm.UndoCommand.Execute(null);
        Select(1);

        Assert.Empty(_dialogs.Calls);
    }

    [Fact]
    public async Task A_failed_save_when_leaving_an_image_is_reported()
    {
        await OpenAsync(images: [TestData.Image(1, ImageLabel.Defect), TestData.Image(2, ImageLabel.Defect)]);
        Select(1);
        Paint();
        _dialogs.Answer = true;
        _dataset.SaveMaskResult = new ImageUpdateResult(DatasetStatus.NotAuthorized, null);

        Select(2);

        Assert.Equal(TextKeys.ErrorNotAuthorized, _vm.ErrorMessage);
        Assert.Equal(1, _guard.Calls);
    }

    [Fact]
    public async Task Selecting_nothing_also_asks_about_unsaved_drawing()
    {
        await OpenAsync(images: [TestData.Image(1, ImageLabel.Defect)]);
        Select(1);
        Paint();
        _dialogs.Answer = false;

        _vm.SelectedImage = null;

        Assert.Single(_dialogs.Calls);
        Assert.Null(_vm.Mask);
    }

    [Fact]
    public async Task Reloading_the_list_after_an_import_keeps_the_open_image_and_its_unsaved_drawing()
    {
        await OpenAsync(images: [TestData.Image(1, ImageLabel.Defect)]);
        Select(1);
        Paint();
        var mask = _vm.Mask;
        _picker.Files = Files(1);
        _dataset.ImportResult = Result(imported: 1);
        _dataset.ListResult = new ImageListResult(DatasetStatus.Done, [TestData.Image(1, ImageLabel.Defect), TestData.Image(2)]);

        await _vm.ImportFilesAsync();

        Assert.Equal(2, _vm.Images.Count);
        Assert.Equal(1, _vm.SelectedImage?.ImageId);
        Assert.Same(mask, _vm.Mask);
        Assert.True(_vm.Mask!.IsDirty);
        Assert.Empty(_dialogs.Calls);
    }

    // ===== label =====

    [Fact]
    public async Task Marking_a_clean_unmarked_defect_image_as_ok_needs_no_confirmation()
    {
        await OpenAsync(images: [TestData.Image(1, ImageLabel.Defect)]);
        Select(1);
        Assert.Equal(TextKeys.DatasetMarkAsOk, _vm.LabelToggleText);

        await _vm.ToggleLabelAsync();

        Assert.Empty(_dialogs.Calls);
        Assert.Equal(ImageLabel.Ok, Assert.Single(_dataset.LabelChanges).Label);
        Assert.False(_vm.SelectedImage!.IsDefect);
        Assert.Equal(TextKeys.DatasetMarkAsDefect, _vm.LabelToggleText);
        Assert.Equal(TextKeys.DatasetHintOkImage, _vm.EditorHint);
        Assert.False(_vm.CanPaint);
        Assert.Equal($"{TextKeys.DatasetSummary}|1|1|0|0", _vm.SummaryText);
    }

    [Fact]
    public async Task Marking_an_annotated_image_as_ok_asks_first_and_cancelling_changes_nothing()
    {
        await OpenAsync(images: [TestData.Image(1, ImageLabel.Defect, maskKey: Guid.NewGuid(), defectPixels: 10)]);
        Select(1);
        _dialogs.Answer = false;

        await _vm.ToggleLabelAsync();

        var call = Assert.Single(_dialogs.Calls);
        Assert.Equal(TextKeys.DatasetMarkOkConfirmTitle, call.Title);
        Assert.Equal(TextKeys.DatasetMarkOkConfirmMessage, call.Message);
        Assert.Equal(TextKeys.DatasetMarkAsOk, call.ConfirmText);
        Assert.Equal(TextKeys.CommonCancel, call.CancelText);
        Assert.Empty(_dataset.LabelChanges);
        Assert.True(_vm.SelectedImage!.IsDefect);
    }

    [Fact]
    public async Task Confirming_marks_the_annotated_image_as_ok_and_drops_the_mask()
    {
        await OpenAsync(images: [TestData.Image(1, ImageLabel.Defect, maskKey: Guid.NewGuid(), defectPixels: 10)]);
        Select(1);

        await _vm.ToggleLabelAsync();

        Assert.False(_vm.SelectedImage!.IsDefect);
        Assert.False(_vm.SelectedImage.IsAnnotated);
        Assert.Equal(0, _vm.Mask!.CountDefectPixels());
        Assert.False(_vm.Mask.IsDirty);
    }

    [Fact]
    public async Task Unsaved_drawing_also_needs_a_confirmation_before_marking_as_ok()
    {
        await OpenAsync(images: [TestData.Image(1, ImageLabel.Defect)]);
        Select(1);
        Paint();
        _dialogs.Answer = false;

        await _vm.ToggleLabelAsync();

        Assert.Single(_dialogs.Calls);
        Assert.Empty(_dataset.LabelChanges);
    }

    [Fact]
    public async Task Marking_an_ok_image_as_defect_needs_no_confirmation_and_opens_the_brush()
    {
        await OpenAsync(images: [TestData.Image(1, ImageLabel.Ok)]);
        Select(1);
        Assert.Equal(TextKeys.DatasetMarkAsDefect, _vm.LabelToggleText);

        await _vm.ToggleLabelAsync();

        Assert.Empty(_dialogs.Calls);
        Assert.Equal(ImageLabel.Defect, Assert.Single(_dataset.LabelChanges).Label);
        Assert.True(_vm.SelectedImage!.IsDefect);
        Assert.True(_vm.CanPaint);
        Assert.Equal($"{TextKeys.DatasetSummary}|1|0|1|0", _vm.SummaryText);
    }

    [Fact]
    public async Task A_failed_label_change_shows_the_message_and_leaves_the_image_alone()
    {
        await OpenAsync(images: [TestData.Image(1, ImageLabel.Defect)]);
        Select(1);
        _dataset.SetLabelResult = new ImageUpdateResult(DatasetStatus.Archived, null);

        await _vm.ToggleLabelAsync();

        Assert.Equal(TextKeys.DatasetErrorArchived, _vm.ErrorMessage);
        Assert.True(_vm.SelectedImage!.IsDefect);
    }

    [Fact]
    public async Task After_marking_an_image_as_ok_and_back_the_commands_still_follow_the_new_mask()
    {
        await OpenAsync(images: [TestData.Image(1, ImageLabel.Defect)]);
        Select(1);
        await _vm.ToggleLabelAsync();
        await _vm.ToggleLabelAsync();
        Assert.True(_vm.CanPaint);
        var saveChanged = 0;
        var undoChanged = 0;
        _vm.SaveMaskCommand.CanExecuteChanged += (_, _) => saveChanged++;
        _vm.UndoCommand.CanExecuteChanged += (_, _) => undoChanged++;

        Paint();

        Assert.True(saveChanged > 0, "The Save button was not told that the mask changed.");
        Assert.True(undoChanged > 0, "The Undo button was not told that the mask changed.");
    }

    // ===== delete =====

    [Fact]
    public async Task Deleting_asks_first_and_cancelling_deletes_nothing()
    {
        await OpenAsync(images: [TestData.Image(1, name: "scratch.png")]);
        Select(1);
        _dialogs.Answer = false;

        await _vm.DeleteImageAsync();

        var call = Assert.Single(_dialogs.Calls);
        Assert.Equal(TextKeys.DatasetDeleteConfirmTitle, call.Title);
        Assert.Equal($"{TextKeys.DatasetDeleteConfirmMessage}|scratch.png", call.Message);
        Assert.Equal(TextKeys.DatasetDelete, call.ConfirmText);
        Assert.Equal(TextKeys.CommonCancel, call.CancelText);
        Assert.Empty(_dataset.Deleted);
        Assert.Single(_vm.Images);
    }

    [Fact]
    public async Task Deleting_a_test_image_uses_the_wording_that_warns_about_the_test_set()
    {
        await OpenAsync(images: [TestData.Image(1, split: DatasetSplit.Test, name: "t.png")]);
        Select(1);

        await _vm.DeleteImageAsync();

        Assert.Equal($"{TextKeys.DatasetDeleteConfirmTestMessage}|t.png", Assert.Single(_dialogs.Calls).Message);
    }

    [Fact]
    public async Task A_confirmed_delete_removes_the_image_closes_the_editor_and_updates_the_summary()
    {
        await OpenAsync(images: [TestData.Image(1, ImageLabel.Ok, name: "one.png"), TestData.Image(2, ImageLabel.Defect, name: "two.png")]);
        Select(2);

        await _vm.DeleteImageAsync();

        Assert.Equal(2, Assert.Single(_dataset.Deleted).ImageId);
        Assert.Equal([1L], _vm.Images.Select(i => i.ImageId));
        Assert.Null(_vm.SelectedImage);
        Assert.Null(_vm.Mask);
        Assert.Null(_vm.EditorImage);
        Assert.Equal($"{TextKeys.DatasetSummary}|1|1|0|0", _vm.SummaryText);
        Assert.Equal($"{TextKeys.DatasetMessageDeleted}|two.png", _vm.InfoMessage);
    }

    [Fact]
    public async Task An_image_the_database_no_longer_has_is_removed_from_the_list_too()
    {
        await OpenAsync(images: [TestData.Image(1)]);
        Select(1);
        _dataset.DeleteStatus = DatasetStatus.NotFound;

        await _vm.DeleteImageAsync();

        Assert.Empty(_vm.Images);
        Assert.Null(_vm.ErrorMessage);
    }

    [Theory]
    [InlineData(DatasetStatus.NotAuthorized, TextKeys.ErrorNotAuthorized)]
    [InlineData(DatasetStatus.Archived, TextKeys.DatasetErrorArchived)]
    [InlineData(DatasetStatus.StorageFailed, TextKeys.DatasetErrorStorage)]
    [InlineData(DatasetStatus.Conflict, TextKeys.DatasetHintOkImage)]
    public async Task A_refused_delete_shows_the_message_and_keeps_the_image(DatasetStatus status, string key)
    {
        await OpenAsync(images: [TestData.Image(1)]);
        Select(1);
        _dataset.DeleteStatus = status;

        await _vm.DeleteImageAsync();

        Assert.Equal(key, _vm.ErrorMessage);
        Assert.Single(_vm.Images);
        Assert.NotNull(_vm.SelectedImage);
    }

    // ===== language and lifetime =====

    [Fact]
    public async Task A_language_change_updates_the_choice_lists_the_rows_and_the_texts_built_in_code()
    {
        await OpenAsync(images: [TestData.Image(1, ImageLabel.Defect)]);
        Select(1);
        _picker.Files = Files(1);
        _dataset.ImportResult = Result(duplicates: 1);
        await _vm.ImportFilesAsync();
        Assert.NotNull(_vm.ErrorMessage);
        var vmChanges = Changes(_vm);
        var rowChanges = Changes(_vm.Images[0]);

        _localizer.Suffix = "-ro";
        _localizer.RaiseLanguageChanged();

        Assert.Equal(TextKeys.DatasetFilterAll + "-ro", _vm.Filters[0].Name);
        Assert.Equal(TextKeys.DatasetLabelOk + "-ro", _vm.Filters[1].Name);
        Assert.Equal(TextKeys.DatasetLabelDefect + "-ro", _vm.Filters[2].Name);
        Assert.Equal(TextKeys.DatasetSplitTest + "-ro", _vm.Filters[3].Name);
        Assert.Equal(TextKeys.DatasetNotMarked + "-ro", _vm.Filters[4].Name);
        Assert.Equal(TextKeys.DatasetLabelOk + "-ro", _vm.Labels[0].Name);
        Assert.Equal(TextKeys.DatasetLabelDefect + "-ro", _vm.Labels[1].Name);
        Assert.Contains(string.Empty, rowChanges);
        Assert.Contains(nameof(DatasetViewModel.LabelToggleText), vmChanges);
        Assert.Contains(nameof(DatasetViewModel.EditorHint), vmChanges);
        Assert.Equal(TextKeys.DatasetMarkAsOk + "-ro", _vm.LabelToggleText);
        Assert.Null(_vm.ErrorMessage);
        Assert.Null(_vm.InfoMessage);
    }

    [Fact]
    public void Disposing_the_page_stops_it_listening_to_language_changes()
    {
        _vm.Dispose();

        Assert.Equal(0, _localizer.Subscribers);
    }

    [Fact]
    public void Null_dependencies_are_refused()
    {
        var logger = _logs.CreateLogger<DatasetViewModel>();
        Assert.Throws<ArgumentNullException>(() => new DatasetViewModel(null!, _dataset, _evaluation, _camera, _picker, _dialogs, _guard, _selection, _localizer, _scope, logger));
        Assert.Throws<ArgumentNullException>(() => new DatasetViewModel(_projects, null!, _evaluation, _camera, _picker, _dialogs, _guard, _selection, _localizer, _scope, logger));
        Assert.Throws<ArgumentNullException>(() => new DatasetViewModel(_projects, _dataset, null!, _camera, _picker, _dialogs, _guard, _selection, _localizer, _scope, logger));
        Assert.Throws<ArgumentNullException>(() => new DatasetViewModel(_projects, _dataset, _evaluation, null!, _picker, _dialogs, _guard, _selection, _localizer, _scope, logger));
        Assert.Throws<ArgumentNullException>(() => new DatasetViewModel(_projects, _dataset, _evaluation, _camera, null!, _dialogs, _guard, _selection, _localizer, _scope, logger));
        Assert.Throws<ArgumentNullException>(() => new DatasetViewModel(_projects, _dataset, _evaluation, _camera, _picker, null!, _guard, _selection, _localizer, _scope, logger));
        Assert.Throws<ArgumentNullException>(() => new DatasetViewModel(_projects, _dataset, _evaluation, _camera, _picker, _dialogs, null!, _selection, _localizer, _scope, logger));
        Assert.Throws<ArgumentNullException>(() => new DatasetViewModel(_projects, _dataset, _evaluation, _camera, _picker, _dialogs, _guard, null!, _localizer, _scope, logger));
        Assert.Throws<ArgumentNullException>(() => new DatasetViewModel(_projects, _dataset, _evaluation, _camera, _picker, _dialogs, _guard, _selection, null!, _scope, logger));
        Assert.Throws<ArgumentNullException>(() => new DatasetViewModel(_projects, _dataset, _evaluation, _camera, _picker, _dialogs, _guard, _selection, _localizer, null!, logger));
        Assert.Throws<ArgumentNullException>(() => new DatasetViewModel(_projects, _dataset, _evaluation, _camera, _picker, _dialogs, _guard, _selection, _localizer, _scope, null!));
    }

    [Fact]
    public void Row_view_models_refuse_null_arguments()
    {
        Assert.Throws<ArgumentNullException>(() => new ImageItemViewModel(null!, _localizer, (_, _) => Task.FromResult<byte[]?>(null)));
        Assert.Throws<ArgumentNullException>(() => new ImageItemViewModel(TestData.Image(), null!, (_, _) => Task.FromResult<byte[]?>(null)));
        Assert.Throws<ArgumentNullException>(() => new ImageItemViewModel(TestData.Image(), _localizer, null!));
        var item = new ImageItemViewModel(TestData.Image(), _localizer, (_, _) => Task.FromResult<byte[]?>(null));
        Assert.Throws<ArgumentNullException>(() => item.Update(null!));
    }

    /// <summary>
    /// Review finding: what was drawn while a save was running was marked as saved although it
    /// had not been part of what was stored.
    /// </summary>
    [Fact]
    public async Task What_is_drawn_while_a_save_is_running_still_counts_as_not_saved()
    {
        await OpenAsync(images: [TestData.Image(1, ImageLabel.Defect)]);
        Select(1);
        Paint(value: 1, x: 100, y: 100);
        _dataset.DuringSave = () => Paint(value: 1, x: 300, y: 300);

        await _vm.SaveMaskAsync();

        var (_, stored) = Assert.Single(_dataset.SavedMasks);
        Assert.Equal(0, stored[(300 * MaskDocument.Size) + 300]);
        Assert.Equal(1, _vm.Mask!.Pixels[(300 * MaskDocument.Size) + 300]);
        Assert.True(_vm.Mask.IsDirty);
        Assert.True(_vm.SaveMaskCommand.CanExecute(null));
    }

    [Fact]
    public async Task The_project_cannot_be_changed_while_the_page_is_busy()
    {
        await OpenAsync();
        Assert.True(_vm.CanSelectProject);

        _picker.Files = Files(1);
        var seenWhileImporting = true;
        _dataset.ImportHandler = (_, _, _) =>
        {
            seenWhileImporting = _vm.CanSelectProject;
            return Task.FromResult(Result(imported: 1));
        };

        await _vm.ImportFilesAsync();

        Assert.False(seenWhileImporting);
        Assert.True(_vm.CanSelectProject);
    }

    /// <summary>
    /// Leaving an image with unsaved drawing, choosing "save", and the save being refused: the
    /// editor goes back to that image with the drawing instead of losing it.
    /// </summary>
    [Fact]
    public async Task A_refused_save_from_the_prompt_keeps_the_drawing_in_the_editor()
    {
        await OpenAsync(images: [TestData.Image(1, ImageLabel.Defect), TestData.Image(2, ImageLabel.Defect)]);
        Select(1);
        Paint(value: 1);
        var drawing = _vm.Mask;
        _dialogs.Answer = true;
        _dataset.SaveMaskResult = new ImageUpdateResult(DatasetStatus.StorageFailed, null);

        Select(2);

        Assert.Equal(1, _vm.SelectedImage!.ImageId);
        Assert.Same(drawing, _vm.Mask);
        Assert.True(_vm.Mask!.IsDirty);
        Assert.Equal(TextKeys.DatasetErrorStorage, _vm.ErrorMessage);
        Assert.True(_vm.SaveMaskCommand.CanExecute(null));
    }

    // ===== the network camera =====

    [Fact]
    public async Task Without_a_network_camera_the_local_one_is_chosen_and_the_page_says_none_is_set()
    {
        await OpenAsync();

        Assert.True(_vm.Camera.IsLocal);
        Assert.False(_vm.Camera.IsNetwork);
        Assert.False(_vm.Camera.HasNetworkCamera);
        Assert.Equal(TextKeys.CameraNetworkNotSet, _vm.Camera.NetworkHint);
    }

    [Fact]
    public async Task A_network_camera_set_on_the_station_is_offered_first_and_opened_as_such()
    {
        _camera.NetworkCameras.Add(FakeCameraService.Network("Line 1", "rtsp://192.168.1.50:554/live", "operator1", hasPassword: true));
        var line2 = _camera.NetworkCameras.AddAndReturn(FakeCameraService.Network("Line 2", "rtsp://192.168.1.51:554/live"));
        await OpenAsync();

        Assert.True(_vm.Camera.IsNetwork);
        Assert.Equal(["Line 1", "Line 2"], _vm.Camera.Options.Select(option => option.Name));
        _vm.Camera.SelectedOption = _vm.Camera.Options[1];
        Assert.Equal("rtsp://192.168.1.51:554/live", _vm.Camera.SelectedDetail);

        await _vm.OpenCameraAsync();

        Assert.Equal([CameraSource.Network(line2.Id)], _camera.Sources);
        Assert.Empty(_camera.Opened);
        Assert.True(_vm.IsCameraOpen);
    }

    [Fact]
    public async Task The_users_choice_of_the_local_camera_survives_coming_back_to_the_page()
    {
        _camera.SetNetworkCamera(FakeCameraService.Network("Line 1"));
        await OpenAsync();
        _vm.Camera.IsLocal = true;
        _vm.Camera.SelectedOption = _vm.Camera.Options[1];

        await _vm.OnNavigatedToAsync();
        await _vm.OpenCameraAsync();

        Assert.True(_vm.Camera.IsLocal);
        Assert.Equal([CameraSource.Local(1)], _camera.Sources);
    }

    [Fact]
    public async Task A_network_camera_that_was_removed_sends_the_choice_back_to_the_local_one()
    {
        _camera.SetNetworkCamera(FakeCameraService.Network("Line 1"));
        await OpenAsync();
        _vm.Camera.IsNetwork = true;
        _camera.SetNetworkCamera(null);

        await _vm.OnNavigatedToAsync();

        Assert.True(_vm.Camera.IsLocal);
        Assert.False(_vm.Camera.HasNetworkCamera);
    }

    [Theory]
    [InlineData(CameraOpenStatus.NotConfigured, TextKeys.CameraErrorNotConfigured)]
    [InlineData(CameraOpenStatus.Unreachable, TextKeys.CameraErrorUnreachable)]
    [InlineData(CameraOpenStatus.NotFound, TextKeys.DatasetErrorCamera)]
    public async Task A_camera_that_is_not_opened_says_why(CameraOpenStatus status, string message)
    {
        _camera.SetNetworkCamera(FakeCameraService.Network("Line 1"));
        await OpenAsync();
        _camera.Session = null;
        _camera.FailureStatus = status;

        await _vm.OpenCameraAsync();

        Assert.Equal(message, _vm.ErrorMessage);
        Assert.False(_vm.IsCameraOpen);
    }

    [Fact]
    public async Task A_camera_that_stops_by_itself_is_closed_with_a_message()
    {
        await OpenAsync();
        await _vm.OpenCameraAsync();
        var session = _camera.Session!;

        session.Lose();
        await WaitForAsync(() => session.IsDisposed && _vm.ErrorMessage is not null);

        Assert.False(_vm.IsCameraOpen);
        Assert.Equal(TextKeys.CameraErrorLost, _vm.ErrorMessage);
        Assert.Equal(0, session.Subscribers);
        Assert.Null(_vm.GetCameraPreviewFrame(null));
    }

    [Fact]
    public async Task A_camera_closed_by_the_user_is_not_reported_as_lost_afterwards()
    {
        await OpenAsync();
        await _vm.OpenCameraAsync();
        var first = _camera.Session!;
        await _vm.CloseCameraAsync();
        _camera.Session = new FakeCameraSession();
        await _vm.OpenCameraAsync();

        // The old session ends after a new one took its place: the new one stays open.
        first.Lose();
        await Task.Delay(50);

        Assert.True(_vm.IsCameraOpen);
        Assert.Null(_vm.ErrorMessage);
        Assert.False(_camera.Session.IsDisposed);
    }

    [Fact]
    public async Task The_camera_texts_follow_the_language()
    {
        await OpenAsync();
        var changed = new List<string?>();
        _vm.Camera.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
        _localizer.Suffix = "!";

        _localizer.RaiseLanguageChanged();

        Assert.Contains(nameof(CameraChoiceViewModel.NetworkHint), changed);
        Assert.Equal(TextKeys.CameraNetworkNotSet + "!", _vm.Camera.NetworkHint);
    }

    private static async Task WaitForAsync(Func<bool> condition)
    {
        var until = DateTime.UtcNow.AddSeconds(15);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < until, "The condition did not become true in time.");
            await Task.Delay(5);
        }
    }

    [Fact]
    public async Task A_stream_that_is_being_reopened_is_said_so_until_it_is_back_or_the_camera_is_closed()
    {
        await OpenAsync();
        await _vm.OpenCameraAsync();
        var session = _camera.Session!;

        session.SetReconnecting(true);
        await WaitForAsync(() => _vm.Camera.IsReconnecting);
        Assert.Equal(TextKeys.CameraReconnecting, _vm.Camera.ReconnectingMessage);
        Assert.True(_vm.IsCameraOpen);

        session.SetReconnecting(false);
        await WaitForAsync(() => !_vm.Camera.IsReconnecting);

        session.SetReconnecting(true);
        await WaitForAsync(() => _vm.Camera.IsReconnecting);
        await _vm.CloseCameraAsync();
        Assert.False(_vm.Camera.IsReconnecting);
        Assert.Null(_vm.Camera.ReconnectingMessage);
    }

    [Fact]
    public async Task A_camera_lost_while_it_was_being_reopened_leaves_only_the_lost_message()
    {
        await OpenAsync();
        await _vm.OpenCameraAsync();
        var session = _camera.Session!;
        session.SetReconnecting(true);
        await WaitForAsync(() => _vm.Camera.IsReconnecting);

        session.Lose();
        await WaitForAsync(() => session.IsDisposed && _vm.ErrorMessage is not null);

        Assert.False(_vm.Camera.IsReconnecting);
        Assert.Equal(TextKeys.CameraErrorLost, _vm.ErrorMessage);
    }

    [Fact]
    public async Task Leaving_the_page_while_the_camera_is_still_answering_gives_the_open_up()
    {
        _camera.SetNetworkCamera(FakeCameraService.Network("Line 1"));
        await OpenAsync();
        _camera.OpenGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var opening = _vm.OpenCameraAsync();
        await WaitForAsync(() => _camera.Sources.Count == 1);
        await _vm.OnNavigatedFromAsync();
        await opening.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.False(_vm.IsCameraOpen);
        Assert.False(_vm.IsBusy);
        Assert.Null(_vm.ErrorMessage);
        Assert.Equal(0, _camera.Session!.Subscribers);

        // And the page works as before when it is shown again.
        _camera.OpenGate = null;
        await _vm.OpenCameraAsync();
        Assert.True(_vm.IsCameraOpen);
    }

    [Fact]
    public async Task A_camera_that_answers_just_as_the_page_is_left_is_closed_again()
    {
        await OpenAsync();
        _camera.OpenGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _camera.OpenIgnoresCancellation = true;
        var session = _camera.Session!;

        var opening = _vm.OpenCameraAsync();
        await WaitForAsync(() => _camera.Sources.Count == 1);
        await _vm.OnNavigatedFromAsync();
        _camera.OpenGate.SetResult();
        await opening.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.False(_vm.IsCameraOpen);
        Assert.True(session.IsDisposed);
        Assert.Equal(0, session.Subscribers);
        Assert.Null(_vm.GetCameraPreviewFrame(null));
    }

    [Fact]
    public async Task No_picture_is_taken_while_the_stream_is_being_reopened()
    {
        await OpenAsync();
        await _vm.OpenCameraAsync();
        var session = _camera.Session!;
        Assert.True(_vm.CaptureCommand.CanExecute(null));
        var notified = 0;
        _vm.CaptureCommand.CanExecuteChanged += (_, _) => Interlocked.Increment(ref notified);

        session.SetReconnecting(true);

        // Without a UI thread the change arrives on a pool thread: the notification may follow the
        // flag by a moment, so both are waited for.
        await WaitForAsync(() => _vm.Camera.IsReconnecting && Volatile.Read(ref notified) >= 1);

        // The picture on the screen is the last one received: it must not become a dataset image.
        Assert.False(_vm.CaptureCommand.CanExecute(null));
        Assert.True(notified >= 1);
        var imported = _dataset.Frames.Count;
        await _vm.CaptureAsync();
        Assert.Equal(imported, _dataset.Frames.Count);

        session.SetReconnecting(false);
        await WaitForAsync(() => !_vm.Camera.IsReconnecting);
        Assert.True(_vm.CaptureCommand.CanExecute(null));
    }
}
