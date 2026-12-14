using Licenta.Core.Auth;

namespace Licenta.Core.Data;

// Status values returned by the stored procedures. The numbers are the contract in docs/auth.md.

internal enum BeginLoginStatus : byte
{
    Continue = 0,
    Throttled = 1,
    InvalidInput = 2,
}

internal enum CompleteLoginStatus : byte
{
    Succeeded = 0,
    Failed = 1,
}

internal enum CreateFirstAdminDbStatus : byte
{
    Created = 0,
    UsersExist = 1,
    InvalidInput = 2,
}

internal enum CreateUserDbStatus : byte
{
    Created = 0,
    Unauthorized = 1,
    UsernameExists = 2,
    InvalidInput = 3,
}

internal enum SetOwnPasswordDbStatus : byte
{
    Changed = 0,
    Unauthorized = 1,
    WrongCurrentPassword = 2,
    InvalidInput = 3,
    Paused = 4,
}

/// <summary>Result of <c>app.usp_App_GetState</c>. The work factor is already checked to be within the allowed cost range.</summary>
internal sealed record AppStateRecord(int SchemaVersion, bool HasUsers, int BcryptWorkFactor);

/// <summary>Result of <c>app.usp_Auth_Begin</c>. AttemptId and Salt are set only for <see cref="BeginLoginStatus.Continue"/>; the salt's cost is already checked.</summary>
internal sealed record BeginLoginRecord(BeginLoginStatus Status, Guid? AttemptId, string? Salt, int? RetryAfterSeconds);

/// <summary>
/// Result of <c>app.usp_Auth_Complete</c>. SessionToken and User are set only for
/// <see cref="CompleteLoginStatus.Succeeded"/>. The receiver owns the token array and must zero it.
/// </summary>
internal sealed record CompleteLoginRecord(
    CompleteLoginStatus Status,
    byte[]? SessionToken,
    AuthenticatedUser? User,
    bool NeedsRehash,
    int? RetryAfterSeconds);

/// <summary>Result of <c>app.usp_Users_SetOwnPassword</c>. RetryAfterSeconds is set for Paused, and for WrongCurrentPassword when that failure started a pause.</summary>
internal sealed record SetOwnPasswordRecord(SetOwnPasswordDbStatus Status, int? RetryAfterSeconds);

/// <summary>A valid session, from <c>app.usp_Session_Get</c>.</summary>
internal sealed record SessionRecord(AuthenticatedUser User, string PasswordSalt);

/// <summary>
/// The stored procedures in schema <c>app</c>, one method each. Infrastructure failures and
/// results that do not match the contract throw <see cref="DataAccessException"/>; cancellation
/// throws <see cref="OperationCanceledException"/>.
/// </summary>
internal interface IAuthRepository
{
    Task<AppStateRecord> GetAppStateAsync(CancellationToken cancellationToken);

    Task<BeginLoginRecord> BeginLoginAsync(string username, CancellationToken cancellationToken);

    Task<CompleteLoginRecord> CompleteLoginAsync(Guid attemptId, string proof, string? machine, CancellationToken cancellationToken);

    Task LogoutAsync(byte[] sessionToken, CancellationToken cancellationToken);

    /// <summary>Returns null when the session is not valid.</summary>
    Task<SessionRecord?> GetSessionAsync(byte[] sessionToken, CancellationToken cancellationToken);

    Task<CreateFirstAdminDbStatus> CreateFirstAdminAsync(string username, string salt, string proof, string? machine, CancellationToken cancellationToken);

    Task<CreateUserDbStatus> CreateUserAsync(byte[] sessionToken, string username, Role role, string salt, string proof, CancellationToken cancellationToken);

    Task<SetOwnPasswordRecord> SetOwnPasswordAsync(byte[] sessionToken, string currentProof, string newSalt, string newProof, CancellationToken cancellationToken);
}

/// <summary>A session opened from a remembered login. The receiver owns the token array and must zero it.</summary>
internal sealed record ResumedSessionRecord(byte[] SessionToken, AuthenticatedUser User);

/// <summary>
/// The procedures of migration 012: a login kept on this computer (docs/auth.md). Failures as in
/// <see cref="IAuthRepository"/>.
/// </summary>
internal interface IRememberedLoginRepository
{
    /// <summary>A new remembered login for the account of the session; null when the session is not valid.</summary>
    Task<byte[]?> CreateRememberedLoginAsync(byte[] sessionToken, CancellationToken cancellationToken);

    /// <summary>A new session from a remembered login; null when the token is not (or no longer) valid.</summary>
    Task<ResumedSessionRecord?> ResumeRememberedLoginAsync(byte[] rememberToken, string? machine, CancellationToken cancellationToken);

    /// <summary>Removes the remembered login of the token, if there is one.</summary>
    Task ForgetRememberedLoginAsync(byte[] rememberToken, CancellationToken cancellationToken);
}
