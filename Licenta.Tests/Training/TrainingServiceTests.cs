using System.Text.Json;
using Licenta.Core.Auth;
using Licenta.Core.Data;
using Licenta.Core.Dataset;
using Licenta.Core.Evaluation;
using Licenta.Core.Ml;
using Licenta.Core.Storage;
using Licenta.Core.Training;
using Licenta.Tests.Dataset;
using Licenta.Tests.Fakes;

namespace Licenta.Tests.Training;

public sealed class TrainingServiceTests : IDisposable
{
    private const int ProjectId = 7;
    private const long RunId = 41;
    private static readonly AuthenticatedUser Admin = new(1, "Admin.User", Role.Admin);
    private static readonly Guid StorageKey = Guid.Parse("0f8fad5b-d9cb-469f-a165-70867728950e");

    private readonly List<string> _journal = [];
    private readonly FakeDatasetRepository _datasets;
    private readonly FakeEvaluationRepository _evaluations;
    private readonly FakeTrainingRepository _training;
    private readonly FakeProjectStore _store;
    private readonly FakeMlClient _ml = new();
    private readonly SessionContext _session = new();
    private readonly ManualTimeProvider _time = new();
    private readonly ListLoggerProvider _logs = new();
    private readonly TrainingService _service;
    private readonly List<DatasetImage> _images;
    private readonly Guid _mask4 = Guid.NewGuid();
    private readonly Guid _mask5 = Guid.NewGuid();

    public TrainingServiceTests()
    {
        _datasets = new FakeDatasetRepository(_journal);
        _evaluations = new FakeEvaluationRepository(_journal);
        _training = new FakeTrainingRepository(_journal);
        _store = new FakeProjectStore(_journal);
        _service = new TrainingService(_training, _datasets, _evaluations, _ml, _store, _session, _time, _logs.CreateLogger<TrainingService>());
        _session.SignIn(Admin, FakeAuthRepository.NewToken());

        // 3 OK and 2 defect pictures to train on (both annotated), 2 + 2 in the test set.
        var shared = Guid.NewGuid();
        _images =
        [
            TestData.Image(1, ImageLabel.Ok, DatasetSplit.Train, projectId: ProjectId, group: shared),
            TestData.Image(2, ImageLabel.Ok, DatasetSplit.Train, projectId: ProjectId),
            TestData.Image(3, ImageLabel.Ok, DatasetSplit.Train, maskKey: Guid.NewGuid(), projectId: ProjectId),
            TestData.Image(4, ImageLabel.Defect, DatasetSplit.Train, maskKey: _mask4, projectId: ProjectId, group: shared),
            TestData.Image(5, ImageLabel.Defect, DatasetSplit.Train, maskKey: _mask5, projectId: ProjectId),
            TestData.Image(6, ImageLabel.Ok, DatasetSplit.Test, projectId: ProjectId),
            TestData.Image(7, ImageLabel.Ok, DatasetSplit.Test, projectId: ProjectId),
            TestData.Image(8, ImageLabel.Defect, DatasetSplit.Test, maskKey: Guid.NewGuid(), projectId: ProjectId),
            TestData.Image(9, ImageLabel.Defect, DatasetSplit.Test, projectId: ProjectId),
        ];
        _datasets.ProjectsResult = new ProjectListRecord(DatasetDbStatus.Done, [TestData.Project(ProjectId, 20, storageKey: StorageKey, images: _images.Count)]);
        _datasets.DefectTypesResult = new DefectTypeListRecord(
            DatasetDbStatus.Done,
            [TestData.Type(1, 1, "Scratch", projectId: ProjectId), TestData.Type(2, 2, "Dent", active: false, projectId: ProjectId)]);
        _datasets.Images.AddRange(_images);
        _training.StartResult = new StartTrainingRecord(DatasetDbStatus.Done, RunId, EvaluationDbVerdict.Green, new TrainingSetCounts(3, 2, 2, 2), []);
        _ml.JobStates.Add(Succeeded(Report()));
    }

    public void Dispose() => _logs.Dispose();

    // ----- helpers -----

    private static readonly TrainingSettings Settings = new(1, 10);

    private sealed class RecordingProgress : IProgress<TrainingProgress>
    {
        public List<TrainingProgress> Reports { get; } = [];

        public void Report(TrainingProgress value) => Reports.Add(value);
    }

    private static TrainingReport Report(int seed = 1, int missRatePermille = 10, int falseNegatives = 0, int falsePositives = 0) =>
        TrainingTestReports.Report(3, 2, 2, 2, 2, [1], seed, missRatePermille, falseNegatives, falsePositives);

    private static MlJob Succeeded(TrainingReport report) =>
        FakeMlClient.Job(MlJobState.Succeeded, 1, null, JsonDocument.Parse(TrainingReportJson.Serialize(report)).RootElement.Clone(), MlApi.TrainingJob);

    private static MlJob Failed(string code) =>
        FakeMlClient.Job(MlJobState.Failed, 0.3, MlApi.StageSegformerFolds, null, MlApi.TrainingJob) with { Error = new MlError(code, "The job failed.") };

    /// <summary>The model key the run was started with: the name of its output folder.</summary>
    private Guid ModelKey => Assert.Single(_training.Started).ModelKey;

