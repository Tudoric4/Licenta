using System.Text.Json.Nodes;
using Licenta.Core.Evaluation;

namespace Licenta.Tests.Evaluation;

/// <summary>Reports and report JSON the evaluation tests share.</summary>
internal static class TestReports
{
    /// <summary>The result example of docs/api.md, character for character in content (formatting aside).</summary>
    public const string ApiExample = """
        {
          "engine_version": "0.5.0",
          "score": 72,
          "verdict": "yellow",
          "duration_seconds": 12.3,
          "device": "cuda",
          "summary": {
            "images": 380, "ok": 300, "defect": 80, "train": 304, "test": 76, "annotated": 78,
            "defect_types": [ { "class_index": 1, "images": 50, "train": 40, "test": 10 } ]
          },
          "groups": [
            { "name": "quantity", "status": "done", "reason": null, "score": 80 },
            { "name": "quality", "status": "done", "reason": null, "score": 90 },
            { "name": "diversity", "status": "skipped", "reason": "backbone_unavailable", "score": null },
            { "name": "estimate", "status": "done", "reason": null, "score": 60 }
          ],
          "findings": [
            {
              "code": "too_few_defect_images",
              "group": "quantity",
              "severity": "error",
              "class_index": 1,
              "values": { "have": 15, "need": 30, "missing": 15 },
              "image_ids": [],
              "image_count": 0
            }
          ],
          "estimate": {
            "metric": "auroc",
            "target": 0.99,
            "points": [ { "ok_train_images": 20, "value": 0.91, "spread": 0.02 } ],
            "trend": "improving",
            "ok_train_needed": 140
          }
        }
        """;

    /// <summary>
    /// The example of docs/api.md made self-consistent: its only finding is an error, so the
    /// verdict is red and the score is under the red cap.
    /// </summary>
    public static JsonObject ConsistentExample()
    {
        var root = JsonNode.Parse(ApiExample)!.AsObject();
        root["verdict"] = "red";
        root["score"] = 40;
        return root;
    }

    public static EvaluationFinding Finding(
        string code = "blurry_images",
        FindingSeverity severity = FindingSeverity.Warning,
        EvaluationGroup group = EvaluationGroup.Quality,
        int? classIndex = null,
        IEnumerable<KeyValuePair<string, long>>? values = null,
        IEnumerable<long>? imageIds = null,
        int? imageCount = null)
    {
        var ids = imageIds is null ? [] : imageIds.ToList();
        return new EvaluationFinding(
            code,
            group,
            severity,
            classIndex,
            values is null ? new Dictionary<string, long>() : new Dictionary<string, long>(values),
            ids,
            imageCount ?? ids.Count);
    }

    public static KeyValuePair<string, long> V(string name, long value) => new(name, value);

    public static List<EvaluationGroupResult> Groups(int? diversity = null) =>
    [
        new(EvaluationGroup.Quantity, true, GroupSkipReason.None, 80),
        new(EvaluationGroup.Quality, true, GroupSkipReason.None, 90),
        diversity is { } d
            ? new(EvaluationGroup.Diversity, true, GroupSkipReason.None, d)
            : new EvaluationGroupResult(EvaluationGroup.Diversity, false, GroupSkipReason.BackboneUnavailable, null),
        new(EvaluationGroup.Estimate, true, GroupSkipReason.None, 60),
    ];

    /// <summary>A valid report: the verdict follows the findings, and the score stays under its cap unless given.</summary>
    public static EvaluationReport Report(
        IEnumerable<EvaluationFinding>? findings = null,
        int images = 380,
        int? score = null,
        EvaluationEstimate? estimate = null,
        double durationSeconds = 12.3,
        string engineVersion = "0.5.0")
    {
        var list = findings?.ToList() ?? [];
        var verdict = list.Any(f => f.Severity == FindingSeverity.Error)
            ? EvaluationVerdict.Red
            : list.Any(f => f.Severity == FindingSeverity.Warning) ? EvaluationVerdict.Yellow : EvaluationVerdict.Green;
        return new EvaluationReport(
            engineVersion,
            score ?? Math.Min(72, EvaluationLimits.ScoreCap(verdict)),
            verdict,
            durationSeconds,
            "cpu",
            new EvaluationSummary(images, images * 4 / 5, images - (images * 4 / 5), images * 4 / 5, images / 5, 10, [new DefectTypeCount(1, 5, 4, 1)]),
            Groups(),
            list,
            estimate);
    }

    public static string Json(EvaluationReport report) => EvaluationReportJson.Serialize(report);

    public static void AssertEqual(EvaluationReport expected, EvaluationReport actual)
    {
        Assert.Equal(expected.EngineVersion, actual.EngineVersion);
        Assert.Equal(expected.Score, actual.Score);
        Assert.Equal(expected.Verdict, actual.Verdict);
        Assert.Equal(expected.DurationSeconds, actual.DurationSeconds);
        Assert.Equal(expected.Device, actual.Device);

        Assert.Equal(expected.Summary.Images, actual.Summary.Images);
        Assert.Equal(expected.Summary.Ok, actual.Summary.Ok);
        Assert.Equal(expected.Summary.Defect, actual.Summary.Defect);
        Assert.Equal(expected.Summary.Train, actual.Summary.Train);
        Assert.Equal(expected.Summary.Test, actual.Summary.Test);
        Assert.Equal(expected.Summary.Annotated, actual.Summary.Annotated);
        Assert.Equal(expected.Summary.DefectTypes, actual.Summary.DefectTypes);

        Assert.Equal(expected.Groups, actual.Groups);

        Assert.Equal(expected.Findings.Count, actual.Findings.Count);
        for (var i = 0; i < expected.Findings.Count; i++)
        {
            var (e, a) = (expected.Findings[i], actual.Findings[i]);
            Assert.Equal(e.Code, a.Code);
            Assert.Equal(e.Group, a.Group);
            Assert.Equal(e.Severity, a.Severity);
            Assert.Equal(e.ClassIndex, a.ClassIndex);
            Assert.Equal(e.Values.OrderBy(p => p.Key), a.Values.OrderBy(p => p.Key));
            Assert.Equal(e.ImageIds, a.ImageIds);
            Assert.Equal(e.ImageCount, a.ImageCount);
        }

        Assert.Equal(expected.Estimate is null, actual.Estimate is null);
        if (expected.Estimate is { } expectedEstimate && actual.Estimate is { } actualEstimate)
        {
            Assert.Equal(expectedEstimate.Target, actualEstimate.Target);
            Assert.Equal(expectedEstimate.Points, actualEstimate.Points);
            Assert.Equal(expectedEstimate.Trend, actualEstimate.Trend);
            Assert.Equal(expectedEstimate.OkTrainNeeded, actualEstimate.OkTrainNeeded);
        }
    }
}
