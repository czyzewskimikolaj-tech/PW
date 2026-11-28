using System.Diagnostics;
using PhotoWeaving.Core.Geometry;
using PhotoWeaving.Core.Model;
using PhotoWeaving.Render.Reference;
using PhotoWeaving.Render.Shader;
using PhotoWeaving.Render.Tests.Scenes;
using PhotoWeaving.Render.Tiles;
using Xunit.Abstractions;

namespace PhotoWeaving.Render.Tests.Shader;

/// <summary>
/// CPU shader throughput of the per-tile path (8 bit, 1024² tiles of a 12 000 × 9 000 frame) with
/// 2 and 4 sets, shadow on and off, single Bézier strips over a set (shadow on), 1 thread and all cores. No time threshold here: the thresholds are measured on the
/// target laptop; the test only checks that the measured tiles match the reference. Runs alone (no
/// other test class in parallel), so the cores are its own.
/// </summary>
[Collection(ShaderThroughputCollection.Name)]
public class ShaderThroughputTests(ITestOutputHelper output)
{
    private static readonly PixelFrame Frame = new(12000, 9000);
    private const int Tile = 1024;
    private const int Band = 4;
    private const double ProjectionMpx = 108;
    private const int ProjectionThreads = 4;

    // Full tiles spread over the frame (column, row); the single-thread pass renders the first two.
    private static readonly (int Col, int Row)[] TileCells = [(5, 4), (1, 1), (9, 7), (3, 6), (7, 2), (10, 3), (2, 4), (6, 7)];
    private const int SingleThreadTiles = 2;

    private void Notice(string text)
    {
        var line = "::notice::" + text;
        output.WriteLine(line);
        Console.WriteLine(line);
        if (Environment.GetEnvironmentVariable("GITHUB_STEP_SUMMARY") is { Length: > 0 } summary)
            File.AppendAllText(summary, "- " + text + Environment.NewLine);
    }

    private static string Load() =>
        File.Exists("/proc/loadavg") ? "load " + string.Join(" ", File.ReadAllText("/proc/loadavg").Split(' ').Take(3)) : "load n/a";

    public static TheoryData<string, bool> Cases()
    {
        var data = new TheoryData<string, bool>();
        foreach (var name in new[] { nameof(RenderScenes.StraightAngled), nameof(RenderScenes.FourSets) })
        {
            data.Add(name, false);
            data.Add(name, true);
        }
        data.Add(nameof(RenderScenes.ThreeBeziersWithSet), true);
        return data;
    }

    private static RenderScene Scene(string name, bool shadow)
    {
        var scene = name switch
        {
            nameof(RenderScenes.FourSets) => RenderScenes.FourSets(),
            nameof(RenderScenes.ThreeBeziersWithSet) => RenderScenes.ThreeBeziersWithSet(),
            _ => RenderScenes.StraightAngled(),
        };
        return scene.Project.Shadow.Enabled == shadow ? scene
            : scene.With(p => ProjectEdits.SetShadow(p, p.Shadow with { Enabled = shadow }), shadow ? "shadow" : "no shadow");
    }

    [Theory, MemberData(nameof(Cases))]
    [Trait("Category", "Slow")]
    public void Tile_path_throughput_for_1024_tiles_of_a_12000_by_9000_frame(string name, bool shadow)
    {
        var scene = Scene(name, shadow);
        using var shader = WeaveShader.Create(scene.Project, scene.Sources, Frame);
        var cpu = new CpuTileRenderer(shader);
        var tiles = TileCells.Select(c => new TileRect(c.Col * Tile, c.Row * Tile, Tile, Tile)).ToArray();
        var cores = Environment.ProcessorCount;
        var load = Load();

        // all cores first, with the compiles of the block variants (cached across tiles as in an export; a repeated
        // pass measured the same within noise), then one thread
        var all = Measure(tiles, cores, cpu, out var first);
        var one = Measure(tiles[..SingleThreadTiles], 1, cpu, out _);

        double Kpx(TimeSpan t, int count) => (double)count * Tile * Tile / t.TotalSeconds / 1000;
        double kpxOne = Kpx(one, SingleThreadTiles), kpxAll = Kpx(all, tiles.Length);
        var at4 = cores == ProjectionThreads ? kpxAll : kpxAll * ProjectionThreads / cores;
        var projection = ProjectionMpx * 1000 / at4;
        Notice($"Shader throughput {name}{(shadow ? " + shadow" : "")}: 1 thread {kpxOne:F0} kpx/s, {cores} threads {kpxAll:F0} kpx/s " +
            $"(1024² tiles, 12000x9000, 8 bit, {cores} threads including shader compiles); " +
            $"108 Mpx at 4 threads {projection:F0} s{(cores == ProjectionThreads ? "" : " (scaled from " + cores + " threads)")}; " +
            $"{load} before, {Load()} after");

        // correctness: a row and a column band through the centre of the first tile (strip edges, gaps, crossings)
        // against the reference (colour-match criterion)
        var t0 = tiles[0];
        var renderer = ReferenceRenderer.Create(scene.Project, scene.Sources, Frame);
        var mid = (Tile - Band) / 2;
        foreach (var band in new[] { new TileRect(t0.X, t0.Y + mid, Tile, Band), new TileRect(t0.X + mid, t0.Y, Band, Tile) })
        {
            var expected = renderer.RenderF32(band).Select(v => ReferenceRenderer.To8(v) / 255f).ToArray();
            var actual = new float[band.Width * band.Height * 4];
            for (var row = 0; row < band.Height; row++)
                for (var i = 0; i < band.Width * 4; i++)
                    actual[row * band.Width * 4 + i] = first[((band.Y - t0.Y + row) * Tile + band.X - t0.X) * 4 + i] / 255f;
            var stats = ShaderReferenceMatchTests.Compare(expected, actual, band.Width, TransferCurve.For(scene.Project.ColorSpace));
            output.WriteLine($"{scene.Name} band {band}: {stats}");
            Assert.True(stats.Mean <= 1 && stats.P99 <= 3, $"{scene.Name}, band {band}: {stats}");
            Assert.True(expected.Distinct().Count() > 16, $"{scene.Name}, band {band}: flat");
        }
    }

    /// <summary>Wall time of rendering <paramref name="tiles"/> on <paramref name="threads"/> threads; the first tile's bytes out.</summary>
    private static TimeSpan Measure(TileRect[] tiles, int threads, CpuTileRenderer cpu, out byte[] first)
    {
        var results = new byte[tiles.Length][];
        var sw = Stopwatch.StartNew();
        Parallel.For(0, tiles.Length, new ParallelOptions { MaxDegreeOfParallelism = threads }, i => results[i] = cpu.Render8(tiles[i]));
        sw.Stop();
        first = results[0];
        return sw.Elapsed;
    }
}

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class ShaderThroughputCollection
{
    public const string Name = "Shader throughput";
}
