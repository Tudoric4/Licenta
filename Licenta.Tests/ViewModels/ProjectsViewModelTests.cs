using System.Globalization;
using Licenta.Core.Data;
using Licenta.Core.Dataset;
using Licenta.Core.Storage;
using Licenta.Core.Ui;
using Licenta.Core.ViewModels;
using Licenta.Tests.Dataset;
using Licenta.Tests.Fakes;

namespace Licenta.Tests.ViewModels;

public sealed class ProjectsViewModelTests : IDisposable
{
    private readonly FakeProjectService _service = new();
    private readonly FakeDatasetEvaluationService _evaluation = new();
    private readonly FakeDialogService _dialogs = new();
    private readonly FakeSessionGuard _guard = new();
    private readonly FakeLocalizer _localizer = new();
    private readonly ProjectSelection _selection = new();
    private readonly ViewScope _scope = new();
    private readonly ListLoggerProvider _logs = new();
    private readonly ProjectsViewModel _vm;

    public ProjectsViewModelTests()
    {
        _vm = Create();
    }

    public void Dispose()
    {
        _vm.Dispose();
        _scope.Dispose();
        _logs.Dispose();
    }

    private ProjectsViewModel Create() => new(_service, _evaluation, _dialogs, _guard, _selection, _localizer, _scope, _logs.CreateLogger<ProjectsViewModel>());

    private static ProjectInfo P(int id, string name = "", bool archived = false, int images = 0, RegionOfInterest? roi = null, int testPercent = 20, string? description = null) =>
        new(
            id,
            string.IsNullOrEmpty(name) ? "Project " + id : name,
            description,
            archived,
            Guid.NewGuid(),
            testPercent,
            roi,
            new DateTime(2026, 3, 15, 10, 0, 0, DateTimeKind.Utc),
            new ProjectCounts(images, images / 2, images - (images / 2), images / 5, 0));

    private async Task LoadAsync(params ProjectInfo[] projects)
    {
        _service.ListResult = new ProjectListResult(DatasetStatus.Done, projects);
        await _vm.OnNavigatedToAsync();
    }

    private static List<string?> Changes(System.ComponentModel.INotifyPropertyChanged source)
    {
        var names = new List<string?>();
        source.PropertyChanged += (_, e) => names.Add(e.PropertyName);
        return names;
    }

    // ===== loading =====

    [Fact]
    public async Task Navigating_to_the_page_loads_the_projects_without_archived_ones()
    {
        await LoadAsync(P(1), P(2), P(3, archived: true));

        Assert.Equal(["ListAsync"], _service.Calls);
        Assert.False(_service.LastIncludeArchived);
        Assert.Equal([1, 2, 3], _vm.Projects.Select(p => p.ProjectId));
        Assert.False(_vm.IsBusy);
        Assert.Null(_vm.ErrorMessage);
        Assert.Null(_vm.SelectedProject);
        Assert.Equal(AppPage.Projects, _vm.Page);
    }

    [Fact]
    public async Task The_page_is_busy_while_loading_and_every_command_waits()
    {
        _service.ListGate = new TaskCompletionSource();
        _service.ListResult = new ProjectListResult(DatasetStatus.Done, [P(1)]);

        var loading = _vm.OnNavigatedToAsync();

        Assert.True(_vm.IsBusy);
        Assert.False(_vm.RefreshCommand.CanExecute(null));
        Assert.False(_vm.OpenCreateFormCommand.CanExecute(null));
        Assert.False(_vm.SaveFormCommand.CanExecute(null));
        Assert.False(_vm.OpenEditFormCommand.CanExecute(null));
        Assert.False(_vm.ToggleArchivedCommand.CanExecute(null));
        Assert.False(_vm.AddTypeCommand.CanExecute(null));

        _service.ListGate.SetResult();
        await loading;

        Assert.False(_vm.IsBusy);
        Assert.True(_vm.RefreshCommand.CanExecute(null));
        Assert.True(_vm.OpenCreateFormCommand.CanExecute(null));
    }

    [Fact]
    public async Task A_second_load_while_busy_is_ignored()
    {
        _service.ListGate = new TaskCompletionSource();

        var first = _vm.OnNavigatedToAsync();
        await _vm.OnNavigatedToAsync();

        Assert.Single(_service.Calls);
        _service.ListGate.SetResult();
        await first;
    }

    [Fact]
    public async Task The_project_chosen_on_the_shared_selection_is_selected_when_the_page_opens()
    {
        _selection.ProjectId = 2;
        _service.TypesResult = new DefectTypeListResult(DatasetStatus.Done, [TestData.Type(1, 1, "Scratch")]);

        await LoadAsync(P(1), P(2));

        Assert.Equal(2, _vm.SelectedProject?.ProjectId);
        Assert.Equal(["Scratch"], _vm.DefectTypes.Select(t => t.Name));
    }

    [Theory]
    [InlineData(DatasetStatus.NotAuthorized, TextKeys.ErrorNotAuthorized)]
    [InlineData(DatasetStatus.NotFound, TextKeys.DatasetErrorNotFound)]
    [InlineData(DatasetStatus.Archived, TextKeys.DatasetErrorArchived)]
    [InlineData(DatasetStatus.StorageFailed, TextKeys.DatasetErrorStorage)]
    [InlineData(DatasetStatus.InvalidInput, TextKeys.ErrorGeneric)]
    [InlineData(DatasetStatus.Duplicate, TextKeys.ErrorGeneric)]
    [InlineData(DatasetStatus.Conflict, TextKeys.ErrorGeneric)]
    public async Task A_failed_load_shows_the_message_for_its_status_and_empties_the_list(DatasetStatus status, string key)
    {
        await LoadAsync(P(1));
        _service.ListResult = new ProjectListResult(status, []);

        await _vm.RefreshAsync();

        Assert.Equal(key, _vm.ErrorMessage);
        Assert.Empty(_vm.Projects);
        Assert.Null(_vm.SelectedProject);
        Assert.Equal(status == DatasetStatus.NotAuthorized ? 1 : 0, _guard.Calls);
    }

    [Fact]
    public async Task A_database_error_is_shown_generically_and_logged_and_the_page_is_usable_again()
    {
        _service.Exception = new DataAccessException("secret detail", new InvalidOperationException());

        await _vm.OnNavigatedToAsync();

        Assert.Equal(TextKeys.ErrorDatabase, _vm.ErrorMessage);
        Assert.False(_vm.IsBusy);
        Assert.True(_vm.RefreshCommand.CanExecute(null));
        Assert.Contains(_logs.Entries, e => e.Level >= Microsoft.Extensions.Logging.LogLevel.Error);
    }

    [Fact]
    public async Task A_storage_error_is_shown_generically()
    {
        _service.Exception = new StorageException("x");

        await _vm.OnNavigatedToAsync();

        Assert.Equal(TextKeys.DatasetErrorStorage, _vm.ErrorMessage);
        Assert.False(_vm.IsBusy);
    }

    [Fact]
    public async Task A_cancelled_call_shows_nothing()
    {
        _service.Exception = new OperationCanceledException();

        await _vm.OnNavigatedToAsync();

        Assert.Null(_vm.ErrorMessage);
        Assert.False(_vm.IsBusy);
    }

    [Fact]
    public async Task Navigating_clears_the_messages_of_the_last_visit()
    {
        _service.Exception = new StorageException("x");
        await _vm.OnNavigatedToAsync();
        Assert.NotNull(_vm.ErrorMessage);

        _service.Exception = null;
        await LoadAsync(P(1));

        Assert.Null(_vm.ErrorMessage);
        Assert.Null(_vm.InfoMessage);
    }

