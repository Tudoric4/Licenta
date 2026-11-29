using Licenta.Core.Auth;
using Licenta.Core.Ui;

namespace Licenta.Core.ViewModels;

// The pages below are empty in step 2: they exist so the navigation, the roles and the two
// languages can be checked end to end. Each later step fills in its own page.

/// <summary>Start page. From step 3 it also shows the state of the ML server and of the GPU.</summary>
public sealed class DashboardViewModel : PageViewModel
{
    private readonly string _username;

    public DashboardViewModel(ISessionContext session, ILocalizer localizer)
        : base(localizer)
    {
        ArgumentNullException.ThrowIfNull(session);
        _username = session.CurrentUser?.Username ?? string.Empty;
    }

    public override AppPage Page => AppPage.Dashboard;

    public string WelcomeText => Localizer.Format(TextKeys.DashboardWelcome, _username);

    protected override void OnUiLanguageChanged() => OnPropertyChanged(nameof(WelcomeText));
}

/// <summary>Projects, defect types and image import (step 4).</summary>
public sealed class ProjectsViewModel(ILocalizer localizer) : PageViewModel(localizer)
{
    public override AppPage Page => AppPage.Projects;
}

/// <summary>Dataset and its quality report (steps 4 and 5).</summary>
public sealed class DatasetViewModel(ILocalizer localizer) : PageViewModel(localizer)
{
    public override AppPage Page => AppPage.Dataset;
}

/// <summary>Training runs and model versions (step 6).</summary>
public sealed class TrainingViewModel(ILocalizer localizer) : PageViewModel(localizer)
{
    public override AppPage Page => AppPage.Training;
}

/// <summary>Inspection from a folder or a live camera (step 7).</summary>
public sealed class InspectionViewModel(ILocalizer localizer) : PageViewModel(localizer)
{
    public override AppPage Page => AppPage.Inspection;
}

/// <summary>Inspection history and export (step 7).</summary>
public sealed class HistoryViewModel(ILocalizer localizer) : PageViewModel(localizer)
{
    public override AppPage Page => AppPage.History;
}
