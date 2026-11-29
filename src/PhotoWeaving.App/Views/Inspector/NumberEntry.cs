using System.Globalization;
using System.IO;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data.Converters;
using Avalonia.Input;
using PhotoWeaving.App.Localization;

namespace PhotoWeaving.App.Views.Inspector;

/// <summary>
/// Makes a <see cref="NumericUpDown"/> read and show its text through <see cref="NumberText"/>: comma and dot are both
/// accepted as the decimal separator, and the value is shown in the interface language (re-shown after a language
/// switch unless the field holds the keyboard focus). Enabled for every numeric field by the theme.
/// </summary>
public static class NumberEntry
{
    public static readonly AttachedProperty<bool> IsEnabledProperty =
        AvaloniaProperty.RegisterAttached<NumericUpDown, bool>("IsEnabled", typeof(NumberEntry));

    static NumberEntry() => IsEnabledProperty.Changed.AddClassHandler<NumericUpDown>(OnIsEnabledChanged);

    public static bool GetIsEnabled(NumericUpDown field) => field.GetValue(IsEnabledProperty);

    public static void SetIsEnabled(NumericUpDown field, bool value) => field.SetValue(IsEnabledProperty, value);

    /// <summary>Text the field shows for its current value.</summary>
    public static string FormatValue(NumericUpDown field) =>
        field.Value is { } v ? NumberText.Format(v, field.FormatString) : "";

    private static void OnIsEnabledChanged(NumericUpDown field, AvaloniaPropertyChangedEventArgs e)
    {
        if (field.TextConverter is FieldConverter old)
        {
            old.Unsubscribe();
            field.AttachedToVisualTree -= old.OnAttached;
            field.DetachedFromVisualTree -= old.OnDetached;
        }
        if (e.NewValue is not true)
        {
            field.ClearValue(NumericUpDown.TextConverterProperty);
            return;
        }
        var converter = new FieldConverter(field);
        field.AttachedToVisualTree += converter.OnAttached;
        field.DetachedFromVisualTree += converter.OnDetached;
        if (TopLevel.GetTopLevel(field) is not null) converter.Subscribe();
        field.TextConverter = converter;
    }

    /// <summary>Text to value (<see cref="Convert"/>) and value to text (<see cref="ConvertBack"/>) for one field.</summary>
    private sealed class FieldConverter(NumericUpDown field) : IValueConverter
    {
        private bool _subscribed;

        public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        {
            var text = value?.ToString();
            if (string.IsNullOrWhiteSpace(text)) return null;
            if (!NumberText.TryParse(text, out var number)) throw new InvalidDataException("Not a number: " + text);
            if (field.ClipValueToMinMax) return Math.Clamp(number, field.Minimum, field.Maximum);
            if (number < field.Minimum || number > field.Maximum)
                throw new ArgumentOutOfRangeException(nameof(value), number, "Outside the field range.");
            return number;
        }

        public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
            value is decimal v ? NumberText.Format(v, field.FormatString) : "";

        public void OnAttached(object? sender, VisualTreeAttachmentEventArgs e) => Subscribe();

        public void OnDetached(object? sender, VisualTreeAttachmentEventArgs e) => Unsubscribe();

        public void Subscribe()
        {
            if (_subscribed) return;
            _subscribed = true;
            Localizer.Instance.CultureChanged += OnCultureChanged;
        }

        public void Unsubscribe()
        {
            if (!_subscribed) return;
            _subscribed = false;
            Localizer.Instance.CultureChanged -= OnCultureChanged;
        }

        private void OnCultureChanged(object? sender, EventArgs e)
        {
            if (!field.IsKeyboardFocusWithin) field.Text = FormatValue(field);
        }
    }
}
