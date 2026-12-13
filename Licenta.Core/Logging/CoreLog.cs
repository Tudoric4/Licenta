using Licenta.Core.Auth;
using Licenta.Core.Ml;
using Microsoft.Extensions.Logging;

namespace Licenta.Core.Logging;

/// <summary>
/// Source-generated log messages. Never pass passwords, salts, proofs, hashes or tokens here.
/// A typed username is never logged before the database has confirmed the account: it may be a
/// password typed into the wrong field. Names come from the database (login success) or from an
/// account the database has just created; they contain only <c>A-Z a-z 0-9 . _ -</c>.
/// </summary>
internal static partial class CoreLog
{
    [LoggerMessage(EventId = 1001, Level = LogLevel.Information, Message = "Login succeeded for {Username} (user {UserId}, role {Role}).")]
    public static partial void LoginSucceeded(this ILogger logger, string username, int userId, Role role);

    // No username in the failure events: the typed name is unconfirmed and may be a password.
    [LoggerMessage(EventId = 1002, Level = LogLevel.Warning, Message = "Login failed.")]
    public static partial void LoginFailed(this ILogger logger);

    [LoggerMessage(EventId = 1003, Level = LogLevel.Warning, Message = "Login throttled; retry after {RetryAfterSeconds} s.")]
    public static partial void LoginThrottled(this ILogger logger, int? retryAfterSeconds);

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

    [LoggerMessage(EventId = 1033, Level = LogLevel.Warning, Message = "Password change for user {UserId} refused: the account is paused; retry after {RetryAfterSeconds} s.")]
    public static partial void PasswordChangeThrottled(this ILogger logger, int userId, int? retryAfterSeconds);

    [LoggerMessage(EventId = 1032, Level = LogLevel.Warning, Message = "Password change refused: the session is no longer valid.")]
    public static partial void PasswordChangeNotAuthorized(this ILogger logger);

    [LoggerMessage(EventId = 1040, Level = LogLevel.Warning, Message = "The database rejected input that passed local validation in {Operation}.")]
    public static partial void ServerRejectedValidatedInput(this ILogger logger, string operation);

    [LoggerMessage(EventId = 1050, Level = LogLevel.Warning, Message = "{Operation} refused: the caller is not an administrator or the session has ended (user {ActorUserId}).")]
    public static partial void UserAdminNotAuthorized(this ILogger logger, string operation, int? actorUserId);

    [LoggerMessage(EventId = 1051, Level = LogLevel.Information, Message = "User {UserId} set active = {IsActive} by user {ActorUserId}.")]
    public static partial void UserActiveChanged(this ILogger logger, int userId, bool isActive, int actorUserId);

    [LoggerMessage(EventId = 1052, Level = LogLevel.Information, Message = "Password of user {UserId} reset by user {ActorUserId}.")]
    public static partial void UserPasswordReset(this ILogger logger, int userId, int actorUserId);

    [LoggerMessage(EventId = 1053, Level = LogLevel.Information, Message = "Login pause of user {UserId} cleared by user {ActorUserId}.")]
    public static partial void UserUnlocked(this ILogger logger, int userId, int actorUserId);

    [LoggerMessage(EventId = 1060, Level = LogLevel.Warning, Message = "The session of user {UserId} is no longer valid on the server; signed out locally.")]
    public static partial void SessionEnded(this ILogger logger, int userId);

    [LoggerMessage(EventId = 1061, Level = LogLevel.Warning, Message = "Preferences not saved: the session is no longer valid.")]
    public static partial void PreferencesNotAuthorized(this ILogger logger);

    [LoggerMessage(EventId = 3001, Level = LogLevel.Error, Message = "{Operation} failed: database error.")]
    public static partial void UiDatabaseError(this ILogger logger, string operation, Exception exception);

    [LoggerMessage(EventId = 3002, Level = LogLevel.Warning, Message = "The user's preferences could not be loaded; the defaults are used.")]
    public static partial void UiPreferencesLoadFailed(this ILogger logger, Exception exception);

    [LoggerMessage(EventId = 3003, Level = LogLevel.Warning, Message = "The server could not be told about the end of a session.")]
    public static partial void UiLogoutFailed(this ILogger logger, Exception exception);

    [LoggerMessage(EventId = 3004, Level = LogLevel.Error, Message = "{Operation} got the unexpected status {Status}.")]
    public static partial void UiUnexpectedStatus(this ILogger logger, string operation, string status);

