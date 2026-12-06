using Licenta.Core.Data;
using Licenta.Core.Dataset;
using Licenta.Core.Feedback;
using Licenta.Core.Inspection;
using Licenta.Core.Storage;
using Licenta.Core.Training;
using Licenta.Core.Ui;
using Licenta.Core.ViewModels;
using Licenta.Tests.Fakes;

namespace Licenta.Tests.ViewModels;

/// <summary>The operator's OK / NOK on the Inspection page and the quick Brush (docs/feedback.md).</summary>
public sealed class InspectionViewModelFeedbackTests : IDisposable
{
    private readonly FakeInspectionService _service = new();
    private readonly FakeFeedbackService _feedback = new();
    private readonly FakeRetrainingTrigger _trigger = new();
    private readonly FakeFilePicker _files = new() { Folder = @"C:\parts" };
    private readonly FakeCameraService _camera = new();
    private readonly FakeMlServerHost _server = new();
    private readonly FakeSessionGuard _guard = new();
    private readonly FakeSystemAwake _awake = new();
    private readonly FakeUserActivity _activity = new();
    private readonly InspectionActivity _inspecting = new();
    private readonly ManualTimeProvider _time = new();
    private readonly FakeLocalizer _localizer = new();
    private readonly ViewScope _scope = new();
    private readonly ListLoggerProvider _logs = new();
    private readonly InspectionViewModel _vm;

    public InspectionViewModelFeedbackTests()
    {
        _service.Projects.Add(new InspectionProject(1, Guid.NewGuid(), "Line A", null, 3, DateTime.UtcNow));
        _vm = new InspectionViewModel(_service, _feedback, _trigger, _files, _camera, _server, _guard, _awake, _activity, _inspecting, _time, _localizer, _scope, _logs.CreateLogger<InspectionViewModel>());
    }

    public void Dispose()
    {
        _vm.Dispose();
        _scope.Dispose();
        _logs.Dispose();
    }

