using System.ComponentModel;
using System.Globalization;
using System.Resources;
using System.Windows.Data;

namespace Licenta.Resources;

/// <summary>
/// Access to localized UI strings. Backed by an explicit <see cref="ResourceManager"/> over
/// <c>Resources/Strings.resx</c> (English, neutral) and <c>Strings.ro.resx</c> (Romanian).
/// </summary>
/// <remarks>
/// The language is kept here, not in <see cref="CultureInfo.CurrentUICulture"/>: that property
/// is an AsyncLocal, so a value set from an async method or from a dispatcher callback is lost
/// when the callback returns. A plain static field has no such trap and lets the language be
/// changed at any time.
/// </remarks>
public static class Texts
{
    // Manifest resource name: <RootNamespace>.<folder>.<file name without .resx>.
    private const string BaseName = "Licenta.Resources.Strings";

    private static readonly ResourceManager Manager = new(BaseName, typeof(Texts).Assembly);

    private static CultureInfo _culture = CultureInfo.GetCultureInfo("en-US");

    /// <summary>Raised after <see cref="SetCulture"/> changed the language, on the calling (UI) thread.</summary>
    public static event EventHandler? CultureChanged;

    /// <summary>The culture of the interface language; also used to format the values put into texts.</summary>
    public static CultureInfo Culture => Volatile.Read(ref _culture);

    public static void SetCulture(CultureInfo culture)
    {
        ArgumentNullException.ThrowIfNull(culture);
        if (Equals(Interlocked.Exchange(ref _culture, culture), culture))
        {
            return;
        }

        // Best effort for code that reads the ambient culture (framework messages); nothing in
        // this application depends on it.
        CultureInfo.DefaultThreadCurrentUICulture = culture;
        CultureInfo.CurrentUICulture = culture;

        CultureChanged?.Invoke(null, EventArgs.Empty);
    }

    /// <summary>Returns the string for <paramref name="key"/>, or a visible "[key]" marker when it is missing.</summary>
    public static string Get(string key)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        return Manager.GetString(key, Culture) ?? "[" + key + "]";
    }

    /// <summary>Returns the string for <paramref name="key"/> formatted with <paramref name="args"/>.</summary>
    public static string Format(string key, params object?[] args)
    {
        return string.Format(Culture, Get(key), args);
    }
}

/// <summary>
/// Binding source behind <c>{loc:Loc Key}</c>: an indexer over <see cref="Texts"/> that tells
/// every binding to re-read its text when the language changes.
/// </summary>
public sealed class LocalizationSource : INotifyPropertyChanged
{
    private static readonly PropertyChangedEventArgs IndexerChanged = new(Binding.IndexerName);

    private LocalizationSource()
    {
        Texts.CultureChanged += (_, _) => PropertyChanged?.Invoke(this, IndexerChanged);
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public static LocalizationSource Instance { get; } = new();

    public string this[string key] => Texts.Get(key);
}
