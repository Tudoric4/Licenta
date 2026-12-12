using System.Security.Cryptography;
using System.Text.Json;
using Licenta.Core;
using Licenta.Core.Dataset;
using Licenta.Core.Ml;
using Licenta.Core.Storage;
using Licenta.Core.Training;
using Licenta.Tests.Dataset;
using Licenta.Tests.Fakes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SkiaSharp;

namespace Licenta.Tests.Integration;

/// <summary>
/// The training across the real boundary: the job parameters are built by
/// <see cref="TrainingService.BuildParameters(DatasetSnapshot, TrainingSettings, Guid, int, int)"/>
/// from files written the way the application writes them, the job runs in the real Python
/// server with the real models, and its result must pass <see cref="TrainingReportJson"/> and
/// describe the files really found on disk. Two folds and two epochs keep it short; the
/// application itself always sends its own constants. Runs only with <c>LICENTA_TEST_ML</c> set.
/// </summary>
[Collection(MlServerTests.Name)]
public sealed class MlTrainingIntegrationTests : IDisposable
{
    private const int Folds = 2;
    private const int MaxEpochs = 2;

    private static readonly TimeSpan Limit = TimeSpan.FromMinutes(20);

    private static readonly string[] KnownStages =
    [
        MlApi.StageReadingImages, MlApi.StageLoadingModels, MlApi.StagePatchcoreFolds, MlApi.StageSegformerFolds,
        MlApi.StageUnetppFolds, MlApi.StageMetaModel, MlApi.StagePatchcoreFinal, MlApi.StageSegformerFinal,
        MlApi.StageUnetppFinal, MlApi.StageTesting, MlApi.StageSaving,
    ];

    private readonly string _dataRoot = Path.Combine(Path.GetTempPath(), "licenta-train-test-" + Guid.NewGuid().ToString("N"));
    private readonly ListLoggerProvider _logs = new();
    private readonly Guid _storageKey = Guid.NewGuid();
    private long _nextId;

    public MlTrainingIntegrationTests() => Directory.CreateDirectory(_dataRoot);

    public void Dispose()
    {
        _logs.Dispose();
        if (Directory.Exists(_dataRoot))
        {
            Directory.Delete(_dataRoot, recursive: true);
        }
    }

    /// <summary>6 OK and 5 defect pictures to train on (4 of them marked), 3 OK and 2 defect ones in the test set.</summary>
    private List<DatasetImage> SmallDataset()
    {
        var images = new List<DatasetImage>();
        for (var i = 0; i < 6; i++)
        {
            images.Add(AddImage(ImageLabel.Ok, DatasetSplit.Train, seed: i, withMask: false));
        }

        for (var i = 0; i < 4; i++)
        {
            images.Add(AddImage(ImageLabel.Defect, DatasetSplit.Train, seed: 100 + i, withMask: true));
        }

        // A defect nobody marked: left out of the segmentation, still predicted and counted.
        images.Add(AddImage(ImageLabel.Defect, DatasetSplit.Train, seed: 200, withMask: false));

        for (var i = 0; i < 3; i++)
        {
            images.Add(AddImage(ImageLabel.Ok, DatasetSplit.Test, seed: 300 + i, withMask: false));
        }

        images.Add(AddImage(ImageLabel.Defect, DatasetSplit.Test, seed: 400, withMask: true));
        images.Add(AddImage(ImageLabel.Defect, DatasetSplit.Test, seed: 401, withMask: false));
        return images;
    }

