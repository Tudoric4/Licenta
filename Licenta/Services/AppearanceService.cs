using Licenta.Core.Ui;
using Microsoft.Extensions.Options;
using Wpf.Ui.Appearance;
using Wpf.Ui.Controls;

namespace Licenta.Services;

/// <summary>Applies language and theme to the whole application. UI thread only.</summary>
public sealed class AppearanceService : IAppearanceService
{
    private readonly Localizer _localizer;
    private bool _applied;

    /// <exception cref="OptionsValidationException">The "Ui" section of the configuration is invalid.</exception>
    public AppearanceService(Localizer localizer, IOptions<UiOptions> options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _localizer = localizer ?? throw new ArgumentNullException(nameof(localizer));

        // Reading Value runs UiOptionsValidator.
        Defaults = options.Value.ToPreferences();
        Current = Defaults;
    }

    public UserPreferences Current { get; private set; }

    public UserPreferences Defaults { get; }

    public void Apply(UserPreferences preferences)
    {
        ArgumentNullException.ThrowIfNull(preferences);
        if (_applied && preferences == Current)
        {
            return;
        }

        var themeChanged = !_applied || preferences.Theme != Current.Theme;
        Current = preferences;
        _applied = true;

        // Theme first: the language change makes every view-model refresh its texts.
        if (themeChanged)
        {
            ApplicationThemeManager.Apply(
                preferences.Theme == AppTheme.Dark ? ApplicationTheme.Dark : ApplicationTheme.Light,
                WindowBackdropType.Mica,
                updateAccent: true);
        }

        _localizer.SetLanguage(preferences.Language);
    }
}
