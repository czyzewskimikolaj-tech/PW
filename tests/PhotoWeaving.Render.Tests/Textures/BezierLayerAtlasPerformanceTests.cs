using System.Diagnostics;
using PhotoWeaving.Core.Geometry;
using PhotoWeaving.Core.Model;
using PhotoWeaving.Render.Textures;
using Xunit.Abstractions;

namespace PhotoWeaving.Render.Tests.Textures;

public class BezierLayerAtlasPerformanceTests(ITestOutputHelper output)
{
    private void Notice(string text)
    {
        var line = "::notice::" + text;
        output.WriteLine(line);
        Console.WriteLine(line);
        if (Environment.GetEnvironmentVariable("GITHUB_STEP_SUMMARY") is { Length: > 0 } summary)
            File.AppendAllText(summary, "- " + text + Environment.NewLine);
    }

    /// <summary>64 two-segment curves across the canvas, 0.5–3 % of the long side wide (70–420 px at 14 000).</summary>
    private static BezierStrip[] Strips(int count, int seed)
    {
        var rng = new Random(seed);
        RelPoint P() => new(rng.NextDouble() * 1.1 - 0.55, rng.NextDouble() * 0.85 - 0.425);
        return Enumerable.Range(1, count)
            .Select(i => BezierLayerAtlasTests.Strip(i, 0.005 + 0.025 * rng.NextDouble(), [P(), P(), P(), P(), P(), P(), P()]))
            .ToArray();
    }

    [Fact]
    [Trait("Category", "Slow")]
    public void Bake_memory_and_time_for_a_1024_tile_and_a_150_mpx_canvas_with_64_strips()
    {
        var frame = new PixelFrame(14000, 10700);
        var sw = Stopwatch.StartNew();
        var index = BezierStripIndex.Build(Strips(ProjectLimits.MaxBezierStrips, 1), frame);
        var indexMs = sw.Elapsed.TotalMilliseconds;
        var casters = index.Strips.Select(s =>
        {
            var k = Math.Min(1, s.ShadowLimitPx / (15 + 25));
            return new BezierCasterSample(20 * k, 15 * k, 30 * k);
        }).ToArray();
        var baker = new BezierLayerAtlasBaker(index, casters);
        var atlas = new BezierLayerAtlas();
        var allocated = GC.GetAllocatedBytesForCurrentThread();

        sw.Restart();
        var plan = baker.Plan();
        var planMs = sw.Elapsed.TotalMilliseconds;
        sw.Restart();
        double maxTileMs = 0;
        PlannedTile? worst = null;
        var bakes = 0;
        foreach (var t in plan.Tiles)
        {
            var t0 = sw.Elapsed.TotalMilliseconds;
            for (var pass = 0; pass < t.Passes; pass++, bakes++) baker.Bake(t, pass, atlas);
            var ms = sw.Elapsed.TotalMilliseconds - t0;
            if (t.Size == 1024 && ms > maxTileMs) (maxTileMs, worst) = (ms, t);
        }
        var bakeMs = sw.Elapsed.TotalMilliseconds;
        var allocatedMb = (GC.GetAllocatedBytesForCurrentThread() - allocated) / 1048576.0;

        Assert.Equal((long)frame.WidthPx * frame.HeightPx, plan.Tiles.Sum(t => t.Rect.Area));
        Assert.All(plan.Tiles, t => Assert.Equal(1, t.Passes));

        // One 1024 tile alone: demand (own count) + bake.
        var busiest = plan.Tiles.Where(t => t.Size == 1024).MaxBy(t => t.Layers)!;
        var single = new BezierLayerAtlasBaker(index, casters);
        sw.Restart();
        var demand = single.LayerDemand(busiest.Rect);
        Assert.True(demand > 1, "strips overlap");
        var bake = single.Bake(busiest, 0, atlas);
        var singleMs = sw.Elapsed.TotalMilliseconds;
        Assert.Equal(demand, bake.MaxOverlap);
        Assert.Equal(Math.Min(demand, BezierLayerAtlas.CapacityAt1024), bake.SlotCount);

        var mib = 1048576.0;
        Notice($"Bezier layer atlas: atlases {BezierLayerAtlas.BytesTotal / mib:F0} MiB + baker scratch {baker.ScratchBytes / mib:F1} MiB (CPU); " +
               $"canvas {frame.WidthPx}x{frame.HeightPx}, {index.Strips.Count} strips, {index.SegmentCount} segments, index {indexMs:F0} ms");
        Notice($"Bezier layer atlas: plan {planMs:F0} ms, bake {bakeMs:F0} ms for {plan.Tiles.Count} tiles ({bakes} passes, " +
               $"{plan.Tiles.Count(t => t.Size < 1024)} split, max planned demand {plan.Tiles.Max(t => t.Layers)}); allocated {allocatedMb:F0} MiB");
        Notice($"Bezier layer atlas: 1024 tile with {demand} layers / {busiest.BezierStrips.Count} strips: demand + bake {singleMs:F0} ms; " +
               $"slowest 1024 bake in the canvas run {maxTileMs:F0} ms (planned demand {worst?.Layers})");
    }
}
