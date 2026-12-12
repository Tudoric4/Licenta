using System.Data;
using Licenta.Core.Auth;
using Microsoft.Data.SqlClient;

namespace Licenta.Core.Data;

/// <summary>Training runs and models (migrations 005 and 006, docs/antrenare.md).</summary>
internal sealed partial class SqlAuthRepository : ITrainingRepository
{
    // One character longer than the columns (see SqlAuthRepository.Dataset): a longer value
    // reaches the procedure whole and is refused, instead of being cut to a valid one.
    private const int RunStateParameterLength = 10;
    private const int ErrorCodeParameterLength = 41;
    private const int ErrorCodeMaxLength = 40;

    private const int MaxMissRatePermilleLimit = 200;
    private const int AurocPermyriadLimit = 10_000;

    /// <summary>2 GiB: the largest model file the contract allows.</summary>
    private const long MaxModelFileSize = 2L * 1024 * 1024 * 1024;

    /// <summary>The contract's limits: the newest 50 runs are listed; 3 archived models are kept besides the champion and the challenger.</summary>
    private const int MaxListedRuns = 50;
    private const int MaxArchivedModels = 3;

    /// <summary>A lease token is 32 random bytes, like a session token.</summary>
    internal const int LeaseTokenLength = 32;

    private const string StartRunProcedure = "app.usp_TrainingRuns_Start";
    private const string HeartbeatRunProcedure = "app.usp_TrainingRuns_Heartbeat";
    private const string FinishRunProcedure = "app.usp_TrainingRuns_Finish";
    private const string CompleteRunProcedure = "app.usp_TrainingRuns_Complete";
    private const string ListRunsProcedure = "app.usp_TrainingRuns_List";
    private const string ListModelsProcedure = "app.usp_Models_List";
    private const string GetModelProcedure = "app.usp_Models_Get";
    private const string SetChampionProcedure = "app.usp_Models_SetChampion";

    // The statuses each procedure can return (docs/antrenare.md); any other is a contract violation.
    private static readonly DatasetDbStatus[] WriteStatuses =
        [DatasetDbStatus.Done, DatasetDbStatus.Unauthorized, DatasetDbStatus.InvalidInput, DatasetDbStatus.NotFound, DatasetDbStatus.Conflict, DatasetDbStatus.Archived];

    /// <summary>Only a start can be refused because the project is being trained by an application that is alive.</summary>
    private static readonly DatasetDbStatus[] StartStatuses = [.. WriteStatuses, DatasetDbStatus.InUse];

    /// <summary>A heartbeat has no session and names no project: renewed, a missing value, or no such running run.</summary>
    private static readonly DatasetDbStatus[] HeartbeatStatuses =
        [DatasetDbStatus.Done, DatasetDbStatus.InvalidInput, DatasetDbStatus.Conflict];

    private static readonly DatasetDbStatus[] ReadStatuses =
        [DatasetDbStatus.Done, DatasetDbStatus.Unauthorized, DatasetDbStatus.InvalidInput, DatasetDbStatus.NotFound];

    private static readonly DatasetDbStatus[] SetChampionStatuses =
        [DatasetDbStatus.Done, DatasetDbStatus.Unauthorized, DatasetDbStatus.InvalidInput, DatasetDbStatus.NotFound, DatasetDbStatus.Archived];

