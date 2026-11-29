using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Licenta.Core.Logging;
using Licenta.Core.Storage;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Licenta.Core.Ml;

/// <summary>
/// Starts the real server: the Python interpreter of the virtual environment, as a child
/// process without a window (docs/api.md, "Pornirea procesului").
/// </summary>
/// <remarks>
/// <para>
/// A new 256-bit token is generated for every process and handed over in an environment
/// variable, never on the command line (which other accounts can read). The port is chosen by
/// the server and read from its standard output, a channel only the child can write to; the
/// token is sent only to that port.
/// </para>
/// <para>
/// Three things make sure the process does not outlive the application: the normal shutdown
/// (<see cref="IMlServerProcess.StopAsync"/>), the server watching its standard input (closed by
/// the system when this process disappears), and on Windows a job object that kills it.
/// </para>
/// </remarks>
public sealed class ProcessMlServerLauncher : IMlServerLauncher, IDisposable
{
    internal const string ReadyPrefix = "LICENTA_ML_READY port=";
    internal const string TokenVariable = "LICENTA_ML_TOKEN";
    internal const string DataRootVariable = "LICENTA_ML_DATA_ROOT";
    internal const string ParentWatchVariable = "LICENTA_ML_PARENT_WATCH";

    private const int TokenBytes = 32;
    private const int MaxLineLength = 1024;

    /// <summary>Lines of server output that reach the log within one <see cref="OutputWindow"/>.</summary>
    private const int MaxOutputLinesPerWindow = 200;

    private static readonly TimeSpan OutputWindow = TimeSpan.FromMinutes(1);

    private static readonly TimeSpan HealthTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan ShutdownCallTimeout = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan KillWait = TimeSpan.FromSeconds(5);

    private readonly MlHttpChannel _channel;
    private readonly ILogger<ProcessMlServerLauncher> _logger;
    private readonly string _serverDirectory;
    private readonly string _dataRoot;
    private readonly TimeSpan _startupTimeout;
    private readonly Lock _jobGate = new();
    private WindowsJobObject? _job;
    private bool _jobUnavailable;

