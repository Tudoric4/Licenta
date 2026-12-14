using Licenta.Core.Auth;
using Licenta.Core.Inspection;
using Licenta.Core.Ui;
using Licenta.Core.ViewModels;
using Licenta.Tests.Fakes;

namespace Licenta.Tests.ViewModels;

/// <summary>The start page: the projects of the signed-in user and the buttons that open them.</summary>
public sealed class DashboardViewModelTests : IDisposable
{
    private readonly FakeInspectionService _inspections = new();
    private readonly FakeShellCommands _shell = new();
    private readonly ProjectSelection _selection = new();
    private readonly FakeSessionGuard _guard = new();
    private readonly FakeLocalizer _localizer = new();
    private readonly ViewScope _scope = new();
    private readonly ListLoggerProvider _logs = new();

    public DashboardViewModelTests()
    {
        _inspections.Projects.Add(new InspectionProject(1, Guid.NewGuid(), "Line A", null, 3, DateTime.UtcNow));
        _inspections.Projects.Add(new InspectionProject(2, Guid.NewGuid(), "New line", null, null, null));
    }

    public void Dispose()
    {
        _scope.Dispose();
        _logs.Dispose();
    }

    private DashboardViewModel Create(Role role = Role.Operator) =>
        new(_inspections, new FakeSessionContext(new AuthenticatedUser(3, "op.one", role)), _shell, _selection, _guard, _localizer, _scope, _logs.CreateLogger<DashboardViewModel>());

    [Fact]
    public async Task The_page_lists_the_projects_the_database_returns_with_their_model()
    {
        var vm = Create();

        Assert.False(vm.HasProjects);
        Assert.False(vm.ShowsNoProjects);
        await vm.OnNavigatedToAsync();

        Assert.Equal(AppPage.Dashboard, vm.Page);
        Assert.True(vm.HasProjects);
        Assert.False(vm.ShowsNoProjects);
        Assert.Equal(["Line A", "New line"], vm.Projects.Select(p => p.Name));
        Assert.True(vm.Projects[0].HasModel);
        Assert.StartsWith(TextKeys.HomeProjectModel, vm.Projects[0].ModelText, StringComparison.Ordinal);
        Assert.False(vm.Projects[1].HasModel);
        Assert.StartsWith(TextKeys.HomeProjectNoModel, vm.Projects[1].ModelText, StringComparison.Ordinal);
        Assert.Contains("op.one", vm.WelcomeText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_empty_list_says_so()
    {
        _inspections.Projects.Clear();
        var vm = Create();

        await vm.OnNavigatedToAsync();

        Assert.False(vm.HasProjects);
        Assert.True(vm.ShowsNoProjects);
    }

    [Fact]
    public async Task A_failing_list_shows_a_generic_error()
    {
        _inspections.ListStatus = InspectionStatus.ProjectUnavailable;
        var vm = Create();

        await vm.OnNavigatedToAsync();

        Assert.StartsWith(TextKeys.ErrorGeneric, vm.ErrorMessage, StringComparison.Ordinal);
        Assert.Empty(vm.Projects);
    }

    [Theory]
    [InlineData(Role.Operator, false)]
    [InlineData(Role.Admin, true)]
    public void Only_an_administrator_gets_the_training_button(Role role, bool expected)
    {
        Assert.Equal(expected, Create(role).IsAdmin);
    }

    [Fact]
    public async Task Inspect_selects_the_project_and_opens_the_inspection_page()
    {
        var vm = Create();
        await vm.OnNavigatedToAsync();

        vm.InspectCommand.Execute(vm.Projects[1]);

        Assert.Equal(2, _selection.ProjectId);
        Assert.Equal([AppPage.Inspection], _shell.Opened);
    }

    [Fact]
    public async Task Train_selects_the_project_and_opens_the_training_page()
    {
        var vm = Create(Role.Admin);
        await vm.OnNavigatedToAsync();

        vm.TrainCommand.Execute(vm.Projects[0]);

        Assert.Equal(1, _selection.ProjectId);
        Assert.Equal([AppPage.Training], _shell.Opened);
    }

    [Fact]
    public void No_project_opens_nothing()
    {
        var vm = Create();

        vm.InspectCommand.Execute(null);

        Assert.Null(_selection.ProjectId);
        Assert.Empty(_shell.Opened);
    }

    [Fact]
    public void The_constructor_refuses_missing_dependencies()
    {
        var session = new FakeSessionContext();
        var logger = _logs.CreateLogger<DashboardViewModel>();
        Assert.Throws<ArgumentNullException>(() => new DashboardViewModel(null!, session, _shell, _selection, _guard, _localizer, _scope, logger));
        Assert.Throws<ArgumentNullException>(() => new DashboardViewModel(_inspections, null!, _shell, _selection, _guard, _localizer, _scope, logger));
        Assert.Throws<ArgumentNullException>(() => new DashboardViewModel(_inspections, session, null!, _selection, _guard, _localizer, _scope, logger));
        Assert.Throws<ArgumentNullException>(() => new DashboardViewModel(_inspections, session, _shell, null!, _guard, _localizer, _scope, logger));
    }
}
