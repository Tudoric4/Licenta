using System.Security.Cryptography;
using Licenta.Core.Auth;
using Licenta.Core.Data;
using Licenta.Core.Dataset;
using Licenta.Core.Feedback;
using Licenta.Core.Inspection;
using Licenta.Core.Storage;
using Licenta.Tests.Fakes;
using Licenta.Tests.Inspection;

namespace Licenta.Tests.Feedback;

public sealed class FeedbackServiceTests : IDisposable
{
    private const int ProjectId = 4;
    private const long InspectionId = 300;

    /// <summary>The feedback the fake database answers with, and the one the undo tests name.</summary>
    private const long FeedbackId = 501;
    private static readonly AuthenticatedUser Operator = new(9, "Op.User", Role.Operator);

    private readonly List<string> _journal = [];
    private readonly FakeFeedbackRepository _feedback;
    private readonly FakeInspectionRepository _inspections;
    private readonly FakeProjectStore _store;
    private readonly SessionContext _session = new();
    private readonly ListLoggerProvider _logs = new();
    private readonly FeedbackService _service;
    private readonly InspectionProject _project;
    private readonly InspectionResult _result;
    private readonly byte[] _work = InspectionTestData.ImageFile(3, 512);

    public FeedbackServiceTests()
    {
        _feedback = new FakeFeedbackRepository(_journal);
        _inspections = new FakeInspectionRepository(_journal);
        _store = new FakeProjectStore(_journal);
        _service = new FeedbackService(_feedback, _inspections, _store, _session, _logs.CreateLogger<FeedbackService>());

        var fake = _inspections.AddProject(
            ProjectId,
            "Bottles",
            FakeInspectionRepository.Champion(Guid.NewGuid()),
            new InspectionDefectTypeRow(1, 1, "Scratch", true),
            new InspectionDefectTypeRow(2, 2, "Dent", false));
        _project = new InspectionProject(ProjectId, fake.StorageKey, "Bottles", null, 1, null);
        var imageKey = Guid.NewGuid();
        _result = new InspectionResult { IsRecorded = true, InspectionId = InspectionId, ImageKey = imageKey };
        _store.Files[ProjectPaths.Inspection(fake.StorageKey, imageKey)] = _work;
        SignIn(Operator);
    }

    public void Dispose() => _logs.Dispose();

    private byte[] SignIn(AuthenticatedUser user)
    {
        var token = FakeAuthRepository.NewToken();
        _inspections.AddSession([.. token], user.UserId, user.Username);
        SessionContext.Zero(_session.SignIn(user, [.. token]));
        return token;
    }

    private Task<FeedbackResult> Submit(FeedbackLabel label = FeedbackLabel.Ok, byte[]? mask = null, InspectionResult? result = null, CancellationToken cancellationToken = default) =>
        _service.SubmitAsync(_project, result ?? _result, label, mask, cancellationToken);

    /// <summary>The paths of the dataset files the service wrote (everything but the stored inspection).</summary>
    private List<string> WrittenFiles() => [.. _journal.Where(e => e.StartsWith("write:", StringComparison.Ordinal)).Select(e => e["write:".Length..])];

    private void AssertNoFileLeft()
    {
        var written = WrittenFiles();
        Assert.All(written, path => Assert.False(_store.Files.ContainsKey(path), path));
    }

    private void AssertTokensZeroed()
    {
        var tokens = _feedback.ReceivedTokens.Concat(_inspections.ReceivedTokens).ToList();
        Assert.NotEmpty(tokens);
        Assert.All(tokens, token => Assert.All(token, b => Assert.Equal(0, b)));
    }

    // ----- what is recorded

    [Fact]
    public async Task An_ok_feedback_writes_the_files_then_the_row_and_keeps_them_when_the_picture_is_added()
    {
        var result = await Submit();

        Assert.Equal(FeedbackStatus.Done, result.Status);
        Assert.Equal(FeedbackOutcome.Added, result.Outcome);
        Assert.Equal(1, result.PendingCount);
        Assert.Equal(50, result.RetrainThreshold);
        Assert.False(result.RetrainingDue);

        var row = Assert.Single(_feedback.AddedFeedback);
        Assert.Equal(InspectionId, row.InspectionId);
        Assert.False(row.IsDefect);
        Assert.Equal(SHA256.HashData(_work), row.Sha256);
        Assert.Equal(_work.LongLength, row.FileSize);
        Assert.True(ImageProcessor.TryHashWorkCopy(_work, out var hash));
        Assert.Equal(unchecked((long)hash), row.PerceptualHash);
        Assert.Null(row.MaskKey);
        Assert.Null(row.MaskSha256);
        Assert.Null(row.DefectPixels);

        // The original and the working copy, under the new key, written before the row.
        Assert.Equal(
            [ProjectPaths.Original(_project.StorageKey, row.FileKey, ImageFormat.Png), ProjectPaths.Work(_project.StorageKey, row.FileKey)],
            WrittenFiles());
        Assert.All(WrittenFiles(), path => Assert.Equal(_work, _store.Files[path]));
        var add = _journal.IndexOf("feedback:" + nameof(IFeedbackRepository.AddFeedbackAsync));
        Assert.True(_journal.FindLastIndex(e => e.StartsWith("write:", StringComparison.Ordinal)) < add);
        Assert.Empty(_store.Deleted);

        Assert.Equal([(nameof(IFeedbackRepository.AddFeedbackAsync), false)], _feedback.Cancellation);
        AssertTokensZeroed();
        Assert.True(_logs.Contains(7001));
    }

