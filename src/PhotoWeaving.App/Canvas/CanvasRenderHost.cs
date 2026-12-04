using System.Diagnostics;
using Avalonia;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Rendering.SceneGraph;
using Avalonia.Skia;
using PhotoWeaving.App.Diagnostics;
using PhotoWeaving.Core.Model;
using PhotoWeaving.Render.Preview;
using PhotoWeaving.Render.Sources;
using SkiaSharp;

namespace PhotoWeaving.App.CanvasView;

/// <summary>Colours of the area around the canvas and of the transparency checkerboard (theme tokens).</summary>
internal readonly record struct CanvasChrome(Color Surround, Color CheckerLight, Color CheckerDark, double CheckerDip);

/// <summary>What one frame of the canvas draws: the view in device px, render scale, chrome, device px per DIP.</summary>
internal readonly record struct CanvasDrawRequest(PreviewView? View, double RenderScale, bool InMotion, CanvasChrome Chrome, double Scaling,
    int DevicePixelWidth, int DevicePixelHeight);

/// <summary>Result of one frame (raised on the render thread).</summary>
internal readonly record struct CanvasFrameInfo(double RenderScale, bool InMotion, int PendingCells, double FrameMilliseconds, bool Gpu,
    string? Error, int DeferredCells = 0, int NewProgramCells = 0);

/// <summary>
/// Render-thread side of <see cref="PreviewCanvas"/>: owns the <see cref="PreviewRenderer"/>, created on the first frame
/// with the GPU context of Avalonia's Skia lease (raster when there is none, e.g. <c>--software</c>) and recreated when the
/// context changes. The scene is handed over under a lock and applied on the render thread.
/// </summary>
/// <param name="dump">Writes the first complete full-scale frame with its CPU render (diagnostics); null: off.</param>
internal sealed class CanvasRenderHost(PreviewFrameDump? dump = null) : IDisposable
{
    private readonly object _lock = new();
    private readonly object _drawLock = new();
    private Project? _project;
    private IReadOnlyDictionary<SourceId, ISourceImage> _sources = new Dictionary<SourceId, ISourceImage>();
    private long _version, _applied = -1;
    private PreviewRenderer? _renderer;
    private GRContext? _context;
    private SKShader? _checker;
    private CanvasChrome _checkerFor;
    private double _checkerScaling;
    private bool _disposed;
    private volatile int _gpuState; // 0 = no frame yet, 1 = raster, 2 = GPU
    private bool _compileNext;

    /// <summary>Whether the last draw had a GRContext; null before the first draw.</summary>
    public bool? UsesGpu => _gpuState switch { 1 => false, 2 => true, _ => null };

    /// <summary>A frame was drawn (render thread).</summary>
    public event Action<CanvasFrameInfo>? FrameRendered;

    /// <summary>Background reference pieces finished: draw again to show them (worker thread).</summary>
    public event Action? ReferenceCompleted;

    public void SetScene(Project? project, IReadOnlyDictionary<SourceId, ISourceImage> sources)
    {
        lock (_lock)
        {
            _project = project;
            _sources = sources;
            _version++;
        }
    }

    /// <summary>The custom draw operation of one frame.</summary>
    public ICustomDrawOperation Operation(Rect bounds, CanvasDrawRequest request) => new DrawOperation(this, bounds, request);

    internal void Draw(SKCanvas canvas, GRContext? gpu, CanvasDrawRequest request)
    {
        lock (_drawLock)
        {
            if (_disposed)
            {
                ReleaseRenderer(); // on the render thread: also safe for GPU resources
                return;
            }
            DrawLocked(canvas, gpu, request);
        }
    }

    private void DrawLocked(SKCanvas canvas, GRContext? gpu, CanvasDrawRequest request)
    {
        var clock = Stopwatch.StartNew();
        canvas.Save();
        try
        {
            canvas.Scale((float)(1 / request.Scaling));
            using (var surround = new SKPaint { Color = ToSk(request.Chrome.Surround) })
                canvas.DrawRect(0, 0, request.DevicePixelWidth, request.DevicePixelHeight, surround);

            Project? project;
            IReadOnlyDictionary<SourceId, ISourceImage> sources;
            long version;
            lock (_lock) (project, sources, version) = (_project, _sources, _version);
            if (project is null || request.View is not { } view) return;

            var renderer = Renderer(gpu);
            if (version != _applied)
            {
                renderer.SetScene(project, sources);
                _applied = version;
            }
            renderer.InMotion = request.InMotion;
            canvas.ClipRect(SKRect.Create(view.ViewportWidth, view.ViewportHeight));
            if (project.Background.IsTransparent) DrawChecker(canvas, view, project.Canvas, request);
            var frame = renderer.Render(canvas, view, request.RenderScale);
            dump?.Offer(renderer, frame, request.RenderScale, request.InMotion, project, sources, gpu);
            // frame time = CPU + GPU, with the compile of a new program in the frame after a complete one
            if (gpu is not null && (request.InMotion || _compileNext)) gpu.Flush(true, true);
            // complete at rest: the next frame compiles a waiting program behind the image already shown
            _compileNext = !request.InMotion && frame.PendingCells == 0 && frame.DeferredCells == 0 && frame.NewProgramCells > 0;
            if (frame.DeferredCells > 0 || _compileNext) ReferenceCompleted?.Invoke(); // deferred: the rest of the new cells in the next frame
            FrameRendered?.Invoke(new CanvasFrameInfo(request.RenderScale, request.InMotion, frame.PendingCells,
                clock.Elapsed.TotalMilliseconds, gpu is not null, ReferenceError(frame, renderer.LastReferenceError), frame.DeferredCells,
                frame.NewProgramCells));
        }
        catch (Exception e)
        {
            Trace.TraceError($"Canvas preview: {e}");
            FrameRendered?.Invoke(new CanvasFrameInfo(request.RenderScale, request.InMotion, 0, clock.Elapsed.TotalMilliseconds,
                gpu is not null, ErrorText(e)));
        }
        finally
        {
            canvas.Restore();
        }
    }

