using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Licenta.Core.Storage;

namespace Licenta.Core.Training;

// The result of a training job (docs/api.md, "Tipul training"), already validated.

/// <summary>Pictures of the training part and of the test part whose mask contains one active defect type.</summary>
public sealed record TrainingDefectTypeCount(int ClassIndex, int Train, int Test);

/// <summary>What the job really used.</summary>
public sealed record TrainingDatasetSummary(
    int TrainOk,
    int TrainDefect,
    int TrainDefectAnnotated,
    int TestOk,
    int TestDefect,
    IReadOnlyList<TrainingDefectTypeCount> DefectTypes);

/// <summary>One file of a model: its fixed name, SHA-256 (64 lower-case hex digits) and size in bytes.</summary>
public sealed record ModelFileInfo(string FileName, string Sha256, long Size);

/// <summary>The four files of a model and what the job says about each.</summary>
public sealed record TrainingModelFiles(
    ModelFileInfo Patchcore,
    int MemoryPatches,
    ModelFileInfo Segformer,
    int SegformerEpochs,
    ModelFileInfo Unetpp,
    int UnetppEpochs,
    ModelFileInfo Meta)
{
    public IReadOnlyList<ModelFileInfo> All => [Patchcore, Segformer, Unetpp, Meta];
}

/// <summary>Per-image AUROC of each of the three models alone (0 to 1).</summary>
public sealed record ModelAurocs(double Patchcore, double Segformer, double Unetpp);

/// <summary>The threshold one allowed miss rate would have chosen on the validation predictions, and what it would cost there.</summary>
public sealed record ValidationTradeoffRow(int MaxMissRatePermille, double Threshold, int Missed, int FalseRejects);

/// <summary>What the automatic (balanced) rule gives on the validation predictions: its threshold and what it costs there.</summary>
public sealed record BalancedThreshold(double Threshold, int Missed, int FalseRejects);

/// <summary>
/// The out-of-fold predictions on the training part, from which the threshold was chosen.
/// <see cref="MaxMissRatePermille"/> is null when the threshold came from the automatic
/// (balanced) rule. <see cref="Tradeoff"/> is null for reports of engines before 0.9.0, and
/// <see cref="Balanced"/> for reports of engines before 0.10.0, which did not send them.
/// </summary>
public sealed record TrainingValidation(
    int Folds,
    int Images,
    int Ok,
    int Defect,
    double Auroc,
    ModelAurocs ModelAuroc,
    double Threshold,
    int? MaxMissRatePermille,
    int Missed,
    int FalseRejects,
    IReadOnlyList<ValidationTradeoffRow>? Tradeoff = null,
    BalancedThreshold? Balanced = null)
{
    /// <summary>The rule the threshold was chosen by: the automatic one exactly when the run had no miss rate.</summary>
    public ThresholdRule Rule => MaxMissRatePermille is null ? ThresholdRule.Balanced : ThresholdRule.MaxMissRate;
}

/// <summary>How one active defect type did on the test set; <see cref="Iou"/> is null when nothing was predicted or marked.</summary>
public sealed record DefectTypeTestResult(int ClassIndex, int Images, int Detected, int TypeCorrect, double? Iou);

/// <summary>
/// The measurement on the fixed test set (positive means DEFECT). The id lists hold at most
/// <see cref="TrainingRules.MaxListedIds"/> ids each; the real numbers are in the confusion matrix.
/// </summary>
public sealed record TrainingTestResult(
    int Images,
    int Ok,
    int Defect,
    int TruePositives,
    int FalseNegatives,
    int FalsePositives,
    int TrueNegatives,
    double ConfidenceLevel,
    ProportionInterval Accuracy,
    ProportionInterval MissRate,
    ProportionInterval FalseRejectRate,
    double Auroc,
    ModelAurocs ModelAuroc,
    IReadOnlyList<long> FalseNegativeIds,
    IReadOnlyList<long> FalsePositiveIds,
    IReadOnlyList<DefectTypeTestResult> DefectTypes);

/// <summary>The whole result of one training job, already validated.</summary>
public sealed record TrainingReport(
    string EngineVersion,
    double DurationSeconds,
    string Device,
    int Seed,
    TrainingDatasetSummary Dataset,
    TrainingModelFiles Models,
    TrainingValidation Validation,
    TrainingTestResult Test);

