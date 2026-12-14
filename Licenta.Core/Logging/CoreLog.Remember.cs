using Licenta.Core.Auth;
using Microsoft.Extensions.Logging;

namespace Licenta.Core.Logging;

// The login kept on this computer and the last project of a user (event ids 8200-8299). Never
// pass a token, a file content or a typed name here.
internal static partial class CoreLog
{
    [LoggerMessage(EventId = 8200, Level = LogLevel.Information, Message = "This computer now keeps user {UserId} signed in.")]
    public static partial void LoginRemembered(this ILogger logger, int userId);

    [LoggerMessage(EventId = 8201, Level = LogLevel.Information, Message = "User {UserId} ({Role}) was signed in from the login kept on this computer.")]
    public static partial void LoginResumed(this ILogger logger, int userId, Role role);

    [LoggerMessage(EventId = 8202, Level = LogLevel.Information, Message = "The login kept on this computer is no longer valid; it was removed.")]
    public static partial void RememberedLoginRejected(this ILogger logger);

    [LoggerMessage(EventId = 8203, Level = LogLevel.Information, Message = "The login kept on this computer was removed (sign-out).")]
    public static partial void RememberedLoginForgotten(this ILogger logger);

    [LoggerMessage(EventId = 8204, Level = LogLevel.Warning, Message = "The login kept on this computer cannot be used ({Reason}); it counts as not set.")]
    public static partial void RememberedLoginUnreadable(this ILogger logger, string reason);

    [LoggerMessage(EventId = 8205, Level = LogLevel.Warning, Message = "The login kept on this computer could not be {Operation}.")]
    public static partial void RememberedLoginFailed(this ILogger logger, string operation, Exception exception);

    [LoggerMessage(EventId = 8210, Level = LogLevel.Warning, Message = "The last project of the user could not be {Operation}.")]
    public static partial void LastProjectFailed(this ILogger logger, string operation, Exception exception);
}
