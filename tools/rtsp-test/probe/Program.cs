using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using Licenta.Core.Camera;
using Licenta.Core.Dataset;
using Licenta.Services;
using Microsoft.Extensions.Logging;

namespace Licenta.RtspProbe;

/// <summary>
/// Runs the application's real camera service against the loopback RTSP test server and prints
/// one line per check. Exit code 0 only when every check passed.
/// Arguments: the Python interpreter (with Pillow) and the path of server.py.
/// </summary>
internal static class Program
{
    private const string Secret = "Pr0be-S3cret:pass@word";
    private static readonly Guid ProbeId = new("3f6d0c1a-9e2b-4c57-8a10-5b7e2d9c4f01");
    private static readonly CameraSource Probe = CameraSource.Network(ProbeId);
    private static readonly CollectingLoggerProvider Logs = new();
    private static int _failures;

    public static async Task<int> Main(string[] args)
    {
        if (args.Length != 2 || !File.Exists(args[0]) || !File.Exists(args[1]))
        {
            Console.Error.WriteLine("Usage: RtspProbe <python.exe> <server.py>");
            return 2;
        }

        var python = args[0];
        var script = args[1];
        try
        {
            await StreamIsReadAsync(python, script);
            await CredentialsAreUsedAsync(python, script);
            await QueryWordsDoNotChangeTheTransportAsync(python, script);
            await NothingListeningAsync();
            await NotConfiguredAsync();
            await CamerasAreListedAsync(python, script);
            await SilentPeerTimesOutAndCancelReturnsAtOnceAsync();
            await BrokenStreamIsReopenedAsync(python, script);
            await DeadCameraIsLostAsync(python, script);
            await DisposeDuringSilenceIsPromptAsync(python, script);
        }
        catch (Exception ex)
        {
            Check(false, "no unexpected exception", ex.ToString());
        }

        Check(!Logs.Text.Contains(Secret, StringComparison.Ordinal) && !Logs.Text.Contains("Pr0be", StringComparison.Ordinal), "the log holds no password", null);
        Check(!Logs.Text.Contains("probe-user", StringComparison.Ordinal), "the log holds no user name", null);
        Check(!Logs.Text.Contains("127.0.0.1", StringComparison.Ordinal), "the log holds no address", null);
        Console.WriteLine();
        Console.WriteLine("----- log of the camera service -----");
        Console.WriteLine(Logs.Text);
        Console.WriteLine(_failures == 0 ? "ALL CHECKS PASSED" : $"{_failures.ToString(CultureInfo.InvariantCulture)} CHECK(S) FAILED");
        return _failures == 0 ? 0 : 1;
    }

    private static async Task StreamIsReadAsync(string python, string script)
    {
        var port = FreePort();
        using var server = StartServer(python, script, port);
        var service = Service(port);

        var watch = Stopwatch.StartNew();
        var opened = await service.OpenAsync(Probe);
        Check(opened.Status == CameraOpenStatus.Opened, "a stream without credentials opens", $"{opened.Status} after {watch.ElapsedMilliseconds} ms");
        if (opened.Session is not { } session)
        {
            return;
        }

        var frames = 0;
        session.FrameAvailable += (_, _) => Interlocked.Increment(ref frames);
        await Task.Delay(3000);
        var frame = session.GetLatestFrame();
        Check(frames >= 10, "pictures keep arriving", $"{frames} in 3 s");
        Check(frame is { Width: 640, Height: 480 } && frame.Bgra.Length == 640 * 480 * 4, "a picture is 640 x 480 BGRA", frame is null ? "none" : $"{frame.Width} x {frame.Height}");
        Check(frame is not null && frame.Bgra.Any(b => b != 0), "the picture is not empty", null);
        Check(!session.Lost.IsCompleted, "a working camera is not reported as lost", null);

        watch.Restart();
        await session.DisposeAsync();
        Check(watch.ElapsedMilliseconds < 2500, "closing a working stream is quick", $"{watch.ElapsedMilliseconds} ms");
        var after = Volatile.Read(ref frames);
        await Task.Delay(500);
        Check(Volatile.Read(ref frames) == after, "no picture arrives after closing", null);
        Check(!session.Lost.IsCompleted, "a camera closed by the caller is not reported as lost", null);
    }

