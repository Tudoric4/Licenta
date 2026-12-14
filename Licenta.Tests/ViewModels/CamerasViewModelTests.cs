using Licenta.Core.Auth;
using Licenta.Core.Camera;
using Licenta.Core.Dataset;
using Licenta.Core.Ui;
using Licenta.Core.ViewModels;
using Licenta.Tests.Fakes;

namespace Licenta.Tests.ViewModels;

public sealed class CamerasViewModelTests : IDisposable
{
    private const string Address = "rtsp://192.168.1.50:8554/live";
    private const string Password = "Tr1cky-P@ss:word";

    private readonly FakeLocalizer _localizer = new();
    private readonly FakeSessionGuard _guard = new();
    private readonly FakeDialogService _dialogs = new();
    private readonly ManualTimeProvider _time = new();
    private readonly ViewScope _scope = new();
    private readonly ListLoggerProvider _logs = new();
    private readonly FakeSessionContext _session = new(new AuthenticatedUser(1, "admin", Role.Admin));
    private readonly FakeProjectStore _files = new();
    private readonly FakeSecretProtector _protector = new();
    private readonly FakeCameraService _camera = new();
    private readonly NetworkCameraStore _store;

    public CamerasViewModelTests()
    {
        _store = new NetworkCameraStore(_files, _protector, _session, _logs.CreateLogger<NetworkCameraStore>());
    }

    public void Dispose()
    {
        _store.Dispose();
        _scope.Dispose();
        _logs.Dispose();
    }

    private CamerasViewModel Create() => new(_store, _camera, _guard, _session, _dialogs, _time, _localizer, _scope);

    private async Task<Guid> StoreAsync(string name, string address = Address, string? userName = "operator1", string? password = Password)
    {
        var result = await _store.SaveAsync(null, name, address, userName, password);
        Assert.Equal(NetworkCameraSaveStatus.Saved, result.Status);
        return result.Id;
    }

