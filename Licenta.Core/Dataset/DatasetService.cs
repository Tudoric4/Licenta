using System.Globalization;
using System.Security.Cryptography;
using Licenta.Core.Auth;
using Licenta.Core.Data;
using Licenta.Core.Logging;
using Licenta.Core.Storage;
using Microsoft.Extensions.Logging;

namespace Licenta.Core.Dataset;

/// <summary>
/// Import, labels, deletion and masks. Order of work everywhere (docs/dataset.md): a file is
/// written before its database row exists and deleted after the row is gone, so a row always
/// has its files.
/// </summary>
internal sealed class DatasetService : IDatasetService
{
    private const int MaxFolderDepth = 8;
    private const int MaxReportedRejections = 20;

    /// <summary>A 512×512 PNG is well below this; anything larger is not a working copy.</summary>
    private const long MaxWorkFileBytes = 8L * 1024 * 1024;

    private static readonly string[] ImageExtensions = [".jpg", ".jpeg", ".png", ".bmp", ".webp"];

    private readonly IDatasetRepository _repository;
    private readonly IProjectStore _store;
    private readonly SessionContext _session;
    private readonly TimeProvider _time;
    private readonly ILogger<DatasetService> _logger;

    public DatasetService(IDatasetRepository repository, IProjectStore store, SessionContext session, TimeProvider time, ILogger<DatasetService> logger)
    {
        _repository = repository ?? throw new ArgumentNullException(nameof(repository));
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _session = session ?? throw new ArgumentNullException(nameof(session));
        _time = time ?? throw new ArgumentNullException(nameof(time));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    private enum Outcome
    {
        Imported,
        Duplicate,
        Rejected,
        Stop,
    }

    public async Task<ImageListResult> ListImagesAsync(int projectId, CancellationToken cancellationToken = default)
    {
        if (DatasetCalls.CopyAdminSession(_session, _logger, nameof(ListImagesAsync)) is not { } current)
        {
            return new ImageListResult(DatasetStatus.NotAuthorized, []);
        }

        try
        {
            return await ListAllAsync(current.Token, projectId, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            SessionContext.Zero(current.Token);
        }
    }

    public Task<IReadOnlyList<string>> FindImageFilesAsync(string folder, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(folder);
        return Task.Run<IReadOnlyList<string>>(
            () =>
            {
                var found = new List<string>();
                try
                {
                    var options = new EnumerationOptions
                    {
                        RecurseSubdirectories = true,
                        MaxRecursionDepth = MaxFolderDepth,
                        IgnoreInaccessible = true,

                        // Links are not followed: the folder the user chose is the limit.
                        AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.Hidden | FileAttributes.System,
                    };

                    foreach (var file in Directory.EnumerateFiles(folder, "*", options))
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (Array.Exists(ImageExtensions, e => file.EndsWith(e, StringComparison.OrdinalIgnoreCase)))
                        {
                            found.Add(file);
                        }
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or System.Security.SecurityException)
                {
                    // What was found before the failure is still offered.
                }

                // A stable order: the part an image gets depends on what was imported before it.
                found.Sort(StringComparer.Ordinal);
                if (found.Count > IDatasetService.MaxFilesPerImport)
                {
                    found.RemoveRange(IDatasetService.MaxFilesPerImport, found.Count - IDatasetService.MaxFilesPerImport);
                }

                return found;
            },
            cancellationToken);
    }

    public Task<ImportResult> ImportFilesAsync(
        ProjectInfo project,
        IReadOnlyList<string> files,
        ImageLabel label,
        IProgress<ImportProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(files);
        if (files.Count > IDatasetService.MaxFilesPerImport)
        {
            return Task.FromResult(new ImportResult(DatasetStatus.InvalidInput, 0, 0, 0, 0, 0, Cancelled: false));
        }

        return ImportAsync(
            project,
            files.Count,
            label,
            ImageSource.File,
            async (index, ct) =>
            {
                var path = files[index];
                var content = await ReadSourceAsync(path, ct).ConfigureAwait(false);
                return (content, OriginalNames.Sanitize(path));
            },
            progress,
            cancellationToken);
    }

    public async Task<ImportResult> ImportFrameAsync(ProjectInfo project, CameraFrame frame, ImageLabel label, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(frame);

        var png = await Task.Run(() => ImageProcessor.EncodeFrame(frame), cancellationToken).ConfigureAwait(false);
        if (png is null)
        {
            return new ImportResult(DatasetStatus.InvalidInput, 0, 0, 0, 0, 0, Cancelled: false);
        }

        // The name is what the user reads in the list: the time on their own clock, not UTC.
        var name = string.Create(CultureInfo.InvariantCulture, $"camera-{_time.GetLocalNow():yyyyMMdd-HHmmss}.png");
        return await ImportAsync(
            project,
            1,
            label,
            ImageSource.Camera,
            (_, _) => Task.FromResult<(byte[]?, string)>((png, name)),
            progress: null,
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<ImageUpdateResult> SetLabelAsync(ProjectInfo project, DatasetImage image, ImageLabel label, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(image);
        if (DatasetCalls.CopyAdminSession(_session, _logger, nameof(SetLabelAsync)) is not { } current)
        {
            return new ImageUpdateResult(DatasetStatus.NotAuthorized, null);
        }

        try
        {
            var record = await _repository.SetImageLabelAsync(current.Token, image.ImageId, label, CancellationToken.None).ConfigureAwait(false);
            var status = Map(record.Status, nameof(SetLabelAsync), current.User.UserId);
            if (status != DatasetStatus.Done)
            {
                return new ImageUpdateResult(status, null);
            }

            if (record.MaskKey is { } removedMask)
            {
                DeleteLeftover(ProjectPaths.Mask(project.StorageKey, removedMask), nameof(SetLabelAsync));
            }

            _logger.ImageChanged(image.ImageId, project.ProjectId, label == ImageLabel.Ok ? "label ok" : "label defect", current.User.UserId);
            var updated = label == ImageLabel.Ok
                ? image with { Label = label, MaskKey = null, DefectPixels = 0 }
                : image with { Label = label };
            return new ImageUpdateResult(DatasetStatus.Done, updated);
        }
        finally
        {
            SessionContext.Zero(current.Token);
        }
    }

    public async Task<DatasetStatus> DeleteImageAsync(ProjectInfo project, DatasetImage image, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(image);
        if (DatasetCalls.CopyAdminSession(_session, _logger, nameof(DeleteImageAsync)) is not { } current)
        {
            return DatasetStatus.NotAuthorized;
        }

        try
        {
            var record = await _repository.DeleteImageAsync(current.Token, image.ImageId, CancellationToken.None).ConfigureAwait(false);
            var status = Map(record.Status, nameof(DeleteImageAsync), current.User.UserId);
            if (status != DatasetStatus.Done)
            {
                return status;
            }

            // The keys come from the database, which is what decided the row is gone.
            if (record is { StorageKey: { } storageKey, FileKey: { } fileKey, Format: { } format })
            {
                DeleteLeftover(ProjectPaths.Original(storageKey, fileKey, format), nameof(DeleteImageAsync));
                DeleteLeftover(ProjectPaths.Work(storageKey, fileKey), nameof(DeleteImageAsync));
                if (record.MaskKey is { } maskKey)
                {
                    DeleteLeftover(ProjectPaths.Mask(storageKey, maskKey), nameof(DeleteImageAsync));
                }
            }

            _logger.ImageChanged(image.ImageId, project.ProjectId, "deleted", current.User.UserId);
            return DatasetStatus.Done;
        }
        finally
        {
            SessionContext.Zero(current.Token);
        }
    }

    public async Task<byte[]?> ReadWorkImageAsync(ProjectInfo project, DatasetImage image, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(image);
        if (!_session.IsInRole(Role.Admin))
        {
            return null;
        }

        try
        {
            return await _store.ReadAsync(ProjectPaths.Work(project.StorageKey, image.FileKey), MaxWorkFileBytes, cancellationToken).ConfigureAwait(false);
        }
        catch (StorageException)
        {
            // The list shows the image without a picture; the files may be on another computer.
            return null;
        }
    }

    public async Task<MaskResult> LoadMaskAsync(ProjectInfo project, DatasetImage image, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(image);
        var empty = new byte[MaskDocument.Size * MaskDocument.Size];
        if (!_session.IsInRole(Role.Admin))
        {
            return new MaskResult(DatasetStatus.NotAuthorized, empty);
        }

        if (image.MaskKey is not { } maskKey)
        {
            return new MaskResult(DatasetStatus.Done, empty);
        }

        try
        {
            var png = await _store.ReadAsync(ProjectPaths.Mask(project.StorageKey, maskKey), MaskCodec.MaxFileBytes, cancellationToken).ConfigureAwait(false);
            if (MaskCodec.TryDecode(png, byte.MaxValue, out var pixels))
            {
                return new MaskResult(DatasetStatus.Done, pixels);
            }
        }
        catch (StorageException)
        {
            // Reported below.
        }

        _logger.DatasetMaskUnreadable(image.ImageId);
        return new MaskResult(DatasetStatus.StorageFailed, empty);
    }

    public async Task<ImageUpdateResult> SaveMaskAsync(ProjectInfo project, DatasetImage image, ReadOnlyMemory<byte> pixels, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(image);
        if (pixels.Length != MaskDocument.Size * MaskDocument.Size)
        {
            return new ImageUpdateResult(DatasetStatus.InvalidInput, null);
        }

        if (image.Label != ImageLabel.Defect)
        {
            return new ImageUpdateResult(DatasetStatus.Conflict, null);
        }

        if (DatasetCalls.CopyAdminSession(_session, _logger, nameof(SaveMaskAsync)) is not { } current)
        {
            return new ImageUpdateResult(DatasetStatus.NotAuthorized, null);
        }

        try
        {
            var (defectPixels, png) = await Task.Run(
                () =>
                {
                    var span = pixels.Span;
                    var count = span.Length - span.Count((byte)0);
                    return (count, count == 0 ? null : MaskCodec.Encode(span));
                },
                cancellationToken).ConfigureAwait(false);

            if (png is null)
            {
                // Nothing is marked: there is no annotation to keep.
                var removed = await _repository.DeleteAnnotationAsync(current.Token, image.ImageId, CancellationToken.None).ConfigureAwait(false);
                var removeStatus = Map(removed.Status, nameof(SaveMaskAsync), current.User.UserId);
                if (removeStatus != DatasetStatus.Done)
                {
                    return new ImageUpdateResult(removeStatus, null);
                }

                if (removed.MaskKey is { } removedKey)
                {
                    DeleteLeftover(ProjectPaths.Mask(project.StorageKey, removedKey), nameof(SaveMaskAsync));
                }

                _logger.ImageChanged(image.ImageId, project.ProjectId, "mask removed", current.User.UserId);
                return new ImageUpdateResult(DatasetStatus.Done, image with { MaskKey = null, DefectPixels = 0 });
            }

            // A new key every time: the stored mask is never overwritten, so a failure half-way
            // leaves the previous mask and its row intact.
            var maskKey = Guid.NewGuid();
            var path = ProjectPaths.Mask(project.StorageKey, maskKey);
            try
            {
                await _store.WriteNewAsync(path, png, cancellationToken).ConfigureAwait(false);
            }
            catch (StorageException ex)
            {
                _logger.DatasetStorageFailed(nameof(SaveMaskAsync), ex);
                return new ImageUpdateResult(DatasetStatus.StorageFailed, null);
            }

            // Not cancelled, and the new file is kept if the call fails: the row may have been
            // committed before the failure reached us (see ImportOneAsync).
            var record = await _repository.SaveAnnotationAsync(current.Token, image.ImageId, maskKey, SHA256.HashData(png), defectPixels, CancellationToken.None).ConfigureAwait(false);

            var status = Map(record.Status, nameof(SaveMaskAsync), current.User.UserId);
            if (status != DatasetStatus.Done)
            {
                DeleteLeftover(path, nameof(SaveMaskAsync));
                return new ImageUpdateResult(status, null);
            }

            if (record.MaskKey is { } previous && previous != maskKey)
            {
                DeleteLeftover(ProjectPaths.Mask(project.StorageKey, previous), nameof(SaveMaskAsync));
            }

            _logger.ImageChanged(image.ImageId, project.ProjectId, "mask saved", current.User.UserId);
            return new ImageUpdateResult(DatasetStatus.Done, image with { MaskKey = maskKey, DefectPixels = defectPixels });
        }
        finally
        {
            SessionContext.Zero(current.Token);
        }
    }

    /// <summary>The whole file, or null when it cannot be read or has a size no image may have.</summary>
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

    private async Task<ImageListResult> ListAllAsync(byte[] token, int projectId, CancellationToken cancellationToken)
    {
        var all = new List<DatasetImage>();
        long after = 0;
        while (true)
        {
            var page = await _repository.ListImagesAsync(token, projectId, after, DatasetRules.ImagePageSize, cancellationToken).ConfigureAwait(false);
            var status = DatasetCalls.ToStatus(page.Status);
            if (status != DatasetStatus.Done)
            {
                return new ImageListResult(status, []);
            }

            all.AddRange(page.Images);
            if (page.Images.Count < DatasetRules.ImagePageSize)
            {
                return new ImageListResult(DatasetStatus.Done, all);
            }

            var last = page.Images[^1].ImageId;
            if (last <= after)
            {
                throw new DataAccessException(
                    "Database call app.usp_Images_List returned a result that does not match the contract.",
                    new InvalidDataException("The page is not ordered by image id."));
            }

            after = last;
        }
    }

    private async Task<ImportResult> ImportAsync(
        ProjectInfo project,
        int total,
        ImageLabel label,
        ImageSource source,
        Func<int, CancellationToken, Task<(byte[]? Content, string Name)>> read,
        IProgress<ImportProgress>? progress,
        CancellationToken cancellationToken)
    {
        if (DatasetCalls.CopyAdminSession(_session, _logger, nameof(ImportAsync)) is not { } current)
        {
            return new ImportResult(DatasetStatus.NotAuthorized, 0, 0, 0, 0, 0, Cancelled: false);
        }

        int imported = 0, test = 0, nearDuplicates = 0, duplicates = 0, rejected = 0;
        var reasons = new List<ImageRejection>();
        var status = DatasetStatus.Done;
        var cancelled = false;

        try
        {
            var existing = await ListAllAsync(current.Token, project.ProjectId, cancellationToken).ConfigureAwait(false);
            if (existing.Status != DatasetStatus.Done)
            {
                return new ImportResult(existing.Status, 0, 0, 0, 0, 0, Cancelled: false);
            }

            var planner = new SplitPlanner(project.TestPercent, existing.Images);
            var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var image in existing.Images)
            {
                known.Add(image.Sha256);
            }

            for (var index = 0; index < total; index++)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    cancelled = true;
                    break;
                }

                Outcome outcome;
                ImageRejection reason;
                SplitDecision decision;
                try
                {
                    var (content, name) = await read(index, cancellationToken).ConfigureAwait(false);
                    (outcome, reason, decision, status) = content switch
                    {
                        null => (Outcome.Rejected, ImageRejection.Unreadable, default(SplitDecision), DatasetStatus.Done),
                        { Length: 0 } => (Outcome.Rejected, ImageRejection.FileSize, default(SplitDecision), DatasetStatus.Done),
                        _ => await ImportOneAsync(current.Token, project, planner, known, content, name, label, source, cancellationToken).ConfigureAwait(false),
                    };
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    cancelled = true;
                    break;
                }

                switch (outcome)
                {
                    case Outcome.Imported:
                        imported++;
                        test += decision.Split == DatasetSplit.Test ? 1 : 0;
                        nearDuplicates += decision.JoinedGroup ? 1 : 0;
                        break;
                    case Outcome.Duplicate:
                        duplicates++;
                        break;
                    case Outcome.Rejected:
                        rejected++;
                        if (reasons.Count < MaxReportedRejections)
                        {
                            reasons.Add(reason);
                        }

                        break;
                }

                progress?.Report(new ImportProgress(index + 1, total));
                if (outcome == Outcome.Stop)
                {
                    break;
                }
            }

            _logger.ImportFinished(project.ProjectId, current.User.UserId, imported, test, duplicates, rejected, cancelled);
            return new ImportResult(status, imported, test, nearDuplicates, duplicates, rejected, cancelled) { RejectionReasons = reasons };
        }
        finally
        {
            SessionContext.Zero(current.Token);
        }
    }

    private async Task<(Outcome Outcome, ImageRejection Reason, SplitDecision Decision, DatasetStatus Status)> ImportOneAsync(
        byte[] token,
        ProjectInfo project,
        SplitPlanner planner,
        HashSet<string> known,
        byte[] content,
        string name,
        ImageLabel label,
        ImageSource source,
        CancellationToken cancellationToken)
    {
        // Hashing and decoding are CPU work: off the calling thread.
        var (sha, rejection, prepared) = await Task.Run<(byte[] Sha, ImageRejection Rejection, PreparedImage? Prepared)>(
            () =>
            {
                var hash = SHA256.HashData(content);
                if (known.Contains(Convert.ToHexString(hash)))
                {
                    return (hash, ImageRejection.None, null);
                }

                var result = ImageProcessor.TryPrepare(content, project.Roi, out var image);
                return (hash, result, image);
            },
            cancellationToken).ConfigureAwait(false);

        var hex = Convert.ToHexString(sha);
        if (rejection != ImageRejection.None)
        {
            return (Outcome.Rejected, rejection, default, DatasetStatus.Done);
        }

        if (prepared is null)
        {
            return (Outcome.Duplicate, ImageRejection.None, default, DatasetStatus.Done);
        }

        var decision = planner.Plan(label, sha, prepared.PerceptualHash);
        var fileKey = Guid.NewGuid();
        var originalPath = ProjectPaths.Original(project.StorageKey, fileKey, prepared.Format);
        var workPath = ProjectPaths.Work(project.StorageKey, fileKey);

        try
        {
            await _store.WriteNewAsync(originalPath, content, cancellationToken).ConfigureAwait(false);
            await _store.WriteNewAsync(workPath, prepared.WorkPng, cancellationToken).ConfigureAwait(false);
        }
        catch (StorageException ex)
        {
            // A full or unusable disk will not get better for the next file.
            _logger.DatasetStorageFailed(nameof(ImportAsync), ex);
            DeleteLeftover(originalPath, nameof(ImportAsync));
            DeleteLeftover(workPath, nameof(ImportAsync));
            return (Outcome.Stop, ImageRejection.None, default, DatasetStatus.StorageFailed);
        }
        catch
        {
            // Cancelled while writing: no row exists yet, so the files go.
            DeleteLeftover(originalPath, nameof(ImportAsync));
            DeleteLeftover(workPath, nameof(ImportAsync));
            throw;
        }

        // The answer of the procedure arrives only after the row is committed. A call that is
        // interrupted (cancelled, connection lost) may therefore have stored the row: it is not
        // cancelled, and when it fails the files are kept. A file without a row only takes up
        // space; a row without its files would be a broken image.
        var record = await _repository.AddImageAsync(
            token,
            new NewImageRow(
                project.ProjectId,
                fileKey,
                prepared.Format,
                name,
                label,
                source,
                decision.Split,
                sha,
                prepared.PerceptualHash,
                decision.GroupKey,
                prepared.Width,
                prepared.Height,
                content.LongLength),
            CancellationToken.None).ConfigureAwait(false);

        if (record.Status == DatasetDbStatus.Done)
        {
            planner.Add(label, prepared.PerceptualHash, decision);
            known.Add(hex);
            return (Outcome.Imported, ImageRejection.None, decision, DatasetStatus.Done);
        }

        DeleteLeftover(originalPath, nameof(ImportAsync));
        DeleteLeftover(workPath, nameof(ImportAsync));
        switch (record.Status)
        {
            case DatasetDbStatus.Duplicate:
                // Added by someone else since the list was read.
                known.Add(hex);
                return (Outcome.Duplicate, ImageRejection.None, default, DatasetStatus.Done);
            case DatasetDbStatus.Conflict:
            case DatasetDbStatus.InvalidInput:
                _logger.DatasetRejectedValidatedInput(nameof(ImportAsync), record.Status.ToString());
                return (Outcome.Rejected, ImageRejection.NotStored, default, DatasetStatus.Done);
            default:
                // Session ended, project archived or deleted: nothing more can be added.
                return (Outcome.Stop, ImageRejection.None, default, DatasetCalls.ToStatus(record.Status));
        }
    }

    private DatasetStatus Map(DatasetDbStatus dbStatus, string operation, int actorUserId)
    {
        var status = DatasetCalls.ToStatus(dbStatus);
        if (status == DatasetStatus.NotAuthorized)
        {
            _logger.DatasetNotAuthorized(operation, actorUserId);
        }

        return status;
    }

    /// <summary>Deletes a file nothing refers to any more. Failing to is logged and otherwise harmless.</summary>
    private void DeleteLeftover(string relativePath, string operation)
    {
        try
        {
            _store.Delete(relativePath);
        }
        catch (StorageException ex)
        {
            _logger.DatasetLeftoverFile(operation, ex);
        }
    }
}
