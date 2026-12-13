using Licenta.Core.Auth;
using Licenta.Core.Data;
using Licenta.Core.Dataset;
using Licenta.Core.Evaluation;
using Licenta.Core.Inspection;
using Licenta.Core.Ml;
using Licenta.Core.Training;
using Licenta.Core.Ui;
using Licenta.Core.ViewModels;
using Licenta.Tests.Dataset;
using Licenta.Tests.Evaluation;
using Licenta.Tests.Fakes;
using Licenta.Tests.Training;

namespace Licenta.Tests.ViewModels;

public sealed class TrainingViewModelTests : IDisposable
{
    private readonly FakeProjectService _projects = new();
    private readonly FakeDatasetEvaluationService _evaluation = new();
    private readonly FakeTrainingService _training = new();
    private readonly FakeDialogService _dialogs = new();
    private readonly FakeMlServerHost _server = new();
    private readonly FakeSessionGuard _guard = new();
    private readonly FakeSystemAwake _awake = new();
    private readonly FakeLocalizer _localizer = new();
    private readonly ProjectSelection _selection = new();
    private readonly ManualTimeProvider _time = new();
    private readonly ViewScope _scope = new();
    private readonly ListLoggerProvider _logs = new();
    private readonly FakeRetrainingService _retraining = new();
    private readonly FakeSessionContext _session = new(new AuthenticatedUser(1, "Admin.User", Role.Admin));
    private readonly InspectionActivity _inspection = new();
    private readonly DatasetViewModel _dataset;
    private readonly TrainingViewModel _vm;

    public TrainingViewModelTests()
    {
        _dataset = new DatasetViewModel(
            new FakeProjectService(), new FakeDatasetService(), new FakeDatasetEvaluationService(), new FakeCameraService(),
            new FakeFilePicker(), new FakeDialogService(), _guard, new ProjectSelection(), _localizer, _scope, _logs.CreateLogger<DatasetViewModel>());
        _vm = Create();
    }

    /// <summary>A page over the fakes of the test; it keeps the synchronization context it is created under.</summary>
    private TrainingViewModel Create() =>
        new(_projects, _evaluation, _training, _retraining, _dialogs, _server, _guard, _awake, _session, _inspection, _dataset, _selection, _time, _localizer, _scope, _logs.CreateLogger<TrainingViewModel>());

    public void Dispose()
    {
        _vm.Dispose();
        _dataset.Dispose();
        _scope.Dispose();
        _logs.Dispose();
    }

    // ----- helpers -----

    private void Gate(EvaluationVerdict? verdict, bool current = true) =>
        _evaluation.ListResult = new EvaluationHistoryResult(DatasetStatus.Done, verdict is { } v ? [TrainingGateTests.Item(1, v, current)] : []);

    private async Task OpenAsync(ProjectInfo? project = null, EvaluationVerdict? verdict = EvaluationVerdict.Green)
    {
        project ??= TestData.Project(1);
        _projects.ListResult = new ProjectListResult(DatasetStatus.Done, [project]);
        _projects.TypesResult = new DefectTypeListResult(DatasetStatus.Done, [TestData.Type(1, 1, "Scratch")]);
        Gate(verdict);
        await _vm.OnNavigatedToAsync();
    }

    private static TrainingModelSummary Model(long id, int version, ModelState state, int tp = 16, int fn = 0, int fp = 1, int tn = 59, bool current = true) =>
        new(id, version, state, 100 + id, new DateTime(2026, 5, 1, 10, 0, 0, DateTimeKind.Utc), "Admin.User", TrainingMetrics.FromConfusion(tp, fn, fp, tn), 9990, "0.6.0", current);

    private static TrainingRunSummary Run(long id, TrainingRunState state, string? error = null, int? version = null, EvaluationVerdict verdict = EvaluationVerdict.Green, bool live = false) =>
        new(id, state, new DateTime(2026, 5, 1, 9, 0, 0, DateTimeKind.Utc), state == TrainingRunState.Running ? null : new DateTime(2026, 5, 1, 9, 30, 0, DateTimeKind.Utc), "Admin.User", verdict, verdict == EvaluationVerdict.Yellow ? 2 : 0, 1, 10, 240, 64, 60, 16, state == TrainingRunState.Running ? null : 1_834_200, error, version is null ? null : 500 + id, version, live);

    private void Models(params TrainingModelSummary[] models)
    {
        _training.ModelsResult = new TrainingModelListResult(DatasetStatus.Done, models);
        foreach (var model in models)
        {
            _training.Details[model.ModelId] = new TrainingModelDetailResult(DatasetStatus.Done, model, TrainingReportJson.TryParse(TrainingTestReports.ExampleJson));
        }
    }

    private void Runs(params TrainingRunSummary[] runs) => _training.RunsResult = new TrainingRunListResult(DatasetStatus.Done, runs);

    private static async Task Within(Task task) => await task.WaitAsync(TimeSpan.FromSeconds(30));

    private async Task SettledAsync()
    {
        for (var i = 0; i < 10_000 && _vm.IsBusy; i++)
        {
            await Task.Yield();
        }

        Assert.False(_vm.IsBusy);
    }

    private static List<string?> Changes(System.ComponentModel.INotifyPropertyChanged source)
    {
        var names = new List<string?>();
        source.PropertyChanged += (_, e) => names.Add(e.PropertyName);
        return names;
    }

    /// <summary>Starts a training that waits at the gate of the fake until the test lets it finish.</summary>
    private async Task<Task> StartHeldAsync()
    {
        _training.TrainGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var running = _vm.StartTrainingCommand.ExecuteAsync(null);
        await Within(_training.TrainStarted.Task);
        return running;
    }

    // ===== opening the page =====

    [Fact]
    public async Task Opening_the_page_pre_starts_the_server_every_time_and_never_acquires_it()
    {
        await OpenAsync();
        await _vm.OnNavigatedToAsync();

        Assert.Equal(2, _server.PrestartCalls);
        Assert.Equal(0, _server.AcquireCalls);
        Assert.Equal(AppPage.Training, _vm.Page);
    }

    [Fact]
    public void Constructing_the_page_does_nothing_to_the_server()
    {
        Assert.Equal(0, _server.PrestartCalls);
        Assert.Equal(0, _server.AcquireCalls);
    }

    [Fact]
    public async Task Opening_the_page_loads_the_gate_the_models_and_the_runs_of_the_remembered_project()
    {
        var first = TestData.Project(1);
        var second = TestData.Project(2);
        _selection.ProjectId = 2;
        _projects.ListResult = new ProjectListResult(DatasetStatus.Done, [first, second]);
        Gate(EvaluationVerdict.Green);
        Models(Model(9, 2, ModelState.Challenger), Model(8, 1, ModelState.Champion));
        Runs(Run(3, TrainingRunState.Succeeded, version: 2));

        await _vm.OnNavigatedToAsync();

        Assert.Same(second, _vm.SelectedProject);
        Assert.True(_projects.LastIncludeArchived);
        Assert.Equal([2], _evaluation.ListedProjects);
        Assert.Equal(TrainingReadiness.Ready, _vm.Readiness);
        Assert.Equal(EvaluationTexts.Readiness(TrainingReadiness.Ready), _vm.ReadinessText);
        Assert.Equal([9L, 8L], _vm.Models.Select(m => m.ModelId));
        Assert.Single(_vm.Runs);

        // The champion is shown first when nothing was chosen.
        Assert.Equal(8, _vm.SelectedModel?.ModelId);
        Assert.Equal([8L], _training.RequestedModels);
        Assert.True(_vm.HasModelDetail);
    }

    [Fact]
    public async Task The_settings_start_from_the_defaults_of_the_project()
    {
        await OpenAsync(TestData.Project(1) with { Thresholds = new QualityThresholds(100, 30, 995) });

        Assert.Equal(TrainingRules.DefaultSeed, _vm.Seed);

        // The automatic rule is the default; the rate waits, filled from the project's target,
        // for a user who chooses the limit.
        Assert.True(_vm.IsAutomaticThreshold);
        Assert.False(_vm.IsMissRateLimited);
        Assert.False(_vm.CanEditMissRate);
        Assert.Equal(0.5, _vm.MaxMissRatePercent);
    }