    /// <summary>Writes the four files the job would have written into the output folder of the run.</summary>
    private void WriteModelFiles(Guid modelKey)
    {
        foreach (var name in ProjectPaths.ModelFiles)
        {
            _store.Files[ProjectPaths.ModelFile(StorageKey, modelKey, name)] = TrainingTestReports.FileContent(name);
        }
    }

    /// <summary>Has the files appear when the job runs, as the server writes them.</summary>
    private void FilesAppearWithTheJob() => _training.OnCall = call =>
    {
        if (call == nameof(ITrainingRepository.StartTrainingRunAsync))
        {
            WriteModelFiles(_training.Started[^1].ModelKey);
        }
    };

    private void AssertTokensZeroed()
    {
        var tokens = _datasets.ReceivedTokens.Concat(_evaluations.ReceivedTokens).Concat(_training.ReceivedTokens).ToList();
        Assert.NotEmpty(tokens);
        Assert.All(tokens, token => Assert.All(token, b => Assert.Equal(0, b)));
    }

    private void AssertClosed(TrainingRunDbState state, string? code)
    {
        var finished = Assert.Single(_training.Finished);
        Assert.Equal((RunId, state, code), (finished.RunId, finished.State, finished.ErrorCode));
        Assert.Empty(_training.Completed);
        Assert.Contains((StorageKey, ModelKey), _store.DeletedModelFolders);
        Assert.Contains((nameof(ITrainingRepository.FinishTrainingRunAsync), false), _training.Cancellation);
    }

    private void AssertNotStarted()
    {
        Assert.Empty(_training.Started);
        Assert.Empty(_ml.Calls);
        Assert.Empty(_store.DeletedModelFolders);
    }

    // ===== happy path =====

    [Fact]
    public async Task A_training_reads_the_dataset_records_the_run_runs_the_job_checks_the_files_and_records_the_model()
    {
        FilesAppearWithTheJob();
        var removed = Guid.NewGuid();
        _training.CompleteResult = new CompleteTrainingRecord(DatasetDbStatus.Done, 9, 3, ModelDbState.Champion, [removed]);
        _time.Advance(TimeSpan.FromSeconds(5));
        var progress = new RecordingProgress();

        var result = await _service.TrainAsync(ProjectId, Settings, progress);

        Assert.Equal(TrainingStatus.Done, result.Status);
        Assert.Equal((9L, 3, ModelState.Champion), (result.ModelId, result.Version, result.State));
        Assert.NotNull(result.Report);

        // Order: a consistent read of the dataset, the start, the job, the hashes, the completion.
        var modelKey = ModelKey;
        Assert.Equal(
            [
                "evaluations:GetDatasetStampAsync",
                "repo:ListProjectsAsync",
                "repo:ListDefectTypesAsync",
                "repo:ListImagesAsync",
                "evaluations:GetDatasetStampAsync",
                "training:StartTrainingRunAsync",
                .. ProjectPaths.ModelFiles.Select(name => "hash:" + ProjectPaths.ModelFile(StorageKey, modelKey, name)),
                "training:CompleteTrainingRunAsync",
                "delete-model:" + removed.ToString("N"),
            ],
            _journal);

        // The start carries the stamp of the state that was read and the settings.
        var started = Assert.Single(_training.Started);
        Assert.Equal(new NewTrainingRun(ProjectId, FakeEvaluationRepository.StampOf(1), modelKey, 1, 10) with { DatasetStamp = started.DatasetStamp }, started);
        Assert.Equal(FakeEvaluationRepository.StampOf(1), started.DatasetStamp);
        Assert.NotEqual(Guid.Empty, modelKey);

        // The model: the matrix, the AUROC in ten-thousandths, the hashes as bytes, the report text.
        var completed = Assert.Single(_training.Completed);
        Assert.Equal((RunId, 2, 0, 0, 2), (completed.TrainingRunId, completed.TruePositives, completed.FalseNegatives, completed.FalsePositives, completed.TrueNegatives));
        Assert.Equal(9950, completed.AurocPermyriad);
        var patchcore = TrainingTestReports.FileInfo(ProjectPaths.PatchcoreFile);
        Assert.Equal(Convert.FromHexString(patchcore.Sha256), completed.Patchcore.Sha256);
        Assert.Equal(patchcore.Size, completed.Patchcore.Size);
        Assert.Equal("0.6.0", completed.EngineVersion);
        Assert.NotNull(TrainingReportJson.TryParse(completed.Report));
        Assert.Empty(_training.Finished);

        // The new folder is the model's; only the folder the database removed is deleted.
        Assert.Equal([(StorageKey, removed)], _store.DeletedModelFolders);

        // Neither the start nor the completion can be abandoned half-way.
        Assert.Contains((nameof(ITrainingRepository.StartTrainingRunAsync), false), _training.Cancellation);
        Assert.Contains((nameof(ITrainingRepository.CompleteTrainingRunAsync), false), _training.Cancellation);
        AssertTokensZeroed();

        // Progress: preparing, the run id once recorded, the server, the save.
        Assert.Equal(TrainingStage.Preparing, progress.Reports[0].Stage);
        Assert.Null(progress.Reports[0].TrainingRunId);
        Assert.Contains(progress.Reports, p => p.TrainingRunId == RunId && p.Stage == TrainingStage.StartingServer);
        Assert.Equal(TrainingStage.Saving, progress.Reports[^1].Stage);
    }