    [LoggerMessage(EventId = 3005, Level = LogLevel.Error, Message = "{Operation} failed unexpectedly.")]
    public static partial void UiUnexpectedFailure(this ILogger logger, string operation, Exception exception);

    [LoggerMessage(EventId = 3010, Level = LogLevel.Information, Message = "The application was locked (user {UserId}).")]
    public static partial void ShellLocked(this ILogger logger, int userId);

    [LoggerMessage(EventId = 3011, Level = LogLevel.Information, Message = "The application was unlocked (user {UserId}).")]
    public static partial void ShellUnlocked(this ILogger logger, int userId);

    [LoggerMessage(EventId = 3012, Level = LogLevel.Warning, Message = "Unlock failed (user {UserId}).")]
    public static partial void ShellUnlockFailed(this ILogger logger, int userId);

    [LoggerMessage(EventId = 3013, Level = LogLevel.Warning, Message = "The session ended while work was in progress; the application was locked instead of being left, and the work goes on (user {UserId}).")]
    public static partial void ShellSessionEndedLocked(this ILogger logger, int userId);

    // ML server. Never pass the token, an Authorization header or a request body here.
    [LoggerMessage(EventId = 4001, Level = LogLevel.Information, Message = "Starting the ML server.")]
    public static partial void MlServerStarting(this ILogger logger);

    [LoggerMessage(EventId = 4002, Level = LogLevel.Information, Message = "The ML server is running (ready after {ElapsedMs} ms).")]
    public static partial void MlServerStarted(this ILogger logger, long elapsedMs);

    [LoggerMessage(EventId = 4003, Level = LogLevel.Error, Message = "The ML server could not be started ({Kind}).")]
    public static partial void MlServerStartFailed(this ILogger logger, MlErrorKind kind, Exception exception);

    [LoggerMessage(EventId = 4004, Level = LogLevel.Information, Message = "Nothing needed the ML server for {Minutes} minute(s); stopping it.")]
    public static partial void MlServerIdleShutdown(this ILogger logger, int minutes);

    [LoggerMessage(EventId = 4005, Level = LogLevel.Information, Message = "The ML server is stopped.")]
    public static partial void MlServerStopped(this ILogger logger);

    [LoggerMessage(EventId = 4006, Level = LogLevel.Warning, Message = "The ML server exited unexpectedly (needed right now: {Needed}).")]
    public static partial void MlServerCrashed(this ILogger logger, bool needed);

    [LoggerMessage(EventId = 4007, Level = LogLevel.Error, Message = "The ML server failed {Count} times within {Minutes} minutes; it is not started again for now.")]
    public static partial void MlServerRestartLimit(this ILogger logger, int count, int minutes);

    [LoggerMessage(EventId = 4008, Level = LogLevel.Warning, Message = "Stopping the ML server process failed.")]
    public static partial void MlServerStopFailed(this ILogger logger, Exception exception);

    [LoggerMessage(EventId = 4009, Level = LogLevel.Warning, Message = "A listener of the ML server status failed.")]
    public static partial void MlServerListenerFailed(this ILogger logger, Exception exception);

    [LoggerMessage(EventId = 4010, Level = LogLevel.Information, Message = "ML server: {Line}")]
    public static partial void MlServerOutput(this ILogger logger, string line);

    [LoggerMessage(EventId = 4015, Level = LogLevel.Warning, Message = "{Count} line(s) of ML server output were not logged (too many in a short time).")]
    public static partial void MlServerOutputDropped(this ILogger logger, int count);

    [LoggerMessage(EventId = 4011, Level = LogLevel.Warning, Message = "The ML server process could not be placed in a job object; it still stops when its standard input closes.")]
    public static partial void MlServerJobObjectFailed(this ILogger logger, Exception exception);

    [LoggerMessage(EventId = 4012, Level = LogLevel.Information, Message = "The ML server process exited with code {ExitCode}.")]
    public static partial void MlServerProcessExited(this ILogger logger, int exitCode);

    [LoggerMessage(EventId = 4013, Level = LogLevel.Error, Message = "The ML server process did not exit after it was killed.")]
    public static partial void MlServerKillTimedOut(this ILogger logger);

    [LoggerMessage(EventId = 4014, Level = LogLevel.Error, Message = "The ML server speaks contract version {Found}; this build expects {Expected}.")]
    public static partial void MlServerApiVersionMismatch(this ILogger logger, int found, int expected);

