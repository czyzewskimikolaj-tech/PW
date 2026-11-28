using System.Diagnostics;
using PhotoWeaving.Cli.Export;
using PhotoWeaving.Cli.Sources;
using PhotoWeaving.Core.Geometry;
using PhotoWeaving.Core.Model;
using PhotoWeaving.Imaging.Cache;
using PhotoWeaving.Imaging.Export;
using PhotoWeaving.Imaging.Sources;
using Xunit.Abstractions;

namespace PhotoWeaving.Cli.Tests;

/// <summary>Blocks from the sources' state, the WebP limit and the source tile cache on the project path.</summary>
public sealed class ExportBlockTests(ITestOutputHelper output)
{
    [Fact]
    public void Proxy_only_mode_blocks_full_resolution_and_exports_proxy_size_from_proxies()
    {
        using var dir = new TempDir();
        // 16-bit sources: a pyramid (≥ 720 KB) never fits next to its proxy (480 KB, RGBA8) under the limit, whichever
        // proxy is planned first; both proxies (2 × 480 KB) fit.
        var pa = TestImages.Write(dir.File("a.tif"), 400, 300, sixteenBit: true);
        var pb = TestImages.Write(dir.File("b.tif"), 400, 300, alpha: true, sixteenBit: true, seed: 3);
        using var f = new ProjectFixture(dir, 3000, 2000, cacheLimitBytes: 1_100_000);
        var a = f.AddSource(pa, 400, 300);
        var b = f.AddSource(pb, 400, 300);
        f.WovenScene(a, b);
        f.WaitAll(SourceStage.ProxyOnly);

        ExportTarget Png(string name, int? side) => new(dir.File(name), ExportFormat.Png, LongSide: side);
        var request = new ProjectExportRequest(f.Project, f.Sources, [Png("full.png", null), Png("p2560.png", 2560), Png("p2561.png", 2561)]);
        var readiness = ProjectExport.Readiness(request);
        Assert.False(readiness.FullResolutionAllowed);
        Assert.Empty(readiness.WithoutProxy);
        Assert.True(readiness.Reasons.HasFlag(ExportBlockReasons.CacheLimit));
        Assert.Equal(2560, readiness.MaxLongSidePx);
        var blocks = ProjectExport.Check(request);
        Assert.Equal([(0, ExportBlockReason.FullResolutionUnavailable), (2, ExportBlockReason.FullResolutionUnavailable)],
            blocks.Select(x => (x.TargetIndex, x.Reason)).ToArray());
        var e = Assert.Throws<ExportBlockedException>(() => ProjectExport.Run(request));
        Assert.All(e.Blocks, x => Assert.Equal(ExportBlockReason.FullResolutionUnavailable, x.Reason));

        var small = new ProjectExportRequest(f.Project, f.Sources, [Png("small.png", 180), Png("tiny.png", 90)]);
        var result = ProjectExport.Run(small);
        Assert.Equal([(180, 120), (90, 60)], result.Files.Select(x => (x.Width, x.Height)).ToArray());

        using var proxy = ProjectRender.FromProxies(f.Project, f.Sources, 180, TilePixelFormat.Rgba8Premultiplied);
        var px = new byte[180 * 120 * 4];
        proxy.RenderTile(new TileRect(0, 0, 180, 120), px, 180 * 4, CancellationToken.None);
        var d = Decoded.Load(dir.File("small.png"));
        var max = 0;
        for (var i = 0; i < px.Length; i++) max = Math.Max(max, Math.Abs(d.Samples[i] - px[i]));
        Assert.InRange(max, 0, 1);
    }

    [Fact]
    public void Source_without_proxy_blocks_every_target()
    {
        using var dir = new TempDir();
        var pa = TestImages.Write(dir.File("a.tif"), 400, 300);
        using var f = new ProjectFixture(dir, 240, 160);
        var a = f.AddSource(pa, 400, 300);
        var missing = f.AddSource(dir.File("gone.tif"), 400, 300);
        f.WovenScene(a, missing);
        f.WaitFor(s => s[a]?.Stage == SourceStage.Ready && s[missing]?.Stage == SourceStage.Failed, "a ready, missing failed");

        var request = new ProjectExportRequest(f.Project, f.Sources,
            [new(dir.File("x.png"), ExportFormat.Png), new(dir.File("y.png"), ExportFormat.Png, LongSide: 50)]);
        var readiness = ProjectExport.Readiness(request);
        Assert.Equal([missing], readiness.WithoutProxy);
        Assert.Equal([0, 1], ProjectExport.Check(request).Where(x => x.Reason == ExportBlockReason.SourceWithoutProxy).Select(x => x.TargetIndex).ToArray());
        Assert.Throws<ExportBlockedException>(() => ProjectExport.Run(request));
        Assert.False(File.Exists(dir.File("x.png")));
        Assert.Throws<SourcesNotReadyException>(() => ProjectRender.FromProxies(f.Project, f.Sources, 50, TilePixelFormat.Rgba8Premultiplied));
    }