    public Task<StartTrainingRecord> StartTrainingRunAsync(byte[] sessionToken, NewTrainingRun run, byte[] leaseToken, CancellationToken cancellationToken)
    {
        var tokenParameter = Token(sessionToken);
        ArgumentNullException.ThrowIfNull(run);
        var leaseParameter = LeaseToken(leaseToken);
        var stampParameter = Sha256Parameter("@DatasetStamp", run.DatasetStamp);

        // A deadlock victim is run once more (RunReaderAsync), with the same key and lease token.
        // That is right here too: the victim's transaction was rolled back whole, so no run of
        // the first attempt exists that the second could meet as "in use" or as a used key.
        return RunReaderAsync(
            StartRunProcedure,
            p =>
            {
                p.Add(tokenParameter);
                p.Add(Int("@ProjectId", run.ProjectId));
                p.Add(stampParameter);
                p.Add(UniqueIdentifier("@ModelKey", run.ModelKey));
                p.Add(Int("@Seed", run.Seed));

                // NULL is the automatic threshold rule. Outside smallint a value is sent as the
                // nearest limit, never as a valid value: refused (2).
                p.Add(run.MaxMissRatePermille is { } missRate
                    ? SmallIntClamped("@MaxMissRatePermille", missRate)
                    : new SqlParameter("@MaxMissRatePermille", SqlDbType.SmallInt) { Value = DBNull.Value });
                p.Add(leaseParameter);
            },
            static async (reader, ct) =>
            {
                var status = await ReadStatusRowAsync(reader, StartStatuses, ct).ConfigureAwait(false);
                if (status != DatasetDbStatus.Done)
                {
                    return new StartTrainingRecord(status, null, null, null, []);
                }

                var runId = ValidRunId(Required(reader, "TrainingRunId", static (r, i) => r.GetInt64(i)));
                var verdict = ParseGateVerdict(Required(reader, "EvaluationVerdict", static (r, i) => r.GetString(i)));
                var counts = new TrainingSetCounts(
                    ValidCount(Required(reader, "TrainOkCount", static (r, i) => r.GetInt32(i))),
                    ValidCount(Required(reader, "TrainDefectCount", static (r, i) => r.GetInt32(i))),
                    ValidCount(Required(reader, "TestOkCount", static (r, i) => r.GetInt32(i))),
                    ValidCount(Required(reader, "TestDefectCount", static (r, i) => r.GetInt32(i))));

                var abandoned = await ReadKeysAsync(reader, ct).ConfigureAwait(false);
                return new StartTrainingRecord(status, runId, verdict, counts, abandoned);
            },
            cancellationToken);
    }

    public Task<DatasetDbStatus> HeartbeatTrainingRunAsync(long trainingRunId, byte[] leaseToken, CancellationToken cancellationToken)
    {
        // No session token: the lease token is the proof (header of migration 006).
        var leaseParameter = LeaseToken(leaseToken);

        // A deadlock victim would be run once more like every call (RunReaderAsync): renewing a
        // lease twice is the same as renewing it once.
        return RunReaderAsync(
            HeartbeatRunProcedure,
            p =>
            {
                p.Add(BigInt("@TrainingRunId", trainingRunId));
                p.Add(leaseParameter);
            },
            static (reader, ct) => ReadStatusRowAsync(reader, HeartbeatStatuses, ct),
            cancellationToken);
    }

    public Task<DatasetDbStatus> FinishTrainingRunAsync(byte[] sessionToken, long trainingRunId, TrainingRunDbState state, string? errorCode, int durationMs, CancellationToken cancellationToken)
    {
        var tokenParameter = Token(sessionToken);

        // Every known state is sent as its text; the procedure accepts only failed and cancelled (2 otherwise).
        var stateText = RunStateToDatabase(state);

        return RunReaderAsync(
            FinishRunProcedure,
            p =>
            {
                p.Add(tokenParameter);
                p.Add(BigInt("@TrainingRunId", trainingRunId));
                p.Add(VarChar("@State", RunStateParameterLength, stateText));
                // NVarChar: a non-ASCII character must reach the check, not be replaced by an ASCII lookalike.
                p.Add(NVarChar("@ErrorCode", ErrorCodeParameterLength, errorCode));
                p.Add(Int("@DurationMs", durationMs));
            },
            static (reader, ct) => ReadStatusRowAsync(reader, WriteStatuses, ct),
            cancellationToken);
    }

