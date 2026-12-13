using System.Globalization;
using System.Text.Json.Nodes;
using Licenta.Core.Training;

namespace Licenta.Tests.Training;

public sealed class TrainingReportJsonTests
{
    private static JsonObject Dataset(JsonObject root) => root["dataset"]!.AsObject();

    private static JsonObject Models(JsonObject root) => root["models"]!.AsObject();

    private static JsonObject Validation(JsonObject root) => root["validation"]!.AsObject();

    private static JsonObject Test(JsonObject root) => root["test"]!.AsObject();

    /// <summary>Another confusion matrix with the intervals the application computes for it, so only the rule under test is broken.</summary>
    private static void SetMatrix(JsonObject root, int tp, int fn, int fp, int tn)
    {
        var test = Test(root);
        test["true_positives"] = tp;
        test["false_negatives"] = fn;
        test["false_positives"] = fp;
        test["true_negatives"] = tn;
        var metrics = TrainingMetrics.FromConfusion(tp, fn, fp, tn);
        test["accuracy"] = Interval(metrics.Accuracy!.Value);
        test["miss_rate"] = Interval(metrics.MissRate!.Value);
        test["false_reject_rate"] = Interval(metrics.FalseRejectRate!.Value);
    }

    private static JsonObject Interval(ProportionInterval interval) =>
        new() { ["value"] = interval.Value, ["low"] = interval.Low, ["high"] = interval.High };

    /// <summary>One change per rule the parser enforces; each must turn the example into something refused.</summary>
    private static readonly Dictionary<string, Action<JsonObject>> Rejections = new()
    {
        // top level
        ["root is not an object"] = r => { },
        ["engine version missing"] = r => r.Remove("engine_version"),
        ["engine version empty"] = r => r["engine_version"] = "",
        ["engine version too long"] = r => r["engine_version"] = new string('1', TrainingRules.MaxEngineVersionLength + 1),
        ["engine version with a space"] = r => r["engine_version"] = "0.6 beta",
        ["engine version not a string"] = r => r["engine_version"] = 6,
        ["negative duration"] = r => r["duration_seconds"] = -1,
        ["duration over a week"] = r => r["duration_seconds"] = (7 * 24 * 3600) + 1,
        ["unknown device"] = r => r["device"] = "tpu",
        ["negative seed"] = r => r["seed"] = -1,
        ["fractional seed"] = r => r["seed"] = 1.5,

        // dataset
        ["dataset missing"] = r => r.Remove("dataset"),
        ["no defect types in the dataset"] = r => Dataset(r)["defect_types"] = new JsonArray(),
        ["too many defect types in the dataset"] = r => Dataset(r)["defect_types"] = new JsonArray([.. Enumerable.Range(1, TrainingRules.MaxDefectTypes + 1).Select(i => (JsonNode)new JsonObject { ["class_index"] = i, ["train"] = 0, ["test"] = 0 })]),
        ["dataset types out of order"] = r => Dataset(r)["defect_types"] = new JsonArray(new JsonObject { ["class_index"] = 2, ["train"] = 0, ["test"] = 0 }, new JsonObject { ["class_index"] = 1, ["train"] = 0, ["test"] = 0 }),
        ["class index 0"] = r => Dataset(r)["defect_types"]![0]!["class_index"] = 0,
        ["more annotated than defect"] = r => Dataset(r)["train_defect_annotated"] = 65,
        ["negative train ok"] = r => Dataset(r)["train_ok"] = -1,

        // models
        ["wrong file name"] = r => Models(r)["patchcore"]!["file"] = "../patchcore.safetensors",
        ["upper-case hash"] = r => Models(r)["segformer"]!["sha256"] = new string('A', 64),
        ["short hash"] = r => Models(r)["unetpp"]!["sha256"] = new string('a', 63),
        ["zero size"] = r => Models(r)["meta"]!["size"] = 0,
        ["size over 2 GiB"] = r => Models(r)["meta"]!["size"] = (2L * 1024 * 1024 * 1024) + 1,
        ["no memory patches"] = r => Models(r)["patchcore"]!["memory_patches"] = 0,
        ["zero epochs"] = r => Models(r)["segformer"]!["epochs"] = 0,
        ["too many epochs"] = r => Models(r)["unetpp"]!["epochs"] = TrainingRules.MaxEpochsLimit + 1,
        ["meta missing"] = r => Models(r).Remove("meta"),

        // validation
        ["validation images not ok plus defect"] = r => Validation(r)["images"] = 305,
        ["one fold"] = r => Validation(r)["folds"] = 1,
        ["eleven folds"] = r => Validation(r)["folds"] = 11,
        ["validation auroc over 1"] = r => Validation(r)["auroc"] = 1.01,
        ["threshold over 1"] = r => Validation(r)["threshold"] = 1.5,
        ["miss rate over the limit"] = r => Validation(r)["max_miss_rate_permille"] = TrainingRules.MaxMissRatePermille + 1,
        ["more missed than defects"] = r => Validation(r)["missed"] = 65,
        ["more false rejects than ok"] = r => Validation(r)["false_rejects"] = 241,
        ["validation ok differs from dataset"] = r => Dataset(r)["train_ok"] = 239,

        // test
        ["no ok test images"] = r => { Test(r)["ok"] = 0; Test(r)["images"] = 16; },
        ["test images not ok plus defect"] = r => Test(r)["images"] = 77,
        ["defect row does not add up"] = r => Test(r)["true_positives"] = 15,
        ["ok row does not add up"] = r => Test(r)["true_negatives"] = 58,
        ["other confidence level"] = r => Test(r)["confidence_level"] = 0.9,
        ["low above value"] = r => Test(r)["accuracy"]!["low"] = 0.99,
        ["high below value"] = r => Test(r)["false_reject_rate"]!["high"] = 0.01,
        ["accuracy disagrees with the matrix"] = r => { Test(r)["accuracy"]!["value"] = 0.97; Test(r)["accuracy"]!["low"] = 0.92; },
        ["interval disagrees with Clopper-Pearson"] = r => Test(r)["miss_rate"]!["high"] = 0.25,
        ["test auroc negative"] = r => Test(r)["auroc"] = -0.1,
        ["test ok differs from dataset"] = r => Dataset(r)["test_ok"] = 61,
        ["more listed ids than mistakes"] = r => Test(r)["false_positive_ids"] = new JsonArray(5, 6),
        ["ids not ascending"] = r => { SetMatrix(r, 16, 0, 2, 58); Test(r)["false_positive_ids"] = new JsonArray(6, 5); },
        ["the same id twice"] = r => { SetMatrix(r, 16, 0, 2, 58); Test(r)["false_positive_ids"] = new JsonArray(5, 5); },
        ["non-positive id"] = r => Test(r)["false_positive_ids"] = new JsonArray(0),
        ["more type images than defects"] = r => Test(r)["defect_types"]![0]!["images"] = 17,
        ["more detected than images"] = r => Test(r)["defect_types"]![0]!["detected"] = 11,
        ["more type right than detected"] = r => Test(r)["defect_types"]![0]!["type_correct"] = 11,
        ["iou over 1"] = r => Test(r)["defect_types"]![0]!["iou"] = 1.2,
        ["test types differ from dataset"] = r => Test(r)["defect_types"]![0]!["class_index"] = 2,
        ["test missing"] = r => r.Remove("test"),
    };

