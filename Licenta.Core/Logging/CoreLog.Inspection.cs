using Licenta.Core.Ml;
using Microsoft.Extensions.Logging;

namespace Licenta.Core.Logging;

// Inspection and its history (event ids 6100-6199). Never pass tokens, model hashes, file
// contents or the names and paths of the user's files here: reasons are fixed words.
internal static partial class CoreLog
{
    [LoggerMessage(EventId = 6100, Level = LogLevel.Information, Message = "Inspection of project {ProjectId} started with model version {ModelVersion} on {Device}.")]
    public static partial void InspectionSessionOpened(this ILogger logger, int projectId, int modelVersion, string device);

    [LoggerMessage(EventId = 6101, Level = LogLevel.Information, Message = "Inspection of project {ProjectId} ended.")]
    public static partial void InspectionSessionClosed(this ILogger logger, int projectId);

    [LoggerMessage(EventId = 6102, Level = LogLevel.Information, Message = "Inspection of project {ProjectId} reloaded the Champion ({Reason}).")]
    public static partial void InspectionSessionReopened(this ILogger logger, int projectId, string reason);

    [LoggerMessage(EventId = 6103, Level = LogLevel.Information, Message = "An image was skipped: {Reason}.")]
    public static partial void InspectionFileSkipped(this ILogger logger, string reason);

    [LoggerMessage(EventId = 6104, Level = LogLevel.Error, Message = "A file of {Operation} could not be stored; the inspection stops.")]
    public static partial void InspectionStorageFailed(this ILogger logger, string operation, Exception exception);

    [LoggerMessage(EventId = 6105, Level = LogLevel.Warning, Message = "A file that no inspection refers to could not be deleted.")]
    public static partial void InspectionLeftoverFile(this ILogger logger, Exception exception);

    [LoggerMessage(EventId = 6106, Level = LogLevel.Error, Message = "The ML server's answer was rejected: {Rule}.")]
    public static partial void InspectionAnswerRejected(this ILogger logger, string rule);

    [LoggerMessage(EventId = 6107, Level = LogLevel.Information, Message = "Inspection of a folder finished for project {ProjectId}: {Inspected} inspected, {Defects} defects, {Skipped} skipped, cancelled {Cancelled}.")]
    public static partial void InspectionBatchFinished(this ILogger logger, int projectId, int inspected, int defects, int skipped, bool cancelled);

    [LoggerMessage(EventId = 6108, Level = LogLevel.Information, Message = "An image of project {ProjectId} was already recorded; it is kept as recorded.")]
    public static partial void InspectionAlreadyRecorded(this ILogger logger, int projectId);

    [LoggerMessage(EventId = 6109, Level = LogLevel.Warning, Message = "The database did not record an inspection ({Status}).")]
    public static partial void InspectionNotRecorded(this ILogger logger, Licenta.Core.Inspection.InspectionStatus status);

    [LoggerMessage(EventId = 6110, Level = LogLevel.Warning, Message = "Inspection call {Operation} refused: no valid session (user {UserId}).")]
    public static partial void InspectionNotAuthorized(this ILogger logger, string operation, int? userId);

    [LoggerMessage(EventId = 6111, Level = LogLevel.Information, Message = "The history was exported: {Rows} rows, truncated {Truncated}.")]
    public static partial void InspectionExported(this ILogger logger, int rows, bool truncated);

    [LoggerMessage(EventId = 6112, Level = LogLevel.Error, Message = "The history could not be exported.")]
    public static partial void InspectionExportFailed(this ILogger logger, Exception exception);

    [LoggerMessage(EventId = 6113, Level = LogLevel.Warning, Message = "An inspection session of the ML server could not be closed.")]
    public static partial void InspectionCloseFailed(this ILogger logger, Exception exception);

    [LoggerMessage(EventId = 6114, Level = LogLevel.Warning, Message = "The inspection stopped: the ML server failed ({Kind}).")]
    public static partial void InspectionServerFailed(this ILogger logger, MlErrorKind kind);

    [LoggerMessage(EventId = 6115, Level = LogLevel.Warning, Message = "The camera could not be used for inspection.")]
    public static partial void InspectionCameraFailed(this ILogger logger, Exception exception);
}
