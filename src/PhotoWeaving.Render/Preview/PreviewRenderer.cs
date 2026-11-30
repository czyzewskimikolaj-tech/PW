using System.Diagnostics;
using PhotoWeaving.Core.Geometry;
using PhotoWeaving.Core.Model;
using PhotoWeaving.Core.Weave;
using PhotoWeaving.Render.Sources;
using PhotoWeaving.Render.Textures;
using PhotoWeaving.Render.Tiles;
using SkiaSharp;

namespace PhotoWeaving.Render.Preview;

/// <summary>What changed between two scenes passed to <see cref="PreviewRenderer.SetScene"/>.</summary>
[Flags]
public enum PreviewChange
{
    None = 0,
    /// <summary>A source image instance was added, replaced or removed: only its texture is rebuilt.</summary>
    SourcePixels = 1,
    /// <summary>Source list or placement (transform, size): shader scene rebuilt, textures and order map kept.</summary>
    SourceTransform = 2,
    /// <summary>Strip sets or pair patterns: order map tiles of the changed pairs re-baked.</summary>
    Sets = 4,
    /// <summary>Manual over/under overrides: only their order map texels re-baked.</summary>
    Overrides = 8,
    /// <summary>Single Bézier strips.</summary>
    Beziers = 16,
    /// <summary>Background, shadow, working colour space.</summary>
    Appearance = 32,
    /// <summary>Canvas size.</summary>
    Canvas = 64,
}

/// <summary>Caps and workers of <see cref="PreviewRenderer"/>.</summary>
public sealed record PreviewOptions
{
    /// <summary>Cell of the frame grid with one shader variant: the export's variant block, so the same cells exceed the SkSL limit.</summary>
    public int CellSize { get; init; } = CpuTileRenderer.DefaultVariantBlock;

    /// <summary>Longest frame side; beyond it the frame is rendered at this size and magnified (deep zoom).</summary>
    public int MaxFrameLongSide { get; init; } = 32_768;

    /// <summary>Frames (zoom × render scale) kept per project version: motion scale and full scale.</summary>
    public int CachedFrames { get; init; } = 2;

    public int MaxCachedCells { get; init; } = 2048;

    /// <summary>Reference results kept per frame (128² RGBA8 = 64 KB each).</summary>
    public int MaxReferenceCells { get; init; } = 1024;

    /// <summary>Bézier layer atlases kept per frame, in bytes.</summary>
    public long MaxLayerBytes { get; init; } = 128L << 20;

    public int ReferenceWorkers { get; init; } = Math.Max(1, Environment.ProcessorCount / 2);

    /// <summary>
    /// Threads of all background reference renders together while <see cref="PreviewRenderer.InMotion"/> (each piece on
    /// one thread), so that they leave the cores to the motion frames; at rest each piece runs on all cores. 0: no limit
    /// (motion renders references like rest).
    /// </summary>
    public int MotionReferenceThreads { get; init; } = 1;

    /// <summary>
    /// Cells of a frame built per render while <see cref="PreviewRenderer.InMotion"/>; the rest show their placeholder
    /// and are built in the next renders (<see cref="PreviewFrame.DeferredCells"/>). Building a cell whose shader with
    /// shadow is over the SkSL limit takes 7–25 ms of the render thread, and a pan brings a row of them at once.
    /// The budget does not apply to a render that applies a new scene: a tool that edits the project on every move
    /// (a Bézier node, a source crop) would otherwise show stale content for the whole drag. 0: no limit.
    /// </summary>
    public int MotionNewCellsPerFrame { get; init; } = 1;

    /// <summary>
    /// Whether a render while <see cref="PreviewRenderer.InMotion"/> may draw a piece whose shader program the renderer
    /// has not drawn before. A GPU driver compiles each new program on its first draw, blocking the render thread for up
    /// to seconds (3.4–4.2 s for one program on an Intel HD 520 with D3D11), and a dragged source crop gives the cells
    /// its edge crosses new variants. False: in motion such a piece is computed by the reference renderer in the
    /// background, and its cell is built again with the shader at rest.
    /// </summary>
    public bool NewProgramsInMotion { get; init; } = true;

