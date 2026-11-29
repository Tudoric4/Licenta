namespace Licenta.Core.Auth;

/// <summary>
/// Authentication and account operations. The contract with the database is in docs/auth.md.
/// Outcomes that depend on user input are returned as status values; only infrastructure
/// failures (database unreachable, unexpected SQL errors) throw
/// <see cref="Data.DataAccessException"/>.
/// </summary>
public interface IAuthService
{
    /// <summary>Signs in and, on success, makes the user current in <see cref="ISessionContext"/>.</summary>
    Task<LoginResult> LoginAsync(string username, string password, CancellationToken cancellationToken = default);

    /// <summary>Ends the current session on the server and clears <see cref="ISessionContext"/>. Safe to call when signed out.</summary>
    Task LogoutAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Asks the server whether the current session is still valid and keeps it alive. When it
    /// is not, the local session is cleared (<see cref="ISessionContext.Changed"/> is raised).
    /// </summary>
    Task<SessionCheck> CheckSessionAsync(CancellationToken cancellationToken = default);

    /// <summary>Creates the first administrator. Succeeds only while no user exists.</summary>
    Task<CreateUserStatus> CreateFirstAdminAsync(string username, string password, CancellationToken cancellationToken = default);

    /// <summary>Creates a user. Requires the current session to belong to an Admin.</summary>
    Task<CreateUserStatus> CreateUserAsync(string username, string password, Role role, CancellationToken cancellationToken = default);

    /// <summary>Changes the password of the signed-in user. Requires the current password.</summary>
    Task<ChangePasswordStatus> ChangeOwnPasswordAsync(string currentPassword, string newPassword, CancellationToken cancellationToken = default);
}
