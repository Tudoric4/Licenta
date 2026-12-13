using System.Data;
using Licenta.Core.Auth;
using Licenta.Core.Dataset;
using Microsoft.Data.SqlClient;

namespace Licenta.Core.Data;

/// <summary>Feedback on inspections and re-training from feedback (migrations 009 and 011, docs/feedback.md).</summary>
internal sealed partial class SqlAuthRepository : IFeedbackRepository
{
    // One character longer than the columns (see SqlAuthRepository.Dataset): a longer value
    // reaches the procedure whole and is refused, instead of being cut to a valid one.
    private const int FeedbackLabelParameterLength = 7;
    private const int RetrainingStateParameterLength = 10;
    private const int ReasonCodeParameterLength = FeedbackDbRules.MaxReasonCodeLength + 1;

    /// <summary>The feedback rows kept per project: no pending count or re-training can hold more.</summary>
    private const int MaxRetrainingFeedbackCount = 10_000;

    private const string FeedbackAddProcedure = "app.usp_Feedback_Add";
    private const string FeedbackUndoProcedure = "app.usp_Feedback_Undo";
    private const string RetrainingQueueListProcedure = "app.usp_Retraining_Queue_List";
    private const string RetrainingSetThresholdProcedure = "app.usp_Retraining_SetThreshold";
    private const string RetrainingBeginProcedure = "app.usp_Retraining_Begin";
    private const string RetrainingFinishProcedure = "app.usp_Retraining_Finish";
    private const string RetrainingCompleteProcedure = "app.usp_Retraining_Complete";
    private const string RetrainingListProcedure = "app.usp_Retraining_List";

    // The statuses each procedure can return (docs/feedback.md); any other is a contract violation.
    internal static readonly FeedbackDbStatus[] FeedbackAddStatuses =
    [
        FeedbackDbStatus.Done, FeedbackDbStatus.Unauthorized, FeedbackDbStatus.InvalidInput, FeedbackDbStatus.Duplicate,
        FeedbackDbStatus.NotFound, FeedbackDbStatus.Conflict, FeedbackDbStatus.Archived,
    ];

    internal static readonly FeedbackDbStatus[] FeedbackUndoStatuses =
    [
        FeedbackDbStatus.Done, FeedbackDbStatus.Unauthorized, FeedbackDbStatus.InvalidInput, FeedbackDbStatus.NotFound,
        FeedbackDbStatus.Conflict, FeedbackDbStatus.Archived, FeedbackDbStatus.InUse, FeedbackDbStatus.NotOwner,
    ];

    internal static readonly FeedbackDbStatus[] QueueListStatuses = [FeedbackDbStatus.Done, FeedbackDbStatus.Unauthorized];

    internal static readonly FeedbackDbStatus[] SetThresholdStatuses =
        [FeedbackDbStatus.Done, FeedbackDbStatus.Unauthorized, FeedbackDbStatus.InvalidInput, FeedbackDbStatus.NotFound, FeedbackDbStatus.Archived];

    internal static readonly FeedbackDbStatus[] BeginStatuses =
    [
        FeedbackDbStatus.Done, FeedbackDbStatus.Unauthorized, FeedbackDbStatus.InvalidInput, FeedbackDbStatus.NotFound,
        FeedbackDbStatus.Conflict, FeedbackDbStatus.Archived, FeedbackDbStatus.InUse,
    ];

    internal static readonly FeedbackDbStatus[] FinishStatuses =
        [FeedbackDbStatus.Done, FeedbackDbStatus.Unauthorized, FeedbackDbStatus.InvalidInput, FeedbackDbStatus.NotFound, FeedbackDbStatus.Conflict];

    internal static readonly FeedbackDbStatus[] CompleteStatuses =
    [
        FeedbackDbStatus.Done, FeedbackDbStatus.Unauthorized, FeedbackDbStatus.InvalidInput, FeedbackDbStatus.NotFound,
        FeedbackDbStatus.Conflict, FeedbackDbStatus.Archived,
    ];

    internal static readonly FeedbackDbStatus[] RetrainingListStatuses =
        [FeedbackDbStatus.Done, FeedbackDbStatus.Unauthorized, FeedbackDbStatus.InvalidInput, FeedbackDbStatus.NotFound];

