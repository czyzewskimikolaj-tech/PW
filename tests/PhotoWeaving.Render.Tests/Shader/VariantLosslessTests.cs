using PhotoWeaving.Core.Collections;
using PhotoWeaving.Core.Geometry;
using PhotoWeaving.Core.Model;
using PhotoWeaving.Render.Shader;
using PhotoWeaving.Render.Sources;
using PhotoWeaving.Render.Tests.Scenes;
using PhotoWeaving.Render.Tiles;
using Xunit.Abstractions;

namespace PhotoWeaving.Render.Tests.Shader;

/// <summary>The tile variant (only the sets reaching the tile) renders the same bytes as the full variant.</summary>
public class VariantLosslessTests(ITestOutputHelper output)
{
    private const int Tile = 8;
    private const int TilesPerVariant = 3;

    private static readonly Lazy<RenderScene> WideGapsScene = new(() =>
    {
        var builder = new SceneBuilder(RenderScenes.Width, RenderScenes.Height);
        var a = builder.Source(SyntheticSources.Create(400, 300, SyntheticSources.Gradient(400, 300, 0)));
        var b = builder.Source(SyntheticSources.Create(300, 200, SyntheticSources.Gradient(300, 200, 1), SourceSampleType.UInt16));
        builder.Background(40, 40, 48).Shadow(0.004, 0.6, 0.004, 0.003);
        var s1 = builder.Set(new StraightGeometry(20, RelLength.Zero), 0.04, 0.18, a);
        var s2 = builder.Set(new SineGeometry(110, new RelLength(0.015), 2, 0), 0.035, 0.16, b);
        var path = new BezierPath(ValueList<RelPoint>.From(new (double X, double Y)[]
        {
            (-0.6, 0), (-0.3, -0.06), (-0.1, 0.06), (0.1, 0), (0.3, -0.05), (0.45, 0.04), (0.6, 0),
        }.Select(p => new RelPoint(p.X, p.Y))));
        var s3 = builder.Set(new BezierGuideGeometry(70, path), 0.03, 0.3, b);
        builder.Pattern(s1, s2, WeavePattern.Twill2x1).Pattern(s1, s3, WeavePattern.Basket2x2);
        builder.Edit(p => ProjectEdits.FlipCrossing(p, new StripPair(new StripRef(p.StripSets[0].Id, 0), new StripRef(p.StripSets[1].Id, 0))));
        return builder.Build(WideGaps);
    });

    /// <summary>
    /// Scene with three sets (straight, sine, guide), an override, shadow, and gaps wider than a tile, so that tiles see
    /// subsets of the sets; the scenes of <see cref="RenderScenes"/> have no such tile (gaps narrower than the shadow reach).
    /// </summary>
    [Fact]
    public void Tile_variant_equals_full_variant_byte_for_byte()
    {
        var scene = WideGapsScene.Value;
        var name = scene.Name;
        using var shader = WeaveShader.Create(scene.Project, scene.Sources);
        var cpu = new CpuTileRenderer(shader);
        var full = shader.FullVariant;
        var tiles = CpuTileRenderer.Tiles(new TileRect(0, 0, RenderScenes.Width, RenderScenes.Height), Tile)
            .Select(t => (Tile: t, Variant: shader.VariantFor(t)))
            .Where(t => t.Variant.Sets.Count < full.Sets.Count)
            .GroupBy(t => t.Variant.ToString())
            .SelectMany(g => g.Take(TilesPerVariant))
            .ToArray();
        output.WriteLine($"{name}: {tiles.Length} tiles, variants {string.Join("; ", tiles.Select(t => t.Variant.ToString()).Distinct())}");

        foreach (var (tile, variant) in tiles)
        {
            var expected = cpu.Render8(tile, full);
            var actual = cpu.Render8(tile, variant);
            var different = expected.Zip(actual).Count(p => p.First != p.Second);
            Assert.True(different == 0, $"{name}, tile {tile}, {variant}: {different} bytes differ from the full variant");
        }
        Assert.Contains(tiles, t => t.Variant.Sets.Count == 1);
        Assert.Contains(tiles, t => t.Variant.Sets.Count == 2);
        Assert.Contains(tiles, t => t.Variant.Sources.Count < full.Sources.Count);
    }

    // Same tiles on both sides: the comparison isolates the reductions (seams between tiles: ShaderTileSeamTests).
    private const int PathTile = 32;
    private const int PathBlock = 8;

