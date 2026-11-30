using Avalonia;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using PhotoWeaving.App.ViewModels;
using PhotoWeaving.Core.History;
using PhotoWeaving.Core.Model;

namespace PhotoWeaving.App.CanvasView;

/// <summary>What a pointer press on the selected source starts.</summary>
public enum SourceHandle
{
    None,
    Move,
    ScaleTopLeft,
    ScaleTopRight,
    ScaleBottomRight,
    ScaleBottomLeft,
    Rotate,
}

/// <summary>View mapping and motion state the tool needs from the canvas (DIP of the control ↔ canvas pixels).</summary>
public interface ICanvasViewport
{
    Point ScreenToCanvas(Point dip);
    Point CanvasToScreen(Point canvasPx);

    /// <summary>Size of the control (DIP).</summary>
    Size ViewportSize { get; }
    void BeginInteraction();
    void EndInteraction();
}

/// <summary>Outline of the selected source in control DIP: corners clockwise from the source's top-left, handles.</summary>
public sealed record SourceOverlay(Point[] Corners, Point Centre, Point RotateHandle, Point RotateStalkBase);

/// <summary>
/// Select tool on the canvas for the source selected in the source list.
/// Left drag inside the source = move; corner handle drag = scale about the source centre; rotation handle drag or
/// Ctrl + left drag = rotation about the source centre (Shift: multiples of 15°); Ctrl + wheel = scale about the cursor.
/// Esc during a drag restores the start. Each gesture is one undo group and runs inside
/// <see cref="ICanvasViewport.BeginInteraction"/>/<see cref="ICanvasViewport.EndInteraction"/> (motion scale).
/// Every step is computed from the gesture start with <see cref="SourceTransformMath"/>, so no error accumulates.
/// </summary>
// Gesture and modifier assignment.
public sealed class SourceTransformTool : ICanvasTool
{
    /// <summary>Side of a corner handle and diameter of the rotation handle (DIP).</summary>
    public const double HandleDip = 8;

    /// <summary>Pointer distance from a handle centre that still hits it (DIP).</summary>
    public const double HitRadiusDip = 7;

    /// <summary>Distance of the rotation handle from the top edge of the source (DIP).</summary>
    public const double RotateStalkDip = 24;

    /// <summary>Source scale factor of one Ctrl + wheel notch.</summary>
    public const double WheelScaleStep = 1.05;

    public const double RotationSnapDeg = 15;

    /// <summary>Ctrl + wheel notches closer than this belong to one gesture (one undo step).</summary>
    public static readonly TimeSpan WheelSettle = PreviewCanvas.WheelSettle;

    private readonly ProjectViewModel _project;
    private readonly PanelsViewModel _panels;
    private readonly ICanvasViewport _viewport;
    private ITimer? _wheelTimer;
    private int _wheelNotch;
    private Gesture? _gesture;
    private EditGroup? _wheelGroup;
    private bool _disposed;

    public SourceTransformTool(ProjectViewModel project, PanelsViewModel panels, ICanvasViewport viewport)
    {
        _project = project ?? throw new ArgumentNullException(nameof(project));
        _panels = panels ?? throw new ArgumentNullException(nameof(panels));
        _viewport = viewport ?? throw new ArgumentNullException(nameof(viewport));
        _panels.PropertyChanged += OnPanelsPropertyChanged;
        _project.ProjectChanged += OnProjectChanged;
    }

    /// <summary>The overlay changed (selection, project edit); the canvas redraws.</summary>
    public event EventHandler? Changed;

    public bool IsDragging => _gesture is not null;

    public bool IsWheelGesture => _wheelGroup is not null;

    public SourceHandle ActiveHandle => _gesture?.Handle ?? SourceHandle.None;

    private Source? Selected =>
        _panels.SelectedSourceId is { } id ? _project.Project.Sources.FirstOrDefault(s => s.Id == id) : null;

