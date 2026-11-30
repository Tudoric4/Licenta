using Licenta.Core.Data;
using Licenta.Core.Dataset;
using Licenta.Core.Evaluation;
using Licenta.Core.Ml;
using Licenta.Core.Ui;
using Licenta.Core.ViewModels;
using Licenta.Tests.Dataset;
using Licenta.Tests.Evaluation;
using Licenta.Tests.Fakes;

namespace Licenta.Tests.ViewModels;

public sealed class DatasetViewModelEvaluationTests : IDisposable
{
    private readonly FakeProjectService _projects = new();
    private readonly FakeDatasetService _dataset = new();
    private readonly FakeDatasetEvaluationService _evaluation = new();
    private readonly FakeCameraService _camera = new();
    private readonly FakeFilePicker _picker = new();
    private readonly FakeDialogService _dialogs = new();
    private readonly FakeSessionGuard _guard = new();
    private readonly FakeLocalizer _localizer = new();
    private readonly ProjectSelection _selection = new();
    private readonly ViewScope _scope = new();
    private readonly ListLoggerProvider _logs = new();
    private readonly DatasetViewModel _vm;

    public DatasetViewModelEvaluationTests()
    {
        _vm = new DatasetViewModel(_projects, _dataset, _evaluation, _camera, _picker, _dialogs, _guard, _selection, _localizer, _scope, _logs.CreateLogger<DatasetViewModel>());
    }

    public void Dispose()
    {
        _vm.Dispose();
        _scope.Dispose();
        _logs.Dispose();
    }

    // ----- helpers -----

    private static EvaluationHistoryItem Item(long id, EvaluationVerdict verdict = EvaluationVerdict.Green, bool current = true) =>
        TrainingGateTests.Item(id, verdict, current, score: 60 + (int)id);

    private void Stored(params (EvaluationHistoryItem Item, EvaluationReport? Report)[] evaluations)
    {
        _evaluation.ListResult = new EvaluationHistoryResult(DatasetStatus.Done, [.. evaluations.Select(e => e.Item)]);
        foreach (var (item, report) in evaluations)
        {
            _evaluation.Details[item.EvaluationId] = new EvaluationDetailResult(DatasetStatus.Done, item, report);
        }
    }

    private async Task OpenAsync(ProjectInfo? project = null, DatasetImage[]? images = null, params DefectType[] types)
    {
        project ??= TestData.Project(1);
        _projects.ListResult = new ProjectListResult(DatasetStatus.Done, [project]);
        _projects.TypesResult = new DefectTypeListResult(DatasetStatus.Done, types.Length == 0 ? [TestData.Type(1, 1, "Scratch")] : types);
        _dataset.ListResult = new ImageListResult(DatasetStatus.Done, images ?? []);
        await _vm.OnNavigatedToAsync();
    }

    private void Select(long imageId) => _vm.SelectedImage = _vm.Images.First(i => i.ImageId == imageId);

    private void Paint()
    {
        Assert.NotNull(_vm.Mask);
        _vm.Mask.BeginStroke(1, 5);
        _vm.Mask.StrokeTo(100, 100);
        _vm.Mask.EndStroke();
    }

    private static List<string?> Changes(System.ComponentModel.INotifyPropertyChanged source)
    {
        var names = new List<string?>();
        source.PropertyChanged += (_, e) => names.Add(e.PropertyName);
        return names;
    }

    private static async Task Within(Task task) => await task.WaitAsync(TimeSpan.FromSeconds(30));

    /// <summary>Waits until a fire-and-forget load started by choosing a history entry has finished.</summary>
    private async Task SettledAsync()
    {
        for (var i = 0; i < 10_000 && _vm.IsBusy; i++)
        {
            await Task.Yield();
        }

        Assert.False(_vm.IsBusy);
    }

    private static EvaluationReport SampleReport(int score = 55) => TestReports.Report(
        [
            TestReports.Finding("too_few_ok_images", FindingSeverity.Error, EvaluationGroup.Quantity, values: [TestReports.V("have", 40), TestReports.V("need", 100), TestReports.V("missing", 60)]),
            TestReports.Finding("blurry_images", FindingSeverity.Warning, EvaluationGroup.Quality, values: [TestReports.V("count", 2)], imageIds: [1, 3]),
            TestReports.Finding("unusual_images", FindingSeverity.Info, EvaluationGroup.Diversity, values: [TestReports.V("count", 450)], imageIds: [2], imageCount: 450),
        ],
        score: Math.Min(score, 49));

    private static DatasetImage[] Four() =>
    [
        TestData.Image(1, ImageLabel.Defect),
        TestData.Image(2, ImageLabel.Ok),
        TestData.Image(3, ImageLabel.Defect),
        TestData.Image(4, ImageLabel.Ok),
    ];

    private string LocalDate(EvaluationHistoryItem item) =>
        DateTime.SpecifyKind(item.CreatedAtUtc, DateTimeKind.Utc).ToLocalTime().ToString("g", _localizer.Culture);

    // ===== loading =====

    [Fact]
    public async Task Opening_a_project_loads_its_history_and_shows_its_newest_report()
    {
        var report = SampleReport();
        Stored((Item(2, EvaluationVerdict.Red), report), (Item(1, EvaluationVerdict.Green, current: false), TestReports.Report()));

        await OpenAsync();

        Assert.Equal([1], _evaluation.ListedProjects);
        Assert.Equal([2L], _evaluation.RequestedDetails);
        Assert.Equal([2L, 1L], _vm.EvaluationHistory.Select(e => e.EvaluationId));
        Assert.Same(_vm.EvaluationHistory[0], _vm.SelectedEvaluation);
        Assert.True(_vm.HasReport);
        Assert.Equal(EvaluationVerdict.Red, _vm.ReportVerdict);
        Assert.Equal($"{TextKeys.EvalScore}|{report.Score}", _vm.ReportScoreText);
        Assert.Equal(TextKeys.EvalVerdictRed, _vm.ReportVerdictText);
        Assert.Equal(3, _vm.Findings.Count);
        Assert.Equal(TrainingReadiness.Blocked, _vm.Readiness);
        Assert.Null(_vm.ErrorMessage);
    }

    [Fact]
    public async Task The_history_lines_say_when_how_much_which_verdict_and_who()
    {
        var item = Item(2, EvaluationVerdict.Yellow);
        Stored((item, TestReports.Report()));

        await OpenAsync();

        Assert.Equal($"{TextKeys.EvalHistoryItem}|{LocalDate(item)}|{item.Score}|{TextKeys.EvalVerdictYellow}|Admin.User", _vm.EvaluationHistory[0].Text);
        Assert.Equal(_vm.EvaluationHistory[0].Text, _vm.EvaluationHistory[0].ToString());
        Assert.Equal(EvaluationVerdict.Yellow, _vm.EvaluationHistory[0].Verdict);
    }

