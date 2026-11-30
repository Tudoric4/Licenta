using System.Runtime.InteropServices;
using Licenta.Core.Dataset;
using Microsoft.Extensions.Logging;
using OpenCvSharp;
using LogLevel = Microsoft.Extensions.Logging.LogLevel;

namespace Licenta.Services;

/// <summary>
/// Cameras through OpenCV (DirectShow). Opening a device and reading from it block, so both
/// happen away from the UI thread; the session keeps only the newest picture.
/// </summary>
public sealed partial class OpenCvCameraService : ICameraService
{
    private readonly ILogger<OpenCvCameraService> _logger;

    public OpenCvCameraService(ILogger<OpenCvCameraService> logger)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public Task<ICameraSession?> OpenAsync(int deviceIndex, CancellationToken cancellationToken = default) =>
        Task.Run<ICameraSession?>(
            () =>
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

                    return new Session(capture, _logger);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // Whatever the native library reports, the answer for the user is "no camera".
                    LogCameraFailed(ex, "open");
                    capture?.Dispose();
                    return null;
                }
            },
            cancellationToken);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The camera could not be used ({Operation}).")]
    private partial void LogCameraFailed(Exception ex, string operation);

    private sealed class Session : ICameraSession
    {
        private const int MaxFailedReads = 100;
        private static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(3);

        private readonly VideoCapture _capture;
        private readonly ILogger _logger;
        private readonly Lock _gate = new();
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _loop;

        // The newest picture as BGRA; replaced, never resized in place.
        private Mat? _latest;
        private int _disposed;

        public Session(VideoCapture capture, ILogger logger)
        {
            _capture = capture;
            _logger = logger;
            _loop = Task.Factory.StartNew(ReadLoop, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }

        public event EventHandler? FrameAvailable;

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
            var stopped = true;
            try
            {
                // A driver that never returns from a read must not keep the page from closing.
                await _loop.WaitAsync(StopTimeout).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                stopped = false;
            }
            catch (Exception ex)
            {
                // Closing the camera never fails for the caller; the loop reports its own errors.
                CameraLog.ReadFailed(_logger, ex);
            }

            if (!stopped)
            {
                // The loop still uses the capture and the pictures: they are left to it. Releasing
                // the device usually makes the blocked read return, and the loop then ends.
                CameraLog.StopTimedOut(_logger);
                try
                {
                    _capture.Release();
                }
                catch (Exception ex)
                {
                    CameraLog.ReadFailed(_logger, ex);
                }

                return;
            }

            lock (_gate)
            {
                _latest?.Dispose();
                _latest = null;
            }

            _capture.Dispose();
            _stop.Dispose();
        }

        private void ReadLoop()
        {
            var failed = 0;
            try
            {
                using var frame = new Mat();
                while (!_stop.IsCancellationRequested)
                {
                    if (!_capture.Read(frame) || frame.Empty())
                    {
                        // A camera that stopped delivering is given up on rather than polled forever.
                        if (++failed > MaxFailedReads)
                        {
                            return;
                        }

                        Thread.Sleep(20);
                        continue;
                    }

                    // Only 8-bit pictures with 1, 3 or 4 channels are understood; anything else
                    // counts as a failed read instead of being shown wrongly.
                    var channels = frame.Channels();
                    if (frame.Depth() != MatType.CV_8U || channels is not (1 or 3 or 4))
                    {
                        if (++failed > MaxFailedReads)
                        {
                            return;
                        }

                        continue;
                    }

                    failed = 0;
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
                    FrameAvailable?.Invoke(this, EventArgs.Empty);
                }
            }
            catch (Exception ex)
            {
                // Nothing may escape a thread of its own; the preview simply stops.
                CameraLog.ReadFailed(_logger, ex);
            }
        }
    }

    private static partial class CameraLog
    {
        [LoggerMessage(Level = LogLevel.Warning, Message = "Reading from the camera failed; the preview stops.")]
        public static partial void ReadFailed(ILogger logger, Exception ex);

        [LoggerMessage(Level = LogLevel.Warning, Message = "The camera did not stop reading in time; the device was released.")]
        public static partial void StopTimedOut(ILogger logger);
    }
}
