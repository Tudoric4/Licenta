using System.Buffers;
using System.Security.Cryptography;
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

    /// <summary>The working copy of an inspected image (docs/inspectie.md, "Fișiere pe disc").</summary>
    public static string Inspection(Guid storageKey, Guid imageKey) => $"projects/{storageKey:N}/inspections/{imageKey:N}.png";

    /// <summary>The defect map predicted for an inspected image; it exists only when the map has a marked pixel.</summary>
    public static string InspectionMask(Guid storageKey, Guid imageKey) => $"projects/{storageKey:N}/inspections/{imageKey:N}.mask.png";

    /// <summary>The four files of a trained model, with fixed names (docs/antrenare.md, "Fișierele unui model").</summary>
    public const string PatchcoreFile = "patchcore.safetensors";
    public const string SegformerFile = "segformer.safetensors";
    public const string UnetppFile = "unetpp.safetensors";
    public const string MetaFile = "meta.json";

    /// <summary>Largest size of one model file: 2 GiB (the same limit as the job and the database).</summary>
    public const long MaxModelFileBytes = 2L * 1024 * 1024 * 1024;

    public static IReadOnlyList<string> ModelFiles { get; } = [PatchcoreFile, SegformerFile, UnetppFile, MetaFile];

    /// <summary>The output folder of a training run, and the folder of the model it produces.</summary>
    public static string ModelFolder(Guid storageKey, Guid modelKey) => $"projects/{storageKey:N}/models/{modelKey:N}";

    /// <summary>The folder that holds the model folders of a project.</summary>
    public static string ModelsFolder(Guid storageKey) => $"projects/{storageKey:N}/models";

    /// <summary>
    /// How many model folders one listing returns. A project keeps at most five models; more
    /// folders than this are leftovers, and the next listing sees the rest.
    /// </summary>
    public const int MaxListedModelFolders = 1000;

    public static string ModelFile(Guid storageKey, Guid modelKey, string fileName) =>
        ModelFiles.Contains(fileName, StringComparer.Ordinal)
            ? ModelFolder(storageKey, modelKey) + "/" + fileName
            : throw new ArgumentOutOfRangeException(nameof(fileName), fileName, "Not a model file.");

    /// <summary>
    /// True for what may be found in a model folder and deleted with it: the four model files and
    /// the temporary files the ML server writes before renaming them, named
    /// <c>.{file name}.{16 hexadecimal digits}.partial</c> (ml/licenta_ml/training/artifacts.py).
    /// </summary>
    public static bool IsModelFolderEntry(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        if (ModelFiles.Contains(name, StringComparer.Ordinal))
        {
            return true;
        }

        const string Suffix = ".partial";
        const int TokenLength = 16;
        foreach (var file in ModelFiles)
        {
            // ".", the file name, ".", the token, the suffix.
            if (name.Length != 1 + file.Length + 1 + TokenLength + Suffix.Length
                || name[0] != '.'
                || string.CompareOrdinal(name, 1, file, 0, file.Length) != 0
                || name[1 + file.Length] != '.'
                || !name.EndsWith(Suffix, StringComparison.Ordinal))
            {
                continue;
            }

            var token = name.AsSpan(2 + file.Length, TokenLength);
            var hex = true;
            foreach (var c in token)
            {
                hex &= c is (>= '0' and <= '9') or (>= 'a' and <= 'f');
            }

            if (hex)
            {
                return true;
            }
        }

        return false;
    }

    public static string Extension(ImageFormat format) => format switch
    {
        ImageFormat.Jpeg => "jpg",
        ImageFormat.Png => "png",
        ImageFormat.Bmp => "bmp",
        ImageFormat.Webp => "webp",
        _ => throw new ArgumentOutOfRangeException(nameof(format), format, "Unknown image format."),
    };
}