    [Fact]
    public async Task A_project_without_evaluations_shows_no_report_and_is_not_evaluated()
    {
        await OpenAsync();

        Assert.Empty(_vm.EvaluationHistory);
        Assert.Null(_vm.SelectedEvaluation);
        Assert.False(_vm.HasReport);
        Assert.False(_vm.ShowNoFindings);
        Assert.Null(_vm.ReportVerdict);
        Assert.Equal(string.Empty, _vm.ReportVerdictText);
        Assert.Equal(string.Empty, _vm.ReportScoreText);
        Assert.Equal(string.Empty, _vm.ReportHeaderText);
        Assert.Equal(TrainingReadiness.NotEvaluated, _vm.Readiness);
        Assert.Equal(TextKeys.EvalReadinessNotEvaluated, _vm.ReadinessText);
        Assert.DoesNotContain("GetAsync", _evaluation.Calls);
    }

    [Theory]
    [InlineData(TrainingReadiness.NotEvaluated, TextKeys.EvalReadinessNotEvaluated)]
    [InlineData(TrainingReadiness.Outdated, TextKeys.EvalReadinessOutdated)]
    [InlineData(TrainingReadiness.Blocked, TextKeys.EvalReadinessBlocked)]
    [InlineData(TrainingReadiness.AllowedWithWarnings, TextKeys.EvalReadinessAllowedWithWarnings)]
    [InlineData(TrainingReadiness.Ready, TextKeys.EvalReadinessReady)]
    public async Task The_readiness_text_follows_the_newest_evaluation(TrainingReadiness expected, string key)
    {
        switch (expected)
        {
            case TrainingReadiness.Outdated:
                Stored((Item(1, EvaluationVerdict.Green, current: false), TestReports.Report()));
                break;
            case TrainingReadiness.Blocked:
                Stored((Item(1, EvaluationVerdict.Red), SampleReport()));
                break;
            case TrainingReadiness.AllowedWithWarnings:
                Stored((Item(1, EvaluationVerdict.Yellow), TestReports.Report()));
                break;
            case TrainingReadiness.Ready:
                Stored((Item(1, EvaluationVerdict.Green), TestReports.Report()));
                break;
        }

        await OpenAsync();

        Assert.Equal(expected, _vm.Readiness);
        Assert.Equal(key, _vm.ReadinessText);
    }

    [Fact]
    public void Without_a_project_the_readiness_text_is_empty()
    {
        Assert.Equal(string.Empty, _vm.ReadinessText);
        Assert.False(_vm.HasReport);
    }

    [Theory]
    [InlineData(DatasetStatus.NotAuthorized, TextKeys.ErrorNotAuthorized)]
    [InlineData(DatasetStatus.NotFound, TextKeys.DatasetErrorNotFound)]
    [InlineData(DatasetStatus.StorageFailed, TextKeys.DatasetErrorStorage)]
    [InlineData(DatasetStatus.InvalidInput, TextKeys.ErrorGeneric)]
    public async Task A_failed_history_shows_the_message_and_no_report(DatasetStatus status, string key)
    {
        _evaluation.ListResult = new EvaluationHistoryResult(status, []);

        await OpenAsync();

        Assert.Equal(key, _vm.ErrorMessage);
        Assert.Empty(_vm.EvaluationHistory);
        Assert.False(_vm.HasReport);
        Assert.Equal(TrainingReadiness.NotEvaluated, _vm.Readiness);
        Assert.Equal(status == DatasetStatus.NotAuthorized ? 1 : 0, _guard.Calls);
    }

    [Fact]
    public async Task A_report_that_cannot_be_read_back_shows_the_message_and_no_report()
    {
        _evaluation.ListResult = new EvaluationHistoryResult(DatasetStatus.Done, [Item(2)]);
        _evaluation.Details[2] = new EvaluationDetailResult(DatasetStatus.NotFound, null, null);

        await OpenAsync();

        Assert.Equal(TextKeys.DatasetErrorNotFound, _vm.ErrorMessage);
        Assert.False(_vm.HasReport);
        Assert.Single(_vm.EvaluationHistory);
        Assert.Equal(TrainingReadiness.Ready, _vm.Readiness);
    }

    [Fact]
    public async Task A_stored_report_that_is_not_valid_is_reported_as_unreadable()
    {
        var item = Item(2);
        Stored((item, null));

        await OpenAsync();

        Assert.Equal(TextKeys.EvalErrorReportUnreadable, _vm.ErrorMessage);
        Assert.False(_vm.HasReport);
        Assert.Equal(string.Empty, _vm.ReportHeaderText);
        Assert.Empty(_vm.Findings);
        Assert.False(_vm.ShowNoFindings);
        Assert.Same(_vm.EvaluationHistory[0], _vm.SelectedEvaluation);
    }

    [Fact]
    public async Task A_database_error_while_reading_the_history_is_shown_generically()
    {
        _evaluation.Exception = new DataAccessException("secret", new InvalidOperationException());
        _evaluation.ThrowOnCall = "ListAsync";

        await OpenAsync();

        Assert.Equal(TextKeys.ErrorDatabase, _vm.ErrorMessage);
        Assert.False(_vm.IsBusy);
    }

    // ===== what the report shows =====

    [Fact]
    public async Task The_findings_have_title_advice_severity_and_the_caption_of_their_images_button()
    {
        Stored((Item(2, EvaluationVerdict.Red), SampleReport()));

        await OpenAsync();

        var error = _vm.Findings[0];
        Assert.Equal($"{TextKeys.EvalFindingTooFewOkImages}|40|100", error.Title);
        Assert.Equal($"{TextKeys.EvalAdviceTooFewOkImages}|60", error.Advice);
        Assert.True(error.HasAdvice);
        Assert.Equal(TextKeys.EvalSeverityError, error.SeverityText);
        Assert.Equal(FindingSeverity.Error, error.Severity);
        Assert.False(error.HasImages);
        Assert.Null(error.ImagesText);
        Assert.Equal($"{TextKeys.EvalSeverityError}: {error.Title}", error.ToString());

        // All the images of the finding are listed: the caption counts them.
        var warning = _vm.Findings[1];
        Assert.True(warning.HasImages);
        Assert.Equal($"{TextKeys.EvalShowImages}|2", warning.ImagesText);

        // Only the first ids were kept: the caption says how many there are in all.
        var info = _vm.Findings[2];
        Assert.Equal($"{TextKeys.EvalShowImagesPartial}|1|450", info.ImagesText);
        Assert.Equal(TextKeys.EvalSeverityInfo, info.SeverityText);
    }

