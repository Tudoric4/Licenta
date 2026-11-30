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
                catch (Exception ex) when (IsCameraFailure(ex))
                {
                    LogCameraFailed(ex, "open");
                    capture?.Dispose();
                    return null;
                }
            },
            cancellationToken);

    // The native library reports problems in several ways, including failing to load at all.
    private static bool IsCameraFailure(Exception ex) =>
        ex is OpenCVException or OpenCvSharpException or DllNotFoundException or TypeInitializationException or BadImageFormatException or ExternalException;

    [LoggerMessage(Level = LogLevel.Warning, Message = "The camera could not be used ({Operation}).")]
    private partial void LogCameraFailed(Exception ex, string operation);

    private sealed class Session : ICameraSession
    {
        private const int MaxFailedReads = 100;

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
            try
            {
                await _loop.ConfigureAwait(false);
            }
            catch (Exception ex) when (IsCameraFailure(ex))
            {
                // Already reported by the loop.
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

                    failed = 0;
                    var converted = new Mat();
                    try
                    {
                        Cv2.CvtColor(frame, converted, frame.Channels() == 1 ? ColorConversionCodes.GRAY2BGRA : ColorConversionCodes.BGR2BGRA);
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
            catch (Exception ex) when (IsCameraFailure(ex))
            {
                LogCameraFailed(_logger, ex);
            }
        }

        private static void LogCameraFailed(ILogger logger, Exception ex) => CameraLog.ReadFailed(logger, ex);
    }

    private static partial class CameraLog
    {
        [LoggerMessage(Level = LogLevel.Warning, Message = "Reading from the camera failed; the preview stops.")]
        public static partial void ReadFailed(ILogger logger, Exception ex);
    }
}
