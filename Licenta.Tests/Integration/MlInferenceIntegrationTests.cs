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
/// Inspection sessions across the real boundary: a tiny model is trained by the real server (two
/// folds, two epochs), then loaded into a session through <see cref="MlClient"/>; the working
/// copies the training wrote are predicted by path and in the request, the two results must be
/// equal, a job must be refused while the session lives, and a closed session must be unknown.
/// Runs only with <c>LICENTA_TEST_ML</c> set.
/// </summary>
[Collection(MlServerTests.Name)]
public sealed class MlInferenceIntegrationTests : IDisposable
{
    private const int Folds = 2;
    private const int MaxEpochs = 2;

    private static readonly TimeSpan Limit = TimeSpan.FromMinutes(25);

    private readonly string _dataRoot = Path.Combine(Path.GetTempPath(), "licenta-infer-test-" + Guid.NewGuid().ToString("N"));
    private readonly ListLoggerProvider _logs = new();
    private readonly Guid _storageKey = Guid.NewGuid();
    private long _nextId;

    public MlInferenceIntegrationTests() => Directory.CreateDirectory(_dataRoot);

    public void Dispose()
    {
        _logs.Dispose();
        if (Directory.Exists(_dataRoot))
        {
            Directory.Delete(_dataRoot, recursive: true);
        }
    }

    [MlFact]
    public async Task A_trained_model_is_loaded_predicted_by_path_and_by_body_and_closed()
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

        var modelKey = Guid.NewGuid();
        var project = TestData.Project(storageKey: _storageKey, images: images.Count);
        var snapshot = new DatasetSnapshot(project, [TestData.Type(1, 1)], images, new byte[32]);
        using JsonDocument parameters = TrainingService.BuildParameters(snapshot, new TrainingSettings(Seed: 7, MaxMissRatePermille: 10), modelKey, Folds, MaxEpochs);

        await using ServiceProvider services = BuildServices();
        var client = services.GetRequiredService<IMlClient>();
        var host = services.GetRequiredService<MlServerHost>();
        using var limit = new CancellationTokenSource(Limit);
        try
        {
            // The server stays up for the whole test, whatever the idle timer says.
            using IMlServerLease lease = await host.AcquireAsync(limit.Token);

            MlJob job = await client.RunJobAsync(MlApi.TrainingJob, parameters.RootElement, null, limit.Token);
            if (job is { State: MlJobState.Failed, Error.Code: MlApi.ErrorTorchUnavailable or MlApi.ErrorWeightsUnavailable })
            {
                // An environment without PyTorch or the weights: there is no model to load.
                return;
            }

            Assert.Equal(MlJobState.Succeeded, job.State);
            var report = TrainingReportJson.TryParse(job.Result!.Value);
            Assert.NotNull(report);
            var hashes = new MlModelHashes(report.Models.Patchcore.Sha256, report.Models.Segformer.Sha256, report.Models.Unetpp.Sha256, report.Models.Meta.Sha256);
            string modelDir = ProjectPaths.ModelFolder(_storageKey, modelKey);

            // A missing or changed file is refused with its own kind, and leaves nothing open.
            var tampered = await Assert.ThrowsAsync<MlServerException>(() => client.OpenInferenceAsync(modelDir, hashes with { Meta = new string('0', 64) }, limit.Token));
            Assert.Equal(MlErrorKind.ModelUnavailable, tampered.Kind);
            Assert.Null((await client.GetHealthAsync(limit.Token)).InferenceSessionId);

            MlInferenceSession session = await client.OpenInferenceAsync(modelDir, hashes, limit.Token);
            Assert.True(session.Device is "cuda" or "cpu");
            Assert.Equal([1], session.Classes);
            Assert.InRange(session.Threshold, 0d, 1d);
            Assert.Equal(session.SessionId, (await client.GetHealthAsync(limit.Token)).InferenceSessionId);

            // A job and a session exclude each other.
            var busy = await Assert.ThrowsAsync<MlServerException>(() => client.StartJobAsync(MlApi.EnvironmentCheckJob, null, limit.Token));
            Assert.Equal(MlErrorKind.Busy, busy.Kind);

            foreach (DatasetImage image in images.Where(i => i.Split == DatasetSplit.Test))
            {
                string relative = ProjectPaths.Work(_storageKey, image.FileKey);
                byte[] png = await File.ReadAllBytesAsync(AbsolutePath(relative), limit.Token);

                MlPrediction byPath = await client.PredictPathAsync(session.SessionId, relative, limit.Token);
                MlPrediction byBody = await client.PredictImageAsync(session.SessionId, png, limit.Token);

                Assert.Equal(byPath with { InferenceMs = 0 }, byBody with { InferenceMs = 0 });
                Assert.Equal(byPath.IsDefect, byPath.DefectProbability >= session.Threshold);
                Assert.Equal(session.Threshold, byPath.Threshold);
                Assert.InRange(byPath.InferenceMs, 0, MlApi.MaxInferenceMs);
                Assert.Equal(byPath.GetMaskBytes(), byBody.GetMaskBytes());
                if (byPath.DefectType is { } type)
                {
                    Assert.Contains(type, session.Classes);
                }
            }

            var missing = await Assert.ThrowsAsync<MlServerException>(() =>
                client.PredictPathAsync(session.SessionId, ProjectPaths.Work(_storageKey, Guid.NewGuid()), limit.Token));
            Assert.Equal(MlErrorKind.InvalidImage, missing.Kind);
            var notAnImage = await Assert.ThrowsAsync<MlServerException>(() => client.PredictImageAsync(session.SessionId, new byte[] { 1, 2, 3 }, limit.Token));
            Assert.Equal(MlErrorKind.InvalidImage, notAnImage.Kind);

            await client.CloseInferenceAsync(session.SessionId, limit.Token);

            var gone = await Assert.ThrowsAsync<MlServerException>(() => client.PredictPathAsync(session.SessionId, ProjectPaths.Work(_storageKey, images[0].FileKey), limit.Token));
            Assert.Equal(MlErrorKind.SessionNotFound, gone.Kind);
            var closedTwice = await Assert.ThrowsAsync<MlServerException>(() => client.CloseInferenceAsync(session.SessionId, limit.Token));
            Assert.Equal(MlErrorKind.SessionNotFound, closedTwice.Kind);
            Assert.Null((await client.GetHealthAsync(limit.Token)).InferenceSessionId);

            // The card is free again: a job starts (and is cancelled at once).
            MlJob started = await client.StartJobAsync(MlApi.EnvironmentCheckJob, null, limit.Token);
            await client.CancelJobAsync(started.Id, limit.Token);
        }
        finally
        {
            await host.ShutdownAsync(CancellationToken.None);
        }
    }

    private string AbsolutePath(string relative) => Path.Combine(_dataRoot, relative.Replace('/', Path.DirectorySeparatorChar));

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
        var path = AbsolutePath(relativePath);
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
}
