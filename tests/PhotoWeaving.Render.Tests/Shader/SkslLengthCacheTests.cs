using PhotoWeaving.Core.Collections;
using PhotoWeaving.Core.Geometry;
using PhotoWeaving.Core.Model;
using PhotoWeaving.Render.Shader;
using PhotoWeaving.Render.Tests.Scenes;
using PhotoWeaving.Render.Tiles;

namespace PhotoWeaving.Render.Tests.Shader;

/// <summary>SkSL lengths shared by the shaders of successive project versions (<see cref="WeaveSksl.SceneKey"/>).</summary>
public class SkslLengthCacheTests
{
    [Fact]
    public void Moved_bezier_geometry_keeps_the_scene_key_and_every_variant_sksl()
    {
        var a = Scene(shift: 0);
        var b = Scene(shift: 0.05);
        using var sa = WeaveShader.Create(a.Project, a.Sources);
        using var sb = WeaveShader.Create(b.Project, b.Sources);

        Assert.Equal(sa.SkslSceneKey, sb.SkslSceneKey);
        var variants = Variants(sa).Concat(Variants(sb)).Distinct().ToArray();
        Assert.Contains(variants, v => v.BezierLayers > 0);
        foreach (var v in variants)
        {
            Assert.Equal(sa.Sksl(v), sb.Sksl(v));
            Assert.Equal(sb.Sksl(v).Length, sb.SkslLength(v));
        }
    }

    [Fact]
    public void Scene_with_other_sksl_gets_another_key_and_its_own_lengths()
    {
        var a = Scene(shift: 0);
        var b = a.With(p => ProjectEdits.SetColorSpace(p, WorkingColorSpace.AdobeRgb));
        var c = Scene(shift: 0, sourceOffset: 1);
        using var sa = WeaveShader.Create(a.Project, a.Sources);
        using var sb = WeaveShader.Create(b.Project, b.Sources);
        using var sc = WeaveShader.Create(c.Project, c.Sources);

        Assert.Equal(3, new[] { sa.SkslSceneKey, sb.SkslSceneKey, sc.SkslSceneKey }.Distinct().Count());
        var variants = Variants(sa).Distinct().ToArray();
        foreach (var v in variants) _ = sa.SkslLength(v);
        Assert.All(variants, v => Assert.NotEqual(sa.Sksl(v).Length, sb.Sksl(v).Length));
        foreach (var v in variants)
        {
            Assert.Equal(sb.Sksl(v).Length, sb.SkslLength(v));
            Assert.Equal(sc.Sksl(v).Length, sc.SkslLength(v));
        }
    }

    /// <summary>Two straight sets and three Bézier strips, the strips shifted by <paramref name="shift"/> (canvas fraction).</summary>
    private static RenderScene Scene(double shift, int sourceOffset = 0) =>
        RenderScenes.StraightAngled().With(p =>
        {
            var sources = p.Sources.Select(s => s.Id).ToArray();
            for (var k = 0; k < 3; k++)
            {
                var angle = Math.PI * k / 3;
                double dx = 0.4 * Math.Cos(angle), dy = 0.4 * Math.Sin(angle);
                var path = new BezierPath(ValueList<RelPoint>.From(
                    [new(-dx + shift, -dy), new(-dx / 3, -dy / 3 + shift), new(dx / 3, dy / 3), new(dx, dy - shift)]));
                p = ProjectEdits.AddBezierStrip(p, new RelLength(0.02), sources[(k + sourceOffset) % sources.Length], out _, path);
            }
            return p;
        });

    /// <summary>Block variants with Bézier layers of the whole frame, as the preview cells and the CPU tiles build them.</summary>
    private static List<ShaderVariant> Variants(WeaveShader shader)
    {
        var variants = new List<ShaderVariant>();
        var owned = new List<IDisposable>();
        try
        {
            foreach (var (piece, tile) in shader.Pieces(new TileRect(0, 0, RenderScenes.Width, RenderScenes.Height)))
            {
                var tv = shader.VariantFor(piece);
                var layers = shader.BakeLayers(piece, tile, owned);
                var crops = shader.Crops(piece, tv, owned) with { Layers = layers };
                foreach (var block in CpuTileRenderer.Tiles(piece, CpuTileRenderer.DefaultVariantBlock))
                    variants.Add(shader.WithLayers(shader.VariantFor(block, tv, crops), block, layers));
            }
        }
        finally
        {
            for (var i = owned.Count - 1; i >= 0; i--) owned[i].Dispose();
        }
        return variants;
    }
}
