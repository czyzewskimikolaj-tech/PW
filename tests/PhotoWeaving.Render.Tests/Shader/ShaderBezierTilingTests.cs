using PhotoWeaving.Core.Geometry;
using PhotoWeaving.Core.Model;
using PhotoWeaving.Render.Shader;
using PhotoWeaving.Render.Tests.Scenes;
using PhotoWeaving.Render.Tiles;
using Xunit.Abstractions;

namespace PhotoWeaving.Render.Tests.Shader;

/// <summary>Single Bézier strips: tile grids and atlas overflow do not change a byte.</summary>
public class ShaderBezierTilingTests(ITestOutputHelper output)
{
    private static readonly TileRect Whole = new(0, 0, RenderScenes.Width, RenderScenes.Height);

    [Theory]
    [InlineData(nameof(RenderScenes.ThreeBeziersAlphaEdge), 100)]
    [InlineData(nameof(RenderScenes.ThreeBeziersWithSet), 77)]
    public void Tile_grid_does_not_change_bytes(string name, int tile)
    {
        var scene = RenderScenes.All().Single(s => s.Name == name);
        using var shader = WeaveShader.Create(scene.Project, scene.Sources);
        var cpu = new CpuTileRenderer(shader);
        Assert.Equal(cpu.Render8(Whole), cpu.Render8Tiled(Whole, tile));
        Assert.Equal(cpu.RenderF32(Whole), cpu.RenderF32Tiled(Whole, tile));
    }

    [Fact]
    public void Overflow_split_renders_the_bytes_without_overflow()
    {
        var scene = RenderScenes.ThreeBeziersWithSet();
        using var normal = WeaveShader.Create(scene.Project, scene.Sources);
        using var lowered = WeaveShader.Create(scene.Project, scene.Sources, layerOptions: new TilePlanOptions(1));
        Assert.Contains(lowered.LayerPlan.Tiles, t => t.Size < TilePlan.BaseTileSize);
        Assert.Equal(new CpuTileRenderer(normal).Render8(Whole), new CpuTileRenderer(lowered).Render8(Whole));
        Assert.Equal(new CpuTileRenderer(normal).RenderF32(Whole), new CpuTileRenderer(lowered).RenderF32(Whole));
    }

    /// <summary>
    /// Extra passes: 17 strips cross the centre, so with capacity 1 (16 layers at 256 px) the centre tile needs
    /// 2 passes baked into slot ranges of one atlas (<c>firstSlot</c>); the bytes equal the default capacity (no passes).
    /// </summary>
    [Fact]
    public void Extra_passes_render_the_bytes_without_passes()
    {
        var scene = Star(17);
        using var normal = WeaveShader.Create(scene.Project, scene.Sources);
        using var lowered = WeaveShader.Create(scene.Project, scene.Sources, layerOptions: new TilePlanOptions(1));
        Assert.All(normal.LayerPlan.Tiles, t => Assert.Equal(1, t.Passes));
        var passes = lowered.LayerPlan.Tiles.Max(t => t.Passes);
        output.WriteLine($"lowered plan: {lowered.LayerPlan.Tiles.Count} tiles, most passes {passes}, most layers {lowered.LayerPlan.Tiles.Max(t => t.Layers)}");
        Assert.True(passes > 1, $"most passes {passes}");
        Assert.Equal(new CpuTileRenderer(normal).Render8(Whole), new CpuTileRenderer(lowered).Render8(Whole));
        Assert.Equal(new CpuTileRenderer(normal).RenderF32(Whole), new CpuTileRenderer(lowered).RenderF32(Whole));
    }

    /// <summary><paramref name="count"/> straight Bézier strips through the canvas centre at even angles, two sources alternating, shadow.</summary>
    internal static RenderScene Star(int count)
    {
        var builder = new SceneBuilder(RenderScenes.Width, RenderScenes.Height);
        SourceId[] sources =
        [
            builder.Source(SyntheticSources.Create(400, 300, SyntheticSources.Gradient(400, 300, 0))),
            builder.Source(SyntheticSources.Create(400, 300, SyntheticSources.Gradient(400, 300, 2))),
        ];
        builder.Background(40, 40, 48).Shadow(0.004, 0.6, 0.004, 0.003);
        for (var k = 0; k < count; k++)
        {
            var a = Math.PI * k / count;
            double dx = 0.4 * Math.Cos(a), dy = 0.4 * Math.Sin(a);
            builder.Bezier(0.02, sources[k % 2], (-dx, -dy), (-dx / 3, -dy / 3), (dx / 3, dy / 3), (dx, dy));
        }
        return builder.Build($"Star{count}");
    }
}
