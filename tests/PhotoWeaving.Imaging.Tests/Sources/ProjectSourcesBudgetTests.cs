using System.Diagnostics;
using PhotoWeaving.Core.Model;
using PhotoWeaving.Imaging.Cache;
using PhotoWeaving.Imaging.Import;
using PhotoWeaving.Imaging.Pyramid;
using PhotoWeaving.Imaging.Sources;
using PhotoWeaving.Imaging.Tests.Import;
using PhotoWeaving.Imaging.Tests.Pyramid;
using Xunit.Abstractions;
using static PhotoWeaving.Imaging.Tests.Sources.SourcesTestSupport;

namespace PhotoWeaving.Imaging.Tests.Sources;

/// <summary>The cache limit wins; raising it builds the missing pyramid without a restart.</summary>
public class ProjectSourcesBudgetTests(ITestOutputHelper output)
{
    [Fact]
    [Trait("Category", "Slow")]
    public void Limit_of_1_gb_with_two_sources_then_raised()
    {
        try
        {
            Run();
        }
        finally
        {
            ReleaseNativeMemory();
        }
    }

    private void Run()
    {
        using var dir = new TempDir();
        var watch = Stopwatch.StartNew();
        var small = WriteGradient(dir.File("small.tif"), 4000, 3000);
        // 16-bit RGBA, 108 Mpx: its pyramid estimate alone is above 1 GiB.
        var large = WriteGradient(dir.File("large.tif"), 12_000, 9_000, alpha: true, sixteenBit: true);
        var largeEstimate = PyramidCache.EstimatePayloadBytes(SourceImporter.Inspect(large));
        Assert.True(largeEstimate > CacheSettings.GiB, $"estimate {largeEstimate}");
        var generated = watch.Elapsed;

        var (a, b) = (new SourceId(1), new SourceId(2));
        var cacheDir = dir.File("cache");
        var settings = Settings(cacheDir, CacheSettings.GiB);
        using var store = CacheStore.Open(settings);
        using var sources = new ProjectSources(store, 12_000);
        sources.Add(a, small, Fingerprint(small));
        sources.Add(b, large, Fingerprint(large));

        var limited = WaitFor(sources, s => s[a]?.Stage == SourceStage.Ready && s[b]?.Stage == SourceStage.ProxyOnly && sources.IsIdle,
            "one pyramid, one proxy only");
        var bs = limited[b]!;
        Assert.Equal(ProxyOnlyReason.CacheLimit, bs.ProxyOnlyReason);
        Assert.True(bs.MissingBytes > 0);
        Assert.False(bs.ProxyInMemory);
        Assert.NotNull(sources.GetProxy(b));
        Assert.False(limited.Export.FullResolutionAllowed);
        Assert.True(limited.Export.Reasons.HasFlag(ExportBlockReasons.CacheLimit));
        Assert.Equal([b], limited.Export.AffectedSources);
        Assert.True(limited.Export.MissingLimitBytes > 0);
        Assert.Equal(2560, limited.Export.MaxProxyOnlyLongSidePx);
        Assert.True(store.GetStatus().UsedBytes <= CacheSettings.GiB);
        var limitedAt = watch.Elapsed;

        store.Reconfigure(settings.WithLimit(limited.Plan!.SuggestedLimitBytes));
        var raised = WaitFor(sources, s => s[b]?.Stage == SourceStage.Ready && sources.IsIdle, "second pyramid built");
        Assert.True(raised.Export.FullResolutionAllowed);
        Assert.Equal(SourceStage.Ready, raised[a]!.Stage);
        using (var lease = sources.AcquirePyramid(b)) Assert.Equal(12_000, lease!.Reader.Info.WidthPx);

        PyramidResourceTests.Notice(output,
            $"limit 1 GiB, two sources: generate {generated.TotalSeconds:F1} s, plan settled {limitedAt.TotalSeconds:F1} s, " +
            $"second pyramid {(watch.Elapsed - limitedAt).TotalSeconds:F1} s; estimate {largeEstimate / 1048576} MB, " +
            $"real {store.GetStatus().CommittedBytes / 1048576} MB committed");
    }
}
