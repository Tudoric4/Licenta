using System.Text.Json;
using Licenta.Core.Auth;
using Licenta.Core.Data;
using Licenta.Core.Dataset;
using Licenta.Core.Evaluation;
using Licenta.Core.Ml;
using Licenta.Tests.Dataset;
using Licenta.Tests.Fakes;

namespace Licenta.Tests.Evaluation;

public sealed class DatasetEvaluationServiceTests : IDisposable
{
    private static readonly AuthenticatedUser Admin = new(1, "Admin.User", Role.Admin);
    private static readonly Guid StorageKey = Guid.Parse("0f8fad5b-d9cb-469f-a165-70867728950e");

    private readonly List<string> _journal = [];
    private readonly FakeDatasetRepository _datasets;
    private readonly FakeEvaluationRepository _evaluations;
    private readonly FakeMlClient _ml = new();
    private readonly SessionContext _session = new();
    private readonly ListLoggerProvider _logs = new();
    private readonly DatasetEvaluationService _service;
    private ProjectInfo _project = TestData.Project(7, 20, storageKey: StorageKey);

    public DatasetEvaluationServiceTests()
    {
        _datasets = new FakeDatasetRepository(_journal);
        _evaluations = new FakeEvaluationRepository(_journal);
        _service = new DatasetEvaluationService(_datasets, _evaluations, _ml, _session, _logs.CreateLogger<DatasetEvaluationService>());
        _session.SignIn(Admin, FakeAuthRepository.NewToken());
    }

    public void Dispose() => _logs.Dispose();

    // ----- helpers -----

    private sealed class RecordingProgress : IProgress<EvaluationProgress>
    {
        public List<EvaluationProgress> Reports { get; } = [];

        public Action<EvaluationProgress>? OnReport { get; set; }

        public void Report(EvaluationProgress value)
        {
            Reports.Add(value);
            OnReport?.Invoke(value);
        }
    }

    private static MlJob Succeeded(EvaluationReport report) =>
        FakeMlClient.Job(MlJobState.Succeeded, 1, null, JsonDocument.Parse(EvaluationReportJson.Serialize(report)).RootElement.Clone(), MlApi.DatasetEvaluationJob);

    private static MlJob SucceededWith(string json) =>
        FakeMlClient.Job(MlJobState.Succeeded, 1, null, JsonDocument.Parse(json).RootElement.Clone(), MlApi.DatasetEvaluationJob);

    private static List<DatasetImage> Images(int count) =>
        [.. Enumerable.Range(1, count).Select(i => TestData.Image(i, i % 3 == 0 ? ImageLabel.Ok : ImageLabel.Defect, i % 5 == 0 ? DatasetSplit.Test : DatasetSplit.Train, projectId: 7))];

    /// <summary>Prepares what the database fakes return for a project with this many images, and a job that answers with a valid report.</summary>
    private void Seed(int count = 3, EvaluationReport? report = null, ProjectInfo? project = null, IEnumerable<DatasetImage>? images = null)
    {
        _project = project ?? TestData.Project(7, 20, storageKey: StorageKey, images: count);
        var list = images?.ToList() ?? Images(count);
        _datasets.ProjectsResult = new ProjectListRecord(DatasetDbStatus.Done, [_project]);
        _datasets.DefectTypesResult = new DefectTypeListRecord(DatasetDbStatus.Done, [TestData.Type(1, 1, "Scratch", projectId: 7)]);
        _datasets.Images.Clear();
        _datasets.Images.AddRange(list);
        _ml.JobStates.Clear();
        _ml.JobStates.Add(Succeeded(report ?? TestReports.Report(images: list.Count)));
    }

    private void AssertTokensZeroed()
    {
        var tokens = _datasets.ReceivedTokens.Concat(_evaluations.ReceivedTokens).ToList();
        Assert.NotEmpty(tokens);
        Assert.All(tokens, token => Assert.All(token, b => Assert.Equal(0, b)));
    }

    private void AssertNothingSavedAndNoJob()
    {
        Assert.Empty(_evaluations.Saved);
        Assert.DoesNotContain(_ml.Calls, c => c.StartsWith(nameof(IMlClient.RunJobAsync), StringComparison.Ordinal));
    }

    private static EvaluationStatus ExpectedRead(DatasetDbStatus status) => status switch
    {
        DatasetDbStatus.Unauthorized => EvaluationStatus.NotAuthorized,
        DatasetDbStatus.NotFound => EvaluationStatus.NotFound,
        DatasetDbStatus.Archived => EvaluationStatus.Archived,
        _ => EvaluationStatus.Failed,
    };

    // ===== happy path =====

