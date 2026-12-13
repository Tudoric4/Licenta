using System.Text.Json;
using Licenta.Core.Auth;
using Licenta.Core.Data;
using Licenta.Core.Dataset;
using Licenta.Core.Evaluation;
using Licenta.Core.Inspection;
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
    private readonly InspectionActivity _inspection = new();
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
        _service = new TrainingService(_training, _datasets, _evaluations, _ml, _store, _session, _inspection, _time, _logs.CreateLogger<TrainingService>());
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

    /// <summary>Every lease token array the repository received holds only zeros now.</summary>
    private void AssertLeaseTokensZeroed()
    {
        var leases = _training.StartLeases.Select(l => l.Received).Concat(_training.Heartbeats.Select(h => h.Received)).ToList();
        Assert.NotEmpty(leases);
        Assert.All(leases, lease => Assert.All(lease, b => Assert.Equal(0, b)));
    }

    /// <summary>
    /// Starts a training whose job does not end until the test completes <see cref="FakeMlClient.JobGate"/>
    /// (or the job is cancelled), and returns once the job is running.
    /// </summary>
    private async Task<Task<TrainingRunResult>> StartHeldAsync(Func<CancellationToken, Task<bool>>? renewSession = null, CancellationToken cancellationToken = default)
    {
        FilesAppearWithTheJob();
        _ml.JobGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var training = _service.TrainAsync(ProjectId, Settings, null, renewSession, cancellationToken);
        await WaitUntilAsync(() => _ml.Calls.Count > 0);
        return training;
    }

    /// <summary>Moves the clock by whole renewal intervals, one at a time, and waits for the renewal each one brings.</summary>
    private async Task RenewAsync(int times = 1)
    {
        for (var i = 0; i < times; i++)
        {
            var before = _training.HeartbeatCount;
            _time.Advance(TrainingRules.LeaseRenewInterval);
            await WaitUntilAsync(() => _training.HeartbeatCount == before + 1);
        }
    }

    /// <summary>
    /// For a training that has returned. Its renewal loop was stopped and awaited before that, so
    /// the number of renewals is final; and its timer is gone from the clock, so no renewal can
    /// come later either, however far the clock moves. Nothing here depends on timing.
    /// </summary>
    private void AssertRenewalsEndedAt(int renewals)
    {
        Assert.Equal(0, _time.ActiveTimers);
        var fired = _time.TimersFired;
        _time.Advance(TrainingRules.LeaseRenewInterval * 3);
        Assert.Equal(fired, _time.TimersFired);
        Assert.Equal(renewals, _training.HeartbeatCount);
    }

    /// <summary>
    /// For a closing call that is still on its way. Renewals fall due (that much is certain: the
    /// timer is seen to fire), and none may be sent. When the service is right its renewal loop
    /// is parked at a gate inside the service, which no fake can see, so there is no event to
    /// wait for: the short watch only gives a wrong service the time to send one. It cannot fail
    /// for a right service; it could miss a wrong one only if the thread pool stood still for
    /// the whole watch. What follows the closing call is checked without timing
    /// (<see cref="AssertRenewalsEndedAt"/>).
    /// </summary>
    private async Task AssertNoRenewalIsSentAsync(int intervals)
    {
        for (var i = 0; i < intervals; i++)
        {
            var fired = _time.TimersFired;
            _time.Advance(TrainingRules.LeaseRenewInterval);
            Assert.Equal(fired + 1, _time.TimersFired);
            for (var watch = 0; watch < 8 && _training.HeartbeatCount == 0; watch++)
            {
                await Task.Delay(10);
            }

            Assert.Equal(0, _training.HeartbeatCount);
        }
    }

    private static async Task<T> Soon<T>(Task<T> task) => await task.WaitAsync(TimeSpan.FromSeconds(20));

    private static async Task Soon(Task task) => await task.WaitAsync(TimeSpan.FromSeconds(20));

    /// <summary>The <c>renewSession</c> of a training, answered by the test when it chooses.</summary>
    private sealed class Renewal
    {
        private readonly TaskCompletionSource<bool> _answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _asked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        /// <summary>Completed when the training asked for the first time.</summary>
        public Task Asked => _asked.Task;

        /// <summary>The token the training asked with.</summary>
        public CancellationToken Token { get; private set; }

        /// <summary>Does not look at the token: the answer comes when the test gives it.</summary>
        public Task<bool> AskAsync(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _calls);
            Token = cancellationToken;
            _asked.TrySetResult();
            return _answer.Task;
        }

        public void Answer(bool renewed) => _answer.TrySetResult(renewed);
    }

    /// <summary>A <c>renewSession</c> that waits for a login that never comes, for as long as the training lets it.</summary>
    private static async Task<bool> NobodySignsInAsync(CancellationToken cancellationToken)
    {
        await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        return true;
    }

    /// <summary>The model files appear with the job, and the session changes as the test says at the calls it names.</summary>
    private void FilesAppearAnd(string call, Action then)
    {
        var done = false;
        _training.OnCall = name =>
        {
            if (name == nameof(ITrainingRepository.StartTrainingRunAsync))
            {
                WriteModelFiles(_training.Started[^1].ModelKey);
            }

            if (name == call && !done)
            {
                done = true;
                then();
            }
        };
    }

    private void TheJobFails()
    {
        _ml.JobStates.Clear();
        _ml.JobStates.Add(Failed(MlApi.ErrorOutOfMemory));
    }

    private int Logged(int eventId) => _logs.Entries.Count(e => e.EventId.Id == eventId);

    private static DataAccessException Unreachable() => new("connection lost", new InvalidOperationException());

    private static CompleteTrainingRecord Refused(DatasetDbStatus status) => new(status, null, null, null, []);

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
        Assert.Equal(TrainingTestReports.CurrentEngine, completed.EngineVersion);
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
    public async Task A_training_with_the_automatic_rule_sends_a_null_miss_rate_and_records_it_as_none()
    {
        FilesAppearWithTheJob();
        _ml.JobStates.Clear();
        _ml.JobStates.Add(Succeeded(TrainingTestReports.Report(3, 2, 2, 2, 2, [1], seed: 5, missRatePermille: null)));

        var result = await _service.TrainAsync(ProjectId, new TrainingSettings(5, null));

        Assert.Equal(TrainingStatus.Done, result.Status);

        // The key is always there (the server asks for it); null is the automatic rule.
        var parameters = Assert.Single(_ml.JobParameters);
        Assert.Equal(["seed", "max_miss_rate_permille", "folds", "max_epochs", "output_dir", "defect_types", "images"], parameters.EnumerateObject().Select(p => p.Name));
        Assert.Equal(JsonValueKind.Null, parameters.GetProperty("max_miss_rate_permille").ValueKind);

        Assert.Null(Assert.Single(_training.Started).MaxMissRatePermille);
        var stored = TrainingReportJson.TryParse(Assert.Single(_training.Completed).Report);
        Assert.NotNull(stored);
        Assert.Equal(ThresholdRule.Balanced, stored.Validation.Rule);
        Assert.Equal(ThresholdRule.Balanced, result.Report!.Validation.Rule);
    }

    [Theory]
    [InlineData(null, 10)]
    [InlineData(10, null)]
    [InlineData(10, 20)]
    public async Task A_result_for_another_threshold_rule_than_the_one_asked_for_is_rejected(int? asked, int? reported)
    {
        FilesAppearWithTheJob();
        _ml.JobStates.Clear();
        _ml.JobStates.Add(Succeeded(TrainingTestReports.Report(3, 2, 2, 2, 2, [1], missRatePermille: reported, engineVersion: "0.10.0")));

        var result = await _service.TrainAsync(ProjectId, new TrainingSettings(1, asked));

        Assert.Equal(TrainingStatus.ResultRejected, result.Status);
        Assert.Empty(_training.Completed);
        AssertClosed(TrainingRunDbState.Failed, TrainingErrorCodes.ResultRejected);
    }

    /// <summary>
    /// The forms of the engines before 0.10.0 are still read for reports stored long ago, but a
    /// result that has just come from the server must name its threshold rule.
    /// </summary>
    [Theory]
    [InlineData("0.6.0")]
    [InlineData("0.8.0")]
    [InlineData("0.9.0")]
    [InlineData("0.9.9+cu132")]
    public async Task A_new_result_in_the_form_of_an_older_engine_is_rejected(string engineVersion)
    {
        FilesAppearWithTheJob();
        var report = TrainingTestReports.Report(3, 2, 2, 2, 2, [1], engineVersion: engineVersion);
        if (TrainingReportJson.CarriesTradeoff(engineVersion))
        {
            // The table 0.9.0 sent, with the row of the run's own rate.
            report = report with { Validation = report.Validation with { Tradeoff = [new ValidationTradeoffRow(10, 0.42, 0, 0)] } };
        }

        // In every other way it is the job that was asked for, and a report that is read when stored.
        var text = TrainingReportJson.Serialize(report);
        Assert.NotNull(TrainingReportJson.TryParse(text));
        Assert.DoesNotContain("threshold_rule", text, StringComparison.Ordinal);
        _ml.JobStates.Clear();
        _ml.JobStates.Add(Succeeded(report));

        var result = await _service.TrainAsync(ProjectId, Settings);

        Assert.Equal(TrainingStatus.ResultRejected, result.Status);
        Assert.Empty(_training.Completed);
        AssertClosed(TrainingRunDbState.Failed, TrainingErrorCodes.ResultRejected);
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
    [InlineData((int)DatasetDbStatus.InUse, TrainingStatus.AlreadyRunning)]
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
        AssertLeaseTokensZeroed();
    }

    [Fact]
    public async Task While_an_inspection_runs_a_training_is_refused_before_anything_is_written()
    {
        using (_inspection.Enter())
        {
            var refused = await _service.TrainAsync(ProjectId, Settings);

            Assert.Equal(TrainingStatus.InspectionRunning, refused.Status);
            Assert.Null(refused.ModelId);
            AssertNotStarted();
            Assert.Empty(_training.Finished);
            Assert.DoesNotContain(_journal, entry => entry.Contains(nameof(ITrainingRepository.StartTrainingRunAsync), StringComparison.Ordinal));
        }

        // The inspection ended: the same request is started.
        var result = await _service.TrainAsync(ProjectId, Settings);

        Assert.NotEqual(TrainingStatus.InspectionRunning, result.Status);
        Assert.Single(_training.Started);
    }

    [Fact]
    public async Task A_project_that_is_being_trained_elsewhere_is_not_started_and_nothing_of_it_is_touched()
    {
        _training.StartResult = new StartTrainingRecord(DatasetDbStatus.InUse, null, null, null, []);
        _store.ModelFoldersOnDisk.Add(Guid.NewGuid());
        var renewal = new Renewal();

        var result = await _service.TrainAsync(ProjectId, Settings, null, renewal.AskAsync);

        Assert.Equal(TrainingStatus.AlreadyRunning, result.Status);
        Assert.Null(result.ModelId);
        Assert.Equal(0, renewal.Calls);

        // No job, nothing closed, and above all no folder swept: the other training owns one of them.
        Assert.Empty(_ml.Calls);
        Assert.Empty(_training.Finished);
        Assert.Empty(_training.Completed);
        Assert.Empty(_store.DeletedModelFolders);
        Assert.DoesNotContain("training:ListModelsAsync", _journal);

        // No lease is renewed for a run that does not exist: not even a timer was made for it.
        Assert.Equal(0, _time.TimersCreated);
        Assert.Equal(0, _training.HeartbeatCount);

        // Logged like the other reasons a training did not start.
        Assert.Contains(_logs.Entries, e => e.EventId.Id == 5043 && e.Text.Contains("another running application", StringComparison.Ordinal));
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
    [InlineData((int)DatasetDbStatus.Conflict, TrainingStatus.Superseded)]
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

        // Not a failure of reaching the database (an answer that breaks the contract, an error
        // of the procedure): sending the same call again would only fail again.
        Assert.Single(_training.Completed);
        Assert.Equal((0, 1), (Logged(5061), Logged(5048)));
    }

    // ===== a database that cannot be reached when the result arrives =====

    private static DataAccessException Transient() => new("connection lost", new TimeoutException(), isTransient: true);

    /// <summary>The clock at each registration call, in order.</summary>
    private List<DateTimeOffset> CompletionTimes()
    {
        var times = new List<DateTimeOffset>();
        _training.OnCall += call =>
        {
            if (call == nameof(ITrainingRepository.CompleteTrainingRunAsync))
            {
                lock (times)
                {
                    times.Add(_time.GetUtcNow());
                }
            }
        };
        return times;
    }

    /// <summary>
    /// Moves the clock a second at a time until <paramref name="done"/>. A wait of the service
    /// ends only when the clock passes it, so however the steps fall, nothing is sent early.
    /// </summary>
    private async Task AdvanceUntilAsync(Func<bool> done)
    {
        for (var i = 0; i < 5_000 && !done(); i++)
        {
            _time.Advance(TimeSpan.FromSeconds(1));
            await Task.Delay(2);
        }

        Assert.True(done());
    }

    private int CompletionCalls => _training.Calls.Count(c => c == nameof(ITrainingRepository.CompleteTrainingRunAsync));

    [Fact]
    public void The_registration_is_repeated_ten_times_over_about_three_minutes()
    {
        Assert.Equal(10, TrainingRules.RecordRetryDelays.Count);
        Assert.All(TrainingRules.RecordRetryDelays, delay => Assert.InRange(delay, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(30)));
        Assert.Equal(TimeSpan.FromSeconds(181), TimeSpan.FromTicks(TrainingRules.RecordRetryDelays.Sum(d => d.Ticks)));
    }

    [Fact]
    public async Task A_registration_that_could_not_reach_the_database_is_sent_again_after_a_wait_and_the_model_is_recorded()
    {
        FilesAppearWithTheJob();
        var times = CompletionTimes();
        _training.CompleteFailures.Enqueue(Transient());
        _training.CompleteFailures.Enqueue(Transient());
        _training.CompleteResult = new CompleteTrainingRecord(DatasetDbStatus.Done, 9, 3, ModelDbState.Challenger, []);

        var training = _service.TrainAsync(ProjectId, Settings);

        // Nothing is sent again before the wait has passed, however long the test takes to get here.
        await WaitUntilAsync(() => Logged(5061) == 1);
        Assert.Equal(1, CompletionCalls);
        Assert.False(training.IsCompleted);
        Assert.Empty(_store.DeletedModelFolders);

        await AdvanceUntilAsync(() => training.IsCompleted);
        var result = await training;

        Assert.Equal(TrainingStatus.Done, result.Status);
        Assert.Equal((9L, 3, ModelState.Challenger), (result.ModelId, result.Version, result.State));

        // The same result three times: the database recognises it whichever of them it applied.
        Assert.Equal(3, _training.Completed.Count);
        Assert.All(_training.Completed, c => Assert.Equal(_training.Completed[0] with { DurationMs = c.DurationMs }, c));
        Assert.True(times[1] - times[0] >= TrainingRules.RecordRetryDelays[0]);
        Assert.True(times[2] - times[1] >= TrainingRules.RecordRetryDelays[1]);

        // The files are the model's: nothing was deleted and no run was closed as failed.
        Assert.Empty(_store.DeletedModelFolders);
        Assert.Empty(_training.Finished);
        Assert.Equal((2, 1, 0), (Logged(5061), Logged(5062), Logged(5048)));
        Assert.All(_training.Cancellation.Where(c => c.Call == nameof(ITrainingRepository.CompleteTrainingRunAsync)), c => Assert.False(c.Cancellable));
        AssertTokensZeroed();
        AssertLeaseTokensZeroed();
    }

    [Fact]
    public async Task A_database_that_stays_unreachable_ends_the_training_with_the_outcome_unknown_and_the_files_kept()
    {
        FilesAppearWithTheJob();
        var times = CompletionTimes();
        for (var i = 0; i < 50; i++)
        {
            _training.CompleteFailures.Enqueue(Transient());
        }

        var training = _service.TrainAsync(ProjectId, Settings);
        await AdvanceUntilAsync(() => training.IsCompleted);

        await Assert.ThrowsAsync<DataAccessException>(() => training);

        // The first call and one more after each wait, and then no more.
        Assert.Equal(1 + TrainingRules.RecordRetryDelays.Count, _training.Completed.Count);
        for (var i = 0; i < TrainingRules.RecordRetryDelays.Count; i++)
        {
            Assert.True(times[i + 1] - times[i] >= TrainingRules.RecordRetryDelays[i]);
        }

        Assert.Empty(_store.DeletedModelFolders);
        Assert.Empty(_training.Finished);
        Assert.Equal((TrainingRules.RecordRetryDelays.Count, 0, 1), (Logged(5061), Logged(5062), Logged(5048)));
        Assert.Equal(0, _time.ActiveTimers);
        AssertTokensZeroed();
    }

    [Fact]
    public async Task Stopping_the_training_ends_the_wait_to_register_again_with_the_outcome_unknown_and_the_files_kept()
    {
        FilesAppearWithTheJob();
        _training.CompleteFailures.Enqueue(Transient());
        using var stop = new CancellationTokenSource();

        var training = _service.TrainAsync(ProjectId, Settings, null, null, stop.Token);
        await WaitUntilAsync(() => Logged(5061) == 1);
        await stop.CancelAsync();

        // Not "cancelled": the first call may have recorded the model.
        await Assert.ThrowsAsync<DataAccessException>(() => Soon(training));

        Assert.Single(_training.Completed);
        Assert.Empty(_store.DeletedModelFolders);
        Assert.Empty(_training.Finished);
        Assert.Equal((1, 0, 1), (Logged(5061), Logged(5062), Logged(5048)));
        Assert.Equal(0, _time.ActiveTimers);
    }

    [Fact]
    public async Task A_failure_that_is_not_one_of_reaching_the_database_ends_the_repeating()
    {
        FilesAppearWithTheJob();
        _training.CompleteFailures.Enqueue(Transient());
        _training.CompleteFailures.Enqueue(Unreachable());

        var training = _service.TrainAsync(ProjectId, Settings);
        await AdvanceUntilAsync(() => training.IsCompleted);

        await Assert.ThrowsAsync<DataAccessException>(() => training);
        Assert.Equal(2, _training.Completed.Count);
        Assert.Empty(_store.DeletedModelFolders);
        Assert.Equal((1, 0, 1), (Logged(5061), Logged(5062), Logged(5048)));
    }

    [Theory]
    [InlineData((int)DatasetDbStatus.Conflict, TrainingStatus.Superseded)]
    [InlineData((int)DatasetDbStatus.NotFound, TrainingStatus.NotFound)]
    [InlineData((int)DatasetDbStatus.Archived, TrainingStatus.Archived)]
    public async Task A_refusal_of_the_repeated_registration_is_final_and_the_files_are_deleted(int refusalCode, TrainingStatus expected)
    {
        // A repeated call is answered "done" when the first one was applied; any of these says it
        // was not, and that it never will be.
        FilesAppearWithTheJob();
        _training.CompleteFailures.Enqueue(Transient());
        _training.CompleteResult = Refused((DatasetDbStatus)refusalCode);

        var training = _service.TrainAsync(ProjectId, Settings);
        await AdvanceUntilAsync(() => training.IsCompleted);
        var result = await training;

        Assert.Equal(expected, result.Status);
        Assert.Equal(2, _training.Completed.Count);
        Assert.Equal([(StorageKey, ModelKey)], _store.DeletedModelFolders);
        Assert.Equal((1, 1, 0), (Logged(5061), Logged(5062), Logged(5048)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Without_a_session_to_repeat_the_registration_with_the_outcome_stays_unknown_and_the_files_are_kept(bool sessionRefused)
    {
        FilesAppearWithTheJob();
        _training.CompleteFailures.Enqueue(Transient());
        if (sessionRefused)
        {
            _training.CompleteResult = Refused(DatasetDbStatus.Unauthorized);
        }
        else
        {
            _training.OnCall += call =>
            {
                if (call == nameof(ITrainingRepository.CompleteTrainingRunAsync))
                {
                    _session.SignOut();
                }
            };
        }

        var training = _service.TrainAsync(ProjectId, Settings);
        await AdvanceUntilAsync(() => training.IsCompleted);

        // The first call may have recorded the model, and nothing can be asked any more.
        await Assert.ThrowsAsync<DataAccessException>(() => training);
        Assert.Equal(sessionRefused ? 2 : 1, _training.Completed.Count);
        Assert.Empty(_store.DeletedModelFolders);
        Assert.Empty(_training.Finished);
        Assert.Equal((1, 0, 1), (Logged(5061), Logged(5062), Logged(5048)));
    }

    /// <summary>
    /// The service is waiting to send the registration again after its <paramref name="attempt"/>-th
    /// failure: the wait exists on the clock (the lease timer and this one), so moving the clock ends it.
    /// </summary>
    private Task WaitingToRegisterAgainAsync(int attempt) =>
        WaitUntilAsync(() => Logged(5061) == attempt && _time.TimersCreated == 1 + attempt && _time.ActiveTimers == 2);

    [Fact]
    public async Task The_lease_is_renewed_between_the_attempts_to_register()
    {
        FilesAppearWithTheJob();
        for (var i = 0; i < 3; i++)
        {
            _training.CompleteFailures.Enqueue(Transient());
        }

        var training = _service.TrainAsync(ProjectId, Settings);
        await WaitingToRegisterAgainAsync(1);

        // Each interval brings a renewal, and ends the wait of an attempt that fails again.
        await RenewAsync();
        await WaitingToRegisterAgainAsync(2);
        await RenewAsync();
        await WaitingToRegisterAgainAsync(3);
        Assert.False(training.IsCompleted);

        await AdvanceUntilAsync(() => training.IsCompleted);
        var result = await training;

        // The run stayed this application's for all that time: the fourth call recorded the model.
        Assert.Equal(TrainingStatus.Done, result.Status);
        Assert.Equal(4, _training.Completed.Count);
        Assert.Equal((0, 0), (Logged(5054), Logged(5056)));
        AssertRenewalsEndedAt(2);
    }

    [Fact]
    public async Task A_renewal_refused_after_a_registration_without_an_answer_is_not_taken_for_a_lost_lease()
    {
        // The call that got no answer may have recorded the model and closed the run; the
        // database then refuses the renewal of a run that is no longer running. That must not
        // stop the repeating: the repeated call is what tells the two cases apart.
        FilesAppearWithTheJob();
        for (var i = 0; i < 5; i++)
        {
            _training.CompleteFailures.Enqueue(Transient());
        }

        var training = _service.TrainAsync(ProjectId, Settings);
        await WaitingToRegisterAgainAsync(1);

        _training.HeartbeatResult = DatasetDbStatus.Conflict;
        await RenewAsync();
        await WaitingToRegisterAgainAsync(2);
        Assert.False(training.IsCompleted);

        // Waits of 2, 4, 8 and 16 seconds follow: two more renewals would have fallen due.
        await AdvanceUntilAsync(() => training.IsCompleted);
        var result = await training;

        Assert.Equal(TrainingStatus.Done, result.Status);
        Assert.Equal(6, _training.Completed.Count);

        // One renewal was refused, and with it the renewing ended; nothing was called lost, and
        // the job token was left alone (the waits went on to their end).
        Assert.Equal(0, Logged(5056));
        Assert.Empty(_store.DeletedModelFolders);
        AssertRenewalsEndedAt(1);
    }

    [Theory]
    [InlineData(-2, 11, true)]
    [InlineData(1205, 13, true)]
    [InlineData(1222, 16, true)]
    [InlineData(4060, 11, true)]
    [InlineData(921, 14, true)]
    [InlineData(6005, 14, true)]
    [InlineData(18401, 14, true)]
    [InlineData(233, 20, true)]
    [InlineData(64, 20, true)]
    [InlineData(701, 19, true)]
    [InlineData(50000, 16, false)]
    [InlineData(2627, 14, false)]
    [InlineData(547, 16, false)]
    [InlineData(8152, 16, false)]
    [InlineData(229, 14, false)]
    public void Only_failures_of_reaching_the_database_are_worth_repeating(int number, int severity, bool expected) =>
        Assert.Equal(expected, SqlAuthRepository.IsTransientSqlError(number, (byte)severity));

    [Fact]
    public void A_broken_contract_is_never_worth_repeating_and_a_lost_connection_is()
    {
        Assert.False(SqlAuthRepository.IsTransientFailure(new InvalidCastException()));
        Assert.False(SqlAuthRepository.IsTransientFailure(new InvalidDataException()));
        Assert.True(SqlAuthRepository.IsTransientFailure(new InvalidOperationException("The connection is closed.")));
        Assert.True(SqlAuthRepository.IsTransientFailure(new TimeoutException()));
        Assert.True(SqlAuthRepository.IsTransientFailure(new IOException()));

        Assert.False(new DataAccessException("x", new InvalidOperationException()).IsTransient);
        Assert.True(new DataAccessException("x", new InvalidOperationException(), isTransient: true).IsTransient);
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

    // ===== the lease: one training per project, for as long as it takes =====

    [Fact]
    public async Task The_lease_token_is_32_random_bytes_sent_with_the_start_and_every_renewal_and_wiped_at_the_end()
    {
        var training = await StartHeldAsync();
        await RenewAsync(2);
        _ml.JobGate!.SetResult();
        var result = await Soon(training);

        Assert.Equal(TrainingStatus.Done, result.Status);
        var start = Assert.Single(_training.StartLeases);
        Assert.Equal(32, start.Value.Length);
        Assert.Equal(TrainingRules.LeaseTokenLength, start.Value.Length);
        Assert.True(start.Value.Distinct().Count() > 8);

        var renewals = _training.Heartbeats;
        Assert.Equal(2, renewals.Count);
        Assert.All(renewals, renewal =>
        {
            Assert.Equal(RunId, renewal.RunId);
            Assert.Equal(start.Value, renewal.Value);

            // A renewal on its way is given up when the training ends.
            Assert.True(renewal.Cancellable);
        });
        AssertLeaseTokensZeroed();
        AssertTokensZeroed();
    }

    [Fact]
    public async Task Each_training_has_a_lease_token_of_its_own()
    {
        FilesAppearWithTheJob();

        await _service.TrainAsync(ProjectId, Settings);
        await _service.TrainAsync(ProjectId, Settings);

        Assert.Equal(2, _training.StartLeases.Count);
        Assert.NotEqual(_training.StartLeases[0].Value, _training.StartLeases[1].Value);
        AssertLeaseTokensZeroed();
    }

    [Theory]
    [InlineData("start fails")]
    [InlineData("job fails")]
    [InlineData("server unusable")]
    [InlineData("completion unknown")]
    public async Task The_lease_token_is_wiped_however_the_training_ends(string ending)
    {
        FilesAppearWithTheJob();
        switch (ending)
        {
            case "start fails":
                _training.Exception = Unreachable();
                _training.ThrowOnCall = nameof(ITrainingRepository.StartTrainingRunAsync);
                break;
            case "job fails":
                TheJobFails();
                break;
            case "server unusable":
                _ml.JobFailure = new MlServerException(MlErrorKind.NotInstalled);
                break;
            default:
                _training.Exception = Unreachable();
                _training.ThrowOnCall = nameof(ITrainingRepository.CompleteTrainingRunAsync);
                break;
        }

        await Record.ExceptionAsync(() => _service.TrainAsync(ProjectId, Settings));

        Assert.Single(_training.StartLeases);
        AssertLeaseTokensZeroed();
    }

    [Fact]
    public async Task The_lease_is_renewed_every_interval_while_the_job_runs_and_never_after_the_training_ended()
    {
        var training = await StartHeldAsync();

        // The database (migration 006) calls a run abandoned 60 seconds after its last renewal:
        // three renewals in a row may be lost before another start can take the project.
        Assert.True(TrainingRules.LeaseRenewInterval * 4 <= TimeSpan.FromSeconds(60));

        // Not before a whole interval has passed since the start: the one timer of the lease
        // has not fired, so there is nothing a renewal could come from.
        Assert.Equal(1, _time.TimersCreated);
        _time.Advance(TrainingRules.LeaseRenewInterval - TimeSpan.FromSeconds(1));
        Assert.Equal(0, _time.TimersFired);
        Assert.Equal(0, _training.HeartbeatCount);

        _time.Advance(TimeSpan.FromSeconds(1));
        await WaitUntilAsync(() => _training.HeartbeatCount == 1);

        // Then one at every interval, for as long as the job takes: nothing ends it but the job.
        await RenewAsync(40);
        Assert.Equal(41, _training.HeartbeatCount);
        Assert.False(training.IsCompleted);

        _ml.JobGate!.SetResult();
        var result = await Soon(training);

        Assert.Equal(TrainingStatus.Done, result.Status);
        AssertRenewalsEndedAt(41);
    }

    /// <summary>
    /// The page starts the training on the UI thread, which may be busy for longer than the
    /// lease lasts; a renewal that waited for it would lose the run.
    /// </summary>
    [Fact]
    public void Renewals_do_not_need_the_thread_that_started_the_training() => DispatcherLikeContext.Run(async () =>
    {
        FilesAppearWithTheJob();
        _ml.JobGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var training = _service.TrainAsync(ProjectId, Settings);
        await WaitUntilAsync(() => _ml.Calls.Count > 0);

        // Nothing is run on this thread while it spins here, and the renewal still arrives.
        _time.Advance(TrainingRules.LeaseRenewInterval);
        Assert.True(SpinWait.SpinUntil(() => _training.HeartbeatCount == 1, TimeSpan.FromSeconds(10)));

        _ml.JobGate.SetResult();
        Assert.Equal(TrainingStatus.Done, (await training).Status);
    });

    [Theory]
    [InlineData("database unreachable")]
    [InlineData("unexpected status")]
    [InlineData("unexpected error")]
    public async Task A_renewal_that_fails_does_not_stop_the_training_and_is_logged_once_per_streak(string failure)
    {
        Func<DatasetDbStatus> failing = failure switch
        {
            "database unreachable" => () => throw Unreachable(),
            "unexpected status" => () => DatasetDbStatus.NotFound,
            _ => () => throw new NotSupportedException("Not there yet."),
        };
        for (var i = 0; i < 3; i++)
        {
            _training.HeartbeatScript.Enqueue(failing);
        }

        var training = await StartHeldAsync();

        // Three failures in a row: one entry.
        await RenewAsync(3);
        await WaitUntilAsync(() => Logged(5054) == 1);
        Assert.Equal(0, Logged(5055));

        // Working again: one entry, however many renewals follow.
        await RenewAsync(2);
        await WaitUntilAsync(() => Logged(5055) == 1);

        // A new streak is logged again.
        _training.HeartbeatScript.Enqueue(failing);
        await RenewAsync();
        await WaitUntilAsync(() => Logged(5054) == 2);

        _ml.JobGate!.SetResult();
        var result = await Soon(training);

        Assert.Equal(TrainingStatus.Done, result.Status);
        Assert.Equal(6, _training.HeartbeatCount);
        Assert.Equal((2, 1, 0), (Logged(5054), Logged(5055), Logged(5056)));
        Assert.Empty(_store.DeletedModelFolders);
        Assert.Empty(_training.Finished);
    }

    [Fact]
    public async Task A_lease_the_database_no_longer_knows_stops_the_job_and_the_training_ends_as_superseded()
    {
        // What the database answers to everything about a run that another start closed.
        _training.FinishResult = DatasetDbStatus.Conflict;
        var training = await StartHeldAsync();
        await RenewAsync();

        _training.HeartbeatResult = DatasetDbStatus.Conflict;
        _time.Advance(TrainingRules.LeaseRenewInterval);

        // Nobody completed the job: it was stopped.
        var result = await Soon(training);

        Assert.Equal(TrainingStatus.Superseded, result.Status);
        Assert.Null(result.ModelId);
        Assert.Empty(_training.Completed);
        Assert.Equal(TrainingRunDbState.Cancelled, Assert.Single(_training.Finished).State);
        Assert.Equal([(StorageKey, ModelKey)], _store.DeletedModelFolders);

        // Said once, as what it is; the refusal of the closing is what was expected, not a run left open.
        Assert.Equal(1, Logged(5056));
        Assert.Equal(0, Logged(5046));
        Assert.Contains(_logs.Entries, e => e.EventId.Id == 5042 && e.Text.Contains("superseded", StringComparison.Ordinal));

        // The run is not this application's: nothing is renewed any more.
        AssertRenewalsEndedAt(2);
        AssertTokensZeroed();
        AssertLeaseTokensZeroed();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_renewal_never_overlaps_the_call_that_closes_the_run_and_none_is_sent_after_it(bool modelRecorded)
    {
        FilesAppearWithTheJob();
        if (!modelRecorded)
        {
            TheJobFails();
        }

        var closing = modelRecorded ? nameof(ITrainingRepository.CompleteTrainingRunAsync) : nameof(ITrainingRepository.FinishTrainingRunAsync);
        _training.HeldCall = closing;

        // What the database answers to a renewal for a run that is no longer running: were one
        // sent after the closing, the run would be taken for another start's.
        _training.HeartbeatResult = DatasetDbStatus.Conflict;

        var training = _service.TrainAsync(ProjectId, Settings);
        await WaitUntilAsync(() => _training.Calls.Contains(closing));

        // Renewals fall due while the call is on its way: they wait for it.
        await AssertNoRenewalIsSentAsync(2);
        Assert.False(training.IsCompleted);

        _training.HeldCallGate.SetResult();
        var result = await Soon(training);

        // And the one that waited is not sent afterwards either: the run is closed.
        Assert.Equal(modelRecorded ? TrainingStatus.Done : TrainingStatus.OutOfMemory, result.Status);
        AssertRenewalsEndedAt(0);
        Assert.Equal(0, Logged(5056));
    }

    [Fact]
    public async Task The_lease_is_still_renewed_between_a_result_refused_as_invalid_and_the_closing_of_its_run()
    {
        FilesAppearWithTheJob();
        _training.CompleteResult = Refused(DatasetDbStatus.InvalidInput);
        _training.FinishScript.Enqueue(DatasetDbStatus.Unauthorized);
        var renewal = new Renewal();
        var training = _service.TrainAsync(ProjectId, Settings, null, renewal.AskAsync);
        await Soon(renewal.Asked);

        // The run is still running in the database, and still this application's to close.
        await RenewAsync(2);

        _session.SignIn(Admin, FakeAuthRepository.NewToken());
        renewal.Answer(true);
        var result = await Soon(training);

        Assert.Equal(TrainingStatus.ResultRejected, result.Status);
        Assert.Equal(2, _training.Finished.Count);
        Assert.Equal([(StorageKey, ModelKey)], _store.DeletedModelFolders);
        AssertRenewalsEndedAt(2);
    }

    [Fact]
    public async Task What_fails_while_the_job_of_a_lost_run_is_being_stopped_never_takes_the_place_of_the_result()
    {
        FilesAppearWithTheJob();
        _training.CompleteScript.Enqueue(Refused(DatasetDbStatus.Unauthorized));
        _training.HeartbeatResult = DatasetDbStatus.Conflict;
        var renewal = new Renewal();
        CancellationTokenRegistration registration = default;
        var training = _service.TrainAsync(ProjectId, Settings, null, token =>
        {
            // The token of the job: whatever must stop with the job registers on it, and one of them fails.
            registration = token.Register(() => throw new InvalidOperationException("A callback of the job token failed."));
            return renewal.AskAsync(token);
        });
        await Soon(renewal.Asked);

        // The lease is lost: the job token is cancelled, and the cancellation itself throws.
        _time.Advance(TrainingRules.LeaseRenewInterval);
        await WaitUntilAsync(() => Logged(5060) == 1);
        Assert.True(renewal.Token.IsCancellationRequested);
        renewal.Answer(false);

        // Nothing escapes, and the training still says how it ended.
        var result = await Soon(training);
        await registration.DisposeAsync();

        Assert.Equal(TrainingStatus.Superseded, result.Status);
        Assert.Equal(1, Logged(5056));
        Assert.Contains(_logs.Entries, e => e.EventId.Id == 5060 && e.Text.Contains("stopping the job", StringComparison.Ordinal));
        Assert.Equal([(StorageKey, ModelKey)], _store.DeletedModelFolders);
        AssertRenewalsEndedAt(1);
        AssertLeaseTokensZeroed();
    }

    // ===== a session that ended under the training =====

    [Fact]
    public async Task Nothing_of_a_refused_result_is_deleted_or_closed_for_as_long_as_the_answer_about_the_session_is_awaited()
    {
        FilesAppearWithTheJob();
        _training.CompleteResult = Refused(DatasetDbStatus.Unauthorized);
        var renewal = new Renewal();
        var training = _service.TrainAsync(ProjectId, Settings, null, renewal.AskAsync);
        await Soon(renewal.Asked);

        // The window may need a long time to know what became of the session (a database that
        // cannot be reached, a user who is away). Until it answers, nothing is decided.
        await RenewAsync(60);

        Assert.False(training.IsCompleted);
        Assert.Empty(_store.DeletedModelFolders);
        Assert.All(ProjectPaths.ModelFiles, name => Assert.Contains(ProjectPaths.ModelFile(StorageKey, ModelKey, name), _store.Files.Keys));
        Assert.Single(_training.Completed);
        Assert.Empty(_training.Finished);
        Assert.Equal(1, renewal.Calls);
        Assert.Equal(0, Logged(5046));

        // Only the answer decides.
        renewal.Answer(false);
        var result = await Soon(training);

        Assert.Equal(TrainingStatus.NotAuthorized, result.Status);
        Assert.Equal([(StorageKey, ModelKey)], _store.DeletedModelFolders);
        AssertRenewalsEndedAt(60);
    }

    [Fact]
    public async Task A_result_refused_for_its_session_waits_for_a_new_login_and_is_recorded_with_the_new_session()
    {
        var fresh = FakeAuthRepository.NewToken();
        var freshCopy = fresh.ToArray();
        _training.CompleteScript.Enqueue(Refused(DatasetDbStatus.Unauthorized));
        var renewal = new Renewal();
        var training = await StartHeldAsync(renewal.AskAsync);
        _ml.JobGate!.SetResult();
        await Soon(renewal.Asked);

        // While the user is waited for: the files stay, the run stays open and its lease is renewed.
        await RenewAsync(2);
        Assert.False(training.IsCompleted);
        Assert.Single(_training.Completed);
        Assert.Empty(_training.Finished);
        Assert.Empty(_store.DeletedModelFolders);
        Assert.True(renewal.Token.CanBeCanceled);
        Assert.Equal((1, 0), (Logged(5057), Logged(5058)));

        // The user types the password: the window is unlocked with a new session.
        _session.SignIn(Admin, fresh);
        renewal.Answer(true);
        var result = await Soon(training);

        Assert.Equal(TrainingStatus.Done, result.Status);
        Assert.Equal((9L, 3, ModelState.Challenger), (result.ModelId, result.Version, result.State));
        Assert.Equal(1, renewal.Calls);
        Assert.Equal(2, _training.Completed.Count);
        Assert.Equal(freshCopy, _training.TokenValues[^1]);
        Assert.Empty(_training.Finished);
        Assert.Empty(_store.DeletedModelFolders);
        Assert.Equal(1, Logged(5058));

        // The wait is part of how long the run lasted.
        Assert.True(_training.Completed[1].DurationMs >= _training.Completed[0].DurationMs + 30_000);

        // Recorded: nothing is renewed any more.
        AssertRenewalsEndedAt(2);
        AssertTokensZeroed();
        AssertLeaseTokensZeroed();
    }

    [Fact]
    public async Task A_result_is_recorded_after_a_new_login_even_when_no_session_was_left_at_all()
    {
        var fresh = FakeAuthRepository.NewToken();
        var freshCopy = fresh.ToArray();

        // The session ends under the job, and the application finds out and drops it.
        FilesAppearAnd(nameof(ITrainingRepository.StartTrainingRunAsync), () => _session.SignOut());
        var asked = 0;

        var result = await _service.TrainAsync(ProjectId, Settings, null, _ =>
        {
            asked++;
            _session.SignIn(Admin, fresh);
            return Task.FromResult(true);
        });

        Assert.Equal(TrainingStatus.Done, result.Status);
        Assert.Equal(1, asked);
        Assert.Single(_training.Completed);
        Assert.Equal(freshCopy, _training.TokenValues[^1]);
        Assert.Empty(_store.DeletedModelFolders);
        AssertTokensZeroed();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Without_a_new_login_the_refusal_of_the_result_stands_and_the_files_are_deleted(bool sessionRefused)
    {
        if (sessionRefused)
        {
            FilesAppearWithTheJob();
            _training.CompleteResult = Refused(DatasetDbStatus.Unauthorized);
        }
        else
        {
            FilesAppearAnd(nameof(ITrainingRepository.StartTrainingRunAsync), () => _session.SignOut());
        }

        var renewal = new Renewal();
        renewal.Answer(false);

        var result = await _service.TrainAsync(ProjectId, Settings, null, renewal.AskAsync);

        // Asked once, sent at most once: a refusal is not tried again with the session it refused.
        Assert.Equal(TrainingStatus.NotAuthorized, result.Status);
        Assert.Equal(1, renewal.Calls);
        Assert.Equal(sessionRefused ? 1 : 0, _training.Completed.Count);
        Assert.Empty(_training.Finished);
        Assert.Equal([(StorageKey, ModelKey)], _store.DeletedModelFolders);
        Assert.Equal((1, 0, 1), (Logged(5057), Logged(5058), Logged(5046)));
    }

    [Fact]
    public async Task A_session_replaced_while_the_result_was_on_its_way_is_used_at_once_without_asking_the_user()
    {
        var fresh = FakeAuthRepository.NewToken();
        var freshCopy = fresh.ToArray();
        _training.CompleteScript.Enqueue(Refused(DatasetDbStatus.Unauthorized));

        // The user unlocks the window at the very moment the result is being refused.
        FilesAppearAnd(nameof(ITrainingRepository.CompleteTrainingRunAsync), () => _session.SignIn(Admin, fresh));
        var renewal = new Renewal();
        renewal.Answer(false);

        var result = await _service.TrainAsync(ProjectId, Settings, null, renewal.AskAsync);

        Assert.Equal(TrainingStatus.Done, result.Status);
        Assert.Equal(0, renewal.Calls);
        Assert.Equal(2, _training.Completed.Count);
        Assert.Equal(freshCopy, _training.TokenValues[^1]);
        Assert.Empty(_store.DeletedModelFolders);
        AssertTokensZeroed();
    }

    [Fact]
    public async Task A_new_session_that_is_refused_too_is_tried_once_and_the_user_asked_once()
    {
        _training.CompleteResult = Refused(DatasetDbStatus.Unauthorized);
        FilesAppearAnd(nameof(ITrainingRepository.CompleteTrainingRunAsync), () => _session.SignIn(Admin, FakeAuthRepository.NewToken()));
        var renewal = new Renewal();
        renewal.Answer(false);

        var result = await _service.TrainAsync(ProjectId, Settings, null, renewal.AskAsync);

        Assert.Equal(TrainingStatus.NotAuthorized, result.Status);
        Assert.Equal(2, _training.Completed.Count);
        Assert.Equal(1, renewal.Calls);
        Assert.Equal([(StorageKey, ModelKey)], _store.DeletedModelFolders);
    }

    [Fact]
    public async Task An_answer_of_a_new_login_that_brought_no_new_session_does_not_repeat_the_refused_call()
    {
        FilesAppearWithTheJob();
        _training.CompleteResult = Refused(DatasetDbStatus.Unauthorized);
        var renewal = new Renewal();
        renewal.Answer(true);

        var result = await Soon(_service.TrainAsync(ProjectId, Settings, null, renewal.AskAsync));

        Assert.Equal(TrainingStatus.NotAuthorized, result.Status);
        Assert.Single(_training.Completed);
        Assert.Equal(1, renewal.Calls);
        Assert.Equal(0, Logged(5058));
        Assert.Equal([(StorageKey, ModelKey)], _store.DeletedModelFolders);
    }

    [Fact]
    public async Task A_session_that_arrived_while_the_user_was_asked_is_used_whatever_the_answer()
    {
        var fresh = FakeAuthRepository.NewToken();
        var freshCopy = fresh.ToArray();
        FilesAppearWithTheJob();
        _training.CompleteScript.Enqueue(Refused(DatasetDbStatus.Unauthorized));

        // The unlock ends between the refusal and the question: asked now, the window says
        // "valid session, nothing to wait for", which is not "signed in again".
        var result = await _service.TrainAsync(ProjectId, Settings, null, _ =>
        {
            _session.SignIn(Admin, fresh);
            return Task.FromResult(false);
        });

        Assert.Equal(TrainingStatus.Done, result.Status);
        Assert.Equal(2, _training.Completed.Count);
        Assert.Equal(freshCopy, _training.TokenValues[^1]);
        Assert.Empty(_store.DeletedModelFolders);
    }

    [Fact]
    public async Task Stopping_the_training_ends_the_wait_for_a_new_login_and_the_refusal_stands()
    {
        FilesAppearWithTheJob();
        _training.CompleteResult = Refused(DatasetDbStatus.Unauthorized);
        using var cancellation = new CancellationTokenSource();
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var training = _service.TrainAsync(
            ProjectId,
            Settings,
            null,
            token =>
            {
                asked.TrySetResult();
                return NobodySignsInAsync(token);
            },
            cancellation.Token);
        await Soon(asked.Task);
        Assert.False(training.IsCompleted);
        await cancellation.CancelAsync();
        var result = await Soon(training);

        Assert.Equal(TrainingStatus.NotAuthorized, result.Status);
        Assert.Single(_training.Completed);
        Assert.Equal([(StorageKey, ModelKey)], _store.DeletedModelFolders);
        AssertLeaseTokensZeroed();
    }

    [Fact]
    public async Task A_wait_for_a_new_login_that_fails_leaves_the_refusal_standing_and_is_logged()
    {
        FilesAppearWithTheJob();
        _training.CompleteResult = Refused(DatasetDbStatus.Unauthorized);

        var result = await _service.TrainAsync(ProjectId, Settings, null, _ => throw new InvalidOperationException("The window is gone."));

        Assert.Equal(TrainingStatus.NotAuthorized, result.Status);
        Assert.Single(_training.Completed);
        Assert.Equal(1, Logged(5059));
        Assert.Equal([(StorageKey, ModelKey)], _store.DeletedModelFolders);
    }

    [Fact]
    public async Task A_lease_lost_while_waiting_for_a_new_login_ends_the_wait_and_the_training_as_superseded()
    {
        FilesAppearWithTheJob();
        _training.CompleteResult = Refused(DatasetDbStatus.Unauthorized);
        _training.HeartbeatResult = DatasetDbStatus.Conflict;
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var training = _service.TrainAsync(ProjectId, Settings, null, token =>
        {
            asked.TrySetResult();
            return NobodySignsInAsync(token);
        });
        await Soon(asked.Task);
        _time.Advance(TrainingRules.LeaseRenewInterval);
        var result = await Soon(training);

        Assert.Equal(TrainingStatus.Superseded, result.Status);
        Assert.Single(_training.Completed);
        Assert.Empty(_training.Finished);
        Assert.Equal([(StorageKey, ModelKey)], _store.DeletedModelFolders);
        Assert.Equal((1, 0), (Logged(5056), Logged(5046)));
    }

    [Fact]
    public async Task A_result_is_never_recorded_once_the_lease_was_lost_even_after_a_new_login()
    {
        FilesAppearWithTheJob();
        _training.CompleteScript.Enqueue(Refused(DatasetDbStatus.Unauthorized));
        var renewal = new Renewal();
        var training = _service.TrainAsync(ProjectId, Settings, null, renewal.AskAsync);
        await Soon(renewal.Asked);

        // The lease goes stale during the wait and another start takes the project.
        _training.HeartbeatResult = DatasetDbStatus.Conflict;
        _time.Advance(TrainingRules.LeaseRenewInterval);
        await WaitUntilAsync(() => Logged(5056) == 1);
        Assert.True(renewal.Token.IsCancellationRequested);

        // The user signs in after all: too late, and the database is not even asked.
        _session.SignIn(Admin, FakeAuthRepository.NewToken());
        renewal.Answer(true);
        var result = await Soon(training);

        Assert.Equal(TrainingStatus.Superseded, result.Status);
        Assert.Null(result.ModelId);
        Assert.Single(_training.Completed);
        Assert.Empty(_training.Finished);
        Assert.Equal([(StorageKey, ModelKey)], _store.DeletedModelFolders);
    }

    [Fact]
    public async Task A_run_that_could_not_be_closed_for_its_session_is_closed_after_a_new_login_and_only_then_is_its_folder_deleted()
    {
        var fresh = FakeAuthRepository.NewToken();
        var freshCopy = fresh.ToArray();
        TheJobFails();
        _training.FinishScript.Enqueue(DatasetDbStatus.Unauthorized);
        var renewal = new Renewal();
        var training = _service.TrainAsync(ProjectId, Settings, null, renewal.AskAsync);
        await Soon(renewal.Asked);

        await RenewAsync(2);
        Assert.Single(_training.Finished);
        Assert.Empty(_store.DeletedModelFolders);

        _session.SignIn(Admin, fresh);
        renewal.Answer(true);
        var result = await Soon(training);

        Assert.Equal(TrainingStatus.OutOfMemory, result.Status);
        Assert.Equal(2, _training.Finished.Count);
        Assert.All(_training.Finished, f => Assert.Equal((TrainingRunDbState.Failed, MlApi.ErrorOutOfMemory), (f.State, f.ErrorCode)));
        Assert.Equal(freshCopy, _training.TokenValues[^1]);
        Assert.Equal([(StorageKey, ModelKey)], _store.DeletedModelFolders);
        Assert.Equal(0, Logged(5046));
        AssertRenewalsEndedAt(2);
        AssertTokensZeroed();
    }

    [Theory]
    [InlineData(true, "status Unauthorized")]
    [InlineData(false, "signed out")]
    public async Task A_run_left_open_without_a_new_login_is_logged_and_its_folder_is_deleted(bool sessionRefused, string reason)
    {
        TheJobFails();
        if (sessionRefused)
        {
            _training.FinishResult = DatasetDbStatus.Unauthorized;
        }
        else
        {
            FilesAppearAnd(nameof(ITrainingRepository.StartTrainingRunAsync), () => _session.SignOut());
        }

        var renewal = new Renewal();
        renewal.Answer(false);

        var result = await _service.TrainAsync(ProjectId, Settings, null, renewal.AskAsync);

        Assert.Equal(TrainingStatus.OutOfMemory, result.Status);
        Assert.Equal(1, renewal.Calls);
        Assert.Equal(sessionRefused ? 1 : 0, _training.Finished.Count);
        Assert.Equal([(StorageKey, ModelKey)], _store.DeletedModelFolders);
        Assert.Contains(_logs.Entries, e => e.EventId.Id == 5046 && e.Text.Contains(reason, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Closing_a_run_uses_at_once_a_session_replaced_meanwhile()
    {
        var fresh = FakeAuthRepository.NewToken();
        var freshCopy = fresh.ToArray();
        TheJobFails();
        _training.FinishScript.Enqueue(DatasetDbStatus.Unauthorized);
        FilesAppearAnd(nameof(ITrainingRepository.FinishTrainingRunAsync), () => _session.SignIn(Admin, fresh));
        var renewal = new Renewal();
        renewal.Answer(false);

        var result = await _service.TrainAsync(ProjectId, Settings, null, renewal.AskAsync);

        Assert.Equal(TrainingStatus.OutOfMemory, result.Status);
        Assert.Equal(0, renewal.Calls);
        Assert.Equal(2, _training.Finished.Count);
        Assert.Equal(freshCopy, _training.TokenValues[^1]);
        Assert.Equal(0, Logged(5046));
    }

    [Fact]
    public async Task A_training_the_user_stopped_does_not_wait_for_a_new_login_to_close_its_run()
    {
        _training.FinishResult = DatasetDbStatus.Unauthorized;
        var renewal = new Renewal();
        using var cancellation = new CancellationTokenSource();
        var training = await StartHeldAsync(renewal.AskAsync, cancellation.Token);

        await cancellation.CancelAsync();
        var result = await Soon(training);

        Assert.Equal(TrainingStatus.Cancelled, result.Status);
        Assert.Equal(0, renewal.Calls);
        Assert.Single(_training.Finished);
        Assert.Equal([(StorageKey, ModelKey)], _store.DeletedModelFolders);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_log_holds_neither_a_session_token_nor_the_lease_token_whatever_the_training_went_through(bool superseded)
    {
        var first = _session.CopyToken()!;
        var fresh = FakeAuthRepository.NewToken();
        var freshCopy = fresh.ToArray();
        _training.HeartbeatScript.Enqueue(() => throw Unreachable());
        _training.CompleteScript.Enqueue(Refused(DatasetDbStatus.Unauthorized));
        var renewal = new Renewal();
        var training = await StartHeldAsync(renewal.AskAsync);
        await RenewAsync(2);
        _ml.JobGate!.SetResult();
        await Soon(renewal.Asked);
        if (superseded)
        {
            _training.HeartbeatResult = DatasetDbStatus.Conflict;
            _time.Advance(TrainingRules.LeaseRenewInterval);
            await WaitUntilAsync(() => Logged(5056) == 1);
        }

        _session.SignIn(Admin, fresh);
        renewal.Answer(true);
        var result = await Soon(training);

        Assert.Equal(superseded ? TrainingStatus.Superseded : TrainingStatus.Done, result.Status);
        Assert.True(_logs.Entries.Count >= 6);
        var lease = Assert.Single(_training.StartLeases).Value;
        Assert.All(new[] { first, freshCopy, lease }, secret =>
        {
            Assert.DoesNotContain(Convert.ToHexString(secret), _logs.AllText, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(Convert.ToBase64String(secret), _logs.AllText, StringComparison.Ordinal);
        });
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
