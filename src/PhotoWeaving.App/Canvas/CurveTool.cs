using Avalonia;
using Avalonia.Input;
using Avalonia.Media;
using PhotoWeaving.App.Localization;
using PhotoWeaving.App.ViewModels;
using PhotoWeaving.Core.History;
using PhotoWeaving.Core.Model;

namespace PhotoWeaving.App.CanvasView;

/// <summary>Part of the edited curve under the pointer.</summary>
public enum CurvePart
{
    None,
    Node,
    Handle,
    Curve,
}

/// <summary>Hit on the edited curve: <see cref="Point"/> is the path point index (node 3k, handles 3k ± 1); for
/// <see cref="CurvePart.Curve"/> the nearest place is parameter <see cref="T"/> of <see cref="Segment"/>.</summary>
public readonly record struct CurveHit(CurvePart Part, int Point = -1, int Segment = -1, double T = 0);

/// <summary>Edited curve in control DIP: all path points, the selected node and the point a drag is limited at.</summary>
public sealed record CurveOverlay(Point[] Points, int? SelectedNode, int? BlockedPoint);

/// <summary>
/// Curve tool: edits the curve of <see cref="ICurveTargetSource.Current"/> on the canvas. Drag a node
/// (it carries its handles) or a handle; a click selects a node, Delete or Backspace removes it (not below
/// <see cref="BezierPathEdits.MinNodes"/>), a double click on the curve adds a node there without changing the shape.
/// A drag step the target does not allow (a guide would turn back) is limited to the last allowed place on the way
/// to the pointer; the overlay marks the point and the selection panel shows the reason. Each drag is one undo group
/// inside <see cref="ICanvasViewport.BeginInteraction"/>/<see cref="ICanvasViewport.EndInteraction"/> (motion
/// scale); every step is computed from the drag start. Esc during a drag restores the start. Owns (disposes) the
/// target source.
/// With an <see cref="IStripCurveSource"/> in strip mode (single Bézier strips): a click on another strip's
/// curve selects that strip; a click elsewhere starts drawing a new strip (each click places a node, a drag while
/// placing pulls its handles, Enter or a double click ends, Esc drops; the whole strip is one undo step, refused at
/// the strip limit). A click past the selected end node of a strip extends it by a node (with the pull: one undo step).
/// </summary>
// Gestures, look of nodes and handles. Drawing, picking, extending.
public sealed class CurveTool : ICanvasTool
{
    /// <summary>Side of a node square (DIP).</summary>
    public const double NodeDip = 8;

    /// <summary>Diameter of a handle (DIP).</summary>
    public const double HandleDip = 7;

    /// <summary>Pointer distance from a node or handle centre that still hits it (DIP).</summary>
    public const double HitRadiusDip = 7;

    /// <summary>Pointer distance from the curve that still hits it (DIP).</summary>
    public const double CurveHitDip = 5;

    /// <summary>Bisection steps when a drag step is limited.</summary>
    public const int LimitSteps = 30;

    /// <summary>Drag distance from a new node below which drawing gives it no handles (DIP).</summary>
    public const double PullDip = 3;

    private const int SamplesPerSegment = 32;

    private readonly ProjectViewModel _project;
    private readonly PanelsViewModel _panels;
    private readonly ICanvasViewport _viewport;
    private readonly ICurveTargetSource _targets;
    private readonly IStripCurveSource? _strips;
    private Gesture? _gesture;
    private Drawing? _drawing;
    private object? _selectedKey;
    private int? _selectedNode;
    private bool _disposed;

    public CurveTool(ProjectViewModel project, PanelsViewModel panels, ICanvasViewport viewport, ICurveTargetSource targets)
    {
        _project = project ?? throw new ArgumentNullException(nameof(project));
        _panels = panels ?? throw new ArgumentNullException(nameof(panels));
        _viewport = viewport ?? throw new ArgumentNullException(nameof(viewport));
        _targets = targets ?? throw new ArgumentNullException(nameof(targets));
        _strips = targets as IStripCurveSource;
        _targets.Changed += OnTargetsChanged;
        _project.ProjectChanged += OnProjectChanged;
    }