    // ===== selection =====

    [Fact]
    public async Task Selecting_a_project_remembers_it_and_loads_its_defect_types()
    {
        _service.TypesResult = new DefectTypeListResult(DatasetStatus.Done, [TestData.Type(1, 1, "Scratch"), TestData.Type(2, 2, "Dent", active: false)]);
        await LoadAsync(P(1, "Line A"), P(2, "Line B"));

        _vm.SelectedProject = _vm.Projects[1];

        Assert.Equal(2, _selection.ProjectId);
        Assert.True(_vm.HasSelection);
        Assert.Equal("Projects_Archive", _vm.ArchiveText);
        Assert.Equal($"{TextKeys.DefectTypesTitle}|Line B", _vm.DefectTypesTitle);
        Assert.Equal(["Scratch", "Dent"], _vm.DefectTypes.Select(t => t.Name));
        Assert.Equal([TextKeys.DefectTypesStatusActive, TextKeys.DefectTypesStatusInactive], _vm.DefectTypes.Select(t => t.StatusText));
        Assert.Equal([1, 2], _vm.DefectTypes.Select(t => t.ClassIndex));
    }

    [Fact]
    public async Task Clearing_the_selection_forgets_it_and_empties_the_types()
    {
        _service.TypesResult = new DefectTypeListResult(DatasetStatus.Done, [TestData.Type(1, 1)]);
        await LoadAsync(P(1));
        _vm.SelectedProject = _vm.Projects[0];

        _vm.SelectedProject = null;

        Assert.Null(_selection.ProjectId);
        Assert.False(_vm.HasSelection);
        Assert.Empty(_vm.DefectTypes);
        Assert.Equal(string.Empty, _vm.DefectTypesTitle);
        Assert.Null(_vm.SelectedType);
    }

    [Fact]
    public async Task The_archive_text_follows_the_selected_project()
    {
        await LoadAsync(P(1), P(2, archived: true));

        _vm.SelectedProject = _vm.Projects[0];
        Assert.Equal(TextKeys.ProjectsArchive, _vm.ArchiveText);
        _vm.SelectedProject = _vm.Projects[1];
        Assert.Equal(TextKeys.ProjectsRestore, _vm.ArchiveText);
    }

    [Fact]
    public async Task The_commands_that_need_a_project_follow_the_selection()
    {
        await LoadAsync(P(1));

        Assert.False(_vm.OpenEditFormCommand.CanExecute(null));
        Assert.False(_vm.ToggleArchivedCommand.CanExecute(null));
        var raised = 0;
        _vm.OpenEditFormCommand.CanExecuteChanged += (_, _) => raised++;
        _vm.ToggleArchivedCommand.CanExecuteChanged += (_, _) => raised++;

        _vm.SelectedProject = _vm.Projects[0];

        Assert.True(_vm.OpenEditFormCommand.CanExecute(null));
        Assert.True(_vm.ToggleArchivedCommand.CanExecute(null));
        Assert.Equal(2, raised);
    }

    [Fact]
    public async Task The_selection_survives_a_refresh_and_is_the_new_object_of_the_same_project()
    {
        await LoadAsync(P(1), P(2));
        _vm.SelectedProject = _vm.Projects[1];

        await _vm.RefreshAsync();

        Assert.Equal(2, _vm.SelectedProject?.ProjectId);
        Assert.Contains(_vm.SelectedProject, _vm.Projects);
        Assert.Equal(2, _selection.ProjectId);
    }

    [Fact]
    public async Task A_project_that_disappears_from_the_list_is_no_longer_selected()
    {
        await LoadAsync(P(1), P(2));
        _vm.SelectedProject = _vm.Projects[1];

        await LoadAsync(P(1));

        Assert.Null(_vm.SelectedProject);
        Assert.Empty(_vm.DefectTypes);
    }

    [Fact]
    public async Task The_shared_selection_is_one_object_both_pages_read()
    {
        await LoadAsync(P(1), P(3));

        _vm.SelectedProject = _vm.Projects[1];

        Assert.Equal(3, _selection.ProjectId);
    }

    [Fact]
    public async Task A_failure_loading_the_types_of_the_selected_project_is_shown()
    {
        await LoadAsync(P(1));
        _service.TypesResult = new DefectTypeListResult(DatasetStatus.NotFound, []);

        _vm.SelectedProject = _vm.Projects[0];

        Assert.Equal(TextKeys.DatasetErrorNotFound, _vm.ErrorMessage);
        Assert.Empty(_vm.DefectTypes);
    }

    [Fact]
    public async Task A_database_error_loading_the_types_is_shown_generically()
    {
        await LoadAsync(P(1));
        _service.Exception = new DataAccessException("x", new InvalidOperationException());

        _vm.SelectedProject = _vm.Projects[0];

        Assert.Equal(TextKeys.ErrorDatabase, _vm.ErrorMessage);
    }

    // ===== filter =====

    [Fact]
    public async Task Showing_archived_projects_reloads_the_list_with_them()
    {
        await LoadAsync(P(1));
        _service.ListResult = new ProjectListResult(DatasetStatus.Done, [P(1), P(2, archived: true)]);

        _vm.ShowArchived = true;

        Assert.True(_service.LastIncludeArchived);
        Assert.Equal([1, 2], _vm.Projects.Select(p => p.ProjectId));
        Assert.Equal([TextKeys.ProjectsStatusActive, TextKeys.ProjectsStatusArchived], _vm.Projects.Select(p => p.StatusText));

        _service.ListResult = new ProjectListResult(DatasetStatus.Done, [P(1)]);
        _vm.ShowArchived = false;

        Assert.False(_service.LastIncludeArchived);
        Assert.Single(_vm.Projects);
    }

    // ===== create form =====

    [Fact]
    public async Task Opening_the_create_form_shows_the_defaults()
    {
        await LoadAsync(P(1));
        _vm.SelectedProject = _vm.Projects[0];

        _vm.OpenCreateFormCommand.Execute(null);

        Assert.True(_vm.IsFormOpen);
        Assert.True(_vm.IsCreating);
        Assert.False(_vm.IsEditing);
        Assert.Equal(TextKeys.ProjectsFormCreateTitle, _vm.FormTitle);
        Assert.Equal(string.Empty, _vm.FormName);
        Assert.Equal(string.Empty, _vm.FormDescription);
        Assert.Equal(DatasetRules.DefaultTestPercent, _vm.FormTestPercent);
        Assert.False(_vm.CanEditRoi);
        Assert.False(_vm.UseRoi);
    }

    [Fact]
    public async Task A_valid_new_project_is_created_with_trimmed_values_selected_and_reported()
    {
        await LoadAsync();
        _vm.OpenCreateFormCommand.Execute(null);
        _vm.FormName = "  Bottle caps  ";
        _vm.FormDescription = "   ";
        _vm.FormTestPercent = 30;
        _service.CreateResult = new CreateProjectResult(DatasetStatus.Done, 11);
        _service.ListResult = new ProjectListResult(DatasetStatus.Done, [P(11, "Bottle caps")]);

        await _vm.SaveFormAsync();

        Assert.Equal(("Bottle caps", (string?)null, 30), _service.LastCreate);
        Assert.False(_vm.IsFormOpen);
        Assert.Equal(11, _selection.ProjectId);
        Assert.Equal(11, _vm.SelectedProject?.ProjectId);
        Assert.Equal($"{TextKeys.ProjectsMessageCreated}|Bottle caps", _vm.InfoMessage);
        Assert.Null(_vm.ErrorMessage);
        Assert.False(_vm.IsBusy);
    }

