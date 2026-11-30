using System.Security.Cryptography;
using Licenta.Core.Auth;
using Licenta.Core.Data;
using Licenta.Core.Dataset;
using Licenta.Core.Storage;
using Licenta.Tests.Fakes;
using Licenta.Tests.Storage;

namespace Licenta.Tests.Dataset;

public sealed class DatasetServiceTests : IDisposable
{
    private static readonly AuthenticatedUser Admin = new(1, "Admin.User", Role.Admin);
    private static readonly int MaskLength = MaskDocument.Size * MaskDocument.Size;

    private readonly List<string> _journal = [];
    private readonly FakeDatasetRepository _repository;
    private readonly FakeProjectStore _store;
    private readonly SessionContext _session = new();
    private readonly ListLoggerProvider _logs = new();
    private readonly TempDirectory _temp = new();
    private readonly DatasetService _service;
    private readonly ProjectInfo _project = TestData.Project(7, 20);

    public DatasetServiceTests()
    {
        _repository = new FakeDatasetRepository(_journal);
        _store = new FakeProjectStore(_journal);
        _service = new DatasetService(_repository, _store, _session, new ManualTimeProvider(), _logs.CreateLogger<DatasetService>());
        _session.SignIn(Admin, FakeAuthRepository.NewToken());
    }

    public void Dispose()
    {
        _logs.Dispose();
        _temp.Dispose();
    }

    private void AssertTokensZeroed()
    {
        Assert.NotEmpty(_repository.ReceivedTokens);
        Assert.All(_repository.ReceivedTokens, token => Assert.All(token, b => Assert.Equal(0, b)));
    }

    private void SignOutAndSignInAs(AuthenticatedUser? user)
    {
        _session.SignOut();
        if (user is not null)
        {
            _session.SignIn(user, FakeAuthRepository.NewToken());
        }
    }

    private static byte[] MaskWith(int count, byte value = 3)
    {
        var pixels = new byte[MaskLength];
        for (var i = 0; i < count; i++)
        {
            pixels[(i * 7) % MaskLength] = value;
        }

        return pixels;
    }

    private static List<DatasetImage> Images(int count) => [.. Enumerable.Range(1, count).Select(i => TestData.Image(i))];

    // ===== ListImagesAsync =====

    [Theory]
    [InlineData(0, 1)]
    [InlineData(1, 1)]
    [InlineData(499, 1)]
    [InlineData(500, 2)]
    [InlineData(501, 2)]
    [InlineData(999, 2)]
    [InlineData(1000, 3)]
    [InlineData(1250, 3)]
    public async Task Listing_pages_through_the_images_until_a_short_page(int count, int expectedRequests)
    {
        _repository.Images.AddRange(Images(count));

        var result = await _service.ListImagesAsync(7);

        Assert.Equal(DatasetStatus.Done, result.Status);
        Assert.Equal(Enumerable.Range(1, count).Select(i => (long)i), result.Images.Select(i => i.ImageId));
        Assert.Equal(expectedRequests, _repository.PageRequests.Count);
        Assert.All(_repository.PageRequests, r => Assert.Equal(DatasetRules.ImagePageSize, r.PageSize));
        Assert.Equal(Enumerable.Range(0, expectedRequests).Select(i => (long)Math.Min(i * 500, count)), _repository.PageRequests.Select(r => r.AfterId));
        AssertTokensZeroed();
    }

    [Fact]
    public async Task A_page_that_does_not_move_forward_is_a_data_access_error()
    {
        // A full page every time, with the same ids: the loop would never end.
        _repository.ListImagesHandler = (_, size) => new ImagePageRecord(DatasetDbStatus.Done, [.. Enumerable.Range(1, size).Select(i => TestData.Image(i))]);

        await Assert.ThrowsAsync<DataAccessException>(() => _service.ListImagesAsync(7));

        Assert.Equal(2, _repository.PageRequests.Count);
        AssertTokensZeroed();
    }

    [Fact]
    public async Task A_page_whose_last_id_goes_backwards_is_a_data_access_error()
    {
        var pages = 0;
        _repository.ListImagesHandler = (_, size) => ++pages == 1
            ? new ImagePageRecord(DatasetDbStatus.Done, [.. Enumerable.Range(1001, size).Select(i => TestData.Image(i))])
            : new ImagePageRecord(DatasetDbStatus.Done, [.. Enumerable.Range(1, size).Select(i => TestData.Image(i))]);

        await Assert.ThrowsAsync<DataAccessException>(() => _service.ListImagesAsync(7));
    }

