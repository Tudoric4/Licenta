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

/// <summary>The operator's OK / NOK on the Inspection page, the quick Brush and taking a feedback back (docs/feedback.md).</summary>
public sealed class InspectionViewModelFeedbackTests : IDisposable
{
    private readonly FakeInspectionService _service = new();
    private readonly FakeFeedbackService _feedback = new();
    private readonly FakeRetrainingTrigger _trigger = new();
    private readonly FakeFilePicker _files = new() { Folder = @"C:\parts" };
    private readonly FakeDialogService _dialogs = new();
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
        _vm = new InspectionViewModel(_service, _feedback, _trigger, _files, _dialogs, _camera, _server, _guard, _awake, _activity, _inspecting, _time, _localizer, _scope, _logs.CreateLogger<InspectionViewModel>());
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
        _feedback.Result = new FeedbackResult(FeedbackStatus.AlreadyGiven, FeedbackId: 733);
        await InspectAsync(Recorded());

        await _vm.FeedbackOkCommand.ExecuteAsync(null);

        Assert.Equal(733, _vm.Results.Single().FeedbackId);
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

    // ===== taking a feedback back =====

    /// <summary>A finished run with one recorded result, confirmed OK.</summary>
    private async Task<InspectionResultItemViewModel> ConfirmedAsync()
    {
        await InspectAsync(Recorded());
        await _vm.FeedbackOkCommand.ExecuteAsync(null);
        var row = _vm.Results.Single();
        Assert.True(row.HasFeedback);
        return row;
    }

    [Fact]
    public async Task Undo_is_offered_only_for_a_result_marked_as_confirmed()
    {
        await InspectAsync(Recorded());

        // Nothing confirmed yet: no button, and the command does nothing, not even ask.
        Assert.False(_vm.CanUndoFeedback);
        Assert.False(_vm.FeedbackUndoCommand.CanExecute(null));
        await _vm.FeedbackUndoCommand.ExecuteAsync(null);
        Assert.Empty(_dialogs.Calls);
        Assert.Empty(_feedback.Undone);

        var changed = new List<string?>();
        _vm.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
        await _vm.FeedbackOkCommand.ExecuteAsync(null);

        Assert.True(_vm.CanUndoFeedback);
        Assert.True(_vm.FeedbackUndoCommand.CanExecute(null));
        Assert.Contains(nameof(InspectionViewModel.CanUndoFeedback), changed);
    }

    [Fact]
    public async Task Undo_is_not_offered_for_a_result_that_is_not_recorded()
    {
        await InspectAsync(FakeInspectionSession.Result(source: InspectionSource.Folder, fileName: "a.png"));

        Assert.False(_vm.CanUndoFeedback);
        Assert.False(_vm.FeedbackUndoCommand.CanExecute(null));
    }

    [Fact]
    public async Task Undo_asks_first_and_does_nothing_when_the_user_says_no()
    {
        var row = await ConfirmedAsync();
        var info = _vm.InfoMessage;
        _dialogs.Answer = false;

        await _vm.FeedbackUndoCommand.ExecuteAsync(null);

        // The question names the result; all its texts come from the resources.
        Assert.Equal(
            [(TextKeys.InspectionFeedbackUndoTitle, $"{TextKeys.InspectionFeedbackUndoMessage}|part7.png", TextKeys.InspectionFeedbackUndoConfirm, TextKeys.CommonCancel)],
            _dialogs.Calls);
        Assert.Empty(_feedback.Undone);
        Assert.True(row.HasFeedback);
        Assert.Equal(TextKeys.InspectionFeedbackConfirmedOk, _vm.FeedbackStateText);
        Assert.Null(_vm.ErrorMessage);
        Assert.NotEqual(info, _vm.InfoMessage);
        Assert.True(_vm.FeedbackUndoCommand.CanExecute(null));
    }