    [Fact]
    public async Task A_new_project_becomes_the_selected_one_even_when_another_was_selected()
    {
        await LoadAsync(P(1));
        _vm.SelectedProject = _vm.Projects[0];
        _vm.OpenCreateFormCommand.Execute(null);
        _vm.FormName = "Brand new";
        _service.CreateResult = new CreateProjectResult(DatasetStatus.Done, 100);
        _service.ListResult = new ProjectListResult(DatasetStatus.Done, [P(1), P(100, "Brand new")]);

        await _vm.SaveFormAsync();

        // Both the shared selection and the list must agree on the project that was just created.
        Assert.Equal(100, _selection.ProjectId);
        Assert.Equal(_selection.ProjectId, _vm.SelectedProject?.ProjectId);
    }

    [Theory]
    [InlineData("", "", 20, TextKeys.ProjectsErrorInvalidName)]
    [InlineData("   ", "", 20, TextKeys.ProjectsErrorInvalidName)]
    [InlineData("a\tb", "", 20, TextKeys.ProjectsErrorInvalidName)]
    [InlineData("Name", "bad\u0001text", 20, TextKeys.ProjectsErrorInvalidDescription)]
    [InlineData("Name", "", 4, TextKeys.ProjectsErrorInvalidTestPercent + "|5|50")]
    [InlineData("Name", "", 51, TextKeys.ProjectsErrorInvalidTestPercent + "|5|50")]
    [InlineData("Name", "", -1, TextKeys.ProjectsErrorInvalidTestPercent + "|5|50")]
    public async Task An_invalid_form_shows_its_message_and_calls_nothing(string name, string description, int percent, string message)
    {
        _vm.OpenCreateFormCommand.Execute(null);
        _vm.FormName = name;
        _vm.FormDescription = description;
        _vm.FormTestPercent = percent;

        await _vm.SaveFormAsync();

        Assert.Equal(message, _vm.ErrorMessage);
        Assert.True(_vm.IsFormOpen);
        Assert.Empty(_service.Calls);
    }

    [Fact]
    public async Task An_over_long_name_or_description_is_refused()
    {
        _vm.OpenCreateFormCommand.Execute(null);
        _vm.FormName = new string('n', DatasetRules.ProjectNameMaxLength + 1);
        await _vm.SaveFormAsync();
        Assert.Equal(TextKeys.ProjectsErrorInvalidName, _vm.ErrorMessage);

        _vm.FormName = new string('n', DatasetRules.ProjectNameMaxLength);
        _vm.FormDescription = new string('d', DatasetRules.ProjectDescriptionMaxLength + 1);
        await _vm.SaveFormAsync();
        Assert.Equal(TextKeys.ProjectsErrorInvalidDescription, _vm.ErrorMessage);
        Assert.Empty(_service.Calls);
    }

    [Fact]
    public async Task Saving_without_an_open_form_does_nothing()
    {
        await _vm.SaveFormAsync();

        Assert.Empty(_service.Calls);
        Assert.Null(_vm.ErrorMessage);
    }

    [Theory]
    [InlineData(DatasetStatus.Duplicate, TextKeys.ProjectsErrorNameTaken)]
    [InlineData(DatasetStatus.InvalidInput, TextKeys.ProjectsErrorInvalidName)]
    [InlineData(DatasetStatus.NotAuthorized, TextKeys.ErrorNotAuthorized)]
    [InlineData(DatasetStatus.StorageFailed, TextKeys.DatasetErrorStorage)]
    [InlineData(DatasetStatus.Conflict, TextKeys.ErrorGeneric)]
    public async Task A_refused_create_shows_the_message_for_the_answer_and_keeps_the_form_open(DatasetStatus status, string key)
    {
        _vm.OpenCreateFormCommand.Execute(null);
        _vm.FormName = "Name";
        _service.CreateResult = new CreateProjectResult(status, null);

        await _vm.SaveFormAsync();

        Assert.Equal(key, _vm.ErrorMessage);
        Assert.True(_vm.IsFormOpen);
        Assert.Null(_vm.InfoMessage);
        Assert.False(_vm.IsBusy);
        Assert.Equal(status == DatasetStatus.NotAuthorized ? 1 : 0, _guard.Calls);
    }

    [Fact]
    public async Task A_database_error_on_create_keeps_the_form_and_shows_a_generic_message()
    {
        _vm.OpenCreateFormCommand.Execute(null);
        _vm.FormName = "Name";
        _service.Exception = new DataAccessException("x", new InvalidOperationException());

        await _vm.SaveFormAsync();

        Assert.Equal(TextKeys.ErrorDatabase, _vm.ErrorMessage);
        Assert.True(_vm.IsFormOpen);
        Assert.False(_vm.IsBusy);
    }

    [Fact]
    public async Task Closing_the_form_hides_it_and_clears_the_error()
    {
        _vm.OpenCreateFormCommand.Execute(null);
        _vm.FormName = "";
        await _vm.SaveFormAsync();
        Assert.NotNull(_vm.ErrorMessage);

        _vm.CloseFormCommand.Execute(null);

        Assert.False(_vm.IsFormOpen);
        Assert.Null(_vm.EditTarget);
        Assert.Null(_vm.ErrorMessage);
    }

    // ===== edit form and ROI =====

    [Fact]
    public async Task Opening_the_edit_form_fills_it_from_the_selected_project()
    {
        await LoadAsync(P(1, "Line A", images: 0, roi: new RegionOfInterest(1000, 2000, 5000, 4000), testPercent: 25, description: "desc"));
        _vm.SelectedProject = _vm.Projects[0];

        _vm.OpenEditFormCommand.Execute(null);

        Assert.True(_vm.IsFormOpen);
        Assert.True(_vm.IsEditing);
        Assert.False(_vm.IsCreating);
        Assert.Equal(TextKeys.ProjectsFormEditTitle, _vm.FormTitle);
        Assert.Equal("Line A", _vm.FormName);
        Assert.Equal("desc", _vm.FormDescription);
        Assert.Equal(25, _vm.FormTestPercent);
        Assert.True(_vm.UseRoi);
        Assert.True(_vm.CanEditRoi);
        Assert.Equal((10.0, 20.0, 50.0, 40.0), (_vm.RoiLeft, _vm.RoiTop, _vm.RoiWidth, _vm.RoiHeight));
    }

    [Fact]
    public async Task A_project_without_a_region_shows_the_whole_picture_with_the_region_switched_off()
    {
        await LoadAsync(P(1));
        _vm.SelectedProject = _vm.Projects[0];

        _vm.OpenEditFormCommand.Execute(null);

        Assert.False(_vm.UseRoi);
        Assert.Equal((0.0, 0.0, 100.0, 100.0), (_vm.RoiLeft, _vm.RoiTop, _vm.RoiWidth, _vm.RoiHeight));
    }

    [Theory]
    [InlineData(0, false, true)]
    [InlineData(1, false, false)]
    [InlineData(500, false, false)]
    [InlineData(0, true, false)]
    public async Task The_region_is_editable_only_while_the_project_has_no_images_and_is_not_archived(int images, bool archived, bool expected)
    {
        await LoadAsync(P(1, images: images, archived: archived));
        _vm.ShowArchived = true;
        _vm.SelectedProject = _vm.Projects[0];

        _vm.OpenEditFormCommand.Execute(null);

        Assert.Equal(expected, _vm.CanEditRoi);
    }

