using System.Runtime.InteropServices;
using PhotoWeaving.Core.Geometry;
using PhotoWeaving.Core.Model;
using PhotoWeaving.Export;
using PhotoWeaving.Export.Sources;
using PhotoWeaving.Imaging.Color;
using PhotoWeaving.Imaging.Export;
using PhotoWeaving.Imaging.Import;
using PhotoWeaving.Imaging.Sources;

namespace PhotoWeaving.Cli.Tests;

/// <summary>Source tile buffers rented from a bounded pool: same output as fresh buffers, and every buffer goes back.</summary>
public sealed class SourceTileBufferTests
{
    [Fact]
    public void Pooled_tiles_give_the_same_render_and_export_as_fresh_buffers()
    {
        using var dir = new TempDir();
        // 640 × 420 and 500 × 520 on 256² tiles: edge tiles of five different sizes; one 16-bit, one 8-bit with alpha.
        var pa = TestImages.Write(dir.File("a.tif"), 640, 420, sixteenBit: true);
        var pb = TestImages.Write(dir.File("b.tif"), 500, 520, alpha: true, profile: "p3", seed: 2);
        using var f = new ProjectFixture(dir, 300, 200);
        var a = f.AddSource(pa, 640, 420);
        var b = f.AddSource(pb, 500, 520, new SourceTransform(new RelPoint(0.05, 0.02), 0.8, 12));
        f.WovenScene(a, b);
        f.WaitAll(SourceStage.Ready);

        (byte[] Render, byte[] Png) Run(SourceTileCache cache, string name)
        {
            var rect = new TileRect(0, 0, 300, 200);
            var render = new byte[300 * 200 * 16];
            using (var f32 = ProjectRender.FromPyramids(f.Project, f.Sources, TilePixelFormat.RgbaF32Premultiplied, cache, ProjectRender.ReferenceRenderer))
                f32.RenderTile(rect, render, 300 * 16, CancellationToken.None);
            using var source = ProjectRender.FromPyramids(f.Project, f.Sources, TilePixelFormat.Rgba8Premultiplied, cache, ProjectRender.ReferenceRenderer);
            Exporter.Run(new ExportJob(source, [new ExportTarget(dir.File(name), ExportFormat.Png)]) { Options = ExportOptions.Default with { BandHeight = 64 } });
            return (render, File.ReadAllBytes(dir.File(name)));
        }

        var fresh = Run(new SourceTileCache(SourceTileCache.DefaultCapacityBytes, new TileBufferPool(0)), "fresh.png");
        // A budget of two full tiles forces evictions, so buffers are reused across tiles, sizes and sources.
        var pool = DirtyPool();
        var cache = new SourceTileCache(1L << 20, pool);
        var pooled = Run(cache, "pooled.png");

        Assert.Equal(fresh.Render, pooled.Render);
        Assert.Equal(fresh.Png, pooled.Png);
        Assert.True(cache.Misses > 12, $"{cache.Misses} tile loads; the small budget should reload tiles");
        cache.Clear();
        Assert.Equal(0, pool.Outstanding);
    }

    [Fact]
    public void Pooled_proxy_tiles_clear_transparent_pixels()
    {
        const int w = 600, h = 300;
        var proxy = Proxy(w, h);
        var transform = SourceColorTransform.Create(proxy.Profile, false, WorkingColorSpace.Srgb);

        byte[] Read(SourceTileCache cache)
        {
            var image = new WorkingSpaceImage(new ProxyRawTiles(proxy), transform, 1, 1, cache);
            var all = new byte[w * h * 8];
            image.ReadRegion(0, 0, w, h, all, w * 8);
            return all;
        }

        var pool = DirtyPool();
        var cache = new SourceTileCache(0, pool);
        Assert.Equal(Read(new SourceTileCache(0, new TileBufferPool(0))), Read(cache));
        cache.Clear();
        Assert.Equal(0, pool.Outstanding);
    }

    [Fact]
    public void Tile_buffers_return_to_the_pool_after_a_failed_read()
    {
        var proxy = Proxy(600, 300);
        var pool = new TileBufferPool();
        var cache = new SourceTileCache(SourceTileCache.DefaultCapacityBytes, pool);
        var transform = SourceColorTransform.Create(proxy.Profile, false, WorkingColorSpace.Srgb);
        var image = new WorkingSpaceImage(new FailingTiles(new ProxyRawTiles(proxy), 1, 1), transform, 1, 1, cache);

        Assert.Throws<IOException>(() => image.ReadRegion(0, 0, 600, 300, new byte[600 * 300 * 8], 600 * 8));
        Assert.Throws<IOException>(() => image.ReadRegion(256, 256, 10, 10, new byte[10 * 10 * 8], 10 * 8));
        image.ReadRegion(0, 0, 600, 200, new byte[600 * 200 * 8], 600 * 8);
        Assert.True(pool.Outstanding > 0);
        cache.Clear();
        Assert.Equal(0, pool.Outstanding);
    }