    /// <summary>Outline and handles of the selected source in control DIP; null without a selected source.</summary>
    public SourceOverlay? Overlay()
    {
        if (Selected is not { } source) return null;
        var canvas = _project.Project.Canvas;
        var map = Framing.SourceToCanvas(canvas, source);
        double w = source.WidthPx, h = source.HeightPx;
        var corners = new[] { (0.0, 0.0), (w, 0.0), (w, h), (0.0, h) }
            .Select(c => _viewport.CanvasToScreen(ToPoint(map.Apply(c.Item1, c.Item2))))
            .ToArray();
        var centre = _viewport.CanvasToScreen(CentrePx(canvas, source));
        var topMid = (corners[0] + corners[1]) / 2;
        var outward = topMid - centre;
        var length = Length(outward);
        var direction = length > 1e-9 ? outward / length : new Vector(0, -1);
        var handle = topMid + direction * RotateStalkDip;
        // A handle that would leave the view goes inside the source, so it stays reachable.
        if (!new Rect(_viewport.ViewportSize).Deflate(HandleDip).Contains(handle) && length > 2 * RotateStalkDip)
            handle = topMid - direction * RotateStalkDip;
        return new SourceOverlay(corners, centre, handle, topMid);
    }

    /// <summary>Handle a press at <paramref name="dip"/> would start (cursor feedback and hit testing).</summary>
    public SourceHandle HitTest(Point dip, KeyModifiers modifiers)
    {
        if (Overlay() is not { } overlay) return SourceHandle.None;
        if (modifiers.HasFlag(KeyModifiers.Control)) return SourceHandle.Rotate;
        if (Length(dip - overlay.RotateHandle) <= HitRadiusDip) return SourceHandle.Rotate;
        SourceHandle[] corners = [SourceHandle.ScaleTopLeft, SourceHandle.ScaleTopRight, SourceHandle.ScaleBottomRight, SourceHandle.ScaleBottomLeft];
        for (var i = 0; i < 4; i++)
            if (Length(dip - overlay.Corners[i]) <= HitRadiusDip) return corners[i];
        return Inside(overlay.Corners, dip) ? SourceHandle.Move : SourceHandle.None;
    }

    /// <summary>Left button press: starts a gesture when it hits the selected source or its handles.</summary>
    public bool PointerPressed(Point dip, KeyModifiers modifiers)
    {
        CommitWheel();
        if (_gesture is not null) return true;
        var handle = HitTest(dip, modifiers);
        if (handle == SourceHandle.None || Selected is not { } source) return false;
        var canvas = _project.Project.Canvas;
        _gesture = new Gesture(handle, source.Id, source.Transform, _viewport.ScreenToCanvas(dip), CentrePx(canvas, source),
            _project.BeginEdit());
        _viewport.BeginInteraction();
        return true;
    }

    public bool PointerMoved(Point dip, KeyModifiers modifiers)
    {
        if (_gesture is not { } g) return false;
        g.Last = dip;
        if (_project.Project.Sources.FirstOrDefault(s => s.Id == g.Id) is not { } source)
        {
            Finish(cancel: true);
            return true;
        }
        var canvas = _project.Project.Canvas;
        var p = _viewport.ScreenToCanvas(dip);
        var next = g.Handle switch
        {
            SourceHandle.Move => SourceTransformMath.MoveBy(g.Start,
                new RelPoint((p.X - g.StartPx.X) / canvas.LongSidePx, (p.Y - g.StartPx.Y) / canvas.LongSidePx)),
            SourceHandle.Rotate => Rotated(g, p, modifiers.HasFlag(KeyModifiers.Shift)),
            _ => Scaled(g, p),
        };
        if (next is not null && next.IsValid && next != source.Transform)
            _panels.Editor.Apply(proj => ProjectEdits.SetSourceTransform(proj, g.Id, next));
        return true;
    }

    /// <summary>Shift pressed or released during a rotation: re-applies the last position with the new snapping.</summary>
    public void ModifiersChanged(KeyModifiers modifiers)
    {
        if (_gesture is { } g) PointerMoved(g.Last ?? _viewport.CanvasToScreen(g.StartPx), modifiers);
    }

    public bool PointerReleased()
    {
        if (_gesture is null) return false;
        Finish(cancel: false);
        return true;
    }

