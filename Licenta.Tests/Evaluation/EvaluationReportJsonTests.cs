using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Licenta.Core.Evaluation;

namespace Licenta.Tests.Evaluation;

public sealed class EvaluationReportJsonTests
{
    // ----- helpers -----

    /// <summary>The self-consistent example with one change: the value at the path (raw JSON text), or removed when null.</summary>
    private static string With(string path, string? rawJson)
    {
        var root = TestReports.ConsistentExample();
        Change(root, path, rawJson);
        return root.ToJsonString();
    }

    private static void Change(JsonObject root, string path, string? rawJson)
    {
        var tokens = new List<object>();
        foreach (var part in path.Split('.'))
        {
            var bracket = part.IndexOf('[', StringComparison.Ordinal);
            if (bracket < 0)
            {
                tokens.Add(part);
                continue;
            }

            tokens.Add(part[..bracket]);
            tokens.Add(int.Parse(part[(bracket + 1)..^1], CultureInfo.InvariantCulture));
        }

        JsonNode? node = root;
        for (var i = 0; i < tokens.Count - 1; i++)
        {
            node = tokens[i] is int index ? node![index] : node![(string)tokens[i]];
        }

        var value = rawJson is null ? null : JsonNode.Parse(rawJson);
        switch (tokens[^1])
        {
            case int last:
                node!.AsArray()[last] = value;
                break;
            case string key when rawJson is null:
                ((JsonObject)node!).Remove(key);
                break;
            case string key:
                ((JsonObject)node!)[key] = value;
                break;
        }
    }

    private static string Mutate(Action<JsonObject> change)
    {
        var root = TestReports.ConsistentExample();
        change(root);
        return root.ToJsonString();
    }

    private static string Finding(string severity = "warning", string code = "blurry_images", string ids = "[]", int count = 0, string values = "{}") =>
        $$"""{"code":"{{code}}","group":"quality","severity":"{{severity}}","class_index":null,"values":{{values}},"image_ids":{{ids}},"image_count":{{count}}}""";

    /// <summary>The example with its findings replaced and the verdict and score set.</summary>
    private static string WithFindings(string verdict, int score, params string[] findings) =>
        Mutate(root =>
        {
            root["verdict"] = verdict;
            root["score"] = score;
            root["findings"] = JsonNode.Parse("[" + string.Join(",", findings) + "]");
        });

    // ----- the example of docs/api.md -----

    [Fact]
    public void The_example_of_the_api_document_is_accepted_as_it_is()
    {
        Assert.NotNull(EvaluationReportJson.TryParse(TestReports.ApiExample));
    }