    private static async Task Within(Task task) => await task.WaitAsync(TimeSpan.FromSeconds(30));

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var until = DateTime.UtcNow.AddSeconds(15);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < until, "The condition did not become true in time.");
            await Task.Delay(5);
        }
    }

    private static InspectionResult Recorded(long id = 7, bool isDefect = false, byte[]? mask = null, int? classIndex = null) =>
        FakeInspectionSession.Result(isDefect: isDefect, source: InspectionSource.Folder, fileName: $"part{id}.png", recorded: true, mask: mask) with
        {
            InspectionId = id,
            DefectClassIndex = classIndex,
            DefectPixels = mask is null ? 0 : 10,
        };

    /// <summary>Inspects a folder with the given results and waits for the run to end.</summary>
    private async Task InspectAsync(params InspectionResult[] results)
    {
        _service.Session.FolderResults.AddRange(results);
        await _vm.OnNavigatedToAsync();
        await _vm.ChooseFolderCommand.ExecuteAsync(null);
        await Within(_vm.StartCommand.ExecuteAsync(null));
        await Within(_vm.RetrainingCheck);
    }

    private static byte[] Pixels(params (int Index, byte Value)[] values)
    {
        var pixels = new byte[MaskDocument.Size * MaskDocument.Size];
        foreach (var (index, value) in values)
        {
            pixels[index] = value;
        }

        return pixels;
    }

    // ===== availability =====

    [Fact]
    public async Task The_buttons_are_offered_for_a_recorded_result_without_feedback()
    {
        await InspectAsync(Recorded());

        Assert.True(_vm.ShowFeedback);
        Assert.True(_vm.CanGiveFeedback);
        Assert.True(_vm.FeedbackOkCommand.CanExecute(null));
        Assert.True(_vm.FeedbackNokCommand.CanExecute(null));
        Assert.Equal("part7.png", _vm.FeedbackTargetTitle);
        Assert.Equal(string.Empty, _vm.FeedbackStateText);
    }

    [Fact]
    public async Task A_result_that_is_not_recorded_takes_no_feedback()
    {
        await InspectAsync(FakeInspectionSession.Result(source: InspectionSource.Folder, fileName: "a.png"));

        Assert.False(_vm.ShowFeedback);
        Assert.False(_vm.CanGiveFeedback);
        Assert.False(_vm.FeedbackOkCommand.CanExecute(null));
        Assert.False(_vm.FeedbackNokCommand.CanExecute(null));
    }

    [Fact]
    public async Task A_recorded_result_without_an_inspection_id_takes_no_feedback()
    {
        await InspectAsync(Recorded() with { InspectionId = null });

        Assert.False(_vm.ShowFeedback);
        Assert.False(_vm.FeedbackOkCommand.CanExecute(null));
    }

    [Fact]
    public async Task Feedback_can_be_given_while_the_folder_run_is_still_going()
    {
        _service.Session.FolderResults.Add(Recorded());
        _service.Session.FolderGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await _vm.OnNavigatedToAsync();
        await _vm.ChooseFolderCommand.ExecuteAsync(null);
        var running = _vm.StartCommand.ExecuteAsync(null);
        await WaitUntilAsync(() => _vm.Results.Count == 1);

        Assert.True(_vm.IsRunning);

        // Nothing is offered until a row is chosen: what the page shows changes with every picture.
        Assert.False(_vm.ShowFeedback);
        Assert.False(_vm.FeedbackOkCommand.CanExecute(null));
        await _vm.FeedbackOkCommand.ExecuteAsync(null);
        Assert.Empty(_feedback.Submitted);

        _vm.SelectedResult = _vm.Results.Single();
        Assert.True(_vm.FeedbackOkCommand.CanExecute(null));
        await _vm.FeedbackOkCommand.ExecuteAsync(null);

        Assert.Single(_feedback.Submitted);
        _service.Session.FolderGate.SetResult();
        await Within(running);
    }

    [Fact]
    public async Task While_a_run_goes_on_the_answer_stays_on_the_chosen_row_when_other_pictures_arrive()
    {
        _service.Session.FolderResults.AddRange([Recorded(7), Recorded(8, isDefect: true)]);
        var second = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _service.Session.ResultGates[1] = second;
        _service.Session.FolderGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await _vm.OnNavigatedToAsync();
        await _vm.ChooseFolderCommand.ExecuteAsync(null);
        var running = _vm.StartCommand.ExecuteAsync(null);
        await WaitUntilAsync(() => _vm.Results.Count == 1);
        var chosen = _vm.Results.Single();
        _vm.SelectedResult = chosen;

        // The next picture arrives and is shown; the card still names the chosen row.
        second.SetResult();
        await WaitUntilAsync(() => _vm.Results.Count == 2 && _vm.CurrentResult?.InspectionId == 8);
        Assert.Equal("part7.png", _vm.FeedbackTargetTitle);
        await _vm.FeedbackOkCommand.ExecuteAsync(null);

        Assert.Equal(7L, _feedback.Submitted.Single().Result.InspectionId);

        // When the run ends, the page shows the chosen row again.
        _service.Session.FolderGate.SetResult();
        await Within(running);
        await Within(_vm.SelectionLoad);
        Assert.Same(chosen.Result, _vm.CurrentResult);
        Assert.Equal("part7.png", _vm.FeedbackTargetTitle);
        Assert.False(_vm.CanGiveFeedback);
    }

    [Fact]
    public async Task After_a_run_with_no_row_chosen_the_result_shown_is_the_one_answered()
    {
        await InspectAsync(Recorded(7), Recorded(8, isDefect: true));

        Assert.Null(_vm.SelectedResult);
        Assert.Equal("part8.png", _vm.FeedbackTargetTitle);
        await _vm.FeedbackOkCommand.ExecuteAsync(null);

        Assert.Equal(8L, _feedback.Submitted.Single().Result.InspectionId);
    }

    [Fact]
    public async Task A_camera_result_takes_feedback_only_once_it_is_recorded()
    {
        await _vm.OnNavigatedToAsync();
        _vm.IsCameraSource = true;
        var running = _vm.StartCommand.ExecuteAsync(null);
        await WaitUntilAsync(() => _service.Session.Previews >= 1 && _vm.CurrentResult is not null);

        // The live picture is not in the history.
        Assert.False(_vm.ShowFeedback);
        Assert.False(_vm.FeedbackOkCommand.CanExecute(null));

        _vm.RecordCommand.Execute(null);
        await WaitUntilAsync(() => _vm.Results.Count == 1);
        _vm.SelectedResult = _vm.Results.Single();

        Assert.True(_vm.ShowFeedback);
        Assert.True(_vm.FeedbackOkCommand.CanExecute(null));
        await _vm.FeedbackOkCommand.ExecuteAsync(null);
        Assert.Equal(1L, _feedback.Submitted.Single().Result.InspectionId);

        _vm.StopCommand.Execute(null);
        await Within(running);

        // After the run, the recorded result still takes no second answer.
        Assert.False(_vm.FeedbackOkCommand.CanExecute(null));
    }

    // ===== OK =====

    [Fact]
    public async Task Ok_is_sent_at_once_for_the_project_of_the_run_and_marks_the_row()
    {
        await InspectAsync(Recorded());

        await _vm.FeedbackOkCommand.ExecuteAsync(null);

        var sent = Assert.Single(_feedback.Submitted);
        Assert.Equal(FeedbackLabel.Ok, sent.Label);
        Assert.Null(sent.Mask);
        Assert.Equal(1, sent.Project.ProjectId);
        Assert.Equal(7L, sent.Result.InspectionId);
        Assert.Equal(TextKeys.InspectionFeedbackSaved, _vm.InfoMessage);
        Assert.Null(_vm.ErrorMessage);
        var row = _vm.Results.Single();
        Assert.True(row.HasFeedback);
        Assert.Equal(TextKeys.InspectionFeedbackConfirmedOk, row.FeedbackText);
        Assert.Equal(TextKeys.InspectionFeedbackConfirmedOk, _vm.FeedbackStateText);

        // Once per result in this window.
        Assert.True(_vm.ShowFeedback);
        Assert.False(_vm.CanGiveFeedback);
        Assert.False(_vm.FeedbackOkCommand.CanExecute(null));
        Assert.False(_vm.FeedbackNokCommand.CanExecute(null));
    }

    [Fact]
    public async Task A_saved_feedback_shows_the_queue_when_the_project_has_a_threshold()
    {
        _feedback.Result = new FeedbackResult(FeedbackStatus.Done, FeedbackOutcome.Added, 1, 50);
        await InspectAsync(Recorded());
        var afterRun = _trigger.Calls;

        await _vm.FeedbackOkCommand.ExecuteAsync(null);

        // The count stands after a label, so one picture reads right too; not due yet: no check.
        Assert.Equal($"{TextKeys.InspectionFeedbackSavedQueue}|1|50", _vm.InfoMessage);
        Assert.Equal(afterRun, _trigger.Calls);
    }

    [Fact]
    public async Task A_feedback_that_reaches_the_threshold_asks_for_a_re_training()
    {
        _feedback.Result = new FeedbackResult(FeedbackStatus.Done, FeedbackOutcome.Added, 50, 50);
        await InspectAsync(Recorded());
        var afterRun = _trigger.Calls;

        await _vm.FeedbackOkCommand.ExecuteAsync(null);
        await Within(_vm.RetrainingCheck);

        Assert.Equal(afterRun + 1, _trigger.Calls);
    }

    [Theory]
    [InlineData(FeedbackOutcome.SameContent, TextKeys.InspectionFeedbackSameContent)]
    [InlineData(FeedbackOutcome.NearTestImage, TextKeys.InspectionFeedbackNearTest)]
    public async Task A_picture_not_added_to_the_dataset_says_why(FeedbackOutcome outcome, string key)
    {
        _feedback.Result = new FeedbackResult(FeedbackStatus.Done, outcome, 3, 50);
        await InspectAsync(Recorded());

        await _vm.FeedbackOkCommand.ExecuteAsync(null);

        Assert.Equal(key, _vm.InfoMessage);
        Assert.True(_vm.Results.Single().HasFeedback);
    }

    [Fact]
    public async Task A_result_already_confirmed_elsewhere_is_marked_and_said()
    {
        _feedback.Result = new FeedbackResult(FeedbackStatus.AlreadyGiven);
        await InspectAsync(Recorded());

        await _vm.FeedbackOkCommand.ExecuteAsync(null);

        Assert.Equal(TextKeys.InspectionFeedbackAlreadyGiven, _vm.InfoMessage);
        Assert.Null(_vm.ErrorMessage);
        Assert.Equal(TextKeys.InspectionFeedbackConfirmedEarlier, _vm.Results.Single().FeedbackText);
        Assert.False(_vm.CanGiveFeedback);
    }

    [Theory]
    [InlineData(FeedbackStatus.NotFound, TextKeys.InspectionFeedbackErrorNotFound)]
    [InlineData(FeedbackStatus.InvalidInput, TextKeys.InspectionFeedbackErrorInvalid)]
    [InlineData(FeedbackStatus.ImageUnavailable, TextKeys.InspectionFeedbackErrorImage)]
    [InlineData(FeedbackStatus.ProjectUnavailable, TextKeys.DatasetErrorNotFound)]
    [InlineData(FeedbackStatus.StorageFailed, TextKeys.DatasetErrorStorage)]
    public async Task A_refused_feedback_shows_a_generic_error_and_can_be_given_again(FeedbackStatus status, string key)
    {
        _feedback.Result = new FeedbackResult(status);
        await InspectAsync(Recorded());

        await _vm.FeedbackOkCommand.ExecuteAsync(null);

        Assert.Equal(key, _vm.ErrorMessage);
        Assert.Null(_vm.InfoMessage);
        Assert.False(_vm.Results.Single().HasFeedback);
        Assert.True(_vm.FeedbackOkCommand.CanExecute(null));
    }

    [Fact]
    public async Task A_full_dataset_names_the_limit()
    {
        _feedback.Result = new FeedbackResult(FeedbackStatus.DatasetFull);
        await InspectAsync(Recorded());

        await _vm.FeedbackOkCommand.ExecuteAsync(null);

        Assert.Equal($"{TextKeys.InspectionFeedbackErrorDatasetFull}|{TrainingRules.MaxImages}", _vm.ErrorMessage);
    }

    [Fact]
    public async Task A_feedback_refused_for_rights_says_so()
    {
        _feedback.Result = new FeedbackResult(FeedbackStatus.NotAuthorized);
        await InspectAsync(Recorded());

        await _vm.FeedbackOkCommand.ExecuteAsync(null);

        Assert.Equal(TextKeys.ErrorNotAuthorized, _vm.ErrorMessage);
        Assert.Equal(1, _guard.Calls);
        Assert.False(_vm.Results.Single().HasFeedback);
    }

    [Fact]
    public async Task A_database_failure_is_generic_and_logged()
    {
        _feedback.Exception = new DataAccessException("Database call failed.", new InvalidOperationException());
        await InspectAsync(Recorded());

        await _vm.FeedbackOkCommand.ExecuteAsync(null);

        Assert.Equal(TextKeys.ErrorDatabase, _vm.ErrorMessage);
        Assert.NotEmpty(_logs.Entries);
        Assert.True(_vm.FeedbackOkCommand.CanExecute(null));
    }

    [Fact]
    public async Task A_storage_failure_is_generic()
    {
        _feedback.Exception = new StorageException("A stored file is larger than expected.");
        await InspectAsync(Recorded());

        await _vm.FeedbackOkCommand.ExecuteAsync(null);

        Assert.Equal(TextKeys.DatasetErrorStorage, _vm.ErrorMessage);
    }

    [Fact]
    public async Task Nothing_else_can_be_answered_while_a_feedback_is_being_sent()
    {
        _feedback.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await InspectAsync(Recorded());

        var sending = _vm.FeedbackOkCommand.ExecuteAsync(null);

        Assert.False(_vm.FeedbackNokCommand.CanExecute(null));
        _feedback.Gate.SetResult();
        await Within(sending);
        Assert.Single(_feedback.Submitted);
    }

    // ===== NOK and the quick Brush =====

    [Fact]
    public async Task Nok_opens_the_brush_with_the_predicted_map_and_only_the_active_types()
    {
        // The map has a pixel of an active type (3) and one of an inactive type (2).
        var predicted = MaskCodec.Encode(Pixels((10, 3), (20, 2)));
        await InspectAsync(Recorded(isDefect: true, mask: predicted, classIndex: 3));

        await _vm.FeedbackNokCommand.ExecuteAsync(null);

        Assert.True(_vm.IsBrushOpen);
        Assert.Empty(_feedback.Submitted);
        Assert.Equal(["Scratch", "Stain"], _vm.BrushTypes.Select(t => t.Name));
        Assert.Equal("Stain", _vm.BrushType!.Name);
        Assert.Equal((byte)3, _vm.BrushClassIndex);
        Assert.True(_vm.CanBrushPaint);
        Assert.NotNull(_vm.BrushImage);
        Assert.Equal((byte)3, _vm.BrushMask!.Pixels[10]);
        Assert.Equal((byte)0, _vm.BrushMask.Pixels[20]);
        Assert.Equal(string.Empty, _vm.BrushHint);

        // While the brush is open the other answers wait.
        Assert.False(_vm.FeedbackOkCommand.CanExecute(null));
        Assert.False(_vm.FeedbackNokCommand.CanExecute(null));
        Assert.True(_vm.FeedbackSaveCommand.CanExecute(null));
        Assert.True(_vm.FeedbackCancelCommand.CanExecute(null));
    }

    [Fact]
    public async Task Saving_the_brush_sends_the_marked_mask_with_nok_and_closes_it()
    {
        var predicted = MaskCodec.Encode(Pixels((10, 3), (20, 2)));
        await InspectAsync(Recorded(isDefect: true, mask: predicted, classIndex: 3));
        await _vm.FeedbackNokCommand.ExecuteAsync(null);

        await _vm.FeedbackSaveCommand.ExecuteAsync(null);

        var sent = Assert.Single(_feedback.Submitted);
        Assert.Equal(FeedbackLabel.Defect, sent.Label);
        Assert.NotNull(sent.Mask);
        Assert.True(MaskCodec.TryDecode(sent.Mask, byte.MaxValue, out var pixels));
        Assert.Equal((byte)3, pixels[10]);
        Assert.Equal((byte)0, pixels[20]);
        Assert.False(_vm.IsBrushOpen);
        Assert.Null(_vm.BrushMask);
        Assert.Equal(TextKeys.InspectionFeedbackConfirmedDefect, _vm.Results.Single().FeedbackText);
    }

    [Fact]
    public async Task A_brush_saved_with_nothing_marked_sends_nok_without_a_mask()
    {
        await InspectAsync(Recorded());
        await _vm.FeedbackNokCommand.ExecuteAsync(null);

        await _vm.FeedbackSaveCommand.ExecuteAsync(null);

        var sent = Assert.Single(_feedback.Submitted);
        Assert.Equal(FeedbackLabel.Defect, sent.Label);
        Assert.Null(sent.Mask);
    }

    [Fact]
    public async Task A_brush_whose_feedback_was_refused_stays_open()
    {
        _feedback.Result = new FeedbackResult(FeedbackStatus.InvalidInput);
        await InspectAsync(Recorded());
        await _vm.FeedbackNokCommand.ExecuteAsync(null);

        await _vm.FeedbackSaveCommand.ExecuteAsync(null);

        Assert.True(_vm.IsBrushOpen);
        Assert.Equal(TextKeys.InspectionFeedbackErrorInvalid, _vm.ErrorMessage);
        Assert.True(_vm.FeedbackSaveCommand.CanExecute(null));
    }

    [Fact]
    public async Task Cancel_closes_the_brush_without_sending()
    {
        await InspectAsync(Recorded());
        await _vm.FeedbackNokCommand.ExecuteAsync(null);

        _vm.FeedbackCancelCommand.Execute(null);

        Assert.False(_vm.IsBrushOpen);
        Assert.Empty(_feedback.Submitted);
        Assert.Empty(_vm.BrushTypes);
        Assert.True(_vm.FeedbackOkCommand.CanExecute(null));
    }

    [Fact]
    public async Task Without_active_types_the_brush_explains_that_only_nok_can_be_saved()
    {
        _service.Session.DefectTypes = [new(1, "Scratch", false)];
        await InspectAsync(Recorded());

        await _vm.FeedbackNokCommand.ExecuteAsync(null);

        Assert.True(_vm.IsBrushOpen);
        Assert.Empty(_vm.BrushTypes);
        Assert.False(_vm.CanBrushPaint);
        Assert.Equal(TextKeys.InspectionBrushNoTypes, _vm.BrushHint);
        Assert.True(_vm.FeedbackSaveCommand.CanExecute(null));
    }

    [Fact]
    public async Task Nok_without_a_picture_says_the_picture_cannot_be_read()
    {
        await InspectAsync(Recorded() with { WorkPng = null });

        await _vm.FeedbackNokCommand.ExecuteAsync(null);

        Assert.False(_vm.IsBrushOpen);
        Assert.Equal(TextKeys.InspectionFeedbackErrorImage, _vm.ErrorMessage);
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(500, 64)]
    [InlineData(12, 12)]
    public void The_brush_size_stays_in_range(int typed, int expected)
    {
        _vm.BrushRadius = typed;

        Assert.Equal(expected, _vm.BrushRadius);
    }

    // ===== re-training =====

    [Fact]
    public async Task Stopping_an_inspection_asks_whether_a_re_training_is_due()
    {
        // The check finds the graphics card free: the mark of the run has ended before it.
        var inspectingAtCheck = new List<bool>();
        _trigger.OnCheck = () => inspectingAtCheck.Add(_inspecting.IsInspecting);

        await InspectAsync(Recorded());

        Assert.Equal(1, _trigger.Calls);
        Assert.Equal([false], inspectingAtCheck);
    }

    [Fact]
    public async Task A_failing_trigger_does_not_break_the_page()
    {
        _trigger.Exception = new OperationCanceledException();

        await InspectAsync(Recorded());

        Assert.Equal(1, _trigger.Calls);
        Assert.False(_vm.IsRunning);
    }
}