    [Fact]
    public async Task Choosing_the_limit_enables_the_rate_and_choosing_automatic_disables_it_again()
    {
        await OpenAsync();
        var changes = Changes(_vm);

        _vm.IsMissRateLimited = true;

        Assert.False(_vm.IsAutomaticThreshold);
        Assert.True(_vm.CanEditMissRate);
        Assert.Contains(nameof(TrainingViewModel.IsMissRateLimited), changes);
        Assert.Contains(nameof(TrainingViewModel.IsAutomaticThreshold), changes);
        Assert.Contains(nameof(TrainingViewModel.CanEditMissRate), changes);

        // The other option of the pair writes through the same value.
        changes.Clear();
        _vm.IsAutomaticThreshold = true;

        Assert.False(_vm.IsMissRateLimited);
        Assert.False(_vm.CanEditMissRate);
        Assert.Contains(nameof(TrainingViewModel.IsMissRateLimited), changes);
        Assert.Contains(nameof(TrainingViewModel.CanEditMissRate), changes);
    }

    [Fact]
    public async Task Another_project_goes_back_to_the_automatic_rule()
    {
        var other = TestData.Project(2) with { Thresholds = new QualityThresholds(100, 30, 980) };
        await OpenAsync();
        _projects.ListResult = new ProjectListResult(DatasetStatus.Done, [TestData.Project(1), other]);
        await _vm.RefreshCommand.ExecuteAsync(null);
        _vm.IsMissRateLimited = true;
        _vm.MaxMissRatePercent = 7;

        _vm.SelectedProject = _vm.Projects.Single(p => p.ProjectId == 2);
        await SettledAsync();

        Assert.True(_vm.IsAutomaticThreshold);
        Assert.Equal(TrainingRules.DefaultMissRatePermille(other.Thresholds) / 10d, _vm.MaxMissRatePercent);
    }

    // ===== enablement =====

    [Theory]
    [InlineData(EvaluationVerdict.Green, true, true)]
    [InlineData(EvaluationVerdict.Yellow, true, true)]
    [InlineData(EvaluationVerdict.Red, true, false)]
    [InlineData(EvaluationVerdict.Green, false, false)]
    public async Task Start_is_enabled_only_when_the_gate_allows_training(EvaluationVerdict verdict, bool current, bool expected)
    {
        _projects.ListResult = new ProjectListResult(DatasetStatus.Done, [TestData.Project(1)]);
        Gate(verdict, current);

        await _vm.OnNavigatedToAsync();

        Assert.Equal(expected, _vm.StartTrainingCommand.CanExecute(null));
        Assert.False(_vm.CancelTrainingCommand.CanExecute(null));
    }

    [Fact]
    public async Task Start_is_disabled_without_any_evaluation()
    {
        await OpenAsync(verdict: null);

        Assert.Equal(TrainingReadiness.NotEvaluated, _vm.Readiness);
        Assert.False(_vm.StartTrainingCommand.CanExecute(null));
    }

    [Fact]
    public async Task Start_is_disabled_for_an_archived_project()
    {
        await OpenAsync(TestData.Project(1, archived: true));

        Assert.False(_vm.StartTrainingCommand.CanExecute(null));
    }

    [Fact]
    public async Task While_training_only_cancel_is_enabled()
    {
        await OpenAsync();
        Models(Model(9, 1, ModelState.Challenger));
        await _vm.RefreshCommand.ExecuteAsync(null);

        var running = await StartHeldAsync();

        Assert.True(_vm.IsTraining);
        Assert.True(_vm.CancelTrainingCommand.CanExecute(null));
        Assert.False(_vm.StartTrainingCommand.CanExecute(null));
        Assert.False(_vm.RefreshCommand.CanExecute(null));
        Assert.False(_vm.MakeChampionCommand.CanExecute(null));
        Assert.False(_vm.CanSelectProject);

        _training.TrainGate!.SetResult();
        await Within(running);
        Assert.False(_vm.IsTraining);
        Assert.True(_vm.StartTrainingCommand.CanExecute(null));
    }

    // ===== starting =====

