using System.Windows.Data;
using System.Windows.Markup;

namespace Licenta.Resources;

/// <summary>
/// XAML markup extension: <c>{loc:Loc Some_Key}</c> shows the localized string and keeps it up
/// to date when the language is changed in Settings, without reopening the window.
/// </summary>
[MarkupExtensionReturnType(typeof(object))]
public sealed class LocExtension : MarkupExtension
{
    public LocExtension(string key)
    {
        Key = key;
    }

    [ConstructorArgument("key")]
    public string Key { get; }

    public override object ProvideValue(IServiceProvider serviceProvider)
    {
        return CreateBinding(Key).ProvideValue(serviceProvider);
    }

    /// <summary>The same binding, for elements created in code.</summary>
    public static Binding CreateBinding(string key)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        return new Binding("[" + key + "]")
        {
            Source = LocalizationSource.Instance,
            Mode = BindingMode.OneWay,
        };
    }
}
