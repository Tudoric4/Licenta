using Licenta.Core.Camera;
using Licenta.Core.Ui;
using Licenta.Core.ViewModels;
using Licenta.Tests.Fakes;

namespace Licenta.Tests.ViewModels;

public sealed class CameraChoiceViewModelTests
{
    private static readonly NetworkCameraInfo Saved = new("rtsp://192.168.1.50:554/live", "operator1", HasPassword: true);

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
    public void Before_anything_is_read_the_local_camera_is_chosen()
    {
        Assert.True(_vm.IsLocal);
        Assert.False(_vm.HasNetworkCamera);
        Assert.Null(_vm.NetworkAddress);
        Assert.Equal(CameraSource.Local(2), _vm.ToSource(2));
        Assert.Equal(CameraSource.Local(CameraSource.MaxDeviceIndex), _vm.ToSource(99));
        Assert.False(_vm.IsReconnecting);
        Assert.Null(_vm.ReconnectingMessage);
    }

    [Fact]
    public async Task The_network_camera_is_the_default_once_one_is_set()
    {
        _camera.NetworkCamera = Saved;
        var changed = new List<string?>();
        _vm.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        await _vm.RefreshAsync();

        Assert.True(_vm.IsNetwork);
        Assert.False(_vm.IsLocal);
        Assert.Equal(Saved.Address, _vm.NetworkAddress);
        Assert.Equal(Saved.Address, _vm.NetworkText);
        Assert.Equal(CameraSource.Network, _vm.ToSource(2));
        Assert.Contains(nameof(CameraChoiceViewModel.IsNetwork), changed);
        Assert.Contains(nameof(CameraChoiceViewModel.IsLocal), changed);
        Assert.Contains(nameof(CameraChoiceViewModel.HasNetworkCamera), changed);
        Assert.Contains(nameof(CameraChoiceViewModel.NetworkText), changed);

        // What the pages show holds the address only.
        Assert.DoesNotContain("operator1", _vm.NetworkText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_choice_made_by_the_user_is_kept_by_later_refreshes()
    {
        _camera.NetworkCamera = Saved;
        await _vm.RefreshAsync();

        _vm.IsLocal = true;
        await _vm.RefreshAsync();
        Assert.True(_vm.IsLocal);

        _vm.IsNetwork = true;
        await _vm.RefreshAsync();
        Assert.True(_vm.IsNetwork);
    }

    [Fact]
    public async Task Selecting_what_is_already_selected_is_not_a_choice()
    {
        await _vm.RefreshAsync();
        _vm.IsLocal = true;
        _vm.IsNetwork = false;

        // Setting the same value is not a choice: the default still applies.
        _camera.NetworkCamera = Saved;
        await _vm.RefreshAsync();
        Assert.True(_vm.IsNetwork);

        _vm.IsLocal = true;
        await _vm.RefreshAsync();
        Assert.True(_vm.IsLocal);
    }

    [Fact]
    public async Task Without_a_network_camera_the_choice_is_always_the_local_one()
    {
        _camera.NetworkCamera = Saved;
        await _vm.RefreshAsync();
        _vm.IsNetwork = true;
        _camera.NetworkCamera = null;

        await _vm.RefreshAsync();

        Assert.True(_vm.IsLocal);
        Assert.Equal(TextKeys.CameraNetworkNotSet, _vm.NetworkText);
        Assert.Equal(CameraSource.Local(0), _vm.ToSource(0));
    }

    [Fact]
    public async Task A_cancelled_refresh_changes_nothing()
    {
        _camera.NetworkCamera = Saved;
        await _vm.RefreshAsync();
        var cancelling = new CancellingCameraService();
        var vm = new CameraChoiceViewModel(cancelling, _localizer);

        await vm.RefreshAsync();

        Assert.True(vm.IsLocal);
        Assert.Null(vm.NetworkAddress);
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
        var changed = new List<string?>();
        _vm.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
        _vm.Watch(session);
        Assert.False(_vm.IsReconnecting);

        session.SetReconnecting(true);
        await WaitUntilAsync(() => _vm.IsReconnecting);
        Assert.Equal(TextKeys.CameraReconnecting, _vm.ReconnectingMessage);
        Assert.Contains(nameof(CameraChoiceViewModel.ReconnectingMessage), changed);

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
        var session = new FakeCameraSession();
        _vm.Watch(session);
        session.SetReconnecting(true);
        await WaitUntilAsync(() => _vm.IsReconnecting);
        var changed = new List<string?>();
        _vm.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
        _localizer.Suffix = "!";

        _vm.RefreshTexts();

        Assert.Equal([nameof(CameraChoiceViewModel.NetworkText), nameof(CameraChoiceViewModel.ReconnectingMessage)], changed);
        Assert.Equal(TextKeys.CameraReconnecting + "!", _vm.ReconnectingMessage);
        Assert.Equal(TextKeys.CameraNetworkNotSet + "!", _vm.NetworkText);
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

        public Task<NetworkCameraInfo?> GetNetworkCameraAsync(CancellationToken cancellationToken = default) =>
            Task.FromCanceled<NetworkCameraInfo?>(new CancellationToken(canceled: true));
    }

    [Fact]
    public async Task A_camera_set_anew_is_offered_first_again_even_after_a_choice()
    {
        // Seen in the application: Local chosen while no camera was set, a camera set in Settings,
        // and the page kept Local although nobody had picked it over that camera.
        _camera.NetworkCamera = Saved;
        await _vm.RefreshAsync();
        _vm.IsLocal = true;
        _camera.NetworkCamera = null;
        await _vm.RefreshAsync();

        _camera.NetworkCamera = Saved;
        await _vm.RefreshAsync();
        Assert.True(_vm.IsNetwork);

        // Another address is another camera: offered first again.
        _vm.IsLocal = true;
        _camera.NetworkCamera = Saved with { Address = "rtsp://192.168.1.51:554/live" };
        await _vm.RefreshAsync();
        Assert.True(_vm.IsNetwork);

        // The same camera again: the choice stays.
        _vm.IsLocal = true;
        _camera.NetworkCamera = Saved with { Address = "rtsp://192.168.1.51:554/live", HasPassword = false };
        await _vm.RefreshAsync();
        Assert.True(_vm.IsLocal);
    }
}
