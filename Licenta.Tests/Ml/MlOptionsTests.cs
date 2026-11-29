using Licenta.Core.Ml;

namespace Licenta.Tests.Ml;

public sealed class MlOptionsTests
{
    private readonly MlOptionsValidator _validator = new();

    [Fact]
    public void Defaults_are_ten_minutes_sixty_seconds_and_the_ml_folder()
    {
        var options = new MlOptions();

        Assert.Equal(10, options.IdleShutdownMinutes);
        Assert.Equal(60, options.StartupTimeoutSeconds);
        Assert.Equal("ml", options.ServerDirectory);
        Assert.Equal(TimeSpan.FromMinutes(10), options.IdleShutdown);
        Assert.Equal(TimeSpan.FromSeconds(60), options.StartupTimeout);
        Assert.Equal("Ml", MlOptions.SectionName);
    }

    [Fact]
    public void Defaults_are_valid()
    {
        Assert.True(_validator.Validate(null, new MlOptions()).Succeeded);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(120)]
    public void Idle_minutes_at_the_bounds_are_accepted(int minutes)
    {
        Assert.True(_validator.Validate(null, new MlOptions { IdleShutdownMinutes = minutes }).Succeeded);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(121)]
    [InlineData(-1)]
    [InlineData(int.MinValue)]
    [InlineData(int.MaxValue)]
    public void Idle_minutes_outside_the_bounds_are_rejected(int minutes)
    {
        var result = _validator.Validate(null, new MlOptions { IdleShutdownMinutes = minutes });

        Assert.True(result.Failed);
        Assert.Contains(result.Failures!, f => f.Contains("Ml:IdleShutdownMinutes", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(5)]
    [InlineData(300)]
    public void Startup_seconds_at_the_bounds_are_accepted(int seconds)
    {
        Assert.True(_validator.Validate(null, new MlOptions { StartupTimeoutSeconds = seconds }).Succeeded);
    }

    [Theory]
    [InlineData(4)]
    [InlineData(301)]
    [InlineData(0)]
    [InlineData(-5)]
    public void Startup_seconds_outside_the_bounds_are_rejected(int seconds)
    {
        var result = _validator.Validate(null, new MlOptions { StartupTimeoutSeconds = seconds });

        Assert.True(result.Failed);
        Assert.Contains(result.Failures!, f => f.Contains("Ml:StartupTimeoutSeconds", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("\t")]
    public void An_empty_or_blank_server_directory_is_rejected(string directory)
    {
        var result = _validator.Validate(null, new MlOptions { ServerDirectory = directory });

        Assert.True(result.Failed);
        Assert.Contains(result.Failures!, f => f.Contains("Ml:ServerDirectory", StringComparison.Ordinal));
    }

    [Fact]
    public void A_server_directory_with_an_invalid_character_is_rejected()
    {
        var result = _validator.Validate(null, new MlOptions { ServerDirectory = "ml\0server" });

        Assert.True(result.Failed);
        Assert.Contains(result.Failures!, f => f.Contains("Ml:ServerDirectory", StringComparison.Ordinal));
    }

    [Fact]
    public void Several_failures_are_reported_together()
    {
        var result = _validator.Validate(null, new MlOptions { IdleShutdownMinutes = 0, StartupTimeoutSeconds = 1000, ServerDirectory = " " });

        Assert.True(result.Failed);
        Assert.Equal(3, result.Failures!.Count());
    }

    [Fact]
    public void Validate_rejects_null_options()
    {
        Assert.Throws<ArgumentNullException>(() => _validator.Validate(null, null!));
    }

    [Fact]
    public void A_relative_server_directory_resolves_below_the_base_directory()
    {
        string baseDirectory = Path.Combine(Path.GetTempPath(), "licenta-base");
        var options = new MlOptions { ServerDirectory = "ml" };

        Assert.Equal(Path.Combine(Path.GetFullPath(baseDirectory), "ml"), options.ResolveServerDirectory(baseDirectory));
    }

    [Fact]
    public void A_relative_server_directory_with_dots_is_normalised()
    {
        string baseDirectory = Path.Combine(Path.GetTempPath(), "licenta-base");
        var options = new MlOptions { ServerDirectory = Path.Combine("..", "other", "ml") };

        Assert.Equal(Path.Combine(Path.GetFullPath(Path.Combine(baseDirectory, "..")), "other", "ml"), options.ResolveServerDirectory(baseDirectory));
    }

    [Fact]
    public void An_absolute_server_directory_ignores_the_base_directory()
    {
        string absolute = Path.Combine(Path.GetTempPath(), "licenta-ml-abs");
        var options = new MlOptions { ServerDirectory = absolute };

        Assert.Equal(Path.GetFullPath(absolute), options.ResolveServerDirectory(Path.Combine(Path.GetTempPath(), "somewhere-else")));
    }
}
