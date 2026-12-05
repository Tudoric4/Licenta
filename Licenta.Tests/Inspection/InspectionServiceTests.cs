using Licenta.Core.Auth;
using Licenta.Core.Data;
using Licenta.Core.Dataset;
using Licenta.Core.Inspection;
using Licenta.Core.Ml;
using Licenta.Core.Storage;
using Licenta.Tests.Fakes;
using Licenta.Tests.Storage;

namespace Licenta.Tests.Inspection;

public sealed class InspectionServiceTests : IDisposable
{
    private static readonly AuthenticatedUser Operator = new(2, "Operator.User", Role.Operator);

    private readonly List<string> _journal = [];
    private readonly FakeInspectionRepository _repo;
    private readonly FakeProjectStore _store;
    private readonly FakeMlClient _ml = new();
    private readonly FakeMlServerHost _host = new();
    private readonly InspectionActivity _activity = new();
    private readonly SessionContext _session = new();
    private readonly ListLoggerProvider _logs = new();
    private readonly TempDirectory _temp = new();
    private readonly InspectionService _service;
    private readonly FakeInspectionProject _project;
    private readonly Guid _modelKey = Guid.NewGuid();

    public InspectionServiceTests()
    {
        _repo = new FakeInspectionRepository(_journal);
        _store = new FakeProjectStore(_journal);
        _service = new InspectionService(_repo, _store, _ml, _host, _activity, _session, new ManualTimeProvider(), _logs.CreateLogger<InspectionService>());
        _project = _repo.AddProject(
            7,
            "Line A",
            FakeInspectionRepository.Champion(_modelKey, 3),
            new InspectionDefectTypeRow(1, 1, "Scratch", true),
            new InspectionDefectTypeRow(2, 2, "Dent", true));
        SignIn();
    }

    public void Dispose()
    {
        _logs.Dispose();
        _temp.Dispose();
    }

    private void SignIn()
    {
        var token = FakeAuthRepository.NewToken();
        _repo.AddSession([.. token], Operator.UserId, Operator.Username);
        _session.SignIn(Operator, token);
    }

    private InspectionProject Info() =>
        new(_project.ProjectId, _project.StorageKey, _project.Name, _project.Roi, _project.Champion?.Version ?? 1, DateTime.UtcNow);

    private async Task<IInspectionSession> OpenAsync()
    {
        var opened = await _service.OpenAsync(Info());
        Assert.Equal(InspectionStatus.Done, opened.Status);
        return opened.Session!;
    }

    private string WriteImage(string name, byte[]? content = null, string? folder = null)
    {
        var path = Path.Combine(folder ?? _temp.Path, name);
        File.WriteAllBytes(path, content ?? InspectionTestData.ImageFile());
        return path;
    }

