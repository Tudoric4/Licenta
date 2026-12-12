using System.Text.Json;
using Licenta.Core;
using Licenta.Core.Dataset;
using Licenta.Core.Evaluation;
using Licenta.Core.Ml;
using Licenta.Core.Storage;
using Licenta.Tests.Dataset;
using Licenta.Tests.Fakes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SkiaSharp;

namespace Licenta.Tests.Integration;

/// <summary>
/// The dataset evaluation across the real boundary: the job parameters are built by
/// <see cref="DatasetEvaluationService.BuildParameters"/> from files written the way the
/// application writes them, the job runs in the real Python server, and its result must pass
/// <see cref="EvaluationReportJson"/>. Runs only with <c>LICENTA_TEST_ML</c> set.
/// </summary>
[Collection(MlServerTests.Name)]
public sealed class MlEvaluationIntegrationTests : IDisposable
{
    private static readonly TimeSpan Limit = TimeSpan.FromMinutes(5);

    private static readonly string[] KnownStages =
    [
        MlApi.StageReadingImages, MlApi.StageChecking, MlApi.StageLoadingModel,
        MlApi.StageExtractingFeatures, MlApi.StageCheckingDiversity, MlApi.StageEstimating,
    ];

    private readonly string _dataRoot = Path.Combine(Path.GetTempPath(), "licenta-eval-test-" + Guid.NewGuid().ToString("N"));
    private readonly ListLoggerProvider _logs = new();
    private readonly Guid _storageKey = Guid.NewGuid();
    private long _nextId;

    public MlEvaluationIntegrationTests() => Directory.CreateDirectory(_dataRoot);

    public void Dispose()
    {
        _logs.Dispose();
        if (Directory.Exists(_dataRoot))
        {
            Directory.Delete(_dataRoot, recursive: true);
        }
    }

    [MlFact]
    public async Task A_small_dataset_is_evaluated_and_every_problem_in_it_is_reported()
    {
        var images = new List<DatasetImage>();
        for (var i = 0; i < 12; i++)
        {
            images.Add(AddImage(ImageLabel.Ok, i % 4 == 3 ? DatasetSplit.Test : DatasetSplit.Train, seed: i, withMask: false));
        }

        for (var i = 0; i < 4; i++)
        {
            images.Add(AddImage(ImageLabel.Defect, i == 3 ? DatasetSplit.Test : DatasetSplit.Train, seed: 100 + i, withMask: true));
        }

        var unannotated = AddImage(ImageLabel.Defect, DatasetSplit.Train, seed: 200, withMask: false);
        images.Add(unannotated);

        // A row whose files are not on disk: the server must report it, not fail.
        var missing = TestData.Image(++_nextId, ImageLabel.Ok, DatasetSplit.Train) with { Width = 800, Height = 600 };
        images.Add(missing);
        var missingMask = AddImage(ImageLabel.Defect, DatasetSplit.Train, seed: 201, withMask: false) with { MaskKey = Guid.NewGuid(), DefectPixels = 10 };
        images.Add(missingMask);

        var (job, seen) = await RunAsync(images);

        Assert.Equal(MlJobState.Succeeded, job.State);
        var report = EvaluationReportJson.TryParse(job.Result!.Value);
        Assert.NotNull(report);

        Assert.Equal(images.Count, report.Summary.Images);
        Assert.Equal(13, report.Summary.Ok);
        Assert.Equal(6, report.Summary.Defect);
        Assert.Equal(4, report.Summary.Test);
        var type = Assert.Single(report.Summary.DefectTypes);
        Assert.Equal((1, 4, 3, 1), (type.ClassIndex, type.Images, type.Train, type.Test));

        Assert.Equal(EvaluationVerdict.Red, report.Verdict);
        Assert.InRange(report.Score, 0, EvaluationLimits.ScoreCap(EvaluationVerdict.Red));

        var tooFewOk = Assert.Single(report.Findings, f => f.Code == "too_few_ok_images");
        Assert.Equal(FindingSeverity.Error, tooFewOk.Severity);
        Assert.Equal((13L, 100L, 87L), (tooFewOk.Value("have"), tooFewOk.Value("need"), tooFewOk.Value("missing")));

        var tooFewDefect = Assert.Single(report.Findings, f => f.Code == "too_few_defect_images");
        Assert.Equal(1, tooFewDefect.ClassIndex);
        Assert.Equal((4L, 30L), (tooFewDefect.Value("have"), tooFewDefect.Value("need")));

        var unreadableImage = Assert.Single(report.Findings, f => f.Code == "unreadable_image");
        Assert.Equal([missing.ImageId], unreadableImage.ImageIds);
        var unreadableMask = Assert.Single(report.Findings, f => f.Code == "unreadable_mask");
        Assert.Equal([missingMask.ImageId], unreadableMask.ImageIds);
        var notMarked = Assert.Single(report.Findings, f => f.Code == "unannotated_defect_images");
        Assert.Equal([unannotated.ImageId], notMarked.ImageIds);

        // The files this application wrote were read: nothing else is unreadable.
        Assert.Equal(1, unreadableImage.ImageCount);
        Assert.Equal(1, unreadableMask.ImageCount);

        Assert.True(report.Groups[0].Ran && report.Groups[1].Ran, "Quantity and quality need nothing but the files.");
        Assert.False(report.Groups[3].Ran, "Too few images for the estimate.");
        Assert.Null(report.Estimate);

        Assert.All(seen.Where(j => j.Stage is not null), j => Assert.Contains(j.Stage, KnownStages));
        Assert.Equal(seen.Select(j => j.Progress).Order(), seen.Select(j => j.Progress));

        // What would be stored is read back as the same report.
        var stored = EvaluationReportJson.TryParse(EvaluationReportJson.Serialize(report));
        Assert.NotNull(stored);
        Assert.Equal(report.Findings.Select(f => f.Code), stored.Findings.Select(f => f.Code));
    }

