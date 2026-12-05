using System.Buffers;
using System.Text;
using Licenta.Core.Auth;
using Licenta.Core.Data;
using Licenta.Core.Dataset;
using Licenta.Core.Logging;
using Licenta.Core.Ml;
using Licenta.Core.Storage;
using Microsoft.Extensions.Logging;

namespace Licenta.Core.Inspection;

/// <summary>
/// Inspection with the Champion of a project and the history of what was inspected
/// (docs/inspectie.md). Order of work for every image: the working copy and the defect map are
/// written before the row exists, and deleted again when the row is not written, so a row
/// always has its files. Every operation of the database checks the session itself.
/// </summary>
internal sealed class InspectionService : IInspectionService
{
    private const int MapSize = DatasetRules.WorkSize * DatasetRules.WorkSize;
    private static readonly TimeSpan CloseTimeout = TimeSpan.FromSeconds(15);

    private readonly IInspectionRepository _repository;
    private readonly IProjectStore _store;
    private readonly IMlClient _ml;
    private readonly IMlServerHost _host;
    private readonly InspectionActivity _activity;
    private readonly SessionContext _session;
    private readonly TimeProvider _time;
    private readonly ILogger<InspectionService> _logger;

    public InspectionService(
        IInspectionRepository repository,
        IProjectStore store,
        IMlClient ml,
        IMlServerHost host,
        InspectionActivity activity,
        SessionContext session,
        TimeProvider time,
        ILogger<InspectionService> logger)
    {
        _activity = activity ?? throw new ArgumentNullException(nameof(activity));
        _repository = repository ?? throw new ArgumentNullException(nameof(repository));
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _ml = ml ?? throw new ArgumentNullException(nameof(ml));
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _session = session ?? throw new ArgumentNullException(nameof(session));
        _time = time ?? throw new ArgumentNullException(nameof(time));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<InspectionProjectListResult> ListProjectsAsync(CancellationToken cancellationToken = default)
    {
        if (CopyToken(nameof(ListProjectsAsync)) is not { } current)
        {
            return new InspectionProjectListResult(InspectionStatus.NotAuthorized, []);
        }

        try
        {
            var record = await _repository.ListInspectionProjectsAsync(current.Token, includeArchived: false, cancellationToken).ConfigureAwait(false);
            var status = ToStatus(record.Status);
            if (status != InspectionStatus.Done)
            {
                return new InspectionProjectListResult(status, []);
            }

            var projects = new List<InspectionProject>(record.Projects.Count);
            foreach (var row in record.Projects)
            {
                if (!row.IsArchived)
                {
                    projects.Add(new InspectionProject(row.ProjectId, row.StorageKey, row.Name, row.Roi, row.ChampionVersion, row.ChampionCreatedAtUtc)
                    {
                        AutoRecordSeconds = row.AutoRecordSeconds,
                    });
                }
            }

            return new InspectionProjectListResult(InspectionStatus.Done, projects);
        }
        finally
        {
            SessionContext.Zero(current.Token);
        }
    }

    public async Task<InspectionStatus> SetAutoRecordAsync(InspectionProject project, int seconds, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(project);
        if (seconds is < 0 or > InspectionRules.MaxAutoRecordSeconds)
        {
            return InspectionStatus.InvalidInput;
        }

        if (CopyToken(nameof(SetAutoRecordAsync)) is not { } current)
        {
            return InspectionStatus.NotAuthorized;
        }

        try
        {
            var status = ToStatus(await _repository.SetAutoRecordAsync(current.Token, project.ProjectId, seconds, cancellationToken).ConfigureAwait(false));
            if (status == InspectionStatus.NotAuthorized)
            {
                _logger.InspectionNotAuthorized(nameof(SetAutoRecordAsync), current.User.UserId);
            }

            return status;
        }
        finally
        {
            SessionContext.Zero(current.Token);
        }
    }

    public async Task<InspectionOpenResult> OpenAsync(InspectionProject project, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(project);
        if (!project.HasChampion)
        {
            return new InspectionOpenResult(InspectionStatus.NoChampion, null);
        }

        // From here until the session is closed a training is refused before it writes anything.
        var active = _activity.Enter();
        IMlServerLease lease;
        try
        {
            // The server stays up as long as the session is open (and nobody else may use the card).
            lease = await _host.AcquireAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            active.Dispose();
            throw;
        }

        Session? session = null;
        try
        {
            session = new Session(this, project, lease, active);
            var status = await session.LoadAsync(cancellationToken).ConfigureAwait(false);
            if (status != InspectionStatus.Done)
            {
                await session.DisposeAsync().ConfigureAwait(false);
                return new InspectionOpenResult(status, null);
            }

            return new InspectionOpenResult(InspectionStatus.Done, session);
        }
        catch
        {
            if (session is not null)
            {
                await session.DisposeAsync().ConfigureAwait(false);
            }
            else
            {
                lease.Dispose();
                active.Dispose();
            }

            throw;
        }
    }

    public async Task<InspectionHistoryPage> ListHistoryAsync(InspectionHistoryFilter filter, long? beforeId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(filter);
        if (CopyToken(nameof(ListHistoryAsync)) is not { } current)
        {
            return new InspectionHistoryPage(InspectionStatus.NotAuthorized, [], false);
        }

        try
        {
            return await ReadPageAsync(current.Token, filter, beforeId, InspectionRules.HistoryPageSize, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            SessionContext.Zero(current.Token);
        }
    }

    public Task<byte[]?> ReadImageAsync(Guid storageKey, Guid imageKey, CancellationToken cancellationToken = default) =>
        ReadStoredAsync(ProjectPaths.Inspection(storageKey, imageKey), InspectionRules.MaxStoredFileBytes, cancellationToken);

    public Task<byte[]?> ReadMaskAsync(Guid storageKey, Guid imageKey, CancellationToken cancellationToken = default) =>
        ReadStoredAsync(ProjectPaths.InspectionMask(storageKey, imageKey), InspectionRules.MaxStoredMaskBytes, cancellationToken);

    public async Task<InspectionExportResult> ExportCsvAsync(InspectionHistoryFilter filter, string destinationPath, IProgress<int>? progress = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(filter);
        if (!InspectionCsv.IsAcceptableDestination(destinationPath))
        {
            return new InspectionExportResult(InspectionStatus.InvalidInput, 0, false);
        }

        if (CopyToken(nameof(ExportCsvAsync)) is not { } current)
        {
            return new InspectionExportResult(InspectionStatus.NotAuthorized, 0, false);
        }

        // Written under another name and renamed at the end: the destination only ever holds a complete file.
        var temporary = $"{destinationPath}.{Guid.NewGuid():N}.tmp";
        var completed = false;
        try
        {
            var rows = 0;
            var truncated = false;
            var status = InspectionStatus.Done;
            var builder = new StringBuilder(64 * 1024);

            // Created on the thread pool: nothing here may touch the disk on the caller's thread.
            var stream = await Task.Run(
                () => new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, bufferSize: 1, FileOptions.Asynchronous | FileOptions.SequentialScan),
                cancellationToken).ConfigureAwait(false);
            await using (stream.ConfigureAwait(false))
            {
                var writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true), bufferSize: 64 * 1024);
                await using (writer.ConfigureAwait(false))
                {
                    InspectionCsv.AppendHeader(builder);
                    long? before = null;
                    while (true)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var page = await ReadPageAsync(current.Token, filter, before, InspectionRules.ExportPageSize, cancellationToken).ConfigureAwait(false);
                        if (page.Status != InspectionStatus.Done)
                        {
                            status = page.Status;
                            break;
                        }

                        foreach (var item in page.Items)
                        {
                            if (rows == InspectionRules.MaxExportRows)
                            {
                                truncated = true;
                                break;
                            }

                            InspectionCsv.AppendRow(builder, item);
                            rows++;
                        }

                        await writer.WriteAsync(builder, cancellationToken).ConfigureAwait(false);
                        builder.Clear();
                        progress?.Report(rows);
                        if (truncated || !page.HasMore || page.Items.Count == 0)
                        {
                            break;
                        }

                        before = page.Items[^1].InspectionId;
                    }

                    await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
                }
            }