    public Task<CompleteTrainingRecord> CompleteTrainingRunAsync(byte[] sessionToken, CompletedTraining training, CancellationToken cancellationToken)
    {
        var tokenParameter = Token(sessionToken);
        ArgumentNullException.ThrowIfNull(training);
        ArgumentNullException.ThrowIfNull(training.EngineVersion);
        ArgumentNullException.ThrowIfNull(training.Report);
        var files = new[]
        {
            FileParameters("Patchcore", training.Patchcore),
            FileParameters("Segformer", training.Segformer),
            FileParameters("Unetpp", training.Unetpp),
            FileParameters("Meta", training.Meta),
        };

        return RunReaderAsync(
            CompleteRunProcedure,
            p =>
            {
                p.Add(tokenParameter);
                p.Add(BigInt("@TrainingRunId", training.TrainingRunId));
                p.Add(Int("@TruePositives", training.TruePositives));
                p.Add(Int("@FalseNegatives", training.FalseNegatives));
                p.Add(Int("@FalsePositives", training.FalsePositives));
                p.Add(Int("@TrueNegatives", training.TrueNegatives));

                // NULL when the AUROC could not be measured; outside smallint, the nearest limit (refused, 2).
                p.Add(training.AurocPermyriad is { } auroc
                    ? SmallIntClamped("@AurocPermyriad", auroc)
                    : new SqlParameter("@AurocPermyriad", SqlDbType.SmallInt) { Value = DBNull.Value });

                foreach (var (sha, size) in files)
                {
                    p.Add(sha);
                    p.Add(size);
                }

                p.Add(Int("@DurationMs", training.DurationMs));
                p.Add(NVarChar("@EngineVersion", EngineVersionParameterLength, training.EngineVersion));

                // nvarchar(max): the procedure checks the length (and refuses), nothing is cut here.
                p.Add(new SqlParameter("@Report", SqlDbType.NVarChar, -1) { Value = training.Report });
            },
            static async (reader, ct) =>
            {
                var status = await ReadStatusRowAsync(reader, WriteStatuses, ct).ConfigureAwait(false);
                if (status != DatasetDbStatus.Done)
                {
                    return new CompleteTrainingRecord(status, null, null, null, []);
                }

                var modelId = ValidModelId(Required(reader, "ModelId", static (r, i) => r.GetInt64(i)));
                var version = ValidVersion(Required(reader, "Version", static (r, i) => r.GetInt32(i)));

                // The state of the model now. A model that was just created is the champion or the
                // challenger; the answer to a repeated call (migration 010) is the model the first
                // call recorded, in whatever state it has reached since, archived included.
                var state = ParseModelState(Required(reader, "State", static (r, i) => r.GetString(i)));

                var removed = await ReadKeysAsync(reader, ct).ConfigureAwait(false);
                return new CompleteTrainingRecord(status, modelId, version, state, removed);
            },
            cancellationToken);
    }

    public Task<TrainingRunListRecord> ListTrainingRunsAsync(byte[] sessionToken, int projectId, CancellationToken cancellationToken)
    {
        var tokenParameter = Token(sessionToken);
        return RunReaderAsync(
            ListRunsProcedure,
            p =>
            {
                p.Add(tokenParameter);
                p.Add(Int("@ProjectId", projectId));
            },
            static async (reader, ct) =>
            {
                var status = await ReadStatusRowAsync(reader, ReadStatuses, ct).ConfigureAwait(false);
                if (status != DatasetDbStatus.Done)
                {
                    return new TrainingRunListRecord(status, []);
                }

                await MoveToRowsAsync(reader, ct).ConfigureAwait(false);
                var c = RunColumns.Of(reader);
                var runs = new List<TrainingRunRow>();
                long previousId = long.MaxValue;
                while (await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    var row = ReadRun(reader, c);

                    // Newest first, each run once, at most the listed number.
                    if (row.TrainingRunId >= previousId || runs.Count >= MaxListedRuns)
                    {
                        throw new InvalidDataException("The training run list is not in the contract's order or size.");
                    }

                    previousId = row.TrainingRunId;
                    runs.Add(row);
                }

                return new TrainingRunListRecord(status, runs);
            },
            cancellationToken);
    }

