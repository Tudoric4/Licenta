using System.Globalization;

namespace Licenta.Core.Ui;

/// <summary>
/// Numbers typed into a form. A decimal comma and a decimal point mean the same, whatever the
/// language of the interface or of Windows: "99,5" and "99.5" are both ninety-nine and a half.
/// Thousands separators are not accepted, so nothing typed can be read as a different number.
/// </summary>
public static class NumberText
{
    private const int MaxLength = 32;

    /// <summary>The number in <paramref name="text"/>, or null when it is not a finite number.</summary>
    public static double? ParseDouble(string? text)
    {
        if (Normalize(text) is not { } normalized)
        {
            return null;
        }

        return double.TryParse(normalized, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var value)
            && double.IsFinite(value)
            ? value
            : null;
    }

    /// <summary>The whole number in <paramref name="text"/>, or null when it is not one.</summary>
    public static int? ParseInt(string? text)
    {
        if (Normalize(text) is not { } normalized)
        {
            return null;
        }

        return int.TryParse(normalized, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var value) ? value : null;
    }

    /// <summary>The number as it is shown in a form field: a decimal point, no grouping.</summary>
    public static string Format(double value) => value.ToString("0.####", CultureInfo.InvariantCulture);

    public static string Format(int value) => value.ToString(CultureInfo.InvariantCulture);

    /// <summary>Trimmed, with a decimal comma turned into a point; null when anything but digits, one sign and one separator is present.</summary>
    private static string? Normalize(string? text)
    {
        if (text is null)
        {
            return null;
        }

        var trimmed = text.AsSpan().Trim();
        if (trimmed.Length is 0 or > MaxLength)
        {
            return null;
        }

        Span<char> buffer = stackalloc char[trimmed.Length];
        var separators = 0;
        for (var i = 0; i < trimmed.Length; i++)
        {
            var c = trimmed[i];
            if (c is ',' or '.')
            {
                separators++;
                buffer[i] = '.';
            }
            else if (c is (>= '0' and <= '9') || (i == 0 && c is '-' or '+'))
            {
                buffer[i] = c;
            }
            else
            {
                return null;
            }
        }

        return separators <= 1 ? new string(buffer) : null;
    }
}
