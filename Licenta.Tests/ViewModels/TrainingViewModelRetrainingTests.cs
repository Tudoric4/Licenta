using Licenta.Core.Auth;
using Licenta.Core.Data;
using Licenta.Core.Dataset;
using Licenta.Core.Evaluation;
using Licenta.Core.Inspection;
using Licenta.Core.Ml;
using Licenta.Core.Retraining;
using Licenta.Core.Training;
using Licenta.Core.Ui;
using Licenta.Core.ViewModels;
using Licenta.Tests.Dataset;
using Licenta.Tests.Evaluation;
using Licenta.Tests.Fakes;
using Licenta.Tests.Training;

namespace Licenta.Tests.ViewModels;

/// <summary>The re-training card of the Training page and the automatic start (docs/feedback.md).</summary>
public sealed class TrainingViewModelRetrainingTests : IDisposable
{
    private readonly FakeProjectService _projects = new();
    private readonly FakeDatasetEvaluationService _evaluation = new();
    private readonly FakeTrainingService _training = new();
    private readonly FakeRetrainingService _retraining = new();
    private readonly FakeDialogService _dialogs = new();
    private readonly FakeMlServerHost _server = new();
    private readonly FakeSessionGuard _guard = new();
    private readonly FakeSystemAwake _awake = new();
    private readonly FakeSessionContext _session = new(new AuthenticatedUser(1, "Admin.User", Role.Admin));
    private readonly InspectionActivity _inspection = new();
    private readonly FakeLocalizer _localizer = new();
    private readonly ProjectSelection _selection = new();
    private readonly ManualTimeProvider _time = new();
    private readonly ViewScope _scope = new();
    private readonly ListLoggerProvider _logs = new();
    private readonly DatasetViewModel _dataset;
    private readonly TrainingViewModel _vm;

    public TrainingViewModelRetrainingTests()
    {
        _dataset = new DatasetViewModel(
            new FakeProjectService(), new FakeDatasetService(), new FakeDatasetEvaluationService(), new FakeCameraService(),
            new FakeFilePicker(), new FakeDialogService(), _guard, new ProjectSelection(), _localizer, _scope, _logs.CreateLogger<DatasetViewModel>());
        _vm = Create();
    }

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

    private static async Task Within(Task task) => await task.WaitAsync(TimeSpan.FromSeconds(30));

    private static TrainingModelSummary Model(long id, int version, ModelState state) =>
        new(id, version, state, 100 + id, new DateTime(2026, 5, 1, 10, 0, 0, DateTimeKind.Utc), "Admin.User", TrainingMetrics.FromConfusion(16, 0, 1, 59), 9990, "0.6.0", true);

    private void Models(params TrainingModelSummary[] models)
    {
        _training.ModelsResult = new TrainingModelListResult(DatasetStatus.Done, models);
        foreach (var model in models)
        {
            _training.Details[model.ModelId] = new TrainingModelDetailResult(DatasetStatus.Done, model, TrainingReportJson.TryParse(TrainingTestReports.ExampleJson));
        }
    }

    private void Queue(params RetrainingQueueItem[] items) => _retraining.QueueResult = new RetrainingQueueResult(DatasetStatus.Done, items);

    private static RetrainingQueueItem Due(int projectId = 1, int pending = 50, int threshold = 50) =>
        new(projectId, "P" + projectId, threshold, pending, pending >= threshold && threshold > 0);

    private static TestMetrics Metrics(int tp, int fn, int fp, int tn) => new(tp, fn, fp, tn, null, null, null);

    /// <summary>Opens the page on project 1, which has a Champion (version 1) unless told otherwise.</summary>
    private async Task OpenAsync(bool champion = true, bool archived = false)
    {
        _projects.ListResult = new ProjectListResult(DatasetStatus.Done, [TestData.Project(1, archived: archived)]);
        _projects.TypesResult = new DefectTypeListResult(DatasetStatus.Done, [TestData.Type(1, 1, "Scratch")]);
        _evaluation.ListResult = new EvaluationHistoryResult(DatasetStatus.Done, [TrainingGateTests.Item(1, EvaluationVerdict.Green, true)]);
        Models(champion ? Model(8, 1, ModelState.Champion) : Model(8, 1, ModelState.Challenger));
        if (_retraining.QueueResult.Projects.Count == 0 && champion)
        {
            Queue(new RetrainingQueueItem(1, "P1", 50, 3, false));
        }

        await _vm.OnNavigatedToAsync();
        Assert.False(_vm.IsBusy);
    }

