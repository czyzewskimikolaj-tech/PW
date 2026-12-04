using Avalonia;
using Avalonia.Input;
using Avalonia.Media;
using PhotoWeaving.App.Localization;
using PhotoWeaving.App.ViewModels;
using PhotoWeaving.Core.History;
using PhotoWeaving.Core.Model;
using PhotoWeaving.Core.Weave;
using PhotoWeaving.Render.Reference;

namespace PhotoWeaving.App.CanvasView;

/// <summary>
/// Brush tool: a click without movement flips the crossing under the pointer (in a transparent place the two
/// highest visible strips, <see cref="CrossingQuery.PickAt"/>); a drag paints „góra”/„dół”
/// (<see cref="OverridesViewModel.Mode"/>) for the active set on every pair under the brush disk, one undo step per
/// stroke. The active set is the selected set (or the Bézier strips group), else the set of the top visible strip where
/// the stroke starts. Two single Bézier strips take no override.
/// </summary>
// Click = flip only in the Brush tool.
public sealed class BrushTool : ICanvasTool
{
    /// <summary>A press that moves less than this is a click (flip), farther a stroke.</summary>
    public const double ClickSlopDip = 3;

    /// <summary>Disk centres along a stroke are at most this fraction of the radius apart.</summary>
    public const double SpacingOfRadius = 0.5;

    /// <summary>Sample grid inside the disk: radius / this, at least <see cref="MinStepPx"/> canvas px.</summary>
    public const double SamplesPerRadius = 6;

    public const double MinStepPx = 0.5;

    private readonly ProjectViewModel _project;
    private readonly PanelsViewModel _panels;
    private readonly ICanvasViewport _viewport;
    private readonly ICanvasSceneSource _scene;
    private Point? _press;
    private Stroke? _stroke;
    private Point? _hover;
    private bool _disposed;

    public BrushTool(ProjectViewModel project, PanelsViewModel panels, ICanvasViewport viewport, ICanvasSceneSource scene)
    {
        _project = project ?? throw new ArgumentNullException(nameof(project));
        _panels = panels ?? throw new ArgumentNullException(nameof(panels));
        _viewport = viewport ?? throw new ArgumentNullException(nameof(viewport));
        _scene = scene ?? throw new ArgumentNullException(nameof(scene));
        Settings.PropertyChanged += OnSettingsChanged;
    }

    public event EventHandler? Changed;

    public OverridesViewModel Settings => _panels.Overrides;

    public bool IsDragging => _press is not null || _stroke is not null;

    /// <summary>A stroke (drag) is running.</summary>
    public bool IsPainting => _stroke is not null;

    /// <summary>Pointer position for the brush outline; null outside the canvas.</summary>
    public Point? Hover => _hover;

    public bool PointerPressed(Point dip, KeyModifiers modifiers, int clickCount)
    {
        if (IsDragging) return true;
        _press = dip;
        _hover = dip;
        Changed?.Invoke(this, EventArgs.Empty);
        return true;
    }

    public bool PointerMoved(Point dip, KeyModifiers modifiers)
    {
        _hover = dip;
        if (_stroke is { } stroke) Paint(stroke, dip);
        else if (_press is { } press && Distance(dip, press) >= ClickSlopDip)
        {
            _stroke = stroke = StartStroke(press);
            Paint(stroke, dip);
        }
        Changed?.Invoke(this, EventArgs.Empty);
        return IsDragging;
    }

    public bool PointerReleased()
    {
        if (_stroke is not null)
        {
            Finish(cancel: false);
            return true;
        }
        if (_press is not { } press) return false;
        _press = null;
        Flip(press);
        Changed?.Invoke(this, EventArgs.Empty);
        return true;
    }

    /// <summary>A running stroke is kept as on release; a pending click is dropped, nothing flips.</summary>
    public bool Interrupt() => _stroke is null && _press is not null ? Cancel() : PointerReleased();

    /// <summary>Esc: drops the running stroke (no undo step) or the pending click.</summary>
    public bool Cancel()
    {
        if (_stroke is not null)
        {
            Finish(cancel: true);
            return true;
        }
        if (_press is null) return false;
        _press = null;
        return true;
    }

