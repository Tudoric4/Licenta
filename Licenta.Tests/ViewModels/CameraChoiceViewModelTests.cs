using Licenta.Core.Camera;
using Licenta.Core.Ui;
using Licenta.Core.ViewModels;
using Licenta.Tests.Fakes;

namespace Licenta.Tests.ViewModels;

public sealed class CameraChoiceViewModelTests
{
    private readonly FakeCameraService _camera = new();
    private readonly FakeLocalizer _localizer = new();
    private readonly CameraChoiceViewModel _vm;

    public CameraChoiceViewModelTests()
    {
        _vm = new CameraChoiceViewModel(_camera, _localizer);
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
    public void Before_anything_is_read_nothing_can_be_opened()
    {
        Assert.True(_vm.IsLocal);
        Assert.False(_vm.HasNetworkCamera);
        Assert.Empty(_vm.Options);
        Assert.Null(_vm.SelectedOption);
        Assert.Null(_vm.ToSource());
        Assert.False(_vm.IsReconnecting);
        Assert.Null(_vm.ReconnectingMessage);
    }

    [Fact]
    public async Task Without_network_cameras_the_local_ones_are_offered_by_name_and_the_first_is_picked()
    {
        await _vm.RefreshAsync();

        Assert.True(_vm.IsLocal);
        Assert.False(_vm.HasNetworkCamera);
        Assert.Equal(TextKeys.CameraNetworkNotSet, _vm.NetworkHint);
        Assert.Equal(["USB camera", "Integrated camera"], _vm.Options.Select(option => option.Name));
        Assert.Equal(CameraSource.Local(0), _vm.ToSource());
        Assert.Null(_vm.SelectedDetail);
        Assert.Null(_vm.NoOptionsText);

        _vm.SelectedOption = _vm.Options[1];
        Assert.Equal(CameraSource.Local(1), _vm.ToSource());
    }

    [Fact]
    public async Task With_network_cameras_the_network_kind_is_the_default_and_the_cameras_are_listed_by_name()
    {
        var line1 = _camera.NetworkCameras.AddAndReturn(FakeCameraService.Network("Line 1", "rtsp://10.0.0.1:554/a", "operator1", hasPassword: true));
        var line2 = _camera.NetworkCameras.AddAndReturn(FakeCameraService.Network("Line 2", "rtsp://10.0.0.2:554/b"));
        var changed = new List<string?>();
        _vm.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        await _vm.RefreshAsync();

        Assert.True(_vm.IsNetwork);
        Assert.Null(_vm.NetworkHint);
        Assert.Equal(["Line 1", "Line 2"], _vm.Options.Select(option => option.Name));
        Assert.Equal(CameraSource.Network(line1.Id), _vm.ToSource());
        Assert.Equal("rtsp://10.0.0.1:554/a", _vm.SelectedDetail);
        Assert.Contains(nameof(CameraChoiceViewModel.Options), changed);
        Assert.Contains(nameof(CameraChoiceViewModel.SelectedOption), changed);

        _vm.SelectedOption = _vm.Options[1];
        Assert.Equal(CameraSource.Network(line2.Id), _vm.ToSource());
        Assert.Equal("rtsp://10.0.0.2:554/b", _vm.SelectedDetail);

        // What the pages show never holds the user name.
        Assert.DoesNotContain(_vm.Options, option => option.Detail!.Contains("operator1", StringComparison.Ordinal) || option.Name.Contains("operator1", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Each_kind_remembers_its_own_pick()
    {
        _camera.NetworkCameras.Add(FakeCameraService.Network("Line 1"));
        var line2 = _camera.NetworkCameras.AddAndReturn(FakeCameraService.Network("Line 2"));
        await _vm.RefreshAsync();
        _vm.SelectedOption = _vm.Options[1];

        _vm.IsLocal = true;
        _vm.SelectedOption = _vm.Options[1];
        Assert.Equal(CameraSource.Local(1), _vm.ToSource());

        _vm.IsNetwork = true;
        Assert.Equal(CameraSource.Network(line2.Id), _vm.ToSource());

        // And a refresh keeps both.
        await _vm.RefreshAsync();
        Assert.Equal(CameraSource.Network(line2.Id), _vm.ToSource());
        _vm.IsLocal = true;
        Assert.Equal(CameraSource.Local(1), _vm.ToSource());
    }

    [Fact]
    public async Task Each_kind_has_its_own_bound_pick_and_switching_the_kind_changes_neither()
    {
        var line2 = _camera.NetworkCameras.AddAndReturn(FakeCameraService.Network("Line 2"));
        _camera.NetworkCameras.Add(FakeCameraService.Network("Line 1"));
        await _vm.RefreshAsync();
        var changed = new List<string?>();
        _vm.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        _vm.SelectedNetworkOption = _vm.NetworkCameras.Single(option => option.Name == "Line 2");
        _vm.SelectedLocalOption = _vm.LocalCameras[1];
        Assert.Contains(nameof(CameraChoiceViewModel.SelectedNetworkOption), changed);
        Assert.Contains(nameof(CameraChoiceViewModel.SelectedLocalOption), changed);

        _vm.IsLocal = true;
        _vm.IsNetwork = true;

        Assert.Equal(CameraSource.Network(line2.Id), _vm.SelectedNetworkOption!.Source);
        Assert.Equal(CameraSource.Local(1), _vm.SelectedLocalOption!.Source);
        Assert.Equal(CameraSource.Network(line2.Id), _vm.ToSource());

        // A camera of the other list, or null, is not taken by the wrong kind.
        _vm.SelectedLocalOption = _vm.NetworkCameras[0];
        _vm.SelectedNetworkOption = null;
        Assert.Equal(CameraSource.Local(1), _vm.SelectedLocalOption!.Source);
        Assert.Equal(CameraSource.Network(line2.Id), _vm.SelectedNetworkOption!.Source);
    }

    [Fact]
    public async Task What_the_list_control_sets_while_its_items_change_is_not_a_choice()
    {
        await _vm.RefreshAsync();
        _vm.SelectedOption = _vm.Options[1];

        // A combo box sets null while its items are replaced, and nothing outside the list counts.
        _vm.SelectedOption = null;
        _vm.SelectedOption = new CameraOption(CameraSource.Local(7), "Elsewhere", null);

        Assert.Equal(CameraSource.Local(1), _vm.ToSource());
    }

    [Fact]
    public async Task A_picked_camera_that_is_gone_gives_way_to_the_first_one()
    {
        _camera.NetworkCameras.Add(FakeCameraService.Network("Line 1"));
        _camera.NetworkCameras.Add(FakeCameraService.Network("Line 2"));
        await _vm.RefreshAsync();
        _vm.SelectedOption = _vm.Options[1];
        _vm.IsLocal = true;
        _vm.SelectedOption = _vm.Options[1];

        _camera.NetworkCameras.RemoveAt(1);
        _camera.LocalCameras!.RemoveAt(1);
        await _vm.RefreshAsync();

        Assert.Equal(CameraSource.Local(0), _vm.ToSource());
        _vm.IsNetwork = true;
        Assert.Equal(CameraSource.Network(_camera.NetworkCameras[0].Id), _vm.ToSource());
    }

    [Fact]
    public async Task A_choice_of_kind_made_by_the_user_is_kept_by_later_refreshes()
    {
        _camera.NetworkCameras.Add(FakeCameraService.Network("Line 1"));
        await _vm.RefreshAsync();

        _vm.IsLocal = true;
        await _vm.RefreshAsync();
        Assert.True(_vm.IsLocal);

        _vm.IsNetwork = true;
        await _vm.RefreshAsync();
        Assert.True(_vm.IsNetwork);
    }

    [Fact]
    public async Task A_camera_added_since_the_last_visit_is_offered_first_and_picked()
    {
        // Local chosen, then an administrator added a camera: nobody had picked Local over it.
        _camera.NetworkCameras.Add(FakeCameraService.Network("Line 1"));
        await _vm.RefreshAsync();
        _vm.IsLocal = true;

        var added = _camera.NetworkCameras.AddAndReturn(FakeCameraService.Network("Line 2"));
        await _vm.RefreshAsync();

        Assert.True(_vm.IsNetwork);
        Assert.Equal(CameraSource.Network(added.Id), _vm.ToSource());

        // The same cameras again: the choice stays.
        _vm.IsLocal = true;
        await _vm.RefreshAsync();
        Assert.True(_vm.IsLocal);
    }

    [Fact]
    public async Task A_list_that_came_back_empty_once_does_not_make_the_cameras_look_new()
    {
        _camera.NetworkCameras.Add(FakeCameraService.Network("A line"));
        var b = _camera.NetworkCameras.AddAndReturn(FakeCameraService.Network("B line"));
        await _vm.RefreshAsync();
        _vm.SelectedOption = _vm.Options[1];
        _vm.IsLocal = true;

        var saved = _camera.NetworkCameras.ToList();
        _camera.NetworkCameras.Clear();
        await _vm.RefreshAsync();
        _camera.NetworkCameras.AddRange(saved);
        await _vm.RefreshAsync();

        // Back to the network kind (it had none for a moment), with the camera picked before.
        _vm.IsNetwork = true;
        Assert.Equal(CameraSource.Network(b.Id), _vm.ToSource());
    }

    [Fact]
    public async Task Without_network_cameras_the_choice_goes_back_to_the_local_ones()
    {
        _camera.NetworkCameras.Add(FakeCameraService.Network("Line 1"));
        await _vm.RefreshAsync();
        _vm.IsNetwork = true;

        _camera.NetworkCameras.Clear();
        await _vm.RefreshAsync();

        Assert.True(_vm.IsLocal);
        Assert.Equal(CameraSource.Local(0), _vm.ToSource());
    }

    [Fact]
    public async Task An_empty_list_says_why_and_offers_nothing_to_open()
    {
        _camera.LocalCameras!.Clear();
        await _vm.RefreshAsync();

        Assert.False(_vm.HasOptions);
        Assert.Null(_vm.ToSource());
        Assert.Equal(TextKeys.CameraLocalNone, _vm.NoOptionsText);
    }

    [Fact]
    public async Task When_windows_cannot_be_asked_the_first_camera_is_offered_under_a_generic_name()
    {
        _camera.LocalCameras = null;

        await _vm.RefreshAsync();

        var only = Assert.Single(_vm.Options);
        Assert.Equal(TextKeys.CameraLocalGeneric + "|1", only.Name);
        Assert.Equal(CameraSource.Local(0), _vm.ToSource());
    }

    [Fact]
    public async Task Cameras_without_a_name_or_with_the_same_name_are_told_apart()
    {
        _camera.LocalCameras = [new(0, "HD Webcam"), new(1, string.Empty), new(2, "hd webcam")];

        await _vm.RefreshAsync();

        Assert.Equal(["HD Webcam (1)", TextKeys.CameraLocalGeneric + "|2", "hd webcam (3)"], _vm.Options.Select(option => option.Name));
    }

    [Fact]
    public async Task A_cancelled_refresh_changes_nothing()
    {
        var vm = new CameraChoiceViewModel(new CancellingCameraService(), _localizer);

        await vm.RefreshAsync();

        Assert.True(vm.IsLocal);
        Assert.Empty(vm.Options);
        Assert.Null(vm.ToSource());
    }

    [Theory]
    [InlineData(CameraOpenStatus.NotConfigured, TextKeys.CameraErrorNotConfigured)]
    [InlineData(CameraOpenStatus.Unreachable, TextKeys.CameraErrorUnreachable)]
    [InlineData(CameraOpenStatus.NotFound, TextKeys.DatasetErrorCamera)]
    [InlineData(CameraOpenStatus.Opened, TextKeys.DatasetErrorCamera)]
    public void Each_failure_has_its_message(CameraOpenStatus status, string key)
    {
        Assert.Equal(key, _vm.ErrorText(status));
        Assert.Equal(TextKeys.CameraErrorLost, _vm.LostText);
    }

    [Fact]
    public async Task A_watched_camera_shows_when_its_stream_is_being_reopened_and_when_it_is_back()
    {
        var session = new FakeCameraSession();
        var changed = new System.Collections.Concurrent.ConcurrentQueue<string?>();
        _vm.PropertyChanged += (_, e) => changed.Enqueue(e.PropertyName);
        _vm.Watch(session);
        Assert.False(_vm.IsReconnecting);

        session.SetReconnecting(true);

        // Followed on a pool thread here: the notification may come a moment after the flag.
        await WaitUntilAsync(() => _vm.IsReconnecting && changed.Contains(nameof(CameraChoiceViewModel.ReconnectingMessage)));
        Assert.Equal(TextKeys.CameraReconnecting, _vm.ReconnectingMessage);

        session.SetReconnecting(false);
        await WaitUntilAsync(() => !_vm.IsReconnecting);
        Assert.Null(_vm.ReconnectingMessage);

        // And again: every change is followed, not only the first.
        session.SetReconnecting(true);
        await WaitUntilAsync(() => _vm.IsReconnecting);
    }

    [Fact]
    public void A_camera_already_being_reopened_when_it_is_watched_shows_it_at_once()
    {
        var session = new FakeCameraSession();
        session.SetReconnecting(true);

        _vm.Watch(session);

        Assert.True(_vm.IsReconnecting);
    }

    [Fact]
    public async Task A_camera_that_is_no_longer_watched_changes_nothing()
    {
        var session = new FakeCameraSession();
        _vm.Watch(session);
        session.SetReconnecting(true);
        await WaitUntilAsync(() => _vm.IsReconnecting);

        _vm.Unwatch();
        Assert.False(_vm.IsReconnecting);

        session.SetReconnecting(false);
        session.SetReconnecting(true);
        await Task.Delay(50);
        Assert.False(_vm.IsReconnecting);
    }

    [Fact]
    public async Task A_camera_that_was_replaced_does_not_touch_the_state_of_the_new_one()
    {
        var first = new FakeCameraSession();
        var second = new FakeCameraSession();
        _vm.Watch(first);
        _vm.Watch(second);
        second.SetReconnecting(true);
        await WaitUntilAsync(() => _vm.IsReconnecting);

        first.SetReconnecting(true);
        first.SetReconnecting(false);
        first.Lose();
        await Task.Delay(50);

        Assert.True(_vm.IsReconnecting);
    }

    [Fact]
    public async Task A_lost_camera_is_no_longer_shown_as_being_reopened()
    {
        var session = new FakeCameraSession();
        _vm.Watch(session);
        session.SetReconnecting(true);
        await WaitUntilAsync(() => _vm.IsReconnecting);

        session.Lose();

        await WaitUntilAsync(() => !_vm.IsReconnecting);
    }

    [Fact]
    public async Task The_texts_follow_the_language()
    {
        _camera.LocalCameras = [new(0, string.Empty)];
        await _vm.RefreshAsync();
        var session = new FakeCameraSession();
        _vm.Watch(session);
        session.SetReconnecting(true);
        await WaitUntilAsync(() => _vm.IsReconnecting);
        var changed = new List<string?>();
        _vm.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
        _localizer.Suffix = "!";

        _vm.RefreshTexts();

        Assert.Contains(nameof(CameraChoiceViewModel.ReconnectingMessage), changed);
        Assert.Contains(nameof(CameraChoiceViewModel.NetworkHint), changed);
        Assert.Contains(nameof(CameraChoiceViewModel.Options), changed);
        Assert.Equal(TextKeys.CameraReconnecting + "!", _vm.ReconnectingMessage);
        Assert.Equal(TextKeys.CameraNetworkNotSet + "!", _vm.NetworkHint);

        // The pick survives the new names.
        Assert.Equal(CameraSource.Local(0), _vm.ToSource());
    }

    [Fact]
    public void The_dependencies_are_required()
    {
        Assert.Throws<ArgumentNullException>(() => new CameraChoiceViewModel(null!, _localizer));
        Assert.Throws<ArgumentNullException>(() => new CameraChoiceViewModel(_camera, null!));
        Assert.Throws<ArgumentNullException>(() => _vm.Watch(null!));
    }

    private sealed class CancellingCameraService : Licenta.Core.Dataset.ICameraService
    {
        public Task<CameraOpenResult> OpenAsync(CameraSource source, CancellationToken cancellationToken = default) =>
            Task.FromResult(CameraOpenResult.Failed(CameraOpenStatus.NotFound));

        public Task<IReadOnlyList<NetworkCameraInfo>> ListNetworkCamerasAsync(CancellationToken cancellationToken = default) =>
            Task.FromCanceled<IReadOnlyList<NetworkCameraInfo>>(new CancellationToken(canceled: true));

        public Task<IReadOnlyList<LocalCameraInfo>?> ListLocalCamerasAsync(CancellationToken cancellationToken = default) =>
            Task.FromCanceled<IReadOnlyList<LocalCameraInfo>?>(new CancellationToken(canceled: true));
    }
}
