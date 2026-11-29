namespace Licenta.Core.Ui;

/// <summary>
/// Language and theme of the signed-in user, stored in the database. Infrastructure failures
/// throw <see cref="Data.DataAccessException"/>.
/// </summary>
public interface IUserPreferencesService
{
    /// <summary>Returns null when the user has saved nothing yet or is not signed in.</summary>
    Task<UserPreferences?> LoadAsync(CancellationToken cancellationToken = default);

    /// <summary>Returns false when the session is no longer valid.</summary>
    Task<bool> SaveAsync(UserPreferences preferences, CancellationToken cancellationToken = default);
}
