using Licenta.Core.Dataset;

namespace Licenta.Tests.Fakes;

internal sealed class FakeCameraSession : ICameraSession
{
    private EventHandler? _frameAvailable;

    public CameraFrame? Frame { get; set; } = new(16, 16, new byte[16 * 16 * 4]);

    public bool IsDisposed { get; private set; }

    public int Subscribers => _frameAvailable?.GetInvocationList().Length ?? 0;

    public event EventHandler? FrameAvailable
    {
        add => _frameAvailable += value;
        remove => _frameAvailable -= value;
    }

    public void RaiseFrameAvailable() => _frameAvailable?.Invoke(this, EventArgs.Empty);

    public CameraFrame? GetLatestFrame(byte[]? buffer = null) => Frame;

    public ValueTask DisposeAsync()
    {
        IsDisposed = true;
        return ValueTask.CompletedTask;
    }
}

internal sealed class FakeCameraService : ICameraService
{
    /// <summary>The session handed out; null makes <see cref="OpenAsync"/> report "no such camera".</summary>
    public FakeCameraSession? Session { get; set; } = new();

    public List<int> Opened { get; } = [];

    public Task<ICameraSession?> OpenAsync(int deviceIndex, CancellationToken cancellationToken = default)
    {
        Opened.Add(deviceIndex);
        return Task.FromResult<ICameraSession?>(Session);
    }
}