    public event EventHandler? Changed;

    public bool IsDragging => _gesture is not null || _drawing is { Pulling: true };

    /// <summary>A new strip is being drawn (Enter or a double click ends it, Esc drops it).</summary>
    public bool IsDrawing => _drawing is not null;

    public CurveTarget? Target => _targets.Current;

    /// <summary>Selected node of the current curve (Delete removes it), or null.</summary>
    public int? SelectedNode
    {
        get
        {
            if (Target is not { } target || !Equals(target.Key, _selectedKey)) return null;
            return _selectedNode is { } n && n < BezierPathEdits.NodeCount(target.Path) ? n : null;
        }
    }

    /// <summary>The last step of the running drag was limited (the target did not allow the pointer position).</summary>
    public bool IsBlocked => _gesture?.Blocked == true;

    /// <summary>Path points of the current curve in control DIP; null without a curve.</summary>
    public CurveOverlay? Overlay()
    {
        if (Target is not { } target) return null;
        var canvas = _project.Project.Canvas;
        var points = target.Path.Points.Select(p => _viewport.CanvasToScreen(ToCanvasPx(canvas, p))).ToArray();
        return new CurveOverlay(points, SelectedNode, _gesture is { Blocked: true } g ? g.Point : null);
    }

    /// <summary>What a press at <paramref name="dip"/> would hit: the selected node's handles first, then nodes, handles, the curve.</summary>
    public CurveHit HitTest(Point dip)
    {
        if (Overlay() is not { } overlay) return new CurveHit(CurvePart.None);
        var pts = overlay.Points;
        if (overlay.SelectedNode is { } selected)
            foreach (var i in new[] { 3 * selected - 1, 3 * selected + 1 })
                if (i >= 0 && i < pts.Length && Distance(dip, pts[i]) <= HitRadiusDip) return new CurveHit(CurvePart.Handle, i);
        var best = Nearest(pts, dip, node: true);
        if (best >= 0) return new CurveHit(CurvePart.Node, best);
        best = Nearest(pts, dip, node: false);
        if (best >= 0) return new CurveHit(CurvePart.Handle, best);
        var (segment, t, distance) = NearestOnCurve(pts, dip);
        return distance <= CurveHitDip ? new CurveHit(CurvePart.Curve, -1, segment, t) : new CurveHit(CurvePart.None);
    }

    public bool PointerPressed(Point dip, KeyModifiers modifiers, int clickCount)
    {
        if (_gesture is not null) return true;
        if (_drawing is { } drawing)
        {
            if (clickCount >= 2) FinishDrawing(cancel: false);
            else drawing.Add(ToRel(dip), dip);
            Changed?.Invoke(this, EventArgs.Empty);
            return true;
        }
        var target = Target;
        if (target is not null)
        {
            var hit = HitTest(dip);
            if (clickCount >= 2 && hit.Part == CurvePart.Curve)
            {
                InsertNode(target, hit.Segment, hit.T);
                return true;
            }
            switch (hit.Part)
            {
                case CurvePart.Node:
                case CurvePart.Handle:
                    Select(target, BezierPathEdits.NodeOf(hit.Point));
                    var start = target.Path.Points[hit.Point];
                    _gesture = new Gesture(target.Key, hit.Part, hit.Point, target.Path, start, _viewport.ScreenToCanvas(dip), _project.BeginEdit());
                    _viewport.BeginInteraction();
                    Changed?.Invoke(this, EventArgs.Empty);
                    return true;
                case CurvePart.Curve:
                    Select(target, null);
                    return true;
            }
        }
        // Picking another strip wins over extending the selected one.
        if (_strips is { IsStripMode: true } stripMode && StripAt(dip, target?.Key) is { } picked)
        {
            stripMode.Select(picked);
            if (Target is { } selected) Select(selected, null);
            return true;
        }
        if (target is { CanExtend: true } && SelectedNode is { } end && (end == 0 || end == BezierPathEdits.NodeCount(target.Path) - 1))
            return Extend(target, end != 0, dip);
        if (_strips is not { IsStripMode: true } strips)
        {
            if (target is not null) Select(target, null);
            return false;
        }
        if (strips.AddRefusal is { } refusal)
        {
            _panels.Editor.Reject(refusal);
            return true;
        }
        if (target is not null) Select(target, null);
        _drawing = new Drawing();
        _drawing.Add(ToRel(dip), dip);
        Changed?.Invoke(this, EventArgs.Empty);
        return true;
    }

