using System.Security.Cryptography;
using System.Text.Json;
using Licenta.Core.Auth;
using Licenta.Core.Data;
using Licenta.Core.Dataset;
using Licenta.Core.Evaluation;
using Licenta.Core.Inspection;
using Licenta.Core.Ml;
using Licenta.Core.Retraining;
using Licenta.Core.Storage;
using Licenta.Core.Training;
using Licenta.Tests.Dataset;
using Licenta.Tests.Evaluation;
using Licenta.Tests.Fakes;
using Licenta.Tests.Training;

namespace Licenta.Tests.Retraining;

public sealed class RetrainingServiceTests : IDisposable
{
    private const int ProjectId = 7;
    private const long ChampionId = 30;
    private const long ChallengerId = 31;
    private const int ChampionVersion = 3;
    private const int ChallengerVersion = 4;
    private static readonly AuthenticatedUser Admin = new(1, "Admin.User", Role.Admin);
    private static readonly Guid StorageKey = Guid.Parse("0f8fad5b-d9cb-469f-a165-70867728950e");

    private readonly List<string> _journal = [];
    private readonly FakeFeedbackRepository _feedback;
    private readonly FakeTrainingRepository _models;
    private readonly FakeDatasetRepository _datasets;
    private readonly FakeEvaluationRepository _evaluations;
    private readonly FakeTrainingService _training = new();
    private readonly FakeDatasetEvaluationService _evaluation = new();
    private readonly FakeMlClient _ml = new();
    private readonly FakeProjectStore _store;
    private readonly SessionContext _session = new();
    private readonly InspectionActivity _inspection = new();
    private readonly ListLoggerProvider _logs = new();
    private readonly RetrainingService _service;
    private readonly Guid _championKey = Guid.NewGuid();
    private readonly List<string> _stages = [];

    public RetrainingServiceTests()
    {
        _feedback = new FakeFeedbackRepository(_journal);
        _models = new FakeTrainingRepository(_journal);
        _datasets = new FakeDatasetRepository(_journal);
        _evaluations = new FakeEvaluationRepository(_journal);
        _store = new FakeProjectStore(_journal);
        _service = new RetrainingService(_feedback, _models, _datasets, _evaluations, _training, _evaluation, _ml, _store, _session, _inspection, _logs.CreateLogger<RetrainingService>());
        SignIn();

        // 3 OK and 2 defect pictures to train on, 2 + 2 in the fixed test set.
        List<DatasetImage> images =
        [
            TestData.Image(1, ImageLabel.Ok, DatasetSplit.Train, projectId: ProjectId),
            TestData.Image(2, ImageLabel.Ok, DatasetSplit.Train, projectId: ProjectId),
            TestData.Image(3, ImageLabel.Ok, DatasetSplit.Train, projectId: ProjectId),
            TestData.Image(4, ImageLabel.Defect, DatasetSplit.Train, maskKey: Guid.NewGuid(), projectId: ProjectId),
            TestData.Image(5, ImageLabel.Defect, DatasetSplit.Train, maskKey: Guid.NewGuid(), projectId: ProjectId),
            TestData.Image(6, ImageLabel.Ok, DatasetSplit.Test, projectId: ProjectId),
            TestData.Image(7, ImageLabel.Ok, DatasetSplit.Test, projectId: ProjectId),
            TestData.Image(8, ImageLabel.Defect, DatasetSplit.Test, maskKey: Guid.NewGuid(), projectId: ProjectId),
            TestData.Image(9, ImageLabel.Defect, DatasetSplit.Test, projectId: ProjectId),
        ];
        _datasets.ProjectsResult = new ProjectListRecord(DatasetDbStatus.Done, [TestData.Project(ProjectId, 20, storageKey: StorageKey, images: images.Count)]);
        _datasets.DefectTypesResult = new DefectTypeListRecord(
            DatasetDbStatus.Done,
            [TestData.Type(1, 1, "Scratch", projectId: ProjectId), TestData.Type(2, 2, "Dent", active: false, projectId: ProjectId)]);
        _datasets.Images.AddRange(images);

        // A current, green evaluation: none is run.
        _evaluation.ListResult = new EvaluationHistoryResult(DatasetStatus.Done, [History(EvaluationVerdict.Green)]);

        // The Champion: its files on disk match the database.
        _models.DetailResult = ChampionDetail();
        foreach (var name in ProjectPaths.ModelFiles)
        {
            _store.Files[ProjectPaths.ModelFile(StorageKey, _championKey, name)] = TrainingTestReports.FileContent(name);
        }

        // By default the Challenger finds every test defect and rejects no OK picture; the
        // Champion, measured now, misses one defect and rejects one OK picture.
        SetChallenger(falseNegatives: 0, falsePositives: 0);
        SetChampionMeasured(falseNegatives: 1, falsePositives: 1);
    }

    public void Dispose() => _logs.Dispose();

    // ----- helpers -----

    private byte[] SignIn(AuthenticatedUser? user = null)
    {
        var token = FakeAuthRepository.NewToken();
        SessionContext.Zero(_session.SignIn(user ?? Admin, [.. token]));
        return token;
    }

