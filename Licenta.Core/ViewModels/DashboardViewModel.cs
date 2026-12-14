using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Licenta.Core.Auth;
using Licenta.Core.Data;
using Licenta.Core.Dataset;
using Licenta.Core.Inspection;
using Licenta.Core.Logging;
using Licenta.Core.Ui;
using Microsoft.Extensions.Logging;

namespace Licenta.Core.ViewModels;

/// <summary>A project on the start page: its name, whether it has a trained model, and where it can be opened.</summary>
public sealed partial class HomeProjectItemViewModel : ObservableObject
{
    private readonly ILocalizer _localizer;

    public HomeProjectItemViewModel(InspectionProject project, ILocalizer localizer)
    {
        Project = project ?? throw new ArgumentNullException(nameof(project));
        _localizer = localizer ?? throw new ArgumentNullException(nameof(localizer));
    }

    public InspectionProject Project { get; }

    public int ProjectId => Project.ProjectId;

    public string Name => Project.Name;

    public bool HasModel => Project.HasChampion;

    public string ModelText => Project.ChampionVersion is { } version
        ? _localizer.Format(TextKeys.HomeProjectModel, version)
        : _localizer[TextKeys.HomeProjectNoModel];

    internal void RefreshTexts() => OnPropertyChanged(nameof(ModelText));
}

/// <summary>
/// The start page (2026-12-14, it showed the ML environment before; that is now in Settings):
/// the projects the signed-in user can work with, read with the same call as the Inspection
/// page, so the database decides which ones. "Inspect" opens the Inspection page on a project;
/// an administrator can also open the Training page on it.
/// </summary>
public sealed partial class DashboardViewModel : DatasetPageViewModel
{
    private readonly IInspectionService _inspections;
    private readonly IShellCommands _shell;
    private readonly ProjectSelection _selection;
    private readonly string _username;

    public DashboardViewModel(
        IInspectionService inspections,
        ISessionContext session,
        IShellCommands shell,
        ProjectSelection selection,
        ISessionGuard guard,
        ILocalizer localizer,
        ViewScope scope,
        ILogger<DashboardViewModel> logger)
        : base(localizer, guard, scope, logger)
    {
        ArgumentNullException.ThrowIfNull(session);
        _inspections = inspections ?? throw new ArgumentNullException(nameof(inspections));
        _shell = shell ?? throw new ArgumentNullException(nameof(shell));
        _selection = selection ?? throw new ArgumentNullException(nameof(selection));
        _username = session.CurrentUser?.Username ?? string.Empty;
        IsAdmin = session.IsInRole(Role.Admin);
    }

    public override AppPage Page => AppPage.Dashboard;

    public string WelcomeText => Localizer.Format(TextKeys.DashboardWelcome, _username);

    /// <summary>An administrator also gets the Training button of each project.</summary>
    public bool IsAdmin { get; }

    public ObservableCollection<HomeProjectItemViewModel> Projects { get; } = [];

    /// <summary>False until the first list has arrived, and then while the list is empty.</summary>
    [ObservableProperty]
    public partial bool HasProjects { get; private set; }

    /// <summary>True once a list has arrived and it is empty.</summary>
    [ObservableProperty]
    public partial bool ShowsNoProjects { get; private set; }

    public override Task OnNavigatedToAsync() => RunAsync(nameof(OnNavigatedToAsync), LoadAsync);

    /// <summary>Opens the Inspection page on the project.</summary>
    [RelayCommand]
    public void Inspect(HomeProjectItemViewModel? project) => Open(project, AppPage.Inspection);

    /// <summary>Opens the Training page on the project (administrators).</summary>
    [RelayCommand]
    public void Train(HomeProjectItemViewModel? project) => Open(project, AppPage.Training);

    protected override void OnBusyChanged()
    {
    }

    protected override void OnUiLanguageChanged()
    {
        foreach (var project in Projects)
        {
            project.RefreshTexts();
        }

        OnPropertyChanged(nameof(WelcomeText));
    }

    private void Open(HomeProjectItemViewModel? project, AppPage page)
    {
        if (project is null || IsBusy)
        {
            return;
        }

        // The page opens on this project; it also becomes the last one worked with.
        _selection.ProjectId = project.ProjectId;
        _shell.OpenPage(page);
    }

    private async Task LoadAsync(CancellationToken token)
    {
        var list = await _inspections.ListProjectsAsync(token);
        if (list.Status != InspectionStatus.Done)
        {
            switch (list.Status)
            {
                case InspectionStatus.NotAuthorized:
                    await ShowCommonFailureAsync(DatasetStatus.NotAuthorized, token);
                    break;
                default:
                    Logger.UiUnexpectedStatus(nameof(LoadAsync), list.Status.ToString());
                    ErrorMessage = Localizer[TextKeys.ErrorGeneric];
                    break;
            }

            return;
        }

        Projects.Clear();
        foreach (var project in list.Projects)
        {
            Projects.Add(new HomeProjectItemViewModel(project, Localizer));
        }

        HasProjects = Projects.Count > 0;
        ShowsNoProjects = Projects.Count == 0;
    }
}
