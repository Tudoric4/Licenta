using Licenta.Core.Camera;
using Licenta.Core.Dataset;

namespace Licenta.Tests.Fakes;

internal sealed class FakeCameraSession : ICameraSession
{
    private readonly TaskCompletionSource _lost = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private TaskCompletionSource _reconnectingChanged = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private EventHandler? _frameAvailable;

    public CameraFrame? Frame { get; set; } = new(16, 16, new byte[16 * 16 * 4]);

    public bool IsDisposed { get; private set; }

    public int Subscribers => _frameAvailable?.GetInvocationList().Length ?? 0;

    public Task Lost => _lost.Task;

    public bool IsReconnecting { get; private set; }

    public Task ReconnectingChanged => _reconnectingChanged.Task;

    /// <summary>The stream breaks and is being opened again (true), or delivers again (false).</summary>
    public void SetReconnecting(bool value)
    {
        IsReconnecting = value;
        Interlocked.Exchange(ref _reconnectingChanged, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();
    }

    public event EventHandler? FrameAvailable
    {
        add => _frameAvailable += value;
        remove => _frameAvailable -= value;
    }

    public void RaiseFrameAvailable() => _frameAvailable?.Invoke(this, EventArgs.Empty);

    /// <summary>The camera stops delivering pictures by itself.</summary>
    public void Lose() => _lost.TrySetResult();

    public CameraFrame? GetLatestFrame(byte[]? buffer = null) => Frame;

    public ValueTask DisposeAsync()
    {
        IsDisposed = true;
        return ValueTask.CompletedTask;
    }
}

internal sealed class FakeCameraService : ICameraService
{
    /// <summary>The session handed out; null makes <see cref="OpenAsync"/> report <see cref="FailureStatus"/>.</summary>
    public FakeCameraSession? Session { get; set; } = new();

    /// <summary>What a failed open answers; null: NotFound for a local camera, Unreachable for the network one.</summary>
    public CameraOpenStatus? FailureStatus { get; set; }

    /// <summary>The network cameras of the station, as the pages see them (in this order).</summary>
    public List<NetworkCameraInfo> NetworkCameras { get; } = [];

    /// <summary>The cameras of the computer; null: Windows could not be asked.</summary>
    public List<LocalCameraInfo>? LocalCameras { get; set; } = [new(0, "USB camera"), new(1, "Integrated camera")];

    /// <summary>Sets the only network camera of the station (null: none) and returns it.</summary>
    public NetworkCameraInfo? SetNetworkCamera(NetworkCameraInfo? camera)
    {
        NetworkCameras.Clear();
        if (camera is not null)
        {
            NetworkCameras.Add(camera);
        }

        return camera;
    }

    /// <summary>A network camera as the store would list it.</summary>
    public static NetworkCameraInfo Network(string name, string address = "rtsp://192.168.1.50:554/live", string? userName = null, bool hasPassword = false) =>
        new(Guid.NewGuid(), name, address, userName, hasPassword);

    /// <summary>When set, <see cref="OpenAsync"/> answers only once the test completes it: a camera that takes its time.</summary>
    public TaskCompletionSource? OpenGate { get; set; }

    /// <summary>True: a cancelled open still answers when <see cref="OpenGate"/> lets it (the camera answered in the last moment).</summary>
    public bool OpenIgnoresCancellation { get; set; }

    /// <summary>The index of each local camera opened, in order.</summary>
    public List<int> Opened { get; } = [];

    /// <summary>Every source opened, in order.</summary>
    public List<CameraSource> Sources { get; } = [];

    public async Task<CameraOpenResult> OpenAsync(CameraSource source, CancellationToken cancellationToken = default)
    {
        Sources.Add(source);
        if (source.Kind == CameraKind.Local)
        {
            Opened.Add(source.DeviceIndex);
        }

        if (OpenGate is { } gate)
        {
            await (OpenIgnoresCancellation ? gate.Task : gate.Task.WaitAsync(cancellationToken));
        }

        if (Session is { } session)
        {
            return CameraOpenResult.Opened(session);
        }

        var status = FailureStatus ?? (source.Kind == CameraKind.Network ? CameraOpenStatus.Unreachable : CameraOpenStatus.NotFound);
        return CameraOpenResult.Failed(status);
    }

    public Task<IReadOnlyList<NetworkCameraInfo>> ListNetworkCamerasAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<NetworkCameraInfo>>([.. NetworkCameras]);

    public Task<IReadOnlyList<LocalCameraInfo>?> ListLocalCamerasAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<LocalCameraInfo>?>(LocalCameras is null ? null : [.. LocalCameras]);
}

internal static class CameraListExtensions
{
    /// <summary>Adds the camera and returns it, for a test that needs its identifier.</summary>
    public static NetworkCameraInfo AddAndReturn(this List<NetworkCameraInfo> cameras, NetworkCameraInfo camera)
    {
        cameras.Add(camera);
        return camera;
    }
}