    [LoggerMessage(EventId = 4020, Level = LogLevel.Warning, Message = "ML request {Method} {Path} failed ({Kind}, code {ErrorCode}).")]
    public static partial void MlRequestFailed(this ILogger logger, string method, string path, MlErrorKind kind, string? errorCode);

    [LoggerMessage(EventId = 4021, Level = LogLevel.Warning, Message = "The ML server could not be told that a job was cancelled.")]
    public static partial void MlJobCancelFailed(this ILogger logger, Exception exception);

    [LoggerMessage(EventId = 4030, Level = LogLevel.Warning, Message = "The ML environment check failed ({Kind}).")]
    public static partial void MlCheckFailed(this ILogger logger, MlErrorKind kind, Exception exception);

    [LoggerMessage(EventId = 4031, Level = LogLevel.Warning, Message = "The ML environment check job ended in state {State} (error code {ErrorCode}).")]
    public static partial void MlCheckJobNotSucceeded(this ILogger logger, MlJobState state, string? errorCode);

    [LoggerMessage(EventId = 2001, Level = LogLevel.Error, Message = "The database could not be reached or queried.")]
    public static partial void DatabaseUnreachable(this ILogger logger, Exception exception);

    [LoggerMessage(EventId = 2002, Level = LogLevel.Error, Message = "Database schema version is {Found}; this build expects {Expected}.")]
    public static partial void SchemaMismatch(this ILogger logger, int? found, int expected);

    // Projects and dataset. File names chosen by the user are never logged: only ids and counts.
    [LoggerMessage(EventId = 5001, Level = LogLevel.Information, Message = "The data root was created.")]
    public static partial void DataRootCreated(this ILogger logger);

    [LoggerMessage(EventId = 5002, Level = LogLevel.Error, Message = "The data root cannot be used: {Reason}")]
    public static partial void DataRootRefused(this ILogger logger, string reason);

    [LoggerMessage(EventId = 5010, Level = LogLevel.Warning, Message = "Dataset operation {Operation} refused: the caller is not an administrator (user {ActorUserId}).")]
    public static partial void DatasetNotAuthorized(this ILogger logger, string operation, int? actorUserId);

    [LoggerMessage(EventId = 5011, Level = LogLevel.Information, Message = "Project {ProjectId} created by user {ActorUserId}.")]
    public static partial void ProjectCreated(this ILogger logger, int projectId, int actorUserId);

    [LoggerMessage(EventId = 5012, Level = LogLevel.Information, Message = "Project {ProjectId} changed ({Change}) by user {ActorUserId}.")]
    public static partial void ProjectChanged(this ILogger logger, int projectId, string change, int actorUserId);

    [LoggerMessage(EventId = 5013, Level = LogLevel.Information, Message = "Import into project {ProjectId} by user {ActorUserId}: {Imported} added ({Test} in the test part), {Duplicates} already present, {Rejected} rejected, cancelled: {Cancelled}.")]
    public static partial void ImportFinished(this ILogger logger, int projectId, int actorUserId, int imported, int test, int duplicates, int rejected, bool cancelled);

    [LoggerMessage(EventId = 5014, Level = LogLevel.Information, Message = "Image {ImageId} of project {ProjectId} changed ({Change}) by user {ActorUserId}.")]
    public static partial void ImageChanged(this ILogger logger, long imageId, int projectId, string change, int actorUserId);

    [LoggerMessage(EventId = 5015, Level = LogLevel.Error, Message = "Dataset operation {Operation} failed on a file below the data root.")]
    public static partial void DatasetStorageFailed(this ILogger logger, string operation, Exception exception);

    [LoggerMessage(EventId = 5016, Level = LogLevel.Warning, Message = "A file that is no longer referenced could not be deleted ({Operation}); it only takes up space.")]
    public static partial void DatasetLeftoverFile(this ILogger logger, string operation, Exception exception);

    [LoggerMessage(EventId = 5017, Level = LogLevel.Warning, Message = "The database refused input this client had validated ({Operation}, status {Status}).")]
    public static partial void DatasetRejectedValidatedInput(this ILogger logger, string operation, string status);

    [LoggerMessage(EventId = 5018, Level = LogLevel.Warning, Message = "The stored mask of image {ImageId} is missing or not a valid mask; the editor starts empty.")]
    public static partial void DatasetMaskUnreadable(this ILogger logger, long imageId);