    [Fact]
    public void The_request_never_carries_a_part_of_the_dataset()
    {
        // The database puts a feedback picture in the training part; the application cannot ask otherwise.
        var properties = typeof(NewFeedback).GetProperties().Select(p => p.Name).ToList();
        Assert.DoesNotContain(properties, name => name.Contains("Split", StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData((byte)FeedbackDbOutcome.NearTestImage, FeedbackOutcome.NearTestImage)]
    [InlineData((byte)FeedbackDbOutcome.SameContent, FeedbackOutcome.SameContent)]
    public async Task A_picture_not_added_leaves_no_file(byte dbOutcome, FeedbackOutcome outcome)
    {
        _feedback.AddResult = new AddFeedbackRecord(FeedbackDbStatus.Done, 501, (FeedbackDbOutcome)dbOutcome, null, 3, 50);

        var result = await Submit(FeedbackLabel.Defect, InspectionTestData.MapPng(40));

        Assert.Equal(FeedbackStatus.Done, result.Status);
        Assert.Equal(outcome, result.Outcome);
        Assert.Equal(3, result.PendingCount);
        Assert.Equal(3, WrittenFiles().Count);
        AssertNoFileLeft();
        Assert.Equal(3, _store.Deleted.Count);
    }

    [Fact]
    public async Task A_defect_with_a_mask_writes_the_mask_encoded_again()
    {
        var mask = InspectionTestData.MapPng(120);
        _feedback.AddResult = new AddFeedbackRecord(FeedbackDbStatus.Done, 501, FeedbackDbOutcome.Added, 9001, 50, 50);

        var result = await Submit(FeedbackLabel.Defect, mask);

        Assert.Equal(FeedbackStatus.Done, result.Status);
        Assert.True(result.RetrainingDue);
        var row = Assert.Single(_feedback.AddedFeedback);
        Assert.True(row.IsDefect);
        Assert.Equal(120, row.DefectPixels);
        var maskPath = ProjectPaths.Mask(_project.StorageKey, row.MaskKey!.Value);
        var stored = _store.Files[maskPath];
        Assert.Equal(SHA256.HashData(stored), row.MaskSha256);
        var pixels = new byte[512 * 512];
        Assert.True(MaskCodec.TryDecodeInto(stored, pixels));
        Assert.Equal(120, pixels.Count(p => p == 1));
        Assert.Equal(3, WrittenFiles().Count);
        Assert.Contains(nameof(IInspectionRepository.GetChampionAsync), _inspections.Calls);
        AssertTokensZeroed();
    }

    [Fact]
    public async Task A_mask_without_marked_pixels_is_no_mask()
    {
        var result = await Submit(FeedbackLabel.Defect, InspectionTestData.MapPng(0));

        Assert.Equal(FeedbackStatus.Done, result.Status);
        var row = Assert.Single(_feedback.AddedFeedback);
        Assert.True(row.IsDefect);
        Assert.Null(row.MaskKey);
        Assert.Equal(2, WrittenFiles().Count);
        Assert.Empty(_inspections.Calls);
    }

    [Fact]
    public async Task A_defect_without_a_mask_is_recorded_without_one()
    {
        var result = await Submit(FeedbackLabel.Defect);

        Assert.Equal(FeedbackStatus.Done, result.Status);
        Assert.True(Assert.Single(_feedback.AddedFeedback).IsDefect);
        Assert.Equal(2, WrittenFiles().Count);
    }

    [Fact]
    public async Task The_pixels_of_a_deactivated_type_are_cleared_and_the_rest_is_kept()
    {
        // Half of the marked pixels are of "Dent", which is not active any more.
        var mask = new byte[512 * 512];
        mask.AsSpan(0, 40).Fill(1);
        mask.AsSpan(1000, 60).Fill(2);

        var result = await Submit(FeedbackLabel.Defect, MaskCodec.Encode(mask));

        Assert.Equal(FeedbackStatus.Done, result.Status);
        var row = Assert.Single(_feedback.AddedFeedback);
        Assert.Equal(40, row.DefectPixels);
        var pixels = new byte[512 * 512];
        Assert.True(MaskCodec.TryDecodeInto(_store.Files[ProjectPaths.Mask(_project.StorageKey, row.MaskKey!.Value)], pixels));
        Assert.Equal(40, pixels.Count(p => p == 1));
        Assert.Equal(0, pixels.Count(p => p == 2));
    }

    [Fact]
    public async Task A_mask_of_a_deactivated_type_only_is_no_mask()
    {
        var mask = new byte[512 * 512];
        mask.AsSpan(1000, 60).Fill(2);

        var result = await Submit(FeedbackLabel.Defect, MaskCodec.Encode(mask));

        Assert.Equal(FeedbackStatus.Done, result.Status);
        var row = Assert.Single(_feedback.AddedFeedback);
        Assert.True(row.IsDefect);
        Assert.Null(row.MaskKey);
        Assert.Equal(2, WrittenFiles().Count);
    }

    // ----- refused before anything is written

    public static TheoryData<string> BadMasks => new()
    {
        "unknown type",
        "not a png",
        "wrong size",
        "empty",
    };

    [Theory]
    [MemberData(nameof(BadMasks))]
    public async Task A_mask_that_breaks_a_rule_is_refused_without_writing(string kind)
    {
        var mask = kind switch
        {
            "unknown type" => InspectionTestData.MapPng(10, 7),
            "not a png" => [1, 2, 3, 4],
            "wrong size" => InspectionTestData.ImageFile(1, 64),
            _ => [],
        };

        var result = await Submit(FeedbackLabel.Defect, mask);

        Assert.Equal(FeedbackStatus.InvalidInput, result.Status);
        Assert.Empty(WrittenFiles());
        Assert.Empty(_feedback.Calls);
        Assert.True(_logs.Contains(7004));
    }

    [Fact]
    public async Task A_mask_with_an_ok_label_is_refused()
    {
        var result = await Submit(FeedbackLabel.Ok, InspectionTestData.MapPng(10));

        Assert.Equal(FeedbackStatus.InvalidInput, result.Status);
        Assert.Empty(_journal);
    }

    [Fact]
    public async Task A_result_that_is_not_recorded_is_refused()
    {
        Assert.Equal(FeedbackStatus.InvalidInput, (await Submit(result: _result with { IsRecorded = false })).Status);
        Assert.Equal(FeedbackStatus.InvalidInput, (await Submit(result: _result with { InspectionId = null })).Status);
        Assert.Equal(FeedbackStatus.InvalidInput, (await Submit(result: _result with { ImageKey = Guid.Empty })).Status);
        Assert.Equal(FeedbackStatus.InvalidInput, (await Submit((FeedbackLabel)7)).Status);
        Assert.Empty(_journal);
    }

    [Fact]
    public async Task Without_a_session_nothing_is_read_or_written()
    {
        SessionContext.Zero(_session.SignOut());

        var result = await Submit();

        Assert.Equal(FeedbackStatus.NotAuthorized, result.Status);
        Assert.Empty(_journal);
    }

    [Fact]
    public async Task A_missing_stored_picture_is_image_unavailable()
    {
        _store.Files.Clear();

        var result = await Submit();

        Assert.Equal(FeedbackStatus.ImageUnavailable, result.Status);
        Assert.Empty(WrittenFiles());
        Assert.Empty(_feedback.Calls);
    }

    [Fact]
    public async Task A_stored_picture_that_is_not_a_working_copy_is_image_unavailable()
    {
        _store.Files[ProjectPaths.Inspection(_project.StorageKey, _result.ImageKey)] = InspectionTestData.ImageFile(3, 64);

        var result = await Submit();

        Assert.Equal(FeedbackStatus.ImageUnavailable, result.Status);
        Assert.Empty(WrittenFiles());
    }

    [Theory]
    [InlineData((byte)InspectionDbStatus.Unauthorized, FeedbackStatus.NotAuthorized)]
    [InlineData((byte)InspectionDbStatus.ProjectUnavailable, FeedbackStatus.ProjectUnavailable)]
    [InlineData((byte)InspectionDbStatus.NoChampion, FeedbackStatus.ProjectUnavailable)]
    public async Task The_types_of_the_project_must_be_readable_for_a_mask(byte refusal, FeedbackStatus expected)
    {
        switch ((InspectionDbStatus)refusal)
        {
            case InspectionDbStatus.Unauthorized:
                _inspections.EndSession(_session.CopyToken()!);
                break;
            case InspectionDbStatus.ProjectUnavailable:
                _inspections.Projects[ProjectId].IsArchived = true;
                break;
            default:
                _inspections.Projects[ProjectId].Champion = null;
                break;
        }

        var result = await Submit(FeedbackLabel.Defect, InspectionTestData.MapPng(10));

        Assert.Equal(expected, result.Status);
        Assert.Empty(WrittenFiles());
        Assert.Empty(_feedback.Calls);
    }

    // ----- refused by the database: the files go

    [Theory]
    [InlineData((byte)FeedbackDbStatus.Unauthorized, FeedbackStatus.NotAuthorized)]
    [InlineData((byte)FeedbackDbStatus.InvalidInput, FeedbackStatus.InvalidInput)]
    [InlineData((byte)FeedbackDbStatus.NotFound, FeedbackStatus.NotFound)]
    [InlineData((byte)FeedbackDbStatus.Conflict, FeedbackStatus.DatasetFull)]
    [InlineData((byte)FeedbackDbStatus.Archived, FeedbackStatus.ProjectUnavailable)]
    public async Task A_refusal_deletes_the_files_written(byte status, FeedbackStatus expected)
    {
        _feedback.AddResult = new AddFeedbackRecord((FeedbackDbStatus)status);

        var result = await Submit(FeedbackLabel.Defect, InspectionTestData.MapPng(30));

        Assert.Equal(expected, result.Status);
        Assert.Null(result.Outcome);
        Assert.Equal(3, WrittenFiles().Count);
        AssertNoFileLeft();
        Assert.True(_logs.Contains(7002));
    }

    [Fact]
    public async Task A_recorded_feedback_is_named_by_the_id_the_database_gave_it()
    {
        _feedback.AddResult = new AddFeedbackRecord(FeedbackDbStatus.Done, 733, FeedbackDbOutcome.Added, 9001, 1, 50);

        var result = await Submit();

        // What an undo of this feedback has to name.
        Assert.Equal(733, result.FeedbackId);
    }

    [Fact]
    public async Task A_duplicate_names_the_feedback_the_inspection_already_has_and_deletes_the_files_written()
    {
        _feedback.AddResult = new AddFeedbackRecord(FeedbackDbStatus.Duplicate, 733);

        var result = await Submit(FeedbackLabel.Defect, InspectionTestData.MapPng(30));

        Assert.Equal(new FeedbackResult(FeedbackStatus.AlreadyGiven, FeedbackId: 733), result);
        Assert.Equal(3, WrittenFiles().Count);
        AssertNoFileLeft();
        Assert.True(_logs.Contains(7002));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(0L)]
    [InlineData(-4L)]
    public async Task A_duplicate_that_does_not_name_the_feedback_breaks_the_contract(long? feedbackId)
    {
        _feedback.AddResult = new AddFeedbackRecord(FeedbackDbStatus.Duplicate, feedbackId);

        await Assert.ThrowsAsync<DataAccessException>(() => Submit());

        // Nothing was written for a refusal: the files go.
        AssertNoFileLeft();
    }

    [Theory]
    [InlineData(null)]
    [InlineData(0L)]
    public async Task A_recorded_feedback_without_an_id_breaks_the_contract_and_keeps_the_files(long? feedbackId)
    {
        _feedback.AddResult = new AddFeedbackRecord(FeedbackDbStatus.Done, feedbackId, FeedbackDbOutcome.Added, 9001, 1, 50);

        await Assert.ThrowsAsync<DataAccessException>(() => Submit());

        Assert.All(WrittenFiles(), path => Assert.True(_store.Files.ContainsKey(path)));
    }

    [Fact]
    public async Task An_unknown_status_deletes_the_files_and_throws()
    {
        _feedback.AddResult = new AddFeedbackRecord(FeedbackDbStatus.InUse);

        await Assert.ThrowsAsync<DataAccessException>(() => Submit());

        AssertNoFileLeft();
    }

    [Fact]
    public async Task An_answer_that_breaks_the_contract_keeps_the_files_and_throws()
    {
        // Added without an image: what the row is cannot be known.
        _feedback.AddResult = new AddFeedbackRecord(FeedbackDbStatus.Done, 501, FeedbackDbOutcome.Added, null, 1, 50);

        await Assert.ThrowsAsync<DataAccessException>(() => Submit());

        Assert.All(WrittenFiles(), path => Assert.True(_store.Files.ContainsKey(path)));
    }

    [Fact]
    public async Task A_failed_database_call_keeps_the_files_and_throws()
    {
        _feedback.Exception = new DataAccessException("down", new InvalidOperationException());

        await Assert.ThrowsAsync<DataAccessException>(() => Submit());

        Assert.Equal(2, WrittenFiles().Count);
        Assert.All(WrittenFiles(), path => Assert.True(_store.Files.ContainsKey(path)));
        Assert.Empty(_store.Deleted);
        Assert.True(_logs.Contains(7008));
        AssertTokensZeroed();
    }

    [Fact]
    public async Task A_failed_write_removes_what_was_written_and_sends_nothing()
    {
        _store.FailWritesAfter = 1;

        var result = await Submit(FeedbackLabel.Defect, InspectionTestData.MapPng(30));

        Assert.Equal(FeedbackStatus.StorageFailed, result.Status);
        Assert.Empty(_feedback.Calls);
        AssertNoFileLeft();
        Assert.True(_logs.Contains(7005));
    }

    [Fact]
    public async Task A_sign_out_before_the_call_removes_the_files()
    {
        _store.Journal.Clear();
        var signedOut = false;
        _inspections.OnCall = _ =>
        {
            // Sign-out while the mask is being checked: the files are written, then the session is gone.
            SessionContext.Zero(_session.SignOut());
            signedOut = true;
        };

        var result = await Submit(FeedbackLabel.Defect, InspectionTestData.MapPng(30));

        Assert.True(signedOut);
        Assert.Equal(FeedbackStatus.NotAuthorized, result.Status);
        Assert.Empty(_feedback.Calls);
        AssertNoFileLeft();
    }

    // ----- taking a feedback back: the row first, then the files the database names

    private const string UndoCall = "feedback:" + nameof(IFeedbackRepository.UndoFeedbackAsync);

    /// <summary>A picture of the dataset on disk (original, working copy, mask) and the answer that names it as removed.</summary>
    private (string Original, string Work, string Mask) RemovedPicture(Guid storageKey, bool withMask = true, int pending = 4, int threshold = 50)
    {
        var fileKey = Guid.NewGuid();
        var maskKey = Guid.NewGuid();
        var paths = (ProjectPaths.Original(storageKey, fileKey, ImageFormat.Png), ProjectPaths.Work(storageKey, fileKey), ProjectPaths.Mask(storageKey, maskKey));
        _store.Files[paths.Item1] = _work;
        _store.Files[paths.Item2] = _work;
        if (withMask)
        {
            _store.Files[paths.Item3] = [1, 2, 3];
        }

        _feedback.UndoResult = new UndoFeedbackRecord(FeedbackDbStatus.Done, storageKey, fileKey, ImageFormat.Png, withMask ? maskKey : null, pending, threshold);
        return paths;
    }

    [Fact]
    public async Task An_undo_asks_the_database_first_and_then_deletes_the_files_it_names()
    {
        // Not the storage key this window knows: the files are the ones the database names.
        var storageKey = Guid.NewGuid();
        var (original, work, mask) = RemovedPicture(storageKey);

        var result = await _service.UndoAsync(_result, FeedbackId);

        Assert.Equal(new FeedbackUndoResult(FeedbackUndoStatus.Done, true, 4, 50), result);
        Assert.Equal([InspectionId], _feedback.UndoneInspections);

        // The feedback is named: the database never takes back "whatever the inspection has now".
        Assert.Equal([FeedbackId], _feedback.UndoneFeedback);
        Assert.Equal([original, work, mask], _store.Deleted);
        Assert.DoesNotContain(original, _store.Files.Keys);
        Assert.DoesNotContain(work, _store.Files.Keys);
        Assert.DoesNotContain(mask, _store.Files.Keys);

        // The row before the files: nothing is deleted before the database answered.
        var call = _journal.IndexOf(UndoCall);
        Assert.True(call >= 0);
        Assert.True(call < _journal.FindIndex(e => e.StartsWith("delete:", StringComparison.Ordinal)));
        Assert.DoesNotContain(_journal, e => e.StartsWith("read:", StringComparison.Ordinal) || e.StartsWith("write:", StringComparison.Ordinal));

        // The stored picture of the inspection is not a file of the dataset: it stays.
        Assert.True(_store.Files.ContainsKey(ProjectPaths.Inspection(_project.StorageKey, _result.ImageKey)));
        Assert.Equal([(nameof(IFeedbackRepository.UndoFeedbackAsync), false)], _feedback.Cancellation);
        AssertTokensZeroed();
        Assert.True(_logs.Contains(7009));
    }

    [Fact]
    public async Task An_undo_of_a_picture_without_a_mask_deletes_its_two_files()
    {
        var (original, work, mask) = RemovedPicture(_project.StorageKey, withMask: false, pending: 0, threshold: 0);

        var result = await _service.UndoAsync(_result, FeedbackId);

        Assert.Equal(new FeedbackUndoResult(FeedbackUndoStatus.Done, true, 0, 0), result);
        Assert.Equal([original, work], _store.Deleted);
        Assert.DoesNotContain(_journal, e => e == "delete:" + mask);
    }

    [Fact]
    public async Task An_undo_of_a_feedback_that_added_nothing_deletes_no_file()
    {
        _feedback.UndoResult = new UndoFeedbackRecord(FeedbackDbStatus.Done, PendingCount: 7, RetrainThreshold: 50);

        var result = await _service.UndoAsync(_result, FeedbackId);

        Assert.Equal(new FeedbackUndoResult(FeedbackUndoStatus.Done, false, 7, 50), result);
        Assert.Equal([UndoCall], _journal);
        Assert.Empty(_store.Deleted);
        Assert.True(_logs.Contains(7009));
    }

    [Theory]
    [InlineData((byte)FeedbackDbStatus.Unauthorized, FeedbackUndoStatus.NotAuthorized)]
    [InlineData((byte)FeedbackDbStatus.InvalidInput, FeedbackUndoStatus.InvalidInput)]
    [InlineData((byte)FeedbackDbStatus.NotFound, FeedbackUndoStatus.NoFeedback)]
    [InlineData((byte)FeedbackDbStatus.NotOwner, FeedbackUndoStatus.NotOwner)]
    [InlineData((byte)FeedbackDbStatus.Archived, FeedbackUndoStatus.ProjectUnavailable)]
    [InlineData((byte)FeedbackDbStatus.Conflict, FeedbackUndoStatus.AlreadyUsed)]
    [InlineData((byte)FeedbackDbStatus.InUse, FeedbackUndoStatus.TrainingRunning)]
    public async Task A_refused_undo_deletes_nothing(byte status, FeedbackUndoStatus expected)
    {
        var files = _store.Files.Count;
        _feedback.UndoResult = new UndoFeedbackRecord((FeedbackDbStatus)status);

        var result = await _service.UndoAsync(_result, FeedbackId);

        Assert.Equal(new FeedbackUndoResult(expected), result);
        Assert.Equal([UndoCall], _journal);
        Assert.Equal(files, _store.Files.Count);
        Assert.True(_logs.Contains(7010));
        Assert.False(_logs.Contains(7009));
        AssertTokensZeroed();
    }

    [Fact]
    public async Task An_unknown_undo_status_throws_and_deletes_nothing()
    {
        _feedback.UndoResult = new UndoFeedbackRecord(FeedbackDbStatus.Duplicate);

        await Assert.ThrowsAsync<DataAccessException>(() => _service.UndoAsync(_result, FeedbackId));

        Assert.Equal([UndoCall], _journal);
    }

    public static TheoryData<string> BrokenUndoAnswers => ["no queue", "no threshold", "file without storage", "storage without file", "mask without file", "no format"];

    [Theory]
    [MemberData(nameof(BrokenUndoAnswers))]
    public async Task An_undo_answer_that_breaks_the_contract_throws_and_deletes_nothing(string kind)
    {
        var (storage, file, mask) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        _feedback.UndoResult = kind switch
        {
            "no queue" => new UndoFeedbackRecord(FeedbackDbStatus.Done, storage, file, ImageFormat.Png, null, null, 50),
            "no threshold" => new UndoFeedbackRecord(FeedbackDbStatus.Done, storage, file, ImageFormat.Png, null, 1, null),
            "file without storage" => new UndoFeedbackRecord(FeedbackDbStatus.Done, null, file, ImageFormat.Png, null, 1, 50),
            "storage without file" => new UndoFeedbackRecord(FeedbackDbStatus.Done, storage, null, ImageFormat.Png, null, 1, 50),
            "mask without file" => new UndoFeedbackRecord(FeedbackDbStatus.Done, null, null, null, mask, 1, 50),
            _ => new UndoFeedbackRecord(FeedbackDbStatus.Done, storage, file, null, mask, 1, 50),
        };

        await Assert.ThrowsAsync<DataAccessException>(() => _service.UndoAsync(_result, FeedbackId));

        Assert.Equal([UndoCall], _journal);
        Assert.Empty(_store.Deleted);
    }

    [Fact]
    public async Task A_failed_undo_call_deletes_nothing_and_throws()
    {
        var files = _store.Files.Count;
        RemovedPicture(_project.StorageKey);
        _feedback.Exception = new DataAccessException("down", new InvalidOperationException());

        await Assert.ThrowsAsync<DataAccessException>(() => _service.UndoAsync(_result, FeedbackId));

        // Whether the row is gone is not known, and the files are named only by the answer.
        Assert.Equal([UndoCall], _journal);
        Assert.Equal(files + 3, _store.Files.Count);
        Assert.True(_logs.Contains(7012));
        AssertTokensZeroed();
    }

    [Fact]
    public async Task A_file_that_cannot_be_deleted_does_not_change_the_result()
    {
        var (original, work, mask) = RemovedPicture(_project.StorageKey);
        _store.FailDeletes = true;

        var result = await _service.UndoAsync(_result, FeedbackId);

        // The rows are gone whatever happens to the files: every file is still tried.
        Assert.Equal(new FeedbackUndoResult(FeedbackUndoStatus.Done, true, 4, 50), result);
        Assert.Equal(["delete:" + original, "delete:" + work, "delete:" + mask], _journal.Where(e => e.StartsWith("delete:", StringComparison.Ordinal)));
        Assert.True(_logs.Contains(7011));
        Assert.True(_logs.Contains(7009));
    }

    [Fact]
    public async Task An_undo_of_a_result_that_is_not_recorded_is_refused()
    {
        Assert.Equal(FeedbackUndoStatus.InvalidInput, (await _service.UndoAsync(_result with { IsRecorded = false }, FeedbackId)).Status);
        Assert.Equal(FeedbackUndoStatus.InvalidInput, (await _service.UndoAsync(_result with { InspectionId = null }, FeedbackId)).Status);
        Assert.Equal(FeedbackUndoStatus.InvalidInput, (await _service.UndoAsync(_result with { InspectionId = 0 }, FeedbackId)).Status);
        Assert.Empty(_journal);
    }

    [Theory]
    [InlineData(0L)]
    [InlineData(-1L)]
    public async Task An_undo_that_names_no_feedback_is_refused_without_a_call(long feedbackId)
    {
        Assert.Equal(FeedbackUndoStatus.InvalidInput, (await _service.UndoAsync(_result, feedbackId)).Status);
        Assert.Empty(_journal);
    }

    [Fact]
    public async Task An_undo_sent_again_names_the_same_feedback_and_deletes_the_files_the_second_answer_names()
    {
        // The first answer is lost: nothing is deleted, and the caller does not know.
        var (original, work, mask) = RemovedPicture(_project.StorageKey);
        _feedback.Exception = new DataAccessException("down", new InvalidOperationException());
        await Assert.ThrowsAsync<DataAccessException>(() => _service.UndoAsync(_result, FeedbackId));
        Assert.Empty(_store.Deleted);

        // The database answers the repetition as the same success, with the same keys.
        _feedback.Exception = null;
        var result = await _service.UndoAsync(_result, FeedbackId);

        Assert.Equal(new FeedbackUndoResult(FeedbackUndoStatus.Done, true, 4, 50), result);
        Assert.Equal([FeedbackId, FeedbackId], _feedback.UndoneFeedback);
        Assert.Equal([original, work, mask], _store.Deleted);
    }

    [Fact]
    public async Task Without_a_session_no_undo_is_sent()
    {
        SessionContext.Zero(_session.SignOut());

        var result = await _service.UndoAsync(_result, FeedbackId);

        Assert.Equal(FeedbackUndoStatus.NotAuthorized, result.Status);
        Assert.Empty(_journal);
        Assert.True(_logs.Contains(7007));
    }

    [Fact]
    public void The_undo_runs_off_the_calling_thread()
    {
        RemovedPicture(_project.StorageKey);
        var caller = Environment.CurrentManagedThreadId;
        DispatcherLikeContext.Run(async () =>
        {
            var result = await _service.UndoAsync(_result, FeedbackId);
            Assert.Equal(FeedbackUndoStatus.Done, result.Status);
        });

        Assert.Single(_feedback.CallThreads);
        Assert.DoesNotContain(caller, _feedback.CallThreads);
        Assert.Equal(3, _store.Deleted.Count);
    }

    [Fact]
    public async Task A_cancelled_undo_sends_nothing()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _service.UndoAsync(_result, FeedbackId, cts.Token));

        Assert.Empty(_journal);
    }