    public void ModifiersChanged(KeyModifiers modifiers)
    {
    }

    public bool Wheel(Point dip, double notches, KeyModifiers modifiers) => false;

    public void CommitWheel()
    {
    }

    public bool KeyDown(Key key, KeyModifiers modifiers) => false;

    public StandardCursorType? CursorAt(Point dip, KeyModifiers modifiers)
    {
        if (_hover != dip)
        {
            _hover = dip;
            Changed?.Invoke(this, EventArgs.Empty);
        }
        return StandardCursorType.Cross;
    }

    public void PointerExited()
    {
        if (_hover is null) return;
        _hover = null;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// The click: flips the two highest visible strips at <paramref name="dip"/>. False (with a message in the panel)
    /// when there is no crossing or both are single Bézier strips.
    /// </summary>
    public bool Flip(Point dip)
    {
        var p = _project.Project;
        var pick = PickAt(p, _viewport.ScreenToCanvas(dip));
        if (pick is null)
        {
            _panels.Editor.Reject(Localizer.Instance["Brush_NoCrossing"]);
            return false;
        }
        if (!pick.CanOverride)
        {
            _panels.Editor.Reject(Localizer.Instance["Brush_BezierOrder"]);
            return false;
        }
        return _panels.Editor.Apply(q => pick.Flip(q) ?? q);
    }

    public void DrawOverlay(DrawingContext context, CanvasOverlayStyle style)
    {
        if (_hover is not { } c) return;
        var r = Settings.RadiusDip;
        context.DrawEllipse(null, style.Halo, c, r, r);
        context.DrawEllipse(null, style.Line, c, r, r);
        // Mode mark: an arrow up in the accent colour (on top) or down in the light handle colour (underneath).
        var up = Settings.Mode == BrushMode.Up;
        var fill = up ? style.Accent : style.Fill;
        var f = up ? 1 : -1;
        var geometry = new StreamGeometry();
        using (var g = geometry.Open())
        {
            g.BeginFigure(Mark(c, f, 0, -ArrowHalfLength), true);
            foreach (var (x, y) in ArrowOutline) g.LineTo(Mark(c, f, x, y));
            g.EndFigure(true);
        }
        context.DrawGeometry(fill, style.Halo, geometry);
        context.DrawGeometry(fill, null, geometry);
    }

    private const double ArrowHalfLength = 8;

    /// <summary>Outline of the up arrow after its tip (0, −<see cref="ArrowHalfLength"/>), in DIP around the pointer.</summary>
    private static readonly (double X, double Y)[] ArrowOutline =
        [(6, -1), (2.5, -1), (2.5, ArrowHalfLength), (-2.5, ArrowHalfLength), (-2.5, -1), (-6, -1)];

    private static Point Mark(Point centre, int flip, double x, double y) => new(centre.X + x, centre.Y + flip * y);

    private CrossingPick? PickAt(Project p, Point canvasPx)
    {
        var canvas = p.Canvas;
        if (!(canvasPx.X >= 0 && canvasPx.Y >= 0 && canvasPx.X < canvas.WidthPx && canvasPx.Y < canvas.HeightPx)) return null;
        double x = Math.Floor(canvasPx.X) + 0.5, y = Math.Floor(canvasPx.Y) + 0.5;
        var probe = new RenderedAlphaProbe(ReferenceRenderer.Create(p, _scene.Sources));
        return CrossingQuery.PickAt(WeaveScene.Create(p), x, y, probe);
    }

    private Stroke StartStroke(Point pressDip)
    {
        var p = _project.Project;
        var active = _panels.SelectedSetId ?? TopVisibleSet(p, _viewport.ScreenToCanvas(pressDip));
        if (active is null)
        {
            _panels.Editor.Reject(Localizer.Instance["Brush_NoSet"]);
            return new Stroke(null, default, null, pressDip);
        }
        var group = _project.BeginEdit();
        _viewport.BeginInteraction();
        var stroke = new Stroke(group, active.Value, WeaveScene.Create(p), pressDip);
        Stamp(stroke, pressDip);
        return stroke;
    }

    private StripSetId? TopVisibleSet(Project p, Point canvasPx)
    {
        var canvas = p.Canvas;
        if (!(canvasPx.X >= 0 && canvasPx.Y >= 0 && canvasPx.X < canvas.WidthPx && canvasPx.Y < canvas.HeightPx)) return null;
        double x = Math.Floor(canvasPx.X) + 0.5, y = Math.Floor(canvasPx.Y) + 0.5;
        var probe = new RenderedAlphaProbe(ReferenceRenderer.Create(p, _scene.Sources));
        var stack = WeaveScene.Create(p).StackAt(x, y);
        for (var k = stack.Count - 1; k >= 0; k--)
            if (probe.AlphaAt(stack[k], x, y) > CrossingQuery.VisibleAlpha) return stack[k].Strip.Set;
        return null;
    }

    /// <summary>Stamps disks from the last stamped point to <paramref name="dip"/>, at most <see cref="SpacingOfRadius"/> × radius apart.</summary>
    private void Paint(Stroke stroke, Point dip)
    {
        if (stroke.Geometry is null) return;
        var from = stroke.Last;
        var spacing = Math.Max(Settings.RadiusDip * SpacingOfRadius, 1);
        var steps = (int)Math.Ceiling(Distance(from, dip) / spacing);
        for (var i = 1; i <= steps; i++)
            Stamp(stroke, from + (dip - from) * ((double)i / steps));
        stroke.Last = dip;
    }

    private void Stamp(Stroke stroke, Point dip)
    {
        var c = _viewport.ScreenToCanvas(dip);
        var radiusPx = Distance(_viewport.ScreenToCanvas(dip + new Vector(Settings.RadiusDip, 0)), c);
        var step = Math.Max(radiusPx / SamplesPerRadius, MinStepPx);
        var fresh = CrossingQuery.PairsInDisk(stroke.Geometry!, c.X, c.Y, radiusPx, step, stroke.Active)
            .Where(stroke.Stamped.Add).ToArray();
        if (fresh.Length == 0) return;
        var mode = Settings.Mode;
        _panels.Editor.Apply(q => ProjectEdits.BrushOverrides(q, fresh, stroke.Active, mode));
    }

    private void Finish(bool cancel)
    {
        if (_stroke is not { } s) return;
        _stroke = null;
        _press = null;
        if (s.Group is { } group)
        {
            _project.EndEdit(group, cancel);
            _viewport.EndInteraction();
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private void OnSettingsChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e) =>
        Changed?.Invoke(this, EventArgs.Empty);

    private static double Distance(Point a, Point b) => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y));

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Settings.PropertyChanged -= OnSettingsChanged;
        Finish(cancel: false);
    }

    /// <summary>A running stroke; without <see cref="Group"/> (no active set) it paints nothing.</summary>
    private sealed class Stroke(EditGroup? group, StripSetId active, WeaveScene? geometry, Point last)
    {
        public EditGroup? Group { get; } = group;
        public StripSetId Active { get; } = active;

        /// <summary>Geometry at the stroke start; overrides do not move strips, so it holds for the whole stroke.</summary>
        public WeaveScene? Geometry { get; } = geometry;
        public HashSet<StripPair> Stamped { get; } = [];
        public Point Last { get; set; } = last;
    }
}

/// <summary>
/// Alpha of a strip at a canvas point as the reference renderer composes it (source alpha, framing and strip edge), for
/// <see cref="CrossingQuery.PickAt"/>; the last evaluated pixel is reused.
/// </summary>
public sealed class RenderedAlphaProbe(ReferenceRenderer renderer) : IStripAlphaProbe
{
    private (int X, int Y, PixelBreakdown Breakdown)? _last;

    public double AlphaAt(StackLayer layer, double x, double y)
    {
        ArgumentNullException.ThrowIfNull(layer);
        var f = renderer.Frame;
        int px = Math.Clamp((int)Math.Floor(x), 0, f.WidthPx - 1), py = Math.Clamp((int)Math.Floor(y), 0, f.HeightPx - 1);
        if (_last is not { } last || last.X != px || last.Y != py) _last = last = (px, py, renderer.Explain(px, py));
        foreach (var l in last.Breakdown.Layers)
            if (l.Primary == layer.Strip) return l.Color.A;
        return 0;
    }
}