    public Task<AddFeedbackRecord> AddFeedbackAsync(byte[] sessionToken, NewFeedback feedback, CancellationToken cancellationToken)
    {
        var tokenParameter = Token(sessionToken);
        ArgumentNullException.ThrowIfNull(feedback);
        var shaParameter = Sha256Parameter("@Sha256", feedback.Sha256);

        // A mask hash of the wrong length is a programming error, as for the image's own hash.
        var maskShaParameter = feedback.MaskSha256 is { } maskSha
            ? Sha256Parameter("@MaskSha256", maskSha)
            : new SqlParameter("@MaskSha256", SqlDbType.Binary, Sha256Length) { Value = DBNull.Value };

        // A deadlock victim is run once more (RunReaderAsync), with the same keys. That is right:
        // the victim's transaction was rolled back whole, so the second attempt cannot meet the
        // first one's image or feedback.
        return RunReaderAsync(
            FeedbackAddProcedure,
            p =>
            {
                p.Add(tokenParameter);
                p.Add(BigInt("@InspectionId", feedback.InspectionId));
                p.Add(VarChar("@Label", FeedbackLabelParameterLength, feedback.IsDefect ? "defect" : "ok"));
                p.Add(UniqueIdentifier("@FileKey", feedback.FileKey));
                p.Add(shaParameter);
                p.Add(BigInt("@PerceptualHash", feedback.PerceptualHash));
                p.Add(BigInt("@FileSize", feedback.FileSize));
                p.Add(new SqlParameter("@MaskKey", SqlDbType.UniqueIdentifier) { Value = (object?)feedback.MaskKey ?? DBNull.Value });
                p.Add(maskShaParameter);
                p.Add(NullableInt("@DefectPixels", feedback.DefectPixels));
            },
            async (reader, ct) =>
            {
                var status = await ReadFeedbackStatusAsync(reader, FeedbackAddStatuses, ct).ConfigureAwait(false);
                AddFeedbackRecord record;
                if (status == FeedbackDbStatus.Duplicate)
                {
                    // The feedback the inspection already has is named, and nothing else.
                    if (!AllNull(reader, "Outcome", "ImageId", "PendingCount", "RetrainThreshold"))
                    {
                        throw new InvalidDataException("A refused feedback came with values.");
                    }

                    record = CheckExistingFeedback(new AddFeedbackRecord(status, Required(reader, "FeedbackId", static (r, i) => r.GetInt64(i))));
                }
                else if (status != FeedbackDbStatus.Done)
                {
                    if (!AllNull(reader, "FeedbackId", "Outcome", "ImageId", "PendingCount", "RetrainThreshold"))
                    {
                        throw new InvalidDataException("A refused feedback came with values.");
                    }

                    record = new AddFeedbackRecord(status);
                }
                else
                {
                    var imageOrdinal = reader.GetOrdinal("ImageId");
                    record = CheckAddedFeedback(new AddFeedbackRecord(
                        status,
                        Required(reader, "FeedbackId", static (r, i) => r.GetInt64(i)),
                        (FeedbackDbOutcome)Required(reader, "Outcome", static (r, i) => r.GetByte(i)),
                        reader.IsDBNull(imageOrdinal) ? null : reader.GetInt64(imageOrdinal),
                        Required(reader, "PendingCount", static (r, i) => r.GetInt32(i)),
                        Required(reader, "RetrainThreshold", static (r, i) => r.GetInt32(i))));
                }

                await EndOfResultsAsync(reader, ct).ConfigureAwait(false);
                return record;
            },
            cancellationToken);
    }

    public Task<UndoFeedbackRecord> UndoFeedbackAsync(byte[] sessionToken, long inspectionId, long feedbackId, CancellationToken cancellationToken)
    {
        var tokenParameter = Token(sessionToken);

        // A deadlock victim is run once more (RunReaderAsync). That is right: the victim's
        // transaction was rolled back whole, and the call names the feedback, so the second
        // attempt can only meet the same one.
        return RunReaderAsync(
            FeedbackUndoProcedure,
            p =>
            {
                p.Add(tokenParameter);
                p.Add(BigInt("@InspectionId", inspectionId));
                p.Add(BigInt("@FeedbackId", feedbackId));
            },
            static async (reader, ct) =>
            {
                var status = await ReadFeedbackStatusAsync(reader, FeedbackUndoStatuses, ct).ConfigureAwait(false);
                UndoFeedbackRecord record;
                if (status != FeedbackDbStatus.Done)
                {
                    if (!AllNull(reader, "StorageKey", "FileKey", "Format", "MaskKey", "PendingCount", "RetrainThreshold"))
                    {
                        throw new InvalidDataException("A refused undo came with values.");
                    }

                    record = new UndoFeedbackRecord(status);
                }
                else
                {
                    var formatOrdinal = reader.GetOrdinal("Format");
                    record = CheckUndoneFeedback(new UndoFeedbackRecord(
                        status,
                        OptionalKey(reader, "StorageKey"),
                        OptionalKey(reader, "FileKey"),
                        reader.IsDBNull(formatOrdinal) ? null : ParseFormat(reader.GetString(formatOrdinal)),
                        OptionalKey(reader, "MaskKey"),
                        Required(reader, "PendingCount", static (r, i) => r.GetInt32(i)),
                        Required(reader, "RetrainThreshold", static (r, i) => r.GetInt32(i))));
                }

                await EndOfResultsAsync(reader, ct).ConfigureAwait(false);
                return record;
            },
            cancellationToken);
    }

