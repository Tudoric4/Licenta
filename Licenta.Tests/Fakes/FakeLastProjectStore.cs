using Licenta.Core.Storage;

namespace Licenta.Tests.Fakes;

/// <summary>In-memory <see cref="ILastProjectStore"/>.</summary>
internal sealed class FakeLastProjectStore : ILastProjectStore
{
    public Dictionary<int, int> Projects { get; } = [];

    public List<(int UserId, int ProjectId)> Saves { get; } = [];

    public int Loads { get; private set; }

    /// <summary>When set, loads wait for it.</summary>
    public TaskCompletionSource? LoadGate { get; set; }

    public async Task<int?> LoadAsync(int userId, CancellationToken cancellationToken = default)
    {
        Loads++;
        if (LoadGate is { } gate)
        {
            await gate.Task.WaitAsync(cancellationToken);
        }

        return Projects.TryGetValue(userId, out var id) ? id : null;
    }

    public void Save(int userId, int projectId)
    {
        Saves.Add((userId, projectId));
        Projects[userId] = projectId;
    }
}
