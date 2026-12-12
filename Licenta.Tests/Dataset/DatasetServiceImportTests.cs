using System.Security.Cryptography;
using Licenta.Core.Auth;
using Licenta.Core.Data;
using Licenta.Core.Dataset;
using Licenta.Core.Storage;
using Licenta.Tests.Fakes;
using Licenta.Tests.Storage;
using SkiaSharp;

namespace Licenta.Tests.Dataset;

public sealed class DatasetServiceImportTests : IDisposable
{
    private static readonly AuthenticatedUser Admin = new(1, "Admin.User", Role.Admin);

    private readonly List<string> _journal = [];
    private readonly FakeDatasetRepository _repository;
    private readonly FakeProjectStore _store;
    private readonly SessionContext _session = new();
    private readonly ManualTimeProvider _time = new();
    private readonly ListLoggerProvider _logs = new();
    private readonly TempDirectory _temp = new();
    private readonly DatasetService _service;
    private readonly ProjectInfo _project = TestData.Project(7, 20);

    public DatasetServiceImportTests()
    {
        _repository = new FakeDatasetRepository(_journal);
        _store = new FakeProjectStore(_journal);
        _service = new DatasetService(_repository, _store, _session, _time, _logs.CreateLogger<DatasetService>());
        _session.SignIn(Admin, FakeAuthRepository.NewToken());
    }

    public void Dispose()
    {
        _logs.Dispose();
        _temp.Dispose();
    }

    // ----- helpers -----

    private string WriteFile(string name, byte[] content)
    {
        var path = _temp.Combine(name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, content);
        return path;
    }

    private string PatternPng(int seed, string? name = null)
    {
        using var bitmap = TestImages.Pattern(256, 192, seed);
        return WriteFile(name ?? $"img{seed}.png", TestImages.Png(bitmap));
    }

    private string[] PatternPngs(int count, int firstSeed = 1) => [.. Enumerable.Range(firstSeed, count).Select(seed => PatternPng(seed))];

    private void AssertTokensZeroed()
    {
        Assert.NotEmpty(_repository.ReceivedTokens);
        Assert.All(_repository.ReceivedTokens, token => Assert.All(token, b => Assert.Equal(0, b)));
    }

    private string[] StoredPaths() => [.. _store.Files.Keys.Order(StringComparer.Ordinal)];

    private static string Hex(byte[] content) => Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant();

    private static ulong HashOfFile(byte[] content)
    {
        Assert.Equal(ImageRejection.None, ImageProcessor.TryPrepare(content, null, out var prepared));
        return prepared!.PerceptualHash;
    }

    // ----- the happy path -----

    [Fact]
    public async Task Files_are_imported_with_the_original_the_working_copy_and_one_row_each()
    {
        var files = PatternPngs(3);

        var result = await _service.ImportFilesAsync(_project, files, ImageLabel.Defect);

        Assert.Equal(DatasetStatus.Done, result.Status);
        Assert.Equal(3, result.Imported);
        Assert.Equal(0, result.Rejected);
        Assert.Equal(0, result.Duplicates);
        Assert.False(result.Cancelled);
        Assert.Equal(3, _repository.AddedRows.Count);
        Assert.Equal(6, _store.Files.Count);

        for (var i = 0; i < 3; i++)
        {
            var row = _repository.AddedRows[i];
            var content = await File.ReadAllBytesAsync(files[i]);
            Assert.Equal(_project.ProjectId, row.ProjectId);
            Assert.Equal(ImageFormat.Png, row.Format);
            Assert.Equal(Path.GetFileName(files[i]), row.OriginalName);
            Assert.Equal(ImageLabel.Defect, row.Label);
            Assert.Equal(ImageSource.File, row.Source);
            Assert.Equal(SHA256.HashData(content), row.Sha256);
            Assert.Equal(HashOfFile(content), row.PerceptualHash);
            Assert.Equal(256, row.Width);
            Assert.Equal(192, row.Height);
            Assert.Equal(content.LongLength, row.FileSize);
            Assert.NotEqual(Guid.Empty, row.FileKey);
            Assert.NotEqual(Guid.Empty, row.GroupKey);

            Assert.Equal(content, _store.Files[ProjectPaths.Original(_project.StorageKey, row.FileKey, row.Format)]);
            using var work = TestImages.Decode(_store.Files[ProjectPaths.Work(_project.StorageKey, row.FileKey)]);
            Assert.Equal(512, work.Width);
            Assert.Equal(512, work.Height);
        }

        Assert.Equal(3, _repository.AddedRows.Select(r => r.FileKey).Distinct().Count());
        AssertTokensZeroed();
    }