    bool ICanvasTool.PointerPressed(Point dip, KeyModifiers modifiers, int clickCount) => PointerPressed(dip, modifiers);

    public bool KeyDown(Key key, KeyModifiers modifiers) => false;

    public StandardCursorType? CursorAt(Point dip, KeyModifiers modifiers) => HitTest(dip, modifiers) switch
    {
        SourceHandle.Move => StandardCursorType.SizeAll,
        SourceHandle.ScaleTopLeft => StandardCursorType.TopLeftCorner,
        SourceHandle.ScaleTopRight => StandardCursorType.TopRightCorner,
        SourceHandle.ScaleBottomRight => StandardCursorType.BottomRightCorner,
        SourceHandle.ScaleBottomLeft => StandardCursorType.BottomLeftCorner,
        SourceHandle.Rotate => StandardCursorType.Hand,
        _ => null,
    };

    /// <summary>Outline, corner handles, rotation handle and centre mark of the selected source (theme tokens).</summary>
    public void DrawOverlay(DrawingContext context, CanvasOverlayStyle style)
    {
        if (Overlay() is not { } overlay) return;
        var outline = new PolylineGeometry([.. overlay.Corners, overlay.Corners[0]], isFilled: false);
        foreach (var pen in new[] { style.Halo, style.Line })
        {
            context.DrawGeometry(null, pen, outline);
            context.DrawLine(pen, overlay.RotateStalkBase, overlay.RotateHandle);
        }
        var half = HandleDip / 2;
        foreach (var corner in overlay.Corners)
            context.DrawRectangle(style.Fill, style.Line, new Rect(corner.X - half, corner.Y - half, 2 * half, 2 * half));
        context.DrawEllipse(style.Fill, style.Line, overlay.RotateHandle, half, half);
        context.DrawLine(style.Line, overlay.Centre - new Vector(half, 0), overlay.Centre + new Vector(half, 0));
        context.DrawLine(style.Line, overlay.Centre - new Vector(0, half), overlay.Centre + new Vector(0, half));
    }

    /// <summary>Esc: drops the running drag (the project returns to the gesture start, no undo step).</summary>
    public bool Cancel()
    {
        if (_gesture is null) return false;
        Finish(cancel: true);
        return true;
    }

    /// <summary>Ctrl + wheel: scales the selected source about the cursor. False when there is nothing to scale.</summary>
    public bool Wheel(Point dip, double notches, KeyModifiers modifiers)
    {
        if (!modifiers.HasFlag(KeyModifiers.Control) || notches == 0 || _gesture is not null || Selected is not { } source) return false;
        var canvas = _project.Project.Canvas;
        var p = _viewport.ScreenToCanvas(dip);
        var next = SourceTransformMath.ZoomAbout(source.Transform, SourceTransformMath.ToRelative(canvas, p.X, p.Y),
            Math.Pow(WheelScaleStep, notches));
        if (!next.IsValid) return true;
        if (_wheelGroup is null)
        {
            _wheelGroup = _project.BeginSettlingEdit(CommitWheel);
            _viewport.BeginInteraction();
        }
        RestartWheelTimer();
        _project.ContinueSettlingEdit(_wheelGroup,
            () => _panels.Editor.Apply(proj => ProjectEdits.SetSourceTransform(proj, source.Id, next)));
        return true;
    }

    /// <summary>Closes a running Ctrl + wheel gesture (also done <see cref="WheelSettle"/> after the last notch).</summary>
    public void CommitWheel()
    {
        _wheelTimer?.Dispose();
        _wheelTimer = null;
        if (_wheelGroup is not { } group) return;
        _wheelGroup = null;
        _project.EndEdit(group);
        _viewport.EndInteraction();
    }

    /// <summary>Starts the settle pause again on the project clock. A tick of an earlier notch that is already queued on
    /// the UI thread finds a newer notch number and does nothing.</summary>
    private void RestartWheelTimer()
    {
        _wheelTimer?.Dispose();
        var notch = ++_wheelNotch;
        _wheelTimer = _project.Clock.CreateTimer(_ => Dispatcher.UIThread.Post(() =>
        {
            if (notch == _wheelNotch) CommitWheel();
        }, DispatcherPriority.Background), null, WheelSettle, Timeout.InfiniteTimeSpan);
    }