    public static TheoryData<string> RejectionNames => [.. Rejections.Keys];

    [Fact]
    public void The_example_of_the_contract_is_accepted()
    {
        var report = TrainingReportJson.TryParse(TrainingTestReports.ExampleJson);

        Assert.NotNull(report);
        Assert.Equal("0.6.0", report.EngineVersion);
        Assert.Equal((16, 0, 1, 59), (report.Test.TruePositives, report.Test.FalseNegatives, report.Test.FalsePositives, report.Test.TrueNegatives));
        Assert.Equal([2231L], report.Test.FalsePositiveIds);
        Assert.Equal(0.37, report.Validation.Threshold);
        Assert.Equal(31, report.Models.SegformerEpochs);
        Assert.Equal(TrainingTestReports.HexA, report.Models.Patchcore.Sha256);
        var type = Assert.Single(report.Test.DefectTypes);
        Assert.Equal(0.61, type.Iou);
    }

    [Theory]
    [MemberData(nameof(RejectionNames))]
    public void A_report_breaking_one_rule_is_refused(string rule)
    {
        string json;
        if (rule == "root is not an object")
        {
            json = "[]";
        }
        else
        {
            var root = TrainingTestReports.ExampleNode();
            Rejections[rule](root);
            json = root.ToJsonString();
        }

        Assert.Null(TrainingReportJson.TryParse(json));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("{")]
    [InlineData("null")]
    public void Text_that_is_not_json_is_refused(string? json) => Assert.Null(TrainingReportJson.TryParse(json));

    [Fact]
    public void Text_over_the_column_limit_is_refused_without_parsing()
    {
        var root = TrainingTestReports.ExampleNode();
        root["padding"] = new string(' ', TrainingRules.MaxReportLength);

        Assert.Null(TrainingReportJson.TryParse(root.ToJsonString()));
    }

    [Fact]
    public void Unknown_fields_are_ignored_and_a_null_iou_is_accepted()
    {
        var root = TrainingTestReports.ExampleNode();
        root["future_field"] = "x";
        Test(root)["defect_types"]![0]!["iou"] = null;

        var report = TrainingReportJson.TryParse(root.ToJsonString());

        Assert.NotNull(report);
        Assert.Null(report.Test.DefectTypes[0].Iou);
    }

    [Fact]
    public void A_serialized_report_reads_back_the_same()
    {
        var report = TrainingReportJson.TryParse(TrainingTestReports.ExampleJson)!;

        var again = TrainingReportJson.TryParse(TrainingReportJson.Serialize(report));

        Assert.NotNull(again);
        Assert.Equal(TrainingReportJson.Serialize(report), TrainingReportJson.Serialize(again));
    }

    [Fact]
    public void Two_ascending_ids_for_two_mistakes_are_accepted()
    {
        // The base of the two id rules above is itself valid.
        var root = TrainingTestReports.ExampleNode();
        SetMatrix(root, 16, 0, 2, 58);
        Test(root)["false_positive_ids"] = new JsonArray(5, 6);

        Assert.NotNull(TrainingReportJson.TryParse(root.ToJsonString()));
    }

    /// <summary>
    /// Makes the 0.9.0 example a valid report of a later engine (which must name its rule), so
    /// that the one thing a test then breaks is the only reason the report can be refused for.
    /// The automatic rule gives what the run used: of the rows of that example, 0.37 (no miss,
    /// 5 of 240 rejected) has the lowest sum of the two rates.
    /// </summary>
    private static void WithRule(JsonObject root, string engineVersion)
    {
        root["engine_version"] = engineVersion;
        Validation(root)["threshold_rule"] = "max_miss_rate";
        Validation(root)["balanced"] = TrainingTestReports.Balanced(0.37, 0, 5);
        Assert.NotNull(TrainingReportJson.TryParse(root.ToJsonString()));
    }

    private static JsonArray Tradeoff(JsonObject root) => Validation(root)["tradeoff"]!.AsArray();

    private static JsonObject TradeoffRow(JsonObject root, int index) => Tradeoff(root)[index]!.AsObject();