    private static async Task CredentialsAreUsedAsync(string python, string script)
    {
        var port = FreePort();
        using var server = StartServer(python, script, port, "--user", "probe-user", "--password", Secret);

        var right = await Service(port, "probe-user", Secret).OpenAsync(Probe);
        Check(right.Status == CameraOpenStatus.Opened, "the right credentials open a protected stream", right.Status.ToString());
        if (right.Session is { } session)
        {
            var arrived = await WaitAsync(() => session.GetLatestFrame() is not null, TimeSpan.FromSeconds(5));
            Check(arrived, "a protected stream delivers pictures", null);
            await session.DisposeAsync();
        }

        var wrong = await Service(port, "probe-user", "not the password").OpenAsync(Probe);
        Check(wrong.Status == CameraOpenStatus.Unreachable && wrong.Session is null, "a wrong password is refused", wrong.Status.ToString());

        var none = await Service(port).OpenAsync(Probe);
        Check(none.Status == CameraOpenStatus.Unreachable && none.Session is null, "no credentials are refused", none.Status.ToString());
    }

    private static async Task QueryWordsDoNotChangeTheTransportAsync(string python, string script)
    {
        // Old FFmpeg versions read "udp", "multicast", "http" in the query as transport options
        // and cut them out of the address. Here the server serves only a client that sends the
        // query unchanged and never asks for a transport other than TCP.
        const string Query = "udp&multicast&http&filter_src";
        var port = FreePort();
        using var server = StartServer(python, script, port, "--expect-query", Query);
        var plain = await Service(port).OpenAsync(Probe);
        Check(plain.Status == CameraOpenStatus.Unreachable, "the check itself works: another query is not served", plain.Status.ToString());
        var opened = await Service(port, path: "/live?" + Query).OpenAsync(Probe);
        Check(opened.Status == CameraOpenStatus.Opened, "transport words in the query do not change the transport", opened.Status.ToString());
        if (opened.Session is { } session)
        {
            var arrived = await WaitAsync(() => session.GetLatestFrame() is not null, TimeSpan.FromSeconds(5));
            Check(arrived, "and the pictures still arrive over the one TCP connection", null);
            await session.DisposeAsync();
        }
    }

    private static async Task NothingListeningAsync()
    {
        var watch = Stopwatch.StartNew();
        var opened = await Service(FreePort()).OpenAsync(Probe);
        Check(opened.Status == CameraOpenStatus.Unreachable, "a port nobody listens on is unreachable", $"{opened.Status} after {watch.ElapsedMilliseconds} ms");
        Check(watch.Elapsed < TimeSpan.FromSeconds(10), "and that is known within the open time limit", $"{watch.ElapsedMilliseconds} ms");
    }

    private static async Task NotConfiguredAsync()
    {
        var service = new OpenCvCameraService(new FixedStore(null), Logs.CreateLogger<OpenCvCameraService>());
        var opened = await service.OpenAsync(Probe);
        Check(opened.Status == CameraOpenStatus.NotConfigured && opened.Session is null, "no stored camera is 'not configured'", opened.Status.ToString());
        Check((await service.ListNetworkCamerasAsync()).Count == 0, "and the pages are told none is set", null);
    }

    private static async Task CamerasAreListedAsync(string python, string script)
    {
        var port = FreePort();
        using var server = StartServer(python, script, port);
        var service = Service(port, "probe-user", Secret);

        var listed = await service.ListNetworkCamerasAsync();
        Check(listed.Count == 1 && listed[0].Id == ProbeId && listed[0].Name == "Probe camera" && listed[0].HasPassword, "the stored camera is listed by name, without its password", listed.Count.ToString(CultureInfo.InvariantCulture));

        var other = await service.OpenAsync(CameraSource.Network(Guid.NewGuid()));
        Check(other.Status == CameraOpenStatus.NotConfigured && other.Session is null, "a camera that is not stored is 'not configured', the stored one is not opened instead", other.Status.ToString());

        var local = await service.ListLocalCamerasAsync();
        Check(local is not null, "Windows answers the list of local cameras", local is null ? "null" : string.Join(", ", local.Select(camera => $"{camera.Index}:{camera.Name}")));
    }

    private static async Task SilentPeerTimesOutAndCancelReturnsAtOnceAsync()
    {
        // Accepts connections and never answers: only the time limit can end the open.
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var held = new List<TcpClient>();
        using var stop = new CancellationTokenSource();
        var accepting = Task.Run(async () =>
        {
            try
            {
                while (true)
                {
                    held.Add(await listener.AcceptTcpClientAsync(stop.Token));
                }
            }
            catch (OperationCanceledException)
            {
            }
        });

        var watch = Stopwatch.StartNew();
        var opened = await Service(port).OpenAsync(Probe);
        var limit = OpenCvCameraService.NetworkOpenTimeout;
        Check(opened.Status == CameraOpenStatus.Unreachable, "a camera that never answers is unreachable", opened.Status.ToString());
        Check(watch.Elapsed > limit - TimeSpan.FromSeconds(2) && watch.Elapsed < limit + TimeSpan.FromSeconds(4), "after about the open time limit", $"{watch.ElapsedMilliseconds} ms (limit {limit.TotalMilliseconds} ms)");

        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
        watch.Restart();
        var cancelled = false;
        try
        {
            await Service(port).OpenAsync(Probe, cancel.Token);
        }
        catch (OperationCanceledException)
        {
            cancelled = true;
        }

        Check(cancelled && watch.ElapsedMilliseconds < 2000, "cancelling an open returns at once", $"{watch.ElapsedMilliseconds} ms");

        // The abandoned open still runs in the background; it must end without harm.
        await Task.Delay(limit + TimeSpan.FromSeconds(2));
        await stop.CancelAsync();
        await accepting;
        foreach (var client in held)
        {
            client.Dispose();
        }
    }