    [Fact]
    public async Task A_code_the_texts_do_not_know_is_listed_with_the_generic_title_and_no_advice()
    {
        Stored((Item(2, EvaluationVerdict.Yellow), TestReports.Report([TestReports.Finding("from_the_future")])));

        await OpenAsync();

        var finding = Assert.Single(_vm.Findings);
        Assert.Equal($"{TextKeys.EvalFindingUnknown}|from_the_future", finding.Title);
        Assert.Null(finding.Advice);
        Assert.False(finding.HasAdvice);
    }

    [Fact]
    public async Task Types_are_named_even_when_they_are_no_longer_active_and_the_test_share_of_the_project_is_used()
    {
        Stored((Item(2, EvaluationVerdict.Red), TestReports.Report(
        [
            TestReports.Finding("too_few_defect_images", FindingSeverity.Error, EvaluationGroup.Quantity, 2, [TestReports.V("have", 3), TestReports.V("need", 30), TestReports.V("missing", 27)]),
            TestReports.Finding("too_few_defect_images", FindingSeverity.Error, EvaluationGroup.Quantity, 9, [TestReports.V("have", 3), TestReports.V("need", 30), TestReports.V("missing", 27)]),
            TestReports.Finding("no_ok_in_test", FindingSeverity.Error, EvaluationGroup.Quantity),
        ])));

        await OpenAsync(TestData.Project(1, testPercent: 25), null, TestData.Type(1, 1, "Scratch"), TestData.Type(2, 2, "Dent", active: false));

        Assert.Equal($"{TextKeys.EvalFindingTooFewDefectImages}|Dent|3|30", _vm.Findings[0].Title);
        Assert.Equal($"{TextKeys.EvalFindingTooFewDefectImages}|{TextKeys.EvalUnknownType}|9|3|30", _vm.Findings[1].Title);
        Assert.Equal($"{TextKeys.EvalAdviceNoOkInTest}|25", _vm.Findings[2].Advice);
        Assert.Equal(["Scratch"], _vm.DefectTypes.Select(t => t.Name));
    }

    [Fact]
    public async Task A_report_without_findings_says_so()
    {
        Stored((Item(2), TestReports.Report()));

        await OpenAsync();

        Assert.True(_vm.HasReport);
        Assert.Empty(_vm.Findings);
        Assert.True(_vm.ShowNoFindings);
    }

    [Fact]
    public async Task A_report_with_findings_does_not_say_there_are_none()
    {
        Stored((Item(2, EvaluationVerdict.Yellow), TestReports.Report([TestReports.Finding()])));

        await OpenAsync();

        Assert.False(_vm.ShowNoFindings);
    }

    [Fact]
    public async Task Each_group_has_a_line_with_its_score_or_the_reason_it_did_not_run()
    {
        Stored((Item(2), TestReports.Report()));

        await OpenAsync();

        Assert.Equal(
            [
                $"{TextKeys.EvalGroupScore}|{TextKeys.EvalGroupQuantity}|80",
                $"{TextKeys.EvalGroupScore}|{TextKeys.EvalGroupQuality}|90",
                $"{TextKeys.EvalGroupNotRun}|{TextKeys.EvalGroupDiversity}|{TextKeys.EvalSkipBackbone}",
                $"{TextKeys.EvalGroupScore}|{TextKeys.EvalGroupEstimate}|60",
            ],
            _vm.GroupLines);
    }

    [Fact]
    public async Task The_learning_curve_has_a_line_per_point_and_the_target()
    {
        var estimate = new EvaluationEstimate(0.995, [new EstimatePoint(20, 0.91, 0.02), new EstimatePoint(40, 0.9449, 0.01)], EstimateTrend.Improving, 90);
        Stored((Item(2), TestReports.Report(estimate: estimate)));

        await OpenAsync();

        Assert.True(_vm.HasEstimate);
        Assert.Equal([$"{TextKeys.EvalEstimatePoint}|20|91.0", $"{TextKeys.EvalEstimatePoint}|40|94.5"], _vm.EstimateLines);
        Assert.Equal($"{TextKeys.EvalEstimateTarget}|99.5", _vm.EstimateTargetText);
    }

    [Fact]
    public async Task Without_an_estimate_there_are_no_curve_lines()
    {
        Stored((Item(2), TestReports.Report()));

        await OpenAsync();

        Assert.False(_vm.HasEstimate);
        Assert.Empty(_vm.EstimateLines);
        Assert.Equal(string.Empty, _vm.EstimateTargetText);
    }

