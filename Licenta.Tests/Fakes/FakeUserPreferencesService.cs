using Licenta.Core.Ui;

namespace Licenta.Tests.Fakes;

/// <summary>Scripted <see cref="IUserPreferencesService"/>.</summary>
internal sealed class FakeUserPreferencesService : IUserPreferencesService
{
    public UserPreferences? Stored { get; set; }

    public bool SaveResult { get; set; } = true;

    public Exception? LoadException { get; set; }

    public Exception? SaveException { get; set; }

    /// <summary>When set, <see cref="SaveAsync"/> waits for it before returning (the call is already recorded).</summary>
    public TaskCompletionSource? SaveGate { get; set; }

    /// <summary>Runs inside <see cref="LoadAsync"/>, for example to close the screen while the call is in flight.</summary>
    public Action? OnLoad { get; set; }

    public int LoadCount { get; private set; }

    /// <summary>Every saved choice in the order the calls arrived.</summary>
    public List<UserPreferences> Saved { get; } = [];

    public Task<UserPreferences?> LoadAsync(CancellationToken cancellationToken = default)
    {
        LoadCount++;
        OnLoad?.Invoke();
        return LoadException is null ? Task.FromResult(Stored) : Task.FromException<UserPreferences?>(LoadException);
    }

    public async Task<bool> SaveAsync(UserPreferences preferences, CancellationToken cancellationToken = default)
    {
        Saved.Add(preferences);
        if (SaveGate is { } gate)
        {
            await gate.Task;
        }

        if (SaveException is not null)
        {
            throw SaveException;
        }

        if (SaveResult)
        {
            Stored = preferences;
        }

        return SaveResult;
    }
}
