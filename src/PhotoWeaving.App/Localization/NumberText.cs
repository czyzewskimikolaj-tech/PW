using System.Globalization;
using System.Text;

namespace PhotoWeaving.App.Localization;

/// <summary>
/// Text of numeric entry fields. Comma and dot are both read as the decimal separator in every interface language;
/// white space (including the no-break spaces of Polish digit grouping) is ignored. Text with more than one separator
/// ("1.000,5", "1,000,000") is ambiguous and rejected. Values are shown with the separator of the interface language.
/// </summary>
public static class NumberText
{
    private const NumberStyles Style = NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint;

    /// <summary>Parses typed text; false for empty, ambiguous or malformed text.</summary>
    public static bool TryParse(string? text, out decimal value)
    {
        value = 0;
        if (string.IsNullOrWhiteSpace(text)) return false;
        var normalized = new StringBuilder(text.Length);
        var separators = 0;
        foreach (var c in text)
        {
            if (char.IsWhiteSpace(c)) continue;
            if (c is ',' or '.')
            {
                separators++;
                normalized.Append('.');
            }
            else normalized.Append(c == '−' ? '-' : c);
        }
        return separators <= 1 && normalized.Length > 0
               && decimal.TryParse(normalized.ToString(), Style, CultureInfo.InvariantCulture, out value);
    }

    /// <summary>Formats <paramref name="value"/> with <paramref name="format"/> in the interface language.</summary>
    public static string Format(decimal value, string? format) => Format(value, format, Localizer.Instance.Culture);

    public static string Format(decimal value, string? format, CultureInfo culture) =>
        value.ToString(string.IsNullOrEmpty(format) ? null : format, culture);
}
