using PhotoWeaving.Core.Collections;
using PhotoWeaving.Core.Geometry;
using PhotoWeaving.Core.Model;
using PhotoWeaving.Render.Shader;
using PhotoWeaving.Render.Tests.Scenes;
using PhotoWeaving.Render.Tiles;
using SkiaSharp;
using Xunit.Abstractions;

namespace PhotoWeaving.Render.Tests.Shader;

/// <summary>
/// SkSL size of the block variants with Bézier layers (as the CPU renderer builds
/// them, 128 px blocks), in % of the Skia limit, and which variants do not compile at all. Measurement, no threshold:
/// the test fails only when nothing was measured.
/// </summary>
public class ShaderBezierSkslSizeTests(ITestOutputHelper output)
{
    private const int Measured = 2;

    public static TheoryData<string> Names() => new(Scenes().Select(s => s.Name));

    private static IEnumerable<RenderScene> Scenes() =>
    [
        RenderScenes.ThreeBeziersWithSet(), RenderScenes.ThreeBeziersAlphaEdge(), RenderScenes.SelfCrossing(),
        ShaderBezierTilingTests.Star(17),
        .. new[] { 4, 6, 8 }.SelectMany(n => new[]
        {
            RenderScenes.StraightAngled().With(p => WithStar(p, n)) with { Name = $"TwoSets+Star{n}+shadow" },
            RenderScenes.FourSets().With(p => WithStar(p, n)) with { Name = $"FourSets+Star{n}+shadow" },
        }),
    ];

    [Theory, MemberData(nameof(Names))]
    [Trait("Category", "Slow")]
    public void Largest_bezier_block_variant_in_percent_of_the_sksl_limit(string name)
    {
        var scene = Scenes().Single(s => s.Name == name);
        using var shader = WeaveShader.Create(scene.Project, scene.Sources);
        var variants = new HashSet<ShaderVariant>();
        var owned = new List<IDisposable>();
        try
        {
            foreach (var (piece, tile) in shader.Pieces(new TileRect(0, 0, RenderScenes.Width, RenderScenes.Height)))
            {
                var tv = shader.VariantFor(piece);
                var layers = shader.BakeLayers(piece, tile, owned);
                var crops = shader.Crops(piece, tv, owned) with { Layers = layers };
                foreach (var b in CpuTileRenderer.Tiles(piece, CpuTileRenderer.DefaultVariantBlock))
                    variants.Add(shader.WithLayers(shader.VariantFor(b, tv, crops), b, layers));
            }
        }
        finally
        {
            for (var i = owned.Count - 1; i >= 0; i--) owned[i].Dispose();
        }
        var texts = variants.Select(v => (Variant: v, Text: shader.Sksl(v))).OrderByDescending(x => x.Text.Length).ToArray();
        var over = texts.Where(x => !Compiles(x.Text)).ToArray();
        var largest = texts.Where(x => Compiles(x.Text)).Take(Measured)
            .Select(x => $"{SkslSize.PercentOfLimit(x.Text):F1} % (sets {x.Variant.Sets.Count}, Bézier layers {x.Variant.BezierLayers}, shadow {x.Variant.BezierShadow})")
            .ToArray();
        output.WriteLine($"{name}: {variants.Count} block variants, {over.Length} over the SkSL limit" +
            (over.Length == 0 ? "" : $" (Bézier layers {string.Join(", ", over.Select(x => x.Variant.BezierLayers).Distinct().Order())}, " +
                $"sets {string.Join(", ", over.Select(x => x.Variant.Sets.Count).Distinct().Order())})") +
            $"; largest that fit: {string.Join("; ", largest)}");
        Assert.NotEmpty(texts);
    }

    /// <summary><paramref name="p"/> with <paramref name="count"/> straight Bézier strips through the centre (sources cycled).</summary>
    internal static Project WithStar(Project p, int count)
    {
        var sources = p.Sources.Select(s => s.Id).ToArray();
        for (var k = 0; k < count; k++)
        {
            var a = Math.PI * k / count;
            double dx = 0.4 * Math.Cos(a), dy = 0.4 * Math.Sin(a);
            var path = new BezierPath(ValueList<RelPoint>.From([new(-dx, -dy), new(-dx / 3, -dy / 3), new(dx / 3, dy / 3), new(dx, dy)]));
            p = ProjectEdits.AddBezierStrip(p, new RelLength(0.02), sources[k % sources.Length], out _, path);
        }
        return p;
    }

    private static bool Compiles(string sksl)
    {
        using var effect = SKRuntimeEffect.CreateShader(sksl, out _);
        return effect is not null;
    }
}
