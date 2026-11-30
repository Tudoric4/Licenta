using System.Diagnostics;
using Licenta.Core.Storage;

namespace Licenta.Tests.Storage;

/// <summary>A folder under the system temp folder that is removed (links first, never their targets) when disposed.</summary>
internal sealed class TempDirectory : IDisposable
{
    public TempDirectory()
    {
        Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "licenta-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path);
    }

    public string Path { get; }

    public string Combine(params string[] parts) => System.IO.Path.Combine([Path, .. parts]);

    public void Dispose()
    {
        try
        {
            Remove(Path);
        }
        catch (IOException)
        {
            // Best effort: the folder is under the temp folder.
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static void Remove(string path)
    {
        if (!Directory.Exists(path))
        {
            return;
        }

        // A link is removed as a link: its target belongs to somebody else (another temp folder of the test).
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
        {
            Directory.Delete(path);
            return;
        }

        foreach (var directory in Directory.GetDirectories(path))
        {
            Remove(directory);
        }

        foreach (var file in Directory.GetFiles(path))
        {
            File.SetAttributes(file, FileAttributes.Normal);
            File.Delete(file);
        }

        Directory.Delete(path);
    }
}

/// <summary>Creates directory junctions (no administrator rights needed) and file symbolic links (when the account may).</summary>
internal static class Links
{
    private static readonly Lazy<bool> CanSymlink = new(ProbeSymlink);

    public static bool SymlinksAvailable => CanSymlink.Value;

    public static void Junction(string link, string target)
    {
        var info = new ProcessStartInfo("cmd.exe")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        info.ArgumentList.Add("/c");
        info.ArgumentList.Add("mklink");
        info.ArgumentList.Add("/J");
        info.ArgumentList.Add(link);
        info.ArgumentList.Add(target);
        using var process = Process.Start(info) ?? throw new InvalidOperationException("cmd.exe did not start.");
        var output = process.StandardOutput.ReadToEnd() + process.StandardError.ReadToEnd();
        process.WaitForExit();
        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException("mklink /J failed: " + output);
        }
    }

    private static bool ProbeSymlink()
    {
        using var temp = new TempDirectory();
        try
        {
            var target = temp.Combine("target.txt");
            File.WriteAllText(target, "x");
            File.CreateSymbolicLink(temp.Combine("link.txt"), target);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            return false;
        }
    }
}

/// <summary>A test that only makes sense on Windows (ACLs, junctions); it shows as skipped elsewhere.</summary>
public sealed class WindowsFactAttribute : FactAttribute
{
    public WindowsFactAttribute()
    {
        if (!OperatingSystem.IsWindows())
        {
            Skip = "Windows only.";
        }
    }
}

/// <summary>A test that needs file symbolic links; it shows as skipped when the account may not create them.</summary>
public sealed class SymlinkFactAttribute : FactAttribute
{
    public SymlinkFactAttribute()
    {
        if (!Links.SymlinksAvailable)
        {
            Skip = "This account cannot create symbolic links (Windows needs developer mode or elevation).";
        }
    }
}

/// <summary>A data root guard that returns a folder the test chose, without any check.</summary>
internal sealed class FixedRootGuard : IDataRootGuard
{
    private readonly string _root;

    public FixedRootGuard(string root) => _root = root;

    public string EnsureReady() => _root;
}

/// <summary>A data root guard that always refuses.</summary>
internal sealed class RefusingRootGuard : IDataRootGuard
{
    public string EnsureReady() => throw new DataRootException("refused");
}
