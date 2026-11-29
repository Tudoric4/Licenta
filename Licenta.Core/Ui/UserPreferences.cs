namespace Licenta.Core.Ui;

/// <summary>Interface languages. English is the default; Romanian can be chosen in Settings.</summary>
public enum AppLanguage
{
    English,
    Romanian,
}

public enum AppTheme
{
    Light,
    Dark,
}

/// <summary>What a user chose in Settings. Stored per user in the database.</summary>
public sealed record UserPreferences(AppLanguage Language, AppTheme Theme);
