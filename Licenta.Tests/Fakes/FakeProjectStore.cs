using Licenta.Core.Storage;

namespace Licenta.Tests.Fakes;

/// <summary>In-memory <see cref="IProjectStore"/>: records the order of writes and deletes and can be told to fail.</summary>
internal sealed class FakeProjectStore : IProjectStore
{
    public FakeProjectStore(List<string>? journal = null) => Journal = journal ?? [];

    public List<string> Journal { get; }

    public Dictionary<string, byte[]> Files { get; } = new(StringComparer.Ordinal);

    /// <summary>Every WriteNewAsync fails once this many writes succeeded (null: never).</summary>
    public int? FailWritesAfter { get; set; }

    public bool FailReads { get; set; }

    /// <summary>Reads of these paths fail as a locked file would.</summary>
    public HashSet<string>? FailReadsOf { get; set; }

    public bool FailDeletes { get; set; }

    public int Writes { get; private set; }

    public List<string> Deleted { get; } = [];

    /// <summary>The managed thread of each WriteNewAsync call, in order.</summary>
    public List<int> WriteThreads { get; } = [];

    public Task<byte[]> ReadAsync(string relativePath, long maxBytes, CancellationToken cancellationToken)
    {
        Journal.Add("read:" + relativePath);
        // As the real store: a missing file and a disk failure carry the I/O exception, a file
        // over the limit does not.
        if (FailReads || (FailReadsOf?.Contains(relativePath) ?? false))
        {
            return Task.FromException<byte[]>(new StorageException("read failed", new IOException("locked")));
        }

        if (!Files.TryGetValue(relativePath, out var content))
        {
            return Task.FromException<byte[]>(new StorageException("read failed", new FileNotFoundException("missing")));
        }

        if (content.Length > maxBytes)
        {
            return Task.FromException<byte[]>(new StorageException("too large"));
        }

        return Task.FromResult(content);
    }

    public Task WriteNewAsync(string relativePath, ReadOnlyMemory<byte> content, CancellationToken cancellationToken)
    {
        Journal.Add("write:" + relativePath);
        WriteThreads.Add(Environment.CurrentManagedThreadId);
        if ((FailWritesAfter is { } limit && Writes >= limit) || Files.ContainsKey(relativePath))
        {
            return Task.FromException(new StorageException("write failed"));
        }

        Writes++;
        Files[relativePath] = content.ToArray();
        return Task.CompletedTask;
    }

    public void Delete(string relativePath)
    {
        Journal.Add("delete:" + relativePath);
        if (FailDeletes)
        {
            throw new StorageException("delete failed");
        }

        Files.Remove(relativePath);
        Deleted.Add(relativePath);
    }

    /// <summary>The model folders deleted, as (storage key, model key).</summary>
    public List<(Guid Storage, Guid Model)> DeletedModelFolders { get; } = [];

    public bool FailFolderDeletes { get; set; }

    public bool FailHashes { get; set; }

    public Task<FileDigest> HashAsync(string relativePath, long maxBytes, CancellationToken cancellationToken)
    {
        Journal.Add("hash:" + relativePath);
        cancellationToken.ThrowIfCancellationRequested();
        if (FailHashes || !Files.TryGetValue(relativePath, out var content) || content.Length > maxBytes)
        {
            return Task.FromException<FileDigest>(new StorageException("hash failed"));
        }

        return Task.FromResult(new FileDigest(System.Security.Cryptography.SHA256.HashData(content), content.Length));
    }

    public void DeleteModelFolder(Guid storageKey, Guid modelKey)
    {
        Journal.Add("delete-model:" + modelKey.ToString("N"));
        if (FailFolderDeletes)
        {
            throw new StorageException("delete failed");
        }

        DeletedModelFolders.Add((storageKey, modelKey));
        ModelFoldersOnDisk.Remove(modelKey);
    }

    /// <summary>The model folders a listing finds (whatever the project).</summary>
    public List<Guid> ModelFoldersOnDisk { get; } = [];

    public bool FailFolderListing { get; set; }

    /// <summary>Folders that appear only when the listing is made (their keys are not known before).</summary>
    public Func<IEnumerable<Guid>>? FoldersFoundAtListing { get; set; }

    public IReadOnlyList<Guid> ListModelFolders(Guid storageKey)
    {
        if (FailFolderListing)
        {
            throw new StorageException("listing failed");
        }

        if (FoldersFoundAtListing is { } more)
        {
            ModelFoldersOnDisk.AddRange(more());
        }

        return [.. ModelFoldersOnDisk];
    }
}
