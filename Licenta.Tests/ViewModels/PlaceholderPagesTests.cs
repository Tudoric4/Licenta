using Licenta.Core.Ml;
using Licenta.Core.Ui;
using Licenta.Core.ViewModels;
using Licenta.Tests.Fakes;

namespace Licenta.Tests.ViewModels;

public sealed class PlaceholderPagesTests
{
    private readonly FakeLocalizer _localizer = new();
    private readonly FakeMlServerHost _server = new();

    [Fact]
    public void Constructing_the_training_page_does_nothing_to_the_server()
    {
        using var page = new TrainingViewModel(_localizer, _server);

        Assert.Equal(AppPage.Training, page.Page);
        Assert.Equal(0, _server.PrestartCalls);
        Assert.Equal(0, _server.AcquireCalls);
    }

    [Fact]
    public void Constructing_the_inspection_page_does_nothing_to_the_server()
    {
        using var page = new InspectionViewModel(_localizer, _server);

        Assert.Equal(AppPage.Inspection, page.Page);
        Assert.Equal(0, _server.PrestartCalls);
        Assert.Equal(0, _server.AcquireCalls);
    }

    [Fact]
    public async Task Opening_the_training_page_pre_starts_the_server_once_per_navigation_and_never_acquires()
    {
        using var page = new TrainingViewModel(_localizer, _server);

        await page.OnNavigatedToAsync();
        Assert.Equal(1, _server.PrestartCalls);

        await page.OnNavigatedToAsync();
        Assert.Equal(2, _server.PrestartCalls);

        Assert.Equal(0, _server.AcquireCalls);
        Assert.Equal(0, _server.ActiveLeases);
        Assert.Equal(MlServerState.Stopped, _server.Status.State);
    }

    [Fact]
    public async Task Opening_the_inspection_page_pre_starts_the_server_once_per_navigation_and_never_acquires()
    {
        using var page = new InspectionViewModel(_localizer, _server);

        await page.OnNavigatedToAsync();
        Assert.Equal(1, _server.PrestartCalls);

        await page.OnNavigatedToAsync();
        Assert.Equal(2, _server.PrestartCalls);

        Assert.Equal(0, _server.AcquireCalls);
        Assert.Equal(0, _server.ActiveLeases);
    }

    [Fact]
    public async Task Navigating_is_synchronous_work_that_completes_at_once()
    {
        using var training = new TrainingViewModel(_localizer, _server);
        using var inspection = new InspectionViewModel(_localizer, _server);

        Assert.True(training.OnNavigatedToAsync().IsCompletedSuccessfully);
        Assert.True(inspection.OnNavigatedToAsync().IsCompletedSuccessfully);
        await Task.WhenAll(training.OnNavigatedToAsync(), inspection.OnNavigatedToAsync());

        Assert.Equal(4, _server.PrestartCalls);
    }

    [Fact]
    public void A_null_server_is_rejected()
    {
        Assert.Throws<ArgumentNullException>(() => new TrainingViewModel(_localizer, null!));
        Assert.Throws<ArgumentNullException>(() => new InspectionViewModel(_localizer, null!));
    }

    [Fact]
    public void A_null_localizer_is_rejected()
    {
        Assert.Throws<ArgumentNullException>(() => new TrainingViewModel(null!, _server));
        Assert.Throws<ArgumentNullException>(() => new InspectionViewModel(null!, _server));
        Assert.Throws<ArgumentNullException>(() => new ProjectsViewModel(null!));
        Assert.Throws<ArgumentNullException>(() => new DatasetViewModel(null!));
        Assert.Throws<ArgumentNullException>(() => new HistoryViewModel(null!));
    }

    [Fact]
    public async Task The_other_placeholder_pages_have_nothing_to_do_on_navigation()
    {
        using var projects = new ProjectsViewModel(_localizer);
        using var dataset = new DatasetViewModel(_localizer);
        using var history = new HistoryViewModel(_localizer);

        await projects.OnNavigatedToAsync();
        await dataset.OnNavigatedToAsync();
        await history.OnNavigatedToAsync();

        Assert.Equal(AppPage.Projects, projects.Page);
        Assert.Equal(AppPage.Dataset, dataset.Page);
        Assert.Equal(AppPage.History, history.Page);
        Assert.Equal(0, _server.PrestartCalls);
        Assert.Equal(0, _server.AcquireCalls);
    }

    [Theory]
    [InlineData(typeof(ProjectsViewModel))]
    [InlineData(typeof(DatasetViewModel))]
    [InlineData(typeof(HistoryViewModel))]
    public void The_pages_that_do_not_need_the_server_cannot_even_be_given_one(Type page)
    {
        foreach (var constructor in page.GetConstructors())
        {
            Assert.DoesNotContain(constructor.GetParameters(), p => p.ParameterType == typeof(IMlServerHost) || p.ParameterType == typeof(IMlClient));
        }
    }

    [Fact]
    public void Disposing_a_page_stops_it_listening_to_language_changes()
    {
        var page = new TrainingViewModel(_localizer, _server);
        Assert.Equal(1, _localizer.Subscribers);

        page.Dispose();

        Assert.Equal(0, _localizer.Subscribers);
    }
}
