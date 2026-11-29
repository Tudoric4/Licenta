using Licenta.Core.Ml;
using Licenta.Core.Ui;

namespace Licenta.Core.ViewModels;

// The pages below are still empty: they exist so the navigation, the roles and the two
// languages can be checked end to end. Each later step fills in its own page.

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
public sealed class TrainingViewModel(ILocalizer localizer, IMlServerHost server) : PageViewModel(localizer)
{
    private readonly IMlServerHost _server = server ?? throw new ArgumentNullException(nameof(server));

    public override AppPage Page => AppPage.Training;

    /// <summary>
    /// Whoever opens this page is about to need the ML server: it starts in the background while
    /// the user chooses the settings, and stops again by itself if nothing is run.
    /// </summary>
    public override Task OnNavigatedToAsync()
    {
        _server.Prestart();
        return Task.CompletedTask;
    }
}

/// <summary>Inspection from a folder or a live camera (step 7).</summary>
public sealed class InspectionViewModel(ILocalizer localizer, IMlServerHost server) : PageViewModel(localizer)
{
    private readonly IMlServerHost _server = server ?? throw new ArgumentNullException(nameof(server));

    public override AppPage Page => AppPage.Inspection;

    /// <inheritdoc cref="TrainingViewModel.OnNavigatedToAsync"/>
    public override Task OnNavigatedToAsync()
    {
        _server.Prestart();
        return Task.CompletedTask;
    }
}

/// <summary>Inspection history and export (step 7).</summary>
public sealed class HistoryViewModel(ILocalizer localizer) : PageViewModel(localizer)
{
    public override AppPage Page => AppPage.History;
}