    [Fact]
    public async Task For_every_file_the_files_are_written_before_the_row()
    {
        await _service.ImportFilesAsync(_project, PatternPngs(2), ImageLabel.Ok);

        string[] kinds = [.. _journal.Select(entry => entry.StartsWith("write:", StringComparison.Ordinal) ? (entry.Contains("/original/", StringComparison.Ordinal) ? "original" : "work") : entry)];
        Assert.Equal(
            ["repo:ListImagesAsync", "original", "work", "repo:AddImageAsync", "original", "work", "repo:AddImageAsync"],
            kinds);
    }

    [Fact]
    public async Task The_format_comes_from_the_content_and_not_from_the_name()
    {
        using var bitmap = TestImages.Pattern(200, 200, 4);
        var png = TestImages.Png(bitmap);
        var jpeg = TestImages.Jpeg(bitmap);
        var files = new[]
        {
            WriteFile("really-a-png.jpg", png),
            WriteFile("really-a-jpeg.png", jpeg),
            WriteFile("noextension", TestImages.Encode(bitmap, SKEncodedImageFormat.Webp)),
            WriteFile("bitmap.bin", TestImages.Bmp(bitmap)),
        };

        var result = await _service.ImportFilesAsync(_project, files, ImageLabel.Ok);

        Assert.Equal(4, result.Imported);
        Assert.Equal([ImageFormat.Png, ImageFormat.Jpeg, ImageFormat.Webp, ImageFormat.Bmp], _repository.AddedRows.Select(r => r.Format));
        Assert.Equal(["really-a-png.jpg", "really-a-jpeg.png", "noextension", "bitmap.bin"], _repository.AddedRows.Select(r => r.OriginalName));
        Assert.Contains(_store.Files.Keys, k => k.EndsWith(".png", StringComparison.Ordinal) && k.Contains("/original/", StringComparison.Ordinal));
        Assert.Contains(_store.Files.Keys, k => k.EndsWith(".jpg", StringComparison.Ordinal) && k.Contains("/original/", StringComparison.Ordinal));
        Assert.Contains(_store.Files.Keys, k => k.EndsWith(".webp", StringComparison.Ordinal) && k.Contains("/original/", StringComparison.Ordinal));
        Assert.Contains(_store.Files.Keys, k => k.EndsWith(".bmp", StringComparison.Ordinal) && k.Contains("/original/", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_name_stored_is_the_sanitized_file_name_without_its_folder()
    {
        using var bitmap = TestImages.Pattern(120, 120, 5);
        var path = WriteFile("sub dir/  spaced   name ‮gpj.png", TestImages.Png(bitmap));

        await _service.ImportFilesAsync(_project, [path], ImageLabel.Ok);

        var name = Assert.Single(_repository.AddedRows).OriginalName;
        Assert.Equal("spaced name gpj.png", name);
        Assert.Equal(name, DatasetRules.NormalizeName(name, DatasetRules.OriginalNameMaxLength));
    }

    [Fact]
    public async Task Progress_is_reported_once_per_file_including_the_rejected_ones()
    {
        var files = new List<string>(PatternPngs(2))
        {
            WriteFile("bad.png", [1, 2, 3, 4]),
            Path.Combine(_temp.Path, "missing.png"),
        };
        var progress = new SyncProgress();

        await _service.ImportFilesAsync(_project, files, ImageLabel.Ok, progress);

        Assert.Equal([new ImportProgress(1, 4), new ImportProgress(2, 4), new ImportProgress(3, 4), new ImportProgress(4, 4)], progress.Reports);
    }

    [Fact]
    public async Task An_empty_list_imports_nothing_and_reports_nothing()
    {
        var progress = new SyncProgress();

        var result = await _service.ImportFilesAsync(_project, [], ImageLabel.Ok, progress);

        Assert.Equal(DatasetStatus.Done, result.Status);
        Assert.Equal(0, result.Imported + result.Rejected + result.Duplicates + result.NearDuplicates + result.Test);
        Assert.False(result.Cancelled);
        Assert.Empty(progress.Reports);
        Assert.Empty(_store.Files);
    }

    [Fact]
    public async Task The_label_is_given_to_every_image()
    {
        await _service.ImportFilesAsync(_project, PatternPngs(2), ImageLabel.Defect);

        Assert.All(_repository.AddedRows, r => Assert.Equal(ImageLabel.Defect, r.Label));
    }

    [Fact]
    public async Task The_region_of_interest_of_the_project_decides_what_the_working_copy_shows()
    {
        using var bitmap = TestImages.Quadrants(400, 400);
        var path = WriteFile("quad.png", TestImages.Png(bitmap));
        var project = TestData.Project(7, 20, new RegionOfInterest(5000, 0, 5000, 5000));

        await _service.ImportFilesAsync(project, [path], ImageLabel.Ok);

        var row = Assert.Single(_repository.AddedRows);
        using var work = TestImages.Decode(_store.Files[ProjectPaths.Work(project.StorageKey, row.FileKey)]);
        Assert.True(TestImages.IsClose(work.GetPixel(256, 256), TestImages.Green));
        Assert.True(TestImages.IsClose(work.GetPixel(5, 5), TestImages.Green));

        // The original is stored whole, and the stored size is that of the original picture.
        Assert.Equal(400, row.Width);
        Assert.Equal(400, row.Height);
    }

    // ----- the split and group come from the planner -----

    [Fact]
    public async Task The_part_and_group_sent_to_the_repository_are_the_planners()
    {
        var files = PatternPngs(12);
        var existing = Enumerable.Range(0, 5).Select(i => TestData.Image(100 + i, ImageLabel.Ok, hash: 0x0101_0101_0101_0101UL << i)).ToList();
        _repository.Images.AddRange(existing);

        var result = await _service.ImportFilesAsync(_project, files, ImageLabel.Ok);

        Assert.Equal(12, result.Imported);
        var planner = new SplitPlanner(_project.TestPercent, existing);
        foreach (var row in _repository.AddedRows)
        {
            var decision = planner.Plan(row.Label, row.Sha256, row.PerceptualHash);
            Assert.Equal(decision.Split, row.Split);
            if (decision.JoinedGroup)
            {
                Assert.Equal(decision.GroupKey, row.GroupKey);
            }

            planner.Add(row.Label, row.PerceptualHash, new SplitDecision(row.Split, row.GroupKey, decision.JoinedGroup));
        }

        Assert.Equal(_repository.AddedRows.Count(r => r.Split == DatasetSplit.Test), result.Test);
        Assert.InRange(result.Test, 1, 6);
    }

    [Fact]
    public async Task A_full_deficit_in_the_existing_images_makes_the_first_new_image_a_test_image()
    {
        // Four OK training images and no test image: 20 % of 5 is one whole image missing.
        _repository.Images.AddRange(Enumerable.Range(1, 4).Select(i => TestData.Image(i, ImageLabel.Ok, hash: 0xF0F0UL << (i * 9))));

        var result = await _service.ImportFilesAsync(_project, [PatternPng(1)], ImageLabel.Ok);

        Assert.Equal(1, result.Test);
        Assert.Equal(DatasetSplit.Test, Assert.Single(_repository.AddedRows).Split);
    }

    [Fact]
    public async Task A_look_alike_of_an_existing_image_joins_its_group_and_its_part()
    {
        var path = PatternPng(2);
        var hash = HashOfFile(await File.ReadAllBytesAsync(path));
        var group = Guid.NewGuid();
        _repository.Images.Add(TestData.Image(1, ImageLabel.Ok, DatasetSplit.Test, hash: hash, group: group));

        var result = await _service.ImportFilesAsync(_project, [path], ImageLabel.Ok);

        Assert.Equal(1, result.Imported);
        Assert.Equal(1, result.NearDuplicates);
        var row = Assert.Single(_repository.AddedRows);
        Assert.Equal(group, row.GroupKey);
        Assert.Equal(DatasetSplit.Test, row.Split);
        Assert.Equal(1, result.Test);
    }

    [Fact]
    public async Task Images_of_the_same_batch_are_look_alikes_of_each_other()
    {
        using var bitmap = TestImages.Pattern(300, 300, 9);
        var first = WriteFile("a.png", TestImages.Png(bitmap));
        var second = WriteFile("b.jpg", TestImages.Jpeg(bitmap, 60));

        var result = await _service.ImportFilesAsync(_project, [first, second], ImageLabel.Ok);

        Assert.Equal(2, result.Imported);
        Assert.Equal(1, result.NearDuplicates);
        Assert.Equal(_repository.AddedRows[0].GroupKey, _repository.AddedRows[1].GroupKey);
        Assert.Equal(_repository.AddedRows[0].Split, _repository.AddedRows[1].Split);
    }

    // ----- duplicates -----

    [Fact]
    public async Task The_same_content_twice_in_a_batch_is_stored_once()
    {
        var first = PatternPng(3, "first.png");
        var copy = WriteFile("copy.png", await File.ReadAllBytesAsync(first));

        var result = await _service.ImportFilesAsync(_project, [first, copy, first], ImageLabel.Ok);

        Assert.Equal(1, result.Imported);
        Assert.Equal(2, result.Duplicates);
        Assert.Equal(0, result.Rejected);
        Assert.Single(_repository.AddedRows);
        Assert.Equal(2, _store.Files.Count);
    }

    [Fact]
    public async Task Content_already_in_the_project_is_a_duplicate_whatever_the_case_of_its_hash()
    {
        var path = PatternPng(4);
        var content = await File.ReadAllBytesAsync(path);
        _repository.Images.Add(TestData.Image(1, sha: Hex(content).ToUpperInvariant()));
        var other = PatternPng(5);
        var lowercase = PatternPng(6);
        _repository.Images.Add(TestData.Image(2, sha: Hex(await File.ReadAllBytesAsync(lowercase))));

        var result = await _service.ImportFilesAsync(_project, [path, other, lowercase], ImageLabel.Ok);

        Assert.Equal(1, result.Imported);
        Assert.Equal(2, result.Duplicates);
        Assert.Equal([Hex(await File.ReadAllBytesAsync(other))], _repository.AddedRows.Select(r => Convert.ToHexString(r.Sha256).ToLowerInvariant()));
        Assert.Equal(2, _store.Files.Count);
    }

    [Fact]
    public async Task A_duplicate_found_only_by_the_database_deletes_the_files_and_the_import_goes_on()
    {
        var files = PatternPngs(3);
        _repository.AddHandler = row => row.OriginalName == "img2.png"
            ? new AddImageRecord(DatasetDbStatus.Duplicate, null)
            : new AddImageRecord(DatasetDbStatus.Done, 1);

        var result = await _service.ImportFilesAsync(_project, files, ImageLabel.Ok);

        Assert.Equal(DatasetStatus.Done, result.Status);
        Assert.Equal(2, result.Imported);
        Assert.Equal(1, result.Duplicates);
        Assert.Equal(4, _store.Files.Count);
        Assert.Equal(2, _store.Deleted.Count);
        Assert.DoesNotContain(_store.Files.Keys, k => _store.Deleted.Contains(k));
    }

    // ----- rejected files -----

    [Fact]
    public async Task Rejected_files_do_not_stop_the_batch_and_are_counted_with_their_reasons()
    {
        using var small = TestImages.Solid(15, 15, TestImages.Red);
        using var noise = TestImages.Noise(300, 300, 1);
        var whole = TestImages.Png(noise);
        var good = PatternPng(7);
        var files = new[]
        {
            WriteFile("anim.gif", TestImages.TinyGif),
            WriteFile("random.jpg", [.. Enumerable.Range(0, 500).Select(i => (byte)((i * 37) % 251))]),
            Path.Combine(_temp.Path, "missing.png"),
            WriteFile("empty.png", []),
            WriteFile("tiny.png", TestImages.Png(small)),
            WriteFile("cut.png", whole[..(whole.Length / 2)]),
            _temp.Path,
            good,
        };

        var result = await _service.ImportFilesAsync(_project, files, ImageLabel.Ok);

        Assert.Equal(DatasetStatus.Done, result.Status);
        Assert.Equal(1, result.Imported);
        Assert.Equal(7, result.Rejected);
        Assert.Equal(
            [
                ImageRejection.UnknownFormat,
                ImageRejection.UnknownFormat,
                ImageRejection.Unreadable,
                ImageRejection.FileSize,
                ImageRejection.Dimensions,
                ImageRejection.Corrupt,
                ImageRejection.Unreadable,
            ],
            result.RejectionReasons);
        Assert.Equal("img7.png", Assert.Single(_repository.AddedRows).OriginalName);
        Assert.Equal(2, _store.Files.Count);
    }

    [Fact]
    public async Task A_file_over_the_byte_limit_is_rejected_for_its_size_without_being_read()
    {
        var path = _temp.Combine("huge.png");
        await using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write))
        {
            stream.SetLength(DatasetRules.MaxImageFileBytes + 1);
        }

        var result = await _service.ImportFilesAsync(_project, [path, PatternPng(1)], ImageLabel.Ok);

        Assert.Equal(1, result.Imported);
        Assert.Equal(1, result.Rejected);
        Assert.Equal([ImageRejection.FileSize], result.RejectionReasons);
    }

    [Fact]
    public async Task A_file_that_is_a_picture_but_unreadable_for_the_sharing_mode_is_rejected_as_unreadable()
    {
        var path = PatternPng(1);

        // Held open for writing: opening it for reading with FileShare.Read fails.
        await using var locked = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var result = await _service.ImportFilesAsync(_project, [path], ImageLabel.Ok);

        Assert.Equal(1, result.Rejected);
        Assert.Equal([ImageRejection.Unreadable], result.RejectionReasons);
    }

    [Fact]
    public async Task Only_the_first_twenty_reasons_are_kept_but_every_rejection_is_counted()
    {
        var files = Enumerable.Range(0, 30).Select(i => Path.Combine(_temp.Path, $"missing{i}.png")).ToArray();

        var result = await _service.ImportFilesAsync(_project, files, ImageLabel.Ok);

        Assert.Equal(30, result.Rejected);
        Assert.Equal(20, result.RejectionReasons.Count);
    }

    [Fact]
    public async Task A_batch_of_exactly_the_maximum_is_accepted_and_one_more_is_refused_before_anything_happens()
    {
        var missing = Enumerable.Range(0, IDatasetService.MaxFilesPerImport).Select(i => Path.Combine(_temp.Path, "m" + i + ".png")).ToList();

        var accepted = await _service.ImportFilesAsync(_project, missing, ImageLabel.Ok);
        Assert.Equal(DatasetStatus.Done, accepted.Status);
        Assert.Equal(IDatasetService.MaxFilesPerImport, accepted.Rejected);

        var callsBefore = _repository.Calls.Count;
        missing.Add(Path.Combine(_temp.Path, "one-more.png"));
        var refused = await _service.ImportFilesAsync(_project, missing, ImageLabel.Ok);

        Assert.Equal(DatasetStatus.InvalidInput, refused.Status);
        Assert.Equal(0, refused.Imported);
        Assert.Equal(callsBefore, _repository.Calls.Count);
    }

    // ----- failures stop the import -----

    [Fact]
    public async Task A_failure_to_write_the_first_file_stops_the_import_and_leaves_no_files()
    {
        _store.FailWritesAfter = 0;

        var result = await _service.ImportFilesAsync(_project, PatternPngs(3), ImageLabel.Ok);

        Assert.Equal(DatasetStatus.StorageFailed, result.Status);
        Assert.Equal(0, result.Imported);
        Assert.Empty(_store.Files);
        Assert.DoesNotContain("repo:AddImageAsync", _journal);
        Assert.Equal(1, _journal.Count(e => e.StartsWith("write:", StringComparison.Ordinal) && e.Contains("/original/", StringComparison.Ordinal)));
        Assert.True(_logs.Contains(5015));
    }

    [Fact]
    public async Task A_failure_to_write_the_working_copy_deletes_the_original_that_was_written()
    {
        _store.FailWritesAfter = 1;

        var result = await _service.ImportFilesAsync(_project, PatternPngs(2), ImageLabel.Ok);

        Assert.Equal(DatasetStatus.StorageFailed, result.Status);
        Assert.Equal(0, result.Imported);
        Assert.Empty(_store.Files);
        Assert.Single(_store.Deleted, d => d.Contains("/original/", StringComparison.Ordinal));
        Assert.DoesNotContain("repo:AddImageAsync", _journal);
    }

    [Fact]
    public async Task A_storage_failure_after_some_images_keeps_those_and_reports_the_counts_so_far()
    {
        _store.FailWritesAfter = 4;

        var result = await _service.ImportFilesAsync(_project, PatternPngs(5), ImageLabel.Ok);

        Assert.Equal(DatasetStatus.StorageFailed, result.Status);
        Assert.Equal(2, result.Imported);
        Assert.Equal(4, _store.Files.Count);
        Assert.Equal(2, _repository.AddedRows.Count);
        Assert.All(_repository.AddedRows, row => Assert.Contains(ProjectPaths.Work(_project.StorageKey, row.FileKey), _store.Files.Keys));
    }

    [Theory]
    [InlineData(1, DatasetStatus.NotAuthorized)]
    [InlineData(4, DatasetStatus.NotFound)]
    [InlineData(6, DatasetStatus.Archived)]
    public async Task A_status_that_means_nothing_more_can_be_added_stops_the_import_with_that_status(int dbStatus, DatasetStatus expected)
    {
        var calls = 0;
        _repository.AddHandler = _ => ++calls == 2
            ? new AddImageRecord((DatasetDbStatus)dbStatus, null)
            : new AddImageRecord(DatasetDbStatus.Done, calls);
        var progress = new SyncProgress();

        var result = await _service.ImportFilesAsync(_project, PatternPngs(5), ImageLabel.Ok, progress);

        Assert.Equal(expected, result.Status);
        Assert.Equal(1, result.Imported);
        Assert.Equal(2, calls);
        Assert.Equal(2, _repository.AddedRows.Count);
        Assert.Equal(2, _store.Files.Count);
        Assert.Equal(2, progress.Reports.Count);
        AssertTokensZeroed();
    }

    [Theory]
    [InlineData(2)]
    [InlineData(5)]
    public async Task A_conflict_or_an_invalid_input_answer_rejects_that_file_only(int dbStatus)
    {
        var calls = 0;
        _repository.AddHandler = _ => ++calls == 2
            ? new AddImageRecord((DatasetDbStatus)dbStatus, null)
            : new AddImageRecord(DatasetDbStatus.Done, calls);

        var result = await _service.ImportFilesAsync(_project, PatternPngs(3), ImageLabel.Ok);

        Assert.Equal(DatasetStatus.Done, result.Status);
        Assert.Equal(2, result.Imported);
        Assert.Equal(1, result.Rejected);
        Assert.Equal([ImageRejection.NotStored], result.RejectionReasons);
        Assert.Equal(4, _store.Files.Count);
        Assert.True(_logs.Contains(5017));
    }

    [Fact]
    public async Task A_refused_row_deletes_both_files_after_the_row_call()
    {
        _repository.AddHandler = _ => new AddImageRecord(DatasetDbStatus.Archived, null);

        await _service.ImportFilesAsync(_project, PatternPngs(1), ImageLabel.Ok);

        string[] kinds = [.. _journal.Select(e => e.StartsWith("write:", StringComparison.Ordinal) ? "write" : e.StartsWith("delete:", StringComparison.Ordinal) ? "delete" : e)];
        Assert.Equal(["repo:ListImagesAsync", "write", "write", "repo:AddImageAsync", "delete", "delete"], kinds);
        Assert.Empty(_store.Files);
    }

    /// <summary>
    /// The procedure answers only after its row is committed, so a call that fails may have stored
    /// the row. The files stay: a file without a row is harmless, a row without files is not.
    /// </summary>
    [Fact]
    public async Task A_repository_exception_keeps_the_files_and_propagates()
    {
        _repository.Exception = new DataAccessException("down", new InvalidOperationException());
        _repository.ThrowOnCall = nameof(IDatasetRepository.AddImageAsync);

        await Assert.ThrowsAsync<DataAccessException>(() => _service.ImportFilesAsync(_project, PatternPngs(2), ImageLabel.Ok));

        Assert.Equal(2, _store.Files.Count);
        Assert.Empty(_store.Deleted);
        AssertTokensZeroed();
    }

    [Fact]
    public async Task The_row_is_stored_with_a_call_that_cannot_be_cancelled()
    {
        using var cancellation = new CancellationTokenSource();

        await _service.ImportFilesAsync(_project, PatternPngs(1), ImageLabel.Ok, progress: null, cancellation.Token);

        Assert.False(_repository.AddImageTokens.Single().CanBeCanceled);
    }

    [Fact]
    public async Task An_exception_while_listing_the_existing_images_propagates_before_any_file_is_touched()
    {
        _repository.Exception = new DataAccessException("down", new InvalidOperationException());

        await Assert.ThrowsAsync<DataAccessException>(() => _service.ImportFilesAsync(_project, PatternPngs(2), ImageLabel.Ok));

        Assert.DoesNotContain(_journal, e => e.StartsWith("write:", StringComparison.Ordinal));
        AssertTokensZeroed();
    }

    [Theory]
    [InlineData(1, DatasetStatus.NotAuthorized)]
    [InlineData(4, DatasetStatus.NotFound)]
    [InlineData(6, DatasetStatus.Archived)]
    public async Task A_refusal_to_list_the_existing_images_ends_the_import_before_any_file_is_read_or_written(int dbStatus, DatasetStatus expected)
    {
        _repository.ImagesStatus = (DatasetDbStatus)dbStatus;

        var result = await _service.ImportFilesAsync(_project, PatternPngs(2), ImageLabel.Ok);

        Assert.Equal(expected, result.Status);
        Assert.Equal(0, result.Imported);
        Assert.Empty(_store.Files);
        Assert.DoesNotContain("repo:AddImageAsync", _journal);
        AssertTokensZeroed();
    }

    [Fact]
    public async Task A_failure_to_delete_a_leftover_file_does_not_change_the_result()
    {
        _repository.AddHandler = _ => new AddImageRecord(DatasetDbStatus.Duplicate, null);
        _store.FailDeletes = true;

        var result = await _service.ImportFilesAsync(_project, PatternPngs(1), ImageLabel.Ok);

        Assert.Equal(DatasetStatus.Done, result.Status);
        Assert.Equal(1, result.Duplicates);
        Assert.True(_logs.Contains(5016));
    }

    // ----- cancellation -----

    [Fact]
    public async Task Cancelling_in_the_middle_keeps_what_was_imported_and_says_so()
    {
        using var cts = new CancellationTokenSource();
        _repository.AfterAdd = count =>
        {
            if (count == 2)
            {
                cts.Cancel();
            }
        };
        var progress = new SyncProgress();

        var result = await _service.ImportFilesAsync(_project, PatternPngs(5), ImageLabel.Ok, progress, cts.Token);

        Assert.True(result.Cancelled);
        Assert.Equal(DatasetStatus.Done, result.Status);
        Assert.Equal(2, result.Imported);
        Assert.Equal(2, _repository.AddedRows.Count);
        Assert.Equal(4, _store.Files.Count);
        Assert.Equal([new ImportProgress(1, 5), new ImportProgress(2, 5)], progress.Reports);
        AssertTokensZeroed();
    }

    [Fact]
    public async Task A_token_cancelled_before_the_start_imports_nothing()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        var result = await _service.ImportFilesAsync(_project, PatternPngs(2), ImageLabel.Ok, null, cts.Token);

        Assert.True(result.Cancelled);
        Assert.Equal(0, result.Imported);
        Assert.Empty(_store.Files);
        AssertTokensZeroed();
    }