    private async Task<Task> RetrainHeldAsync()
    {
        _retraining.RunGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var running = _vm.RetrainNowCommand.ExecuteAsync(null);
        await Within(_retraining.RunStarted.Task);
        return running;
    }

    // ===== the card =====

    [Fact]
    public async Task The_card_is_shown_only_for_a_project_with_a_champion()
    {
        await OpenAsync(champion: false);

        Assert.False(_vm.HasChampion);
        Assert.False(_vm.ShowRetraining);
        Assert.False(_vm.RetrainNowCommand.CanExecute(null));
        Assert.False(_vm.SaveRetrainThresholdCommand.CanExecute(null));
    }

    [Fact]
    public async Task The_card_shows_the_queue_the_threshold_and_the_history()
    {
        _retraining.ListResult = new RetrainingListResult(DatasetStatus.Done,
        [
            new RetrainingSummary(5, RetrainingState.Done, RetrainingTrigger.Threshold, 50, new DateTime(2026, 5, 2, 8, 0, 0, DateTimeKind.Utc), null, "Admin.User",
                RetrainingDecision.Kept, RetrainingKeptReason.MoreMissedDefects, null, 1, 2, Metrics(16, 0, 1, 59), Metrics(15, 1, 0, 60)),
            new RetrainingSummary(4, RetrainingState.Failed, RetrainingTrigger.Admin, 1, new DateTime(2026, 5, 1, 8, 0, 0, DateTimeKind.Utc), null, "Admin.User",
                null, null, "evaluation_red", 1, null, null, null),
        ]);

        await OpenAsync();

        Assert.True(_vm.HasChampion);
        Assert.True(_vm.ShowRetraining);
        Assert.Equal($"{TextKeys.RetrainQueue}|3|50", _vm.RetrainQueueText);
        Assert.Equal(50, _vm.RetrainThreshold);
        Assert.True(_vm.HasRetrainings);
        Assert.Equal(2, _vm.Retrainings.Count);

        var kept = _vm.Retrainings[0];
        Assert.Equal($"{TextKeys.RetrainItemTitle}|{TextKeys.RetrainTriggerThreshold}|{TextKeys.RetrainDecisionKept}", kept.Title);
        Assert.Equal(TextKeys.RetrainReasonMoreMissed, kept.ReasonText);
        Assert.Equal($"{TextKeys.RetrainItemChampion}|1|75|76|0|16", kept.ChampionText);
        Assert.Equal($"{TextKeys.RetrainItemChallenger}|2|75|76|1|16", kept.ChallengerText);
        Assert.Equal($"{TextKeys.RetrainItemFeedback}|50", kept.FeedbackText);
        Assert.StartsWith(TextKeys.RetrainItemStarted + "|", kept.StartedText, StringComparison.Ordinal);
        Assert.EndsWith("|Admin.User", kept.StartedText, StringComparison.Ordinal);

        var failed = _vm.Retrainings[1];
        Assert.True(failed.IsFailed);
        Assert.Equal($"{TextKeys.RetrainItemTitle}|{TextKeys.RetrainTriggerAdmin}|{TextKeys.RetrainStateFailed}", failed.Title);
        Assert.Equal(TextKeys.RetrainErrorEvaluationRed, failed.ReasonText);
        Assert.Null(failed.ChampionText);
        Assert.Null(failed.ChallengerText);
    }

    [Fact]
    public async Task A_threshold_of_zero_says_the_automatic_start_is_off()
    {
        Queue(new RetrainingQueueItem(1, "P1", 0, 1, false));

        await OpenAsync();

        Assert.Equal($"{TextKeys.RetrainQueueOff}|1", _vm.RetrainQueueText);
        Assert.Equal(0, _vm.RetrainThreshold);
    }

    // ===== the threshold =====

