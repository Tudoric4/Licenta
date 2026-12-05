using System.Security.Cryptography;
using Licenta.Core.Auth;
using Licenta.Core.Data;
using Licenta.Core.Dataset;
using Licenta.Core.Inspection;
using Licenta.Core.Logging;
using Licenta.Core.Storage;
using Microsoft.Extensions.Logging;

namespace Licenta.Core.Feedback;

/// <summary>
/// Feedback on recorded inspections (docs/feedback.md, "IFeedbackService"). The working copy of
/// the inspection is copied into the dataset under a new key: the files are written before the
/// row exists, and deleted again when the row is not written or the picture is not added, so an
/// image row always has its files. The database decides everything that matters (session, the
/// part of the dataset, the link with the inspection); this class only prepares what it cannot
/// compute itself: the hashes and the marked defect.
/// </summary>
internal sealed class FeedbackService : IFeedbackService
{
    private const int MaskLength = DatasetRules.WorkSize * DatasetRules.WorkSize;

    private readonly IFeedbackRepository _feedback;
    private readonly IInspectionRepository _inspections;
    private readonly IProjectStore _store;
    private readonly SessionContext _session;
    private readonly ILogger<FeedbackService> _logger;

    public FeedbackService(
        IFeedbackRepository feedback,
        IInspectionRepository inspections,
        IProjectStore store,
        SessionContext session,
        ILogger<FeedbackService> logger)
    {
        _feedback = feedback ?? throw new ArgumentNullException(nameof(feedback));
        _inspections = inspections ?? throw new ArgumentNullException(nameof(inspections));
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _session = session ?? throw new ArgumentNullException(nameof(session));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <inheritdoc/>
    /// <exception cref="OperationCanceledException">Cancelled before the database call was sent; nothing was recorded and no file is left.</exception>
    /// <exception cref="DataAccessException">The database call failed; the feedback may have been recorded, so the files are kept.</exception>
    public Task<FeedbackResult> SubmitAsync(InspectionProject project, InspectionResult result, FeedbackLabel label, byte[]? maskPng = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(result);

        // Everything, from reading the stored picture to the database call, on the thread pool:
        // the caller is the interface thread.
        return Task.Run(() => SubmitCoreAsync(project, result, label, maskPng, cancellationToken), cancellationToken);
    }

    private static FeedbackResult Refused(FeedbackStatus status) => new(status);

    private static FeedbackOutcome ToOutcome(FeedbackDbOutcome outcome) => outcome switch
    {
        FeedbackDbOutcome.Added => FeedbackOutcome.Added,
        FeedbackDbOutcome.SameContent => FeedbackOutcome.SameContent,
        FeedbackDbOutcome.NearTestImage => FeedbackOutcome.NearTestImage,
        _ => throw ContractViolation("Unexpected outcome."),
    };

    private static DataAccessException ContractViolation(string detail) => new(
        "Database call app.usp_Feedback_Add returned a result that does not match the contract.",
        new InvalidDataException(detail));

    private static Guid NewKey()
    {
        // The database refuses the zero key; a random one is never zero in practice, but checked.
        var key = Guid.NewGuid();
        while (key == Guid.Empty)
        {
            key = Guid.NewGuid();
        }

        return key;
    }

    private async Task<FeedbackResult> SubmitCoreAsync(InspectionProject project, InspectionResult result, FeedbackLabel label, byte[]? maskPng, CancellationToken cancellationToken)
    {
        if (!Enum.IsDefined(label)
            || result is not { IsRecorded: true, InspectionId: > 0 }
            || result.ImageKey == Guid.Empty
            || (label == FeedbackLabel.Ok && maskPng is not null))
        {
            return Refused(FeedbackStatus.InvalidInput);
        }

        var inspectionId = result.InspectionId!.Value;
        if (_session.CopySession() is not { } signedIn)
        {
            _logger.FeedbackNotAuthorized(nameof(SubmitAsync), null);
            return Refused(FeedbackStatus.NotAuthorized);
        }

        // Only the user is kept: the token is read again right before each call.
        var userId = signedIn.User.UserId;
        SessionContext.Zero(signedIn.Token);

        // 1. The stored working copy: never decoded before its size and header are checked.
        byte[] work;
        try
        {
            work = await _store.ReadAsync(ProjectPaths.Inspection(project.StorageKey, result.ImageKey), InspectionRules.MaxStoredFileBytes, cancellationToken).ConfigureAwait(false);
        }
        catch (StorageException ex)
        {
            _logger.FeedbackImageUnavailable(inspectionId, "not readable", ex);
            return Refused(FeedbackStatus.ImageUnavailable);
        }

        if (!StoredPng.IsWorkSized(work, InspectionRules.MaxStoredFileBytes))
        {
            _logger.FeedbackImageUnavailable(inspectionId, "not a working copy", null);
            return Refused(FeedbackStatus.ImageUnavailable);
        }

        // 2. The hashes the database compares with the dataset.
        var sha = SHA256.HashData(work);
        if (!ImageProcessor.TryHashWorkCopy(work, out var perceptualHash))
        {
            _logger.FeedbackImageUnavailable(inspectionId, "not decodable", null);
            return Refused(FeedbackStatus.ImageUnavailable);
        }

        // 3. The marked defect, re-encoded here: the bytes received are never written.
        PreparedMask? mask = null;
        if (label == FeedbackLabel.Defect && maskPng is not null)
        {
            var prepared = await PrepareMaskAsync(project.ProjectId, inspectionId, maskPng, cancellationToken).ConfigureAwait(false);
            if (prepared.Status != FeedbackStatus.Done)
            {
                return Refused(prepared.Status);
            }

            mask = prepared.Mask;
        }

        cancellationToken.ThrowIfCancellationRequested();

        // 4. Files first, then the row.
        var fileKey = NewKey();
        var written = new List<string>(3)
        {
            ProjectPaths.Original(project.StorageKey, fileKey, ImageFormat.Png),
            ProjectPaths.Work(project.StorageKey, fileKey),
        };
        if (mask is not null)
        {
            written.Add(ProjectPaths.Mask(project.StorageKey, mask.Key));
        }

        try
        {
            // A feedback picture has no other original than its working copy.
            await _store.WriteNewAsync(written[0], work, cancellationToken).ConfigureAwait(false);
            await _store.WriteNewAsync(written[1], work, cancellationToken).ConfigureAwait(false);
            if (mask is not null)
            {
                await _store.WriteNewAsync(written[2], mask.Png, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (StorageException ex)
        {
            _logger.FeedbackStorageFailed(ex);
            CleanUp(written);
            return Refused(FeedbackStatus.StorageFailed);
        }
        catch
        {
            // Cancelled while writing: no row exists yet, so the files go.
            CleanUp(written);
            throw;
        }

        var row = new NewFeedback(
            inspectionId,
            label == FeedbackLabel.Defect,
            fileKey,
            sha,
            unchecked((long)perceptualHash),
            work.LongLength,
            mask?.Key,
            mask?.Sha256,
            mask?.DefectPixels);

        if (_session.CopySession() is not { } current)
        {
            _logger.FeedbackNotAuthorized(nameof(SubmitAsync), userId);
            CleanUp(written);
            return Refused(FeedbackStatus.NotAuthorized);
        }

        AddFeedbackRecord record;
        try
        {
            // Not cancelled, and the files are kept when the call fails: the row may have been
            // committed before the failure reached us. A file without a row only takes up space;
            // an image row without its files would be a broken image.
            record = await _feedback.AddFeedbackAsync(current.Token, row, CancellationToken.None).ConfigureAwait(false);
        }
        catch (DataAccessException ex)
        {
            _logger.FeedbackOutcomeUnknown(inspectionId, ex);
            throw;
        }
        finally
        {
            SessionContext.Zero(current.Token);
        }

        return Interpret(record, project.ProjectId, inspectionId, label, current.User.UserId, written);
    }

    /// <summary>5. What the database answered; the files are deleted unless the picture is now an image of the dataset.</summary>
    private FeedbackResult Interpret(AddFeedbackRecord record, int projectId, long inspectionId, FeedbackLabel label, int userId, List<string> written)
    {
        FeedbackStatus status;
        switch (record.Status)
        {
            case FeedbackDbStatus.Done:
                if (record is not { Outcome: { } dbOutcome, PendingCount: >= 0 and var pending, RetrainThreshold: >= 0 and var threshold }
                    || (dbOutcome == FeedbackDbOutcome.Added) != record.ImageId.HasValue)
                {
                    // What the row is cannot be known: the files are kept, as for a failed call.
                    throw ContractViolation("The outcome or the queue is missing.");
                }

                var outcome = ToOutcome(dbOutcome);
                if (outcome != FeedbackOutcome.Added)
                {
                    // Recorded, but the picture is not in the dataset: nothing refers to the files.
                    CleanUp(written);
                }

                _logger.FeedbackRecorded(inspectionId, projectId, label, outcome, userId);
                return new FeedbackResult(FeedbackStatus.Done, outcome, pending, threshold);

            case FeedbackDbStatus.Unauthorized:
                status = FeedbackStatus.NotAuthorized;
                break;
            case FeedbackDbStatus.InvalidInput:
                status = FeedbackStatus.InvalidInput;
                break;
            case FeedbackDbStatus.Duplicate:
                status = FeedbackStatus.AlreadyGiven;
                break;
            case FeedbackDbStatus.NotFound:
                status = FeedbackStatus.NotFound;
                break;
            case FeedbackDbStatus.Conflict:
                status = FeedbackStatus.DatasetFull;
                break;
            case FeedbackDbStatus.Archived:
                status = FeedbackStatus.ProjectUnavailable;
                break;
            default:
                // Nothing was written for a refusal, whatever its number.
                CleanUp(written);
                throw ContractViolation("Unexpected status.");
        }

        _logger.FeedbackNotRecorded(inspectionId, status.ToString());
        CleanUp(written);
        return Refused(status);
    }

    /// <summary>
    /// Decodes the mask, checks it against the active defect types of the project and encodes it
    /// again. A mask without a marked pixel is "not marked" (Done without a mask).
    /// </summary>
    private async Task<(FeedbackStatus Status, PreparedMask? Mask)> PrepareMaskAsync(int projectId, long inspectionId, byte[] maskPng, CancellationToken cancellationToken)
    {
        if (maskPng.LongLength is 0 or > MaskCodec.MaxFileBytes)
        {
            _logger.FeedbackMaskRejected(inspectionId, "size");
            return (FeedbackStatus.InvalidInput, null);
        }

        var pixels = new byte[MaskLength];
        if (!MaskCodec.TryDecodeInto(maskPng, pixels))
        {
            _logger.FeedbackMaskRejected(inspectionId, "not a 512x512 one-channel PNG");
            return (FeedbackStatus.InvalidInput, null);
        }

        var marked = MaskLength - pixels.AsSpan().Count((byte)0);
        if (marked == 0)
        {
            return (FeedbackStatus.Done, null);
        }

        if (_session.CopySession() is not { } current)
        {
            _logger.FeedbackNotAuthorized(nameof(PrepareMaskAsync), null);
            return (FeedbackStatus.NotAuthorized, null);
        }

        ChampionRecord champion;
        try
        {
            champion = await _inspections.GetChampionAsync(current.Token, projectId, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            SessionContext.Zero(current.Token);
        }

        switch (champion.Status)
        {
            case InspectionDbStatus.Done:
                break;
            case InspectionDbStatus.Unauthorized:
                return (FeedbackStatus.NotAuthorized, null);
            case InspectionDbStatus.ProjectUnavailable or InspectionDbStatus.NoChampion:
                return (FeedbackStatus.ProjectUnavailable, null);
            default:
                throw new DataAccessException(
                    "Database call app.usp_Inspection_Champion_Get returned a result that does not match the contract.",
                    new InvalidDataException("Unexpected status."));
        }

        // Background and the project's defect types only. A type deactivated since the model was
        // loaded is not marked any more (the dataset holds active types only): its pixels are
        // cleared, so a user who drew with it is not refused for a change he cannot see.
        var known = new bool[byte.MaxValue + 1];
        var active = new bool[byte.MaxValue + 1];
        known[0] = true;
        active[0] = true;
        foreach (var type in champion.DefectTypes)
        {
            if (type.ClassIndex > 0)
            {
                known[type.ClassIndex] = true;
                active[type.ClassIndex] = type.IsActive;
            }
        }

        for (var i = 0; i < pixels.Length; i++)
        {
            var value = pixels[i];
            if (!known[value])
            {
                _logger.FeedbackMaskRejected(inspectionId, "a value that is not a defect type of the project");
                return (FeedbackStatus.InvalidInput, null);
            }

            if (!active[value])
            {
                pixels[i] = 0;
                marked--;
            }
        }

        if (marked == 0)
        {
            return (FeedbackStatus.Done, null);
        }

        var png = MaskCodec.Encode(pixels);
        return (FeedbackStatus.Done, new PreparedMask(NewKey(), png, SHA256.HashData(png), marked));
    }

    private void CleanUp(List<string> paths)
    {
        foreach (var path in paths)
        {
            try
            {
                _store.Delete(path);
            }
            catch (StorageException ex)
            {
                _logger.FeedbackLeftoverFile(ex);
            }
        }
    }

    /// <summary>A mask encoded by the application: its new key, the PNG, its SHA-256 and the marked pixels.</summary>
    private sealed record PreparedMask(Guid Key, byte[] Png, byte[] Sha256, int DefectPixels);
}