/// <summary>SHA-256 (32 bytes) and size in bytes of a stored file.</summary>
internal sealed record FileDigest(byte[] Sha256, long Size);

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

    /// <summary>
    /// SHA-256 and size of a file, read in pieces (never whole in memory); refused when it is
    /// larger than <paramref name="maxBytes"/>. Long for large files: call it off the UI thread.
    /// </summary>
    Task<FileDigest> HashAsync(string relativePath, long maxBytes, CancellationToken cancellationToken);

    /// <summary>
    /// Deletes the folder of a model (or of a training run that produced none): the four model
    /// files and leftover temporary files, then the folder. Nothing else is touched: a folder that
    /// is a link is refused, and anything unexpected inside keeps the folder in place (a
    /// <see cref="StorageException"/> says so). Nothing to do when the folder does not exist.
    /// </summary>
    void DeleteModelFolder(Guid storageKey, Guid modelKey);

    /// <summary>
    /// The keys of the model folders a project has on disk: the real folders (never links) under
    /// its <c>models</c> folder whose name is a key. At most <see cref="ProjectPaths.MaxListedModelFolders"/>;
    /// empty when the project has no <c>models</c> folder.
    /// </summary>
    IReadOnlyList<Guid> ListModelFolders(Guid storageKey);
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

    public async Task<FileDigest> HashAsync(string relativePath, long maxBytes, CancellationToken cancellationToken)
    {
        const int ChunkSize = 1 << 20;
        try
        {
            var stream = SafeFile.OpenRead(Root(), relativePath);
            await using (stream.ConfigureAwait(false))
            {
                if (stream.Length > maxBytes)
                {
                    throw new StorageException("A stored file is larger than expected.");
                }

                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                var buffer = ArrayPool<byte>.Shared.Rent(ChunkSize);
                try
                {
                    long total = 0;
                    int read;
                    while ((read = await stream.ReadAsync(buffer.AsMemory(0, ChunkSize), cancellationToken).ConfigureAwait(false)) > 0)
                    {
                        // The file may grow while it is read: the limit holds for what was really read.
                        total += read;
                        if (total > maxBytes)
                        {
                            throw new StorageException("A stored file is larger than expected.");
                        }

                        hash.AppendData(buffer, 0, read);
                    }

                    return new FileDigest(hash.GetHashAndReset(), total);
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buffer);
                }
            }
        }
        catch (Exception ex) when (IsFileFailure(ex))
        {
            throw new StorageException("A stored file could not be read.", ex);
        }
    }

    public void DeleteModelFolder(Guid storageKey, Guid modelKey)
    {
        try
        {
            // Every folder above it is checked for being a real folder; the folder itself just below.
            var full = SafeFile.Resolve(Root(), ProjectPaths.ModelFolder(storageKey, modelKey));
            FileAttributes attributes;
            try
            {
                attributes = File.GetAttributes(full);
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                return;
            }

            if ((attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != FileAttributes.Directory)
            {
                throw new UnsafePathException("A model folder is a link or not a folder.");
            }

            foreach (var entry in Directory.EnumerateFileSystemEntries(full))
            {
                var name = Path.GetFileName(entry);
                if (!ProjectPaths.IsModelFolderEntry(name) || (File.GetAttributes(entry) & FileAttributes.Directory) != 0)
                {
                    // Not something the training writes: left alone, and so is the folder.
                    continue;
                }

                // A file link is deleted as a link, never what it points to.
                File.Delete(entry);
            }

            // Not recursive: fails while anything unexpected is left inside.
            Directory.Delete(full, recursive: false);
        }
        catch (Exception ex) when (IsFileFailure(ex))
        {
            throw new StorageException("A model folder could not be deleted.", ex);
        }
    }

    public IReadOnlyList<Guid> ListModelFolders(Guid storageKey)
    {
        try
        {
            var full = SafeFile.Resolve(Root(), ProjectPaths.ModelsFolder(storageKey));
            var keys = new List<Guid>();
            IEnumerable<string> entries;
            try
            {
                if ((File.GetAttributes(full) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != FileAttributes.Directory)
                {
                    throw new UnsafePathException("The models folder is a link or not a folder.");
                }

                entries = Directory.EnumerateDirectories(full);
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                return keys;
            }

            foreach (var entry in entries)
            {
                var name = Path.GetFileName(entry);
                if (name.Length == 32
                    && Guid.TryParseExact(name, "N", out var key)
                    && string.Equals(key.ToString("N"), name, StringComparison.Ordinal)
                    && (File.GetAttributes(entry) & FileAttributes.ReparsePoint) == 0)
                {
                    keys.Add(key);
                    if (keys.Count == ProjectPaths.MaxListedModelFolders)
                    {
                        break;
                    }
                }
            }

            return keys;
        }
        catch (Exception ex) when (IsFileFailure(ex))
        {
            throw new StorageException("The model folders could not be listed.", ex);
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
