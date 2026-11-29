using System.Globalization;
using Licenta.Core.Ui;
using Licenta.Resources;

namespace Licenta.Services;

/// <summary><see cref="ILocalizer"/> over the resource files, for the view-models in Licenta.Core.</summary>
public sealed class Localizer : ILocalizer, IDisposable
{
    public Localizer()
    {
        Texts.CultureChanged += OnCultureChanged;
    }

    public event EventHandler? LanguageChanged;

    public AppLanguage Language { get; private set; } = AppLanguage.English;

    public CultureInfo Culture => Texts.Culture;

    public string this[string key] => Texts.Get(key);

    public string Format(string key, params object?[] args) => Texts.Format(key, args);

    /// <summary>Switches the language of every text on screen. UI thread only.</summary>
    public void SetLanguage(AppLanguage language)
    {
        Language = language;
        Texts.SetCulture(PreferenceNames.ToCulture(language));
    }

    public void Dispose() => Texts.CultureChanged -= OnCultureChanged;

    private void OnCultureChanged(object? sender, EventArgs e) => LanguageChanged?.Invoke(this, EventArgs.Empty);
}