    [Fact]
    public void The_example_of_the_api_document_is_the_one_the_tests_use()
    {
        // The copy in TestReports must not drift from the document.
        var document = File.ReadAllText(Path.Combine(RepositoryRoot(), "docs", "api.md")).ReplaceLineEndings("\n");
        var example = string.Join("\n", TestReports.ApiExample.ReplaceLineEndings("\n").Split('\n').Select(line => line.Trim()));
        var normalized = string.Join("\n", document.Split('\n').Select(line => line.Trim()));

        Assert.Contains(example.Trim(), normalized, StringComparison.Ordinal);
    }

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Licenta.slnx")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("The repository root was not found.");
    }

    [Fact]
    public void A_full_valid_report_parses_to_the_expected_object()
    {
        var report = EvaluationReportJson.TryParse(TestReports.ConsistentExample().ToJsonString());

        Assert.NotNull(report);
        Assert.Equal("0.5.0", report.EngineVersion);
        Assert.Equal(40, report.Score);
        Assert.Equal(EvaluationVerdict.Red, report.Verdict);
        Assert.Equal(12.3, report.DurationSeconds);
        Assert.Equal("cuda", report.Device);
        Assert.Equal(380, report.Summary.Images);
        Assert.Equal((300, 80, 304, 76, 78), (report.Summary.Ok, report.Summary.Defect, report.Summary.Train, report.Summary.Test, report.Summary.Annotated));
        Assert.Equal([new DefectTypeCount(1, 50, 40, 10)], report.Summary.DefectTypes);
        Assert.Equal(
            [
                new EvaluationGroupResult(EvaluationGroup.Quantity, true, GroupSkipReason.None, 80),
                new EvaluationGroupResult(EvaluationGroup.Quality, true, GroupSkipReason.None, 90),
                new EvaluationGroupResult(EvaluationGroup.Diversity, false, GroupSkipReason.BackboneUnavailable, null),
                new EvaluationGroupResult(EvaluationGroup.Estimate, true, GroupSkipReason.None, 60),
            ],
            report.Groups);

        var finding = Assert.Single(report.Findings);
        Assert.Equal("too_few_defect_images", finding.Code);
        Assert.Equal(EvaluationGroup.Quantity, finding.Group);
        Assert.Equal(FindingSeverity.Error, finding.Severity);
        Assert.Equal(1, finding.ClassIndex);
        Assert.Equal(new Dictionary<string, long> { ["have"] = 15, ["need"] = 30, ["missing"] = 15 }, finding.Values);
        Assert.Empty(finding.ImageIds);
        Assert.Equal(0, finding.ImageCount);
        Assert.Equal(1, report.ErrorCount);
        Assert.Equal(0, report.WarningCount);

        Assert.NotNull(report.Estimate);
        Assert.Equal(0.99, report.Estimate.Target);
        Assert.Equal([new EstimatePoint(20, 0.91, 0.02)], report.Estimate.Points);
        Assert.Equal(EstimateTrend.Improving, report.Estimate.Trend);
        Assert.Equal(140, report.Estimate.OkTrainNeeded);
    }

    // Reports saved before the test-set size followed the exact interval hold the numbers of
    // the rule of three (need = ceil(3000 / (1000 - target)), supported = 1000 - ceil(3000 / have),
    // 0 for three pictures or fewer). They are stored text and must still be read as they are.
    [Theory]
    [InlineData(250, 300, 50, 988)]
    [InlineData(5, 300, 295, 400)]
    [InlineData(3, 300, 297, 0)]
    [InlineData(2999, 3000, 1, 998)]
    public void A_report_saved_with_the_old_test_set_rule_is_still_read(int have, int need, int missing, int supported)
    {
        var stored = TestReports.Json(TestReports.Report(
        [
            TestReports.Finding(
                "test_set_too_small",
                FindingSeverity.Warning,
                EvaluationGroup.Quantity,
                values: [TestReports.V("have", have), TestReports.V("need", need), TestReports.V("missing", missing), TestReports.V("supported_permille", supported)]),
        ]));

        var report = EvaluationReportJson.TryParse(stored);

        Assert.NotNull(report);
        Assert.Equal(EvaluationVerdict.Yellow, report.Verdict);
        var finding = Assert.Single(report.Findings);
        Assert.Equal("test_set_too_small", finding.Code);
        Assert.Equal(have, finding.Value("have"));
        Assert.Equal(need, finding.Value("need"));
        Assert.Equal(missing, finding.Value("missing"));
        Assert.Equal(supported, finding.Value("supported_permille"));
    }

    [Fact]
    public void The_element_overload_reads_the_same_report_and_refuses_a_non_object()
    {
        using var valid = JsonDocument.Parse(TestReports.ConsistentExample().ToJsonString());
        using var array = JsonDocument.Parse("[]");

        Assert.NotNull(EvaluationReportJson.TryParse(valid.RootElement));
        Assert.Null(EvaluationReportJson.TryParse(array.RootElement));
    }

    // ----- round trip -----

    [Fact]
    public void Serialize_then_parse_gives_an_equal_report()
    {
        var report = TestReports.Report(
            [
                TestReports.Finding("too_few_ok_images", FindingSeverity.Error, EvaluationGroup.Quantity, values: [TestReports.V("have", 40), TestReports.V("need", 100), TestReports.V("missing", 60)]),
                TestReports.Finding("too_few_defect_images", FindingSeverity.Error, EvaluationGroup.Quantity, 3, [TestReports.V("have", 2)], [4, 9, 12], 30),
                TestReports.Finding("near_duplicates", FindingSeverity.Warning, EvaluationGroup.Quality, imageIds: Enumerable.Range(1, 200).Select(i => (long)i * 3), imageCount: 450),
                TestReports.Finding("unusual_images", FindingSeverity.Info, EvaluationGroup.Diversity, imageIds: [long.MaxValue]),
                TestReports.Finding("ml_environment_incomplete", FindingSeverity.Warning, EvaluationGroup.Environment),
                TestReports.Finding("some_future_code", FindingSeverity.Info, EvaluationGroup.Estimate, 255, [TestReports.V("x", -5), TestReports.V("big", 9_000_000_000)]),
            ],
            score: 31,
            estimate: new EvaluationEstimate(0.995, [new EstimatePoint(10, 0.5, 0), new EstimatePoint(20, 0.75, 0.125), new EstimatePoint(40, 1, 1)], EstimateTrend.Flat, null),
            durationSeconds: 12.345);

        var parsed = EvaluationReportJson.TryParse(EvaluationReportJson.Serialize(report));

        Assert.NotNull(parsed);
        TestReports.AssertEqual(report, parsed);
    }

    [Fact]
    public void A_green_report_without_estimate_or_device_and_with_every_skip_reason_round_trips()
    {
        var report = new EvaluationReport(
            "1.0.0",
            100,
            EvaluationVerdict.Green,
            0,
            null,
            new EvaluationSummary(0, 0, 0, 0, 0, 0, []),
            [
                new EvaluationGroupResult(EvaluationGroup.Quantity, true, GroupSkipReason.None, 100),
                new EvaluationGroupResult(EvaluationGroup.Quality, false, GroupSkipReason.NotEnoughData, null),
                new EvaluationGroupResult(EvaluationGroup.Diversity, false, GroupSkipReason.TorchUnavailable, null),
                new EvaluationGroupResult(EvaluationGroup.Estimate, false, GroupSkipReason.BackboneUnavailable, null),
            ],
            [],
            null);

        var json = EvaluationReportJson.Serialize(report);
        var parsed = EvaluationReportJson.TryParse(json);

        Assert.NotNull(parsed);
        TestReports.AssertEqual(report, parsed);
        Assert.Contains("\"estimate\":null", json, StringComparison.Ordinal);
        Assert.Contains("\"device\":null", json, StringComparison.Ordinal);
    }

    [Fact]
    public void The_reached_trend_and_a_needed_count_round_trip()
    {
        var report = TestReports.Report(estimate: new EvaluationEstimate(0.9, [new EstimatePoint(5, 0.93, 0.01)], EstimateTrend.Reached, 5));

        var parsed = EvaluationReportJson.TryParse(EvaluationReportJson.Serialize(report));

        Assert.NotNull(parsed);
        TestReports.AssertEqual(report, parsed);
    }

    [Fact]
    public void The_duration_is_written_with_three_decimals()
    {
        var parsed = EvaluationReportJson.TryParse(EvaluationReportJson.Serialize(TestReports.Report(durationSeconds: 1.23456)));

        Assert.NotNull(parsed);
        Assert.Equal(1.235, parsed.DurationSeconds);
    }

    [Fact]
    public void Serialize_refuses_null()
    {
        Assert.Throws<ArgumentNullException>(() => EvaluationReportJson.Serialize(null!));
    }

    [Theory]
    [InlineData(EvaluationVerdict.Red, "red")]
    [InlineData(EvaluationVerdict.Yellow, "yellow")]
    [InlineData(EvaluationVerdict.Green, "green")]
    public void The_verdict_has_its_wire_name(EvaluationVerdict verdict, string name)
    {
        Assert.Equal(name, EvaluationReportJson.Name(verdict));
    }

    [Theory]
    [InlineData(EvaluationVerdict.Red, 49)]
    [InlineData(EvaluationVerdict.Yellow, 89)]
    [InlineData(EvaluationVerdict.Green, 100)]
    public void Each_verdict_caps_the_score(EvaluationVerdict verdict, int cap)
    {
        Assert.Equal(cap, EvaluationLimits.ScoreCap(verdict));
    }

    [Fact]
    public void Findings_are_counted_by_severity_and_values_are_looked_up_by_name()
    {
        var report = TestReports.Report(
        [
            TestReports.Finding(severity: FindingSeverity.Error),
            TestReports.Finding(severity: FindingSeverity.Warning),
            TestReports.Finding(severity: FindingSeverity.Warning),
            TestReports.Finding(severity: FindingSeverity.Info, values: [TestReports.V("count", 7)]),
        ]);

        Assert.Equal(1, report.ErrorCount);
        Assert.Equal(2, report.WarningCount);
        Assert.Equal(7, report.Findings[3].Value("count"));
        Assert.Null(report.Findings[3].Value("missing"));
    }

    // ----- missing fields -----

    [Theory]
    [InlineData("engine_version")]
    [InlineData("score")]
    [InlineData("verdict")]
    [InlineData("duration_seconds")]
    [InlineData("device")]
    [InlineData("summary")]
    [InlineData("groups")]
    [InlineData("findings")]
    [InlineData("estimate")]
    [InlineData("summary.images")]
    [InlineData("summary.ok")]
    [InlineData("summary.defect")]
    [InlineData("summary.train")]
    [InlineData("summary.test")]
    [InlineData("summary.annotated")]
    [InlineData("summary.defect_types")]
    [InlineData("summary.defect_types[0].class_index")]
    [InlineData("summary.defect_types[0].images")]
    [InlineData("summary.defect_types[0].train")]
    [InlineData("summary.defect_types[0].test")]
    [InlineData("groups[0].name")]
    [InlineData("groups[0].status")]
    [InlineData("groups[0].reason")]
    [InlineData("groups[0].score")]
    [InlineData("findings[0].code")]
    [InlineData("findings[0].group")]
    [InlineData("findings[0].severity")]
    [InlineData("findings[0].class_index")]
    [InlineData("findings[0].values")]
    [InlineData("findings[0].image_ids")]
    [InlineData("findings[0].image_count")]
    [InlineData("estimate.target")]
    [InlineData("estimate.points")]
    [InlineData("estimate.trend")]
    [InlineData("estimate.ok_train_needed")]
    [InlineData("estimate.points[0].ok_train_images")]
    [InlineData("estimate.points[0].value")]
    [InlineData("estimate.points[0].spread")]
    public void A_missing_field_refuses_the_report(string path)
    {
        Assert.Null(EvaluationReportJson.TryParse(With(path, null)));
    }

    // ----- wrong types, fractions, ranges, unknown names -----

    [Theory]
    // wrong type
    [InlineData("engine_version", "5")]
    [InlineData("engine_version", "null")]
    [InlineData("score", "\"40\"")]
    [InlineData("score", "null")]
    [InlineData("score", "true")]
    [InlineData("verdict", "1")]
    [InlineData("verdict", "null")]
    [InlineData("duration_seconds", "\"12\"")]
    [InlineData("duration_seconds", "null")]
    [InlineData("device", "5")]
    [InlineData("summary", "[]")]
    [InlineData("summary", "null")]
    [InlineData("summary.images", "\"380\"")]
    [InlineData("summary.defect_types", "{}")]
    [InlineData("summary.defect_types", "null")]
    [InlineData("groups", "{}")]
    [InlineData("groups", "null")]
    [InlineData("findings", "{}")]
    [InlineData("findings", "null")]
    [InlineData("findings[0].code", "5")]
    [InlineData("findings[0].code", "null")]
    [InlineData("findings[0].values", "[]")]
    [InlineData("findings[0].values", "null")]
    [InlineData("findings[0].values.have", "\"15\"")]
    [InlineData("findings[0].values.have", "null")]
    [InlineData("findings[0].image_ids", "{}")]
    [InlineData("findings[0].image_ids", "null")]
    [InlineData("findings[0].image_ids", "[\"1\"]")]
    [InlineData("findings[0].image_count", "\"0\"")]
    [InlineData("estimate", "[]")]
    [InlineData("estimate.points", "{}")]
    [InlineData("estimate.target", "\"0.99\"")]
    [InlineData("estimate.points[0].value", "\"0.9\"")]
    [InlineData("estimate.ok_train_needed", "\"140\"")]
    // numbers with a fraction where a whole number is required
    [InlineData("score", "40.5")]
    [InlineData("summary.images", "380.5")]
    [InlineData("summary.ok", "300.5")]
    [InlineData("summary.defect_types[0].class_index", "1.5")]
    [InlineData("summary.defect_types[0].images", "50.5")]
    [InlineData("groups[0].score", "80.5")]
    [InlineData("findings[0].class_index", "1.5")]
    [InlineData("findings[0].values.have", "15.5")]
    [InlineData("findings[0].image_count", "0.5")]
    [InlineData("estimate.ok_train_needed", "140.5")]
    [InlineData("estimate.points[0].ok_train_images", "20.5")]
    // out of range
    [InlineData("score", "-1")]
    [InlineData("score", "101")]
    [InlineData("duration_seconds", "-0.001")]
    [InlineData("duration_seconds", "604800.5")]
    [InlineData("summary.images", "-1")]
    [InlineData("summary.images", "20001")]
    [InlineData("summary.ok", "20001")]
    [InlineData("summary.defect", "-1")]
    [InlineData("summary.train", "20001")]
    [InlineData("summary.test", "-1")]
    [InlineData("summary.annotated", "20001")]
    [InlineData("summary.defect_types[0].class_index", "0")]
    [InlineData("summary.defect_types[0].class_index", "256")]
    [InlineData("summary.defect_types[0].images", "-1")]
    [InlineData("summary.defect_types[0].train", "20001")]
    [InlineData("summary.defect_types[0].test", "-1")]
    [InlineData("groups[0].score", "-1")]
    [InlineData("groups[0].score", "101")]
    [InlineData("findings[0].class_index", "0")]
    [InlineData("findings[0].class_index", "256")]
    [InlineData("findings[0].image_count", "-1")]
    [InlineData("findings[0].image_count", "20001")]
    [InlineData("findings[0].values.have", "1e30")]
    [InlineData("estimate.target", "0")]
    [InlineData("estimate.target", "1")]
    [InlineData("estimate.target", "-0.5")]
    [InlineData("estimate.target", "1.5")]
    [InlineData("estimate.points[0].value", "-0.01")]
    [InlineData("estimate.points[0].value", "1.01")]
    [InlineData("estimate.points[0].spread", "-0.01")]
    [InlineData("estimate.points[0].spread", "1.01")]
    [InlineData("estimate.points[0].ok_train_images", "0")]
    [InlineData("estimate.points[0].ok_train_images", "20001")]
    [InlineData("estimate.ok_train_needed", "0")]
    [InlineData("estimate.ok_train_needed", "-3")]
    // unknown names (the names are case-sensitive)
    [InlineData("verdict", "\"purple\"")]
    [InlineData("verdict", "\"RED\"")]
    [InlineData("verdict", "\"\"")]
    [InlineData("device", "\"tpu\"")]
    [InlineData("device", "\"CUDA\"")]
    [InlineData("findings[0].severity", "\"fatal\"")]
    [InlineData("findings[0].severity", "\"Error\"")]
    [InlineData("findings[0].severity", "null")]
    [InlineData("findings[0].group", "\"other\"")]
    [InlineData("findings[0].group", "\"Quantity\"")]
    [InlineData("findings[0].group", "null")]
    [InlineData("groups[0].status", "\"pending\"")]
    [InlineData("groups[0].status", "null")]
    [InlineData("groups[2].reason", "\"gpu_on_fire\"")]
    [InlineData("groups[2].reason", "null")]
    [InlineData("estimate.trend", "\"up\"")]
    [InlineData("estimate.trend", "\"Flat\"")]
    [InlineData("estimate.trend", "null")]
    // engine version: 1 to 20 printable characters without spaces
    [InlineData("engine_version", "\"\"")]
    [InlineData("engine_version", "\"123456789012345678901\"")]
    [InlineData("engine_version", "\"0.5 0\"")]
    [InlineData("engine_version", "\"0.5.\\u00e9\"")]
    [InlineData("engine_version", "\"0.5.0\\n\"")]
    // codes and value names: lower-case letters, digits and underscores, starting with a letter
    [InlineData("findings[0].code", "\"\"")]
    [InlineData("findings[0].code", "\"Blurry\"")]
    [InlineData("findings[0].code", "\"1blurry\"")]
    [InlineData("findings[0].code", "\"_blurry\"")]
    [InlineData("findings[0].code", "\"blurry images\"")]
    [InlineData("findings[0].code", "\"blurry-images\"")]
    [InlineData("findings[0].code", "\"blurr\\u00e9\"")]
    [InlineData("findings[0].code", "\"a1234567890123456789012345678901234567890123456789012345678901234\"")]
    [InlineData("findings[0].values.Have", "1")]
    [InlineData("findings[0].values.1x", "1")]
    [InlineData("findings[0].values.a-b", "1")]
    [InlineData("findings[0].values._x", "1")]
    public void An_invalid_value_refuses_the_report(string path, string rawJson)
    {
        Assert.Null(EvaluationReportJson.TryParse(With(path, rawJson)));
    }

    [Theory]
    [InlineData("device", "null")]
    [InlineData("device", "\"cpu\"")]
    [InlineData("score", "0")]
    [InlineData("score", "49")]
    [InlineData("duration_seconds", "0")]
    [InlineData("duration_seconds", "604800")]
    [InlineData("summary.images", "20000")]
    [InlineData("summary.images", "0")]
    [InlineData("summary.defect_types[0].class_index", "255")]
    [InlineData("groups[0].score", "0")]
    [InlineData("groups[0].score", "100")]
    [InlineData("findings[0].class_index", "null")]
    [InlineData("findings[0].class_index", "255")]
    [InlineData("findings[0].values.have", "-9")]
    [InlineData("findings[0].values.have", "9007199254740991")]
    [InlineData("findings[0].image_count", "20000")]
    [InlineData("estimate", "null")]
    [InlineData("estimate.target", "0.001")]
    [InlineData("estimate.target", "0.999")]
    [InlineData("estimate.points[0].value", "0")]
    [InlineData("estimate.points[0].value", "1")]
    [InlineData("estimate.points[0].spread", "0")]
    [InlineData("estimate.points[0].spread", "1")]
    [InlineData("estimate.points[0].ok_train_images", "1")]
    [InlineData("estimate.points[0].ok_train_images", "20000")]
    [InlineData("estimate.ok_train_needed", "null")]
    [InlineData("estimate.ok_train_needed", "1")]
    [InlineData("estimate.trend", "\"reached\"")]
    [InlineData("estimate.trend", "\"flat\"")]
    [InlineData("engine_version", "\"a\"")]
    [InlineData("engine_version", "\"12345678901234567890\"")]
    [InlineData("engine_version", "\"0.5.0+cu~\"")]
    [InlineData("findings[0].code", "\"a\"")]
    [InlineData("findings[0].code", "\"a123456789012345678901234567890123456789012345678901234567890123\"")]
    [InlineData("findings[0].code", "\"some_future_code_9\"")]
    [InlineData("findings[0].values.x_1", "0")]
    public void The_limits_themselves_are_accepted(string path, string rawJson)
    {
        Assert.NotNull(EvaluationReportJson.TryParse(With(path, rawJson)));
    }

    [Fact]
    public void An_empty_value_name_is_refused()
    {
        var json = With("findings[0].values", "{}").Replace("\"values\":{}", "\"values\":{\"\":1}", StringComparison.Ordinal);

        Assert.Contains("\"\":1", json, StringComparison.Ordinal);
        Assert.Null(EvaluationReportJson.TryParse(json));
    }

    [Fact]
    public void A_value_name_given_twice_refuses_the_report()
    {
        var json = TestReports.ConsistentExample().ToJsonString()
            .Replace("\"have\":15", "\"have\":15,\"have\":16", StringComparison.Ordinal);

        Assert.Contains("\"have\":15,\"have\":16", json, StringComparison.Ordinal);
        Assert.Null(EvaluationReportJson.TryParse(json));
    }

    [Fact]
    public void At_most_sixteen_values_per_finding_are_accepted()
    {
        static string Values(int count) => "{" + string.Join(",", Enumerable.Range(1, count).Select(i => $"\"v{i}\":{i}")) + "}";

        Assert.NotNull(EvaluationReportJson.TryParse(With("findings[0].values", Values(16))));
        Assert.Null(EvaluationReportJson.TryParse(With("findings[0].values", Values(17))));
    }

    // ----- groups -----

    [Fact]
    public void The_groups_must_be_exactly_the_four_in_order()
    {
        Assert.Null(EvaluationReportJson.TryParse(Mutate(r => r["groups"]!.AsArray().RemoveAt(3))));
        Assert.Null(EvaluationReportJson.TryParse(Mutate(r => r["groups"]!.AsArray().RemoveAt(0))));
        Assert.Null(EvaluationReportJson.TryParse(Mutate(r => r["groups"] = new JsonArray())));
        Assert.Null(EvaluationReportJson.TryParse(Mutate(r => r["groups"]!.AsArray().Add(JsonNode.Parse("""{"name":"environment","status":"done","reason":null,"score":50}""")))));
        Assert.Null(EvaluationReportJson.TryParse(Mutate(r => r["groups"]!.AsArray().Add(r["groups"]![0]!.DeepClone()))));
        Assert.Null(EvaluationReportJson.TryParse(Mutate(r =>
        {
            // Quality and quantity swapped.
            var groups = r["groups"]!.AsArray();
            var first = groups[0]!.DeepClone();
            groups[0] = groups[1]!.DeepClone();
            groups[1] = first;
        })));
        Assert.Null(EvaluationReportJson.TryParse(With("groups[3].name", "\"environment\"")));
        Assert.Null(EvaluationReportJson.TryParse(With("groups[0].name", "\"Quantity\"")));
    }

    [Fact]
    public void A_group_that_ran_has_a_score_and_no_reason()
    {
        Assert.Null(EvaluationReportJson.TryParse(With("groups[0].reason", "\"torch_unavailable\"")));
        Assert.Null(EvaluationReportJson.TryParse(With("groups[0].score", "null")));
    }

    [Fact]
    public void A_group_that_was_skipped_has_a_reason_and_no_score()
    {
        Assert.Null(EvaluationReportJson.TryParse(With("groups[2].score", "50")));
        Assert.Null(EvaluationReportJson.TryParse(With("groups[2].score", "0")));
        Assert.Null(EvaluationReportJson.TryParse(With("groups[2].reason", "null")));
    }

    [Theory]
    [InlineData("torch_unavailable", GroupSkipReason.TorchUnavailable)]
    [InlineData("backbone_unavailable", GroupSkipReason.BackboneUnavailable)]
    [InlineData("not_enough_data", GroupSkipReason.NotEnoughData)]
    public void Each_skip_reason_is_read(string reason, GroupSkipReason expected)
    {
        var report = EvaluationReportJson.TryParse(With("groups[2].reason", $"\"{reason}\""));

        Assert.NotNull(report);
        Assert.Equal(new EvaluationGroupResult(EvaluationGroup.Diversity, false, expected, null), report.Groups[2]);
    }

    // ----- the verdict against the findings -----

    [Theory]
    [InlineData("yellow", 40)]
    [InlineData("green", 40)]
    public void An_error_among_the_findings_with_a_verdict_other_than_red_is_refused(string verdict, int score)
    {
        Assert.Null(EvaluationReportJson.TryParse(WithFindings(verdict, score, Finding("error"))));
        Assert.Null(EvaluationReportJson.TryParse(WithFindings(verdict, score, Finding("warning"), Finding("error"), Finding("info"))));
    }

    [Theory]
    [InlineData("error", "yellow")]
    [InlineData("error", "green")]
    [InlineData("warning", "green")]
    [InlineData("info", "yellow")]
    [InlineData("info", "red")]
    [InlineData("warning", "red")]
    public void A_verdict_that_disagrees_with_the_worst_finding_is_refused(string severity, string verdict)
    {
        Assert.Null(EvaluationReportJson.TryParse(WithFindings(verdict, 40, Finding(severity))));
    }

    [Fact]
    public void Red_without_any_error_is_refused()
    {
        Assert.Null(EvaluationReportJson.TryParse(WithFindings("red", 40)));
        Assert.Null(EvaluationReportJson.TryParse(WithFindings("red", 40, Finding("warning"), Finding("info"))));
    }

    [Fact]
    public void Warnings_without_errors_must_be_yellow_and_info_alone_must_be_green()
    {
        var yellow = EvaluationReportJson.TryParse(WithFindings("yellow", 72, Finding("warning"), Finding("info")));
        var green = EvaluationReportJson.TryParse(WithFindings("green", 100, Finding("info"), Finding("info")));
        var noFindings = EvaluationReportJson.TryParse(WithFindings("green", 100));
        var red = EvaluationReportJson.TryParse(WithFindings("red", 49, Finding("warning"), Finding("error")));

        Assert.Equal(EvaluationVerdict.Yellow, yellow?.Verdict);
        Assert.Equal(EvaluationVerdict.Green, green?.Verdict);
        Assert.Equal(EvaluationVerdict.Green, noFindings?.Verdict);
        Assert.Equal(EvaluationVerdict.Red, red?.Verdict);
    }

    [Theory]
    [InlineData("red", 49, true)]
    [InlineData("red", 50, false)]
    [InlineData("red", 100, false)]
    [InlineData("yellow", 89, true)]
    [InlineData("yellow", 90, false)]
    [InlineData("yellow", 100, false)]
    [InlineData("green", 100, true)]
    [InlineData("green", 0, true)]
    public void The_score_cannot_exceed_the_cap_of_the_verdict(string verdict, int score, bool accepted)
    {
        var severity = verdict switch { "red" => "error", "yellow" => "warning", _ => "info" };

        var report = EvaluationReportJson.TryParse(WithFindings(verdict, score, Finding(severity)));

        Assert.Equal(accepted, report is not null);
    }

    // ----- image ids and counts -----

    [Theory]
    [InlineData("[3,2]", 2)]
    [InlineData("[2,2]", 2)]
    [InlineData("[0]", 1)]
    [InlineData("[-1]", 1)]
    [InlineData("[1,2,3]", 2)]
    [InlineData("[1,3,2]", 3)]
    [InlineData("[1,1.5]", 2)]
    [InlineData("[9223372036854775808]", 1)]
    public void Invalid_image_ids_or_a_count_below_their_number_refuse_the_report(string ids, int count)
    {
        Assert.Null(EvaluationReportJson.TryParse(WithFindings("yellow", 72, Finding(ids: ids, count: count))));
    }

    [Theory]
    [InlineData("[]", 0)]
    [InlineData("[1]", 1)]
    [InlineData("[1,2,3]", 3)]
    [InlineData("[1,2,3]", 500)]
    [InlineData("[9223372036854775807]", 1)]
    [InlineData("[]", 20000)]
    public void Ascending_positive_ids_with_a_count_not_below_their_number_are_accepted(string ids, int count)
    {
        var report = EvaluationReportJson.TryParse(WithFindings("yellow", 72, Finding(ids: ids, count: count)));

        Assert.NotNull(report);
        Assert.Equal(count, report.Findings[0].ImageCount);
    }

    [Fact]
    public void At_most_two_hundred_ids_per_finding_are_accepted()
    {
        static string Ids(int n) => "[" + string.Join(",", Enumerable.Range(1, n)) + "]";

        var accepted = EvaluationReportJson.TryParse(WithFindings("yellow", 72, Finding(ids: Ids(200), count: 200)));
        var refused = EvaluationReportJson.TryParse(WithFindings("yellow", 72, Finding(ids: Ids(201), count: 201)));

        Assert.Equal(200, accepted?.Findings[0].ImageIds.Count);
        Assert.Null(refused);
    }

    [Fact]
    public void At_most_four_hundred_findings_are_accepted()
    {
        var accepted = EvaluationReportJson.TryParse(WithFindings("yellow", 72, Enumerable.Repeat(Finding(), 400).ToArray()));
        var refused = EvaluationReportJson.TryParse(WithFindings("yellow", 72, Enumerable.Repeat(Finding(), 401).ToArray()));

        Assert.Equal(400, accepted?.Findings.Count);
        Assert.Null(refused);
    }

    // ----- defect types -----

    [Fact]
    public void Defect_types_must_ascend_by_class_index()
    {
        static string Types(params int[] classes) =>
            "[" + string.Join(",", classes.Select(c => $"{{\"class_index\":{c},\"images\":1,\"train\":1,\"test\":0}}")) + "]";

        Assert.NotNull(EvaluationReportJson.TryParse(With("summary.defect_types", Types(1, 2, 7))));
        Assert.NotNull(EvaluationReportJson.TryParse(With("summary.defect_types", Types())));
        Assert.Null(EvaluationReportJson.TryParse(With("summary.defect_types", Types(2, 1))));
        Assert.Null(EvaluationReportJson.TryParse(With("summary.defect_types", Types(1, 1))));
        Assert.Null(EvaluationReportJson.TryParse(With("summary.defect_types", Types(1, 3, 2))));
    }

    [Fact]
    public void At_most_255_defect_types_are_accepted()
    {
        static string Types(int n) =>
            "[" + string.Join(",", Enumerable.Range(1, n).Select(c => $"{{\"class_index\":{c},\"images\":1,\"train\":1,\"test\":0}}")) + "]";

        Assert.NotNull(EvaluationReportJson.TryParse(With("summary.defect_types", Types(255))));
    }

    // ----- estimate -----

    [Fact]
    public void An_estimate_has_between_one_and_eight_points()
    {
        static string Points(int n) =>
            "[" + string.Join(",", Enumerable.Range(1, n).Select(i => $"{{\"ok_train_images\":{i * 10},\"value\":0.9,\"spread\":0.01}}")) + "]";

        Assert.Null(EvaluationReportJson.TryParse(With("estimate.points", "[]")));
        Assert.NotNull(EvaluationReportJson.TryParse(With("estimate.points", Points(1))));
        Assert.Equal(4, EvaluationReportJson.TryParse(With("estimate.points", Points(4)))?.Estimate?.Points.Count);
        Assert.NotNull(EvaluationReportJson.TryParse(With("estimate.points", Points(8))));
        Assert.Null(EvaluationReportJson.TryParse(With("estimate.points", Points(9))));
    }

    // ----- text size, malformed text, nesting -----

    [Fact]
    public void A_text_longer_than_the_limit_is_refused_and_one_of_exactly_the_limit_is_read()
    {
        var json = TestReports.ConsistentExample().ToJsonString();

        var exact = json + new string(' ', EvaluationLimits.MaxReportLength - json.Length);
        var tooLong = exact + " ";

        Assert.Equal(EvaluationLimits.MaxReportLength, exact.Length);
        Assert.NotNull(EvaluationReportJson.TryParse(exact));
        Assert.Null(EvaluationReportJson.TryParse(tooLong));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not json")]
    [InlineData("{")]
    [InlineData("{\"engine_version\":")]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("123")]
    [InlineData("\"report\"")]
    [InlineData("{}")]
    [InlineData("{} {}")]
    public void Text_that_is_not_a_report_is_refused_without_an_exception(string? json)
    {
        Assert.Null(EvaluationReportJson.TryParse(json));
    }

    [Fact]
    public void Text_cut_short_is_refused_wherever_it_is_cut()
    {
        var json = TestReports.ConsistentExample().ToJsonString();

        for (var length = 0; length < json.Length; length += 37)
        {
            Assert.Null(EvaluationReportJson.TryParse(json[..length]));
        }
    }

    [Fact]
    public void Deeply_nested_json_is_refused_and_a_moderate_depth_in_an_unknown_field_is_not()
    {
        var deepArray = new string('[', 200) + new string(']', 200);
        var deepExtra = "{\"extra\":" + string.Concat(Enumerable.Repeat("{\"a\":", 40)) + "1" + new string('}', 40) + "}";
        var shallowExtra = string.Concat(Enumerable.Repeat("{\"a\":", 10)) + "1" + new string('}', 10);

        Assert.Null(EvaluationReportJson.TryParse(deepArray));
        Assert.Null(EvaluationReportJson.TryParse(With("future", deepExtra)));
        Assert.NotNull(EvaluationReportJson.TryParse(With("future", shallowExtra)));
    }

    // ----- what this build does not know -----

    [Fact]
    public void Unknown_extra_fields_are_ignored_everywhere()
    {
        var json = Mutate(root =>
        {
            root["future_field"] = 1;
            root["summary"]!["extra"] = "x";
            root["summary"]!["defect_types"]![0]!["extra"] = true;
            root["groups"]![0]!["extra"] = new JsonArray(1, 2);
            root["findings"]![0]!["extra"] = new JsonObject { ["a"] = 1 };
            root["estimate"]!["metric_note"] = "auroc";
            root["estimate"]!["points"]![0]!["extra"] = 0;
        });

        var report = EvaluationReportJson.TryParse(json);

        Assert.NotNull(report);
        TestReports.AssertEqual(EvaluationReportJson.TryParse(TestReports.ConsistentExample().ToJsonString())!, report);
    }

    [Fact]
    public void A_code_this_build_does_not_know_is_kept()
    {
        var report = EvaluationReportJson.TryParse(WithFindings("yellow", 60, Finding(code: "brand_new_check", values: "{\"x\":3}")));

        Assert.NotNull(report);
        var finding = Assert.Single(report.Findings);
        Assert.Equal("brand_new_check", finding.Code);
        Assert.Equal(3, finding.Value("x"));
    }

    [Fact]
    public void The_metric_name_is_not_checked_because_nothing_depends_on_it()
    {
        Assert.NotNull(EvaluationReportJson.TryParse(With("estimate.metric", "\"something_else\"")));
        Assert.NotNull(EvaluationReportJson.TryParse(With("estimate.metric", null)));
    }
}
