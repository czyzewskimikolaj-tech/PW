using PhotoWeaving.Core.Geometry;
using PhotoWeaving.Core.Model;
using SkiaSharp;

namespace PhotoWeaving.Render.Preview;

/// <summary>
/// The canvas view on screen (pan and zoom only): a viewport of <see cref="ViewportWidth"/> × <see cref="ViewportHeight"/>
/// screen px in which canvas pixel (x, y) lies at (<see cref="PanX"/> + x · <see cref="Zoom"/>, <see cref="PanY"/> + y · <see cref="Zoom"/>).
/// </summary>
/// <param name="Zoom">Screen px per canvas px (canvas = <see cref="Canvas"/> at export size).</param>
/// <param name="PanX">Screen x of the canvas' left edge, relative to the viewport's left edge.</param>
/// <param name="PanY">Screen y of the canvas' top edge.</param>
public readonly record struct PreviewView(int ViewportWidth, int ViewportHeight, double Zoom, double PanX, double PanY)
{
    /// <summary>The whole canvas centred in the viewport.</summary>
    public static PreviewView Fit(Canvas canvas, int viewportWidth, int viewportHeight)
    {
        ArgumentNullException.ThrowIfNull(canvas);
        var zoom = Math.Min((double)viewportWidth / canvas.WidthPx, (double)viewportHeight / canvas.HeightPx);
        return new PreviewView(viewportWidth, viewportHeight, zoom,
            (viewportWidth - canvas.WidthPx * zoom) / 2, (viewportHeight - canvas.HeightPx * zoom) / 2);
    }

    public (double X, double Y) ScreenToCanvas(double x, double y) => ((x - PanX) / Zoom, (y - PanY) / Zoom);

    public (double X, double Y) CanvasToScreen(double x, double y) => (PanX + x * Zoom, PanY + y * Zoom);

    /// <summary>This view zoomed by <paramref name="factor"/> about screen point (<paramref name="x"/>, <paramref name="y"/>).</summary>
    public PreviewView ZoomAbout(double factor, double x, double y) =>
        this with { Zoom = Zoom * factor, PanX = x - (x - PanX) * factor, PanY = y - (y - PanY) * factor };

    internal void Validate()
    {
        if (ViewportWidth < 1 || ViewportHeight < 1) throw new ArgumentOutOfRangeException(nameof(ViewportWidth), "Empty viewport.");
        if (!(double.IsFinite(Zoom) && Zoom > 0)) throw new ArgumentOutOfRangeException(nameof(Zoom), Zoom, "Zoom must be positive.");
        if (!double.IsFinite(PanX) || !double.IsFinite(PanY)) throw new ArgumentOutOfRangeException(nameof(PanX), "Pan must be finite.");
    }
}

/// <summary>
/// One rendered preview frame: the canvas rendered on <see cref="Frame"/> (the canvas at <see cref="Scale"/> frame px
/// per screen px, i.e. zoom × render scale), the output image covering frame pixels
/// [<see cref="ImageX"/>, + <see cref="Width"/>) × [<see cref="ImageY"/>, + <see cref="Height"/>) of the viewport,
/// pixels outside the canvas transparent. Output pixels: RGBA 8 bit premultiplied, encoded in the working space.
/// </summary>
/// <param name="Content">Part of the image inside the frame (frame px); empty when the canvas is out of view.</param>
/// <param name="Destination">Where the image lands in the viewport (screen px).</param>
/// <param name="PendingCells">Pieces over the SkSL size limit still computed in the background (drawn as a placeholder).</param>
/// <param name="ReferenceCells">Visible cells drawn from the background reference render.</param>
/// <param name="FailedCells">
/// Pieces whose background reference render failed (<see cref="PreviewRenderer.LastReferenceError"/>): drawn as a placeholder,
/// not retried for this frame and not counted in <paramref name="PendingCells"/>.
/// </param>
/// <param name="DeferredCells">
/// Visible cells not built in this render (<see cref="PreviewOptions.MotionNewCellsPerFrame"/>): drawn as a placeholder,
/// built by the next renders.
/// </param>
/// <param name="NewProgramCells">
/// Visible pieces drawn from the background reference render because their shader program is new to the renderer
/// (<see cref="PreviewOptions.NewProgramsInMotion"/>, <see cref="PreviewOptions.NewProgramsAfterCompleteFrame"/>); at
/// rest the caller renders again once the frame is complete, to draw them with the shader.
/// </param>
/// <param name="SourcesBelowFrameResolution">
/// Sources whose texture has fewer pixels than the frame shows (proxy under-resolved at this zoom): where a later
/// stage loads pyramid tiles after motion stops; passing a finer image in <see cref="PreviewRenderer.SetScene"/>
/// replaces that texture only.
/// </param>
public sealed record PreviewFrame(PixelFrame Frame, double Scale, int ImageX, int ImageY, int Width, int Height, TileRect Content,
    SKRect Destination, int VisibleCells, int PendingCells, int ReferenceCells, IReadOnlyList<SourceId> SourcesBelowFrameResolution,
    double CpuMilliseconds, int FailedCells = 0, int DeferredCells = 0, int NewProgramCells = 0);
