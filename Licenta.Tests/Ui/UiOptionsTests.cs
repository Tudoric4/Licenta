using Licenta.Core.Ui;

namespace Licenta.Tests.Ui;

public sealed class UiOptionsTests
{
    private readonly UiOptionsValidator _validator = new();

    [Fact]
    public void Defaults_are_valid()
    {
        var result = _validator.Validate(null, new UiOptions());

        Assert.True(result.Succeeded);
    }

    [Fact]
    public void Defaults_are_english_light_and_fifteen_minutes()
    {
        var options = new UiOptions();

        Assert.Equal("en", options.Language);
        Assert.Equal("Light", options.Theme);
        Assert.Equal(15, options.AutoLockMinutes);
    }

    [Theory]
    [InlineData("en")]
    [InlineData("ro")]
    public void Language_accepts_the_two_codes(string language)
    {
        Assert.True(_validator.Validate(null, new UiOptions { Language = language }).Succeeded);
    }

    [Theory]
    [InlineData("EN")]
    [InlineData("Ro")]
    [InlineData("en ")]
    [InlineData(" ro")]
    [InlineData("")]
    [InlineData("de")]
    [InlineData(null)]
    public void Language_rejects_anything_but_an_exact_code(string? language)
    {
        var result = _validator.Validate(null, new UiOptions { Language = language! });

        Assert.True(result.Failed);
        Assert.Contains(result.Failures!, f => f.Contains("Ui:Language", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("Light")]
    [InlineData("Dark")]
    public void Theme_accepts_the_two_names(string theme)
    {
        Assert.True(_validator.Validate(null, new UiOptions { Theme = theme }).Succeeded);
    }

    [Theory]
    [InlineData("light")]
    [InlineData("DARK")]
    [InlineData("Dark ")]
    [InlineData("")]
    [InlineData("Blue")]
    [InlineData(null)]
    public void Theme_rejects_anything_but_an_exact_name(string? theme)
    {
        var result = _validator.Validate(null, new UiOptions { Theme = theme! });

        Assert.True(result.Failed);
        Assert.Contains(result.Failures!, f => f.Contains("Ui:Theme", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, true)]
    [InlineData(60, true)]
    [InlineData(61, false)]
    [InlineData(-5, false)]
    public void AutoLockMinutes_is_valid_between_one_and_sixty(int minutes, bool valid)
    {
        var result = _validator.Validate(null, new UiOptions { AutoLockMinutes = minutes });

        Assert.Equal(valid, result.Succeeded);
        if (!valid)
        {
            Assert.Contains(result.Failures!, f => f.Contains("Ui:AutoLockMinutes", StringComparison.Ordinal));
        }
    }

    [Fact]
    public void Validate_reports_every_failure_at_once()
    {
        var result = _validator.Validate(null, new UiOptions { Language = "xx", Theme = "yy", AutoLockMinutes = 0 });

        Assert.True(result.Failed);
        Assert.Equal(3, result.Failures!.Count());
    }

    [Fact]
    public void Validate_rejects_null_options()
    {
        Assert.Throws<ArgumentNullException>(() => _validator.Validate(null, null!));
    }

    [Theory]
    [InlineData("en", "Light", AppLanguage.English, AppTheme.Light)]
    [InlineData("ro", "Dark", AppLanguage.Romanian, AppTheme.Dark)]
    [InlineData("en", "Dark", AppLanguage.English, AppTheme.Dark)]
    [InlineData("ro", "Light", AppLanguage.Romanian, AppTheme.Light)]
    public void ToPreferences_maps_codes_and_names(string language, string theme, AppLanguage expectedLanguage, AppTheme expectedTheme)
    {
        var preferences = new UiOptions { Language = language, Theme = theme }.ToPreferences();

        Assert.Equal(new UserPreferences(expectedLanguage, expectedTheme), preferences);
    }

    [Theory]
    [InlineData("xx", "Light")]
    [InlineData("en", "Blue")]
    [InlineData("EN", "Light")]
    public void ToPreferences_throws_for_invalid_options(string language, string theme)
    {
        var options = new UiOptions { Language = language, Theme = theme };

        Assert.Throws<InvalidOperationException>(options.ToPreferences);
    }
}
