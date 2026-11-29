using Licenta.Core.Auth;
using Licenta.Core.Ml;
using Licenta.Core.Ui;
using Licenta.Core.ViewModels;
using Licenta.Tests.Fakes;
using Microsoft.Extensions.Options;

namespace Licenta.Tests.ViewModels;

public sealed class DashboardViewModelTests : IDisposable
{
    private readonly FakeLocalizer _localizer = new();
    private readonly FakeMlServerHost _server = new();
    private readonly FakeMlClient _client = new();
    private readonly ManualTimeProvider _time = new();
    private readonly ViewScope _scope = new();
    private readonly ListLoggerProvider _logs = new();

    public void Dispose()
    {
        _scope.Dispose();
        _logs.Dispose();
    }

    private DashboardViewModel Create(ISessionContext? session = null) => new(
        session ?? new FakeSessionContext(new AuthenticatedUser(1, "Admin.User", Role.Admin)),
        _localizer,
        _server,
        _client,
        Options.Create(new MlOptions { IdleShutdownMinutes = 10 }),
        _time,
        _scope,
        _logs.CreateLogger<DashboardViewModel>());

    [Fact]
    public void WelcomeText_names_the_signed_in_user()
    {
        using var vm = Create();

        Assert.Equal("Dashboard_Welcome|Admin.User", vm.WelcomeText);
    }

    [Fact]
    public void WelcomeText_without_a_user_uses_an_empty_name()
    {
        using var vm = Create(new FakeSessionContext());

        Assert.Equal("Dashboard_Welcome|", vm.WelcomeText);
    }

    [Fact]
    public void Language_change_raises_property_changed_for_the_welcome_text()
    {
        using var vm = Create(new FakeSessionContext(new AuthenticatedUser(1, "u", Role.Operator)));
        var changed = new List<string?>();
        vm.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        _localizer.RaiseLanguageChanged();

        Assert.Contains(nameof(DashboardViewModel.WelcomeText), changed);
    }

    [Fact]
    public void Disposing_a_page_stops_it_listening_to_language_changes()
    {
        var vm = Create(new FakeSessionContext(new AuthenticatedUser(1, "u", Role.Operator)));
        var changed = 0;
        vm.PropertyChanged += (_, _) => changed++;

        vm.Dispose();
        _localizer.RaiseLanguageChanged();

        Assert.Equal(0, changed);
        Assert.Equal(0, _localizer.Subscribers);
    }

    [Fact]
    public void Constructor_rejects_null_arguments()
    {
        var session = new FakeSessionContext();
        var options = Options.Create(new MlOptions());
        var logger = _logs.CreateLogger<DashboardViewModel>();
        Assert.Throws<ArgumentNullException>(() => new DashboardViewModel(null!, _localizer, _server, _client, options, _time, _scope, logger));
        Assert.Throws<ArgumentNullException>(() => new DashboardViewModel(session, null!, _server, _client, options, _time, _scope, logger));
        Assert.Throws<ArgumentNullException>(() => new DashboardViewModel(session, _localizer, null!, _client, options, _time, _scope, logger));
        Assert.Throws<ArgumentNullException>(() => new DashboardViewModel(session, _localizer, _server, null!, options, _time, _scope, logger));
        Assert.Throws<ArgumentNullException>(() => new DashboardViewModel(session, _localizer, _server, _client, null!, _time, _scope, logger));
        Assert.Throws<ArgumentNullException>(() => new DashboardViewModel(session, _localizer, _server, _client, options, null!, _scope, logger));
        Assert.Throws<ArgumentNullException>(() => new DashboardViewModel(session, _localizer, _server, _client, options, _time, null!, logger));
        Assert.Throws<ArgumentNullException>(() => new DashboardViewModel(session, _localizer, _server, _client, options, _time, _scope, null!));
    }

    [Fact]
    public void Every_page_view_model_reports_its_own_distinct_page()
    {
        using var scope = new ViewScope();
        using var logs = new ListLoggerProvider();
        var session = new FakeSessionContext(new AuthenticatedUser(1, "Admin.User", Role.Admin));
        var appearance = new FakeAppearanceService(_localizer);
        PageViewModel[] pages =
        [
            Create(session),
            new ProjectsViewModel(_localizer),
            new DatasetViewModel(_localizer),
            new TrainingViewModel(_localizer, _server),
            new InspectionViewModel(_localizer, _server),
            new HistoryViewModel(_localizer),
            new UsersViewModel(
                new FakeUserAdminService(),
                new FakeAuthService(),
                session,
                new FakeDialogService(),
                new FakeSessionGuard(),
                _localizer,
                scope,
                logs.CreateLogger<UsersViewModel>()),
            new SettingsViewModel(
                new FakeAuthService(),
                new FakeUserPreferencesService(),
                appearance,
                new FakeSessionGuard(),
                new InactivityMonitor(TimeProvider.System, TimeSpan.FromMinutes(5)),
                _localizer,
                scope,
                logs.CreateLogger<SettingsViewModel>()),
        ];

        try
        {
            Assert.Equal(
                [
                    AppPage.Dashboard,
                    AppPage.Projects,
                    AppPage.Dataset,
                    AppPage.Training,
                    AppPage.Inspection,
                    AppPage.History,
                    AppPage.Users,
                    AppPage.Settings,
                ],
                pages.Select(p => p.Page));
            Assert.Equal(Enum.GetValues<AppPage>().Length, pages.Select(p => p.Page).Distinct().Count());
        }
        finally
        {
            foreach (var page in pages)
            {
                page.Dispose();
            }
        }
    }

    [Fact]
    public async Task Placeholder_pages_have_nothing_to_load_on_navigation()
    {
        using var page = new ProjectsViewModel(_localizer);

        await page.OnNavigatedToAsync();

        Assert.Equal(AppPage.Projects, page.Page);
    }
}