    /// <summary>
    /// Whether a render at rest draws a piece whose shader program is new only in a frame that shows nothing new. True:
    /// at rest such a piece is also computed by the reference renderer in the background
    /// (<see cref="PreviewFrame.NewProgramCells"/>), and once a render at rest has shown the frame complete (no
    /// placeholder), the next render at rest of the same scene draws the cells waiting for one of these programs with
    /// the shader, so the driver's compile delays a frame whose image matches the one already on screen; one new
    /// program per render, so motion can resume between compiles. False: a render at rest draws new programs at once.
    /// </summary>
    public bool NewProgramsAfterCompleteFrame { get; init; }

    /// <summary>
    /// Longest SkSL program a piece may be drawn with; a longer piece is computed by the reference renderer in the
    /// background, like a piece over Skia's own limit. Null: Skia's limit only (raster surfaces). A GPU driver compiles
    /// each new program on its first draw, blocking the render thread, and the compile time grows steeply with length.
    /// </summary>
    public int? MaxShaderSkslLength { get; init; }

    /// <summary>
    /// <see cref="MaxShaderSkslLength"/> for GPU surfaces, measured on an Intel HD 520 with D3D11. Programs without
    /// Bézier strips (up to 21 KB, with shadow) compiled in 0.07–4.8 s each. A scene with two Bézier strips and no
    /// shadow needed 44 different programs of 39–72 KB (3–8 s each where timed), and with all of them on the GPU it
    /// showed no frame for over 600 s; with shadow some Bézier programs reach 355–900 KB. With this cap the full preview
    /// frame of four measured scenes came within 8.5–26 s; longer pieces are drawn by the reference renderer.
    /// </summary>
    public const int GpuShaderSkslLength = 40 * 1024;
}

/// <summary>Counters of <see cref="PreviewRenderer"/> (diagnostics and tests).</summary>
public readonly record struct PreviewStats(long Frames, long SourceUploads, long OrderMapUpdates, long FrameStates, long PieceBuilds,
    long LayerBakes, long ReferenceJobs, int CachedCells, long TextureBytes, long SurfaceAllocations);

/// <summary>
/// The canvas preview : the weave shader of the current project drawn for a pan/zoom view
/// from the sources' proxies, on a GPU (<see cref="GRContext"/>) or raster surface, at a render scale (1.0 at rest,
/// lower in motion; the output then has that fraction of the viewport's pixels and is magnified on drawing).
/// <list type="bullet">
/// <item><b>Caching:</b> source textures (one per source, uploaded once, rebuilt only when that source's image instance
/// changes), the order map (updated in place per changed pair or override), and per frame (zoom × scale, up to
/// <see cref="PreviewOptions.CachedFrames"/>) the shader of every 128 px cell, its variant compiled once (shared by SkSL
/// text across versions). Panning draws cached cells; a project change rebuilds the cell shaders lazily.</item>
/// <item><b>Over the SkSL limit</b> (Skia's, or <see cref="PreviewOptions.MaxShaderSkslLength"/>): such cells are computed by the reference renderer in the background
/// at the frame's resolution and composited when ready (<see cref="ReferenceCellsCompleted"/>). Until then the cell shows
/// the last frame's image of that canvas area (before the change, resampled to the current frame), and
/// where there is none, the project background colour (transparent background:
/// transparent, the caller's checkerboard shows).</item>
/// <item><b>Threads:</b> <see cref="SetScene"/> from any thread; rendering on one thread with the GPU context current.</item>
/// </list>
/// </summary>
public sealed class PreviewRenderer : IDisposable
{
    private readonly GRContext? _gpu;
    private readonly PreviewOptions _options;
    private readonly object _sceneLock = new();
    private readonly Dictionary<SourceId, PreviewSourceTexture> _textures = new();
    private readonly List<PreviewFrameState> _frames = new();
    private readonly BezierBakePool _bakePool = new();
    private readonly HashSet<UInt128> _programs = new();
    private readonly PreviewReferenceJobs _jobs;
    private readonly SKPaint _paint = new() { BlendMode = SKBlendMode.Src };
    private readonly SKPaint _clear = new() { BlendMode = SKBlendMode.Clear };
    private readonly SKPaint _image = new() { BlendMode = SKBlendMode.Src };
    private readonly SKPaint _blit = new();
    private readonly SKPaint _fill = new() { BlendMode = SKBlendMode.Src };