    [LoggerMessage(EventId = 5020, Level = LogLevel.Warning, Message = "The camera could not be used ({Operation}).")]
    public static partial void CameraFailed(this ILogger logger, string operation, Exception? exception);

    [LoggerMessage(EventId = 5030, Level = LogLevel.Information, Message = "Dataset of project {ProjectId} evaluated by user {ActorUserId}: score {Score}, verdict {Verdict}, {Errors} errors, {Warnings} warnings, {Images} images.")]
    public static partial void EvaluationStored(this ILogger logger, int projectId, int actorUserId, int score, Licenta.Core.Evaluation.EvaluationVerdict verdict, int errors, int warnings, int images);

    [LoggerMessage(EventId = 5031, Level = LogLevel.Warning, Message = "The evaluation of project {ProjectId} was not stored: {Reason}.")]
    public static partial void EvaluationNotStored(this ILogger logger, int projectId, string reason);

    [LoggerMessage(EventId = 5032, Level = LogLevel.Warning, Message = "The ML server returned an evaluation report for project {ProjectId} that does not match the contract.")]
    public static partial void EvaluationReportInvalid(this ILogger logger, int projectId);

    [LoggerMessage(EventId = 5033, Level = LogLevel.Warning, Message = "The evaluation job of project {ProjectId} ended in state {State} (error code {ErrorCode}).")]
    public static partial void EvaluationJobNotSucceeded(this ILogger logger, int projectId, MlJobState state, string? errorCode);

    [LoggerMessage(EventId = 5034, Level = LogLevel.Warning, Message = "The stored report of evaluation {EvaluationId} is not a valid report.")]
    public static partial void EvaluationStoredReportInvalid(this ILogger logger, long evaluationId);

    [LoggerMessage(EventId = 5035, Level = LogLevel.Warning, Message = "The dataset evaluation failed ({Kind}).")]
    public static partial void EvaluationFailed(this ILogger logger, MlErrorKind kind, Exception exception);

    // Training (docs/antrenare.md). Ids, counts, codes and the hashes of model files only.
    [LoggerMessage(EventId = 5040, Level = LogLevel.Information, Message = "Training run {TrainingRunId} of project {ProjectId} started by user {ActorUserId} (seed {Seed}, miss rate limit {MissRatePermille} per mille (none: the automatic threshold rule), {Images} images).")]
    public static partial void TrainingStarted(this ILogger logger, long trainingRunId, int projectId, int actorUserId, int seed, int? missRatePermille, int images);

    [LoggerMessage(EventId = 5041, Level = LogLevel.Information, Message = "Training run {TrainingRunId} of project {ProjectId} produced model {ModelId} version {Version} ({State}): {TruePositives} TP, {FalseNegatives} FN, {FalsePositives} FP, {TrueNegatives} TN.")]
    public static partial void TrainingCompleted(this ILogger logger, long trainingRunId, int projectId, long modelId, int version, Licenta.Core.Training.ModelState state, int truePositives, int falseNegatives, int falsePositives, int trueNegatives);

    [LoggerMessage(EventId = 5042, Level = LogLevel.Warning, Message = "Training run {TrainingRunId} of project {ProjectId} ended as {State} (code {ErrorCode}).")]
    public static partial void TrainingEnded(this ILogger logger, long trainingRunId, int projectId, string state, string? errorCode);

    [LoggerMessage(EventId = 5043, Level = LogLevel.Warning, Message = "Training of project {ProjectId} did not start: {Reason}.")]
    public static partial void TrainingNotStarted(this ILogger logger, int projectId, string reason);

    [LoggerMessage(EventId = 5044, Level = LogLevel.Warning, Message = "The result of training run {TrainingRunId} was rejected: {Reason}.")]
    public static partial void TrainingResultRejected(this ILogger logger, long trainingRunId, string reason);

    [LoggerMessage(EventId = 5045, Level = LogLevel.Warning, Message = "Model file {FileName} of training run {TrainingRunId} differs from the report (report {ReportSha256}, {ReportSize} bytes; disk {DiskSha256}, {DiskSize} bytes).")]
    public static partial void TrainingFileMismatch(this ILogger logger, long trainingRunId, string fileName, string reportSha256, long reportSize, string diskSha256, long diskSize);

