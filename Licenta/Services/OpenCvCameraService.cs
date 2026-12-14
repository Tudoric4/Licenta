using System.Runtime.InteropServices;
using Licenta.Core.Camera;
using Licenta.Core.Dataset;
using Microsoft.Extensions.Logging;
using OpenCvSharp;
using LogLevel = Microsoft.Extensions.Logging.LogLevel;

namespace Licenta.Services;

/// <summary>
/// Cameras through OpenCV: a local one by its index (DirectShow) or one of the network cameras of
/// the station (RTSP, read by the FFmpeg library that ships with OpenCV). Opening a camera and reading
/// from it block, so both happen away from the UI thread; the session keeps only the newest picture.
/// </summary>
/// <remarks>
/// The address of the network camera holds its credentials from the moment it is built. It is
/// handed to the video library and to nothing else, and no message of that library is logged for
/// a network camera: only the kind of the failure.
/// </remarks>
public sealed partial class OpenCvCameraService : ICameraService
{
    // CAP_PROP_OPEN_TIMEOUT_MSEC and CAP_PROP_READ_TIMEOUT_MSEC; the wrapper's enum does not name them.
    private const int OpenTimeoutProperty = 53;
    private const int ReadTimeoutProperty = 54;

    /// <summary>How long the network camera has to answer when it is opened.</summary>
    public static readonly TimeSpan NetworkOpenTimeout = TimeSpan.FromSeconds(8);

    /// <summary>How long one picture of the network camera may take; after that the stream counts as broken.</summary>
    public static readonly TimeSpan NetworkReadTimeout = TimeSpan.FromSeconds(5);

    private readonly INetworkCameraStore _networkCamera;
    private readonly ILogger<OpenCvCameraService> _logger;