    public Task<RetrainingQueueRecord> ListRetrainingQueueAsync(byte[] sessionToken, CancellationToken cancellationToken)
    {
        var tokenParameter = Token(sessionToken);
        return RunReaderAsync(
            RetrainingQueueListProcedure,
            p => p.Add(tokenParameter),
            static async (reader, ct) =>
            {
                var status = await ReadFeedbackStatusAsync(reader, QueueListStatuses, ct).ConfigureAwait(false);
                if (status != FeedbackDbStatus.Done)
                {
                    return new RetrainingQueueRecord(status, []);
                }

                await MoveToRowsAsync(reader, ct).ConfigureAwait(false);
                var projectId = reader.GetOrdinal("ProjectId");
                var name = reader.GetOrdinal("Name");
                var threshold = reader.GetOrdinal("RetrainThreshold");
                var pending = reader.GetOrdinal("PendingCount");
                var isDue = reader.GetOrdinal("IsDue");

                var rows = new List<RetrainingQueueRow>();
                while (await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    rows.Add(new RetrainingQueueRow(
                        reader.GetInt32(projectId),
                        reader.GetString(name),
                        reader.GetInt32(threshold),
                        reader.GetInt32(pending),
                        reader.GetBoolean(isDue)));
                }

                CheckRetrainingQueue(rows);
                return new RetrainingQueueRecord(status, rows);
            },
            cancellationToken);
    }

    public Task<FeedbackDbStatus> SetRetrainThresholdAsync(byte[] sessionToken, int projectId, int threshold, CancellationToken cancellationToken)
    {
        var tokenParameter = Token(sessionToken);
        return RunReaderAsync(
            RetrainingSetThresholdProcedure,
            p =>
            {
                p.Add(tokenParameter);
                p.Add(Int("@ProjectId", projectId));
                p.Add(Int("@Threshold", threshold));
            },
            static (reader, ct) => ReadFeedbackStatusAsync(reader, SetThresholdStatuses, ct),
            cancellationToken);
    }

    public Task<BeginRetrainingRecord> BeginRetrainingAsync(byte[] sessionToken, int projectId, RetrainingDbTrigger trigger, CancellationToken cancellationToken)
    {
        var tokenParameter = Token(sessionToken);

        // An unknown trigger is sent as its number and refused by the procedure (2).
        // A deadlock victim is run once more (RunReaderAsync): its transaction was rolled back
        // whole, so the second attempt finds the same pending feedback.
        return RunReaderAsync(
            RetrainingBeginProcedure,
            p =>
            {
                p.Add(tokenParameter);
                p.Add(Int("@ProjectId", projectId));
                p.Add(new SqlParameter("@Trigger", SqlDbType.TinyInt) { Value = (byte)trigger });
            },
            static async (reader, ct) =>
            {
                var status = await ReadFeedbackStatusAsync(reader, BeginStatuses, ct).ConfigureAwait(false);
                BeginRetrainingRecord record;
                if (status != FeedbackDbStatus.Done)
                {
                    if (!AllNull(reader, "RetrainingId", "FeedbackCount", "ChampionModelId", "ChampionVersion", "Seed", "MaxMissRatePermille"))
                    {
                        throw new InvalidDataException("A refused re-training came with values.");
                    }

                    record = new BeginRetrainingRecord(status);
                }
                else
                {
                    record = new BeginRetrainingRecord(
                        status,
                        ValidRetrainingId(Required(reader, "RetrainingId", static (r, i) => r.GetInt64(i))),
                        ValidCount(Required(reader, "FeedbackCount", static (r, i) => r.GetInt32(i)), MaxRetrainingFeedbackCount),
                        ValidModelId(Required(reader, "ChampionModelId", static (r, i) => r.GetInt64(i))),
                        ValidVersion(Required(reader, "ChampionVersion", static (r, i) => r.GetInt32(i))),
                        ValidCount(Required(reader, "Seed", static (r, i) => r.GetInt32(i))),

                        // NULL: the Champion's run used the automatic threshold rule (migration 010).
                        ValidMaxMissRate(Optional(reader, "MaxMissRatePermille", static (r, i) => r.GetInt16(i))));
                }

                await EndOfResultsAsync(reader, ct).ConfigureAwait(false);
                return record;
            },
            cancellationToken);
    }

