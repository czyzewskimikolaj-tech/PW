using PhotoWeaving.Core.Geometry;
using PhotoWeaving.Render.Reference;
using PhotoWeaving.Render.Shader;
using PhotoWeaving.Render.Tests.Scenes;
using PhotoWeaving.Render.Tiles;
using SkiaSharp;
using Xunit.Abstractions;

namespace PhotoWeaving.Render.Tests.Shader;

/// <summary>
/// Only the stacks whose strips carry an override cycle run its resolution
/// (<see cref="ShaderVariant.CycleSites"/>); a pruned variant renders the bytes of the same variant resolving cycles in
/// every stack. With 4 sets, shadow and every neighbour slot kept, blocks next to strip boundaries still exceed the
/// SkSL size limit (measured by <see cref="Largest_block_variant_size_in_percent_of_the_sksl_limit"/>).
/// </summary>
public class CycleSitesTests(ITestOutputHelper output)
{
    private const int PathTile = 32;
    private const int Block = 8;

    /// <summary>Block variants with pruned cycle sites render the bytes of the same variant with the resolution in every stack.</summary>
    [Fact]
    public void Pruned_cycle_sites_render_the_bytes_of_all_cycle_sites()
    {
        var compared = 0;
        var skipped = 0;
        foreach (var scene in new[] { ShaderScenes.FourSetsCycleTight(), ShaderScenes.Scene(nameof(ShaderScenes.FourSetsCycle)) })
        {
            using var shader = WeaveShader.Create(scene.Project, scene.Sources);
            var cpu = new CpuTileRenderer(shader, Block);
            var pruned = new List<(TileRect Block, ShaderVariant Variant)>();
            var owned = new List<IDisposable>();
            foreach (var t in CpuTileRenderer.Tiles(new TileRect(0, 0, RenderScenes.Width, RenderScenes.Height), PathTile))
            {
                var tv = shader.VariantFor(t);
                var crops = shader.Crops(t, tv, owned);
                foreach (var b in CpuTileRenderer.Tiles(t, Block))
                {
                    var v = shader.VariantFor(b, tv, crops);
                    if (v.OverrideCycles && v.CycleSites != ShaderVariant.AllSites) pruned.Add((b, v));
                }
            }
            owned.ForEach(c => c.Dispose());
            Assert.NotEmpty(pruned);
            foreach (var group in pruned.GroupBy(p => p.Variant).Take(12))
            {
                var all = group.Key with { CycleSites = ShaderVariant.AllSites };
                using (var probe = SKRuntimeEffect.CreateShader(shader.Sksl(all), out _))
                    if (probe is null) { skipped++; continue; }
                var (b, v) = group.First();
                var expected = cpu.RenderF32(b, all);
                var actual = cpu.RenderF32(b, v);
                var different = expected.Zip(actual).Count(p => BitConverter.SingleToInt32Bits(p.First) != BitConverter.SingleToInt32Bits(p.Second));
                Assert.True(different == 0, $"{scene.Name}, block {b}, {v}: {different} values differ");
                compared++;
            }
        }
        output.WriteLine($"compared {compared} block variants, {skipped} with all cycle sites over the size limit");
        Assert.True(compared >= 4, $"only {compared} variants compared");
    }

    /// <summary>Size of the largest block variant of the tight scene in % of the SkSL limit (filler bisection).</summary>
    [Fact]
    [Trait("Category", "Slow")]
    public void Largest_block_variant_size_in_percent_of_the_sksl_limit()
    {
        var scene = ShaderScenes.FourSetsCycleTight();
        using var shader = WeaveShader.Create(scene.Project, scene.Sources);
        var owned = new List<IDisposable>();
        var variants = new HashSet<ShaderVariant>();
        foreach (var t in CpuTileRenderer.Tiles(new TileRect(0, 0, RenderScenes.Width, RenderScenes.Height), PathTile))
        {
            var tv = shader.VariantFor(t);
            var crops = shader.Crops(t, tv, owned);
            foreach (var b in CpuTileRenderer.Tiles(t, Block)) variants.Add(shader.VariantFor(b, tv, crops));
        }
        owned.ForEach(c => c.Dispose());
        var sizes = variants.Select(v => (Variant: v, Percent: SkslSize.PercentOfLimit(shader.Sksl(v)))).ToArray();
        var over = sizes.Where(x => double.IsPositiveInfinity(x.Percent)).ToArray();
        var fits = sizes.Where(x => !double.IsPositiveInfinity(x.Percent)).ToArray();
        var noCycles = SkslSize.PercentOfLimit(shader.Sksl(shader.FullVariant with { OverrideCycles = false }));
        output.WriteLine($"{scene.Name}: {variants.Count} block variants, {over.Length} over the SkSL limit " +
            $"(cycle sites {string.Join(", ", over.Select(x => UInt128.PopCount(x.Variant.CycleSites)).Distinct().Order())}); " +
            $"largest that fits {fits.Max(x => x.Percent):F1} % (cycle sites {UInt128.PopCount(fits.MaxBy(x => x.Percent).Variant.CycleSites)}); " +
            $"full variant without cycle resolution {noCycles:F1} %");
        Assert.NotEmpty(fits);
    }

    private static int BitCount(int v) => System.Numerics.BitOperations.PopCount((uint)v);
}

/// <summary>Program size in % of the SkSL size limit: filler statements added to <c>main</c> until it no longer compiles.</summary>
internal static class SkslSize
{
    private const string Main = "half4 main(float2 xy) {";
    private static readonly Lazy<int> EmptyCapacity = new(() => Capacity("half4 main(float2 xy) {\n    return half4(0.0);\n}\n"));

    /// <summary>% of the limit; +∞ when the program does not compile even without filler.</summary>
    public static double PercentOfLimit(string sksl) =>
        Capacity(sksl) is var c and >= 0 ? 100.0 * (1 - (double)c / EmptyCapacity.Value) : double.PositiveInfinity;

    /// <summary>Largest number of filler statements with which <paramref name="sksl"/> still compiles (−1: not even without).</summary>
    private static int Capacity(string sksl)
    {
        if (!Compiles(sksl, 0)) return -1;
        int lo = 0, hi = 1;
        while (Compiles(sksl, hi)) (lo, hi) = (hi, hi * 2);
        while (hi - lo > 1)
        {
            var mid = (lo + hi) / 2;
            if (Compiles(sksl, mid)) lo = mid; else hi = mid;
        }
        return lo;
    }

    private static bool Compiles(string sksl, int filler)
    {
        var at = sksl.IndexOf(Main, StringComparison.Ordinal);
        if (at < 0) throw new ArgumentException("no main", nameof(sksl));
        var body = string.Concat(Enumerable.Repeat("    pz = pz * 1.0001 + 0.5;\n", filler));
        var text = sksl[..(at + Main.Length)] + "\n    float pz = xy.x;\n" + body + sksl[(at + Main.Length)..]
            .Replace("return half4(r);", "return half4(r) + half4(pz * 0.0);")
            .Replace("return half4(0.0);", "return half4(pz * 0.0);");
        using var effect = SKRuntimeEffect.CreateShader(text, out _);
        return effect is not null;
    }
}