    [Fact]
    public async Task A_confirmed_undo_takes_the_feedback_back_and_the_result_can_be_confirmed_again()
    {
        var row = await ConfirmedAsync();
        _feedback.UndoResult = new FeedbackUndoResult(FeedbackUndoStatus.Done, true, 0, 0);

        await _vm.FeedbackUndoCommand.ExecuteAsync(null);

        Assert.Single(_dialogs.Calls);
        Assert.Equal(7L, Assert.Single(_feedback.Undone).InspectionId);

        // The feedback the database named when it was recorded, and no other.
        Assert.Equal([501L], _feedback.UndoneFeedback);
        Assert.False(row.HasFeedback);
        Assert.Null(row.FeedbackId);
        Assert.Null(row.ConfirmedLabel);
        Assert.Null(row.FeedbackText);
        Assert.Equal(string.Empty, _vm.FeedbackStateText);
        Assert.Equal(TextKeys.InspectionFeedbackUndonePicture, _vm.InfoMessage);
        Assert.Null(_vm.ErrorMessage);

        // The card is back to the question: OK and NOK are offered, Undo is not.
        Assert.True(_vm.ShowFeedback);
        Assert.True(_vm.CanGiveFeedback);
        Assert.False(_vm.CanUndoFeedback);
        Assert.False(_vm.FeedbackUndoCommand.CanExecute(null));
        Assert.True(_vm.FeedbackOkCommand.CanExecute(null));
        Assert.True(_vm.FeedbackNokCommand.CanExecute(null));

        await _vm.FeedbackOkCommand.ExecuteAsync(null);
        Assert.Equal(2, _feedback.Submitted.Count);
        Assert.True(row.HasFeedback);
        Assert.True(_vm.FeedbackUndoCommand.CanExecute(null));
    }

    [Theory]
    [InlineData(false, 3, 50, TextKeys.InspectionFeedbackUndone)]
    [InlineData(true, 3, 50, TextKeys.InspectionFeedbackUndoneQueue + "|3|50")]
    [InlineData(true, 3, 0, TextKeys.InspectionFeedbackUndonePicture)]
    public async Task An_undo_says_what_happened_to_the_picture_and_the_queue(bool removed, int pending, int threshold, string message)
    {
        await ConfirmedAsync();
        var checks = _trigger.Calls;
        _feedback.UndoResult = new FeedbackUndoResult(FeedbackUndoStatus.Done, removed, pending, threshold);

        await _vm.FeedbackUndoCommand.ExecuteAsync(null);

        Assert.Equal(message, _vm.InfoMessage);

        // A queue that got shorter starts nothing.
        Assert.Equal(checks, _trigger.Calls);
    }

    [Fact]
    public async Task An_undo_that_finds_nothing_to_take_back_frees_the_result()
    {
        var row = await ConfirmedAsync();
        _feedback.UndoResult = new FeedbackUndoResult(FeedbackUndoStatus.NoFeedback);

        await _vm.FeedbackUndoCommand.ExecuteAsync(null);

        Assert.False(row.HasFeedback);
        Assert.Equal(TextKeys.InspectionFeedbackUndoneNothing, _vm.InfoMessage);
        Assert.Null(_vm.ErrorMessage);
        Assert.True(_vm.FeedbackOkCommand.CanExecute(null));
    }

    [Fact]
    public async Task A_result_confirmed_earlier_elsewhere_can_be_asked_back_too()
    {
        _feedback.Result = new FeedbackResult(FeedbackStatus.AlreadyGiven, FeedbackId: 733);
        await InspectAsync(Recorded());
        await _vm.FeedbackOkCommand.ExecuteAsync(null);
        Assert.Equal(TextKeys.InspectionFeedbackConfirmedEarlier, _vm.FeedbackStateText);

        // Whose feedback it is, the page does not know: the button is there, the database decides.
        Assert.True(_vm.FeedbackUndoCommand.CanExecute(null));
        _feedback.UndoResult = new FeedbackUndoResult(FeedbackUndoStatus.NotOwner);
        await _vm.FeedbackUndoCommand.ExecuteAsync(null);

        // The call names the feedback the database said the inspection has.
        Assert.Equal([733L], _feedback.UndoneFeedback);
        Assert.Equal(TextKeys.InspectionFeedbackUndoErrorNotOwner, _vm.ErrorMessage);
        Assert.True(_vm.Results.Single().HasFeedback);
    }