    [Theory]
    [InlineData(-1)]
    [InlineData(10_001)]
    [InlineData(int.MinValue)]
    public async Task A_threshold_out_of_range_is_refused_before_the_database(int threshold)
    {
        await OpenAsync();
        _vm.RetrainThreshold = threshold;

        await _vm.SaveRetrainThresholdCommand.ExecuteAsync(null);

        Assert.Equal($"{TextKeys.RetrainErrorThreshold}|0|10000", _vm.ErrorMessage);
        Assert.Empty(_retraining.Thresholds);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(10_000)]
    public async Task A_valid_threshold_is_saved_and_the_queue_read_again(int threshold)
    {
        await OpenAsync();
        Queue(new RetrainingQueueItem(1, "P1", threshold, 3, false));
        _vm.RetrainThreshold = threshold;

        await _vm.SaveRetrainThresholdCommand.ExecuteAsync(null);

        Assert.Equal([(1, threshold)], _retraining.Thresholds);
        Assert.Equal($"{TextKeys.RetrainThresholdSaved}|{threshold}", _vm.InfoMessage);
        Assert.Null(_vm.ErrorMessage);
        Assert.Equal(threshold, _vm.RetrainThreshold);
    }

    [Fact]
    public async Task A_threshold_the_database_refuses_shows_the_range()
    {
        await OpenAsync();
        _retraining.ThresholdStatus = DatasetStatus.InvalidInput;
        _vm.RetrainThreshold = 10;

        await _vm.SaveRetrainThresholdCommand.ExecuteAsync(null);

        Assert.Equal($"{TextKeys.RetrainErrorThreshold}|0|10000", _vm.ErrorMessage);
    }

    [Fact]
    public async Task A_threshold_refused_for_rights_says_so()
    {
        await OpenAsync();
        _retraining.ThresholdStatus = DatasetStatus.NotAuthorized;

        await _vm.SaveRetrainThresholdCommand.ExecuteAsync(null);

        Assert.Equal(TextKeys.ErrorNotAuthorized, _vm.ErrorMessage);
    }

    // ===== retrain now =====

    [Fact]
    public async Task Retrain_now_asks_first_and_does_nothing_when_declined()
    {
        await OpenAsync();
        _dialogs.Answer = false;

        await _vm.RetrainNowCommand.ExecuteAsync(null);

        var call = Assert.Single(_dialogs.Calls);
        Assert.Equal(TextKeys.RetrainConfirmTitle, call.Title);
        Assert.Equal($"{TextKeys.RetrainConfirmMessage}|{TestData.Project(1).Name}", call.Message);
        Assert.Empty(_retraining.Runs);
        Assert.False(_vm.IsTraining);
    }

    [Fact]
    public async Task Retrain_now_runs_as_admin_then_reloads_and_says_who_is_the_champion()
    {
        await OpenAsync();
        var queueReads = _retraining.QueueCalls;
        _retraining.RunResult = new RetrainingResult(RetrainingStatus.Done, RetrainingDecision.Promoted, null, 1, 2);

        await _vm.RetrainNowCommand.ExecuteAsync(null);

        Assert.Equal([(1, RetrainingTrigger.Admin)], _retraining.Runs);
        Assert.NotNull(Assert.Single(_retraining.RenewCallbacks));
        Assert.Equal($"{TextKeys.RetrainPromoted}|2|1", _vm.InfoMessage);
        Assert.Null(_vm.ErrorMessage);
        Assert.True(_retraining.QueueCalls > queueReads);
        Assert.False(_vm.IsTraining);
        Assert.False(_vm.IsRetraining);
        Assert.Equal(0, _guard.KeptAlive);
        Assert.Equal(0, _awake.Held);
    }

    [Theory]
    [InlineData(RetrainingKeptReason.MoreMissedDefects, TextKeys.RetrainReasonMoreMissed)]
    [InlineData(RetrainingKeptReason.NotBetter, TextKeys.RetrainReasonNotBetter)]
    public async Task A_kept_champion_says_why(RetrainingKeptReason reason, string key)
    {
        await OpenAsync();
        _retraining.RunResult = new RetrainingResult(RetrainingStatus.Done, RetrainingDecision.Kept, reason, 1, 2);

        await _vm.RetrainNowCommand.ExecuteAsync(null);

        Assert.Equal($"{TextKeys.RetrainKept}|1|{key}|2", _vm.InfoMessage);
    }

