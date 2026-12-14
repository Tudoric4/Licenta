using Licenta.Core.Auth;
using Licenta.Core.Camera;
using Licenta.Core.Inspection;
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
            new ProjectsViewModel(
                new FakeProjectService(),
                new FakeDatasetEvaluationService(),
                new FakeDialogService(),
                new FakeSessionGuard(),
                new ProjectSelection(),
                _localizer,
                scope,
                logs.CreateLogger<ProjectsViewModel>()),
            new DatasetViewModel(
                new FakeProjectService(),
                new FakeDatasetService(),
                new FakeDatasetEvaluationService(),
                new FakeCameraService(),
                new FakeFilePicker(),
                new FakeDialogService(),
                new FakeSessionGuard(),
                new ProjectSelection(),
                _localizer,
                scope,
                logs.CreateLogger<DatasetViewModel>()),
            new TrainingViewModel(
                new FakeProjectService(),
                new FakeDatasetEvaluationService(),
                new FakeTrainingService(),
                new FakeRetrainingService(),
                new FakeDialogService(),
                _server,
                new FakeSessionGuard(),
                new FakeSystemAwake(),
                new FakeSessionContext(new AuthenticatedUser(1, "Admin.User", Role.Admin)),
                new InspectionActivity(),
                new DatasetViewModel(
                    new FakeProjectService(),
                    new FakeDatasetService(),
                    new FakeDatasetEvaluationService(),
                    new FakeCameraService(),
                    new FakeFilePicker(),
                    new FakeDialogService(),
                    new FakeSessionGuard(),
                    new ProjectSelection(),
                    _localizer,
                    scope,
                    logs.CreateLogger<DatasetViewModel>()),
                new ProjectSelection(),
                _time,
                _localizer,
                scope,
                logs.CreateLogger<TrainingViewModel>()),
            new InspectionViewModel(
                new FakeInspectionService(),
                new FakeFeedbackService(),
                new FakeRetrainingTrigger(),
                new FakeFilePicker(),
                new FakeDialogService(),
                new FakeCameraService(),
                _server,
                new FakeSessionGuard(),
                new FakeSystemAwake(),
                new FakeUserActivity(),
                new InspectionActivity(),
                TimeProvider.System,
                _localizer,
                scope,
                logs.CreateLogger<InspectionViewModel>()),
            new HistoryViewModel(
                new FakeInspectionService(),
                new FakeSaveFilePicker(),
                new FakeSessionGuard(),
                TimeProvider.System,
                _localizer,
                scope,
                logs.CreateLogger<HistoryViewModel>()),
            new CamerasViewModel(
                new NetworkCameraStore(new FakeProjectStore(), new FakeSecretProtector(), session, logs.CreateLogger<NetworkCameraStore>()),
                new FakeCameraService(),
                new FakeSessionGuard(),
                session,
                new FakeDialogService(),
                TimeProvider.System,
                _localizer,
                scope),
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
                    AppPage.Cameras,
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

    // ===== ML server and environment check =====

    /// <summary>
    /// A view-model without a captured UI context: xunit runs tests under its own context, and
    /// status changes would then be posted to it instead of being applied at once.
    /// </summary>
    private DashboardViewModel CreateInline()
    {
        SynchronizationContext? previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(null);
        try
        {
            return Create();
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
        }
    }

    /// <summary>Every kind of failure with the key the page must show for it.</summary>
    private static readonly (MlErrorKind Kind, string Key)[] ErrorKeys =
    [
        (MlErrorKind.NotInstalled, "Ml_Err_NotInstalled"),
        (MlErrorKind.StartFailed, "Ml_Err_StartFailed"),
        (MlErrorKind.RestartLimit, "Ml_Err_RestartLimit"),
        (MlErrorKind.Unavailable, "Ml_Err_Unavailable"),
        (MlErrorKind.Timeout, "Ml_Err_Unavailable"),
        (MlErrorKind.Busy, "Ml_Err_Busy"),
        (MlErrorKind.NotFound, "Ml_Err_Generic"),
        (MlErrorKind.Rejected, "Ml_Err_Generic"),
        (MlErrorKind.InvalidResponse, "Ml_Err_Generic"),
        (MlErrorKind.ServerError, "Ml_Err_Generic"),
        (MlErrorKind.HostStopped, "Ml_Err_Unavailable"),
        (MlErrorKind.SessionNotFound, "Ml_Err_SessionNotFound"),
        (MlErrorKind.InvalidImage, "Ml_Err_InvalidImage"),
        (MlErrorKind.ModelUnavailable, "Ml_Err_ModelUnavailable"),
        (MlErrorKind.TorchUnavailable, "Ml_Err_TorchUnavailable"),
        (MlErrorKind.OutOfMemory, "Ml_Err_OutOfMemory"),
    ];

    public static TheoryData<MlErrorKind, string> ErrorKindCases()
    {
        var data = new TheoryData<MlErrorKind, string>();
        foreach (var (kind, key) in ErrorKeys)
        {
            data.Add(kind, key);
        }

        return data;
    }

    private static readonly string[] AllTextProperties =
    [
        nameof(DashboardViewModel.WelcomeText),
        nameof(DashboardViewModel.ServerStateText),
        nameof(DashboardViewModel.IdleInfoText),
        nameof(DashboardViewModel.LastCheckedText),
        nameof(DashboardViewModel.StageText),
        nameof(DashboardViewModel.ErrorText),
        nameof(DashboardViewModel.HasGpu),
        nameof(DashboardViewModel.GpuName),
        nameof(DashboardViewModel.VramText),
        nameof(DashboardViewModel.DriverText),
        nameof(DashboardViewModel.CudaText),
        nameof(DashboardViewModel.GpuWarningText),
        nameof(DashboardViewModel.TorchOkText),
        nameof(DashboardViewModel.TorchWarningText),
        nameof(DashboardViewModel.IsProgressIndeterminate),
    ];

    [Fact]
    public void The_table_of_error_keys_covers_every_error_kind()
    {
        Assert.Equal(Enum.GetValues<MlErrorKind>().Length, ErrorKeys.Select(e => e.Kind).Distinct().Count());
        Assert.All(Enum.GetValues<MlErrorKind>(), kind => Assert.Contains(ErrorKeys, e => e.Kind == kind));
    }

    [Fact]
    public void Creating_the_view_model_neither_acquires_nor_pre_starts_the_server()
    {
        using var vm = Create();

        Assert.Equal(0, _server.AcquireCalls);
        Assert.Equal(0, _server.PrestartCalls);
        Assert.Equal(0, _server.ActiveLeases);
        Assert.Empty(_client.Calls);
        Assert.Equal(MlServerState.Stopped, _server.Status.State);
    }

    [Fact]
    public async Task Showing_the_page_does_not_start_the_server()
    {
        using var vm = Create();

        await vm.OnNavigatedToAsync();

        Assert.Equal(0, _server.AcquireCalls);
        Assert.Equal(0, _server.PrestartCalls);
    }

    [Fact]
    public void The_server_state_text_starts_from_the_current_status()
    {
        _server.SetStatus(MlServerState.Running);

        using var vm = Create();

        Assert.Equal("MlState_Running", vm.ServerStateText);
    }

    [Theory]
    [InlineData(MlServerState.Stopped, "MlState_Stopped")]
    [InlineData(MlServerState.Starting, "MlState_Starting")]
    [InlineData(MlServerState.Running, "MlState_Running")]
    [InlineData(MlServerState.Stopping, "MlState_Stopping")]
    [InlineData(MlServerState.Faulted, "MlState_Faulted")]
    public void The_server_state_text_follows_the_status_of_the_host(MlServerState state, string expectedKey)
    {
        using var vm = CreateInline();
        var changed = new List<string?>();
        vm.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        // Another state first, so every case is a real change.
        _server.SetStatus(state == MlServerState.Starting ? MlServerState.Running : MlServerState.Starting);
        changed.Clear();
        _server.SetStatus(state);

        Assert.Equal(expectedKey, vm.ServerStateText);
        Assert.Contains(nameof(DashboardViewModel.ServerStateText), changed);
    }

    [Fact]
    public void The_idle_info_carries_the_configured_minutes()
    {
        using var vm = Create();
        using var other = new DashboardViewModel(
            new FakeSessionContext(),
            _localizer,
            _server,
            _client,
            Options.Create(new MlOptions { IdleShutdownMinutes = 25 }),
            _time,
            _scope,
            _logs.CreateLogger<DashboardViewModel>());

        Assert.Equal("Dashboard_Ml_IdleInfo|10", vm.IdleInfoText);
        Assert.Equal("Dashboard_Ml_IdleInfo|25", other.IdleInfoText);
    }

    [Fact]
    public void Before_any_check_nothing_about_the_machine_is_shown()
    {
        using var vm = Create();

        Assert.Equal("Dashboard_Ml_NotChecked", vm.LastCheckedText);
        Assert.False(vm.HasGpu);
        Assert.Null(vm.GpuName);
        Assert.Null(vm.VramText);
        Assert.Null(vm.DriverText);
        Assert.Null(vm.CudaText);
        Assert.Null(vm.GpuWarningText);
        Assert.Null(vm.TorchOkText);
        Assert.Null(vm.TorchWarningText);
        Assert.Null(vm.StageText);
        Assert.Null(vm.ErrorText);
        Assert.False(vm.IsChecking);
        Assert.False(vm.IsProgressIndeterminate);
        Assert.Equal(0d, vm.CheckProgress);
        Assert.True(vm.CheckEnvironmentCommand.CanExecute(null));
    }

    [Fact]
    public async Task A_successful_check_shows_the_card_and_pytorch()
    {
        using var vm = Create();
        _time.Advance(TimeSpan.FromHours(5));

        await vm.CheckEnvironmentCommand.ExecuteAsync(null);

        Assert.Equal(["GetGpuAsync", "RunJobAsync:environment_check"], _client.Calls);
        Assert.Equal(1, _server.AcquireCalls);
        Assert.Equal(0, _server.ActiveLeases);
        Assert.True(vm.HasGpu);
        Assert.Equal("Test GPU", vm.GpuName);
        Assert.Equal("Dashboard_Ml_VramValue|7000|8188", vm.VramText);
        Assert.Equal("617.42", vm.DriverText);
        Assert.Equal("13.0", vm.CudaText);
        Assert.Null(vm.GpuWarningText);
        Assert.Equal("Dashboard_Ml_TorchOk|2.15.0+cu130|13.0", vm.TorchOkText);
        Assert.Null(vm.TorchWarningText);
        Assert.Null(vm.ErrorText);
        Assert.False(vm.IsChecking);
        Assert.Equal(0d, vm.CheckProgress);
        Assert.Null(vm.StageText);
        Assert.Empty(_logs.Entries);

        // The time of the check, in the local zone of the clock.
        string local = TimeZoneInfo.ConvertTime(new DateTimeOffset(2026, 1, 1, 5, 0, 0, TimeSpan.Zero), _time.LocalTimeZone).ToString("g", _localizer.Culture);
        Assert.Equal("Dashboard_Ml_LastChecked|" + local, vm.LastCheckedText);
    }

    [Fact]
    public async Task The_check_goes_through_its_stages_in_order()
    {
        _client.JobStates.Add(FakeMlClient.Job(MlJobState.Running, 0.2, MlApi.StageLoadingTorch));
        _client.JobStates.Add(FakeMlClient.Job(MlJobState.Running, 0.5, MlApi.StageCheckingCuda));
        _client.JobStates.Add(FakeMlClient.Job(MlJobState.Running, 0.8, MlApi.StageTestingGpu));
        _client.JobStates.Add(FakeMlClient.EnvironmentJob());
        using var vm = Create();
        var stages = new List<(string? Text, bool Indeterminate, bool Checking)>();
        var progress = new List<double>();
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(DashboardViewModel.StageText))
            {
                stages.Add((vm.StageText, vm.IsProgressIndeterminate, vm.IsChecking));
            }
            else if (e.PropertyName == nameof(DashboardViewModel.CheckProgress))
            {
                progress.Add(vm.CheckProgress);
            }
        };

        await vm.CheckEnvironmentCommand.ExecuteAsync(null);

        Assert.Equal(
            [
                ("Dashboard_Ml_Stage_StartingServer", true, true),
                ("Dashboard_Ml_Stage_ReadingGpu", true, true),
                ("Dashboard_Ml_Stage_LoadingTorch", false, true),
                ("Dashboard_Ml_Stage_CheckingCuda", false, true),
                ("Dashboard_Ml_Stage_TestingGpu", false, true),
                ((string?)null, false, false),
            ],
            stages);
        Assert.Equal([0.2, 0.5, 0.8, 1.0, 0.0], progress);
    }

    [Fact]
    public async Task While_the_server_starts_the_page_is_busy_and_cannot_be_started_again()
    {
        _server.AcquireGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var vm = Create();

        Task run = vm.CheckEnvironmentCommand.ExecuteAsync(null);

        Assert.True(vm.IsChecking);
        Assert.Equal("Dashboard_Ml_Stage_StartingServer", vm.StageText);
        Assert.True(vm.IsProgressIndeterminate);
        Assert.False(vm.CheckEnvironmentCommand.CanExecute(null));

        _server.AcquireGate.SetResult();
        await run;
        Assert.Equal(1, _server.AcquireCalls);

        Assert.False(vm.IsChecking);
        Assert.True(vm.CheckEnvironmentCommand.CanExecute(null));
        Assert.Equal(0, _server.ActiveLeases);
    }

    [Theory]
    [InlineData(MlApi.StageLoadingTorch, 0.25, "Dashboard_Ml_Stage_LoadingTorch", false)]
    [InlineData(MlApi.StageCheckingCuda, 0.5, "Dashboard_Ml_Stage_CheckingCuda", false)]
    [InlineData(MlApi.StageTestingGpu, 0.75, "Dashboard_Ml_Stage_TestingGpu", false)]
    public async Task While_the_job_runs_the_page_shows_its_stage_and_progress_and_holds_the_lease(string stage, double progress, string expectedKey, bool indeterminate)
    {
        _client.JobStates.Add(FakeMlClient.Job(MlJobState.Running, progress, stage));
        _client.JobGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var vm = Create();

        Task run = vm.CheckEnvironmentCommand.ExecuteAsync(null);

        Assert.True(vm.IsChecking);
        Assert.Equal(expectedKey, vm.StageText);
        Assert.Equal(indeterminate, vm.IsProgressIndeterminate);
        Assert.Equal(progress, vm.CheckProgress);
        Assert.Equal(1, _server.ActiveLeases);
        Assert.False(vm.CheckEnvironmentCommand.CanExecute(null));

        _client.JobGate.SetResult();
        await run;

        Assert.Equal(0, _server.ActiveLeases);
        Assert.False(vm.IsChecking);
    }

    [Fact]
    public async Task A_stage_the_page_does_not_know_keeps_the_previous_one()
    {
        _client.JobStates.Add(FakeMlClient.Job(MlJobState.Running, 0.3, "some_future_stage"));
        _client.JobGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var vm = Create();

        Task run = vm.CheckEnvironmentCommand.ExecuteAsync(null);

        Assert.Equal("Dashboard_Ml_Stage_LoadingTorch", vm.StageText);
        Assert.Equal(0.3, vm.CheckProgress);

        _client.JobGate.SetResult();
        await run;
    }

    [Fact]
    public async Task A_report_without_torch_shows_the_missing_warning()
    {
        _client.JobStates.Add(FakeMlClient.EnvironmentJob(torchInstalled: false, torchVersion: null, cudaAvailable: null, cudaVersion: null, deviceName: null, gpuTestPassed: false));
        using var vm = Create();

        await vm.CheckEnvironmentCommand.ExecuteAsync(null);

        Assert.Equal("Dashboard_Ml_TorchMissing", vm.TorchWarningText);
        Assert.Null(vm.TorchOkText);
        Assert.Null(vm.ErrorText);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(null)]
    public async Task A_report_without_cuda_shows_the_cpu_only_warning(bool? cudaAvailable)
    {
        _client.JobStates.Add(FakeMlClient.EnvironmentJob(torchVersion: "2.15.0+cpu", cudaAvailable: cudaAvailable, cudaVersion: null, deviceName: null, gpuTestPassed: false));
        using var vm = Create();

        await vm.CheckEnvironmentCommand.ExecuteAsync(null);

        Assert.Equal("Dashboard_Ml_TorchCpuOnly|2.15.0+cpu", vm.TorchWarningText);
        Assert.Null(vm.TorchOkText);
    }

    [Fact]
    public async Task A_report_whose_gpu_test_failed_shows_the_gpu_failed_warning()
    {
        _client.JobStates.Add(FakeMlClient.EnvironmentJob(gpuTestPassed: false));
        using var vm = Create();

        await vm.CheckEnvironmentCommand.ExecuteAsync(null);

        Assert.Equal("Dashboard_Ml_TorchGpuFailed|2.15.0+cu130", vm.TorchWarningText);
        Assert.Null(vm.TorchOkText);
    }

    [Fact]
    public async Task A_card_that_is_not_available_shows_the_no_gpu_warning()
    {
        _client.Gpu = new MlGpuInfo(false, "no_device", null, null, null, null, null, null, null, null);
        using var vm = Create();

        await vm.CheckEnvironmentCommand.ExecuteAsync(null);

        Assert.False(vm.HasGpu);
        Assert.Equal("Dashboard_Ml_NoGpu", vm.GpuWarningText);
        Assert.Null(vm.GpuName);
        Assert.Null(vm.VramText);
        Assert.Null(vm.DriverText);
        Assert.Null(vm.CudaText);
        Assert.Equal("Dashboard_Ml_TorchOk|2.15.0+cu130|13.0", vm.TorchOkText);
    }

    [Fact]
    public async Task A_card_without_memory_figures_shows_no_vram_row()
    {
        _client.Gpu = new MlGpuInfo(true, null, "Odd GPU", null, null, null, "1.0", "13.0", null, null);
        using var vm = Create();

        await vm.CheckEnvironmentCommand.ExecuteAsync(null);

        Assert.True(vm.HasGpu);
        Assert.Equal("Odd GPU", vm.GpuName);
        Assert.Null(vm.VramText);
    }

    [Theory]
    [InlineData(MlJobState.Failed)]
    [InlineData(MlJobState.Cancelled)]
    public async Task A_job_that_ends_failed_or_cancelled_shows_the_generic_error_and_is_logged(MlJobState state)
    {
        _client.JobStates.Add(FakeMlClient.Job(state, 0.4));
        using var vm = Create();

        await vm.CheckEnvironmentCommand.ExecuteAsync(null);

        Assert.Equal("Ml_Err_Generic", vm.ErrorText);
        Assert.Null(vm.TorchOkText);
        Assert.Null(vm.TorchWarningText);
        Assert.True(_logs.Contains(4031), "the job outcome is logged");
        Assert.Equal(0, _server.ActiveLeases);
        Assert.False(vm.IsChecking);
    }

    [Fact]
    public async Task A_succeeded_job_whose_result_is_unusable_shows_the_generic_error()
    {
        _client.JobStates.Add(FakeMlClient.Job(MlJobState.Succeeded, 1, null, new { unexpected = 1 }));
        using var vm = Create();

        await vm.CheckEnvironmentCommand.ExecuteAsync(null);

        Assert.Equal("Ml_Err_Generic", vm.ErrorText);
        Assert.True(_logs.Contains(4031));
    }

    [Theory]
    [MemberData(nameof(ErrorKindCases))]
    public async Task A_failure_to_get_the_server_shows_the_message_of_its_kind(MlErrorKind kind, string expectedKey)
    {
        _server.AcquireFailure = new MlServerException(kind);
        using var vm = Create();

        await vm.CheckEnvironmentCommand.ExecuteAsync(null);

        Assert.Equal(expectedKey, vm.ErrorText);
        Assert.Equal(0, _server.ActiveLeases);
        Assert.False(vm.IsChecking);
        Assert.Null(vm.StageText);
        Assert.Empty(_client.Calls);
        Assert.True(_logs.Contains(4030));
    }

    [Theory]
    [MemberData(nameof(ErrorKindCases))]
    public async Task A_failure_to_read_the_card_shows_the_message_of_its_kind_and_gives_the_lease_back(MlErrorKind kind, string expectedKey)
    {
        _client.GpuFailure = new MlServerException(kind);
        using var vm = Create();

        await vm.CheckEnvironmentCommand.ExecuteAsync(null);

        Assert.Equal(expectedKey, vm.ErrorText);
        Assert.Equal(0, _server.ActiveLeases);
        Assert.False(vm.IsChecking);
        Assert.Equal(["GetGpuAsync"], _client.Calls);
        Assert.False(vm.HasGpu);
        Assert.True(_logs.Contains(4030));
    }

    [Theory]
    [MemberData(nameof(ErrorKindCases))]
    public async Task A_failure_of_the_job_shows_the_message_of_its_kind_and_gives_the_lease_back(MlErrorKind kind, string expectedKey)
    {
        _client.JobFailure = new MlServerException(kind);
        using var vm = Create();

        await vm.CheckEnvironmentCommand.ExecuteAsync(null);

        Assert.Equal(expectedKey, vm.ErrorText);
        Assert.Equal(0, _server.ActiveLeases);
        Assert.False(vm.IsChecking);
        Assert.Null(vm.StageText);
        Assert.Equal(0d, vm.CheckProgress);
        Assert.True(vm.HasGpu, "the card was read before the job failed");
        Assert.True(_logs.Contains(4030));
    }

    [Fact]
    public async Task The_message_shown_never_contains_what_the_server_said()
    {
        _client.JobFailure = new MlServerException(MlErrorKind.Rejected, null, "invalid_request");
        using var vm = Create();

        await vm.CheckEnvironmentCommand.ExecuteAsync(null);

        Assert.Equal("Ml_Err_Generic", vm.ErrorText);
        Assert.DoesNotContain("invalid_request", vm.ErrorText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Cancelling_the_check_shows_no_error_and_gives_the_lease_back()
    {
        _client.JobStates.Add(FakeMlClient.Job(MlJobState.Running, 0.4, MlApi.StageCheckingCuda));
        _client.JobGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var vm = Create();

        Task run = vm.CheckEnvironmentCommand.ExecuteAsync(null);
        Assert.True(vm.IsChecking);
        Assert.Equal(1, _server.ActiveLeases);

        vm.CheckEnvironmentCancelCommand.Execute(null);
        await run;

        Assert.False(vm.IsChecking);
        Assert.Null(vm.ErrorText);
        Assert.Null(vm.StageText);
        Assert.Equal(0d, vm.CheckProgress);
        Assert.Equal(0, _server.ActiveLeases);
        Assert.Empty(_logs.Entries);
        Assert.True(vm.CheckEnvironmentCommand.CanExecute(null));
    }

    [Fact]
    public async Task Cancelling_while_the_server_starts_shows_no_error()
    {
        _server.AcquireGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var vm = Create();

        Task run = vm.CheckEnvironmentCommand.ExecuteAsync(null);
        vm.CheckEnvironmentCancelCommand.Execute(null);
        await run;

        Assert.False(vm.IsChecking);
        Assert.Null(vm.ErrorText);
        Assert.Equal(0, _server.ActiveLeases);
        Assert.Empty(_client.Calls);
    }

    [Fact]
    public async Task Closing_the_window_cancels_the_check_without_an_error()
    {
        _client.JobStates.Add(FakeMlClient.Job(MlJobState.Running, 0.4, MlApi.StageCheckingCuda));
        _client.JobGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var vm = Create();

        Task run = vm.CheckEnvironmentCommand.ExecuteAsync(null);
        Assert.True(vm.IsChecking);

        _scope.Dispose();
        await run;

        Assert.False(vm.IsChecking);
        Assert.Null(vm.ErrorText);
        Assert.Equal(0, _server.ActiveLeases);
        Assert.Empty(_logs.Entries);
    }

    [Fact]
    public async Task A_check_started_after_the_window_closed_does_nothing_visible()
    {
        using var vm = Create();
        _scope.Dispose();

        await vm.CheckEnvironmentCommand.ExecuteAsync(null);

        Assert.False(vm.IsChecking);
        Assert.Null(vm.ErrorText);
        Assert.Equal(0, _server.ActiveLeases);
        Assert.Empty(_client.Calls);
    }

    [Fact]
    public async Task A_disposed_page_does_not_start_a_check()
    {
        var vm = Create();
        vm.Dispose();

        await vm.CheckEnvironmentCommand.ExecuteAsync(null);

        Assert.Equal(0, _server.AcquireCalls);
        Assert.Empty(_client.Calls);
    }

    [Fact]
    public void A_faulted_server_shows_its_error_when_no_check_failed()
    {
        using var vm = CreateInline();

        _server.SetStatus(MlServerState.Faulted, MlErrorKind.StartFailed);

        Assert.Equal("MlState_Faulted", vm.ServerStateText);
        Assert.Equal("Ml_Err_StartFailed", vm.ErrorText);
    }

    [Fact]
    public void A_faulted_server_that_recovers_shows_no_error_any_more()
    {
        using var vm = CreateInline();
        _server.SetStatus(MlServerState.Faulted, MlErrorKind.RestartLimit);
        Assert.Equal("Ml_Err_RestartLimit", vm.ErrorText);

        _server.SetStatus(MlServerState.Running);

        Assert.Null(vm.ErrorText);
    }

    [Fact]
    public void A_faulted_server_at_creation_shows_its_error()
    {
        _server.SetStatus(MlServerState.Faulted, MlErrorKind.NotInstalled);

        using var vm = Create();

        Assert.Equal("Ml_Err_NotInstalled", vm.ErrorText);
    }

    [Fact]
    public async Task The_error_of_the_server_is_not_shown_while_a_check_is_running()
    {
        _server.SetStatus(MlServerState.Faulted, MlErrorKind.StartFailed);
        _server.AcquireGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var vm = CreateInline();
        Assert.Equal("Ml_Err_StartFailed", vm.ErrorText);

        Task run = vm.CheckEnvironmentCommand.ExecuteAsync(null);

        Assert.True(vm.IsChecking);
        Assert.Null(vm.ErrorText);

        _server.AcquireGate.SetResult();
        await run;

        Assert.False(vm.IsChecking);
        Assert.Null(vm.ErrorText);
    }

    [Fact]
    public async Task The_error_of_a_failed_check_wins_over_the_error_of_the_server()
    {
        _server.SetStatus(MlServerState.Faulted, MlErrorKind.StartFailed);
        _server.AcquireFailure = new MlServerException(MlErrorKind.NotInstalled);
        using var vm = Create();

        await vm.CheckEnvironmentCommand.ExecuteAsync(null);

        Assert.Equal("Ml_Err_NotInstalled", vm.ErrorText);
    }

    [Fact]
    public async Task A_second_check_clears_the_error_of_the_first()
    {
        _server.AcquireFailure = new MlServerException(MlErrorKind.Unavailable);
        using var vm = Create();
        await vm.CheckEnvironmentCommand.ExecuteAsync(null);
        Assert.Equal("Ml_Err_Unavailable", vm.ErrorText);

        _server.AcquireFailure = null;
        var changed = new List<string?>();
        vm.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
        await vm.CheckEnvironmentCommand.ExecuteAsync(null);

        Assert.Null(vm.ErrorText);
        Assert.Contains(nameof(DashboardViewModel.ErrorText), changed);
        Assert.Equal("Dashboard_Ml_TorchOk|2.15.0+cu130|13.0", vm.TorchOkText);
    }

    [Fact]
    public async Task A_second_check_replaces_the_previous_report()
    {
        using var vm = Create();
        await vm.CheckEnvironmentCommand.ExecuteAsync(null);
        Assert.NotNull(vm.TorchOkText);

        _client.JobStates.Add(FakeMlClient.EnvironmentJob(torchInstalled: false, torchVersion: null, cudaAvailable: null, cudaVersion: null, deviceName: null, gpuTestPassed: false));
        await vm.CheckEnvironmentCommand.ExecuteAsync(null);

        Assert.Null(vm.TorchOkText);
        Assert.Equal("Dashboard_Ml_TorchMissing", vm.TorchWarningText);
        Assert.Equal(2, _server.AcquireCalls);
        Assert.Equal(0, _server.ActiveLeases);
    }

    [Fact]
    public void A_language_change_refreshes_every_text_property()
    {
        using var vm = CreateInline();
        var changed = new List<string?>();
        vm.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        _server.SetStatus(MlServerState.Running);
        changed.Clear();
        _localizer.Suffix = "!";
        _localizer.RaiseLanguageChanged();

        foreach (string property in AllTextProperties)
        {
            Assert.Contains(property, changed);
        }

        Assert.Equal("MlState_Running!", vm.ServerStateText);
        Assert.Equal("Dashboard_Ml_NotChecked!", vm.LastCheckedText);
    }

    [Fact]
    public void Disposing_the_page_stops_it_listening_to_the_server()
    {
        var vm = CreateInline();
        Assert.Equal(1, _server.Subscribers);
        var changed = new List<string?>();
        vm.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        vm.Dispose();
        _server.SetStatus(MlServerState.Faulted, MlErrorKind.StartFailed);

        Assert.Equal(0, _server.Subscribers);
        Assert.Empty(changed);
        Assert.Equal("MlState_Stopped", vm.ServerStateText);
    }

    [Fact]
    public void Disposing_twice_is_harmless()
    {
        var vm = Create();

        vm.Dispose();
        vm.Dispose();

        Assert.Equal(0, _server.Subscribers);
    }
}
