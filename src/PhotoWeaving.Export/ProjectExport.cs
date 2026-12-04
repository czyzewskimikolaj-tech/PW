using PhotoWeaving.Export.Sources;
using PhotoWeaving.Core.Model;
using PhotoWeaving.Imaging.Export;
using PhotoWeaving.Imaging.Sources;

namespace PhotoWeaving.Export;

/// <summary>Export of the open project: its sources service, the targets and the knobs of <see cref="Exporter"/>.</summary>
public sealed record ProjectExportRequest(Project Project, ProjectSources Sources, IReadOnlyList<ExportTarget> Targets)
{
    /// <summary>The .pweave file, protected from being overwritten.</summary>
    public string? ProjectFilePath { get; init; }

    public ExportOptions Options { get; init; } = ExportOptions.Default;

    /// <summary>Budget of <see cref="SourceTileCache"/> for this export.</summary>
    public long SourceTileCacheBytes { get; init; } = SourceTileCache.DefaultCapacityBytes;

    /// <summary>Tile renderer; null = <see cref="ShaderTileRenderer"/>.</summary>
    public TileRendererFactory? Renderer { get; init; }

    /// <summary>
    /// Rectangle of the canvas exported instead of the whole canvas, at full resolution (render of a fragment, measurement
    /// on a part of the canvas). Target sizes are relative to it. Needs every source <see cref="SourceStage.Ready"/>.
    /// </summary>
    public Core.Geometry.TileRect? Region { get; init; }
}

/// <summary>
/// Project → files: one render of the canvas from level 0 of the source pyramids feeds the full-resolution
/// target and every downscaled one. 16-bit targets make the render float32. Source files are never
/// written: their paths are protected targets. While some source works on the proxy only, outputs up
/// to <see cref="ExportReadiness.MaxLongSidePx"/> are rendered from the proxies at the size of the largest target;
/// larger ones are blocked (<see cref="ExportBlockReason.FullResolutionUnavailable"/>), and a source without a proxy
/// blocks everything (<see cref="ExportBlockReason.SourceWithoutProxy"/>).
/// </summary>
public static class ProjectExport
{
    /// <summary>State of the request's sources now (<see cref="ProjectSources.Current"/>).</summary>
    public static ExportReadiness Readiness(ProjectExportRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var project = request.Project;
        return ExportReadiness.From(request.Sources.Current, project.Sources.Select(s => s.Id), project.Canvas.LongSidePx);
    }

    /// <summary>Every block of the request (sources, formats, paths, disk), against the canvas size; nothing is rendered.</summary>
    public static IReadOnlyList<ExportBlock> Check(ProjectExportRequest request, ExportReadiness? readiness = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        readiness ??= Readiness(request);
        var canvas = request.Project.Canvas;
        if (request.Region is { } region)
        {
            if (region.X < 0 || region.Y < 0 || region.Width < 1 || region.Height < 1
                || region.X + region.Width > canvas.WidthPx || region.Y + region.Height > canvas.HeightPx)
                throw new ArgumentOutOfRangeException(nameof(request), region, "Region outside the canvas.");
            if (!readiness.FullResolutionAllowed)
                return request.Targets.Select((_, i) => new ExportBlock(i, ExportBlockReason.FullResolutionUnavailable)).ToList();
        }

        var (w, h) = request.Region is { } r ? (r.Width, r.Height) : (canvas.WidthPx, canvas.HeightPx);
        return ExportChecks.Check(Job(request, new CanvasSize(w, h, request.Project.ColorSpace)) with { Readiness = readiness });
    }

    /// <exception cref="ExportBlockedException">See <see cref="Check"/>.</exception>
    /// <exception cref="SourcesNotReadyException">A source lost its pyramid or proxy between the check and the render.</exception>
    public static ExportResult Run(ProjectExportRequest request, IProgress<double>? progress = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var project = request.Project;
        var readiness = Readiness(request);
        var blocks = Check(request, readiness);
        if (blocks.Count > 0) throw new ExportBlockedException(blocks);

        var format = ProjectRender.FormatFor(request.Targets);
        var cache = new SourceTileCache(request.SourceTileCacheBytes);
        try
        {
            ProjectTileSource source;
            if (readiness.FullResolutionAllowed)
            {
                source = ProjectRender.FromPyramids(project, request.Sources, format, cache, request.Renderer);
            }
            else
            {
                var canvas = project.Canvas;
                var longest = request.Targets.Max(t => Math.Max(ExportChecks.OutputSize(canvas.WidthPx, canvas.HeightPx, t).Width,
                    ExportChecks.OutputSize(canvas.WidthPx, canvas.HeightPx, t).Height));
                source = ProjectRender.FromProxies(project, request.Sources, longest, format, cache, request.Renderer);
            }

            using (source)
            {
                var targets = readiness.FullResolutionAllowed ? request.Targets : request.Targets.Select(t => Rescaled(t, project.Canvas, source)).ToList();
                ITileSource frame = request.Region is { } region ? new RegionTileSource(source, region) : source;
                var job = Job(request, frame) with { Targets = targets, Readiness = readiness };
                return Exporter.Run(job, progress, cancellationToken);
            }
        }
        finally
        {
            cache.Clear();
        }
    }

    /// <summary>A target of the canvas expressed on the reduced proxy frame: the same output size.</summary>
    private static ExportTarget Rescaled(ExportTarget target, Canvas canvas, ITileSource frame)
    {
        var (w, h) = ExportChecks.OutputSize(canvas.WidthPx, canvas.HeightPx, target);
        var side = Math.Max(w, h);
        return target with { LongSide = side == Math.Max(frame.Width, frame.Height) ? null : side };
    }

    private static ExportJob Job(ProjectExportRequest request, ITileSource source) =>
        new(source, request.Targets)
        {
            ProjectFilePath = request.ProjectFilePath,
            SourcePaths = request.Project.Sources.Select(s => s.File.Path).ToList(),
            Options = request.Options,
        };

    /// <summary>A rectangle of another source, with its own origin.</summary>
    private sealed class RegionTileSource(ITileSource inner, Core.Geometry.TileRect region) : ITileSource
    {
        public int Width => region.Width;
        public int Height => region.Height;
        public int TileSize => inner.TileSize;
        public TilePixelFormat PixelFormat => inner.PixelFormat;
        public WorkingColorSpace ColorSpace => inner.ColorSpace;

        public void RenderTile(Core.Geometry.TileRect rect, Span<byte> destination, int strideBytes, CancellationToken cancellationToken) =>
            inner.RenderTile(rect with { X = rect.X + region.X, Y = rect.Y + region.Y }, destination, strideBytes, cancellationToken);
    }

    /// <summary>Dimensions-only source for <see cref="Check"/>.</summary>
    private sealed class CanvasSize(int width, int height, WorkingColorSpace space) : ITileSource
    {
        public int Width => width;
        public int Height => height;
        public int TileSize => Core.Geometry.TilePlan.BaseTileSize;
        public TilePixelFormat PixelFormat => TilePixelFormat.Rgba8Premultiplied;
        public WorkingColorSpace ColorSpace => space;

        public void RenderTile(Core.Geometry.TileRect rect, Span<byte> destination, int strideBytes, CancellationToken cancellationToken) =>
            throw new NotSupportedException("Checks only.");
    }
}
