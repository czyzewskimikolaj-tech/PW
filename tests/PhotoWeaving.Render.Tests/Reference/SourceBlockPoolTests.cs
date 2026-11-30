using PhotoWeaving.Core.Geometry;
using PhotoWeaving.Render.Reference;
using PhotoWeaving.Render.Tests.Scenes;

namespace PhotoWeaving.Render.Tests.Reference;

/// <summary>Sampler blocks go back to the pool after each call; reuse leaves the pixels unchanged.</summary>
[Collection(SourceBlockPoolCollection.Name)]
public class SourceBlockPoolTests
{
    private static readonly TileRect Rect = new(40, 30, 200, 150);

    [Fact]
    public void Repeated_render_allocates_no_new_blocks()
    {
        var r = RenderScenes.ThreeBeziersWithSet().Renderer();
        var first = r.Render8(Rect);
        var created = SourceBlockPool.Created;
        for (var k = 0; k < 3; k++) Assert.Equal(first, r.Render8(Rect));
        Assert.Equal(created, SourceBlockPool.Created);
        Assert.True(SourceBlockPool.IdleCount > 0);
    }

    [Fact]
    public void Stale_block_contents_do_not_reach_the_output()
    {
        foreach (var scene in RenderScenes.All())
        {
            var r = scene.Renderer();
            var full = new TileRect(0, 0, RenderScenes.Width, RenderScenes.Height);
            var clean = r.Render8(full);
            var explained = r.Explain(7, 9).LinearResult;
            Poison();
            Assert.Equal(clean, r.Render8(full));
            Poison();
            Assert.Equal(explained, r.Explain(7, 9).LinearResult);
        }
    }

    [Fact]
    public void New_block_is_outside_the_young_generations()
    {
        var created = SourceBlockPool.Created;
        var rented = new List<double[]>();
        double[] fresh;
        do
        {
            fresh = SourceBlockPool.Rent();
            rented.Add(fresh);
        } while (SourceBlockPool.Created == created);
        Assert.Equal(GC.MaxGeneration, GC.GetGeneration(fresh));
        foreach (var block in rented) SourceBlockPool.Return(block);
    }

    [Fact]
    public void Idle_blocks_are_capped()
    {
        var blocks = Enumerable.Range(0, SourceBlockPool.MaxIdle + 20).Select(_ => SourceBlockPool.Rent()).ToList();
        foreach (var b in blocks) SourceBlockPool.Return(b);
        Assert.Equal(SourceBlockPool.MaxIdle, SourceBlockPool.IdleCount);
        Assert.Throws<ArgumentException>(() => SourceBlockPool.Return(new double[8]));
    }

    private static void Poison()
    {
        var blocks = new List<double[]>();
        while (SourceBlockPool.IdleCount > 0) blocks.Add(SourceBlockPool.Rent());
        foreach (var b in blocks)
        {
            Array.Fill(b, double.NaN);
            SourceBlockPool.Return(b);
        }
    }
}

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class SourceBlockPoolCollection
{
    public const string Name = "Source block pool";
}