    private static EvaluationHistoryItem History(EvaluationVerdict verdict, bool current = true) =>
        new(1, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc), "Admin.User", verdict == EvaluationVerdict.Red ? 40 : 95, verdict, 0, 0, 9, 5, 4, 4, 1000, current);

    private static ModelFileRecord File(string name)
    {
        var content = TrainingTestReports.FileContent(name);
        return new ModelFileRecord(SHA256.HashData(content), content.Length);
    }

    private ModelDetailRecord ChampionDetail(ModelDbState state = ModelDbState.Champion, int version = ChampionVersion) => new(
        DatasetDbStatus.Done,
        new ModelRow(ChampionId, version, state, _championKey, 11, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc), "Admin.User", 2, 2, 2, 0, 0, 2, 9990, "0.6.0", true),
        ProjectId,
        File(ProjectPaths.PatchcoreFile),
        File(ProjectPaths.SegformerFile),
        File(ProjectPaths.UnetppFile),
        File(ProjectPaths.MetaFile),
        TrainingReportJson.Serialize(Report(0, 0)));

    private static TrainingReport Report(int falseNegatives, int falsePositives, int seed = 5, int missRate = 20) =>
        TrainingTestReports.Report(3, 2, 2, 2, 2, [1], seed, missRate, falseNegatives, falsePositives);

    private void SetChallenger(int falseNegatives, int falsePositives)
    {
        var report = Report(falseNegatives, falsePositives);
        _training.TrainResult = new TrainingRunResult(TrainingStatus.Done, ChallengerId, ChallengerVersion, ModelState.Challenger, report);
        var test = report.Test;
        _feedback.ModelTests[ChallengerId] = (test.TruePositives, test.FalseNegatives, test.FalsePositives, test.TrueNegatives);
    }

    private static MlJob EvaluationJob(TrainingTestResult test)
    {
        var json = ModelEvaluationJson.Serialize(new ModelEvaluationResult("0.9.0", 4.2, "cuda", test));
        return FakeMlClient.Job(MlJobState.Succeeded, 1, null, JsonDocument.Parse(json).RootElement.Clone(), MlApi.ModelEvaluationJob);
    }

    private void SetChampionMeasured(int falseNegatives, int falsePositives)
    {
        _ml.JobStates.Clear();
        _ml.JobStates.Add(FakeMlClient.Job(MlJobState.Running, 0.5, MlApi.StageTesting, kind: MlApi.ModelEvaluationJob));
        _ml.JobStates.Add(EvaluationJob(Report(falseNegatives, falsePositives).Test));
    }

    private sealed class RecordingProgress(List<string> stages) : IProgress<RetrainingProgress>
    {
        public void Report(RetrainingProgress value)
        {
            if (stages.Count == 0 || stages[^1] != value.Stage.ToString())
            {
                stages.Add(value.Stage.ToString());
            }
        }
    }

    private Task<RetrainingResult> Run(RetrainingTrigger trigger = RetrainingTrigger.Admin, Func<CancellationToken, Task<bool>>? renewSession = null, CancellationToken cancellationToken = default) =>
        _service.RunAsync(ProjectId, trigger, new RecordingProgress(_stages), renewSession, cancellationToken);

    private static async Task<T> Soon<T>(Task<T> task) => await task.WaitAsync(TimeSpan.FromSeconds(20));

    /// <summary>The Champion did not change and nothing was decided.</summary>
    private void AssertChampionUnchanged()
    {
        Assert.Equal(ChampionId, _feedback.ChampionModelId);
        Assert.Equal(ChampionVersion, _feedback.ChampionVersion);
        Assert.Empty(_feedback.Decisions);
        Assert.Empty(_store.DeletedModelFolders);
    }

    /// <summary>The re-training was closed once, with this state and reason, by a call that could not be cancelled.</summary>
    private void AssertClosed(RetrainingDbState state, string? reason)
    {
        var finished = Assert.Single(_feedback.Finished);
        Assert.Equal((77L, state, reason), finished);
        Assert.Empty(_feedback.Running);
        Assert.All(_feedback.Cancellation.Where(c => c.Call == nameof(IFeedbackRepository.FinishRetrainingAsync)), c => Assert.False(c.Cancellable));
    }

    private void AssertTokensZeroed()
    {
        var tokens = _feedback.ReceivedTokens.Concat(_models.ReceivedTokens).Concat(_datasets.ReceivedTokens).Concat(_evaluations.ReceivedTokens).ToList();
        Assert.NotEmpty(tokens);
        Assert.All(tokens, token => Assert.All(token, b => Assert.Equal(0, b)));
    }

    // ----- the decision, by the rule the database applies

    [Fact]
    public async Task A_better_challenger_is_promoted()
    {
        var removed = Guid.NewGuid();
        _feedback.DeletedOnPromotion.Add(removed);

        var result = await Run();

        Assert.Equal(RetrainingStatus.Done, result.Status);
        Assert.Equal(RetrainingDecision.Promoted, result.Decision);
        Assert.Null(result.KeptReason);
        Assert.Equal(ChampionVersion, result.ChampionVersion);
        Assert.Equal(ChallengerVersion, result.ChallengerVersion);
        Assert.Equal((1, 1, 1, 1), (result.Champion!.TruePositives, result.Champion.FalseNegatives, result.Champion.FalsePositives, result.Champion.TrueNegatives));
        Assert.Equal((2, 0, 0, 2), (result.Challenger!.TruePositives, result.Challenger.FalseNegatives, result.Challenger.FalsePositives, result.Challenger.TrueNegatives));
        Assert.Equal(0.5, result.Champion.Accuracy!.Value.Value);
        Assert.Equal(1.0, result.Challenger.Accuracy!.Value.Value);

        // The database decided, and only it changed the Champion.
        Assert.Equal(ChallengerId, _feedback.ChampionModelId);
        Assert.Equal([(StorageKey, removed)], _store.DeletedModelFolders);
        Assert.Empty(_feedback.Running);
        Assert.Empty(_feedback.Finished);

        // What was sent: the Champion measured now, on the current test set.
        var completed = Assert.Single(_feedback.Completed);
        Assert.Equal(ChallengerId, completed.ChallengerModelId);
        Assert.Equal((1, 1, 1, 1), (completed.ChampionTruePositives, completed.ChampionFalseNegatives, completed.ChampionFalsePositives, completed.ChampionTrueNegatives));
        Assert.Equal(9950, completed.ChampionAurocPermyriad);
        Assert.NotNull(ModelEvaluationJson.Read(JsonDocument.Parse(completed.ChampionReport).RootElement, [.. _datasets.Images.Where(i => i.Split == DatasetSplit.Test)], _datasets.DefectTypesResult.Types));

        // The training used the settings of the Champion's training.
        Assert.Equal([(ProjectId, new TrainingSettings(5, 20))], _training.Trained);
        Assert.Equal([(ProjectId, RetrainingDbTrigger.Admin)], _feedback.Begun);
        Assert.Equal(["Preparing", "Training", "MeasuringChampion", "Deciding"], _stages.Where(s => s != "EvaluatingDataset"));
        Assert.Equal([(nameof(IFeedbackRepository.BeginRetrainingAsync), false), (nameof(IFeedbackRepository.CompleteRetrainingAsync), false)], _feedback.Cancellation);
        AssertTokensZeroed();
        Assert.True(_logs.Contains(7103));
    }

    [Fact]
    public async Task A_challenger_that_misses_more_defects_is_not_promoted()
    {
        SetChallenger(falseNegatives: 1, falsePositives: 0);
        SetChampionMeasured(falseNegatives: 0, falsePositives: 2);

        var result = await Run();

        Assert.Equal(RetrainingStatus.Done, result.Status);
        Assert.Equal(RetrainingDecision.Kept, result.Decision);
        Assert.Equal(RetrainingKeptReason.MoreMissedDefects, result.KeptReason);
        Assert.Equal(ChampionId, _feedback.ChampionModelId);
        Assert.Empty(_store.DeletedModelFolders);
        Assert.Empty(_feedback.Running);
    }

    [Fact]
    public async Task A_challenger_that_is_not_strictly_better_is_not_promoted()
    {
        SetChallenger(falseNegatives: 0, falsePositives: 1);
        SetChampionMeasured(falseNegatives: 0, falsePositives: 1);

        var result = await Run();

        Assert.Equal(RetrainingDecision.Kept, result.Decision);
        Assert.Equal(RetrainingKeptReason.NotBetter, result.KeptReason);
        Assert.Equal(ChampionId, _feedback.ChampionModelId);
    }

    [Fact]
    public async Task Only_the_fixed_test_set_is_sent_to_the_measurement()
    {
        await Run();

        var parameters = Assert.Single(_ml.JobParameters);
        Assert.Equal([$"{nameof(IMlClient.RunJobAsync)}:{MlApi.ModelEvaluationJob}"], _ml.Calls);
        Assert.Equal(ProjectPaths.ModelFolder(StorageKey, _championKey), parameters.GetProperty("model_dir").GetString());
        Assert.Equal(Convert.ToHexStringLower(File(ProjectPaths.MetaFile).Sha256), parameters.GetProperty("sha256").GetProperty("meta").GetString());
        var images = parameters.GetProperty("images").EnumerateArray().ToList();
        Assert.Equal([6L, 7L, 8L, 9L], images.Select(i => i.GetProperty("id").GetInt64()));
        Assert.All(images, i => Assert.Equal("test", i.GetProperty("split").GetString()));
        Assert.Equal(JsonValueKind.String, images[2].GetProperty("mask_path").ValueKind);
        Assert.Equal(JsonValueKind.Null, images[3].GetProperty("mask_path").ValueKind);
        Assert.Equal([1, 2], parameters.GetProperty("defect_types").EnumerateArray().Select(t => t.GetProperty("class_index").GetInt32()));
    }

    [Fact]
    public async Task The_champion_is_measured_on_its_own_classes_whatever_the_project_has_now()
    {
        // Since the Champion was trained on class 1, class 1 was deactivated and class 2 activated.
        _datasets.DefectTypesResult = new DefectTypeListRecord(
            DatasetDbStatus.Done,
            [TestData.Type(1, 1, "Scratch", active: false, projectId: ProjectId), TestData.Type(2, 2, "Dent", active: true, projectId: ProjectId)]);

        var result = await Run();

        Assert.Equal(RetrainingStatus.Done, result.Status);
        var types = Assert.Single(_ml.JobParameters).GetProperty("defect_types").EnumerateArray()
            .Select(t => (t.GetProperty("class_index").GetInt32(), t.GetProperty("active").GetBoolean()));
        Assert.Equal([(1, true), (2, false)], types);
    }

    [Theory]
    [InlineData("not a report")]
    [InlineData("unknown class")]
    public async Task A_champion_whose_classes_are_unknown_is_not_measured(string how)
    {
        _models.DetailResult = ChampionDetail() with
        {
            Report = how == "not a report" ? "{}" : TrainingReportJson.Serialize(TrainingTestReports.Report(3, 2, 2, 2, 2, [1, 5])),
        };

        var result = await Run();

        Assert.Equal(RetrainingStatus.ChampionUnavailable, result.Status);
        Assert.Empty(_ml.Calls);
        AssertClosed(RetrainingDbState.Failed, RetrainingService.ReasonChampionUnavailable);
    }

    [Fact]
    public async Task A_threshold_start_is_recorded_as_such()
    {
        await Run(RetrainingTrigger.Threshold);

        Assert.Equal(RetrainingDbTrigger.Threshold, Assert.Single(_feedback.Begun).Trigger);
    }

    // ----- refused before anything is written

    [Fact]
    public async Task A_running_inspection_refuses_without_writing()
    {
        using var lease = _inspection.Enter();

        var result = await Run();

        Assert.Equal(RetrainingStatus.InspectionRunning, result.Status);
        Assert.Empty(_journal);
        Assert.Empty(_training.Calls);
    }

    [Fact]
    public async Task Without_an_administrator_nothing_is_sent()
    {
        SessionContext.Zero(_session.SignIn(new AuthenticatedUser(2, "Op", Role.Operator), FakeAuthRepository.NewToken()));

        var result = await Run();

        Assert.Equal(RetrainingStatus.NotAuthorized, result.Status);
        Assert.Empty(_journal);
    }

    [Theory]
    [InlineData((byte)FeedbackDbStatus.Unauthorized, RetrainingTrigger.Admin, RetrainingStatus.NotAuthorized)]
    [InlineData((byte)FeedbackDbStatus.NotFound, RetrainingTrigger.Admin, RetrainingStatus.NotFound)]
    [InlineData((byte)FeedbackDbStatus.Archived, RetrainingTrigger.Admin, RetrainingStatus.Archived)]
    [InlineData((byte)FeedbackDbStatus.Conflict, RetrainingTrigger.Admin, RetrainingStatus.NoChampion)]
    [InlineData((byte)FeedbackDbStatus.Conflict, RetrainingTrigger.Threshold, RetrainingStatus.NotDue)]
    [InlineData((byte)FeedbackDbStatus.InUse, RetrainingTrigger.Admin, RetrainingStatus.AlreadyRunning)]
    [InlineData((byte)FeedbackDbStatus.InvalidInput, RetrainingTrigger.Admin, RetrainingStatus.Failed)]
    public async Task A_refused_start_runs_nothing(byte status, RetrainingTrigger trigger, RetrainingStatus expected)
    {
        _feedback.BeginRefusal = new BeginRetrainingRecord((FeedbackDbStatus)status);

        var result = await Run(trigger);

        Assert.Equal(expected, result.Status);
        Assert.Equal([nameof(IFeedbackRepository.BeginRetrainingAsync)], _feedback.Calls);
        Assert.Empty(_training.Calls);
        Assert.Empty(_evaluation.Calls);
        AssertChampionUnchanged();
    }

    [Fact]
    public async Task A_failed_start_is_a_status()
    {
        _feedback.Exception = new DataAccessException("down", new InvalidOperationException());

        var result = await Run();

        Assert.Equal(RetrainingStatus.Failed, result.Status);
        Assert.Empty(_training.Calls);
    }

    [Fact]
    public async Task A_start_with_settings_out_of_range_is_closed()
    {
        _feedback.MaxMissRatePermille = 999;

        var result = await Run();

        Assert.Equal(RetrainingStatus.Failed, result.Status);
        AssertClosed(RetrainingDbState.Failed, RetrainingService.ReasonInternal);
        Assert.Empty(_training.Calls);
    }

    [Fact]
    public async Task A_champion_trained_with_the_automatic_rule_is_retrained_with_the_automatic_rule()
    {
        // No miss rate in the Champion's run: that is a setting (the automatic rule), not a missing one.
        _feedback.MaxMissRatePermille = null;

        var result = await Run();

        Assert.Equal(RetrainingStatus.Done, result.Status);
        Assert.Equal([(ProjectId, new TrainingSettings(5, null))], _training.Trained);
        Assert.Empty(_feedback.Finished);
    }

    [Fact]
    public async Task A_champion_trained_with_a_limit_of_zero_is_retrained_with_that_limit()
    {
        _feedback.MaxMissRatePermille = 0;

        var result = await Run();

        Assert.Equal(RetrainingStatus.Done, result.Status);
        Assert.Equal([(ProjectId, new TrainingSettings(5, 0))], _training.Trained);
    }

    // ----- the dataset evaluation

    [Fact]
    public async Task A_red_evaluation_closes_the_retraining_without_training()
    {
        _evaluation.ListResult = new EvaluationHistoryResult(DatasetStatus.Done, [History(EvaluationVerdict.Red)]);

        var result = await Run();

        Assert.Equal(RetrainingStatus.EvaluationRed, result.Status);
        AssertClosed(RetrainingDbState.Failed, RetrainingService.ReasonEvaluationRed);
        Assert.Empty(_evaluation.EvaluatedProjects);
        Assert.Empty(_training.Calls);
        AssertChampionUnchanged();
    }

    [Fact]
    public async Task An_outdated_evaluation_is_run_again_first()
    {
        _evaluation.ListResult = new EvaluationHistoryResult(DatasetStatus.Done, [History(EvaluationVerdict.Green, current: false)]);
        _evaluation.EvaluateResult = new EvaluationRunResult(EvaluationStatus.Done, TestReports.Report(), 502);

        var result = await Run();

        Assert.Equal(RetrainingStatus.Done, result.Status);
        Assert.Equal([ProjectId], _evaluation.EvaluatedProjects);
        Assert.Equal(["Preparing", "EvaluatingDataset", "Training", "MeasuringChampion", "Deciding"], _stages);
    }

    [Fact]
    public async Task A_new_red_evaluation_closes_the_retraining()
    {
        _evaluation.ListResult = new EvaluationHistoryResult(DatasetStatus.Done, []);
        _evaluation.EvaluateResult = new EvaluationRunResult(
            EvaluationStatus.Done,
            TestReports.Report([TestReports.Finding("too_few_ok_images", FindingSeverity.Error, EvaluationGroup.Quantity)]),
            502);

        var result = await Run();

        Assert.Equal(RetrainingStatus.EvaluationRed, result.Status);
        AssertClosed(RetrainingDbState.Failed, RetrainingService.ReasonEvaluationRed);
        Assert.Empty(_training.Calls);
    }

    [Theory]
    [InlineData("failed")]
    [InlineData("throws")]
    [InlineData("list refused")]
    public async Task An_evaluation_that_cannot_be_run_closes_the_retraining(string how)
    {
        _evaluation.ListResult = new EvaluationHistoryResult(how == "list refused" ? DatasetStatus.NotFound : DatasetStatus.Done, []);
        if (how == "throws")
        {
            _evaluation.Exception = new MlServerException("down");
            _evaluation.ThrowOnCall = nameof(IDatasetEvaluationService.EvaluateAsync);
        }

        var result = await Run();

        Assert.Equal(RetrainingStatus.EvaluationFailed, result.Status);
        AssertClosed(RetrainingDbState.Failed, RetrainingService.ReasonEvaluationFailed);
        Assert.Empty(_training.Calls);
    }

    // ----- the training

    [Theory]
    [InlineData(TrainingStatus.GateClosed, "training_gate_closed")]
    [InlineData(TrainingStatus.OutOfMemory, "training_out_of_memory")]
    [InlineData(TrainingStatus.ResultRejected, "training_result_rejected")]
    [InlineData(TrainingStatus.Superseded, "training_superseded")]
    public async Task A_training_without_a_challenger_closes_the_retraining(TrainingStatus status, string reason)
    {
        _training.TrainResult = new TrainingRunResult(status, null, null, null, null);

        var result = await Run();

        Assert.Equal(RetrainingStatus.TrainingFailed, result.Status);
        Assert.Equal(status, result.Training);
        AssertClosed(RetrainingDbState.Failed, reason);
        Assert.Empty(_ml.Calls);
        AssertChampionUnchanged();
    }

    [Fact]
    public async Task A_model_that_is_not_the_challenger_is_not_compared()
    {
        _training.TrainResult = _training.TrainResult with { State = ModelState.Champion };

        var result = await Run();

        Assert.Equal(RetrainingStatus.TrainingFailed, result.Status);
        AssertClosed(RetrainingDbState.Failed, "training_done");
        Assert.Empty(_feedback.Completed);
    }

    [Fact]
    public async Task A_training_that_cannot_reach_the_server_closes_the_retraining()
    {
        _training.Exception = new MlServerException("down");

        var result = await Run();

        Assert.Equal(RetrainingStatus.TrainingFailed, result.Status);
        Assert.Equal(TrainingStatus.Failed, result.Training);
        AssertClosed(RetrainingDbState.Failed, "training_failed");
    }

    [Fact]
    public async Task The_training_progress_is_passed_on()
    {
        var step = new TrainingProgress(TrainingStage.SegformerFolds, 0.4, 12);
        _training.ProgressScript.Add(step);
        var reports = new List<RetrainingProgress>();

        await _service.RunAsync(ProjectId, RetrainingTrigger.Admin, new SyncProgress(reports.Add));

        Assert.Contains(reports, r => r.Stage == RetrainingStage.Training && r.Training == step && r.Fraction == 0.4);
        Assert.Contains(reports, r => r.Stage == RetrainingStage.MeasuringChampion && r.Fraction == 0.5);
    }

    private sealed class SyncProgress(Action<RetrainingProgress> report) : IProgress<RetrainingProgress>
    {
        public void Report(RetrainingProgress value) => report(value);
    }

    // ----- the Champion's measurement

    [Fact]
    public async Task A_champion_file_that_changed_on_disk_is_not_measured()
    {
        _store.Files[ProjectPaths.ModelFile(StorageKey, _championKey, ProjectPaths.UnetppFile)] = [1, 2, 3];

        var result = await Run();

        Assert.Equal(RetrainingStatus.ChampionUnavailable, result.Status);
        Assert.Empty(_ml.Calls);
        AssertClosed(RetrainingDbState.Failed, RetrainingService.ReasonChampionUnavailable);
        AssertChampionUnchanged();
        Assert.True(_logs.Contains(7108));
    }

    [Fact]
    public async Task A_champion_file_that_cannot_be_read_is_not_measured()
    {
        _store.FailHashes = true;

        var result = await Run();

        Assert.Equal(RetrainingStatus.ChampionUnavailable, result.Status);
        Assert.Empty(_ml.Calls);
        AssertClosed(RetrainingDbState.Failed, RetrainingService.ReasonChampionUnavailable);
    }

    [Theory]
    [InlineData("archived")]
    [InlineData("other version")]
    [InlineData("gone")]
    public async Task A_champion_that_changed_since_the_start_is_not_measured(string how)
    {
        _models.DetailResult = how switch
        {
            "archived" => ChampionDetail(ModelDbState.Archived),
            "other version" => ChampionDetail(version: ChampionVersion + 1),
            _ => new ModelDetailRecord(DatasetDbStatus.NotFound, null, null, null, null, null, null, null),
        };

        var result = await Run();

        Assert.Equal(RetrainingStatus.Superseded, result.Status);
        Assert.Empty(_ml.Calls);
        AssertClosed(RetrainingDbState.Failed, FeedbackDbRules.ReasonChampionChanged);
    }

    [Fact]
    public async Task A_test_set_without_both_kinds_is_not_measured()
    {
        _datasets.Images.RemoveAll(i => i is { Split: DatasetSplit.Test, Label: ImageLabel.Ok });
        _datasets.ProjectsResult = new ProjectListRecord(DatasetDbStatus.Done, [TestData.Project(ProjectId, 20, storageKey: StorageKey, images: _datasets.Images.Count)]);

        var result = await Run();

        Assert.Equal(RetrainingStatus.ChampionUnavailable, result.Status);
        Assert.Empty(_ml.Calls);
        AssertClosed(RetrainingDbState.Failed, RetrainingService.ReasonChampionUnavailable);
    }

    public static TheoryData<string> WrongResults => new()
    {
        "other image count",
        "unknown false negative",
        "other defect types",
        "no result",
    };

    [Theory]
    [MemberData(nameof(WrongResults))]
    public async Task A_result_that_does_not_match_what_was_sent_is_refused(string how)
    {
        var test = Report(1, 1).Test;
        test = how switch
        {
            "other image count" => TrainingTestReports.Report(3, 2, 2, 3, 2, [1], 5, 20, 1, 1).Test,
            "unknown false negative" => test with { FalseNegativeIds = [6] },
            "other defect types" => TrainingTestReports.Report(3, 2, 2, 2, 2, [1, 2], 5, 20, 1, 1).Test,
            _ => test,
        };
        _ml.JobStates.Clear();
        _ml.JobStates.Add(how == "no result"
            ? FakeMlClient.Job(MlJobState.Succeeded, 1, kind: MlApi.ModelEvaluationJob)
            : EvaluationJob(test));

        var result = await Run();

        Assert.Equal(RetrainingStatus.ChampionUnavailable, result.Status);
        Assert.Empty(_feedback.Completed);
        AssertClosed(RetrainingDbState.Failed, RetrainingService.ReasonChampionUnavailable);
        AssertChampionUnchanged();
    }

    [Fact]
    public async Task A_failed_measurement_job_closes_the_retraining()
    {
        _ml.JobStates.Clear();
        _ml.JobStates.Add(FakeMlClient.Job(MlJobState.Failed, 0.2, MlApi.StageLoadingModels, kind: MlApi.ModelEvaluationJob) with { Error = new MlError(MlApi.ErrorModelUnavailable, "x") });

        var result = await Run();

        Assert.Equal(RetrainingStatus.ChampionUnavailable, result.Status);
        AssertClosed(RetrainingDbState.Failed, RetrainingService.ReasonChampionUnavailable);
        Assert.True(_logs.Contains(7114));
    }

    // ----- an interruption between the training and the decision leaves the Champion as it is

    public static TheoryData<string> Interruptions => new()
    {
        "dataset read fails",
        "model read fails",
        "job unreachable",
        "job cancelled by the server",
        "decision call fails",
        "decision refused: champion changed",
        "decision refused: test set changed",
        "decision refused: challenger invalid",
        "decision refused: not running",
    };

    [Theory]
    [MemberData(nameof(Interruptions))]
    public async Task An_interrupted_promotion_leaves_the_champion_intact(string how)
    {
        var expected = RetrainingStatus.Failed;
        string? reason = RetrainingService.ReasonInternal;
        var state = RetrainingDbState.Failed;
        switch (how)
        {
            case "dataset read fails":
                _datasets.Exception = new DataAccessException("down", new InvalidOperationException());
                break;
            case "model read fails":
                _models.Exception = new DataAccessException("down", new InvalidOperationException());
                break;
            case "job unreachable":
                _ml.JobFailure = new MlServerException("down");
                break;
            case "job cancelled by the server":
                _ml.JobStates.Clear();
                _ml.JobStates.Add(FakeMlClient.Job(MlJobState.Cancelled, 0.2, kind: MlApi.ModelEvaluationJob));
                expected = RetrainingStatus.Cancelled;
                state = RetrainingDbState.Cancelled;
                reason = null;
                break;
            case "decision call fails":
                _feedback.Exception = new DataAccessException("down", new InvalidOperationException());
                _feedback.ThrowOnCall = nameof(IFeedbackRepository.CompleteRetrainingAsync);
                break;
            case "decision refused: champion changed":
                _feedback.CompleteConflict = FeedbackDbRules.ReasonChampionChanged;
                expected = RetrainingStatus.Superseded;
                reason = FeedbackDbRules.ReasonChampionChanged;
                break;
            case "decision refused: test set changed":
                _feedback.CompleteConflict = FeedbackDbRules.ReasonTestSetChanged;
                expected = RetrainingStatus.Superseded;
                reason = FeedbackDbRules.ReasonTestSetChanged;
                break;
            case "decision refused: challenger invalid":
                _feedback.CompleteConflict = FeedbackDbRules.ReasonChallengerInvalid;
                reason = FeedbackDbRules.ReasonChallengerInvalid;
                break;
            default:
                _feedback.CompleteOverride = new CompleteRetrainingRecord(FeedbackDbStatus.Conflict, null, FeedbackDbRules.ReasonNotRunning, []);
                expected = RetrainingStatus.Superseded;
                reason = FeedbackDbRules.ReasonNotRunning;
                break;
        }

        var result = await Run();

        Assert.Equal(expected, result.Status);
        Assert.Null(result.Decision);
        AssertChampionUnchanged();
        AssertClosed(state, reason);
        AssertTokensZeroed();
    }

    [Fact]
    public async Task A_defect_of_the_application_still_closes_the_retraining()
    {
        _ml.JobFailure = new InvalidOperationException("bug");

        await Assert.ThrowsAsync<InvalidOperationException>(() => Run());

        AssertChampionUnchanged();
        AssertClosed(RetrainingDbState.Failed, RetrainingService.ReasonInternal);
    }

    [Fact]
    public async Task A_decision_that_breaks_the_contract_is_failed()
    {
        _feedback.CompleteOverride = new CompleteRetrainingRecord(FeedbackDbStatus.Done, RetrainingDbDecision.Kept, "made_up", []);

        var result = await Run();

        Assert.Equal(RetrainingStatus.Failed, result.Status);
        Assert.Null(result.Decision);
    }

    // ----- cancellation at every stage

    public static TheoryData<string> Stages => new()
    {
        "before the start",
        "evaluating",
        "training",
        "measuring",
    };

    [Theory]
    [MemberData(nameof(Stages))]
    public async Task Cancelling_at_any_stage_closes_the_retraining_as_cancelled(string stage)
    {
        using var cts = new CancellationTokenSource();
        Task<RetrainingResult> run;
        switch (stage)
        {
            case "before the start":
                await cts.CancelAsync();
                var early = await Run(cancellationToken: cts.Token);
                Assert.Equal(RetrainingStatus.Cancelled, early.Status);
                Assert.Empty(_journal);
                return;
            case "evaluating":
                _evaluation.ListResult = new EvaluationHistoryResult(DatasetStatus.Done, []);
                _evaluation.EvaluateGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                run = Run(cancellationToken: cts.Token);
                await Soon(_evaluation.EvaluateStarted.Task.ContinueWith(_ => 0, TaskScheduler.Default));
                break;
            case "training":
                _training.TrainGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                run = Run(cancellationToken: cts.Token);
                await Soon(_training.TrainStarted.Task.ContinueWith(_ => 0, TaskScheduler.Default));
                break;
            default:
                _ml.JobGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                run = Run(cancellationToken: cts.Token);
                while (_ml.Calls.Count == 0)
                {
                    await Task.Delay(5);
                }

                break;
        }

        await cts.CancelAsync();
        var result = await Soon(run);

        Assert.Equal(RetrainingStatus.Cancelled, result.Status);
        AssertClosed(RetrainingDbState.Cancelled, null);
        Assert.Empty(_feedback.Completed);
        AssertChampionUnchanged();
    }

    [Fact]
    public async Task A_cancellation_before_the_decision_is_honoured()
    {
        using var cts = new CancellationTokenSource();

        // The last moment: right after the job answered, before the decision is sent.
        _ml.JobStates.Add(_ml.JobStates[^1]);
        var reporter = new SyncProgress(p =>
        {
            if (p.Stage == RetrainingStage.MeasuringChampion && p.Fraction == 0.5)
            {
                cts.Cancel();
            }
        });

        var result = await _service.RunAsync(ProjectId, RetrainingTrigger.Admin, reporter, null, cts.Token);

        Assert.Equal(RetrainingStatus.Cancelled, result.Status);
        Assert.Empty(_feedback.Completed);
        AssertClosed(RetrainingDbState.Cancelled, null);
        AssertChampionUnchanged();
    }

    // ----- the session

    [Fact]
    public async Task A_session_that_ended_before_the_decision_is_renewed_and_the_decision_repeated()
    {
        var first = _session.CopyToken()!;
        _models.OnCall = _ => _feedback.RefusedSessions.Add(Convert.ToHexString(first));
        var asked = 0;
        byte[]? second = null;

        var result = await Run(renewSession: _ =>
        {
            asked++;
            second = SignIn();
            return Task.FromResult(true);
        });

        Assert.Equal(RetrainingStatus.Done, result.Status);
        Assert.Equal(1, asked);
        var completes = _feedback.Calls.Select((c, i) => (c, i)).Where(x => x.c == nameof(IFeedbackRepository.CompleteRetrainingAsync)).Select(x => _feedback.TokenValues[x.i]).ToList();
        Assert.Equal(2, completes.Count);
        Assert.Equal(first, completes[0]);
        Assert.Equal(second, completes[1]);
        Assert.Equal(ChallengerId, _feedback.ChampionModelId);
        Assert.True(_logs.Contains(7110));
    }

    [Fact]
    public async Task Without_a_new_session_the_refused_decision_stands()
    {
        var first = _session.CopyToken()!;
        _models.OnCall = _ => _feedback.RefusedSessions.Add(Convert.ToHexString(first));

        var result = await Run(renewSession: _ => Task.FromResult(false));

        Assert.Equal(RetrainingStatus.NotAuthorized, result.Status);
        Assert.Single(_feedback.Calls, nameof(IFeedbackRepository.CompleteRetrainingAsync));
        AssertChampionUnchanged();
    }

    [Fact]
    public async Task A_closing_call_waits_for_a_new_session()
    {
        _evaluation.ListResult = new EvaluationHistoryResult(DatasetStatus.Done, [History(EvaluationVerdict.Red)]);
        var first = _session.CopyToken()!;
        _evaluation.AfterList = () => _feedback.RefusedSessions.Add(Convert.ToHexString(first));

        var result = await Run(renewSession: _ =>
        {
            SignIn();
            return Task.FromResult(true);
        });

        Assert.Equal(RetrainingStatus.EvaluationRed, result.Status);
        Assert.Equal(2, _feedback.Calls.Count(c => c == nameof(IFeedbackRepository.FinishRetrainingAsync)));
        AssertClosed(RetrainingDbState.Failed, RetrainingService.ReasonEvaluationRed);
    }

    [Fact]
    public async Task A_renewal_callback_that_throws_does_not_escape()
    {
        _evaluation.ListResult = new EvaluationHistoryResult(DatasetStatus.Done, [History(EvaluationVerdict.Red)]);
        var first = _session.CopyToken()!;
        _evaluation.AfterList = () => _feedback.RefusedSessions.Add(Convert.ToHexString(first));

        var result = await Run(renewSession: _ => throw new InvalidOperationException("caller bug"));

        Assert.Equal(RetrainingStatus.EvaluationRed, result.Status);
        Assert.True(_logs.Contains(7111));
        Assert.Single(_feedback.Running);
    }

    [Fact]
    public async Task The_renewal_callback_is_handed_to_the_training()
    {
        Func<CancellationToken, Task<bool>> renew = _ => Task.FromResult(false);

        await Run(renewSession: renew);

        Assert.Same(renew, Assert.Single(_training.RenewCallbacks));
    }

    [Fact]
    public async Task Nothing_secret_is_logged()
    {
        var token = _session.CopyToken()!;
        _store.Files[ProjectPaths.ModelFile(StorageKey, _championKey, ProjectPaths.MetaFile)] = [9];

        await Run();

        var text = _logs.AllText;
        Assert.DoesNotContain(Convert.ToHexString(token), text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(Convert.ToHexStringLower(File(ProjectPaths.MetaFile).Sha256), text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Progress_reaches_the_calling_context()
    {
        var caller = Environment.CurrentManagedThreadId;
        var threads = new List<int>();
        DispatcherLikeContext.Run(async () =>
        {
            var progress = new Progress<RetrainingProgress>(_ => threads.Add(Environment.CurrentManagedThreadId));
            var result = await _service.RunAsync(ProjectId, RetrainingTrigger.Admin, progress);
            Assert.Equal(RetrainingStatus.Done, result.Status);
        });

        Assert.NotEmpty(threads);
        Assert.All(threads, t => Assert.Equal(caller, t));
    }

    // ----- queue, threshold, history

    [Fact]
    public async Task The_queue_is_read_with_any_session()
    {
        SessionContext.Zero(_session.SignIn(new AuthenticatedUser(2, "Op", Role.Operator), FakeAuthRepository.NewToken()));
        _feedback.QueueResult = new RetrainingQueueRecord(FeedbackDbStatus.Done, [new RetrainingQueueRow(ProjectId, "Bottles", 50, 51, true)]);

        var result = await _service.ListQueueAsync();

        Assert.Equal(DatasetStatus.Done, result.Status);
        Assert.Equal(new RetrainingQueueItem(ProjectId, "Bottles", 50, 51, true), Assert.Single(result.Projects));
        AssertTokensZeroed();
    }

    [Fact]
    public async Task The_queue_without_a_session_is_not_authorized()
    {
        SessionContext.Zero(_session.SignOut());

        Assert.Equal(DatasetStatus.NotAuthorized, (await _service.ListQueueAsync()).Status);
        Assert.Empty(_feedback.Calls);
    }

    [Fact]
    public async Task A_queue_row_out_of_range_breaks_the_contract()
    {
        _feedback.QueueResult = new RetrainingQueueRecord(FeedbackDbStatus.Done, [new RetrainingQueueRow(ProjectId, "Bottles", -1, 51, true)]);

        await Assert.ThrowsAsync<DataAccessException>(() => _service.ListQueueAsync());
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(10_001)]
    public async Task A_threshold_out_of_range_is_refused_locally(int threshold)
    {
        Assert.Equal(DatasetStatus.InvalidInput, await _service.SetThresholdAsync(ProjectId, threshold));
        Assert.Empty(_feedback.Calls);
    }

    [Fact]
    public async Task The_threshold_is_changed_by_an_administrator()
    {
        Assert.Equal(DatasetStatus.Done, await _service.SetThresholdAsync(ProjectId, 0));
        Assert.Equal([(ProjectId, 0)], _feedback.Thresholds);
        Assert.True(_logs.Contains(7113));

        SessionContext.Zero(_session.SignIn(new AuthenticatedUser(2, "Op", Role.Operator), FakeAuthRepository.NewToken()));
        Assert.Equal(DatasetStatus.NotAuthorized, await _service.SetThresholdAsync(ProjectId, 10));
        Assert.Single(_feedback.Thresholds);
    }

    [Fact]
    public async Task The_history_recomputes_the_metrics()
    {
        var started = new DateTime(2026, 2, 1, 8, 0, 0, DateTimeKind.Utc);
        _feedback.ListResult = new RetrainingListRecord(FeedbackDbStatus.Done,
        [
            new RetrainingRow(78, RetrainingDbState.Done, RetrainingDbTrigger.Threshold, 50, started, started.AddHours(1), "Admin.User", RetrainingDbDecision.Kept, FeedbackDbRules.ReasonNotBetter, 3, 4, 2, 2, 2, 0, 1, 1, 2, 0, 1, 1),
            new RetrainingRow(77, RetrainingDbState.Failed, RetrainingDbTrigger.Admin, 12, started, started.AddMinutes(3), "Admin.User", null, "training_out_of_memory", 3, null, null, null, null, null, null, null, null, null, null, null),
        ]);

        var result = await _service.ListAsync(ProjectId);

        Assert.Equal(DatasetStatus.Done, result.Status);
        var done = result.Items[0];
        Assert.Equal((RetrainingState.Done, RetrainingTrigger.Threshold, RetrainingDecision.Kept, RetrainingKeptReason.NotBetter), (done.State, done.Trigger, done.Decision, done.KeptReason));
        Assert.Equal(0.75, done.Champion!.Accuracy!.Value.Value);
        Assert.Equal(0.75, done.Challenger!.Accuracy!.Value.Value);
        var failed = result.Items[1];
        Assert.Equal(RetrainingState.Failed, failed.State);
        Assert.Equal("training_out_of_memory", failed.ReasonCode);
        Assert.Null(failed.Champion);
    }

    [Fact]
    public async Task A_history_row_whose_numbers_do_not_add_up_breaks_the_contract()
    {
        var started = new DateTime(2026, 2, 1, 8, 0, 0, DateTimeKind.Utc);
        _feedback.ListResult = new RetrainingListRecord(FeedbackDbStatus.Done,
        [
            new RetrainingRow(78, RetrainingDbState.Done, RetrainingDbTrigger.Admin, 50, started, started, "Admin.User", RetrainingDbDecision.Promoted, null, 3, 4, 2, 2, 2, 0, 1, 1, 2, 1, 1, 1),
        ]);

        await Assert.ThrowsAsync<DataAccessException>(() => _service.ListAsync(ProjectId));
    }

    [Fact]
    public async Task The_history_needs_an_administrator()
    {
        SessionContext.Zero(_session.SignIn(new AuthenticatedUser(2, "Op", Role.Operator), FakeAuthRepository.NewToken()));

        Assert.Equal(DatasetStatus.NotAuthorized, (await _service.ListAsync(ProjectId)).Status);
        Assert.Empty(_feedback.Calls);
    }

    // ----- small rules

    [Theory]
    [InlineData(TrainingStatus.OutOfMemory, "training_out_of_memory")]
    [InlineData(TrainingStatus.Failed, "training_failed")]
    [InlineData(TrainingStatus.NotEnoughData, "training_not_enough_data")]
    public void A_training_status_becomes_a_reason_code(TrainingStatus status, string code)
    {
        Assert.Equal(code, RetrainingService.TrainingReason(status));
        Assert.True(RetrainingService.IsReasonCode(code));
    }

    [Fact]
    public void Every_reason_code_fits_the_column()
    {
        foreach (var status in Enum.GetValues<TrainingStatus>())
        {
            Assert.True(RetrainingService.IsReasonCode(RetrainingService.TrainingReason(status)), status.ToString());
        }

        Assert.False(RetrainingService.IsReasonCode("Has Space"));
        Assert.False(RetrainingService.IsReasonCode(new string('a', 41)));
    }
}
