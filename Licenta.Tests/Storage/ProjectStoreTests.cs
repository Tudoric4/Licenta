using Licenta.Core.Dataset;
using Licenta.Core.Storage;

namespace Licenta.Tests.Storage;

public sealed class ProjectStoreTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly ProjectStore _store;

    public ProjectStoreTests()
    {
        _store = new ProjectStore(new FixedRootGuard(SafeFile.CanonicalDirectory(_temp.Path)));
    }

    public void Dispose() => _temp.Dispose();

    private string[] AllFiles() => [.. Directory.GetFiles(_temp.Path, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(_temp.Path, f).Replace('\\', '/'))];

    // ----- paths -----

    [Fact]
    public void The_paths_of_a_project_are_built_from_guids_and_fixed_names()
    {
        var storage = Guid.Parse("00112233-4455-6677-8899-aabbccddeeff");
        var file = Guid.Parse("ffeeddcc-bbaa-9988-7766-554433221100");
        var mask = Guid.Parse("01234567-89ab-cdef-0123-456789abcdef");

        Assert.Equal("projects/00112233445566778899aabbccddeeff/original/ffeeddccbbaa99887766554433221100.jpg", ProjectPaths.Original(storage, file, ImageFormat.Jpeg));
        Assert.Equal("projects/00112233445566778899aabbccddeeff/original/ffeeddccbbaa99887766554433221100.png", ProjectPaths.Original(storage, file, ImageFormat.Png));
        Assert.Equal("projects/00112233445566778899aabbccddeeff/original/ffeeddccbbaa99887766554433221100.bmp", ProjectPaths.Original(storage, file, ImageFormat.Bmp));
        Assert.Equal("projects/00112233445566778899aabbccddeeff/original/ffeeddccbbaa99887766554433221100.webp", ProjectPaths.Original(storage, file, ImageFormat.Webp));
        Assert.Equal("projects/00112233445566778899aabbccddeeff/work/ffeeddccbbaa99887766554433221100.png", ProjectPaths.Work(storage, file));
        Assert.Equal("projects/00112233445566778899aabbccddeeff/masks/0123456789abcdef0123456789abcdef.png", ProjectPaths.Mask(storage, mask));
    }

    [Fact]
    public void Every_path_the_application_builds_is_accepted_by_the_safe_file_rules()
    {
        var root = SafeFile.CanonicalDirectory(_temp.Path);
        var storage = Guid.NewGuid();
        var file = Guid.NewGuid();
        foreach (var format in Enum.GetValues<ImageFormat>())
        {
            SafeFile.Resolve(root, ProjectPaths.Original(storage, file, format));
            SafeFile.Resolve(root, ProjectPaths.Original(storage, file, format) + "." + Guid.NewGuid().ToString("N") + ".tmp");
        }

        SafeFile.Resolve(root, ProjectPaths.Work(storage, file));
        SafeFile.Resolve(root, ProjectPaths.Mask(storage, file));
        SafeFile.Resolve(root, ProjectPaths.Work(Guid.Empty, Guid.Empty));
    }

    [Fact]
    public void An_unknown_format_has_no_extension()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => ProjectPaths.Extension((ImageFormat)99));
    }

    // ----- writing and reading -----

    [Fact]
    public async Task A_written_file_can_be_read_back_unchanged()
    {
        var content = Enumerable.Range(0, 5000).Select(i => (byte)(i * 31)).ToArray();

        await _store.WriteNewAsync("projects/aaaa/work/b.png", content, CancellationToken.None);
        var read = await _store.ReadAsync("projects/aaaa/work/b.png", 10_000, CancellationToken.None);

        Assert.Equal(content, read);
        Assert.Equal(["projects/aaaa/work/b.png"], AllFiles());
    }

    [Fact]
    public async Task An_empty_file_can_be_written_and_read()
    {
        await _store.WriteNewAsync("e.png", ReadOnlyMemory<byte>.Empty, CancellationToken.None);

        Assert.Empty(await _store.ReadAsync("e.png", 10, CancellationToken.None));
    }

    [Fact]
    public async Task WriteNew_never_overwrites_and_leaves_no_temporary_file()
    {
        await _store.WriteNewAsync("a/b.png", new byte[] { 1, 2, 3 }, CancellationToken.None);

        await Assert.ThrowsAsync<StorageException>(() => _store.WriteNewAsync("a/b.png", new byte[] { 9 }, CancellationToken.None));

        Assert.Equal(new byte[] { 1, 2, 3 }, await _store.ReadAsync("a/b.png", 100, CancellationToken.None));
        Assert.Equal(["a/b.png"], AllFiles());
    }

    [Fact]
    public async Task A_cancelled_write_leaves_neither_the_file_nor_a_temporary_one()
    {
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _store.WriteNewAsync("a/c.png", new byte[1000], cancelled.Token));

        Assert.Empty(AllFiles());
    }

    [Fact]
    public async Task A_file_larger_than_the_limit_is_refused_and_a_file_of_exactly_the_limit_is_read()
    {
        await _store.WriteNewAsync("big.png", new byte[100], CancellationToken.None);

        await Assert.ThrowsAsync<StorageException>(() => _store.ReadAsync("big.png", 99, CancellationToken.None));
        Assert.Equal(100, (await _store.ReadAsync("big.png", 100, CancellationToken.None)).Length);
        await Assert.ThrowsAsync<StorageException>(() => _store.ReadAsync("big.png", 0, CancellationToken.None));
    }

    [Fact]
    public async Task Reading_a_missing_file_is_a_storage_failure()
    {
        await Assert.ThrowsAsync<StorageException>(() => _store.ReadAsync("nothing/here.png", 100, CancellationToken.None));
    }

    [Fact]
    public async Task Reading_a_folder_is_a_storage_failure()
    {
        Directory.CreateDirectory(_temp.Combine("folder.png"));

        await Assert.ThrowsAsync<StorageException>(() => _store.ReadAsync("folder.png", 100, CancellationToken.None));
    }

    [Fact]
    public void Deleting_a_file_removes_it_and_deleting_a_missing_one_is_fine()
    {
        File.WriteAllBytes(_temp.Combine("d.png"), [1]);

        _store.Delete("d.png");
        _store.Delete("d.png");
        _store.Delete("no/such/folder/d.png");

        Assert.Empty(AllFiles());
    }

    [Fact]
    public async Task Every_malformed_path_is_a_storage_failure_and_nothing_is_written()
    {
        foreach (var path in new[] { "", "../x.png", "/abs.png", @"a\b.png", "a/../b.png", "C:/x.png", ".hidden", "a/b.", "a b" })
        {
            await Assert.ThrowsAsync<StorageException>(() => _store.WriteNewAsync(path, new byte[1], CancellationToken.None));
            await Assert.ThrowsAsync<StorageException>(() => _store.ReadAsync(path, 10, CancellationToken.None));
            Assert.Throws<StorageException>(() => _store.Delete(path));
        }

        Assert.Empty(AllFiles());
        Assert.Empty(Directory.GetFileSystemEntries(Path.GetDirectoryName(_temp.Path)!, "x.png"));
    }

    [Fact]
    public async Task A_data_root_that_is_not_usable_is_a_storage_failure()
    {
        var store = new ProjectStore(new RefusingRootGuard());

        await Assert.ThrowsAsync<StorageException>(() => store.ReadAsync("a.png", 10, CancellationToken.None));
        await Assert.ThrowsAsync<StorageException>(() => store.WriteNewAsync("a.png", new byte[1], CancellationToken.None));
        Assert.Throws<StorageException>(() => store.Delete("a.png"));
    }

    [Fact]
    public void A_null_guard_is_refused()
    {
        Assert.Throws<ArgumentNullException>(() => new ProjectStore(null!));
    }

    [Fact]
    public async Task A_storage_failure_does_not_expose_the_path_in_its_message()
    {
        var ex = await Assert.ThrowsAsync<StorageException>(() => _store.ReadAsync("secret-name/missing.png", 10, CancellationToken.None));

        Assert.DoesNotContain("secret-name", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(_temp.Path, ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    // ----- links -----

    [WindowsFact]
    public async Task Nothing_is_read_written_or_created_through_a_junction_that_points_outside_the_root()
    {
        using var outside = new TempDirectory();
        File.WriteAllBytes(outside.Combine("secret.png"), [7, 7, 7]);
        Links.Junction(_temp.Combine("projects"), outside.Path);

        await Assert.ThrowsAsync<StorageException>(() => _store.ReadAsync("projects/secret.png", 100, CancellationToken.None));
        await Assert.ThrowsAsync<StorageException>(() => _store.WriteNewAsync("projects/new.png", new byte[10], CancellationToken.None));
        await Assert.ThrowsAsync<StorageException>(() => _store.WriteNewAsync("projects/deeper/new.png", new byte[10], CancellationToken.None));
        Assert.Throws<StorageException>(() => _store.Delete("projects/secret.png"));

        // Only the file that was there before.
        Assert.Equal(["secret.png"], Directory.GetFileSystemEntries(outside.Path).Select(Path.GetFileName));
        Assert.Equal(new byte[] { 7, 7, 7 }, File.ReadAllBytes(outside.Combine("secret.png")));
    }

    [WindowsFact]
    public async Task A_junction_in_the_middle_of_a_project_path_is_refused_and_leaves_no_temporary_file_outside()
    {
        using var outside = new TempDirectory();
        Directory.CreateDirectory(_temp.Combine("projects", "k"));
        Links.Junction(_temp.Combine("projects", "k", "work"), outside.Path);

        await Assert.ThrowsAsync<StorageException>(() => _store.WriteNewAsync("projects/k/work/w.png", new byte[10], CancellationToken.None));

        Assert.Empty(Directory.GetFileSystemEntries(outside.Path));
    }

    [SymlinkFact]
    public async Task A_symlink_to_a_file_outside_is_neither_read_nor_overwritten()
    {
        using var outside = new TempDirectory();
        File.WriteAllBytes(outside.Combine("secret.png"), [7, 7, 7]);
        File.CreateSymbolicLink(_temp.Combine("w.png"), outside.Combine("secret.png"));

        await Assert.ThrowsAsync<StorageException>(() => _store.ReadAsync("w.png", 100, CancellationToken.None));
        await Assert.ThrowsAsync<StorageException>(() => _store.WriteNewAsync("w.png", new byte[10], CancellationToken.None));

        Assert.Equal(new byte[] { 7, 7, 7 }, File.ReadAllBytes(outside.Combine("secret.png")));
        Assert.Equal(["w.png"], AllFiles());
    }
}
