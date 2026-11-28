using Avalonia;
using Avalonia.Input;
using Avalonia.Media;

namespace PhotoWeaving.App.CanvasView;

/// <summary>
/// A tool of the canvas (Select, Curve, later Brush): gets the left button, the wheel with modifiers and the keys while
/// the canvas has the focus, and draws its overlay over the preview. Pan (middle button, Space + drag) and plain wheel
/// zoom stay with the canvas. A drag runs inside <see cref="ICanvasViewport.BeginInteraction"/>/<see cref="ICanvasViewport.EndInteraction"/>.
/// </summary>
public interface ICanvasTool : IDisposable
{
    /// <summary>The overlay changed; the canvas redraws.</summary>
    event EventHandler? Changed;

    bool IsDragging { get; }

    /// <summary>Left button press; <paramref name="clickCount"/> 2 = double click. True when the tool took it.</summary>
    bool PointerPressed(Point dip, KeyModifiers modifiers, int clickCount);

    bool PointerMoved(Point dip, KeyModifiers modifiers);

    bool PointerReleased();

    /// <summary>The gesture ends without a release (pointer capture lost, tool switched); by default as a release.</summary>
    bool Interrupt() => PointerReleased();

    /// <summary>Esc: drops the running drag (no undo step).</summary>
    bool Cancel();

    /// <summary>A modifier key changed during a drag.</summary>
    void ModifiersChanged(KeyModifiers modifiers);

    /// <summary>Wheel with modifiers; false leaves it to the view zoom.</summary>
    bool Wheel(Point dip, double notches, KeyModifiers modifiers);

    /// <summary>Ends a wheel gesture of the tool (Ctrl released).</summary>
    void CommitWheel();

    /// <summary>Key pressed while the canvas has the focus and no drag runs.</summary>
    bool KeyDown(Key key, KeyModifiers modifiers);

    /// <summary>Cursor over <paramref name="dip"/>; null = the default arrow.</summary>
    StandardCursorType? CursorAt(Point dip, KeyModifiers modifiers);

    /// <summary>The pointer left the canvas (no drag running).</summary>
    void PointerExited() { }

    void DrawOverlay(DrawingContext context, CanvasOverlayStyle style);
}

/// <summary>Brushes of tool overlays from the theme tokens (UI0): accent line with a dark halo, light handle fill and outline, error colour.</summary>
public sealed class CanvasOverlayStyle(Color accent, Color fill, Color halo, Color error)
{
    public IBrush Accent { get; } = new SolidColorBrush(accent);
    public IBrush Wash { get; } = new SolidColorBrush(accent, 0.3);
    public IBrush Fill { get; } = new SolidColorBrush(fill);
    public IBrush Error { get; } = new SolidColorBrush(error);
    public Pen Halo { get; } = new(new SolidColorBrush(halo, 0.6), 3);
    public Pen Line { get; } = new(new SolidColorBrush(accent), 1);
    public Pen FillLine { get; } = new(new SolidColorBrush(fill), 1);
    public Pen ErrorLine { get; } = new(new SolidColorBrush(error), 2);
}