    [Fact]
    public async Task A_cancellation_after_the_undo_was_sent_does_not_stop_it()
    {
        RemovedPicture(_project.StorageKey);
        using var cts = new CancellationTokenSource();
        _feedback.OnCall = _ => cts.Cancel();

        var result = await _service.UndoAsync(_result, FeedbackId, cts.Token);

        // The rows are gone: the files go too, cancelled or not.
        Assert.Equal(FeedbackUndoStatus.Done, result.Status);
        Assert.Equal(3, _store.Deleted.Count);
    }

    [Fact]
    public async Task Nothing_secret_is_logged_by_an_undo()
    {
        var token = _session.CopyToken()!;
        RemovedPicture(_project.StorageKey);
        await _service.UndoAsync(_result, FeedbackId);
        _feedback.UndoResult = new UndoFeedbackRecord(FeedbackDbStatus.NotOwner);
        await _service.UndoAsync(_result, FeedbackId);

        Assert.DoesNotContain(Convert.ToHexString(token), _logs.AllText, StringComparison.OrdinalIgnoreCase);
        SessionContext.Zero(token);
    }

    // ----- what the repository accepts from usp_Feedback_Add for a duplicate

    [Fact]
    public void A_duplicate_is_accepted_only_with_the_id_of_the_existing_feedback_and_nothing_else()
    {
        var valid = new AddFeedbackRecord(FeedbackDbStatus.Duplicate, 12);
        Assert.Same(valid, SqlAuthRepository.CheckExistingFeedback(valid));

        AddFeedbackRecord[] broken =
        [
            new(FeedbackDbStatus.Duplicate),
            new(FeedbackDbStatus.Duplicate, 0),
            new(FeedbackDbStatus.Duplicate, -3),
            new(FeedbackDbStatus.Duplicate, 12, FeedbackDbOutcome.Added),
            new(FeedbackDbStatus.Duplicate, 12, ImageId: 4),
            new(FeedbackDbStatus.Duplicate, 12, PendingCount: 1),
            new(FeedbackDbStatus.Duplicate, 12, RetrainThreshold: 50),
            new(FeedbackDbStatus.NotFound, 12),
        ];
        Assert.All(broken, record => Assert.Throws<InvalidDataException>(() => SqlAuthRepository.CheckExistingFeedback(record)));
    }

