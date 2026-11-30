using System.Data;
using Licenta.Core.Auth;
using Licenta.Core.Dataset;
using Microsoft.Data.SqlClient;

namespace Licenta.Core.Data;

/// <summary>Dataset evaluation: thresholds, the dataset stamp and stored reports (migration 004, docs/evaluare-dataset.md).</summary>
internal sealed partial class SqlAuthRepository : IEvaluationRepository
{
    // One character longer than the columns (see SqlAuthRepository.Dataset): a longer value
    // reaches the procedure whole and is refused, instead of being cut to a valid one.
    private const int VerdictParameterLength = 7;
    private const int EngineVersionParameterLength = 21;
    private const int EngineVersionMaxLength = 20;
    private const int MaxScore = 100;

    private const string SetThresholdsProcedure = "app.usp_Projects_SetThresholds";
    private const string GetStampProcedure = "app.usp_DatasetEvaluations_GetStamp";
    private const string SaveEvaluationProcedure = "app.usp_DatasetEvaluations_Save";
    private const string ListEvaluationsProcedure = "app.usp_DatasetEvaluations_List";
    private const string GetEvaluationProcedure = "app.usp_DatasetEvaluations_Get";

    /// <summary>The contract's limit: the newest 50 evaluations of a project are kept and listed.</summary>
    private const int MaxListedEvaluations = 50;

    public Task<DatasetDbStatus> SetProjectThresholdsAsync(byte[] sessionToken, int projectId, QualityThresholds thresholds, CancellationToken cancellationToken)
    {
        var tokenParameter = Token(sessionToken);
        ArgumentNullException.ThrowIfNull(thresholds);

        return RunStatusAsync<DatasetDbStatus>(
            SetThresholdsProcedure,
            p =>
            {
                p.Add(tokenParameter);
                p.Add(Int("@ProjectId", projectId));
                p.Add(Int("@MinOkImages", thresholds.MinOkImages));
                p.Add(Int("@MinImagesPerDefectType", thresholds.MinImagesPerDefectType));
                p.Add(SmallIntClamped("@TargetAccuracyPermille", thresholds.TargetAccuracyPermille));
            },
            cancellationToken);
    }

    public Task<DatasetStampRecord> GetDatasetStampAsync(byte[] sessionToken, int projectId, CancellationToken cancellationToken)
    {
        var tokenParameter = Token(sessionToken);
        return RunAsync(
            GetStampProcedure,
            p =>
            {
                p.Add(tokenParameter);
                p.Add(Int("@ProjectId", projectId));
            },
            static reader =>
            {
                var status = ReadStatus(reader);
                return status != DatasetDbStatus.Done
                    ? new DatasetStampRecord(status, null)
                    : new DatasetStampRecord(status, ValidStamp(Required(reader, "DatasetStamp", static (r, i) => r.GetFieldValue<byte[]>(i))));
            },
            RowMode.Required,
            cancellationToken);
    }

    public Task<SaveEvaluationRecord> SaveEvaluationAsync(byte[] sessionToken, NewEvaluationRow evaluation, CancellationToken cancellationToken)
    {
        var tokenParameter = Token(sessionToken);
        ArgumentNullException.ThrowIfNull(evaluation);
        ArgumentNullException.ThrowIfNull(evaluation.EngineVersion);
        ArgumentNullException.ThrowIfNull(evaluation.Report);
        var stampParameter = Sha256Parameter("@DatasetStamp", evaluation.DatasetStamp);
        var verdict = VerdictToDatabase(evaluation.Verdict);

        return RunAsync(
            SaveEvaluationProcedure,
            p =>
            {
                p.Add(tokenParameter);
                p.Add(Int("@ProjectId", evaluation.ProjectId));
                p.Add(stampParameter);
                // Outside 0-255 it is sent as 255, never as a valid score: the procedure refuses it (2).
                p.Add(new SqlParameter("@Score", SqlDbType.TinyInt) { Value = evaluation.Score is >= byte.MinValue and <= byte.MaxValue ? (byte)evaluation.Score : byte.MaxValue });
                p.Add(VarChar("@Verdict", VerdictParameterLength, verdict));
                p.Add(Int("@ErrorCount", evaluation.ErrorCount));
                p.Add(Int("@WarningCount", evaluation.WarningCount));
                p.Add(Int("@DurationMs", evaluation.DurationMs));
                p.Add(VarChar("@EngineVersion", EngineVersionParameterLength, evaluation.EngineVersion));

                // nvarchar(max): the procedure checks the length (and refuses), nothing is cut here.
                p.Add(new SqlParameter("@Report", SqlDbType.NVarChar, -1) { Value = evaluation.Report });
            },
            static reader =>
            {
                var status = ReadStatus(reader);
                return status != DatasetDbStatus.Done
                    ? new SaveEvaluationRecord(status, null)
                    : new SaveEvaluationRecord(status, ValidEvaluationId(Required(reader, "EvaluationId", static (r, i) => r.GetInt64(i))));
            },
            RowMode.Required,
            cancellationToken);
    }