    public Task<FeedbackDbStatus> FinishRetrainingAsync(byte[] sessionToken, long retrainingId, RetrainingDbState state, string? reasonCode, CancellationToken cancellationToken)
    {
        var tokenParameter = Token(sessionToken);

        // Every known state is sent as its text; the procedure accepts only failed and cancelled (2 otherwise).
        var stateText = RetrainingStateToDatabase(state);

        return RunReaderAsync(
            RetrainingFinishProcedure,
            p =>
            {
                p.Add(tokenParameter);
                p.Add(BigInt("@RetrainingId", retrainingId));
                p.Add(VarChar("@State", RetrainingStateParameterLength, stateText));
                // NVarChar: a non-ASCII character must reach the check, not be replaced by an ASCII lookalike.
                p.Add(NVarChar("@ReasonCode", ReasonCodeParameterLength, reasonCode));
            },
            static (reader, ct) => ReadFeedbackStatusAsync(reader, FinishStatuses, ct),
            cancellationToken);
    }

    public Task<CompleteRetrainingRecord> CompleteRetrainingAsync(byte[] sessionToken, CompletedRetraining retraining, CancellationToken cancellationToken)
    {
        var tokenParameter = Token(sessionToken);
        ArgumentNullException.ThrowIfNull(retraining);
        ArgumentNullException.ThrowIfNull(retraining.ChampionReport);

        return RunReaderAsync(
            RetrainingCompleteProcedure,
            p =>
            {
                p.Add(tokenParameter);
                p.Add(BigInt("@RetrainingId", retraining.RetrainingId));
                p.Add(BigInt("@ChallengerModelId", retraining.ChallengerModelId));
                p.Add(Int("@ChampionTruePositives", retraining.ChampionTruePositives));
                p.Add(Int("@ChampionFalseNegatives", retraining.ChampionFalseNegatives));
                p.Add(Int("@ChampionFalsePositives", retraining.ChampionFalsePositives));
                p.Add(Int("@ChampionTrueNegatives", retraining.ChampionTrueNegatives));

                // NULL when the AUROC could not be measured; outside smallint, the nearest limit (refused, 2).
                p.Add(retraining.ChampionAurocPermyriad is { } auroc
                    ? SmallIntClamped("@ChampionAurocPermyriad", auroc)
                    : new SqlParameter("@ChampionAurocPermyriad", SqlDbType.SmallInt) { Value = DBNull.Value });

                // nvarchar(max): the procedure checks the length (and refuses), nothing is cut here.
                p.Add(new SqlParameter("@ChampionReport", SqlDbType.NVarChar, -1) { Value = retraining.ChampionReport });
            },
            static async (reader, ct) =>
            {
                var status = await ReadFeedbackStatusAsync(reader, CompleteStatuses, ct).ConfigureAwait(false);
                var decisionOrdinal = reader.GetOrdinal("Decision");
                var reasonOrdinal = reader.GetOrdinal("ReasonCode");
                RetrainingDbDecision? decision = reader.IsDBNull(decisionOrdinal) ? null : ParseDecision(reader.GetString(decisionOrdinal));
                var reason = reader.IsDBNull(reasonOrdinal) ? null : reader.GetString(reasonOrdinal);

                if (status != FeedbackDbStatus.Done)
                {
                    CheckRefusedCompletion(status, decision, reason);
                    await EndOfResultsAsync(reader, ct).ConfigureAwait(false);
                    return new CompleteRetrainingRecord(status, null, reason, []);
                }

                CheckDecision(decision, reason);
                var removed = await ReadKeysAsync(reader, ct).ConfigureAwait(false);

                // Models are deleted only when the Champion changed.
                if (decision != RetrainingDbDecision.Promoted && removed.Count > 0)
                {
                    throw new InvalidDataException("Models were deleted although the Champion was kept.");
                }

                await EndOfResultsAsync(reader, ct).ConfigureAwait(false);
                return new CompleteRetrainingRecord(status, decision, reason, removed);
            },
            cancellationToken);
    }

