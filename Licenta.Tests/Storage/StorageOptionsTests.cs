using Licenta.Core.Storage;

namespace Licenta.Tests.Storage;

public sealed class StorageOptionsTests
{
    private readonly StorageOptionsValidator _validator = new();

    [Fact]
    public void The_default_data_root_is_an_absolute_path_and_is_valid()
    {
        var options = new StorageOptions();

        Assert.True(Path.IsPathFullyQualified(options.DataRoot));
        Assert.EndsWith(Path.Combine("Licenta", "data"), options.DataRoot, StringComparison.Ordinal);
        Assert.True(_validator.Validate(null, options).Succeeded);
        Assert.Equal("Storage", StorageOptions.SectionName);
    }

    [Fact]
    public void The_default_data_root_is_in_the_profile_of_the_user_and_not_in_a_folder_shared_by_all_accounts()
    {
        var options = new StorageOptions();
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify);
        var shared = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData, Environment.SpecialFolderOption.DoNotVerify);

        Assert.StartsWith(profile, options.DataRoot, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(Path.Combine(profile, "Licenta", "data"), options.DataRoot);
        if (!string.IsNullOrEmpty(shared) && !string.Equals(shared, profile, StringComparison.OrdinalIgnoreCase))
        {
            Assert.False(options.DataRoot.StartsWith(shared, StringComparison.OrdinalIgnoreCase));
        }

        Assert.Equal(options.DataRoot, options.ResolveDataRoot());
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void An_empty_data_root_is_rejected(string root)
    {
        var result = _validator.Validate(null, new StorageOptions { DataRoot = root });

        Assert.True(result.Failed);
        Assert.Contains(result.Failures!, f => f.Contains("Storage:DataRoot", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("data")]
    [InlineData("..")]
    [InlineData("./data/images")]
    public void A_relative_data_root_is_rejected(string root)
    {
        Assert.True(_validator.Validate(null, new StorageOptions { DataRoot = root }).Failed);
    }

    [Fact]
    public void An_undefined_environment_variable_is_rejected()
    {
        string name = "LICENTA_TEST_UNDEFINED_" + Guid.NewGuid().ToString("N");

        var result = _validator.Validate(null, new StorageOptions { DataRoot = $"%{name}%{Path.DirectorySeparatorChar}data" });

        Assert.True(result.Failed);
    }

    [Fact]
    public void A_filesystem_root_is_rejected()
    {
        string root = Path.GetPathRoot(Path.GetTempPath())!;

        Assert.True(_validator.Validate(null, new StorageOptions { DataRoot = root }).Failed);
    }

    [Fact]
    public void A_root_reached_through_dot_segments_is_rejected()
    {
        string root = Path.GetPathRoot(Path.GetTempPath())!;
        string viaDots = Path.Combine(root, "licenta-x", "..");

        Assert.True(_validator.Validate(null, new StorageOptions { DataRoot = viaDots }).Failed);
    }

    [Fact]
    public void An_invalid_character_is_rejected()
    {
        // Windows rejects control characters, '|', '<' and others; Unix only the NUL character, which
        // the environment expansion already cuts off, so there is nothing to test there.
        char bad = Path.GetInvalidPathChars().FirstOrDefault(c => c != '\0');
        if (bad == '\0')
        {
            return;
        }

        Assert.True(_validator.Validate(null, new StorageOptions { DataRoot = Path.Combine(Path.GetTempPath(), "a" + bad + "b") }).Failed);
    }

    [Fact]
    public void A_nul_character_is_rejected_instead_of_cutting_the_path()
    {
        // On Windows the expansion of environment variables stops at a NUL: without the check
        // the text after it would be dropped silently and a different folder would be accepted.
        string path = Path.Combine(Path.GetTempPath(), "licenta-data") + "\0" + Path.DirectorySeparatorChar + "elsewhere";

        Assert.True(_validator.Validate(null, new StorageOptions { DataRoot = path }).Failed);
    }

    [Fact]
    public void An_absolute_sub_folder_is_accepted()
    {
        string path = Path.Combine(Path.GetTempPath(), "licenta-data");

        Assert.True(_validator.Validate(null, new StorageOptions { DataRoot = path }).Succeeded);
    }

    [Fact]
    public void Validate_rejects_null_options()
    {
        Assert.Throws<ArgumentNullException>(() => _validator.Validate(null, null!));
    }

    [Fact]
    public void ResolveDataRoot_expands_an_environment_variable()
    {
        string name = "LICENTA_TEST_ROOT_" + Guid.NewGuid().ToString("N");
        string baseFolder = Path.Combine(Path.GetTempPath(), "licenta-env-base");
        Environment.SetEnvironmentVariable(name, baseFolder);
        try
        {
            var options = new StorageOptions { DataRoot = $"%{name}%{Path.DirectorySeparatorChar}data" };

            Assert.True(_validator.Validate(null, options).Succeeded);
            Assert.Equal(Path.Combine(Path.GetFullPath(baseFolder), "data"), options.ResolveDataRoot());
        }
        finally
        {
            Environment.SetEnvironmentVariable(name, null);
        }
    }

    [Fact]
    public void ResolveDataRoot_normalises_the_path()
    {
        string path = Path.Combine(Path.GetTempPath(), "licenta-a", "..", "licenta-b");

        Assert.Equal(Path.Combine(Path.GetFullPath(Path.GetTempPath()), "licenta-b"), new StorageOptions { DataRoot = path }.ResolveDataRoot());
    }
}
