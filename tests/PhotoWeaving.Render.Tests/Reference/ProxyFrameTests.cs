using PhotoWeaving.Core.Geometry;
using PhotoWeaving.Core.Weave;
using PhotoWeaving.Render.Reference;
using PhotoWeaving.Render.Sources;
using PhotoWeaving.Render.Tests.Scenes;

namespace PhotoWeaving.Render.Tests.Reference;

/// <summary>
/// Frame ≠ canvas: the same project rendered on a half-size frame from half-size proxy sources matches the full render
/// reduced 2× (mean ΔE2000 ≤ 1, p99 ≤ 3, excluding a 2 px band at strip and source edges).
/// </summary>
public class ProxyFrameTests
{
    private const double EdgeBandPx = 2;

    [Fact]
    public void Ciede2000_matches_published_test_pairs()
    {
        // Sharma, Wu, Dalal (2005), table 1: pairs 1, 7, 17, 25
        (double[] A, double[] B, double E)[] pairs =
        [
            ([50, 2.6772, -79.7751], [50, 0, -82.7485], 2.0425),
            ([50, 0, 0], [50, -1, 2], 2.3669),
            ([50, 2.5, 0], [73, 25, -18], 27.1492),
            ([60.2574, -34.0099, 36.2677], [60.4626, -34.1751, 39.4387], 1.2644),
        ];
        foreach (var (a, b, e) in pairs)
            Assert.Equal(e, ColorDifference.DeltaE2000(new(a[0], a[1], a[2]), new(b[0], b[1], b[2])), 4);
    }

    // Scenes whose sources fill the frame and have no alpha: their only source edge is the frame border.
    [Theory]
    [InlineData(nameof(RenderScenes.StraightAngled))]
    [InlineData(nameof(RenderScenes.Guide))]
    [InlineData(nameof(RenderScenes.ThreeBeziersWithSet))]
    [InlineData(nameof(RenderScenes.FourSets))]
    public void Proxy_frame_matches_the_reduced_full_render(string name)
    {
        var scene = RenderScenes.All().Single(s => s.Name == name);
        int w = RenderScenes.Width / 2, h = RenderScenes.Height / 2;
        var frame = new PixelFrame(w, h);
        var proxies = scene.Sources.ToDictionary(kv => kv.Key, kv => (ISourceImage)SyntheticSources.Downscale2x(kv.Value));
        var proxy = ReferenceRenderer.Create(scene.Project, proxies, frame);
        Assert.Equal(frame, proxy.Frame);
        var small = proxy.RenderF32(new TileRect(0, 0, w, h));
        var full = scene.Renderer().RenderF32(new TileRect(0, 0, RenderScenes.Width, RenderScenes.Height));
        var curve = TransferCurve.For(scene.Project.ColorSpace);

        var layouts = scene.Project.StripSets.Select(s => StripSetLayout.Create(s, frame)).ToArray();
        var beziers = WeaveScene.Create(scene.Project, frame).BezierIndex;
        var differences = new List<double>();
        for (var y = 0; y < h; y++)
            for (var x = 0; x < w; x++)
            {
                double px = x + 0.5, py = y + 0.5;
                if (px < EdgeBandPx || py < EdgeBandPx || w - px < EdgeBandPx || h - py < EdgeBandPx) continue;
                if (layouts.Any(l => Math.Abs(l.Hit(px, py).SignedDistancePx) < EdgeBandPx)) continue;
                if (beziers.Query(px, py).Any(hit => Math.Abs(hit.SignedDistancePx) < EdgeBandPx)) continue;

                var p = Linear(small, (y * w + x) * 4, curve);
                var q = Rgba.Transparent;
                for (var k = 0; k < 4; k++)
                    q += Linear(full, ((2 * y + k / 2) * RenderScenes.Width + 2 * x + k % 2) * 4, curve).Scale(0.25);
                Assert.Equal(q.A, p.A, 3);
                differences.Add(ColorDifference.DeltaE2000(
                    ColorDifference.FromLinearSrgb(p.R, p.G, p.B), ColorDifference.FromLinearSrgb(q.R, q.G, q.B)));
            }

        Assert.True(differences.Count > 1000, $"only {differences.Count} pixels compared");
        differences.Sort();
        var mean = differences.Average();
        var p99 = differences[(int)Math.Ceiling(0.99 * differences.Count) - 1];
        Assert.True(mean <= 1 && p99 <= 3, $"{name}: mean ΔE2000 {mean:F3}, p99 {p99:F3}, max {differences[^1]:F3}");
    }

    /// <summary>Encoded premultiplied pixel to linear premultiplied (opaque scenes: alpha 1).</summary>
    private static Rgba Linear(float[] image, int o, TransferCurve curve)
    {
        double a = image[o + 3];
        if (a <= 0) return Rgba.Transparent;
        return new Rgba(curve.ToLinear(image[o] / a) * a, curve.ToLinear(image[o + 1] / a) * a, curve.ToLinear(image[o + 2] / a) * a, a);
    }
}