    private List<string> InspectionFiles() => [.. _store.Files.Keys.Where(k => k.Contains("/inspections/", StringComparison.Ordinal))];

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var until = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < until, "The condition did not become true in time.");
            await Task.Delay(10);
        }
    }

    private void AssertTokensZeroed()
    {
        Assert.NotEmpty(_repo.ReceivedTokens);
        Assert.All(_repo.ReceivedTokens, token => Assert.All(token, b => Assert.Equal(0, b)));
    }

    private InspectionRow Row(long id, bool defect = false, InspectionDbSource source = InspectionDbSource.Folder, DateTime? at = null) =>
        new(
            id,
            _project.ProjectId,
            Guid.NewGuid(),
            false,
            source,
            source == InspectionDbSource.Folder ? "part-" + id + ".png" : null,
            _modelKey,
            3,
            defect,
            defect ? 0.9 : 0.1,
            0.5,
            defect ? 1 : null,
            3.5,
            0.2,
            0.1,
            0,
            40,
            Operator.UserId,
            at ?? new DateTime(2026, 3, 1, 12, 0, 0, DateTimeKind.Utc).AddSeconds(id),
            _project.Name,
            _project.StorageKey,
            Operator.Username,
            defect ? "Scratch" : null,
            defect ? (byte)1 : null);

    // ===== projects and opening =====

    [Fact]
    public async Task Projects_are_listed_with_their_champion_and_archived_ones_are_left_out()
    {
        _repo.AddProject(8, "No model");
        _repo.AddProject(9, "Old", FakeInspectionRepository.Champion(Guid.NewGuid())).IsArchived = true;

        var result = await _service.ListProjectsAsync();

        Assert.Equal(InspectionStatus.Done, result.Status);
        Assert.Equal(["Line A", "No model"], result.Projects.Select(p => p.Name));
        Assert.Equal(3, result.Projects[0].ChampionVersion);
        Assert.True(result.Projects[0].HasChampion);
        Assert.False(result.Projects[1].HasChampion);
        AssertTokensZeroed();
    }

    [Fact]
    public async Task The_interval_is_stored_with_the_project_and_listed_with_it()
    {
        Assert.Equal(0, (await _service.ListProjectsAsync()).Projects[0].AutoRecordSeconds);

        Assert.Equal(InspectionStatus.Done, await _service.SetAutoRecordAsync(Info(), 45));

        Assert.Equal(45, _project.AutoRecordSeconds);
        Assert.Equal(45, (await _service.ListProjectsAsync()).Projects[0].AutoRecordSeconds);
        Assert.Equal(InspectionStatus.Done, await _service.SetAutoRecordAsync(Info(), 0));
        Assert.Equal(InspectionStatus.Done, await _service.SetAutoRecordAsync(Info(), InspectionRules.MaxAutoRecordSeconds));
        Assert.Equal(InspectionRules.MaxAutoRecordSeconds, _project.AutoRecordSeconds);
        AssertTokensZeroed();
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(InspectionRules.MaxAutoRecordSeconds + 1)]
    [InlineData(int.MaxValue)]
    public async Task An_interval_outside_its_limits_is_refused_without_a_database_call(int seconds)
    {
        Assert.Equal(InspectionStatus.InvalidInput, await _service.SetAutoRecordAsync(Info(), seconds));

        Assert.Empty(_repo.Calls);
        Assert.Equal(0, _project.AutoRecordSeconds);
    }

    [Fact]
    public async Task Storing_the_interval_of_an_archived_or_missing_project_is_unavailable()
    {
        _project.IsArchived = true;
        Assert.Equal(InspectionStatus.ProjectUnavailable, await _service.SetAutoRecordAsync(Info(), 10));
        Assert.Equal(InspectionStatus.ProjectUnavailable, await _service.SetAutoRecordAsync(Info() with { ProjectId = 999 }, 10));

        Assert.Equal(0, _project.AutoRecordSeconds);
        AssertTokensZeroed();
    }

    [Fact]
    public async Task Storing_the_interval_needs_a_session_the_database_accepts()
    {
        // The database refuses a session that ended: the status is passed on and the token is zeroed.
        _repo.EndSession(_session.CopyToken()!);
        Assert.Equal(InspectionStatus.NotAuthorized, await _service.SetAutoRecordAsync(Info(), 10));
        Assert.Equal([nameof(IInspectionRepository.SetAutoRecordAsync)], _repo.Calls);
        AssertTokensZeroed();

        // Signed out: nothing is sent at all.
        _session.SignOut();
        Assert.Equal(InspectionStatus.NotAuthorized, await _service.SetAutoRecordAsync(Info(), 10));
        Assert.Single(_repo.Calls);
        Assert.Equal(0, _project.AutoRecordSeconds);
    }

    [Fact]
    public async Task A_database_failure_while_the_interval_is_stored_is_passed_on_and_the_token_is_zeroed()
    {
        _repo.Exception = new DataAccessException("down", new InvalidOperationException("detail"));

        await Assert.ThrowsAsync<DataAccessException>(() => _service.SetAutoRecordAsync(Info(), 10));

        AssertTokensZeroed();
    }

    [Fact]
    public async Task Listing_projects_without_a_session_is_not_authorized()
    {
        _session.SignOut();

        var result = await _service.ListProjectsAsync();

        Assert.Equal(InspectionStatus.NotAuthorized, result.Status);
        Assert.Empty(_repo.Calls);
    }

    [Fact]
    public async Task Opening_loads_the_champion_with_its_four_hashes_and_holds_the_server_until_disposed()
    {
        var files = Enumerable.Range(1, 4).Select(i => new ModelFileRecord(Enumerable.Repeat((byte)(i * 16), 32).ToArray(), 10)).ToArray();
        _project.Champion = new ChampionModelRecord(_modelKey, 3, files[0], files[1], files[2], files[3], "0.1.0", DateTime.UtcNow);

        var session = await OpenAsync();

        Assert.Equal(1, _host.ActiveLeases);
        Assert.Equal(3, session.ModelVersion);
        var opened = Assert.Single(_ml.OpenedModels);
        Assert.Equal(ProjectPaths.ModelFolder(_project.StorageKey, _modelKey), opened.ModelDir);
        Assert.Equal(new string('1', 2).Length * 32, opened.Hashes.Patchcore.Length);
        Assert.Equal(Convert.ToHexStringLower(files[0].Sha256), opened.Hashes.Patchcore);
        Assert.Equal(Convert.ToHexStringLower(files[1].Sha256), opened.Hashes.Segformer);
        Assert.Equal(Convert.ToHexStringLower(files[2].Sha256), opened.Hashes.Unetpp);
        Assert.Equal(Convert.ToHexStringLower(files[3].Sha256), opened.Hashes.Meta);

        await session.DisposeAsync();

        Assert.Equal(0, _host.ActiveLeases);
        Assert.Equal([FakeMlClient.SessionId], _ml.ClosedSessions);
        AssertTokensZeroed();
    }

    [Fact]
    public async Task Opening_a_project_that_listed_no_champion_does_not_touch_the_server()
    {
        var result = await _service.OpenAsync(Info() with { ChampionVersion = null });

        Assert.Equal(InspectionStatus.NoChampion, result.Status);
        Assert.Null(result.Session);
        Assert.Equal(0, _host.AcquireCalls);
    }

    [Fact]
    public async Task Opening_when_the_champion_is_gone_releases_the_server()
    {
        _project.Champion = null;

        var result = await _service.OpenAsync(Info());

        Assert.Equal(InspectionStatus.NoChampion, result.Status);
        Assert.Equal(0, _host.ActiveLeases);
        Assert.Empty(_ml.OpenedModels);
    }

    [Fact]
    public async Task Opening_an_archived_project_is_unavailable()
    {
        _project.IsArchived = true;

        var result = await _service.OpenAsync(Info());

        Assert.Equal(InspectionStatus.ProjectUnavailable, result.Status);
        Assert.Equal(0, _host.ActiveLeases);
    }

    [Fact]
    public async Task Opening_without_a_session_is_not_authorized_and_releases_the_server()
    {
        _session.SignOut();

        var result = await _service.OpenAsync(Info());

        Assert.Equal(InspectionStatus.NotAuthorized, result.Status);
        Assert.Equal(0, _host.ActiveLeases);
    }

    [Fact]
    public async Task Opening_when_the_card_is_busy_fails_and_holds_nothing()
    {
        _ml.OpenFailure = new MlServerException(MlErrorKind.Busy);

        var failure = await Assert.ThrowsAsync<MlServerException>(() => _service.OpenAsync(Info()));

        Assert.Equal(MlErrorKind.Busy, failure.Kind);
        Assert.Equal(0, _host.ActiveLeases);
        Assert.False(_activity.IsInspecting);
    }

    [Fact]
    public async Task An_open_session_is_seen_as_an_inspection_in_progress_until_it_is_closed()
    {
        Assert.False(_activity.IsInspecting);

        var session = await OpenAsync();
        Assert.True(_activity.IsInspecting);

        await session.DisposeAsync();
        await session.DisposeAsync();
        Assert.False(_activity.IsInspecting);
    }

    [Fact]
    public async Task Opening_when_the_server_cannot_be_started_fails_without_a_lease()
    {
        _host.AcquireFailure = new MlServerException(MlErrorKind.StartFailed);

        var failure = await Assert.ThrowsAsync<MlServerException>(() => _service.OpenAsync(Info()));

        Assert.Equal(MlErrorKind.StartFailed, failure.Kind);
        Assert.Empty(_ml.OpenedModels);
    }

    [Fact]
    public async Task A_model_that_knows_a_type_the_project_does_not_have_is_refused_and_closed()
    {
        _ml.Session = new MlInferenceSession(FakeMlClient.SessionId, "cuda", [1, 2, 9], 0.5, 1, 1);

        var failure = await Assert.ThrowsAsync<MlServerException>(() => _service.OpenAsync(Info()));

        Assert.Equal(MlErrorKind.InvalidResponse, failure.Kind);
        Assert.Equal(0, _host.ActiveLeases);
        Assert.Equal([FakeMlClient.SessionId], _ml.ClosedSessions);
    }

    [Fact]
    public async Task Cancelling_the_open_releases_the_server()
    {
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _service.OpenAsync(Info(), cancellation.Token));

        Assert.Equal(0, _host.ActiveLeases);
    }

    // ===== one file =====

    [Fact]
    public async Task A_file_is_written_before_its_row_and_recorded_once()
    {
        await using var session = await OpenAsync();
        var path = WriteImage("part.png");

        var result = await session.InspectFileAsync(path);

        Assert.Equal(InspectionStatus.Done, result.Status);
        Assert.True(result.IsInspected);
        Assert.True(result.IsRecorded);
        Assert.Equal(InspectionSource.Folder, result.Source);
        Assert.Equal("part.png", result.FileName);
        Assert.NotEqual(Guid.Empty, result.ImageKey);
        Assert.Equal(1, result.InspectionId);
        Assert.Equal(_modelKey, result.ModelKey);
        Assert.Equal(3, result.ModelVersion);
        Assert.False(result.IsDefect);

        var workPath = ProjectPaths.Inspection(_project.StorageKey, result.ImageKey);
        Assert.Equal([workPath], InspectionFiles());
        Assert.True(_journal.IndexOf("write:" + workPath) < _journal.IndexOf("inspection:AddInspectionAsync"));

        var row = Assert.Single(_repo.Added);
        Assert.Equal(result.ImageKey, row.ImageKey);
        Assert.Equal(InspectionDbSource.Folder, row.Source);
        Assert.Equal("part.png", row.OriginalName);
        Assert.False(row.HasMask);
        Assert.Null(row.DefectClassIndex);

        // The server saw exactly the working copy that is stored.
        Assert.Equal(_store.Files[workPath], Assert.Single(_ml.PredictedImages).Png);
        Assert.Equal(_store.Files[workPath], result.WorkPng);
        AssertTokensZeroed();
    }

    [Fact]
    public async Task A_defect_is_recorded_with_its_map_written_before_the_row()
    {
        _ml.DefaultPrediction = InspectionTestData.Defect(pixels: 300, type: 2);
        await using var session = await OpenAsync();

        var result = await session.InspectFileAsync(WriteImage("bad.png"));

        Assert.True(result.IsRecorded);
        Assert.True(result.IsDefect);
        Assert.Equal(2, result.DefectClassIndex);
        Assert.Equal("Dent", result.DefectTypeName);
        Assert.Equal(300, result.DefectPixels);
        Assert.Equal(41, result.ServerMs);
        Assert.NotNull(result.MaskPng);

        var maskPath = ProjectPaths.InspectionMask(_project.StorageKey, result.ImageKey);
        Assert.True(_store.Files.ContainsKey(maskPath));
        Assert.True(_journal.IndexOf("write:" + maskPath) < _journal.IndexOf("inspection:AddInspectionAsync"));
        var row = Assert.Single(_repo.Added);
        Assert.True(row.HasMask);
        Assert.Equal((byte)2, row.DefectClassIndex);
        Assert.Equal(300, row.DefectPixels);
        Assert.Equal(2, InspectionFiles().Count);
    }

    [Fact]
    public async Task An_ok_verdict_with_marked_pixels_keeps_its_map_but_names_no_type()
    {
        _ml.DefaultPrediction = FakeMlClient.Prediction(
            isDefect: false,
            probability: 0.2,
            defectPixels: 50,
            maskPng: Convert.ToBase64String(InspectionTestData.MapPng(50, 1)));
        await using var session = await OpenAsync();

        var result = await session.InspectFileAsync(WriteImage("odd.png"));

        Assert.True(result.IsRecorded);
        Assert.False(result.IsDefect);
        Assert.Null(result.DefectClassIndex);
        Assert.NotNull(result.MaskPng);
        Assert.True(Assert.Single(_repo.Added).HasMask);
    }

    public static TheoryData<string> BrokenAnswers() => new()
    {
        "unknown type",
        "type on an ok verdict",
        "defect without a type",
        "pixels out of range",
        "inference time out of range",
        "map missing",
        "map not a png",
        "map class not in the project",
        "map pixel count differs",
        "map not 512x512",
        "score is not a number",
    };

    [Theory]
    [MemberData(nameof(BrokenAnswers))]
    public async Task An_answer_that_breaks_the_rules_is_refused_and_nothing_is_stored(string rule)
    {
        var map = Convert.ToBase64String(InspectionTestData.MapPng(100, 1));
        _ml.DefaultPrediction = rule switch
        {
            "unknown type" => FakeMlClient.Prediction(true, 0.9, defectType: 9, defectPixels: 100, maskPng: Convert.ToBase64String(InspectionTestData.MapPng(100, 9))),
            "type on an ok verdict" => FakeMlClient.Prediction(false, 0.1, defectType: 1, defectPixels: 100, maskPng: map),
            "defect without a type" => FakeMlClient.Prediction(true, 0.9, defectType: null, defectPixels: 100, maskPng: map),
            "pixels out of range" => FakeMlClient.Prediction(true, 0.9, defectType: 1, defectPixels: 300_000, maskPng: map),
            "inference time out of range" => FakeMlClient.Prediction(false, 0.1, inferenceMs: -1),
            "map missing" => FakeMlClient.Prediction(true, 0.9, defectType: 1, defectPixels: 100, maskPng: null),
            "map not a png" => FakeMlClient.Prediction(true, 0.9, defectType: 1, defectPixels: 100, maskPng: Convert.ToBase64String(new byte[200])),
            "map class not in the project" => FakeMlClient.Prediction(true, 0.9, defectType: 1, defectPixels: 100, maskPng: Convert.ToBase64String(InspectionTestData.MapPng(50, 1, otherValue: 7, otherCount: 50))),
            "map pixel count differs" => FakeMlClient.Prediction(true, 0.9, defectType: 1, defectPixels: 99, maskPng: map),
            "map not 512x512" => FakeMlClient.Prediction(true, 0.9, defectType: 1, defectPixels: 100, maskPng: Convert.ToBase64String(InspectionTestData.ImageFile())),
            "score is not a number" => FakeMlClient.Prediction(false, 0.1) with { Scores = new MlModelScores(double.NaN, 0.1, 0.1) },
            _ => throw new ArgumentOutOfRangeException(nameof(rule)),
        };
        await using var session = await OpenAsync();

        var failure = await Assert.ThrowsAsync<MlServerException>(() => session.InspectFileAsync(WriteImage("x.png")));

        Assert.Equal(MlErrorKind.InvalidResponse, failure.Kind);
        Assert.Empty(InspectionFiles());
        Assert.Empty(_repo.Added);
        Assert.Contains(_logs.Entries, e => e.EventId.Id == 6106);
    }

    [Fact]
    public async Task A_missing_file_is_skipped_without_asking_the_server()
    {
        await using var session = await OpenAsync();

        var result = await session.InspectFileAsync(Path.Combine(_temp.Path, "missing.png"));

        Assert.Equal(InspectionStatus.Done, result.Status);
        Assert.False(result.IsInspected);
        Assert.Equal(ImageRejection.Unreadable, result.Skipped);
        Assert.Empty(_ml.PredictedImages);
        Assert.Empty(_repo.Added);
    }

    [Fact]
    public async Task An_empty_file_and_a_file_that_is_not_an_image_are_skipped_with_their_reason()
    {
        await using var session = await OpenAsync();

        var empty = await session.InspectFileAsync(WriteImage("empty.png", []));
        var text = await session.InspectFileAsync(WriteImage("text.png", "this is not a picture, only text"u8.ToArray()));

        Assert.Equal(ImageRejection.FileSize, empty.Skipped);
        Assert.Equal(ImageRejection.UnknownFormat, text.Skipped);
        Assert.Empty(_ml.PredictedImages);
        Assert.Empty(InspectionFiles());
    }

    [Fact]
    public async Task A_picture_that_was_cut_short_is_skipped_as_damaged()
    {
        var content = InspectionTestData.ImageFile(side: 200);
        await using var session = await OpenAsync();

        var result = await session.InspectFileAsync(WriteImage("cut.png", content[..(content.Length / 2)]));

        Assert.Equal(ImageRejection.Corrupt, result.Skipped);
    }

    [Fact]
    public async Task The_region_of_interest_of_the_project_decides_the_working_copy()
    {
        var content = InspectionTestData.ImageFile(side: 128);
        await using var plain = await OpenAsync();
        var whole = await plain.InspectFileAsync(WriteImage("a.png", content));
        await plain.DisposeAsync();

        _project.Roi = new RegionOfInterest(2_500, 2_500, 5_000, 5_000);
        await using var cropped = await OpenAsync();
        var part = await cropped.InspectFileAsync(WriteImage("b.png", content));

        Assert.NotEqual(whole.WorkPng, part.WorkPng);
    }

    // ===== the database and the files =====

    [Fact]
    public async Task When_the_champion_changed_the_image_is_predicted_again_with_the_new_one_and_recorded_once()
    {
        var newKey = Guid.NewGuid();
        var changed = false;
        _repo.OnCall = call =>
        {
            if (call == nameof(IInspectionRepository.AddInspectionAsync) && !changed)
            {
                changed = true;
                _project.Champion = FakeInspectionRepository.Champion(newKey, 4);
            }
        };
        await using var session = await OpenAsync();

        var result = await session.InspectFileAsync(WriteImage("part.png"));

        Assert.True(result.IsRecorded);
        Assert.Equal(newKey, result.ModelKey);
        Assert.Equal(4, result.ModelVersion);
        Assert.Equal(4, session.ModelVersion);
        Assert.Equal(2, _repo.Added.Count);
        Assert.Equal(_repo.Added[0].ImageKey, _repo.Added[1].ImageKey);
        Assert.Equal(_modelKey, _repo.Added[0].ModelKey);
        Assert.Equal(newKey, _repo.Added[1].ModelKey);
        Assert.Equal(2, _ml.PredictedImages.Count);
        Assert.Equal(2, _ml.OpenedModels.Count);
        Assert.Equal(ProjectPaths.ModelFolder(_project.StorageKey, newKey), _ml.OpenedModels[1].ModelDir);
        Assert.Equal([FakeMlClient.SessionId], _ml.ClosedSessions);
        Assert.Single(_repo.Inspections);
        Assert.Single(InspectionFiles());
    }

    [Fact]
    public async Task When_the_champion_changes_twice_nothing_is_recorded_and_the_files_go()
    {
        _repo.AddScript.Enqueue(new AddInspectionRecord(InspectionDbStatus.NotChampion, null, null, []));
        _repo.AddScript.Enqueue(new AddInspectionRecord(InspectionDbStatus.NotChampion, null, null, []));
        await using var session = await OpenAsync();

        var result = await session.InspectFileAsync(WriteImage("part.png"));

        Assert.Equal(InspectionStatus.ChampionChanged, result.Status);
        Assert.Equal(2, _repo.Added.Count);
        Assert.Empty(_repo.Inspections);
        Assert.Empty(InspectionFiles());
    }

    [Fact]
    public async Task When_the_champion_is_gone_while_recording_the_files_go()
    {
        _repo.OnCall = call =>
        {
            if (call == nameof(IInspectionRepository.AddInspectionAsync))
            {
                _project.Champion = null;
            }
        };
        await using var session = await OpenAsync();

        var result = await session.InspectFileAsync(WriteImage("part.png"));

        Assert.Equal(InspectionStatus.NoChampion, result.Status);
        Assert.Empty(_repo.Inspections);
        Assert.Empty(InspectionFiles());
    }

    [Fact]
    public async Task When_the_server_cannot_load_the_new_champion_while_recording_the_files_go()
    {
        _repo.OnCall = call =>
        {
            if (call == nameof(IInspectionRepository.AddInspectionAsync))
            {
                _project.Champion = FakeInspectionRepository.Champion(Guid.NewGuid(), 4);
                _ml.OpenFailure = new MlServerException(MlErrorKind.Busy);
            }
        };
        await using var session = await OpenAsync();

        var failure = await Assert.ThrowsAsync<MlServerException>(() => session.InspectFileAsync(WriteImage("part.png")));

        Assert.Equal(MlErrorKind.Busy, failure.Kind);
        Assert.Empty(_repo.Inspections);
        Assert.Empty(InspectionFiles());
    }

    [Fact]
    public async Task An_image_the_database_already_has_counts_as_recorded_and_is_not_retried_with_another_key()
    {
        _repo.AddScript.Enqueue(new AddInspectionRecord(InspectionDbStatus.AlreadyRecorded, null, null, []));
        await using var session = await OpenAsync();

        var result = await session.InspectFileAsync(WriteImage("part.png"));

        Assert.True(result.IsRecorded);
        Assert.Null(result.InspectionId);
        Assert.Single(_repo.Added);
        Assert.Single(InspectionFiles());
    }

    [Fact]
    public async Task A_server_that_forgot_the_session_gets_it_loaded_again_and_the_image_is_predicted_again()
    {
        _ml.PredictResults.Enqueue(new MlServerException(MlErrorKind.SessionNotFound));
        await using var session = await OpenAsync();

        var result = await session.InspectFileAsync(WriteImage("part.png"));

        Assert.True(result.IsRecorded);
        Assert.Equal(2, _ml.OpenedModels.Count);
        Assert.Equal(2, _ml.PredictedImages.Count);
        Assert.Single(_repo.Added);
    }

    [Fact]
    public async Task A_session_that_is_not_found_twice_is_an_error()
    {
        _ml.PredictResults.Enqueue(new MlServerException(MlErrorKind.SessionNotFound));
        _ml.PredictResults.Enqueue(new MlServerException(MlErrorKind.SessionNotFound));
        await using var session = await OpenAsync();

        var failure = await Assert.ThrowsAsync<MlServerException>(() => session.InspectFileAsync(WriteImage("part.png")));

        Assert.Equal(MlErrorKind.SessionNotFound, failure.Kind);
        Assert.Empty(_repo.Added);
        Assert.Empty(InspectionFiles());
    }

    [Fact]
    public async Task Reloading_the_session_when_the_champion_is_gone_stops_the_inspection()
    {
        _ml.PredictResults.Enqueue(new MlServerException(MlErrorKind.SessionNotFound));
        await using var session = await OpenAsync();
        _project.Champion = null;

        var result = await session.InspectFileAsync(WriteImage("part.png"));

        Assert.Equal(InspectionStatus.NoChampion, result.Status);
        Assert.Empty(_repo.Added);
    }

    [Theory]
    [InlineData("ProjectUnavailable", InspectionStatus.ProjectUnavailable)]
    [InlineData("Unauthorized", InspectionStatus.NotAuthorized)]
    [InlineData("NoChampion", InspectionStatus.NoChampion)]
    public async Task A_refusal_of_the_database_deletes_the_files_and_ends_the_result(string name, InspectionStatus expected)
    {
        var answer = Enum.Parse<InspectionDbStatus>(name);
        _repo.AddScript.Enqueue(new AddInspectionRecord(answer, null, null, []));
        await using var session = await OpenAsync();

        var result = await session.InspectFileAsync(WriteImage("part.png"));

        Assert.Equal(expected, result.Status);
        Assert.False(result.IsRecorded);
        Assert.Empty(InspectionFiles());
    }

    [Fact]
    public async Task A_value_the_database_rejects_skips_the_image_and_deletes_its_files()
    {
        _repo.AddScript.Enqueue(new AddInspectionRecord(InspectionDbStatus.InvalidInput, null, null, []));
        await using var session = await OpenAsync();

        var result = await session.InspectFileAsync(WriteImage("part.png"));

        Assert.Equal(InspectionStatus.Done, result.Status);
        Assert.Equal(ImageRejection.NotStored, result.Skipped);
        Assert.Empty(InspectionFiles());
    }

    [Fact]
    public async Task The_session_ending_before_the_row_is_written_deletes_the_files()
    {
        await using var session = await OpenAsync();
        _repo.OnCall = call =>
        {
            if (call == nameof(IInspectionRepository.AddInspectionAsync))
            {
                var token = _session.CopyToken()!;
                _repo.EndSession(token);
                SessionContext.Zero(token);
            }
        };

        var result = await session.InspectFileAsync(WriteImage("part.png"));

        Assert.Equal(InspectionStatus.NotAuthorized, result.Status);
        Assert.Empty(InspectionFiles());
    }

    [Fact]
    public async Task Inspections_the_retention_deleted_lose_their_files()
    {
        var old = Guid.NewGuid();
        var oldWithMask = Guid.NewGuid();
        _store.Files[ProjectPaths.Inspection(_project.StorageKey, old)] = [1];
        _store.Files[ProjectPaths.Inspection(_project.StorageKey, oldWithMask)] = [1];
        _store.Files[ProjectPaths.InspectionMask(_project.StorageKey, oldWithMask)] = [1];
        _repo.AddScript.Enqueue(new AddInspectionRecord(
            InspectionDbStatus.Done,
            5,
            DateTime.UtcNow,
            [new RemovedInspection(old, false), new RemovedInspection(oldWithMask, true)]));
        await using var session = await OpenAsync();

        var result = await session.InspectFileAsync(WriteImage("part.png"));

        Assert.True(result.IsRecorded);
        Assert.Equal(
            [
                ProjectPaths.Inspection(_project.StorageKey, old),
                ProjectPaths.Inspection(_project.StorageKey, oldWithMask),
                ProjectPaths.InspectionMask(_project.StorageKey, oldWithMask),
            ],
            _store.Deleted);
        Assert.Single(InspectionFiles());
    }

    [Fact]
    public async Task A_disk_that_cannot_be_written_stops_with_a_status_and_leaves_no_files()
    {
        _store.FailWritesAfter = 1;
        _ml.DefaultPrediction = InspectionTestData.Defect();
        await using var session = await OpenAsync();

        var result = await session.InspectFileAsync(WriteImage("part.png"));

        Assert.Equal(InspectionStatus.StorageFailed, result.Status);
        Assert.Empty(_repo.Added);
        Assert.Empty(InspectionFiles());
    }

    [Fact]
    public async Task A_database_call_that_fails_keeps_the_files_because_the_row_may_exist()
    {
        _repo.Exception = new DataAccessException("down", new InvalidOperationException());
        _repo.ThrowOnCall = nameof(IInspectionRepository.AddInspectionAsync);
        await using var session = await OpenAsync();

        await Assert.ThrowsAsync<DataAccessException>(() => session.InspectFileAsync(WriteImage("part.png")));

        Assert.Single(InspectionFiles());
        AssertTokensZeroed();
    }

    [Fact]
    public async Task A_failing_delete_of_a_leftover_is_logged_and_does_not_hide_the_status()
    {
        _repo.AddScript.Enqueue(new AddInspectionRecord(InspectionDbStatus.ProjectUnavailable, null, null, []));
        _store.FailDeletes = true;
        await using var session = await OpenAsync();

        var result = await session.InspectFileAsync(WriteImage("part.png"));

        Assert.Equal(InspectionStatus.ProjectUnavailable, result.Status);
        Assert.Contains(_logs.Entries, e => e.EventId.Id == 6105);
    }

    [Fact]
    public async Task Cancelling_while_the_server_works_stores_nothing()
    {
        _ml.PredictGate = new TaskCompletionSource();
        await using var session = await OpenAsync();
        using var cancellation = new CancellationTokenSource();

        var running = session.InspectFileAsync(WriteImage("part.png"), cancellation.Token);
        await WaitUntilAsync(() => _ml.PredictedImages.Count == 1);
        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
        Assert.Empty(InspectionFiles());
        Assert.Empty(_repo.Added);
    }

    // ===== folders =====

    [Fact]
    public async Task A_folder_with_unusable_files_inspects_the_rest_and_counts_each_kind()
    {
        var folder = Directory.CreateDirectory(Path.Combine(_temp.Path, "batch")).FullName;
        WriteImage("a.png", InspectionTestData.ImageFile(1), folder);
        WriteImage("b.jpg", "not really a jpeg"u8.ToArray(), folder);
        WriteImage("c.png", InspectionTestData.ImageFile(2), folder);
        WriteImage("notes.txt", "ignored"u8.ToArray(), folder);
        WriteImage("d.png", [], folder);
        Directory.CreateDirectory(Path.Combine(folder, "sub"));
        WriteImage("e.png", InspectionTestData.ImageFile(3), Path.Combine(folder, "sub"));
        _ml.PredictResults.Enqueue(InspectionTestData.Defect());
        await using var session = await OpenAsync();
        var progress = new SyncProgress();

        var batch = await session.InspectFolderAsync(folder, progress);

        Assert.Equal(InspectionStatus.Done, batch.Status);
        Assert.Equal(2, batch.Inspected);
        Assert.Equal(1, batch.Defects);
        Assert.Equal(1, batch.Ok);
        Assert.Equal(2, batch.Skipped);
        Assert.False(batch.Cancelled);
        Assert.Equal(2, _repo.Inspections.Count);
        Assert.Equal(4, progress.Reports.Count - 1);
        Assert.Equal(new InspectionProgress(0, 4, null), progress.Reports[0]);
        Assert.Equal(["a.png", "b.jpg", "c.png", "d.png"], progress.Reports.Skip(1).Select(r => r.Last!.FileName));
        Assert.Equal([1, 2, 3, 4], progress.Reports.Skip(1).Select(r => r.Processed));
        Assert.Equal(2, InspectionFiles().Count - 1);
    }

    [Fact]
    public async Task Each_image_of_a_folder_is_recorded_once_with_its_own_key()
    {
        var folder = Directory.CreateDirectory(Path.Combine(_temp.Path, "batch")).FullName;
        for (var i = 0; i < 5; i++)
        {
            WriteImage($"p{i}.png", InspectionTestData.ImageFile(i + 1), folder);
        }

        await using var session = await OpenAsync();
        await session.InspectFolderAsync(folder);

        Assert.Equal(5, _repo.Added.Count);
        Assert.Equal(5, _repo.Added.Select(a => a.ImageKey).Distinct().Count());
        Assert.Equal(["p0.png", "p1.png", "p2.png", "p3.png", "p4.png"], _repo.Added.Select(a => a.OriginalName));
    }

    [Fact]
    public async Task A_folder_that_does_not_exist_is_reported()
    {
        await using var session = await OpenAsync();

        var batch = await session.InspectFolderAsync(Path.Combine(_temp.Path, "nothing"));

        Assert.Equal(InspectionStatus.FolderUnavailable, batch.Status);
        Assert.Equal(0, batch.Inspected);
    }

    [Fact]
    public async Task A_run_takes_at_most_five_thousand_files()
    {
        var folder = Directory.CreateDirectory(Path.Combine(_temp.Path, "many")).FullName;
        for (var i = 0; i < InspectionRules.MaxFolderFiles + 1; i++)
        {
            File.WriteAllBytes(Path.Combine(folder, $"f{i:D5}.png"), []);
        }

        await using var session = await OpenAsync();
        var batch = await session.InspectFolderAsync(folder);

        Assert.Equal(InspectionRules.MaxFolderFiles, batch.Skipped);
    }

    [Fact]
    public async Task Cancelling_a_run_keeps_what_was_recorded_and_the_session_stays_usable()
    {
        var folder = Directory.CreateDirectory(Path.Combine(_temp.Path, "batch")).FullName;
        for (var i = 0; i < 5; i++)
        {
            WriteImage($"p{i}.png", InspectionTestData.ImageFile(i + 1), folder);
        }

        await using var session = await OpenAsync();
        using var cancellation = new CancellationTokenSource();

        var batch = await session.InspectFolderAsync(folder, new CancelAfter(2, cancellation), cancellation.Token);

        Assert.True(batch.Cancelled);
        Assert.Equal(2, batch.Inspected);
        Assert.Equal(2, _repo.Inspections.Count);
        Assert.Equal(2, InspectionFiles().Count);

        var again = await session.InspectFileAsync(WriteImage("later.png", InspectionTestData.ImageFile(9)));
        Assert.True(again.IsRecorded);

        await session.DisposeAsync();
        Assert.Equal(0, _host.ActiveLeases);
        Assert.Equal([FakeMlClient.SessionId], _ml.ClosedSessions);
    }

    [Fact]
    public async Task A_disk_failure_in_the_middle_of_a_run_ends_it_with_a_status()
    {
        var folder = Directory.CreateDirectory(Path.Combine(_temp.Path, "batch")).FullName;
        for (var i = 0; i < 4; i++)
        {
            WriteImage($"p{i}.png", InspectionTestData.ImageFile(i + 1), folder);
        }

        _store.FailWritesAfter = 2;
        await using var session = await OpenAsync();

        var batch = await session.InspectFolderAsync(folder);

        Assert.Equal(InspectionStatus.StorageFailed, batch.Status);
        Assert.Equal(2, batch.Inspected);
        Assert.Equal(2, _repo.Inspections.Count);
        Assert.Equal(2, InspectionFiles().Count);
    }

    // ===== the session itself =====

    [Fact]
    public async Task Disposing_always_closes_the_server_session_and_gives_up_the_server_even_after_an_error()
    {
        _ml.PredictResults.Enqueue(new MlServerException(MlErrorKind.OutOfMemory));
        var session = await OpenAsync();

        await Assert.ThrowsAsync<MlServerException>(() => session.InspectFileAsync(WriteImage("part.png")));
        await session.DisposeAsync();
        await session.DisposeAsync();

        Assert.Equal(0, _host.ActiveLeases);
        Assert.Equal([FakeMlClient.SessionId], _ml.ClosedSessions);
    }

    [Fact]
    public async Task A_server_session_that_cannot_be_closed_still_releases_the_server()
    {
        _ml.CloseFailure = new MlServerException(MlErrorKind.Unavailable);
        var session = await OpenAsync();

        await session.DisposeAsync();

        Assert.Equal(0, _host.ActiveLeases);
        Assert.Contains(_logs.Entries, e => e.EventId.Id == 6113);
    }

    [Fact]
    public async Task Disposing_while_an_image_is_in_work_cancels_it_and_reports_a_closed_session()
    {
        _ml.PredictGate = new TaskCompletionSource();
        var session = await OpenAsync();
        var running = session.InspectFileAsync(WriteImage("part.png"));
        await WaitUntilAsync(() => _ml.PredictedImages.Count == 1);

        await session.DisposeAsync();
        var result = await running;

        Assert.Equal(InspectionStatus.SessionClosed, result.Status);
        Assert.Equal(0, _host.ActiveLeases);
        Assert.Equal([FakeMlClient.SessionId], _ml.ClosedSessions);
        Assert.Empty(InspectionFiles());
    }

    [Fact]
    public async Task A_closed_session_answers_closed_to_everything()
    {
        var session = await OpenAsync();
        await session.DisposeAsync();

        var file = await session.InspectFileAsync(WriteImage("part.png"));
        var preview = await session.PreviewAsync(InspectionTestData.Frame());

        Assert.Equal(InspectionStatus.SessionClosed, file.Status);
        Assert.Equal(InspectionStatus.SessionClosed, preview.Status);
        Assert.Empty(_ml.PredictedImages);
    }

    [Fact]
    public async Task Two_calls_at_once_are_served_one_after_the_other()
    {
        _ml.PredictGate = new TaskCompletionSource();
        await using var session = await OpenAsync();

        var first = session.InspectFileAsync(WriteImage("a.png", InspectionTestData.ImageFile(1)));
        var second = session.InspectFileAsync(WriteImage("b.png", InspectionTestData.ImageFile(2)));
        await WaitUntilAsync(() => _ml.PredictedImages.Count == 1);
        await Task.Delay(100);

        Assert.Single(_ml.PredictedImages);
        _ml.PredictGate.SetResult();
        await Task.WhenAll(first, second);
        Assert.Equal(2, _ml.PredictedImages.Count);
        Assert.Equal(2, _repo.Inspections.Count);
    }

    // ===== camera =====

    [Fact]
    public async Task A_preview_asks_the_server_and_writes_and_records_nothing()
    {
        _ml.DefaultPrediction = InspectionTestData.Defect();
        await using var session = await OpenAsync();

        var result = await session.PreviewAsync(InspectionTestData.Frame());

        Assert.True(result.IsInspected);
        Assert.True(result.IsDefect);
        Assert.False(result.IsRecorded);
        Assert.True(result.CanRecord);
        Assert.Equal(InspectionSource.Camera, result.Source);
        Assert.NotNull(result.WorkPng);
        Assert.NotNull(result.MaskPng);
        Assert.Equal(result.WorkPng, Assert.Single(_ml.PredictedImages).Png);
        Assert.Empty(_store.Files);
        Assert.Empty(_repo.Added);
        Assert.DoesNotContain(_journal, entry => entry.StartsWith("write:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_frame_that_is_not_a_picture_is_refused()
    {
        await using var session = await OpenAsync();

        var result = await session.PreviewAsync(new CameraFrame(64, 64, new byte[10]));

        Assert.Equal(InspectionStatus.InvalidInput, result.Status);
        Assert.Empty(_ml.PredictedImages);
    }

    [Fact]
    public async Task Recording_a_preview_stores_it_as_a_camera_image_without_asking_the_server_again()
    {
        _ml.DefaultPrediction = InspectionTestData.Defect(pixels: 80);
        await using var session = await OpenAsync();
        var preview = await session.PreviewAsync(InspectionTestData.Frame());

        var recorded = await session.RecordAsync(preview);

        Assert.True(recorded.IsRecorded);
        Assert.NotEqual(Guid.Empty, recorded.ImageKey);
        Assert.Equal(1, recorded.InspectionId);
        Assert.Single(_ml.PredictedImages);
        var row = Assert.Single(_repo.Added);
        Assert.Equal(InspectionDbSource.Camera, row.Source);
        Assert.Null(row.OriginalName);
        Assert.True(row.HasMask);
        Assert.Equal(2, InspectionFiles().Count);
        Assert.Equal(preview.WorkPng, _store.Files[ProjectPaths.Inspection(_project.StorageKey, recorded.ImageKey)]);
    }

    [Fact]
    public async Task A_frame_the_server_refuses_is_an_unusable_frame_not_an_error()
    {
        _ml.PredictResults.Enqueue(new MlServerException(MlErrorKind.InvalidImage));
        await using var session = await OpenAsync();

        var result = await session.PreviewAsync(InspectionTestData.Frame());

        Assert.Equal(InspectionStatus.InvalidInput, result.Status);
        Assert.Empty(_store.Files);
    }

    [Fact]
    public void Recording_a_preview_does_not_write_files_on_the_callers_thread() => DispatcherLikeContext.Run(async () =>
    {
        // Under the dispatcher-like context the calling thread never serves pool work, as the interface thread does not.
        await using var session = await OpenAsync();
        var preview = await session.PreviewAsync(InspectionTestData.Frame());
        var caller = Environment.CurrentManagedThreadId;

        await session.RecordAsync(preview);

        Assert.NotEmpty(_store.WriteThreads);
        Assert.All(_store.WriteThreads, t => Assert.NotEqual(caller, t));
    });

    [Fact]
    public async Task A_result_that_is_recorded_already_cannot_be_recorded_again()
    {
        await using var session = await OpenAsync();
        var preview = await session.PreviewAsync(InspectionTestData.Frame());
        var recorded = await session.RecordAsync(preview);

        var again = await session.RecordAsync(recorded);

        Assert.Equal(InspectionStatus.SessionClosed, again.Status);
        Assert.Single(_repo.Added);
    }

    [Fact]
    public async Task Recording_after_the_champion_changed_predicts_the_picture_again_with_the_new_model()
    {
        await using var session = await OpenAsync();
        var preview = await session.PreviewAsync(InspectionTestData.Frame());
        var newKey = Guid.NewGuid();
        _project.Champion = FakeInspectionRepository.Champion(newKey, 4);

        var recorded = await session.RecordAsync(preview);

        Assert.True(recorded.IsRecorded);
        Assert.Equal(newKey, recorded.ModelKey);
        Assert.Equal(2, _ml.PredictedImages.Count);
        Assert.Equal(preview.WorkPng, _ml.PredictedImages[1].Png);
        Assert.Single(_repo.Inspections);
    }

    // ===== history =====

    [Fact]
    public async Task The_history_is_read_in_pages_of_two_hundred_newest_first()
    {
        for (var i = 1; i <= 250; i++)
        {
            _repo.Inspections.Add(Row(i, defect: i % 2 == 0));
        }

        var first = await _service.ListHistoryAsync(new InspectionHistoryFilter(), null);
        var second = await _service.ListHistoryAsync(new InspectionHistoryFilter(), first.Items[^1].InspectionId);

        Assert.Equal(InspectionStatus.Done, first.Status);
        Assert.Equal(200, first.Items.Count);
        Assert.True(first.HasMore);
        Assert.Equal(250, first.Items[0].InspectionId);
        Assert.Equal(50, second.Items.Count);
        Assert.False(second.HasMore);
        Assert.Equal(1, second.Items[^1].InspectionId);
        Assert.All(_repo.Filters, f => Assert.Equal(200, f.Take));
        Assert.Equal(first.Items[^1].InspectionId, _repo.Filters[1].BeforeId);
    }

    [Fact]
    public async Task History_filters_are_passed_to_the_database_and_rows_are_mapped()
    {
        _repo.Inspections.Add(Row(1, defect: true, source: InspectionDbSource.Folder));
        _repo.Inspections.Add(Row(2, defect: true, source: InspectionDbSource.Camera));
        var from = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var to = new DateTime(2027, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        var page = await _service.ListHistoryAsync(new InspectionHistoryFilter(7, true, InspectionSource.Camera, from, to), null);

        var filter = Assert.Single(_repo.Filters);
        Assert.Equal(7, filter.ProjectId);
        Assert.True(filter.IsDefect);
        Assert.Equal(InspectionDbSource.Camera, filter.Source);
        Assert.Equal(from, filter.FromUtc);
        Assert.Equal(to, filter.ToUtc);
        var item = Assert.Single(page.Items);
        Assert.Equal(InspectionSource.Camera, item.Source);
        Assert.Equal("Scratch", item.DefectTypeName);
        Assert.Equal("Line A", item.ProjectName);
        Assert.Equal("Operator.User", item.Username);
        Assert.Null(item.OriginalName);
    }

    [Fact]
    public async Task The_history_without_a_session_is_not_authorized()
    {
        _session.SignOut();

        var page = await _service.ListHistoryAsync(new InspectionHistoryFilter(), null);

        Assert.Equal(InspectionStatus.NotAuthorized, page.Status);
        Assert.Empty(page.Items);
    }

    [Fact]
    public async Task A_session_the_database_does_not_know_gives_not_authorized_and_the_token_is_zeroed()
    {
        _repo.EndSession(_session.CopyToken()!);

        var page = await _service.ListHistoryAsync(new InspectionHistoryFilter(), null);

        Assert.Equal(InspectionStatus.NotAuthorized, page.Status);
        AssertTokensZeroed();
    }

    [Fact]
    public async Task The_picture_and_the_map_of_a_row_are_read_from_their_paths()
    {
        var image = Guid.NewGuid();
        var picture = StoredPngTests.Png();
        var map = StoredPngTests.Png(extra: 3);
        _store.Files[ProjectPaths.Inspection(_project.StorageKey, image)] = picture;
        _store.Files[ProjectPaths.InspectionMask(_project.StorageKey, image)] = map;

        Assert.Equal(picture, await _service.ReadImageAsync(_project.StorageKey, image));
        Assert.Equal(map, await _service.ReadMaskAsync(_project.StorageKey, image));
        Assert.Null(await _service.ReadImageAsync(_project.StorageKey, Guid.NewGuid()));
        _store.FailReads = true;
        Assert.Null(await _service.ReadImageAsync(_project.StorageKey, image));
    }

    [Fact]
    public async Task A_stored_file_that_is_not_a_work_sized_png_is_unavailable_like_a_missing_one()
    {
        var image = Guid.NewGuid();
        _store.Files[ProjectPaths.Inspection(_project.StorageKey, image)] = [1, 2];
        _store.Files[ProjectPaths.InspectionMask(_project.StorageKey, image)] = StoredPngTests.Png(width: 4096);

        Assert.Null(await _service.ReadImageAsync(_project.StorageKey, image));
        Assert.Null(await _service.ReadMaskAsync(_project.StorageKey, image));
    }

    [Fact]
    public async Task Pictures_are_not_read_without_a_session()
    {
        var image = Guid.NewGuid();
        _store.Files[ProjectPaths.Inspection(_project.StorageKey, image)] = StoredPngTests.Png();
        _session.SignOut();

        Assert.Null(await _service.ReadImageAsync(_project.StorageKey, image));
    }

    // ===== export =====

    private string Destination(string name = "history.csv") => Path.Combine(_temp.Path, name);

    [Fact]
    public async Task Export_writes_a_complete_csv_under_its_name_and_leaves_no_temporary_file()
    {
        for (var i = 1; i <= 3; i++)
        {
            _repo.Inspections.Add(Row(i, defect: i == 2));
        }

        var progress = new List<int>();
        var result = await _service.ExportCsvAsync(new InspectionHistoryFilter(), Destination(), new Progress(progress));

        Assert.Equal(InspectionStatus.Done, result.Status);
        Assert.Equal(3, result.Rows);
        Assert.False(result.Truncated);
        var bytes = await File.ReadAllBytesAsync(Destination());
        Assert.Equal([0xEF, 0xBB, 0xBF], bytes[..3]);
        var lines = System.Text.Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3).Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(4, lines.Length);
        Assert.StartsWith("inspection_id,created_utc,project,source", lines[0], StringComparison.Ordinal);
        Assert.StartsWith("3,", lines[1], StringComparison.Ordinal);
        Assert.Contains(",DEFECT,", lines[2], StringComparison.Ordinal);
        Assert.Equal([Path.GetFileName(Destination())], Directory.GetFiles(_temp.Path).Select(Path.GetFileName));
        Assert.Equal([3], progress);
        AssertTokensZeroed();
    }

    [Fact]
    public async Task Export_replaces_an_existing_file_only_when_it_is_complete()
    {
        await File.WriteAllTextAsync(Destination(), "STALE-CONTENT");
        _repo.Inspections.Add(Row(1));

        var result = await _service.ExportCsvAsync(new InspectionHistoryFilter(), Destination());

        Assert.Equal(InspectionStatus.Done, result.Status);
        Assert.DoesNotContain("STALE-CONTENT", await File.ReadAllTextAsync(Destination()), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Export_reads_all_pages()
    {
        for (var i = 1; i <= 1_234; i++)
        {
            _repo.Inspections.Add(Row(i));
        }

        var result = await _service.ExportCsvAsync(new InspectionHistoryFilter(), Destination());

        Assert.Equal(1_234, result.Rows);
        Assert.All(_repo.Filters, f => Assert.Equal(InspectionRules.ExportPageSize, f.Take));
        Assert.Equal(3, _repo.Filters.Count);
        Assert.Equal(1_235, (await File.ReadAllLinesAsync(Destination())).Length);
    }

    [Fact]
    public async Task Export_stops_at_one_hundred_thousand_rows_and_says_so()
    {
        _repo.KeptPerProject = 200_000;
        for (var i = 1; i <= InspectionRules.MaxExportRows + 7; i++)
        {
            _repo.Inspections.Add(Row(i));
        }

        var result = await _service.ExportCsvAsync(new InspectionHistoryFilter(), Destination());

        Assert.Equal(InspectionStatus.Done, result.Status);
        Assert.Equal(InspectionRules.MaxExportRows, result.Rows);
        Assert.True(result.Truncated);
        Assert.Equal(InspectionRules.MaxExportRows + 1, (await File.ReadAllLinesAsync(Destination())).Length);
    }

    [Fact]
    public async Task Cancelling_an_export_leaves_neither_the_file_nor_a_temporary_one()
    {
        for (var i = 1; i <= 1_200; i++)
        {
            _repo.Inspections.Add(Row(i));
        }

        using var cancellation = new CancellationTokenSource();
        var progress = new Progress(new List<int>(), () => cancellation.Cancel());

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _service.ExportCsvAsync(new InspectionHistoryFilter(), Destination(), progress, cancellation.Token));

        Assert.Empty(Directory.GetFiles(_temp.Path));
    }

    [Fact]
    public async Task A_database_failure_during_an_export_leaves_nothing_behind()
    {
        _repo.Inspections.Add(Row(1));
        _repo.Exception = new DataAccessException("down", new InvalidOperationException());

        await Assert.ThrowsAsync<DataAccessException>(() => _service.ExportCsvAsync(new InspectionHistoryFilter(), Destination()));

        Assert.Empty(Directory.GetFiles(_temp.Path));
    }

    [Fact]
    public async Task An_export_whose_session_ended_writes_nothing()
    {
        _repo.EndSession(_session.CopyToken()!);

        var result = await _service.ExportCsvAsync(new InspectionHistoryFilter(), Destination());

        Assert.Equal(InspectionStatus.NotAuthorized, result.Status);
        Assert.Empty(Directory.GetFiles(_temp.Path));
    }

    [Theory]
    [InlineData("")]
    [InlineData("history.csv")]
    [InlineData(@"\\.\C:\history.csv")]
    public async Task A_destination_that_is_not_a_full_path_to_a_file_is_refused(string path)
    {
        var result = await _service.ExportCsvAsync(new InspectionHistoryFilter(), path);

        Assert.Equal(InspectionStatus.InvalidInput, result.Status);
        Assert.Empty(_repo.Calls);
    }

    [Fact]
    public async Task A_destination_in_a_folder_that_does_not_exist_is_refused()
    {
        var result = await _service.ExportCsvAsync(new InspectionHistoryFilter(), Path.Combine(_temp.Path, "nothing", "history.csv"));

        Assert.Equal(InspectionStatus.InvalidInput, result.Status);
    }

    [Fact]
    public async Task A_destination_that_cannot_be_written_is_a_storage_failure_and_leaves_nothing()
    {
        // A folder with the name of the file: the rename cannot succeed.
        Directory.CreateDirectory(Destination());
        _repo.Inspections.Add(Row(1));

        var result = await _service.ExportCsvAsync(new InspectionHistoryFilter(), Destination());

        Assert.Equal(InspectionStatus.StorageFailed, result.Status);
        Assert.Empty(Directory.GetFiles(_temp.Path));
    }

    private sealed class SyncProgress : IProgress<InspectionProgress>
    {
        public List<InspectionProgress> Reports { get; } = [];

        public void Report(InspectionProgress value) => Reports.Add(value);
    }

    private sealed class CancelAfter(int processed, CancellationTokenSource cancellation) : IProgress<InspectionProgress>
    {
        public void Report(InspectionProgress value)
        {
            if (value.Processed >= processed)
            {
                cancellation.Cancel();
            }
        }
    }

    private sealed class Progress(List<int> rows, Action? onReport = null) : IProgress<int>
    {
        public void Report(int value)
        {
            rows.Add(value);
            onReport?.Invoke();
        }
    }
}