    /// <summary>
    /// The automatic threshold rule, end to end with the real server (0.10.0): no miss rate is
    /// sent (null), and the report says "balanced", has no rate, and its threshold and counts
    /// are those of the balanced rule. <see cref="TrainingReportJson.TryParse(JsonElement)"/>
    /// refuses a report that breaks any of that; the assertions say it once more, in the open.
    /// </summary>
    [MlFact]
    public async Task A_training_without_a_miss_rate_uses_the_automatic_rule_and_its_report_says_so()
    {
        var images = SmallDataset();
        var settings = new TrainingSettings(Seed: 7, MaxMissRatePermille: null);
        var modelKey = Guid.NewGuid();
        var (job, _) = await RunAsync(images, settings, modelKey);

        if (job is { State: MlJobState.Failed, Error.Code: MlApi.ErrorTorchUnavailable or MlApi.ErrorWeightsUnavailable })
        {
            Assert.False(Directory.Exists(ModelFolder(modelKey)));
            return;
        }

        Assert.Equal(MlJobState.Succeeded, job.State);
        var report = TrainingReportJson.TryParse(job.Result!.Value);
        Assert.NotNull(report);

        var validation = report.Validation;
        Assert.Equal(ThresholdRule.Balanced, validation.Rule);
        Assert.Null(validation.MaxMissRatePermille);
        Assert.Equal(new BalancedThreshold(validation.Threshold, validation.Missed, validation.FalseRejects), validation.Balanced);

        // The table has the standard rates only: the run has no rate of its own.
        Assert.Equal([0, 5, 10, 20, 30, 50, 100], validation.Tradeoff!.Select(r => r.MaxMissRatePermille));

        // The meta-model carries the threshold of the report, whichever rule chose it.
        using (var meta = JsonDocument.Parse(await File.ReadAllBytesAsync(Path.Combine(ModelFolder(modelKey), ProjectPaths.MetaFile))))
        {
            Assert.Equal(validation.Threshold, meta.RootElement.GetProperty("threshold").GetDouble(), 12);
        }

        // What would be stored is read back as the same rule.
        var stored = TrainingReportJson.TryParse(TrainingReportJson.StoredText(report));
        Assert.NotNull(stored);
        Assert.Equal(ThresholdRule.Balanced, stored.Validation.Rule);
        Assert.Equal(validation.Balanced, stored.Validation.Balanced);
    }

    [MlFact]
    public async Task A_small_dataset_is_trained_and_the_report_and_the_files_are_accepted()
    {
        var images = SmallDataset();
        var settings = new TrainingSettings(Seed: 7, MaxMissRatePermille: 10);
        var modelKey = Guid.NewGuid();
        var (job, seen) = await RunAsync(images, settings, modelKey);

        if (job is { State: MlJobState.Failed, Error.Code: MlApi.ErrorTorchUnavailable or MlApi.ErrorWeightsUnavailable })
        {
            // An environment installed without PyTorch or without the weights: the contract's
            // answer is one of these two codes, and nothing may be left on disk.
            Assert.False(Directory.Exists(ModelFolder(modelKey)));
            return;
        }

        Assert.Equal(MlJobState.Succeeded, job.State);
        var report = TrainingReportJson.TryParse(job.Result!.Value);
        Assert.NotNull(report);

        Assert.Equal(settings.Seed, report.Seed);
        Assert.True(report.Device is "cuda" or "cpu");
        Assert.Equal(TrainingService.Count(images), new Licenta.Core.Data.TrainingSetCounts(
            report.Dataset.TrainOk, report.Dataset.TrainDefect, report.Dataset.TestOk, report.Dataset.TestDefect));
        Assert.Equal(4, report.Dataset.TrainDefectAnnotated);
        var type = Assert.Single(report.Dataset.DefectTypes);
        Assert.Equal((1, 4, 1), (type.ClassIndex, type.Train, type.Test));

        Assert.Equal(Folds, report.Validation.Folds);
        Assert.Equal(11, report.Validation.Images);
        Assert.Equal(settings.MaxMissRatePermille, report.Validation.MaxMissRatePermille);

        // The rule is named (a limit on missed defects), what the automatic rule would have
        // chosen comes with it, and the table has the row of the run's own rate.
        Assert.Equal(ThresholdRule.MaxMissRate, report.Validation.Rule);
        Assert.NotNull(report.Validation.Balanced);
        Assert.Contains(report.Validation.Tradeoff!, row => row.MaxMissRatePermille == settings.MaxMissRatePermille);
        Assert.InRange(report.Models.SegformerEpochs, 1, MaxEpochs);
        Assert.InRange(report.Models.UnetppEpochs, 1, MaxEpochs);

        // The numbers of the test set are those of the images that were sent, whatever the models decided.
        Assert.Equal((5, 3, 2), (report.Test.Images, report.Test.Ok, report.Test.Defect));
        var metrics = TrainingMetrics.FromConfusion(report.Test.TruePositives, report.Test.FalseNegatives, report.Test.FalsePositives, report.Test.TrueNegatives);
        Assert.Equal(5, metrics.Images);
        var testIds = images.Where(i => i.Split == DatasetSplit.Test).Select(i => i.ImageId).ToHashSet();
        Assert.Subset(testIds, report.Test.FalseNegativeIds.Concat(report.Test.FalsePositiveIds).ToHashSet());
        Assert.Equal(report.Test.FalseNegatives, report.Test.FalseNegativeIds.Count);
        Assert.Equal(report.Test.FalsePositives, report.Test.FalsePositiveIds.Count);

        // The four files are on disk, alone, and are exactly the ones the report describes.
        var folder = ModelFolder(modelKey);
        Assert.Equal(ProjectPaths.ModelFiles.Order(), Directory.EnumerateFileSystemEntries(folder).Select(Path.GetFileName).Order());
        foreach (var file in report.Models.All)
        {
            var bytes = await File.ReadAllBytesAsync(Path.Combine(folder, file.FileName));
            Assert.Equal(file.Size, bytes.LongLength);
            Assert.Equal(file.Sha256, Convert.ToHexStringLower(SHA256.HashData(bytes)));
        }

        // The meta-model is JSON and carries the threshold the report gives.
        using (var meta = JsonDocument.Parse(await File.ReadAllBytesAsync(Path.Combine(folder, ProjectPaths.MetaFile))))
        {
            Assert.Equal(report.Validation.Threshold, meta.RootElement.GetProperty("threshold").GetDouble(), 12);
        }

        var stages = seen.Where(j => j.Stage is not null).Select(j => j.Stage!).Distinct().ToList();
        Assert.All(stages, stage => Assert.Contains(stage, KnownStages));
        Assert.Equal(stages.OrderBy(stage => Array.IndexOf(KnownStages, stage)), stages);
        Assert.Equal(seen.Select(j => j.Progress).Order(), seen.Select(j => j.Progress));

        // What would be stored is read back as the same report.
        var text = TrainingReportJson.StoredText(report);
        Assert.NotNull(text);
        var stored = TrainingReportJson.TryParse(text);
        Assert.NotNull(stored);
        Assert.Equal(report.Test.TruePositives, stored.Test.TruePositives);
        Assert.Equal(report.Models.Meta.Sha256, stored.Models.Meta.Sha256);
    }

