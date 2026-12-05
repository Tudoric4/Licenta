using System.Buffers;
using System.Text;
using System.Text.Json;
using Licenta.Core.Data;
using Licenta.Core.Dataset;
using Licenta.Core.Ml;
using Licenta.Core.Storage;
using Licenta.Core.Training;

namespace Licenta.Core.Retraining;

/// <summary>The result of the job <c>model_evaluation</c>, already validated.</summary>
internal sealed record ModelEvaluationResult(string EngineVersion, double DurationSeconds, string Device, TrainingTestResult Test);

/// <summary>
/// The request and the result of the job <c>model_evaluation</c> (docs/feedback.md, "Serverul
/// ML"). The <c>test</c> object is read by <see cref="TrainingReportJson"/>, with exactly the
/// rules of a training report; the rest of the result is checked here.
/// </summary>
internal static class ModelEvaluationJson
{
    private const double MaxDurationSeconds = 7 * 24 * 3600;

    /// <summary>
    /// The parameters of the job: the model folder and the SHA-256 of its four files, the defect
    /// types of the project, and the images, every one of the fixed test set. Paths are built
    /// here from keys, never read from the database, so they cannot leave the project folder.
    /// </summary>
    /// <exception cref="ArgumentException">An image is not of the test set: the job measures on the test set only.</exception>
    public static JsonDocument BuildParameters(Guid storageKey, Guid modelKey, MlModelHashes hashes, IReadOnlyList<DefectType> defectTypes, IReadOnlyList<DatasetImage> testImages)
    {
        ArgumentNullException.ThrowIfNull(hashes);
        ArgumentNullException.ThrowIfNull(defectTypes);
        ArgumentNullException.ThrowIfNull(testImages);

        var buffer = new ArrayBufferWriter<byte>(Math.Max(4096, testImages.Count * 256));
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("model_dir", ProjectPaths.ModelFolder(storageKey, modelKey));
            writer.WriteStartObject("sha256");
            writer.WriteString("patchcore", hashes.Patchcore);
            writer.WriteString("segformer", hashes.Segformer);
            writer.WriteString("unetpp", hashes.Unetpp);
            writer.WriteString("meta", hashes.Meta);
            writer.WriteEndObject();

            writer.WriteStartArray("defect_types");
            foreach (var type in defectTypes)
            {
                writer.WriteStartObject();
                writer.WriteNumber("class_index", type.ClassIndex);
                writer.WriteBoolean("active", type.IsActive);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();

            // Near-duplicate groups as small numbers, as for the training: the key itself never
            // leaves the application.
            var groups = new Dictionary<Guid, int>();
            writer.WriteStartArray("images");
            foreach (var image in testImages)
            {
                if (image.Split != DatasetSplit.Test)
                {
                    throw new ArgumentException("Only images of the fixed test set are measured.", nameof(testImages));
                }

                if (!groups.TryGetValue(image.GroupKey, out var group))
                {
                    group = groups.Count + 1;
                    groups.Add(image.GroupKey, group);
                }

                writer.WriteStartObject();
                writer.WriteNumber("id", image.ImageId);
                writer.WriteString("path", ProjectPaths.Work(storageKey, image.FileKey));
                writer.WriteString("label", image.Label == ImageLabel.Defect ? "defect" : "ok");
                writer.WriteString("split", "test");
                if (image is { Label: ImageLabel.Defect, MaskKey: { } maskKey })
                {
                    writer.WriteString("mask_path", ProjectPaths.Mask(storageKey, maskKey));
                }
                else
                {
                    writer.WriteNull("mask_path");
                }

                writer.WriteNumber("group", group);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        return JsonDocument.Parse(buffer.WrittenMemory);
    }

    /// <summary>
    /// The result, when it follows the contract and describes exactly the measurement that was
    /// asked for: the same number of OK and defect images, misclassified ids that are images
    /// that were sent with the right label, and the active defect types of the project. Null
    /// otherwise.
    /// </summary>
    public static ModelEvaluationResult? Read(JsonElement? result, IReadOnlyList<DatasetImage> testImages, IReadOnlyList<DefectType> defectTypes)
    {
        ArgumentNullException.ThrowIfNull(testImages);
        ArgumentNullException.ThrowIfNull(defectTypes);
        if (result is not { ValueKind: JsonValueKind.Object } root)
        {
            return null;
        }

        string? engineVersion;
        double duration;
        string? device;
        try
        {
            engineVersion = root.GetProperty("engine_version").GetString();
            duration = root.GetProperty("duration_seconds").GetDouble();
            device = root.GetProperty("device").GetString();
        }
        catch (Exception ex) when (ex is FormatException or InvalidOperationException or KeyNotFoundException)
        {
            return null;
        }

        if (!TrainingReportJson.IsValidEngineVersion(engineVersion)
            || !double.IsFinite(duration) || duration is < 0 or > MaxDurationSeconds
            || device is not ("cuda" or "cpu")
            || !root.TryGetProperty("test", out var testElement)
            || TrainingReportJson.TryParseTest(testElement) is not { } test)
        {
            return null;
        }

        var okIds = new HashSet<long>();
        var defectIds = new HashSet<long>();
        foreach (var image in testImages)
        {
            (image.Label == ImageLabel.Defect ? defectIds : okIds).Add(image.ImageId);
        }

        var activeTypes = defectTypes.Where(t => t.IsActive).Select(t => (int)t.ClassIndex).Order();
        var matches = test.Images == testImages.Count
            && test.Ok == okIds.Count
            && test.Defect == defectIds.Count
            && test.FalseNegativeIds.All(defectIds.Contains)
            && test.FalsePositiveIds.All(okIds.Contains)
            && test.DefectTypes.Select(t => t.ClassIndex).SequenceEqual(activeTypes);
        return matches ? new ModelEvaluationResult(engineVersion!, duration, device!, test) : null;
    }

    /// <summary>The result as JSON text, in the form <see cref="Read"/> reads.</summary>
    public static string Serialize(ModelEvaluationResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        var buffer = new ArrayBufferWriter<byte>(4096);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("engine_version", result.EngineVersion);
            writer.WriteNumber("duration_seconds", Math.Round(result.DurationSeconds, 3));
            writer.WriteString("device", result.Device);
            TrainingReportJson.WriteTest(writer, result.Test);
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    /// <summary>
    /// The result as it is stored with the re-training: whole when it fits the column, otherwise
    /// with only the first few misclassified ids of each kind; null when even that does not fit.
    /// </summary>
    public static string? StoredText(ModelEvaluationResult result, int reducedIds = 20)
    {
        ArgumentNullException.ThrowIfNull(result);
        var text = Serialize(result);
        if (text.Length <= FeedbackDbRules.MaxReportLength)
        {
            return text;
        }

        var test = result.Test with
        {
            FalseNegativeIds = [.. result.Test.FalseNegativeIds.Take(reducedIds)],
            FalsePositiveIds = [.. result.Test.FalsePositiveIds.Take(reducedIds)],
        };
        text = Serialize(result with { Test = test });
        return text.Length <= FeedbackDbRules.MaxReportLength ? text : null;
    }
}
