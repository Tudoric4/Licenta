using System.Windows.Markup;

namespace Licenta.Resources;

/// <summary>XAML markup extension: <c>{loc:Loc Some_Key}</c> resolves to the localized string.</summary>
[MarkupExtensionReturnType(typeof(string))]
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
        return Texts.Get(Key);
    }
}