    private static async Task BrokenStreamIsReopenedAsync(string python, string script)
    {
        var port = FreePort();
        using var server = StartServer(python, script, port, "--close-after", "2");
        var opened = await Service(port).OpenAsync(Probe);
        Check(opened.Status == CameraOpenStatus.Opened, "a stream that will break opens", opened.Status.ToString());
        if (opened.Session is not { } session)
        {
            return;
        }

        var frames = 0;
        var pictureWhileReopening = 0;
        session.FrameAvailable += (_, _) =>
        {
            Interlocked.Increment(ref frames);
            if (session.IsReconnecting)
            {
                Interlocked.Increment(ref pictureWhileReopening);
            }
        };
        Check(!session.IsReconnecting, "a working stream is not shown as being reopened", null);
        var changed = session.ReconnectingChanged;
        await Task.Delay(3500);
        var beforeGap = Volatile.Read(ref frames);
        Check(changed.IsCompleted && session.IsReconnecting, "a broken stream is signalled as being reopened", null);

        // The server closed the connection after 2 s; the service waits 2 s and opens it again.
        var resumed = await WaitAsync(() => Volatile.Read(ref frames) > beforeGap + 5, TimeSpan.FromSeconds(15));
        Check(beforeGap > 5, "pictures arrived before the break", beforeGap.ToString(CultureInfo.InvariantCulture));
        Check(resumed, "pictures arrive again after the stream was reopened", $"{Volatile.Read(ref frames) - beforeGap} more");
        Check(!session.Lost.IsCompleted, "a reopened camera is not reported as lost", null);

        // The server breaks every connection after 2 s, so the state now may be either; what
        // must hold is that no picture ever arrived while the stream was shown as being reopened.
        Check(Volatile.Read(ref pictureWhileReopening) == 0, "and is not shown as being reopened while pictures arrive", null);
        Check(Logs.Text.Contains("opened again", StringComparison.Ordinal), "the reopening is logged", null);
        await session.DisposeAsync();
    }

    private static async Task DeadCameraIsLostAsync(string python, string script)
    {
        var port = FreePort();
        var server = StartServer(python, script, port);
        var opened = await Service(port).OpenAsync(Probe);
        Check(opened.Status == CameraOpenStatus.Opened, "a stream that will die opens", opened.Status.ToString());
        if (opened.Session is not { } session)
        {
            server.Dispose();
            return;
        }

        await WaitAsync(() => session.GetLatestFrame() is not null, TimeSpan.FromSeconds(5));
        server.Dispose();
        var watch = Stopwatch.StartNew();
        var signalled = await WaitAsync(() => session.IsReconnecting, TimeSpan.FromSeconds(10));
        Check(signalled, "a dead camera is signalled as being reopened first", $"after {watch.ElapsedMilliseconds} ms");
        var lost = await Task.WhenAny(session.Lost, Task.Delay(TimeSpan.FromSeconds(45))) == session.Lost;
        Check(!session.IsReconnecting, "a lost camera is no longer shown as being reopened", null);
        Check(lost, "a camera that is gone for good is reported as lost", $"after {watch.ElapsedMilliseconds} ms");
        Check(watch.Elapsed > TimeSpan.FromSeconds(5), "only after the reconnect attempts", $"{watch.ElapsedMilliseconds} ms");
        Check(session.GetLatestFrame() is not null, "the last picture is still there until the session is closed", null);
        watch.Restart();
        await session.DisposeAsync();
        Check(watch.ElapsedMilliseconds < 1000, "closing a lost camera is immediate", $"{watch.ElapsedMilliseconds} ms");
        Check(session.GetLatestFrame() is null, "and frees the picture", null);
    }