    public bool PointerMoved(Point dip, KeyModifiers modifiers)
    {
        if (_drawing is { Pulling: true } drawing)
        {
            drawing.Pull(ToRel(dip), Distance(dip, drawing.PressDip) >= PullDip);
            Changed?.Invoke(this, EventArgs.Empty);
            return true;
        }
        if (_gesture is not { } g) return false;
        if (Target is not { } target || !Equals(target.Key, g.Key))
        {
            Finish(cancel: true);
            return true;
        }
        var canvas = _project.Project.Canvas;
        var p = _viewport.ScreenToCanvas(dip);
        double l = canvas.LongSidePx;
        var wanted = new RelPoint(g.Start.X + (p.X - g.StartPx.X) / l, g.Start.Y + (p.Y - g.StartPx.Y) / l);
        var from = target.Path.Points[g.Point];
        var (path, limited) = Limit(target, g, from, wanted);
        // A write refused by Core (strip limit, table error) keeps the editor's reason instead of the blocked text.
        var refused = path is not null && path != target.Path && !_panels.Editor.Apply(proj => target.Write(proj, path));
        var wasBlocked = g.Blocked;
        g.Blocked = limited || refused;
        if (limited && !refused) _panels.Editor.Reject(Localizer.Instance[target.BlockedTextKey]);
        else if (wasBlocked && !g.Blocked) _panels.Editor.ClearError(); // the reason goes with the ring, also without a write
        if (wasBlocked != g.Blocked) Changed?.Invoke(this, EventArgs.Empty);
        return true;
    }

    public bool PointerReleased()
    {
        if (_drawing is { Pulling: true } drawing)
        {
            drawing.Pulling = false;
            Changed?.Invoke(this, EventArgs.Empty);
            return true;
        }
        if (_gesture is null) return false;
        Finish(cancel: false);
        return true;
    }

    /// <summary>Esc: drops the running drag (no undo step) or the strip being drawn.</summary>
    public bool Cancel()
    {
        if (_drawing is not null)
        {
            FinishDrawing(cancel: true);
            return true;
        }
        if (_gesture is null) return false;
        Finish(cancel: true);
        return true;
    }

    public void ModifiersChanged(KeyModifiers modifiers)
    {
    }

    public bool Wheel(Point dip, double notches, KeyModifiers modifiers) => false;

    public void CommitWheel()
    {
    }

    /// <summary>While drawing: Enter ends the strip, Esc drops it. Otherwise Delete or Backspace removes the selected
    /// node and Esc clears the node selection.</summary>
    public bool KeyDown(Key key, KeyModifiers modifiers)
    {
        if (_drawing is not null && key is Key.Enter or Key.Escape)
        {
            FinishDrawing(cancel: key == Key.Escape);
            return true;
        }
        if (_gesture is not null || Target is not { } target || SelectedNode is not { } node) return false;
        if (key == Key.Escape)
        {
            Select(target, null);
            return true;
        }
        if (key is not (Key.Delete or Key.Back) || modifiers != KeyModifiers.None) return false;
        RemoveNode(target, node);
        return true;
    }