/// <summary>
/// Reads and writes a <see cref="TrainingReport"/> in the form of docs/api.md. What the ML server
/// sends, and what comes back from the database, is checked like any other input: a missing
/// field, a number out of range, sums that do not add up or proportions that differ from the
/// ones recomputed from the confusion matrix refuse the report as a whole. Fields this build does
/// not know are ignored (as in <see cref="Evaluation.EvaluationReportJson"/>).
/// </summary>
public static class TrainingReportJson
{
    private const double MaxDurationSeconds = 7 * 24 * 3600;
    private const int MaxCount = TrainingRules.MaxImages;
    private const double ConfidenceTolerance = 1e-9;

    /// <summary>Most rows of <c>validation.tradeoff</c> (the server sends 7 or 8).</summary>
    private const int MaxTradeoffRows = 16;

    /// <summary>The two values of <c>validation.threshold_rule</c>.</summary>
    private const string RuleBalanced = "balanced";
    private const string RuleMaxMissRate = "max_miss_rate";

    /// <summary>
    /// The rates of <c>validation.tradeoff</c> from engine 0.10.0 on (docs/api.md), ascending; the
    /// run's own rate is added only when its threshold came from the limit rule.
    /// </summary>
    private static readonly int[] TradeoffRatesPermille = [0, 5, 10, 20, 30, 50, 100];

    /// <summary>The first engine version that sends <c>validation.tradeoff</c>.</summary>
    private static readonly (int Major, int Minor) TradeoffSince = (0, 9);

    /// <summary>The first engine version that sends <c>validation.threshold_rule</c> and <c>validation.balanced</c>.</summary>
    private static readonly (int Major, int Minor) ThresholdRuleSince = (0, 10);

