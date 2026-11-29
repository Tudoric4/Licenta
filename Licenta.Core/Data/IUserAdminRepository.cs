using Licenta.Core.Auth;
using Licenta.Core.Ui;

namespace Licenta.Core.Data;

// Status values returned by the stored procedures of migration 002. The numbers are the
// contract in docs/auth.md.

internal enum ListUsersDbStatus : byte
{
    Ok = 0,
    Unauthorized = 1,
}

internal enum SetUserActiveDbStatus : byte
{
    Done = 0,
    Unauthorized = 1,
    NotFound = 2,
    OwnAccount = 3,
    InvalidInput = 4,
}

internal enum ResetPasswordDbStatus : byte
{
    Done = 0,
    Unauthorized = 1,
    NotFound = 2,
    OwnAccount = 3,
    InvalidInput = 4,
}

internal enum UnlockUserDbStatus : byte
{
    Done = 0,
    Unauthorized = 1,
    NotFound = 2,
    OwnAccount = 3,
}

internal enum SetPreferencesDbStatus : byte
{
    Saved = 0,
    Unauthorized = 1,
    InvalidInput = 2,
}

/// <summary>One row of <c>app.usp_Users_List</c>. Times are UTC.</summary>
internal sealed record UserRow(
    int UserId,
    string Username,
    Role Role,
    bool IsActive,
    DateTime CreatedAtUtc,
    DateTime? LastLoginAtUtc,
    int? PausedSeconds);

/// <summary>Result of <c>app.usp_Users_List</c>. Users is empty unless Status is <see cref="ListUsersDbStatus.Ok"/>.</summary>
internal sealed record UserListRecord(ListUsersDbStatus Status, IReadOnlyList<UserRow> Users);

/// <summary>
/// Result of <c>app.usp_Preferences_Get</c> for a valid session. Preferences is null when the
/// user has not saved any.
/// </summary>
internal sealed record PreferencesRecord(UserPreferences? Preferences);

/// <summary>
/// The user administration procedures of schema <c>app</c> (docs/auth.md), one method each.
/// Same failure contract as <see cref="IAuthRepository"/>.
/// </summary>
internal interface IUserAdminRepository
{
    Task<UserListRecord> ListUsersAsync(byte[] sessionToken, CancellationToken cancellationToken);

    Task<SetUserActiveDbStatus> SetUserActiveAsync(byte[] sessionToken, int userId, bool isActive, CancellationToken cancellationToken);

    Task<ResetPasswordDbStatus> ResetPasswordAsync(byte[] sessionToken, int userId, string salt, string proof, CancellationToken cancellationToken);

    Task<UnlockUserDbStatus> UnlockUserAsync(byte[] sessionToken, int userId, CancellationToken cancellationToken);
}

/// <summary>The preference procedures of schema <c>app</c> (docs/auth.md).</summary>
internal interface IPreferencesRepository
{
    /// <summary>Returns null when the session is not valid.</summary>
    Task<PreferencesRecord?> GetPreferencesAsync(byte[] sessionToken, CancellationToken cancellationToken);

    Task<SetPreferencesDbStatus> SetPreferencesAsync(byte[] sessionToken, UserPreferences preferences, CancellationToken cancellationToken);
}