    [Fact]
    public async Task Undo_is_not_offered_for_a_feedback_the_database_did_not_name()
    {
        // Without an id nothing could say which feedback is meant: the mark is shown, Undo is not.
        _feedback.Result = new FeedbackResult(FeedbackStatus.AlreadyGiven);
        await InspectAsync(Recorded());
        await _vm.FeedbackOkCommand.ExecuteAsync(null);

        Assert.True(_vm.Results.Single().HasFeedback);
        Assert.False(_vm.CanUndoFeedback);
        Assert.False(_vm.FeedbackUndoCommand.CanExecute(null));
        await _vm.FeedbackUndoCommand.ExecuteAsync(null);
        Assert.Empty(_dialogs.Calls);
        Assert.Empty(_feedback.Undone);
    }

    [Fact]
    public async Task An_undo_tried_again_after_a_lost_answer_names_the_same_feedback_never_a_newer_one()
    {
        var row = await ConfirmedAsync();
        _feedback.UndoException = new DataAccessException("Database call failed.", new InvalidOperationException());
        await _vm.FeedbackUndoCommand.ExecuteAsync(null);
        Assert.True(row.HasFeedback);
        Assert.Equal(501, row.FeedbackId);

        // Meanwhile the inspection may have received another feedback (another id): the second
        // attempt still names the one this card showed.
        _feedback.UndoException = null;
        _feedback.Result = new FeedbackResult(FeedbackStatus.AlreadyGiven, FeedbackId: 902);
        _feedback.UndoResult = new FeedbackUndoResult(FeedbackUndoStatus.Done, true, 0, 0);
        await _vm.FeedbackUndoCommand.ExecuteAsync(null);

        Assert.Equal([501L, 501L], _feedback.UndoneFeedback);
        Assert.False(row.HasFeedback);

        // The result is free in this window; the next answer learns about the newer feedback and names it.
        await _vm.FeedbackOkCommand.ExecuteAsync(null);
        Assert.Equal(902, row.FeedbackId);
        await _vm.FeedbackUndoCommand.ExecuteAsync(null);
        Assert.Equal([501L, 501L, 902L], _feedback.UndoneFeedback);
    }

    [Theory]
    [InlineData(FeedbackUndoStatus.NotOwner, TextKeys.InspectionFeedbackUndoErrorNotOwner)]
    [InlineData(FeedbackUndoStatus.AlreadyUsed, TextKeys.InspectionFeedbackUndoErrorUsed)]
    [InlineData(FeedbackUndoStatus.TrainingRunning, TextKeys.InspectionFeedbackUndoErrorRunning)]
    [InlineData(FeedbackUndoStatus.ProjectUnavailable, TextKeys.DatasetErrorNotFound)]
    [InlineData(FeedbackUndoStatus.InvalidInput, TextKeys.ErrorGeneric)]
    public async Task A_refused_undo_says_why_and_leaves_the_mark(FeedbackUndoStatus status, string key)
    {
        var row = await ConfirmedAsync();
        _feedback.UndoResult = new FeedbackUndoResult(status);

        await _vm.FeedbackUndoCommand.ExecuteAsync(null);

        Assert.Equal(key, _vm.ErrorMessage);
        Assert.Null(_vm.InfoMessage);
        Assert.True(row.HasFeedback);
        Assert.Equal(TextKeys.InspectionFeedbackConfirmedOk, _vm.FeedbackStateText);
        Assert.False(_vm.CanGiveFeedback);

        // It can be tried again (a re-training ends, an Admin signs in).
        Assert.True(_vm.FeedbackUndoCommand.CanExecute(null));
    }