    [Fact]
    public async Task The_job_parameters_describe_the_dataset_that_was_read()
    {
        FilesAppearWithTheJob();

        await _service.TrainAsync(ProjectId, new TrainingSettings(1234, 25));

        var parameters = Assert.Single(_ml.JobParameters);
        Assert.Equal(["RunJobAsync:training"], _ml.Calls);
        Assert.Equal(["seed", "max_miss_rate_permille", "folds", "max_epochs", "output_dir", "defect_types", "images"], parameters.EnumerateObject().Select(p => p.Name));
        Assert.Equal(1234, parameters.GetProperty("seed").GetInt32());
        Assert.Equal(25, parameters.GetProperty("max_miss_rate_permille").GetInt32());
        Assert.Equal(TrainingRules.Folds, parameters.GetProperty("folds").GetInt32());
        Assert.Equal(TrainingRules.MaxEpochs, parameters.GetProperty("max_epochs").GetInt32());
        Assert.Equal($"projects/{StorageKey:N}/models/{ModelKey:N}", parameters.GetProperty("output_dir").GetString());

        var types = parameters.GetProperty("defect_types").EnumerateArray().Select(t => (t.GetProperty("class_index").GetInt32(), t.GetProperty("active").GetBoolean()));
        Assert.Equal([(1, true), (2, false)], types);

        var sent = parameters.GetProperty("images").EnumerateArray().ToList();
        Assert.Equal(_images.Select(i => i.ImageId), sent.Select(i => i.GetProperty("id").GetInt64()));
        Assert.Equal(["train", "train", "train", "train", "train", "test", "test", "test", "test"], sent.Select(i => i.GetProperty("split").GetString()));
        Assert.Equal(["ok", "ok", "ok", "defect", "defect", "ok", "ok", "defect", "defect"], sent.Select(i => i.GetProperty("label").GetString()));
        Assert.Equal($"projects/{StorageKey:N}/work/{_images[0].FileKey:N}.png", sent[0].GetProperty("path").GetString());

        // A mask only for a defect picture that has one; a stale key on an OK picture is not sent.
        Assert.Equal($"projects/{StorageKey:N}/masks/{_mask4:N}.png", sent[3].GetProperty("mask_path").GetString());
        Assert.Equal(JsonValueKind.Null, sent[2].GetProperty("mask_path").ValueKind);
        Assert.Equal(JsonValueKind.Null, sent[8].GetProperty("mask_path").ValueKind);

        // Near-duplicate groups as small numbers; the key itself never leaves the application.
        Assert.Equal(sent[0].GetProperty("group").GetInt32(), sent[3].GetProperty("group").GetInt32());
        Assert.NotEqual(sent[0].GetProperty("group").GetInt32(), sent[1].GetProperty("group").GetInt32());
        Assert.DoesNotContain(_images[0].GroupKey.ToString("N"), parameters.GetRawText(), StringComparison.OrdinalIgnoreCase);

        // Nothing the job does not know about.
        Assert.False(sent[0].TryGetProperty("source_width", out _));
        Assert.False(sent[0].TryGetProperty("content", out _));
    }

    [Fact]
    public async Task Job_progress_becomes_the_stages_of_the_page()
    {
        FilesAppearWithTheJob();
        _ml.JobStates.Clear();
        _ml.JobStates.Add(FakeMlClient.Job(MlJobState.Running, 0.1, MlApi.StageReadingImages, kind: MlApi.TrainingJob));
        _ml.JobStates.Add(FakeMlClient.Job(MlJobState.Running, 0.5, MlApi.StageUnetppFolds, kind: MlApi.TrainingJob));
        _ml.JobStates.Add(FakeMlClient.Job(MlJobState.Running, 0.6, "a_stage_not_yet_known", kind: MlApi.TrainingJob));
        _ml.JobStates.Add(FakeMlClient.Job(MlJobState.Running, 0.95, MlApi.StageSaving, kind: MlApi.TrainingJob));
        _ml.JobStates.Add(Succeeded(Report()));
        var progress = new RecordingProgress();

        await _service.TrainAsync(ProjectId, Settings, progress);

        var fromJob = progress.Reports.Where(p => p.Fraction is > 0 and < 1).ToList();
        Assert.Equal(
            [(TrainingStage.ReadingImages, 0.1), (TrainingStage.UnetppFolds, 0.5), (TrainingStage.UnetppFolds, 0.6), (TrainingStage.SavingFiles, 0.95)],
            fromJob.Select(p => (p.Stage, p.Fraction)));
        Assert.All(fromJob, p => Assert.Equal(RunId, p.TrainingRunId));
    }

    // ===== before the run exists =====

    [Theory]
    [InlineData(-1, 10)]
    [InlineData(1, -1)]
    [InlineData(1, 201)]
    public async Task Settings_out_of_range_are_refused_before_anything_is_read(int seed, int missRate)
    {
        var result = await _service.TrainAsync(ProjectId, new TrainingSettings(seed, missRate));

        Assert.Equal(TrainingStatus.InvalidSettings, result.Status);
        Assert.Empty(_journal);
    }