            if (status != InspectionStatus.Done)
            {
                return new InspectionExportResult(status, 0, false);
            }

            File.Move(temporary, destinationPath, overwrite: true);
            completed = true;
            _logger.InspectionExported(rows, truncated);
            return new InspectionExportResult(InspectionStatus.Done, rows, truncated);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or System.Security.SecurityException)
        {
            _logger.InspectionExportFailed(ex);
            return new InspectionExportResult(InspectionStatus.StorageFailed, 0, false);
        }
        finally
        {
            SessionContext.Zero(current.Token);
            if (!completed)
            {
                try
                {
                    File.Delete(temporary);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _logger.InspectionLeftoverFile(ex);
                }
            }
        }
    }

    internal static InspectionStatus ToStatus(InspectionDbStatus status) => status switch
    {
        InspectionDbStatus.Done => InspectionStatus.Done,
        InspectionDbStatus.Unauthorized => InspectionStatus.NotAuthorized,
        InspectionDbStatus.InvalidInput => InspectionStatus.InvalidInput,
        InspectionDbStatus.ProjectUnavailable => InspectionStatus.ProjectUnavailable,
        InspectionDbStatus.NoChampion => InspectionStatus.NoChampion,
        InspectionDbStatus.NotChampion => InspectionStatus.ChampionChanged,
        InspectionDbStatus.AlreadyRecorded => InspectionStatus.Done,
        _ => throw new DataAccessException(
            "A database call returned a result that does not match the contract.",
            new InvalidDataException("Unexpected status.")),
    };

    /// <summary>A copy of the session of any signed-in user; the caller must zero the token.</summary>
    private (AuthenticatedUser User, byte[] Token)? CopyToken(string operation)
    {
        var copy = _session.CopySession();
        if (copy is null)
        {
            _logger.InspectionNotAuthorized(operation, null);
        }

        return copy;
    }

    private async Task<InspectionHistoryPage> ReadPageAsync(byte[] token, InspectionHistoryFilter filter, long? beforeId, int take, CancellationToken cancellationToken)
    {
        var db = new InspectionFilter(
            filter.ProjectId,
            filter.IsDefect,
            filter.Source is { } source ? (InspectionDbSource)(byte)source : null,
            filter.FromUtc,
            filter.ToUtc,
            beforeId,
            take);
        var record = await _repository.ListInspectionsAsync(token, db, cancellationToken).ConfigureAwait(false);
        var status = ToStatus(record.Status);
        if (status != InspectionStatus.Done)
        {
            if (status == InspectionStatus.NotAuthorized)
            {
                _logger.InspectionNotAuthorized(nameof(ListHistoryAsync), null);
            }

            return new InspectionHistoryPage(status, [], false);
        }

        var items = new List<InspectionHistoryItem>(record.Rows.Count);
        foreach (var row in record.Rows)
        {
            items.Add(new InspectionHistoryItem(
                row.InspectionId,
                row.ProjectId,
                row.ProjectName,
                row.StorageKey,
                row.ImageKey,
                row.HasMask,
                (InspectionSource)(byte)row.Source,
                row.OriginalName,
                row.ModelVersion,
                row.IsDefect,
                row.DefectProbability,
                row.Threshold,
                row.DefectTypeName,
                row.DefectClassIndex,
                row.PatchcoreScore,
                row.SegformerScore,
                row.UnetppScore,
                row.DefectPixels,
                row.InferenceMs,
                row.Username,
                row.CreatedAtUtc));
        }

        return new InspectionHistoryPage(InspectionStatus.Done, items, items.Count == take);
    }

    private async Task<byte[]?> ReadStoredAsync(string relativePath, long maxBytes, CancellationToken cancellationToken)
    {
        if (_session.CopySession() is not { } current)
        {
            return null;
        }

        SessionContext.Zero(current.Token);
        try
        {
            var content = await _store.ReadAsync(relativePath, maxBytes, cancellationToken).ConfigureAwait(false);

            // Not what the application wrote (a replaced or damaged file): shown as unavailable, never decoded.
            return StoredPng.IsWorkSized(content, maxBytes) ? content : null;
        }
        catch (StorageException)
        {
            // The list shows the row without a picture; the files may be on another computer.
            return null;
        }
    }

    /// <summary>Deletes a file nothing refers to any more. Failing to is logged and otherwise harmless.</summary>
    private void DeleteLeftover(string relativePath)
    {
        try
        {
            _store.Delete(relativePath);
        }
        catch (StorageException ex)
        {
            _logger.InspectionLeftoverFile(ex);
        }
    }

    /// <summary>Raised inside an operation when nothing more can be done in this session; the operation returns it as a status.</summary>
    private sealed class SessionStopException : Exception
    {
        public SessionStopException(InspectionStatus status)
            : base("The inspection cannot continue.")
        {
            Status = status;
        }

        public InspectionStatus Status { get; }
    }

    private sealed class Session : IInspectionSession
    {
        private readonly InspectionService _service;
        private readonly IMlServerLease _lease;
        private readonly IDisposable _active;
        private readonly SemaphoreSlim _gate = new(1, 1);
        private readonly CancellationTokenSource _life = new();
        private readonly CancellationToken _lifeToken;

        private string? _serverSessionId;
        private ChampionModelRecord _model = null!;
        private HashSet<int> _classIndexes = [];
        private Dictionary<int, string> _typeNames = [];
        private IReadOnlyList<InspectionDefectType> _defectTypes = [];
        private SearchValues<byte> _allowedMapValues = SearchValues.Create([(byte)0]);
        private int _modelVersion;
        private int _disposed;

        public Session(InspectionService service, InspectionProject project, IMlServerLease lease, IDisposable active)
        {
            _service = service;
            Project = project;
            _lease = lease;
            _active = active;
            _lifeToken = _life.Token;
        }

        public InspectionProject Project { get; }

        public int ModelVersion => Volatile.Read(ref _modelVersion);

        // Replaced as a whole when another Champion is loaded; read from the UI thread.
        public IReadOnlyList<InspectionDefectType> DefectTypes => Volatile.Read(ref _defectTypes);

        /// <summary>Reads the Champion and loads it on the server (closing the model loaded before). Not Done: nothing is loaded.</summary>
        public async Task<InspectionStatus> LoadAsync(CancellationToken cancellationToken)
        {
            if (_service.CopyToken(nameof(LoadAsync)) is not { } current)
            {
                return InspectionStatus.NotAuthorized;
            }

            ChampionRecord champion;
            try
            {
                champion = await _service._repository.GetChampionAsync(current.Token, Project.ProjectId, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                SessionContext.Zero(current.Token);
            }

            var status = ToStatus(champion.Status);
            if (status != InspectionStatus.Done)
            {
                return status;
            }

            var model = champion.Model ?? throw new DataAccessException(
                "Database call app.usp_Inspection_Champion_Get returned a result that does not match the contract.",
                new InvalidDataException("The Champion is missing."));

            var indexes = new HashSet<int>();
            var names = new Dictionary<int, string>();
            foreach (var type in champion.DefectTypes)
            {
                indexes.Add(type.ClassIndex);
                names[type.ClassIndex] = type.Name;
            }

            // The server takes one model at a time: the old one goes first.
            await CloseServerSessionAsync().ConfigureAwait(false);

            var hashes = new MlModelHashes(
                Convert.ToHexStringLower(model.Patchcore.Sha256),
                Convert.ToHexStringLower(model.Segformer.Sha256),
                Convert.ToHexStringLower(model.Unetpp.Sha256),
                Convert.ToHexStringLower(model.Meta.Sha256));
            var opened = await _service._ml.OpenInferenceAsync(ProjectPaths.ModelFolder(Project.StorageKey, model.ModelKey), hashes, cancellationToken).ConfigureAwait(false);

            // The model must not name a defect type the project does not have.
            foreach (var cls in opened.Classes)
            {
                if (!indexes.Contains(cls))
                {
                    _serverSessionId = opened.SessionId;
                    await CloseServerSessionAsync().ConfigureAwait(false);
                    throw Reject("model classes unknown to the project");
                }
            }

            var allowed = new byte[indexes.Count + 1];
            var position = 1;
            foreach (var index in indexes)
            {
                allowed[position++] = (byte)index;
            }

            _model = model;
            _classIndexes = indexes;
            _typeNames = names;
            Volatile.Write(ref _defectTypes, champion.DefectTypes
                .OrderBy(t => t.ClassIndex)
                .Select(t => new InspectionDefectType(t.ClassIndex, t.Name, t.IsActive))
                .ToArray());
            _allowedMapValues = SearchValues.Create(allowed);
            Volatile.Write(ref _modelVersion, model.Version);
            _serverSessionId = opened.SessionId;
            _service._logger.InspectionSessionOpened(Project.ProjectId, model.Version, opened.Device);
            return InspectionStatus.Done;
        }

        public Task<InspectionResult> InspectFileAsync(string path, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(path);
            var name = OriginalNames.Sanitize(path);
            return RunAsync(InspectionSource.Folder, name, ct => InspectFileCoreAsync(path, name, ct), cancellationToken);
        }

        // No ConfigureAwait(false) below: the progress reports come back on the context of the caller.
        public async Task<InspectionBatchResult> InspectFolderAsync(string folder, IProgress<InspectionProgress>? progress = null, CancellationToken cancellationToken = default)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(folder);

            List<string>? files;
            try
            {
                files = await Task.Run(() => FindFiles(folder, cancellationToken), cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return new InspectionBatchResult(InspectionStatus.Done, 0, 0, 0, Cancelled: true);
            }

            if (files is null)
            {
                return new InspectionBatchResult(InspectionStatus.FolderUnavailable, 0, 0, 0, Cancelled: false);
            }

            int inspected = 0, defects = 0, skipped = 0;
            var status = InspectionStatus.Done;
            var cancelled = false;
            progress?.Report(new InspectionProgress(0, files.Count, null));

            for (var index = 0; index < files.Count; index++)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    cancelled = true;
                    break;
                }

                InspectionResult result;
                try
                {
                    result = await InspectFileAsync(files[index], cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    cancelled = true;
                    break;
                }

                if (result.Status != InspectionStatus.Done)
                {
                    status = result.Status;
                    progress?.Report(new InspectionProgress(index + 1, files.Count, result));
                    break;
                }

                if (result.IsInspected)
                {
                    inspected++;
                    defects += result.IsDefect ? 1 : 0;
                }
                else
                {
                    skipped++;
                }

                progress?.Report(new InspectionProgress(index + 1, files.Count, result));
            }

            _service._logger.InspectionBatchFinished(Project.ProjectId, inspected, defects, skipped, cancelled);
            return new InspectionBatchResult(status, inspected, defects, skipped, cancelled);
        }

        public Task<InspectionResult> PreviewAsync(CameraFrame frame, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(frame);
            return RunAsync(InspectionSource.Camera, null, ct => PreviewCoreAsync(frame, ct), cancellationToken);
        }

        public Task<InspectionResult> RecordAsync(InspectionResult preview, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(preview);
            if (!preview.CanRecord)
            {
                return Task.FromResult(InspectionResult.Stop(InspectionSource.Camera, null, InspectionStatus.SessionClosed));
            }

            // On the thread pool: the first part of the file writes would otherwise run on the caller's thread.
            return RunAsync(InspectionSource.Camera, null, ct => Task.Run(() => PersistAsync(preview, null, ct), ct), cancellationToken);
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            try
            {
                // Whatever is in progress is cancelled; the server session is closed after it.
                _life.Cancel();
                await _gate.WaitAsync().ConfigureAwait(false);
                try
                {
                    await CloseServerSessionAsync().ConfigureAwait(false);
                }
                finally
                {
                    _gate.Release();
                }
            }
            finally
            {
                _lease.Dispose();
                _active.Dispose();
                _service._logger.InspectionSessionClosed(Project.ProjectId);
                _life.Dispose();
            }
        }

        private static List<string>? FindFiles(string folder, CancellationToken cancellationToken)
        {
            try
            {
                if (!Directory.Exists(folder))
                {
                    return null;
                }

                var options = new EnumerationOptions
                {
                    RecurseSubdirectories = false,
                    IgnoreInaccessible = true,

                    // Links are not followed: the folder the user chose is the limit.
                    AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.Hidden | FileAttributes.System,
                };

                var found = new List<string>();
                foreach (var file in Directory.EnumerateFiles(folder, "*", options))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (Array.Exists(InspectionRules.ImageExtensions, e => file.EndsWith(e, StringComparison.OrdinalIgnoreCase)))
                    {
                        found.Add(file);
                    }
                }

                found.Sort(StringComparer.Ordinal);
                if (found.Count > InspectionRules.MaxFolderFiles)
                {
                    found.RemoveRange(InspectionRules.MaxFolderFiles, found.Count - InspectionRules.MaxFolderFiles);
                }

                return found;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException)
            {
                return null;
            }
        }

        /// <summary>The whole file, or null when it cannot be read; empty when it has a size no image may have.</summary>
        private static async Task<byte[]?> ReadSourceAsync(string path, CancellationToken cancellationToken)
        {
            try
            {
                var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 1, FileOptions.Asynchronous | FileOptions.SequentialScan);
                await using (stream.ConfigureAwait(false))
                {
                    // The length of the open file, not of the name: the file cannot grow past the check.
                    var length = stream.Length;
                    if (length is <= 0 or > DatasetRules.MaxImageFileBytes)
                    {
                        return [];
                    }

                    var content = new byte[length];
                    await stream.ReadExactlyAsync(content, cancellationToken).ConfigureAwait(false);
                    return content;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException)
            {
                return null;
            }
        }

        /// <summary>One operation at a time; cancelled by the caller's token and by closing the session.</summary>
        private async Task<InspectionResult> RunAsync(InspectionSource source, string? fileName, Func<CancellationToken, Task<InspectionResult>> work, CancellationToken cancellationToken)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return InspectionResult.Stop(source, fileName, InspectionStatus.SessionClosed);
            }

            CancellationTokenSource linked;
            try
            {
                linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifeToken);
            }
            catch (ObjectDisposedException)
            {
                return InspectionResult.Stop(source, fileName, InspectionStatus.SessionClosed);
            }

            using (linked)
            {
                try
                {
                    await _gate.WaitAsync(linked.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    return InspectionResult.Stop(source, fileName, InspectionStatus.SessionClosed);
                }

                try
                {
                    if (Volatile.Read(ref _disposed) != 0)
                    {
                        return InspectionResult.Stop(source, fileName, InspectionStatus.SessionClosed);
                    }

                    return await work(linked.Token).ConfigureAwait(false);
                }
                catch (SessionStopException stop)
                {
                    return InspectionResult.Stop(source, fileName, stop.Status);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    // The session was closed while this was running.
                    return InspectionResult.Stop(source, fileName, InspectionStatus.SessionClosed);
                }
                finally
                {
                    _gate.Release();
                }
            }
        }

        private async Task<InspectionResult> InspectFileCoreAsync(string path, string name, CancellationToken cancellationToken)
        {
            var started = _service._time.GetTimestamp();
            // On the thread pool: opening the file must not happen on the caller's thread.
            var content = await Task.Run(() => ReadSourceAsync(path, cancellationToken), cancellationToken).ConfigureAwait(false);
            if (content is null || content.Length == 0)
            {
                return Skipped(name, content is null ? ImageRejection.Unreadable : ImageRejection.FileSize);
            }

            var rejection = await Task.Run(
                () =>
                {
                    var reason = ImageProcessor.TryPrepare(content, Project.Roi, out var image);
                    return (reason, image);
                },
                cancellationToken).ConfigureAwait(false);
            if (rejection.reason != ImageRejection.None || rejection.image is null)
            {
                return Skipped(name, rejection.reason == ImageRejection.None ? ImageRejection.Corrupt : rejection.reason);
            }

            var work = rejection.image.WorkPng;
            MlPrediction prediction;
            try
            {
                prediction = await PredictAsync(work, cancellationToken).ConfigureAwait(false);
            }
            catch (MlServerException ex) when (ex.Kind == MlErrorKind.InvalidImage)
            {
                // The working copy was made here; the server's refusal is about this one image.
                return Skipped(name, ImageRejection.NotStored);
            }

            var result = Build(prediction, work, InspectionSource.Folder, name, started);
            return await PersistAsync(result, name, cancellationToken).ConfigureAwait(false);
        }

        private async Task<InspectionResult> PreviewCoreAsync(CameraFrame frame, CancellationToken cancellationToken)
        {
            var started = _service._time.GetTimestamp();
            var work = await Task.Run(() => ImageProcessor.TryPrepareFrame(frame, Project.Roi), cancellationToken).ConfigureAwait(false);
            if (work is null)
            {
                return InspectionResult.Stop(InspectionSource.Camera, null, InspectionStatus.InvalidInput);
            }

            MlPrediction prediction;
            try
            {
                prediction = await PredictAsync(work, cancellationToken).ConfigureAwait(false);
            }
            catch (MlServerException ex) when (ex.Kind == MlErrorKind.InvalidImage)
            {
                // One bad frame: the caller skips it and carries on with the next one.
                return InspectionResult.Stop(InspectionSource.Camera, null, InspectionStatus.InvalidInput);
            }

            return Build(prediction, work, InspectionSource.Camera, null, started);
        }

        private InspectionResult Skipped(string? fileName, ImageRejection reason)
        {
            var text = reason.ToString();
            _service._logger.InspectionFileSkipped(text);
            return InspectionResult.Skip(InspectionSource.Folder, fileName, reason);
        }

        /// <summary>Predicts a working copy; a session the server does not know is loaded again, once.</summary>
        private async Task<MlPrediction> PredictAsync(byte[] png, CancellationToken cancellationToken)
        {
            if (_serverSessionId is null)
            {
                await ReopenAsync("closed", cancellationToken).ConfigureAwait(false);
            }

            try
            {
                return await _service._ml.PredictImageAsync(_serverSessionId!, png, cancellationToken).ConfigureAwait(false);
            }
            catch (MlServerException ex) when (ex.Kind == MlErrorKind.SessionNotFound)
            {
                await ReopenAsync("session not found", cancellationToken).ConfigureAwait(false);
                return await _service._ml.PredictImageAsync(_serverSessionId!, png, cancellationToken).ConfigureAwait(false);
            }
        }

        private async Task ReopenAsync(string reason, CancellationToken cancellationToken)
        {
            _service._logger.InspectionSessionReopened(Project.ProjectId, reason);
            var status = await LoadAsync(cancellationToken).ConfigureAwait(false);
            if (status != InspectionStatus.Done)
            {
                throw new SessionStopException(status);
            }
        }

        private async Task CloseServerSessionAsync()
        {
            var id = Interlocked.Exchange(ref _serverSessionId, null);
            if (id is null)
            {
                return;
            }

            using var timeout = new CancellationTokenSource(CloseTimeout);
            try
            {
                await _service._ml.CloseInferenceAsync(id, timeout.Token).ConfigureAwait(false);
            }
            catch (MlServerException ex) when (ex.Kind == MlErrorKind.SessionNotFound)
            {
                // Already gone.
            }
            catch (Exception ex) when (ex is MlServerException or OperationCanceledException)
            {
                _service._logger.InspectionCloseFailed(ex);
            }
        }

        private MlServerException Reject(string rule)
        {
            _service._logger.InspectionAnswerRejected(rule);
            return new MlServerException(MlErrorKind.InvalidResponse);
        }

        /// <summary>
        /// Checks the answer of the server against what this project knows, before anything is
        /// written or recorded, and builds the result. The server is outside the trust boundary.
        /// </summary>
        private InspectionResult Build(MlPrediction p, byte[] workPng, InspectionSource source, string? fileName, long startedTimestamp)
        {
            var maskPng = ValidateAnswer(p);

            int? classIndex = null;
            string? typeName = null;
            if (p.IsDefect && p.DefectPixels > 0)
            {
                classIndex = p.DefectType!.Value;
                typeName = _typeNames[classIndex.Value];
            }

            var elapsed = _service._time.GetElapsedTime(startedTimestamp);
            return new InspectionResult
            {
                Source = source,
                FileName = fileName,
                ModelKey = _model.ModelKey,
                ModelVersion = _model.Version,
                IsDefect = p.IsDefect,
                DefectProbability = p.DefectProbability,
                Threshold = p.Threshold,
                DefectClassIndex = classIndex,
                DefectTypeName = typeName,
                PatchcoreScore = p.Scores.Patchcore,
                SegformerScore = p.Scores.Segformer,
                UnetppScore = p.Scores.Unetpp,
                DefectPixels = p.DefectPixels,
                ServerMs = p.InferenceMs,
                TotalMs = (int)Math.Min(int.MaxValue, Math.Max(0, (long)elapsed.TotalMilliseconds)),
                WorkPng = workPng,
                MaskPng = maskPng,
            };
        }

        private byte[]? ValidateAnswer(MlPrediction p)
        {
            if (p.DefectPixels is < 0 or > InspectionDbRules.MaxDefectPixels)
            {
                throw Reject("defect pixels out of range");
            }

            if (p.InferenceMs is < 0 or > InspectionDbRules.MaxInferenceMs)
            {
                throw Reject("inference time out of range");
            }

            if (!double.IsFinite(p.Scores.Patchcore) || !double.IsFinite(p.Scores.Segformer) || !double.IsFinite(p.Scores.Unetpp)
                || p.Scores.Patchcore < 0 || p.Scores.Segformer < 0 || p.Scores.Unetpp < 0)
            {
                throw Reject("score out of range");
            }

            // The type is named exactly for a DEFECT verdict with marked pixels, and it is one of the project's.
            var needsType = p.IsDefect && p.DefectPixels > 0;
            if (needsType != p.DefectType.HasValue)
            {
                throw Reject("defect type does not match the verdict");
            }

            if (p.DefectType is { } type && !_classIndexes.Contains(type))
            {
                throw Reject("unknown defect type");
            }

            if ((p.DefectPixels > 0) != (p.MaskPng is not null))
            {
                throw Reject("defect map does not match the pixels");
            }

            if (p.MaskPng is null)
            {
                return null;
            }

            byte[] png;
            try
            {
                png = p.GetMaskBytes()!;
            }
            catch (FormatException)
            {
                throw Reject("defect map is not base64");
            }

            var buffer = ArrayPool<byte>.Shared.Rent(MapSize);
            try
            {
                if (!MaskCodec.TryDecodeInto(png, buffer))
                {
                    throw Reject("defect map is not a 512x512 one-channel PNG");
                }

                ReadOnlySpan<byte> map = buffer.AsSpan(0, MapSize);
                if (map.IndexOfAnyExcept(_allowedMapValues) >= 0)
                {
                    throw Reject("defect map has a class the project does not have");
                }

                if (MapSize - map.Count((byte)0) != p.DefectPixels)
                {
                    throw Reject("defect map does not match the pixel count");
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }

            return png;
        }

        /// <summary>
        /// Files first, then the row. When the Champion changed meanwhile, the image is predicted
        /// again with the new one and recorded once more; the same image key is used, so the image
        /// is recorded at most once.
        /// </summary>
        private async Task<InspectionResult> PersistAsync(InspectionResult result, string? originalName, CancellationToken cancellationToken)
        {
            var storageKey = Project.StorageKey;
            var imageKey = Guid.NewGuid();
            var workPath = ProjectPaths.Inspection(storageKey, imageKey);
            var maskPath = ProjectPaths.InspectionMask(storageKey, imageKey);
            var work = result.WorkPng!;

            try
            {
                await _service._store.WriteNewAsync(workPath, work, cancellationToken).ConfigureAwait(false);
                if (result.MaskPng is not null)
                {
                    await _service._store.WriteNewAsync(maskPath, result.MaskPng, cancellationToken).ConfigureAwait(false);
                }
            }
            catch (StorageException ex)
            {
                // A full or unusable disk will not get better for the next image.
                _service._logger.InspectionStorageFailed(nameof(PersistAsync), ex);
                CleanUp(workPath, maskPath);
                return InspectionResult.Stop(result.Source, originalName, InspectionStatus.StorageFailed);
            }
            catch
            {
                // Cancelled while writing: no row exists yet, so the files go.
                CleanUp(workPath, maskPath);
                throw;
            }

            for (var attempt = 0; ; attempt++)
            {
                var row = new NewInspection(
                    Project.ProjectId,
                    imageKey,
                    result.MaskPng is not null,
                    (InspectionDbSource)(byte)result.Source,
                    result.Source == InspectionSource.Folder ? originalName : null,
                    result.ModelKey,
                    result.IsDefect,
                    result.DefectProbability,
                    result.Threshold,
                    result.DefectClassIndex is { } index ? (byte)index : null,
                    result.PatchcoreScore,
                    result.SegformerScore,
                    result.UnetppScore,
                    result.DefectPixels,
                    result.ServerMs);

                if (_service.CopyToken(nameof(PersistAsync)) is not { } current)
                {
                    CleanUp(workPath, maskPath);
                    return InspectionResult.Stop(result.Source, originalName, InspectionStatus.NotAuthorized);
                }

                AddInspectionRecord record;
                try
                {
                    // Not cancelled, and the files are kept when the call fails: the row may have
                    // been committed before the failure reached us. A file without a row only
                    // takes up space; a row without its files would be a broken record.
                    record = await _service._repository.AddInspectionAsync(current.Token, row, CancellationToken.None).ConfigureAwait(false);
                }
                finally
                {
                    SessionContext.Zero(current.Token);
                }

                switch (record.Status)
                {
                    case InspectionDbStatus.Done:
                        foreach (var removed in record.Removed)
                        {
                            _service.DeleteLeftover(ProjectPaths.Inspection(storageKey, removed.ImageKey));
                            if (removed.HasMask)
                            {
                                _service.DeleteLeftover(ProjectPaths.InspectionMask(storageKey, removed.ImageKey));
                            }
                        }

                        return result with { ImageKey = imageKey, IsRecorded = true, InspectionId = record.InspectionId, FileName = originalName };

                    case InspectionDbStatus.AlreadyRecorded:
                        // Recorded by an earlier call whose answer was lost: the files belong to that row only if
                        // it is this key, which is what the database says. Never retried with a new key.
                        _service._logger.InspectionAlreadyRecorded(Project.ProjectId);
                        return result with { ImageKey = imageKey, IsRecorded = true, FileName = originalName };

                    case InspectionDbStatus.NotChampion when attempt == 0:
                        try
                        {
                            await ReopenAsync("champion changed", cancellationToken).ConfigureAwait(false);
                            var again = await PredictAsync(work, cancellationToken).ConfigureAwait(false);
                            var rebuilt = Build(again, work, result.Source, result.FileName, _service._time.GetTimestamp());
                            _service.DeleteLeftover(maskPath);
                            if (rebuilt.MaskPng is not null)
                            {
                                await _service._store.WriteNewAsync(maskPath, rebuilt.MaskPng, cancellationToken).ConfigureAwait(false);
                            }

                            result = rebuilt with { TotalMs = result.TotalMs };
                        }
                        catch (StorageException ex)
                        {
                            _service._logger.InspectionStorageFailed(nameof(PersistAsync), ex);
                            CleanUp(workPath, maskPath);
                            return InspectionResult.Stop(result.Source, originalName, InspectionStatus.StorageFailed);
                        }
                        catch
                        {
                            CleanUp(workPath, maskPath);
                            throw;
                        }

                        continue;

                    case InspectionDbStatus.NotChampion:
                        _service._logger.InspectionNotRecorded(InspectionStatus.ChampionChanged);
                        CleanUp(workPath, maskPath);
                        return InspectionResult.Stop(result.Source, originalName, InspectionStatus.ChampionChanged);

                    case InspectionDbStatus.InvalidInput:
                        _service._logger.InspectionNotRecorded(InspectionStatus.InvalidInput);
                        CleanUp(workPath, maskPath);
                        return InspectionResult.Skip(result.Source, originalName, ImageRejection.NotStored);

                    default:
                        // Session ended, project archived or deleted, no Champion: nothing more can be recorded.
                        var refusal = ToStatus(record.Status);
                        _service._logger.InspectionNotRecorded(refusal);
                        CleanUp(workPath, maskPath);
                        return InspectionResult.Stop(result.Source, originalName, refusal);
                }
            }
        }

        private void CleanUp(string workPath, string maskPath)
        {
            _service.DeleteLeftover(workPath);
            _service.DeleteLeftover(maskPath);
        }
    }
}
