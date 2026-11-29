namespace Licenta.Core.Auth;

public enum LoginStatus
{
    Success,
    InvalidCredentials,

    /// <summary>Too many attempts for this username; see <see cref="LoginResult.RetryAfter"/>.</summary>
    Throttled,
}

/// <param name="User">Set only when <paramref name="Status"/> is <see cref="LoginStatus.Success"/>.</param>
/// <param name="RetryAfter">Set when the username is throttled, or when this failure started a pause.</param>
public sealed record LoginResult(LoginStatus Status, AuthenticatedUser? User, TimeSpan? RetryAfter);

public enum CreateUserStatus
{
    Created,
    InvalidUsername,
    InvalidPassword,
    UsernameTaken,

    /// <summary>The caller is not signed in as an Admin.</summary>
    NotAuthorized,

    /// <summary>First-admin creation was attempted but users already exist.</summary>
    AlreadyInitialized,
}

/// <summary>Outcome of <see cref="IAuthService.CheckSessionAsync"/>.</summary>
public enum SessionCheck
{
    Valid,

    /// <summary>
    /// The server no longer accepts the session (expired, revoked, account disabled or changed).
    /// The local session has been cleared.
    /// </summary>
    Ended,

    NotSignedIn,
}

public enum ChangePasswordStatus
{
    Changed,
    InvalidCurrentPassword,
    InvalidNewPassword,
    NotAuthorized,

    /// <summary>
    /// The account is paused after too many failed attempts (login or current password); the
    /// change was not checked. Try again later.
    /// </summary>
    Throttled,
}
