using Microsoft.Extensions.Logging;

namespace Licenta.Core.Logging;

// Inspection sessions of the ML server (event ids 6050-6079). Never pass tokens, paths of user
// files, model hashes or image content here.
internal static partial class CoreLog
{
    [LoggerMessage(EventId = 6050, Level = LogLevel.Information, Message = "Inspection session opened on {Device} (load {LoadMs} ms, warm-up {WarmupMs} ms).")]
    public static partial void MlInferenceSessionOpened(this ILogger logger, string device, int loadMs, int warmupMs);

    [LoggerMessage(EventId = 6051, Level = LogLevel.Warning, Message = "An abandoned inspection session could not be closed on the ML server.")]
    public static partial void MlInferenceCloseFailed(this ILogger logger, Exception exception);
}
