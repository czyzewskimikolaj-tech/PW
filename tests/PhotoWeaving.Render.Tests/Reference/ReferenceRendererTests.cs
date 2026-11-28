using PhotoWeaving.Core.Geometry;
using PhotoWeaving.Core.Model;
using PhotoWeaving.Core.Weave;
using PhotoWeaving.Render.Reference;
using PhotoWeaving.Render.Sources;
using PhotoWeaving.Render.Tests.Scenes;

namespace PhotoWeaving.Render.Tests.Reference;

/// <summary>Scene lookup and pixel samples shared by the reference tests (classes run in parallel).</summary>
internal static class SceneSampling
{
    public static TheoryData<string> SceneNames() => new(RenderScenes.All().Select(s => s.Name));

    public static RenderScene Scene(string name) => RenderScenes.All().Single(s => s.Name == name);

    /// <summary>Every <paramref name="step"/>-th pixel per row and per column, rows shifted so that columns vary.</summary>
    public static IEnumerable<(int X, int Y)> Samples(int step)
    {
        for (var y = 1; y < RenderScenes.Height; y += step)
            for (var x = (y * 3) % step; x < RenderScenes.Width; x += step)
                yield return (x, y);
    }
}

/// <summary>Coverage weights with the background sum to 1 in every scene.</summary>
public class WeightTests
{
    [Theory, MemberData(nameof(SceneSampling.SceneNames), MemberType = typeof(SceneSampling))]
    public void Weights_with_background_sum_to_one(string name)
    {
        var r = SceneSampling.Scene(name).Renderer();
        foreach (var (x, y) in SceneSampling.Samples(13))
        {
            var b = r.Explain(x, y);
            Assert.All(b.Layers, l => Assert.InRange(l.Weight, 0, 1));
            Assert.Equal(1.0, b.Layers.Sum(l => l.Weight) + b.BackgroundWeight, 12);
        }
    }
}

/// <summary>Layer order of the render equals the Core weave order.</summary>
public class LayerOrderTests
{
    [Theory, MemberData(nameof(SceneSampling.SceneNames), MemberType = typeof(SceneSampling))]
    public void Layer_order_matches_core_where_strips_cover_fully(string name)
    {
        var scene = SceneSampling.Scene(name);
        var r = scene.Renderer();
        var weave = WeaveScene.Create(scene.Project);
        var layouts = scene.Project.StripSets.Select(s => StripSetLayout.Create(s, weave.Frame)).ToArray();
        var checkedPixels = 0;
        foreach (var (x, y) in SceneSampling.Samples(11))
        {
            double px = x + 0.5, py = y + 0.5;
            var covering = weave.CoveringAt(px, py);
            var edge = layouts.Any(l => Math.Abs(l.Hit(px, py).SignedDistancePx) < 0.5)
                || weave.BezierIndex.Query(px, py).Any(h => Math.Abs(h.SignedDistancePx) < 0.5);
            if (edge) continue;
            var expected = weave.StackAt(px, py).Select(l => l.Strip).ToArray();
            Assert.Equal(expected, r.Explain(x, y).Layers.Select(l => l.Primary).ToArray());
            Assert.Equal(covering.Count, expected.Length);
            checkedPixels++;
        }
        Assert.True(checkedPixels > 100);
    }

    [Fact]
    public void Set_lies_between_bezier_strips_somewhere()
    {
        var r = RenderScenes.ThreeBeziersWithSet().Renderer();
        var found = SceneSampling.Samples(3).Any(p =>
        {
            var layers = r.Explain(p.X, p.Y).Layers.Select(l => l.Primary).ToList();
            var set = layers.FindIndex(s => !s.Set.IsBezierStrips);
            return set > 0 && set < layers.Count - 1 && layers.Count >= 3;
        });
        Assert.True(found);
    }
}