    public Task<ModelListRecord> ListModelsAsync(byte[] sessionToken, int projectId, CancellationToken cancellationToken)
    {
        var tokenParameter = Token(sessionToken);
        return RunReaderAsync(
            ListModelsProcedure,
            p =>
            {
                p.Add(tokenParameter);
                p.Add(Int("@ProjectId", projectId));
            },
            static async (reader, ct) =>
            {
                var status = await ReadStatusRowAsync(reader, ReadStatuses, ct).ConfigureAwait(false);
                if (status != DatasetDbStatus.Done)
                {
                    return new ModelListRecord(status, []);
                }

                await MoveToRowsAsync(reader, ct).ConfigureAwait(false);
                var c = ModelColumns.Of(reader);
                var models = new List<ModelRow>();
                int previousVersion = int.MaxValue, champions = 0, challengers = 0, archived = 0;
                while (await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    var row = ReadModel(reader, c);

                    // Highest version first, each version once.
                    if (row.Version >= previousVersion)
                    {
                        throw new InvalidDataException("The model list is not in the contract's order.");
                    }

                    previousVersion = row.Version;
                    switch (row.State)
                    {
                        case ModelDbState.Champion:
                            champions++;
                            break;
                        case ModelDbState.Challenger:
                            challengers++;
                            break;
                        default:
                            archived++;
                            break;
                    }

                    // At most one champion, one challenger and the newest archived models.
                    if (champions > 1 || challengers > 1 || archived > MaxArchivedModels)
                    {
                        throw new InvalidDataException("The model list breaks the contract's limits.");
                    }

                    models.Add(row);
                }

                return new ModelListRecord(status, models);
            },
            cancellationToken);
    }

    public Task<ModelDetailRecord> GetModelAsync(byte[] sessionToken, long modelId, CancellationToken cancellationToken)
    {
        var tokenParameter = Token(sessionToken);
        return RunReaderAsync(
            GetModelProcedure,
            p =>
            {
                p.Add(tokenParameter);
                p.Add(BigInt("@ModelId", modelId));
            },
            async (reader, ct) =>
            {
                var status = await ReadStatusRowAsync(reader, ReadStatuses, ct).ConfigureAwait(false);
                if (status != DatasetDbStatus.Done)
                {
                    return new ModelDetailRecord(status, null, null, null, null, null, null, null);
                }

                await MoveToRowsAsync(reader, ct).ConfigureAwait(false);
                if (!await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    throw new InvalidDataException("The model row is missing.");
                }

                var row = ReadModel(reader, ModelColumns.Of(reader));
                if (row.ModelId != modelId)
                {
                    throw new InvalidDataException("Another model was returned.");
                }

                var projectId = ValidId(Required(reader, "ProjectId", static (r, i) => r.GetInt32(i)));
                var patchcore = ReadFile(reader, "Patchcore");
                var segformer = ReadFile(reader, "Segformer");
                var unetpp = ReadFile(reader, "Unetpp");
                var meta = ReadFile(reader, "Meta");
                var report = Required(reader, "Report", static (r, i) => r.GetString(i));

                if (await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    throw new InvalidDataException("More than one model was returned.");
                }

                return new ModelDetailRecord(status, row, projectId, patchcore, segformer, unetpp, meta, report);
            },
            cancellationToken);
    }

    public Task<SetChampionRecord> SetChampionAsync(byte[] sessionToken, long modelId, CancellationToken cancellationToken)
    {
        var tokenParameter = Token(sessionToken);
        return RunReaderAsync(
            SetChampionProcedure,
            p =>
            {
                p.Add(tokenParameter);
                p.Add(BigInt("@ModelId", modelId));
            },
            static async (reader, ct) =>
            {
                var status = await ReadStatusRowAsync(reader, SetChampionStatuses, ct).ConfigureAwait(false);
                return status != DatasetDbStatus.Done
                    ? new SetChampionRecord(status, [])
                    : new SetChampionRecord(status, await ReadKeysAsync(reader, ct).ConfigureAwait(false));
            },
            cancellationToken);
    }

    // ----- Reading -----

    /// <summary>Reads the status row; a status the procedure cannot return is a contract violation.</summary>
    private static async Task<DatasetDbStatus> ReadStatusRowAsync(SqlDataReader reader, DatasetDbStatus[] allowed, CancellationToken cancellationToken)
    {
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            throw new InvalidDataException("The procedure returned no row.");
        }

