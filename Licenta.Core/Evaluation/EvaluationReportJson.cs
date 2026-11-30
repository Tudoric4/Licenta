using System.Buffers;
using System.Text;
using System.Text.Json;

namespace Licenta.Core.Evaluation;

/// <summary>
/// Reads and writes an <see cref="EvaluationReport"/> in the form of docs/api.md. What the ML
/// server sends, and what comes back from the database, is checked like any other input: a
/// report with a missing field, a number out of range or a verdict that contradicts its own
/// findings is refused as a whole. Fields this build does not know are ignored.
/// </summary>
public static class EvaluationReportJson
{
    private const int MaxCodeLength = 64;
    private const int MaxDefectTypes = 255;
    private const double MaxDurationSeconds = 7 * 24 * 3600;

    private static readonly EvaluationGroup[] ScoredGroups =
        [EvaluationGroup.Quantity, EvaluationGroup.Quality, EvaluationGroup.Diversity, EvaluationGroup.Estimate];

    /// <summary>The report in <paramref name="json"/>, or null when it is not a valid one.</summary>
    public static EvaluationReport? TryParse(string? json)
    {
        if (string.IsNullOrEmpty(json) || json.Length > EvaluationLimits.MaxReportLength)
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
    public static EvaluationReport? TryParse(JsonElement root)
    {
        try
        {
            return Parse(root);
        }
        catch (Exception ex) when (ex is FormatException or InvalidOperationException or KeyNotFoundException)
        {
            // Wrong type, missing field or a value out of range: not a report.
            return null;
        }
    }

    /// <summary>The report as JSON text, in the same form <see cref="TryParse(string?)"/> reads.</summary>
    public static string Serialize(EvaluationReport report)
    {
        ArgumentNullException.ThrowIfNull(report);

        var buffer = new ArrayBufferWriter<byte>(4096);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("engine_version", report.EngineVersion);
            writer.WriteNumber("score", report.Score);
            writer.WriteString("verdict", Name(report.Verdict));
            writer.WriteNumber("duration_seconds", Math.Round(report.DurationSeconds, 3));
            if (report.Device is null)
            {
                writer.WriteNull("device");
            }
            else
            {
                writer.WriteString("device", report.Device);
            }

            writer.WriteStartObject("summary");
            writer.WriteNumber("images", report.Summary.Images);
            writer.WriteNumber("ok", report.Summary.Ok);
            writer.WriteNumber("defect", report.Summary.Defect);
            writer.WriteNumber("train", report.Summary.Train);
            writer.WriteNumber("test", report.Summary.Test);
            writer.WriteNumber("annotated", report.Summary.Annotated);
            writer.WriteStartArray("defect_types");
            foreach (var type in report.Summary.DefectTypes)
            {
                writer.WriteStartObject();
                writer.WriteNumber("class_index", type.ClassIndex);
                writer.WriteNumber("images", type.Images);
                writer.WriteNumber("train", type.Train);
                writer.WriteNumber("test", type.Test);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            writer.WriteEndObject();

            writer.WriteStartArray("groups");
            foreach (var group in report.Groups)
            {
                writer.WriteStartObject();
                writer.WriteString("name", Name(group.Group));
                writer.WriteString("status", group.Ran ? "done" : "skipped");
                if (group.Ran)
                {
                    writer.WriteNull("reason");
                    writer.WriteNumber("score", group.Score ?? 0);
                }
                else
                {
                    writer.WriteString("reason", Name(group.SkipReason));
                    writer.WriteNull("score");
                }

                writer.WriteEndObject();
            }

            writer.WriteEndArray();

            writer.WriteStartArray("findings");
            foreach (var finding in report.Findings)
            {
                writer.WriteStartObject();
                writer.WriteString("code", finding.Code);
                writer.WriteString("group", Name(finding.Group));
                writer.WriteString("severity", Name(finding.Severity));
                if (finding.ClassIndex is { } classIndex)
                {
                    writer.WriteNumber("class_index", classIndex);
                }
                else
                {
                    writer.WriteNull("class_index");
                }

                writer.WriteStartObject("values");
                foreach (var (name, value) in finding.Values)
                {
                    writer.WriteNumber(name, value);
                }

                writer.WriteEndObject();
                writer.WriteStartArray("image_ids");
                foreach (var id in finding.ImageIds)
                {
                    writer.WriteNumberValue(id);
                }

                writer.WriteEndArray();
                writer.WriteNumber("image_count", finding.ImageCount);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();

            if (report.Estimate is { } estimate)
            {
                writer.WriteStartObject("estimate");
                writer.WriteString("metric", "auroc");
                writer.WriteNumber("target", estimate.Target);
                writer.WriteStartArray("points");
                foreach (var point in estimate.Points)
                {
                    writer.WriteStartObject();
                    writer.WriteNumber("ok_train_images", point.OkTrainImages);
                    writer.WriteNumber("value", point.Value);
                    writer.WriteNumber("spread", point.Spread);
                    writer.WriteEndObject();
                }

                writer.WriteEndArray();
                writer.WriteString("trend", Name(estimate.Trend));
                if (estimate.OkTrainNeeded is { } needed)
                {
                    writer.WriteNumber("ok_train_needed", needed);
                }
                else
                {
                    writer.WriteNull("ok_train_needed");
                }

                writer.WriteEndObject();
            }
            else
            {
                writer.WriteNull("estimate");
            }

            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    public static string Name(EvaluationVerdict verdict) => verdict switch
    {
        EvaluationVerdict.Red => "red",
        EvaluationVerdict.Yellow => "yellow",
        _ => "green",
    };

    private static EvaluationReport Parse(JsonElement root)
    {
        Require(root.ValueKind == JsonValueKind.Object);

        var engineVersion = root.GetProperty("engine_version").GetString();
        Require(engineVersion is { Length: > 0 and <= EvaluationLimits.MaxEngineVersionLength } && IsPlainAscii(engineVersion));

        var score = Int(root.GetProperty("score"), 0, 100);
        var verdict = root.GetProperty("verdict").GetString() switch
        {
            "red" => EvaluationVerdict.Red,
            "yellow" => EvaluationVerdict.Yellow,
            "green" => EvaluationVerdict.Green,
            _ => throw new FormatException(),
        };

        var duration = root.GetProperty("duration_seconds").GetDouble();
        Require(double.IsFinite(duration) && duration is >= 0 and <= MaxDurationSeconds);

        var deviceElement = root.GetProperty("device");
        var device = deviceElement.ValueKind == JsonValueKind.Null ? null : deviceElement.GetString();
        Require(device is null or "cuda" or "cpu");

        var summary = ParseSummary(root.GetProperty("summary"));
        var groups = ParseGroups(root.GetProperty("groups"));
        var findings = ParseFindings(root.GetProperty("findings"));

        var estimateElement = root.GetProperty("estimate");
        var estimate = estimateElement.ValueKind == JsonValueKind.Null ? null : ParseEstimate(estimateElement);

        var report = new EvaluationReport(engineVersion!, score, verdict, duration, device, summary, groups, findings, estimate);

        // The verdict is a function of the findings, and it caps the score. A report that
        // disagrees with itself is not shown and not stored (the database checks the same).
        var expected = report.ErrorCount > 0
            ? EvaluationVerdict.Red
            : report.WarningCount > 0 ? EvaluationVerdict.Yellow : EvaluationVerdict.Green;
        Require(verdict == expected && score <= EvaluationLimits.ScoreCap(verdict));
        return report;
    }

    private static EvaluationSummary ParseSummary(JsonElement element)
    {
        const int Max = EvaluationLimits.MaxImages;
        var types = new List<DefectTypeCount>();
        var typesElement = element.GetProperty("defect_types");
        Require(typesElement.ValueKind == JsonValueKind.Array && typesElement.GetArrayLength() <= MaxDefectTypes);
        var previousClass = 0;
        foreach (var item in typesElement.EnumerateArray())
        {
            var classIndex = Int(item.GetProperty("class_index"), 1, 255);

            // Ordered by class index, so no type appears twice.
            Require(classIndex > previousClass);
            previousClass = classIndex;
            types.Add(new DefectTypeCount(
                classIndex,
                Int(item.GetProperty("images"), 0, Max),
                Int(item.GetProperty("train"), 0, Max),
                Int(item.GetProperty("test"), 0, Max)));
        }

        return new EvaluationSummary(
            Int(element.GetProperty("images"), 0, Max),
            Int(element.GetProperty("ok"), 0, Max),
            Int(element.GetProperty("defect"), 0, Max),
            Int(element.GetProperty("train"), 0, Max),
            Int(element.GetProperty("test"), 0, Max),
            Int(element.GetProperty("annotated"), 0, Max),
            types);
    }

    private static List<EvaluationGroupResult> ParseGroups(JsonElement element)
    {
        // Exactly the four scored groups, in the order of the contract.
        Require(element.ValueKind == JsonValueKind.Array && element.GetArrayLength() == ScoredGroups.Length);
        var groups = new List<EvaluationGroupResult>(ScoredGroups.Length);
        var index = 0;
        foreach (var item in element.EnumerateArray())
        {
            var group = ScoredGroups[index++];
            Require(item.GetProperty("name").GetString() == Name(group));

            var scoreElement = item.GetProperty("score");
            var reasonElement = item.GetProperty("reason");
            switch (item.GetProperty("status").GetString())
            {
                case "done":
                    Require(reasonElement.ValueKind == JsonValueKind.Null);
                    groups.Add(new EvaluationGroupResult(group, Ran: true, GroupSkipReason.None, Int(scoreElement, 0, 100)));
                    break;
                case "skipped":
                    Require(scoreElement.ValueKind == JsonValueKind.Null);
                    var reason = reasonElement.GetString() switch
                    {
                        "torch_unavailable" => GroupSkipReason.TorchUnavailable,
                        "backbone_unavailable" => GroupSkipReason.BackboneUnavailable,
                        "not_enough_data" => GroupSkipReason.NotEnoughData,
                        _ => throw new FormatException(),
                    };
                    groups.Add(new EvaluationGroupResult(group, Ran: false, reason, null));
                    break;
                default:
                    throw new FormatException();
            }
        }

        return groups;
    }

    private static List<EvaluationFinding> ParseFindings(JsonElement element)
    {
        Require(element.ValueKind == JsonValueKind.Array && element.GetArrayLength() <= EvaluationLimits.MaxFindings);
        var findings = new List<EvaluationFinding>(element.GetArrayLength());
        foreach (var item in element.EnumerateArray())
        {
            var code = item.GetProperty("code").GetString();
            Require(IsIdentifier(code));

            var group = item.GetProperty("group").GetString() switch
            {
                "quantity" => EvaluationGroup.Quantity,
                "quality" => EvaluationGroup.Quality,
                "diversity" => EvaluationGroup.Diversity,
                "estimate" => EvaluationGroup.Estimate,
                "environment" => EvaluationGroup.Environment,
                _ => throw new FormatException(),
            };
            var severity = item.GetProperty("severity").GetString() switch
            {
                "error" => FindingSeverity.Error,
                "warning" => FindingSeverity.Warning,
                "info" => FindingSeverity.Info,
                _ => throw new FormatException(),
            };

            var classElement = item.GetProperty("class_index");
            int? classIndex = classElement.ValueKind == JsonValueKind.Null ? null : Int(classElement, 1, 255);

            var valuesElement = item.GetProperty("values");
            Require(valuesElement.ValueKind == JsonValueKind.Object);
            var values = new Dictionary<string, long>(StringComparer.Ordinal);
            foreach (var property in valuesElement.EnumerateObject())
            {
                Require(values.Count < EvaluationLimits.MaxFindingValues && IsIdentifier(property.Name));
                Require(values.TryAdd(property.Name, property.Value.GetInt64()));
            }

            var idsElement = item.GetProperty("image_ids");
            Require(idsElement.ValueKind == JsonValueKind.Array && idsElement.GetArrayLength() <= EvaluationLimits.MaxFindingImages);
            var ids = new List<long>(idsElement.GetArrayLength());
            long previous = 0;
            foreach (var idElement in idsElement.EnumerateArray())
            {
                var id = idElement.GetInt64();

                // Positive and ascending, so no image appears twice.
                Require(id > previous);
                previous = id;
                ids.Add(id);
            }

            var imageCount = Int(item.GetProperty("image_count"), ids.Count, EvaluationLimits.MaxImages);
            findings.Add(new EvaluationFinding(code!, group, severity, classIndex, values, ids, imageCount));
        }

        return findings;
    }

    private static EvaluationEstimate ParseEstimate(JsonElement element)
    {
        var target = element.GetProperty("target").GetDouble();
        Require(double.IsFinite(target) && target is > 0 and < 1);

        var pointsElement = element.GetProperty("points");
        Require(pointsElement.ValueKind == JsonValueKind.Array && pointsElement.GetArrayLength() is >= 1 and <= EvaluationLimits.MaxEstimatePoints);
        var points = new List<EstimatePoint>(pointsElement.GetArrayLength());
        foreach (var item in pointsElement.EnumerateArray())
        {
            var value = item.GetProperty("value").GetDouble();
            var spread = item.GetProperty("spread").GetDouble();
            Require(double.IsFinite(value) && value is >= 0 and <= 1 && double.IsFinite(spread) && spread is >= 0 and <= 1);
            points.Add(new EstimatePoint(Int(item.GetProperty("ok_train_images"), 1, EvaluationLimits.MaxImages), value, spread));
        }

        var trend = element.GetProperty("trend").GetString() switch
        {
            "reached" => EstimateTrend.Reached,
            "improving" => EstimateTrend.Improving,
            "flat" => EstimateTrend.Flat,
            _ => throw new FormatException(),
        };

        var neededElement = element.GetProperty("ok_train_needed");
        int? needed = neededElement.ValueKind == JsonValueKind.Null ? null : Int(neededElement, 1, int.MaxValue);
        return new EvaluationEstimate(target, points, trend, needed);
    }

    private static string Name(EvaluationGroup group) => group switch
    {
        EvaluationGroup.Quantity => "quantity",
        EvaluationGroup.Quality => "quality",
        EvaluationGroup.Diversity => "diversity",
        EvaluationGroup.Estimate => "estimate",
        _ => "environment",
    };

    private static string Name(FindingSeverity severity) => severity switch
    {
        FindingSeverity.Error => "error",
        FindingSeverity.Warning => "warning",
        _ => "info",
    };

    private static string Name(GroupSkipReason reason) => reason switch
    {
        GroupSkipReason.TorchUnavailable => "torch_unavailable",
        GroupSkipReason.BackboneUnavailable => "backbone_unavailable",
        _ => "not_enough_data",
    };

    private static string Name(EstimateTrend trend) => trend switch
    {
        EstimateTrend.Reached => "reached",
        EstimateTrend.Improving => "improving",
        _ => "flat",
    };

    /// <summary>A whole number in the range; a number with a fraction or outside it is refused.</summary>
    private static int Int(JsonElement element, int min, int max)
    {
        var value = element.GetInt32();
        Require(value >= min && value <= max);
        return value;
    }

    /// <summary>Lower-case letters, digits and underscores, starting with a letter: the form of every code and value name.</summary>
    private static bool IsIdentifier(string? value)
    {
        if (value is not { Length: > 0 and <= MaxCodeLength } || value[0] is not (>= 'a' and <= 'z'))
        {
            return false;
        }

        foreach (var c in value)
        {
            if (c is not ((>= 'a' and <= 'z') or (>= '0' and <= '9') or '_'))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsPlainAscii(string value)
    {
        foreach (var c in value)
        {
            if (c is < '!' or > '~')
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