    [Fact]
    public async Task The_header_says_when_who_how_many_images_and_whether_the_report_is_current()
    {
        var item = Item(2, EvaluationVerdict.Green);
        Stored((item, TestReports.Report()));

        await OpenAsync();

        var header = _vm.ReportHeaderText;
        Assert.StartsWith(TextKeys.CommonSentences + "|" + TextKeys.EvalReportHeader + "|" + LocalDate(item) + "|Admin.User|100|", header, StringComparison.Ordinal);
        Assert.EndsWith("|" + TextKeys.EvalStateCurrent, header, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_evaluation_the_database_calls_outdated_says_so_in_its_header()
    {
        Stored((Item(2, EvaluationVerdict.Green, current: false), TestReports.Report()));

        await OpenAsync();

        Assert.EndsWith("|" + TextKeys.EvalStateOutdated, _vm.ReportHeaderText, StringComparison.Ordinal);
    }

    // ===== running an evaluation =====

    [Fact]
    public async Task While_it_runs_the_page_is_busy_shows_the_stage_and_progress_and_disables_the_commands()
    {
        await OpenAsync(images: [TestData.Image(1)]);
        _evaluation.ProgressScript.Add(new EvaluationProgress(EvaluationStage.ReadingImages, 0.3));
        _evaluation.ProgressScript.Add(new EvaluationProgress(EvaluationStage.Checking, 0.6));
        _evaluation.EvaluateGate = new TaskCompletionSource();
        var changes = Changes(_vm);

        var run = _vm.EvaluateAsync();
        await Within(_evaluation.EvaluateStarted.Task);

        Assert.True(_vm.IsEvaluating);
        Assert.True(_vm.IsBusy);
        Assert.Equal(0.6, _vm.EvaluationProgressValue);
        Assert.Equal(TextKeys.EvalStageChecking, _vm.EvaluationStageText);
        Assert.False(_vm.IsEvaluationIndeterminate);
        Assert.Contains(nameof(DatasetViewModel.EvaluationStageText), changes);
        Assert.Contains(nameof(DatasetViewModel.IsEvaluationIndeterminate), changes);
        Assert.False(_vm.EvaluateCommand.CanExecute(null));
        Assert.False(_vm.ImportFilesCommand.CanExecute(null));
        Assert.False(_vm.ImportFolderCommand.CanExecute(null));
        Assert.False(_vm.OpenCameraCommand.CanExecute(null));
        Assert.False(_vm.RefreshCommand.CanExecute(null));
        Assert.False(_vm.CanSelectProject);
        Assert.Equal([1], _evaluation.EvaluatedProjects);

        // A second press while it runs does nothing.
        await _vm.EvaluateAsync();
        Assert.Equal([1], _evaluation.EvaluatedProjects);

        _evaluation.EvaluateGate.SetResult();
        await Within(run);

        Assert.False(_vm.IsEvaluating);
        Assert.False(_vm.IsBusy);
        Assert.Equal(0, _vm.EvaluationProgressValue);
        Assert.Equal(string.Empty, _vm.EvaluationStageText);
        Assert.True(_vm.EvaluateCommand.CanExecute(null));
        Assert.True(_vm.ImportFilesCommand.CanExecute(null));
    }

    [Theory]
    [InlineData(EvaluationStage.Preparing, true)]
    [InlineData(EvaluationStage.StartingServer, true)]
    [InlineData(EvaluationStage.ReadingImages, false)]
    [InlineData(EvaluationStage.Checking, false)]
    [InlineData(EvaluationStage.LoadingModel, false)]
    [InlineData(EvaluationStage.ExtractingFeatures, false)]
    [InlineData(EvaluationStage.CheckingDiversity, false)]
    [InlineData(EvaluationStage.Estimating, false)]
    [InlineData(EvaluationStage.Saving, true)]
    public async Task The_progress_bar_is_indeterminate_only_in_the_stages_that_cannot_be_measured(EvaluationStage stage, bool indeterminate)
    {
        await OpenAsync();
        _evaluation.ProgressScript.Add(new EvaluationProgress(stage, 0.5));
        _evaluation.EvaluateGate = new TaskCompletionSource();

        var run = _vm.EvaluateAsync();
        await Within(_evaluation.EvaluateStarted.Task);

        Assert.Equal(indeterminate, _vm.IsEvaluationIndeterminate);
        Assert.Equal(EvaluationTexts.Stage(stage), _vm.EvaluationStageText);
        Assert.Equal(0.5, _vm.EvaluationProgressValue);

        _evaluation.EvaluateGate.SetResult();
        await Within(run);
    }

    [Theory]
    [InlineData(-0.5, 0.0)]
    [InlineData(1.7, 1.0)]
    [InlineData(0.25, 0.25)]
    public async Task The_progress_value_is_kept_between_zero_and_one(double reported, double shown)
    {
        await OpenAsync();
        _evaluation.ProgressScript.Add(new EvaluationProgress(EvaluationStage.Checking, reported));
        _evaluation.EvaluateGate = new TaskCompletionSource();

        var run = _vm.EvaluateAsync();
        await Within(_evaluation.EvaluateStarted.Task);

        Assert.Equal(shown, _vm.EvaluationProgressValue);

        _evaluation.EvaluateGate.SetResult();
        await Within(run);
    }

    [Fact]
    public async Task A_finished_evaluation_is_shown_from_what_the_service_returned_and_the_history_is_read_again()
    {
        await OpenAsync(images: Four());
        var report = SampleReport();
        var fresh = Item(5, EvaluationVerdict.Red);
        _evaluation.EvaluateResult = new EvaluationRunResult(EvaluationStatus.Done, report, 5);
        _evaluation.ListResult = new EvaluationHistoryResult(DatasetStatus.Done, [fresh]);

        // What the database would give back for it is something else: it must not be what is shown.
        _evaluation.Details[5] = new EvaluationDetailResult(DatasetStatus.Done, fresh, TestReports.Report());

        await _vm.EvaluateAsync();

        Assert.Equal(["ListAsync", "EvaluateAsync", "ListAsync"], _evaluation.Calls);
        Assert.Empty(_evaluation.RequestedDetails);
        Assert.Equal([5L], _vm.EvaluationHistory.Select(e => e.EvaluationId));
        Assert.Same(_vm.EvaluationHistory[0], _vm.SelectedEvaluation);
        Assert.Equal(3, _vm.Findings.Count);
        Assert.Equal(EvaluationVerdict.Red, _vm.ReportVerdict);
        Assert.Equal($"{TextKeys.EvalScore}|{report.Score}", _vm.ReportScoreText);
        Assert.Equal(TrainingReadiness.Blocked, _vm.Readiness);
        Assert.Equal($"{TextKeys.EvalMessageDone}|{report.Score}|{TextKeys.EvalVerdictRed}", _vm.InfoMessage);
        Assert.Null(_vm.ErrorMessage);
    }

    [Fact]
    public async Task Starting_an_evaluation_clears_the_messages_of_the_page()
    {
        await OpenAsync();
        _evaluation.EvaluateResult = new EvaluationRunResult(EvaluationStatus.Failed, null, null);
        await _vm.EvaluateAsync();
        Assert.Equal(TextKeys.EvalErrorFailed, _vm.ErrorMessage);
        _evaluation.EvaluateResult = new EvaluationRunResult(EvaluationStatus.Done, TestReports.Report(), 3);
        _evaluation.ListResult = new EvaluationHistoryResult(DatasetStatus.Done, [Item(3)]);

        await _vm.EvaluateAsync();

        Assert.Null(_vm.ErrorMessage);
        Assert.NotNull(_vm.InfoMessage);
    }

    [Theory]
    [InlineData(EvaluationStatus.NotAuthorized, TextKeys.ErrorNotAuthorized, 1)]
    [InlineData(EvaluationStatus.NotFound, TextKeys.DatasetErrorNotFound, 0)]
    [InlineData(EvaluationStatus.Archived, TextKeys.DatasetErrorArchived, 0)]
    [InlineData(EvaluationStatus.DatasetChanged, TextKeys.EvalErrorDatasetChanged, 0)]
    [InlineData(EvaluationStatus.Failed, TextKeys.EvalErrorFailed, 0)]
    public async Task Each_way_an_evaluation_can_fail_has_its_message_and_shows_no_report(EvaluationStatus status, string key, int sessionChecks)
    {
        await OpenAsync();
        _evaluation.EvaluateResult = new EvaluationRunResult(status, null, null);

        await _vm.EvaluateAsync();

        Assert.Equal(key, _vm.ErrorMessage);
        Assert.Null(_vm.InfoMessage);
        Assert.False(_vm.HasReport);
        Assert.False(_vm.IsEvaluating);
        Assert.False(_vm.IsBusy);
        Assert.Equal(sessionChecks, _guard.Calls);
        Assert.Equal(["ListAsync", "EvaluateAsync"], _evaluation.Calls);
    }

    [Fact]
    public async Task Too_many_images_says_how_many_are_allowed()
    {
        await OpenAsync();
        _evaluation.EvaluateResult = new EvaluationRunResult(EvaluationStatus.TooManyImages, null, null);

        await _vm.EvaluateAsync();

        Assert.Equal($"{TextKeys.EvalErrorTooManyImages}|{EvaluationLimits.MaxImages}", _vm.ErrorMessage);
    }

    [Fact]
    public async Task A_done_answer_without_a_report_is_shown_as_a_failure()
    {
        await OpenAsync();
        _evaluation.EvaluateResult = new EvaluationRunResult(EvaluationStatus.Done, null, 3);

        await _vm.EvaluateAsync();

        Assert.Equal(TextKeys.EvalErrorFailed, _vm.ErrorMessage);
        Assert.False(_vm.HasReport);
    }

    [Fact]
    public async Task A_report_from_the_service_that_is_stored_but_cannot_be_listed_still_leaves_the_page_consistent()
    {
        await OpenAsync();
        _evaluation.EvaluateResult = new EvaluationRunResult(EvaluationStatus.Done, TestReports.Report(), 3);
        _evaluation.ListResult = new EvaluationHistoryResult(DatasetStatus.NotAuthorized, []);

        await _vm.EvaluateAsync();

        Assert.False(_vm.HasReport);
        Assert.Equal(TextKeys.ErrorNotAuthorized, _vm.ErrorMessage);
        Assert.False(_vm.IsBusy);
    }

    [Theory]
    [MemberData(nameof(ErrorKinds))]
    public async Task A_failure_of_the_ml_server_shows_the_message_of_its_kind_and_is_logged_without_details(MlErrorKind kind)
    {
        await OpenAsync();
        _evaluation.Exception = new MlServerException(kind);
        _evaluation.ThrowOnCall = "EvaluateAsync";

        await _vm.EvaluateAsync();

        Assert.Equal(TextKeys.ForMlError(kind), _vm.ErrorMessage);
        Assert.Null(_vm.InfoMessage);
        Assert.False(_vm.HasReport);
        Assert.False(_vm.IsBusy);
        Assert.False(_vm.IsEvaluating);
        Assert.Contains(_logs.Entries, e => e.EventId.Id == 5035);
    }

    public static TheoryData<MlErrorKind> ErrorKinds()
    {
        var data = new TheoryData<MlErrorKind>();
        foreach (var kind in Enum.GetValues<MlErrorKind>())
        {
            data.Add(kind);
        }

        return data;
    }

    [Fact]
    public async Task A_database_error_during_the_evaluation_is_shown_generically()
    {
        await OpenAsync();
        _evaluation.Exception = new DataAccessException("secret", new InvalidOperationException());
        _evaluation.ThrowOnCall = "EvaluateAsync";

        await _vm.EvaluateAsync();

        Assert.Equal(TextKeys.ErrorDatabase, _vm.ErrorMessage);
        Assert.False(_vm.IsEvaluating);
        Assert.False(_vm.IsBusy);
    }

    [Fact]
    public async Task Cancelling_stops_the_evaluation_says_so_and_shows_nothing_new()
    {
        Stored((Item(2, EvaluationVerdict.Yellow), TestReports.Report([TestReports.Finding()])));
        await OpenAsync();
        var shownBefore = _vm.Findings.Count;
        _evaluation.EvaluateGate = new TaskCompletionSource();
        var run = _vm.EvaluateAsync();
        await Within(_evaluation.EvaluateStarted.Task);

        _vm.CancelEvaluationCommand.Execute(null);
        await Within(run);

        Assert.True(_evaluation.LastEvaluateToken.IsCancellationRequested);
        Assert.Equal(TextKeys.EvalMessageCancelled, _vm.InfoMessage);
        Assert.Null(_vm.ErrorMessage);
        Assert.False(_vm.IsEvaluating);
        Assert.False(_vm.IsBusy);
        Assert.Equal(0, _vm.EvaluationProgressValue);
        Assert.Equal(shownBefore, _vm.Findings.Count);
        Assert.Equal([2L], _vm.EvaluationHistory.Select(e => e.EvaluationId));
        Assert.Equal(1, _evaluation.Calls.Count(c => c == "ListAsync"));
        Assert.True(_vm.EvaluateCommand.CanExecute(null));
    }

    [Fact]
    public async Task Cancelling_when_nothing_runs_does_nothing()
    {
        await OpenAsync();

        _vm.CancelEvaluationCommand.Execute(null);

        Assert.Null(_vm.InfoMessage);
        Assert.Null(_vm.ErrorMessage);
    }

    [Fact]
    public async Task Closing_the_window_stops_the_evaluation_without_a_message()
    {
        await OpenAsync();
        _evaluation.EvaluateGate = new TaskCompletionSource();
        var run = _vm.EvaluateAsync();
        await Within(_evaluation.EvaluateStarted.Task);

        _scope.Dispose();
        await Within(run);

        Assert.True(_evaluation.LastEvaluateToken.IsCancellationRequested);
        Assert.Null(_vm.InfoMessage);
        Assert.Null(_vm.ErrorMessage);
        Assert.False(_vm.IsEvaluating);
    }

    [Fact]
    public async Task Disposing_the_page_asks_a_running_evaluation_to_stop()
    {
        await OpenAsync();
        _evaluation.EvaluateGate = new TaskCompletionSource();
        var run = _vm.EvaluateAsync();
        await Within(_evaluation.EvaluateStarted.Task);

        _vm.Dispose();
        await Within(run);

        Assert.True(_evaluation.LastEvaluateToken.IsCancellationRequested);
        Assert.False(_vm.IsEvaluating);
    }

    [Fact]
    public async Task An_archived_project_cannot_be_evaluated()
    {
        await OpenAsync(TestData.Project(1, archived: true));

        Assert.False(_vm.EvaluateCommand.CanExecute(null));
        await _vm.EvaluateAsync();

        Assert.DoesNotContain("EvaluateAsync", _evaluation.Calls);
    }

    [Fact]
    public async Task Without_a_selected_project_there_is_nothing_to_evaluate()
    {
        _projects.ListResult = new ProjectListResult(DatasetStatus.Done, [TestData.Project(1), TestData.Project(2)]);
        await _vm.OnNavigatedToAsync();

        Assert.Null(_vm.SelectedProject);
        Assert.False(_vm.EvaluateCommand.CanExecute(null));
        await _vm.EvaluateAsync();

        Assert.DoesNotContain("EvaluateAsync", _evaluation.Calls);
    }

    [Fact]
    public async Task A_drawing_that_is_not_saved_is_saved_first_so_the_evaluation_sees_it()
    {
        await OpenAsync(images: [TestData.Image(1, ImageLabel.Defect)]);
        Select(1);
        Paint();
        var expected = _vm.Mask!.Pixels.ToArray();
        _evaluation.EvaluateGate = new TaskCompletionSource();

        var run = _vm.EvaluateAsync();
        await Within(_evaluation.EvaluateStarted.Task);

        // By the time the evaluation was asked, the mask was already stored.
        var (image, pixels) = Assert.Single(_dataset.SavedMasks);
        Assert.Equal(1, image.ImageId);
        Assert.Equal(expected, pixels);
        Assert.False(_vm.Mask.IsDirty);
        Assert.Null(_vm.ErrorMessage);

        _evaluation.EvaluateGate.SetResult();
        await Within(run);
    }

    [Fact]
    public async Task A_drawing_on_an_image_that_is_clean_is_not_saved_again()
    {
        await OpenAsync(images: [TestData.Image(1, ImageLabel.Defect)]);
        Select(1);

        await _vm.EvaluateAsync();

        Assert.Empty(_dataset.SavedMasks);
        Assert.Contains("EvaluateAsync", _evaluation.Calls);
    }

    [Fact]
    public async Task When_the_drawing_cannot_be_saved_the_evaluation_does_not_start()
    {
        await OpenAsync(images: [TestData.Image(1, ImageLabel.Defect)]);
        Select(1);
        Paint();
        _dataset.SaveMaskResult = new ImageUpdateResult(DatasetStatus.StorageFailed, null);

        await _vm.EvaluateAsync();

        Assert.Equal(TextKeys.DatasetErrorStorage, _vm.ErrorMessage);
        Assert.DoesNotContain("EvaluateAsync", _evaluation.Calls);
        Assert.True(_vm.Mask!.IsDirty);
        Assert.False(_vm.IsEvaluating);
        Assert.False(_vm.IsBusy);
    }

    // ===== choosing an evaluation from the history =====

    [Fact]
    public async Task Choosing_another_entry_of_the_history_loads_its_report()
    {
        var older = Item(1, EvaluationVerdict.Yellow, current: false);
        var olderReport = TestReports.Report([TestReports.Finding("blurry_images", values: [TestReports.V("count", 6)])], score: 66);
        Stored((Item(2, EvaluationVerdict.Red), SampleReport()), (older, olderReport));
        await OpenAsync();

        _vm.SelectedEvaluation = _vm.EvaluationHistory[1];
        await SettledAsync();

        Assert.Equal([2L, 1L], _evaluation.RequestedDetails);
        Assert.Equal(EvaluationVerdict.Yellow, _vm.ReportVerdict);
        Assert.Equal($"{TextKeys.EvalScore}|66", _vm.ReportScoreText);
        Assert.Equal($"{TextKeys.EvalFindingBlurryImages}|6", Assert.Single(_vm.Findings).Title);
        Assert.EndsWith("|" + TextKeys.EvalStateOutdated, _vm.ReportHeaderText, StringComparison.Ordinal);

        // The readiness is that of the newest evaluation, not of the one being looked at.
        Assert.Equal(TrainingReadiness.Blocked, _vm.Readiness);
    }

    [Fact]
    public async Task Choosing_an_entry_whose_report_is_unreadable_shows_the_message()
    {
        Stored((Item(2), TestReports.Report()), (Item(1, current: false), null));
        await OpenAsync();

        _vm.SelectedEvaluation = _vm.EvaluationHistory[1];
        await SettledAsync();

        Assert.Equal(TextKeys.EvalErrorReportUnreadable, _vm.ErrorMessage);
        Assert.False(_vm.HasReport);
    }

    [Fact]
    public async Task Choosing_the_entry_again_after_a_failure_loads_it()
    {
        Stored((Item(2), TestReports.Report()), (Item(1, current: false), TestReports.Report([TestReports.Finding()], score: 61)));
        await OpenAsync();
        _evaluation.Details[1] = new EvaluationDetailResult(DatasetStatus.NotFound, null, null);
        _vm.SelectedEvaluation = _vm.EvaluationHistory[1];
        await SettledAsync();
        Assert.Equal(TextKeys.DatasetErrorNotFound, _vm.ErrorMessage);
        Assert.False(_vm.HasReport);

        _evaluation.Details[1] = new EvaluationDetailResult(DatasetStatus.Done, Item(1, current: false), TestReports.Report([TestReports.Finding()], score: 61));
        _vm.SelectedEvaluation = _vm.EvaluationHistory[0];
        await SettledAsync();
        _vm.SelectedEvaluation = _vm.EvaluationHistory[1];
        await SettledAsync();

        Assert.True(_vm.HasReport);
        Assert.Null(_vm.ErrorMessage);
        Assert.Equal($"{TextKeys.EvalScore}|61", _vm.ReportScoreText);
    }

    // ===== showing the images of a finding =====

    [Fact]
    public async Task A_finding_shows_in_the_list_exactly_its_images_and_works_twice_in_a_row()
    {
        Stored((Item(2, EvaluationVerdict.Red), TestReports.Report(
        [
            TestReports.Finding("blurry_images", FindingSeverity.Error, imageIds: [1, 3]),
            TestReports.Finding("tiny_mask", FindingSeverity.Warning, imageIds: [2, 4]),
            TestReports.Finding("empty_mask", FindingSeverity.Warning),
            TestReports.Finding("near_duplicates", FindingSeverity.Warning, imageIds: [3, 99]),
        ])));
        await OpenAsync(images: Four());
        Assert.Equal(4, _vm.Images.Count);

        _vm.ShowFindingImages(_vm.Findings[0]);

        Assert.Equal(ImageFilter.Finding, _vm.Filter);
        Assert.Equal([1L, 3L], _vm.Images.Select(i => i.ImageId));

        // Another finding while the filter is already on: the list follows.
        _vm.ShowFindingImages(_vm.Findings[1]);

        Assert.Equal(ImageFilter.Finding, _vm.Filter);
        Assert.Equal([2L, 4L], _vm.Images.Select(i => i.ImageId));

        // Back to everything, and then the same finding again.
        _vm.Filter = ImageFilter.All;
        Assert.Equal(4, _vm.Images.Count);
        _vm.ShowFindingImages(_vm.Findings[1]);
        Assert.Equal([2L, 4L], _vm.Images.Select(i => i.ImageId));

        // An id that is not in the list (deleted since) is not shown.
        _vm.ShowFindingImages(_vm.Findings[3]);
        Assert.Equal([3L], _vm.Images.Select(i => i.ImageId));
    }

    [Fact]
    public async Task A_finding_without_images_or_nothing_at_all_leaves_the_list_alone()
    {
        Stored((Item(2, EvaluationVerdict.Yellow), TestReports.Report([TestReports.Finding("empty_mask"), TestReports.Finding("tiny_mask", imageIds: [1])])));
        await OpenAsync(images: Four());

        _vm.ShowFindingImages(_vm.Findings[0]);
        _vm.ShowFindingImages(null);

        Assert.Equal(ImageFilter.All, _vm.Filter);
        Assert.Equal(4, _vm.Images.Count);
    }

    [Fact]
    public async Task The_finding_filter_is_one_of_the_choices_and_shows_nothing_until_a_finding_is_chosen()
    {
        await OpenAsync(images: Four());

        Assert.Equal(ImageFilter.Finding, _vm.Filters[^1].Value);
        Assert.Equal(TextKeys.DatasetFilterFinding, _vm.Filters[^1].Name);
        _vm.Filter = ImageFilter.Finding;

        Assert.Empty(_vm.Images);
    }

    [Fact]
    public async Task The_selected_image_stays_selected_when_a_finding_still_includes_it()
    {
        Stored((Item(2, EvaluationVerdict.Yellow), TestReports.Report([TestReports.Finding("tiny_mask", imageIds: [1, 3])])));
        await OpenAsync(images: Four());
        Select(3);

        _vm.ShowFindingImages(_vm.Findings[0]);

        Assert.Equal(3, _vm.SelectedImage?.ImageId);
    }

    // ===== the evaluation goes out of date =====

    private async Task OpenWithCurrentEvaluationAsync(params DatasetImage[] images)
    {
        Stored((Item(2, EvaluationVerdict.Green), TestReports.Report()));
        await OpenAsync(images: images.Length == 0 ? Four() : images);
        Assert.Equal(TrainingReadiness.Ready, _vm.Readiness);
        Assert.EndsWith("|" + TextKeys.EvalStateCurrent, _vm.ReportHeaderText, StringComparison.Ordinal);
    }

    private void AssertOutdated()
    {
        Assert.Equal(TrainingReadiness.Outdated, _vm.Readiness);
        Assert.Equal(TextKeys.EvalReadinessOutdated, _vm.ReadinessText);
        Assert.EndsWith("|" + TextKeys.EvalStateOutdated, _vm.ReportHeaderText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Importing_images_makes_the_evaluation_outdated()
    {
        await OpenWithCurrentEvaluationAsync();
        _picker.Files = ["C:\\pics\\1.png"];
        _dataset.ImportResult = new ImportResult(DatasetStatus.Done, 1, 0, 0, 0, 0, Cancelled: false);
        var changes = Changes(_vm);

        await _vm.ImportFilesAsync();

        AssertOutdated();
        Assert.Contains(nameof(DatasetViewModel.Readiness), changes);
        Assert.Contains(nameof(DatasetViewModel.ReadinessText), changes);
        Assert.Contains(nameof(DatasetViewModel.ReportHeaderText), changes);
    }

    [Fact]
    public async Task An_import_that_adds_nothing_leaves_the_evaluation_current()
    {
        await OpenWithCurrentEvaluationAsync();
        _picker.Files = ["C:\\pics\\1.png"];
        _dataset.ImportResult = new ImportResult(DatasetStatus.Done, 0, 0, 0, 1, 0, Cancelled: false);

        await _vm.ImportFilesAsync();

        Assert.Equal(TrainingReadiness.Ready, _vm.Readiness);
        Assert.EndsWith("|" + TextKeys.EvalStateCurrent, _vm.ReportHeaderText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Deleting_an_image_makes_the_evaluation_outdated()
    {
        await OpenWithCurrentEvaluationAsync();
        Select(1);

        await _vm.DeleteImageAsync();

        Assert.Equal(3, _vm.Images.Count);
        AssertOutdated();
    }

    [Fact]
    public async Task Changing_the_label_of_an_image_makes_the_evaluation_outdated()
    {
        await OpenWithCurrentEvaluationAsync();
        Select(1);

        await _vm.ToggleLabelAsync();

        Assert.Equal(ImageLabel.Ok, _vm.SelectedImage?.Image.Label);
        AssertOutdated();
    }

    [Fact]
    public async Task Saving_a_mask_makes_the_evaluation_outdated()
    {
        await OpenWithCurrentEvaluationAsync();
        Select(1);
        Paint();

        await _vm.SaveMaskAsync();

        AssertOutdated();
    }

    [Fact]
    public async Task A_mask_saved_while_leaving_an_image_makes_the_evaluation_outdated()
    {
        // Found by the independent review: this path stored the mask without telling the page.
        await OpenWithCurrentEvaluationAsync();
        Select(1);
        Paint();
        _dialogs.Answer = true;

        Select(3);

        Assert.Single(_dialogs.Calls);
        Assert.Single(_dataset.SavedMasks);
        Assert.True(_vm.Images.First(i => i.ImageId == 1).IsAnnotated);
        AssertOutdated();
    }

    [Fact]
    public async Task A_drawing_discarded_while_leaving_an_image_leaves_the_evaluation_current()
    {
        await OpenWithCurrentEvaluationAsync();
        Select(1);
        Paint();
        _dialogs.Answer = false;

        Select(3);

        Assert.Single(_dialogs.Calls);
        Assert.Empty(_dataset.SavedMasks);
        Assert.Equal(TrainingReadiness.Ready, _vm.Readiness);
    }

    [Fact]
    public async Task A_change_that_failed_leaves_the_evaluation_current()
    {
        await OpenWithCurrentEvaluationAsync();
        Select(1);
        _dataset.DeleteStatus = DatasetStatus.StorageFailed;

        await _vm.DeleteImageAsync();

        Assert.Equal(TrainingReadiness.Ready, _vm.Readiness);
    }

    [Fact]
    public async Task Without_any_evaluation_a_change_leaves_the_project_not_evaluated()
    {
        await OpenAsync(images: Four());
        Select(1);

        await _vm.DeleteImageAsync();

        Assert.Equal(TrainingReadiness.NotEvaluated, _vm.Readiness);
        Assert.Equal(TextKeys.EvalReadinessNotEvaluated, _vm.ReadinessText);
    }

    [Fact]
    public async Task Refreshing_asks_the_database_again_which_decides_whether_the_evaluation_is_current()
    {
        await OpenWithCurrentEvaluationAsync();
        Select(1);
        await _vm.DeleteImageAsync();
        AssertOutdated();

        // The database says the newest evaluation is outdated for real.
        Stored((Item(2, EvaluationVerdict.Green, current: false), TestReports.Report()));
        await _vm.RefreshAsync();

        Assert.Equal(TrainingReadiness.Outdated, _vm.Readiness);
        Assert.EndsWith("|" + TextKeys.EvalStateOutdated, _vm.ReportHeaderText, StringComparison.Ordinal);

        // And a database that says current is believed again after a refresh.
        Stored((Item(2, EvaluationVerdict.Green), TestReports.Report()));
        await _vm.RefreshAsync();

        Assert.Equal(TrainingReadiness.Ready, _vm.Readiness);
        Assert.EndsWith("|" + TextKeys.EvalStateCurrent, _vm.ReportHeaderText, StringComparison.Ordinal);
    }

    // ===== another project, another language =====

    [Fact]
    public async Task Choosing_another_project_clears_the_report_and_loads_that_of_the_new_project()
    {
        _projects.ListResult = new ProjectListResult(DatasetStatus.Done, [TestData.Project(1), TestData.Project(2)]);
        _projects.TypesResult = new DefectTypeListResult(DatasetStatus.Done, [TestData.Type(1, 1, "Scratch")]);
        Stored((Item(2, EvaluationVerdict.Red), SampleReport()));
        _selection.ProjectId = 1;
        await _vm.OnNavigatedToAsync();
        Assert.True(_vm.HasReport);
        Assert.Equal(3, _vm.Findings.Count);
        ShowFindingFilter();

        _evaluation.ListResult = new EvaluationHistoryResult(DatasetStatus.Done, []);
        _vm.SelectedProject = _vm.Projects[1];
        await SettledAsync();

        Assert.Equal([1, 2], _evaluation.ListedProjects);
        Assert.False(_vm.HasReport);
        Assert.Empty(_vm.Findings);
        Assert.Empty(_vm.GroupLines);
        Assert.Empty(_vm.EvaluationHistory);
        Assert.Null(_vm.SelectedEvaluation);
        Assert.Equal(TrainingReadiness.NotEvaluated, _vm.Readiness);
        Assert.Equal(string.Empty, _vm.ReportHeaderText);
    }

    private void ShowFindingFilter() => _vm.ShowFindingImages(_vm.Findings.First(f => f.HasImages));

    [Fact]
    public async Task Choosing_no_project_clears_the_report()
    {
        _projects.ListResult = new ProjectListResult(DatasetStatus.Done, [TestData.Project(1), TestData.Project(2)]);
        _projects.TypesResult = new DefectTypeListResult(DatasetStatus.Done, []);
        Stored((Item(2), TestReports.Report()));
        _selection.ProjectId = 1;
        await _vm.OnNavigatedToAsync();
        Assert.True(_vm.HasReport);

        _vm.SelectedProject = null;

        Assert.False(_vm.HasReport);
        Assert.Empty(_vm.EvaluationHistory);
        Assert.Equal(TrainingReadiness.NotEvaluated, _vm.Readiness);
        Assert.Equal(string.Empty, _vm.ReadinessText);
    }

    [Fact]
    public async Task A_language_change_rebuilds_the_texts_and_keeps_the_chosen_entry_of_the_history()
    {
        Stored((Item(2, EvaluationVerdict.Red), SampleReport()), (Item(1, EvaluationVerdict.Yellow, current: false), TestReports.Report([TestReports.Finding("no_defect_types", FindingSeverity.Error, EvaluationGroup.Quantity)], score: 40)));
        await OpenAsync();
        _vm.SelectedEvaluation = _vm.EvaluationHistory[1];
        await SettledAsync();
        var calls = _evaluation.Calls.Count;
        var before = _vm.EvaluationHistory.ToList();
        Assert.Equal(TextKeys.EvalFindingNoDefectTypes, Assert.Single(_vm.Findings).Title);

        _localizer.Suffix = "-ro";
        _localizer.RaiseLanguageChanged();

        // Nothing is read again; every text is composed again in the new language.
        Assert.Equal(calls, _evaluation.Calls.Count);
        Assert.Equal(TextKeys.EvalFindingNoDefectTypes + "-ro", Assert.Single(_vm.Findings).Title);
        Assert.Equal(TextKeys.EvalVerdictRed + "-ro", _vm.ReportVerdictText);
        Assert.Equal(TextKeys.EvalReadinessBlocked + "-ro", _vm.ReadinessText);
        Assert.Equal(1L, _vm.SelectedEvaluation?.EvaluationId);
        Assert.Same(_vm.EvaluationHistory[1], _vm.SelectedEvaluation);
        Assert.Equal([2L, 1L], _vm.EvaluationHistory.Select(e => e.EvaluationId));
        Assert.NotSame(before[1], _vm.EvaluationHistory[1]);
        Assert.Equal($"{TextKeys.EvalGroupScore}|{TextKeys.EvalGroupQuantity}-ro|80", _vm.GroupLines[0]);
    }

    [Fact]
    public async Task A_language_change_with_no_evaluation_leaves_nothing_selected()
    {
        await OpenAsync();

        _localizer.RaiseLanguageChanged();

        Assert.Null(_vm.SelectedEvaluation);
        Assert.False(_vm.HasReport);
    }

    [Fact]
    public async Task The_stage_text_follows_the_language_while_an_evaluation_runs()
    {
        await OpenAsync();
        _evaluation.ProgressScript.Add(new EvaluationProgress(EvaluationStage.Estimating, 0.5));
        _evaluation.EvaluateGate = new TaskCompletionSource();
        var run = _vm.EvaluateAsync();
        await Within(_evaluation.EvaluateStarted.Task);

        _localizer.Suffix = "-ro";
        _localizer.RaiseLanguageChanged();

        Assert.Equal(TextKeys.EvalStageEstimating + "-ro", _vm.EvaluationStageText);

        _evaluation.EvaluateGate.SetResult();
        await Within(run);
    }

    // ===== small view-models =====

    [Fact]
    public void Row_view_models_refuse_null_arguments()
    {
        var finding = TestReports.Finding();
        Assert.Throws<ArgumentNullException>(() => new FindingItemViewModel(null!, "t", null, "s", null));
        Assert.Throws<ArgumentNullException>(() => new FindingItemViewModel(finding, null!, null, "s", null));
        Assert.Throws<ArgumentNullException>(() => new FindingItemViewModel(finding, "t", null, null!, null));
        Assert.Throws<ArgumentNullException>(() => new EvaluationHistoryItemViewModel(null!, "t"));
        Assert.Throws<ArgumentNullException>(() => new EvaluationHistoryItemViewModel(Item(1), null!));
    }

    [Fact]
    public void A_finding_row_has_advice_only_when_the_advice_is_not_empty()
    {
        var finding = TestReports.Finding(imageIds: [4]);

        Assert.True(new FindingItemViewModel(finding, "t", "a", "s", "i").HasAdvice);
        Assert.False(new FindingItemViewModel(finding, "t", null, "s", null).HasAdvice);
        Assert.False(new FindingItemViewModel(finding, "t", string.Empty, "s", null).HasAdvice);
        Assert.True(new FindingItemViewModel(finding, "t", null, "s", null).HasImages);
        Assert.False(new FindingItemViewModel(TestReports.Finding(), "t", null, "s", null).HasImages);
    }
}