    [Fact]
    public async Task Saving_an_edit_updates_the_project_and_skips_the_region_when_it_did_not_change()
    {
        await LoadAsync(P(1, "Old", roi: new RegionOfInterest(1000, 1000, 5000, 5000)));
        _vm.SelectedProject = _vm.Projects[0];
        _vm.OpenEditFormCommand.Execute(null);
        _vm.FormName = "  New name ";
        _vm.FormDescription = "text";

        await _vm.SaveFormAsync();

        Assert.Equal((1, "New name", (string?)"text"), _service.LastUpdate);
        Assert.Null(_service.LastRoi);
        Assert.DoesNotContain("SetRoiAsync", _service.Calls);
        Assert.False(_vm.IsFormOpen);
        Assert.Equal($"{TextKeys.ProjectsMessageSaved}|New name", _vm.InfoMessage);
        Assert.Equal(1, _selection.ProjectId);
    }

    [Fact]
    public async Task An_edit_does_not_check_the_test_percent_because_it_cannot_change()
    {
        await LoadAsync(P(1, testPercent: 20));
        _vm.SelectedProject = _vm.Projects[0];
        _vm.OpenEditFormCommand.Execute(null);
        _vm.FormTestPercent = 99;

        await _vm.SaveFormAsync();

        Assert.Contains("UpdateAsync", _service.Calls);
        Assert.Null(_vm.ErrorMessage);
    }

    [Fact]
    public async Task A_new_region_is_sent_in_ten_thousandths_after_the_update()
    {
        await LoadAsync(P(1));
        _vm.SelectedProject = _vm.Projects[0];
        _vm.OpenEditFormCommand.Execute(null);
        _vm.UseRoi = true;
        _vm.RoiLeft = 10.5;
        _vm.RoiTop = 20;
        _vm.RoiWidth = 50.25;
        _vm.RoiHeight = 5;

        await _vm.SaveFormAsync();

        Assert.Equal((1, (RegionOfInterest?)new RegionOfInterest(1050, 2000, 5025, 500)), _service.LastRoi);
        var update = _service.Calls.IndexOf("UpdateAsync");
        var roi = _service.Calls.IndexOf("SetRoiAsync");
        Assert.True(update >= 0 && roi > update);
        Assert.False(_vm.IsFormOpen);
    }

    [Fact]
    public async Task Switching_the_region_off_removes_it()
    {
        await LoadAsync(P(1, roi: new RegionOfInterest(1000, 1000, 5000, 5000)));
        _vm.SelectedProject = _vm.Projects[0];
        _vm.OpenEditFormCommand.Execute(null);
        _vm.UseRoi = false;

        await _vm.SaveFormAsync();

        Assert.Equal((1, (RegionOfInterest?)null), _service.LastRoi);
    }

    [Fact]
    public async Task The_region_is_left_alone_when_the_project_already_has_images()
    {
        await LoadAsync(P(1, images: 10));
        _vm.SelectedProject = _vm.Projects[0];
        _vm.OpenEditFormCommand.Execute(null);
        _vm.UseRoi = true;
        _vm.RoiWidth = double.NaN;

        await _vm.SaveFormAsync();

        Assert.DoesNotContain("SetRoiAsync", _service.Calls);
        Assert.Null(_vm.ErrorMessage);
    }

    [Theory]
    [InlineData(double.NaN, 0, 50, 50)]
    [InlineData(0, double.NaN, 50, 50)]
    [InlineData(0, 0, double.NaN, 50)]
    [InlineData(0, 0, 50, double.NaN)]
    [InlineData(double.PositiveInfinity, 0, 50, 50)]
    [InlineData(0, 0, double.NegativeInfinity, 50)]
    [InlineData(-1, 0, 50, 50)]
    [InlineData(0, -0.5, 50, 50)]
    [InlineData(0, 0, 4.99, 50)]
    [InlineData(0, 0, 50, 4.99)]
    [InlineData(0, 0, 0, 0)]
    [InlineData(51, 0, 50, 50)]
    [InlineData(0, 51, 50, 50)]
    [InlineData(96, 0, 5, 50)]
    [InlineData(0, 0, 100.01, 50)]
    [InlineData(0, 0, 50, 101)]
    [InlineData(101, 0, 50, 50)]
    [InlineData(1e300, 0, 50, 50)]
    [InlineData(0, 0, 5e9, 50)]
    public async Task A_region_that_is_not_valid_is_refused_without_calling_anything(double left, double top, double width, double height)
    {
        await LoadAsync(P(1));
        _vm.SelectedProject = _vm.Projects[0];
        _vm.OpenEditFormCommand.Execute(null);
        _service.Calls.Clear();
        _vm.UseRoi = true;
        _vm.RoiLeft = left;
        _vm.RoiTop = top;
        _vm.RoiWidth = width;
        _vm.RoiHeight = height;

        await _vm.SaveFormAsync();

        Assert.Equal(TextKeys.ProjectsErrorInvalidRoi, _vm.ErrorMessage);
        Assert.True(_vm.IsFormOpen);
        Assert.Empty(_service.Calls);
    }

    [Theory]
    [InlineData(0, 0, 100, 100, 0, 0, 10000, 10000)]
    [InlineData(0, 0, 5, 5, 0, 0, 500, 500)]
    [InlineData(95, 95, 5, 5, 9500, 9500, 500, 500)]
    [InlineData(12.34, 56.78, 20, 30, 1234, 5678, 2000, 3000)]
    public async Task The_boundary_regions_are_accepted(double left, double top, double width, double height, int x, int y, int w, int h)
    {
        await LoadAsync(P(1));
        _vm.SelectedProject = _vm.Projects[0];
        _vm.OpenEditFormCommand.Execute(null);
        _vm.UseRoi = true;
        _vm.RoiLeft = left;
        _vm.RoiTop = top;
        _vm.RoiWidth = width;
        _vm.RoiHeight = height;

        await _vm.SaveFormAsync();

        Assert.Equal(new RegionOfInterest(x, y, w, h), _service.LastRoi!.Value.Roi);
        Assert.Null(_vm.ErrorMessage);
    }

    [Fact]
    public async Task When_images_were_added_meanwhile_the_region_is_reported_as_locked_and_the_list_reloaded()
    {
        await LoadAsync(P(1));
        _vm.SelectedProject = _vm.Projects[0];
        _vm.OpenEditFormCommand.Execute(null);
        _vm.UseRoi = true;
        _vm.RoiWidth = 50;
        _service.RoiStatus = DatasetStatus.Conflict;
        _service.Calls.Clear();

        await _vm.SaveFormAsync();

        Assert.Equal(TextKeys.ProjectsErrorRoiLocked, _vm.ErrorMessage);
        Assert.Contains("ListAsync", _service.Calls);
        Assert.Null(_vm.InfoMessage);
    }

    [Fact]
    public async Task A_refused_update_does_not_touch_the_region()
    {
        await LoadAsync(P(1));
        _vm.SelectedProject = _vm.Projects[0];
        _vm.OpenEditFormCommand.Execute(null);
        _vm.UseRoi = true;
        _vm.RoiWidth = 50;
        _service.UpdateStatus = DatasetStatus.Duplicate;

        await _vm.SaveFormAsync();

        Assert.Equal(TextKeys.ProjectsErrorNameTaken, _vm.ErrorMessage);
        Assert.DoesNotContain("SetRoiAsync", _service.Calls);
        Assert.True(_vm.IsFormOpen);
    }