    [MlFact]
    public async Task A_dataset_without_enough_images_fails_with_its_code_and_leaves_no_folder()
    {
        var images = new List<DatasetImage>
        {
            AddImage(ImageLabel.Ok, DatasetSplit.Train, seed: 1, withMask: false),
            AddImage(ImageLabel.Defect, DatasetSplit.Train, seed: 100, withMask: true),
            AddImage(ImageLabel.Ok, DatasetSplit.Test, seed: 300, withMask: false),
            AddImage(ImageLabel.Defect, DatasetSplit.Test, seed: 400, withMask: true),
        };

        var modelKey = Guid.NewGuid();
        var (job, _) = await RunAsync(images, new TrainingSettings(1, 10), modelKey);

        Assert.Equal(MlJobState.Failed, job.State);
        Assert.Equal(MlApi.ErrorNotEnoughData, job.Error?.Code);
        Assert.Equal(TrainingStatus.NotEnoughData, TrainingErrorCodes.ToStatus(TrainingErrorCodes.FromJob(job.Error?.Code)));
        Assert.False(Directory.Exists(ModelFolder(modelKey)));
    }

    private string ModelFolder(Guid modelKey) =>
        Path.Combine(_dataRoot, ProjectPaths.ModelFolder(_storageKey, modelKey).Replace('/', Path.DirectorySeparatorChar));

    private async Task<(MlJob Job, List<MlJob> Seen)> RunAsync(List<DatasetImage> images, TrainingSettings settings, Guid modelKey)
    {
        var project = TestData.Project(storageKey: _storageKey, images: images.Count);
        var snapshot = new DatasetSnapshot(project, [TestData.Type(1, 1)], images, new byte[32]);
        using JsonDocument parameters = TrainingService.BuildParameters(snapshot, settings, modelKey, Folds, MaxEpochs);

        await using ServiceProvider services = BuildServices();
        var client = services.GetRequiredService<IMlClient>();
        using var limit = new CancellationTokenSource(Limit);
        var seen = new List<MlJob>();
        try
        {
            MlJob job = await client.RunJobAsync(MlApi.TrainingJob, parameters.RootElement, new ListProgress(seen), limit.Token);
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
            canvas.DrawRect(300, 220, 90, 70, paint);
        }

        Assert.Equal(ImageRejection.None, ImageProcessor.TryPrepare(TestImages.Png(picture), null, out var prepared));
        var fileKey = Guid.NewGuid();
        Write(ProjectPaths.Work(_storageKey, fileKey), prepared!.WorkPng);

        Guid? maskKey = null;
        var defectPixels = 0;
        if (withMask)
        {
            // The marked block covers the drawn rectangle in the working copy (800x600 becomes
            // 512x384 below 64 rows of padding).
            var pixels = new byte[DatasetRules.WorkSize * DatasetRules.WorkSize];
            for (var y = 204; y < 250; y++)
            {
                pixels.AsSpan((y * DatasetRules.WorkSize) + 192, 58).Fill(1);
            }

            defectPixels = 46 * 58;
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
