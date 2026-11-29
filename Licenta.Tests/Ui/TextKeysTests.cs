using System.Reflection;
using Licenta.Core.Auth;
using Licenta.Core.Ui;

namespace Licenta.Tests.Ui;

public sealed class TextKeysTests
{
    [Fact]
    public void ForRole_returns_a_key_for_every_role()
    {
        foreach (var role in Enum.GetValues<Role>())
        {
            Assert.False(string.IsNullOrWhiteSpace(TextKeys.ForRole(role)));
        }

        Assert.Equal(TextKeys.RoleAdmin, TextKeys.ForRole(Role.Admin));
        Assert.Equal(TextKeys.RoleOperator, TextKeys.ForRole(Role.Operator));
    }

    [Fact]
    public void ForPage_returns_a_distinct_key_for_every_page()
    {
        var keys = Enum.GetValues<AppPage>().Select(TextKeys.ForPage).ToList();

        Assert.All(keys, key => Assert.False(string.IsNullOrWhiteSpace(key)));
        Assert.Equal(keys.Count, keys.Distinct(StringComparer.Ordinal).Count());
    }

    [Fact]
    public void ForLanguage_returns_a_key_for_every_language()
    {
        foreach (var language in Enum.GetValues<AppLanguage>())
        {
            Assert.False(string.IsNullOrWhiteSpace(TextKeys.ForLanguage(language)));
        }

        Assert.Equal(TextKeys.LanguageEnglish, TextKeys.ForLanguage(AppLanguage.English));
        Assert.Equal(TextKeys.LanguageRomanian, TextKeys.ForLanguage(AppLanguage.Romanian));
    }

    [Fact]
    public void ForTheme_returns_a_key_for_every_theme()
    {
        foreach (var theme in Enum.GetValues<AppTheme>())
        {
            Assert.False(string.IsNullOrWhiteSpace(TextKeys.ForTheme(theme)));
        }

        Assert.Equal(TextKeys.ThemeLight, TextKeys.ForTheme(AppTheme.Light));
        Assert.Equal(TextKeys.ThemeDark, TextKeys.ForTheme(AppTheme.Dark));
    }

    [Fact]
    public void Mapping_methods_throw_for_undefined_values()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => TextKeys.ForRole((Role)99));
        Assert.Throws<ArgumentOutOfRangeException>(() => TextKeys.ForPage((AppPage)99));
        Assert.Throws<ArgumentOutOfRangeException>(() => TextKeys.ForLanguage((AppLanguage)99));
        Assert.Throws<ArgumentOutOfRangeException>(() => TextKeys.ForTheme((AppTheme)99));
    }

    [Fact]
    public void Every_constant_is_non_empty_and_has_a_distinct_value()
    {
        var values = typeof(TextKeys)
            .GetFields(BindingFlags.Public | BindingFlags.Static | BindingFlags.FlattenHierarchy)
            .Where(f => f is { IsLiteral: true, IsInitOnly: false } && f.FieldType == typeof(string))
            .Select(f => (Name: f.Name, Value: (string)f.GetRawConstantValue()!))
            .ToList();

        Assert.NotEmpty(values);
        Assert.All(values, v => Assert.False(string.IsNullOrWhiteSpace(v.Value), v.Name));

        var duplicates = values
            .GroupBy(v => v.Value, StringComparer.Ordinal)
            .Where(g => g.Count() > 1)
            .Select(g => g.Key + " <- " + string.Join(", ", g.Select(v => v.Name)))
            .ToList();
        Assert.Empty(duplicates);
    }
}