    [Theory]
    [InlineData(1, DatasetStatus.NotAuthorized)]
    [InlineData(2, DatasetStatus.InvalidInput)]
    [InlineData(4, DatasetStatus.NotFound)]
    [InlineData(6, DatasetStatus.Archived)]
    public async Task A_refusal_on_any_page_returns_that_status_and_no_images(int db, DatasetStatus expected)
    {
        var pages = 0;
        _repository.ListImagesHandler = (_, size) => ++pages == 1
            ? new ImagePageRecord(DatasetDbStatus.Done, [.. Enumerable.Range(1, size).Select(i => TestData.Image(i))])
            : new ImagePageRecord((DatasetDbStatus)db, []);

        var result = await _service.ListImagesAsync(7);

        Assert.Equal(expected, result.Status);
        Assert.Empty(result.Images);
    }

    [Fact]
    public async Task A_status_outside_the_contract_while_listing_is_a_data_access_error()
    {
        _repository.ImagesStatus = (DatasetDbStatus)42;

        await Assert.ThrowsAsync<DataAccessException>(() => _service.ListImagesAsync(7));
    }

    [Fact]
    public async Task Listing_without_an_admin_session_is_not_authorized_and_calls_nothing()
    {
        foreach (var user in new AuthenticatedUser?[] { null, new AuthenticatedUser(2, "op", Role.Operator) })
        {
            SignOutAndSignInAs(user);

            var result = await _service.ListImagesAsync(7);

            Assert.Equal(DatasetStatus.NotAuthorized, result.Status);
            Assert.Empty(result.Images);
        }

        Assert.Empty(_repository.Calls);
    }

    [Fact]
    public async Task Listing_zeroes_the_token_copy_when_the_repository_throws()
    {
        _repository.Exception = new DataAccessException("down", new InvalidOperationException());

        await Assert.ThrowsAsync<DataAccessException>(() => _service.ListImagesAsync(7));

        AssertTokensZeroed();
    }

    // ===== FindImageFilesAsync =====

    [Fact]
    public async Task Image_files_are_found_by_extension_case_insensitively_in_a_stable_order()
    {
        string[] names = ["b.JPG", "a.jpeg", "c.PNG", "d.bmp", "e.WebP", "f.gif", "g.txt", "noext", "h.jpg.txt", "i.png.exe", "j.tiff"];
        foreach (var name in names)
        {
            File.WriteAllBytes(_temp.Combine(name), [1]);
        }

        Directory.CreateDirectory(_temp.Combine("sub", "inner"));
        File.WriteAllBytes(_temp.Combine("sub", "z.png"), [1]);
        File.WriteAllBytes(_temp.Combine("sub", "inner", "y.jpg"), [1]);

        var found = await _service.FindImageFilesAsync(_temp.Path);

        var relative = found.Select(f => Path.GetRelativePath(_temp.Path, f)).ToArray();
        Assert.Equal(
            ["a.jpeg", "b.JPG", "c.PNG", "d.bmp", "e.WebP", Path.Combine("sub", "inner", "y.jpg"), Path.Combine("sub", "z.png")],
            relative);
        Assert.Equal(found.Order(StringComparer.Ordinal), found);
        Assert.All(found, f => Assert.True(Path.IsPathRooted(f)));
    }

    [Fact]
    public async Task A_missing_folder_gives_an_empty_list()
    {
        Assert.Empty(await _service.FindImageFilesAsync(_temp.Combine("does", "not", "exist")));
    }

    [Fact]
    public async Task A_file_given_as_the_folder_gives_an_empty_list()
    {
        File.WriteAllBytes(_temp.Combine("a.png"), [1]);

        Assert.Empty(await _service.FindImageFilesAsync(_temp.Combine("a.png")));
    }

    [Fact]
    public async Task An_empty_or_blank_folder_name_gives_an_empty_list_and_a_null_is_refused()
    {
        Assert.Empty(await _service.FindImageFilesAsync(string.Empty));
        await Assert.ThrowsAsync<ArgumentNullException>(() => _service.FindImageFilesAsync(null!));
    }