    private static async Task DisposeDuringSilenceIsPromptAsync(string python, string script)
    {
        var port = FreePort();
        using var server = StartServer(python, script, port, "--silent-after", "1");
        var opened = await Service(port).OpenAsync(Probe);
        Check(opened.Status == CameraOpenStatus.Opened, "a stream that will go silent opens", opened.Status.ToString());
        if (opened.Session is not { } session)
        {
            return;
        }

        // Silent now: the reading thread is blocked in a read that only its time limit ends.
        await Task.Delay(2500);
        var watch = Stopwatch.StartNew();
        await session.DisposeAsync();
        Check(watch.Elapsed < TimeSpan.FromSeconds(4), "closing does not wait for a blocked read", $"{watch.ElapsedMilliseconds} ms");

        // The blocked read returns within its limit and the native objects are freed then.
        await Task.Delay(OpenCvCameraService.NetworkReadTimeout + TimeSpan.FromSeconds(3));
        Check(!session.Lost.IsCompleted, "a camera closed during a silence is not reported as lost", null);
        Check(session.GetLatestFrame() is null, "and its picture is freed once the read has returned", null);
    }

    private static OpenCvCameraService Service(int port, string? user = null, string? password = null, string path = "/live")
    {
        _ = NetworkCameraAddress.TryParse(string.Create(CultureInfo.InvariantCulture, $"rtsp://127.0.0.1:{port}{path}"), out var address);
        return new OpenCvCameraService(
            new FixedStore(new NetworkCameraSettings(address!, user, password)),
            Logs.CreateLogger<OpenCvCameraService>());
    }

    private static ServerProcess StartServer(string python, string script, int port, params string[] options)
    {
        var start = new ProcessStartInfo(python)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
        };
        start.ArgumentList.Add("-I");
        start.ArgumentList.Add(script);
        start.ArgumentList.Add("--port");
        start.ArgumentList.Add(port.ToString(CultureInfo.InvariantCulture));
        foreach (var option in options)
        {
            start.ArgumentList.Add(option);
        }

        var process = Process.Start(start) ?? throw new InvalidOperationException("The test server did not start.");

        // The first line is printed once the port is open.
        if (process.StandardOutput.ReadLine() is null)
        {
            process.Dispose();
            throw new InvalidOperationException("The test server ended at once.");
        }

        return new ServerProcess(process);
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static async Task<bool> WaitAsync(Func<bool> condition, TimeSpan limit)
    {
        var watch = Stopwatch.StartNew();
        while (!condition())
        {
            if (watch.Elapsed > limit)
            {
                return false;
            }

            await Task.Delay(50);
        }

        return true;
    }

    private static void Check(bool passed, string what, string? detail)
    {
        if (!passed)
        {
            _failures++;
        }

        Console.WriteLine($"{(passed ? "PASS" : "FAIL")}  {what}{(detail is null ? string.Empty : $"  [{detail}]")}");
    }

    private sealed class ServerProcess(Process process) : IDisposable
    {
        public void Dispose()
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                    process.WaitForExit(5000);
                }
            }
            catch (InvalidOperationException)
            {
                // Already gone.
            }

            process.Dispose();
        }
    }

    /// <summary>A station whose network camera is fixed for the run.</summary>
    private sealed class FixedStore(NetworkCameraSettings? settings) : INetworkCameraStore
    {
        public Task<IReadOnlyList<NetworkCameraInfo>> ListAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<NetworkCameraInfo>>(settings is null
                ? []
                : [new NetworkCameraInfo(ProbeId, "Probe camera", settings.Address.Text, settings.UserName, settings.Password is not null)]);

        public Task<NetworkCameraSettings?> GetSettingsAsync(Guid id, CancellationToken cancellationToken = default) =>
            Task.FromResult(id == ProbeId ? settings : null);

        public Task<NetworkCameraSaveResult> SaveAsync(Guid? id, string name, string address, string? userName, string? password, CancellationToken cancellationToken = default) =>
            Task.FromResult(NetworkCameraSaveResult.Failed(NetworkCameraSaveStatus.NotAuthorized));

        public Task<NetworkCameraSaveStatus> RemoveAsync(Guid id, CancellationToken cancellationToken = default) =>
            Task.FromResult(NetworkCameraSaveStatus.NotAuthorized);
    }

    private sealed class CollectingLoggerProvider : ILoggerFactory
    {
        private readonly System.Text.StringBuilder _text = new();

        public string Text
        {
            get
            {
                lock (_text)
                {
                    return _text.ToString();
                }
            }
        }

        public void AddProvider(ILoggerProvider provider)
        {
        }

        public ILogger CreateLogger(string categoryName) => new Collector(this);

        public void Dispose()
        {
        }

        private void Add(string line)
        {
            lock (_text)
            {
                _text.AppendLine(line);
            }
        }

        private sealed class Collector(CollectingLoggerProvider owner) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
                owner.Add($"{logLevel}: {formatter(state, exception)}{(exception is null ? string.Empty : " | " + exception)}");
        }
    }
}