    [Fact]
    public void WebP_pixel_limit_is_enforced_before_rendering()
    {
        using var dir = new TempDir();
        var pa = TestImages.Write(dir.File("a.tif"), 400, 300);
        using var f = new ProjectFixture(dir, 5000, 4001);
        var a = f.AddSource(pa, 400, 300);
        f.WovenScene(a, a);
        f.WaitAll(SourceStage.Ready);

        var request = new ProjectExportRequest(f.Project, f.Sources,
        [
            new(dir.File("full.webp"), ExportFormat.WebPLossless),
            new(dir.File("lossy.webp"), ExportFormat.WebPLossy, LongSide: 5000),
            new(dir.File("small.webp"), ExportFormat.WebPLossy, LongSide: 4000),
        ]);
        Assert.Equal(20_000_000, ExportLimits.WebPMaxPixels);
        Assert.Equal([(0, ExportBlockReason.WebPPixelLimit), (1, ExportBlockReason.WebPPixelLimit)],
            ProjectExport.Check(request).Select(x => (x.TargetIndex, x.Reason)).ToArray());
        var watch = Stopwatch.StartNew();
        var e = Assert.Throws<ExportBlockedException>(() => ProjectExport.Run(request));
        Assert.Equal(2, e.Blocks.Count);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), $"blocked after {watch.Elapsed}");
        Assert.Empty(Directory.GetFiles(dir.Path, "*.webp*"));

        // 5000 × 4000 = 20 Mpx is still allowed.
        f.Project = ProjectEdits.SetCanvas(f.Project, Canvas.TryCreate(5000, 4000).Canvas!);
        Assert.Empty(ProjectExport.Check(request with { Project = f.Project, Targets = [request.Targets[0]] }));
    }

    [Fact]
    public void Source_tile_cache_converts_each_source_tile_once()
    {
        using var dir = new TempDir();
        var pa = TestImages.Write(dir.File("a.tif"), 640, 420, sixteenBit: true);
        var pb = TestImages.Write(dir.File("b.tif"), 500, 520, alpha: true, profile: "p3", seed: 2);
        using var f = new ProjectFixture(dir, 240, 160);
        var a = f.AddSource(pa, 640, 420);
        var b = f.AddSource(pb, 500, 520, new SourceTransform(new RelPoint(0.05, 0.02), 0.8, 12));
        f.WovenScene(a, b);
        f.WaitAll(SourceStage.Ready);
        var options = ExportOptions.Default with { BandHeight = 64 };

        (long Conversions, TimeSpan Elapsed) Export(SourceTileCache? cache, string name)
        {
            using var source = ProjectRender.FromPyramids(f.Project, f.Sources, TilePixelFormat.Rgba8Premultiplied, cache, ProjectRender.ReferenceRenderer);
            var r = Exporter.Run(new ExportJob(source, [new ExportTarget(dir.File(name), ExportFormat.Png)]) { Options = options });
            return (source.SourceTileConversions, r.Elapsed);
        }

        var without = Export(null, "without.png");
        var cache = new SourceTileCache();
        var with = Export(cache, "with.png");
        output.WriteLine($"source tile conversions: without cache {without.Conversions} ({without.Elapsed.TotalSeconds:F2} s), " +
            $"with cache {with.Conversions} ({with.Elapsed.TotalSeconds:F2} s), hits {cache.Hits}, {cache.Bytes >> 10} KiB held");
        Assert.True(with.Conversions <= 12, $"{with.Conversions} conversions for 12 source tiles");
        Assert.True(without.Conversions > 2 * with.Conversions);
        Assert.Equal(File.ReadAllBytes(dir.File("without.png")), File.ReadAllBytes(dir.File("with.png")));
    }
}