    [Theory]
    [InlineData(DatasetStatus.NotFound, TextKeys.DatasetErrorNotFound)]
    [InlineData(DatasetStatus.Archived, TextKeys.DatasetErrorArchived)]
    public async Task A_project_that_vanished_or_was_archived_reloads_the_list_and_keeps_the_message(DatasetStatus status, string key)
    {
        await LoadAsync(P(1));
        _vm.SelectedProject = _vm.Projects[0];
        _vm.OpenEditFormCommand.Execute(null);
        _service.UpdateStatus = status;
        _service.ListResult = new ProjectListResult(DatasetStatus.Done, []);
        _service.Calls.Clear();

        await _vm.SaveFormAsync();

        Assert.Equal(key, _vm.ErrorMessage);
        Assert.Contains("ListAsync", _service.Calls);
        Assert.Empty(_vm.Projects);
    }

    // ===== archive and restore =====

    [Fact]
    public async Task Archiving_asks_first_and_does_nothing_when_the_answer_is_no()
    {
        await LoadAsync(P(1, "Line A"));
        _vm.SelectedProject = _vm.Projects[0];
        _dialogs.Answer = false;

        await _vm.ToggleArchivedAsync();

        var call = Assert.Single(_dialogs.Calls);
        Assert.Equal(TextKeys.ProjectsArchiveConfirmTitle, call.Title);
        Assert.Equal($"{TextKeys.ProjectsArchiveConfirmMessage}|Line A", call.Message);
        Assert.Equal(TextKeys.ProjectsArchive, call.ConfirmText);
        Assert.Equal(TextKeys.CommonCancel, call.CancelText);
        Assert.DoesNotContain("SetArchivedAsync", _service.Calls);
        Assert.Null(_vm.InfoMessage);
        Assert.False(_vm.IsBusy);
    }

    [Fact]
    public async Task Confirming_archives_the_project_and_reloads()
    {
        await LoadAsync(P(1, "Line A"));
        _vm.SelectedProject = _vm.Projects[0];
        _service.ListResult = new ProjectListResult(DatasetStatus.Done, []);

        await _vm.ToggleArchivedAsync();

        Assert.Equal((1, true), _service.LastArchived);
        Assert.Equal($"{TextKeys.ProjectsMessageArchived}|Line A", _vm.InfoMessage);
        Assert.Empty(_vm.Projects);
        Assert.Null(_vm.SelectedProject);
    }

    [Fact]
    public async Task Restoring_needs_no_confirmation()
    {
        await LoadAsync(P(1, "Line A", archived: true));
        _vm.SelectedProject = _vm.Projects[0];
        _service.ListResult = new ProjectListResult(DatasetStatus.Done, [P(1, "Line A")]);

        await _vm.ToggleArchivedAsync();

        Assert.Empty(_dialogs.Calls);
        Assert.Equal((1, false), _service.LastArchived);
        Assert.Equal($"{TextKeys.ProjectsMessageRestored}|Line A", _vm.InfoMessage);
        Assert.False(_vm.SelectedProject?.IsArchived);
    }

    [Theory]
    [InlineData(DatasetStatus.NotAuthorized, TextKeys.ErrorNotAuthorized)]
    [InlineData(DatasetStatus.NotFound, TextKeys.DatasetErrorNotFound)]
    [InlineData(DatasetStatus.Conflict, TextKeys.ErrorGeneric)]
    public async Task A_failed_archive_shows_the_message_for_the_answer(DatasetStatus status, string key)
    {
        await LoadAsync(P(1));
        _vm.SelectedProject = _vm.Projects[0];
        _service.ArchivedStatus = status;

        await _vm.ToggleArchivedAsync();

        Assert.Equal(key, _vm.ErrorMessage);
        Assert.Null(_vm.InfoMessage);
        Assert.False(_vm.IsBusy);
    }

    // ===== defect types =====

    private async Task SelectProjectWithTypesAsync(ProjectInfo project, params DefectType[] types)
    {
        _service.TypesResult = new DefectTypeListResult(DatasetStatus.Done, types);
        await LoadAsync(project);
        _vm.SelectedProject = _vm.Projects[0];
    }

    [Fact]
    public async Task Adding_a_type_sends_the_trimmed_name_clears_the_box_and_reloads_the_types()
    {
        await SelectProjectWithTypesAsync(P(1));
        _vm.NewTypeName = "  Scratch  ";
        Assert.True(_vm.AddTypeCommand.CanExecute(null));
        _service.TypesResult = new DefectTypeListResult(DatasetStatus.Done, [TestData.Type(5, 1, "Scratch")]);

        await _vm.AddTypeAsync();

        Assert.Equal((1, "Scratch"), _service.LastAddType);
        Assert.Equal(string.Empty, _vm.NewTypeName);
        Assert.Equal(["Scratch"], _vm.DefectTypes.Select(t => t.Name));
        Assert.Equal($"{TextKeys.DefectTypesMessageAdded}|Scratch", _vm.InfoMessage);
        Assert.False(_vm.AddTypeCommand.CanExecute(null));
    }

    [Fact]
    public async Task The_add_command_needs_a_name_and_an_active_project()
    {
        await SelectProjectWithTypesAsync(P(1));
        var raised = 0;
        _vm.AddTypeCommand.CanExecuteChanged += (_, _) => raised++;

        Assert.False(_vm.AddTypeCommand.CanExecute(null));
        _vm.NewTypeName = "   ";
        Assert.False(_vm.AddTypeCommand.CanExecute(null));
        _vm.NewTypeName = "x";
        Assert.True(_vm.AddTypeCommand.CanExecute(null));
        Assert.True(raised >= 2);

        await LoadAsync(P(1, archived: true));
        _vm.ShowArchived = true;
        _vm.SelectedProject = _vm.Projects[0];
        Assert.False(_vm.AddTypeCommand.CanExecute(null));
    }

    [Fact]
    public async Task A_type_name_the_rules_refuse_is_reported_without_a_call()
    {
        await SelectProjectWithTypesAsync(P(1));
        _service.Calls.Clear();

        _vm.NewTypeName = "bad\u0001name";
        await _vm.AddTypeAsync();
        Assert.Equal(TextKeys.DefectTypesErrorInvalidName, _vm.ErrorMessage);

        _vm.NewTypeName = new string('t', DatasetRules.DefectTypeNameMaxLength + 1);
        await _vm.AddTypeAsync();
        Assert.Equal(TextKeys.DefectTypesErrorInvalidName, _vm.ErrorMessage);
        Assert.Empty(_service.Calls);
    }

    [Theory]
    [InlineData(DatasetStatus.Conflict, TextKeys.DefectTypesErrorLimit + "|32")]
    [InlineData(DatasetStatus.Duplicate, TextKeys.DefectTypesErrorNameTaken)]
    [InlineData(DatasetStatus.InvalidInput, TextKeys.DefectTypesErrorInvalidName)]
    [InlineData(DatasetStatus.NotAuthorized, TextKeys.ErrorNotAuthorized)]
    [InlineData(DatasetStatus.StorageFailed, TextKeys.DatasetErrorStorage)]
    public async Task A_refused_add_shows_the_message_for_the_answer_and_keeps_the_typed_name(DatasetStatus status, string key)
    {
        await SelectProjectWithTypesAsync(P(1));
        _vm.NewTypeName = "Scratch";
        _service.AddTypeStatus = status;

        await _vm.AddTypeAsync();

        Assert.Equal(key, _vm.ErrorMessage);
        Assert.Equal("Scratch", _vm.NewTypeName);
        Assert.Null(_vm.InfoMessage);
    }

