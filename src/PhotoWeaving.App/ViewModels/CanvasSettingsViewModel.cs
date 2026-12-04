using System.Collections.ObjectModel;
using System.Globalization;
using PhotoWeaving.App.Localization;
using PhotoWeaving.Core.Geometry;
using PhotoWeaving.Core.Model;

namespace PhotoWeaving.App.ViewModels;

/// <summary>Unit of canvas size entry (pixels, or cm/mm with DPI).</summary>
public enum CanvasUnit
{
    Pixel,
    Millimeter,
    Centimeter,
}

/// <summary>
/// Right panel without a selection: canvas size in px or mm/cm with DPI, size of a chosen base source,
/// rejection of sizes over 150 Mpx or 30 000 px with an explanation, warning about sources upscaled above 100 %, and
/// the project background. Pixel size stays when only the DPI changes.
/// </summary>
public sealed class CanvasSettingsViewModel : ObservableObject
{
    private readonly PanelEditor _editor;
    private CanvasUnit _unit = CanvasUnit.Pixel;
    private ChoiceItem? _baseSource;

    public CanvasSettingsViewModel(PanelEditor editor, BackgroundEditorViewModel background)
    {
        _editor = editor;
        Background = background;
        Shadow = new ShadowEditorViewModel(editor);
        Units = new ObservableCollection<ChoiceItem>(Enum.GetValues<CanvasUnit>().Select(u => new ChoiceItem(u, () => UnitLabel(u))));
        UseSourceSizeCommand = new RelayCommand(UseSourceSize, () => _baseSource is not null);
        Refresh();
    }

    public BackgroundEditorViewModel Background { get; }
    public ShadowEditorViewModel Shadow { get; }
    private Canvas Canvas => _editor.Project.Canvas;

    public ObservableCollection<ChoiceItem> Units { get; }

    public CanvasUnit Unit
    {
        get => _unit;
        set
        {
            if (!SetField(ref _unit, value)) return;
            _editor.Refreshing(() =>
            {
                OnPropertyChanged(nameof(SelectedUnit));
                RaiseSize();
            });
        }
    }

    public ChoiceItem? SelectedUnit
    {
        get => Units.First(u => (CanvasUnit)u.Value == _unit);
        set
        {
            if (_editor.IsRefreshing || value is null) return;
            Unit = (CanvasUnit)value.Value;
        }
    }

    public string UnitSymbol => _unit switch
    {
        CanvasUnit.Pixel => Localizer.Instance["Unit_Px"],
        CanvasUnit.Millimeter => Localizer.Instance["Unit_Mm"],
        _ => Localizer.Instance["Unit_Cm"],
    };

    public int Decimals => _unit switch
    {
        CanvasUnit.Pixel => 0,
        CanvasUnit.Millimeter => 1,
        _ => 2,
    };

    public string FormatString => Decimals == 0 ? "0" : "0." + new string('#', Decimals);

    public decimal Increment => _unit switch
    {
        CanvasUnit.Pixel => 100m,
        CanvasUnit.Millimeter => 10m,
        _ => 1m,
    };

    public decimal? WidthValue
    {
        get => Round(ToUnit(Canvas.WidthPx));
        set => SetSize(value, isWidth: true);
    }

    public decimal? HeightValue
    {
        get => Round(ToUnit(Canvas.HeightPx));
        set => SetSize(value, isWidth: false);
    }

    public decimal? DpiValue
    {
        get => Math.Round((decimal)Canvas.Dpi, 1, MidpointRounding.AwayFromZero);
        set
        {
            if (_editor.IsRefreshing) return;
            if (value is not { } v || v == DpiValue)
            {
                RaiseSize();
                return;
            }
            var request = Canvas.WithDpi((double)v);
            if (!request.IsValid)
            {
                _editor.Reject(Explain(request));
                RaiseSize();
                return;
            }
            Apply(request.Canvas!);
        }
    }

    /// <summary>"6000 × 4000 px · 24.0 Mpx".</summary>
    public string Summary => string.Format(CultureInfo.CurrentCulture, Localizer.Instance["Canvas_Summary"],
        Canvas.WidthPx, Canvas.HeightPx, Canvas.PixelCount / 1e6);