    [Fact]
    public async Task An_undo_refused_for_rights_says_so()
    {
        var row = await ConfirmedAsync();
        _feedback.UndoResult = new FeedbackUndoResult(FeedbackUndoStatus.NotAuthorized);

        await _vm.FeedbackUndoCommand.ExecuteAsync(null);

        Assert.Equal(TextKeys.ErrorNotAuthorized, _vm.ErrorMessage);
        Assert.Equal(1, _guard.Calls);
        Assert.True(row.HasFeedback);
    }

    [Fact]
    public async Task A_database_failure_during_an_undo_is_generic_and_leaves_the_mark()
    {
        var row = await ConfirmedAsync();
        var logged = _logs.Entries.Count;
        _feedback.UndoException = new DataAccessException("Database call failed.", new InvalidOperationException());

        await _vm.FeedbackUndoCommand.ExecuteAsync(null);

        // Whether it was taken back is not known: nothing is claimed, and it can be tried again.
        Assert.Equal(TextKeys.ErrorDatabase, _vm.ErrorMessage);
        Assert.True(_logs.Entries.Count > logged);
        Assert.True(row.HasFeedback);
        Assert.True(_vm.FeedbackUndoCommand.CanExecute(null));
    }

    [Fact]
    public async Task Nothing_else_can_be_answered_while_an_undo_is_on_its_way()
    {
        await ConfirmedAsync();
        _feedback.UndoGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var undoing = _vm.FeedbackUndoCommand.ExecuteAsync(null);

        Assert.False(_vm.FeedbackUndoCommand.CanExecute(null));
        Assert.False(_vm.FeedbackOkCommand.CanExecute(null));
        Assert.False(_vm.FeedbackNokCommand.CanExecute(null));
        await _vm.FeedbackUndoCommand.ExecuteAsync(null);
        Assert.Single(_feedback.Undone);

        _feedback.UndoGate.SetResult();
        await Within(undoing);
        Assert.Single(_feedback.Undone);
        Assert.True(_vm.FeedbackOkCommand.CanExecute(null));
    }

    [Fact]
    public async Task Undo_waits_while_the_brush_of_another_answer_is_open()
    {
        await InspectAsync(Recorded(7), Recorded(8, isDefect: true));
        var confirmed = _vm.Results.Single(r => r.Result.InspectionId == 7);
        var marked = _vm.Results.Single(r => r.Result.InspectionId == 8);
        _vm.SelectedResult = confirmed;
        await _vm.FeedbackOkCommand.ExecuteAsync(null);
        _vm.SelectedResult = marked;
        await _vm.FeedbackNokCommand.ExecuteAsync(null);
        Assert.True(_vm.IsBrushOpen);

        // The page lets no row be chosen while the brush is open; even so, nothing is asked back.
        _vm.SelectedResult = confirmed;
        Assert.True(_vm.CanUndoFeedback);
        Assert.False(_vm.FeedbackUndoCommand.CanExecute(null));
        await _vm.FeedbackUndoCommand.ExecuteAsync(null);
        Assert.Empty(_dialogs.Calls);

        _vm.FeedbackCancelCommand.Execute(null);
        Assert.True(_vm.FeedbackUndoCommand.CanExecute(null));
    }