    [MlFact]
    public async Task A_dataset_large_enough_runs_every_group_the_environment_allows()
    {
        var images = new List<DatasetImage>();
        for (var i = 0; i < 40; i++)
        {
            images.Add(AddImage(ImageLabel.Ok, i % 5 == 4 ? DatasetSplit.Test : DatasetSplit.Train, seed: i, withMask: false));
        }

        for (var i = 0; i < 10; i++)
        {
            images.Add(AddImage(ImageLabel.Defect, i % 5 == 4 ? DatasetSplit.Test : DatasetSplit.Train, seed: 500 + i, withMask: true));
        }

        var (job, _) = await RunAsync(images);

        Assert.Equal(MlJobState.Succeeded, job.State);
        var report = EvaluationReportJson.TryParse(job.Result!.Value);
        Assert.NotNull(report);
        Assert.Equal(50, report.Summary.Images);
        Assert.DoesNotContain(report.Findings, f => f.Code is "unreadable_image" or "unreadable_mask");

        var diversity = report.Groups[2];
        var estimate = report.Groups[3];
        if (diversity.Ran)
        {
            // PyTorch and the weights are installed here: both deep groups ran on a real device.
            Assert.True(estimate.Ran);
            Assert.True(report.Device is "cuda" or "cpu");
            Assert.NotNull(report.Estimate);
            Assert.Equal(4, report.Estimate.Points.Count);
            Assert.Equal(report.Estimate.Points.Select(p => p.OkTrainImages).Order(), report.Estimate.Points.Select(p => p.OkTrainImages));
            Assert.DoesNotContain(report.Findings, f => f.Code == "ml_environment_incomplete");
        }
        else
        {
            // Without them the report must say so, and cannot be green.
            Assert.True(diversity.SkipReason is GroupSkipReason.TorchUnavailable or GroupSkipReason.BackboneUnavailable);
            Assert.False(estimate.Ran);
            Assert.Null(report.Estimate);
            Assert.Contains(report.Findings, f => f.Code == "ml_environment_incomplete" && f.Severity == FindingSeverity.Warning);
            Assert.NotEqual(EvaluationVerdict.Green, report.Verdict);
        }
    }

