using PhotoWeaving.Core.Geometry;
using PhotoWeaving.Core.Weave;
using PhotoWeaving.Render.Preview;
using PhotoWeaving.Render.Shader;
using PhotoWeaving.Render.Tests.Preview;
using PhotoWeaving.Render.Tests.Scenes;
using PhotoWeaving.Render.Textures;
using PhotoWeaving.Render.Tiles;

namespace PhotoWeaving.Render.Tests.Shader;

/// <summary>Shaders sharing one Bézier bake pool reuse its buffers and render the bytes of shaders with their own.</summary>
public class ShaderBezierBakePoolTests
{
    private static readonly TileRect Whole = new(0, 0, RenderScenes.Width, RenderScenes.Height);

    [Fact]
    public void Shaders_on_one_pool_reuse_the_buffers_and_render_the_same_bytes()
    {
        var first = RenderScenes.ThreeBeziersWithSet();
        var second = ShaderBezierTilingTests.Star(17);
        var pool = new BezierBakePool();
        var frame = PixelFrame.Of(first.Project.Canvas);

        byte[] firstShared, secondShared;
        using (var order = new OrderMapTexture(OrderMap.Bake(first.Project)))
        using (var shader = WeaveShader.Create(first.Project, first.Sources, frame, order, pool))
            firstShared = new CpuTileRenderer(shader).Render8(Whole);
        var created = pool.Created;
        Assert.True(created >= 1);
        using (var order = new OrderMapTexture(OrderMap.Bake(second.Project)))
        using (var shader = WeaveShader.Create(second.Project, second.Sources, PixelFrame.Of(second.Project.Canvas), order, pool))
            secondShared = new CpuTileRenderer(shader).Render8(Whole);
        Assert.Equal(created, pool.Created);

        using var firstOwn = WeaveShader.Create(first.Project, first.Sources);
        using var secondOwn = WeaveShader.Create(second.Project, second.Sources);
        Assert.Equal(new CpuTileRenderer(firstOwn).Render8(Whole), firstShared);
        Assert.Equal(new CpuTileRenderer(secondOwn).Render8(Whole), secondShared);
    }

    /// <summary>Layers keep no bake buffers, also for pieces without any layer: one buffer set serves every piece of a grid.</summary>
    [Fact]
    public void Tile_layers_hand_the_buffers_back_when_built()
    {
        var scene = RenderScenes.ThreeBeziersWithSet();
        var pool = new BezierBakePool();
        using var order = new OrderMapTexture(OrderMap.Bake(scene.Project));
        using var shader = WeaveShader.Create(scene.Project, scene.Sources, PixelFrame.Of(scene.Project.Canvas), order, pool);
        var owned = new List<IDisposable>();
        try
        {
            const int step = 40;
            var layers = new List<BezierTileLayers>();
            for (var y = 0; y < Whole.Height; y += step)
                for (var x = 0; x < Whole.Width; x += step)
                    foreach (var (piece, tile) in shader.Pieces(new TileRect(x, y, Math.Min(step, Whole.Width - x), Math.Min(step, Whole.Height - y))))
                        layers.Add(shader.BakeLayers(piece, tile, owned));
            Assert.Contains(layers, l => l.SlotCount == 0);
            Assert.Contains(layers, l => l.SlotCount > 0);
            Assert.Equal(1, pool.Created);
        }
        finally
        {
            foreach (var d in owned) d.Dispose();
        }
    }

    [Fact]
    public void Preview_frames_of_new_scales_allocate_no_new_bake_buffers()
    {
        var scene = RenderScenes.ThreeBeziersWithSet();
        using var preview = new PreviewRenderer();
        preview.SetScene(scene.Project, scene.Sources);
        var view = PreviewKit.View("fit");
        PreviewKit.Settled(preview, view);
        var created = preview.BakeBuffersCreated;
        var states = preview.Stats.FrameStates;
        Assert.True(created >= 1);
        foreach (var scale in new[] { 0.5, 0.75, 0.6, 0.9 })
            PreviewKit.Settled(preview, view, scale);
        Assert.Equal(states + 4, preview.Stats.FrameStates);
        Assert.Equal(created, preview.BakeBuffersCreated);
    }

    /// <summary>
    /// A bake that throws (here: a tile size the atlas has no slots for, failing before and inside the pass loop) still
    /// hands its buffers back, so the next bake reuses them instead of allocating another set.
    /// </summary>
    [Theory]
    [InlineData(0)]
    [InlineData(300)]
    public void Failed_bake_returns_the_buffers_to_the_pool(int badSize)
    {
        var scene = RenderScenes.ThreeBeziersWithSet();
        var pool = new BezierBakePool();
        using var order = new OrderMapTexture(OrderMap.Bake(scene.Project));
        using var shader = WeaveShader.Create(scene.Project, scene.Sources, PixelFrame.Of(scene.Project.Canvas), order, pool);
        var (piece, tile) = shader.Pieces(Whole).First();
        Assert.Equal(1, pool.Created);
        Assert.Equal(1, pool.FreeCount);

        var owned = new List<IDisposable>();
        try
        {
            Assert.ThrowsAny<Exception>(() => shader.BakeLayers(piece, tile with { Size = badSize }, owned));
            Assert.Empty(owned);
            Assert.Equal(1, pool.FreeCount);

            shader.BakeLayers(piece, tile, owned);
            Assert.Equal(1, pool.Created);
            Assert.Equal(1, pool.FreeCount);
        }
        finally
        {
            foreach (var d in owned) d.Dispose();
        }
    }

    /// <summary>A returned buffer forgets its baker, so the pool does not keep a replaced scene's strip index alive.</summary>
    [Fact]
    public void Returned_buffers_keep_no_baker()
    {
        var scene = RenderScenes.ThreeBeziersWithSet();
        var pool = new BezierBakePool();
        using var order = new OrderMapTexture(OrderMap.Bake(scene.Project));
        using (var shader = WeaveShader.Create(scene.Project, scene.Sources, PixelFrame.Of(scene.Project.Canvas), order, pool))
            new CpuTileRenderer(shader).Render8(Whole);
        Assert.True(pool.FreeCount >= 1);
        var buffers = pool.Rent();
        Assert.Null(buffers.Scratch.DemandOwner);
        Assert.Null(buffers.Scratch.DemandTile);
    }

    /// <summary>A scene without Bézier strips frees the preview's bake buffers; a scene with them allocates again.</summary>
    [Fact]
    public void Preview_frees_the_bake_buffers_for_a_scene_without_bezier_strips()
    {
        var beziers = RenderScenes.ThreeBeziersWithSet();
        var plain = PreviewKit.Scene("AlphaEdge");
        Assert.Empty(plain.Project.BezierStrips);
        using var preview = new PreviewRenderer();
        var view = PreviewKit.View("fit");
        preview.SetScene(beziers.Project, beziers.Sources);
        PreviewKit.Settled(preview, view);
        Assert.True(preview.BakeBuffersFree >= 1);
        var created = preview.BakeBuffersCreated;

        preview.SetScene(plain.Project, plain.Sources);
        PreviewKit.Settled(preview, view);
        Assert.Equal(0, preview.BakeBuffersFree);

        preview.SetScene(beziers.Project, beziers.Sources);
        PreviewKit.Settled(preview, view);
        Assert.True(preview.BakeBuffersCreated > created);
        Assert.True(preview.BakeBuffersFree >= 1);
    }
}