    [LoggerMessage(EventId = 5046, Level = LogLevel.Warning, Message = "Training run {TrainingRunId} could not be closed in the database ({Reason}); it is shown as interrupted until the next start.")]
    public static partial void TrainingRunNotClosed(this ILogger logger, long trainingRunId, string reason, Exception? exception);

    [LoggerMessage(EventId = 5047, Level = LogLevel.Warning, Message = "The folder of model {ModelKey} could not be deleted; it only takes up space.")]
    public static partial void ModelFolderNotDeleted(this ILogger logger, Guid modelKey, Exception exception);

    [LoggerMessage(EventId = 5048, Level = LogLevel.Error, Message = "Recording training run {TrainingRunId} failed with an unknown outcome; its files are kept.")]
    public static partial void TrainingCompleteUnknown(this ILogger logger, long trainingRunId, Exception exception);

    [LoggerMessage(EventId = 5049, Level = LogLevel.Warning, Message = "The stored report of model {ModelId} is not a valid report.")]
    public static partial void TrainingStoredReportInvalid(this ILogger logger, long modelId);

    [LoggerMessage(EventId = 5050, Level = LogLevel.Information, Message = "Model {ModelId} of project {ProjectId} made champion by user {ActorUserId}.")]
    public static partial void ModelMadeChampion(this ILogger logger, long modelId, int projectId, int actorUserId);

    [LoggerMessage(EventId = 5051, Level = LogLevel.Warning, Message = "The training failed ({Kind}).")]
    public static partial void TrainingFailed(this ILogger logger, MlErrorKind kind, Exception exception);

    [LoggerMessage(EventId = 5052, Level = LogLevel.Information, Message = "Model folder {ModelKey} of project {ProjectId} belongs to no model and no running training; it was deleted.")]
    public static partial void OrphanModelFolderDeleted(this ILogger logger, Guid modelKey, int projectId);

    [LoggerMessage(EventId = 5053, Level = LogLevel.Warning, Message = "The leftover model folders of project {ProjectId} could not be looked for ({Reason}).")]
    public static partial void ModelFoldersNotSwept(this ILogger logger, int projectId, string reason, Exception? exception);

    // The lease of a running training and the wait for a new session. Never pass the lease token
    // or a session token here.
    [LoggerMessage(EventId = 5054, Level = LogLevel.Warning, Message = "The lease of training run {TrainingRunId} could not be renewed ({Reason}); the training goes on and the renewal is tried again.")]
    public static partial void TrainingLeaseNotRenewed(this ILogger logger, long trainingRunId, string reason, Exception? exception);

    [LoggerMessage(EventId = 5055, Level = LogLevel.Information, Message = "The lease of training run {TrainingRunId} is renewed again.")]
    public static partial void TrainingLeaseRenewedAgain(this ILogger logger, long trainingRunId);

    [LoggerMessage(EventId = 5056, Level = LogLevel.Warning, Message = "Training run {TrainingRunId} of project {ProjectId} is no longer this application's: the renewal of its lease was refused (another start closed the run after the lease went stale, or the account that started it is no longer an active Admin). Its job is stopped.")]
    public static partial void TrainingLeaseLost(this ILogger logger, long trainingRunId, int projectId);

    [LoggerMessage(EventId = 5057, Level = LogLevel.Information, Message = "Training run {TrainingRunId} could not be closed for want of a valid session; asking whether the user signs in again. Its files are kept meanwhile.")]
    public static partial void TrainingAwaitsSession(this ILogger logger, long trainingRunId);

    [LoggerMessage(EventId = 5058, Level = LogLevel.Information, Message = "Training run {TrainingRunId} goes on with a new session.")]
    public static partial void TrainingSessionRenewed(this ILogger logger, long trainingRunId);

    [LoggerMessage(EventId = 5059, Level = LogLevel.Error, Message = "Asking for a new session for training run {TrainingRunId} failed; the run is treated as if the user had not signed in again.")]
    public static partial void TrainingSessionWaitFailed(this ILogger logger, long trainingRunId, Exception exception);

    [LoggerMessage(EventId = 5060, Level = LogLevel.Error, Message = "The lease of training run {TrainingRunId} failed while {Doing}; the training itself is not affected.")]
    public static partial void TrainingLeaseFailed(this ILogger logger, long trainingRunId, string doing, Exception exception);

