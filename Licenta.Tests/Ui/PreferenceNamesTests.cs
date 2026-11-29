using Licenta.Core.Ui;

namespace Licenta.Tests.Ui;

public sealed class PreferenceNamesTests
{
    [Theory]
    [InlineData(AppLanguage.English, "en")]
    [InlineData(AppLanguage.Romanian, "ro")]
    public void Language_round_trips_through_its_code(AppLanguage language, string code)
    {
        Assert.Equal(code, PreferenceNames.ToCode(language));
        Assert.True(PreferenceNames.TryParseLanguage(code, out var parsed));
        Assert.Equal(language, parsed);
    }

    [Theory]
    [InlineData(AppTheme.Light, "Light")]
    [InlineData(AppTheme.Dark, "Dark")]
    public void Theme_round_trips_through_its_name(AppTheme theme, string name)
    {
        Assert.Equal(name, PreferenceNames.ToName(theme));
        Assert.True(PreferenceNames.TryParseTheme(name, out var parsed));
        Assert.Equal(theme, parsed);
    }

    [Theory]
    [InlineData("EN")]
    [InlineData("Ro")]
    [InlineData("en ")]
    [InlineData(" en")]
    [InlineData("en\n")]
    [InlineData("")]
    [InlineData("English")]
    [InlineData(null)]
    public void TryParseLanguage_requires_an_exact_match(string? code)
    {
        Assert.False(PreferenceNames.TryParseLanguage(code, out _));
    }

    [Theory]
    [InlineData("light")]
    [InlineData("DARK")]
    [InlineData("Dark ")]
    [InlineData(" Light")]
    [InlineData("")]
    [InlineData("Blue")]
    [InlineData(null)]
    public void TryParseTheme_requires_an_exact_match(string? name)
    {
        Assert.False(PreferenceNames.TryParseTheme(name, out _));
    }

    [Fact]
    public void ToCode_and_ToName_and_ToCulture_throw_for_undefined_values()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => PreferenceNames.ToCode((AppLanguage)99));
        Assert.Throws<ArgumentOutOfRangeException>(() => PreferenceNames.ToName((AppTheme)99));
        Assert.Throws<ArgumentOutOfRangeException>(() => PreferenceNames.ToCulture((AppLanguage)99));
    }

    [Theory]
    [InlineData(AppLanguage.English, "en-US")]
    [InlineData(AppLanguage.Romanian, "ro-RO")]
    public void ToCulture_returns_the_culture_of_the_language(AppLanguage language, string name)
    {
        Assert.Equal(name, PreferenceNames.ToCulture(language).Name);
    }

    [Fact]
    public void Constants_match_the_stored_values()
    {
        Assert.Equal("en", PreferenceNames.English);
        Assert.Equal("ro", PreferenceNames.Romanian);
        Assert.Equal("Light", PreferenceNames.Light);
        Assert.Equal("Dark", PreferenceNames.Dark);
    }
}