    public Task<RetrainingListRecord> ListRetrainingsAsync(byte[] sessionToken, int projectId, CancellationToken cancellationToken)
    {
        var tokenParameter = Token(sessionToken);
        return RunReaderAsync(
            RetrainingListProcedure,
            p =>
            {
                p.Add(tokenParameter);
                p.Add(Int("@ProjectId", projectId));
            },
            static async (reader, ct) =>
            {
                var status = await ReadFeedbackStatusAsync(reader, RetrainingListStatuses, ct).ConfigureAwait(false);
                if (status != FeedbackDbStatus.Done)
                {
                    return new RetrainingListRecord(status, []);
                }

                await MoveToRowsAsync(reader, ct).ConfigureAwait(false);
                var c = RetrainingColumns.Of(reader);
                var rows = new List<RetrainingRow>();
                while (await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    // Never more than the contract's number: a broken list is not read to its end.
                    if (rows.Count >= FeedbackDbRules.ListedRetrainings)
                    {
                        throw new InvalidDataException("The re-training list is longer than the contract allows.");
                    }

                    rows.Add(ReadRetraining(reader, c));
                }

                CheckRetrainingList(rows);
                return new RetrainingListRecord(status, rows);
            },
            cancellationToken);
    }

    // ----- Reading -----

    /// <summary>The status row; a status the procedure cannot return is a contract violation.</summary>
    private static async Task<FeedbackDbStatus> ReadFeedbackStatusAsync(SqlDataReader reader, FeedbackDbStatus[] allowed, CancellationToken cancellationToken)
    {
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            throw new InvalidDataException("The procedure returned no row.");
        }