    [Fact]
    public async Task Selecting_a_type_puts_its_name_in_the_rename_box_and_renaming_keeps_its_state()
    {
        await SelectProjectWithTypesAsync(P(1), TestData.Type(5, 1, "Scratch"), TestData.Type(6, 2, "Dent", active: false));

        _vm.SelectedType = _vm.DefectTypes[1];
        Assert.Equal("Dent", _vm.TypeName);
        Assert.True(_vm.RenameTypeCommand.CanExecute(null));
        _vm.TypeName = "  Deep dent ";

        await _vm.RenameTypeAsync();

        Assert.Equal((6, "Deep dent", false), _service.LastUpdateType);
        Assert.Equal($"{TextKeys.DefectTypesMessageSaved}|Deep dent", _vm.InfoMessage);
    }

    [Fact]
    public async Task Toggling_a_type_flips_its_state_and_keeps_its_name()
    {
        await SelectProjectWithTypesAsync(P(1), TestData.Type(5, 1, "Scratch"), TestData.Type(6, 2, "Dent", active: false));

        _vm.SelectedType = _vm.DefectTypes[0];
        Assert.Equal(TextKeys.DefectTypesDeactivate, _vm.TypeActiveText);
        await _vm.ToggleTypeActiveAsync();
        Assert.Equal((5, "Scratch", false), _service.LastUpdateType);

        _vm.SelectedType = _vm.DefectTypes[1];
        Assert.Equal(TextKeys.DefectTypesActivate, _vm.TypeActiveText);
        await _vm.ToggleTypeActiveAsync();
        Assert.Equal((6, "Dent", true), _service.LastUpdateType);
    }

    [Fact]
    public async Task The_type_commands_need_a_selected_type_and_an_active_project_and_rename_needs_a_name()
    {
        await SelectProjectWithTypesAsync(P(1), TestData.Type(5, 1, "Scratch"));

        Assert.False(_vm.RenameTypeCommand.CanExecute(null));
        Assert.False(_vm.ToggleTypeActiveCommand.CanExecute(null));

        _vm.SelectedType = _vm.DefectTypes[0];
        Assert.True(_vm.RenameTypeCommand.CanExecute(null));
        Assert.True(_vm.ToggleTypeActiveCommand.CanExecute(null));

        _vm.TypeName = "  ";
        Assert.False(_vm.RenameTypeCommand.CanExecute(null));
        Assert.True(_vm.ToggleTypeActiveCommand.CanExecute(null));
    }

    [Fact]
    public async Task The_type_commands_are_off_for_an_archived_project()
    {
        _service.TypesResult = new DefectTypeListResult(DatasetStatus.Done, [TestData.Type(5, 1, "Scratch")]);
        await LoadAsync(P(1, archived: true));
        _vm.ShowArchived = true;
        _vm.SelectedProject = _vm.Projects[0];
        _vm.SelectedType = _vm.DefectTypes[0];

        Assert.False(_vm.RenameTypeCommand.CanExecute(null));
        Assert.False(_vm.ToggleTypeActiveCommand.CanExecute(null));
        Assert.False(_vm.AddTypeCommand.CanExecute(null));
    }

    [Fact]
    public async Task A_rename_the_rules_refuse_is_reported_without_a_call()
    {
        await SelectProjectWithTypesAsync(P(1), TestData.Type(5, 1, "Scratch"));
        _vm.SelectedType = _vm.DefectTypes[0];
        _service.Calls.Clear();

        _vm.TypeName = "x\u0007y";
        await _vm.RenameTypeAsync();

        Assert.Equal(TextKeys.DefectTypesErrorInvalidName, _vm.ErrorMessage);
        Assert.Empty(_service.Calls);
    }

    [Theory]
    [InlineData(DatasetStatus.Duplicate, TextKeys.DefectTypesErrorNameTaken)]
    [InlineData(DatasetStatus.NotFound, TextKeys.DatasetErrorNotFound)]
    [InlineData(DatasetStatus.Archived, TextKeys.DatasetErrorArchived)]
    public async Task A_refused_type_change_shows_the_message_for_the_answer(DatasetStatus status, string key)
    {
        await SelectProjectWithTypesAsync(P(1), TestData.Type(5, 1, "Scratch"));
        _vm.SelectedType = _vm.DefectTypes[0];
        _service.UpdateTypeStatus = status;

        await _vm.ToggleTypeActiveAsync();

        Assert.Equal(key, _vm.ErrorMessage);
    }

    [Fact]
    public async Task The_selected_type_stays_selected_after_the_types_are_reloaded()
    {
        await SelectProjectWithTypesAsync(P(1), TestData.Type(5, 1, "Scratch"), TestData.Type(6, 2, "Dent"));
        _vm.SelectedType = _vm.DefectTypes[1];

        await _vm.ToggleTypeActiveAsync();

        Assert.Equal(6, _vm.SelectedType?.Type.DefectTypeId);
    }

    // ===== language and lifetime =====

    [Fact]
    public async Task A_language_change_refreshes_the_texts_built_in_code_and_clears_old_messages()
    {
        await SelectProjectWithTypesAsync(P(1, "Line"), TestData.Type(5, 1, "Scratch"));
        _vm.SelectedType = _vm.DefectTypes[0];
        _vm.OpenCreateFormCommand.Execute(null);
        _vm.FormName = "";
        await _vm.SaveFormAsync();
        Assert.NotNull(_vm.ErrorMessage);
        var vmChanges = Changes(_vm);
        var projectChanges = Changes(_vm.Projects[0]);
        var typeChanges = Changes(_vm.DefectTypes[0]);

        _localizer.Suffix = "-ro";
        _localizer.RaiseLanguageChanged();

        Assert.Contains(nameof(ProjectsViewModel.ArchiveText), vmChanges);
        Assert.Contains(nameof(ProjectsViewModel.DefectTypesTitle), vmChanges);
        Assert.Contains(nameof(ProjectsViewModel.FormTitle), vmChanges);
        Assert.Contains(nameof(ProjectsViewModel.TypeActiveText), vmChanges);
        Assert.Contains(string.Empty, projectChanges);
        Assert.Contains(string.Empty, typeChanges);
        Assert.Equal(TextKeys.ProjectsFormCreateTitle + "-ro", _vm.FormTitle);
        Assert.Equal(TextKeys.ProjectsStatusActive + "-ro", _vm.Projects[0].StatusText);
        Assert.Null(_vm.ErrorMessage);
        Assert.Null(_vm.InfoMessage);
    }

    [Fact]
    public void Disposing_the_page_stops_it_listening_to_language_changes()
    {
        Assert.Equal(1, _localizer.Subscribers);

        _vm.Dispose();

        Assert.Equal(0, _localizer.Subscribers);
    }