    [Fact]
    public void Images_of_one_near_duplicate_group_get_the_same_group_number()
    {
        var shared = Guid.NewGuid();
        DatasetImage[] images =
        [
            TestData.Image(1, ImageLabel.Ok, group: shared),
            TestData.Image(2, ImageLabel.Ok),
            TestData.Image(3, ImageLabel.Defect, group: shared),
            TestData.Image(4, ImageLabel.Ok),
        ];
        var snapshot = new DatasetSnapshot(TestData.Project(1), [], images, new byte[32]);

        using var parameters = DatasetEvaluationService.BuildParameters(snapshot);

        // Numbered in order of first appearance; the key itself never leaves the application.
        Assert.Equal([1, 2, 1, 3], parameters.RootElement.GetProperty("images").EnumerateArray().Select(i => i.GetProperty("group").GetInt32()));
        Assert.DoesNotContain(shared.ToString("N"), parameters.RootElement.GetRawText(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task An_evaluation_reads_the_dataset_between_two_stamps_runs_the_job_and_stores_the_report()
    {
        var roi = new RegionOfInterest(0, 0, 5000, 10000);
        var maskKey = Guid.NewGuid();
        var images = new List<DatasetImage>
        {
            TestData.Image(1, ImageLabel.Ok, DatasetSplit.Train, projectId: 7) with { Width = 1600, Height = 1200 },
            TestData.Image(2, ImageLabel.Defect, DatasetSplit.Train, maskKey: maskKey, projectId: 7) with { Width = 800, Height = 600 },
            TestData.Image(3, ImageLabel.Defect, DatasetSplit.Test, projectId: 7) with { Width = 800, Height = 600 },
            TestData.Image(4, ImageLabel.Ok, DatasetSplit.Test, maskKey: Guid.NewGuid(), projectId: 7) with { Width = 800, Height = 600 },
        };
        var report = TestReports.Report(
            [TestReports.Finding("blurry_images", imageIds: [2, 3]), TestReports.Finding("too_few_ok_images", FindingSeverity.Error, EvaluationGroup.Quantity)],
            images: 4,
            durationSeconds: 12.346);
        Seed(project: TestData.Project(7, 20, roi, images: 4, storageKey: StorageKey) with { Thresholds = new QualityThresholds(50, 12, 995) }, images: images, report: report);
        _datasets.DefectTypesResult = new DefectTypeListRecord(DatasetDbStatus.Done, [TestData.Type(1, 1, "Scratch", projectId: 7), TestData.Type(2, 2, "Dent", active: false, projectId: 7)]);
        _evaluations.StampHandler = _ => new DatasetStampRecord(DatasetDbStatus.Done, FakeEvaluationRepository.StampOf(5));
        _evaluations.SaveResult = new SaveEvaluationRecord(DatasetDbStatus.Done, 777);

        var result = await _service.EvaluateAsync(7);

        Assert.Equal(EvaluationStatus.Done, result.Status);
        Assert.Equal(777, result.EvaluationId);
        Assert.NotNull(result.Report);
        TestReports.AssertEqual(report, result.Report);

        // The order of the reads: stamp, project, types, images, stamp again, and only then the save.
        Assert.Equal(
            [
                "evaluations:GetDatasetStampAsync",
                "repo:ListProjectsAsync",
                "repo:ListDefectTypesAsync",
                "repo:ListImagesAsync",
                "evaluations:GetDatasetStampAsync",
                "evaluations:SaveEvaluationAsync",
            ],
            _journal);
        Assert.True(_datasets.LastIncludeArchived);
        Assert.Equal([(0L, DatasetRules.ImagePageSize)], _datasets.PageRequests);

        // The job.
        Assert.Equal(["RunJobAsync:dataset_evaluation"], _ml.Calls);
        var parameters = Assert.Single(_ml.JobParameters);
        Assert.Equal(["thresholds", "defect_types", "images"], parameters.EnumerateObject().Select(p => p.Name));

        var thresholds = parameters.GetProperty("thresholds");
        Assert.Equal(50, thresholds.GetProperty("min_ok_images").GetInt32());
        Assert.Equal(12, thresholds.GetProperty("min_images_per_defect_type").GetInt32());
        Assert.Equal(600, thresholds.GetProperty("min_test_images").GetInt32());
        Assert.Equal(995, thresholds.GetProperty("target_permille").GetInt32());

        var types = parameters.GetProperty("defect_types").EnumerateArray().ToList();
        Assert.Equal(2, types.Count);
        Assert.Equal((1, true), (types[0].GetProperty("class_index").GetInt32(), types[0].GetProperty("active").GetBoolean()));
        Assert.Equal((2, false), (types[1].GetProperty("class_index").GetInt32(), types[1].GetProperty("active").GetBoolean()));

        var sent = parameters.GetProperty("images").EnumerateArray().ToList();
        Assert.Equal([1L, 2L, 3L, 4L], sent.Select(i => i.GetProperty("id").GetInt64()));
        Assert.Equal(["ok", "defect", "defect", "ok"], sent.Select(i => i.GetProperty("label").GetString()));
        Assert.Equal(["train", "train", "test", "test"], sent.Select(i => i.GetProperty("split").GetString()));
        for (var i = 0; i < 4; i++)
        {
            Assert.Equal($"projects/{StorageKey:N}/work/{images[i].FileKey:N}.png", sent[i].GetProperty("path").GetString());
        }

        // A mask only for a defect picture that has one; a stale key on an OK picture is not sent.
        Assert.Equal($"projects/{StorageKey:N}/masks/{maskKey:N}.png", sent[1].GetProperty("mask_path").GetString());
        Assert.Equal(JsonValueKind.Null, sent[0].GetProperty("mask_path").ValueKind);
        Assert.Equal(JsonValueKind.Null, sent[2].GetProperty("mask_path").ValueKind);
        Assert.Equal(JsonValueKind.Null, sent[3].GetProperty("mask_path").ValueKind);

        // Left half of 1600 x 1200 is 800 x 1200, placed 341 x 512 and centred; of 800 x 600 it is 400 x 600 in the same place.
        Assert.Equal((800, 1200), (sent[0].GetProperty("source_width").GetInt32(), sent[0].GetProperty("source_height").GetInt32()));
        Assert.Equal([85, 0, 341, 512], sent[0].GetProperty("content").EnumerateArray().Select(v => v.GetInt32()));
        Assert.Equal((400, 600), (sent[1].GetProperty("source_width").GetInt32(), sent[1].GetProperty("source_height").GetInt32()));
        Assert.Equal([85, 0, 341, 512], sent[1].GetProperty("content").EnumerateArray().Select(v => v.GetInt32()));

        // Every image carries the number of its near-duplicate group: positive, the same for
        // images of one group, different for different groups.
        var groupNumbers = sent.Select(i => i.GetProperty("group").GetInt32()).ToList();
        Assert.All(groupNumbers, number => Assert.True(number >= 1));
        for (var a = 0; a < 4; a++)
        {
            for (var b = 0; b < 4; b++)
            {
                Assert.Equal(images[a].GroupKey == images[b].GroupKey, groupNumbers[a] == groupNumbers[b]);
            }
        }

        // What is stored.
        var saved = Assert.Single(_evaluations.Saved);
        Assert.Equal(7, saved.ProjectId);
        Assert.Equal(FakeEvaluationRepository.StampOf(5), saved.DatasetStamp);
        Assert.Equal(report.Score, saved.Score);
        Assert.Equal(EvaluationDbVerdict.Red, saved.Verdict);
        Assert.Equal(1, saved.ErrorCount);
        Assert.Equal(1, saved.WarningCount);
        Assert.Equal(12346, saved.DurationMs);
        Assert.Equal("0.5.0", saved.EngineVersion);
        var stored = EvaluationReportJson.TryParse(saved.Report);
        Assert.NotNull(stored);
        TestReports.AssertEqual(result.Report, stored);

        AssertTokensZeroed();
    }

    [Fact]
    public async Task Without_a_progress_sink_the_evaluation_runs_all_the_same()
    {
        Seed();

        var result = await _service.EvaluateAsync(7, null);

        Assert.Equal(EvaluationStatus.Done, result.Status);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task The_verdict_is_stored_with_its_own_value(int kind)
    {
        var expected = kind switch { 0 => EvaluationDbVerdict.Green, 1 => EvaluationDbVerdict.Yellow, _ => EvaluationDbVerdict.Red };
        var severity = kind switch { 0 => FindingSeverity.Info, 1 => FindingSeverity.Warning, _ => FindingSeverity.Error };
        Seed(report: TestReports.Report([TestReports.Finding(severity: severity)], images: 3, score: kind == 0 ? 100 : 40));

        var result = await _service.EvaluateAsync(7);

        Assert.Equal(EvaluationStatus.Done, result.Status);
        Assert.Equal(expected, Assert.Single(_evaluations.Saved).Verdict);
        Assert.Equal(kind == 2 ? 1 : 0, _evaluations.Saved[0].ErrorCount);
        Assert.Equal(kind == 1 ? 1 : 0, _evaluations.Saved[0].WarningCount);
    }

    [Fact]
    public async Task The_images_are_read_page_by_page_until_a_short_page()
    {
        Seed(1250);

        var result = await _service.EvaluateAsync(7);

        Assert.Equal(EvaluationStatus.Done, result.Status);
        Assert.Equal([(0L, 500), (500L, 500), (1000L, 500)], _datasets.PageRequests);
        var sent = _ml.JobParameters[0].GetProperty("images").EnumerateArray().Select(i => i.GetProperty("id").GetInt64()).ToList();
        Assert.Equal(Enumerable.Range(1, 1250).Select(i => (long)i), sent);
    }

    [Fact]
    public async Task A_dataset_of_exactly_one_page_is_followed_by_one_empty_page()
    {
        Seed(500);

        var result = await _service.EvaluateAsync(7);

        Assert.Equal(EvaluationStatus.Done, result.Status);
        Assert.Equal([(0L, 500), (500L, 500)], _datasets.PageRequests);
    }

    [Fact]
    public async Task A_dataset_without_images_is_still_evaluated()
    {
        Seed(0);

        var result = await _service.EvaluateAsync(7);

        Assert.Equal(EvaluationStatus.Done, result.Status);
        Assert.Empty(_ml.JobParameters[0].GetProperty("images").EnumerateArray());
    }

    [Fact]
    public async Task A_page_that_does_not_move_forward_is_a_data_access_error()
    {
        Seed(0);
        _datasets.ListImagesHandler = (_, size) => new ImagePageRecord(DatasetDbStatus.Done, [.. Enumerable.Range(1, size).Select(i => TestData.Image(i, projectId: 7))]);

        await Assert.ThrowsAsync<DataAccessException>(() => _service.EvaluateAsync(7));

        AssertNothingSavedAndNoJob();
        AssertTokensZeroed();
    }

    // ===== who may evaluate =====

    [Fact]
    public async Task Without_an_administrator_nothing_is_called()
    {
        Seed();
        _session.SignOut();
        _session.SignIn(new AuthenticatedUser(2, "Operator.User", Role.Operator), FakeAuthRepository.NewToken());

        var result = await _service.EvaluateAsync(7);

        Assert.Equal(new EvaluationRunResult(EvaluationStatus.NotAuthorized, null, null), result);
        Assert.Empty(_datasets.Calls);
        Assert.Empty(_evaluations.Calls);
        Assert.Empty(_ml.Calls);
    }

    [Fact]
    public async Task Without_a_session_nothing_is_called()
    {
        Seed();
        _session.SignOut();

        var result = await _service.EvaluateAsync(7);

        Assert.Equal(EvaluationStatus.NotAuthorized, result.Status);
        Assert.Empty(_datasets.Calls);
        Assert.Empty(_evaluations.Calls);
        Assert.Empty(_ml.Calls);
    }

    // ===== what each database answer means, at each step =====

    public static TheoryData<string, int> ReadFailures()
    {
        var data = new TheoryData<string, int>();
        foreach (var step in new[] { "stamp", "projects", "types", "images", "later page", "second stamp" })
        {
            foreach (var status in new[]
            {
                DatasetDbStatus.Unauthorized, DatasetDbStatus.InvalidInput, DatasetDbStatus.Duplicate,
                DatasetDbStatus.NotFound, DatasetDbStatus.Conflict, DatasetDbStatus.Archived, (DatasetDbStatus)42,
            })
            {
                data.Add(step, (int)status);
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(ReadFailures))]
    public async Task A_refusal_while_reading_ends_the_evaluation_with_the_matching_status(string step, int statusValue)
    {
        var status = (DatasetDbStatus)statusValue;
        Seed(step == "later page" ? 700 : 3);
        switch (step)
        {
            case "stamp":
                _evaluations.StampStatus = status;
                break;
            case "projects":
                _datasets.ProjectsResult = new ProjectListRecord(status, []);
                break;
            case "types":
                _datasets.DefectTypesResult = new DefectTypeListRecord(status, []);
                break;
            case "images":
                _datasets.ImagesStatus = status;
                break;
            case "later page":
                var images = Images(700);
                _datasets.ListImagesHandler = (after, _) => after == 0
                    ? new ImagePageRecord(DatasetDbStatus.Done, images.Take(500).ToList())
                    : new ImagePageRecord(status, []);
                break;
            case "second stamp":
                _evaluations.StampHandler = n => n == 1
                    ? new DatasetStampRecord(DatasetDbStatus.Done, FakeEvaluationRepository.StampOf(1))
                    : new DatasetStampRecord(status, null);
                break;
        }

        var result = await _service.EvaluateAsync(7);

        Assert.Equal(new EvaluationRunResult(ExpectedRead(status), null, null), result);
        AssertNothingSavedAndNoJob();
        AssertTokensZeroed();
    }

    [Fact]
    public async Task A_project_missing_from_the_list_is_not_found()
    {
        Seed();
        _datasets.ProjectsResult = new ProjectListRecord(DatasetDbStatus.Done, [TestData.Project(8)]);

        var result = await _service.EvaluateAsync(7);

        Assert.Equal(EvaluationStatus.NotFound, result.Status);
        Assert.DoesNotContain("ListDefectTypesAsync", _datasets.Calls);
        AssertNothingSavedAndNoJob();
        AssertTokensZeroed();
    }

    [Fact]
    public async Task An_archived_project_is_not_evaluated()
    {
        Seed(project: TestData.Project(7, archived: true, images: 3, storageKey: StorageKey));

        var result = await _service.EvaluateAsync(7);

        Assert.Equal(EvaluationStatus.Archived, result.Status);
        Assert.DoesNotContain("ListImagesAsync", _datasets.Calls);
        AssertNothingSavedAndNoJob();
        AssertTokensZeroed();
    }

    [Fact]
    public async Task A_project_with_more_images_than_the_limit_is_refused_before_any_image_is_read()
    {
        Seed(project: TestData.Project(7, images: EvaluationLimits.MaxImages + 1, storageKey: StorageKey));

        var result = await _service.EvaluateAsync(7);

        Assert.Equal(EvaluationStatus.TooManyImages, result.Status);
        Assert.Empty(_datasets.PageRequests);
        Assert.DoesNotContain("ListDefectTypesAsync", _datasets.Calls);
        AssertNothingSavedAndNoJob();
        AssertTokensZeroed();
    }

    [Fact]
    public async Task A_listing_that_runs_past_the_limit_stops_the_evaluation_even_if_the_counts_said_otherwise()
    {
        Seed(project: TestData.Project(7, images: 10, storageKey: StorageKey));
        var next = 1;
        _datasets.ListImagesHandler = (_, size) => new ImagePageRecord(DatasetDbStatus.Done, [.. Enumerable.Range(0, size).Select(_ => TestData.Image(next++, projectId: 7))]);

        var result = await _service.EvaluateAsync(7);

        Assert.Equal(EvaluationStatus.TooManyImages, result.Status);
        Assert.Equal(EvaluationLimits.MaxImages / DatasetRules.ImagePageSize + 1, _datasets.PageRequests.Count);
        AssertNothingSavedAndNoJob();
    }

    [Fact]
    public async Task A_project_at_the_limit_is_accepted()
    {
        Seed(project: TestData.Project(7, images: EvaluationLimits.MaxImages, storageKey: StorageKey), images: Images(3));

        var result = await _service.EvaluateAsync(7);

        Assert.Equal(EvaluationStatus.Done, result.Status);
    }

    // ===== a dataset that changes while it is read =====

    [Fact]
    public async Task The_dataset_is_read_again_when_the_stamp_changed_and_the_second_reading_is_the_one_used()
    {
        Seed();
        var changed = FakeEvaluationRepository.StampOf(9);
        _evaluations.StampHandler = n => new DatasetStampRecord(DatasetDbStatus.Done, n == 1 ? FakeEvaluationRepository.StampOf(1) : changed);

        var result = await _service.EvaluateAsync(7);

        Assert.Equal(EvaluationStatus.Done, result.Status);
        Assert.Equal(4, _evaluations.StampRequests);
        Assert.Equal(2, _datasets.Calls.Count(c => c == "ListProjectsAsync"));
        Assert.Equal(2, _datasets.Calls.Count(c => c == "ListDefectTypesAsync"));
        Assert.Equal(2, _datasets.PageRequests.Count);
        Assert.Equal(changed, Assert.Single(_evaluations.Saved).DatasetStamp);
        Assert.Single(_ml.JobParameters);
        AssertTokensZeroed();
    }

    [Fact]
    public async Task The_third_reading_may_still_succeed()
    {
        Seed();
        _evaluations.StampHandler = n => new DatasetStampRecord(DatasetDbStatus.Done, FakeEvaluationRepository.StampOf((byte)(n <= 4 ? n : 5)));

        var result = await _service.EvaluateAsync(7);

        Assert.Equal(EvaluationStatus.Done, result.Status);
        Assert.Equal(6, _evaluations.StampRequests);
        Assert.Equal(FakeEvaluationRepository.StampOf(5), Assert.Single(_evaluations.Saved).DatasetStamp);
    }

    [Fact]
    public async Task A_dataset_that_keeps_changing_gives_dataset_changed_after_the_attempts_are_used_up()
    {
        Seed();
        _evaluations.StampHandler = n => new DatasetStampRecord(DatasetDbStatus.Done, FakeEvaluationRepository.StampOf((byte)n));

        var result = await _service.EvaluateAsync(7);

        Assert.Equal(new EvaluationRunResult(EvaluationStatus.DatasetChanged, null, null), result);
        Assert.Equal(DatasetEvaluationService.MaxReadAttempts * 2, _evaluations.StampRequests);
        Assert.Equal(3, DatasetEvaluationService.MaxReadAttempts);
        AssertNothingSavedAndNoJob();
        AssertTokensZeroed();
    }

    [Theory]
    [InlineData("first missing")]
    [InlineData("first short")]
    [InlineData("first long")]
    [InlineData("second missing")]
    [InlineData("second short")]
    [InlineData("second long")]
    public async Task A_stamp_that_is_missing_or_has_the_wrong_length_is_a_data_access_error(string which)
    {
        Seed();
        byte[]? Bad() => which.EndsWith("missing", StringComparison.Ordinal) ? null : new byte[which.EndsWith("short", StringComparison.Ordinal) ? 31 : 33];
        _evaluations.StampHandler = n =>
            new DatasetStampRecord(DatasetDbStatus.Done, (n == 1) == which.StartsWith("first", StringComparison.Ordinal) ? Bad() : FakeEvaluationRepository.StampOf(1));

        await Assert.ThrowsAsync<DataAccessException>(() => _service.EvaluateAsync(7));

        AssertNothingSavedAndNoJob();
        AssertTokensZeroed();
    }

    // ===== the job =====

    [Theory]
    [InlineData(MlJobState.Failed)]
    [InlineData(MlJobState.Cancelled)]
    [InlineData(MlJobState.Running)]
    [InlineData(MlJobState.Queued)]
    public async Task A_job_that_did_not_succeed_is_a_failed_evaluation(MlJobState state)
    {
        Seed();
        _ml.JobStates.Clear();
        _ml.JobStates.Add(FakeMlClient.Job(state, 0.5, "checking", null, MlApi.DatasetEvaluationJob));

        var result = await _service.EvaluateAsync(7);

        Assert.Equal(new EvaluationRunResult(EvaluationStatus.Failed, null, null), result);
        Assert.Empty(_evaluations.Saved);
        Assert.Contains(_logs.Entries, e => e.EventId.Id == 5033 && e.Text.Contains(state.ToString(), StringComparison.Ordinal));
        AssertTokensZeroed();
    }

    [Fact]
    public async Task A_succeeded_job_without_a_result_is_a_failed_evaluation()
    {
        Seed();
        _ml.JobStates.Clear();
        _ml.JobStates.Add(FakeMlClient.Job(MlJobState.Succeeded, 1, null, null, MlApi.DatasetEvaluationJob));

        var result = await _service.EvaluateAsync(7);

        Assert.Equal(EvaluationStatus.Failed, result.Status);
        Assert.Empty(_evaluations.Saved);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("[]")]
    [InlineData("\"report\"")]
    [InlineData("null")]
    public async Task A_result_that_is_not_a_valid_report_is_an_invalid_response(string json)
    {
        Seed();
        _ml.JobStates.Clear();
        _ml.JobStates.Add(SucceededWith(json));

        var exception = await Assert.ThrowsAsync<MlServerException>(() => _service.EvaluateAsync(7));

        Assert.Equal(MlErrorKind.InvalidResponse, exception.Kind);
        Assert.Empty(_evaluations.Saved);
        AssertTokensZeroed();
    }

    [Fact]
    public async Task A_report_that_contradicts_itself_is_an_invalid_response()
    {
        Seed();
        _ml.JobStates.Clear();
        _ml.JobStates.Add(SucceededWith(TestReports.ApiExample));

        var exception = await Assert.ThrowsAsync<MlServerException>(() => _service.EvaluateAsync(7));

        Assert.Equal(MlErrorKind.InvalidResponse, exception.Kind);
        Assert.Empty(_evaluations.Saved);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(4)]
    [InlineData(0)]
    public async Task A_report_about_another_number_of_images_than_the_one_sent_is_an_invalid_response(int claimed)
    {
        Seed(3, TestReports.Report(images: claimed));

        var exception = await Assert.ThrowsAsync<MlServerException>(() => _service.EvaluateAsync(7));

        Assert.Equal(MlErrorKind.InvalidResponse, exception.Kind);
        Assert.Empty(_evaluations.Saved);
        AssertTokensZeroed();
    }

    [Theory]
    [InlineData(MlErrorKind.Busy)]
    [InlineData(MlErrorKind.NotInstalled)]
    [InlineData(MlErrorKind.Unavailable)]
    [InlineData(MlErrorKind.Timeout)]
    public async Task A_failure_of_the_server_is_not_hidden_and_nothing_is_stored(MlErrorKind kind)
    {
        Seed();
        _ml.JobFailure = new MlServerException(kind);

        var exception = await Assert.ThrowsAsync<MlServerException>(() => _service.EvaluateAsync(7));

        Assert.Equal(kind, exception.Kind);
        Assert.Empty(_evaluations.Saved);
        Assert.Equal(2, _evaluations.StampRequests);
        AssertTokensZeroed();
    }

    // ===== saving =====

    [Theory]
    [InlineData((int)DatasetDbStatus.Conflict, EvaluationStatus.DatasetChanged)]
    [InlineData((int)DatasetDbStatus.Unauthorized, EvaluationStatus.NotAuthorized)]
    [InlineData((int)DatasetDbStatus.NotFound, EvaluationStatus.NotFound)]
    [InlineData((int)DatasetDbStatus.Archived, EvaluationStatus.Archived)]
    [InlineData((int)DatasetDbStatus.InvalidInput, EvaluationStatus.Failed)]
    [InlineData((int)DatasetDbStatus.Duplicate, EvaluationStatus.Failed)]
    [InlineData(42, EvaluationStatus.Failed)]
    public async Task What_the_database_answers_to_the_save_decides_how_the_evaluation_ends(int savedValue, EvaluationStatus expected)
    {
        var saved = (DatasetDbStatus)savedValue;
        Seed();
        _evaluations.SaveResult = new SaveEvaluationRecord(saved, null);

        var result = await _service.EvaluateAsync(7);

        Assert.Equal(new EvaluationRunResult(expected, null, null), result);
        Assert.Single(_evaluations.Saved);
        AssertTokensZeroed();
    }

    [Fact]
    public async Task A_save_that_is_done_without_an_id_is_a_data_access_error()
    {
        Seed();
        _evaluations.SaveResult = new SaveEvaluationRecord(DatasetDbStatus.Done, null);

        await Assert.ThrowsAsync<DataAccessException>(() => _service.EvaluateAsync(7));

        AssertTokensZeroed();
    }

    [Fact]
    public async Task A_database_exception_while_saving_reaches_the_caller_and_the_token_is_zeroed()
    {
        Seed();
        _evaluations.Exception = new DataAccessException("secret", new InvalidOperationException());
        _evaluations.ThrowOnCall = "SaveEvaluationAsync";

        await Assert.ThrowsAsync<DataAccessException>(() => _service.EvaluateAsync(7));

        AssertTokensZeroed();
    }

    [Fact]
    public async Task A_report_too_long_for_the_column_is_stored_with_fewer_image_ids_and_the_same_counts()
    {
        // 400 findings of 200 ids each: far more than the column holds, but only the ids are the problem.
        var findings = Enumerable.Range(0, 400)
            .Select(i => TestReports.Finding(
                "near_duplicates",
                imageIds: Enumerable.Range(0, 200).Select(k => 1_000_000_000L + (i * 1000L) + k),
                imageCount: 5000))
            .ToList();
        var report = TestReports.Report(findings, images: 3);
        Assert.True(EvaluationReportJson.Serialize(report).Length > EvaluationLimits.MaxReportLength);
        Seed(report: report);

        var result = await _service.EvaluateAsync(7);

        Assert.Equal(EvaluationStatus.Done, result.Status);
        var saved = Assert.Single(_evaluations.Saved);
        Assert.True(saved.Report.Length <= EvaluationLimits.MaxReportLength, $"{saved.Report.Length} characters");
        var stored = EvaluationReportJson.TryParse(saved.Report);
        Assert.NotNull(stored);
        Assert.Equal(400, stored.Findings.Count);
        Assert.All(stored.Findings, f =>
        {
            Assert.Equal(20, f.ImageIds.Count);
            Assert.Equal(5000, f.ImageCount);
        });
        Assert.Equal(report.Findings[7].ImageIds.Take(20), stored.Findings[7].ImageIds);
        Assert.Equal(report.Score, stored.Score);
        Assert.Equal(400, saved.WarningCount);

        // The caller still gets the report as the server made it.
        Assert.All(result.Report!.Findings, f => Assert.Equal(200, f.ImageIds.Count));
    }

    [Fact]
    public async Task A_report_that_does_not_fit_even_without_its_image_ids_is_not_stored()
    {
        var name = new string('a', 64);
        var values = Enumerable.Range(0, 16).Select(k => TestReports.V(name[..60] + k.ToString("D4", System.Globalization.CultureInfo.InvariantCulture), long.MaxValue - k));
        var findings = Enumerable.Range(0, 400).Select(_ => TestReports.Finding(name, values: values)).ToList();
        var report = TestReports.Report(findings, images: 3);
        Seed(report: report);

        var result = await _service.EvaluateAsync(7);

        Assert.Equal(new EvaluationRunResult(EvaluationStatus.Failed, null, null), result);
        Assert.Empty(_evaluations.Saved);
        AssertTokensZeroed();
    }

    // ===== cancellation and progress =====

    [Fact]
    public async Task Cancelling_while_the_job_runs_throws_cancellation_and_stores_nothing()
    {
        using var cancellation = new CancellationTokenSource();
        Seed();
        _ml.JobStates.Clear();
        _ml.JobStates.Add(FakeMlClient.Job(MlJobState.Running, 0.2, MlApi.StageReadingImages, null, MlApi.DatasetEvaluationJob));
        _ml.JobGate = new TaskCompletionSource();
        var progress = new RecordingProgress { OnReport = p => { if (p.Stage == EvaluationStage.ReadingImages) { cancellation.Cancel(); } } };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _service.EvaluateAsync(7, progress, cancellation.Token));

        Assert.Empty(_evaluations.Saved);
        Assert.DoesNotContain(progress.Reports, p => p.Stage == EvaluationStage.Saving);
        AssertTokensZeroed();
    }

    [Fact]
    public async Task A_token_cancelled_before_the_start_stops_the_evaluation_before_the_job()
    {
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();
        Seed();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _service.EvaluateAsync(7, null, cancellation.Token));

        AssertNothingSavedAndNoJob();
        AssertTokensZeroed();
    }

    [Fact]
    public async Task The_stages_are_reported_in_order_from_the_stages_of_the_job()
    {
        Seed();
        var report = _ml.JobStates[0];
        _ml.JobStates.Clear();
        _ml.JobStates.AddRange(
        [
            FakeMlClient.Job(MlJobState.Queued, 0, null, null, MlApi.DatasetEvaluationJob),
            FakeMlClient.Job(MlJobState.Running, 0.1, MlApi.StageReadingImages, null, MlApi.DatasetEvaluationJob),
            FakeMlClient.Job(MlJobState.Running, 0.4, MlApi.StageChecking, null, MlApi.DatasetEvaluationJob),
            FakeMlClient.Job(MlJobState.Running, 0.5, MlApi.StageLoadingModel, null, MlApi.DatasetEvaluationJob),
            FakeMlClient.Job(MlJobState.Running, 0.6, MlApi.StageExtractingFeatures, null, MlApi.DatasetEvaluationJob),
            FakeMlClient.Job(MlJobState.Running, 0.7, MlApi.StageCheckingDiversity, null, MlApi.DatasetEvaluationJob),
            FakeMlClient.Job(MlJobState.Running, 0.9, MlApi.StageEstimating, null, MlApi.DatasetEvaluationJob),
            FakeMlClient.Job(MlJobState.Running, 0.95, "a_stage_from_a_newer_server", null, MlApi.DatasetEvaluationJob),
            report,
        ]);
        var progress = new RecordingProgress();

        var result = await _service.EvaluateAsync(7, progress);

        Assert.Equal(EvaluationStatus.Done, result.Status);
        Assert.Equal(
            [
                new EvaluationProgress(EvaluationStage.Preparing, 0),
                new EvaluationProgress(EvaluationStage.StartingServer, 0),

                // Queued, no stage yet: still starting.
                new EvaluationProgress(EvaluationStage.StartingServer, 0),
                new EvaluationProgress(EvaluationStage.ReadingImages, 0.1),
                new EvaluationProgress(EvaluationStage.Checking, 0.4),
                new EvaluationProgress(EvaluationStage.LoadingModel, 0.5),
                new EvaluationProgress(EvaluationStage.ExtractingFeatures, 0.6),
                new EvaluationProgress(EvaluationStage.CheckingDiversity, 0.7),
                new EvaluationProgress(EvaluationStage.Estimating, 0.9),

                // An unknown stage keeps the last known one; the finished job is not reported (the evaluation is saved next).
                new EvaluationProgress(EvaluationStage.Estimating, 0.95),
                new EvaluationProgress(EvaluationStage.Saving, 1),
            ],
            progress.Reports);
    }

    [Fact]
    public async Task A_failure_before_the_job_reports_no_later_stage()
    {
        Seed();
        _evaluations.StampStatus = DatasetDbStatus.NotFound;
        var progress = new RecordingProgress();

        await _service.EvaluateAsync(7, progress);

        Assert.Equal([new EvaluationProgress(EvaluationStage.Preparing, 0)], progress.Reports);
    }

    // ===== the job parameters, built directly =====

    private static DatasetSnapshot Snapshot(ProjectInfo project, IReadOnlyList<DatasetImage> images, params DefectType[] types) =>
        new(project, types, images, FakeEvaluationRepository.StampOf(1));

    [Fact]
    public void Building_the_parameters_refuses_null()
    {
        Assert.Throws<ArgumentNullException>(() => DatasetEvaluationService.BuildParameters(null!));
    }

    [Fact]
    public void Paths_are_built_from_keys_and_never_from_the_names_of_the_images()
    {
        var image = TestData.Image(5, ImageLabel.Defect, maskKey: Guid.NewGuid(), name: "..\\..\\evil.png", projectId: 7);
        var project = TestData.Project(7, storageKey: StorageKey);

        using var document = DatasetEvaluationService.BuildParameters(Snapshot(project, [image]));

        var sent = document.RootElement.GetProperty("images")[0];
        Assert.Equal($"projects/{StorageKey:N}/work/{image.FileKey:N}.png", sent.GetProperty("path").GetString());
        Assert.Equal($"projects/{StorageKey:N}/masks/{image.MaskKey:N}.png", sent.GetProperty("mask_path").GetString());
        Assert.DoesNotContain("evil", document.RootElement.GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public void Without_a_region_the_content_is_the_whole_picture_fitted_in_the_square()
    {
        var image = TestData.Image(5, projectId: 7) with { Width = 1600, Height = 900 };

        using var document = DatasetEvaluationService.BuildParameters(Snapshot(TestData.Project(7), [image]));

        var sent = document.RootElement.GetProperty("images")[0];
        Assert.Equal((1600, 900), (sent.GetProperty("source_width").GetInt32(), sent.GetProperty("source_height").GetInt32()));
        Assert.Equal([0, 112, 512, 288], sent.GetProperty("content").EnumerateArray().Select(v => v.GetInt32()));
    }

    [Fact]
    public void The_source_size_never_leaves_the_range_the_server_accepts()
    {
        var tiny = TestData.Image(1, projectId: 7) with { Width = 0, Height = -4 };
        var huge = TestData.Image(2, projectId: 7) with { Width = 50_000, Height = 99_999 };

        using var document = DatasetEvaluationService.BuildParameters(Snapshot(TestData.Project(7), [tiny, huge]));

        foreach (var sent in document.RootElement.GetProperty("images").EnumerateArray())
        {
            Assert.InRange(sent.GetProperty("source_width").GetInt32(), 1, DatasetRules.MaxImageSide);
            Assert.InRange(sent.GetProperty("source_height").GetInt32(), 1, DatasetRules.MaxImageSide);
        }
    }

    // ===== listing, reading, thresholds =====

    private static EvaluationRow Row(long id, EvaluationDbVerdict verdict = EvaluationDbVerdict.Yellow, bool current = true) =>
        new(id, new DateTime(2026, 5, 1, 10, 0, 0, DateTimeKind.Utc), "Admin.User", 72, verdict, 0, 3, 380, 300, 80, 76, 12300, current);

    [Fact]
    public async Task The_history_is_listed_newest_first_as_the_database_gave_it()
    {
        _evaluations.ListResult = new EvaluationListRecord(DatasetDbStatus.Done, [Row(9, EvaluationDbVerdict.Green), Row(8, EvaluationDbVerdict.Red, current: false), Row(7)]);

        var result = await _service.ListAsync(7);

        Assert.Equal(DatasetStatus.Done, result.Status);
        Assert.Equal([9L, 8L, 7L], result.Evaluations.Select(e => e.EvaluationId));
        Assert.Equal([EvaluationVerdict.Green, EvaluationVerdict.Red, EvaluationVerdict.Yellow], result.Evaluations.Select(e => e.Verdict));
        Assert.Equal([true, false, true], result.Evaluations.Select(e => e.IsCurrent));
        var first = result.Evaluations[0];
        Assert.Equal((new DateTime(2026, 5, 1, 10, 0, 0, DateTimeKind.Utc), "Admin.User", 72, 0, 3), (first.CreatedAtUtc, first.CreatedBy, first.Score, first.ErrorCount, first.WarningCount));
        Assert.Equal((380, 300, 80, 76, 12300), (first.ImageCount, first.OkCount, first.DefectCount, first.TestCount, first.DurationMs));
        Assert.Equal(TrainingReadiness.Ready, result.Readiness);
        Assert.Equal([7], _evaluations.ListedProjects);
        AssertTokensZeroed();
    }

    [Fact]
    public async Task An_empty_history_means_not_evaluated()
    {
        var result = await _service.ListAsync(7);

        Assert.Equal(DatasetStatus.Done, result.Status);
        Assert.Empty(result.Evaluations);
        Assert.Equal(TrainingReadiness.NotEvaluated, result.Readiness);
    }

    [Theory]
    [InlineData((int)DatasetDbStatus.Unauthorized, DatasetStatus.NotAuthorized)]
    [InlineData((int)DatasetDbStatus.InvalidInput, DatasetStatus.InvalidInput)]
    [InlineData((int)DatasetDbStatus.NotFound, DatasetStatus.NotFound)]
    [InlineData((int)DatasetDbStatus.Archived, DatasetStatus.Archived)]
    [InlineData((int)DatasetDbStatus.Conflict, DatasetStatus.Conflict)]
    public async Task A_refused_listing_returns_the_status_and_no_evaluations(int dbValue, DatasetStatus expected)
    {
        var db = (DatasetDbStatus)dbValue;
        _evaluations.ListResult = new EvaluationListRecord(db, [Row(1)]);

        var result = await _service.ListAsync(7);

        Assert.Equal(expected, result.Status);
        Assert.Empty(result.Evaluations);
        AssertTokensZeroed();
    }

    [Fact]
    public async Task A_status_outside_the_contract_or_a_verdict_outside_it_is_a_data_access_error_when_listing()
    {
        _evaluations.ListResult = new EvaluationListRecord((DatasetDbStatus)42, []);
        await Assert.ThrowsAsync<DataAccessException>(() => _service.ListAsync(7));

        _evaluations.ListResult = new EvaluationListRecord(DatasetDbStatus.Done, [Row(1, (EvaluationDbVerdict)9)]);
        await Assert.ThrowsAsync<DataAccessException>(() => _service.ListAsync(7));

        AssertTokensZeroed();
    }

    [Fact]
    public async Task Listing_without_an_administrator_calls_nothing()
    {
        _session.SignOut();

        var result = await _service.ListAsync(7);

        Assert.Equal(DatasetStatus.NotAuthorized, result.Status);
        Assert.Empty(result.Evaluations);
        Assert.Empty(_evaluations.Calls);
    }

    [Fact]
    public async Task A_stored_report_is_read_back_with_its_history_entry()
    {
        var report = TestReports.Report([TestReports.Finding("blurry_images", imageIds: [3, 4])]);
        _evaluations.DetailResult = new EvaluationDetailRecord(DatasetDbStatus.Done, Row(5), 7, "0.5.0", EvaluationReportJson.Serialize(report));

        var result = await _service.GetAsync(5);

        Assert.Equal(DatasetStatus.Done, result.Status);
        Assert.Equal(5, result.Evaluation?.EvaluationId);
        Assert.NotNull(result.Report);
        TestReports.AssertEqual(report, result.Report);
        Assert.Equal([5L], _evaluations.RequestedEvaluations);
        AssertTokensZeroed();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("{}")]
    public async Task A_stored_text_that_is_not_a_valid_report_is_shown_as_unreadable_and_logged(string? text)
    {
        _evaluations.DetailResult = new EvaluationDetailRecord(DatasetDbStatus.Done, Row(5), 7, "0.5.0", text);

        var result = await _service.GetAsync(5);

        Assert.Equal(DatasetStatus.Done, result.Status);
        Assert.NotNull(result.Evaluation);
        Assert.Null(result.Report);
        Assert.Contains(_logs.Entries, e => e.EventId.Id == 5034);
        Assert.DoesNotContain("not json", _logs.AllText, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData((int)DatasetDbStatus.Unauthorized, DatasetStatus.NotAuthorized)]
    [InlineData((int)DatasetDbStatus.NotFound, DatasetStatus.NotFound)]
    [InlineData((int)DatasetDbStatus.InvalidInput, DatasetStatus.InvalidInput)]
    public async Task A_refused_read_returns_the_status_without_evaluation_or_report(int dbValue, DatasetStatus expected)
    {
        var db = (DatasetDbStatus)dbValue;
        _evaluations.DetailResult = new EvaluationDetailRecord(db, Row(5), 7, "0.5.0", EvaluationReportJson.Serialize(TestReports.Report()));

        var result = await _service.GetAsync(5);

        Assert.Equal(new EvaluationDetailResult(expected, null, null), result);
        AssertTokensZeroed();
    }

    [Fact]
    public async Task A_done_answer_without_a_row_is_a_data_access_error()
    {
        _evaluations.DetailResult = new EvaluationDetailRecord(DatasetDbStatus.Done, null, null, null, null);

        await Assert.ThrowsAsync<DataAccessException>(() => _service.GetAsync(5));

        AssertTokensZeroed();
    }

    [Fact]
    public async Task Reading_without_an_administrator_calls_nothing()
    {
        _session.SignOut();

        var result = await _service.GetAsync(5);

        Assert.Equal(new EvaluationDetailResult(DatasetStatus.NotAuthorized, null, null), result);
        Assert.Empty(_evaluations.Calls);
    }

    [Fact]
    public async Task New_thresholds_are_sent_for_the_project_and_logged_as_a_change()
    {
        var thresholds = new QualityThresholds(200, 40, 995);

        var status = await _service.SetThresholdsAsync(7, thresholds);

        Assert.Equal(DatasetStatus.Done, status);
        Assert.Equal([(7, thresholds)], _evaluations.ThresholdChanges);
        AssertTokensZeroed();
    }

    [Theory]
    [InlineData(9, 30, 990)]
    [InlineData(100001, 30, 990)]
    [InlineData(100, 4, 990)]
    [InlineData(100, 100001, 990)]
    [InlineData(100, 30, 899)]
    [InlineData(100, 30, 1000)]
    [InlineData(-1, -1, -1)]
    public async Task Invalid_thresholds_never_reach_the_database(int minOk, int minPerType, int permille)
    {
        var status = await _service.SetThresholdsAsync(7, new QualityThresholds(minOk, minPerType, permille));

        Assert.Equal(DatasetStatus.InvalidInput, status);
        Assert.Empty(_evaluations.Calls);
    }

    [Fact]
    public async Task Missing_thresholds_are_refused()
    {
        await Assert.ThrowsAsync<ArgumentNullException>(() => _service.SetThresholdsAsync(7, null!));
        Assert.Empty(_evaluations.Calls);
    }

    [Theory]
    [InlineData((int)DatasetDbStatus.Unauthorized, DatasetStatus.NotAuthorized)]
    [InlineData((int)DatasetDbStatus.InvalidInput, DatasetStatus.InvalidInput)]
    [InlineData((int)DatasetDbStatus.NotFound, DatasetStatus.NotFound)]
    [InlineData((int)DatasetDbStatus.Archived, DatasetStatus.Archived)]
    [InlineData((int)DatasetDbStatus.Conflict, DatasetStatus.Conflict)]
    public async Task Each_database_answer_to_a_change_of_thresholds_has_its_status(int dbValue, DatasetStatus expected)
    {
        var db = (DatasetDbStatus)dbValue;
        _evaluations.ThresholdsStatus = db;

        var status = await _service.SetThresholdsAsync(7, QualityThresholds.Default);

        Assert.Equal(expected, status);
        AssertTokensZeroed();
    }

    [Fact]
    public async Task A_status_outside_the_contract_while_changing_thresholds_is_a_data_access_error()
    {
        _evaluations.ThresholdsStatus = (DatasetDbStatus)42;

        await Assert.ThrowsAsync<DataAccessException>(() => _service.SetThresholdsAsync(7, QualityThresholds.Default));

        AssertTokensZeroed();
    }

    [Fact]
    public async Task Changing_thresholds_without_an_administrator_calls_nothing()
    {
        _session.SignOut();

        var status = await _service.SetThresholdsAsync(7, QualityThresholds.Default);

        Assert.Equal(DatasetStatus.NotAuthorized, status);
        Assert.Empty(_evaluations.Calls);
    }

    [Fact]
    public void Null_dependencies_are_refused()
    {
        var logger = _logs.CreateLogger<DatasetEvaluationService>();
        Assert.Throws<ArgumentNullException>(() => new DatasetEvaluationService(null!, _evaluations, _ml, _session, logger));
        Assert.Throws<ArgumentNullException>(() => new DatasetEvaluationService(_datasets, null!, _ml, _session, logger));
        Assert.Throws<ArgumentNullException>(() => new DatasetEvaluationService(_datasets, _evaluations, null!, _session, logger));
        Assert.Throws<ArgumentNullException>(() => new DatasetEvaluationService(_datasets, _evaluations, _ml, null!, logger));
        Assert.Throws<ArgumentNullException>(() => new DatasetEvaluationService(_datasets, _evaluations, _ml, _session, null!));
    }
}