    [Fact]
    public async Task Folders_deeper_than_eight_levels_are_not_searched()
    {
        var path = _temp.Path;
        for (var level = 1; level <= 9; level++)
        {
            path = Path.Combine(path, "d" + level);
            Directory.CreateDirectory(path);
            File.WriteAllBytes(Path.Combine(path, $"level{level}.png"), [1]);
        }

        var found = (await _service.FindImageFilesAsync(_temp.Path)).Select(Path.GetFileName).ToArray();

        Assert.Contains("level8.png", found);
        Assert.DoesNotContain("level9.png", found);
    }

    [Fact]
    public async Task Hidden_files_are_not_offered()
    {
        File.WriteAllBytes(_temp.Combine("shown.png"), [1]);
        var hidden = _temp.Combine("hidden.png");
        File.WriteAllBytes(hidden, [1]);
        File.SetAttributes(hidden, FileAttributes.Hidden);

        var found = await _service.FindImageFilesAsync(_temp.Path);

        Assert.Equal(["shown.png"], found.Select(Path.GetFileName));
    }

    [WindowsFact]
    public async Task A_junction_in_the_folder_is_not_followed()
    {
        using var outside = new TempDirectory();
        File.WriteAllBytes(outside.Combine("secret.png"), [1]);
        File.WriteAllBytes(_temp.Combine("mine.png"), [1]);
        Links.Junction(_temp.Combine("link"), outside.Path);

        var found = await _service.FindImageFilesAsync(_temp.Path);

        Assert.Equal(["mine.png"], found.Select(Path.GetFileName));
    }

    [Fact]
    public async Task At_most_the_maximum_number_of_files_is_returned_and_they_are_the_first_in_order()
    {
        const int Extra = 7;
        var total = IDatasetService.MaxFilesPerImport + Extra;
        for (var i = 0; i < total; i++)
        {
            File.Create(_temp.Combine($"f{i:D5}.png")).Dispose();
        }

        var found = await _service.FindImageFilesAsync(_temp.Path);

        Assert.Equal(IDatasetService.MaxFilesPerImport, found.Count);
        Assert.Equal("f00000.png", Path.GetFileName(found[0]));
        Assert.Equal($"f{IDatasetService.MaxFilesPerImport - 1:D5}.png", Path.GetFileName(found[^1]));
    }

