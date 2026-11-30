using System.Globalization;
using System.Windows;
using System.Windows.Data;

namespace Licenta.Views;

[ValueConversion(typeof(bool), typeof(bool))]
public sealed class InverseBooleanConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is not true;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is not true;
}

/// <summary>
/// A number field of a form (see <see cref="Licenta.Core.Ui.NumberText"/>). What cannot be read
/// as a number reaches the view-model as a value no rule accepts (not-a-number, or the smallest
/// integer), so the form shows its own message instead of silently keeping the old value.
/// </summary>
public sealed class NumberTextConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => value switch
    {
        double number => double.IsFinite(number) ? Licenta.Core.Ui.NumberText.Format(number) : string.Empty,
        int number => number == int.MinValue ? string.Empty : Licenta.Core.Ui.NumberText.Format(number),
        _ => string.Empty,
    };

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var text = value as string;
        if (targetType == typeof(int))
        {
            return Licenta.Core.Ui.NumberText.ParseInt(text) ?? int.MinValue;
        }

        return Licenta.Core.Ui.NumberText.ParseDouble(text) ?? double.NaN;
    }
}

/// <summary>Visible when the bound value is false.</summary>
[ValueConversion(typeof(bool), typeof(Visibility))]
public sealed class InverseBooleanToVisibilityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is true ? Visibility.Collapsed : Visibility.Visible;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Binding.DoNothing;
}
