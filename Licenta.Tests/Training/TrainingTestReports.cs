using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Licenta.Core.Storage;
using Licenta.Core.Training;

namespace Licenta.Tests.Training;

/// <summary>Training reports the tests share: the example of docs/api.md and consistent ones built from counts.</summary>
internal static class TrainingTestReports
{
    public static readonly string HexA = new('a', 64);
    public static readonly string HexB = new('b', 64);
    public static readonly string HexC = new('c', 64);
    public static readonly string HexD = new('d', 64);

    /// <summary>The result example of docs/api.md ("Tipul training"), with real hashes in place of the placeholders.</summary>
    public static string ExampleJson =>
        """
        {
          "engine_version": "0.6.0",
          "duration_seconds": 1834.2,
          "device": "cuda",
          "seed": 1,
          "dataset": {
            "train_ok": 240, "train_defect": 64, "train_defect_annotated": 60,
            "test_ok": 60, "test_defect": 16,
            "defect_types": [ { "class_index": 1, "train": 40, "test": 10 } ]
          },
          "models": {
            "patchcore": { "file": "patchcore.safetensors", "sha256": "HEXA", "size": 104857600, "memory_patches": 40000 },
            "segformer": { "file": "segformer.safetensors", "sha256": "HEXB", "size": 15000000, "epochs": 31 },
            "unetpp": { "file": "unetpp.safetensors", "sha256": "HEXC", "size": 64000000, "epochs": 27 },
            "meta": { "file": "meta.json", "sha256": "HEXD", "size": 2048 }
          },
          "validation": {
            "folds": 5,
            "images": 304, "ok": 240, "defect": 64,
            "auroc": 0.998,
            "model_auroc": { "patchcore": 0.97, "segformer": 0.985, "unetpp": 0.99 },
            "threshold": 0.37,
            "max_miss_rate_permille": 10,
            "missed": 0,
            "false_rejects": 5
          },
          "test": {
            "images": 76, "ok": 60, "defect": 16,
            "true_positives": 16, "false_negatives": 0, "false_positives": 1, "true_negatives": 59,
            "confidence_level": 0.95,
            "accuracy": { "value": 0.9868, "low": 0.9289, "high": 0.9997 },
            "miss_rate": { "value": 0.0, "low": 0.0, "high": 0.2059 },
            "false_reject_rate": { "value": 0.0167, "low": 0.0004, "high": 0.0894 },
            "auroc": 0.999,
            "model_auroc": { "patchcore": 0.98, "segformer": 0.99, "unetpp": 0.99 },
            "false_negative_ids": [],
            "false_positive_ids": [ 2231 ],
            "defect_types": [
              { "class_index": 1, "images": 10, "detected": 10, "type_correct": 9, "iou": 0.61 }
            ]
          }
        }
        """.Replace("HEXA", HexA, StringComparison.Ordinal)
            .Replace("HEXB", HexB, StringComparison.Ordinal)
            .Replace("HEXC", HexC, StringComparison.Ordinal)
            .Replace("HEXD", HexD, StringComparison.Ordinal);

    /// <summary>The example as a mutable tree, for the tests that change one field.</summary>
    public static JsonObject ExampleNode() => (JsonObject)JsonNode.Parse(ExampleJson)!;

    /// <summary>
    /// The example as engine 0.9.0 sends it: with <c>validation.tradeoff</c> (rates 0 to 100; the
    /// row of 10, the run's own rate, equals the validation numbers: 0.37, 0 missed, 5 rejected).
    /// </summary>
    public static JsonObject ExampleNodeWithTradeoff()
    {
        var root = ExampleNode();
        root["engine_version"] = "0.9.0";
        root["validation"]!["tradeoff"] = new JsonArray(
            TradeoffRow(0, 0.37, 0, 5),
            TradeoffRow(5, 0.37, 0, 5),
            TradeoffRow(10, 0.37, 0, 5),
            TradeoffRow(20, 0.41, 1, 3),
            TradeoffRow(30, 0.41, 1, 3),
            TradeoffRow(50, 0.55, 3, 1),
            TradeoffRow(100, 0.62, 5, 0));
        return root;
    }

    public static JsonObject TradeoffRow(int rate, double threshold, int missed, int falseRejects) => new()
    {
        ["max_miss_rate_permille"] = rate,
        ["threshold"] = threshold,
        ["missed"] = missed,
        ["false_rejects"] = falseRejects,
    };

    /// <summary>The content a fake store holds for each model file (distinct per file).</summary>
    public static byte[] FileContent(string name) => Encoding.UTF8.GetBytes("weights of " + name);

    public static ModelFileInfo FileInfo(string name)
    {
        var content = FileContent(name);
        return new ModelFileInfo(name, Convert.ToHexStringLower(SHA256.HashData(content)), content.Length);
    }

    /// <summary>
    /// A report that passes every check for a dataset with these counts. Every test defect is
    /// detected except <paramref name="falseNegatives"/>; <paramref name="falsePositives"/> OK
    /// images are rejected. The model files are those of <see cref="FileContent"/>.
    /// </summary>
    public static TrainingReport Report(
        int trainOk,
        int trainDefect,
        int annotated,
        int testOk,
        int testDefect,
        int[] activeTypes,
        int seed = 1,
        int missRatePermille = 10,
        int falseNegatives = 0,
        int falsePositives = 0,
        int epochs = 31)
    {
        var truePositives = testDefect - falseNegatives;
        var trueNegatives = testOk - falsePositives;
        var metrics = TrainingMetrics.FromConfusion(truePositives, falseNegatives, falsePositives, trueNegatives);
        var aurocs = new ModelAurocs(0.97, 0.98, 0.99);
        return new TrainingReport(
            "0.6.0",
            12.5,
            "cuda",
            seed,
            new TrainingDatasetSummary(trainOk, trainDefect, annotated, testOk, testDefect, [.. activeTypes.Select(t => new TrainingDefectTypeCount(t, annotated, 0))]),
            new TrainingModelFiles(
                FileInfo(ProjectPaths.PatchcoreFile),
                400,
                FileInfo(ProjectPaths.SegformerFile),
                epochs,
                FileInfo(ProjectPaths.UnetppFile),
                epochs,
                FileInfo(ProjectPaths.MetaFile)),
            new TrainingValidation(TrainingRules.Folds, trainOk + trainDefect, trainOk, trainDefect, 0.99, aurocs, 0.42, missRatePermille, 0, 0),
            new TrainingTestResult(
                testOk + testDefect,
                testOk,
                testDefect,
                truePositives,
                falseNegatives,
                falsePositives,
                trueNegatives,
                0.95,
                metrics.Accuracy!.Value,
                metrics.MissRate!.Value,
                metrics.FalseRejectRate!.Value,
                0.995,
                aurocs,
                [],
                [],
                [.. activeTypes.Select(t => new DefectTypeTestResult(t, 0, 0, 0, null))]));
    }
}
