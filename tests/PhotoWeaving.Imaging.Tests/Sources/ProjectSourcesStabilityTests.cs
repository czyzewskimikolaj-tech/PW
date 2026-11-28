using PhotoWeaving.Core.Files;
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

/// <summary>Decision 41 (short stability): repeated open/close with builds, reads while another source rebuilds.</summary>
[Collection(ProcessMeasurementCollection.Name)]
public class ProjectSourcesStabilityTests(ITestOutputHelper output)
{
    private static readonly SourceId A = new(1);
    private static readonly SourceId B = new(2);

    [Fact]
    public void Twenty_project_open_close_cycles_with_builds_do_not_leak() =>
        IsolatedProcess.Run(output, typeof(ProjectSourcesStabilityTests), nameof(OpenCloseCyclesScenario));

    [IsolatedScenario]
    internal static void OpenCloseCyclesScenario()
    {
        using var dir = new TempDir();
        var pa = TestImages.WriteNoise(dir, "a", 3000, 2000, SourceFormat.Tiff);
        var pb = TestImages.WriteNoise(dir, "b", 2800, 1800, SourceFormat.Png);
        var (fa, fb) = (Fingerprint(pa), Fingerprint(pb));
        var cacheDir = dir.File("cache");
        using var store = CacheStore.Open(Settings(cacheDir));

        void Cycle(int i)
        {
            store.Remove(PyramidCache.KeyFor(fa));
            store.Remove(PyramidCache.KeyFor(fb));
            using var sources = new ProjectSources(store, 3000);
            sources.Add(A, pa, fa);
            sources.Add(B, pb, fb);
            if (i % 2 == 0)
            {
                WaitFor(sources, s => s.Sources.All(x => x.Stage == SourceStage.Ready), "both ready");
                using var lease = sources.AcquirePyramid(B);
                Assert.Equal(1000 * 500 * 3, lease!.Reader.ReadRegion(0, 100, 100, 1000, 500).Length);
            }
            else
            {
                WaitFor(sources, s => s.Sources.Any(x => x.Stage == SourceStage.Building), "a build");
            }
        }

        // Warm-up to the plateau: in an earlier measurement the climb took up to 53 MB of the 64 MB margin after 3 cycles.
        // Readings use LeakMeter: after a plain GC.Collect the GC kept 139-205 MB of free regions committed (Linux, E3b-CLI2),
        // which moved the RSS by more than the margin between runs without any leak.
        LeakMeter.Read();
        for (var i = 0; i < 8; i++) Cycle(i);
        var before = LeakMeter.Read();
        var handlesBefore = ProcessStats.OpenHandles();
        var fdsBefore = ProcessStats.Descriptors();
        var trace = new List<string> { "0: " + before };
        for (var i = 0; i < 20; i++)
        {
            Cycle(i);
            if ((i + 1) % 5 == 0 && i < 19) trace.Add($"{i + 1}: {LeakMeter.Read()}");
        }
        var after = LeakMeter.Read();
        trace.Add("20: " + after);
        var handlesAfter = ProcessStats.OpenHandles();
        var fdsAfter = ProcessStats.Descriptors();

        IsolatedProcess.Notice($"20x open/close with builds: {LeakMeter.MetricName} {before.Bytes >> 20} -> {after.Bytes >> 20} MB, " +
                               $"handles {handlesBefore} -> {handlesAfter} (new: {ProcessStats.NewDescriptors(fdsBefore, fdsAfter)}); " +
                               "after cycles " + string.Join(" | ", trace));
        Assert.Empty(TempFiles(cacheDir));
        Assert.Equal(0, store.GetStatus().PinnedBytes);
        var handleMargin = Directory.Exists("/proc/self/fd") ? 0 : 32;
        Assert.True(handlesAfter <= handlesBefore + handleMargin, $"handles grew from {handlesBefore} to {handlesAfter}; new: {ProcessStats.NewDescriptors(fdsBefore, fdsAfter)}");
        Assert.True(after.Bytes - before.Bytes <= 64L * 1024 * 1024,
            $"{LeakMeter.MetricName} grew by {(after.Bytes - before.Bytes) >> 20} MB; after cycles {string.Join(" | ", trace)}");
    }

    [Fact]
    public async Task Parallel_reads_continue_while_another_source_rebuilds()
    {
        using var dir = new TempDir();
        var pa = TestImages.WriteNoise(dir, "a", 3000, 2000, SourceFormat.Tiff);
        var pb = dir.File("b.tif");
        WriteGradient(pb, 6000, 4000);
        using var store = CacheStore.Open(Settings(dir.File("cache")));
        using var sources = new ProjectSources(store, 6000);
        using var recorder = new StageRecorder(sources);
        sources.Add(A, pa, Fingerprint(pa));
        sources.Add(B, pb, Fingerprint(pb));
        WaitFor(sources, s => s.Sources.All(x => x.Stage == SourceStage.Ready), "both ready");

        var rng = new Random(7);
        var regions = Enumerable.Range(0, 16).Select(_ =>
        {
            var (w, h) = (rng.Next(1, 700), rng.Next(1, 700));
            return (Level: 0, X: rng.Next(0, 3000 - w), Y: rng.Next(0, 2000 - h), W: w, H: h);
        }).ToArray();
        byte[][] expected;
        using (var lease = sources.AcquirePyramid(A))
            expected = regions.Select(r => lease!.Reader.ReadRegion(r.Level, r.X, r.Y, r.W, r.H)).ToArray();

        WriteGradient(pb, 6000, 4000, seed: 5);
        var before = recorder.History(B).Count;
        Assert.True(sources.ApplyCheck(new SourceCheck(B, SourceFileState.Changed, Fingerprint(pb)), pb));

        var reads = 0;
        var rebuilt = false;
        var readers = Enumerable.Range(0, 4).Select(t => Task.Run(() =>
        {
            var i = t;
            while (!Volatile.Read(ref rebuilt) || Volatile.Read(ref reads) < 64)
            {
                var k = i++ % regions.Length;
                var r = regions[k];
                using var lease = sources.AcquirePyramid(A);
                Assert.NotNull(lease);
                Assert.Equal(expected[k], lease.Reader.ReadRegion(r.Level, r.X, r.Y, r.W, r.H));
                Interlocked.Increment(ref reads);
            }
        })).ToArray();
        WaitFor(sources, _ => recorder.History(B).Skip(before).Any(s => s.Stage == SourceStage.Building) &&
                              sources.Current[B]!.Stage == SourceStage.Ready, "B rebuilt");
        Volatile.Write(ref rebuilt, true);
        await Task.WhenAll(readers);
        Assert.True(reads >= 64);
        Assert.Equal(SourceStage.Ready, sources.Current[A]!.Stage);
        PyramidResourceTests.Notice(output, $"parallel reads during rebuild of another source: {reads} reads, 4 threads");
    }
}