    // ----- what the repository accepts from usp_Feedback_Undo

    [Fact]
    public void An_undone_feedback_is_accepted_with_all_the_keys_of_its_picture_or_none()
    {
        var (storage, file, mask) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        UndoFeedbackRecord[] valid =
        [
            new(FeedbackDbStatus.Done, PendingCount: 0, RetrainThreshold: 0),
            new(FeedbackDbStatus.Done, storage, file, ImageFormat.Png, null, 10_000, 10_000),
            new(FeedbackDbStatus.Done, storage, file, ImageFormat.Png, mask, 3, 50),
        ];
        Assert.All(valid, record => Assert.Same(record, SqlAuthRepository.CheckUndoneFeedback(record)));
        Assert.Equal([false, true, true], valid.Select(r => r.PictureRemoved));

        UndoFeedbackRecord[] broken =
        [
            new(FeedbackDbStatus.NotFound, PendingCount: 0, RetrainThreshold: 0),
            new(FeedbackDbStatus.Done),
            new(FeedbackDbStatus.Done, PendingCount: -1, RetrainThreshold: 50),
            new(FeedbackDbStatus.Done, PendingCount: 10_001, RetrainThreshold: 50),
            new(FeedbackDbStatus.Done, PendingCount: 1, RetrainThreshold: -1),
            new(FeedbackDbStatus.Done, PendingCount: 1, RetrainThreshold: 10_001),
            new(FeedbackDbStatus.Done, storage, null, null, null, 1, 50),
            new(FeedbackDbStatus.Done, null, file, ImageFormat.Png, null, 1, 50),
            new(FeedbackDbStatus.Done, storage, file, null, null, 1, 50),
            new(FeedbackDbStatus.Done, null, null, ImageFormat.Png, null, 1, 50),
            new(FeedbackDbStatus.Done, null, null, null, mask, 1, 50),
            new(FeedbackDbStatus.Done, storage, file, ImageFormat.Jpeg, null, 1, 50),
            new(FeedbackDbStatus.Done, Guid.Empty, file, ImageFormat.Png, null, 1, 50),
            new(FeedbackDbStatus.Done, storage, Guid.Empty, ImageFormat.Png, null, 1, 50),
            new(FeedbackDbStatus.Done, storage, file, ImageFormat.Png, Guid.Empty, 1, 50),
        ];
        Assert.All(broken, record => Assert.Throws<InvalidDataException>(() => SqlAuthRepository.CheckUndoneFeedback(record)));
    }