    public string LimitsText => string.Format(CultureInfo.CurrentCulture, Localizer.Instance["Canvas_Limits"],
        CanvasLimits.MaxPixels / 1_000_000, CanvasLimits.MaxSidePx);

    /// <summary>Project sources whose pixel size can become the canvas size (default from the base source).</summary>
    public ObservableCollection<ChoiceItem> SourceOptions { get; } = [];

    public ChoiceItem? BaseSource
    {
        get => _baseSource;
        set
        {
            if (SetField(ref _baseSource, value)) UseSourceSizeCommand.Refresh();
        }
    }

    public bool HasSources => SourceOptions.Count > 0;

    public RelayCommand UseSourceSizeCommand { get; }

    /// <summary>One line per source shown above 100 %; empty when none.</summary>
    public string UpscaleWarning
    {
        get
        {
            var p = _editor.Project;
            var lines = Framing.UpscaledSources(p).Select(x => string.Format(CultureInfo.CurrentCulture,
                Localizer.Instance["Canvas_UpscaleWarning"], _editor.SourceName(x.Id), x.Magnification * 100));
            return string.Join(Environment.NewLine, lines);
        }
    }

    public bool HasUpscaleWarning => Framing.UpscaledSources(_editor.Project).Count > 0;

    public void Refresh()
    {
        _editor.Refreshing(() =>
        {
            var ids = _editor.Project.Sources.Select(s => s.Id).ToList();
            if (!SourceOptions.Select(o => (SourceId)o.Value).SequenceEqual(ids))
            {
                var keep = _baseSource is null ? (SourceId?)null : (SourceId)_baseSource.Value;
                SourceOptions.Clear();
                foreach (var id in ids) SourceOptions.Add(new ChoiceItem(id, () => _editor.SourceName(id)));
                BaseSource = SourceOptions.FirstOrDefault(o => (SourceId)o.Value == keep) ?? SourceOptions.FirstOrDefault();
            }
            foreach (var o in SourceOptions) o.Refresh();
            OnPropertyChanged(nameof(HasSources));
            RaiseSize();
            Background.Refresh();
            Shadow.Refresh();
        });
    }

    public void RefreshTexts()
    {
        foreach (var u in Units) u.Refresh();
        OnPropertyChanged(nameof(LimitsText));
        _editor.Refreshing(Shadow.RefreshTexts);
        Refresh();
    }

    /// <summary>Text explaining why a canvas request was rejected, from the resources.</summary>
    public static string Explain(CanvasRequestResult r)
    {
        var l = Localizer.Instance;
        var c = CultureInfo.CurrentCulture;
        var reasons = new List<string>();
        if (r.Errors.HasFlag(CanvasErrors.InvalidDpi)) reasons.Add(l["Canvas_Error_Dpi"]);
        if (r.Errors.HasFlag(CanvasErrors.NonPositiveSize)) reasons.Add(l["Canvas_Error_NonPositive"]);
        if (r.Errors.HasFlag(CanvasErrors.SideTooLong)) reasons.Add(string.Format(c, l["Canvas_Error_SideTooLong"], r.MaxSidePx));
        if (r.Errors.HasFlag(CanvasErrors.TooManyPixels))
            reasons.Add(string.Format(c, l["Canvas_Error_TooManyPixels"], r.MaxPixels / 1_000_000, r.RequestedPixels / 1e6));
        var size = double.IsFinite(r.RequestedWidthPx) && double.IsFinite(r.RequestedHeightPx)
            ? string.Format(c, l["Canvas_Error_Size"], r.RequestedWidthPx, r.RequestedHeightPx)
            : l["Canvas_Error_SizeUnknown"];
        return string.Format(c, l["Canvas_Error_Rejected"], size, string.Join(" ", reasons));
    }

    private void SetSize(decimal? value, bool isWidth)
    {
        if (_editor.IsRefreshing) return;
        var current = isWidth ? WidthValue : HeightValue;
        if (value is not { } v || v == current)
        {
            RaiseSize();
            return;
        }
        var px = Math.Round(FromUnit((double)v), MidpointRounding.AwayFromZero);
        // Values beyond any limit still reach the check (and its explanation), without overflowing long.
        var clamped = (long)Math.Clamp(px, -1e12, 1e12);
        var request = isWidth
            ? Canvas.TryCreate(clamped, Canvas.HeightPx, Canvas.Dpi)
            : Canvas.TryCreate(Canvas.WidthPx, clamped, Canvas.Dpi);
        if (!request.IsValid)
        {
            _editor.Reject(Explain(request));
            RaiseSize();
            return;
        }
        Apply(request.Canvas!);
    }