    private Project? _pendingProject;
    private IReadOnlyDictionary<SourceId, ISourceImage>? _pendingSources;
    private Project? _requestedProject;
    private IReadOnlyDictionary<SourceId, ISourceImage> _requestedSources = new Dictionary<SourceId, ISourceImage>();

    private Project? _project;
    private IReadOnlyDictionary<SourceId, ISourceImage> _sources = new Dictionary<SourceId, ISourceImage>();
    private OrderMap? _orderMap;
    private OrderMapTexture? _orderTexture;
    private SKSurface? _surface;
    private SKImageInfo _surfaceInfo;
    private FrameMap _surfaceMap;
    // The previous frame's image, kept (by swapping surfaces) while the scene has reference or deferred pieces or the view
    // moves: placeholder source.
    private SKSurface? _back;
    private SKImageInfo _backInfo;
    private FrameMap _backMap;
    private bool _lastHadReference;
    /// <summary>The last render was at rest, complete and had pieces waiting for a new program: its view and scale.</summary>
    private (PreviewView View, double Scale)? _completeWithNewPrograms;
    /// <summary>The canvas changed: the previous image no longer maps to it and must not feed placeholders.</summary>
    private bool _dropPrevious;
    private long _stamp;
    private long _sourceUploads, _orderUpdates, _frameStates, _retiredBuilds, _retiredBakes, _surfaces;
    private bool _disposed;

    /// <param name="gpu">GPU context of the target canvas (null: raster). Textures and surfaces live on it.</param>
    public PreviewRenderer(GRContext? gpu = null, PreviewOptions? options = null)
    {
        _gpu = gpu;
        _options = options ?? new PreviewOptions();
        ArgumentOutOfRangeException.ThrowIfLessThan(_options.CellSize, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(_options.CachedFrames, 1);
        ArgumentOutOfRangeException.ThrowIfNegative(_options.MotionReferenceThreads);
        ArgumentOutOfRangeException.ThrowIfNegative(_options.MotionNewCellsPerFrame);
        var workers = Math.Max(1, _options.ReferenceWorkers);
        _jobs = new PreviewReferenceJobs(workers, _options.MotionReferenceThreads > 0 ? _options.MotionReferenceThreads : workers,
            () => ReferenceCellsCompleted?.Invoke(this, EventArgs.Empty));
    }

    /// <summary>
    /// The view is moving (pan, zoom, a tool drag): background reference renders are limited to
    /// <see cref="PreviewOptions.MotionReferenceThreads"/> threads until it is set back to false.
    /// </summary>
    public bool InMotion
    {
        get => _inMotion;
        set
        {
            _inMotion = value;
            _jobs.Throttled = value && _options.MotionReferenceThreads > 0;
        }
    }

    private bool _inMotion;

    /// <summary>Background reference renders are limited now (diagnostics and tests).</summary>
    internal bool ReferenceThrottled => _jobs.Throttled;

    /// <summary>A background reference piece finished (raised on a worker thread): render again to show it.</summary>
    public event EventHandler? ReferenceCellsCompleted;

    /// <summary>Frame states kept now (diagnostics and tests).</summary>
    internal IReadOnlyList<PreviewFrameState> FrameStates => _frames;

    /// <summary>Bézier bake buffers allocated so far (shared by all frames of the preview).</summary>
    internal int BakeBuffersCreated => _bakePool.Created;

    /// <summary>Bézier bake buffers kept free for the next bake.</summary>
    internal int BakeBuffersFree => _bakePool.FreeCount;

    /// <summary>Reference pieces queued or running.</summary>
    public int PendingReferenceCells => _jobs.Pending;

    /// <summary>The last failure of a background reference piece (the piece keeps its placeholder).</summary>
    public Exception? LastReferenceError => _jobs.LastError;

    public PreviewStats Stats
    {
        get
        {
            long builds = _retiredBuilds, bakes = _retiredBakes;
            var cells = 0;
            foreach (var f in _frames)
            {
                builds += f.Builds;
                bakes += f.LayerBakes;
                cells += f.CachedCells;
            }
            return new PreviewStats(_stamp, _sourceUploads, _orderUpdates, _frameStates, builds, bakes, _jobs.Done, cells,
                _textures.Values.Sum(t => t.Bytes), _surfaces);
        }
    }

    /// <summary>
    /// The project and the pixels of its sources (proxies; missing sources render transparent) for the next render.
    /// Returns what changed against the previous call; unchanged parts keep their caches.
    /// </summary>
    public PreviewChange SetScene(Project project, IReadOnlyDictionary<SourceId, ISourceImage> sources)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(sources);
        lock (_sceneLock)
        {
            var change = Diff(_requestedProject, _requestedSources, project, sources);
            _requestedProject = project;
            if (change != PreviewChange.None)
            {
                // a snapshot: the caller may reuse its dictionary
                _requestedSources = new Dictionary<SourceId, ISourceImage>(sources);
                _pendingProject = project;
                _pendingSources = _requestedSources;
            }
            return change;
        }
    }