    /// <summary>
    /// One change per rule of <c>validation.tradeoff</c>, on the 0.9.0 example (rows of rates
    /// 0, 5, 10, 20, 30, 50, 100; the run's own rate is 10, the third row; 240 OK and 64 defects).
    /// </summary>
    private static readonly Dictionary<string, Action<JsonObject>> TradeoffRejections = new()
    {
        ["missing from a 0.9.0 report"] = r => Validation(r).Remove("tradeoff"),
        ["missing from a 1.0.0 report"] = r => { WithRule(r, "1.0.0"); Validation(r).Remove("tradeoff"); },
        ["missing from a 0.10.0 report"] = r => { WithRule(r, "0.10.0"); Validation(r).Remove("tradeoff"); },
        ["missing from a report of an unreadable version"] = r => { WithRule(r, "dev"); Validation(r).Remove("tradeoff"); },
        ["null"] = r => Validation(r)["tradeoff"] = null,
        ["not an array"] = r => Validation(r)["tradeoff"] = new JsonObject(),
        ["empty"] = r => Validation(r)["tradeoff"] = new JsonArray(),
        ["17 rows"] = r => Validation(r)["tradeoff"] = new JsonArray([.. Enumerable.Range(0, 17).Select(i => (JsonNode)TrainingTestReports.TradeoffRow(i == 0 ? 10 : 10 + i, 0.37, 0, 5))]),
        ["a row that is not an object"] = r => Tradeoff(r)[0] = 5,
        ["a row without its rate"] = r => TradeoffRow(r, 0).Remove("max_miss_rate_permille"),
        ["a row without its threshold"] = r => TradeoffRow(r, 0).Remove("threshold"),
        ["a row without its missed"] = r => TradeoffRow(r, 0).Remove("missed"),
        ["a row without its false rejects"] = r => TradeoffRow(r, 0).Remove("false_rejects"),
        ["rates not ascending"] = r => { TradeoffRow(r, 3)["max_miss_rate_permille"] = 50; TradeoffRow(r, 5)["max_miss_rate_permille"] = 20; },
        ["the same rate twice"] = r => TradeoffRow(r, 4)["max_miss_rate_permille"] = 20,
        ["a negative rate"] = r => TradeoffRow(r, 0)["max_miss_rate_permille"] = -1,
        ["a rate over the limit"] = r => TradeoffRow(r, 6)["max_miss_rate_permille"] = TrainingRules.MaxMissRatePermille + 1,
        ["a fractional rate"] = r => TradeoffRow(r, 4)["max_miss_rate_permille"] = 30.5,
        ["a negative threshold"] = r => TradeoffRow(r, 0)["threshold"] = -0.1,
        ["a threshold over 1"] = r => TradeoffRow(r, 6)["threshold"] = 1.01,
        ["a threshold lower than the row above"] = r => TradeoffRow(r, 4)["threshold"] = 0.40,
        ["negative missed"] = r => TradeoffRow(r, 0)["missed"] = -1,
        ["more missed than the rate allows"] = r => TradeoffRow(r, 5)["missed"] = 4,
        ["missed lower than the row above"] = r => TradeoffRow(r, 4)["missed"] = 0,
        ["negative false rejects"] = r => TradeoffRow(r, 6)["false_rejects"] = -1,
        ["more false rejects than ok"] = r => TradeoffRow(r, 0)["false_rejects"] = 241,
        ["false rejects higher than the row above"] = r => TradeoffRow(r, 5)["false_rejects"] = 4,
        ["no row for the run's own rate"] = r => Tradeoff(r).RemoveAt(2),
        ["the own row with another threshold"] = r => TradeoffRow(r, 2)["threshold"] = 0.38,
        ["the own row with other false rejects"] = r => TradeoffRow(r, 2)["false_rejects"] = 4,
        ["the own row with other missed"] = r => { Validation(r)["missed"] = 1; TradeoffRow(r, 3)["missed"] = 1; },
    };

    public static TheoryData<string> TradeoffRejectionNames => [.. TradeoffRejections.Keys];

    [Theory]
    [MemberData(nameof(TradeoffRejectionNames))]
    public void A_tradeoff_breaking_one_rule_is_refused(string rule)
    {
        var root = TrainingTestReports.ExampleNodeWithTradeoff();
        TradeoffRejections[rule](root);

        Assert.Null(TrainingReportJson.TryParse(root.ToJsonString()));
    }

    [Fact]
    public void The_tradeoff_of_a_0_9_0_report_is_read()
    {
        var report = TrainingReportJson.TryParse(TrainingTestReports.ExampleNodeWithTradeoff().ToJsonString());

        Assert.NotNull(report);
        var tradeoff = report.Validation.Tradeoff;
        Assert.NotNull(tradeoff);
        Assert.Equal([0, 5, 10, 20, 30, 50, 100], tradeoff.Select(r => r.MaxMissRatePermille));
        Assert.Equal(new ValidationTradeoffRow(50, 0.55, 3, 1), tradeoff[5]);
        Assert.Equal(new ValidationTradeoffRow(10, 0.37, 0, 5), tradeoff[2]);
    }

    [Fact]
    public void A_single_row_for_the_own_rate_is_accepted()
    {
        var root = TrainingTestReports.ExampleNodeWithTradeoff();
        Validation(root)["tradeoff"] = new JsonArray(TrainingTestReports.TradeoffRow(10, 0.37, 0, 5));

        Assert.Single(TrainingReportJson.TryParse(root.ToJsonString())!.Validation.Tradeoff!);
    }

    [Fact]
    public void Sixteen_rows_are_accepted()
    {
        var root = TrainingTestReports.ExampleNodeWithTradeoff();
        Validation(root)["tradeoff"] = new JsonArray([.. Enumerable.Range(0, 16).Select(i => (JsonNode)TrainingTestReports.TradeoffRow(10 + i, 0.37, 0, 5))]);

        Assert.Equal(16, TrainingReportJson.TryParse(root.ToJsonString())!.Validation.Tradeoff!.Count);
    }