    [Fact]
    public async Task Without_a_signed_in_administrator_nothing_is_called()
    {
        _session.SignOut();

        var result = await _service.TrainAsync(ProjectId, Settings);

        Assert.Equal(TrainingStatus.NotAuthorized, result.Status);
        Assert.Empty(_journal);
    }

    [Fact]
    public async Task A_dataset_that_keeps_changing_while_read_is_not_trained()
    {
        // Every stamp differs from the previous one: three reads, none consistent.
        _evaluations.StampHandler = n => new DatasetStampRecord(DatasetDbStatus.Done, FakeEvaluationRepository.StampOf((byte)n));

        var result = await _service.TrainAsync(ProjectId, Settings);

        Assert.Equal(TrainingStatus.DatasetChanged, result.Status);
        Assert.Equal(DatasetSnapshotReader.MaxReadAttempts * 2, _evaluations.StampRequests);
        AssertNotStarted();
        AssertTokensZeroed();
    }

    [Fact]
    public async Task A_project_with_too_many_images_is_not_trained()
    {
        _datasets.ProjectsResult = new ProjectListRecord(DatasetDbStatus.Done, [TestData.Project(ProjectId, storageKey: StorageKey, images: TrainingRules.MaxImages + 1)]);

        var result = await _service.TrainAsync(ProjectId, Settings);

        Assert.Equal(TrainingStatus.TooManyImages, result.Status);
        AssertNotStarted();
    }

    [Fact]
    public async Task A_project_without_images_is_not_trained()
    {
        _datasets.Images.Clear();
        _datasets.ProjectsResult = new ProjectListRecord(DatasetDbStatus.Done, [TestData.Project(ProjectId, storageKey: StorageKey)]);

        var result = await _service.TrainAsync(ProjectId, Settings);

        Assert.Equal(TrainingStatus.NotEnoughData, result.Status);
        AssertNotStarted();
    }

    [Theory]
    [InlineData((int)DatasetDbStatus.Conflict, TrainingStatus.GateClosed)]
    [InlineData((int)DatasetDbStatus.Unauthorized, TrainingStatus.NotAuthorized)]
    [InlineData((int)DatasetDbStatus.NotFound, TrainingStatus.NotFound)]
    [InlineData((int)DatasetDbStatus.Archived, TrainingStatus.Archived)]
    [InlineData((int)DatasetDbStatus.InvalidInput, TrainingStatus.Failed)]
    public async Task A_start_the_database_refuses_runs_nothing(int refusalCode, TrainingStatus expected)
    {
        var refusal = (DatasetDbStatus)refusalCode;
        _training.StartResult = new StartTrainingRecord(refusal, null, null, null, []);

        var result = await _service.TrainAsync(ProjectId, Settings);

        Assert.Equal(expected, result.Status);
        Assert.Empty(_ml.Calls);
        Assert.Empty(_training.Finished);
        Assert.Empty(_store.DeletedModelFolders);
        AssertTokensZeroed();
    }

    [Fact]
    public async Task Folders_of_runs_the_start_closed_as_abandoned_are_deleted()
    {
        FilesAppearWithTheJob();
        var abandoned = Guid.NewGuid();
        _training.StartResult = _training.StartResult with { AbandonedModelKeys = [abandoned] };

        var result = await _service.TrainAsync(ProjectId, Settings);

        Assert.Equal(TrainingStatus.Done, result.Status);
        Assert.Equal([(StorageKey, abandoned)], _store.DeletedModelFolders);
        Assert.True(_journal.IndexOf("delete-model:" + abandoned.ToString("N")) < _journal.IndexOf("training:CompleteTrainingRunAsync"));
    }

    [Fact]
    public async Task Folders_that_belong_to_no_model_are_deleted_after_the_start_and_the_others_kept()
    {
        FilesAppearWithTheJob();
        var champion = Guid.NewGuid();
        var orphan = Guid.NewGuid();
        var another = Guid.NewGuid();
        _training.ModelsResult = new ModelListRecord(DatasetDbStatus.Done, [Row(state: ModelDbState.Champion, key: champion)]);
        _store.ModelFoldersOnDisk.AddRange([champion, orphan, another]);

        // The folder of the run being started, should it exist already, is not an orphan either.
        _store.FoldersFoundAtListing = () => [ModelKey];

        var result = await _service.TrainAsync(ProjectId, Settings);

        Assert.Equal(TrainingStatus.Done, result.Status);
        Assert.Equal([(StorageKey, orphan), (StorageKey, another)], _store.DeletedModelFolders);
        Assert.Equal([champion, ModelKey], _store.ModelFoldersOnDisk);
        Assert.Contains("training:ListModelsAsync", _journal);
        Assert.True(_journal.IndexOf("training:StartTrainingRunAsync") < _journal.IndexOf("delete-model:" + orphan.ToString("N")));
    }

