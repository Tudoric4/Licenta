using Microsoft.Extensions.Logging;

namespace Licenta.Core.Logging;

// The network cameras of the station (event ids 8100-8199). Never pass the address, the name,
// the user name, the password or an exception of the video library here: reasons are fixed words.
internal static partial class CoreLog
{
    [LoggerMessage(EventId = 8100, Level = LogLevel.Information, Message = "A network camera was saved (new {IsNew}, user name {HasUserName}, password {HasPassword}, password kept {PasswordKept}); the station has {Count}.")]
    public static partial void NetworkCameraSaved(this ILogger logger, bool isNew, bool hasUserName, bool hasPassword, bool passwordKept, int count);

    [LoggerMessage(EventId = 8101, Level = LogLevel.Information, Message = "A network camera was removed; the station has {Count}.")]
    public static partial void NetworkCameraRemoved(this ILogger logger, int count);

    [LoggerMessage(EventId = 8102, Level = LogLevel.Warning, Message = "Network camera call {Operation} refused: the user is not an administrator.")]
    public static partial void NetworkCameraNotAuthorized(this ILogger logger, string operation);

    [LoggerMessage(EventId = 8103, Level = LogLevel.Warning, Message = "The stored network camera cannot be used ({Reason}); it counts as not set.")]
    public static partial void NetworkCameraUnreadable(this ILogger logger, string reason);

    [LoggerMessage(EventId = 8104, Level = LogLevel.Error, Message = "The network camera could not be stored ({Operation}, {Kind}).")]
    public static partial void NetworkCameraStorageFailed(this ILogger logger, string operation, string kind);
}