    // ----- authorization -----

    [Fact]
    public async Task Without_an_admin_session_nothing_is_read_written_or_called()
    {
        foreach (var user in new AuthenticatedUser?[] { null, new AuthenticatedUser(2, "op", Role.Operator) })
        {
            _session.SignOut();
            if (user is not null)
            {
                _session.SignIn(user, FakeAuthRepository.NewToken());
            }

            var result = await _service.ImportFilesAsync(_project, PatternPngs(2), ImageLabel.Ok);

            Assert.Equal(DatasetStatus.NotAuthorized, result.Status);
            Assert.Equal(0, result.Imported);
        }

        Assert.Empty(_repository.Calls);
        Assert.Empty(_journal);
        Assert.True(_logs.Contains(5010));
    }

    [Fact]
    public async Task The_token_copy_is_zeroed_after_a_normal_import_and_the_session_keeps_its_own()
    {
        await _service.ImportFilesAsync(_project, PatternPngs(2), ImageLabel.Ok);

        Assert.Equal(3, _repository.ReceivedTokens.Count);
        AssertTokensZeroed();
        Assert.Contains(_session.CopyToken()!, b => b != 0);
    }

    [Fact]
    public async Task The_logs_name_no_file_and_no_token()
    {
        var token = _session.CopyToken()!;
        var secret = WriteFile("confidential-customer-part.png", await File.ReadAllBytesAsync(PatternPng(1)));

        await _service.ImportFilesAsync(_project, [secret], ImageLabel.Ok);

        Assert.DoesNotContain("confidential", _logs.AllText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(Convert.ToHexString(token), _logs.AllText, StringComparison.OrdinalIgnoreCase);
        Assert.True(_logs.Contains(5013));
    }

    [Fact]
    public async Task Null_arguments_are_refused()
    {
        await Assert.ThrowsAsync<ArgumentNullException>(() => _service.ImportFilesAsync(null!, [], ImageLabel.Ok));
        await Assert.ThrowsAsync<ArgumentNullException>(() => _service.ImportFilesAsync(_project, null!, ImageLabel.Ok));
        await Assert.ThrowsAsync<ArgumentNullException>(() => _service.ImportFrameAsync(_project, null!, ImageLabel.Ok));
    }

    // ----- camera frames -----

    [Fact]
    public async Task A_camera_frame_is_imported_as_a_png_named_after_the_time()
    {
        _time.Zone = TimeZoneInfo.Utc;
        var bgra = new byte[64 * 48 * 4];
        for (var i = 0; i < bgra.Length; i += 4)
        {
            bgra[i + 2] = 200; // red
            bgra[i + 3] = 255;
        }

        var result = await _service.ImportFrameAsync(_project, new CameraFrame(64, 48, bgra), ImageLabel.Defect);

        Assert.Equal(DatasetStatus.Done, result.Status);
        Assert.Equal(1, result.Imported);
        var row = Assert.Single(_repository.AddedRows);
        Assert.Equal(ImageSource.Camera, row.Source);
        Assert.Equal(ImageLabel.Defect, row.Label);
        Assert.Equal(ImageFormat.Png, row.Format);
        Assert.Equal("camera-20260101-000000.png", row.OriginalName);
        Assert.Equal(64, row.Width);
        Assert.Equal(48, row.Height);
        using var work = TestImages.Decode(_store.Files[ProjectPaths.Work(_project.StorageKey, row.FileKey)]);
        Assert.True(TestImages.IsClose(work.GetPixel(256, 256), new SKColor(200, 0, 0)));
    }

    // The clock of the test stands at 2026-01-01 00:00:00 UTC.
    [Theory]
    [InlineData(2, "camera-20260101-020000.png")]
    [InlineData(3, "camera-20260101-030000.png")]
    [InlineData(-5, "camera-20251231-190000.png")]
    public async Task A_camera_frame_is_named_after_the_local_time_not_utc(int hoursFromUtc, string expected)
    {
        _time.Zone = TimeZoneInfo.CreateCustomTimeZone("test", TimeSpan.FromHours(hoursFromUtc), "test", "test");

        var result = await _service.ImportFrameAsync(_project, new CameraFrame(64, 48, new byte[64 * 48 * 4]), ImageLabel.Ok);

        Assert.Equal(DatasetStatus.Done, result.Status);
        Assert.Equal(expected, Assert.Single(_repository.AddedRows).OriginalName);
    }

    [Fact]
    public async Task A_second_frame_with_the_same_picture_is_a_duplicate()
    {
        var frame = new CameraFrame(32, 32, new byte[32 * 32 * 4]);

        await _service.ImportFrameAsync(_project, frame, ImageLabel.Ok);
        _repository.Images.Add(TestData.Image(1, sha: Convert.ToHexString(_repository.AddedRows[0].Sha256)));
        var second = await _service.ImportFrameAsync(_project, frame, ImageLabel.Ok);

        Assert.Equal(1, second.Duplicates);
        Assert.Equal(0, second.Imported);
    }

    [Fact]
    public async Task A_frame_with_a_wrong_buffer_or_size_is_invalid_input_without_any_call()
    {
        var wrongLength = await _service.ImportFrameAsync(_project, new CameraFrame(32, 32, new byte[10]), ImageLabel.Ok);
        var tooSmall = await _service.ImportFrameAsync(_project, new CameraFrame(8, 8, new byte[8 * 8 * 4]), ImageLabel.Ok);

        Assert.Equal(DatasetStatus.InvalidInput, wrongLength.Status);
        Assert.Equal(DatasetStatus.InvalidInput, tooSmall.Status);
        Assert.Empty(_repository.Calls);
        Assert.Empty(_journal);
    }

    [Fact]
    public async Task A_frame_without_an_admin_session_is_not_authorized_and_writes_nothing()
    {
        _session.SignOut();

        var result = await _service.ImportFrameAsync(_project, new CameraFrame(32, 32, new byte[32 * 32 * 4]), ImageLabel.Ok);

        Assert.Equal(DatasetStatus.NotAuthorized, result.Status);
        Assert.Empty(_journal);
    }

    // ----- construction -----

    [Fact]
    public void Null_dependencies_are_refused()
    {
        var logger = _logs.CreateLogger<DatasetService>();
        Assert.Throws<ArgumentNullException>(() => new DatasetService(null!, _store, _session, _time, logger));
        Assert.Throws<ArgumentNullException>(() => new DatasetService(_repository, null!, _session, _time, logger));
        Assert.Throws<ArgumentNullException>(() => new DatasetService(_repository, _store, null!, _time, logger));
        Assert.Throws<ArgumentNullException>(() => new DatasetService(_repository, _store, _session, null!, logger));
        Assert.Throws<ArgumentNullException>(() => new DatasetService(_repository, _store, _session, _time, null!));
    }
}
