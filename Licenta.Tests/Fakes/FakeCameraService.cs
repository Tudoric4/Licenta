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

    /// <summary>The network camera of the station, as the pages see it; null: none is set.</summary>
    public NetworkCameraInfo? NetworkCamera { get; set; }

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

    public Task<NetworkCameraInfo?> GetNetworkCameraAsync(CancellationToken cancellationToken = default) => Task.FromResult(NetworkCamera);
}