/// <summary>Tiles equal the full render byte for byte.</summary>
public class TileSeamTests
{
    [Theory]
    [InlineData(nameof(RenderScenes.ThreeBeziersAlphaEdge))]
    [InlineData(nameof(RenderScenes.FourSets))]
    [InlineData(nameof(RenderScenes.SelfCrossing))]
    public void Tiles_equal_the_full_render_byte_for_byte(string name)
    {
        // Quarter of the frame from its centre to the right and bottom edges (pixels depend only on frame coordinates, so the
        // region stands in for the whole frame); tiles 50×39 leave partial tiles at both region edges.
        var r = SceneSampling.Scene(name).Renderer();
        const int x0 = 192, y0 = 144, w = RenderScenes.Width - x0, h = RenderScenes.Height - y0;
        var full8 = r.Render8(new TileRect(x0, y0, w, h));
        var fullF = r.RenderF32(new TileRect(x0, y0, w, h));
        const int tw = 50, th = 39;
        for (var ty = 0; ty < h; ty += th)
            for (var tx = 0; tx < w; tx += tw)
            {
                var rect = new TileRect(x0 + tx, y0 + ty, Math.Min(tw, w - tx), Math.Min(th, h - ty));
                var t8 = r.Render8(rect);
                var tF = r.RenderF32(rect);
                for (var row = 0; row < rect.Height; row++)
                {
                    var o = ((ty + row) * w + tx) * 4;
                    Assert.True(full8.AsSpan(o, rect.Width * 4).SequenceEqual(t8.AsSpan(row * rect.Width * 4, rect.Width * 4)), $"8 bit {rect} row {row}");
                    Assert.True(fullF.AsSpan(o, rect.Width * 4).SequenceEqual(tF.AsSpan(row * rect.Width * 4, rect.Width * 4)), $"F32 {rect} row {row}");
                }
            }
    }
}

/// <summary>Transparency, empty strip parts and the shadow.</summary>
public class ShadowAndAlphaTests
{
    [Theory]
    [InlineData("empty")]
    [InlineData("outside")]
    public void Transparent_or_outside_part_of_a_strip_neither_covers_nor_casts_shadow(string kind)
    {
        var builder = new SceneBuilder(RenderScenes.Width, RenderScenes.Height);
        var a = builder.Source(SyntheticSources.Create(400, 300, SyntheticSources.Gradient(400, 300, 0)));
        var hidden = kind == "empty"
            ? builder.Source(SyntheticSources.Create(64, 48, SyntheticSources.Empty))
            : builder.Source(SyntheticSources.Create(64, 48, SyntheticSources.Gradient(64, 48, 1)), new SourceTransform(new RelPoint(3, 3), 0.1, 0));
        builder.Background(30, 60, 90).Shadow(0.006, 1.0, 0.006, 0.004);
        builder.Set(new StraightGeometry(20, RelLength.Zero), 0.07, 0.02, a);
        var top = builder.Set(new StraightGeometry(110, RelLength.Zero), 0.06, 0.02, hidden);
        var scene = builder.Build("hidden-" + kind);
        var without = scene.With(p => ProjectEdits.RemoveStripSet(p, top));
        var rect = new TileRect(0, 0, RenderScenes.Width, RenderScenes.Height);
        Assert.Equal(without.Renderer().Render8(rect), scene.Renderer().Render8(rect));
        Assert.Equal(without.Renderer().RenderF32(rect), scene.Renderer().RenderF32(rect));
    }