    [LoggerMessage(EventId = 5061, Level = LogLevel.Warning, Message = "Recording training run {TrainingRunId} failed (attempt {Attempt}); it is tried again in {DelaySeconds} s. Its files are kept.")]
    public static partial void TrainingCompleteRetried(this ILogger logger, long trainingRunId, int attempt, double delaySeconds, Exception exception);

    [LoggerMessage(EventId = 5062, Level = LogLevel.Information, Message = "Training run {TrainingRunId} was recorded at attempt {Attempt}.")]
    public static partial void TrainingCompleteRecovered(this ILogger logger, long trainingRunId, int attempt);

    // Feedback on recorded inspections (docs/feedback.md). Never pass a session token, a file
    // hash or the content of a picture here.
    [LoggerMessage(EventId = 7001, Level = LogLevel.Information, Message = "Feedback {Label} on inspection {InspectionId} of project {ProjectId} recorded by user {UserId}; the picture: {Outcome}.")]
    public static partial void FeedbackRecorded(this ILogger logger, long inspectionId, int projectId, Feedback.FeedbackLabel label, Feedback.FeedbackOutcome outcome, int userId);

    [LoggerMessage(EventId = 7002, Level = LogLevel.Warning, Message = "Feedback on inspection {InspectionId} was not recorded ({Status}).")]
    public static partial void FeedbackNotRecorded(this ILogger logger, long inspectionId, string status);

    [LoggerMessage(EventId = 7003, Level = LogLevel.Warning, Message = "The stored picture of inspection {InspectionId} is missing or is not a valid working copy ({Reason}).")]
    public static partial void FeedbackImageUnavailable(this ILogger logger, long inspectionId, string reason, Exception? exception);

    [LoggerMessage(EventId = 7004, Level = LogLevel.Warning, Message = "The marked defect sent with the feedback on inspection {InspectionId} was refused: {Rule}.")]
    public static partial void FeedbackMaskRejected(this ILogger logger, long inspectionId, string rule);

    [LoggerMessage(EventId = 7005, Level = LogLevel.Error, Message = "The files of a feedback could not be written; nothing was recorded.")]
    public static partial void FeedbackStorageFailed(this ILogger logger, Exception exception);

    [LoggerMessage(EventId = 7006, Level = LogLevel.Warning, Message = "A file of a feedback that was not recorded could not be deleted; it only takes up space.")]
    public static partial void FeedbackLeftoverFile(this ILogger logger, Exception exception);

    [LoggerMessage(EventId = 7007, Level = LogLevel.Warning, Message = "Feedback operation {Operation} refused locally: nobody is signed in (user {UserId}).")]
    public static partial void FeedbackNotAuthorized(this ILogger logger, string operation, int? userId);

    [LoggerMessage(EventId = 7008, Level = LogLevel.Error, Message = "Recording the feedback on inspection {InspectionId} failed; it may have been recorded, so its files are kept.")]
    public static partial void FeedbackOutcomeUnknown(this ILogger logger, long inspectionId, Exception exception);

    [LoggerMessage(EventId = 7009, Level = LogLevel.Information, Message = "The feedback on inspection {InspectionId} was taken back by user {UserId}; a picture removed from the dataset: {PictureRemoved}.")]
    public static partial void FeedbackUndone(this ILogger logger, long inspectionId, int userId, bool pictureRemoved);

    [LoggerMessage(EventId = 7010, Level = LogLevel.Warning, Message = "The feedback on inspection {InspectionId} was not taken back ({Status}).")]
    public static partial void FeedbackNotUndone(this ILogger logger, long inspectionId, string status);

    [LoggerMessage(EventId = 7011, Level = LogLevel.Warning, Message = "A file of a picture removed by taking back a feedback could not be deleted; it only takes up space.")]
    public static partial void FeedbackUndoLeftoverFile(this ILogger logger, Exception exception);

    [LoggerMessage(EventId = 7012, Level = LogLevel.Error, Message = "Taking back the feedback on inspection {InspectionId} failed; it may have been taken back, and no file was deleted.")]
    public static partial void FeedbackUndoOutcomeUnknown(this ILogger logger, long inspectionId, Exception exception);

    // Re-training from feedback (docs/feedback.md). Never pass a session token here.
    [LoggerMessage(EventId = 7101, Level = LogLevel.Information, Message = "Re-training {RetrainingId} of project {ProjectId} started by user {UserId} ({Trigger}, {FeedbackCount} confirmed pictures, Champion version {ChampionVersion}).")]
    public static partial void RetrainingStarted(this ILogger logger, long retrainingId, int projectId, int userId, Retraining.RetrainingTrigger trigger, int feedbackCount, int championVersion);

