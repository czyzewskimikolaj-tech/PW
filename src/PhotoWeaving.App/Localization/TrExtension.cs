using Avalonia.Data;
using Avalonia.Markup.Xaml;

namespace PhotoWeaving.App.Localization;

/// <summary>
/// XAML access to <see cref="Localizer"/>: <c>Text="{l:Tr Menu_Language}"</c>; follows language switches. A binding to the
/// indexer of <see cref="Localizer.Instance"/>, which Avalonia observes through a weak <c>Item[]</c> subscription, so views
/// released by templates leave nothing behind in the singleton (R3b-1).
/// </summary>
public sealed class TrExtension(string key) : MarkupExtension
{
    public string Key { get; set; } = key;

    public override object ProvideValue(IServiceProvider serviceProvider) =>
        new ReflectionBinding($"[{Key}]") { Source = Localizer.Instance, Mode = BindingMode.OneWay };
}