    [Fact]
    public void Tile_buffers_return_to_the_pool_after_a_cancelled_export()
    {
        using var dir = new TempDir();
        var pa = TestImages.Write(dir.File("a.tif"), 900, 700);
        using var f = new ProjectFixture(dir, 600, 400);
        var a = f.AddSource(pa, 900, 700);
        f.WovenScene(a, a);
        f.WaitAll(SourceStage.Ready);
        var pool = new TileBufferPool();
        var cache = new SourceTileCache(1L << 20, pool);
        using var cts = new CancellationTokenSource();

        using (var source = ProjectRender.FromPyramids(f.Project, f.Sources, TilePixelFormat.Rgba8Premultiplied, cache, ProjectRender.ReferenceRenderer))
        {
            var job = new ExportJob(source, [new ExportTarget(dir.File("x.png"), ExportFormat.Png)]) { Options = ExportOptions.Default with { BandHeight = 64 } };
            Assert.ThrowsAny<OperationCanceledException>(() => Exporter.Run(job, new CancelOnProgress(cts), cts.Token));
        }

        Assert.True(cache.Misses > 0);
        cache.Clear();
        Assert.Equal(0, pool.Outstanding);
    }

    [Fact]
    public void Pool_keeps_at_most_the_configured_idle_buffers_per_size()
    {
        const int kept = 4;
        var pool = new TileBufferPool(kept);
        int[] lengths = [256 * 256 * 4, 128 * 256 * 4, 77 * 13 * 4];
        foreach (var length in lengths)
        {
            var first = Enumerable.Range(0, 10).Select(_ => pool.Rent(length)).ToList();
            Assert.All(first, x => Assert.True(x.Length >= length));
            first.ForEach(pool.Return);
            var second = Enumerable.Range(0, 10).Select(_ => pool.Rent(length)).ToList();
            Assert.Equal(kept, second.Count(x => first.Any(y => ReferenceEquals(x, y))));
            second.ForEach(pool.Return);
        }

        Assert.Equal(0, pool.Outstanding);
    }

    /// <summary>A pool whose idle buffers hold non-zero samples, so a read that relies on cleared memory shows up.</summary>
    private static TileBufferPool DirtyPool()
    {
        var pool = new TileBufferPool();
        var held = new List<ushort[]>();
        for (var length = 16; length <= 1 << 18; length <<= 1)
            for (var i = 0; i < 8; i++)
            {
                var buffer = pool.Rent(length);
                buffer.AsSpan().Fill(0xA5A5);
                held.Add(buffer);
            }

        held.ForEach(pool.Return);
        return pool;
    }

    /// <summary>Premultiplied RGBA with fully transparent, partly transparent and opaque pixels.</summary>
    private static ProxyImage Proxy(int w, int h)
    {
        var random = new Random(5);
        var pixels = new byte[w * h * 4];
        for (var i = 0; i < w * h; i++)
        {
            var a = i % 7 == 0 ? 0 : i % 5 == 0 ? random.Next(1, 255) : 255;
            for (var c = 0; c < 3; c++) pixels[4 * i + c] = (byte)random.Next(0, a + 1);
            pixels[4 * i + 3] = (byte)a;
        }

        return new ProxyImage(w, h, pixels, SourceColorProfile.Embedded(IccProfiles.AdobeRgbCompatible), w, h);
    }

    private sealed class FailingTiles(IRawTiles inner, int column, int row) : IRawTiles
    {
        public int Width => inner.Width;
        public int Height => inner.Height;
        public int TileSize => inner.TileSize;

        public RawTile Read(int c, int r, TileBufferPool buffers) =>
            c == column && r == row ? throw new IOException("Tile data is unreadable.") : inner.Read(c, r, buffers);
    }

    private sealed class CancelOnProgress(CancellationTokenSource cts) : IProgress<double>
    {
        public void Report(double value)
        {
            if (value > 0) cts.Cancel();
        }
    }
}