    private static PreviewChange Diff(Project? old, IReadOnlyDictionary<SourceId, ISourceImage> oldSources, Project p,
        IReadOnlyDictionary<SourceId, ISourceImage> sources)
    {
        var c = PreviewChange.None;
        if (oldSources.Count != sources.Count || sources.Any(s => !oldSources.TryGetValue(s.Key, out var o) || !ReferenceEquals(o, s.Value)))
            c |= PreviewChange.SourcePixels;
        if (old is null) return c | PreviewChange.SourceTransform | PreviewChange.Sets | PreviewChange.Overrides | PreviewChange.Beziers
            | PreviewChange.Appearance | PreviewChange.Canvas;
        if (ReferenceEquals(old, p)) return c;
        if (!old.Sources.Equals(p.Sources)) c |= PreviewChange.SourceTransform;
        if (!old.StripSets.Equals(p.StripSets) || !old.PairPatterns.Equals(p.PairPatterns)) c |= PreviewChange.Sets;
        if (!old.Overrides.Equals(p.Overrides)) c |= PreviewChange.Overrides;
        if (!old.BezierStrips.Equals(p.BezierStrips)) c |= PreviewChange.Beziers;
        if (old.Background != p.Background || old.Shadow != p.Shadow || old.ColorSpace != p.ColorSpace) c |= PreviewChange.Appearance;
        if (old.Canvas != p.Canvas) c |= PreviewChange.Canvas;
        return c;
    }

    /// <summary>Renders <paramref name="view"/> at <paramref name="renderScale"/> into the preview's surface (see <see cref="Draw"/>).</summary>
    public PreviewFrame RenderFrame(PreviewView view, double renderScale = 1.0)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        view.Validate();
        if (!(double.IsFinite(renderScale) && renderScale > 0 && renderScale <= 4))
            throw new ArgumentOutOfRangeException(nameof(renderScale), renderScale, "Render scale must be in (0, 4].");
        var clock = Stopwatch.StartNew();
        var sceneChanged = ApplyScene();
        var project = _project ?? throw new InvalidOperationException("No scene: call SetScene first.");
        var stamp = ++_stamp;

        var canvas = project.Canvas;
        var canvasLong = Math.Max(canvas.WidthPx, canvas.HeightPx);
        var longSide = (int)Math.Clamp(Math.Round(canvasLong * view.Zoom * renderScale), 1, _options.MaxFrameLongSide);
        var frame = canvas.WidthPx >= canvas.HeightPx
            ? new PixelFrame(longSide, (int)Math.Max(1, Math.Round((double)canvas.HeightPx * longSide / canvas.WidthPx)))
            : new PixelFrame((int)Math.Max(1, Math.Round((double)canvas.WidthPx * longSide / canvas.HeightPx)), longSide);
        var k = longSide / (canvasLong * view.Zoom); // frame px per screen px
        var x0 = (int)Math.Floor(-view.PanX * k + 1e-9);
        var y0 = (int)Math.Floor(-view.PanY * k + 1e-9);
        var x1 = (int)Math.Ceiling((view.ViewportWidth - view.PanX) * k - 1e-9);
        var y1 = (int)Math.Ceiling((view.ViewportHeight - view.PanY) * k - 1e-9);
        int width = Math.Max(1, x1 - x0), height = Math.Max(1, y1 - y0);
        int cx0 = Math.Clamp(x0, 0, frame.WidthPx), cy0 = Math.Clamp(y0, 0, frame.HeightPx);
        int cx1 = Math.Clamp(x0 + width, 0, frame.WidthPx), cy1 = Math.Clamp(y0 + height, 0, frame.HeightPx);
        var content = new TileRect(cx0, cy0, Math.Max(0, cx1 - cx0), Math.Max(0, cy1 - cy0));
        var map = new FrameMap((double)longSide / canvasLong, x0, y0, content);