    /// <summary>
    /// With continuations queued as the WPF dispatcher queues them, the list can move on while
    /// the question is open: the undo still lands on the result the question named, and no other
    /// answer slips in between.
    /// </summary>
    [Fact]
    public void With_continuations_queued_like_a_dispatcher_an_undo_lands_on_the_result_the_question_named() => DispatcherLikeContext.Run(async () =>
    {
        await InspectAsync(Recorded(7), Recorded(8));
        var asked = _vm.Results.Single(r => r.Result.InspectionId == 7);
        var other = _vm.Results.Single(r => r.Result.InspectionId == 8);
        _vm.SelectedResult = asked;
        await _vm.FeedbackOkCommand.ExecuteAsync(null);
        _vm.SelectedResult = other;
        await _vm.FeedbackOkCommand.ExecuteAsync(null);
        _vm.SelectedResult = asked;
        await Within(_vm.SelectionLoad);

        _dialogs.Open = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var undoing = _vm.FeedbackUndoCommand.ExecuteAsync(null);
        Assert.Single(_dialogs.Calls);
        Assert.Contains("part7.png", _dialogs.Calls[0].Message, StringComparison.Ordinal);

        // While the question is open: another row becomes the chosen one, and nothing can be answered for it.
        _vm.SelectedResult = other;
        Assert.Equal("part8.png", _vm.FeedbackTargetTitle);
        Assert.False(_vm.FeedbackUndoCommand.CanExecute(null));
        Assert.False(_vm.FeedbackOkCommand.CanExecute(null));
        await _vm.FeedbackUndoCommand.ExecuteAsync(null);
        Assert.Single(_dialogs.Calls);
        Assert.Empty(_feedback.Undone);

        _dialogs.Open.SetResult(true);
        await Within(undoing);

        Assert.Equal(7L, Assert.Single(_feedback.Undone).InspectionId);
        Assert.False(asked.HasFeedback);
        Assert.True(other.HasFeedback);
        Assert.Equal(TextKeys.InspectionFeedbackConfirmedOk, _vm.FeedbackStateText);

        // The card is the chosen row's again: its own feedback can be asked back now.
        Assert.True(_vm.FeedbackUndoCommand.CanExecute(null));
        _vm.SelectedResult = asked;
        Assert.True(_vm.FeedbackOkCommand.CanExecute(null));
        Assert.False(_vm.FeedbackUndoCommand.CanExecute(null));
    });

    [Fact]
    public async Task A_question_closed_with_the_window_takes_nothing_back()
    {
        var row = await ConfirmedAsync();
        _dialogs.Open = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var undoing = _vm.FeedbackUndoCommand.ExecuteAsync(null);

        _scope.Dispose();
        await Within(undoing);

        Assert.Empty(_feedback.Undone);
        Assert.True(row.HasFeedback);
        Assert.Null(_vm.ErrorMessage);
    }

    // ===== the chosen row stays in the list =====

    /// <summary>Starts a run of <paramref name="total"/> recorded results that stops after the first one until the gate is opened.</summary>
    private async Task<(Task Running, TaskCompletionSource Gate)> StartLongRunAsync(int total)
    {
        for (var i = 1; i <= total; i++)
        {
            _service.Session.FolderResults.Add(Recorded(i));
        }

        var rest = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _service.Session.ResultGates[1] = rest;
        await _vm.OnNavigatedToAsync();
        await _vm.ChooseFolderCommand.ExecuteAsync(null);
        var running = _vm.StartCommand.ExecuteAsync(null);
        await WaitUntilAsync(() => _vm.Results.Count == 1);
        return (running, rest);
    }