    [Fact]
    public void Alpha_source_reveals_lower_strip()
    {
        var scene = RenderScenes.ThreeBeziersAlphaEdge();
        var r = scene.Renderer();
        var revealed = SceneSampling.Samples(3).Any(p =>
        {
            var b = r.Explain(p.X, p.Y);
            return b.Layers.Count >= 2 && b.Layers[^1].Color.A < 0.01 && b.Layers[^2].Weight > 0.5;
        });
        Assert.True(revealed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Shadow_never_falls_on_the_background(bool transparent)
    {
        var scene = RenderScenes.StraightAngled();
        if (transparent) scene = scene.With(p => ProjectEdits.SetBackground(p, new Background(true, new ColorRgb8(0, 0, 0))));
        var r = scene.Renderer();
        var bg = scene.Project.Background;
        var bgPixels = 0;
        var image = r.Render8(new TileRect(0, 0, RenderScenes.Width, RenderScenes.Height));
        byte[] expected = transparent ? [0, 0, 0, 0] : [bg.Color.R, bg.Color.G, bg.Color.B, 255];
        // no strip reaches the pixel (coverage ramp 0, as in the renderer's stack); the scene has no Bézier strips
        var layouts = scene.Project.StripSets.Select(s => StripSetLayout.Create(s, r.Frame)).ToArray();
        Assert.Empty(scene.Project.BezierStrips);
        foreach (var (x, y) in SceneSampling.Samples(1))
        {
            if (layouts.Any(l => l.Hit(x + 0.5, y + 0.5).SignedDistancePx > -0.5)) continue;
            bgPixels++;
            Assert.Equal(expected, image.AsSpan((y * RenderScenes.Width + x) * 4, 4).ToArray());
        }
        Assert.True(bgPixels > 100);
    }
}

/// <summary>Geometry, gap, overrides, linear light and sample types on the reference renderer.</summary>
public class ReferenceRendererTests
{
    [Fact]
    public void Strip_distance_equals_core_hit_for_the_nearest_strip()
    {
        foreach (var scene in RenderScenes.All())
            foreach (var set in scene.Project.StripSets)
            {
                var l = StripSetLayout.Create(set, PixelFrame.Of(scene.Project.Canvas));
                foreach (var (x, y) in SceneSampling.Samples(11))
                {
                    var hit = l.Hit(x + 0.5, y + 0.5);
                    var dx = x + 0.5 - l.Frame.CentreX;
                    var dy = y + 0.5 - l.Frame.CentreY;
                    var (g, slope) = l.Centreline.Evaluate(l.Axes.Along(dx, dy));
                    Assert.Equal(hit.SignedDistancePx, ReferenceRenderer.StripDistance(l, l.Axes.Across(dx, dy) - g, slope, hit.Number));
                }
            }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void Gap_zero_with_one_source_hides_the_strip_edge(int setIndex)
    {
        // one set alone, no shadow: the same strips one canvas wide have no strip edge anywhere in the frame
        var full = RenderScenes.GapZeroSameSource();
        var keep = full.Project.StripSets[setIndex].Id;
        var scene = full.With(p => p.StripSets.Where(s => s.Id != keep).Aggregate(
            ProjectEdits.SetShadow(p, p.Shadow with { Enabled = false }), (q, s) => ProjectEdits.RemoveStripSet(q, s.Id)));
        var wide = scene.With(p => ProjectEdits.SetStripSetWidth(p, keep, new RelLength(3)));
        var rect = new TileRect(0, 0, RenderScenes.Width, RenderScenes.Height);
        var a = scene.Renderer().RenderF32(rect);
        var b = wide.Renderer().RenderF32(rect);
        var maxDiff = a.Zip(b, (u, v) => Math.Abs(u - v)).Max();
        Assert.True(maxDiff < 1e-5, $"max difference {maxDiff}");
    }

    [Fact]
    public void Override_changes_the_image_only_around_its_crossing()
    {
        var rect = new TileRect(0, 0, RenderScenes.Width, RenderScenes.Height);
        var before = RenderScenes.StraightAngled().Renderer().Render8(rect);
        var after = RenderScenes.ManualOverride().Renderer().Render8(rect);
        var changed = 0;
        for (var i = 0; i < before.Length; i += 4)
        {
            if (before.AsSpan(i, 4).SequenceEqual(after.AsSpan(i, 4))) continue;
            changed++;
            int x = i / 4 % RenderScenes.Width, y = i / 4 / RenderScenes.Width;
            var d = Math.Sqrt(Math.Pow(x + 0.5 - RenderScenes.Width / 2.0, 2) + Math.Pow(y + 0.5 - RenderScenes.Height / 2.0, 2));
            Assert.True(d < 40, $"pixel ({x}, {y}) changed {d:F1} px from the crossing");
        }
        Assert.True(changed > 100, $"only {changed} pixels changed");
    }

    [Fact]
    public void Blending_is_in_linear_light()
    {
        // half-covered white strip edge over black: linear 0.5, encoded sRGB ≈ 0.735
        var builder = new SceneBuilder(64, 64);
        var white = builder.Source(SyntheticSources.Create(64, 64, SyntheticSources.Flat(1, 1, 1)));
        builder.Background(0, 0, 0);
        builder.Set(new StraightGeometry(0, new RelLength(0.5 / 64)), 10.0 / 64, 20.0 / 64, white);
        var r = builder.Build("linear").Renderer();
        // strip 0 spans y in [27.5, 37.5]: pixel row 27 is half covered
        var px = r.RenderF32(new TileRect(10, 27, 1, 1));
        Assert.Equal(TransferCurve.Srgb.ToEncoded(0.5), px[0], 4);
        Assert.Equal(1.0, px[3], 6);
    }

    [Fact]
    public void Sample_types_and_alpha_modes_render_alike()
    {
        var pattern = SyntheticSources.WithAlpha(SyntheticSources.Gradient(120, 90, 2), 120, 90);
        float[]? first = null;
        foreach (var (type, mode) in new[] { (SourceSampleType.UInt16, SourceAlphaMode.Straight), (SourceSampleType.Float32, SourceAlphaMode.Straight), (SourceSampleType.Float32, SourceAlphaMode.Premultiplied) })
        {
            var builder = new SceneBuilder(96, 72);
            var s = builder.Source(SyntheticSources.Create(120, 90, pattern, type, mode));
            builder.Set(new StraightGeometry(30, RelLength.Zero), 0.2, 0.05, s);
            var img = builder.Build("types").Renderer().RenderF32(new TileRect(0, 0, 96, 72));
            if (first is null) first = img;
            else Assert.True(first.Zip(img, (u, v) => Math.Abs(u - v)).Max() < 1e-4);
        }
    }
}