    /// <summary>The report in <paramref name="json"/>, or null when it is not a valid one.</summary>
    public static TrainingReport? TryParse(string? json)
    {
        if (string.IsNullOrEmpty(json) || json.Length > TrainingRules.MaxReportLength)
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 16 });
            return TryParse(document.RootElement);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>The report in <paramref name="root"/>, or null when it is not a valid one.</summary>
    public static TrainingReport? TryParse(JsonElement root)
    {
        try
        {
            return Parse(root);
        }
        catch (Exception ex) when (ex is FormatException or InvalidOperationException or KeyNotFoundException or ArgumentException)
        {
            // Wrong type, missing field or a value out of range: not a report.
            return null;
        }
    }

    /// <summary>The report as JSON text, in the same form <see cref="TryParse(string?)"/> reads.</summary>
    public static string Serialize(TrainingReport report)
    {
        ArgumentNullException.ThrowIfNull(report);

        var buffer = new ArrayBufferWriter<byte>(8192);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("engine_version", report.EngineVersion);
            writer.WriteNumber("duration_seconds", Math.Round(report.DurationSeconds, 3));
            writer.WriteString("device", report.Device);
            writer.WriteNumber("seed", report.Seed);

            var dataset = report.Dataset;
            writer.WriteStartObject("dataset");
            writer.WriteNumber("train_ok", dataset.TrainOk);
            writer.WriteNumber("train_defect", dataset.TrainDefect);
            writer.WriteNumber("train_defect_annotated", dataset.TrainDefectAnnotated);
            writer.WriteNumber("test_ok", dataset.TestOk);
            writer.WriteNumber("test_defect", dataset.TestDefect);
            writer.WriteStartArray("defect_types");
            foreach (var type in dataset.DefectTypes)
            {
                writer.WriteStartObject();
                writer.WriteNumber("class_index", type.ClassIndex);
                writer.WriteNumber("train", type.Train);
                writer.WriteNumber("test", type.Test);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            writer.WriteEndObject();

            var models = report.Models;
            writer.WriteStartObject("models");
            WriteFile(writer, "patchcore", models.Patchcore, "memory_patches", models.MemoryPatches);
            WriteFile(writer, "segformer", models.Segformer, "epochs", models.SegformerEpochs);
            WriteFile(writer, "unetpp", models.Unetpp, "epochs", models.UnetppEpochs);
            WriteFile(writer, "meta", models.Meta, null, 0);
            writer.WriteEndObject();

            var validation = report.Validation;
            writer.WriteStartObject("validation");
            writer.WriteNumber("folds", validation.Folds);
            writer.WriteNumber("images", validation.Images);
            writer.WriteNumber("ok", validation.Ok);
            writer.WriteNumber("defect", validation.Defect);
            writer.WriteNumber("auroc", validation.Auroc);
            WriteAurocs(writer, validation.ModelAuroc);
            writer.WriteNumber("threshold", validation.Threshold);

            // A report of an engine before 0.10.0 has no rule and no balanced values: it is
            // written back in the form it was read in.
            if (validation.Balanced is not null)
            {
                writer.WriteString("threshold_rule", validation.Rule == ThresholdRule.Balanced ? RuleBalanced : RuleMaxMissRate);
            }

            if (validation.MaxMissRatePermille is { } missRate)
            {
                writer.WriteNumber("max_miss_rate_permille", missRate);
            }
            else
            {
                writer.WriteNull("max_miss_rate_permille");
            }

            writer.WriteNumber("missed", validation.Missed);
            writer.WriteNumber("false_rejects", validation.FalseRejects);
            if (validation.Balanced is { } balanced)
            {
                writer.WriteStartObject("balanced");
                writer.WriteNumber("threshold", balanced.Threshold);
                writer.WriteNumber("missed", balanced.Missed);
                writer.WriteNumber("false_rejects", balanced.FalseRejects);
                writer.WriteEndObject();
            }

            if (validation.Tradeoff is { } tradeoff)
            {
                writer.WriteStartArray("tradeoff");
                foreach (var row in tradeoff)
                {
                    writer.WriteStartObject();
                    writer.WriteNumber("max_miss_rate_permille", row.MaxMissRatePermille);
                    writer.WriteNumber("threshold", row.Threshold);
                    writer.WriteNumber("missed", row.Missed);
                    writer.WriteNumber("false_rejects", row.FalseRejects);
                    writer.WriteEndObject();
                }

                writer.WriteEndArray();
            }

            writer.WriteEndObject();

            WriteTest(writer, report.Test);

            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    /// <summary>
    /// The <c>test</c> object alone, or null when it is not a valid one: the same rules as inside
    /// a whole report (the result of the job <c>model_evaluation</c> carries one).
    /// </summary>
    internal static TrainingTestResult? TryParseTest(JsonElement element)
    {
        try
        {
            Require(element.ValueKind == JsonValueKind.Object);
            return ParseTest(element);
        }
        catch (Exception ex) when (ex is FormatException or InvalidOperationException or KeyNotFoundException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>The rule of the engine version of a report (and of the database column).</summary>
    internal static bool IsValidEngineVersion(string? value) => IsEngineVersion(value);

    /// <summary>Writes the <c>test</c> object in the form <see cref="TryParseTest"/> reads.</summary>
    internal static void WriteTest(Utf8JsonWriter writer, TrainingTestResult test)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(test);

        writer.WriteStartObject("test");
        writer.WriteNumber("images", test.Images);
        writer.WriteNumber("ok", test.Ok);
        writer.WriteNumber("defect", test.Defect);
        writer.WriteNumber("true_positives", test.TruePositives);
        writer.WriteNumber("false_negatives", test.FalseNegatives);
        writer.WriteNumber("false_positives", test.FalsePositives);
        writer.WriteNumber("true_negatives", test.TrueNegatives);
        writer.WriteNumber("confidence_level", test.ConfidenceLevel);
        WriteInterval(writer, "accuracy", test.Accuracy);
        WriteInterval(writer, "miss_rate", test.MissRate);
        WriteInterval(writer, "false_reject_rate", test.FalseRejectRate);
        writer.WriteNumber("auroc", test.Auroc);
        WriteAurocs(writer, test.ModelAuroc);
        WriteIds(writer, "false_negative_ids", test.FalseNegativeIds);
        WriteIds(writer, "false_positive_ids", test.FalsePositiveIds);
        writer.WriteStartArray("defect_types");
        foreach (var type in test.DefectTypes)
        {
            writer.WriteStartObject();
            writer.WriteNumber("class_index", type.ClassIndex);
            writer.WriteNumber("images", type.Images);
            writer.WriteNumber("detected", type.Detected);
            writer.WriteNumber("type_correct", type.TypeCorrect);
            if (type.Iou is { } iou)
            {
                writer.WriteNumber("iou", iou);
            }
            else
            {
                writer.WriteNull("iou");
            }

            writer.WriteEndObject();
        }

        writer.WriteEndArray();
        writer.WriteEndObject();
    }

    /// <summary>
    /// The report as it is stored: whole when it fits the database column, otherwise with only
    /// the first few misclassified ids of each kind (the numbers stay right); null when even that
    /// does not fit.
    /// </summary>
    public static string? StoredText(TrainingReport report, int reducedIds = 20)
    {
        ArgumentNullException.ThrowIfNull(report);
        var text = Serialize(report);
        if (text.Length <= TrainingRules.MaxReportLength)
        {
            return text;
        }

        var test = report.Test with
        {
            FalseNegativeIds = [.. report.Test.FalseNegativeIds.Take(reducedIds)],
            FalsePositiveIds = [.. report.Test.FalsePositiveIds.Take(reducedIds)],
        };
        text = Serialize(report with { Test = test });
        return text.Length <= TrainingRules.MaxReportLength ? text : null;
    }

    private static void WriteFile(Utf8JsonWriter writer, string name, ModelFileInfo file, string? extraName, int extraValue)
    {
        writer.WriteStartObject(name);
        writer.WriteString("file", file.FileName);
        writer.WriteString("sha256", file.Sha256);
        writer.WriteNumber("size", file.Size);
        if (extraName is not null)
        {
            writer.WriteNumber(extraName, extraValue);
        }

        writer.WriteEndObject();
    }

    private static void WriteAurocs(Utf8JsonWriter writer, ModelAurocs aurocs)
    {
        writer.WriteStartObject("model_auroc");
        writer.WriteNumber("patchcore", aurocs.Patchcore);
        writer.WriteNumber("segformer", aurocs.Segformer);
        writer.WriteNumber("unetpp", aurocs.Unetpp);
        writer.WriteEndObject();
    }

    private static void WriteInterval(Utf8JsonWriter writer, string name, ProportionInterval interval)
    {
        writer.WriteStartObject(name);
        writer.WriteNumber("value", interval.Value);
        writer.WriteNumber("low", interval.Low);
        writer.WriteNumber("high", interval.High);
        writer.WriteEndObject();
    }

    private static void WriteIds(Utf8JsonWriter writer, string name, IReadOnlyList<long> ids)
    {
        writer.WriteStartArray(name);
        foreach (var id in ids)
        {
            writer.WriteNumberValue(id);
        }

        writer.WriteEndArray();
    }

    private static TrainingReport Parse(JsonElement root)
    {
        Require(root.ValueKind == JsonValueKind.Object);

        var engineVersion = root.GetProperty("engine_version").GetString();
        Require(IsEngineVersion(engineVersion));

        var duration = Fraction(root.GetProperty("duration_seconds"), 0, MaxDurationSeconds);
        var device = root.GetProperty("device").GetString();
        Require(device is "cuda" or "cpu");
        var seed = Int(root.GetProperty("seed"), TrainingRules.MinSeed, TrainingRules.MaxSeed);

        var dataset = ParseDataset(root.GetProperty("dataset"));
        var models = ParseModels(root.GetProperty("models"));
        var validation = ParseValidation(root.GetProperty("validation"), engineVersion!, dataset);
        var test = ParseTest(root.GetProperty("test"));

        // The parts of one report describe the same dataset (the validation part is checked
        // against the training part in ParseValidation).
        Require(test.Ok == dataset.TestOk && test.Defect == dataset.TestDefect);
        Require(test.DefectTypes.Select(t => t.ClassIndex).SequenceEqual(dataset.DefectTypes.Select(t => t.ClassIndex)));

        return new TrainingReport(engineVersion!, duration, device!, seed, dataset, models, validation, test);
    }

    private static TrainingDatasetSummary ParseDataset(JsonElement element)
    {
        var trainDefect = Int(element.GetProperty("train_defect"), 0, MaxCount);
        var types = new List<TrainingDefectTypeCount>();
        var typesElement = element.GetProperty("defect_types");
        Require(typesElement.ValueKind == JsonValueKind.Array && typesElement.GetArrayLength() is >= 1 and <= TrainingRules.MaxDefectTypes);
        var previous = 0;
        foreach (var item in typesElement.EnumerateArray())
        {
            var classIndex = Int(item.GetProperty("class_index"), 1, 255);

            // Ordered by class index, so no type appears twice.
            Require(classIndex > previous);
            previous = classIndex;
            types.Add(new TrainingDefectTypeCount(classIndex, Int(item.GetProperty("train"), 0, MaxCount), Int(item.GetProperty("test"), 0, MaxCount)));
        }

        return new TrainingDatasetSummary(
            Int(element.GetProperty("train_ok"), 0, MaxCount),
            trainDefect,
            Int(element.GetProperty("train_defect_annotated"), 0, trainDefect),
            Int(element.GetProperty("test_ok"), 0, MaxCount),
            Int(element.GetProperty("test_defect"), 0, MaxCount),
            types);
    }

    private static TrainingModelFiles ParseModels(JsonElement element)
    {
        Require(element.ValueKind == JsonValueKind.Object);
        var patchcore = element.GetProperty("patchcore");
        var segformer = element.GetProperty("segformer");
        var unetpp = element.GetProperty("unetpp");
        return new TrainingModelFiles(
            ParseFile(patchcore, ProjectPaths.PatchcoreFile),
            Int(patchcore.GetProperty("memory_patches"), 1, int.MaxValue),
            ParseFile(segformer, ProjectPaths.SegformerFile),
            Int(segformer.GetProperty("epochs"), 1, TrainingRules.MaxEpochsLimit),
            ParseFile(unetpp, ProjectPaths.UnetppFile),
            Int(unetpp.GetProperty("epochs"), 1, TrainingRules.MaxEpochsLimit),
            ParseFile(element.GetProperty("meta"), ProjectPaths.MetaFile));
    }

    private static ModelFileInfo ParseFile(JsonElement element, string expectedName)
    {
        Require(element.ValueKind == JsonValueKind.Object);
        Require(element.GetProperty("file").GetString() == expectedName);
        var sha = element.GetProperty("sha256").GetString();
        Require(IsSha256Hex(sha));
        var size = element.GetProperty("size").GetInt64();
        Require(size is >= 1 and <= ProjectPaths.MaxModelFileBytes);
        return new ModelFileInfo(expectedName, sha!, size);
    }

    private static TrainingValidation ParseValidation(JsonElement element, string engineVersion, TrainingDatasetSummary dataset)
    {
        var ok = Int(element.GetProperty("ok"), 0, MaxCount);
        var defect = Int(element.GetProperty("defect"), 0, MaxCount);
        var images = Int(element.GetProperty("images"), 0, MaxCount);
        Require(images == ok + defect);

        // The validation predictions are the training part of the dataset of the same report.
        Require(ok == dataset.TrainOk && defect == dataset.TrainDefect);

        // From 0.10.0 the report names the threshold rule, and the miss rate is null exactly for
        // the automatic one. An older report has neither rule nor null: its rate is a number, as
        // it always was, and a field of these names in it is ignored like any unknown field.
        var rateElement = element.GetProperty("max_miss_rate_permille");
        var namesRule = CarriesThresholdRule(engineVersion);
        int? missRate;
        if (namesRule)
        {
            var rule = element.GetProperty("threshold_rule").GetString();
            Require(rule is RuleBalanced or RuleMaxMissRate);
            Require((rule == RuleBalanced) == (rateElement.ValueKind == JsonValueKind.Null));
            missRate = rule == RuleBalanced ? null : Int(rateElement, TrainingRules.MinMissRatePermille, TrainingRules.MaxMissRatePermille);
        }
        else
        {
            missRate = Int(rateElement, TrainingRules.MinMissRatePermille, TrainingRules.MaxMissRatePermille);
        }

        var validation = new TrainingValidation(
            Int(element.GetProperty("folds"), 2, 10),
            images,
            ok,
            defect,
            Fraction(element.GetProperty("auroc"), 0, 1),
            ParseAurocs(element.GetProperty("model_auroc")),
            Fraction(element.GetProperty("threshold"), 0, 1),
            missRate,
            Int(element.GetProperty("missed"), 0, defect),
            Int(element.GetProperty("false_rejects"), 0, ok));

        if (namesRule)
        {
            // What the automatic rule gives on the same predictions: always present, and the
            // run's own numbers when that rule is the one the run used.
            var balancedElement = element.GetProperty("balanced");
            Require(balancedElement.ValueKind == JsonValueKind.Object);
            var balanced = new BalancedThreshold(
                Fraction(balancedElement.GetProperty("threshold"), 0, 1),
                Int(balancedElement.GetProperty("missed"), 0, defect),
                Int(balancedElement.GetProperty("false_rejects"), 0, ok));
            Require(missRate is not null
                || (balanced.Threshold == validation.Threshold && balanced.Missed == validation.Missed && balanced.FalseRejects == validation.FalseRejects));

            // And it really is the best the report itself knows of: the threshold in use never
            // does better by the automatic rule's own measure.
            Require(!BeatsBalanced(validation.Missed, validation.FalseRejects, balanced, dataset));
            validation = validation with { Balanced = balanced };
        }

        if (element.TryGetProperty("tradeoff", out var tradeoff))
        {
            var rows = ParseTradeoff(tradeoff, validation);
            if (validation.Balanced is { } best)
            {
                // From 0.10.0: exactly the rates of the contract, and no row beats the automatic rule.
                Require(HasContractRates(rows, validation.MaxMissRatePermille));
                foreach (var row in rows)
                {
                    Require(!BeatsBalanced(row.Missed, row.FalseRejects, best, dataset));
                }
            }

            return validation with { Tradeoff = rows };
        }

        // Only a report of an engine older than the field (one stored before it) may lack it.
        Require(!CarriesTradeoff(engineVersion));
        return validation;
    }

    /// <summary>
    /// What the automatic rule minimises, as the server compares it (docs/api.md): the missed-defect
    /// rate plus the false-reject rate, <c>missed / defect + false_rejects / ok</c>, multiplied by
    /// <c>defect × ok</c> so that it is an exact integer. The counts are those of the training
    /// part of the report's own dataset; at most 20 000 × 20 000 each, far inside a long.
    /// </summary>
    private static long BalancedCost(int missed, int falseRejects, TrainingDatasetSummary dataset) =>
        ((long)missed * dataset.TrainOk) + ((long)falseRejects * dataset.TrainDefect);

    /// <summary>
    /// True when a threshold with these numbers would have been chosen by the automatic rule
    /// instead of <paramref name="balanced"/>: a lower sum of the two rates, or the same sum with
    /// fewer missed defects (the rule's tie-break). Every threshold a report names is one of the
    /// candidates of that rule, so a report of the server never has one; equal sums with at least
    /// as many missed defects (a tie the rule resolved) are accepted.
    /// </summary>
    private static bool BeatsBalanced(int missed, int falseRejects, BalancedThreshold balanced, TrainingDatasetSummary dataset)
    {
        var cost = BalancedCost(missed, falseRejects, dataset);
        var best = BalancedCost(balanced.Missed, balanced.FalseRejects, dataset);
        return cost < best || (cost == best && missed < balanced.Missed);
    }

    /// <summary>
    /// Whether the rows (ascending by rate, each rate once: <see cref="ParseTradeoff"/>) are
    /// exactly the rates of the contract, plus the run's own rate when it has one.
    /// </summary>
    private static bool HasContractRates(List<ValidationTradeoffRow> rows, int? ownRate)
    {
        var expected = TradeoffRatesPermille.Length + (ownRate is { } own && Array.IndexOf(TradeoffRatesPermille, own) < 0 ? 1 : 0);
        if (rows.Count != expected)
        {
            return false;
        }

        foreach (var row in rows)
        {
            if (row.MaxMissRatePermille != ownRate && Array.IndexOf(TradeoffRatesPermille, row.MaxMissRatePermille) < 0)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Whether the engine that wrote a report sends <c>validation.tradeoff</c> (0.9.0 and later).
    /// A version whose major and minor numbers cannot be read is held to the newest contract.
    /// </summary>
    internal static bool CarriesTradeoff(string engineVersion) => IsAtLeast(engineVersion, TradeoffSince);

    /// <summary>
    /// Whether the engine that wrote a report sends <c>validation.threshold_rule</c> and
    /// <c>validation.balanced</c> and may send a null miss rate (0.10.0 and later). A version
    /// whose major and minor numbers cannot be read is held to the newest contract.
    /// </summary>
    internal static bool CarriesThresholdRule(string engineVersion) => IsAtLeast(engineVersion, ThresholdRuleSince);

    private static bool IsAtLeast(string engineVersion, (int Major, int Minor) since)
    {
        var core = engineVersion.AsSpan();
        var suffix = core.IndexOfAny('+', '-');
        if (suffix >= 0)
        {
            core = core[..suffix];
        }

        Span<Range> parts = stackalloc Range[3];
        if (core.Split(parts, '.') < 2
            || !int.TryParse(core[parts[0]], NumberStyles.None, CultureInfo.InvariantCulture, out var major)
            || !int.TryParse(core[parts[1]], NumberStyles.None, CultureInfo.InvariantCulture, out var minor))
        {
            return true;
        }

        return major > since.Major || (major == since.Major && minor >= since.Minor);
    }

    /// <summary>
    /// The rows of <c>validation.tradeoff</c>: ascending by rate, each within what its rate allows,
    /// moving the way a threshold can (up the rates: threshold and misses never lower, false
    /// rejects never higher), and the row of the run's own rate equal to the run's numbers. A run
    /// that used the automatic rule has no rate of its own, so no row is asked for. Which rates
    /// the rows must be, and how they stand to the automatic rule, is checked by the caller for
    /// the engines that promise it (0.10.0 and later).
    /// </summary>
    private static List<ValidationTradeoffRow> ParseTradeoff(JsonElement element, TrainingValidation validation)
    {
        Require(element.ValueKind == JsonValueKind.Array && element.GetArrayLength() is >= 1 and <= MaxTradeoffRows);
        var rows = new List<ValidationTradeoffRow>(element.GetArrayLength());
        ValidationTradeoffRow? previous = null;
        var ownRateFound = false;
        foreach (var item in element.EnumerateArray())
        {
            Require(item.ValueKind == JsonValueKind.Object);
            var rate = Int(item.GetProperty("max_miss_rate_permille"), TrainingRules.MinMissRatePermille, TrainingRules.MaxMissRatePermille);
            var threshold = Fraction(item.GetProperty("threshold"), 0, 1);
            var missed = Int(item.GetProperty("missed"), 0, (int)((long)rate * validation.Defect / 1000));
            var falseRejects = Int(item.GetProperty("false_rejects"), 0, validation.Ok);
            var row = new ValidationTradeoffRow(rate, threshold, missed, falseRejects);

            if (previous is not null)
            {
                Require(rate > previous.MaxMissRatePermille
                    && threshold >= previous.Threshold
                    && missed >= previous.Missed
                    && falseRejects <= previous.FalseRejects);
            }

            if (rate == validation.MaxMissRatePermille)
            {
                Require(threshold == validation.Threshold && missed == validation.Missed && falseRejects == validation.FalseRejects);
                ownRateFound = true;
            }

            rows.Add(row);
            previous = row;
        }

        Require(ownRateFound || validation.MaxMissRatePermille is null);
        return rows;
    }

    private static TrainingTestResult ParseTest(JsonElement element)
    {
        // The test set always has both classes: otherwise the job does not start.
        var ok = Int(element.GetProperty("ok"), 1, MaxCount);
        var defect = Int(element.GetProperty("defect"), 1, MaxCount);
        var images = Int(element.GetProperty("images"), 2, MaxCount);
        Require(images == ok + defect);

        var truePositives = Int(element.GetProperty("true_positives"), 0, defect);
        var falseNegatives = Int(element.GetProperty("false_negatives"), 0, defect);
        var falsePositives = Int(element.GetProperty("false_positives"), 0, ok);
        var trueNegatives = Int(element.GetProperty("true_negatives"), 0, ok);
        Require(truePositives + falseNegatives == defect && falsePositives + trueNegatives == ok);

        var confidence = Fraction(element.GetProperty("confidence_level"), 0, 1);
        Require(Math.Abs(confidence - TrainingRules.ConfidenceLevel) <= ConfidenceTolerance);

        var accuracy = ParseInterval(element.GetProperty("accuracy"));
        var missRate = ParseInterval(element.GetProperty("miss_rate"));
        var falseRejectRate = ParseInterval(element.GetProperty("false_reject_rate"));

        // Whatever the server computed must agree with what the application computes itself.
        var computed = TrainingMetrics.FromConfusion(truePositives, falseNegatives, falsePositives, trueNegatives);
        Require(computed.Accuracy is { } a && TrainingMetrics.Agrees(accuracy, a));
        Require(computed.MissRate is { } m && TrainingMetrics.Agrees(missRate, m));
        Require(computed.FalseRejectRate is { } f && TrainingMetrics.Agrees(falseRejectRate, f));

        var falseNegativeIds = ParseIds(element.GetProperty("false_negative_ids"), falseNegatives);
        var falsePositiveIds = ParseIds(element.GetProperty("false_positive_ids"), falsePositives);

        var typesElement = element.GetProperty("defect_types");
        Require(typesElement.ValueKind == JsonValueKind.Array && typesElement.GetArrayLength() is >= 1 and <= TrainingRules.MaxDefectTypes);
        var types = new List<DefectTypeTestResult>(typesElement.GetArrayLength());
        var previous = 0;
        foreach (var item in typesElement.EnumerateArray())
        {
            var classIndex = Int(item.GetProperty("class_index"), 1, 255);
            Require(classIndex > previous);
            previous = classIndex;

            var typeImages = Int(item.GetProperty("images"), 0, defect);
            var detected = Int(item.GetProperty("detected"), 0, typeImages);
            var typeCorrect = Int(item.GetProperty("type_correct"), 0, detected);
            var iouElement = item.GetProperty("iou");
            double? iou = iouElement.ValueKind == JsonValueKind.Null ? null : Fraction(iouElement, 0, 1);
            types.Add(new DefectTypeTestResult(classIndex, typeImages, detected, typeCorrect, iou));
        }

        return new TrainingTestResult(
            images,
            ok,
            defect,
            truePositives,
            falseNegatives,
            falsePositives,
            trueNegatives,
            confidence,
            accuracy,
            missRate,
            falseRejectRate,
            Fraction(element.GetProperty("auroc"), 0, 1),
            ParseAurocs(element.GetProperty("model_auroc")),
            falseNegativeIds,
            falsePositiveIds,
            types);
    }

    private static ModelAurocs ParseAurocs(JsonElement element)
    {
        Require(element.ValueKind == JsonValueKind.Object);
        return new ModelAurocs(
            Fraction(element.GetProperty("patchcore"), 0, 1),
            Fraction(element.GetProperty("segformer"), 0, 1),
            Fraction(element.GetProperty("unetpp"), 0, 1));
    }

    private static ProportionInterval ParseInterval(JsonElement element)
    {
        Require(element.ValueKind == JsonValueKind.Object);
        var value = Fraction(element.GetProperty("value"), 0, 1);
        var low = Fraction(element.GetProperty("low"), 0, 1);
        var high = Fraction(element.GetProperty("high"), 0, 1);
        Require(low <= value && value <= high);
        return new ProportionInterval(value, low, high);
    }

    /// <summary>Positive ids in ascending order (so none twice), at most 200 and never more than the mistakes they list.</summary>
    private static List<long> ParseIds(JsonElement element, int mistakes)
    {
        Require(element.ValueKind == JsonValueKind.Array && element.GetArrayLength() <= Math.Min(mistakes, TrainingRules.MaxListedIds));
        var ids = new List<long>(element.GetArrayLength());
        long previous = 0;
        foreach (var item in element.EnumerateArray())
        {
            var id = item.GetInt64();
            Require(id > previous);
            previous = id;
            ids.Add(id);
        }

        return ids;
    }

    /// <summary>A whole number in the range; a number with a fraction or outside it is refused.</summary>
    private static int Int(JsonElement element, int min, int max)
    {
        var value = element.GetInt32();
        Require(value >= min && value <= max);
        return value;
    }

    /// <summary>A finite number in the range.</summary>
    private static double Fraction(JsonElement element, double min, double max)
    {
        var value = element.GetDouble();
        Require(double.IsFinite(value) && value >= min && value <= max);
        return value;
    }

    /// <summary>1–20 characters among letters, digits and <c>. + _ -</c> (the rule of the database column).</summary>
    private static bool IsEngineVersion(string? value)
    {
        if (value is not { Length: > 0 and <= TrainingRules.MaxEngineVersionLength })
        {
            return false;
        }

        foreach (var c in value)
        {
            if (!(char.IsAsciiLetterOrDigit(c) || c is '.' or '+' or '_' or '-'))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsSha256Hex(string? value)
    {
        if (value is not { Length: 64 })
        {
            return false;
        }

        foreach (var c in value)
        {
            if (c is not ((>= '0' and <= '9') or (>= 'a' and <= 'f')))
            {
                return false;
            }
        }

        return true;
    }

    private static void Require(bool condition)
    {
        if (!condition)
        {
            throw new FormatException();
        }
    }
}