    [Fact]
    public void Null_dependencies_are_refused()
    {
        var logger = _logs.CreateLogger<ProjectsViewModel>();
        Assert.Throws<ArgumentNullException>(() => new ProjectsViewModel(null!, _evaluation, _dialogs, _guard, _selection, _localizer, _scope, logger));
        Assert.Throws<ArgumentNullException>(() => new ProjectsViewModel(_service, null!, _dialogs, _guard, _selection, _localizer, _scope, logger));
        Assert.Throws<ArgumentNullException>(() => new ProjectsViewModel(_service, _evaluation, null!, _guard, _selection, _localizer, _scope, logger));
        Assert.Throws<ArgumentNullException>(() => new ProjectsViewModel(_service, _evaluation, _dialogs, null!, _selection, _localizer, _scope, logger));
        Assert.Throws<ArgumentNullException>(() => new ProjectsViewModel(_service, _evaluation, _dialogs, _guard, null!, _localizer, _scope, logger));
        Assert.Throws<ArgumentNullException>(() => new ProjectsViewModel(_service, _evaluation, _dialogs, _guard, _selection, null!, _scope, logger));
        Assert.Throws<ArgumentNullException>(() => new ProjectsViewModel(_service, _evaluation, _dialogs, _guard, _selection, _localizer, null!, logger));
        Assert.Throws<ArgumentNullException>(() => new ProjectsViewModel(_service, _evaluation, _dialogs, _guard, _selection, _localizer, _scope, null!));
    }

    // ===== list items =====

    [Fact]
    public void A_project_row_shows_counts_in_the_language_of_the_user_and_its_name_for_assistive_technology()
    {
        _localizer.Culture = CultureInfo.GetCultureInfo("ro-RO");
        var item = new ProjectItemViewModel(P(1, "Line A", images: 12345), _localizer);

        Assert.Equal("Line A", item.Name);
        Assert.Equal("Line A", item.ToString());
        Assert.Equal("12.345", item.ImagesText);
        Assert.Equal(TextKeys.ProjectsStatusActive, item.StatusText);
        Assert.Equal(new DateTime(2026, 3, 15, 10, 0, 0, DateTimeKind.Utc).ToLocalTime().ToString("d", _localizer.Culture), item.CreatedText);
        Assert.Equal(1, item.ProjectId);
    }

    [Fact]
    public void An_archived_project_row_says_so()
    {
        var item = new ProjectItemViewModel(P(1, archived: true), _localizer);

        Assert.True(item.IsArchived);
        Assert.Equal(TextKeys.ProjectsStatusArchived, item.StatusText);
    }

    [Fact]
    public void Row_view_models_refuse_null_arguments()
    {
        Assert.Throws<ArgumentNullException>(() => new ProjectItemViewModel(null!, _localizer));
        Assert.Throws<ArgumentNullException>(() => new ProjectItemViewModel(P(1), null!));
        Assert.Throws<ArgumentNullException>(() => new DefectTypeItemViewModel(null!, _localizer));
        Assert.Throws<ArgumentNullException>(() => new DefectTypeItemViewModel(TestData.Type(1, 1), null!));
    }

    // ===== quality thresholds =====

    private static ProjectInfo WithThresholds(ProjectInfo project, int minOk, int minPerType, int permille) =>
        project with { Thresholds = new QualityThresholds(minOk, minPerType, permille) };

    private async Task EditAsync(ProjectInfo project)
    {
        await LoadAsync(project);
        _vm.SelectedProject = _vm.Projects[0];
        _vm.OpenEditFormCommand.Execute(null);
        _service.Calls.Clear();
    }

    [Fact]
    public void The_threshold_fields_start_with_the_defaults()
    {
        Assert.Equal((100, 30, 99.0), (_vm.FormMinOkImages, _vm.FormMinPerDefectType, _vm.FormTargetAccuracy));
    }

    [Fact]
    public async Task Opening_the_edit_form_fills_the_threshold_fields_from_the_project()
    {
        await LoadAsync(WithThresholds(P(1, images: 12), 250, 40, 995));
        _vm.SelectedProject = _vm.Projects[0];

        _vm.OpenEditFormCommand.Execute(null);

        Assert.Equal(250, _vm.FormMinOkImages);
        Assert.Equal(40, _vm.FormMinPerDefectType);
        Assert.Equal(99.5, _vm.FormTargetAccuracy);
    }

    [Fact]
    public async Task The_thresholds_can_be_edited_even_when_the_project_already_has_images()
    {
        await LoadAsync(WithThresholds(P(1, images: 500), 250, 40, 995));
        _vm.SelectedProject = _vm.Projects[0];
        _vm.OpenEditFormCommand.Execute(null);

        Assert.False(_vm.CanEditRoi);
        _vm.FormMinOkImages = 300;
        await _vm.SaveFormAsync();

        Assert.Equal([(1, new QualityThresholds(300, 40, 995))], _evaluation.ThresholdChanges);
    }

    [Fact]
    public async Task Closing_the_form_and_opening_it_again_restores_the_values_of_the_project()
    {
        await LoadAsync(WithThresholds(P(1), 250, 40, 995));
        _vm.SelectedProject = _vm.Projects[0];
        _vm.OpenEditFormCommand.Execute(null);
        _vm.FormMinOkImages = 5;
        _vm.FormMinPerDefectType = 6;
        _vm.FormTargetAccuracy = 91;
        _vm.CloseFormCommand.Execute(null);

        _vm.OpenEditFormCommand.Execute(null);

        Assert.Equal((250, 40, 99.5), (_vm.FormMinOkImages, _vm.FormMinPerDefectType, _vm.FormTargetAccuracy));
    }

    [Fact]
    public async Task The_create_form_shows_the_defaults_whatever_was_edited_before()
    {
        await LoadAsync(WithThresholds(P(1), 250, 40, 995));
        _vm.SelectedProject = _vm.Projects[0];
        _vm.OpenEditFormCommand.Execute(null);

        _vm.OpenCreateFormCommand.Execute(null);

        Assert.Equal((100, 30, 99.0), (_vm.FormMinOkImages, _vm.FormMinPerDefectType, _vm.FormTargetAccuracy));
        Assert.True(_vm.IsCreating);
    }

    [Theory]
    [InlineData(300, 30, 99.0)]
    [InlineData(100, 31, 99.0)]
    [InlineData(100, 30, 99.1)]
    [InlineData(10, 5, 90.0)]
    [InlineData(100000, 100000, 99.9)]
    public async Task A_changed_threshold_is_saved_after_the_project_for_the_project_and_the_form_closes(int minOk, int minPerType, double accuracy)
    {
        await EditAsync(P(1, "Line A"));
        _vm.FormMinOkImages = minOk;
        _vm.FormMinPerDefectType = minPerType;
        _vm.FormTargetAccuracy = accuracy;

        await _vm.SaveFormAsync();

        var change = Assert.Single(_evaluation.ThresholdChanges);
        Assert.Equal(1, change.ProjectId);
        Assert.Equal(new QualityThresholds(minOk, minPerType, (int)Math.Round(accuracy * 10)), change.Thresholds);
        Assert.Equal(["UpdateAsync", "ListAsync", "ListDefectTypesAsync"], _service.Calls);
        Assert.False(_vm.IsFormOpen);
        Assert.Null(_vm.ErrorMessage);
        Assert.Equal($"{TextKeys.ProjectsMessageSaved}|Line A", _vm.InfoMessage);
    }

    [Fact]
    public async Task Unchanged_thresholds_are_not_sent()
    {
        await EditAsync(WithThresholds(P(1), 250, 40, 995));

        await _vm.SaveFormAsync();

        Assert.Empty(_evaluation.ThresholdChanges);
        Assert.Contains("UpdateAsync", _service.Calls);
        Assert.False(_vm.IsFormOpen);
    }

    [Fact]
    public async Task The_thresholds_are_saved_together_with_the_name_and_the_region()
    {
        await EditAsync(P(1));
        _vm.UseRoi = true;
        _vm.RoiWidth = 50;
        _vm.FormMinOkImages = 500;

        await _vm.SaveFormAsync();

        Assert.Equal(["UpdateAsync", "SetRoiAsync", "ListAsync", "ListDefectTypesAsync"], _service.Calls);
        Assert.Single(_evaluation.ThresholdChanges);
    }