    private async Task<(MlJob Job, List<MlJob> Seen)> RunAsync(List<DatasetImage> images)
    {
        var project = TestData.Project(storageKey: _storageKey, images: images.Count);
        var snapshot = new DatasetSnapshot(project, [TestData.Type(1, 1)], images, new byte[32]);
        using JsonDocument parameters = DatasetEvaluationService.BuildParameters(snapshot);

        await using ServiceProvider services = BuildServices();
        var client = services.GetRequiredService<IMlClient>();
        using var limit = new CancellationTokenSource(Limit);
        var seen = new List<MlJob>();
        try
        {
            MlJob job = await client.RunJobAsync(MlApi.DatasetEvaluationJob, parameters.RootElement, new ListProgress(seen), limit.Token);
            return (job, seen);
        }
        finally
        {
            await services.GetRequiredService<MlServerHost>().ShutdownAsync(CancellationToken.None);
        }
    }

    /// <summary>Writes the working copy (and a mask) exactly as an import would, and returns the row describing it.</summary>
    private DatasetImage AddImage(ImageLabel label, DatasetSplit split, int seed, bool withMask)
    {
        using SKBitmap picture = TestImages.Pattern(800, 600, seed);
        if (label == ImageLabel.Defect)
        {
            using var canvas = new SKCanvas(picture);
            using var paint = new SKPaint { Color = new SKColor(255, 0, 255) };
            canvas.DrawRect(300 + (seed % 7 * 10), 220, 90, 70, paint);
        }

        Assert.Equal(ImageRejection.None, ImageProcessor.TryPrepare(TestImages.Png(picture), null, out var prepared));
        var fileKey = Guid.NewGuid();
        Write(ProjectPaths.Work(_storageKey, fileKey), prepared!.WorkPng);

        Guid? maskKey = null;
        var defectPixels = 0;
        if (withMask)
        {
            // The marked block lies inside the content rectangle (rows 64..448 for an 800x600 picture).
            var pixels = new byte[DatasetRules.WorkSize * DatasetRules.WorkSize];
            for (var y = 200; y < 250; y++)
            {
                pixels.AsSpan((y * DatasetRules.WorkSize) + 190, 60).Fill(1);
            }

            defectPixels = 50 * 60;
            maskKey = Guid.NewGuid();
            Write(ProjectPaths.Mask(_storageKey, maskKey.Value), MaskCodec.Encode(pixels));
        }

        return TestData.Image(++_nextId, label, split, maskKey, defectPixels, fileKey: fileKey) with
        {
            Width = prepared.Width,
            Height = prepared.Height,
            PerceptualHash = prepared.PerceptualHash,
        };
    }

    private void Write(string relativePath, byte[] content)
    {
        var path = Path.Combine(_dataRoot, relativePath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, content);
    }

    private ServiceProvider BuildServices()
    {
        string serverDirectory = Environment.GetEnvironmentVariable(MlFactAttribute.Variable)!;
        var services = new ServiceCollection();
        services.AddLogging(builder => builder.AddProvider(_logs).SetMinimumLevel(LogLevel.Debug));
        services.AddLicentaMl();
        services.Configure<MlOptions>(o =>
        {
            o.ServerDirectory = serverDirectory;
            o.IdleShutdownMinutes = 1;
        });
        services.Configure<StorageOptions>(o => o.DataRoot = _dataRoot);
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true });
    }

    private sealed class ListProgress(List<MlJob> seen) : IProgress<MlJob>
    {
        public void Report(MlJob value) => seen.Add(value);
    }
}
