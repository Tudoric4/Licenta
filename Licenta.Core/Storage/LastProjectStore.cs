using System.Globalization;
using System.Text;
using Licenta.Core.Logging;
using Microsoft.Extensions.Logging;

namespace Licenta.Core.Storage;

/// <summary>
/// The project a user last worked with on this computer, so that the pages open with it after
/// a restart (a request of the user, 2026-12-14). Only an id: whether the user may still open
/// the project is decided again by the database when the page asks for it.
/// </summary>
public interface ILastProjectStore
{
    /// <summary>The project stored for the user, or null. Never throws for a missing or damaged file.</summary>
    Task<int?> LoadAsync(int userId, CancellationToken cancellationToken = default);

    /// <summary>Stores the project for the user in the background; a failure is only logged.</summary>
    void Save(int userId, int projectId);
}

/// <summary>One small text file per user below the data root: <c>station/last-project-{userId}.txt</c>, the id in digits.</summary>
internal sealed class LastProjectStore : ILastProjectStore, IDisposable
{
    /// <summary>More than the digits of any int; a larger file is not ours.</summary>
    internal const int MaxFileBytes = 16;

    private readonly IProjectStore _files;
    private readonly ILogger<LastProjectStore> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>The newest choice of each user that is not written yet.</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<int, int> _pending = new();

    public LastProjectStore(IProjectStore files, ILogger<LastProjectStore> logger)
    {
        _files = files ?? throw new ArgumentNullException(nameof(files));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    internal static string PathFor(int userId) =>
        string.Create(CultureInfo.InvariantCulture, $"station/last-project-{userId}.txt");

    public async Task<int?> LoadAsync(int userId, CancellationToken cancellationToken = default)
    {
        if (userId <= 0)
        {
            return null;
        }

        // A choice not written yet is the newest one.
        if (_pending.TryGetValue(userId, out var waiting))
        {
            return waiting;
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // Off the caller's (UI) thread: the file is read below.
            await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
            if (_pending.TryGetValue(userId, out waiting))
            {
                return waiting;
            }

            var content = await _files.ReadAsync(PathFor(userId), MaxFileBytes, cancellationToken).ConfigureAwait(false);
            var text = Encoding.ASCII.GetString(content);
            return int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0 ? id : null;
        }
        catch (StorageException ex) when (ex.InnerException is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
        catch (Exception ex) when (ex is StorageException or DataRootException)
        {
            _logger.LastProjectFailed("read", ex);
            return null;
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Save(int userId, int projectId)
    {
        if (userId <= 0 || projectId <= 0)
        {
            return;
        }

        _pending[userId] = projectId;
        _ = Task.Run(() => FlushAsync(userId));
    }

    public void Dispose() => _gate.Dispose();

    /// <summary>Stores the project for the user now (tests); the same path as <see cref="Save"/>.</summary>
    internal Task SaveAsync(int userId, int projectId)
    {
        if (userId <= 0 || projectId <= 0)
        {
            return Task.CompletedTask;
        }

        _pending[userId] = projectId;
        return FlushAsync(userId);
    }

    /// <summary>
    /// Writes the newest value asked for the user, if one is still waiting. The value is taken
    /// under the gate, so whichever write runs last writes the last choice.
    /// </summary>
    private async Task FlushAsync(int userId)
    {
        try
        {
            await _gate.WaitAsync().ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            // The application is closing: the choice is not kept.
            return;
        }

        try
        {
            if (!_pending.TryRemove(userId, out var projectId))
            {
                return;
            }

            var path = PathFor(userId);
            var content = Encoding.ASCII.GetBytes(projectId.ToString(CultureInfo.InvariantCulture));
            _files.Delete(path);
            await _files.WriteNewAsync(path, content, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is StorageException or DataRootException)
        {
            _logger.LastProjectFailed("stored", ex);
        }
        finally
        {
            try
            {
                _gate.Release();
            }
            catch (ObjectDisposedException)
            {
                // Disposed while writing, at shutdown.
            }
        }
    }
}
