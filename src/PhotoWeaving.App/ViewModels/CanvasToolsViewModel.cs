using PhotoWeaving.App.CanvasView;
using PhotoWeaving.App.Localization;

namespace PhotoWeaving.App.ViewModels;

/// <summary>Canvas tools of the top bar (Select / Curve / Brush).</summary>
public enum CanvasToolKind
{
    Select,
    Curve,
    Brush,
}

/// <summary>
/// Which canvas tool is active. Curve is available while a Bézier guide set (<see cref="GuideCurveTargets"/>) or the
/// single Bézier strips (<see cref="SelectionCurveTargets"/>) are selected; when the selection or the set type takes
/// that away, Select becomes active again.
/// </summary>
// Curve falls back to Select without a guide or the strips; shortcuts V and P.
public sealed class CanvasToolsViewModel : ObservableObject, IDisposable
{
    private readonly ProjectViewModel _project;
    private readonly PanelsViewModel _panels;
    private CanvasToolKind _active = CanvasToolKind.Select;
    private bool _canUseCurve;
    private bool _canUseBrush;
    private bool _strips;
    private bool _disposed;

    public CanvasToolsViewModel(ProjectViewModel project, PanelsViewModel panels)
    {
        _project = project ?? throw new ArgumentNullException(nameof(project));
        _panels = panels ?? throw new ArgumentNullException(nameof(panels));
        _panels.PropertyChanged += OnPanelsPropertyChanged;
        _project.ProjectChanged += OnProjectChanged;
        Localizer.Instance.CultureChanged += OnCultureChanged;
        Update();
    }

    /// <summary>Active tool; Curve is ignored while <see cref="CanUseCurve"/> is false.</summary>
    public CanvasToolKind Active
    {
        get => _active;
        set
        {
            if (value == CanvasToolKind.Curve && !_canUseCurve) value = CanvasToolKind.Select;
            if (value == CanvasToolKind.Brush && !_canUseBrush) value = CanvasToolKind.Select;
            if (!SetField(ref _active, value)) return;
            OnPropertyChanged(nameof(IsCurveActive));
            OnPropertyChanged(nameof(IsBrushActive));
            _panels.Overrides.IsShown = value == CanvasToolKind.Brush;
        }
    }

    public bool IsCurveActive => _active == CanvasToolKind.Curve;

    public bool IsBrushActive => _active == CanvasToolKind.Brush;

    /// <summary>The project has at least two things that cross: two strip sets, or a set and single Bézier strips.</summary>
    public bool CanUseBrush
    {
        get => _canUseBrush;
        private set
        {
            if (SetField(ref _canUseBrush, value)) OnPropertyChanged(nameof(BrushTip));
        }
    }

    /// <summary>Tooltip of the Brush button: how to use it, or why it is off.</summary>
    public string BrushTip => Localizer.Instance[_canUseBrush ? "Tool_Brush_Tip" : "Tool_Brush_Unavailable"];

    /// <summary>A Bézier guide set or the single Bézier strips are selected.</summary>
    public bool CanUseCurve
    {
        get => _canUseCurve;
        private set
        {
            if (SetField(ref _canUseCurve, value)) OnPropertyChanged(nameof(CurveTip));
        }
    }

    /// <summary>Tooltip of the Curve button: how to use it on a guide or on the strips, or why it is off.</summary>
    public string CurveTip => Localizer.Instance[!_canUseCurve ? "Tool_Curve_Unavailable" : _strips ? "Tool_Curve_StripsTip" : "Tool_Curve_Tip"];

    private void Update()
    {
        var strips = _panels.SelectedSetId is { IsBezierStrips: true };
        if (strips != _strips)
        {
            _strips = strips;
            OnPropertyChanged(nameof(CurveTip));
        }
        CanUseCurve = strips || GuideCurveTargets.For(_project.Project, _panels.SelectedSetId) is not null;
        var p = _project.Project;
        CanUseBrush = p.StripSets.Count + (p.BezierStrips.Count > 0 ? 1 : 0) >= 2;
        if (!_canUseCurve && _active == CanvasToolKind.Curve) Active = CanvasToolKind.Select;
        if (!_canUseBrush && _active == CanvasToolKind.Brush) Active = CanvasToolKind.Select;
    }

    private void OnPanelsPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(PanelsViewModel.SelectedSetId)) Update();
    }

    private void OnProjectChanged(object? sender, ProjectChangedEventArgs e) => Update();

    private void OnCultureChanged(object? sender, EventArgs e)
    {
        OnPropertyChanged(nameof(CurveTip));
        OnPropertyChanged(nameof(BrushTip));
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _panels.PropertyChanged -= OnPanelsPropertyChanged;
        _project.ProjectChanged -= OnProjectChanged;
        Localizer.Instance.CultureChanged -= OnCultureChanged;
    }
}