    [Fact]
    public async Task By_default_the_training_starts_with_the_automatic_rule()
    {
        await OpenAsync();
        _vm.Seed = 77;
        _training.TrainResult = new TrainingRunResult(TrainingStatus.Done, 9, 1, ModelState.Champion, null);

        await _vm.StartTrainingCommand.ExecuteAsync(null);

        Assert.Equal([(1, new TrainingSettings(77, null))], _training.Trained);
        Assert.Null(_vm.ErrorMessage);
    }

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(20.1)]
    [InlineData(-0.1)]
    [InlineData(1.25)]
    public async Task With_the_automatic_rule_the_rate_left_in_the_field_is_not_judged_and_not_sent(double leftover)
    {
        await OpenAsync();
        _vm.IsMissRateLimited = true;
        _vm.MaxMissRatePercent = leftover;
        _vm.IsAutomaticThreshold = true;
        _training.TrainResult = new TrainingRunResult(TrainingStatus.Done, 9, 1, ModelState.Champion, null);

        await _vm.StartTrainingCommand.ExecuteAsync(null);

        Assert.Equal([(1, new TrainingSettings(TrainingRules.DefaultSeed, null))], _training.Trained);
        Assert.Null(_vm.ErrorMessage);
    }

    [Theory]
    [InlineData(int.MinValue)]
    [InlineData(-1)]
    public async Task With_the_automatic_rule_a_seed_that_cannot_be_used_is_refused_in_words_about_the_seed_alone(int seed)
    {
        await OpenAsync();
        _vm.Seed = seed;

        await _vm.StartTrainingCommand.ExecuteAsync(null);

        Assert.Empty(_training.Trained);
        Assert.Equal(TextKeys.TrainingErrorInvalidSeed + $"|{TrainingRules.MinSeed}|{TrainingRules.MaxSeed}", _vm.ErrorMessage);
    }

    [Theory]
    [InlineData(false, TextKeys.TrainingErrorInvalidSeed)]
    [InlineData(true, TextKeys.TrainingErrorInvalidSettings)]
    public async Task Settings_the_service_refuses_are_explained_in_the_words_of_the_mode(bool limited, string expectedKey)
    {
        await OpenAsync();
        _vm.IsMissRateLimited = limited;
        _training.TrainResult = new TrainingRunResult(TrainingStatus.InvalidSettings, null, null, null, null);

        await _vm.StartTrainingCommand.ExecuteAsync(null);

        Assert.StartsWith(expectedKey + "|", _vm.ErrorMessage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task While_training_neither_the_rule_nor_the_rate_can_be_changed()
    {
        await OpenAsync();
        _vm.IsMissRateLimited = true;
        Assert.True(_vm.CanEditMissRate);
        var changes = Changes(_vm);

        var running = await StartHeldAsync();

        Assert.False(_vm.CanEditMissRate);
        Assert.Contains(nameof(TrainingViewModel.CanEditMissRate), changes);

        _training.TrainGate!.SetResult();
        await Within(running);
        Assert.True(_vm.CanEditMissRate);
    }

    [Fact]
    public async Task A_green_gate_starts_at_once_with_the_settings_on_the_page()
    {
        await OpenAsync();
        _vm.Seed = 77;
        _vm.IsMissRateLimited = true;
        _vm.MaxMissRatePercent = 2.5;
        _training.TrainResult = new TrainingRunResult(TrainingStatus.Done, 9, 1, ModelState.Champion, null);

        await _vm.StartTrainingCommand.ExecuteAsync(null);

        Assert.Empty(_dialogs.Calls);
        Assert.Equal([(1, new TrainingSettings(77, 25))], _training.Trained);
        Assert.Equal(TextKeys.TrainingMessageDone + "|1|" + TextKeys.TrainingModelStateChampion, _vm.InfoMessage);
        Assert.Null(_vm.ErrorMessage);
    }

    [Fact]
    public async Task A_yellow_gate_asks_first_and_a_no_starts_nothing()
    {
        await OpenAsync(verdict: EvaluationVerdict.Yellow);
        _dialogs.Answer = false;

        await _vm.StartTrainingCommand.ExecuteAsync(null);

        var call = Assert.Single(_dialogs.Calls);
        Assert.Equal(TextKeys.TrainingConfirmWarningsTitle, call.Title);
        Assert.Equal(TextKeys.TrainingConfirmWarningsMessage, call.Message);
        Assert.Empty(_training.Trained);
    }

    [Fact]
    public async Task A_yellow_gate_confirmed_starts_the_training()
    {
        await OpenAsync(verdict: EvaluationVerdict.Yellow);
        _dialogs.Answer = true;

        await _vm.StartTrainingCommand.ExecuteAsync(null);

        Assert.Single(_dialogs.Calls);
        Assert.Single(_training.Trained);
    }

    [Theory]
    [InlineData(int.MinValue, 1.0)]
    [InlineData(-1, 1.0)]
    [InlineData(1, double.NaN)]
    [InlineData(1, 20.1)]
    [InlineData(1, -0.1)]
    [InlineData(1, 1.25)]
    public async Task Settings_that_cannot_be_used_are_refused_on_the_page(int seed, double missRate)
    {
        await OpenAsync();
        _vm.Seed = seed;
        _vm.IsMissRateLimited = true;
        _vm.MaxMissRatePercent = missRate;

        await _vm.StartTrainingCommand.ExecuteAsync(null);

        Assert.Empty(_training.Trained);
        Assert.StartsWith(TextKeys.TrainingErrorInvalidSettings + "|", _vm.ErrorMessage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_largest_values_are_accepted()
    {
        await OpenAsync();
        _vm.Seed = int.MaxValue;
        _vm.IsMissRateLimited = true;
        _vm.MaxMissRatePercent = 20;

        await _vm.StartTrainingCommand.ExecuteAsync(null);

        Assert.Equal([(1, new TrainingSettings(int.MaxValue, 200))], _training.Trained);
    }

    // ===== progress and stopping =====

    [Fact]
    public async Task Progress_shows_the_stage_the_fraction_and_the_elapsed_time()
    {
        await OpenAsync();
        Runs(Run(5, TrainingRunState.Running));
        _training.ProgressScript.Add(new TrainingProgress(TrainingStage.Preparing, 0, null));
        _training.ProgressScript.Add(new TrainingProgress(TrainingStage.SegformerFolds, 0.42, 5));

        var running = await StartHeldAsync();
        await SettledAsync();

        Assert.Equal(TextKeys.TrainingStageSegformerFolds, _vm.TrainingStageText);
        Assert.Equal(0.42, _vm.TrainingProgressValue);
        Assert.False(_vm.IsTrainingIndeterminate);
        Assert.Equal(TextKeys.TrainingElapsed + "|0:00:00", _vm.ElapsedText);

        // The run the window is running is shown as running, not as interrupted.
        Assert.Equal(TextKeys.TrainingRunStateRunning, Assert.Single(_vm.Runs).StateText);

        var changes = Changes(_vm);
        _time.Advance(TimeSpan.FromSeconds(65));
        Assert.Equal(TextKeys.TrainingElapsed + "|0:01:05", _vm.ElapsedText);
        await Within(WaitForAsync(() => changes.Contains(nameof(TrainingViewModel.ElapsedText))));

        _training.TrainGate!.SetResult();
        await Within(running);
        Assert.Equal(string.Empty, _vm.TrainingStageText);
        Assert.Equal(string.Empty, _vm.ElapsedText);
        Assert.Equal(0, _vm.TrainingProgressValue);
    }

    [Fact]
    public async Task The_stages_without_measurable_progress_show_an_indeterminate_bar()
    {
        await OpenAsync();
        _training.ProgressScript.Add(new TrainingProgress(TrainingStage.StartingServer, 0, 5));

        var running = await StartHeldAsync();

        Assert.True(_vm.IsTrainingIndeterminate);
        Assert.Equal(TextKeys.TrainingStageStartingServer, _vm.TrainingStageText);
        _training.TrainGate!.SetResult();
        await Within(running);
    }

    [Fact]
    public async Task Stopping_cancels_the_training_and_says_so()
    {
        await OpenAsync();
        var running = await StartHeldAsync();

        _vm.CancelTrainingCommand.Execute(null);
        await Within(running);

        Assert.True(_training.LastTrainToken.IsCancellationRequested);
        Assert.False(_vm.IsTraining);
        Assert.Equal(TextKeys.TrainingMessageCancelled, _vm.InfoMessage);
        Assert.Null(_vm.ErrorMessage);
    }

    [Fact]
    public async Task The_training_goes_on_while_the_user_visits_other_pages()
    {
        await OpenAsync();
        var running = await StartHeldAsync();
        var listsBefore = _projects.Calls.Count(c => c == nameof(IProjectService.ListAsync));

        // Coming back to the page while it runs changes nothing but the server pre-start.
        await _vm.OnNavigatedToAsync();

        Assert.True(_vm.IsTraining);
        Assert.False(_training.LastTrainToken.IsCancellationRequested);
        Assert.Equal(listsBefore, _projects.Calls.Count(c => c == nameof(IProjectService.ListAsync)));
        _training.TrainGate!.SetResult();
        await Within(running);
    }

    [Fact]
    public async Task Closing_the_window_cancels_the_training()
    {
        await OpenAsync();
        var running = await StartHeldAsync();

        _scope.Dispose();
        await Within(running);

        Assert.True(_training.LastTrainToken.IsCancellationRequested);
        Assert.False(_vm.IsTraining);
    }

    [Fact]
    public async Task Disposing_the_page_cancels_the_training()
    {
        await OpenAsync();
        var running = await StartHeldAsync();

        _vm.Dispose();
        await Within(running);

        Assert.True(_training.LastTrainToken.IsCancellationRequested);
    }

    // ===== outcomes =====

    [Fact]
    public async Task A_finished_training_reloads_the_lists_and_shows_the_new_model()
    {
        await OpenAsync();
        Models(Model(8, 1, ModelState.Champion));
        await _vm.RefreshCommand.ExecuteAsync(null);
        Assert.Equal(8, _vm.SelectedModel?.ModelId);

        _training.TrainResult = new TrainingRunResult(TrainingStatus.Done, 9, 2, ModelState.Challenger, null);
        _training.TrainGate = null;
        Models(Model(9, 2, ModelState.Challenger), Model(8, 1, ModelState.Champion));
        Runs(Run(6, TrainingRunState.Succeeded, version: 2));

        await _vm.StartTrainingCommand.ExecuteAsync(null);

        Assert.Equal([9L, 8L], _vm.Models.Select(m => m.ModelId));
        Assert.Equal(9, _vm.SelectedModel?.ModelId);
        Assert.Equal(TextKeys.TrainingRunStateSucceeded, Assert.Single(_vm.Runs).StateText);
        Assert.Equal(TextKeys.TrainingMessageDone + "|2|" + TextKeys.TrainingModelStateChallenger, _vm.InfoMessage);
    }

    [Theory]
    [InlineData(TrainingStatus.GateClosed, TextKeys.TrainingErrorGateClosed)]
    [InlineData(TrainingStatus.AlreadyRunning, TextKeys.TrainingErrorAlreadyRunning)]
    [InlineData(TrainingStatus.InspectionRunning, TextKeys.TrainingErrorInspectionRunning)]
    [InlineData(TrainingStatus.Superseded, TextKeys.TrainingErrorSuperseded)]
    [InlineData(TrainingStatus.DatasetChanged, TextKeys.TrainingErrorDatasetChanged)]
    [InlineData(TrainingStatus.NotEnoughData, TextKeys.TrainingErrorNotEnoughData)]
    [InlineData(TrainingStatus.DatasetUnreadable, TextKeys.TrainingErrorDatasetUnreadable)]
    [InlineData(TrainingStatus.TorchUnavailable, TextKeys.TrainingErrorTorchUnavailable)]
    [InlineData(TrainingStatus.WeightsUnavailable, TextKeys.TrainingErrorWeightsUnavailable)]
    [InlineData(TrainingStatus.OutOfMemory, TextKeys.TrainingErrorOutOfMemory)]
    [InlineData(TrainingStatus.OutputUnavailable, TextKeys.TrainingErrorOutputUnavailable)]
    [InlineData(TrainingStatus.ResultRejected, TextKeys.TrainingErrorResultRejected)]
    [InlineData(TrainingStatus.Failed, TextKeys.TrainingErrorFailed)]
    [InlineData(TrainingStatus.NotFound, TextKeys.DatasetErrorNotFound)]
    [InlineData(TrainingStatus.Archived, TextKeys.DatasetErrorArchived)]
    [InlineData(TrainingStatus.NotAuthorized, TextKeys.ErrorNotAuthorized)]
    public async Task A_training_that_ends_without_a_model_says_why(TrainingStatus status, string expected)
    {
        await OpenAsync();
        _training.TrainResult = new TrainingRunResult(status, null, null, null, null);

        await _vm.StartTrainingCommand.ExecuteAsync(null);

        Assert.Equal(expected, _vm.ErrorMessage);
        Assert.Null(_vm.InfoMessage);
        Assert.False(_vm.IsTraining);
    }

    [Fact]
    public async Task Too_many_images_names_the_limit()
    {
        await OpenAsync();
        _training.TrainResult = new TrainingRunResult(TrainingStatus.TooManyImages, null, null, null, null);

        await _vm.StartTrainingCommand.ExecuteAsync(null);

        Assert.Equal(TextKeys.TrainingErrorTooManyImages + "|" + TrainingRules.MaxImages, _vm.ErrorMessage);
    }

    [Fact]
    public async Task A_server_that_cannot_be_used_shows_the_server_message()
    {
        await OpenAsync();
        _training.Exception = new MlServerException(MlErrorKind.NotInstalled);
        _training.ThrowOnCall = nameof(ITrainingService.TrainAsync);

        await _vm.StartTrainingCommand.ExecuteAsync(null);

        Assert.Equal(TextKeys.ForMlError(MlErrorKind.NotInstalled), _vm.ErrorMessage);
        Assert.False(_vm.IsTraining);
    }

    [Fact]
    public async Task A_database_error_shows_a_generic_message()
    {
        await OpenAsync();
        _training.Exception = new DataAccessException("x", new InvalidOperationException());
        _training.ThrowOnCall = nameof(ITrainingService.TrainAsync);

        await _vm.StartTrainingCommand.ExecuteAsync(null);

        Assert.Equal(TextKeys.ErrorDatabase, _vm.ErrorMessage);
        Assert.DoesNotContain("x", _vm.ErrorMessage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_session_is_kept_alive_while_the_training_runs_and_released_when_it_ends()
    {
        await OpenAsync();
        Assert.Equal(0, _guard.KeepAliveRequests);

        var running = await StartHeldAsync();
        Assert.Equal(1, _guard.KeptAlive);

        _training.TrainGate!.SetResult();
        await Within(running);

        Assert.Equal(0, _guard.KeptAlive);
        Assert.Equal(1, _guard.KeepAliveRequests);
    }

    [Fact]
    public async Task A_training_that_throws_releases_the_session_too()
    {
        await OpenAsync();
        _training.Exception = new MlServerException(MlErrorKind.NotInstalled);
        _training.ThrowOnCall = nameof(ITrainingService.TrainAsync);

        await _vm.StartTrainingCommand.ExecuteAsync(null);

        Assert.Equal(1, _guard.KeepAliveRequests);
        Assert.Equal(0, _guard.KeptAlive);
    }

    /// <summary>
    /// A training that ends as not authorized has the session checked. Were its handles still held
    /// then, the window would lock itself "for work that must not be stopped" although no work is
    /// left, instead of going to the login screen.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Nothing_holds_the_session_or_the_computer_when_the_session_is_checked_after_the_training_ended(bool reloadRefusedToo)
    {
        await OpenAsync();
        _training.TrainResult = new TrainingRunResult(TrainingStatus.NotAuthorized, null, null, null, null);
        if (reloadRefusedToo)
        {
            // The lists read again right after the training are refused as well.
            _training.DuringTraining = (_, _) =>
            {
                _training.RunsResult = new TrainingRunListResult(DatasetStatus.NotAuthorized, []);
                _training.ModelsResult = new TrainingModelListResult(DatasetStatus.NotAuthorized, []);
                return Task.CompletedTask;
            };
        }

        _guard.KeptAliveAtVerify.Clear();
        var awakeAtVerify = new List<int>();
        var trainingAtVerify = new List<bool>();
        _guard.OnVerify = () =>
        {
            awakeAtVerify.Add(_awake.Held);
            trainingAtVerify.Add(_vm.IsTraining);
        };

        await _vm.StartTrainingCommand.ExecuteAsync(null);

        Assert.Equal(TextKeys.ErrorNotAuthorized, _vm.ErrorMessage);
        Assert.NotEmpty(_guard.KeptAliveAtVerify);
        Assert.All(_guard.KeptAliveAtVerify, held => Assert.Equal(0, held));
        Assert.All(awakeAtVerify, held => Assert.Equal(0, held));
        Assert.All(trainingAtVerify, Assert.False);
        Assert.Equal((1, 1), (_guard.KeepAliveRequests, _awake.Requests));
    }

    // ===== a training is never stopped by a time limit =====

    [Fact]
    public async Task The_computer_is_kept_awake_exactly_while_the_training_runs()
    {
        await OpenAsync();
        Assert.Equal(0, _awake.Requests);

        var running = await StartHeldAsync();
        Assert.Equal(1, _awake.Held);

        _training.TrainResult = new TrainingRunResult(TrainingStatus.Done, 9, 1, ModelState.Champion, null);
        _training.TrainGate!.SetResult();
        await Within(running);

        Assert.Equal(0, _awake.Held);
        Assert.Equal(1, _awake.Requests);
    }

    [Fact]
    public async Task A_training_that_fails_lets_the_computer_sleep_again()
    {
        await OpenAsync();
        _training.TrainResult = new TrainingRunResult(TrainingStatus.OutOfMemory, null, null, null, null);

        await _vm.StartTrainingCommand.ExecuteAsync(null);

        Assert.Equal(1, _awake.Requests);
        Assert.Equal(0, _awake.Held);
    }

    [Fact]
    public async Task A_training_that_is_stopped_lets_the_computer_sleep_again()
    {
        await OpenAsync();
        var running = await StartHeldAsync();
        Assert.Equal(1, _awake.Held);

        _vm.CancelTrainingCommand.Execute(null);
        await Within(running);

        Assert.Equal(TextKeys.TrainingMessageCancelled, _vm.InfoMessage);
        Assert.Equal(0, _awake.Held);
        Assert.Equal(0, _guard.KeptAlive);
    }

    [Theory]
    [InlineData("server")]
    [InlineData("database")]
    public async Task A_training_that_throws_lets_the_computer_sleep_again(string failure)
    {
        await OpenAsync();
        _training.Exception = failure == "server"
            ? new MlServerException(MlErrorKind.NotInstalled)
            : new DataAccessException("x", new InvalidOperationException());
        _training.ThrowOnCall = nameof(ITrainingService.TrainAsync);

        await _vm.StartTrainingCommand.ExecuteAsync(null);

        Assert.Equal(1, _awake.Requests);
        Assert.Equal(0, _awake.Held);
    }

    [Fact]
    public async Task A_training_that_does_not_start_asks_nothing_of_the_computer()
    {
        await OpenAsync(verdict: EvaluationVerdict.Yellow);
        _dialogs.Answer = false;

        await _vm.StartTrainingCommand.ExecuteAsync(null);

        Assert.Equal(0, _awake.Requests);
        Assert.Equal(0, _guard.KeepAliveRequests);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_training_is_given_a_way_to_wait_for_a_new_session_that_reaches_the_session_guard(bool renewed)
    {
        await OpenAsync();
        _guard.RenewResult = renewed;
        bool? answer = null;
        CancellationToken trainingToken = default;
        _training.DuringTraining = async (renewSession, token) =>
        {
            // What the service does when the database refuses its result for want of a session.
            trainingToken = token;
            answer = await renewSession!(token);
        };

        await _vm.StartTrainingCommand.ExecuteAsync(null);

        Assert.NotNull(Assert.Single(_training.RenewCallbacks));
        Assert.Equal(renewed, answer);
        Assert.Equal(1, _guard.RenewCalls);
        Assert.Equal(trainingToken, Assert.Single(_guard.RenewTokens));

        // Asked while the training still held the session and kept the computer awake.
        Assert.Equal([1], _guard.KeptAliveAtRenew);
        Assert.Equal(0, _guard.KeptAlive);
    }

    [Fact]
    public async Task The_wait_for_a_new_session_ends_as_refused_when_the_training_is_stopped()
    {
        await OpenAsync();
        _guard.RenewGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _guard.RenewResult = true;
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool? answer = null;
        _training.DuringTraining = async (renewSession, token) =>
        {
            var wait = renewSession!(token);
            waiting.TrySetResult();
            answer = await wait;
        };

        var running = _vm.StartTrainingCommand.ExecuteAsync(null);
        await Within(waiting.Task);
        await Within(WaitForAsync(() => _guard.RenewCalls == 1));
        _vm.CancelTrainingCommand.Execute(null);
        await Within(running);

        // Never an exception: a cancelled wait is "no new session".
        Assert.False(answer);
        Assert.False(_vm.IsTraining);
    }

    [Fact]
    public async Task A_session_guard_that_throws_reaches_whoever_waits_for_the_answer()
    {
        await OpenAsync();
        _guard.RenewException = new InvalidOperationException("broken promise");
        Exception? seen = null;
        _training.DuringTraining = async (renewSession, token) =>
        {
            try
            {
                await renewSession!(token);
            }
            catch (InvalidOperationException ex)
            {
                seen = ex;
            }
        };

        await _vm.StartTrainingCommand.ExecuteAsync(null);

        Assert.NotNull(seen);
    }

    /// <summary>
    /// The shell view-model, which is the session guard, belongs to the UI thread, and the
    /// service may ask for a new session from a thread of the pool: the question is put on the
    /// thread the page was created on.
    /// </summary>
    [Fact]
    public void The_session_guard_is_asked_on_the_thread_of_the_page_whatever_thread_the_service_asks_from() => DispatcherLikeContext.Run(async () =>
    {
        var uiThread = Environment.CurrentManagedThreadId;
        using var vm = Create();
        _projects.ListResult = new ProjectListResult(DatasetStatus.Done, [TestData.Project(1)]);
        Gate(EvaluationVerdict.Green);
        await vm.OnNavigatedToAsync();
        _guard.RenewResult = true;
        bool? answer = null;
        var askedFrom = 0;
        _training.DuringTraining = (renewSession, token) => Task.Run(
            async () =>
            {
                askedFrom = Environment.CurrentManagedThreadId;
                answer = await renewSession!(token);
            },
            CancellationToken.None);

        await vm.StartTrainingCommand.ExecuteAsync(null);

        Assert.True(answer);
        Assert.NotEqual(uiThread, askedFrom);
        Assert.Equal([uiThread], _guard.RenewThreads);
    });

    [Fact]
    public async Task A_history_that_cannot_be_refreshed_during_the_training_does_not_hide_its_result()
    {
        await OpenAsync();
        _training.ProgressScript.Add(new TrainingProgress(TrainingStage.PatchcoreFolds, 0.1, 5));
        _training.Exception = new DataAccessException("x", new InvalidOperationException());
        _training.ThrowOnCall = nameof(ITrainingService.ListRunsAsync);

        var listed = _training.Calls.Count(call => call == nameof(ITrainingService.ListRunsAsync));

        var running = await StartHeldAsync();

        // The refresh of the history failed: logged, with nothing on the page and the page not held busy.
        Assert.Equal(listed + 1, _training.Calls.Count(call => call == nameof(ITrainingService.ListRunsAsync)));
        Assert.Null(_vm.ErrorMessage);
        Assert.False(_vm.IsBusy);
        Assert.True(_vm.IsTraining);

        _training.Exception = null;
        _training.TrainResult = new TrainingRunResult(TrainingStatus.Done, 9, 1, ModelState.Champion, null);
        Models(Model(9, 1, ModelState.Champion));
        _training.TrainGate!.SetResult();
        await Within(running);

        Assert.Null(_vm.ErrorMessage);
        Assert.Equal(TextKeys.TrainingMessageDone + "|1|" + TextKeys.TrainingModelStateChampion, _vm.InfoMessage);
        Assert.Equal(9, _vm.SelectedModel?.ModelId);
    }

    [Fact]
    public async Task The_reload_after_the_training_waits_for_a_detail_still_loading()
    {
        Models(Model(8, 2, ModelState.Champion), Model(7, 1, ModelState.Archived));
        await OpenAsync();
        var running = await StartHeldAsync();

        // The user looks at another model during the training, and its details are slow to arrive.
        var detail = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _training.DetailGate = detail;
        _vm.SelectedModel = _vm.Models[1];
        Assert.True(_vm.IsBusy);

        _training.TrainResult = new TrainingRunResult(TrainingStatus.Done, 9, 3, ModelState.Challenger, null);
        Models(Model(9, 3, ModelState.Challenger), Model(8, 2, ModelState.Champion), Model(7, 1, ModelState.Archived));
        _training.TrainGate!.SetResult();

        // Time for the training to return to the page. It stays "training" while the page is
        // busy, so nothing can be started in between, and the lists are not read yet.
        await Task.Delay(100);
        Assert.False(running.IsCompleted);
        Assert.True(_vm.IsTraining);
        Assert.False(_vm.StartTrainingCommand.CanExecute(null));
        Assert.Equal(2, _vm.Models.Count);

        detail.SetResult();
        await Within(running);

        Assert.False(_vm.IsTraining);
        Assert.Equal([9L, 8L, 7L], _vm.Models.Select(m => m.ModelId));
        Assert.Equal(9, _vm.SelectedModel?.ModelId);
        Assert.Equal(TextKeys.CommonSentences + "|" + TextKeys.TrainingModelVersion + "|3|" + TextKeys.TrainingModelStateChallenger, _vm.ModelTitleText);
        Assert.Equal(TextKeys.TrainingMessageDone + "|3|" + TextKeys.TrainingModelStateChallenger, _vm.InfoMessage);
    }

    /// <summary>
    /// A detail is loading when the training ends, and models are chosen before and after that
    /// moment. All of them wait for the page, and each resumes in a step of its own, as under a
    /// dispatcher: a choice can resume between the moment the end of the training finds the page
    /// free and the moment it would go on. (Of three waiters the runtime resumes the second
    /// first, then the third, then the first.) The end of the training and the reload must
    /// therefore happen in the very step that found the page free; started after it, the reload
    /// was skipped as busy and the page kept the old lists under a "done" message.
    /// </summary>
    [Fact]
    public void With_continuations_queued_like_a_dispatcher_the_reload_after_the_training_is_not_skipped() => DispatcherLikeContext.Run(async () =>
    {
        Models(Model(8, 4, ModelState.Champion), Model(7, 3, ModelState.Archived), Model(6, 2, ModelState.Archived), Model(5, 1, ModelState.Archived));
        await OpenAsync();
        _training.ProgressScript.Add(new TrainingProgress(TrainingStage.PatchcoreFolds, 0.1, 5));
        Runs(Run(5, TrainingRunState.Running));
        _training.TrainGate = new TaskCompletionSource();
        var running = _vm.StartTrainingCommand.ExecuteAsync(null);
        await Within(_training.TrainStarted.Task);

        var first = new TaskCompletionSource();
        _training.DetailGate = first;
        _vm.SelectedModel = _vm.Models[1];
        Assert.True(_vm.IsBusy);
        _vm.SelectedModel = _vm.Models[2];

        _training.TrainResult = new TrainingRunResult(TrainingStatus.Done, 9, 5, ModelState.Challenger, null);
        Models(Model(9, 5, ModelState.Challenger), Model(8, 4, ModelState.Champion), Model(7, 3, ModelState.Archived), Model(6, 2, ModelState.Archived), Model(5, 1, ModelState.Archived));
        Runs(Run(5, TrainingRunState.Succeeded, version: 5));
        _training.TrainGate.SetResult();
        await Task.Delay(100);
        Assert.True(_vm.IsTraining);
        _vm.SelectedModel = _vm.Models[3];
        Assert.Equal([8L, 7L], _training.RequestedModels);

        // The first detail arrives; whatever loads next (the last choice, or the reload) is slow too.
        var second = new TaskCompletionSource();
        first.SetResult();
        _training.DetailGate = second;
        await Task.Delay(100);
        Assert.True(_vm.IsBusy);
        Assert.False(running.IsCompleted);

        second.SetResult();
        await Within(running);
        await Within(WaitForAsync(() => !_vm.IsBusy));

        Assert.False(_vm.IsTraining);
        Assert.Equal([9L, 8L, 7L, 6L, 5L], _vm.Models.Select(m => m.ModelId));
        Assert.Equal(9, _vm.SelectedModel?.ModelId);
        Assert.Equal(9, _training.RequestedModels[^1]);
        Assert.DoesNotContain(6L, _training.RequestedModels);
        Assert.Equal(TextKeys.CommonSentences + "|" + TextKeys.TrainingModelVersion + "|5|" + TextKeys.TrainingModelStateChallenger, _vm.ModelTitleText);
        Assert.Equal(TextKeys.TrainingRunStateSucceeded, Assert.Single(_vm.Runs).StateText);
        Assert.Equal(TextKeys.TrainingMessageDone + "|5|" + TextKeys.TrainingModelStateChallenger, _vm.InfoMessage);
    });

    [Fact]
    public void With_continuations_queued_like_a_dispatcher_the_last_model_chosen_is_the_one_shown() => DispatcherLikeContext.Run(async () =>
    {
        Models(Model(9, 3, ModelState.Challenger), Model(8, 2, ModelState.Champion), Model(7, 1, ModelState.Archived));
        await OpenAsync();

        var first = new TaskCompletionSource();
        _training.DetailGate = first;
        _vm.SelectedModel = _vm.Models[0];
        _vm.SelectedModel = _vm.Models[2];
        _vm.SelectedModel = _vm.Models[0];
        _vm.SelectedModel = _vm.Models[2];
        first.SetResult();
        await Within(WaitForAsync(() => !_vm.IsBusy && _training.RequestedModels.Count >= 3));
        await Task.Delay(50);

        // The choices in between were replaced before they were loaded.
        Assert.Equal([8L, 9L, 7L], _training.RequestedModels);
        Assert.Equal(TextKeys.CommonSentences + "|" + TextKeys.TrainingModelVersion + "|1|" + TextKeys.TrainingModelStateArchived, _vm.ModelTitleText);
    });

    [Fact]
    public async Task A_model_chosen_while_the_page_is_busy_is_loaded_when_the_page_is_free()
    {
        Models(Model(9, 3, ModelState.Challenger), Model(8, 2, ModelState.Champion), Model(7, 1, ModelState.Archived));
        await OpenAsync();
        Assert.Equal([8L], _training.RequestedModels);

        var detail = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _training.DetailGate = detail;
        _vm.SelectedModel = _vm.Models[0];
        Assert.True(_vm.IsBusy);

        // A second choice before the first one answered: it is the one that must end up on the page.
        _vm.SelectedModel = _vm.Models[2];
        Assert.Equal([8L, 9L], _training.RequestedModels);

        detail.SetResult();
        await Within(WaitForAsync(() => _training.RequestedModels.Count == 3));
        await SettledAsync();

        Assert.Equal([8L, 9L, 7L], _training.RequestedModels);
        Assert.Equal(7, _vm.SelectedModel?.ModelId);
        Assert.Equal(TextKeys.CommonSentences + "|" + TextKeys.TrainingModelVersion + "|1|" + TextKeys.TrainingModelStateArchived, _vm.ModelTitleText);
    }

    // ===== lists =====

    [Fact]
    public async Task A_model_shows_its_numbers_with_their_intervals()
    {
        Models(Model(9, 3, ModelState.Champion, current: false));

        await OpenAsync();

        var item = Assert.Single(_vm.Models);
        Assert.Equal(TextKeys.TrainingModelVersion + "|3", item.VersionText);
        Assert.Equal(TextKeys.TrainingModelStateChampion, item.StateText);
        Assert.Equal(TextKeys.TrainingModelTestImages + "|76|60|16", item.TestImagesText);

        // 75/76 = 98.68%, interval [92.88%, 99.97%]: the lower bound rounded down, the upper one up.
        Assert.Equal(TextKeys.TrainingModelAccuracy + "|98.68|92.88|99.97", item.AccuracyText);
        Assert.Equal(TextKeys.TrainingModelMissed + "|0|16|0|0|20.6", item.MissedText);
        Assert.Equal(TextKeys.TrainingModelFalseRejects + "|1|60|1.67|0.04|8.94", item.FalseRejectsText);
        Assert.Equal(TextKeys.TrainingModelAuroc + "|0.9990", item.AurocText);
        Assert.Equal(TextKeys.TrainingModelDatasetChanged, item.DatasetChangedText);
        Assert.True(item.IsDatasetChanged);
        Assert.Equal(item.AccuracyText, _vm.ModelAccuracyText);
    }

    [Fact]
    public async Task The_detail_shows_each_defect_type_and_the_validation()
    {
        Models(Model(9, 1, ModelState.Challenger));

        await OpenAsync();

        Assert.Equal([TextKeys.TrainingDefectTypeLine + "|Scratch|10|10|9|0.6100"], _vm.DefectTypeLines);
        Assert.Equal(TextKeys.TrainingValidationImages + "|304|240|64|5", _vm.ValidationLines[0]);
        Assert.Equal(TextKeys.TrainingValidationAuroc + "|0.9980|0.9700|0.9850|0.9900", _vm.ValidationLines[1]);
        Assert.Equal(TextKeys.TrainingValidationThreshold + "|0.3700|1|0|5", _vm.ModelThresholdText);
        Assert.True(_vm.HasReport);

        // An old report (engine 0.6.0) has no trade-off; 5 of 240 rejected is no reason to warn.
        Assert.Empty(_vm.TradeoffRows);
        Assert.False(_vm.HasTradeoff);
        Assert.Null(_vm.FalseRejectWarningText);
    }

    /// <summary>One model whose report is <paramref name="root"/>.</summary>
    private void ModelWithReport(System.Text.Json.Nodes.JsonObject root)
    {
        var model = Model(9, 1, ModelState.Challenger);
        _training.ModelsResult = new TrainingModelListResult(DatasetStatus.Done, [model]);
        var report = TrainingReportJson.TryParse(root.ToJsonString());
        Assert.NotNull(report);
        _training.Details[9] = new TrainingModelDetailResult(DatasetStatus.Done, model, report);
    }

    [Theory]
    [InlineData(24, true)]
    [InlineData(23, false)]
    [InlineData(240, true)]
    [InlineData(0, false)]
    public async Task The_page_warns_from_ten_percent_of_good_parts_rejected_in_validation(int falseRejects, bool warns)
    {
        // An old report: the warning needs only the numbers every report has. 24 of 240 is exactly 10%.
        var root = TrainingTestReports.ExampleNode();
        root["validation"]!["false_rejects"] = falseRejects;
        ModelWithReport(root);

        await OpenAsync();

        if (warns)
        {
            Assert.Equal(
                TextKeys.TrainingFalseRejectWarning + $"|{falseRejects}|240|{TrainingTexts.Percent(falseRejects / 240d, System.Globalization.CultureInfo.InvariantCulture)}",
                _vm.FalseRejectWarningText);
        }
        else
        {
            Assert.Null(_vm.FalseRejectWarningText);
        }
    }

    [Theory]
    [InlineData(TrainingRules.MaxMissRatePermille, TextKeys.TrainingFalseRejectWarningAtMaximum)]
    [InlineData(TrainingRules.MaxMissRatePermille - 1, TextKeys.TrainingFalseRejectWarning)]
    public async Task The_warning_advises_a_higher_rate_only_below_the_maximum(int missRatePermille, string expectedKey)
    {
        var root = TrainingTestReports.ExampleNode();
        root["validation"]!["false_rejects"] = 120;
        root["validation"]!["max_miss_rate_permille"] = missRatePermille;
        ModelWithReport(root);

        await OpenAsync();

        Assert.Equal(expectedKey + "|120|240|50", _vm.FalseRejectWarningText);
    }

    [Theory]
    [InlineData(24, true)]
    [InlineData(23, false)]
    public async Task With_the_automatic_rule_the_warning_does_not_advise_a_higher_rate(int falseRejects, bool warns)
    {
        // There is no rate to raise: the advice is about the data, and about choosing a limit.
        // The table is that of models which separate badly at every threshold, so that the one in
        // use is still the best by the automatic rule (1 missed of 64 and these rejects of 240).
        var root = TrainingTestReports.ExampleNodeBalanced();
        var validation = root["validation"]!;
        validation["false_rejects"] = falseRejects;
        validation["balanced"]!["false_rejects"] = falseRejects;
        var tradeoff = validation["tradeoff"]!.AsArray();
        for (var i = 0; i < tradeoff.Count; i++)
        {
            tradeoff[i]!["false_rejects"] = i switch { < 3 => falseRejects + 10, < 5 => falseRejects, 5 => falseRejects - 1, _ => falseRejects - 2 };
        }

        ModelWithReport(root);

        await OpenAsync();

        Assert.Equal(warns ? TextKeys.TrainingFalseRejectWarningAutomatic + $"|{falseRejects}|240|10" : null, _vm.FalseRejectWarningText);
    }

    [Fact]
    public void Each_rule_has_its_own_warning()
    {
        Assert.Equal(TextKeys.TrainingFalseRejectWarningAutomatic, TrainingTexts.FalseRejectWarning(null));
        Assert.Equal(TextKeys.TrainingFalseRejectWarning, TrainingTexts.FalseRejectWarning(0));
        Assert.Equal(TextKeys.TrainingFalseRejectWarning, TrainingTexts.FalseRejectWarning(TrainingRules.MaxMissRatePermille - 1));
        Assert.Equal(TextKeys.TrainingFalseRejectWarningAtMaximum, TrainingTexts.FalseRejectWarning(TrainingRules.MaxMissRatePermille));
    }

    [Fact]
    public void The_warning_limit_is_ten_percent()
    {
        static TrainingValidation Validation(int ok, int falseRejects) =>
            new(5, ok + 10, ok, 10, 0.9, new ModelAurocs(0.9, 0.9, 0.9), 0.5, 10, 0, falseRejects);

        Assert.Equal(10, TrainingRules.FalseRejectWarningPercent);
        Assert.True(TrainingRules.RejectsManyGoodParts(Validation(305, 31)));
        Assert.False(TrainingRules.RejectsManyGoodParts(Validation(305, 30)));
        Assert.True(TrainingRules.RejectsManyGoodParts(Validation(10, 1)));
        Assert.False(TrainingRules.RejectsManyGoodParts(Validation(0, 0)));
    }

    [Fact]
    public async Task The_tradeoff_table_lists_every_rate_and_marks_the_one_used()
    {
        ModelWithReport(TrainingTestReports.ExampleNodeWithTradeoff());

        await OpenAsync();

        Assert.True(_vm.HasTradeoff);
        Assert.Equal(7, _vm.TradeoffRows.Count);
        Assert.Equal(
            [
                TextKeys.TrainingTradeoffRate + "|0",
                TextKeys.TrainingTradeoffRate + "|0.5",
                TextKeys.TrainingTradeoffRateUsed + "|1",
                TextKeys.TrainingTradeoffRate + "|2",
                TextKeys.TrainingTradeoffRate + "|3",
                TextKeys.TrainingTradeoffRate + "|5",
                TextKeys.TrainingTradeoffRate + "|10",
            ],
            _vm.TradeoffRows.Select(r => r.RateText));
        Assert.Equal([false, false, true, false, false, false, false], _vm.TradeoffRows.Select(r => r.IsUsed));

        var row = _vm.TradeoffRows[5];
        Assert.Equal(TextKeys.TrainingTradeoffCount + "|3|64", row.MissedText);
        Assert.Equal(TextKeys.TrainingTradeoffCountPercent + "|1|240|0.42", row.FalseRejectsText);
        Assert.Equal("0.5500", row.ThresholdText);
        Assert.Equal(TextKeys.TrainingTradeoffRowName + "|" + string.Join("|", row.RateText, row.MissedText, row.FalseRejectsText, row.ThresholdText), row.Name);
        Assert.Equal(TextKeys.TrainingTradeoffCountPercent + "|5|240|2.08", _vm.TradeoffRows[2].FalseRejectsText);

        // A report of engine 0.9.0 does not say what the automatic rule would have chosen.
        Assert.DoesNotContain(_vm.TradeoffRows, r => r.IsAutomatic);
    }

    [Fact]
    public async Task For_a_model_trained_with_a_rate_the_table_starts_with_the_automatic_rule_unmarked()
    {
        ModelWithReport(TrainingTestReports.ExampleNodeWithRule());

        await OpenAsync();

        Assert.Equal(8, _vm.TradeoffRows.Count);
        Assert.Equal(
            [
                TextKeys.TrainingTradeoffAutomatic,
                TextKeys.TrainingTradeoffRate + "|0",
                TextKeys.TrainingTradeoffRate + "|0.5",
                TextKeys.TrainingTradeoffRateUsed + "|1",
                TextKeys.TrainingTradeoffRate + "|2",
                TextKeys.TrainingTradeoffRate + "|3",
                TextKeys.TrainingTradeoffRate + "|5",
                TextKeys.TrainingTradeoffRate + "|10",
            ],
            _vm.TradeoffRows.Select(r => r.RateText));
        Assert.Equal([false, false, false, true, false, false, false, false], _vm.TradeoffRows.Select(r => r.IsUsed));
        Assert.Equal([true, false, false, false, false, false, false, false], _vm.TradeoffRows.Select(r => r.IsAutomatic));

        var automatic = _vm.TradeoffRows[0];
        Assert.Null(automatic.Row);
        Assert.Equal(TextKeys.TrainingTradeoffCount + "|1|64", automatic.MissedText);
        Assert.Equal(TextKeys.TrainingTradeoffCountPercent + "|1|240|0.42", automatic.FalseRejectsText);
        Assert.Equal("0.4100", automatic.ThresholdText);
        Assert.Equal(
            TextKeys.TrainingTradeoffRowName + "|" + string.Join("|", automatic.RateText, automatic.MissedText, automatic.FalseRejectsText, automatic.ThresholdText),
            automatic.Name);
        Assert.Equal(TextKeys.TrainingValidationThreshold + "|0.3700|1|0|5", _vm.ModelThresholdText);
    }

    [Fact]
    public async Task For_a_model_trained_with_the_automatic_rule_its_row_is_the_one_marked()
    {
        ModelWithReport(TrainingTestReports.ExampleNodeBalanced());

        await OpenAsync();

        Assert.True(_vm.HasTradeoff);
        Assert.Equal(8, _vm.TradeoffRows.Count);
        Assert.Equal(
            [
                TextKeys.TrainingTradeoffAutomaticUsed,
                TextKeys.TrainingTradeoffRate + "|0",
                TextKeys.TrainingTradeoffRate + "|0.5",
                TextKeys.TrainingTradeoffRate + "|1",
                TextKeys.TrainingTradeoffRate + "|2",
                TextKeys.TrainingTradeoffRate + "|3",
                TextKeys.TrainingTradeoffRate + "|5",
                TextKeys.TrainingTradeoffRate + "|10",
            ],
            _vm.TradeoffRows.Select(r => r.RateText));
        Assert.Equal([true, false, false, false, false, false, false, false], _vm.TradeoffRows.Select(r => r.IsUsed));
        Assert.Equal(TextKeys.TrainingValidationThresholdAutomatic + "|0.4100|1|1", _vm.ModelThresholdText);
        Assert.Null(_vm.FalseRejectWarningText);
    }

    [Fact]
    public async Task Another_model_without_a_tradeoff_clears_the_table()
    {
        ModelWithReport(TrainingTestReports.ExampleNodeWithTradeoff());
        await OpenAsync();
        Assert.True(_vm.HasTradeoff);

        _training.Details[9] = new TrainingModelDetailResult(DatasetStatus.Done, _vm.Models[0].Model, null);
        await _vm.RefreshCommand.ExecuteAsync(null);
        await SettledAsync();

        Assert.False(_vm.HasTradeoff);
        Assert.Empty(_vm.TradeoffRows);
        Assert.Null(_vm.FalseRejectWarningText);
    }

    [Fact]
    public async Task A_model_without_a_readable_report_still_shows_its_numbers()
    {
        var model = Model(9, 1, ModelState.Challenger);
        _training.ModelsResult = new TrainingModelListResult(DatasetStatus.Done, [model]);
        _training.Details[9] = new TrainingModelDetailResult(DatasetStatus.Done, model, null);

        await OpenAsync();

        Assert.True(_vm.HasModelDetail);
        Assert.False(_vm.HasReport);
        Assert.Empty(_vm.DefectTypeLines);
        Assert.NotEmpty(_vm.ModelAccuracyText);
        Assert.Equal(TextKeys.TrainingErrorReportUnreadable, _vm.ErrorMessage);
    }

    [Fact]
    public async Task Choosing_another_model_loads_its_detail()
    {
        Models(Model(9, 2, ModelState.Challenger), Model(8, 1, ModelState.Champion));
        await OpenAsync();

        _vm.SelectedModel = _vm.Models[0];
        await SettledAsync();

        Assert.Equal([8L, 9L], _training.RequestedModels);
        Assert.Equal(TextKeys.CommonSentences + "|" + TextKeys.TrainingModelVersion + "|2|" + TextKeys.TrainingModelStateChallenger, _vm.ModelTitleText);
    }

    [Fact]
    public async Task The_runs_show_state_settings_duration_and_error()
    {
        Runs(
            Run(3, TrainingRunState.Failed, error: TrainingErrorCodes.OutOfMemory, verdict: EvaluationVerdict.Yellow),
            Run(2, TrainingRunState.Succeeded, version: 1),
            Run(1, TrainingRunState.Abandoned));

        await OpenAsync();

        var failed = _vm.Runs[0];
        Assert.Equal(TextKeys.TrainingRunStateFailed, failed.StateText);
        Assert.Equal(TextKeys.TrainingErrorOutOfMemory, failed.ErrorText);
        Assert.Equal(TextKeys.TrainingRunDuration + "|0:30:34", failed.DurationText);
        Assert.Equal(TextKeys.TrainingRunSettings + "|1|1|76", failed.SettingsText);
        Assert.Equal(TextKeys.TrainingRunWarnings + "|2", failed.WarningsText);
        Assert.Null(failed.ModelText);

        Assert.Equal(TextKeys.TrainingRunModel + "|1", _vm.Runs[1].ModelText);
        Assert.Null(_vm.Runs[1].ErrorText);
        Assert.Equal(TextKeys.TrainingRunStateAbandoned, _vm.Runs[2].StateText);
    }

    [Fact]
    public async Task A_run_with_the_automatic_rule_says_so_in_place_of_a_rate()
    {
        Runs(
            Run(2, TrainingRunState.Succeeded, version: 1) with { MaxMissRatePermille = null, Seed = 7 },
            Run(1, TrainingRunState.Failed) with { MaxMissRatePermille = 0 });

        await OpenAsync();

        Assert.Equal(TextKeys.TrainingRunSettingsAutomatic + "|7|76", _vm.Runs[0].SettingsText);

        // A limit of zero is a limit, not the automatic rule.
        Assert.Equal(TextKeys.TrainingRunSettings + "|1|0|76", _vm.Runs[1].SettingsText);
    }

    [Fact]
    public async Task A_running_run_this_window_does_not_run_is_shown_as_interrupted()
    {
        Runs(Run(5, TrainingRunState.Running));

        await OpenAsync();

        var run = Assert.Single(_vm.Runs);
        Assert.True(run.IsInterrupted);
        Assert.False(run.IsRunningElsewhere);
        Assert.Equal(TextKeys.TrainingRunStateInterrupted, run.StateText);
        Assert.Null(run.DurationText);
    }

    [Fact]
    public async Task A_running_run_whose_application_is_alive_is_shown_as_running_in_another_window()
    {
        Runs(Run(5, TrainingRunState.Running, live: true));

        await OpenAsync();

        var run = Assert.Single(_vm.Runs);
        Assert.True(run.IsRunningElsewhere);
        Assert.False(run.IsInterrupted);
        Assert.Equal(TextKeys.TrainingRunStateRunningElsewhere, run.StateText);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_run_this_window_is_running_is_shown_as_running_and_another_one_never_is(bool live)
    {
        await OpenAsync();
        _training.ProgressScript.Add(new TrainingProgress(TrainingStage.PatchcoreFolds, 0.1, 5));

        // Run 5 is the page's own; run 4 is still "running" in the database but not here.
        Runs(Run(5, TrainingRunState.Running, live: true), Run(4, TrainingRunState.Running, live: live));

        var running = await StartHeldAsync();
        await Within(WaitForAsync(() => _vm.Runs.Count == 2));

        Assert.Equal(TextKeys.TrainingRunStateRunning, _vm.Runs[0].StateText);
        Assert.False(_vm.Runs[0].IsRunningElsewhere);
        Assert.False(_vm.Runs[0].IsInterrupted);
        Assert.Equal(live ? TextKeys.TrainingRunStateRunningElsewhere : TextKeys.TrainingRunStateInterrupted, _vm.Runs[1].StateText);

        // Once this window no longer runs it, a run the database still has as running is not "running" here.
        _training.TrainGate!.SetResult();
        await Within(running);
        Assert.Equal(TextKeys.TrainingRunStateRunningElsewhere, _vm.Runs[0].StateText);
    }

    [Theory]
    [InlineData(TrainingRunState.Succeeded, TextKeys.TrainingRunStateSucceeded)]
    [InlineData(TrainingRunState.Failed, TextKeys.TrainingRunStateFailed)]
    [InlineData(TrainingRunState.Cancelled, TextKeys.TrainingRunStateCancelled)]
    [InlineData(TrainingRunState.Abandoned, TextKeys.TrainingRunStateAbandoned)]
    public void A_run_that_has_ended_is_shown_by_its_state_alone(TrainingRunState state, string expected)
    {
        foreach (var own in new[] { true, false })
        {
            var item = new TrainingRunItemViewModel(Run(5, state, live: true), own, _localizer);

            Assert.Equal(expected, item.StateText);
            Assert.False(item.IsInterrupted);
            Assert.False(item.IsRunningElsewhere);
        }
    }

    [Fact]
    public async Task An_unknown_error_code_is_shown_as_a_generic_failure()
    {
        Runs(Run(3, TrainingRunState.Failed, error: "something_new"));

        await OpenAsync();

        Assert.Equal(TextKeys.TrainingErrorFailed, Assert.Single(_vm.Runs).ErrorText);
    }

    // ===== the target statement =====

    [Fact]
    public async Task The_target_is_met_only_when_the_lower_bound_reaches_it()
    {
        // 400 of 400 right: the lower bound is 99.08%, over a 99% target.
        Models(Model(9, 1, ModelState.Champion, tp: 100, fn: 0, fp: 0, tn: 300));

        await OpenAsync();

        Assert.True(_vm.IsTargetMet);
        Assert.Equal(TextKeys.TrainingTargetMet + "|99|99.08", _vm.ModelTargetText);
    }

    [Fact]
    public async Task A_high_accuracy_on_a_small_test_set_does_not_meet_the_target()
    {
        // 75 of 76 right is 98.68%, but 76 images can never support 99%: at least 368 are needed.
        Models(Model(9, 1, ModelState.Champion));

        await OpenAsync();

        Assert.False(_vm.IsTargetMet);
        Assert.Equal(TextKeys.TrainingTargetTestSetTooSmall + "|99|98.68|92.88|99.97|76|368", _vm.ModelTargetText);
    }

    [Fact]
    public async Task A_large_test_set_with_a_low_bound_under_the_target_says_it_is_not_supported()
    {
        // 990 of 1000 right is exactly 99%, but its lower bound is under 99%.
        Models(Model(9, 1, ModelState.Champion, tp: 495, fn: 5, fp: 5, tn: 495));

        await OpenAsync();

        Assert.False(_vm.IsTargetMet);
        Assert.StartsWith(TextKeys.TrainingTargetNotSupported + "|99|99|98.", _vm.ModelTargetText, StringComparison.Ordinal);
    }

    // ===== champion =====

    [Fact]
    public async Task Making_a_champion_asks_first_then_reloads()
    {
        Models(Model(9, 2, ModelState.Challenger), Model(8, 1, ModelState.Champion));
        await OpenAsync();
        _vm.SelectedModel = _vm.Models[0];
        await SettledAsync();
        Assert.True(_vm.MakeChampionCommand.CanExecute(null));
        _training.OnChampion = () => Models(Model(9, 2, ModelState.Champion), Model(8, 1, ModelState.Archived));

        await _vm.MakeChampionCommand.ExecuteAsync(null);

        var call = Assert.Single(_dialogs.Calls);
        Assert.Equal(TextKeys.TrainingChampionConfirmTitle, call.Title);
        Assert.Equal(TextKeys.TrainingChampionConfirmMessage + "|2", call.Message);
        Assert.Equal([(1, 9L)], _training.Champions);
        Assert.Equal(9, _vm.SelectedModel?.ModelId);
        Assert.True(_vm.SelectedModel?.IsChampion);
        Assert.Equal(TextKeys.TrainingMessageChampion + "|2", _vm.InfoMessage);
        Assert.False(_vm.MakeChampionCommand.CanExecute(null));
    }

    [Fact]
    public async Task Declining_the_confirmation_changes_nothing()
    {
        Models(Model(9, 2, ModelState.Challenger));
        await OpenAsync();
        _dialogs.Answer = false;

        await _vm.MakeChampionCommand.ExecuteAsync(null);

        Assert.Empty(_training.Champions);
    }

    [Fact]
    public async Task The_champion_cannot_be_made_champion_again_nor_a_model_of_an_archived_project()
    {
        Models(Model(8, 1, ModelState.Champion));
        await OpenAsync();
        Assert.False(_vm.MakeChampionCommand.CanExecute(null));

        Models(Model(9, 2, ModelState.Challenger));
        await OpenAsync(TestData.Project(1, archived: true));
        Assert.Equal(9, _vm.SelectedModel?.ModelId);
        Assert.False(_vm.MakeChampionCommand.CanExecute(null));
    }

    [Fact]
    public async Task A_champion_the_database_refuses_shows_why()
    {
        Models(Model(9, 2, ModelState.Challenger));
        await OpenAsync();
        _training.ChampionStatus = DatasetStatus.NotFound;

        await _vm.MakeChampionCommand.ExecuteAsync(null);

        Assert.Equal(TextKeys.DatasetErrorNotFound, _vm.ErrorMessage);
        Assert.Null(_vm.InfoMessage);
    }

    // ===== language =====

    [Fact]
    public async Task Changing_the_language_rebuilds_every_text()
    {
        Models(Model(9, 1, ModelState.Champion));
        Runs(Run(1, TrainingRunState.Succeeded, version: 1));
        await OpenAsync();

        _localizer.Suffix = "#ro";
        _localizer.RaiseLanguageChanged();

        Assert.EndsWith("#ro", _vm.Models[0].StateText, StringComparison.Ordinal);
        Assert.EndsWith("#ro", _vm.Runs[0].StateText, StringComparison.Ordinal);
        Assert.EndsWith("#ro", _vm.ReadinessText, StringComparison.Ordinal);
        Assert.Equal(9, _vm.SelectedModel?.ModelId);
    }

    private static async Task WaitForAsync(Func<bool> condition)
    {
        while (!condition())
        {
            await Task.Delay(5);
        }
    }
}