    [Fact]
    public async Task A_cancelled_search_is_cancelled()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _service.FindImageFilesAsync(_temp.Path, cts.Token));
    }

    // ===== SaveMaskAsync =====

    [Fact]
    public async Task Saving_a_mask_writes_the_new_file_then_the_row_then_deletes_the_old_file()
    {
        var oldKey = Guid.NewGuid();
        var image = TestData.Image(5, maskKey: oldKey, defectPixels: 3);
        _repository.SaveAnnotationResult = new MaskChangeRecord(DatasetDbStatus.Done, oldKey);
        var pixels = MaskWith(40);

        var result = await _service.SaveMaskAsync(_project, image, pixels);

        Assert.Equal(DatasetStatus.Done, result.Status);
        var (imageId, newKey, sha, count) = _repository.LastSave!.Value;
        Assert.Equal(5, imageId);
        Assert.NotEqual(oldKey, newKey);
        Assert.Equal(pixels.Count(b => b != 0), count);
        Assert.Equal(count, result.Image!.DefectPixels);
        Assert.Equal(newKey, result.Image.MaskKey);

        var newPath = ProjectPaths.Mask(_project.StorageKey, newKey);
        Assert.Equal(
            [$"write:{newPath}", "repo:SaveAnnotationAsync", $"delete:{ProjectPaths.Mask(_project.StorageKey, oldKey)}"],
            _journal);
        var stored = _store.Files[newPath];
        Assert.Equal(SHA256.HashData(stored), sha);
        Assert.True(MaskCodec.TryDecode(stored, 3, out var decoded));
        Assert.Equal(pixels, decoded);
        AssertTokensZeroed();
    }

    [Fact]
    public async Task The_first_mask_of_an_image_has_no_old_file_to_delete()
    {
        _repository.SaveAnnotationResult = new MaskChangeRecord(DatasetDbStatus.Done, null);

        var result = await _service.SaveMaskAsync(_project, TestData.Image(5), MaskWith(10));

        Assert.Equal(DatasetStatus.Done, result.Status);
        Assert.Empty(_store.Deleted);
        Assert.Single(_store.Files);
    }

    [Fact]
    public async Task An_all_zero_mask_removes_the_annotation_and_deletes_its_file_without_writing()
    {
        var oldKey = Guid.NewGuid();
        var image = TestData.Image(5, maskKey: oldKey, defectPixels: 9);
        _repository.DeleteAnnotationResult = new MaskChangeRecord(DatasetDbStatus.Done, oldKey);
        _store.Files[ProjectPaths.Mask(_project.StorageKey, oldKey)] = [1];

        var result = await _service.SaveMaskAsync(_project, image, new byte[MaskLength]);

        Assert.Equal(DatasetStatus.Done, result.Status);
        Assert.Null(result.Image!.MaskKey);
        Assert.Equal(0, result.Image.DefectPixels);
        Assert.Equal(["DeleteAnnotationAsync"], _repository.Calls);
        Assert.Equal([$"repo:DeleteAnnotationAsync", $"delete:{ProjectPaths.Mask(_project.StorageKey, oldKey)}"], _journal);
        Assert.Empty(_store.Files);
        AssertTokensZeroed();
    }

    [Fact]
    public async Task An_all_zero_mask_for_an_image_that_had_none_deletes_nothing()
    {
        _repository.DeleteAnnotationResult = new MaskChangeRecord(DatasetDbStatus.Done, null);

        var result = await _service.SaveMaskAsync(_project, TestData.Image(5), new byte[MaskLength]);

        Assert.Equal(DatasetStatus.Done, result.Status);
        Assert.Empty(_store.Deleted);
    }

    [Theory]
    [InlineData(1, DatasetStatus.NotAuthorized)]
    [InlineData(4, DatasetStatus.NotFound)]
    [InlineData(5, DatasetStatus.Conflict)]
    [InlineData(6, DatasetStatus.Archived)]
    public async Task A_refused_save_deletes_the_new_file_and_keeps_the_old_one(int db, DatasetStatus expected)
    {
        var oldKey = Guid.NewGuid();
        var oldPath = ProjectPaths.Mask(_project.StorageKey, oldKey);
        _store.Files[oldPath] = [9, 9];
        _repository.SaveAnnotationResult = new MaskChangeRecord((DatasetDbStatus)db, oldKey);

        var result = await _service.SaveMaskAsync(_project, TestData.Image(5, maskKey: oldKey), MaskWith(10));

        Assert.Equal(expected, result.Status);
        Assert.Null(result.Image);
        var newKey = _repository.LastSave!.Value.MaskKey;
        Assert.Equal(oldPath, Assert.Single(_store.Files.Keys));
        Assert.Equal([ProjectPaths.Mask(_project.StorageKey, newKey)], _store.Deleted);
        AssertTokensZeroed();
    }

    [Fact]
    public async Task A_refused_removal_of_the_annotation_keeps_the_old_file()
    {
        var oldKey = Guid.NewGuid();
        _store.Files[ProjectPaths.Mask(_project.StorageKey, oldKey)] = [9];
        _repository.DeleteAnnotationResult = new MaskChangeRecord(DatasetDbStatus.Archived, oldKey);

        var result = await _service.SaveMaskAsync(_project, TestData.Image(5, maskKey: oldKey), new byte[MaskLength]);

        Assert.Equal(DatasetStatus.Archived, result.Status);
        Assert.Single(_store.Files);
        Assert.Empty(_store.Deleted);
    }

    [Fact]
    public async Task A_repository_exception_while_saving_keeps_both_files_and_propagates()
    {
        // The row may have been committed before the failure arrived: neither the old mask nor
        // the new one may be deleted, whichever of them the row now names.
        var oldKey = Guid.NewGuid();
        var oldPath = ProjectPaths.Mask(_project.StorageKey, oldKey);
        _store.Files[oldPath] = [9];
        _repository.Exception = new DataAccessException("down", new InvalidOperationException());

        await Assert.ThrowsAsync<DataAccessException>(() => _service.SaveMaskAsync(_project, TestData.Image(5, maskKey: oldKey), MaskWith(10)));

        Assert.Equal(2, _store.Files.Count);
        Assert.Contains(oldPath, _store.Files.Keys);
        Assert.Empty(_store.Deleted);
        AssertTokensZeroed();
    }

    [Fact]
    public async Task A_repository_exception_while_removing_the_annotation_propagates_and_keeps_the_file()
    {
        var oldKey = Guid.NewGuid();
        _store.Files[ProjectPaths.Mask(_project.StorageKey, oldKey)] = [9];
        _repository.Exception = new DataAccessException("down", new InvalidOperationException());

        await Assert.ThrowsAsync<DataAccessException>(() => _service.SaveMaskAsync(_project, TestData.Image(5, maskKey: oldKey), new byte[MaskLength]));

        Assert.Single(_store.Files);
        AssertTokensZeroed();
    }

    [Fact]
    public async Task A_storage_failure_while_writing_the_mask_is_reported_and_the_database_is_not_called()
    {
        _store.FailWritesAfter = 0;

        var result = await _service.SaveMaskAsync(_project, TestData.Image(5), MaskWith(10));

        Assert.Equal(DatasetStatus.StorageFailed, result.Status);
        Assert.Null(result.Image);
        Assert.Empty(_repository.Calls);
        Assert.True(_logs.Contains(5015));
    }

    [Fact]
    public async Task A_mask_for_an_ok_image_is_a_conflict_and_nothing_is_touched()
    {
        var result = await _service.SaveMaskAsync(_project, TestData.Image(5, ImageLabel.Ok), MaskWith(10));

        Assert.Equal(DatasetStatus.Conflict, result.Status);
        Assert.Null(result.Image);
        Assert.Empty(_repository.Calls);
        Assert.Empty(_journal);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(512 * 512 - 1)]
    [InlineData(512 * 512 + 1)]
    public async Task A_mask_of_the_wrong_size_is_invalid_input_and_nothing_is_touched(int length)
    {
        var result = await _service.SaveMaskAsync(_project, TestData.Image(5), new byte[length]);

        Assert.Equal(DatasetStatus.InvalidInput, result.Status);
        Assert.Empty(_repository.Calls);
        Assert.Empty(_journal);
    }

    [Fact]
    public async Task Saving_a_mask_without_an_admin_session_writes_nothing()
    {
        foreach (var user in new AuthenticatedUser?[] { null, new AuthenticatedUser(2, "op", Role.Operator) })
        {
            SignOutAndSignInAs(user);

            var result = await _service.SaveMaskAsync(_project, TestData.Image(5), MaskWith(10));

            Assert.Equal(DatasetStatus.NotAuthorized, result.Status);
        }

        Assert.Empty(_journal);
    }

    [Fact]
    public async Task A_failure_to_delete_the_old_mask_file_never_fails_the_save()
    {
        var oldKey = Guid.NewGuid();
        _repository.SaveAnnotationResult = new MaskChangeRecord(DatasetDbStatus.Done, oldKey);
        _store.FailDeletes = true;

        var result = await _service.SaveMaskAsync(_project, TestData.Image(5, maskKey: oldKey), MaskWith(10));

        Assert.Equal(DatasetStatus.Done, result.Status);
        Assert.True(_logs.Contains(5016));
    }

    [Fact]
    public async Task A_failure_to_delete_the_old_file_of_a_removed_mask_never_fails_the_removal()
    {
        _repository.DeleteAnnotationResult = new MaskChangeRecord(DatasetDbStatus.Done, Guid.NewGuid());
        _store.FailDeletes = true;

        var result = await _service.SaveMaskAsync(_project, TestData.Image(5, maskKey: Guid.NewGuid()), new byte[MaskLength]);

        Assert.Equal(DatasetStatus.Done, result.Status);
        Assert.True(_logs.Contains(5016));
    }

    [Fact]
    public async Task A_mask_that_contains_values_for_many_classes_is_saved_in_full()
    {
        var pixels = new byte[MaskLength];
        for (var i = 0; i < pixels.Length; i++)
        {
            pixels[i] = (byte)(i % 33);
        }

        var result = await _service.SaveMaskAsync(_project, TestData.Image(5), pixels);

        Assert.Equal(DatasetStatus.Done, result.Status);
        var path = ProjectPaths.Mask(_project.StorageKey, _repository.LastSave!.Value.MaskKey);
        Assert.True(MaskCodec.TryDecode(_store.Files[path], 32, out var decoded));
        Assert.Equal(pixels, decoded);
        Assert.Equal(pixels.Count(b => b != 0), _repository.LastSave.Value.Pixels);
    }

    // ===== LoadMaskAsync =====

    [Fact]
    public async Task A_stored_mask_is_loaded()
    {
        var key = Guid.NewGuid();
        var pixels = MaskWith(500, 4);
        _store.Files[ProjectPaths.Mask(_project.StorageKey, key)] = MaskCodec.Encode(pixels);

        var result = await _service.LoadMaskAsync(_project, TestData.Image(5, maskKey: key));

        Assert.Equal(DatasetStatus.Done, result.Status);
        Assert.Equal(pixels, result.Pixels);
    }

    [Fact]
    public async Task An_image_without_a_mask_gives_zeros_without_touching_the_store()
    {
        var result = await _service.LoadMaskAsync(_project, TestData.Image(5));

        Assert.Equal(DatasetStatus.Done, result.Status);
        Assert.Equal(MaskLength, result.Pixels.Length);
        Assert.All(result.Pixels, b => Assert.Equal(0, b));
        Assert.Empty(_journal);
    }

    [Fact]
    public async Task A_missing_mask_file_is_a_storage_failure_with_zeros()
    {
        var result = await _service.LoadMaskAsync(_project, TestData.Image(5, maskKey: Guid.NewGuid()));

        Assert.Equal(DatasetStatus.StorageFailed, result.Status);
        Assert.Equal(MaskLength, result.Pixels.Length);
        Assert.All(result.Pixels, b => Assert.Equal(0, b));
        Assert.True(_logs.Contains(5018));
    }

    [Fact]
    public async Task An_invalid_mask_file_is_a_storage_failure_with_zeros()
    {
        var key = Guid.NewGuid();
        using var colour = TestImages.Solid(512, 512, TestImages.Red);
        foreach (var content in new[] { new byte[] { 1, 2, 3 }, TestImages.Png(colour), TestImages.Jpeg(colour), [] })
        {
            _store.Files[ProjectPaths.Mask(_project.StorageKey, key)] = content;

            var result = await _service.LoadMaskAsync(_project, TestData.Image(5, maskKey: key));

            Assert.Equal(DatasetStatus.StorageFailed, result.Status);
            Assert.All(result.Pixels, b => Assert.Equal(0, b));
        }
    }

    [Fact]
    public async Task A_mask_file_larger_than_a_mask_can_be_is_a_storage_failure()
    {
        var key = Guid.NewGuid();
        _store.Files[ProjectPaths.Mask(_project.StorageKey, key)] = new byte[MaskCodec.MaxFileBytes + 1];

        var result = await _service.LoadMaskAsync(_project, TestData.Image(5, maskKey: key));

        Assert.Equal(DatasetStatus.StorageFailed, result.Status);
    }

    [Fact]
    public async Task Each_load_returns_its_own_array_of_zeros()
    {
        var a = await _service.LoadMaskAsync(_project, TestData.Image(5));
        a.Pixels[0] = 9;

        var b = await _service.LoadMaskAsync(_project, TestData.Image(5));

        Assert.Equal(0, b.Pixels[0]);
    }

    [Fact]
    public async Task Loading_a_mask_without_an_admin_session_reads_nothing()
    {
        var key = Guid.NewGuid();
        _store.Files[ProjectPaths.Mask(_project.StorageKey, key)] = MaskCodec.Encode(MaskWith(5));
        SignOutAndSignInAs(new AuthenticatedUser(2, "op", Role.Operator));

        var result = await _service.LoadMaskAsync(_project, TestData.Image(5, maskKey: key));

        Assert.Equal(DatasetStatus.NotAuthorized, result.Status);
        Assert.All(result.Pixels, b => Assert.Equal(0, b));
        Assert.Empty(_journal);
    }

    // ===== ReadWorkImageAsync =====

    [Fact]
    public async Task The_working_copy_is_read_from_the_path_of_the_project_and_the_file_key()
    {
        var image = TestData.Image(5);
        _store.Files[ProjectPaths.Work(_project.StorageKey, image.FileKey)] = [4, 5, 6];

        Assert.Equal([4, 5, 6], await _service.ReadWorkImageAsync(_project, image));
    }

    [Fact]
    public async Task A_missing_or_oversized_working_copy_is_null()
    {
        var image = TestData.Image(5);
        Assert.Null(await _service.ReadWorkImageAsync(_project, image));

        _store.Files[ProjectPaths.Work(_project.StorageKey, image.FileKey)] = new byte[(8 * 1024 * 1024) + 1];
        Assert.Null(await _service.ReadWorkImageAsync(_project, image));
    }

    [Fact]
    public async Task The_working_copy_is_not_read_without_an_admin_session()
    {
        var image = TestData.Image(5);
        _store.Files[ProjectPaths.Work(_project.StorageKey, image.FileKey)] = [1];
        SignOutAndSignInAs(null);

        Assert.Null(await _service.ReadWorkImageAsync(_project, image));
        Assert.Empty(_journal);
    }

    // ===== DeleteImageAsync =====

    [Fact]
    public async Task Deleting_an_image_deletes_exactly_the_files_the_database_names()
    {
        var storage = Guid.NewGuid();
        var file = Guid.NewGuid();
        var mask = Guid.NewGuid();
        _repository.DeleteResult = new DeleteImageRecord(DatasetDbStatus.Done, storage, file, ImageFormat.Webp, mask);
        var image = TestData.Image(5, maskKey: Guid.NewGuid());

        var result = await _service.DeleteImageAsync(_project, image);

        Assert.Equal(DatasetStatus.Done, result);
        Assert.Equal(
            [
                "repo:DeleteImageAsync",
                $"delete:{ProjectPaths.Original(storage, file, ImageFormat.Webp)}",
                $"delete:{ProjectPaths.Work(storage, file)}",
                $"delete:{ProjectPaths.Mask(storage, mask)}",
            ],
            _journal);
        AssertTokensZeroed();
    }

    [Fact]
    public async Task An_image_without_a_mask_has_two_files_to_delete()
    {
        _repository.DeleteResult = new DeleteImageRecord(DatasetDbStatus.Done, Guid.NewGuid(), Guid.NewGuid(), ImageFormat.Jpeg, null);

        await _service.DeleteImageAsync(_project, TestData.Image(5));

        Assert.Equal(2, _store.Deleted.Count);
    }

    [Fact]
    public async Task A_delete_answer_without_keys_deletes_no_file()
    {
        _repository.DeleteResult = new DeleteImageRecord(DatasetDbStatus.Done, null, null, null, null);

        Assert.Equal(DatasetStatus.Done, await _service.DeleteImageAsync(_project, TestData.Image(5)));

        Assert.Empty(_store.Deleted);
    }

    [Theory]
    [InlineData(1, DatasetStatus.NotAuthorized)]
    [InlineData(4, DatasetStatus.NotFound)]
    [InlineData(6, DatasetStatus.Archived)]
    public async Task A_refused_delete_deletes_no_file(int db, DatasetStatus expected)
    {
        _repository.DeleteResult = new DeleteImageRecord((DatasetDbStatus)db, Guid.NewGuid(), Guid.NewGuid(), ImageFormat.Png, Guid.NewGuid());

        Assert.Equal(expected, await _service.DeleteImageAsync(_project, TestData.Image(5)));

        Assert.Empty(_store.Deleted);
    }

    [Fact]
    public async Task A_failure_to_delete_a_file_after_the_row_is_gone_never_fails_the_delete()
    {
        _repository.DeleteResult = new DeleteImageRecord(DatasetDbStatus.Done, Guid.NewGuid(), Guid.NewGuid(), ImageFormat.Png, Guid.NewGuid());
        _store.FailDeletes = true;

        Assert.Equal(DatasetStatus.Done, await _service.DeleteImageAsync(_project, TestData.Image(5)));

        Assert.Equal(3, _journal.Count(e => e.StartsWith("delete:", StringComparison.Ordinal)));
        Assert.True(_logs.Contains(5016));
    }

    [Fact]
    public async Task Deleting_zeroes_the_token_when_the_repository_throws_and_deletes_nothing()
    {
        _repository.Exception = new DataAccessException("down", new InvalidOperationException());

        await Assert.ThrowsAsync<DataAccessException>(() => _service.DeleteImageAsync(_project, TestData.Image(5)));

        AssertTokensZeroed();
        Assert.Empty(_store.Deleted);
    }

    [Fact]
    public async Task Deleting_without_an_admin_session_calls_nothing()
    {
        SignOutAndSignInAs(null);

        Assert.Equal(DatasetStatus.NotAuthorized, await _service.DeleteImageAsync(_project, TestData.Image(5)));

        Assert.Empty(_repository.Calls);
    }

    // ===== SetLabelAsync =====

    [Fact]
    public async Task Marking_an_image_as_ok_deletes_the_mask_file_the_database_returned_and_clears_the_mask_of_the_result()
    {
        var removed = Guid.NewGuid();
        _repository.SetLabelResult = new MaskChangeRecord(DatasetDbStatus.Done, removed);
        var image = TestData.Image(5, ImageLabel.Defect, maskKey: removed, defectPixels: 50);

        var result = await _service.SetLabelAsync(_project, image, ImageLabel.Ok);

        Assert.Equal(DatasetStatus.Done, result.Status);
        Assert.Equal(ImageLabel.Ok, result.Image!.Label);
        Assert.Null(result.Image.MaskKey);
        Assert.Equal(0, result.Image.DefectPixels);
        Assert.Equal((5L, ImageLabel.Ok), _repository.LastLabel);
        Assert.Equal([ProjectPaths.Mask(_project.StorageKey, removed)], _store.Deleted);
        AssertTokensZeroed();
    }

    [Fact]
    public async Task Marking_an_image_as_defect_changes_only_the_label()
    {
        var image = TestData.Image(5, ImageLabel.Ok);

        var result = await _service.SetLabelAsync(_project, image, ImageLabel.Defect);

        Assert.Equal(DatasetStatus.Done, result.Status);
        Assert.Equal(image with { Label = ImageLabel.Defect }, result.Image);
        Assert.Empty(_store.Deleted);
    }

    [Fact]
    public async Task Marking_an_ok_image_as_ok_again_deletes_whatever_the_database_says()
    {
        _repository.SetLabelResult = new MaskChangeRecord(DatasetDbStatus.Done, null);

        var result = await _service.SetLabelAsync(_project, TestData.Image(5, ImageLabel.Ok), ImageLabel.Ok);

        Assert.Equal(DatasetStatus.Done, result.Status);
        Assert.Empty(_store.Deleted);
    }

    [Theory]
    [InlineData(1, DatasetStatus.NotAuthorized)]
    [InlineData(4, DatasetStatus.NotFound)]
    [InlineData(6, DatasetStatus.Archived)]
    public async Task A_refused_label_change_returns_the_status_without_an_image_and_deletes_nothing(int db, DatasetStatus expected)
    {
        _repository.SetLabelResult = new MaskChangeRecord((DatasetDbStatus)db, Guid.NewGuid());

        var result = await _service.SetLabelAsync(_project, TestData.Image(5), ImageLabel.Ok);

        Assert.Equal(expected, result.Status);
        Assert.Null(result.Image);
        Assert.Empty(_store.Deleted);
    }

    [Fact]
    public async Task A_failure_to_delete_the_leftover_mask_never_fails_the_label_change()
    {
        _repository.SetLabelResult = new MaskChangeRecord(DatasetDbStatus.Done, Guid.NewGuid());
        _store.FailDeletes = true;

        var result = await _service.SetLabelAsync(_project, TestData.Image(5), ImageLabel.Ok);

        Assert.Equal(DatasetStatus.Done, result.Status);
        Assert.True(_logs.Contains(5016));
    }

    [Fact]
    public async Task Changing_a_label_without_an_admin_session_calls_nothing()
    {
        SignOutAndSignInAs(new AuthenticatedUser(2, "op", Role.Operator));

        var result = await _service.SetLabelAsync(_project, TestData.Image(5), ImageLabel.Ok);

        Assert.Equal(DatasetStatus.NotAuthorized, result.Status);
        Assert.Empty(_repository.Calls);
    }

    [Fact]
    public async Task Null_arguments_are_refused_by_every_operation()
    {
        await Assert.ThrowsAsync<ArgumentNullException>(() => _service.SetLabelAsync(null!, TestData.Image(), ImageLabel.Ok));
        await Assert.ThrowsAsync<ArgumentNullException>(() => _service.SetLabelAsync(_project, null!, ImageLabel.Ok));
        await Assert.ThrowsAsync<ArgumentNullException>(() => _service.DeleteImageAsync(null!, TestData.Image()));
        await Assert.ThrowsAsync<ArgumentNullException>(() => _service.DeleteImageAsync(_project, null!));
        await Assert.ThrowsAsync<ArgumentNullException>(() => _service.ReadWorkImageAsync(null!, TestData.Image()));
        await Assert.ThrowsAsync<ArgumentNullException>(() => _service.LoadMaskAsync(_project, null!));
        await Assert.ThrowsAsync<ArgumentNullException>(() => _service.SaveMaskAsync(_project, null!, new byte[MaskLength]));
        await Assert.ThrowsAsync<ArgumentNullException>(() => _service.SaveMaskAsync(null!, TestData.Image(), new byte[MaskLength]));
    }
}
