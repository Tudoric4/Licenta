using Licenta.Core.Storage;

namespace Licenta.Tests.Storage;

public sealed class SafeFileTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly string _root;

    public SafeFileTests()
    {
        _root = SafeFile.CanonicalDirectory(_temp.Path);
    }

    public void Dispose() => _temp.Dispose();

    // ----- relative path form -----

    [Theory]
    [InlineData("a")]
    [InlineData("a.png")]
    [InlineData("a/b/c.png")]
    [InlineData("projects/0123456789abcdef0123456789abcdef/original/0123456789abcdef0123456789abcdef.jpg")]
    [InlineData("a-b_c.d")]
    [InlineData("A1/B2")]
    [InlineData("name.with.dots.png")]
    [InlineData("x.png.0123456789abcdef0123456789abcdef.tmp")]
    public void Ordinary_relative_paths_are_accepted(string path)
    {
        var full = SafeFile.Resolve(_root, path);

        Assert.StartsWith(_root, full, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("")]
    [InlineData("/")]
    [InlineData("/a")]
    [InlineData("a/")]
    [InlineData("a//b")]
    [InlineData("/etc/passwd")]
    [InlineData("C:/Windows/win.ini")]
    [InlineData("C:")]
    [InlineData("c:a")]
    [InlineData(@"C:\Windows\win.ini")]
    [InlineData(@"\\server\share\x")]
    [InlineData(@"\a")]
    [InlineData(@"a\b")]
    [InlineData(@"a\..\b")]
    [InlineData("..")]
    [InlineData(".")]
    [InlineData("a/..")]
    [InlineData("../a")]
    [InlineData("a/../b")]
    [InlineData("a/./b")]
    [InlineData("./a")]
    [InlineData("a/../../b")]
    [InlineData("...")]
    [InlineData(".hidden")]
    [InlineData("a/.hidden")]
    [InlineData("a.")]
    [InlineData("a./b")]
    [InlineData("a/b.")]
    [InlineData("a ")]
    [InlineData(" a")]
    [InlineData("a /b")]
    [InlineData("a b")]
    [InlineData("a:b")]
    [InlineData("a:stream")]
    [InlineData("a::$DATA")]
    [InlineData("a*b")]
    [InlineData("a?b")]
    [InlineData("a\"b")]
    [InlineData("a<b")]
    [InlineData("a>b")]
    [InlineData("a|b")]
    [InlineData("a%2e%2e")]
    [InlineData("a~1")]
    [InlineData("é")]
    [InlineData("a\u202Eb")]
    [InlineData("a\0b")]
    [InlineData("\0")]
    [InlineData("a\nb")]
    [InlineData("a\tb")]
    public void Malformed_or_dangerous_relative_paths_are_refused(string path)
    {
        Assert.Throws<UnsafePathException>(() => SafeFile.Resolve(_root, path));
    }

    [Fact]
    public void A_path_of_exactly_200_characters_is_accepted_and_201_is_refused()
    {
        var exactly = new string('a', 100) + "/" + new string('b', 99);
        var tooLong = new string('a', 100) + "/" + new string('b', 100);

        Assert.Equal(200, exactly.Length);
        Assert.Equal(201, tooLong.Length);
        Assert.StartsWith(_root, SafeFile.Resolve(_root, exactly), StringComparison.Ordinal);
        Assert.Throws<UnsafePathException>(() => SafeFile.Resolve(_root, tooLong));
        Assert.Throws<UnsafePathException>(() => SafeFile.Resolve(_root, new string('a', 5000)));
    }

    [Fact]
    public void A_null_path_is_an_argument_error()
    {
        Assert.Throws<ArgumentNullException>(() => SafeFile.Resolve(_root, null!));
    }

    [Fact]
    public void A_refused_path_is_an_io_exception_so_callers_that_catch_io_failures_cover_it()
    {
        Assert.IsAssignableFrom<IOException>(new UnsafePathException());
        Assert.Throws<UnsafePathException>(() => SafeFile.OpenRead(_root, "../x"));
        Assert.Throws<UnsafePathException>(() => SafeFile.CreateNew(_root, "../x"));
        Assert.Throws<UnsafePathException>(() => SafeFile.EnsureDirectory(_root, "../x"));
        Assert.Throws<UnsafePathException>(() => SafeFile.Delete(_root, "../x"));
        Assert.Throws<UnsafePathException>(() => SafeFile.Move(_root, "a", "../x"));
        Assert.Throws<UnsafePathException>(() => SafeFile.Move(_root, "../x", "a"));
    }

    // ----- operations -----

    [Fact]
    public void A_file_is_created_read_moved_and_deleted()
    {
        SafeFile.EnsureDirectory(_root, "p/q");
        using (var stream = SafeFile.CreateNew(_root, "p/q/a.tmp"))
        {
            stream.Write([1, 2, 3]);
        }

        SafeFile.Move(_root, "p/q/a.tmp", "p/q/a.png");
        Assert.False(File.Exists(Path.Combine(_temp.Path, "p", "q", "a.tmp")));

        using (var stream = SafeFile.OpenRead(_root, "p/q/a.png"))
        {
            var buffer = new byte[3];
            Assert.Equal(3, stream.Read(buffer));
            Assert.Equal(new byte[] { 1, 2, 3 }, buffer);
        }

        Assert.True(SafeFile.Delete(_root, "p/q/a.png"));
        Assert.False(SafeFile.Delete(_root, "p/q/a.png"));
        Assert.False(SafeFile.Delete(_root, "never/existed.png"));
    }

    [Fact]
    public void CreateNew_does_not_overwrite_an_existing_file()
    {
        File.WriteAllBytes(Path.Combine(_temp.Path, "x.png"), [9, 9, 9]);

        Assert.Throws<IOException>(() => SafeFile.CreateNew(_root, "x.png"));

        Assert.Equal(new byte[] { 9, 9, 9 }, File.ReadAllBytes(Path.Combine(_temp.Path, "x.png")));
    }

    [Fact]
    public void Move_does_not_overwrite_an_existing_file()
    {
        File.WriteAllBytes(Path.Combine(_temp.Path, "from.tmp"), [1]);
        File.WriteAllBytes(Path.Combine(_temp.Path, "to.png"), [2]);

        Assert.Throws<IOException>(() => SafeFile.Move(_root, "from.tmp", "to.png"));

        Assert.Equal(new byte[] { 2 }, File.ReadAllBytes(Path.Combine(_temp.Path, "to.png")));
        Assert.True(File.Exists(Path.Combine(_temp.Path, "from.tmp")));
    }

    [Fact]
    public void EnsureDirectory_is_idempotent_and_creates_every_level()
    {
        SafeFile.EnsureDirectory(_root, "a/b/c");
        SafeFile.EnsureDirectory(_root, "a/b/c");
        SafeFile.EnsureDirectory(_root, "a/b");

        Assert.True(Directory.Exists(Path.Combine(_temp.Path, "a", "b", "c")));
    }

    [Fact]
    public void A_file_where_a_folder_is_expected_is_refused()
    {
        File.WriteAllBytes(Path.Combine(_temp.Path, "a"), [1]);

        Assert.ThrowsAny<IOException>(() => SafeFile.EnsureDirectory(_root, "a/b"));
    }

    [Fact]
    public void The_canonical_form_of_a_missing_folder_is_an_io_failure_on_windows()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        Assert.ThrowsAny<IOException>(() => SafeFile.CanonicalDirectory(Path.Combine(_temp.Path, "missing")));
    }

    // ----- links -----

    [WindowsFact]
    public void A_junction_inside_the_root_is_not_followed_for_reading()
    {
        using var outside = new TempDirectory();
        File.WriteAllBytes(outside.Combine("secret.png"), [7, 7, 7]);
        Links.Junction(Path.Combine(_temp.Path, "projects"), outside.Path);

        Assert.Throws<UnsafePathException>(() => SafeFile.OpenRead(_root, "projects/secret.png"));
    }

    [WindowsFact]
    public void A_junction_inside_the_root_is_not_followed_for_writing()
    {
        using var outside = new TempDirectory();
        Links.Junction(Path.Combine(_temp.Path, "projects"), outside.Path);

        Assert.Throws<UnsafePathException>(() => SafeFile.CreateNew(_root, "projects/new.png"));
        Assert.Throws<UnsafePathException>(() => SafeFile.EnsureDirectory(_root, "projects/sub"));
        Assert.Throws<UnsafePathException>(() => SafeFile.Move(_root, "projects/a.tmp", "projects/a.png"));

        Assert.Empty(Directory.GetFileSystemEntries(outside.Path));
    }

    [WindowsFact]
    public void A_junction_deeper_in_the_path_is_found_too()
    {
        using var outside = new TempDirectory();
        Directory.CreateDirectory(Path.Combine(_temp.Path, "projects", "k"));
        Links.Junction(Path.Combine(_temp.Path, "projects", "k", "masks"), outside.Path);

        Assert.Throws<UnsafePathException>(() => SafeFile.CreateNew(_root, "projects/k/masks/m.png"));
        Assert.Throws<UnsafePathException>(() => SafeFile.EnsureDirectory(_root, "projects/k/masks"));
        Assert.Empty(Directory.GetFileSystemEntries(outside.Path));
    }

    [WindowsFact]
    public void Deleting_through_a_junction_leaves_the_file_outside_untouched()
    {
        using var outside = new TempDirectory();
        File.WriteAllBytes(outside.Combine("keep.png"), [1]);
        Links.Junction(Path.Combine(_temp.Path, "projects"), outside.Path);

        Assert.Throws<UnsafePathException>(() => SafeFile.Delete(_root, "projects/keep.png"));

        Assert.True(File.Exists(outside.Combine("keep.png")));
    }

    [SymlinkFact]
    public void A_file_symlink_inside_the_root_is_not_followed_for_reading()
    {
        using var outside = new TempDirectory();
        File.WriteAllBytes(outside.Combine("secret.png"), [7, 7, 7]);
        File.CreateSymbolicLink(Path.Combine(_temp.Path, "work.png"), outside.Combine("secret.png"));

        Assert.Throws<UnsafePathException>(() => SafeFile.OpenRead(_root, "work.png"));
    }

    [SymlinkFact]
    public void A_file_symlink_is_never_written_through_and_deleting_it_removes_only_the_link()
    {
        using var outside = new TempDirectory();
        File.WriteAllBytes(outside.Combine("secret.png"), [7, 7, 7]);
        File.CreateSymbolicLink(Path.Combine(_temp.Path, "work.png"), outside.Combine("secret.png"));

        Assert.ThrowsAny<IOException>(() => SafeFile.CreateNew(_root, "work.png"));
        File.WriteAllBytes(Path.Combine(_temp.Path, "tmp.tmp"), [1]);
        Assert.ThrowsAny<IOException>(() => SafeFile.Move(_root, "tmp.tmp", "work.png"));
        Assert.Equal(new byte[] { 7, 7, 7 }, File.ReadAllBytes(outside.Combine("secret.png")));

        Assert.True(SafeFile.Delete(_root, "work.png"));
        Assert.False(File.Exists(Path.Combine(_temp.Path, "work.png")));
        Assert.True(File.Exists(outside.Combine("secret.png")));
    }
}