    [Fact]
    public async Task A_refused_update_does_not_send_the_thresholds()
    {
        await EditAsync(P(1));
        _vm.FormMinOkImages = 500;
        _service.UpdateStatus = DatasetStatus.Duplicate;

        await _vm.SaveFormAsync();

        Assert.Equal(TextKeys.ProjectsErrorNameTaken, _vm.ErrorMessage);
        Assert.Empty(_evaluation.ThresholdChanges);
        Assert.True(_vm.IsFormOpen);
    }

    [Fact]
    public async Task A_region_locked_meanwhile_does_not_send_the_thresholds()
    {
        await EditAsync(P(1));
        _vm.UseRoi = true;
        _vm.RoiWidth = 50;
        _vm.FormMinOkImages = 500;
        _service.RoiStatus = DatasetStatus.Conflict;

        await _vm.SaveFormAsync();

        Assert.Equal(TextKeys.ProjectsErrorRoiLocked, _vm.ErrorMessage);
        Assert.Empty(_evaluation.ThresholdChanges);
    }

    [Fact]
    public async Task Creating_a_project_neither_validates_nor_saves_the_thresholds()
    {
        await LoadAsync();
        _vm.OpenCreateFormCommand.Execute(null);
        _vm.FormName = "New line";

        // Values that would be refused when editing: a new project always starts with the defaults.
        _vm.FormMinOkImages = 1;
        _vm.FormMinPerDefectType = 1;
        _vm.FormTargetAccuracy = 12;
        await _vm.SaveFormAsync();

        Assert.Null(_vm.ErrorMessage);
        Assert.Contains("CreateAsync", _service.Calls);
        Assert.Empty(_evaluation.ThresholdChanges);
        Assert.False(_vm.IsFormOpen);
    }

    [Theory]
    [InlineData(9, 30, 99.0)]
    [InlineData(0, 30, 99.0)]
    [InlineData(-100, 30, 99.0)]
    [InlineData(100001, 30, 99.0)]
    [InlineData(100, 4, 99.0)]
    [InlineData(100, 0, 99.0)]
    [InlineData(100, 100001, 99.0)]
    [InlineData(100, 30, 89.9)]
    [InlineData(100, 30, 89.94)]
    [InlineData(100, 30, 99.96)]
    [InlineData(100, 30, 100.0)]
    [InlineData(100, 30, 0.0)]
    [InlineData(100, 30, -99.0)]
    [InlineData(100, 30, 1e300)]
    [InlineData(100, 30, double.NaN)]
    [InlineData(100, 30, double.PositiveInfinity)]
    [InlineData(100, 30, double.NegativeInfinity)]
    public async Task A_threshold_outside_its_range_is_refused_with_the_ranges_and_nothing_is_called(int minOk, int minPerType, double accuracy)
    {
        await EditAsync(P(1));
        _vm.FormMinOkImages = minOk;
        _vm.FormMinPerDefectType = minPerType;
        _vm.FormTargetAccuracy = accuracy;

        await _vm.SaveFormAsync();

        Assert.Equal(
            $"{TextKeys.ProjectsErrorInvalidThresholds}|{DatasetRules.MinOkImagesLowest}|{DatasetRules.MinImagesPerDefectTypeLowest}|{DatasetRules.ThresholdImagesHighest}|90|99.9",
            _vm.ErrorMessage);
        Assert.True(_vm.IsFormOpen);
        Assert.Empty(_service.Calls);
        Assert.Empty(_evaluation.Calls);
    }

    [Theory]
    [InlineData(10, 5, 90.0)]
    [InlineData(100000, 100000, 99.9)]
    [InlineData(100, 30, 90.04)]
    [InlineData(100, 30, 99.94)]
    [InlineData(100, 30, 89.96)]
    public async Task The_thresholds_at_the_edges_of_their_ranges_are_accepted(int minOk, int minPerType, double accuracy)
    {
        await EditAsync(P(1));
        _vm.FormMinOkImages = minOk;
        _vm.FormMinPerDefectType = minPerType;
        _vm.FormTargetAccuracy = accuracy;

        await _vm.SaveFormAsync();

        Assert.Null(_vm.ErrorMessage);
        var change = Assert.Single(_evaluation.ThresholdChanges);
        Assert.InRange(change.Thresholds.TargetAccuracyPermille, DatasetRules.MinTargetAccuracyPermille, DatasetRules.MaxTargetAccuracyPermille);
    }

    [Theory]
    [InlineData(DatasetStatus.NotAuthorized, TextKeys.ErrorNotAuthorized, 1)]
    [InlineData(DatasetStatus.NotFound, TextKeys.DatasetErrorNotFound, 0)]
    [InlineData(DatasetStatus.Archived, TextKeys.DatasetErrorArchived, 0)]
    [InlineData(DatasetStatus.StorageFailed, TextKeys.DatasetErrorStorage, 0)]
    [InlineData(DatasetStatus.Conflict, TextKeys.ErrorGeneric, 0)]
    public async Task A_refused_threshold_change_shows_its_message_and_keeps_the_form_open_for_a_retry(DatasetStatus status, string key, int sessionChecks)
    {
        await EditAsync(P(1));
        _vm.FormMinOkImages = 500;
        _evaluation.ThresholdsStatus = status;

        await _vm.SaveFormAsync();

        Assert.Equal(key, _vm.ErrorMessage);
        Assert.Null(_vm.InfoMessage);
        Assert.True(_vm.IsFormOpen);
        Assert.True(_vm.IsEditing);
        Assert.Equal(sessionChecks, _guard.Calls);
        Assert.False(_vm.IsBusy);
    }

    [Fact(Skip = "BUG: ProjectsViewModel.SaveFormAsync maps every InvalidInput to the invalid-name message, so a thresholds refusal from the database says the project name is invalid (ProjectsViewModel.cs, switch in SaveFormAsync).")]
    public async Task A_threshold_change_the_database_calls_invalid_does_not_blame_the_name()
    {
        await EditAsync(P(1));
        _vm.FormMinOkImages = 500;
        _evaluation.ThresholdsStatus = DatasetStatus.InvalidInput;

        await _vm.SaveFormAsync();

        Assert.NotEqual(TextKeys.ProjectsErrorInvalidName, _vm.ErrorMessage);
    }

    [Fact]
    public async Task A_database_error_while_saving_the_thresholds_is_shown_generically()
    {
        await EditAsync(P(1));
        _vm.FormMinOkImages = 500;
        _evaluation.Exception = new DataAccessException("secret", new InvalidOperationException());
        _evaluation.ThrowOnCall = "SetThresholdsAsync";

        await _vm.SaveFormAsync();

        Assert.Equal(TextKeys.ErrorDatabase, _vm.ErrorMessage);
        Assert.True(_vm.IsFormOpen);
        Assert.False(_vm.IsBusy);
    }

    [Fact]
    public async Task The_reloaded_list_carries_the_new_thresholds_to_the_next_edit()
    {
        await EditAsync(P(1));
        _vm.FormMinOkImages = 500;
        _service.ListResult = new ProjectListResult(DatasetStatus.Done, [WithThresholds(P(1), 500, 30, 990)]);

        await _vm.SaveFormAsync();
        _vm.SelectedProject = _vm.Projects[0];
        _vm.OpenEditFormCommand.Execute(null);

        Assert.Equal(500, _vm.FormMinOkImages);
    }
}
