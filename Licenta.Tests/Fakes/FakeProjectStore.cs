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

    public bool FailDeletes { get; set; }

    public int Writes { get; private set; }

    public List<string> Deleted { get; } = [];

    public Task<byte[]> ReadAsync(string relativePath, long maxBytes, CancellationToken cancellationToken)
    {
        Journal.Add("read:" + relativePath);
        if (FailReads || !Files.TryGetValue(relativePath, out var content) || content.Length > maxBytes)
        {
            return Task.FromException<byte[]>(new StorageException("read failed"));
        }

        return Task.FromResult(content);
    }

    public Task WriteNewAsync(string relativePath, ReadOnlyMemory<byte> content, CancellationToken cancellationToken)
    {
        Journal.Add("write:" + relativePath);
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
}