        // in motion the previous image feeds the placeholders even when the frame before had no reference piece
        var keepPrevious = _lastHadReference || InMotion;
        if (keepPrevious && _surface is not null)
        {
            (_surface, _back) = (_back, _surface);
            (_surfaceInfo, _backInfo) = (_backInfo, _surfaceInfo);
            (_surfaceMap, _backMap) = (_backMap, _surfaceMap);
        }
        if (_dropPrevious)
        {
            _backMap = default;
            _dropPrevious = false;
        }
        using var previous = keepPrevious && _back is not null && _backMap.Valid ? _back.Snapshot() : null;
        var surface = Surface(width, height);
        var target = surface.Canvas;
        target.ResetMatrix();
        target.Save();
        target.ClipRect(SKRect.Create(width, height));
        if (content.Width > 0 && content.Height > 0)
            target.ClipRect(SKRect.Create(content.X - x0, content.Y - y0, content.Width, content.Height), SKClipOperation.Difference);
        target.Clear(SKColors.Transparent);
        target.Restore();

        int visible = 0, pending = 0, reference = 0, failed = 0, deferred = 0, newPrograms = 0;
        var compile = !InMotion && !sceneChanged && _completeWithNewPrograms == (view, renderScale);
        var budget = InMotion && !sceneChanged && _options.MotionNewCellsPerFrame > 0 ? _options.MotionNewCellsPerFrame : int.MaxValue;
        IReadOnlyList<SourceId> below = [];
        if (content.Width > 0 && content.Height > 0)
        {
            var state = FrameState(project, frame);
            state.LastUsed = stamp;
            state.NewProgramAllowance = compile ? 1 : 0;
            below = state.SourcesBelowFrameResolution;
            var s = _options.CellSize;
            for (var cy = content.Y / s * s; cy < content.Y + content.Height; cy += s)
                for (var cx = content.X / s * s; cx < content.X + content.Width; cx += s)
                {
                    visible++;
                    if (!state.HasCell(cx, cy) && budget-- <= 0)
                    {
                        deferred++;
                        DrawPending(target, project.Background, SKRect.Create(cx - x0, cy - y0,
                            Math.Min(s, frame.WidthPx - cx), Math.Min(s, frame.HeightPx - cy)), previous, map);
                        continue;
                    }
                    var cell = state.CellAt(cx, cy, stamp, InMotion);
                    foreach (var piece in cell.Pieces)
                    {
                        var r = piece.Rect;
                        if (piece.Shader is { } shader)
                        {
                            _paint.Shader = shader;
                            target.SetMatrix(SKMatrix.CreateTranslation(piece.Anchor.X - x0, piece.Anchor.Y - y0));
                            target.DrawRect(r.X - piece.Anchor.X, r.Y - piece.Anchor.Y, r.Width, r.Height, _paint);
                            continue;
                        }
                        reference++;
                        if (piece.NewProgram is not null) newPrograms++;
                        target.SetMatrix(SKMatrix.Identity);
                        var image = state.ReferenceImage(r, stamp, out var request, out var broken);
                        if (image is not null)
                            target.DrawImage(image, r.X - x0, r.Y - y0, _image);
                        else
                        {
                            if (broken) failed++;
                            else pending++;
                            DrawPending(target, project.Background, SKRect.Create(r.X - x0, r.Y - y0, r.Width, r.Height),
                                previous, map);
                            if (request) _jobs.Enqueue(state, r);
                        }
                    }
                }
            _paint.Shader = null;
            target.ResetMatrix();
            state.NewProgramAllowance = 0;
            state.Trim(stamp);
        }