    public OpenCvCameraService(INetworkCameraStore networkCamera, ILogger<OpenCvCameraService> logger)
    {
        _networkCamera = networkCamera ?? throw new ArgumentNullException(nameof(networkCamera));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public Task<IReadOnlyList<NetworkCameraInfo>> ListNetworkCamerasAsync(CancellationToken cancellationToken = default) =>
        _networkCamera.ListAsync(cancellationToken);

    public Task<IReadOnlyList<LocalCameraInfo>?> ListLocalCamerasAsync(CancellationToken cancellationToken = default) =>
        LocalCameraList.ReadAsync(_logger, cancellationToken);

    public async Task<CameraOpenResult> OpenAsync(CameraSource source, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        Func<VideoCapture?> open;
        var isNetwork = source.Kind == CameraKind.Network;
        if (isNetwork)
        {
            var settings = await _networkCamera.GetSettingsAsync(source.NetworkId, cancellationToken).ConfigureAwait(false);
            if (settings is null)
            {
                return CameraOpenResult.Failed(CameraOpenStatus.NotConfigured);
            }

            // Kept for the life of the session: a stream that breaks is opened again the same way.
            var address = settings.ToConnectionAddress();
            open = () => OpenNetwork(address);
        }
        else
        {
            var index = source.DeviceIndex;
            open = () => OpenLocal(index);
        }

        var logger = _logger;
        var opening = Task.Run(
            () => open() is { } capture ? new Session(capture, isNetwork ? open : null, logger) : null,
            CancellationToken.None);
        Session? session;
        try
        {
            session = await opening.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // The caller does not wait for a camera that answers slowly; what gets opened after
            // all is closed here.
            _ = opening.ContinueWith(
                static async finished =>
                {
                    if (finished.Result is { } late)
                    {
                        await late.DisposeAsync().ConfigureAwait(false);
                    }
                },
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnRanToCompletion,
                TaskScheduler.Default);
            throw;
        }

        return session is null
            ? CameraOpenResult.Failed(isNetwork ? CameraOpenStatus.Unreachable : CameraOpenStatus.NotFound)
            : CameraOpenResult.Opened(session);
    }

    private VideoCapture? OpenLocal(int deviceIndex)
    {
        VideoCapture? capture = null;
        try
        {
            capture = new VideoCapture(deviceIndex, VideoCaptureAPIs.DSHOW);
            if (!capture.IsOpened())
            {
                capture.Dispose();
                return null;
            }

            return capture;
        }
        catch (Exception ex)
        {
            // Whatever the native library reports, the answer for the user is "no camera".
            LogCameraFailed(ex, "open");
            capture?.Dispose();
            return null;
        }
    }

    private VideoCapture? OpenNetwork(string connectionAddress)
    {
        VideoCapture? capture = null;
        try
        {
            // FFmpeg only: no other backend may be given a text to interpret. OpenCV asks FFmpeg
            // for RTSP over TCP as long as OPENCV_FFMPEG_CAPTURE_OPTIONS is not set in the
            // environment of the process.
            capture = new VideoCapture(
                connectionAddress,
                VideoCaptureAPIs.FFMPEG,
                [
                    OpenTimeoutProperty, (int)NetworkOpenTimeout.TotalMilliseconds,
                    ReadTimeoutProperty, (int)NetworkReadTimeout.TotalMilliseconds,
                ]);
            if (!capture.IsOpened())
            {
                // Refused login, nobody listening, no answer in time, no video: FFmpeg does not
                // say which to OpenCV, so neither can the log.
                LogNetworkCameraFailed("open", "not opened");
                capture.Dispose();
                return null;
            }

            return capture;
        }
        catch (Exception ex)
        {
            LogNetworkCameraFailed("open", ex.GetType().Name);
            capture?.Dispose();
            return null;
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The camera could not be used ({Operation}).")]
    private partial void LogCameraFailed(Exception ex, string operation);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The network camera could not be used ({Operation}, {Kind}).")]
    private partial void LogNetworkCameraFailed(string operation, string kind);

    private sealed class Session : ICameraSession
    {
        /// <summary>Reads of a local camera that may fail in a row, and pictures of any camera that may be unusable in a row.</summary>
        private const int MaxFailedReads = 100;

        /// <summary>How many times a broken network stream is opened again before the camera counts as lost.</summary>
        private const int MaxReconnects = 3;

        private static readonly TimeSpan ReconnectPause = TimeSpan.FromSeconds(2);
        private static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(3);

        /// <summary>Opens the stream again; null for a local camera, which is never reopened.</summary>
        private readonly Func<VideoCapture?>? _reopen;
        private readonly ILogger _logger;
        private readonly Lock _gate = new();
        private readonly CancellationTokenSource _stop = new();
        private readonly TaskCompletionSource _lost = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Task _loop;

        // Replaced by the reading thread when a network stream is opened again; null in between.
        private VideoCapture? _capture;

        // The newest picture as BGRA; replaced, never resized in place.
        private Mat? _latest;
        private int _disposed;
        private int _cleaned;
        private volatile bool _reconnecting;
        private TaskCompletionSource _reconnectingChanged = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Session(VideoCapture capture, Func<VideoCapture?>? reopen, ILogger logger)
        {
            _capture = capture;
            _reopen = reopen;
            _logger = logger;
            _loop = Task.Factory.StartNew(ReadLoop, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }

        public event EventHandler? FrameAvailable;

        public Task Lost => _lost.Task;

        public bool IsReconnecting => _reconnecting;

        public Task ReconnectingChanged => Volatile.Read(ref _reconnectingChanged).Task;

        private bool IsNetwork => _reopen is not null;

        public CameraFrame? GetLatestFrame(byte[]? buffer = null)
        {
            lock (_gate)
            {
                if (_latest is not { } mat || mat.Empty())
                {
                    return null;
                }

                // Read once: each of these is a call into the native library.
                var width = mat.Width;
                var height = mat.Height;
                var length = checked(width * height * 4);
                var target = buffer is not null && buffer.Length == length ? buffer : new byte[length];
                if (mat.IsContinuous())
                {
                    Marshal.Copy(mat.Data, target, 0, length);
                }
                else
                {
                    var rowBytes = width * 4;
                    for (var row = 0; row < height; row++)
                    {
                        Marshal.Copy(mat.Ptr(row), target, row * rowBytes, rowBytes);
                    }
                }

                return new CameraFrame(width, height, target);
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            await _stop.CancelAsync().ConfigureAwait(false);
            try
            {
                // A driver or a network read that does not return must not keep the page from closing.
                await _loop.WaitAsync(StopTimeout).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                CameraLog.StopTimedOut(_logger);
                if (!IsNetwork)
                {
                    // Releasing the device usually makes the blocked read return.
                    try
                    {
                        Volatile.Read(ref _capture)?.Release();
                    }
                    catch (Exception ex)
                    {
                        CameraLog.ReadFailed(_logger, ex);
                    }
                }

                // A network stream is never touched from a second thread while it is being read:
                // the read ends by itself within its time limit. Either way the reading thread
                // still uses the capture and the pictures, so they are freed when it has ended.
                _ = _loop.ContinueWith(
                    static (_, state) => ((Session)state!).Cleanup(),
                    this,
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
                return;
            }

            Cleanup();
        }

        /// <summary>Frees the native objects, once, after the reading thread has ended.</summary>
        private void Cleanup()
        {
            if (Interlocked.Exchange(ref _cleaned, 1) != 0)
            {
                return;
            }

            try
            {
                lock (_gate)
                {
                    _latest?.Dispose();
                    _latest = null;
                }

                Interlocked.Exchange(ref _capture, null)?.Dispose();
            }
            catch (Exception ex)
            {
                Report(ex);
            }

            _stop.Dispose();
        }

        private void ReadLoop()
        {
            var lost = false;
            try
            {
                using var frame = new Mat();
                var failed = 0;
                var unusable = 0;

                // Opens tried since the last picture. A stream that is reopened and breaks again
                // before it gives one uses the same budget, so a camera that is gone is given up
                // on after MaxReconnects opens, however they fail.
                var reopens = 0;
                while (!_stop.IsCancellationRequested)
                {
                    if (_capture is not { } capture)
                    {
                        return;
                    }

                    if (!capture.Read(frame) || frame.Empty())
                    {
                        if (_stop.IsCancellationRequested)
                        {
                            return;
                        }

                        if (IsNetwork)
                        {
                            // The stream ended or a picture did not arrive in time.
                            SetReconnecting(true);
                            if (!Reconnect(ref reopens))
                            {
                                lost = true;
                                return;
                            }

                            continue;
                        }

                        // A camera that stopped delivering is given up on rather than polled forever.
                        if (++failed > MaxFailedReads)
                        {
                            lost = true;
                            return;
                        }

                        Thread.Sleep(20);
                        continue;
                    }

                    failed = 0;
                    reopens = 0;
                    SetReconnecting(false);

                    // Only 8-bit pictures with 1, 3 or 4 channels and of a size an imported image
                    // may have are understood; anything else is skipped instead of being shown
                    // wrongly, and a camera that sends nothing else is given up on.
                    var channels = frame.Channels();
                    if (frame.Depth() != MatType.CV_8U
                        || channels is not (1 or 3 or 4)
                        || !DatasetRules.IsValidImageSize(frame.Width, frame.Height))
                    {
                        if (++unusable > MaxFailedReads)
                        {
                            lost = true;
                            return;
                        }

                        continue;
                    }

                    unusable = 0;
                    var converted = new Mat();
                    try
                    {
                        if (channels == 4)
                        {
                            frame.CopyTo(converted);
                        }
                        else
                        {
                            Cv2.CvtColor(frame, converted, channels == 1 ? ColorConversionCodes.GRAY2BGRA : ColorConversionCodes.BGR2BGRA);
                        }
                    }
                    catch
                    {
                        converted.Dispose();
                        throw;
                    }

                    Mat? previous;
                    lock (_gate)
                    {
                        previous = _latest;
                        _latest = converted;
                    }

                    previous?.Dispose();
                    if (_stop.IsCancellationRequested)
                    {
                        // Closed while this picture was being read: nobody is told about it.
                        return;
                    }

                    FrameAvailable?.Invoke(this, EventArgs.Empty);
                }
            }
            catch (Exception ex)
            {
                // Nothing may escape a thread of its own; the preview simply stops.
                Report(ex);
                lost = true;
            }
            finally
            {
                if (lost && !_stop.IsCancellationRequested)
                {
                    CameraLog.Lost(_logger, IsNetwork);
                    _lost.TrySetResult();
                }

                // Lost or stopped: nothing is being opened again any more.
                SetReconnecting(false);
            }
        }

        /// <summary>
        /// Closes the broken stream and opens it again, with a pause before each try, as long as
        /// <paramref name="reopens"/> (the opens tried since the last picture) allows. False when
        /// it stayed closed or the session was stopped meanwhile.
        /// </summary>
        private bool Reconnect(ref int reopens)
        {
            Interlocked.Exchange(ref _capture, null)?.Dispose();
            while (reopens < MaxReconnects)
            {
                reopens++;

                // True: the session was stopped while waiting.
                if (_stop.Token.WaitHandle.WaitOne(ReconnectPause))
                {
                    return false;
                }

                var fresh = _reopen!();
                if (fresh is null)
                {
                    continue;
                }

                if (_stop.IsCancellationRequested)
                {
                    fresh.Dispose();
                    return false;
                }

                Volatile.Write(ref _capture, fresh);
                CameraLog.Reconnected(_logger, reopens);
                return true;
            }

            return false;
        }

        /// <summary>The state first, then the signal: a reader that took the old task is woken, one that takes the new task sees the new state.</summary>
        private void SetReconnecting(bool value)
        {
            if (_reconnecting == value)
            {
                return;
            }

            _reconnecting = value;
            Interlocked.Exchange(ref _reconnectingChanged, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();
        }

        private void Report(Exception ex)
        {
            if (IsNetwork)
            {
                CameraLog.NetworkReadFailed(_logger, ex.GetType().Name);
            }
            else
            {
                CameraLog.ReadFailed(_logger, ex);
            }
        }
    }

    private static partial class CameraLog
    {
        [LoggerMessage(Level = LogLevel.Warning, Message = "Reading from the camera failed; the preview stops.")]
        public static partial void ReadFailed(ILogger logger, Exception ex);

        [LoggerMessage(Level = LogLevel.Warning, Message = "Reading from the network camera failed ({Kind}); the preview stops.")]
        public static partial void NetworkReadFailed(ILogger logger, string kind);

        [LoggerMessage(Level = LogLevel.Warning, Message = "The camera did not stop reading in time; it is released when the read returns.")]
        public static partial void StopTimedOut(ILogger logger);

        [LoggerMessage(Level = LogLevel.Information, Message = "The network camera stream was opened again (attempt {Attempt}).")]
        public static partial void Reconnected(ILogger logger, int attempt);

        [LoggerMessage(Level = LogLevel.Warning, Message = "The camera stopped delivering pictures (network camera: {IsNetwork}).")]
        public static partial void Lost(ILogger logger, bool isNetwork);
    }
}
