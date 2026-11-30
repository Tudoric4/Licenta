using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace Licenta.Core.Storage;

/// <summary>A path below the data root is not what it should be: malformed, or it passes through a link.</summary>
public sealed class UnsafePathException : IOException
{
    public UnsafePathException(string message)
        : base(message)
    {
    }

    public UnsafePathException()
    {
    }

    public UnsafePathException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// File access below the data root that does not follow links. A relative path is accepted only
/// in the form the application builds itself (segments of letters, digits, dot, dash and
/// underscore, separated by '/'). Every folder on the way is checked for being a real folder,
/// and on Windows the handle that was opened is asked where it really points: a link put in
/// place between the check and the open is noticed there, and the file is not used.
/// </summary>
internal static class SafeFile
{
    private const int MaxRelativeLength = 200;

    /// <summary>The folder as the file system names it, with every link above it resolved.</summary>
    public static string CanonicalDirectory(string path)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (!OperatingSystem.IsWindows())
        {
            return full;
        }

        using var handle = OpenDirectoryHandle(full);
        return FinalPath(handle);
    }

    /// <summary>
    /// Opens the folder itself (not what a link at that path points to) and keeps it from being
    /// renamed, replaced or deleted for as long as the handle is open: Windows also refuses to
    /// rename a folder above one that is open. The caller checks the folder through the handle
    /// and keeps the handle for the life of the process.
    /// </summary>
    [SupportedOSPlatform("windows")]
    public static SafeFileHandle PinDirectory(string path)
    {
        // Listing the folder is a real kind of access: Windows applies the sharing rules only to
        // handles that have one, and it is the sharing rule (no delete) that holds the folder in place.
        const uint ReadAttributes = 0x80 | 0x01;
        const uint ShareReadWrite = 0x1 | 0x2;
        const uint OpenExisting = 3;
        const uint BackupSemantics = 0x02000000;
        const uint OpenReparsePoint = 0x00200000;
        const int SharingViolation = 32;

        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        for (var attempt = 0; ; attempt++)
        {
            var handle = CreateFileW(full, ReadAttributes, ShareReadWrite, IntPtr.Zero, OpenExisting, BackupSemantics | OpenReparsePoint, IntPtr.Zero);
            if (!handle.IsInvalid)
            {
                return handle;
            }

            var error = Marshal.GetLastPInvokeError();
            handle.Dispose();

            // Another program may be holding the folder with the right to delete it for a moment.
            if (error != SharingViolation || attempt >= 9)
            {
                throw new IOException("The folder could not be opened.", new Win32Exception(error));
            }

            Thread.Sleep(200);
        }
    }

    /// <summary>The path the system reports for an open handle; see <see cref="CanonicalDirectory"/>.</summary>
    [SupportedOSPlatform("windows")]
    public static string PathOf(SafeFileHandle handle) => FinalPath(handle);

