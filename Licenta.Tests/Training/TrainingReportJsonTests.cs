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
