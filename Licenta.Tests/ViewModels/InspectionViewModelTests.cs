using Licenta.Core.Camera;
using Licenta.Core.Data;
using Licenta.Core.Dataset;
using Licenta.Core.Inspection;
using Licenta.Core.Ml;
using Licenta.Core.Ui;
using Licenta.Core.ViewModels;
using Licenta.Tests.Fakes;

namespace Licenta.Tests.ViewModels;

public sealed class InspectionViewModelTests : IDisposable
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

    public InspectionViewModelTests()
    {
        _service.Projects.Add(new InspectionProject(1, Guid.NewGuid(), "Line A", null, 3, DateTime.UtcNow));
        _service.Projects.Add(new InspectionProject(2, Guid.NewGuid(), "New line", null, null, null));
        _vm = Create();
    }

    private InspectionViewModel Create() =>
        new(_service, _feedback, _trigger, _files, _dialogs, _camera, _server, _guard, _awake, _activity, _inspecting, _time, _localizer, _scope, _logs.CreateLogger<InspectionViewModel>());

    public void Dispose()
    {
        _vm.Dispose();
        _scope.Dispose();
        _logs.Dispose();
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var until = DateTime.UtcNow.AddSeconds(15);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < until, "The condition did not become true in time.");
            await Task.Delay(5);
        }
    }

    private static async Task Within(Task task) => await task.WaitAsync(TimeSpan.FromSeconds(30));

    private async Task OpenPageAsync()
    {
        await _vm.OnNavigatedToAsync();
        Assert.NotNull(_vm.SelectedProject);
    }

    private async Task<Task> StartFolderAsync(bool held = false)
    {
        await OpenPageAsync();
        await _vm.ChooseFolderCommand.ExecuteAsync(null);
        if (held)
        {
            _service.Session.FolderGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        var running = _vm.StartCommand.ExecuteAsync(null);
        if (held)
        {
            await WaitUntilAsync(() => _service.Session.InspectedFolders.Count == 1);
        }

        return running;
    }

    private async Task<Task> StartCameraAsync()
    {
        await OpenPageAsync();
        _vm.IsCameraSource = true;
        var running = _vm.StartCommand.ExecuteAsync(null);
        await WaitUntilAsync(() => _service.Session.Previews >= 1 && _vm.CurrentResult is not null);
        return running;
    }

    private static InspectionResult Skipped() => FakeInspectionSession.Result(source: InspectionSource.Folder, fileName: "bad.png") with { Skipped = ImageRejection.Corrupt };

    // ===== the page =====

    [Fact]
    public void The_page_knows_its_place_and_does_nothing_until_it_is_opened()
    {
        Assert.Equal(AppPage.Inspection, _vm.Page);
        Assert.Equal(0, _server.PrestartCalls);
        Assert.Equal(0, _server.AcquireCalls);
        Assert.False(_vm.IsRunning);
        Assert.False(_vm.StartCommand.CanExecute(null));
        Assert.False(_vm.StopCommand.CanExecute(null));
        Assert.False(_vm.RecordCommand.CanExecute(null));
    }

    [Fact]
    public async Task Opening_the_page_pre_starts_the_server_and_lists_the_projects_preferring_one_with_a_champion()
    {
        _service.Projects.Reverse();

        await _vm.OnNavigatedToAsync();

        Assert.Equal(1, _server.PrestartCalls);
        Assert.Equal(0, _server.AcquireCalls);
        Assert.Equal(2, _vm.Projects.Count);
        Assert.Equal("Line A", _vm.SelectedProject!.Name);
        Assert.True(_vm.HasProjects);
        Assert.Contains(TextKeys.InspectionProjectChampion, _vm.SelectedProject.DisplayText, StringComparison.Ordinal);
        Assert.Contains(TextKeys.InspectionProjectNoChampion, _vm.Projects.Single(p => !p.HasChampion).DisplayText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_folder_run_needs_a_champion_and_a_camera_without_one_can_still_be_watched()
    {
        await OpenPageAsync();
        await _vm.ChooseFolderCommand.ExecuteAsync(null);

        _vm.SelectedProject = _vm.Projects.Single(p => !p.HasChampion);
        Assert.False(_vm.StartCommand.CanExecute(null));
        _vm.SelectedProject = _vm.Projects.Single(p => p.HasChampion);
        Assert.True(_vm.StartCommand.CanExecute(null));

        _vm.SelectedProject = _vm.Projects.Single(p => !p.HasChampion);
        _vm.IsCameraSource = true;
        Assert.True(_vm.StartCommand.CanExecute(null));
    }

    [Fact]
    public async Task Without_a_champion_the_camera_only_shows_its_picture_until_stop()
    {
        await OpenPageAsync();
        _vm.IsCameraSource = true;
        _vm.SelectedProject = _vm.Projects.Single(p => !p.HasChampion);
        var frames = 0;
        _vm.CameraFrameAvailable += (_, _) => Interlocked.Increment(ref frames);

        var running = _vm.StartCommand.ExecuteAsync(null);
        await WaitUntilAsync(() => _vm.IsPreviewOnly);

        Assert.True(_vm.IsRunning);
        Assert.False(_vm.StartCommand.CanExecute(null));
        Assert.StartsWith(TextKeys.InspectionPreviewNoModel, _vm.InfoMessage, StringComparison.Ordinal);
        Assert.Equal(1, _activity.Held);
        _camera.Session!.RaiseFrameAvailable();
        Assert.Equal(1, frames);
        Assert.NotNull(_vm.GetCameraPreviewFrame(null));

        _vm.StopCommand.Execute(null);
        await Within(running);

        // Nothing went to the ML server, nothing was inspected or recorded.
        Assert.Equal(0, _service.OpenCalls);
        Assert.False(_vm.IsPreviewOnly);
        Assert.False(_vm.IsRunning);
        Assert.Null(_vm.InfoMessage);
        Assert.Null(_vm.GetCameraPreviewFrame(null));
        Assert.True(_camera.Session.IsDisposed);
        Assert.Equal(0, _camera.Session.Subscribers);
        Assert.Equal(0, _activity.Held);
        Assert.True(_vm.StartCommand.CanExecute(null));
    }

    [Fact]
    public async Task A_camera_lost_during_the_preview_ends_it_with_the_lost_message()
    {
        await OpenPageAsync();
        _vm.IsCameraSource = true;
        _vm.SelectedProject = _vm.Projects.Single(p => !p.HasChampion);

        var running = _vm.StartCommand.ExecuteAsync(null);
        await WaitUntilAsync(() => _vm.IsPreviewOnly);
        _camera.Session!.Lose();
        await Within(running);

        Assert.Equal(TextKeys.CameraErrorLost, _vm.ErrorMessage);
        Assert.False(_vm.IsRunning);
        Assert.True(_camera.Session.IsDisposed);
        Assert.Equal(0, _service.OpenCalls);
    }

    [Fact]
    public async Task A_camera_that_cannot_be_opened_ends_the_preview_with_its_error()
    {
        await OpenPageAsync();
        _vm.IsCameraSource = true;
        _vm.SelectedProject = _vm.Projects.Single(p => !p.HasChampion);
        _camera.Session = null;

        await Within(_vm.StartCommand.ExecuteAsync(null));

        Assert.NotNull(_vm.ErrorMessage);
        Assert.False(_vm.IsPreviewOnly);
        Assert.False(_vm.IsRunning);
        Assert.Equal(0, _activity.Held);
    }

    [Fact]
    public async Task A_folder_run_needs_a_folder_and_a_camera_run_does_not()
    {
        await OpenPageAsync();
        Assert.True(_vm.IsFolderSource);
        Assert.False(_vm.HasFolder);
        Assert.False(_vm.StartCommand.CanExecute(null));
        Assert.Equal(TextKeys.InspectionNoFolder, _vm.FolderText);

        await _vm.ChooseFolderCommand.ExecuteAsync(null);
        Assert.Equal(@"C:\parts", _vm.FolderPath);
        Assert.Equal(@"C:\parts", _vm.FolderText);
        Assert.True(_vm.StartCommand.CanExecute(null));

        _vm.IsCameraSource = true;
        Assert.False(_vm.IsFolderSource);
        Assert.False(_vm.ChooseFolderCommand.CanExecute(null));
        Assert.True(_vm.StartCommand.CanExecute(null));
    }

    [Fact]
    public async Task Cancelling_the_folder_dialog_keeps_the_old_choice()
    {
        await OpenPageAsync();
        await _vm.ChooseFolderCommand.ExecuteAsync(null);
        _files.Folder = null;

        await _vm.ChooseFolderCommand.ExecuteAsync(null);

        Assert.Equal(@"C:\parts", _vm.FolderPath);
    }

    [Fact]
    public async Task A_failing_project_list_shows_a_message_and_no_projects()
    {
        _service.ListStatus = InspectionStatus.NotAuthorized;

        await _vm.OnNavigatedToAsync();

        Assert.Empty(_vm.Projects);
        Assert.Equal(TextKeys.ErrorNotAuthorized, _vm.ErrorMessage);
        Assert.Equal(1, _guard.Calls);
    }

    // ===== a folder =====

    [Fact]
    public async Task A_folder_run_counts_what_it_sees_and_says_what_it_did()
    {
        _service.Session.FolderResults.Add(FakeInspectionSession.Result(fileName: "a.png", source: InspectionSource.Folder, recorded: true));
        _service.Session.FolderResults.Add(FakeInspectionSession.Result(fileName: "b.png", source: InspectionSource.Folder, isDefect: true, probability: 0.9, pixels: 30, typeName: "Scratch", recorded: true));
        _service.Session.FolderResults.Add(Skipped());

        await Within(await StartFolderAsync());

        Assert.False(_vm.IsRunning);
        Assert.Equal([@"C:\parts"], _service.Session.InspectedFolders);
        Assert.Equal(3, _vm.Results.Count);
        Assert.Equal(["bad.png", "b.png", "a.png"], _vm.Results.Select(r => r.Title));
        Assert.True(_vm.Results[0].IsSkipped);
        Assert.True(_vm.Results[1].IsDefect);
        Assert.Equal($"{TextKeys.InspectionCounters}|1|1|1", _vm.CountersText);
        Assert.Equal($"{TextKeys.InspectionDone}|2|1|1", _vm.InfoMessage);
        Assert.Null(_vm.ErrorMessage);
        Assert.Equal(3, _vm.ProgressTotal);
        Assert.Equal(3, _vm.ProgressDone);

        // The page shows the newest picture that was inspected, not the skipped one.
        Assert.True(_vm.HasResult);
        Assert.True(_vm.IsDefectVerdict);
        Assert.Equal(TextKeys.InspectionVerdictDefect, _vm.VerdictText);
        Assert.Equal($"{TextKeys.InspectionDefectType}|Scratch", _vm.DefectTypeText);
        Assert.Equal(1, _service.Session.Disposed);
    }

    [Fact]
    public async Task While_a_run_is_going_the_window_counts_as_active_and_the_computer_stays_awake()
    {
        var running = await StartFolderAsync(held: true);

        Assert.True(_vm.IsRunning);
        Assert.True(_vm.IsFolderRunning);
        Assert.False(_vm.CanChangeSettings);
        Assert.Equal(1, _activity.Held);
        Assert.Equal(1, _awake.Held);
        Assert.False(_vm.StartCommand.CanExecute(null));
        Assert.False(_vm.ChooseFolderCommand.CanExecute(null));
        Assert.True(_vm.StopCommand.CanExecute(null));

        _service.Session.FolderGate!.SetResult();
        await Within(running);

        Assert.Equal(0, _activity.Held);
        Assert.Equal(0, _awake.Held);
        Assert.Equal(1, _activity.Requests);
        Assert.Equal(1, _awake.Requests);
        Assert.True(_vm.CanChangeSettings);
    }

    [Fact]
    public async Task Stopping_a_folder_run_keeps_what_was_done_and_releases_everything()
    {
        _service.Session.FolderResults.Add(FakeInspectionSession.Result(fileName: "a.png", source: InspectionSource.Folder, recorded: true));
        var running = await StartFolderAsync(held: true);

        _vm.StopCommand.Execute(null);
        await Within(running);

        Assert.False(_vm.IsRunning);
        Assert.Single(_vm.Results);
        Assert.StartsWith(TextKeys.InspectionStopped, _vm.InfoMessage, StringComparison.Ordinal);
        Assert.Equal(0, _activity.Held);
        Assert.Equal(0, _awake.Held);
        Assert.Equal(1, _service.Session.Disposed);
    }

    [Fact]
    public async Task A_folder_without_images_says_so()
    {
        await Within(await StartFolderAsync());

        Assert.Equal(TextKeys.InspectionErrorNoImages, _vm.ErrorMessage);
        Assert.Null(_vm.InfoMessage);
    }

    [Theory]
    [InlineData(InspectionStatus.NoChampion, TextKeys.InspectionErrorNoChampion)]
    [InlineData(InspectionStatus.ChampionChanged, TextKeys.InspectionErrorChampionChanged)]
    [InlineData(InspectionStatus.SessionClosed, TextKeys.InspectionErrorSessionEnded)]
    [InlineData(InspectionStatus.FolderUnavailable, TextKeys.InspectionErrorFolder)]
    [InlineData(InspectionStatus.ProjectUnavailable, TextKeys.DatasetErrorNotFound)]
    [InlineData(InspectionStatus.StorageFailed, TextKeys.DatasetErrorStorage)]
    [InlineData(InspectionStatus.InvalidInput, TextKeys.ErrorGeneric)]
    public async Task A_status_that_stops_the_open_becomes_a_message_and_releases_everything(InspectionStatus status, string key)
    {
        _service.OpenStatus = status;

        await Within(await StartFolderAsync());

        Assert.Equal(key, _vm.ErrorMessage);
        Assert.False(_vm.IsRunning);
        Assert.Equal(0, _activity.Held);
        Assert.Equal(0, _awake.Held);
        Assert.Empty(_service.Session.InspectedFolders);
    }

    [Fact]
    public async Task A_status_that_ends_a_folder_run_becomes_a_message()
    {
        _service.Session.FolderStatus = InspectionStatus.StorageFailed;
        _service.Session.FolderResults.Add(FakeInspectionSession.Result(fileName: "a.png", source: InspectionSource.Folder, recorded: true));

        await Within(await StartFolderAsync());

        Assert.Equal(TextKeys.DatasetErrorStorage, _vm.ErrorMessage);
        Assert.Single(_vm.Results);
        Assert.Equal(1, _service.Session.Disposed);
    }

    [Theory]
    [InlineData(MlErrorKind.Busy)]
    [InlineData(MlErrorKind.OutOfMemory)]
    [InlineData(MlErrorKind.ModelUnavailable)]
    [InlineData(MlErrorKind.StartFailed)]
    public async Task A_server_that_cannot_help_gives_its_own_message_and_nothing_stays_held(MlErrorKind kind)
    {
        _service.OpenFailure = new MlServerException(kind);

        await Within(await StartFolderAsync());

        Assert.Equal(TextKeys.ForMlError(kind), _vm.ErrorMessage);
        Assert.False(_vm.IsRunning);
        Assert.Equal(0, _activity.Held);
        Assert.Equal(0, _awake.Held);
        Assert.Contains(_logs.Entries, e => e.EventId.Id == 6114);
    }

    [Fact]
    public async Task A_server_error_in_the_middle_of_a_run_ends_it_with_a_message()
    {
        _service.Session.FolderFailure = new MlServerException(MlErrorKind.OutOfMemory);

        await Within(await StartFolderAsync());

        Assert.Equal(TextKeys.ForMlError(MlErrorKind.OutOfMemory), _vm.ErrorMessage);
        Assert.Equal(1, _service.Session.Disposed);
        Assert.False(_vm.IsRunning);
    }

    [Fact]
    public async Task A_database_failure_gives_the_generic_message()
    {
        _service.OpenFailure = new DataAccessException("down", new InvalidOperationException("secret detail"));

        await Within(await StartFolderAsync());

        Assert.Equal(TextKeys.ErrorDatabase, _vm.ErrorMessage);
        Assert.DoesNotContain("secret", _vm.ErrorMessage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Leaving_the_page_does_not_stop_a_run_on_a_folder()
    {
        var running = await StartFolderAsync(held: true);

        await _vm.OnNavigatedFromAsync();
        await Task.Delay(50);

        Assert.True(_vm.IsRunning);
        Assert.False(running.IsCompleted);
        Assert.Equal(0, _service.Session.Disposed);

        // Coming back leaves the page as it is, and does not list the projects again.
        await _vm.OnNavigatedToAsync();
        Assert.True(_vm.IsRunning);

        _service.Session.FolderGate!.SetResult();
        await Within(running);
    }

    [Fact]
    public async Task The_newest_results_keep_their_pictures_and_older_ones_let_them_go()
    {
        for (var i = 0; i < 25; i++)
        {
            _service.Session.FolderResults.Add(FakeInspectionSession.Result(fileName: $"{i}.png", source: InspectionSource.Folder, recorded: true));
        }

        await Within(await StartFolderAsync());

        Assert.Equal(25, _vm.Results.Count);
        Assert.All(_vm.Results.Take(InspectionViewModel.ResultsWithImages), r => Assert.True(r.HasImages));
        Assert.All(_vm.Results.Skip(InspectionViewModel.ResultsWithImages), r => Assert.False(r.HasImages));
    }

    [Fact]
    public async Task The_list_keeps_only_the_newest_five_hundred_results()
    {
        for (var i = 0; i < InspectionViewModel.MaxListedResults + 10; i++)
        {
            _service.Session.FolderResults.Add(FakeInspectionSession.Result(fileName: $"{i}.png", source: InspectionSource.Folder));
        }

        await Within(await StartFolderAsync());

        Assert.Equal(InspectionViewModel.MaxListedResults, _vm.Results.Count);
        Assert.Equal($"{InspectionViewModel.MaxListedResults + 9}.png", _vm.Results[0].Title);
        Assert.Equal(InspectionViewModel.MaxListedResults + 10, int.Parse(_vm.CountersText.Split('|')[1], System.Globalization.CultureInfo.InvariantCulture));
    }

    [Fact]
    public async Task Choosing_an_old_result_reads_its_pictures_again_from_the_history()
    {
        for (var i = 0; i < 25; i++)
        {
            _service.Session.FolderResults.Add(FakeInspectionSession.Result(
                fileName: $"{i}.png",
                source: InspectionSource.Folder,
                recorded: true,
                isDefect: true,
                pixels: 10,
                typeName: "Scratch"));
        }

        await Within(await StartFolderAsync());
        var old = _vm.Results[^1];
        _service.Images[(_service.Session.Project.StorageKey, old.Result.ImageKey)] = [9, 9];
        _service.Masks[(_service.Session.Project.StorageKey, old.Result.ImageKey)] = [8];

        _vm.SelectedResult = old;
        await Within(_vm.SelectionLoad);

        Assert.Equal([9, 9], _vm.OverlayImage);
        Assert.Equal([8], _vm.OverlayMask);
        Assert.True(old.HasImages);
    }

    [Fact]
    public async Task Pictures_read_again_for_an_old_result_are_dropped_when_another_result_is_chosen()
    {
        for (var i = 0; i < 25; i++)
        {
            _service.Session.FolderResults.Add(FakeInspectionSession.Result(fileName: $"{i}.png", source: InspectionSource.Folder, recorded: true, isDefect: true, pixels: 10, typeName: "Scratch"));
        }

        await Within(await StartFolderAsync());
        var key = _service.Session.Project.StorageKey;
        var older = _vm.Results[^1];
        var oldest = _vm.Results[^2];
        foreach (var item in new[] { older, oldest })
        {
            _service.Images[(key, item.Result.ImageKey)] = [9, 9];
            _service.Masks[(key, item.Result.ImageKey)] = [8];
        }

        _vm.SelectedResult = older;
        await Within(_vm.SelectionLoad);
        Assert.True(older.HasImages);

        _vm.SelectedResult = oldest;
        await Within(_vm.SelectionLoad);

        Assert.True(oldest.HasImages);
        Assert.False(older.HasImages);
        Assert.Equal(1, _vm.Results.Skip(InspectionViewModel.ResultsWithImages).Count(r => r.HasImages));
    }

    [Fact]
    public async Task The_mask_can_be_switched_off()
    {
        _service.Session.FolderResults.Add(FakeInspectionSession.Result(isDefect: true, pixels: 5, typeName: "Scratch", mask: [1], source: InspectionSource.Folder));
        await Within(await StartFolderAsync());
        Assert.NotNull(_vm.OverlayMask);

        _vm.ShowMask = false;

        Assert.Null(_vm.OverlayMask);
        Assert.NotNull(_vm.OverlayImage);
    }

    // ===== the camera =====

    [Fact]
    public async Task A_live_camera_shows_the_newest_verdict_and_can_record_it()
    {
        _service.Session.DefaultPreview = FakeInspectionSession.Result(isDefect: true, probability: 0.8, pixels: 12, typeName: "Dent");
        var running = await StartCameraAsync();

        Assert.True(_vm.IsRunning);
        Assert.False(_vm.IsFolderRunning);
        Assert.Equal([0], _camera.Opened);
        Assert.True(_vm.IsDefectVerdict);
        Assert.Equal(TextKeys.InspectionNotRecorded, _vm.RecordedText);
        Assert.True(_vm.RecordCommand.CanExecute(null));
        Assert.Empty(_vm.Results);

        await _vm.RecordCommand.ExecuteAsync(null);

        Assert.NotNull(_service.Session.Recorded);
        Assert.Equal(TextKeys.InspectionRecorded, _vm.InfoMessage);
        Assert.Single(_vm.Results);
        Assert.True(_vm.Results[0].Result.IsRecorded);
        Assert.Equal(TextKeys.InspectionRecorded, _vm.RecordedText);
        Assert.False(_vm.RecordCommand.CanExecute(null));

        _vm.StopCommand.Execute(null);
        await Within(running);

        Assert.False(_vm.IsRunning);
        Assert.True(_camera.Session!.IsDisposed);
        Assert.Equal(0, _camera.Session.Subscribers);
        Assert.Equal(1, _service.Session.Disposed);
        Assert.Equal(0, _activity.Held);
        Assert.Equal(0, _awake.Held);
    }

    [Fact]
    public async Task Without_an_interval_a_live_camera_records_nothing_by_itself()
    {
        var running = await StartCameraAsync();

        _time.Advance(TimeSpan.FromHours(2));
        await NextFrameAsync();

        Assert.Equal(0, _service.Session.Records);
        Assert.Empty(_vm.Results);

        _vm.StopCommand.Execute(null);
        await Within(running);
    }

    [Fact]
    public async Task With_an_interval_a_live_camera_records_one_result_each_time_the_interval_has_passed()
    {
        await OpenPageAsync();
        _vm.AutoRecordSeconds = 5;
        var running = await StartCameraAsync();
        var noneCounted = _vm.CountersText;

        // Nothing at the start, and nothing before the interval has passed.
        _time.Advance(TimeSpan.FromSeconds(4));
        await NextFrameAsync();
        Assert.Equal(0, _service.Session.Records);

        _time.Advance(TimeSpan.FromSeconds(1));
        await NextFrameAsync();
        await WaitUntilAsync(() => _vm.Results.Count == 1);
        Assert.Equal(1, _service.Session.Records);
        Assert.True(_vm.Results[0].Result.IsRecorded);
        Assert.Null(_vm.InfoMessage);
        var oneCounted = _vm.CountersText;
        Assert.NotEqual(noneCounted, oneCounted);

        // More frames in the same interval record nothing; the next interval records one more.
        await NextFrameAsync();
        await NextFrameAsync();
        Assert.Equal(1, _service.Session.Records);

        _time.Advance(TimeSpan.FromSeconds(5));
        await NextFrameAsync();
        await WaitUntilAsync(() => _vm.Results.Count == 2);
        Assert.Equal(2, _service.Session.Records);

        // The button still records in between.
        await NextFrameAsync();
        await _vm.RecordCommand.ExecuteAsync(null);
        Assert.Equal(3, _service.Session.Records);
        Assert.True(_vm.IsRunning);
        Assert.NotEqual(oneCounted, _vm.CountersText);

        _vm.StopCommand.Execute(null);
        await Within(running);
    }

    [Fact]
    public async Task An_automatic_record_that_fails_ends_the_run_with_its_message()
    {
        await OpenPageAsync();
        _vm.AutoRecordSeconds = 1;
        _service.Session.RecordAnswer = InspectionResult.Stop(InspectionSource.Camera, null, InspectionStatus.StorageFailed);
        var running = await StartCameraAsync();

        _time.Advance(TimeSpan.FromSeconds(1));
        _camera.Session!.RaiseFrameAvailable();
        await Within(running);

        Assert.False(_vm.IsRunning);
        Assert.Equal(1, _service.Session.Records);
        Assert.Empty(_vm.Results);
        Assert.NotNull(_vm.ErrorMessage);
        Assert.True(_camera.Session.IsDisposed);
    }

    [Theory]
    [InlineData(-3, 0)]
    [InlineData(0, 0)]
    [InlineData(90, 90)]
    [InlineData(9999, InspectionRules.MaxAutoRecordSeconds)]
    public void The_interval_is_kept_inside_its_limits(int typed, int kept)
    {
        _vm.AutoRecordSeconds = typed;

        Assert.Equal(kept, _vm.AutoRecordSeconds);
    }

    // ===== the interval is kept with the project =====

    [Fact]
    public async Task Each_project_shows_its_own_stored_interval()
    {
        _service.Projects[0] = _service.Projects[0] with { AutoRecordSeconds = 30 };
        _service.Projects.Add(new InspectionProject(3, Guid.NewGuid(), "Line C", null, 1, DateTime.UtcNow) { AutoRecordSeconds = 7 });

        await OpenPageAsync();
        Assert.Equal(30, _vm.AutoRecordSeconds);

        _vm.SelectedProject = _vm.Projects.Single(p => p.ProjectId == 3);
        Assert.Equal(7, _vm.AutoRecordSeconds);

        // A project that never had one, and no project at all, show 0.
        _vm.SelectedProject = _vm.Projects.Single(p => p.ProjectId == 2);
        Assert.Equal(0, _vm.AutoRecordSeconds);
        _vm.SelectedProject = _vm.Projects.Single(p => p.ProjectId == 3);
        _vm.SelectedProject = null;
        Assert.Equal(0, _vm.AutoRecordSeconds);
        Assert.Empty(_service.AutoRecordCalls);
    }

    [Fact]
    public async Task A_camera_run_stores_the_interval_with_the_project_before_it_opens_the_session()
    {
        await OpenPageAsync();
        _vm.AutoRecordSeconds = 12;
        Assert.Empty(_service.AutoRecordCalls);

        var running = await StartCameraAsync();

        Assert.Equal([(1, 12)], _service.AutoRecordCalls);
        Assert.Equal([0], _service.OpenCallsAtAutoRecord);
        Assert.Equal(1, _service.OpenCalls);
        _vm.StopCommand.Execute(null);
        await Within(running);

        // The project's value is what a new list brings back and what the page keeps showing.
        await _vm.OnNavigatedToAsync();
        Assert.Equal(12, _vm.AutoRecordSeconds);
        Assert.Null(_vm.ErrorMessage);
    }

    /// <summary>
    /// The list may be old: another computer may have stored a different interval since. The run
    /// stores the one on the page again, so what it uses is what the project holds.
    /// </summary>
    [Fact]
    public async Task A_camera_run_stores_the_interval_even_when_it_is_the_one_the_list_came_with()
    {
        _service.Projects[0] = _service.Projects[0] with { AutoRecordSeconds = 30 };

        var running = await StartCameraAsync();
        _vm.StopCommand.Execute(null);
        await Within(running);

        Assert.Equal([(1, 30)], _service.AutoRecordCalls);
        Assert.Equal(30, _vm.AutoRecordSeconds);
    }

    [Fact]
    public async Task The_run_records_at_the_interval_it_stored()
    {
        await OpenPageAsync();
        _vm.AutoRecordSeconds = 5;
        var running = await StartCameraAsync();
        Assert.Equal([(1, 5)], _service.AutoRecordCalls);

        _time.Advance(TimeSpan.FromSeconds(5));
        await NextFrameAsync();
        await WaitUntilAsync(() => _vm.Results.Count == 1);

        Assert.Equal(1, _service.Session.Records);
        _vm.StopCommand.Execute(null);
        await Within(running);
    }

    [Fact]
    public async Task A_session_that_ended_is_found_out_when_the_interval_is_stored_and_nothing_opens()
    {
        _service.AutoRecordStatus = InspectionStatus.NotAuthorized;
        await OpenPageAsync();
        _vm.IsCameraSource = true;

        await Within(_vm.StartCommand.ExecuteAsync(null));

        Assert.Equal(TextKeys.ErrorNotAuthorized, _vm.ErrorMessage);
        Assert.Equal(0, _service.OpenCalls);
        Assert.False(_vm.IsRunning);
        Assert.Equal(0, _activity.Held);
        Assert.Equal(0, _awake.Held);
    }

    [Fact]
    public async Task Stopping_while_the_interval_is_being_stored_ends_the_run_without_opening_a_session()
    {
        _service.AutoRecordGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await OpenPageAsync();
        _vm.IsCameraSource = true;

        var running = _vm.StartCommand.ExecuteAsync(null);
        await WaitUntilAsync(() => _service.AutoRecordCalls.Count == 1);
        Assert.True(_vm.IsRunning);

        // The graphics card counts as taken before the session opens: no automatic re-training starts in between.
        Assert.True(_inspecting.IsInspecting);
        _vm.StopCommand.Execute(null);
        await Within(running);

        Assert.Equal(0, _service.OpenCalls);
        Assert.False(_vm.IsRunning);
        Assert.False(_inspecting.IsInspecting);
        Assert.Null(_vm.ErrorMessage);
        Assert.Equal(0, _activity.Held);
        Assert.Equal(0, _awake.Held);
    }

    [Fact]
    public async Task A_folder_run_does_not_store_the_interval()
    {
        await OpenPageAsync();
        _vm.AutoRecordSeconds = 12;

        await Within(await StartFolderAsync());

        Assert.Empty(_service.AutoRecordCalls);
        Assert.Equal(12, _vm.AutoRecordSeconds);
    }

    [Theory]
    [InlineData(InspectionStatus.ProjectUnavailable, TextKeys.DatasetErrorNotFound)]
    [InlineData(InspectionStatus.InvalidInput, TextKeys.ErrorGeneric)]
    public async Task An_interval_that_cannot_be_stored_stops_the_run_before_the_session_opens(InspectionStatus status, string key)
    {
        _service.AutoRecordStatus = status;
        await OpenPageAsync();
        _vm.IsCameraSource = true;
        _vm.AutoRecordSeconds = 12;

        await Within(_vm.StartCommand.ExecuteAsync(null));

        Assert.Equal(key, _vm.ErrorMessage);
        Assert.Equal(0, _service.OpenCalls);
        Assert.False(_vm.IsRunning);
        Assert.Equal(0, _activity.Held);
        Assert.Equal(0, _awake.Held);

        // Nothing was stored, so the next start tries again.
        _service.AutoRecordStatus = InspectionStatus.Done;
        var running = _vm.StartCommand.ExecuteAsync(null);
        await WaitUntilAsync(() => _service.Session.Previews >= 1);
        Assert.Equal([(1, 12), (1, 12)], _service.AutoRecordCalls);
        _vm.StopCommand.Execute(null);
        await Within(running);
    }

    [Fact]
    public async Task A_database_failure_while_the_interval_is_stored_gives_the_generic_message()
    {
        _service.AutoRecordFailure = new DataAccessException("down", new InvalidOperationException("secret detail"));
        await OpenPageAsync();
        _vm.IsCameraSource = true;
        _vm.AutoRecordSeconds = 12;

        await Within(_vm.StartCommand.ExecuteAsync(null));

        Assert.Equal(TextKeys.ErrorDatabase, _vm.ErrorMessage);
        Assert.Equal(0, _service.OpenCalls);
        Assert.False(_vm.IsRunning);
    }

    [Fact]
    public async Task An_interval_typed_but_not_stored_yet_outlives_a_new_list_of_the_same_project()
    {
        _service.Projects[0] = _service.Projects[0] with { AutoRecordSeconds = 30 };
        await OpenPageAsync();
        _vm.AutoRecordSeconds = 45;

        // As the page does: when the list is emptied, the project box of the view clears the
        // selection before the new list is there.
        _vm.Projects.CollectionChanged += (_, e) =>
        {
            if (e.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Reset)
            {
                _vm.SelectedProject = null;
            }
        };

        // Coming back to the page reads the list again.
        await _vm.OnNavigatedToAsync();
        Assert.Equal(1, _vm.SelectedProject!.ProjectId);
        Assert.Equal(45, _vm.AutoRecordSeconds);

        // Not when the project is gone: the next one shows its own.
        _service.Projects.RemoveAt(0);
        _service.Projects.Add(new InspectionProject(3, Guid.NewGuid(), "Line C", null, 1, DateTime.UtcNow) { AutoRecordSeconds = 7 });
        await _vm.OnNavigatedToAsync();
        Assert.Equal(3, _vm.SelectedProject!.ProjectId);
        Assert.Equal(7, _vm.AutoRecordSeconds);
        Assert.Empty(_service.AutoRecordCalls);
    }

    /// <summary>
    /// Sends a frame and waits until the page has dealt with it completely, a recording included:
    /// the page takes the frames one at a time, so it has when the frame sent after it is taken.
    /// </summary>
    private async Task NextFrameAsync()
    {
        var before = _service.Session.Previews;
        _camera.Session!.RaiseFrameAvailable();
        await WaitUntilAsync(() => _service.Session.Previews > before);
        _camera.Session.RaiseFrameAvailable();
        await WaitUntilAsync(() => _service.Session.Previews > before + 1);
    }

    [Fact]
    public async Task A_result_recorded_with_the_button_starts_the_interval_again()
    {
        await OpenPageAsync();
        _vm.AutoRecordSeconds = 5;
        var running = await StartCameraAsync();

        _time.Advance(TimeSpan.FromSeconds(4));
        await NextFrameAsync();
        await _vm.RecordCommand.ExecuteAsync(null);
        Assert.Equal(1, _service.Session.Records);

        // Five seconds after the start, but one second after the button: nothing more.
        _time.Advance(TimeSpan.FromSeconds(1));
        await NextFrameAsync();
        Assert.Equal(1, _service.Session.Records);

        _time.Advance(TimeSpan.FromSeconds(4));
        await NextFrameAsync();
        await WaitUntilAsync(() => _service.Session.Records == 2);

        _vm.StopCommand.Execute(null);
        await Within(running);
    }

    [Fact]
    public async Task A_result_the_database_does_not_accept_is_reported_and_the_run_goes_on()
    {
        await OpenPageAsync();
        _vm.AutoRecordSeconds = 2;
        var running = await StartCameraAsync();
        var preview = _service.Session.DefaultPreview;
        _service.Session.RecordAnswer = preview;

        _time.Advance(TimeSpan.FromSeconds(2));
        await NextFrameAsync();
        await WaitUntilAsync(() => _vm.ErrorMessage is not null);
        Assert.Equal(TextKeys.InspectionSkipNotStored, _vm.ErrorMessage);
        Assert.True(_vm.IsRunning);
        Assert.Empty(_vm.Results);

        // The next one is recorded: the old message goes.
        _service.Session.RecordAnswer = null;
        _time.Advance(TimeSpan.FromSeconds(2));
        await NextFrameAsync();
        await WaitUntilAsync(() => _vm.Results.Count == 1);
        Assert.Null(_vm.ErrorMessage);

        _vm.StopCommand.Execute(null);
        await Within(running);
    }

    [Fact]
    public async Task Frames_that_arrive_while_one_is_inspected_are_dropped_and_only_one_is_in_work_at_a_time()
    {
        _service.Session.PreviewGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await OpenPageAsync();
        _vm.IsCameraSource = true;
        var running = _vm.StartCommand.ExecuteAsync(null);
        await WaitUntilAsync(() => _service.Session.Previews == 1);

        for (var i = 0; i < 20; i++)
        {
            _camera.Session!.RaiseFrameAvailable();
        }

        _service.Session.PreviewGate.SetResult();
        await WaitUntilAsync(() => _service.Session.Previews == 2);
        await Task.Delay(100);

        Assert.Equal(2, _service.Session.Previews);
        Assert.Equal(1, _service.Session.MaxConcurrentPreviews);

        _vm.StopCommand.Execute(null);
        await Within(running);
    }

    [Fact]
    public async Task Record_is_only_possible_with_a_preview_that_can_be_recorded()
    {
        _service.Session.DefaultPreview = FakeInspectionSession.Result(recorded: true);
        var running = await StartCameraAsync();

        Assert.False(_vm.RecordCommand.CanExecute(null));

        _vm.StopCommand.Execute(null);
        await Within(running);
        Assert.False(_vm.RecordCommand.CanExecute(null));
    }

    [Fact]
    public async Task A_record_that_the_database_refuses_shows_a_message_and_adds_nothing()
    {
        var running = await StartCameraAsync();
        _service.Session.RecordAnswer = _service.Session.DefaultPreview with { Status = InspectionStatus.ChampionChanged };

        await _vm.RecordCommand.ExecuteAsync(null);

        Assert.Equal(TextKeys.InspectionErrorChampionChanged, _vm.ErrorMessage);
        Assert.Empty(_vm.Results);

        _vm.StopCommand.Execute(null);
        await Within(running);
    }

    [Fact]
    public async Task Leaving_the_page_stops_the_camera_and_waits_for_it_to_be_released()
    {
        var running = await StartCameraAsync();

        await _vm.OnNavigatedFromAsync();

        // The run signals its end from its last statement, so the continuation of the wait above can run
        // before the run's own task is marked complete; the state below is already final.
        await Within(running);
        Assert.False(_vm.IsRunning);
        Assert.True(_camera.Session!.IsDisposed);
        Assert.Equal(1, _service.Session.Disposed);
        Assert.Equal(0, _activity.Held);
    }

    [Fact]
    public async Task A_camera_that_cannot_be_opened_says_so_and_closes_the_session()
    {
        _camera.Session = null;
        await OpenPageAsync();
        _vm.IsCameraSource = true;

        await Within(_vm.StartCommand.ExecuteAsync(null));

        Assert.Equal(TextKeys.DatasetErrorCamera, _vm.ErrorMessage);
        Assert.Equal(1, _service.Session.Disposed);
        Assert.False(_vm.IsRunning);
    }

    [Fact]
    public async Task A_preview_that_fails_with_a_status_ends_the_camera_run_with_a_message()
    {
        _service.Session.PreviewResults.Enqueue(FakeInspectionSession.Result() with { Status = InspectionStatus.NoChampion });
        await OpenPageAsync();
        _vm.IsCameraSource = true;

        await Within(_vm.StartCommand.ExecuteAsync(null));

        Assert.Equal(TextKeys.InspectionErrorNoChampion, _vm.ErrorMessage);
        Assert.False(_vm.IsRunning);
        Assert.True(_camera.Session!.IsDisposed);
    }

    [Fact]
    public async Task A_frame_that_cannot_be_used_is_skipped_and_the_run_goes_on()
    {
        _service.Session.PreviewResults.Enqueue(FakeInspectionSession.Result() with { Status = InspectionStatus.Done, Skipped = ImageRejection.Corrupt });
        await OpenPageAsync();
        _vm.IsCameraSource = true;
        var running = _vm.StartCommand.ExecuteAsync(null);
        await WaitUntilAsync(() => _service.Session.Previews == 1);

        Assert.True(_vm.IsRunning);
        Assert.False(_vm.HasResult);
        Assert.Equal(TextKeys.InspectionNoResult, _vm.VerdictText);

        _vm.StopCommand.Execute(null);
        await Within(running);
    }

    [Fact]
    public async Task A_run_of_unusable_frames_shorter_than_the_limit_does_not_end_the_camera_run()
    {
        for (var i = 0; i < InspectionRules.MaxUnusableFrames - 1; i++)
        {
            _service.Session.PreviewResults.Enqueue(FakeInspectionSession.Result() with { Status = InspectionStatus.InvalidInput });
        }

        await OpenPageAsync();
        _vm.IsCameraSource = true;
        var running = _vm.StartCommand.ExecuteAsync(null);
        await WaitUntilAsync(() =>
        {
            _camera.Session?.RaiseFrameAvailable();
            return _service.Session.Previews >= InspectionRules.MaxUnusableFrames && _vm.CurrentResult is not null;
        });

        Assert.True(_vm.IsRunning);
        Assert.Null(_vm.ErrorMessage);

        _vm.StopCommand.Execute(null);
        await Within(running);
    }

    [Fact]
    public async Task A_camera_that_sends_only_unusable_frames_ends_the_run_with_the_camera_message()
    {
        for (var i = 0; i < InspectionRules.MaxUnusableFrames + 5; i++)
        {
            _service.Session.PreviewResults.Enqueue(FakeInspectionSession.Result() with { Status = InspectionStatus.InvalidInput });
        }

        await OpenPageAsync();
        _vm.IsCameraSource = true;
        var running = _vm.StartCommand.ExecuteAsync(null);
        while (!running.IsCompleted)
        {
            _camera.Session?.RaiseFrameAvailable();
            await Task.Delay(1);
            Assert.True(_service.Session.Previews <= InspectionRules.MaxUnusableFrames);
        }

        await Within(running);
        Assert.Equal(TextKeys.DatasetErrorCamera, _vm.ErrorMessage);
        Assert.Equal(InspectionRules.MaxUnusableFrames, _service.Session.Previews);
        Assert.False(_vm.IsRunning);
        Assert.True(_camera.Session!.IsDisposed);
    }

    // ===== life of the page =====

    [Fact]
    public async Task Changing_the_language_refreshes_the_texts_and_clears_old_messages()
    {
        await OpenPageAsync();
        _service.OpenStatus = InspectionStatus.NoChampion;
        await Within(_vm.StartCommand.ExecuteAsync(null).ContinueWith(_ => { }, TaskScheduler.Default));
        var changes = new List<string?>();
        _vm.PropertyChanged += (_, e) => changes.Add(e.PropertyName);

        _localizer.RaiseLanguageChanged();

        Assert.Contains(string.Empty, changes);
        Assert.Null(_vm.ErrorMessage);
    }

    [Fact]
    public void Disposing_the_page_stops_it_listening_to_language_changes()
    {
        using var page = Create();
        Assert.Equal(2, _localizer.Subscribers);

        page.Dispose();

        Assert.Equal(1, _localizer.Subscribers);
    }

    [Fact]
    public async Task Disposing_the_page_cancels_a_run_that_is_going()
    {
        var running = await StartFolderAsync(held: true);

        _vm.Dispose();
        await Within(running);

        Assert.Equal(1, _service.Session.Disposed);
        Assert.Equal(0, _activity.Held);
        Assert.Equal(0, _awake.Held);
    }

    [Fact]
    public void Missing_parts_are_rejected()
    {
        Assert.Throws<ArgumentNullException>(() => new InspectionViewModel(null!, _feedback, _trigger, _files, _dialogs, _camera, _server, _guard, _awake, _activity, new InspectionActivity(), _time, _localizer, _scope, _logs.CreateLogger<InspectionViewModel>()));
        Assert.Throws<ArgumentNullException>(() => new InspectionViewModel(_service, null!, _trigger, _files, _dialogs, _camera, _server, _guard, _awake, _activity, new InspectionActivity(), _time, _localizer, _scope, _logs.CreateLogger<InspectionViewModel>()));
        Assert.Throws<ArgumentNullException>(() => new InspectionViewModel(_service, _feedback, null!, _files, _dialogs, _camera, _server, _guard, _awake, _activity, new InspectionActivity(), _time, _localizer, _scope, _logs.CreateLogger<InspectionViewModel>()));
        Assert.Throws<ArgumentNullException>(() => new InspectionViewModel(_service, _feedback, _trigger, _files, _dialogs, _camera, _server, _guard, _awake, null!, new InspectionActivity(), _time, _localizer, _scope, _logs.CreateLogger<InspectionViewModel>()));
        Assert.Throws<ArgumentNullException>(() => new InspectionViewModel(_service, _feedback, _trigger, _files, null!, _camera, _server, _guard, _awake, _activity, new InspectionActivity(), _time, _localizer, _scope, _logs.CreateLogger<InspectionViewModel>()));
        Assert.Throws<ArgumentNullException>(() => new InspectionViewModel(_service, _feedback, _trigger, _files, _dialogs, _camera, null!, _guard, _awake, _activity, new InspectionActivity(), _time, _localizer, _scope, _logs.CreateLogger<InspectionViewModel>()));
    }

    // ===== the network camera =====

    [Fact]
    public async Task A_network_camera_set_on_the_station_is_offered_first_and_inspected_from()
    {
        var camera = _camera.SetNetworkCamera(FakeCameraService.Network("Line 1", "rtsp://192.168.1.50:554/live"))!;

        var running = await StartCameraAsync();

        Assert.True(_vm.Camera.IsNetwork);
        Assert.Equal("rtsp://192.168.1.50:554/live", _vm.Camera.SelectedDetail);
        Assert.Equal([CameraSource.Network(camera.Id)], _camera.Sources);
        Assert.Empty(_camera.Opened);

        _vm.StopCommand.Execute(null);
        await Within(running);
    }

    [Fact]
    public async Task The_local_camera_can_still_be_chosen_when_a_network_camera_is_set()
    {
        _camera.SetNetworkCamera(FakeCameraService.Network("Line 1"));
        _camera.LocalCameras = [new(0, "A"), new(1, "B"), new(2, "C")];
        await OpenPageAsync();
        _vm.Camera.IsLocal = true;
        _vm.Camera.SelectedOption = _vm.Camera.Options[2];
        _vm.IsCameraSource = true;

        var running = _vm.StartCommand.ExecuteAsync(null);
        await WaitUntilAsync(() => _service.Session.Previews >= 1 && _vm.CurrentResult is not null);

        Assert.Equal([CameraSource.Local(2)], _camera.Sources);

        _vm.StopCommand.Execute(null);
        await Within(running);
    }

    [Theory]
    [InlineData(CameraOpenStatus.NotConfigured, TextKeys.CameraErrorNotConfigured)]
    [InlineData(CameraOpenStatus.Unreachable, TextKeys.CameraErrorUnreachable)]
    public async Task A_network_camera_that_is_not_opened_says_why_and_closes_the_session(CameraOpenStatus status, string message)
    {
        _camera.SetNetworkCamera(FakeCameraService.Network("Line 1"));
        _camera.Session = null;
        _camera.FailureStatus = status;
        await OpenPageAsync();
        _vm.IsCameraSource = true;

        await Within(_vm.StartCommand.ExecuteAsync(null));

        Assert.Equal(message, _vm.ErrorMessage);
        Assert.Equal(1, _service.Session.Disposed);
        Assert.False(_vm.IsRunning);
    }

    [Fact]
    public async Task A_camera_that_stops_by_itself_ends_the_run_with_a_message_and_frees_everything()
    {
        var running = await StartCameraAsync();
        var session = _camera.Session!;

        session.Lose();
        await Within(running);

        Assert.False(_vm.IsRunning);
        Assert.Equal(TextKeys.CameraErrorLost, _vm.ErrorMessage);
        Assert.True(session.IsDisposed);
        Assert.Equal(0, session.Subscribers);
        Assert.Equal(1, _service.Session.Disposed);
        Assert.Equal(0, _activity.Held);
    }

    [Fact]
    public async Task Stopping_a_camera_run_is_not_reported_as_a_lost_camera()
    {
        var running = await StartCameraAsync();

        _vm.StopCommand.Execute(null);
        await Within(running);
        _camera.Session!.Lose();
        await Task.Delay(50);

        Assert.NotEqual(TextKeys.CameraErrorLost, _vm.ErrorMessage);
    }

    [Fact]
    public async Task A_stream_that_is_being_reopened_is_said_so_and_nothing_is_inspected_meanwhile()
    {
        var running = await StartCameraAsync();
        var session = _camera.Session!;
        var previews = _service.Session.Previews;

        session.SetReconnecting(true);
        await WaitUntilAsync(() => _vm.Camera.IsReconnecting);
        await Task.Delay(50);

        // No new picture, so no new verdict: the one on the screen is not repeated as if it were live.
        Assert.Equal(previews, _service.Session.Previews);
        Assert.Equal(TextKeys.CameraReconnecting, _vm.Camera.ReconnectingMessage);
        Assert.True(_vm.IsRunning);

        session.SetReconnecting(false);
        session.RaiseFrameAvailable();
        await WaitUntilAsync(() => !_vm.Camera.IsReconnecting && _service.Session.Previews > previews);

        session.SetReconnecting(true);
        await WaitUntilAsync(() => _vm.Camera.IsReconnecting);
        _vm.StopCommand.Execute(null);
        await Within(running);
        Assert.False(_vm.Camera.IsReconnecting);
    }
}