    [Theory]
    [InlineData(RetrainingStatus.NoChampion, TextKeys.RetrainErrorNoChampion)]
    [InlineData(RetrainingStatus.NotDue, TextKeys.RetrainErrorNotDue)]
    [InlineData(RetrainingStatus.AlreadyRunning, TextKeys.TrainingErrorAlreadyRunning)]
    [InlineData(RetrainingStatus.InspectionRunning, TextKeys.RetrainErrorInspectionRunning)]
    [InlineData(RetrainingStatus.EvaluationRed, TextKeys.RetrainErrorEvaluationRed)]
    [InlineData(RetrainingStatus.EvaluationFailed, TextKeys.RetrainErrorEvaluationFailed)]
    [InlineData(RetrainingStatus.ChampionUnavailable, TextKeys.RetrainErrorChampionUnavailable)]
    [InlineData(RetrainingStatus.Superseded, TextKeys.RetrainErrorSuperseded)]
    [InlineData(RetrainingStatus.Failed, TextKeys.RetrainErrorFailed)]
    [InlineData(RetrainingStatus.NotAuthorized, TextKeys.ErrorNotAuthorized)]
    [InlineData(RetrainingStatus.NotFound, TextKeys.DatasetErrorNotFound)]
    [InlineData(RetrainingStatus.Archived, TextKeys.DatasetErrorArchived)]
    public async Task Each_failure_has_its_message(RetrainingStatus status, string key)
    {
        await OpenAsync();
        _retraining.RunResult = new RetrainingResult(status);

        await _vm.RetrainNowCommand.ExecuteAsync(null);

        Assert.Equal(key, _vm.ErrorMessage);
        Assert.Null(_vm.InfoMessage);
    }

    [Fact]
    public async Task A_training_that_failed_inside_the_re_training_says_why()
    {
        await OpenAsync();
        _retraining.RunResult = new RetrainingResult(RetrainingStatus.TrainingFailed, Training: TrainingStatus.NotEnoughData);

        await _vm.RetrainNowCommand.ExecuteAsync(null);

        Assert.Equal($"{TextKeys.RetrainErrorTraining}|{TextKeys.TrainingErrorNotEnoughData}", _vm.ErrorMessage);
    }

    [Fact]
    public async Task A_failure_of_the_ml_server_is_generic_and_logged()
    {
        await OpenAsync();
        _retraining.Exception = new MlServerException(MlErrorKind.NotInstalled);
        _retraining.ThrowOnCall = nameof(IRetrainingService.RunAsync);

        await _vm.RetrainNowCommand.ExecuteAsync(null);

        Assert.Equal(TextKeys.ForMlError(MlErrorKind.NotInstalled), _vm.ErrorMessage);
        Assert.NotEmpty(_logs.Entries);
        Assert.False(_vm.IsTraining);
    }

    [Fact]
    public async Task A_failure_of_the_database_is_generic()
    {
        await OpenAsync();
        _retraining.Exception = new DataAccessException("Database call failed.", new InvalidOperationException());
        _retraining.ThrowOnCall = nameof(IRetrainingService.RunAsync);

        await _vm.RetrainNowCommand.ExecuteAsync(null);

        Assert.Equal(TextKeys.ErrorDatabase, _vm.ErrorMessage);
    }

    // ===== while it runs =====

    [Fact]
    public async Task While_it_runs_it_holds_the_session_and_the_computer_and_shows_its_stage()
    {
        await OpenAsync();
        _retraining.ProgressScript.Add(new RetrainingProgress(RetrainingStage.EvaluatingDataset, 0.5));
        var queueCallsBefore = _retraining.QueueCalls;
        var running = await RetrainHeldAsync();

        Assert.True(_vm.IsRetraining);
        Assert.True(_vm.IsTraining);
        Assert.Equal(1, _guard.KeptAlive);
        Assert.Equal(1, _awake.Held);
        Assert.Equal(TextKeys.RetrainStageEvaluating, _vm.TrainingStageText);
        Assert.False(_vm.IsTrainingIndeterminate);
        Assert.Equal(0.5, _vm.TrainingProgressValue);
        Assert.True(_vm.CancelTrainingCommand.CanExecute(null));
        Assert.False(_vm.CanSelectProject);

        // Once recorded, the card of the project was read again: the queue and the list are current while it runs.
        await Within(_vm.RetrainingCardRefresh);
        Assert.Equal(queueCallsBefore + 1, _retraining.QueueCalls);

        _retraining.RunGate!.SetResult();
        await Within(running);
        Assert.Equal(0, _guard.KeptAlive);
        Assert.Equal(0, _awake.Held);
        Assert.Equal(string.Empty, _vm.TrainingStageText);
    }