        var status = ReadStatus(reader);
        return Array.IndexOf(allowed, status) >= 0 ? status : throw new InvalidDataException("The procedure returned a status its contract does not have.");
    }

    /// <summary>Moves from the status row to the result set that follows it (present only for Done).</summary>
    private static async Task MoveToRowsAsync(SqlDataReader reader, CancellationToken cancellationToken)
    {
        if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            throw new InvalidDataException("More than one status row was returned.");
        }

        if (!await reader.NextResultAsync(cancellationToken).ConfigureAwait(false))
        {
            throw new InvalidDataException("The result set after the status is missing.");
        }
    }

    /// <summary>The second result set of a write procedure: folder keys, each a non-empty GUID, each once.</summary>
    private static async Task<IReadOnlyList<Guid>> ReadKeysAsync(SqlDataReader reader, CancellationToken cancellationToken)
    {
        await MoveToRowsAsync(reader, cancellationToken).ConfigureAwait(false);
        var column = reader.GetOrdinal("ModelKey");
        var keys = new List<Guid>();
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var key = ValidKey(reader.GetGuid(column));
            if (keys.Contains(key))
            {
                throw new InvalidDataException("A folder key was returned twice.");
            }

            keys.Add(key);
        }

        return keys;
    }

    private readonly record struct RunColumns(
        int TrainingRunId, int State, int StartedAt, int FinishedAt, int StartedBy, int EvaluationVerdict, int EvaluationWarningCount,
        int Seed, int MaxMissRatePermille, int TrainOkCount, int TrainDefectCount, int TestOkCount, int TestDefectCount,
        int DurationMs, int ErrorCode, int ModelId, int ModelVersion, int IsLive)
    {
        public static RunColumns Of(SqlDataReader reader) => new(
            reader.GetOrdinal("TrainingRunId"),
            reader.GetOrdinal("State"),
            reader.GetOrdinal("StartedAt"),
            reader.GetOrdinal("FinishedAt"),
            reader.GetOrdinal("StartedBy"),
            reader.GetOrdinal("EvaluationVerdict"),
            reader.GetOrdinal("EvaluationWarningCount"),
            reader.GetOrdinal("Seed"),
            reader.GetOrdinal("MaxMissRatePermille"),
            reader.GetOrdinal("TrainOkCount"),
            reader.GetOrdinal("TrainDefectCount"),
            reader.GetOrdinal("TestOkCount"),
            reader.GetOrdinal("TestDefectCount"),
            reader.GetOrdinal("DurationMs"),
            reader.GetOrdinal("ErrorCode"),
            reader.GetOrdinal("ModelId"),
            reader.GetOrdinal("ModelVersion"),
            reader.GetOrdinal("IsLive"));
    }

    /// <summary>One training run, with every rule of the table's constraints verified again.</summary>
    private static TrainingRunRow ReadRun(SqlDataReader reader, RunColumns c)
    {
        var state = ParseRunState(reader.GetString(c.State));
        DateTime? finishedAt = reader.IsDBNull(c.FinishedAt) ? null : Utc(reader.GetDateTime(c.FinishedAt));
        int? duration = reader.IsDBNull(c.DurationMs) ? null : ValidCount(reader.GetInt32(c.DurationMs));
        var errorCode = reader.IsDBNull(c.ErrorCode) ? null : ValidErrorCode(reader.GetString(c.ErrorCode));
        long? modelId = reader.IsDBNull(c.ModelId) ? null : ValidModelId(reader.GetInt64(c.ModelId));
        int? modelVersion = reader.IsDBNull(c.ModelVersion) ? null : ValidVersion(reader.GetInt32(c.ModelVersion));
        var isLive = reader.GetBoolean(c.IsLive);

        var running = state == TrainingRunDbState.Running;
        var closedByApplication = state is TrainingRunDbState.Succeeded or TrainingRunDbState.Failed or TrainingRunDbState.Cancelled;
        if (running != finishedAt is null
            || closedByApplication != duration.HasValue
            || (state == TrainingRunDbState.Failed) != errorCode is not null
            || modelId.HasValue != modelVersion.HasValue
            || (modelId.HasValue && state != TrainingRunDbState.Succeeded)
            || (isLive && !running))   // only a running run can be live
        {
            throw new InvalidDataException("The state of a training run disagrees with its other values.");
        }

        return new TrainingRunRow(
            ValidRunId(reader.GetInt64(c.TrainingRunId)),
            state,
            Utc(reader.GetDateTime(c.StartedAt)),
            finishedAt,
            ValidName(reader.GetString(c.StartedBy), UsernameRules.MaxLength),
            ParseGateVerdict(reader.GetString(c.EvaluationVerdict)),
            ValidCount(reader.GetInt32(c.EvaluationWarningCount)),
            ValidCount(reader.GetInt32(c.Seed)),
            ValidMaxMissRate(reader.IsDBNull(c.MaxMissRatePermille) ? null : reader.GetInt16(c.MaxMissRatePermille)),
            new TrainingSetCounts(
                ValidCount(reader.GetInt32(c.TrainOkCount)),
                ValidCount(reader.GetInt32(c.TrainDefectCount)),
                ValidCount(reader.GetInt32(c.TestOkCount)),
                ValidCount(reader.GetInt32(c.TestDefectCount))),
            duration,
            errorCode,
            modelId,
            modelVersion,
            isLive);
    }

    private readonly record struct ModelColumns(
        int ModelId, int Version, int State, int ModelKey, int TrainingRunId, int CreatedAt, int CreatedBy,
        int TestOkCount, int TestDefectCount, int TruePositives, int FalseNegatives, int FalsePositives, int TrueNegatives,
        int AurocPermyriad, int EngineVersion, int DatasetIsCurrent)
    {
        public static ModelColumns Of(SqlDataReader reader) => new(
            reader.GetOrdinal("ModelId"),
            reader.GetOrdinal("Version"),
            reader.GetOrdinal("State"),
            reader.GetOrdinal("ModelKey"),
            reader.GetOrdinal("TrainingRunId"),
            reader.GetOrdinal("CreatedAt"),
            reader.GetOrdinal("CreatedBy"),
            reader.GetOrdinal("TestOkCount"),
            reader.GetOrdinal("TestDefectCount"),
            reader.GetOrdinal("TruePositives"),
            reader.GetOrdinal("FalseNegatives"),
            reader.GetOrdinal("FalsePositives"),
            reader.GetOrdinal("TrueNegatives"),
            reader.GetOrdinal("AurocPermyriad"),
            reader.GetOrdinal("EngineVersion"),
            reader.GetOrdinal("DatasetIsCurrent"));
    }

    /// <summary>One model, with every rule of the table's constraints verified again.</summary>
    private static ModelRow ReadModel(SqlDataReader reader, ModelColumns c)
    {
        var testOk = ValidCount(reader.GetInt32(c.TestOkCount));
        var testDefect = ValidCount(reader.GetInt32(c.TestDefectCount));
        var tp = ValidCount(reader.GetInt32(c.TruePositives));
        var fn = ValidCount(reader.GetInt32(c.FalseNegatives));
        var fp = ValidCount(reader.GetInt32(c.FalsePositives));
        var tn = ValidCount(reader.GetInt32(c.TrueNegatives));
        if ((long)tp + fn != testDefect || (long)fp + tn != testOk)
        {
            throw new InvalidDataException("The confusion matrix of a model does not cover its test set.");
        }

        int? auroc = reader.IsDBNull(c.AurocPermyriad) ? null : ValidAuroc(reader.GetInt16(c.AurocPermyriad));

        return new ModelRow(
            ValidModelId(reader.GetInt64(c.ModelId)),
            ValidVersion(reader.GetInt32(c.Version)),
            ParseModelState(reader.GetString(c.State)),
            ValidKey(reader.GetGuid(c.ModelKey)),
            ValidRunId(reader.GetInt64(c.TrainingRunId)),
            Utc(reader.GetDateTime(c.CreatedAt)),
            ValidName(reader.GetString(c.CreatedBy), UsernameRules.MaxLength),
            testOk,
            testDefect,
            tp,
            fn,
            fp,
            tn,
            auroc,
            ValidEngineVersion(reader.GetString(c.EngineVersion)),
            reader.GetBoolean(c.DatasetIsCurrent));
    }

    private static ModelFileRecord ReadFile(SqlDataReader reader, string name) => new(
        ValidStamp(Required(reader, name + "Sha256", static (r, i) => r.GetFieldValue<byte[]>(i))),
        ValidFileSize(Required(reader, name + "Size", static (r, i) => r.GetInt64(i))));

    private static long ValidRunId(long value) =>
        value > 0 ? value : throw new InvalidDataException("A training run identifier is out of range.");

    private static long ValidModelId(long value) =>
        value > 0 ? value : throw new InvalidDataException("A model identifier is out of range.");

    private static int ValidVersion(int value) =>
        value >= 1 ? value : throw new InvalidDataException("A model version is out of range.");

    /// <summary>Null (the automatic threshold rule) or 0 to 200.</summary>
    private static int? ValidMaxMissRate(int? value) =>
        value is null or (>= 0 and <= MaxMissRatePermilleLimit) ? value : throw new InvalidDataException("MaxMissRatePermille is out of range.");

    private static int ValidAuroc(short value) =>
        value is >= 0 and <= AurocPermyriadLimit ? value : throw new InvalidDataException("AurocPermyriad is out of range.");

    private static long ValidFileSize(long value) =>
        value is >= 1 and <= MaxModelFileSize ? value : throw new InvalidDataException("A model file size is out of range.");

    private static string ValidErrorCode(string value) =>
        value.Length is >= 1 and <= ErrorCodeMaxLength && value.All(static ch => ch is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '_')
            ? value
            : throw new InvalidDataException("An error code does not have the contract's form.");

    // ----- Text values: exact, ordinal -----

    /// <summary>A verdict that opened the training gate: red never does.</summary>
    private static EvaluationDbVerdict ParseGateVerdict(string value) => value switch
    {
        "yellow" => EvaluationDbVerdict.Yellow,
        "green" => EvaluationDbVerdict.Green,
        _ => throw new InvalidDataException("Unknown or impossible gate verdict in the database."),
    };

    private static TrainingRunDbState ParseRunState(string value) => value switch
    {
        "running" => TrainingRunDbState.Running,
        "succeeded" => TrainingRunDbState.Succeeded,
        "failed" => TrainingRunDbState.Failed,
        "cancelled" => TrainingRunDbState.Cancelled,
        "abandoned" => TrainingRunDbState.Abandoned,
        _ => throw new InvalidDataException("Unknown training run state in the database."),
    };

    private static string RunStateToDatabase(TrainingRunDbState value) => value switch
    {
        TrainingRunDbState.Running => "running",
        TrainingRunDbState.Succeeded => "succeeded",
        TrainingRunDbState.Failed => "failed",
        TrainingRunDbState.Cancelled => "cancelled",
        TrainingRunDbState.Abandoned => "abandoned",
        _ => throw new ArgumentOutOfRangeException(nameof(value), value, "Unknown training run state."),
    };

    private static ModelDbState ParseModelState(string value) => value switch
    {
        "champion" => ModelDbState.Champion,
        "challenger" => ModelDbState.Challenger,
        "archived" => ModelDbState.Archived,
        _ => throw new InvalidDataException("Unknown model state in the database."),
    };

    // ----- Parameters -----

    /// <summary>The <c>@LeaseToken</c> parameter: exactly 32 bytes, a secret like the session token.</summary>
    private static SqlParameter LeaseToken(byte[] leaseToken)
    {
        ArgumentNullException.ThrowIfNull(leaseToken);

        // A binary(32) parameter would silently pad a shorter value with zeros.
        if (leaseToken.Length != LeaseTokenLength)
        {
            throw new ArgumentException("The lease token must be 32 bytes.", nameof(leaseToken));
        }

        // The array is shared with the caller on purpose: zeroing it after the call also clears the parameter.
        return new SqlParameter("@LeaseToken", SqlDbType.Binary, LeaseTokenLength) { Value = leaseToken };
    }

    /// <summary>The SHA-256 and size parameters of one model file (<c>@{name}Sha256</c>, <c>@{name}Size</c>).</summary>
    private static (SqlParameter Sha, SqlParameter Size) FileParameters(string name, ModelFileRecord file)
    {
        ArgumentNullException.ThrowIfNull(file, name);
        return (Sha256Parameter("@" + name + "Sha256", file.Sha256), BigInt("@" + name + "Size", file.Size));
    }
}
