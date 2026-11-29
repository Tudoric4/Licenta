using Licenta.Core.Ml;
using Licenta.Core.Storage;
using Licenta.Tests.Fakes;
using Microsoft.Extensions.Options;

namespace Licenta.Tests.Ml;

/// <summary>The parts of the real launcher that need no Python process.</summary>
public sealed class ProcessMlServerLauncherTests : IDisposable
{
    private readonly FakeMlHttpHandler _handler = new();
    private readonly ListLoggerProvider _logs = new();
    private readonly MlHttpChannel _channel;

    public ProcessMlServerLauncherTests()
    {
        _channel = new MlHttpChannel(_handler, _logs.CreateLogger<MlHttpChannel>());
    }

    public void Dispose()
    {
        _channel.Dispose();
        _logs.Dispose();
    }

    private static string NewTempDirectory()
    {
        string path = Path.Combine(Path.GetTempPath(), "licenta-launcher-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private ProcessMlServerLauncher CreateLauncher(string serverDirectory) => new(
        Options.Create(new MlOptions { ServerDirectory = serverDirectory }),
        Options.Create(new StorageOptions { DataRoot = Path.Combine(Path.GetTempPath(), "licenta-launcher-data") }),
        _channel,
        _logs.CreateLogger<ProcessMlServerLauncher>());

    // ----- ready line

    [Theory]
    [InlineData("LICENTA_ML_READY port=1", 1)]
    [InlineData("LICENTA_ML_READY port=80", 80)]
    [InlineData("LICENTA_ML_READY port=50123", 50123)]
    [InlineData("LICENTA_ML_READY port=65535", 65535)]
    public void A_ready_line_with_a_valid_port_is_parsed(string line, int expected)
    {
        Assert.True(ProcessMlServerLauncher.TryParseReadyLine(line, out int port));
        Assert.Equal(expected, port);
    }

    [Theory]
    [InlineData("LICENTA_ML_READY port=0")]
    [InlineData("LICENTA_ML_READY port=65536")]
    [InlineData("LICENTA_ML_READY port=99999")]
    [InlineData("LICENTA_ML_READY port=100000")]
    [InlineData("LICENTA_ML_READY port=123456")]
    [InlineData("LICENTA_ML_READY port=2147483648")]
    [InlineData("LICENTA_ML_READY port=")]
    [InlineData("LICENTA_ML_READY port=abc")]
    [InlineData("LICENTA_ML_READY port=12a")]
    [InlineData("LICENTA_ML_READY port=-1")]
    [InlineData("LICENTA_ML_READY port=+80")]
    [InlineData("LICENTA_ML_READY port= 80")]
    [InlineData("LICENTA_ML_READY port=80 ")]
    [InlineData("LICENTA_ML_READY port=80\r")]
    [InlineData("LICENTA_ML_READY port=80 extra")]
    [InlineData("LICENTA_ML_READY port=8.0")]
    [InlineData("LICENTA_ML_READY port=1_000")]
    [InlineData("LICENTA_ML_READY port=٨٠")]
    [InlineData("")]
    [InlineData("80")]
    [InlineData("LICENTA_ML_READY")]
    [InlineData("LICENTA_ML_READY port 80")]
    [InlineData("licenta_ml_ready port=80")]
    [InlineData("LICENTA_ML_READY  port=80")]
    [InlineData("READY port=80")]
    [InlineData(" LICENTA_ML_READY port=80")]
    [InlineData("INFO LICENTA_ML_READY port=80")]
    [InlineData("noise\nLICENTA_ML_READY port=80")]
    public void Anything_else_is_not_a_ready_line(string line)
    {
        Assert.False(ProcessMlServerLauncher.TryParseReadyLine(line, out int port));
        Assert.Equal(0, port);
    }

    // ----- output throttle

    [Fact]
    public void The_throttle_lets_through_only_the_limit_within_one_window()
    {
        var throttle = new OutputThrottle(maxPerWindow: 3, TimeSpan.FromSeconds(10), ticksPerSecond: 1000);

        bool[] accepted = [.. Enumerable.Range(0, 10).Select(i => throttle.TryAccept(i, out _))];

        Assert.Equal([true, true, true, false, false, false, false, false, false, false], accepted);
        Assert.Equal(7, throttle.Dropped);
    }

    [Fact]
    public void A_new_window_accepts_again_and_reports_once_how_many_were_dropped()
    {
        var throttle = new OutputThrottle(maxPerWindow: 2, TimeSpan.FromSeconds(10), ticksPerSecond: 1000);
        Assert.True(throttle.TryAccept(0, out int none));
        Assert.Equal(0, none);
        Assert.True(throttle.TryAccept(1, out _));
        Assert.False(throttle.TryAccept(2, out _));
        Assert.False(throttle.TryAccept(9_999, out _));

        // Exactly one window after the first item: a new window starts.
        Assert.True(throttle.TryAccept(10_000, out int dropped));
        Assert.Equal(2, dropped);
        Assert.Equal(0, throttle.Dropped);
        Assert.True(throttle.TryAccept(10_001, out int nothingMore));
        Assert.Equal(0, nothingMore);
        Assert.False(throttle.TryAccept(10_002, out _));
    }

    // ----- interpreter path

    [Fact]
    public void The_interpreter_is_looked_for_in_the_virtual_environment_of_the_server_folder()
    {
        string directory = Path.Combine(Path.GetTempPath(), "licenta-ml");

        string expected = OperatingSystem.IsWindows()
            ? directory + Path.DirectorySeparatorChar + ".venv" + Path.DirectorySeparatorChar + "Scripts" + Path.DirectorySeparatorChar + "python.exe"
            : directory + Path.DirectorySeparatorChar + ".venv" + Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar + "python";
        Assert.Equal(expected, ProcessMlServerLauncher.PythonPath(directory));
    }

    // ----- bounded line reader

    private static async Task<List<string?>> ReadAllAsync(string text, int limit)
    {
        using var reader = new StringReader(text);
        var lines = new List<string?>();
        var lineReader = new BoundedLineReader(reader, limit);
        while (await lineReader.ReadLineAsync() is { } line)
        {
            lines.Add(line);
        }

        return lines;
    }

    [Fact]
    public async Task Lines_end_at_lf()
    {
        Assert.Equal(["one", "two", "three"], await ReadAllAsync("one\ntwo\nthree\n", 100));
    }

    [Fact]
    public async Task Lines_end_at_crlf_and_the_cr_is_dropped()
    {
        Assert.Equal(["one", "two"], await ReadAllAsync("one\r\ntwo\r\n", 100));
    }

    [Fact]
    public async Task A_last_line_without_a_terminator_is_returned()
    {
        Assert.Equal(["one", "two"], await ReadAllAsync("one\ntwo", 100));
    }

    [Fact]
    public async Task A_last_line_ending_in_a_lone_cr_loses_it()
    {
        Assert.Equal(["one"], await ReadAllAsync("one\r", 100));
    }

    [Fact]
    public async Task Empty_lines_are_returned_as_empty_strings()
    {
        Assert.Equal(["", "a", "", ""], await ReadAllAsync("\na\n\n\n", 100));
    }

    [Fact]
    public async Task A_stream_that_is_only_a_line_break_gives_one_empty_line()
    {
        Assert.Equal([""], await ReadAllAsync("\n", 100));
    }

    [Fact]
    public async Task An_empty_stream_gives_null_at_once()
    {
        using var reader = new StringReader(string.Empty);
        var lineReader = new BoundedLineReader(reader, 100);

        Assert.Null(await lineReader.ReadLineAsync());
        Assert.Null(await lineReader.ReadLineAsync());
    }

    [Fact]
    public async Task After_the_end_the_reader_keeps_returning_null()
    {
        using var reader = new StringReader("a");
        var lineReader = new BoundedLineReader(reader, 100);

        Assert.Equal("a", await lineReader.ReadLineAsync());
        Assert.Null(await lineReader.ReadLineAsync());
        Assert.Null(await lineReader.ReadLineAsync());
    }

    [Fact]
    public async Task A_line_longer_than_the_limit_is_cut_and_the_next_line_is_intact()
    {
        List<string?> lines = await ReadAllAsync("abcdefghijklmnop\nnext\n", 5);

        Assert.Equal(["abcde", "next"], lines);
    }

    [Fact]
    public async Task A_line_exactly_at_the_limit_is_kept_whole()
    {
        Assert.Equal(["abcde", "fg"], await ReadAllAsync("abcde\nfg\n", 5));
    }

    [Fact]
    public async Task A_line_one_over_the_limit_loses_only_the_last_character()
    {
        Assert.Equal(["abcde", "fg"], await ReadAllAsync("abcdef\nfg\n", 5));
    }

    [Fact]
    public async Task A_line_longer_than_the_internal_buffer_is_cut_and_the_following_lines_are_intact()
    {
        string huge = new('x', 5000);

        List<string?> lines = await ReadAllAsync(huge + "\r\nready\n" + huge + "\nlast", 20);

        Assert.Equal([new string('x', 20), "ready", new string('x', 20), "last"], lines);
    }

    [Fact]
    public async Task A_long_input_without_a_newline_never_grows_the_result_beyond_the_limit()
    {
        string endless = new('y', 2_000_000);

        List<string?> lines = await ReadAllAsync(endless, 1024);

        string only = Assert.Single(lines)!;
        Assert.Equal(1024, only.Length);
        Assert.Equal(new string('y', 1024), only);
    }

    [Fact]
    public async Task A_cut_line_ending_in_crlf_does_not_keep_a_stray_cr()
    {
        // The limit falls right before the CR: it is dropped with the rest of the line.
        List<string?> lines = await ReadAllAsync("abcde\r\nfg\r\n", 5);

        Assert.Equal(["abcde", "fg"], lines);
    }

    [Fact]
    public async Task The_reader_does_not_mix_up_lines_split_over_several_reads()
    {
        using var reader = new ChunkedReader(["ab", "c\nd", "e\r", "\nf"]);
        var lineReader = new BoundedLineReader(reader, 100);
        var lines = new List<string?>();
        while (await lineReader.ReadLineAsync() is { } line)
        {
            lines.Add(line);
        }

        Assert.Equal(["abc", "de", "f"], lines);
    }

    // ----- StartAsync without a process

    [Fact]
    public async Task Start_without_a_virtual_environment_is_not_installed_and_starts_nothing()
    {
        string directory = NewTempDirectory();
        try
        {
            using var launcher = CreateLauncher(directory);

            var ex = await Assert.ThrowsAsync<MlServerException>(() => launcher.StartAsync(CancellationToken.None));

            Assert.Equal(MlErrorKind.NotInstalled, ex.Kind);
            Assert.Equal(0, _handler.RequestCount);
            Assert.Empty(_logs.Entries);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task Start_with_a_server_folder_that_does_not_exist_is_not_installed()
    {
        string directory = Path.Combine(Path.GetTempPath(), "licenta-launcher-missing-" + Guid.NewGuid().ToString("N"));
        using var launcher = CreateLauncher(directory);

        var ex = await Assert.ThrowsAsync<MlServerException>(() => launcher.StartAsync(CancellationToken.None));

        Assert.Equal(MlErrorKind.NotInstalled, ex.Kind);
        Assert.False(Directory.Exists(directory), "starting must not create the server folder");
    }

    [Fact]
    public async Task Start_with_an_empty_venv_folder_is_not_installed()
    {
        string directory = NewTempDirectory();
        try
        {
            Directory.CreateDirectory(Path.Combine(directory, ".venv"));
            using var launcher = CreateLauncher(directory);

            var ex = await Assert.ThrowsAsync<MlServerException>(() => launcher.StartAsync(CancellationToken.None));

            Assert.Equal(MlErrorKind.NotInstalled, ex.Kind);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task Start_with_an_interpreter_that_cannot_run_is_start_failed()
    {
        string directory = NewTempDirectory();
        try
        {
            string python = ProcessMlServerLauncher.PythonPath(directory);
            Directory.CreateDirectory(Path.GetDirectoryName(python)!);
            await File.WriteAllTextAsync(python, "this is not an executable");
            using var launcher = CreateLauncher(directory);

            var ex = await Assert.ThrowsAsync<MlServerException>(() => launcher.StartAsync(CancellationToken.None));

            Assert.Equal(MlErrorKind.StartFailed, ex.Kind);
            Assert.Equal(0, _handler.RequestCount);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task Start_with_a_token_that_is_already_cancelled_throws_operation_canceled_first()
    {
        string directory = NewTempDirectory();
        try
        {
            using var launcher = CreateLauncher(directory);
            using var cts = new CancellationTokenSource();
            await cts.CancelAsync();

            // Cancellation wins over "not installed": nothing is looked at once the caller gave up.
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => launcher.StartAsync(cts.Token));

            Assert.Equal(0, _handler.RequestCount);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void The_constructor_rejects_null_arguments()
    {
        var ml = Options.Create(new MlOptions());
        var storage = Options.Create(new StorageOptions());
        var logger = _logs.CreateLogger<ProcessMlServerLauncher>();
        Assert.Throws<ArgumentNullException>(() => new ProcessMlServerLauncher(null!, storage, _channel, logger));
        Assert.Throws<ArgumentNullException>(() => new ProcessMlServerLauncher(ml, null!, _channel, logger));
        Assert.Throws<ArgumentNullException>(() => new ProcessMlServerLauncher(ml, storage, null!, logger));
        Assert.Throws<ArgumentNullException>(() => new ProcessMlServerLauncher(ml, storage, _channel, null!));
    }

    [Fact]
    public void Dispose_can_be_called_twice()
    {
        var launcher = CreateLauncher(Path.Combine(Path.GetTempPath(), "licenta-ml"));

        launcher.Dispose();
        launcher.Dispose();
    }

    /// <summary>Hands out its pieces one <c>ReadAsync</c> at a time, to exercise lines that straddle reads.</summary>
    private sealed class ChunkedReader(string[] chunks) : TextReader
    {
        private int _next;

        public override ValueTask<int> ReadAsync(Memory<char> buffer, CancellationToken cancellationToken = default)
        {
            if (_next >= chunks.Length)
            {
                return ValueTask.FromResult(0);
            }

            string chunk = chunks[_next++];
            chunk.CopyTo(buffer.Span);
            return ValueTask.FromResult(chunk.Length);
        }
    }
}
