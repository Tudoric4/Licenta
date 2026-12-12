using System.Text.Json;
using Licenta.Core;
using Licenta.Core.Dataset;
using Licenta.Core.Ml;
using Licenta.Core.Retraining;
using Licenta.Core.Storage;
using Licenta.Core.Training;
using Licenta.Tests.Dataset;
using Licenta.Tests.Fakes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SkiaSharp;

namespace Licenta.Tests.Integration;

/// <summary>
/// The measurement of a kept model across the real boundary (docs/feedback.md, "Serverul ML"): a
/// tiny model is trained in the real Python server, then the job <c>model_evaluation</c> runs on
/// the same test pictures with parameters built by <see cref="ModelEvaluationJson.BuildParameters"/>
/// and the classes chosen by <see cref="RetrainingService.ChampionTypes"/>. The numbers must be
/// exactly those of the training report: the same code measures both. Runs only with
/// <c>LICENTA_TEST_ML</c> set.
/// </summary>
[Collection(MlServerTests.Name)]
public sealed class MlModelEvaluationIntegrationTests : IDisposable
{
    private const int Folds = 2;
    private const int MaxEpochs = 2;

    private static readonly TimeSpan Limit = TimeSpan.FromMinutes(25);

    private readonly string _dataRoot = Path.Combine(Path.GetTempPath(), "licenta-model-eval-test-" + Guid.NewGuid().ToString("N"));
    private readonly ListLoggerProvider _logs = new();
    private readonly Guid _storageKey = Guid.NewGuid();
    private long _nextId;

    public MlModelEvaluationIntegrationTests() => Directory.CreateDirectory(_dataRoot);

    public void Dispose()
    {
        _logs.Dispose();
        if (Directory.Exists(_dataRoot))
        {
            Directory.Delete(_dataRoot, recursive: true);
        }
    }

    [MlFact]
    public async Task A_kept_model_measured_again_gives_the_numbers_of_its_training_report()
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

        for (var i = 0; i < 3; i++)
        {
            images.Add(AddImage(ImageLabel.Ok, DatasetSplit.Test, seed: 300 + i, withMask: false));
        }

        images.Add(AddImage(ImageLabel.Defect, DatasetSplit.Test, seed: 400, withMask: true));
        images.Add(AddImage(ImageLabel.Defect, DatasetSplit.Test, seed: 401, withMask: false));

        var project = TestData.Project(storageKey: _storageKey, images: images.Count);
        var snapshot = new DatasetSnapshot(project, [TestData.Type(1, 1)], images, new byte[32]);
        var modelKey = Guid.NewGuid();
        using JsonDocument training = TrainingService.BuildParameters(snapshot, new TrainingSettings(7, 10), modelKey, Folds, MaxEpochs);

        await using ServiceProvider services = BuildServices();
        var client = services.GetRequiredService<IMlClient>();
        using var limit = new CancellationTokenSource(Limit);
        try
        {
            MlJob trained = await client.RunJobAsync(MlApi.TrainingJob, training.RootElement, null, limit.Token);
            if (trained is { State: MlJobState.Failed, Error.Code: MlApi.ErrorTorchUnavailable or MlApi.ErrorWeightsUnavailable })
            {
                // An environment without PyTorch or without the weights: nothing to measure.
                return;
            }

            Assert.Equal(MlJobState.Succeeded, trained.State);
            var report = TrainingReportJson.TryParse(trained.Result!.Value);
            Assert.NotNull(report);

            // Since the model was trained, the project gained an active type 2: the model is
            // still measured on its own classes only.
            var types = RetrainingService.ChampionTypes(
                [TestData.Type(1, 1), TestData.Type(2, 2, "Dent", active: true)],
                TrainingReportJson.StoredText(report));
            Assert.NotNull(types);
            Assert.Equal([(1, true), (2, false)], types.Select(t => ((int)t.ClassIndex, t.IsActive)));

            var testImages = images.Where(i => i.Split == DatasetSplit.Test).ToList();
            var hashes = new MlModelHashes(report.Models.Patchcore.Sha256, report.Models.Segformer.Sha256, report.Models.Unetpp.Sha256, report.Models.Meta.Sha256);
            using JsonDocument parameters = ModelEvaluationJson.BuildParameters(_storageKey, modelKey, hashes, types, testImages);
            var seen = new List<MlJob>();
            MlJob measured = await client.RunJobAsync(MlApi.ModelEvaluationJob, parameters.RootElement, new ListProgress(seen), limit.Token);

            Assert.Equal(MlJobState.Succeeded, measured.State);
            var result = ModelEvaluationJson.Read(measured.Result, testImages, types);
            Assert.NotNull(result);
            Assert.Equal(
                (report.Test.TruePositives, report.Test.FalseNegatives, report.Test.FalsePositives, report.Test.TrueNegatives),
                (result.Test.TruePositives, result.Test.FalseNegatives, result.Test.FalsePositives, result.Test.TrueNegatives));
            Assert.Equal(report.Test.FalseNegativeIds.Order(), result.Test.FalseNegativeIds.Order());
            Assert.Equal(report.Test.FalsePositiveIds.Order(), result.Test.FalsePositiveIds.Order());
            Assert.Equal(report.Test.Auroc, result.Test.Auroc, 6);
            Assert.All(seen.Where(j => j.Stage is not null), j => Assert.Contains(j.Stage, new[] { MlApi.StageLoadingModels, MlApi.StageTesting }));

            // What would be stored with the decision is read back as the same measurement.
            var text = ModelEvaluationJson.StoredText(result);
            Assert.NotNull(text);
            using var stored = JsonDocument.Parse(text);
            Assert.NotNull(ModelEvaluationJson.Read(stored.RootElement, testImages, types));

            // A file that changed after training is refused by the job.
            var meta = Path.Combine(_dataRoot, ProjectPaths.ModelFile(_storageKey, modelKey, ProjectPaths.MetaFile).Replace('/', Path.DirectorySeparatorChar));
            await File.AppendAllTextAsync(meta, " ");
            MlJob refused = await client.RunJobAsync(MlApi.ModelEvaluationJob, parameters.RootElement, null, limit.Token);
            Assert.Equal(MlJobState.Failed, refused.State);
            Assert.Equal(MlApi.ErrorModelUnavailable, refused.Error?.Code);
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