    public StandardCursorType? CursorAt(Point dip, KeyModifiers modifiers)
    {
        if (_drawing is not null) return StandardCursorType.Cross;
        switch (HitTest(dip).Part)
        {
            case CurvePart.Node: return StandardCursorType.SizeAll;
            case CurvePart.Handle: return StandardCursorType.Hand;
            case CurvePart.Curve: return StandardCursorType.Cross;
        }
        if (_strips is not { IsStripMode: true }) return null;
        return StripAt(dip, Target?.Key) is not null ? StandardCursorType.Hand : StandardCursorType.Cross;
    }

    /// <summary>The strip being drawn: placed nodes and their pulled handles (offsets, zero = none).</summary>
    public (IReadOnlyList<RelPoint> Nodes, IReadOnlyList<RelPoint> Handles)? Drawn =>
        _drawing is { } d ? (d.Nodes, d.Handles) : null;

    /// <summary>Topmost strip other than <paramref name="except"/> whose curve passes within <see cref="CurveHitDip"/> of <paramref name="dip"/>.</summary>
    public BezierStripId? StripAt(Point dip, object? except)
    {
        if (_strips is null) return null;
        var canvas = _project.Project.Canvas;
        foreach (var (id, path) in _strips.Strips)
        {
            if (Equals(id, except)) continue;
            var pts = path.Points.Select(p => _viewport.CanvasToScreen(ToCanvasPx(canvas, p))).ToArray();
            if (NearestOnCurve(pts, dip).Distance <= CurveHitDip) return id;
        }
        return null;
    }

    /// <summary>
    /// Adds a node at <paramref name="dip"/> past the selected end node (after the last one when <paramref name="atEnd"/>)
    /// and pulls its handles while the button is held; the click and the pull are one undo step.
    /// </summary>
    private bool Extend(CurveTarget target, bool atEnd, Point dip)
    {
        var group = _project.BeginEdit();
        var path = BezierPathEdits.AppendNode(target.Path, atEnd, ToRel(dip));
        if (!_panels.Editor.Apply(p => target.Write(p, path)))
        {
            _project.EndEdit(group, cancel: true);
            return true;
        }
        var node = atEnd ? BezierPathEdits.NodeCount(path) - 1 : 0;
        Select(target, node);
        _gesture = new Gesture(target.Key, CurvePart.Node, 3 * node, path, path.Points[3 * node], _viewport.ScreenToCanvas(dip), group)
        {
            PullForward = atEnd,
        };
        _viewport.BeginInteraction();
        Changed?.Invoke(this, EventArgs.Empty);
        return true;
    }

    /// <summary>Ends drawing: with at least <see cref="BezierPathEdits.MinNodes"/> nodes and not <paramref name="cancel"/>
    /// the strip is added in one undo step.</summary>
    private void FinishDrawing(bool cancel)
    {
        if (_drawing is not { } d) return;
        _drawing = null;
        if (!cancel && d.Nodes.Count >= BezierPathEdits.MinNodes && _strips is { } strips)
            strips.Add(BezierPathEdits.FromNodes(d.Nodes, d.Handles));
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private RelPoint ToRel(Point dip)
    {
        var canvas = _project.Project.Canvas;
        var p = _viewport.ScreenToCanvas(dip);
        double l = canvas.LongSidePx;
        return new RelPoint((p.X - canvas.WidthPx / 2.0) / l, (p.Y - canvas.HeightPx / 2.0) / l);
    }

    /// <summary>Adds a node at parameter <paramref name="t"/> of <paramref name="segment"/> (one undo step) and selects it.</summary>
    public bool InsertNode(CurveTarget target, int segment, double t)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (segment < 0 || segment >= target.Path.SegmentCount) return false;
        t = Math.Clamp(t, 1e-3, 1 - 1e-3);
        var path = BezierPathEdits.SplitSegment(target.Path, segment, t);
        if (!target.Allows(path))
        {
            _panels.Editor.Reject(Localizer.Instance[target.BlockedTextKey]);
            return false;
        }
        if (!_panels.Editor.Apply(p => target.Write(p, path))) return false;
        Select(target, segment + 1);
        return true;
    }