    public Task<EvaluationListRecord> ListEvaluationsAsync(byte[] sessionToken, int projectId, CancellationToken cancellationToken)
    {
        var tokenParameter = Token(sessionToken);
        return RunReaderAsync(
            ListEvaluationsProcedure,
            p =>
            {
                p.Add(tokenParameter);
                p.Add(Int("@ProjectId", projectId));
            },
            static async (reader, ct) =>
            {
                var status = await ReadListStatusAsync(reader, ct).ConfigureAwait(false);
                if (status != DatasetDbStatus.Done)
                {
                    return new EvaluationListRecord(status, []);
                }

                var columns = EvaluationColumns.Of(reader);
                var rows = new List<EvaluationRow>();
                long previousId = long.MaxValue;
                while (await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    var row = ReadEvaluation(reader, columns);

                    // Newest first, each evaluation once, at most the retained number.
                    if (row.EvaluationId >= previousId || rows.Count >= MaxListedEvaluations)
                    {
                        throw new InvalidDataException("The evaluation list is not in the contract's order or size.");
                    }

                    previousId = row.EvaluationId;
                    rows.Add(row);
                }

                return new EvaluationListRecord(status, rows);
            },
            cancellationToken);
    }

    public Task<EvaluationDetailRecord> GetEvaluationAsync(byte[] sessionToken, long evaluationId, CancellationToken cancellationToken)
    {
        var tokenParameter = Token(sessionToken);
        return RunReaderAsync(
            GetEvaluationProcedure,
            p =>
            {
                p.Add(tokenParameter);
                p.Add(BigInt("@EvaluationId", evaluationId));
            },
            async (reader, ct) =>
            {
                var status = await ReadListStatusAsync(reader, ct).ConfigureAwait(false);
                if (status != DatasetDbStatus.Done)
                {
                    return new EvaluationDetailRecord(status, null, null, null, null);
                }

                if (!await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    throw new InvalidDataException("The evaluation row is missing.");
                }

                var row = ReadEvaluation(reader, EvaluationColumns.Of(reader));
                if (row.EvaluationId != evaluationId)
                {
                    throw new InvalidDataException("Another evaluation was returned.");
                }

                var projectId = ValidId(Required(reader, "ProjectId", static (r, i) => r.GetInt32(i)));
                var engineVersion = ValidEngineVersion(Required(reader, "EngineVersion", static (r, i) => r.GetString(i)));
                var report = Required(reader, "Report", static (r, i) => r.GetString(i));

                if (await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    throw new InvalidDataException("More than one evaluation was returned.");
                }

                return new EvaluationDetailRecord(status, row, projectId, engineVersion, report);
            },
            cancellationToken);
    }

    // ----- Reading -----

    private readonly record struct EvaluationColumns(
        int EvaluationId, int CreatedAt, int CreatedBy, int Score, int Verdict, int ErrorCount, int WarningCount,
        int ImageCount, int OkCount, int DefectCount, int TestCount, int DurationMs, int IsCurrent)
    {
        public static EvaluationColumns Of(SqlDataReader reader) => new(
            reader.GetOrdinal("EvaluationId"),
            reader.GetOrdinal("CreatedAt"),
            reader.GetOrdinal("CreatedBy"),
            reader.GetOrdinal("Score"),
            reader.GetOrdinal("Verdict"),
            reader.GetOrdinal("ErrorCount"),
            reader.GetOrdinal("WarningCount"),
            reader.GetOrdinal("ImageCount"),
            reader.GetOrdinal("OkCount"),
            reader.GetOrdinal("DefectCount"),
            reader.GetOrdinal("TestCount"),
            reader.GetOrdinal("DurationMs"),
            reader.GetOrdinal("IsCurrent"));
    }