    [Fact]
    public async Task A_row_chosen_early_in_a_long_run_stays_in_the_list_and_keeps_its_feedback_card()
    {
        const int total = InspectionViewModel.MaxListedResults + 40;
        var (running, rest) = await StartLongRunAsync(total);
        var chosen = _vm.Results.Single();
        _vm.SelectedResult = chosen;
        var cleared = 0;
        _vm.PropertyChanged += (_, e) => cleared += e.PropertyName == nameof(InspectionViewModel.SelectedResult) ? 1 : 0;

        rest.SetResult();
        await Within(running);
        await Within(_vm.SelectionLoad);

        // The limit holds, the chosen row is still there (the oldest of all) and still chosen.
        Assert.Equal(InspectionViewModel.MaxListedResults, _vm.Results.Count);
        Assert.Same(chosen, _vm.SelectedResult);
        Assert.Equal(0, cleared);
        Assert.Same(chosen, _vm.Results[^1]);
        Assert.Equal(1, _vm.Results.Count(r => ReferenceEquals(r, chosen)));

        // The others are the newest ones: the limit was applied to them, oldest first.
        Assert.Equal($"part{total}.png", _vm.Results[0].Title);
        Assert.Equal($"part{total - InspectionViewModel.MaxListedResults + 2}.png", _vm.Results[^2].Title);
        Assert.DoesNotContain(_vm.Results, r => r.Result.InspectionId == 2);

        // The feedback card still works for it: answered, and asked back.
        Assert.True(_vm.ShowFeedback);
        Assert.Equal("part1.png", _vm.FeedbackTargetTitle);
        Assert.True(_vm.FeedbackOkCommand.CanExecute(null));
        await _vm.FeedbackOkCommand.ExecuteAsync(null);
        Assert.Equal(1L, Assert.Single(_feedback.Submitted).Result.InspectionId);
        Assert.True(chosen.HasFeedback);
        await _vm.FeedbackUndoCommand.ExecuteAsync(null);
        Assert.Equal(1L, Assert.Single(_feedback.Undone).InspectionId);
        Assert.False(chosen.HasFeedback);
    }

    [Fact]
    public async Task The_feedback_card_of_a_row_chosen_early_works_while_the_long_run_still_goes_on()
    {
        const int total = InspectionViewModel.MaxListedResults + 5;
        var (running, rest) = await StartLongRunAsync(total);
        _service.Session.FolderGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var chosen = _vm.Results.Single();
        _vm.SelectedResult = chosen;

        rest.SetResult();
        await WaitUntilAsync(() => _vm.Results[0].Result.InspectionId == total);

        // Still running, more than the limit has arrived: the buttons are there for the chosen row.
        Assert.True(_vm.IsRunning);
        Assert.Equal(InspectionViewModel.MaxListedResults, _vm.Results.Count);
        Assert.Same(chosen, _vm.SelectedResult);
        Assert.True(_vm.ShowFeedback);
        Assert.True(_vm.FeedbackOkCommand.CanExecute(null));
        await _vm.FeedbackOkCommand.ExecuteAsync(null);
        Assert.Equal(1L, Assert.Single(_feedback.Submitted).Result.InspectionId);

        _service.Session.FolderGate.SetResult();
        await Within(running);
    }

    [Fact]
    public async Task A_row_that_is_no_longer_chosen_leaves_the_list_like_any_other()
    {
        const int total = InspectionViewModel.MaxListedResults + 3;
        var (running, rest) = await StartLongRunAsync(total);
        var first = _vm.Results.Single();
        _vm.SelectedResult = first;
        _vm.SelectedResult = null;

        rest.SetResult();
        await Within(running);

        Assert.Equal(InspectionViewModel.MaxListedResults, _vm.Results.Count);
        Assert.DoesNotContain(first, _vm.Results);
        Assert.Equal($"part{total - InspectionViewModel.MaxListedResults + 1}.png", _vm.Results[^1].Title);
    }

    [Fact]
    public async Task The_row_being_marked_in_the_brush_stays_in_the_list_even_when_it_is_not_the_chosen_one()
    {
        const int total = InspectionViewModel.MaxListedResults + 3;
        var (running, rest) = await StartLongRunAsync(total);
        var marked = _vm.Results.Single();
        _vm.SelectedResult = marked;
        await _vm.FeedbackNokCommand.ExecuteAsync(null);
        Assert.True(_vm.IsBrushOpen);
        _vm.SelectedResult = null;

        rest.SetResult();
        await Within(running);

        // Save sends the result the brush was opened for, and its row shows it.
        Assert.Equal(InspectionViewModel.MaxListedResults, _vm.Results.Count);
        Assert.Contains(marked, _vm.Results);
        await _vm.FeedbackSaveCommand.ExecuteAsync(null);
        Assert.Equal(1L, Assert.Single(_feedback.Submitted).Result.InspectionId);
        Assert.True(marked.HasFeedback);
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