    [LoggerMessage(EventId = 7102, Level = LogLevel.Information, Message = "Re-training of project {ProjectId} not started: {Reason}.")]
    public static partial void RetrainingNotStarted(this ILogger logger, int projectId, string reason);

    [LoggerMessage(EventId = 7103, Level = LogLevel.Information, Message = "Re-training {RetrainingId} of project {ProjectId} decided {Decision} ({Reason}): Champion version {ChampionVersion} TP {ChampionTp} FN {ChampionFn} FP {ChampionFp} TN {ChampionTn}; Challenger version {ChallengerVersion} TP {ChallengerTp} FN {ChallengerFn} FP {ChallengerFp} TN {ChallengerTn}.")]
    public static partial void RetrainingDecided(
        this ILogger logger,
        long retrainingId,
        int projectId,
        string decision,
        string? reason,
        int championVersion,
        int championTp,
        int championFn,
        int championFp,
        int championTn,
        int challengerVersion,
        int challengerTp,
        int challengerFn,
        int challengerFp,
        int challengerTn);

    [LoggerMessage(EventId = 7104, Level = LogLevel.Warning, Message = "Re-training {RetrainingId} of project {ProjectId} ended {State} ({Reason}).")]
    public static partial void RetrainingEnded(this ILogger logger, long retrainingId, int projectId, string state, string? reason);

    [LoggerMessage(EventId = 7105, Level = LogLevel.Warning, Message = "Re-training {RetrainingId} could not be closed ({Reason}); the next start of the project closes it as abandoned.")]
    public static partial void RetrainingNotClosed(this ILogger logger, long retrainingId, string reason, Exception? exception);

    [LoggerMessage(EventId = 7106, Level = LogLevel.Error, Message = "Re-training {RetrainingId} failed while {Stage}: the ML server or the database could not be used.")]
    public static partial void RetrainingFailed(this ILogger logger, long retrainingId, string stage, Exception exception);

    [LoggerMessage(EventId = 7107, Level = LogLevel.Warning, Message = "Re-training {RetrainingId}: the Champion could not be measured ({Reason}).")]
    public static partial void RetrainingChampionUnavailable(this ILogger logger, long retrainingId, string reason);

    [LoggerMessage(EventId = 7108, Level = LogLevel.Warning, Message = "Re-training {RetrainingId}: the Champion file {FileName} on disk is not the recorded one (recorded size {ExpectedSize}, found {ActualSize}).")]
    public static partial void RetrainingChampionFileMismatch(this ILogger logger, long retrainingId, string fileName, long expectedSize, long actualSize);

    [LoggerMessage(EventId = 7109, Level = LogLevel.Information, Message = "Re-training {RetrainingId} could not be closed for want of a valid session; asking whether the user signs in again.")]
    public static partial void RetrainingAwaitsSession(this ILogger logger, long retrainingId);

    [LoggerMessage(EventId = 7110, Level = LogLevel.Information, Message = "Re-training {RetrainingId} goes on with a new session.")]
    public static partial void RetrainingSessionRenewed(this ILogger logger, long retrainingId);

    [LoggerMessage(EventId = 7111, Level = LogLevel.Error, Message = "Asking for a new session for re-training {RetrainingId} failed; it is treated as if the user had not signed in again.")]
    public static partial void RetrainingSessionWaitFailed(this ILogger logger, long retrainingId, Exception exception);

    [LoggerMessage(EventId = 7112, Level = LogLevel.Error, Message = "The decision of re-training {RetrainingId} could not be confirmed; it may have been recorded.")]
    public static partial void RetrainingCompleteUnknown(this ILogger logger, long retrainingId, Exception exception);

    [LoggerMessage(EventId = 7113, Level = LogLevel.Information, Message = "Re-training threshold of project {ProjectId} set to {Threshold} by user {UserId}.")]
    public static partial void RetrainingThresholdChanged(this ILogger logger, int projectId, int threshold, int userId);

    [LoggerMessage(EventId = 7114, Level = LogLevel.Warning, Message = "Re-training {RetrainingId}: the job {Job} failed with code {Code}.")]
    public static partial void RetrainingJobFailed(this ILogger logger, long retrainingId, string job, string? code);
}
