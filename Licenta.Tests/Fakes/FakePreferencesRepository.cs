using Licenta.Core.Data;
using Licenta.Core.Ui;

namespace Licenta.Tests.Fakes;

/// <summary>In-memory <see cref="IPreferencesRepository"/> with scripted answers and recorded calls.</summary>
internal sealed class FakePreferencesRepository : IPreferencesRepository
{
    /// <summary>Null means "session not valid".</summary>
    public PreferencesRecord? GetResult { get; set; } = new PreferencesRecord(null);

    public SetPreferencesDbStatus SetStatus { get; set; } = SetPreferencesDbStatus.Saved;

    public Exception? Exception { get; set; }

    public List<string> Calls { get; } = [];

    /// <summary>The token arrays exactly as received (not copies), so a test can check they were zeroed afterwards.</summary>
    public List<byte[]> ReceivedTokens { get; } = [];

    public List<UserPreferences> Saved { get; } = [];

    public Task<PreferencesRecord?> GetPreferencesAsync(byte[] sessionToken, CancellationToken cancellationToken)
    {
        Calls.Add(nameof(GetPreferencesAsync));
        ReceivedTokens.Add(sessionToken);
        return Exception is null ? Task.FromResult(GetResult) : Task.FromException<PreferencesRecord?>(Exception);
    }

    public Task<SetPreferencesDbStatus> SetPreferencesAsync(byte[] sessionToken, UserPreferences preferences, CancellationToken cancellationToken)
    {
        Calls.Add(nameof(SetPreferencesAsync));
        ReceivedTokens.Add(sessionToken);
        Saved.Add(preferences);
        return Exception is null ? Task.FromResult(SetStatus) : Task.FromException<SetPreferencesDbStatus>(Exception);
    }
}