        _surfaceMap = map;
        _completeWithNewPrograms = _options.NewProgramsAfterCompleteFrame && !InMotion && pending == 0 && deferred == 0 && newPrograms > 0
            ? (view, renderScale) : null;
        _lastHadReference = reference > 0 || deferred > 0 || InMotion;
        if (!_lastHadReference && _back is not null)
        {
            _back.Dispose();
            _back = null;
            _backMap = default;
        }
        var destination = SKRect.Create((float)(view.PanX + x0 / k), (float)(view.PanY + y0 / k), (float)(width / k), (float)(height / k));
        return new PreviewFrame(frame, k, x0, y0, width, height, content, destination, visible, pending, reference, below,
            clock.Elapsed.TotalMilliseconds, failed, deferred, newPrograms);
    }

    /// <summary>
    /// Placeholder of a piece still computed in the background (destination <paramref name="cell"/> in image px of the
    /// frame mapped by <paramref name="current"/>): the background colour (cleared when transparent), then the same
    /// canvas area of <paramref name="previous"/> resampled from its frame mapping, where the previous frame had content
    /// (the last image of the cell, at first the background).
    /// </summary>
    private void DrawPending(SKCanvas target, Background background, SKRect cell, SKImage? previous, FrameMap current)
    {
        if (background.IsTransparent) target.DrawRect(cell, _clear);
        else
        {
            // Output pixels are encoded in the working space, as is the background colour.
            _fill.Color = new SKColor(background.Color.R, background.Color.G, background.Color.B);
            target.DrawRect(cell, _fill);
        }
        if (previous is null) return;
        // current image px u -> canvas px (X0 + u) / S -> previous image px i = (X0 + u) S' / S - X0'
        var m = _backMap;
        var s = m.Scale / current.Scale;
        var tx = current.X0 * s - m.X0;
        var ty = current.Y0 * s - m.Y0;
        var had = m.Content;
        target.Save();
        target.ClipRect(cell);
        target.ClipRect(SKRect.Create((float)((had.X - m.X0 - tx) / s), (float)((had.Y - m.Y0 - ty) / s),
            (float)(had.Width / s), (float)(had.Height / s)));
        target.SetMatrix(SKMatrix.CreateScaleTranslation((float)(1 / s), (float)(1 / s), (float)(-tx / s), (float)(-ty / s)));
        target.DrawImage(previous, 0, 0, new SKSamplingOptions(SKFilterMode.Linear), _blit);
        target.Restore();
    }

    /// <summary>Draws the image of <paramref name="frame"/> (the last <see cref="RenderFrame"/>) at its destination, magnified with bilinear filtering.</summary>
    public void Draw(SKCanvas target, PreviewFrame frame)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(frame);
        var surface = _surface ?? throw new InvalidOperationException("Nothing rendered yet.");
        using var image = surface.Snapshot();
        var sampling = frame.Scale == 1 ? new SKSamplingOptions(SKFilterMode.Nearest) : new SKSamplingOptions(SKFilterMode.Linear);
        target.DrawImage(image, SKRect.Create(frame.Width, frame.Height), frame.Destination, sampling, _blit);
    }

    /// <summary><see cref="RenderFrame"/> and <see cref="Draw"/>.</summary>
    public PreviewFrame Render(SKCanvas target, PreviewView view, double renderScale = 1.0)
    {
        var frame = RenderFrame(view, renderScale);
        Draw(target, frame);
        return frame;
    }

    /// <summary>Copies the image of <paramref name="frame"/> (the last render): packed rows, RGBA 8 bit premultiplied.</summary>
    public unsafe void ReadPixels(PreviewFrame frame, Span<byte> destination)
    {
        ArgumentNullException.ThrowIfNull(frame);
        var surface = _surface ?? throw new InvalidOperationException("Nothing rendered yet.");
        var info = new SKImageInfo(frame.Width, frame.Height, SKColorType.Rgba8888, SKAlphaType.Premul);
        if (destination.Length < info.BytesSize) throw new ArgumentException("Destination too small.", nameof(destination));
        fixed (byte* p = destination)
            if (!surface.ReadPixels(info, (IntPtr)p, info.RowBytes, 0, 0))
                throw new InvalidOperationException("Reading preview pixels failed.");
    }

    /// <summary>Completes when no background reference piece is queued or running.</summary>
    public Task WhenReferenceIdle() => _jobs.WhenIdle();

    private SKSurface Surface(int width, int height)
    {
        var have = _surfaceInfo;
        var fits = _surface is not null && width <= have.Width && height <= have.Height;
        if (fits && (long)width * height * 8 >= (long)have.Width * have.Height) return _surface!;
        _surface?.Dispose();
        _surfaceInfo = new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Premul);
        _surface = (_gpu is null ? SKSurface.Create(_surfaceInfo) : SKSurface.Create(_gpu, false, _surfaceInfo))
            ?? throw new InvalidOperationException($"Preview surface {width}x{height} failed.");
        _surfaces++;
        return _surface;
    }

    private PreviewFrameState FrameState(Project project, PixelFrame frame)
    {
        foreach (var f in _frames)
            if (f.Frame == frame) return f;
        while (_frames.Count >= _options.CachedFrames)
        {
            var oldest = _frames.MinBy(f => f.LastUsed)!;
            Retire(oldest);
        }
        var state = new PreviewFrameState(project, _sources, frame, _orderTexture!,
            _textures, _options, _bakePool, _programs);
        _frames.Add(state);
        _frameStates++;
        return state;
    }

    private void Retire(PreviewFrameState state)
    {
        _frames.Remove(state);
        _retiredBuilds += state.Builds;
        _retiredBakes += state.LayerBakes;
        state.Dispose();
    }

    /// <summary>Applies the scene of the last <see cref="SetScene"/> that changed it; false when there was none.</summary>
    private bool ApplyScene()
    {
        Project? project;
        IReadOnlyDictionary<SourceId, ISourceImage>? sources;
        lock (_sceneLock)
        {
            (project, sources) = (_pendingProject, _pendingSources);
            (_pendingProject, _pendingSources) = (null, null);
        }
        if (project is null || sources is null) return false;

        foreach (var f in _frames.ToArray()) Retire(f);
        if (project.BezierStrips.Count == 0) _bakePool.Clear(); // about 92 MiB per buffer
        if (_project is not null && _project.Canvas != project.Canvas) _dropPrevious = true;

        foreach (var id in _textures.Keys.ToArray())
            if (!sources.TryGetValue(id, out var image) || !ReferenceEquals(image, _textures[id].Source)
                || !project.Sources.Any(s => s.Id == id))
            {
                _textures[id].Dispose();
                _textures.Remove(id);
            }
        foreach (var source in project.Sources)
            if (!_textures.ContainsKey(source.Id) && sources.TryGetValue(source.Id, out var image))
            {
                _textures[source.Id] = PreviewSourceTexture.Create(image, _gpu);
                _sourceUploads++;
            }

        if (_orderMap is null)
        {
            _orderMap = OrderMap.Bake(project);
            _orderTexture = new OrderMapTexture(_orderMap);
            _orderUpdates++;
        }
        else if (!ReferenceEquals(_project, project))
        {
            var dirty = _orderMap.Update(project);
            if (dirty.Count > 0)
            {
                _orderTexture!.Update(_orderMap, dirty);
                _orderUpdates++;
            }
        }
        _project = project;
        _sources = sources;
        return true;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        foreach (var f in _frames.ToArray()) Retire(f);
        foreach (var t in _textures.Values) t.Dispose();
        _textures.Clear();
        _orderTexture?.Dispose();
        _surface?.Dispose();
        _back?.Dispose();
        _paint.Dispose();
        _fill.Dispose();
        _clear.Dispose();
        _image.Dispose();
        _blit.Dispose();
    }
}

/// <summary>
/// Image px (u, v) of a preview surface are frame px (X0 + u, Y0 + v), i.e. canvas px ((X0 + u) / Scale, (Y0 + v) / Scale);
/// <see cref="Content"/> is the part inside the canvas, in frame px.
/// </summary>
internal readonly record struct FrameMap(double Scale, int X0, int Y0, TileRect Content)
{
    public bool Valid => Scale > 0;
}
