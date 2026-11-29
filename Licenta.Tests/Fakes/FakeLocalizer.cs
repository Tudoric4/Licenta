using System.Globalization;
using Licenta.Core.Ui;

namespace Licenta.Tests.Fakes;

/// <summary>Returns the key as the text, so tests assert on keys instead of translated strings.</summary>
internal sealed class FakeLocalizer : ILocalizer
{
    private EventHandler? _languageChanged;

    public AppLanguage Language { get; set; } = AppLanguage.English;

    public CultureInfo Culture { get; set; } = CultureInfo.GetCultureInfo("en-US");

    /// <summary>How many handlers are subscribed to <see cref="LanguageChanged"/> right now.</summary>
    public int Subscribers => _languageChanged?.GetInvocationList().Length ?? 0;

    /// <summary>Appended to every plain text, so a test can simulate a language switch changing the texts.</summary>
    public string Suffix { get; set; } = string.Empty;

    public string this[string key] => key + Suffix;

    public event EventHandler? LanguageChanged
    {
        add => _languageChanged += value;
        remove => _languageChanged -= value;
    }

    public string Format(string key, params object?[] args) =>
        key + "|" + string.Join("|", args.Select(a => Convert.ToString(a, CultureInfo.InvariantCulture)));

    public void RaiseLanguageChanged() => _languageChanged?.Invoke(this, EventArgs.Empty);
}