    public ProcessMlServerLauncher(IOptions<MlOptions> mlOptions, IOptions<StorageOptions> storageOptions, MlHttpChannel channel, ILogger<ProcessMlServerLauncher> logger)
    {
        ArgumentNullException.ThrowIfNull(mlOptions);
        ArgumentNullException.ThrowIfNull(storageOptions);
        _channel = channel ?? throw new ArgumentNullException(nameof(channel));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));

        _serverDirectory = mlOptions.Value.ResolveServerDirectory(AppContext.BaseDirectory);
        _startupTimeout = mlOptions.Value.StartupTimeout;
        _dataRoot = storageOptions.Value.ResolveDataRoot();
    }

    public async Task<IMlServerProcess> StartAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        string python = PythonPath(_serverDirectory);
        if (!File.Exists(python))
        {
            throw new MlServerException(MlErrorKind.NotInstalled);
        }

        string token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(TokenBytes));
        var server = new ServerProcess(StartProcess(python, token), token, _channel, _logger);
        try
        {
            AssignToJob(server.Process);

            using var limited = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limited.CancelAfter(_startupTimeout);

            int port = await server.WaitForPortAsync(limited.Token).ConfigureAwait(false);
            var connection = new MlServerConnection(new Uri(string.Create(CultureInfo.InvariantCulture, $"http://127.0.0.1:{port}/")), token);

            // The first request proves that the process on that port holds the token and speaks this contract.
            MlHealth health = await _channel.SendAsync(connection, HttpMethod.Get, "health", null, MlJsonContext.Default.MlHealth, HealthTimeout, limited.Token).ConfigureAwait(false);
            if (health.ApiVersion != MlApi.Version)
            {
                _logger.MlServerApiVersionMismatch(health.ApiVersion, MlApi.Version);
                throw new MlServerException(MlErrorKind.StartFailed);
            }

            server.Connection = connection;
            return server;
        }
        catch (Exception ex)
        {
            await server.StopAsync(TimeSpan.Zero).ConfigureAwait(false);
            await server.DisposeAsync().ConfigureAwait(false);

            if (ex is OperationCanceledException && cancellationToken.IsCancellationRequested)
            {
                throw;
            }

            // Includes the start-up time limit and a process that exited before it was ready.
            throw ex as MlServerException ?? new MlServerException(MlErrorKind.StartFailed, ex);
        }
    }

    public void Dispose()
    {
        // Closing the job kills whatever is still in it.
        lock (_jobGate)
        {
            _jobUnavailable = true;
            if (OperatingSystem.IsWindows())
            {
                _job?.Dispose();
                _job = null;
            }
        }
    }

    internal static string PythonPath(string serverDirectory) => OperatingSystem.IsWindows()
        ? Path.Combine(serverDirectory, ".venv", "Scripts", "python.exe")
        : Path.Combine(serverDirectory, ".venv", "bin", "python");

    /// <summary>Parses the single line the server writes to its standard output. Returns false for anything else.</summary>
    internal static bool TryParseReadyLine(string line, out int port)
    {
        port = 0;
        if (!line.StartsWith(ReadyPrefix, StringComparison.Ordinal))
        {
            return false;
        }

        ReadOnlySpan<char> digits = line.AsSpan(ReadyPrefix.Length);
        if (digits.Length is > 0 and <= 5
            && digits.IndexOfAnyExceptInRange('0', '9') < 0
            && int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out int parsed)
            && parsed is > 0 and <= 65535)
        {
            port = parsed;
            return true;
        }

        return false;
    }

    private Process StartProcess(string python, string token)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = python,
            WorkingDirectory = _serverDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };

        // -I: isolated mode; PYTHON* variables, the user site directory and the current folder
        // cannot change what code is loaded.
        startInfo.ArgumentList.Add("-I");
        startInfo.ArgumentList.Add("-X");
        startInfo.ArgumentList.Add("utf8");
        startInfo.ArgumentList.Add("-m");
        startInfo.ArgumentList.Add("licenta_ml.server");

        startInfo.Environment[TokenVariable] = token;
        startInfo.Environment[DataRootVariable] = _dataRoot;
        startInfo.Environment[ParentWatchVariable] = "stdin";

        var process = new Process { StartInfo = startInfo };
        try
        {
            if (!process.Start())
            {
                throw new MlServerException(MlErrorKind.StartFailed);
            }

            return process;
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException)
        {
            process.Dispose();
            throw new MlServerException(MlErrorKind.StartFailed, ex);
        }
        finally
        {
            startInfo.Environment.Remove(TokenVariable);
        }
    }

    /// <summary>
    /// Windows only. The interpreter of a virtual environment is a small launcher that starts the
    /// real one as its child; assigned right after creation, the launcher is in the job before
    /// it has created that child, and the launcher itself ties the child's life to its own.
    /// </summary>
    private void AssignToJob(Process process)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        lock (_jobGate)
        {
            if (_jobUnavailable)
            {
                return;
            }

            try
            {
                _job ??= new WindowsJobObject();
                _job.Assign(process);
            }
            catch (Win32Exception ex)
            {
                // Not fatal: the server still stops when its standard input closes.
                _logger.MlServerJobObjectFailed(ex);
            }
        }
    }

    /// <summary>One child process, its output pumps and its shutdown.</summary>
    private sealed class ServerProcess : IMlServerProcess
    {
        private readonly string _token;
        private readonly MlHttpChannel _channel;
        private readonly ILogger _logger;
        private readonly TaskCompletionSource<int> _port = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Task _stdoutPump;
        private readonly Task _stderrPump;
        private readonly OutputThrottle _output = new(MaxOutputLinesPerWindow, OutputWindow, Stopwatch.Frequency);
        private MlServerConnection? _connection;
        private int _disposed;

        public ServerProcess(Process process, string token, MlHttpChannel channel, ILogger logger)
        {
            Process = process;
            _token = token;
            _channel = channel;
            _logger = logger;
            Exited = WaitForExitAsync();
            _stdoutPump = Task.Run(PumpStandardOutputAsync);
            _stderrPump = Task.Run(PumpStandardErrorAsync);
        }

        public Process Process { get; }

        public MlServerConnection Connection
        {
            get => _connection ?? throw new InvalidOperationException("The server is not ready.");
            set => _connection = value;
        }

        public Task Exited { get; }

        public Task<int> WaitForPortAsync(CancellationToken cancellationToken) => _port.Task.WaitAsync(cancellationToken);

        public async Task StopAsync(TimeSpan gracePeriod)
        {
            if (Exited.IsCompleted)
            {
                return;
            }

            if (gracePeriod > TimeSpan.Zero && _connection is { } connection)
            {
                try
                {
                    await _channel.SendAsync(connection, HttpMethod.Post, "shutdown", null, MlJsonContext.Default.MlShutdownResponse, ShutdownCallTimeout, CancellationToken.None).ConfigureAwait(false);
                }
                catch (MlServerException)
                {
                    // It does not answer: closing its input is tried next, then it is killed.
                }

                CloseStandardInput();
                if (await WaitForExitAsync(gracePeriod).ConfigureAwait(false))
                {
                    return;
                }
            }

            Kill();
            if (!await WaitForExitAsync(KillWait).ConfigureAwait(false))
            {
                _logger.MlServerKillTimedOut();
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            if (!Exited.IsCompleted)
            {
                Kill();
                await WaitForExitAsync(KillWait).ConfigureAwait(false);
            }

            // The pumps end when the pipes close, which happens once the whole tree is gone.
            try
            {
                await Task.WhenAll(_stdoutPump, _stderrPump).WaitAsync(KillWait).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                // A descendant still holds the pipes; disposing the process below closes our end.
            }

            Process.Dispose();
        }

        private async Task<bool> WaitForExitAsync(TimeSpan limit)
        {
            try
            {
                await Exited.WaitAsync(limit).ConfigureAwait(false);
                return true;
            }
            catch (TimeoutException)
            {
                return false;
            }
        }

        private async Task WaitForExitAsync()
        {
            try
            {
                await Process.WaitForExitAsync().ConfigureAwait(false);
                _logger.MlServerProcessExited(Process.ExitCode);
            }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
            {
                // The process object is unusable; for the host this is the same as an exit.
            }
            finally
            {
                _port.TrySetException(new MlServerException(MlErrorKind.StartFailed));
            }
        }

        private void CloseStandardInput()
        {
            try
            {
                Process.StandardInput.Close();
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or ObjectDisposedException)
            {
                // Already closed, or the process is gone.
            }
        }

        private void Kill()
        {
            try
            {
                Process.Kill(entireProcessTree: true);
            }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or AggregateException or NotSupportedException)
            {
                // Already exited, or a descendant could not be reached; the job object covers the rest.
            }
        }

        private async Task PumpStandardOutputAsync()
        {
            try
            {
                var reader = new BoundedLineReader(Process.StandardOutput, MaxLineLength);
                while (await reader.ReadLineAsync().ConfigureAwait(false) is { } line)
                {
                    // Only the ready line means anything; whatever else arrives is dropped.
                    if (TryParseReadyLine(line, out int port))
                    {
                        _port.TrySetResult(port);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
            {
                // The pipe broke: the process is gone.
            }
            finally
            {
                _port.TrySetException(new MlServerException(MlErrorKind.StartFailed));
            }
        }

        private async Task PumpStandardErrorAsync()
        {
            try
            {
                var reader = new BoundedLineReader(Process.StandardError, MaxLineLength);
                while (await reader.ReadLineAsync().ConfigureAwait(false) is { } line)
                {
                    if (line.Length == 0 || !_logger.IsEnabled(LogLevel.Information))
                    {
                        continue;
                    }

                    // Requests without the token also make the server write lines: what reaches
                    // the log of the application is bounded, whatever is sent to the port.
                    if (_output.TryAccept(Stopwatch.GetTimestamp(), out int droppedBefore))
                    {
                        if (droppedBefore > 0)
                        {
                            _logger.MlServerOutputDropped(droppedBefore);
                        }

                        string text = Clean(line);
                        _logger.MlServerOutput(text);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
            {
                // The pipe broke: the process is gone.
            }
            finally
            {
                if (_output.Dropped > 0)
                {
                    _logger.MlServerOutputDropped(_output.Dropped);
                }
            }
        }

        /// <summary>The server never writes its token; if it ever did, the token would still not reach the log.</summary>
        private string Clean(string line)
        {
            string text = line.Contains(_token, StringComparison.OrdinalIgnoreCase)
                ? line.Replace(_token, "[redacted]", StringComparison.OrdinalIgnoreCase)
                : line;

            return string.Create(text.Length, text, static (span, source) =>
            {
                for (int i = 0; i < span.Length; i++)
                {
                    span[i] = char.IsControl(source[i]) ? ' ' : source[i];
                }
            });
        }
    }
}

/// <summary>
/// Lets through at most a fixed number of items per time window and counts the rest. Timestamps
/// are passed in (ticks of any monotonic clock), so the limit can be tested without waiting.
/// </summary>
internal sealed class OutputThrottle(int maxPerWindow, TimeSpan window, long ticksPerSecond)
{
    private readonly long _windowTicks = (long)(window.TotalSeconds * ticksPerSecond);
    private long _windowStart = long.MinValue;
    private int _accepted;

    /// <summary>Items refused since the last accepted one.</summary>
    public int Dropped { get; private set; }

    /// <summary>
    /// True when the item may pass; <paramref name="droppedBefore"/> then says how many were
    /// refused since the previous accepted one, so the gap can be reported once.
    /// </summary>
    public bool TryAccept(long timestamp, out int droppedBefore)
    {
        droppedBefore = 0;
        if (_windowStart == long.MinValue || timestamp - _windowStart >= _windowTicks)
        {
            _windowStart = timestamp;
            _accepted = 0;
        }

        if (_accepted >= maxPerWindow)
        {
            Dropped++;
            return false;
        }

        _accepted++;
        droppedBefore = Dropped;
        Dropped = 0;
        return true;
    }
}

/// <summary>
/// Reads lines without trusting their length: a line longer than the limit is cut and the rest
/// of it is skipped, so a misbehaving process cannot make the application buffer without bound.
/// </summary>
internal sealed class BoundedLineReader(TextReader reader, int maxLineLength)
{
    private readonly char[] _buffer = new char[1024];
    private readonly StringBuilder _line = new();
    private int _position;
    private int _length;

    /// <summary>The next line without its terminator, or null at the end of the stream.</summary>
    public async ValueTask<string?> ReadLineAsync(CancellationToken cancellationToken = default)
    {
        _line.Clear();
        bool any = false;
        while (true)
        {
            if (_position == _length)
            {
                _length = await reader.ReadAsync(_buffer.AsMemory(), cancellationToken).ConfigureAwait(false);
                _position = 0;
                if (_length == 0)
                {
                    return any ? Finish() : null;
                }
            }

            char c = _buffer[_position++];
            any = true;
            if (c == '\n')
            {
                return Finish();
            }

            if (_line.Length < maxLineLength)
            {
                _line.Append(c);
            }
        }
    }

    private string Finish()
    {
        if (_line.Length > 0 && _line[^1] == '\r')
        {
            _line.Length--;
        }

        return _line.ToString();
    }
}
