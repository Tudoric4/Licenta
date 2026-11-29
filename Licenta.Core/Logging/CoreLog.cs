using Licenta.Core.Auth;
using Microsoft.Extensions.Logging;

namespace Licenta.Core.Logging;

/// <summary>
/// Source-generated log messages. Never pass passwords, salts, proofs, hashes or tokens here.
/// Usernames are logged only after they passed <see cref="UsernameRules"/>, so they contain
/// only <c>A-Z a-z 0-9 . _ -</c> (no line breaks or markup).
/// </summary>
internal static partial class CoreLog
{
    [LoggerMessage(EventId = 1001, Level = LogLevel.Information, Message = "Login succeeded for {Username} (user {UserId}, role {Role}).")]
    public static partial void LoginSucceeded(this ILogger logger, string username, int userId, Role role);

    [LoggerMessage(EventId = 1002, Level = LogLevel.Warning, Message = "Login failed for {Username}.")]
    public static partial void LoginFailed(this ILogger logger, string username);

    [LoggerMessage(EventId = 1003, Level = LogLevel.Warning, Message = "Login throttled for {Username}; retry after {RetryAfterSeconds} s.")]
    public static partial void LoginThrottled(this ILogger logger, string username, int? retryAfterSeconds);

    // The typed value is deliberately not logged: a username that breaks the rules is often a
    // password typed into the wrong field.
    [LoggerMessage(EventId = 1004, Level = LogLevel.Warning, Message = "Login rejected locally: the username does not have a valid format.")]
    public static partial void LoginRejectedLocally(this ILogger logger);

    [LoggerMessage(EventId = 1005, Level = LogLevel.Information, Message = "Password of user {UserId} re-hashed with work factor {WorkFactor}.")]
    public static partial void RehashSucceeded(this ILogger logger, int userId, int workFactor);

    [LoggerMessage(EventId = 1006, Level = LogLevel.Warning, Message = "Re-hash of the password of user {UserId} was not applied (status {Status}).")]
    public static partial void RehashRejected(this ILogger logger, int userId, string status);

    [LoggerMessage(EventId = 1007, Level = LogLevel.Warning, Message = "Re-hash of the password of user {UserId} failed; the login is not affected.")]
    public static partial void RehashFailed(this ILogger logger, int userId, Exception exception);

    [LoggerMessage(EventId = 1010, Level = LogLevel.Information, Message = "User {UserId} signed out.")]
    public static partial void LoggedOut(this ILogger logger, int userId);

    [LoggerMessage(EventId = 1011, Level = LogLevel.Warning, Message = "The server could not be told about the end of a session; the token was discarded locally.")]
    public static partial void LogoutServerCallFailed(this ILogger logger, Exception exception);

    [LoggerMessage(EventId = 1020, Level = LogLevel.Information, Message = "First administrator {Username} created.")]
    public static partial void FirstAdminCreated(this ILogger logger, string username);

    [LoggerMessage(EventId = 1021, Level = LogLevel.Warning, Message = "First administrator not created: users already exist.")]
    public static partial void FirstAdminAlreadyInitialized(this ILogger logger);

    [LoggerMessage(EventId = 1022, Level = LogLevel.Information, Message = "User {Username} created with role {Role} by user {ActorUserId}.")]
    public static partial void UserCreated(this ILogger logger, string username, Role role, int actorUserId);

    [LoggerMessage(EventId = 1023, Level = LogLevel.Warning, Message = "User creation refused: the caller is not an administrator (user {ActorUserId}).")]
    public static partial void CreateUserNotAuthorized(this ILogger logger, int? actorUserId);

    [LoggerMessage(EventId = 1030, Level = LogLevel.Information, Message = "User {UserId} changed their password.")]
    public static partial void PasswordChanged(this ILogger logger, int userId);

    [LoggerMessage(EventId = 1031, Level = LogLevel.Warning, Message = "Password change for user {UserId} refused: wrong current password.")]
    public static partial void PasswordChangeWrongCurrent(this ILogger logger, int userId);

    [LoggerMessage(EventId = 1032, Level = LogLevel.Warning, Message = "Password change refused: the session is no longer valid.")]
    public static partial void PasswordChangeNotAuthorized(this ILogger logger);

    [LoggerMessage(EventId = 1040, Level = LogLevel.Warning, Message = "The database rejected input that passed local validation in {Operation}.")]
    public static partial void ServerRejectedValidatedInput(this ILogger logger, string operation);

    [LoggerMessage(EventId = 2001, Level = LogLevel.Error, Message = "The database could not be reached or queried.")]
    public static partial void DatabaseUnreachable(this ILogger logger, Exception exception);

    [LoggerMessage(EventId = 2002, Level = LogLevel.Error, Message = "Database schema version is {Found}; this build expects {Expected}.")]
    public static partial void SchemaMismatch(this ILogger logger, int? found, int expected);
}
