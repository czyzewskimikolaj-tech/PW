using PhotoWeaving.Imaging.Cache;
using PhotoWeaving.Imaging.Import;
using PhotoWeaving.Imaging.Pyramid;
using PhotoWeaving.Imaging.Tests.Import;
using Xunit.Abstractions;

namespace PhotoWeaving.Imaging.Tests.Pyramid;

/// <summary>Short stability: interrupted or damaged pyramids are detected and rebuilt.</summary>
[Collection(ProcessMeasurementCollection.Name)]
public class PyramidStabilityTests(ITestOutputHelper output)
{
    private static (string Path, SourceInfo Info, CacheKey Key) Source(Import.TempDir dir)
    {
        var path = TestImages.Write(dir, "src", PyramidTestSupport.RandomPixels(5121, 401, 4, 16, 1), SourceFormat.Png);
        return (path, SourceImporter.Inspect(path), PyramidCache.KeyFor(Core.Files.SourceFiles.ComputeFingerprint(path)));
    }

    [Fact]
    public void Cancelled_build_leaves_nothing_and_rebuild_succeeds()
    {
        using var dir = new Import.TempDir();
        var (path, info, key) = Source(dir);
        var cacheDir = dir.File("cache");
        using var store = CacheStore.Open(new CacheSettings(cacheDir, 4 * CacheSettings.GiB, 0));
        using var cts = new CancellationTokenSource();
        var progress = new SyncProgress(p => { if (p >= 0.5) cts.Cancel(); });
        Assert.ThrowsAny<OperationCanceledException>(() => PyramidCache.Build(store, key, path, info, progress, cts.Token));
        Assert.False(store.Contains(key));
        Assert.Empty(Directory.EnumerateFiles(cacheDir, "*.pwtmp"));
        Assert.Equal(0, store.GetStatus().UsedBytes);

        Assert.True(PyramidCache.Build(store, key, path, info).Committed);
        var (status, reader) = PyramidCache.TryOpen(store, key);
        using (reader) Assert.Equal(CacheLookupStatus.Hit, status);
    }

    [Fact]
    public void Truncated_entry_is_detected_and_rebuilt()
    {
        using var dir = new Import.TempDir();
        var (path, info, key) = Source(dir);
        var cacheDir = dir.File("cache");
        var settings = new CacheSettings(cacheDir, 4 * CacheSettings.GiB, 0);
        using (var store = CacheStore.Open(settings)) Assert.True(PyramidCache.Build(store, key, path, info).Committed);

        var entry = Path.Combine(cacheDir, key.Stem + ".pwc");
        using (var fs = new FileStream(entry, FileMode.Open, FileAccess.Write)) fs.SetLength(fs.Length / 2);

        using var reopened = CacheStore.Open(settings);
        var (status, reader) = PyramidCache.TryOpen(reopened, key);
        Assert.Null(reader);
        Assert.NotEqual(CacheLookupStatus.Hit, status);
        Assert.True(PyramidCache.Build(reopened, key, path, info).Committed);
        var (again, rebuilt) = PyramidCache.TryOpen(reopened, key);
        using (rebuilt)
        {
            Assert.Equal(CacheLookupStatus.Hit, again);
            Assert.Equal(info.WidthPx, rebuilt!.Info.WidthPx);
        }
    }

    [Fact]
    public void Repeated_builds_and_reads_do_not_leak() =>
        IsolatedProcess.Run(output, typeof(PyramidStabilityTests), nameof(RepeatedBuildsScenario));

    [IsolatedScenario]
    internal static void RepeatedBuildsScenario()
    {
        using var dir = new Import.TempDir();
        var (path, info, key) = Source(dir);
        using var store = CacheStore.Open(new CacheSettings(dir.File("cache"), 4 * CacheSettings.GiB, 0));

        void Round()
        {
            store.Remove(key);
            Assert.True(PyramidCache.Build(store, key, path, info).Committed);
            var (_, reader) = PyramidCache.TryOpen(store, key);
            using (reader) Assert.Equal(1000 * 150 * 8, reader!.ReadRegion(1, 100, 50, 1000, 150).Length);
        }

        // Warm-up as in ProjectSourcesStabilityTests: lazily loaded runtime assemblies (2 descriptors each) and the
        // RSS climb settle before the first reading.
        for (var i = 0; i < 8; i++) Round();
        ProcessStats.Settle();
        var rssBefore = ProcessStats.RssBytes();
        var handlesBefore = ProcessStats.OpenHandles();
        var fdsBefore = ProcessStats.Descriptors();
        for (var i = 0; i < 20; i++) Round();
        ProcessStats.Settle();
        var rssAfter = ProcessStats.RssBytes();
        var handlesAfter = ProcessStats.OpenHandles();
        var fdsAfter = ProcessStats.Descriptors();
        IsolatedProcess.Notice($"20x build+read: RSS {rssBefore / 1048576} -> {rssAfter / 1048576} MB, " +
                                            $"handles {handlesBefore} -> {handlesAfter} (new: {ProcessStats.NewDescriptors(fdsBefore, fdsAfter)})");
        var handleMargin = Directory.Exists("/proc/self/fd") ? 0 : 32;
        Assert.True(handlesAfter <= handlesBefore + handleMargin, $"handles grew from {handlesBefore} to {handlesAfter}; new: {ProcessStats.NewDescriptors(fdsBefore, fdsAfter)}");
        Assert.True(rssAfter - rssBefore <= 64L * 1024 * 1024, $"RSS grew by {(rssAfter - rssBefore) / 1048576} MB");
    }

    private sealed class SyncProgress(Action<double> report) : IProgress<double>
    {
        public void Report(double value) => report(value);
    }
}