    [Fact]
    public void A_0_9_0_report_keeps_its_tradeoff_through_the_stored_form()
    {
        var report = TrainingReportJson.TryParse(TrainingTestReports.ExampleNodeWithTradeoff().ToJsonString())!;

        var text = TrainingReportJson.StoredText(report);
        var stored = TrainingReportJson.TryParse(text);

        Assert.NotNull(stored);
        Assert.Equal(report.Validation.Tradeoff!, stored.Validation.Tradeoff!);
        Assert.Equal(text, TrainingReportJson.Serialize(stored));
    }

    [Theory]
    [InlineData("0.6.0")]
    [InlineData("0.8.0")]
    [InlineData("0.8.9+cu132")]
    public void A_stored_report_of_an_older_engine_without_tradeoff_is_still_read(string engineVersion)
    {
        var root = TrainingTestReports.ExampleNode();
        root["engine_version"] = engineVersion;

        var report = TrainingReportJson.TryParse(root.ToJsonString());

        Assert.NotNull(report);
        Assert.Null(report.Validation.Tradeoff);
        var again = TrainingReportJson.TryParse(TrainingReportJson.StoredText(report));
        Assert.NotNull(again);
        Assert.Null(again.Validation.Tradeoff);
        Assert.DoesNotContain("tradeoff", TrainingReportJson.Serialize(report), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("0.8.0", false)]
    [InlineData("0.8.12", false)]
    [InlineData("0.6.1+cpu", false)]
    [InlineData("0.9.0", true)]
    [InlineData("0.9.0-rc.1", true)]
    [InlineData("0.10.0", true)]
    [InlineData("1.0", true)]
    [InlineData("1.2.3-rc.4+cu132_abc", true)]
    [InlineData("dev", true)]
    [InlineData("1", true)]
    public void The_engines_that_send_the_tradeoff_are_0_9_0_and_later(string engineVersion, bool expected) =>
        Assert.Equal(expected, TrainingReportJson.CarriesTradeoff(engineVersion));

    // ===== the threshold rule (engine 0.10.0) =====

    private static JsonObject BalancedOf(JsonObject root) => Validation(root)["balanced"]!.AsObject();

    [Theory]
    [InlineData("0.8.0", false)]
    [InlineData("0.9.0", false)]
    [InlineData("0.9.12+cu132", false)]
    [InlineData("0.10.0", true)]
    [InlineData("0.10.0-rc.1", true)]
    [InlineData("0.11.2", true)]
    [InlineData("1.0", true)]
    [InlineData("dev", true)]
    public void The_engines_that_name_the_threshold_rule_are_0_10_0_and_later(string engineVersion, bool expected) =>
        Assert.Equal(expected, TrainingReportJson.CarriesThresholdRule(engineVersion));

    [Fact]
    public void A_0_10_0_report_of_a_run_with_a_miss_rate_is_read()
    {
        var report = TrainingReportJson.TryParse(TrainingTestReports.ExampleNodeWithRule().ToJsonString());

        Assert.NotNull(report);
        var validation = report.Validation;
        Assert.Equal(ThresholdRule.MaxMissRate, validation.Rule);
        Assert.Equal(10, validation.MaxMissRatePermille);
        Assert.Equal(new BalancedThreshold(0.41, 1, 1), validation.Balanced);
        Assert.Equal((0.37, 0, 5), (validation.Threshold, validation.Missed, validation.FalseRejects));
        Assert.Equal([0, 5, 10, 20, 30, 50, 100], validation.Tradeoff!.Select(r => r.MaxMissRatePermille));
    }

    [Fact]
    public void A_0_10_0_report_of_a_run_with_the_automatic_rule_is_read()
    {
        var report = TrainingReportJson.TryParse(TrainingTestReports.ExampleNodeBalanced().ToJsonString());

        Assert.NotNull(report);
        var validation = report.Validation;
        Assert.Equal(ThresholdRule.Balanced, validation.Rule);
        Assert.Null(validation.MaxMissRatePermille);
        Assert.Equal(new BalancedThreshold(0.41, 1, 1), validation.Balanced);
        Assert.Equal((0.41, 1, 1), (validation.Threshold, validation.Missed, validation.FalseRejects));

        // The automatic rule has no rate of its own: the standard rows alone are the whole table.
        Assert.Equal([0, 5, 10, 20, 30, 50, 100], validation.Tradeoff!.Select(r => r.MaxMissRatePermille));
    }

    /// <summary>One change per rule of the 0.10.0 fields, on the example of a run with a miss rate of 10.</summary>
    private static readonly Dictionary<string, Action<JsonObject>> RuleRejections = new()
    {
        ["no rule"] = r => Validation(r).Remove("threshold_rule"),
        ["a null rule"] = r => Validation(r)["threshold_rule"] = null,
        ["a rule that is not text"] = r => Validation(r)["threshold_rule"] = 1,
        ["an unknown rule"] = r => Validation(r)["threshold_rule"] = "youden",
        ["a rule in another case"] = r => Validation(r)["threshold_rule"] = "Max_Miss_Rate",
        ["the balanced rule with a rate"] = r => Validation(r)["threshold_rule"] = "balanced",
        ["the rate rule without a rate"] = r => Validation(r)["max_miss_rate_permille"] = null,
        ["no rate field at all"] = r => Validation(r).Remove("max_miss_rate_permille"),
        ["a rate over the limit"] = r => Validation(r)["max_miss_rate_permille"] = TrainingRules.MaxMissRatePermille + 1,
        ["no balanced values"] = r => Validation(r).Remove("balanced"),
        ["null balanced values"] = r => Validation(r)["balanced"] = null,
        ["balanced values that are not an object"] = r => Validation(r)["balanced"] = new JsonArray(0.41, 1, 1),
        ["balanced without its threshold"] = r => BalancedOf(r).Remove("threshold"),
        ["balanced without its missed"] = r => BalancedOf(r).Remove("missed"),
        ["balanced without its false rejects"] = r => BalancedOf(r).Remove("false_rejects"),
        ["a negative balanced threshold"] = r => BalancedOf(r)["threshold"] = -0.01,
        ["a balanced threshold over 1"] = r => BalancedOf(r)["threshold"] = 1.01,
        ["negative balanced missed"] = r => BalancedOf(r)["missed"] = -1,
        ["more balanced missed than defects"] = r => BalancedOf(r)["missed"] = 65,
        ["fractional balanced missed"] = r => BalancedOf(r)["missed"] = 1.5,
        ["negative balanced false rejects"] = r => BalancedOf(r)["false_rejects"] = -1,
        ["more balanced false rejects than ok"] = r => BalancedOf(r)["false_rejects"] = 241,
        ["no trade-off"] = r => Validation(r).Remove("tradeoff"),
        ["no row for the run's own rate"] = r => Tradeoff(r).RemoveAt(2),
        ["the own row with another threshold"] = r => TradeoffRow(r, 2)["threshold"] = 0.38,
    };

    public static TheoryData<string> RuleRejectionNames => [.. RuleRejections.Keys];

    [Theory]
    [MemberData(nameof(RuleRejectionNames))]
    public void A_0_10_0_report_breaking_one_rule_of_the_threshold_rule_is_refused(string rule)
    {
        var root = TrainingTestReports.ExampleNodeWithRule();
        RuleRejections[rule](root);

        Assert.Null(TrainingReportJson.TryParse(root.ToJsonString()));
    }

    /// <summary>One change per rule that holds only for the automatic rule, on its example (0.41, 1 missed, 1 rejected).</summary>
    private static readonly Dictionary<string, Action<JsonObject>> BalancedRejections = new()
    {
        ["the rate rule with a null rate"] = r => Validation(r)["threshold_rule"] = "max_miss_rate",
        ["a rate with the balanced rule"] = r => Validation(r)["max_miss_rate_permille"] = 10,
        ["a threshold other than the balanced one"] = r => Validation(r)["threshold"] = 0.42,
        ["missed other than the balanced ones"] = r => Validation(r)["missed"] = 2,
        ["false rejects other than the balanced ones"] = r => Validation(r)["false_rejects"] = 2,
        ["balanced values other than the ones used"] = r => BalancedOf(r)["threshold"] = 0.4,
        ["no balanced values"] = r => Validation(r).Remove("balanced"),
        ["no trade-off"] = r => Validation(r).Remove("tradeoff"),
        ["an empty trade-off"] = r => Validation(r)["tradeoff"] = new JsonArray(),
        ["a trade-off row over what its rate allows"] = r => TradeoffRow(r, 0)["missed"] = 1,
    };

    public static TheoryData<string> BalancedRejectionNames => [.. BalancedRejections.Keys];

    [Theory]
    [MemberData(nameof(BalancedRejectionNames))]
    public void A_report_of_the_automatic_rule_breaking_one_rule_is_refused(string rule)
    {
        var root = TrainingTestReports.ExampleNodeBalanced();
        BalancedRejections[rule](root);

        Assert.Null(TrainingReportJson.TryParse(root.ToJsonString()));
    }

    [Fact]
    public void With_a_miss_rate_the_balanced_values_may_differ_from_the_ones_used_or_equal_them()
    {
        // They differ: the automatic rule would have chosen 0.41, the run used 0.37.
        var differing = TrainingReportJson.TryParse(TrainingTestReports.ExampleNodeWithRule().ToJsonString());
        Assert.NotNull(differing);
        Assert.NotEqual(differing.Validation.Threshold, differing.Validation.Balanced!.Threshold);

        // They are equal: on the rows of the 0.9.0 example the run's own threshold is the best one.
        var root = TrainingTestReports.ExampleNodeWithTradeoff();
        WithRule(root, "0.10.0");
        var equal = TrainingReportJson.TryParse(root.ToJsonString());
        Assert.NotNull(equal);
        Assert.Equal(new BalancedThreshold(0.37, 0, 5), equal.Validation.Balanced);
    }

    // ===== what a report of 0.10.0 and later says about the automatic rule and about its table =====

    /// <summary>
    /// One change each, on the example of a run with a miss rate of 10 (240 OK, 64 defects; the
    /// automatic rule: 0.41, 1 missed, 1 rejected, a sum of 1 × 240 + 1 × 64 = 304), after which
    /// <c>balanced</c> is no longer the best threshold the report itself names.
    /// </summary>
    private static readonly Dictionary<string, Action<JsonObject>> NotOptimalRejections = new()
    {
        // 0 missed and 4 rejected: 4 × 64 = 256, under 304.
        ["the threshold in use has a lower sum of the two rates"] = r =>
        {
            Validation(r)["false_rejects"] = 4;
            foreach (var index in (int[])[0, 1, 2])
            {
                TradeoffRow(r, index)["false_rejects"] = 4;
            }
        },

        // 3 missed and 1 rejected (784) becomes 1 missed and 0 rejected (240).
        ["a row has a lower sum of the two rates"] = r =>
        {
            TradeoffRow(r, 5)["missed"] = 1;
            TradeoffRow(r, 5)["false_rejects"] = 0;
            TradeoffRow(r, 6)["missed"] = 1;
        },

        // The other way round: balanced is given the numbers of a worse threshold (784 over 304).
        ["balanced is a worse threshold than a row"] = r => Validation(r)["balanced"] = TrainingTestReports.Balanced(0.55, 3, 1),

        // More OK images rejected than the threshold in use rejects, without missing fewer defects.
        ["balanced rejects more than the threshold in use and misses as many"] = r => Validation(r)["balanced"] = TrainingTestReports.Balanced(0.3, 0, 6),
    };

    public static TheoryData<string> NotOptimalRejectionNames => [.. NotOptimalRejections.Keys];

    [Theory]
    [MemberData(nameof(NotOptimalRejectionNames))]
    public void A_0_10_0_report_whose_balanced_threshold_is_beaten_by_its_own_numbers_is_refused(string rule)
    {
        var root = TrainingTestReports.ExampleNodeWithRule();
        NotOptimalRejections[rule](root);

        Assert.Null(TrainingReportJson.TryParse(root.ToJsonString()));

        // The same numbers in a report of 0.9.0 (which promised nothing about them) are still read.
        root["engine_version"] = "0.9.0";
        Assert.NotNull(TrainingReportJson.TryParse(root.ToJsonString()));
    }

    [Fact]
    public void With_the_automatic_rule_a_report_whose_row_beats_the_threshold_in_use_is_refused()
    {
        // 240 OK, 64 defects; in use 0.41 (1 missed, 1 rejected: 304). The row of 100: no reject
        // with 1 missed would be 240.
        var root = TrainingTestReports.ExampleNodeBalanced();
        Assert.NotNull(TrainingReportJson.TryParse(root.ToJsonString()));

        foreach (var index in (int[])[5, 6])
        {
            TradeoffRow(root, index)["missed"] = 1;
            TradeoffRow(root, index)["false_rejects"] = 0;
        }

        Assert.Null(TrainingReportJson.TryParse(root.ToJsonString()));
    }

    [Fact]
    public void Equal_sums_are_settled_by_the_fewest_missed_defects_and_only_that_way()
    {
        // 240 OK and 64 defects: 0 missed with 15 rejected and 4 missed with 0 rejected weigh the
        // same (15 × 64 = 4 × 240 = 960). The rule takes the one that misses fewer.
        JsonObject Tie(JsonObject balanced)
        {
            var root = TrainingTestReports.ExampleNodeWithRule();
            var validation = Validation(root);
            validation["threshold"] = 0.2;
            validation["false_rejects"] = 15;
            validation["balanced"] = balanced;
            validation["tradeoff"] = new JsonArray(
                TrainingTestReports.TradeoffRow(0, 0.2, 0, 15),
                TrainingTestReports.TradeoffRow(5, 0.2, 0, 15),
                TrainingTestReports.TradeoffRow(10, 0.2, 0, 15),
                TrainingTestReports.TradeoffRow(20, 0.2, 0, 15),
                TrainingTestReports.TradeoffRow(30, 0.2, 0, 15),
                TrainingTestReports.TradeoffRow(50, 0.2, 0, 15),
                TrainingTestReports.TradeoffRow(100, 0.6, 4, 0));
            return root;
        }

        Assert.NotNull(TrainingReportJson.TryParse(Tie(TrainingTestReports.Balanced(0.2, 0, 15)).ToJsonString()));
        Assert.Null(TrainingReportJson.TryParse(Tie(TrainingTestReports.Balanced(0.6, 4, 0)).ToJsonString()));
    }

    /// <summary>One change each to the rates of the table, on a 0.10.0 example; the rows stay consistent in every other way.</summary>
    private static readonly Dictionary<string, Action<JsonObject>> RateSetRejections = new()
    {
        ["a standard rate missing"] = r => Tradeoff(r).RemoveAt(4),
        ["the last standard rate missing"] = r => Tradeoff(r).RemoveAt(6),
        ["a rate that is neither standard nor the run's own"] = r => Tradeoff(r).Insert(3, TrainingTestReports.TradeoffRow(15, 0.37, 0, 5)),
        ["another rate in place of a standard one"] = r => TradeoffRow(r, 4)["max_miss_rate_permille"] = 40,
        ["a rate past the standard ones"] = r => Tradeoff(r).Add(TrainingTestReports.TradeoffRow(200, 0.62, 5, 0)),
    };

    public static TheoryData<string, bool> RateSetRejectionCases
    {
        get
        {
            var cases = new TheoryData<string, bool>();
            foreach (var name in RateSetRejections.Keys)
            {
                cases.Add(name, false);
                cases.Add(name, true);
            }

            return cases;
        }
    }

    [Theory]
    [MemberData(nameof(RateSetRejectionCases))]
    public void A_0_10_0_report_whose_table_has_other_rates_than_the_contract_is_refused(string rule, bool automatic)
    {
        var root = automatic ? TrainingTestReports.ExampleNodeBalanced() : TrainingTestReports.ExampleNodeWithRule();
        RateSetRejections[rule](root);

        Assert.Null(TrainingReportJson.TryParse(root.ToJsonString()));

        // A 0.9.0 report never promised which rates it has: the same table is still read.
        var old = TrainingTestReports.ExampleNodeWithRule();
        RateSetRejections[rule](old);
        old["engine_version"] = "0.9.0";
        Assert.NotNull(TrainingReportJson.TryParse(old.ToJsonString()));
    }

    [Fact]
    public void With_the_automatic_rule_a_trade_off_of_one_row_is_refused()
    {
        var root = TrainingTestReports.ExampleNodeBalanced();
        Validation(root)["tradeoff"] = new JsonArray(TrainingTestReports.TradeoffRow(100, 0.62, 5, 0));

        Assert.Null(TrainingReportJson.TryParse(root.ToJsonString()));
    }

    [Theory]
    [InlineData(15, 3)]
    [InlineData(200, 7)]
    public void The_run_s_own_rate_is_the_one_row_a_table_may_add(int ownRate, int index)
    {
        // The row of the run's own rate: nothing missed, 5 rejected, like the threshold in use.
        var root = TrainingTestReports.ExampleNodeWithRule();
        var validation = Validation(root);
        validation["max_miss_rate_permille"] = ownRate;
        if (ownRate > 100)
        {
            // Up the rates a threshold only rises: the run used the last row's.
            validation["threshold"] = 0.62;
            validation["missed"] = 5;
            validation["false_rejects"] = 0;
            Tradeoff(root).Insert(index, TrainingTestReports.TradeoffRow(ownRate, 0.62, 5, 0));
        }
        else
        {
            Tradeoff(root).Insert(index, TrainingTestReports.TradeoffRow(ownRate, 0.37, 0, 5));
        }

        var report = TrainingReportJson.TryParse(root.ToJsonString());

        Assert.NotNull(report);
        Assert.Equal(8, report.Validation.Tradeoff!.Count);
        Assert.Equal(ownRate, report.Validation.Tradeoff[index].MaxMissRatePermille);
        Assert.Equal(report.Validation.Tradeoff, TrainingReportJson.TryParse(TrainingReportJson.StoredText(report))!.Validation.Tradeoff!);

        // The same eight rows under the automatic rule, which has no rate of its own: refused.
        validation["threshold_rule"] = "balanced";
        validation["max_miss_rate_permille"] = null;
        validation["threshold"] = 0.41;
        validation["missed"] = 1;
        validation["false_rejects"] = 1;
        Assert.Null(TrainingReportJson.TryParse(root.ToJsonString()));
    }

    /// <summary>
    /// What <c>choose_balanced_threshold</c>, <c>choose_threshold</c> and <c>threshold_tradeoff</c>
    /// of the server (ml/licenta_ml/training/metrics.py, 0.10.0) gave for sets of probabilities with
    /// many equal values: OK images, defects, the run's rate, then threshold/missed/false rejects
    /// for the threshold in use, for the automatic rule and for each row of the table. The first
    /// three are the tie of the automatic rule (0.2 and 0.6 weigh the same; it takes 0.2).
    /// </summary>
    public static TheoryData<string, int, int, int?, string, string, string> ServerThresholds => new()
    {
        { "a tie, automatic rule", 240, 64, null, "0.2/0/15", "0.2/0/15", "0:0.2/0/15 5:0.2/0/15 10:0.2/0/15 20:0.2/0/15 30:0.2/0/15 50:0.2/0/15 100:0.6/4/0" },
        { "a tie, limit of 15", 240, 64, 15, "0.2/0/15", "0.2/0/15", "0:0.2/0/15 5:0.2/0/15 10:0.2/0/15 15:0.2/0/15 20:0.2/0/15 30:0.2/0/15 50:0.2/0/15 100:0.6/4/0" },
        { "a tie, limit of 100", 240, 64, 100, "0.6/4/0", "0.2/0/15", "0:0.2/0/15 5:0.2/0/15 10:0.2/0/15 20:0.2/0/15 30:0.2/0/15 50:0.2/0/15 100:0.6/4/0" },
        { "overlapping scores, automatic rule", 165, 201, null, "0.52/41/45", "0.52/41/45", "0:0.1/0/151 5:0.27/1/128 10:0.28/2/128 20:0.31/3/117 30:0.33/6/110 50:0.36/9/100 100:0.44/19/70" },
        { "overlapping scores, limit of 0", 291, 208, 0, "0.0/0/291", "0.6/50/46", "0:0.0/0/291 5:0.2/1/248 10:0.2/1/248 20:0.3/3/207 30:0.3/3/207 50:0.3/3/207 100:0.4/11/149" },
        { "overlapping scores, limit of 15", 390, 109, 15, "0.18/1/328", "0.51/21/83", "0:0.01/0/381 5:0.01/0/381 10:0.18/1/328 15:0.18/1/328 20:0.19/2/318 30:0.2/3/313 50:0.28/4/256 100:0.41/10/151" },
        { "overlapping scores, limit of 20", 232, 189, 20, "0.3/3/153", "0.6/59/40", "0:0.2/0/194 5:0.2/0/194 10:0.2/0/194 20:0.3/3/153 30:0.3/3/153 50:0.3/3/153 100:0.4/10/115" },
        { "overlapping scores, limit of 100", 43, 143, 100, "0.43/13/12", "0.47/25/8", "0:0.0/0/43 5:0.0/0/43 10:0.09/1/42 20:0.11/2/42 30:0.27/3/27 50:0.34/6/21 100:0.43/13/12" },
        { "overlapping scores, limit of 200", 318, 126, 200, "0.5/20/84", "0.5/20/84", "0:0.1/0/292 5:0.1/0/292 10:0.2/1/274 20:0.2/1/274 30:0.3/3/219 50:0.3/3/219 100:0.4/9/150 200:0.5/20/84" },
    };

    [Theory]
    [MemberData(nameof(ServerThresholds))]
    public void What_the_server_computes_passes_both_rules(string name, int ok, int defect, int? ownRate, string used, string balanced, string rows)
    {
        Assert.NotEmpty(name);
        var root = TrainingTestReports.ExampleNodeWithRule();
        root["dataset"]!["train_ok"] = ok;
        root["dataset"]!["train_defect"] = defect;
        var validation = Validation(root);
        validation["ok"] = ok;
        validation["defect"] = defect;
        validation["images"] = ok + defect;
        validation["threshold_rule"] = ownRate is null ? "balanced" : "max_miss_rate";
        validation["max_miss_rate_permille"] = ownRate;
        var (threshold, missed, falseRejects) = Numbers(used);
        validation["threshold"] = threshold;
        validation["missed"] = missed;
        validation["false_rejects"] = falseRejects;
        var best = Numbers(balanced);
        validation["balanced"] = TrainingTestReports.Balanced(best.Threshold, best.Missed, best.FalseRejects);
        validation["tradeoff"] = new JsonArray([.. rows.Split(' ').Select(row =>
        {
            var parts = row.Split(':');
            var numbers = Numbers(parts[1]);
            return (JsonNode)TrainingTestReports.TradeoffRow(int.Parse(parts[0], CultureInfo.InvariantCulture), numbers.Threshold, numbers.Missed, numbers.FalseRejects);
        })]);

        var report = TrainingReportJson.TryParse(root.ToJsonString());

        Assert.NotNull(report);
        Assert.Equal(new BalancedThreshold(best.Threshold, best.Missed, best.FalseRejects), report.Validation.Balanced);
        Assert.NotNull(TrainingReportJson.TryParse(TrainingReportJson.StoredText(report)));

        static (double Threshold, int Missed, int FalseRejects) Numbers(string text)
        {
            var parts = text.Split('/');
            return (double.Parse(parts[0], CultureInfo.InvariantCulture), int.Parse(parts[1], CultureInfo.InvariantCulture), int.Parse(parts[2], CultureInfo.InvariantCulture));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_0_10_0_report_keeps_its_rule_through_the_stored_form(bool automatic)
    {
        var root = automatic ? TrainingTestReports.ExampleNodeBalanced() : TrainingTestReports.ExampleNodeWithRule();
        var report = TrainingReportJson.TryParse(root.ToJsonString())!;

        var text = TrainingReportJson.StoredText(report);
        var stored = TrainingReportJson.TryParse(text);

        Assert.NotNull(stored);
        Assert.Equal(report.Validation.Rule, stored.Validation.Rule);
        Assert.Equal(report.Validation.MaxMissRatePermille, stored.Validation.MaxMissRatePermille);
        Assert.Equal(report.Validation.Balanced, stored.Validation.Balanced);
        Assert.Equal(report.Validation.Tradeoff!, stored.Validation.Tradeoff!);
        Assert.Equal(text, TrainingReportJson.Serialize(stored));
        Assert.Contains(automatic ? "\"threshold_rule\":\"balanced\"" : "\"threshold_rule\":\"max_miss_rate\"", text, StringComparison.Ordinal);
        Assert.Contains(automatic ? "\"max_miss_rate_permille\":null" : "\"max_miss_rate_permille\":10", text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("0.6.0", false)]
    [InlineData("0.8.0", false)]
    [InlineData("0.9.0", true)]
    public void A_report_of_an_older_engine_is_read_as_before_and_gains_no_rule_fields(string engineVersion, bool tradeoff)
    {
        var root = tradeoff ? TrainingTestReports.ExampleNodeWithTradeoff() : TrainingTestReports.ExampleNode();
        root["engine_version"] = engineVersion;

        var report = TrainingReportJson.TryParse(root.ToJsonString());

        Assert.NotNull(report);
        Assert.Equal(10, report.Validation.MaxMissRatePermille);
        Assert.Equal(ThresholdRule.MaxMissRate, report.Validation.Rule);
        Assert.Null(report.Validation.Balanced);
        Assert.Equal(tradeoff, report.Validation.Tradeoff is not null);

        var text = TrainingReportJson.Serialize(report);
        Assert.DoesNotContain("threshold_rule", text, StringComparison.Ordinal);
        Assert.DoesNotContain("balanced", text, StringComparison.Ordinal);
        Assert.Equal(text, TrainingReportJson.Serialize(TrainingReportJson.TryParse(text)!));
    }

    [Theory]
    [InlineData("0.8.0")]
    [InlineData("0.9.0")]
    public void A_report_of_an_older_engine_cannot_have_a_null_rate_whatever_else_it_says(string engineVersion)
    {
        // Before 0.10.0 every run had a rate: a null there is a broken report, not the automatic rule.
        var root = TrainingTestReports.ExampleNodeBalanced();
        root["engine_version"] = engineVersion;

        Assert.Null(TrainingReportJson.TryParse(root.ToJsonString()));
    }

    [Theory]
    [InlineData("0.8.0")]
    [InlineData("0.9.0")]
    public void In_a_report_of_an_older_engine_fields_with_the_new_names_are_ignored_like_any_unknown_field(string engineVersion)
    {
        var root = TrainingTestReports.ExampleNodeWithTradeoff();
        root["engine_version"] = engineVersion;
        Validation(root)["threshold_rule"] = "youden";
        Validation(root)["balanced"] = "not an object";

        var report = TrainingReportJson.TryParse(root.ToJsonString());

        Assert.NotNull(report);
        Assert.Null(report.Validation.Balanced);
        Assert.Equal(10, report.Validation.MaxMissRatePermille);
    }

    [Fact]
    public void A_report_that_fits_is_stored_whole()
    {
        var report = TrainingTestReports.Report(100, 100, 100, 6000, 10, [1], falsePositives: 6000);
        var listed = report with { Test = report.Test with { FalsePositiveIds = [.. Enumerable.Range(1, 200).Select(i => (long)i)] } };

        var text = TrainingReportJson.StoredText(listed);

        Assert.Equal(TrainingReportJson.Serialize(listed), text);
        Assert.NotNull(TrainingReportJson.TryParse(text));
    }

    [Fact]
    public void A_report_over_the_column_limit_is_stored_with_the_first_ids_only()
    {
        // More ids than a report may list: only StoredText's own limit is under test here.
        var report = TrainingTestReports.Report(100, 100, 100, 19_000, 10, [1], falsePositives: 19_000);
        var huge = report with { Test = report.Test with { FalsePositiveIds = [.. Enumerable.Range(1, 19_000).Select(i => 1_000_000_000_000L + i)] } };
        Assert.True(TrainingReportJson.Serialize(huge).Length > TrainingRules.MaxReportLength);

        var text = TrainingReportJson.StoredText(huge, reducedIds: 20);

        Assert.NotNull(text);
        Assert.True(text.Length <= TrainingRules.MaxReportLength);
        var stored = TrainingReportJson.TryParse(text);
        Assert.NotNull(stored);
        Assert.Equal(20, stored.Test.FalsePositiveIds.Count);
        Assert.Equal(19_000, stored.Test.FalsePositives);
    }
}