    [Fact]
    public void The_undo_procedure_answers_only_the_statuses_of_its_contract()
    {
        // 8 belongs to the undo alone; 3 (a second feedback) is never an answer of an undo.
        Assert.Equal(FeedbackDbStatus.NotOwner, SqlAuthRepository.MapFeedbackStatus(8, SqlAuthRepository.FeedbackUndoStatuses));
        Assert.Throws<InvalidDataException>(() => SqlAuthRepository.MapFeedbackStatus(3, SqlAuthRepository.FeedbackUndoStatuses));
        Assert.Throws<InvalidDataException>(() => SqlAuthRepository.MapFeedbackStatus(9, SqlAuthRepository.FeedbackUndoStatuses));
        Assert.Throws<InvalidDataException>(() => SqlAuthRepository.MapFeedbackStatus(8, SqlAuthRepository.FeedbackAddStatuses));
    }

    // ----- threads and cancellation

    [Fact]
    public void The_work_runs_off_the_calling_thread()
    {
        var caller = Environment.CurrentManagedThreadId;
        DispatcherLikeContext.Run(async () =>
        {
            var result = await Submit(FeedbackLabel.Defect, InspectionTestData.MapPng(30));
            Assert.Equal(FeedbackStatus.Done, result.Status);
        });

        Assert.Equal(3, _store.WriteThreads.Count);
        Assert.DoesNotContain(caller, _store.WriteThreads);
        Assert.DoesNotContain(caller, _feedback.CallThreads);
    }

