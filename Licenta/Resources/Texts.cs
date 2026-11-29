using System.Globalization;
using System.Resources;

namespace Licenta.Resources;

/// <summary>
/// Access to localized UI strings. Backed by an explicit <see cref="ResourceManager"/> over
/// <c>Resources/Strings.resx</c> (English, neutral) and <c>Strings.ro.resx</c> (Romanian).
/// The culture is taken from <see cref="CultureInfo.CurrentUICulture"/>.
/// </summary>
public static class Texts
{
    // Manifest resource name: <RootNamespace>.<folder>.<file name without .resx>.
    private const string BaseName = "Licenta.Resources.Strings";

    private static readonly ResourceManager Manager = new(BaseName, typeof(Texts).Assembly);

    /// <summary>Returns the string for <paramref name="key"/>, or a visible "[key]" marker when it is missing.</summary>
    public static string Get(string key)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        return Manager.GetString(key, CultureInfo.CurrentUICulture) ?? "[" + key + "]";
    }

    /// <summary>Returns the string for <paramref name="key"/> formatted with <paramref name="args"/>.</summary>
    public static string Format(string key, params object?[] args)
    {
        return string.Format(CultureInfo.CurrentCulture, Get(key), args);
    }
}