    /// <summary>
    /// Scenes of the per-tile path test without the <c>Slow</c> trait; together they hit every reduction of
    /// <see cref="ShaderScene.Reduce"/> (<see cref="Fast_scenes_cover_every_reduction"/>), 8 bit and F32.
    /// </summary>
    internal static readonly string[] FastScenes = [WideGaps, nameof(RenderScenes.OverrideCycle)];

    public static TheoryData<string, bool> FastCases() => Cases(n => FastScenes.Contains(n));

    public static TheoryData<string, bool> SlowCases() => Cases(n => !FastScenes.Contains(n));

    private static TheoryData<string, bool> Cases(Func<string, bool> include)
    {
        var data = new TheoryData<string, bool>();
        foreach (var name in AllScenes().Select(s => s.Name).Where(include))
        {
            data.Add(name, false);
            data.Add(name, true);
        }
        return data;
    }

    [Theory, MemberData(nameof(FastCases))]
    public void Tile_path_equals_unreduced_full_variant(string name, bool f32) => TilePathEqualsUnreduced(name, f32);

    private const string WideGaps = nameof(WideGaps);

    /// <summary><see cref="ShaderScenes"/> and the wide-gaps scene, the only one with blocks that drop sets or cast nothing.</summary>
    private static IEnumerable<RenderScene> AllScenes() => [WideGapsScene.Value, .. ShaderScenes.All()];

    private static RenderScene Scene(string name) => AllScenes().Single(s => s.Name == name);

    /// <summary>The remaining scenes: with the fast ones the full set.</summary>
    [Theory, MemberData(nameof(SlowCases))]
    [Trait("Category", "Slow")]
    public void Tile_path_equals_unreduced_full_variant_other_scenes(string name, bool f32) => TilePathEqualsUnreduced(name, f32);

    /// <summary>
    /// The per-tile path (variants of <see cref="WeaveShader.VariantFor"/>, neighbour slots only where their
    /// contribution can be non-zero) renders the bytes of the unreduced full variant, 8 bit and F32. Where the unreduced
    /// variant exceeds the SkSL size limit (4 sets, shadow, override cycle), the full variant with the scene's neighbour
    /// slots is the expectation.
    /// </summary>
    private void TilePathEqualsUnreduced(string name, bool f32)
    {
        var scene = Scene(name);
        using var shader = WeaveShader.Create(scene.Project, scene.Sources);
        var cpu = new CpuTileRenderer(shader, PathBlock);
        var unreduced = shader.FullVariant with { ReceiverNeighbours = -1, CasterNeighbours = -1 };
        using (var probe = SkiaSharp.SKRuntimeEffect.CreateShader(shader.Sksl(unreduced), out var errors))
            if (probe is null)
            {
                Assert.Contains("too large", errors);
                Assert.Equal(nameof(ShaderScenes.FourSetsCycle), name);
                unreduced = shader.FullVariant;
            }
        var rect = new TileRect(0, 0, RenderScenes.Width, RenderScenes.Height);
        int different;
        if (f32)
        {
            var expected = new float[rect.Width * rect.Height * 4];
            Parallel.ForEach(CpuTileRenderer.Tiles(rect, PathTile), t => Place(cpu.RenderF32(t, unreduced), t, expected));
            var actual = cpu.RenderF32Tiled(rect, PathTile);
            different = expected.Zip(actual).Count(p => BitConverter.SingleToInt32Bits(p.First) != BitConverter.SingleToInt32Bits(p.Second));
        }
        else
        {
            var expected = new byte[rect.Width * rect.Height * 4];
            Parallel.ForEach(CpuTileRenderer.Tiles(rect, PathTile), t => Place(cpu.Render8(t, unreduced), t, expected));
            var actual = cpu.Render8Tiled(rect, PathTile);
            different = expected.Zip(actual).Count(p => p.First != p.Second);
        }
        var crops = new List<IDisposable>();
        var variants = CpuTileRenderer.Tiles(rect, PathTile).SelectMany(t =>
        {
            var tv = shader.VariantFor(t);
            var c = shader.Crops(t, tv, crops);
            return CpuTileRenderer.Tiles(t, PathBlock).Select(b => shader.VariantFor(b, tv, c));
        }).ToArray();
        crops.ForEach(c => c.Dispose());
        output.WriteLine($"{name} {(f32 ? "F32" : "8bit")}: full {shader.FullVariant}, {variants.Distinct().Count()} block variants, " +
            $"casters dropped in {variants.Count(v => !v.Shadow || v.Casters != -1 && BitCount(v.Casters) < v.Sets.Count)}, opaque {variants.Count(v => v.OpaqueSources != 0)}, " +
            $"overrides {variants.Count(v => v.Overrides)}, cycles {variants.Count(v => v.OverrideCycles)} of {variants.Length}; {different} values differ");
        Assert.Equal(0, different);
    }