    [Theory]
    [InlineData((byte)DatasetDbStatus.Unauthorized)]
    [InlineData((byte)DatasetDbStatus.NotFound)]
    public async Task No_folder_is_swept_when_the_models_cannot_be_listed(byte status)
    {
        FilesAppearWithTheJob();
        _training.ModelsResult = new ModelListRecord((DatasetDbStatus)status, []);
        _store.ModelFoldersOnDisk.Add(Guid.NewGuid());

        var result = await _service.TrainAsync(ProjectId, Settings);

        Assert.Equal(TrainingStatus.Done, result.Status);
        Assert.Empty(_store.DeletedModelFolders);
    }

    [Fact]
    public async Task Without_other_folders_on_disk_the_models_are_not_even_listed()
    {
        FilesAppearWithTheJob();
        _store.FoldersFoundAtListing = () => [ModelKey];

        var result = await _service.TrainAsync(ProjectId, Settings);

        Assert.Equal(TrainingStatus.Done, result.Status);
        Assert.Empty(_store.DeletedModelFolders);
        Assert.DoesNotContain("training:ListModelsAsync", _journal);
    }

    [Fact]
    public async Task A_folder_listing_that_fails_does_not_stop_the_training()
    {
        FilesAppearWithTheJob();
        _store.FailFolderListing = true;

        var result = await _service.TrainAsync(ProjectId, Settings);

        Assert.Equal(TrainingStatus.Done, result.Status);
        Assert.Empty(_store.DeletedModelFolders);
    }

    [Fact]
    public async Task Counts_that_differ_from_the_images_read_close_the_run_without_a_job()
    {
        _training.StartResult = _training.StartResult with { Counts = new TrainingSetCounts(3, 2, 2, 3) };

        var result = await _service.TrainAsync(ProjectId, Settings);

        Assert.Equal(TrainingStatus.DatasetChanged, result.Status);
        Assert.Empty(_ml.Calls);
        AssertClosed(TrainingRunDbState.Failed, TrainingErrorCodes.DatasetMismatch);
    }

    // ===== the job ends without a model =====

    [Theory]
    [InlineData(MlApi.ErrorNotEnoughData, MlApi.ErrorNotEnoughData, TrainingStatus.NotEnoughData)]
    [InlineData(MlApi.ErrorDatasetUnreadable, MlApi.ErrorDatasetUnreadable, TrainingStatus.DatasetUnreadable)]
    [InlineData(MlApi.ErrorTorchUnavailable, MlApi.ErrorTorchUnavailable, TrainingStatus.TorchUnavailable)]
    [InlineData(MlApi.ErrorWeightsUnavailable, MlApi.ErrorWeightsUnavailable, TrainingStatus.WeightsUnavailable)]
    [InlineData(MlApi.ErrorOutOfMemory, MlApi.ErrorOutOfMemory, TrainingStatus.OutOfMemory)]
    [InlineData(MlApi.ErrorOutputUnavailable, MlApi.ErrorOutputUnavailable, TrainingStatus.OutputUnavailable)]
    [InlineData(MlApi.ErrorInternal, MlApi.ErrorInternal, TrainingStatus.Failed)]
    [InlineData("free text the server made up", MlApi.ErrorInternal, TrainingStatus.Failed)]
    public async Task A_failed_job_closes_the_run_with_its_code_and_deletes_the_folder(string jobCode, string recorded, TrainingStatus expected)
    {
        _ml.JobStates.Clear();
        _ml.JobStates.Add(Failed(jobCode));

        var result = await _service.TrainAsync(ProjectId, Settings);

        Assert.Equal(expected, result.Status);
        AssertClosed(TrainingRunDbState.Failed, recorded);
        AssertTokensZeroed();
    }

    [Fact]
    public async Task A_job_cancelled_on_the_server_closes_the_run_as_cancelled()
    {
        _ml.JobStates.Clear();
        _ml.JobStates.Add(FakeMlClient.Job(MlJobState.Cancelled, kind: MlApi.TrainingJob));

        var result = await _service.TrainAsync(ProjectId, Settings);

        Assert.Equal(TrainingStatus.Cancelled, result.Status);
        AssertClosed(TrainingRunDbState.Cancelled, null);
    }

    [Fact]
    public async Task Stopping_during_the_job_closes_the_run_as_cancelled_with_calls_that_cannot_be_stopped()
    {
        _ml.JobGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancellation = new CancellationTokenSource();

        var training = _service.TrainAsync(ProjectId, Settings, null, null, cancellation.Token);
        await WaitUntilAsync(() => _ml.Calls.Count > 0);
        await cancellation.CancelAsync();
        var result = await training;

        Assert.Equal(TrainingStatus.Cancelled, result.Status);
        AssertClosed(TrainingRunDbState.Cancelled, null);
        Assert.Contains((nameof(ITrainingRepository.FinishTrainingRunAsync), false), _training.Cancellation);
        AssertTokensZeroed();
    }

    [Fact]
    public async Task Stopping_before_the_start_records_nothing()
    {
        using var cancellation = new CancellationTokenSource();
        _evaluations.OnStamp = n =>
        {
            if (n == 2)
            {
                cancellation.Cancel();
            }
        };

        var result = await _service.TrainAsync(ProjectId, Settings, null, null, cancellation.Token);

        Assert.Equal(TrainingStatus.Cancelled, result.Status);
        AssertNotStarted();
    }