    /// <summary>A page with one stored camera, picked in the list.</summary>
    private async Task<CamerasViewModel> CreateWithCameraAsync(string? userName = "operator1", string? password = Password)
    {
        await StoreAsync("Line 1", Address, userName, password);
        var vm = Create();
        await vm.OnNavigatedToAsync();
        vm.SelectedNetworkCamera = vm.NetworkCameras[0];
        return vm;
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

    [Fact]
    public async Task An_empty_station_shows_no_camera_and_offers_to_add_one()
    {
        var vm = Create();

        await vm.OnNavigatedToAsync();

        Assert.Equal(AppPage.Cameras, vm.Page);
        Assert.True(vm.IsAdministrator);
        Assert.Empty(vm.NetworkCameras);
        Assert.True(vm.HasNoNetworkCamera);
        Assert.Equal($"{TextKeys.CamerasCount}|0|16", vm.CountText);
        Assert.False(vm.IsEditorOpen);
        Assert.True(vm.AddCameraCommand.CanExecute(null));
        Assert.False(vm.TestCameraCommand.CanExecute(null));
        Assert.False(vm.RemoveCameraCommand.CanExecute(null));
        Assert.Null(vm.TestHint);
    }

    [Fact]
    public async Task A_new_camera_needs_a_name_and_is_stored_without_showing_its_password()
    {
        var vm = Create();
        await vm.OnNavigatedToAsync();
        vm.AddCameraCommand.Execute(null);
        Assert.True(vm.IsEditorOpen);
        Assert.True(vm.IsNewCamera);
        Assert.Equal(TextKeys.CamerasNewTitle, vm.EditorTitle);
        Assert.Equal(TextKeys.CamerasTestSaveFirst, vm.TestHint);
        Assert.False(vm.TestCameraCommand.CanExecute(null));
        Assert.False(vm.RemoveCameraCommand.CanExecute(null));

        vm.CameraAddress = " RTSP://192.168.1.50:8554/live ";
        vm.CameraUserName = "operator1";
        Assert.False(await vm.SaveCameraAsync(Password));
        Assert.Equal(TextKeys.CamerasErrorName, vm.NetworkError);
        Assert.Equal(0, _guard.Calls);
        Assert.Empty(_files.Files);

        vm.CameraName = " Line 1 ";
        Assert.True(await vm.SaveCameraAsync(Password));

        Assert.Equal(TextKeys.CamerasSaved, vm.NetworkInfo);
        Assert.Null(vm.NetworkError);
        Assert.Equal(1, _guard.Calls);
        var stored = Assert.Single(vm.NetworkCameras);
        Assert.Same(stored, vm.SelectedNetworkCamera);
        Assert.Equal("Line 1", vm.CameraName);
        Assert.Equal(Address, vm.CameraAddress);
        Assert.False(vm.IsNewCamera);
        Assert.Equal(TextKeys.CamerasEditTitle, vm.EditorTitle);
        Assert.True(vm.CameraHasPassword);
        Assert.Equal(TextKeys.CamerasPasswordKept, vm.CameraPasswordHint);
        Assert.Null(vm.TestHint);
        Assert.True(vm.TestCameraCommand.CanExecute(null));
        Assert.True(vm.RemoveCameraCommand.CanExecute(null));
        Assert.Equal($"{TextKeys.CamerasCount}|1|16", vm.CountText);
        Assert.Equal(Password, (await _store.GetSettingsAsync(stored.Id))!.Password);
        Assert.DoesNotContain(Password, _logs.AllText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_page_is_told_to_empty_the_password_box_whenever_the_editor_changes_camera()
    {
        await StoreAsync("Line 1");
        await StoreAsync("Line 2", "rtsp://10.0.0.2/a", null, null);
        var vm = Create();
        await vm.OnNavigatedToAsync();
        var resets = 0;
        vm.EditorReset += (_, _) => resets++;

        vm.SelectedNetworkCamera = vm.NetworkCameras[0];
        Assert.Equal(1, resets);
        vm.SelectedNetworkCamera = vm.NetworkCameras[1];
        Assert.Equal(2, resets);
        vm.CancelEditCommand.Execute(null);
        Assert.Equal(3, resets);
        vm.AddCameraCommand.Execute(null);
        Assert.True(resets >= 4);
    }

    [Fact]
    public async Task A_name_already_used_is_refused_with_its_own_message()
    {
        await StoreAsync("Line 1");
        var vm = Create();
        await vm.OnNavigatedToAsync();
        vm.AddCameraCommand.Execute(null);
        vm.CameraName = "LINE 1";
        vm.CameraAddress = "rtsp://10.0.0.2/a";

        Assert.False(await vm.SaveCameraAsync(string.Empty));

        Assert.Equal(TextKeys.CamerasErrorDuplicateName, vm.NetworkError);
        Assert.True(vm.IsNewCamera);
        Assert.Single(await _store.ListAsync());
    }

    [Fact]
    public async Task A_full_station_offers_no_new_camera()
    {
        for (var i = 0; i < NetworkCameraStore.MaxCameras; i++)
        {
            await StoreAsync($"Camera {i}", $"rtsp://10.0.0.{i + 1}/a", null, null);
        }

        var vm = Create();
        await vm.OnNavigatedToAsync();

        Assert.Equal(NetworkCameraStore.MaxCameras, vm.NetworkCameras.Count);
        Assert.False(vm.AddCameraCommand.CanExecute(null));
    }

    [Fact]
    public async Task Picking_a_camera_fills_the_editor_and_a_change_is_stored_on_the_same_camera()
    {
        var first = await StoreAsync("Line 1");
        await StoreAsync("Line 2", "rtsp://10.0.0.2/a", null, null);
        var vm = Create();
        await vm.OnNavigatedToAsync();
        Assert.False(vm.IsEditorOpen);

        vm.SelectedNetworkCamera = vm.NetworkCameras.Single(camera => camera.Id == first);
        Assert.True(vm.IsEditorOpen);
        Assert.Equal("Line 1", vm.CameraName);
        Assert.Equal("operator1", vm.CameraUserName);

        vm.CameraName = "Line 1 renamed";
        vm.CameraAddress = "rtsp://192.168.1.50:8554/other";
        Assert.Equal(TextKeys.CamerasTestSaveFirst, vm.TestHint);
        Assert.True(await vm.SaveCameraAsync(string.Empty));

        Assert.Equal(first, vm.SelectedNetworkCamera!.Id);
        Assert.Equal(["Line 1 renamed", "Line 2"], vm.NetworkCameras.Select(camera => camera.Name));
        Assert.True(vm.CameraHasPassword);
        Assert.Equal(Password, (await _store.GetSettingsAsync(first))!.Password);
    }

    [Fact]
    public async Task A_password_that_cannot_follow_the_camera_is_said_to_be_dropped()
    {
        var vm = await CreateWithCameraAsync();
        vm.CameraAddress = "rtsp://192.168.1.99:8554/live";

        Assert.True(await vm.SaveCameraAsync(string.Empty));

        Assert.Equal(TextKeys.CamerasSavedPasswordDropped, vm.NetworkInfo);
        Assert.False(vm.CameraHasPassword);
    }

    [Fact]
    public async Task The_password_can_be_removed_on_purpose()
    {
        var vm = await CreateWithCameraAsync();
        vm.ClearCameraPassword = true;

        Assert.True(await vm.SaveCameraAsync(string.Empty));

        Assert.Equal(TextKeys.CamerasSaved, vm.NetworkInfo);
        Assert.False(vm.CameraHasPassword);
        Assert.False(vm.ClearCameraPassword);
    }

    [Theory]
    [InlineData("http://192.168.1.50/stream", "", "", TextKeys.CamerasErrorAddress)]
    [InlineData("C:\\clip.mp4", "", "", TextKeys.CamerasErrorAddress)]
    [InlineData("rtsp://u:p@192.168.1.50/stream", "", "", TextKeys.CamerasErrorAddress)]
    [InlineData("rtsp://192.168.1.50/stream", "", "secret", TextKeys.CamerasErrorCredentials)]
    [InlineData("rtsp://192.168.1.50/stream", "a b", "secret", TextKeys.CamerasErrorCredentials)]
    public async Task What_the_store_refuses_is_said_and_the_fields_stay_as_typed(string address, string userName, string password, string message)
    {
        var vm = Create();
        await vm.OnNavigatedToAsync();
        vm.AddCameraCommand.Execute(null);
        vm.CameraName = "Line 1";
        vm.CameraAddress = address;
        vm.CameraUserName = userName;

        Assert.False(await vm.SaveCameraAsync(password));

        Assert.Equal(message, vm.NetworkError);
        Assert.Null(vm.NetworkInfo);
        Assert.Equal(address, vm.CameraAddress);
        Assert.True(vm.IsEditorOpen);
        Assert.Empty(_files.Files);
    }

    [Fact]
    public async Task A_disk_failure_is_reported_as_such()
    {
        var vm = Create();
        await vm.OnNavigatedToAsync();
        vm.AddCameraCommand.Execute(null);
        vm.CameraName = "Line 1";
        vm.CameraAddress = Address;
        _files.FailWritesAfter = 0;

        Assert.False(await vm.SaveCameraAsync(string.Empty));

        Assert.Equal(TextKeys.CamerasErrorStorage, vm.NetworkError);
        Assert.False(vm.IsBusy);
    }

    [Fact]
    public async Task A_camera_removed_elsewhere_meanwhile_is_said_and_the_list_is_read_again()
    {
        var vm = await CreateWithCameraAsync();
        await _store.RemoveAsync(vm.SelectedNetworkCamera!.Id);
        vm.CameraAddress = "rtsp://10.0.0.9/a";

        Assert.False(await vm.SaveCameraAsync(string.Empty));

        Assert.Equal(TextKeys.CamerasErrorNotFound, vm.NetworkError);
        Assert.Empty(vm.NetworkCameras);
        Assert.False(vm.IsEditorOpen);
    }

    [Fact]
    public async Task Cancel_closes_a_new_camera_and_puts_back_what_is_stored_for_an_old_one()
    {
        var vm = await CreateWithCameraAsync();
        vm.CameraName = "typed";
        vm.CancelEditCommand.Execute(null);
        Assert.Equal("Line 1", vm.CameraName);
        Assert.True(vm.IsEditorOpen);
        Assert.Null(vm.TestHint);

        vm.AddCameraCommand.Execute(null);
        Assert.Null(vm.SelectedNetworkCamera);
        vm.CameraName = "new";
        vm.CancelEditCommand.Execute(null);
        Assert.False(vm.IsEditorOpen);
        Assert.False(vm.IsNewCamera);
        Assert.Equal(string.Empty, vm.CameraName);
    }

    [Fact]
    public async Task Removing_asks_first_and_a_no_changes_nothing()
    {
        var vm = await CreateWithCameraAsync();
        _dialogs.Answer = false;

        await vm.RemoveCameraCommand.ExecuteAsync(null);

        var call = Assert.Single(_dialogs.Calls);
        Assert.Equal(TextKeys.CamerasRemoveConfirmTitle, call.Title);
        Assert.Equal(TextKeys.CamerasRemoveConfirmMessage + "|Line 1", call.Message);
        Assert.Equal(TextKeys.CamerasRemove, call.ConfirmText);
        Assert.Equal(0, _guard.Calls);
        Assert.Single(await _store.ListAsync());
        Assert.Null(vm.NetworkInfo);
    }

    [Fact]
    public async Task Removing_forgets_the_camera_and_closes_the_editor()
    {
        var vm = await CreateWithCameraAsync();
        await StoreAsync("Line 2", "rtsp://10.0.0.2/a", null, null);

        await vm.RemoveCameraCommand.ExecuteAsync(null);

        Assert.Equal(TextKeys.CamerasRemoved + "|Line 1", vm.NetworkInfo);
        Assert.Equal(1, _guard.Calls);
        Assert.Equal("Line 2", Assert.Single(vm.NetworkCameras).Name);
        Assert.False(vm.IsEditorOpen);
        Assert.Null(vm.SelectedNetworkCamera);
        Assert.False(vm.RemoveCameraCommand.CanExecute(null));
    }

    [Fact]
    public async Task An_operator_cannot_use_the_page_even_if_it_is_shown()
    {
        await StoreAsync("Line 1");
        _session.CurrentUser = new AuthenticatedUser(2, "worker", Role.Operator);
        var vm = Create();

        await vm.OnNavigatedToAsync();

        Assert.False(vm.IsAdministrator);
        Assert.False(vm.CanEdit);
        Assert.Empty(vm.NetworkCameras);
        Assert.False(vm.AddCameraCommand.CanExecute(null));
        Assert.False(vm.RefreshLocalCommand.CanExecute(null));
        Assert.False(vm.TestLocalCommand.CanExecute(null));
        vm.AddCameraCommand.Execute(null);
        Assert.False(await vm.SaveCameraAsync(string.Empty));
        await vm.TestLocalCommand.ExecuteAsync(null);
        Assert.Empty(_camera.Sources);
        Assert.Single(await _store.ListAsync());
    }

    [Fact]
    public async Task A_session_that_stopped_being_an_administrator_is_refused_by_the_store_and_checked()
    {
        var vm = await CreateWithCameraAsync();
        _session.CurrentUser = new AuthenticatedUser(2, "worker", Role.Operator);
        vm.CameraAddress = "rtsp://evil.example/x";

        Assert.False(await vm.SaveCameraAsync(string.Empty));
        Assert.Equal(TextKeys.ErrorNotAuthorized, vm.NetworkError);
        Assert.Equal(1, _guard.Calls);

        vm.CameraAddress = Address;
        await vm.RemoveCameraCommand.ExecuteAsync(null);
        Assert.Equal(TextKeys.ErrorNotAuthorized, vm.NetworkError);
        Assert.Equal(2, _guard.Calls);
        Assert.Equal(Address, Assert.Single(await _store.ListAsync()).Address);
    }

    [Fact]
    public async Task The_test_is_offered_only_while_the_fields_show_what_is_saved()
    {
        var vm = await CreateWithCameraAsync();
        Assert.True(vm.TestCameraCommand.CanExecute(null));

        vm.CameraAddress = "rtsp://192.168.1.99/live";
        Assert.False(vm.TestCameraCommand.CanExecute(null));
        Assert.Equal(TextKeys.CamerasTestSaveFirst, vm.TestHint);

        vm.CameraAddress = Address;
        vm.CameraUserName = "someone";
        Assert.False(vm.TestCameraCommand.CanExecute(null));

        vm.CameraUserName = "operator1";
        vm.CameraName = "Line 1 b";
        Assert.False(vm.TestCameraCommand.CanExecute(null));

        vm.CameraName = "Line 1";
        Assert.True(vm.TestCameraCommand.CanExecute(null));
        Assert.Null(vm.TestHint);
    }

    [Fact]
    public async Task Testing_opens_the_saved_camera_reports_the_picture_size_and_closes_it()
    {
        var vm = await CreateWithCameraAsync();
        _camera.Session!.Frame = new CameraFrame(1920, 1080, []);

        await vm.TestCameraCommand.ExecuteAsync(null);

        Assert.Equal([CameraSource.Network(vm.SelectedNetworkCamera!.Id)], _camera.Sources);
        Assert.Equal(TextKeys.CamerasTestOk + "|1920|1080", vm.NetworkInfo);
        Assert.Null(vm.NetworkError);
        Assert.True(_camera.Session.IsDisposed);
        Assert.Equal(0, _camera.Session.Subscribers);
        Assert.False(vm.IsBusy);
    }

    [Fact]
    public async Task Testing_waits_for_the_first_picture()
    {
        var vm = await CreateWithCameraAsync();
        var session = _camera.Session!;
        session.Frame = null;

        var testing = vm.TestCameraCommand.ExecuteAsync(null);
        await WaitUntilAsync(() => session.Subscribers == 1);
        Assert.True(vm.IsBusy);
        Assert.False(vm.CanEdit);
        Assert.False(vm.RemoveCameraCommand.CanExecute(null));
        session.Frame = new CameraFrame(640, 480, []);
        session.RaiseFrameAvailable();
        await testing.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(TextKeys.CamerasTestOk + "|640|480", vm.NetworkInfo);
        Assert.True(session.IsDisposed);
    }

    [Fact]
    public async Task A_camera_that_opens_but_sends_nothing_in_time_is_reported_and_closed()
    {
        var vm = await CreateWithCameraAsync();
        var session = _camera.Session!;
        session.Frame = null;

        var testing = vm.TestCameraCommand.ExecuteAsync(null);
        await WaitUntilAsync(() => _time.ActiveTimers >= 1 && session.Subscribers == 1);
        _time.Advance(CamerasViewModel.TestTimeout);
        await testing.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(TextKeys.CamerasTestNoPicture, vm.NetworkError);
        Assert.Null(vm.NetworkInfo);
        Assert.True(session.IsDisposed);
        Assert.Equal(0, session.Subscribers);
    }

    [Fact]
    public async Task A_camera_that_stops_during_the_test_is_reported_and_closed()
    {
        var vm = await CreateWithCameraAsync();
        var session = _camera.Session!;
        session.Frame = null;

        var testing = vm.TestCameraCommand.ExecuteAsync(null);
        await WaitUntilAsync(() => session.Subscribers == 1);
        session.Lose();
        await testing.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(TextKeys.CamerasTestNoPicture, vm.NetworkError);
        Assert.True(session.IsDisposed);
    }

    [Theory]
    [InlineData(CameraOpenStatus.NotConfigured, TextKeys.CameraErrorNotConfigured)]
    [InlineData(CameraOpenStatus.Unreachable, TextKeys.CameraErrorUnreachable)]
    [InlineData(CameraOpenStatus.NotFound, TextKeys.DatasetErrorCamera)]
    public async Task A_camera_that_does_not_open_says_why(CameraOpenStatus status, string message)
    {
        var vm = await CreateWithCameraAsync();
        _camera.Session = null;
        _camera.FailureStatus = status;

        await vm.TestCameraCommand.ExecuteAsync(null);

        Assert.Equal(message, vm.NetworkError);
        Assert.Null(vm.NetworkInfo);
    }

    [Fact]
    public async Task The_local_cameras_are_listed_by_name_and_the_one_picked_is_tested()
    {
        var vm = Create();
        await vm.OnNavigatedToAsync();

        Assert.Equal(["USB camera", "Integrated camera"], vm.LocalCameras.Select(option => option.Name));
        Assert.Null(vm.LocalEmptyText);
        Assert.Same(vm.LocalCameras[0], vm.SelectedLocalCamera);

        vm.SelectedLocalCamera = vm.LocalCameras[1];
        _camera.Session!.Frame = new CameraFrame(1280, 720, []);
        await vm.TestLocalCommand.ExecuteAsync(null);

        Assert.Equal([CameraSource.Local(1)], _camera.Sources);
        Assert.Equal(TextKeys.CamerasTestOk + "|1280|720", vm.LocalInfo);
        Assert.Null(vm.NetworkInfo);
        Assert.True(_camera.Session.IsDisposed);
    }

    [Fact]
    public async Task Refreshing_finds_a_camera_plugged_in_later_and_keeps_the_pick()
    {
        var vm = Create();
        await vm.OnNavigatedToAsync();
        vm.SelectedLocalCamera = vm.LocalCameras[1];

        _camera.LocalCameras!.Add(new LocalCameraInfo(2, "Microscope"));
        await vm.RefreshLocalCommand.ExecuteAsync(null);

        Assert.Equal(3, vm.LocalCameras.Count);
        Assert.Equal(CameraSource.Local(1), vm.SelectedLocalCamera!.Source);
    }

    [Fact]
    public async Task No_local_camera_or_no_answer_from_windows_is_said()
    {
        _camera.LocalCameras = [];
        var vm = Create();
        await vm.OnNavigatedToAsync();
        Assert.Equal(TextKeys.CameraLocalNone, vm.LocalEmptyText);
        Assert.Null(vm.SelectedLocalCamera);
        Assert.False(vm.TestLocalCommand.CanExecute(null));

        _camera.LocalCameras = null;
        await vm.RefreshLocalCommand.ExecuteAsync(null);
        Assert.Equal(TextKeys.CamerasLocalListFailed, vm.LocalEmptyText);

        // The first camera is still offered: it may well be there.
        Assert.Equal(CameraSource.Local(0), Assert.Single(vm.LocalCameras).Source);
    }

    [Fact]
    public async Task The_texts_follow_the_language()
    {
        var vm = await CreateWithCameraAsync();
        _localizer.Suffix = "!";

        _localizer.RaiseLanguageChanged();

        Assert.Equal(TextKeys.CamerasEditTitle + "!", vm.EditorTitle);
        Assert.Equal(TextKeys.CamerasPasswordKept + "!", vm.CameraPasswordHint);
        Assert.Equal("Line 1", vm.CameraName);
    }

    [Fact]
    public void The_dependencies_are_required()
    {
        Assert.Throws<ArgumentNullException>(() => new CamerasViewModel(null!, _camera, _guard, _session, _dialogs, _time, _localizer, _scope));
        Assert.Throws<ArgumentNullException>(() => new CamerasViewModel(_store, null!, _guard, _session, _dialogs, _time, _localizer, _scope));
        Assert.Throws<ArgumentNullException>(() => new CamerasViewModel(_store, _camera, null!, _session, _dialogs, _time, _localizer, _scope));
        Assert.Throws<ArgumentNullException>(() => new CamerasViewModel(_store, _camera, _guard, null!, _dialogs, _time, _localizer, _scope));
        Assert.Throws<ArgumentNullException>(() => new CamerasViewModel(_store, _camera, _guard, _session, null!, _time, _localizer, _scope));
        Assert.Throws<ArgumentNullException>(() => new CamerasViewModel(_store, _camera, _guard, _session, _dialogs, null!, _localizer, _scope));
        Assert.Throws<ArgumentNullException>(() => new CamerasViewModel(_store, _camera, _guard, _session, _dialogs, _time, null!, _scope));
        Assert.Throws<ArgumentNullException>(() => new CamerasViewModel(_store, _camera, _guard, _session, _dialogs, _time, _localizer, null!));
    }
}
