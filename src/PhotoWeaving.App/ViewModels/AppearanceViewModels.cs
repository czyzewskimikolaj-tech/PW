using System.Collections.ObjectModel;
using System.Globalization;
using PhotoWeaving.App.Localization;
using PhotoWeaving.Core.Model;
using PhotoWeaving.Core.Weave;

namespace PhotoWeaving.App.ViewModels;

/// <summary>
/// Project background: what the gaps and the uncovered canvas show, a solid colour or transparency.
/// One value per project; the set panel (gap section) and the canvas panel edit the same one.
/// </summary>
public sealed class BackgroundEditorViewModel(PanelEditor editor) : ObservableObject
{
    private Background Current => editor.Project.Background;

    public bool IsTransparent
    {
        get => Current.IsTransparent;
        set
        {
            if (editor.IsRefreshing || !value || Current.IsTransparent) return;
            editor.Apply(p => ProjectEdits.SetBackground(p, p.Background with { IsTransparent = true }));
        }
    }

    public bool IsColor
    {
        get => !Current.IsTransparent;
        set
        {
            if (editor.IsRefreshing || !value || !Current.IsTransparent) return;
            editor.Apply(p => ProjectEdits.SetBackground(p, p.Background with { IsTransparent = false }));
        }
    }

    /// <summary>Colour as <c>#RRGGBB</c>; kept while the background is transparent.</summary>
    public string ColorHex
    {
        get => Format(Current.Color);
        set
        {
            if (editor.IsRefreshing) return;
            if (!TryParse(value, out var color))
            {
                editor.Reject(Localizer.Instance["Background_Error_Color"]);
                OnPropertyChanged();
                return;
            }
            if (color == Current.Color) return;
            editor.Apply(p => ProjectEdits.SetBackground(p, p.Background with { Color = color }));
        }
    }

    /// <summary>One-line summary for the gap row of a set: the colour as <c>#RRGGBB</c> or "transparency".</summary>
    public string Summary => Current.IsTransparent ? Localizer.Instance["Background_Transparent"] : ColorHex;

    public void Refresh()
    {
        OnPropertyChanged(nameof(Summary));
        OnPropertyChanged(nameof(IsTransparent));
        OnPropertyChanged(nameof(IsColor));
        OnPropertyChanged(nameof(ColorHex));
    }

    public static string Format(ColorRgb8 c) => $"#{c.R:X2}{c.G:X2}{c.B:X2}";

    public static bool TryParse(string? text, out ColorRgb8 color)
    {
        color = default;
        var s = text?.Trim() ?? "";
        if (s.StartsWith('#')) s = s[1..];
        if (s.Length != 6 || !uint.TryParse(s, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var v)) return false;
        color = new ColorRgb8((byte)(v >> 16), (byte)(v >> 8), (byte)v);
        return true;
    }
}

/// <summary>
/// Project shadow: switch, blur, opacity and X/Y offset, one set of values per project. Turning it off keeps
/// the values. Lengths in the panel unit (px, mm, %), opacity in percent. When the shadow limit scales the shadow of a
/// caster down, a warning icon at blur and offset shows <see cref="ClampTip"/>: the casters and the working share.
/// </summary>
public sealed class ShadowEditorViewModel : ObservableObject
{
    private const double LengthSliderMaximum = 0.02;
    private readonly PanelEditor _editor;
    private readonly NumberFieldViewModel[] _fields;

    public ShadowEditorViewModel(PanelEditor editor)
    {
        _editor = editor;
        Blur = new NumberFieldViewModel(editor, "Shadow_Blur", NumberKind.Length, () => Current.Blur.Value,
            v => Edit(s => s with { Blur = new RelLength(v) }), 0, LengthSliderMaximum,
            defaultValue: () => ShadowSettings.Default.Blur.Value);
        Opacity = new NumberFieldViewModel(editor, "Shadow_Opacity", NumberKind.Percent, () => Current.Opacity * 100,
            v => Edit(s => s with { Opacity = v / 100 }), 0, 100, plainDecimals: 0,
            defaultValue: () => ShadowSettings.Default.Opacity * 100);
        OffsetX = new NumberFieldViewModel(editor, "Shadow_OffsetX", NumberKind.Length, () => Current.OffsetX.Value,
            v => Edit(s => s with { OffsetX = new RelLength(v) }), -LengthSliderMaximum, LengthSliderMaximum,
            defaultValue: () => ShadowSettings.Default.OffsetX.Value);
        OffsetY = new NumberFieldViewModel(editor, "Shadow_OffsetY", NumberKind.Length, () => Current.OffsetY.Value,
            v => Edit(s => s with { OffsetY = new RelLength(v) }), -LengthSliderMaximum, LengthSliderMaximum,
            defaultValue: () => ShadowSettings.Default.OffsetY.Value);
        _fields = [Blur, Opacity, OffsetX, OffsetY];
    }

    private ShadowSettings Current => _editor.Project.Shadow;

    public NumberFieldViewModel Blur { get; }
    public NumberFieldViewModel Opacity { get; }
    public NumberFieldViewModel OffsetX { get; }
    public NumberFieldViewModel OffsetY { get; }

    public bool IsEnabled
    {
        get => Current.Enabled;
        set
        {
            if (_editor.IsRefreshing || value == Current.Enabled) return;
            if (!Edit(s => s with { Enabled = value })) OnPropertyChanged();
        }
    }

    /// <summary>Casters limited by the shadow limit while the shadow is on (empty otherwise).</summary>
    public IReadOnlyList<ShadowClamp> Clamps => Current.Enabled ? ShadowLimits.Clamps(_editor.Project) : [];