    [Fact]
    public async Task The_training_stage_uses_the_texts_of_a_training()
    {
        await OpenAsync();
        _retraining.ProgressScript.Add(new RetrainingProgress(RetrainingStage.Training, null, new TrainingProgress(TrainingStage.PatchcoreFolds, 0.25, null)));
        var running = await RetrainHeldAsync();

        Assert.Equal($"{TextKeys.RetrainStageTraining}|{TrainingTexts.Stage(TrainingStage.PatchcoreFolds)}", _vm.TrainingStageText);
        Assert.Equal(0.25, _vm.TrainingProgressValue);

        _retraining.RunGate!.SetResult();
        await Within(running);
    }

    [Fact]
    public async Task Stop_cancels_the_re_training()
    {
        await OpenAsync();
        var running = await RetrainHeldAsync();

        _vm.CancelTrainingCommand.Execute(null);
        await Within(running);

        Assert.Equal(TextKeys.RetrainCancelled, _vm.InfoMessage);
        Assert.False(_vm.IsRetraining);
        Assert.False(_vm.IsTraining);
    }

    [Fact]
    public async Task A_re_training_and_a_training_exclude_each_other()
    {
        await OpenAsync();
        var running = await RetrainHeldAsync();

        Assert.False(_vm.StartTrainingCommand.CanExecute(null));
        Assert.False(_vm.RetrainNowCommand.CanExecute(null));
        await _vm.StartTrainingCommand.ExecuteAsync(null);
        Assert.Empty(_training.Trained);

        _retraining.RunGate!.SetResult();
        await Within(running);

        // And the other way round.
        _training.TrainGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var training = _vm.StartTrainingCommand.ExecuteAsync(null);
        await Within(_training.TrainStarted.Task);

        Assert.False(_vm.RetrainNowCommand.CanExecute(null));
        await _vm.RetrainNowCommand.ExecuteAsync(null);
        Assert.Single(_retraining.Runs);

        _training.TrainGate.SetResult();
        await Within(training);
    }

    // ===== the champion =====

    [Fact]
    public async Task An_archived_model_can_be_made_champion_again()
    {
        await OpenAsync();
        Models(Model(9, 2, ModelState.Champion), Model(8, 1, ModelState.Archived));
        await _vm.RefreshCommand.ExecuteAsync(null);
        _vm.SelectedModel = _vm.Models.Single(m => m.ModelId == 8);
        for (var i = 0; i < 10_000 && _vm.IsBusy; i++)
        {
            await Task.Yield();
        }

        Assert.True(_vm.MakeChampionCommand.CanExecute(null));

        await _vm.MakeChampionCommand.ExecuteAsync(null);

        Assert.Single(_dialogs.Calls);
        Assert.Equal([(1, 8L)], _training.Champions);
    }

    // ===== the automatic start =====

    [Fact]
    public async Task The_first_due_project_starts_by_itself_and_says_so()
    {
        Queue(new RetrainingQueueItem(2, "P2", 50, 10, false), Due(3, 60, 50), Due(4));

        await _vm.CheckAsync();
        await Within(_vm.RetrainingRun);

        Assert.Equal([(3, RetrainingTrigger.Threshold)], _retraining.Runs);
        Assert.Empty(_dialogs.Calls);
    }

    [Fact]
    public async Task The_automatic_start_is_announced_while_it_runs()
    {
        Queue(Due(3, 60, 50));
        _retraining.RunGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await _vm.CheckAsync();

        Assert.Equal($"{TextKeys.RetrainAutoStarted}|P3|60|50", _vm.InfoMessage);
        Assert.True(_vm.IsRetraining);
        Assert.Equal(1, _guard.KeptAlive);
        Assert.Equal(1, _awake.Held);

        _retraining.RunGate.SetResult();
        await Within(_vm.RetrainingRun);
        Assert.False(_vm.IsTraining);
    }

