using PhotoWeaving.Cli.Sources;
using PhotoWeaving.Core.Geometry;
using PhotoWeaving.Core.Model;
using PhotoWeaving.Imaging.Color;
using PhotoWeaving.Imaging.Export;
using PhotoWeaving.Imaging.Import;
using PhotoWeaving.Imaging.Sources;
using PhotoWeaving.Render.Reference;
using PhotoWeaving.Render.Sources;

namespace PhotoWeaving.Cli.Export;

/// <summary>Builds the tile renderer of a frame from source images; the default is <see cref="ShaderTileRenderer"/>.</summary>
public delegate ITileRenderer TileRendererFactory(Project project, IReadOnlyDictionary<SourceId, ISourceImage> sources, PixelFrame frame);

/// <summary>
/// Export tile source of a project (<see cref="ITileSource"/>): a tile renderer over the project's sources converted to
/// the working space. Holds the pyramid leases it was built with until disposed and disposes a disposable renderer. Thread-safe.
/// </summary>
public sealed class ProjectTileSource : ITileSource, IDisposable
{
    private readonly IReadOnlyList<IDisposable> _owned;
    private readonly IReadOnlyList<WorkingSpaceImage> _images;
    private int _disposed;

    internal ProjectTileSource(ITileRenderer renderer, TilePixelFormat format, IReadOnlyList<WorkingSpaceImage> images, IReadOnlyList<IDisposable> owned)
    {
        Renderer = renderer;
        PixelFormat = format;
        _images = images;
        _owned = owned;
    }

    public ITileRenderer Renderer { get; }

    public int Width => Renderer.Frame.WidthPx;

    public int Height => Renderer.Frame.HeightPx;

    public int TileSize => TilePlan.BaseTileSize;

    public TilePixelFormat PixelFormat { get; }

    public WorkingColorSpace ColorSpace => Renderer.ColorSpace;

    /// <summary>Source tiles decoded and converted to the working space so far, over all sources.</summary>
    public long SourceTileConversions => _images.Sum(i => i.Conversions);

    public void RenderTile(TileRect rect, Span<byte> destination, int strideBytes, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (rect.Width > TileSize || rect.Height > TileSize) throw new ArgumentOutOfRangeException(nameof(rect), rect, "Tile larger than TileSize.");
        Renderer.Render(rect, PixelFormat, destination, strideBytes, cancellationToken);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        (Renderer as IDisposable)?.Dispose();
        foreach (var d in _owned) d.Dispose();
    }
}

/// <summary>Creates <see cref="ProjectTileSource"/>s from the sources service of the open project.</summary>
public static class ProjectRender
{
    /// <summary>A render feeding a 16-bit target uses <see cref="TilePixelFormat.RgbaF32Premultiplied"/>.</summary>
    public static TilePixelFormat FormatFor(IEnumerable<ExportTarget> targets) =>
        targets.Any(t => t.BitsPerSample == 16) ? TilePixelFormat.RgbaF32Premultiplied : TilePixelFormat.Rgba8Premultiplied;

    public static ITileRenderer ReferenceRenderer(Project project, IReadOnlyDictionary<SourceId, ISourceImage> sources, PixelFrame frame) =>
        new ReferenceTileRenderer(Render.Reference.ReferenceRenderer.Create(project, sources, frame));

    /// <summary><see cref="ShaderTileRenderer"/>, the default; cells over the SkSL size limit use the reference renderer.</summary>
    public static ITileRenderer ShaderRenderer(Project project, IReadOnlyDictionary<SourceId, ISourceImage> sources, PixelFrame frame) =>
        ShaderTileRenderer.Create(project, sources, frame);