    [Fact]
    public async Task A_cancelled_submit_sends_nothing_and_leaves_no_file()
    {
        using var cts = new CancellationTokenSource();
        _inspections.OnCall = _ => cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Submit(FeedbackLabel.Defect, InspectionTestData.MapPng(30), cancellationToken: cts.Token));

        Assert.Empty(_feedback.Calls);
        AssertNoFileLeft();
    }

    [Fact]
    public async Task A_cancellation_after_the_call_was_sent_does_not_stop_it()
    {
        using var cts = new CancellationTokenSource();
        _feedback.OnCall = _ => cts.Cancel();

        var result = await Submit(cancellationToken: cts.Token);

        Assert.Equal(FeedbackStatus.Done, result.Status);
        Assert.All(WrittenFiles(), path => Assert.True(_store.Files.ContainsKey(path)));
    }

    [Fact]
    public async Task Nothing_secret_is_logged()
    {
        var token = _session.CopyToken()!;
        _feedback.AddResult = new AddFeedbackRecord(FeedbackDbStatus.Duplicate, FeedbackId);

        await Submit();

        var text = _logs.AllText;
        Assert.DoesNotContain(Convert.ToHexString(token), text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(Convert.ToHexString(SHA256.HashData(_work)), text, StringComparison.OrdinalIgnoreCase);
        SessionContext.Zero(token);
    }
}
