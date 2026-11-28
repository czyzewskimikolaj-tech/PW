using PhotoWeaving.App.Localization;
using PhotoWeaving.Core.Model;

namespace PhotoWeaving.App.ViewModels;

/// <summary>How a model number is shown: a relative length in <see cref="PanelEditor.LengthUnit"/>, degrees, percent or a plain number.</summary>
public enum NumberKind
{
    Length,
    Angle,
    Plain,
    Percent,
}

/// <summary>
/// One numeric parameter of a panel: a field in display units and an optional slider in model units (unit changes
/// never move the slider, so its range coercion cannot write back). Reads and writes the project through delegates;
/// a rejected write leaves the project and the shown value unchanged.
/// </summary>
public sealed class NumberFieldViewModel : ObservableObject
{
    private readonly PanelEditor _editor;
    private readonly string _labelKey;
    private readonly Func<double> _read;
    private readonly Func<double, bool> _write;
    private readonly int _plainDecimals;

    /// <param name="read">Current model value (relative length value, degrees or plain number).</param>
    /// <param name="write">Applies a model value; false when rejected (the editor shows why).</param>
    public NumberFieldViewModel(PanelEditor editor, string labelKey, NumberKind kind, Func<double> read, Func<double, bool> write,
        double sliderMinimum, double sliderMaximum, int plainDecimals = 2, bool hasSlider = true)
    {
        _editor = editor;
        _labelKey = labelKey;
        Kind = kind;
        _read = read;
        _write = write;
        _plainDecimals = plainDecimals;
        SliderMinimum = sliderMinimum;
        SliderMaximum = sliderMaximum;
        HasSlider = hasSlider;
    }

    public NumberKind Kind { get; }
    public string Label => Localizer.Instance[_labelKey];
    public bool HasSlider { get; }
    public double SliderMinimum { get; }
    public double SliderMaximum { get; }

    public string Unit => Kind switch
    {
        NumberKind.Length => _editor.LengthUnitSymbol,
        NumberKind.Angle => Localizer.Instance["Unit_Degree"],
        NumberKind.Percent => Localizer.Instance["Unit_Percent"],
        _ => "",
    };

    public int Decimals => Kind == NumberKind.Length ? PanelEditor.Decimals(_editor.LengthUnit) : _plainDecimals;

    public string FormatString => Decimals == 0 ? "0" : "0." + new string('#', Decimals);

    public decimal Increment => Kind switch
    {
        NumberKind.Length => _editor.LengthUnit switch
        {
            LengthUnit.Pixel => 1m,
            LengthUnit.Millimeter => 0.5m,
            _ => 0.1m,
        },
        NumberKind.Angle or NumberKind.Percent => 1m,
        _ => _plainDecimals == 0 ? 1m : 0.1m,
    };

    /// <summary>Model value; setting it applies the edit.</summary>
    public double Value
    {
        get => _read();
        set
        {
            if (!double.IsFinite(value) || value.Equals(_read())) return;
            if (!_write(value)) Refresh();
        }
    }

    /// <summary>Value in display units, rounded to <see cref="Decimals"/>; the number field binds here.</summary>
    public decimal? FieldValue
    {
        get => ToDecimal(ToDisplay(_read()));
        set
        {
            if (_editor.IsRefreshing) return;
            if (value is not { } v)
            {
                Refresh();
                return;
            }
            if (v == FieldValue) return;
            Value = FromDisplay((double)v);
        }
    }

    /// <summary>Model value clamped to the slider range; pushes equal to the clamped value are ignored.</summary>
    public double SliderValue
    {
        get => Math.Clamp(_read(), SliderMinimum, SliderMaximum);
        set
        {
            if (_editor.IsRefreshing || !double.IsFinite(value)) return;
            if (Math.Abs(value - SliderValue) <= (SliderMaximum - SliderMinimum) * 1e-9) return;
            Value = value;
        }
    }

    public void BeginDrag() => _editor.BeginDrag();

    public void EndDrag() => _editor.EndDrag();

    public void Refresh()
    {
        OnPropertyChanged(nameof(Value));
        OnPropertyChanged(nameof(FieldValue));
        OnPropertyChanged(nameof(SliderValue));
    }

    /// <summary>After a unit or language change.</summary>
    public void RefreshAll()
    {
        OnPropertyChanged(nameof(Label));
        OnPropertyChanged(nameof(Unit));
        OnPropertyChanged(nameof(Decimals));
        OnPropertyChanged(nameof(FormatString));
        OnPropertyChanged(nameof(Increment));
        Refresh();
    }

    private double ToDisplay(double model) => Kind == NumberKind.Length ? _editor.ToDisplay(new RelLength(model)) : model;

    private double FromDisplay(double display) => Kind == NumberKind.Length ? _editor.FromDisplay(display).Value : display;

    private decimal? ToDecimal(double value)
    {
        if (!double.IsFinite(value) || Math.Abs(value) > 1e15) return null;
        return Math.Round((decimal)value, Decimals, MidpointRounding.AwayFromZero);
    }
}

/// <summary>Item of a choice list (combo box) with a localised label.</summary>
public sealed class ChoiceItem(object value, Func<string> label) : ObservableObject
{
    public object Value { get; } = value;
    public string Label => label();
    public void Refresh() => OnPropertyChanged(nameof(Label));
    public override string ToString() => Label;
}