    /// <summary>One evaluation row, with every rule of the table's CHECK constraints verified again.</summary>
    private static EvaluationRow ReadEvaluation(SqlDataReader reader, EvaluationColumns c)
    {
        var score = (int)reader.GetByte(c.Score);
        var verdict = ParseVerdict(reader.GetString(c.Verdict));
        var errors = ValidCount(reader.GetInt32(c.ErrorCount));
        var warnings = ValidCount(reader.GetInt32(c.WarningCount));
        if (!IsConsistent(verdict, errors, warnings, score))
        {
            throw new InvalidDataException("The verdict, the counts and the score of an evaluation disagree.");
        }

        var images = ValidCount(reader.GetInt32(c.ImageCount));
        var ok = ValidCount(reader.GetInt32(c.OkCount), images);
        var defect = ValidCount(reader.GetInt32(c.DefectCount), images);
        if (ok + defect != images)
        {
            throw new InvalidDataException("The image counts of an evaluation disagree.");
        }

        return new EvaluationRow(
            ValidEvaluationId(reader.GetInt64(c.EvaluationId)),
            Utc(reader.GetDateTime(c.CreatedAt)),
            ValidName(reader.GetString(c.CreatedBy), UsernameRules.MaxLength),
            score,
            verdict,
            errors,
            warnings,
            images,
            ok,
            defect,
            ValidCount(reader.GetInt32(c.TestCount), images),
            ValidCount(reader.GetInt32(c.DurationMs)),
            reader.GetBoolean(c.IsCurrent));
    }

    /// <summary>The rule of CK_DatasetEvaluations_VerdictCounts and CK_DatasetEvaluations_ScoreCap.</summary>
    internal static bool IsConsistent(EvaluationDbVerdict verdict, int errors, int warnings, int score) =>
        score is >= 0 and <= MaxScore
        && errors >= 0
        && warnings >= 0
        && verdict switch
        {
            EvaluationDbVerdict.Red => errors > 0 && score <= 49,
            EvaluationDbVerdict.Yellow => errors == 0 && warnings > 0 && score <= 89,
            EvaluationDbVerdict.Green => errors == 0 && warnings == 0,
            _ => false,
        };

    private static long ValidEvaluationId(long value) =>
        value > 0 ? value : throw new InvalidDataException("An evaluation identifier is out of range.");

    private static byte[] ValidStamp(byte[] value) =>
        value.Length == Sha256Length ? value : throw new InvalidDataException("The dataset stamp has the wrong length.");

    private static string ValidEngineVersion(string value) =>
        value.Length is > 0 and <= EngineVersionMaxLength ? value : throw new InvalidDataException("EngineVersion is out of range.");

    // ----- Verdict: exact, ordinal -----

    private static EvaluationDbVerdict ParseVerdict(string value) => value switch
    {
        "red" => EvaluationDbVerdict.Red,
        "yellow" => EvaluationDbVerdict.Yellow,
        "green" => EvaluationDbVerdict.Green,
        _ => throw new InvalidDataException("Unknown verdict in the database."),
    };

    private static string VerdictToDatabase(EvaluationDbVerdict value) => value switch
    {
        EvaluationDbVerdict.Red => "red",
        EvaluationDbVerdict.Yellow => "yellow",
        EvaluationDbVerdict.Green => "green",
        _ => throw new ArgumentOutOfRangeException(nameof(value), value, "Unknown verdict."),
    };

    /// <summary>
    /// A smallint parameter; a value outside its range is sent as the nearest limit rather than
    /// thrown on, so the procedure answers it with InvalidInput like any other value outside the rules.
    /// </summary>
    private static SqlParameter SmallIntClamped(string name, int value) =>
        new(name, SqlDbType.SmallInt) { Value = (short)Math.Clamp(value, short.MinValue, short.MaxValue) };
}