    private void UseSourceSize()
    {
        if (_baseSource is null) return;
        var source = _editor.Project.Sources.FirstOrDefault(s => s.Id == (SourceId)_baseSource.Value);
        if (source is null) return;
        var request = Canvas.TryCreateFromSource(source, Canvas.Dpi);
        if (!request.IsValid)
        {
            _editor.Reject(Explain(request));
            return;
        }
        Apply(request.Canvas!);
    }

    private void Apply(Canvas next)
    {
        if (TryApply(next) is { } error)
        {
            _editor.Reject(error);
            RaiseSize();
        }
    }

    /// <summary>
    /// Sets the canvas to <paramref name="widthPx"/> × <paramref name="heightPx"/> at the current DPI as one undo step, with
    /// the checks and messages of this panel. Returns the explanation of a rejection, or null when applied or unchanged.
    /// </summary>
    public string? TrySetPixelSize(long widthPx, long heightPx)
    {
        var request = Canvas.TryCreate(widthPx, heightPx, Canvas.Dpi);
        return request.IsValid ? TryApply(request.Canvas!) : Explain(request);
    }

    private string? TryApply(Canvas next)
    {
        var p = _editor.Project;
        if (next == p.Canvas) return null;
        var c = CultureInfo.CurrentCulture;
        var overStrips = ProjectEdits.SetsOverStripLimit(p, next);
        if (overStrips.Count > 0)
            return string.Format(c, Localizer.Instance["Canvas_Error_StripLimit"], SetNames(overStrips), StripLimits.MaxStripsPerSet);
        var overTable = ProjectEdits.SetsOverTableError(p, next);
        if (overTable.Count > 0)
            return string.Format(c, Localizer.Instance["Canvas_Error_TableError"], SetNames(overTable), GuideTable.MaxAllowedErrorPx);
        if (_editor.Apply(q => ProjectEdits.SetCanvas(q, next))) return null;
        var error = _editor.Error;
        _editor.ClearError();
        return error;
    }

    private string SetNames(IEnumerable<StripSetId> ids) =>
        string.Join(Localizer.Instance["List_Separator"], ids.Select(_editor.SetTitle));

    private void RaiseSize()
    {
        OnPropertyChanged(nameof(UnitSymbol));
        OnPropertyChanged(nameof(Decimals));
        OnPropertyChanged(nameof(FormatString));
        OnPropertyChanged(nameof(Increment));
        OnPropertyChanged(nameof(WidthValue));
        OnPropertyChanged(nameof(HeightValue));
        OnPropertyChanged(nameof(DpiValue));
        OnPropertyChanged(nameof(Summary));
        OnPropertyChanged(nameof(UpscaleWarning));
        OnPropertyChanged(nameof(HasUpscaleWarning));
    }

    private double ToUnit(int px) => _unit switch
    {
        CanvasUnit.Pixel => px,
        CanvasUnit.Millimeter => Core.Model.Units.PixelsToPhysical(px, PhysicalUnit.Millimeter, Canvas.Dpi),
        _ => Core.Model.Units.PixelsToPhysical(px, PhysicalUnit.Centimeter, Canvas.Dpi),
    };

    private double FromUnit(double value) => _unit switch
    {
        CanvasUnit.Pixel => value,
        CanvasUnit.Millimeter => Core.Model.Units.PhysicalToPixels(value, PhysicalUnit.Millimeter, Canvas.Dpi),
        _ => Core.Model.Units.PhysicalToPixels(value, PhysicalUnit.Centimeter, Canvas.Dpi),
    };

    private decimal? Round(double value) =>
        double.IsFinite(value) ? Math.Round((decimal)value, Decimals, MidpointRounding.AwayFromZero) : null;

    private static string UnitLabel(CanvasUnit unit) => unit switch
    {
        CanvasUnit.Pixel => Localizer.Instance["Unit_Px"],
        CanvasUnit.Millimeter => Localizer.Instance["Unit_Mm"],
        _ => Localizer.Instance["Unit_Cm"],
    };
}
