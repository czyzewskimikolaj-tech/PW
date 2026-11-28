using System.Diagnostics;
using PhotoWeaving.Core.Model;
using PhotoWeaving.Imaging.Cache;
using PhotoWeaving.Imaging.Import;
using PhotoWeaving.Imaging.Sources;
using PhotoWeaving.Imaging.Tests.Import;
using static PhotoWeaving.Imaging.Tests.Sources.SourcesTestSupport;

namespace PhotoWeaving.Imaging.Tests.Sources;

/// <summary>An exception thrown by a <see cref="ProjectSources.Changed"/> subscriber does not break the service.</summary>
public class ProjectSourcesHandlerFaultTests
{
    private static readonly SourceId A = new(1);
    private static readonly SourceId B = new(2);

    private sealed class HandlerBug() : InvalidOperationException("UI handler bug");

    /// <summary>Like <see cref="SourcesTestSupport.WaitFor"/>, but a recorded handler fault is expected here.</summary>
    private static SourcesSnapshot Poll(ProjectSources sources, Func<SourcesSnapshot, bool> condition, string what)
    {
        var watch = Stopwatch.StartNew();
        while (true)
        {
            var snapshot = sources.Current;
            if (condition(snapshot)) return snapshot;
            if (snapshot.Sources.Any(s => s.Stage == SourceStage.Failed) || watch.Elapsed > TimeSpan.FromSeconds(60))
                Assert.Fail($"Gave up waiting for {what}; state: {Describe(snapshot)}");
            Thread.Sleep(5);
        }
    }

    [Fact]
    public void Throwing_handler_on_every_snapshot_does_not_fail_a_good_source()
    {
        using var dir = new TempDir();
        var path = TestImages.WriteNoise(dir, "a", 3000, 2000, SourceFormat.Tiff);
        using var store = CacheStore.Open(Settings(dir.File("cache")));
        var sources = new ProjectSources(store, 3000);
        var calls = 0;
        var later = 0;
        sources.Changed += (_, _) =>
        {
            Interlocked.Increment(ref calls);
            throw new HandlerBug();
        };
        sources.Changed += (_, _) => Interlocked.Increment(ref later);

        sources.Add(A, path, Fingerprint(path));
        var ready = Poll(sources, s => s[A]?.Stage == SourceStage.Ready && sources.IsIdle, "source ready");

        Assert.Null(ready[A]!.Error);
        Assert.NotNull(sources.GetProxy(A));
        sources.Dispose();
        Assert.IsType<HandlerBug>(sources.LastFault);
        Assert.True(calls > 0);
        Assert.Equal(calls, later);
    }

    [Fact]
    public void Throwing_handler_on_the_ready_snapshot_keeps_both_lanes_running()
    {
        using var dir = new TempDir();
        var pa = TestImages.WriteNoise(dir, "a", 3000, 2000, SourceFormat.Tiff);
        var pb = TestImages.WriteNoise(dir, "b", 2000, 1500, SourceFormat.Png);
        using var store = CacheStore.Open(Settings(dir.File("cache")));
        var sources = new ProjectSources(store, 3000);
        sources.Changed += (_, e) =>
        {
            if (e.Snapshot.Sources.Any(s => s.Stage == SourceStage.Ready)) throw new HandlerBug();
        };

        sources.Add(A, pa, Fingerprint(pa));
        // The state turns Ready just before its snapshot is published, so wait for the handler's fault too.
        Poll(sources, s => s[A]?.Stage == SourceStage.Ready && sources.IsIdle && sources.LastFault is HandlerBug,
            "first source ready and published");

        sources.Add(B, pb, Fingerprint(pb));
        Poll(sources, s => s[B]?.Stage == SourceStage.Ready && sources.IsIdle, "second source ready");
        using (var lease = sources.AcquirePyramid(B)) Assert.Equal(2000, lease!.Reader.Info.WidthPx);

        var dispose = Record.Exception(sources.Dispose);
        Assert.Null(dispose);
    }
}