    /// <summary>Frame of the canvas aspect whose longer side is <paramref name="longSidePx"/> (as <see cref="ExportChecks.OutputSize"/>).</summary>
    public static PixelFrame ScaledFrame(Canvas canvas, int longSidePx)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(longSidePx);
        var (w, h) = ExportChecks.OutputSize(canvas.WidthPx, canvas.HeightPx, new ExportTarget("frame", ExportFormat.Png, LongSide: longSidePx));
        return new PixelFrame(w, h);
    }

    /// <summary>
    /// Full-resolution canvas from level 0 of every source's pyramid. Every project source must be
    /// <see cref="SourceStage.Ready"/>; otherwise nothing is held and <see cref="SourcesNotReadyException"/> is thrown.
    /// </summary>
    public static ProjectTileSource FromPyramids(Project project, ProjectSources sources, TilePixelFormat format,
        SourceTileCache? cache = null, TileRendererFactory? renderer = null)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(sources);
        var leases = new List<IDisposable>();
        var images = new Dictionary<SourceId, ISourceImage>();
        var list = new List<WorkingSpaceImage>();
        var missing = new List<SourceId>();
        try
        {
            foreach (var source in project.Sources)
            {
                var lease = sources.AcquirePyramid(source.Id);
                if (lease is null)
                {
                    missing.Add(source.Id);
                    continue;
                }

                leases.Add(lease);
                var info = lease.Reader.Info;
                var transform = SourceColorTransform.Create(info.Profile, info.IsGrayscale, project.ColorSpace);
                var image = new WorkingSpaceImage(new PyramidRawTiles(lease.Reader), transform, 1, 1, cache);
                images[source.Id] = image;
                list.Add(image);
            }

            if (missing.Count > 0) throw new SourcesNotReadyException(missing, fullResolution: true);
            var r = (renderer ?? ShaderRenderer)(project, images, PixelFrame.Of(project.Canvas));
            return new ProjectTileSource(r, format, list, leases);
        }
        catch
        {
            foreach (var l in leases) l.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Reduced frame (longer side <paramref name="longSidePx"/>) from the sources' proxies, for proxy-only export
    /// and the preview comparison. Every source needs a proxy.
    /// </summary>
    public static ProjectTileSource FromProxies(Project project, ProjectSources sources, int longSidePx, TilePixelFormat format,
        SourceTileCache? cache = null, TileRendererFactory? renderer = null)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(sources);
        return FromProxies(project, id => sources.GetProxy(id), longSidePx, format, cache, renderer);
    }

    /// <summary><see cref="FromProxies(Project, ProjectSources, int, TilePixelFormat, SourceTileCache?, TileRendererFactory?)"/> over a proxy lookup.</summary>
    public static ProjectTileSource FromProxies(Project project, Func<SourceId, ProxyImage?> proxies, int longSidePx, TilePixelFormat format,
        SourceTileCache? cache = null, TileRendererFactory? renderer = null)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(proxies);
        var images = new Dictionary<SourceId, ISourceImage>();
        var list = new List<WorkingSpaceImage>();
        var missing = new List<SourceId>();
        foreach (var source in project.Sources)
        {
            if (proxies(source.Id) is not { } proxy)
            {
                missing.Add(source.Id);
                continue;
            }

            var gray = IccMatrixShaper.IsGrayProfile(proxy.Profile.IccBytes.Span);
            var transform = SourceColorTransform.Create(proxy.Profile, gray, project.ColorSpace);
            var image = new WorkingSpaceImage(new ProxyRawTiles(proxy), transform,
                (double)source.WidthPx / proxy.Width, (double)source.HeightPx / proxy.Height, cache);
            images[source.Id] = image;
            list.Add(image);
        }

        if (missing.Count > 0) throw new SourcesNotReadyException(missing, fullResolution: false);
        var r = (renderer ?? ShaderRenderer)(project, images, ScaledFrame(project.Canvas, longSidePx));
        return new ProjectTileSource(r, format, list, []);
    }
}

/// <summary>Some sources cannot be read for the requested render: no ready pyramid (full resolution) or no proxy.</summary>
public sealed class SourcesNotReadyException(IReadOnlyList<SourceId> sources, bool fullResolution)
    : InvalidOperationException((fullResolution ? "No ready pyramid for: " : "No proxy for: ") + string.Join(", ", sources.Select(s => s.Value)))
{
    public IReadOnlyList<SourceId> Sources { get; } = sources;

    public bool FullResolution { get; } = fullResolution;
}
