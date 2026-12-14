using Microsoft.Extensions.Options;

namespace Licenta.Core.Ui;

/// <summary>Bound from the "Ui" section of appsettings.json: the installation defaults.</summary>
public sealed class UiOptions
{
    public const string SectionName = "Ui";

    /// <summary>Language of the login screen and of users who have not chosen one: "en" or "ro".</summary>
    public string Language { get; set; } = PreferenceNames.English;

    /// <summary>Theme of the login screen and of users who have not chosen one: "Light" or "Dark".</summary>
    public string Theme { get; set; } = PreferenceNames.Light;

    /// <summary>
    /// False (the default): a second copy of the application on this computer refuses to start,
    /// because each copy would run its own ML server on the same graphics card. True only to try,
    /// on one machine, how several computers share one database.
    /// </summary>
    public bool AllowMultipleInstances { get; set; }

    /// <summary>The defaults as preferences. Valid only after <see cref="UiOptionsValidator"/> accepted the options.</summary>
    public UserPreferences ToPreferences() =>
        PreferenceNames.TryParseLanguage(Language, out var language) && PreferenceNames.TryParseTheme(Theme, out var theme)
            ? new UserPreferences(language, theme)
            : throw new InvalidOperationException("The Ui options are not valid.");
}

/// <summary>Rejects unknown values instead of silently falling back, so a typo in the configuration is noticed.</summary>
public sealed class UiOptionsValidator : IValidateOptions<UiOptions>
{
    public ValidateOptionsResult Validate(string? name, UiOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        var failures = new List<string>(2);
        if (!PreferenceNames.TryParseLanguage(options.Language, out _))
        {
            failures.Add($"Ui:Language must be \"{PreferenceNames.English}\" or \"{PreferenceNames.Romanian}\".");
        }

        if (!PreferenceNames.TryParseTheme(options.Theme, out _))
        {
            failures.Add($"Ui:Theme must be \"{PreferenceNames.Light}\" or \"{PreferenceNames.Dark}\".");
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}