    /// <summary>Error of a frame with pieces whose background reference render failed; null when none failed.</summary>
    internal static string? ReferenceError(PreviewFrame frame, Exception? lastReferenceError) =>
        frame.FailedCells > 0 && lastReferenceError is { } e ? ErrorText(e) : null;

    private static string ErrorText(Exception e) => e.GetType().Name + ": " + e.Message;

    private PreviewRenderer Renderer(GRContext? gpu)
    {
        if (_renderer is not null && ReferenceEquals(gpu, _context)) return _renderer;
        ReleaseRenderer();
        _context = gpu;
        _renderer = new PreviewRenderer(gpu, gpu is null ? null : new PreviewOptions
        {
            MaxShaderSkslLength = PreviewOptions.GpuShaderSkslLength,
            NewProgramsInMotion = false,
            NewProgramsAfterCompleteFrame = true,
        });
        _renderer.ReferenceCellsCompleted += OnReferenceCompleted;
        _applied = -1;
        return _renderer;
    }

    private void OnReferenceCompleted(object? sender, EventArgs e) => ReferenceCompleted?.Invoke();

    /// <summary>Checkerboard under the canvas rectangle, anchored to the view (does not move with panning).</summary>
    private void DrawChecker(SKCanvas canvas, PreviewView view, PhotoWeaving.Core.Model.Canvas size, CanvasDrawRequest request)
    {
        if (_checker is null || _checkerFor != request.Chrome || _checkerScaling != request.Scaling)
        {
            _checker?.Dispose();
            using var bitmap = new SKBitmap(new SKImageInfo(2, 2, SKColorType.Rgba8888, SKAlphaType.Premul));
            var (light, dark) = (ToSk(request.Chrome.CheckerLight), ToSk(request.Chrome.CheckerDark));
            bitmap.SetPixel(0, 0, light);
            bitmap.SetPixel(1, 1, light);
            bitmap.SetPixel(1, 0, dark);
            bitmap.SetPixel(0, 1, dark);
            using var image = SKImage.FromBitmap(bitmap);
            var cell = (float)Math.Max(1, Math.Round(request.Chrome.CheckerDip * request.Scaling));
            _checker = image.ToShader(SKShaderTileMode.Repeat, SKShaderTileMode.Repeat, new SKSamplingOptions(SKFilterMode.Nearest),
                SKMatrix.CreateScale(cell, cell));
            (_checkerFor, _checkerScaling) = (request.Chrome, request.Scaling);
        }
        using var paint = new SKPaint { Shader = _checker };
        canvas.DrawRect(SKRect.Create((float)view.PanX, (float)view.PanY, (float)(size.WidthPx * view.Zoom), (float)(size.HeightPx * view.Zoom)),
            paint);
    }

    private static SKColor ToSk(Color c) => new(c.R, c.G, c.B, c.A);

    /// <summary>
    /// Releases the renderer. GPU resources must go on the render thread with the context current, so a GPU renderer is
    /// released at the next frame of a host that still draws or at process exit (one canvas per window).
    /// </summary>
    public void Dispose()
    {
        lock (_drawLock)
        {
            _disposed = true;
            if (_context is null) ReleaseRenderer();
        }
    }

    private void ReleaseRenderer()
    {
        if (_renderer is not null)
        {
            _renderer.ReferenceCellsCompleted -= OnReferenceCompleted;
            _renderer.Dispose();
            _renderer = null;
        }
        _checker?.Dispose();
        _checker = null;
    }

    private sealed class DrawOperation(CanvasRenderHost host, Rect bounds, CanvasDrawRequest request) : ICustomDrawOperation
    {
        public Rect Bounds => bounds;

        public bool HitTest(Point p) => bounds.Contains(p);

        public bool Equals(ICustomDrawOperation? other) => false;

        public void Dispose() { }

        public void Render(ImmediateDrawingContext context)
        {
            var feature = context.TryGetFeature<ISkiaSharpApiLeaseFeature>();
            if (feature is null) return;
            using var lease = feature.Lease();
            host._gpuState = lease.GrContext is null ? 1 : 2;
            host.Draw(lease.SkCanvas, lease.GrContext, request);
        }
    }
}
