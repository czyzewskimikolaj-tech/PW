using PhotoWeaving.Cli.Export;
using PhotoWeaving.Core.Geometry;
using PhotoWeaving.Core.Model;
using PhotoWeaving.Imaging.Export;
using PhotoWeaving.Imaging.Sources;
using PhotoWeaving.Render.Reference;
using PhotoWeaving.Render.Tests.Scenes;
using Xunit.Abstractions;

namespace PhotoWeaving.Cli.Tests;

/// <summary>
/// An export downscaled to the proxy size (full-resolution render from pyramid level 0,
/// box filter) against the render of the same frame from the proxies: mean ΔE2000 ≤ 1, p99 ≤ 3, excluding a 2 px band
/// at strip, source and alpha edges.
/// </summary>
public sealed class ProxySizeExportTests(ITestOutputHelper output)
{
    private const double EdgeBandPx = 2;
    private const int SourceWidth = 5120, SourceHeight = 2560; // proxies 2560 × 1280: half the source resolution
    private const int CanvasWidth = 640, CanvasHeight = 426, ProxySide = 320;
    private const double Zoom = (double)SourceWidth / CanvasWidth; // 1 canvas px = 1 source px, as a 1:1 export of a photo
    private static readonly (int X, int Y) AlphaCut = (4800, 1300);

    [Fact]
    public void Export_downscaled_to_proxy_size_matches_the_render_from_proxies()
    {
        using var dir = new TempDir();
        var pa = TestImages.Write(dir.File("a.tif"), SourceWidth, SourceHeight, period: 24);
        var pb = TestImages.Write(dir.File("b.tif"), SourceWidth, SourceHeight, alpha: true, seed: 5, period: 24, alphaCutFrom: AlphaCut);
        using var f = new ProjectFixture(dir, CanvasWidth, CanvasHeight);
        // a: rotated, fills the canvas (bilinear between source pixels); b: right edge at canvas x 512, alpha cut-out
        // from canvas (192, 297).
        var a = f.AddSource(pa, SourceWidth, SourceHeight, new SourceTransform(RelPoint.Zero, Zoom, 5));
        var b = f.AddSource(pb, SourceWidth, SourceHeight, new SourceTransform(new RelPoint(-3.7, 0.1), Zoom, 0));
        f.WovenScene(a, b);
        f.WaitAll(SourceStage.Ready);

        var path = dir.File("proxy-size.png");
        var result = ProjectExport.Run(new ProjectExportRequest(f.Project, f.Sources, [new ExportTarget(path, ExportFormat.Png, LongSide: ProxySide)]));
        var exported = Decoded.Load(path);
        int w = exported.Width, h = exported.Height;
        Assert.Equal((ProxySide, CanvasHeight / 2), (w, h));
        Assert.Equal(4, exported.Bands);

        using var proxy = ProjectRender.FromProxies(f.Project, f.Sources, ProxySide, TilePixelFormat.Rgba8Premultiplied);
        Assert.Equal((w, h), (proxy.Width, proxy.Height));
        var preview = new byte[w * h * 4];
        proxy.RenderTile(new TileRect(0, 0, w, h), preview, w * 4, CancellationToken.None);

        var frame = new PixelFrame(w, h);
        var layouts = f.Project.StripSets.Select(s => StripSetLayout.Create(s, frame)).ToArray();
        double toCanvas = (double)CanvasWidth / w;
        var toSource = f.Project.Sources.Select(s => (Source: s, Map: Framing.SourceToCanvas(f.Project.Canvas, s).Inverse(),
            FramePxPerSourcePx: Framing.PixelMagnification(f.Project.Canvas, s) / toCanvas)).ToArray();
        var curve = TransferCurve.For(f.Project.ColorSpace);
        var differences = new List<double>();
        int excludedStrip = 0, excludedSource = 0, excludedAlpha = 0;
        for (var y = 0; y < h; y++)
            for (var x = 0; x < w; x++)
            {
                double px = x + 0.5, py = y + 0.5;
                if (layouts.Any(l => Math.Abs(l.Hit(px, py).SignedDistancePx) < EdgeBandPx))
                {
                    excludedStrip++;
                    continue;
                }

                var nearSource = false;
                var nearAlpha = false;
                foreach (var (source, map, k) in toSource)
                {
                    var (u, v) = map.Apply(px * toCanvas, py * toCanvas);
                    nearSource |= RectEdgeDistance(u, v, 0, 0, source.WidthPx, source.HeightPx) * k < EdgeBandPx;
                    if (source.Id == b)
                        nearAlpha |= RectEdgeDistance(u, v, AlphaCut.X, AlphaCut.Y, double.PositiveInfinity, double.PositiveInfinity) * k < EdgeBandPx;
                }

                if (nearSource || nearAlpha)
                {
                    if (nearSource) excludedSource++;
                    else excludedAlpha++;
                    continue;
                }

                var o = (y * w + x) * 4;
                Assert.Equal(255, exported.Samples[o + 3]);
                Assert.Equal(255, preview[o + 3]);
                differences.Add(ColorDifference.DeltaE2000(Lab(curve, exported.Samples[o], exported.Samples[o + 1], exported.Samples[o + 2]),
                    Lab(curve, preview[o], preview[o + 1], preview[o + 2])));
            }

        Assert.True(differences.Count > w * h / 2, $"only {differences.Count} of {w * h} pixels compared");
        Assert.True(excludedSource > 0 && excludedAlpha > 0, $"source edge {excludedSource}, alpha edge {excludedAlpha} px: the scene must show both");
        differences.Sort();
        var mean = differences.Average();
        var p99 = differences[(int)Math.Ceiling(0.99 * differences.Count) - 1];
        output.WriteLine($"proxy-size export vs proxy render: mean ΔE2000 {mean:F3}, p99 {p99:F3}, max {differences[^1]:F3}; " +
            $"{differences.Count} px compared, excluded strip {excludedStrip}, source {excludedSource}, alpha {excludedAlpha}; " +
            $"export {result.Elapsed.TotalSeconds:F1} s");
        Assert.True(mean <= 1 && p99 <= 3, $"mean ΔE2000 {mean:F3}, p99 {p99:F3}, max {differences[^1]:F3}");
    }

    /// <summary>Distance from (u, v) to the border of the rectangle [x0, x1] × [y0, y1], inside or outside.</summary>
    private static double RectEdgeDistance(double u, double v, double x0, double y0, double x1, double y1)
    {
        double dx = Math.Max(x0 - u, u - x1), dy = Math.Max(y0 - v, v - y1);
        if (dx <= 0 && dy <= 0) return -Math.Max(dx, dy);
        return Math.Sqrt(Math.Pow(Math.Max(dx, 0), 2) + Math.Pow(Math.Max(dy, 0), 2));
    }

    private static ColorDifference.Lab Lab(TransferCurve curve, int r, int g, int b) =>
        ColorDifference.FromLinearSrgb(curve.ToLinear(r / 255.0), curve.ToLinear(g / 255.0), curve.ToLinear(b / 255.0));
}