        return MapFeedbackStatus(Required(reader, "Status", static (r, i) => r.GetByte(i)), allowed);
    }

    /// <summary>The status of the procedure's number <paramref name="value"/>; a number it cannot return is a contract violation.</summary>
    internal static FeedbackDbStatus MapFeedbackStatus(byte value, FeedbackDbStatus[] allowed)
    {
        ArgumentNullException.ThrowIfNull(allowed);
        var status = (FeedbackDbStatus)value;
        return Array.IndexOf(allowed, status) >= 0 ? status : throw new InvalidDataException("The procedure returned a status its contract does not have.");
    }

    /// <summary>The single-row result has no second row and nothing follows it.</summary>
    private static async Task EndOfResultsAsync(SqlDataReader reader, CancellationToken cancellationToken)
    {
        if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            || await reader.NextResultAsync(cancellationToken).ConfigureAwait(false))
        {
            throw new InvalidDataException("The procedure returned more than its contract.");
        }
    }

    private static bool AllNull(SqlDataReader reader, params string[] columns)
    {
        foreach (var column in columns)
        {
            if (!reader.IsDBNull(reader.GetOrdinal(column)))
            {
                return false;
            }
        }

        return true;
    }

    private readonly record struct RetrainingColumns(
        int RetrainingId, int State, int Trigger, int FeedbackCount, int StartedAt, int FinishedAt, int StartedBy, int Decision,
        int ReasonCode, int ChampionVersion, int ChallengerVersion, int TestOkCount, int TestDefectCount,
        int ChampionTruePositives, int ChampionFalseNegatives, int ChampionFalsePositives, int ChampionTrueNegatives,
        int ChallengerTruePositives, int ChallengerFalseNegatives, int ChallengerFalsePositives, int ChallengerTrueNegatives)
    {
        public static RetrainingColumns Of(SqlDataReader reader) => new(
            reader.GetOrdinal("RetrainingId"),
            reader.GetOrdinal("State"),
            reader.GetOrdinal("Trigger"),
            reader.GetOrdinal("FeedbackCount"),
            reader.GetOrdinal("StartedAt"),
            reader.GetOrdinal("FinishedAt"),
            reader.GetOrdinal("StartedBy"),
            reader.GetOrdinal("Decision"),
            reader.GetOrdinal("ReasonCode"),
            reader.GetOrdinal("ChampionVersion"),
            reader.GetOrdinal("ChallengerVersion"),
            reader.GetOrdinal("TestOkCount"),
            reader.GetOrdinal("TestDefectCount"),
            reader.GetOrdinal("ChampionTruePositives"),
            reader.GetOrdinal("ChampionFalseNegatives"),
            reader.GetOrdinal("ChampionFalsePositives"),
            reader.GetOrdinal("ChampionTrueNegatives"),
            reader.GetOrdinal("ChallengerTruePositives"),
            reader.GetOrdinal("ChallengerFalseNegatives"),
            reader.GetOrdinal("ChallengerFalsePositives"),
            reader.GetOrdinal("ChallengerTrueNegatives"));
    }

    private static int? NullableInt32(SqlDataReader reader, int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetInt32(ordinal);

    private static RetrainingRow ReadRetraining(SqlDataReader reader, RetrainingColumns c) => CheckRetraining(new RetrainingRow(
        reader.GetInt64(c.RetrainingId),
        ParseRetrainingState(reader.GetString(c.State)),
        (RetrainingDbTrigger)reader.GetByte(c.Trigger),
        reader.GetInt32(c.FeedbackCount),
        Utc(reader.GetDateTime(c.StartedAt)),
        reader.IsDBNull(c.FinishedAt) ? null : Utc(reader.GetDateTime(c.FinishedAt)),
        reader.GetString(c.StartedBy),
        reader.IsDBNull(c.Decision) ? null : ParseDecision(reader.GetString(c.Decision)),
        reader.IsDBNull(c.ReasonCode) ? null : reader.GetString(c.ReasonCode),
        reader.GetInt32(c.ChampionVersion),
        NullableInt32(reader, c.ChallengerVersion),
        NullableInt32(reader, c.TestOkCount),
        NullableInt32(reader, c.TestDefectCount),
        NullableInt32(reader, c.ChampionTruePositives),
        NullableInt32(reader, c.ChampionFalseNegatives),
        NullableInt32(reader, c.ChampionFalsePositives),
        NullableInt32(reader, c.ChampionTrueNegatives),
        NullableInt32(reader, c.ChallengerTruePositives),
        NullableInt32(reader, c.ChallengerFalseNegatives),
        NullableInt32(reader, c.ChallengerFalsePositives),
        NullableInt32(reader, c.ChallengerTrueNegatives)));

    // ----- Checks of what the database returned (internal: unit-tested) -----

    /// <summary>A recorded feedback: an image exactly for Added, a pending count and threshold in range.</summary>
    internal static AddFeedbackRecord CheckAddedFeedback(AddFeedbackRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        if (record.Status != FeedbackDbStatus.Done
            || record.FeedbackId is not > 0
            || record.Outcome is not { } outcome
            || !Enum.IsDefined(outcome)
            || (outcome == FeedbackDbOutcome.Added) != record.ImageId.HasValue
            || record.ImageId is <= 0
            || record.PendingCount is not { } pending
            || pending is < 0 or > MaxRetrainingFeedbackCount
            || record.RetrainThreshold is not { } threshold
            || threshold is < 0 or > FeedbackDbRules.MaxRetrainThreshold
            || (outcome == FeedbackDbOutcome.Added && pending < 1))   // the picture just added is pending
        {
            throw new InvalidDataException("A recorded feedback breaks the contract.");
        }

        return record;
    }

    /// <summary>A feedback refused as a duplicate: the id of the feedback the inspection already has, and nothing else.</summary>
    internal static AddFeedbackRecord CheckExistingFeedback(AddFeedbackRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        if (record.Status != FeedbackDbStatus.Duplicate
            || record.FeedbackId is not > 0
            || record.Outcome.HasValue
            || record.ImageId.HasValue
            || record.PendingCount.HasValue
            || record.RetrainThreshold.HasValue)
        {
            throw new InvalidDataException("A feedback refused as a duplicate breaks the contract.");
        }

        return record;
    }

    /// <summary>
    /// A feedback taken back: the keys of the removed picture all together or none (a mask only
    /// with a picture; a feedback picture is always a PNG), a pending count and threshold in range.
    /// </summary>
    internal static UndoFeedbackRecord CheckUndoneFeedback(UndoFeedbackRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        var removed = record.FileKey.HasValue;
        if (record.Status != FeedbackDbStatus.Done
            || record.StorageKey.HasValue != removed
            || record.Format.HasValue != removed
            || (removed && record.Format != ImageFormat.Png)
            || (!removed && record.MaskKey.HasValue)
            || record.StorageKey == Guid.Empty
            || record.FileKey == Guid.Empty
            || record.MaskKey == Guid.Empty
            || record.PendingCount is not { } pending
            || pending is < 0 or > MaxRetrainingFeedbackCount
            || record.RetrainThreshold is not { } threshold
            || threshold is < 0 or > FeedbackDbRules.MaxRetrainThreshold)
        {
            throw new InvalidDataException("A feedback taken back breaks the contract.");
        }

        return record;
    }

    /// <summary>The queue: each project once, by name, with IsDue consistent with its numbers.</summary>
    internal static void CheckRetrainingQueue(IReadOnlyList<RetrainingQueueRow> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);
        var seen = new HashSet<int>();
        foreach (var row in rows)
        {
            ValidId(row.ProjectId);
            ValidName(row.Name, DatasetRules.ProjectNameMaxLength);
            if (!seen.Add(row.ProjectId)
                || row.RetrainThreshold is < 0 or > FeedbackDbRules.MaxRetrainThreshold
                || row.PendingCount is < 0 or > MaxRetrainingFeedbackCount
                // Due only when the threshold is set and reached (a live training can still make it not due).
                || (row.IsDue && (row.RetrainThreshold == 0 || row.PendingCount < row.RetrainThreshold)))
            {
                throw new InvalidDataException("The re-training queue breaks the contract.");
            }
        }
    }

    /// <summary>The list: newest first, each re-training once.</summary>
    internal static void CheckRetrainingList(IReadOnlyList<RetrainingRow> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);
        if (rows.Count > FeedbackDbRules.ListedRetrainings)
        {
            throw new InvalidDataException("The re-training list is longer than the contract allows.");
        }

        var previousId = long.MaxValue;
        var running = 0;
        foreach (var row in rows)
        {
            CheckRetraining(row);
            if (row.RetrainingId >= previousId || (row.State == RetrainingDbState.Running && ++running > 1))
            {
                throw new InvalidDataException("The re-training list is not in the contract's order.");
            }

            previousId = row.RetrainingId;
        }
    }

    /// <summary>One re-training, with every rule of the table's constraints verified again.</summary>
    internal static RetrainingRow CheckRetraining(RetrainingRow row)
    {
        ArgumentNullException.ThrowIfNull(row);
        ValidRetrainingId(row.RetrainingId);
        ValidCount(row.FeedbackCount, MaxRetrainingFeedbackCount);
        ValidVersion(row.ChampionVersion);
        ValidName(row.StartedBy, UsernameRules.MaxLength);
        if (!Enum.IsDefined(row.State) || !Enum.IsDefined(row.Trigger))
        {
            throw new InvalidDataException("A re-training has an unknown state or trigger.");
        }

        var running = row.State == RetrainingDbState.Running;
        if (running == row.FinishedAtUtc.HasValue
            || (row.FinishedAtUtc is { } finished && finished < row.StartedAtUtc))
        {
            throw new InvalidDataException("The times of a re-training disagree with its state.");
        }

        int?[] numbers =
        [
            row.ChallengerVersion, row.TestOkCount, row.TestDefectCount,
            row.ChampionTruePositives, row.ChampionFalseNegatives, row.ChampionFalsePositives, row.ChampionTrueNegatives,
            row.ChallengerTruePositives, row.ChallengerFalseNegatives, row.ChallengerFalsePositives, row.ChallengerTrueNegatives,
        ];

        if (row.State != RetrainingDbState.Done)
        {
            // Only a done re-training has numbers and a decision; only a failed one has a code of its own.
            if (row.Decision.HasValue
                || numbers.Any(static n => n.HasValue)
                || (row.State == RetrainingDbState.Failed) != row.ReasonCode is not null)
            {
                throw new InvalidDataException("A re-training that is not done has a decision or numbers.");
            }

            if (row.ReasonCode is { } code)
            {
                ValidErrorCode(code);
            }

            return row;
        }

        if (numbers.Any(static n => !n.HasValue))
        {
            throw new InvalidDataException("A done re-training is missing a number.");
        }

        ValidVersion(row.ChallengerVersion!.Value);
        var testOk = ValidCount(row.TestOkCount!.Value);
        var testDefect = ValidCount(row.TestDefectCount!.Value);
        var champion = new Matrix(row.ChampionTruePositives!.Value, row.ChampionFalseNegatives!.Value, row.ChampionFalsePositives!.Value, row.ChampionTrueNegatives!.Value);
        var challenger = new Matrix(row.ChallengerTruePositives!.Value, row.ChallengerFalseNegatives!.Value, row.ChallengerFalsePositives!.Value, row.ChallengerTrueNegatives!.Value);
        if (!champion.Covers(testOk, testDefect) || !challenger.Covers(testOk, testDefect))
        {
            throw new InvalidDataException("A confusion matrix of a re-training does not cover its test set.");
        }

        if (row.Decision != ExpectedDecision(champion, challenger, out var reason) || row.ReasonCode != reason)
        {
            throw new InvalidDataException("The decision of a re-training contradicts its numbers.");
        }

        return row;
    }

    /// <summary>A completion that was not done: a reason exactly for Conflict, one of the contract's, and no decision.</summary>
    internal static void CheckRefusedCompletion(FeedbackDbStatus status, RetrainingDbDecision? decision, string? reason)
    {
        var expectsReason = status == FeedbackDbStatus.Conflict;
        if (decision.HasValue
            || expectsReason != reason is not null
            || (reason is not null && reason is not (FeedbackDbRules.ReasonNotRunning or FeedbackDbRules.ReasonChallengerInvalid
                                                     or FeedbackDbRules.ReasonChampionChanged or FeedbackDbRules.ReasonTestSetChanged)))
        {
            throw new InvalidDataException("A refused completion breaks the contract.");
        }
    }

    /// <summary>A decision: promoted without a reason, kept with one of the two reasons.</summary>
    internal static void CheckDecision(RetrainingDbDecision? decision, string? reason)
    {
        var valid = decision switch
        {
            RetrainingDbDecision.Promoted => reason is null,
            RetrainingDbDecision.Kept => reason is FeedbackDbRules.ReasonMoreMissedDefects or FeedbackDbRules.ReasonNotBetter,
            _ => false,
        };

        if (!valid)
        {
            throw new InvalidDataException("The decision of a completion breaks the contract.");
        }
    }

    /// <summary>The promotion rule of docs/feedback.md, the same as CK_Retrainings_Decision.</summary>
    private static RetrainingDbDecision ExpectedDecision(Matrix champion, Matrix challenger, out string? reason)
    {
        if (challenger.FalseNegatives > champion.FalseNegatives)
        {
            reason = FeedbackDbRules.ReasonMoreMissedDefects;
            return RetrainingDbDecision.Kept;
        }

        if (challenger.Correct > champion.Correct)
        {
            reason = null;
            return RetrainingDbDecision.Promoted;
        }

        reason = FeedbackDbRules.ReasonNotBetter;
        return RetrainingDbDecision.Kept;
    }

    private readonly record struct Matrix(int TruePositives, int FalseNegatives, int FalsePositives, int TrueNegatives)
    {
        public long Correct => (long)TruePositives + TrueNegatives;

        public bool Covers(int testOk, int testDefect) =>
            TruePositives >= 0 && FalseNegatives >= 0 && FalsePositives >= 0 && TrueNegatives >= 0
            && (long)TruePositives + FalseNegatives == testDefect
            && (long)FalsePositives + TrueNegatives == testOk;
    }

    private static long ValidRetrainingId(long value) =>
        value > 0 ? value : throw new InvalidDataException("A re-training identifier is out of range.");

    // ----- Text values: exact, ordinal -----

    private static RetrainingDbState ParseRetrainingState(string value) => value switch
    {
        "running" => RetrainingDbState.Running,
        "done" => RetrainingDbState.Done,
        "failed" => RetrainingDbState.Failed,
        "cancelled" => RetrainingDbState.Cancelled,
        "abandoned" => RetrainingDbState.Abandoned,
        _ => throw new InvalidDataException("Unknown re-training state in the database."),
    };

    private static string RetrainingStateToDatabase(RetrainingDbState value) => value switch
    {
        RetrainingDbState.Running => "running",
        RetrainingDbState.Done => "done",
        RetrainingDbState.Failed => "failed",
        RetrainingDbState.Cancelled => "cancelled",
        RetrainingDbState.Abandoned => "abandoned",
        _ => throw new ArgumentOutOfRangeException(nameof(value), value, "Unknown re-training state."),
    };

    private static RetrainingDbDecision ParseDecision(string value) => value switch
    {
        "promoted" => RetrainingDbDecision.Promoted,
        "kept" => RetrainingDbDecision.Kept,
        _ => throw new InvalidDataException("Unknown re-training decision in the database."),
    };
}