    [Fact]
    public async Task Nothing_starts_when_no_project_is_due()
    {
        Queue(new RetrainingQueueItem(2, "P2", 50, 10, false));

        await _vm.CheckAsync();

        Assert.Equal(1, _retraining.QueueCalls);
        Assert.Empty(_retraining.Runs);
    }

    public enum Blocker
    {
        Operator,
        Locked,
        Inspecting,
        Evaluating,
        Cancelled,
        WindowClosing,
    }

    [Theory]
    [InlineData(Blocker.Operator)]
    [InlineData(Blocker.Locked)]
    [InlineData(Blocker.Inspecting)]
    [InlineData(Blocker.Evaluating)]
    [InlineData(Blocker.Cancelled)]
    [InlineData(Blocker.WindowClosing)]
    public async Task Each_condition_alone_keeps_the_automatic_start_from_starting(Blocker blocker)
    {
        Queue(Due());
        using var cancelled = new CancellationTokenSource();
        IDisposable? inspecting = null;
        switch (blocker)
        {
            case Blocker.Operator:
                _session.CurrentUser = new AuthenticatedUser(2, "Op.User", Role.Operator);
                break;
            case Blocker.Locked:
                _guard.IsLocked = true;
                break;
            case Blocker.Inspecting:
                inspecting = _inspection.Enter();
                break;
            case Blocker.Evaluating:
                typeof(DatasetViewModel).GetProperty(nameof(DatasetViewModel.IsEvaluating))!.SetValue(_dataset, true);
                break;
            case Blocker.Cancelled:
                await cancelled.CancelAsync();
                break;
            case Blocker.WindowClosing:
                _scope.Dispose();
                break;
        }

        await _vm.CheckAsync(cancelled.Token);

        Assert.Equal(0, _retraining.QueueCalls);
        Assert.Empty(_retraining.Runs);
        Assert.False(_vm.IsTraining);
        inspecting?.Dispose();
    }

    [Fact]
    public async Task A_training_in_this_window_keeps_the_automatic_start_from_starting()
    {
        await OpenAsync();
        Queue(Due());
        _training.TrainGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var training = _vm.StartTrainingCommand.ExecuteAsync(null);
        await Within(_training.TrainStarted.Task);
        var queueReads = _retraining.QueueCalls;

        await _vm.CheckAsync();

        Assert.Equal(queueReads, _retraining.QueueCalls);
        Assert.Empty(_retraining.Runs);
        _training.TrainGate.SetResult();
        await Within(training);
    }

    [Fact]
    public async Task A_re_training_in_this_window_is_not_started_twice()
    {
        Queue(Due());
        _retraining.RunGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await _vm.CheckAsync();

        await _vm.CheckAsync();

        Assert.Single(_retraining.Runs);
        _retraining.RunGate.SetResult();
        await Within(_vm.RetrainingRun);
    }

    [Fact]
    public async Task A_busy_page_keeps_the_automatic_start_from_starting()
    {
        await OpenAsync();
        Queue(Due());
        _retraining.QueueGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var refresh = _vm.RefreshCommand.ExecuteAsync(null);
        Assert.True(_vm.IsBusy);
        var queueReads = _retraining.QueueCalls;

        await _vm.CheckAsync();

        Assert.Equal(queueReads, _retraining.QueueCalls);
        Assert.Empty(_retraining.Runs);
        _retraining.QueueGate.SetResult();
        await Within(refresh);
    }

    [Fact]
    public async Task Two_checks_at_once_ask_the_queue_once()
    {
        Queue(Due());
        _retraining.QueueGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var first = _vm.CheckAsync();
        var second = _vm.CheckAsync();
        _retraining.QueueGate.SetResult();
        await Within(first);
        await Within(second);
        await Within(_vm.RetrainingRun);

        Assert.Equal(1, _retraining.QueueCalls);
        Assert.Single(_retraining.Runs);
    }

    [Fact]
    public async Task Something_started_while_the_queue_was_read_wins()
    {
        Queue(Due());
        _retraining.QueueGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var check = _vm.CheckAsync();
        using (_inspection.Enter())
        {
            _retraining.QueueGate.SetResult();
            await Within(check);
        }

        Assert.Empty(_retraining.Runs);
    }

