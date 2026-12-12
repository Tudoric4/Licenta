using System.Text.Json;
using Licenta.Core;
using Licenta.Core.Auth;
using Licenta.Core.Data;
using Licenta.Core.Dataset;
using Licenta.Core.Inspection;
using Licenta.Core.Ml;
using Licenta.Core.Storage;
using Licenta.Core.Training;
using Licenta.Tests.Dataset;
using Licenta.Tests.Fakes;
using Licenta.Tests.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SkiaSharp;

namespace Licenta.Tests.Integration;

/// <summary>
/// The inspection service over the real ML server and the real project store: a tiny model is
/// trained by the real server, put in the fake database as the Champion, and an inspection session
/// is opened on it. A file is inspected and recorded (picture, row and files), a camera frame is
/// previewed and recorded, and the same pixels give the same answer by both routes. The
/// database is the fake of the unit tests (the SQL side is covered by the integration tests of the
/// repository). Runs only with <c>LICENTA_TEST_ML</c> set.
/// </summary>
[Collection(MlServerTests.Name)]
public sealed class MlInspectionIntegrationTests : IDisposable
{
    private const int Folds = 2;
    private const int MaxEpochs = 2;

    private static readonly TimeSpan Limit = TimeSpan.FromMinutes(25);

    private readonly string _dataRoot = Path.Combine(Path.GetTempPath(), "licenta-inspect-test-" + Guid.NewGuid().ToString("N"));
    private readonly ListLoggerProvider _logs = new();
    private readonly Guid _storageKey = Guid.NewGuid();
    private long _nextId;

    public MlInspectionIntegrationTests() => Directory.CreateDirectory(_dataRoot);

    public void Dispose()
    {
        _logs.Dispose();
        if (Directory.Exists(_dataRoot))
        {
            Directory.Delete(_dataRoot, recursive: true);
        }
    }

    [MlFact]
    public async Task A_file_and_a_camera_frame_are_inspected_recorded_and_agree()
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
            MlJob job = await client.RunJobAsync(MlApi.TrainingJob, parameters.RootElement, null, limit.Token);
            if (job is { State: MlJobState.Failed, Error.Code: MlApi.ErrorTorchUnavailable or MlApi.ErrorWeightsUnavailable })
            {
                // An environment without PyTorch or the weights: there is no model to inspect with.
                return;
            }

            Assert.Equal(MlJobState.Succeeded, job.State);
            var report = TrainingReportJson.TryParse(job.Result!.Value);
            Assert.NotNull(report);

            var repo = new FakeInspectionRepository();
            var champion = new ChampionModelRecord(
                modelKey,
                1,
                ModelFile(report.Models.Patchcore.Sha256),
                ModelFile(report.Models.Segformer.Sha256),
                ModelFile(report.Models.Unetpp.Sha256),
                ModelFile(report.Models.Meta.Sha256),
                "0.1.0",
                DateTime.UtcNow);
            repo.AddProject(7, "Line A", champion, new InspectionDefectTypeRow(1, 1, "Scratch", true));
            var token = FakeAuthRepository.NewToken();
            repo.AddSession([.. token], 2, "Operator.User");
            var sessionContext = new SessionContext();
            sessionContext.SignIn(new AuthenticatedUser(2, "Operator.User", Role.Operator), token);

            var store = new ProjectStore(new FixedRootGuard(SafeFile.CanonicalDirectory(_dataRoot)));
            var service = new InspectionService(repo, store, client, host, new InspectionActivity(), sessionContext, TimeProvider.System, NullLogger<InspectionService>.Instance);
            var info = new InspectionProject(7, _storageKey, "Line A", null, 1, DateTime.UtcNow);

            var opened = await service.OpenAsync(info, limit.Token);
            Assert.Equal(InspectionStatus.Done, opened.Status);
            await using IInspectionSession session = opened.Session!;

            // The picture of a test image, once as a file and once as a camera frame.
            using SKBitmap picture = TestImages.Pattern(800, 600, 400);
            using (var canvas = new SKCanvas(picture))
            using (var paint = new SKPaint { Color = new SKColor(255, 0, 255) })
            {
                canvas.DrawRect(300, 220, 90, 70, paint);
            }

            string file = Path.Combine(_dataRoot, "sample.png");
            await System.IO.File.WriteAllBytesAsync(file, TestImages.Png(picture), limit.Token);

            InspectionResult byFile = await session.InspectFileAsync(file, limit.Token);

            Assert.Equal(InspectionStatus.Done, byFile.Status);
            Assert.True(byFile.IsInspected);
            Assert.True(byFile.IsRecorded);
            Assert.Equal("sample.png", byFile.FileName);
            Assert.True(System.IO.File.Exists(AbsolutePath(ProjectPaths.Inspection(_storageKey, byFile.ImageKey))));
            Assert.Equal(byFile.MaskPng is not null, System.IO.File.Exists(AbsolutePath(ProjectPaths.InspectionMask(_storageKey, byFile.ImageKey))));
            Assert.Equal(byFile.DefectPixels > 0, byFile.MaskPng is not null);
            Assert.NotEmpty(byFile.WorkPng!);
            Assert.Single(repo.Added);

            using SKBitmap bgra = picture.Copy(SKColorType.Bgra8888);
            var frame = new CameraFrame(bgra.Width, bgra.Height, bgra.Bytes);
            InspectionResult preview = await session.PreviewAsync(frame, limit.Token);

            Assert.True(preview.CanRecord);
            Assert.False(preview.IsRecorded);
            Assert.Single(repo.Added);

            // The same pixels give the same working copy and the same answer, whichever way they came.
            Assert.Equal(byFile.WorkPng, preview.WorkPng);
            Assert.Equal(byFile.IsDefect, preview.IsDefect);
            Assert.Equal(byFile.DefectPixels, preview.DefectPixels);
            Assert.Equal(byFile.DefectClassIndex, preview.DefectClassIndex);
            Assert.Equal(byFile.DefectProbability, preview.DefectProbability);
            Assert.Equal(byFile.MaskPng, preview.MaskPng);

            InspectionResult recorded = await session.RecordAsync(preview, limit.Token);

            Assert.True(recorded.IsRecorded);
            Assert.Equal(2, repo.Added.Count);
            Assert.Equal(InspectionDbSource.Camera, repo.Added[1].Source);
            Assert.True(System.IO.File.Exists(AbsolutePath(ProjectPaths.Inspection(_storageKey, recorded.ImageKey))));
            Assert.Equal(
                2,
                Directory.GetFiles(Path.Combine(_dataRoot, "projects", _storageKey.ToString("N"), "inspections"), "*.png")
                    .Count(f => !f.EndsWith(".mask.png", StringComparison.Ordinal)));

            // The history sees both rows, and the pictures can be read back.
            var page = await service.ListHistoryAsync(new InspectionHistoryFilter(), null, limit.Token);
            Assert.Equal(2, page.Items.Count);
            Assert.Equal(byFile.WorkPng, await service.ReadImageAsync(_storageKey, byFile.ImageKey, limit.Token));

            // Closing the session frees the card: a job can start (and is cancelled at once).
            await session.DisposeAsync();
            MlJob started = await client.StartJobAsync(MlApi.EnvironmentCheckJob, null, limit.Token);
            await client.CancelJobAsync(started.Id, limit.Token);
        }
        finally
        {
            await host.ShutdownAsync(CancellationToken.None);
        }
    }

    private static ModelFileRecord ModelFile(string sha256) => new(Convert.FromHexString(sha256), 1);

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
