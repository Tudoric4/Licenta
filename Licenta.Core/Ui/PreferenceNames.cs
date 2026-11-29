using System.Globalization;

namespace Licenta.Core.Ui;

/// <summary>
/// Maps <see cref="AppLanguage"/> and <see cref="AppTheme"/> to the values stored in
/// <c>dbo.UserPreferences</c> and written in appsettings.json, explicitly rather than via enum names.
/// </summary>
public static class PreferenceNames
{
    public const string English = "en";
    public const string Romanian = "ro";
    public const string Light = "Light";
    public const string Dark = "Dark";

    public static string ToCode(AppLanguage language) => language switch
    {
        AppLanguage.English => English,
        AppLanguage.Romanian => Romanian,
        _ => throw new ArgumentOutOfRangeException(nameof(language), language, "Unknown language."),
    };

    public static string ToName(AppTheme theme) => theme switch
    {
        AppTheme.Light => Light,
        AppTheme.Dark => Dark,
        _ => throw new ArgumentOutOfRangeException(nameof(theme), theme, "Unknown theme."),
    };

    /// <summary>Exact match only: the stored values are compared with a binary collation.</summary>
    public static bool TryParseLanguage(string? code, out AppLanguage language)
    {
        switch (code)
        {
            case English:
                language = AppLanguage.English;
                return true;
            case Romanian:
                language = AppLanguage.Romanian;
                return true;
            default:
                language = default;
                return false;
        }
    }

    /// <summary>Exact match only: the stored values are compared with a binary collation.</summary>
    public static bool TryParseTheme(string? name, out AppTheme theme)
    {
        switch (name)
        {
            case Light:
                theme = AppTheme.Light;
                return true;
            case Dark:
                theme = AppTheme.Dark;
                return true;
            default:
                theme = default;
                return false;
        }
    }

    /// <summary>The culture used for texts and for formatting dates and numbers in that language.</summary>
    public static CultureInfo ToCulture(AppLanguage language) => CultureInfo.GetCultureInfo(language switch
    {
        AppLanguage.English => "en-US",
        AppLanguage.Romanian => "ro-RO",
        _ => throw new ArgumentOutOfRangeException(nameof(language), language, "Unknown language."),
    });
}