    [Fact]
    public async Task A_refused_automatic_start_is_not_repeated_until_the_queue_of_that_project_changes()
    {
        Queue(Due(1, 50, 50));
        _retraining.RunResult = new RetrainingResult(RetrainingStatus.EvaluationRed);

        await _vm.CheckAsync();
        await Within(_vm.RetrainingRun);
        Assert.Equal(TextKeys.RetrainErrorEvaluationRed, _vm.ErrorMessage);

        // The same queue: not again.
        await _vm.CheckAsync();
        await Within(_vm.RetrainingRun);
        Assert.Single(_retraining.Runs);

        // One more confirmed picture: tried again.
        Queue(Due(1, 51, 50));
        await _vm.CheckAsync();
        await Within(_vm.RetrainingRun);
        Assert.Equal(2, _retraining.Runs.Count);
    }

    [Fact]
    public async Task A_defect_of_the_application_in_an_automatic_start_is_shown_and_never_escapes()
    {
        Queue(Due(1, 50, 50));
        _retraining.Exception = new InvalidOperationException("A defect.");
        _retraining.ThrowOnCall = nameof(IRetrainingService.RunAsync);

        await _vm.CheckAsync();
        await Within(_vm.RetrainingRun);

        Assert.True(_vm.RetrainingRun.IsCompletedSuccessfully);
        Assert.Equal(TextKeys.RetrainErrorFailed, _vm.ErrorMessage);
        Assert.Null(_vm.InfoMessage);
        Assert.False(_vm.IsTraining);
        Assert.True(_logs.Contains(3005));

        // Not started again by itself until the queue of the project changes.
        await _vm.CheckAsync();
        await Within(_vm.RetrainingRun);
        Assert.Single(_retraining.Runs);
    }

    [Fact]
    public async Task A_refused_project_does_not_hide_the_next_due_one()
    {
        Queue(Due(1), Due(2));
        _retraining.RunResult = new RetrainingResult(RetrainingStatus.Failed);

        await _vm.CheckAsync();
        await Within(_vm.RetrainingRun);
        await _vm.CheckAsync();
        await Within(_vm.RetrainingRun);

        Assert.Equal([(1, RetrainingTrigger.Threshold), (2, RetrainingTrigger.Threshold)], _retraining.Runs);
    }

    [Fact]
    public async Task A_failed_queue_read_is_only_logged()
    {
        _retraining.Exception = new DataAccessException("Database call failed.", new InvalidOperationException());
        _retraining.ThrowOnCall = nameof(IRetrainingService.ListQueueAsync);

        await _vm.CheckAsync();

        Assert.Empty(_retraining.Runs);
        Assert.Null(_vm.ErrorMessage);
        Assert.NotEmpty(_logs.Entries);
    }

    [Fact]
    public void With_continuations_queued_like_a_dispatcher_an_automatic_start_never_overlaps_a_training() => DispatcherLikeContext.Run(async () =>
    {
        using var vm = Create();
        _projects.ListResult = new ProjectListResult(DatasetStatus.Done, [TestData.Project(1)]);
        _evaluation.ListResult = new EvaluationHistoryResult(DatasetStatus.Done, [TrainingGateTests.Item(1, EvaluationVerdict.Green, true)]);
        Models(Model(8, 1, ModelState.Champion));
        Queue(Due());
        await vm.OnNavigatedToAsync();

        // The queue answers only after a training was started by hand.
        _retraining.QueueGate = new TaskCompletionSource();
        var check = vm.CheckAsync();
        _training.TrainGate = new TaskCompletionSource();
        var training = vm.StartTrainingCommand.ExecuteAsync(null);
        await Within(_training.TrainStarted.Task);
        _retraining.QueueGate.SetResult();
        await Within(check);

        Assert.Empty(_retraining.Runs);
        Assert.True(vm.IsTraining);
        Assert.False(vm.IsRetraining);

        _training.TrainGate.SetResult();
        await Within(training);

        // Once the training is over, the next check starts it.
        await vm.CheckAsync();
        await Within(vm.RetrainingRun);
        Assert.Single(_retraining.Runs);
        Assert.False(vm.IsTraining);
    });
}