    [Fact]
    public async Task A_server_that_cannot_be_used_closes_the_run_and_the_error_reaches_the_caller()
    {
        _ml.JobFailure = new MlServerException(MlErrorKind.NotInstalled);

        var error = await Assert.ThrowsAsync<MlServerException>(() => _service.TrainAsync(ProjectId, Settings));

        Assert.Equal(MlErrorKind.NotInstalled, error.Kind);
        AssertClosed(TrainingRunDbState.Failed, TrainingErrorCodes.ServerUnavailable);
    }

    // ===== the result is checked =====

    public static TheoryData<string> InvalidResults =>
    [
        "no result",
        "not a report",
        "other seed",
        "other miss rate",
        "other counts",
        "other annotated count",
        "other defect types",
        "more epochs than asked",
    ];

    [Theory]
    [MemberData(nameof(InvalidResults))]
    public async Task A_result_that_is_not_the_job_that_was_asked_for_is_rejected(string change)
    {
        FilesAppearWithTheJob();
        var report = Report();
        MlJob job = change switch
        {
            "no result" => FakeMlClient.Job(MlJobState.Succeeded, 1, kind: MlApi.TrainingJob),
            "not a report" => FakeMlClient.Job(MlJobState.Succeeded, 1, null, new { engine_version = "0.6.0" }, MlApi.TrainingJob),
            "other seed" => Succeeded(Report(seed: 2)),
            "other miss rate" => Succeeded(Report(missRatePermille: 20)),
            "other counts" => Succeeded(TrainingTestReports.Report(4, 2, 2, 2, 2, [1])),
            "other annotated count" => Succeeded(TrainingTestReports.Report(3, 2, 1, 2, 2, [1])),
            "other defect types" => Succeeded(TrainingTestReports.Report(3, 2, 2, 2, 2, [1, 2])),
            _ => Succeeded(TrainingTestReports.Report(3, 2, 2, 2, 2, [1], epochs: TrainingRules.MaxEpochs + 1)),
        };
        _ml.JobStates.Clear();
        _ml.JobStates.Add(job);

        var result = await _service.TrainAsync(ProjectId, Settings);

        Assert.Equal(TrainingStatus.ResultRejected, result.Status);
        AssertClosed(TrainingRunDbState.Failed, TrainingErrorCodes.ResultRejected);
        Assert.DoesNotContain(_journal, j => j.StartsWith("hash:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_file_that_differs_from_its_hash_is_rejected()
    {
        _training.OnCall = call =>
        {
            if (call == nameof(ITrainingRepository.StartTrainingRunAsync))
            {
                WriteModelFiles(_training.Started[^1].ModelKey);
                _store.Files[ProjectPaths.ModelFile(StorageKey, _training.Started[^1].ModelKey, ProjectPaths.UnetppFile)] = "weights of something else"u8.ToArray();
            }
        };

        var result = await _service.TrainAsync(ProjectId, Settings);

        Assert.Equal(TrainingStatus.ResultRejected, result.Status);
        AssertClosed(TrainingRunDbState.Failed, TrainingErrorCodes.ResultRejected);
    }

    [Fact]
    public async Task A_missing_file_is_rejected()
    {
        // The job says it wrote the files, but none is there.
        var result = await _service.TrainAsync(ProjectId, Settings);

        Assert.Equal(TrainingStatus.ResultRejected, result.Status);
        AssertClosed(TrainingRunDbState.Failed, TrainingErrorCodes.ResultRejected);
    }

    // ===== the completion =====

    [Theory]
    [InlineData((int)DatasetDbStatus.Unauthorized, TrainingStatus.NotAuthorized)]
    [InlineData((int)DatasetDbStatus.NotFound, TrainingStatus.NotFound)]
    [InlineData((int)DatasetDbStatus.Archived, TrainingStatus.Archived)]
    [InlineData((int)DatasetDbStatus.Conflict, TrainingStatus.Failed)]
    public async Task A_completion_the_database_refuses_leaves_no_files(int refusalCode, TrainingStatus expected)
    {
        var refusal = (DatasetDbStatus)refusalCode;
        FilesAppearWithTheJob();
        _training.CompleteResult = new CompleteTrainingRecord(refusal, null, null, null, []);

        var result = await _service.TrainAsync(ProjectId, Settings);

        Assert.Equal(expected, result.Status);
        Assert.Single(_training.Completed);
        Assert.Empty(_training.Finished);
        Assert.Equal([(StorageKey, ModelKey)], _store.DeletedModelFolders);
    }

    [Fact]
    public async Task A_completion_refused_as_invalid_closes_the_run_as_rejected()
    {
        FilesAppearWithTheJob();
        _training.CompleteResult = new CompleteTrainingRecord(DatasetDbStatus.InvalidInput, null, null, null, []);

        var result = await _service.TrainAsync(ProjectId, Settings);

        Assert.Equal(TrainingStatus.ResultRejected, result.Status);
        var finished = Assert.Single(_training.Finished);
        Assert.Equal((TrainingRunDbState.Failed, TrainingErrorCodes.ResultRejected), (finished.State, finished.ErrorCode));
        Assert.Equal([(StorageKey, ModelKey)], _store.DeletedModelFolders);
    }

    [Fact]
    public async Task A_completion_whose_outcome_is_unknown_keeps_the_files()
    {
        FilesAppearWithTheJob();
        _training.Exception = new DataAccessException("connection lost", new InvalidOperationException());
        _training.ThrowOnCall = nameof(ITrainingRepository.CompleteTrainingRunAsync);

        await Assert.ThrowsAsync<DataAccessException>(() => _service.TrainAsync(ProjectId, Settings));

        // It may have been recorded before the connection failed: the files may be a model's.
        Assert.Empty(_store.DeletedModelFolders);
        Assert.Empty(_training.Finished);
        AssertTokensZeroed();
    }

    [Fact]
    public async Task Signing_out_during_the_job_records_nothing_more_and_deletes_the_files()
    {
        _training.OnCall = call =>
        {
            if (call == nameof(ITrainingRepository.StartTrainingRunAsync))
            {
                WriteModelFiles(_training.Started[^1].ModelKey);
                _session.SignOut();
            }
        };

        var result = await _service.TrainAsync(ProjectId, Settings);

        Assert.Equal(TrainingStatus.NotAuthorized, result.Status);
        Assert.Empty(_training.Completed);
        Assert.Equal([(StorageKey, ModelKey)], _store.DeletedModelFolders);
    }

    [Fact]
    public async Task Signing_out_before_a_failed_run_is_closed_still_deletes_the_folder()
    {
        _ml.JobStates.Clear();
        _ml.JobStates.Add(Failed(MlApi.ErrorOutOfMemory));
        _training.OnCall = call =>
        {
            if (call == nameof(ITrainingRepository.StartTrainingRunAsync))
            {
                _session.SignOut();
            }
        };

        var result = await _service.TrainAsync(ProjectId, Settings);

        Assert.Equal(TrainingStatus.OutOfMemory, result.Status);
        Assert.Empty(_training.Finished);
        Assert.Equal([(StorageKey, ModelKey)], _store.DeletedModelFolders);
    }

    [Fact]
    public async Task The_token_is_read_again_for_every_call_after_the_screen_was_unlocked()
    {
        FilesAppearWithTheJob();
        var first = _session.CopyToken()!;
        var second = FakeAuthRepository.NewToken();
        var secondCopy = second.ToArray();
        _training.OnCall += call =>
        {
            if (call == nameof(ITrainingRepository.StartTrainingRunAsync))
            {
                // Unlocking the screen signs in again with a new token.
                _session.SignIn(Admin, second);
            }
        };

        var result = await _service.TrainAsync(ProjectId, Settings);

        Assert.Equal(TrainingStatus.Done, result.Status);
        Assert.Equal(first, _training.TokenValues[0]);
        Assert.Equal(secondCopy, _training.TokenValues[^1]);
        AssertTokensZeroed();
    }

    [Fact]
    public async Task A_folder_that_cannot_be_deleted_is_only_logged()
    {
        _ml.JobStates.Clear();
        _ml.JobStates.Add(Failed(MlApi.ErrorOutOfMemory));
        _store.FailFolderDeletes = true;

        var result = await _service.TrainAsync(ProjectId, Settings);

        Assert.Equal(TrainingStatus.OutOfMemory, result.Status);
        Assert.Single(_training.Finished);
        Assert.Contains(_journal, j => j.StartsWith("delete-model:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_run_that_cannot_be_closed_is_only_logged()
    {
        _ml.JobStates.Clear();
        _ml.JobStates.Add(Failed(MlApi.ErrorOutOfMemory));
        _training.Exception = new DataAccessException("connection lost", new InvalidOperationException());
        _training.ThrowOnCall = nameof(ITrainingRepository.FinishTrainingRunAsync);

        var result = await _service.TrainAsync(ProjectId, Settings);

        Assert.Equal(TrainingStatus.OutOfMemory, result.Status);
        Assert.Equal([(StorageKey, ModelKey)], _store.DeletedModelFolders);
    }

    [Fact]
    public async Task The_log_never_holds_a_token()
    {
        var token = Convert.ToHexString(_session.CopyToken()!);
        _ml.JobStates.Clear();
        _ml.JobStates.Add(Failed(MlApi.ErrorOutOfMemory));

        await _service.TrainAsync(ProjectId, Settings);

        Assert.NotEmpty(_logs.Entries);
        Assert.DoesNotContain(token, _logs.AllText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(Convert.ToBase64String(Convert.FromHexString(token)), _logs.AllText, StringComparison.Ordinal);
    }

    // ===== lists, details, champion =====

    private static ModelRow Row(long id = 9, ModelDbState state = ModelDbState.Challenger, int tp = 16, int fn = 0, int fp = 1, int tn = 59, Guid? key = null) =>
        new(id, 3, state, key ?? Guid.NewGuid(), RunId, new DateTime(2026, 5, 1, 10, 0, 0, DateTimeKind.Utc), "Admin.User", fp + tn, tp + fn, tp, fn, fp, tn, 9990, "0.6.0", true);

    [Fact]
    public async Task The_models_carry_metrics_recomputed_from_their_matrix()
    {
        _training.ModelsResult = new ModelListRecord(DatasetDbStatus.Done, [Row(state: ModelDbState.Champion)]);

        var result = await _service.ListModelsAsync(ProjectId);

        Assert.Equal(DatasetStatus.Done, result.Status);
        var model = Assert.Single(result.Models);
        Assert.Equal(ModelState.Champion, model.State);
        Assert.Equal(0.9289, model.Metrics.Accuracy!.Value.Low, 4);
        Assert.Equal(0.9997, model.Metrics.Accuracy.Value.High, 4);
        Assert.Equal(9990, model.AurocPermyriad);
        AssertTokensZeroed();
    }

    [Fact]
    public async Task A_model_whose_numbers_do_not_add_up_is_a_contract_violation()
    {
        _training.ModelsResult = new ModelListRecord(DatasetDbStatus.Done, [Row() with { TestOkCount = 61 }]);

        await Assert.ThrowsAsync<DataAccessException>(() => _service.ListModelsAsync(ProjectId));
    }

    [Fact]
    public async Task The_runs_are_listed_with_their_state()
    {
        _training.RunsResult = new TrainingRunListRecord(
            DatasetDbStatus.Done,
            [new TrainingRunRow(RunId, TrainingRunDbState.Failed, DateTime.UtcNow, DateTime.UtcNow, "Admin.User", EvaluationDbVerdict.Yellow, 2, 1, 10, new TrainingSetCounts(3, 2, 2, 2), 1000, "out_of_memory", null, null)]);

        var result = await _service.ListRunsAsync(ProjectId);

        var run = Assert.Single(result.Runs);
        Assert.Equal((TrainingRunState.Failed, EvaluationVerdict.Yellow, "out_of_memory"), (run.State, run.EvaluationVerdict, run.ErrorCode));
        Assert.Equal((3, 2, 2, 2), (run.TrainOk, run.TrainDefect, run.TestOk, run.TestDefect));
    }

    [Fact]
    public async Task Lists_without_a_session_are_not_authorized()
    {
        _session.SignOut();

        Assert.Equal(DatasetStatus.NotAuthorized, (await _service.ListRunsAsync(ProjectId)).Status);
        Assert.Equal(DatasetStatus.NotAuthorized, (await _service.ListModelsAsync(ProjectId)).Status);
        Assert.Equal(DatasetStatus.NotAuthorized, (await _service.GetModelAsync(9)).Status);
        Assert.Equal(DatasetStatus.NotAuthorized, await _service.SetChampionAsync(ProjectId, 9));
        Assert.Empty(_training.Calls);
    }

    [Fact]
    public async Task A_model_detail_carries_its_stored_report()
    {
        _training.DetailResult = new ModelDetailRecord(DatasetDbStatus.Done, Row(), ProjectId, null, null, null, null, TrainingTestReports.ExampleJson);

        var result = await _service.GetModelAsync(9);

        Assert.Equal(DatasetStatus.Done, result.Status);
        Assert.NotNull(result.Model);
        Assert.NotNull(result.Report);
    }

    [Fact]
    public async Task A_stored_report_that_is_invalid_or_disagrees_with_the_row_is_not_shown()
    {
        _training.DetailResult = new ModelDetailRecord(DatasetDbStatus.Done, Row(), ProjectId, null, null, null, null, "{\"engine_version\":1}");
        var invalid = await _service.GetModelAsync(9);

        _training.DetailResult = new ModelDetailRecord(DatasetDbStatus.Done, Row(tp: 15, fn: 1), ProjectId, null, null, null, null, TrainingTestReports.ExampleJson);
        var disagreeing = await _service.GetModelAsync(9);

        Assert.NotNull(invalid.Model);
        Assert.Null(invalid.Report);
        Assert.NotNull(disagreeing.Model);
        Assert.Null(disagreeing.Report);
    }

    [Fact]
    public async Task Making_a_champion_deletes_the_folders_the_database_removed()
    {
        var removed = Guid.NewGuid();
        _training.ChampionResult = new SetChampionRecord(DatasetDbStatus.Done, [removed]);

        var status = await _service.SetChampionAsync(ProjectId, 9);

        Assert.Equal(DatasetStatus.Done, status);
        Assert.Equal([9L], _training.ChampionRequests);
        Assert.Equal([(StorageKey, removed)], _store.DeletedModelFolders);
        AssertTokensZeroed();
    }

    [Theory]
    [InlineData((int)DatasetDbStatus.Unauthorized, DatasetStatus.NotAuthorized)]
    [InlineData((int)DatasetDbStatus.NotFound, DatasetStatus.NotFound)]
    [InlineData((int)DatasetDbStatus.Archived, DatasetStatus.Archived)]
    public async Task A_champion_the_database_refuses_deletes_nothing(int refusalCode, DatasetStatus expected)
    {
        var refusal = (DatasetDbStatus)refusalCode;
        _training.ChampionResult = new SetChampionRecord(refusal, []);

        var status = await _service.SetChampionAsync(ProjectId, 9);

        Assert.Equal(expected, status);
        Assert.Empty(_store.DeletedModelFolders);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        for (var i = 0; i < 500 && !condition(); i++)
        {
            await Task.Delay(10);
        }

        Assert.True(condition());
    }
}
