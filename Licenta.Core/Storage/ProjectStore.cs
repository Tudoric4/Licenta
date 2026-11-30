using Licenta.Core.Dataset;

namespace Licenta.Core.Storage;

/// <summary>A file below the data root could not be read, written or deleted. Safe to log; never shown to the user.</summary>
public sealed class StorageException : Exception
{
    public StorageException(string message)
        : base(message)
    {
    }

    public StorageException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    public StorageException()
    {
    }
}

/// <summary>
/// Where the files of a project are, relative to the data root (docs/dataset.md). Paths are
/// built only from GUIDs and fixed names, so they cannot leave the project folder whatever the
/// database returns.
/// </summary>
internal static class ProjectPaths
{
    public static string Original(Guid storageKey, Guid fileKey, ImageFormat format) =>
        $"projects/{storageKey:N}/original/{fileKey:N}.{Extension(format)}";

    public static string Work(Guid storageKey, Guid fileKey) => $"projects/{storageKey:N}/work/{fileKey:N}.png";

    public static string Mask(Guid storageKey, Guid maskKey) => $"projects/{storageKey:N}/masks/{maskKey:N}.png";

    public static string Extension(ImageFormat format) => format switch
    {
        ImageFormat.Jpeg => "jpg",
        ImageFormat.Png => "png",
        ImageFormat.Bmp => "bmp",
        ImageFormat.Webp => "webp",
        _ => throw new ArgumentOutOfRangeException(nameof(format), format, "Unknown image format."),
    };
}

/// <summary>
/// Reads and writes whole files below the data root. Every failure is a
/// <see cref="StorageException"/>, except cancellation.
/// </summary>
internal interface IProjectStore
{
    /// <summary>The whole file; refused when it is larger than <paramref name="maxBytes"/>.</summary>
    Task<byte[]> ReadAsync(string relativePath, long maxBytes, CancellationToken cancellationToken);

    /// <summary>
    /// Writes a file that does not exist yet. The content appears under its name only when it is
    /// complete (it is written under a temporary name first).
    /// </summary>
    Task WriteNewAsync(string relativePath, ReadOnlyMemory<byte> content, CancellationToken cancellationToken);

    /// <summary>Deletes the file if it exists.</summary>
    void Delete(string relativePath);
}

internal sealed class ProjectStore : IProjectStore
{
    private readonly IDataRootGuard _root;

    public ProjectStore(IDataRootGuard root)
    {
        _root = root ?? throw new ArgumentNullException(nameof(root));
    }

    public async Task<byte[]> ReadAsync(string relativePath, long maxBytes, CancellationToken cancellationToken)
    {
        try
        {
            var stream = SafeFile.OpenRead(Root(), relativePath);
            await using (stream.ConfigureAwait(false))
            {
                var length = stream.Length;
                if (length > maxBytes)
                {
                    throw new StorageException("A stored file is larger than expected.");
                }

                var content = new byte[length];
                await stream.ReadExactlyAsync(content, cancellationToken).ConfigureAwait(false);
                return content;
            }
        }
        catch (Exception ex) when (IsFileFailure(ex))
        {
            throw new StorageException("A stored file could not be read.", ex);
        }
    }

    public async Task WriteNewAsync(string relativePath, ReadOnlyMemory<byte> content, CancellationToken cancellationToken)
    {
        string? temporary = null;
        try
        {
            var root = Root();
            var separator = relativePath.LastIndexOf('/');
            if (separator > 0)
            {
                SafeFile.EnsureDirectory(root, relativePath[..separator]);
            }

            var name = $"{relativePath}.{Guid.NewGuid():N}.tmp";
            var stream = SafeFile.CreateNew(root, name);
            temporary = name;
            await using (stream.ConfigureAwait(false))
            {
                await stream.WriteAsync(content, cancellationToken).ConfigureAwait(false);

                // On disk before it gets its name: after a power loss the name must not point at
                // an empty or half-written file.
                stream.Flush(flushToDisk: true);
            }

            SafeFile.Move(root, name, relativePath);
            temporary = null;
        }
        catch (Exception ex) when (IsFileFailure(ex))
        {
            throw new StorageException("A file could not be stored.", ex);
        }
        finally
        {
            if (temporary is not null)
            {
                TryDelete(temporary);
            }
        }
    }

    public void Delete(string relativePath)
    {
        try
        {
            SafeFile.Delete(Root(), relativePath);
        }
        catch (Exception ex) when (IsFileFailure(ex))
        {
            throw new StorageException("A stored file could not be deleted.", ex);
        }
    }

    private static bool IsFileFailure(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or NotSupportedException;

    private string Root()
    {
        try
        {
            return _root.EnsureReady();
        }
        catch (DataRootException ex)
        {
            throw new StorageException("The data root is not usable.", ex);
        }
    }

    private void TryDelete(string relativePath)
    {
        try
        {
            SafeFile.Delete(Root(), relativePath);
        }
        catch (Exception ex) when (IsFileFailure(ex) || ex is StorageException)
        {
            // A leftover temporary file is harmless: nothing refers to it.
        }
    }
}