    /// <summary>
    /// Reductions the per-tile path takes in a scene (tiles of <see cref="PathTile"/>, blocks of <see cref="PathBlock"/>).
    /// A caster dropped also without opaque crops is the gap case of <see cref="ShaderScene.Reduce"/>, otherwise the
    /// interior case.
    /// </summary>
    internal static SortedSet<string> Reductions(RenderScene scene)
    {
        using var shader = WeaveShader.Create(scene.Project, scene.Sources);
        var full = shader.FullVariant;
        var found = new SortedSet<string>();
        if (full.ReceiverNeighbours != -1 && BitCount(full.ReceiverNeighbours) < full.Sets.Count) found.Add("receiver neighbours");
        if (full.CasterNeighbours != -1 && BitCount(full.CasterNeighbours) < full.Sets.Count) found.Add("caster neighbours");
        foreach (var t in CpuTileRenderer.Tiles(new TileRect(0, 0, RenderScenes.Width, RenderScenes.Height), PathTile))
        {
            var tv = shader.VariantFor(t);
            if (tv.Sets.Count < full.Sets.Count) found.Add("tile sets");
            var owned = new List<IDisposable>();
            var crops = shader.Crops(t, tv, owned);
            foreach (var b in CpuTileRenderer.Tiles(t, PathBlock))
            {
                var r = shader.VariantFor(b, tv, crops);
                var r0 = shader.VariantFor(b, tv, crops with { Opaque = 0 });
                if (r.Sets.Count < tv.Sets.Count) found.Add("block sets");
                if (r.Sources.Count < tv.Sources.Count) found.Add("block sources");
                if (r.OpaqueSources != 0) found.Add(BitCount(r.OpaqueSources) < r.Sources.Count ? "opaque some" : "opaque all");
                if (tv.Shadow)
                {
                    static bool Dropped(ShaderVariant v, int p) => !v.Shadow || (v.Casters >> p & 1) == 0;
                    foreach (var p in r.Sets)
                        if (Dropped(r0, p)) found.Add("caster gap");
                        else if (Dropped(r, p)) found.Add("caster interior");
                    found.Add(r.Shadow ? "shadow kept" : "shadow dropped");
                }
                if (tv.Overrides) found.Add(r.Overrides ? "overrides kept" : "overrides dropped");
                if (tv.OverrideCycles && r.Overrides) found.Add(r.OverrideCycles ? "cycles kept" : "cycles dropped");
                if (r.OverrideCycles && r.CycleSites != default && r.CycleSites != ShaderVariant.AllSites) found.Add("cycle sites");
            }
            owned.ForEach(c => c.Dispose());
        }
        return found;
    }

    /// <summary>The fast scenes take every reduction any scene takes (the Slow test adds no reduction of its own).</summary>
    [Fact]
    public void Fast_scenes_cover_every_reduction()
    {
        var all = new SortedSet<string>();
        var fast = new SortedSet<string>();
        foreach (var scene in AllScenes())
        {
            var found = Reductions(scene);
            output.WriteLine($"{scene.Name}{(FastScenes.Contains(scene.Name) ? " (fast)" : "")}: {string.Join(", ", found)}");
            all.UnionWith(found);
            if (FastScenes.Contains(scene.Name)) fast.UnionWith(found);
        }
        Assert.Empty(all.Except(fast));
        Assert.Superset(new SortedSet<string> { "tile sets", "block sets", "block sources", "opaque some", "caster gap", "caster interior",
            "shadow dropped", "overrides dropped", "cycles dropped", "cycles kept", "cycle sites", "receiver neighbours", "caster neighbours" }, fast);
    }

    private static int BitCount(int v) => System.Numerics.BitOperations.PopCount((uint)v);

    private static void Place<T>(T[] tile, TileRect t, T[] frame)
    {
        for (var row = 0; row < t.Height; row++)
            tile.AsSpan(row * t.Width * 4, t.Width * 4).CopyTo(frame.AsSpan(((t.Y + row) * RenderScenes.Width + t.X) * 4));
    }
}
