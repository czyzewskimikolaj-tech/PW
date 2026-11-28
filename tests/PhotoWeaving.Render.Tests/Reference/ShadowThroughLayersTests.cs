using PhotoWeaving.Core.Geometry;
using PhotoWeaving.Core.Model;
using PhotoWeaving.Render.Reference;
using PhotoWeaving.Render.Tests.Scenes;

namespace PhotoWeaving.Render.Tests.Reference;

/// <summary>The shadow falls on every lower layer in proportion to its alpha, also through a transparent intermediate layer.</summary>
public class ShadowThroughLayersTests
{
    private const int W = 128, H = 96;
    private const double Opacity = 0.7;
    private static readonly (double R, double G, double B) BottomColor = (0.8, 0.6, 0.4);

    // Bottom B and middle M: the same horizontal Bézier band (rows 16–80); M is transparent in rows < 48 and has alpha
    // 0.5 below. Top T: vertical strip x ∈ [57.6, 70.4], shadow offset 4 px right, blur 0.64 px (within the limit of
    // half T's width). Column 72 is outside T and fully inside T's shadow (mask = opacity).
    private static (RenderScene Scene, BezierStripId Bottom, BezierStripId Middle) Build(bool top, bool middle, WorkingColorSpace space)
    {
        var builder = new SceneBuilder(W, H);
        var bottomSource = builder.Source(SyntheticSources.Create(W, H, SyntheticSources.Flat(BottomColor.R, BottomColor.G, BottomColor.B)));
        var middleSource = builder.Source(SyntheticSources.Create(W, H, (_, y) => (0.2, 0.5, 0.9, y < H / 2 ? 0 : 0.5)));
        var topSource = builder.Source(SyntheticSources.Create(W, H, SyntheticSources.Flat(0.1, 0.9, 0.2)));
        builder.Background(255, 255, 255).Shadow(0.64 / W, Opacity, 4.0 / W, 0).Edit(p => ProjectEdits.SetColorSpace(p, space));
        var b = builder.Bezier(0.5, bottomSource, (-0.6, 0), (-0.2, 0), (0.2, 0), (0.6, 0));
        var m = middle ? builder.Bezier(0.5, middleSource, (-0.6, 0), (-0.2, 0), (0.2, 0), (0.6, 0)) : default;
        if (top) builder.Bezier(0.1, topSource, (0, -0.6), (0, -0.2), (0, 0.2), (0, 0.6));
        return (builder.Build($"shadow-layers-{top}-{middle}-{space}"), b, m);
    }

    private static Rgba LayerColor(PixelBreakdown p, BezierStripId id) =>
        p.Layers.Single(l => l.Primary == StripRef.OfBezier(id)).Color;

    [Theory]
    [InlineData(WorkingColorSpace.Srgb)]
    [InlineData(WorkingColorSpace.AdobeRgb)]
    public void Shadow_reaches_lower_layer_through_transparent_middle_layer_in_proportion_to_alpha(WorkingColorSpace space)
    {
        var (lit, bottom, middle) = Build(top: true, middle: true, space);
        var (unlit, _, _) = Build(top: false, middle: true, space);
        var (noMiddle, _, _) = Build(top: true, middle: false, space);
        var (noMiddleUnlit, _, _) = Build(top: false, middle: false, space);
        const int x = 72;

        foreach (var y in new[] { 30, 66 })
        {
            var a = lit.Renderer().Explain(x, y);
            var u = unlit.Renderer().Explain(x, y);
            Assert.Equal(3, lit.Renderer().Explain(64, y).Layers.Count); // T on top of M and B
            Assert.Equal([StripRef.OfBezier(bottom), StripRef.OfBezier(middle)], a.Layers.Select(l => l.Primary)); // T does not cover column 72

            // every layer below T: premultiplied colour × (1 − opacity), alpha unchanged
            foreach (var id in new[] { bottom, middle })
            {
                var (s, n) = (LayerColor(a, id), LayerColor(u, id));
                Assert.Equal(n.A, s.A, 12);
                Assert.Equal((1 - Opacity) * n.R, s.R, 12);
                Assert.Equal((1 - Opacity) * n.G, s.G, 12);
                Assert.Equal((1 - Opacity) * n.B, s.B, 12);
            }
            Assert.Equal(y < H / 2 ? 0 : 128 / 255.0, LayerColor(a, middle).A, 9);

            // the bottom layer gets the same shadow with and without the (partly) transparent layer between
            var (bm, bn) = (LayerColor(a, bottom), LayerColor(noMiddle.Renderer().Explain(x, y), bottom));
            var bu = LayerColor(noMiddleUnlit.Renderer().Explain(x, y), bottom);
            Assert.Equal(bm.R / LayerColor(u, bottom).R, bn.R / bu.R, 12);

            // whole pixel: the stack below T darkened uniformly, alpha unchanged
            Assert.Equal((1 - Opacity) * u.LinearResult.R, a.LinearResult.R, 12);
            Assert.Equal(u.LinearResult.A, a.LinearResult.A, 12);
        }

        // where M is transparent the pixel shows B in shadow, in linear light of the working space
        var px = lit.Renderer().RenderF32(new TileRect(x, 30, 1, 1));
        var expected = space == WorkingColorSpace.AdobeRgb
            ? BottomColor.R * Math.Pow(1 - Opacity, 256.0 / 563)
            : TransferCurve.Srgb.ToEncoded((1 - Opacity) * TransferCurve.Srgb.ToLinear(BottomColor.R));
        Assert.Equal(expected, px[0], 5);
        Assert.Equal(1.0, px[3], 6);
    }
}