    /// <summary>Removes node <paramref name="node"/> (one undo step); refused with a reason below the minimum or when the target does not allow the result.</summary>
    public bool RemoveNode(CurveTarget target, int node)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (node < 0 || node >= BezierPathEdits.NodeCount(target.Path)) return false;
        if (!BezierPathEdits.CanRemoveNode(target.Path))
        {
            _panels.Editor.Reject(Localizer.Instance["Curve_Error_MinNodes"]);
            return false;
        }
        var path = BezierPathEdits.RemoveNode(target.Path, node);
        if (!target.Allows(path))
        {
            _panels.Editor.Reject(Localizer.Instance[target.BlockedTextKey]);
            return false;
        }
        if (!_panels.Editor.Apply(p => target.Write(p, path))) return false;
        Select(target, null);
        return true;
    }

    public void DrawOverlay(DrawingContext context, CanvasOverlayStyle style)
    {
        DrawTarget(context, style);
        if (_drawing is { } d) DrawDrawing(context, style, d);
    }

    private void DrawTarget(DrawingContext context, CanvasOverlayStyle style)
    {
        if (Overlay() is not { } overlay) return;
        var pts = overlay.Points;
        var curve = new StreamGeometry();
        using (var g = curve.Open())
        {
            g.BeginFigure(pts[0], isFilled: false);
            for (var i = 0; i + 3 < pts.Length; i += 3) g.CubicBezierTo(pts[i + 1], pts[i + 2], pts[i + 3]);
            g.EndFigure(isClosed: false);
        }
        context.DrawGeometry(null, style.Halo, curve);
        context.DrawGeometry(null, style.Line, curve);
        for (var i = 0; i < pts.Length; i++)
        {
            if (BezierPathEdits.IsNode(i)) continue;
            var node = pts[BezierPathEdits.NodeOf(i) * 3];
            context.DrawLine(style.Halo, node, pts[i]);
            context.DrawLine(style.Line, node, pts[i]);
        }
        var r = HandleDip / 2;
        for (var i = 0; i < pts.Length; i++)
            if (!BezierPathEdits.IsNode(i)) context.DrawEllipse(style.Fill, style.Line, pts[i], r, r);
        var half = NodeDip / 2;
        for (var i = 0; i < pts.Length; i += 3)
        {
            var selected = overlay.SelectedNode == i / 3;
            context.DrawRectangle(selected ? style.Accent : style.Fill, selected ? style.FillLine : style.Line,
                new Rect(pts[i].X - half, pts[i].Y - half, 2 * half, 2 * half));
        }
        if (overlay.BlockedPoint is { } blocked)
            context.DrawEllipse(null, style.ErrorLine, pts[blocked], HitRadiusDip, HitRadiusDip);
    }

    /// <summary>The strip being drawn: a band of the new strip width under its curve, the pulled handles of the last
    /// node and all placed nodes (the last one filled).</summary>
    private void DrawDrawing(DrawingContext context, CanvasOverlayStyle style, Drawing d)
    {
        var canvas = _project.Project.Canvas;
        Point Screen(RelPoint p) => _viewport.CanvasToScreen(ToCanvasPx(canvas, p));
        if (d.Nodes.Count >= BezierPathEdits.MinNodes)
        {
            var pts = BezierPathEdits.FromNodes(d.Nodes, d.Handles).Points.Select(Screen).ToArray();
            var curve = new StreamGeometry();
            using (var g = curve.Open())
            {
                g.BeginFigure(pts[0], isFilled: false);
                for (var i = 0; i + 3 < pts.Length; i += 3) g.CubicBezierTo(pts[i + 1], pts[i + 2], pts[i + 3]);
                g.EndFigure(isClosed: false);
            }
            var dipPerPx = Distance(_viewport.CanvasToScreen(new Point(0, 0)), _viewport.CanvasToScreen(new Point(1, 0)));
            var band = (_strips?.NewWidth.Value ?? 0) * canvas.LongSidePx * dipPerPx;
            if (band > 1) context.DrawGeometry(null, new Pen(style.Wash, band), curve);
            context.DrawGeometry(null, style.Halo, curve);
            context.DrawGeometry(null, style.Line, curve);
        }
        var last = d.Nodes[^1];
        var h = d.Handles[^1];
        if (h != default)
        {
            var node = Screen(last);
            var r = HandleDip / 2;
            foreach (var handle in new[] { Screen(new RelPoint(last.X + h.X, last.Y + h.Y)), Screen(new RelPoint(last.X - h.X, last.Y - h.Y)) })
            {
                context.DrawLine(style.Halo, node, handle);
                context.DrawLine(style.Line, node, handle);
                context.DrawEllipse(style.Fill, style.Line, handle, r, r);
            }
        }
        var half = NodeDip / 2;
        for (var i = 0; i < d.Nodes.Count; i++)
        {
            var p = Screen(d.Nodes[i]);
            var isLast = i == d.Nodes.Count - 1;
            context.DrawRectangle(isLast ? style.Accent : style.Fill, isLast ? style.FillLine : style.Line,
                new Rect(p.X - half, p.Y - half, 2 * half, 2 * half));
        }
    }

    /// <summary>
    /// Path with point <paramref name="g"/>.Point at <paramref name="wanted"/> when the target allows it; otherwise the
    /// furthest allowed place on the straight way from <paramref name="from"/> (allowed: the current path) towards it.
    /// </summary>
    private static (BezierPath? Path, bool Limited) Limit(CurveTarget target, Gesture g, RelPoint from, RelPoint wanted)
    {
        var full = Moved(g, wanted);
        if (target.Allows(full)) return (full, false);
        double lo = 0, hi = 1;
        for (var i = 0; i < LimitSteps; i++)
        {
            var mid = 0.5 * (lo + hi);
            if (target.Allows(Moved(g, Lerp(from, wanted, mid)))) lo = mid; else hi = mid;
        }
        return (lo == 0 ? null : Moved(g, Lerp(from, wanted, lo)), true);
    }

    private static BezierPath Moved(Gesture g, RelPoint to) => g.PullForward is { } forward
        ? BezierPathEdits.PullHandles(g.StartPath, g.Point / 3, to, forward)
        : g.Part == CurvePart.Node
            ? BezierPathEdits.MoveNode(g.StartPath, g.Point / 3, to)
            : BezierPathEdits.MovePoint(g.StartPath, g.Point, to);

    private static RelPoint Lerp(RelPoint a, RelPoint b, double t) => new(a.X + (b.X - a.X) * t, a.Y + (b.Y - a.Y) * t);

    private void Select(CurveTarget target, int? node)
    {
        if (Equals(_selectedKey, target.Key) && _selectedNode == node) return;
        _selectedKey = target.Key;
        _selectedNode = node;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private void Finish(bool cancel)
    {
        if (_gesture is not { } g) return;
        _gesture = null;
        _project.EndEdit(g.Group, cancel);
        _viewport.EndInteraction();
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private static Point ToCanvasPx(Core.Model.Canvas canvas, RelPoint p) =>
        new(canvas.WidthPx / 2.0 + p.X * canvas.LongSidePx, canvas.HeightPx / 2.0 + p.Y * canvas.LongSidePx);

    private static double Distance(Point a, Point b) => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y));

    /// <summary>Index of the nearest node (or handle) within <see cref="HitRadiusDip"/>, or −1.</summary>
    private static int Nearest(Point[] pts, Point dip, bool node)
    {
        int best = -1;
        var bestDistance = HitRadiusDip;
        for (var i = 0; i < pts.Length; i++)
        {
            if (BezierPathEdits.IsNode(i) != node) continue;
            var d = Distance(dip, pts[i]);
            if (d <= bestDistance)
            {
                best = i;
                bestDistance = d;
            }
        }
        return best;
    }

    /// <summary>Nearest place of the curve given by its points in DIP: sampled, then refined by golden-section search.</summary>
    internal static (int Segment, double T, double Distance) NearestOnCurve(Point[] pts, Point dip)
    {
        var segments = (pts.Length - 1) / 3;
        (int Segment, double T, double Distance) best = (-1, 0, double.PositiveInfinity);
        for (var s = 0; s < segments; s++)
            for (var k = 0; k <= SamplesPerSegment; k++)
            {
                var t = (double)k / SamplesPerSegment;
                var d = Distance(dip, Eval(pts, s, t));
                if (d < best.Distance) best = (s, t, d);
            }
        if (best.Segment < 0) return best;
        double lo = Math.Max(0, best.T - 1.0 / SamplesPerSegment), hi = Math.Min(1, best.T + 1.0 / SamplesPerSegment);
        const double ratio = 0.6180339887498949;
        for (var i = 0; i < 40; i++)
        {
            double a = hi - ratio * (hi - lo), b = lo + ratio * (hi - lo);
            if (Distance(dip, Eval(pts, best.Segment, a)) < Distance(dip, Eval(pts, best.Segment, b))) hi = b; else lo = a;
        }
        var tBest = 0.5 * (lo + hi);
        var dBest = Distance(dip, Eval(pts, best.Segment, tBest));
        return dBest < best.Distance ? (best.Segment, tBest, dBest) : best;
    }

    private static Point Eval(Point[] pts, int segment, double t)
    {
        var i = 3 * segment;
        var u = 1 - t;
        double b0 = u * u * u, b1 = 3 * u * u * t, b2 = 3 * u * t * t, b3 = t * t * t;
        return new Point(b0 * pts[i].X + b1 * pts[i + 1].X + b2 * pts[i + 2].X + b3 * pts[i + 3].X,
            b0 * pts[i].Y + b1 * pts[i + 1].Y + b2 * pts[i + 2].Y + b3 * pts[i + 3].Y);
    }

    private void OnTargetsChanged(object? sender, EventArgs e)
    {
        // Same as PointerMoved: a drag whose target went away is dropped.
        if (_gesture is { } g && !Equals(Target?.Key, g.Key)) Finish(cancel: true);
        if (_drawing is not null && _strips is not { IsStripMode: true }) _drawing = null;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private void OnProjectChanged(object? sender, ProjectChangedEventArgs e) => Changed?.Invoke(this, EventArgs.Empty);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _targets.Changed -= OnTargetsChanged;
        _project.ProjectChanged -= OnProjectChanged;
        _drawing = null;
        Finish(cancel: false);
        _targets.Dispose();
    }

    private sealed class Gesture(object key, CurvePart part, int point, BezierPath startPath, RelPoint start, Point startPx, EditGroup group)
    {
        public object Key { get; } = key;
        public CurvePart Part { get; } = part;
        public int Point { get; } = point;
        public BezierPath StartPath { get; } = startPath;
        public RelPoint Start { get; } = start;
        public Point StartPx { get; } = startPx;
        public EditGroup Group { get; } = group;
        public bool Blocked { get; set; }

        /// <summary>Set for the pull after <see cref="Extend"/>: the drag pulls the node's handles in this direction.</summary>
        public bool? PullForward { get; init; }
    }

    /// <summary>A strip being drawn: one node per click; while the button is held the drag pulls the last node's handle.</summary>
    private sealed class Drawing
    {
        public List<RelPoint> Nodes { get; } = [];
        public List<RelPoint> Handles { get; } = [];
        public bool Pulling { get; set; }
        public Point PressDip { get; private set; }

        public void Add(RelPoint node, Point dip)
        {
            Nodes.Add(node);
            Handles.Add(default);
            Pulling = true;
            PressDip = dip;
        }

        /// <summary>The handle after the last node goes to <paramref name="toward"/>; short pulls (<paramref name="far"/> false) leave none.</summary>
        public void Pull(RelPoint toward, bool far)
        {
            var node = Nodes[^1];
            Handles[^1] = far ? new RelPoint(toward.X - node.X, toward.Y - node.Y) : default;
        }
    }
}
