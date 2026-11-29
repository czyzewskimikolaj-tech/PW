using System.Globalization;
using Avalonia.Data.Converters;
using PhotoWeaving.App.Localization;
using PhotoWeaving.App.ViewModels;
using PhotoWeaving.Core.Model;
using PhotoWeaving.Imaging.Export;

namespace PhotoWeaving.App.Views.Export;

/// <summary>
/// Display text of an export format, a colour profile or a cache limit unit, from the resources. As a multi-value
/// converter the first value is the item and the others only trigger a refresh (bind <see cref="Localizer.Culture"/>
/// there so the text follows language switches).
/// </summary>
public sealed class ExportTextConverter : IValueConverter, IMultiValueConverter
{
    public static ExportTextConverter Instance { get; } = new();

    public object? Convert(IList<object?> values, Type targetType, object? parameter, CultureInfo culture) =>
        values.Count > 0 ? Text(values[0]) : null;

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => Text(value);

    private static string? Text(object? value) => value switch
    {
        ExportFormat format => ExportTexts.Format(format),
        WorkingColorSpace profile => ExportTexts.Profile(profile),
        CacheLimitUnit unit => CacheSettingsViewModel.UnitText(unit),
        _ => value?.ToString(),
    };

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