    private SourceTransform Rotated(Gesture g, Point p, bool snap)
    {
        var angle = Math.Atan2(p.Y - g.CentrePx.Y, p.X - g.CentrePx.X);
        g.LastAngle ??= Math.Atan2(g.StartPx.Y - g.CentrePx.Y, g.StartPx.X - g.CentrePx.X);
        var step = angle - g.LastAngle.Value;
        if (step > Math.PI) step -= 2 * Math.PI;
        else if (step < -Math.PI) step += 2 * Math.PI;
        g.TurnedDeg += step * 180.0 / Math.PI; // unwrapped, so turning past 180° keeps going
        g.LastAngle = angle;
        var total = g.Start.RotationDeg + g.TurnedDeg;
        if (snap) total = Math.Round(total / RotationSnapDeg) * RotationSnapDeg;
        var canvas = _project.Project.Canvas;
        var pivot = SourceTransformMath.ToRelative(canvas, g.CentrePx.X, g.CentrePx.Y);
        return SourceTransformMath.RotateAbout(g.Start, pivot, total - g.Start.RotationDeg);
    }

    private SourceTransform? Scaled(Gesture g, Point p)
    {
        var d0 = Length(g.StartPx - g.CentrePx);
        if (d0 < 1e-9) return null;
        var factor = Length(p - g.CentrePx) / d0;
        if (!(factor > 1e-3) || !double.IsFinite(factor)) return null;
        var canvas = _project.Project.Canvas;
        return SourceTransformMath.ZoomAbout(g.Start, SourceTransformMath.ToRelative(canvas, g.CentrePx.X, g.CentrePx.Y), factor);
    }

    private void Finish(bool cancel)
    {
        if (_gesture is not { } g) return;
        _gesture = null;
        _project.EndEdit(g.Group, cancel);
        _viewport.EndInteraction();
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private static Point CentrePx(Canvas canvas, Source source) =>
        new(canvas.WidthPx / 2.0 + source.Transform.Offset.X * canvas.LongSidePx,
            canvas.HeightPx / 2.0 + source.Transform.Offset.Y * canvas.LongSidePx);

    private static Point ToPoint((double X, double Y) p) => new(p.X, p.Y);

    private static double Length(Vector v) => Math.Sqrt(v.X * v.X + v.Y * v.Y);

    /// <summary>Point inside a convex quadrilateral (either winding).</summary>
    private static bool Inside(Point[] quad, Point p)
    {
        int sign = 0;
        for (var i = 0; i < quad.Length; i++)
        {
            var a = quad[i];
            var b = quad[(i + 1) % quad.Length];
            var cross = (b.X - a.X) * (p.Y - a.Y) - (b.Y - a.Y) * (p.X - a.X);
            var s = Math.Sign(cross);
            if (s == 0) continue;
            if (sign == 0) sign = s;
            else if (s != sign) return false;
        }
        return true;
    }

    private void OnProjectChanged(object? sender, ProjectChangedEventArgs e) => Changed?.Invoke(this, EventArgs.Empty);

    private void OnPanelsPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(PanelsViewModel.SelectedSourceId)) return;
        if (_gesture is { } g && _panels.SelectedSourceId != g.Id) Finish(cancel: false);
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _panels.PropertyChanged -= OnPanelsPropertyChanged;
        _project.ProjectChanged -= OnProjectChanged;
        Finish(cancel: false);
        CommitWheel();
    }

    private sealed class Gesture(SourceHandle handle, SourceId id, SourceTransform start, Point startPx, Point centrePx, EditGroup group)
    {
        public SourceHandle Handle { get; } = handle;
        public SourceId Id { get; } = id;
        public SourceTransform Start { get; } = start;
        public Point StartPx { get; } = startPx;
        public Point CentrePx { get; } = centrePx;
        public EditGroup Group { get; } = group;
        public Point? Last { get; set; }
        public double? LastAngle { get; set; }
        public double TurnedDeg { get; set; }
    }
}
