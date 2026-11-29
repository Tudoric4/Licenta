using Licenta.Core.Auth;

namespace Licenta.Core.Users;

/// <summary>An account as shown to an administrator. Times are UTC.</summary>
/// <param name="PausedFor">Time left of the login pause after failed attempts; null when not paused.</param>
public sealed record UserSummary(
    int UserId,
    string Username,
    Role Role,
    bool IsActive,
    DateTime CreatedAtUtc,
    DateTime? LastLoginAtUtc,
    TimeSpan? PausedFor);

/// <param name="Authorized">False when the caller is not signed in as an Admin; <paramref name="Users"/> is then empty.</param>
public sealed record UserListResult(bool Authorized, IReadOnlyList<UserSummary> Users);

public enum UserAdminStatus
{
    Done,

    /// <summary>The caller is not signed in as an Admin, or the session has ended.</summary>
    NotAuthorized,

    NotFound,

    /// <summary>The operation is not allowed on the caller's own account.</summary>
    OwnAccount,

    /// <summary>Password reset only: the new password does not pass <see cref="PasswordRules"/>.</summary>
    InvalidPassword,
}

/// <summary>
/// Account administration for the Users page. Every operation is authorized by the database
/// from the session; the local role check only gives a fast answer. Creating an account is
/// <see cref="IAuthService.CreateUserAsync"/>. Infrastructure failures throw
/// <see cref="Data.DataAccessException"/>.
/// </summary>
public interface IUserAdminService
{
    Task<UserListResult> ListAsync(CancellationToken cancellationToken = default);

    /// <summary>Disables or enables an account. Disabling ends that user's sessions.</summary>
    Task<UserAdminStatus> SetActiveAsync(int userId, bool isActive, CancellationToken cancellationToken = default);

    /// <summary>
    /// Sets a new password for another user and ends that user's sessions.
    /// <paramref name="username"/> is the account's name, needed for the "password differs from
    /// the username" rule.
    /// </summary>
    Task<UserAdminStatus> ResetPasswordAsync(int userId, string username, string newPassword, CancellationToken cancellationToken = default);

    /// <summary>Ends the login pause of another account after failed attempts.</summary>
    Task<UserAdminStatus> UnlockAsync(int userId, CancellationToken cancellationToken = default);
}