    public bool HasClamp => Clamps.Count > 0;

    /// <summary>Short warning shown as text under the shadow fields: the limited casters with their working share.</summary>
    public string ClampSummary
    {
        get
        {
            var clamps = Clamps;
            if (clamps.Count == 0) return "";
            var items = clamps.Select(c => string.Format(CultureInfo.CurrentCulture, Localizer.Instance["Shadow_ClampSummaryItem"],
                _editor.SetTitle(c.Set), Math.Floor(c.Factor * 100)));
            return string.Format(CultureInfo.CurrentCulture, Localizer.Instance["Shadow_ClampSummary"],
                string.Join(", ", items));
        }
    }

    /// <summary>
    /// Tooltip of the warning icon at blur and offset: header, one line per limited caster with its title and the working
    /// percentage of blur and offset (rounded down), then the rule. Empty without a clamp.
    /// </summary>
    public string ClampTip
    {
        get
        {
            var clamps = Clamps;
            if (clamps.Count == 0) return "";
            var lines = clamps.Select(c => string.Format(CultureInfo.CurrentCulture, Localizer.Instance["Shadow_ClampItem"],
                _editor.SetTitle(c.Set), Math.Floor(c.Factor * 100)));
            return string.Join(Environment.NewLine,
                [Localizer.Instance["Shadow_ClampHeader"], .. lines, "", Localizer.Instance["Shadow_ClampHint"]]);
        }
    }

    public void Refresh()
    {
        OnPropertyChanged(nameof(IsEnabled));
        foreach (var f in _fields) f.Refresh();
        RaiseClamp();
    }

    public void RefreshTexts()
    {
        foreach (var f in _fields) f.RefreshAll();
        RaiseClamp();
    }

    private void RaiseClamp()
    {
        OnPropertyChanged(nameof(Clamps));
        OnPropertyChanged(nameof(HasClamp));
        OnPropertyChanged(nameof(ClampTip));
        OnPropertyChanged(nameof(ClampSummary));
    }

    private bool Edit(Func<ShadowSettings, ShadowSettings> change)
    {
        var current = Current;
        var next = change(current);
        if (next == current) return true;
        if (!next.Blur.IsFinite || next.Blur.Value < 0)
        {
            _editor.Reject(Localizer.Instance["Shadow_Error_Blur"]);
            return false;
        }
        if (!double.IsFinite(next.Opacity) || next.Opacity is < 0 or > 1)
        {
            _editor.Reject(Localizer.Instance["Shadow_Error_Opacity"]);
            return false;
        }
        if (!next.IsValid)
        {
            _editor.Reject(Localizer.Instance["Panel_Error_Rejected"]);
            return false;
        }
        return _editor.Apply(p => ProjectEdits.SetShadow(p, next));
    }
}

/// <summary>Weave pattern of one pair of sets, shown in the panel of one of them.</summary>
public sealed class PairPatternViewModel : ObservableObject
{
    private readonly PanelEditor _editor;

    public PairPatternViewModel(PanelEditor editor, StripSetId self, StripSetId other)
    {
        _editor = editor;
        Other = other;
        Pair = new SetPair(self, other);
        Options = new ObservableCollection<ChoiceItem>(Enum.GetValues<WeavePattern>()
            .Select(w => new ChoiceItem(w, () => PatternLabel(w))));
    }

    public SetPair Pair { get; }
    public StripSetId Other { get; }
    public string Label => _editor.SetTitle(Other);
    public ObservableCollection<ChoiceItem> Options { get; }

    public ChoiceItem? SelectedOption
    {
        get
        {
            var pattern = WeavePatterns.PatternOf(_editor.Project, Pair);
            return Options.First(o => (WeavePattern)o.Value == pattern);
        }
        set
        {
            if (_editor.IsRefreshing || value is null) return;
            var pattern = (WeavePattern)value.Value;
            if (pattern == WeavePatterns.PatternOf(_editor.Project, Pair)) return;
            if (!_editor.Apply(p => ProjectEdits.SetPairPattern(p, Pair, pattern))) OnPropertyChanged();
        }
    }

    public void Refresh()
    {
        OnPropertyChanged(nameof(Label));
        OnPropertyChanged(nameof(SelectedOption));
    }

    public void RefreshTexts()
    {
        foreach (var o in Options) o.Refresh();
        Refresh();
    }

    public static string PatternLabel(WeavePattern pattern) => Localizer.Instance[pattern switch
    {
        WeavePattern.Plain1x1 => "Pattern_Plain1x1",
        WeavePattern.Twill2x1 => "Pattern_Twill2x1",
        WeavePattern.Twill2x2 => "Pattern_Twill2x2",
        WeavePattern.Basket2x2 => "Pattern_Basket2x2",
        _ => "Pattern_Satin5",
    }];

    /// <summary>Pattern rows of <paramref name="self"/>: every other regular set in list order, then the Bézier strips when there are any.</summary>
    public static void SyncPairs(PanelEditor editor, StripSetId self, ObservableCollection<PairPatternViewModel> pairs)
    {
        var p = editor.Project;
        var others = p.StripSets.Select(s => s.Id).Where(id => id != self).ToList();
        if (!self.IsBezierStrips && p.BezierStrips.Count > 0) others.Add(StripSetId.BezierStrips);
        if (pairs.Select(x => x.Other).SequenceEqual(others))
        {
            foreach (var pair in pairs) pair.Refresh();
            return;
        }
        pairs.Clear();
        foreach (var other in others) pairs.Add(new PairPatternViewModel(editor, self, other));
    }
}