    public static FileStream OpenRead(string canonicalRoot, string relativePath)
    {
        var full = Resolve(canonicalRoot, relativePath);
        var stream = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 1, FileOptions.Asynchronous | FileOptions.SequentialScan);
        return Checked(stream, full);
    }

    /// <summary>Creates a file that must not exist yet. The folder must exist (<see cref="EnsureDirectory"/>).</summary>
    public static FileStream CreateNew(string canonicalRoot, string relativePath)
    {
        var full = Resolve(canonicalRoot, relativePath);
        var stream = new FileStream(full, FileMode.CreateNew, FileAccess.Write, FileShare.None, bufferSize: 1, FileOptions.Asynchronous | FileOptions.SequentialScan);

        // If the handle does not point below the root, nothing is written through it.
        return Checked(stream, full);
    }

    /// <summary>Creates the folder and its parents below the root, each checked for not being a link.</summary>
    public static void EnsureDirectory(string canonicalRoot, string relativeDirectory)
    {
        var segments = Split(relativeDirectory);
        var current = canonicalRoot;
        foreach (var segment in segments)
        {
            current = Path.Combine(current, segment);
            Directory.CreateDirectory(current);
            RequireRealDirectory(current);
        }
    }

    /// <summary>Renames a file inside the root; the target must not exist.</summary>
    public static void Move(string canonicalRoot, string fromRelativePath, string toRelativePath)
    {
        var from = Resolve(canonicalRoot, fromRelativePath);
        var to = Resolve(canonicalRoot, toRelativePath);
        File.Move(from, to, overwrite: false);
    }

    /// <summary>Returns false when there was nothing to delete.</summary>
    public static bool Delete(string canonicalRoot, string relativePath)
    {
        var full = Resolve(canonicalRoot, relativePath);
        if (!File.Exists(full))
        {
            return false;
        }

        // Deleting a link removes the link itself, never what it points to.
        File.Delete(full);
        return true;
    }

    /// <summary>The full path, after checking the form of the relative path and every folder on the way.</summary>
    internal static string Resolve(string canonicalRoot, string relativePath)
    {
        var segments = Split(relativePath);
        var current = canonicalRoot;
        for (var i = 0; i < segments.Length - 1; i++)
        {
            current = Path.Combine(current, segments[i]);
            if (Directory.Exists(current))
            {
                RequireRealDirectory(current);
            }
        }

        return Path.Combine(current, segments[^1]);
    }

    private static string[] Split(string relativePath)
    {
        ArgumentNullException.ThrowIfNull(relativePath);
        if (relativePath.Length is 0 or > MaxRelativeLength)
        {
            throw new UnsafePathException("The relative path is empty or too long.");
        }

        var segments = relativePath.Split('/');
        foreach (var segment in segments)
        {
            if (!IsPlainSegment(segment))
            {
                throw new UnsafePathException("The relative path has a segment that is not allowed.");
            }
        }

        return segments;
    }

    private static bool IsPlainSegment(string segment)
    {
        // No empty segment, no "." or "..", nothing ending in a dot or space (Windows drops those).
        if (segment.Length == 0 || segment[0] == '.' || segment[^1] == '.')
        {
            return false;
        }

        foreach (var c in segment)
        {
            if (!(char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_'))
            {
                return false;
            }
        }

        return true;
    }

    private static void RequireRealDirectory(string path)
    {
        if ((File.GetAttributes(path) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != FileAttributes.Directory)
        {
            throw new UnsafePathException("A folder below the data root is a link or not a folder.");
        }
    }

    /// <summary>Returns the stream only if its handle points exactly where the path says.</summary>
    private static FileStream Checked(FileStream stream, string expectedFullPath)
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                if (!string.Equals(FinalPath(stream.SafeFileHandle), expectedFullPath, StringComparison.OrdinalIgnoreCase))
                {
                    throw new UnsafePathException("The file is reached through a link.");
                }
            }
            else if ((File.GetAttributes(stream.SafeFileHandle) & FileAttributes.ReparsePoint) != 0
                     || new FileInfo(expectedFullPath).LinkTarget is not null)
            {
                throw new UnsafePathException("The file is a link.");
            }

            return stream;
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    [SupportedOSPlatform("windows")]
    private static SafeFileHandle OpenDirectoryHandle(string path)
    {
        const uint ShareAll = 0x1 | 0x2 | 0x4;
        const uint OpenExisting = 3;
        const uint BackupSemantics = 0x02000000;

        var handle = CreateFileW(path, 0, ShareAll, IntPtr.Zero, OpenExisting, BackupSemantics, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastPInvokeError();
            handle.Dispose();
            throw new IOException("The folder could not be opened.", new Win32Exception(error));
        }

        return handle;
    }

    /// <summary>The path the system reports for an open handle, in the same form <see cref="CanonicalDirectory"/> returns.</summary>
    [SupportedOSPlatform("windows")]
    private static string FinalPath(SafeFileHandle handle)
    {
        var buffer = new char[512];
        while (true)
        {
            var length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Length, 0);
            if (length == 0)
            {
                throw new IOException("The path of an open file could not be read.", new Win32Exception(Marshal.GetLastPInvokeError()));
            }

            if (length < buffer.Length)
            {
                return new string(buffer, 0, (int)length);
            }

            // The value is then the size needed, including the terminator.
            buffer = new char[length + 1];
        }
    }

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true, CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern SafeFileHandle CreateFileW(string fileName, uint desiredAccess, uint shareMode, IntPtr securityAttributes, uint creationDisposition, uint flagsAndAttributes, IntPtr templateFile);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true, CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle file, [Out] char[] filePath, uint filePathLength, uint flags);
}
