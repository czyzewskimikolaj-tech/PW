using PhotoWeaving.Core.Files;
using PhotoWeaving.Core.Model;
using PhotoWeaving.Imaging.Cache;
using PhotoWeaving.Imaging.Import;
using PhotoWeaving.Imaging.Pyramid;
using PhotoWeaving.Imaging.Sources;
using PhotoWeaving.Imaging.Tests.Import;
using static PhotoWeaving.Imaging.Tests.Sources.SourcesTestSupport;

namespace PhotoWeaving.Imaging.Tests.Sources;

/// <summary>State machine of <see cref="ProjectSources"/>.</summary>
public class ProjectSourcesTests
{
    private static readonly SourceId A = new(1);
    private static readonly SourceId B = new(2);

    [Fact]
    public void Import_goes_through_proxy_and_building_to_ready_then_reopens_from_cache()
    {
        using var dir = new TempDir();
        var path = TestImages.WriteNoise(dir, "a", 6000, 4000, SourceFormat.Tiff);
        var fp = Fingerprint(path);
        using var store = CacheStore.Open(Settings(dir.File("cache")));

        using (var sources = new ProjectSources(store, 6000))
        using (var recorder = new StageRecorder(sources))
        {
            sources.Add(A, path, fp);
            var ready = WaitStage(sources, A, SourceStage.Ready);
            WaitIdle(sources);
            WaitFor(sources, _ => recorder.Stages(A).Contains(SourceStage.Ready), "recorded Ready");

            Assert.Equal([SourceStage.Loading, SourceStage.Proxy, SourceStage.Building, SourceStage.Ready], recorder.Stages(A));
            var progress = recorder.History(A).Where(s => s.Stage == SourceStage.Building).Select(s => s.BuildProgress).ToList();
            Assert.True(progress.Distinct().Count() >= 3, $"progress values: {string.Join(", ", progress)}");
            Assert.Equal(progress.Order(), progress);
            Assert.False(ready[A]!.ProxyInMemory);
            Assert.True(ready.Export.FullResolutionAllowed);
            Assert.Equal(6000, sources.GetProxy(A)!.SourceWidthPx);
            using var lease = sources.AcquirePyramid(A);
            Assert.Equal((6000, 4000), (lease!.Reader.Info.WidthPx, lease.Reader.Info.HeightPx));
            Assert.True(store.Contains(CacheKey.Proxy(fp, ProjectSources.ProxyKeyParameters)));
        }

        using (var sources = new ProjectSources(store, 6000))
        using (var recorder = new StageRecorder(sources))
        {
            sources.Add(A, path, fp);
            WaitStage(sources, A, SourceStage.Ready);
            Assert.DoesNotContain(SourceStage.Building, recorder.Stages(A));
        }
    }

    [Fact]
    public void Truncated_pyramid_entry_is_rebuilt()
    {
        using var dir = new TempDir();
        var path = TestImages.WriteNoise(dir, "a", 3000, 2000, SourceFormat.Tiff);
        var fp = Fingerprint(path);
        var cacheDir = dir.File("cache");
        using var store = CacheStore.Open(Settings(cacheDir));
        using (var sources = new ProjectSources(store, 3000))
        {
            sources.Add(A, path, fp);
            WaitStage(sources, A, SourceStage.Ready);
        }
        var entry = Path.Combine(cacheDir, PyramidCache.KeyFor(fp).Stem + ".pwc");
        using (var fs = new FileStream(entry, FileMode.Open, FileAccess.Write)) fs.SetLength(fs.Length / 2);

        using (var sources = new ProjectSources(store, 3000))
        using (var recorder = new StageRecorder(sources))
        {
            sources.Add(A, path, fp);
            WaitStage(sources, A, SourceStage.Ready);
            Assert.Contains(SourceStage.Building, recorder.Stages(A));
            using var lease = sources.AcquirePyramid(A);
            Assert.Equal(3000 * 2000 * 3, lease!.Reader.ReadRegion(0, 0, 0, 3000, 2000).Length);
        }
    }

    [Fact]
    public void Damage_found_while_reading_retires_the_reader_and_rebuilds()
    {
        using var dir = new TempDir();
        var path = TestImages.WriteNoise(dir, "a", 3000, 2000, SourceFormat.Tiff);
        var fp = Fingerprint(path);
        var cacheDir = dir.File("cache");
        using var store = CacheStore.Open(Settings(cacheDir));
        byte[] reference;
        using (var sources = new ProjectSources(store, 3000))
        {
            sources.Add(A, path, fp);
            WaitStage(sources, A, SourceStage.Ready);
            using var lease = sources.AcquirePyramid(A);
            reference = lease!.Reader.ReadRegion(0, 0, 0, 3000, 2000);
        }
        var entry = Path.Combine(cacheDir, PyramidCache.KeyFor(fp).Stem + ".pwc");
        using (var fs = new FileStream(entry, FileMode.Open, FileAccess.ReadWrite))
        {
            fs.Position = fs.Length / 3;
            var b = fs.ReadByte();
            fs.Position = fs.Length / 3;
            fs.WriteByte((byte)(b ^ 0x5A));
        }

        using (var sources = new ProjectSources(store, 3000))
        using (var recorder = new StageRecorder(sources))
        {
            sources.Add(A, path, fp);
            WaitStage(sources, A, SourceStage.Ready);
            using (var damaged = sources.AcquirePyramid(A))
            {
                Assert.ThrowsAny<IOException>(() =>
                {
                    foreach (var level in damaged!.Reader.Info.Levels)
                        damaged.Reader.ReadRegion(level.Index, 0, 0, level.Width, level.Height);
                });
                Assert.Null(sources.AcquirePyramid(A));
            }
            WaitFor(sources, _ => recorder.Stages(A).Contains(SourceStage.Building) && sources.Current[A]!.Stage == SourceStage.Ready,
                "rebuilt pyramid");
            using var rebuilt = sources.AcquirePyramid(A);
            Assert.Equal(reference, rebuilt!.Reader.ReadRegion(0, 0, 0, 3000, 2000));
        }
    }

    [Fact]
    public void Changed_or_unverified_source_is_rebuilt()
    {
        using var dir = new TempDir();
        var path = dir.File("a.tif");
        WriteGradient(path, 3000, 2000);
        var fp = Fingerprint(path);
        var cacheDir = dir.File("cache");
        using var store = CacheStore.Open(Settings(cacheDir));
        using var sources = new ProjectSources(store, 3000);
        using var recorder = new StageRecorder(sources);
        sources.Add(A, path, fp);
        WaitStage(sources, A, SourceStage.Ready);
        Assert.False(sources.ApplyCheck(new SourceCheck(A, SourceFileState.Unchanged, fp), path));

        WriteGradient(path, 3500, 2100, seed: 3);
        var changed = new SourceCheck(A, SourceFileState.Changed, Fingerprint(path));
        Assert.True(changed.NeedsProxyRebuild);
        var before = recorder.History(A).Count;
        Assert.True(sources.ApplyCheck(changed, path));
        WaitFor(sources, s => s[A]!.Stage == SourceStage.Ready && s[A]!.Info?.WidthPx == 3500, "rebuilt from changed source");
        WaitIdle(sources);
        // Changed is raised on a background thread after Current is updated: wait until the recorder has the Ready event too.
        WaitFor(sources, _ => recorder.History(A).Skip(before).Any(s => s.Stage == SourceStage.Ready), "recorded Ready");
        var after = recorder.History(A).Skip(before).Select(s => s.Stage).Distinct().ToList();
        Assert.Equal([SourceStage.Loading, SourceStage.Proxy, SourceStage.Building, SourceStage.Ready], after);
        Assert.Equal(3500, sources.GetProxy(A)!.SourceWidthPx);
        using (var lease = sources.AcquirePyramid(A)) Assert.Equal(3500, lease!.Reader.Info.WidthPx);
        Assert.True(store.Contains(PyramidCache.KeyFor(changed.Current!)));
        Assert.False(store.IsPinned(PyramidCache.KeyFor(fp)));

        // Unverified: the entries exist under the current fingerprint but are rebuilt anyway.
        before = recorder.History(A).Count;
        Assert.True(sources.ApplyCheck(new SourceCheck(A, SourceFileState.Unverified, changed.Current), path));
        WaitFor(sources, _ => recorder.History(A).Skip(before).Any(s => s.Stage == SourceStage.Building) &&
                              sources.Current[A]!.Stage == SourceStage.Ready, "rebuilt unverified source");
        Assert.Empty(TempFiles(cacheDir));
    }

    [Fact]
    public void Closing_the_project_during_a_build_leaves_no_partial_entry()
    {
        using var dir = new TempDir();
        var path = TestImages.WriteNoise(dir, "a", 8000, 6000, SourceFormat.Tiff);
        var fp = Fingerprint(path);
        var cacheDir = dir.File("cache");
        using var store = CacheStore.Open(Settings(cacheDir));
        var sources = new ProjectSources(store, 8000);
        sources.Add(A, path, fp);
        WaitFor(sources, s => s[A]!.Stage == SourceStage.Building && s[A]!.BuildProgress > 0.05, "build in progress");
        sources.Dispose();

        Assert.Empty(TempFiles(cacheDir));
        Assert.False(store.Contains(PyramidCache.KeyFor(fp)));
        Assert.True(store.Contains(CacheKey.Proxy(fp, ProjectSources.ProxyKeyParameters)));
        var status = store.GetStatus();
        Assert.Equal(status.CommittedBytes, status.UsedBytes);
        Assert.Equal(0, status.PinnedBytes);
        Assert.Throws<ObjectDisposedException>(() => sources.Add(B, path, fp));
    }

    [Fact]
    public async Task Removing_a_source_during_a_build_cancels_it()
    {
        using var dir = new TempDir();
        var big = TestImages.WriteNoise(dir, "a", 8000, 6000, SourceFormat.Tiff);
        var small = TestImages.WriteNoise(dir, "b", 3000, 2000, SourceFormat.Tiff);
        var fp = Fingerprint(big);
        var cacheDir = dir.File("cache");
        using var store = CacheStore.Open(Settings(cacheDir));
        using var sources = new ProjectSources(store, 8000);
        sources.Add(A, big, fp);
        sources.Add(B, small, Fingerprint(small));
        WaitFor(sources, s => s[A]!.Stage == SourceStage.Building && s[A]!.BuildProgress > 0.05, "build in progress");
        await sources.RemoveAsync(A);

        Assert.Null(sources.Current[A]);
        Assert.DoesNotContain(TempFiles(cacheDir), f => Path.GetFileName(f).StartsWith(PyramidCache.KeyFor(fp).Stem, StringComparison.Ordinal));
        Assert.False(store.Contains(PyramidCache.KeyFor(fp)));
        Assert.False(store.IsPinned(CacheKey.Proxy(fp, ProjectSources.ProxyKeyParameters)));
        var settled = WaitStage(sources, B, SourceStage.Ready);
        Assert.True(settled.Export.FullResolutionAllowed);
        Assert.Empty(TempFiles(cacheDir));
    }

    /// <summary>A built pyramid counts at its real size, an unbuilt one at the upper estimate.</summary>
    [Fact]
    public void Built_pyramid_counts_at_its_real_size_in_the_budget()
    {
        using var dir = new TempDir();
        var pa = WriteGradient(dir.File("a.tif"), 6000, 4000);
        var pb = WriteGradient(dir.File("b.tif"), 6000, 4000, seed: 1);
        var (fa, fb) = (Fingerprint(pa), Fingerprint(pb));
        var cacheDir = dir.File("cache");
        using var store = CacheStore.Open(Settings(cacheDir));
        using (var sources = new ProjectSources(store, 6000))
        {
            sources.Add(A, pa, fa);
            WaitStage(sources, A, SourceStage.Ready);
        }
        var estimate = PyramidCache.EstimatePayloadBytes(SourceImporter.Inspect(pb));
        var keyA = PyramidCache.KeyFor(fa);
        var keyB = PyramidCache.KeyFor(fb);
        var actualA = new FileInfo(Path.Combine(cacheDir, keyA.Stem + ".pwc")).Length;
        var estimateFileB = CacheEntryFormat.FileLength(estimate, keyB);
        var committed = store.GetStatus().CommittedBytes;
        var limit = committed + estimateFileB + (20L << 20);
        Assert.True(actualA * 2 < CacheEntryFormat.FileLength(estimate, keyA), $"gradient pyramid should compress: {actualA}");
        var estimatesOnly = committed - actualA + CacheEntryFormat.FileLength(estimate, keyA) + estimateFileB;
        Assert.True(estimatesOnly > limit, $"with estimates only ({estimatesOnly} B) the project must not fit {limit} B");
        store.Reconfigure(Settings(cacheDir, limit));

        using (var sources = new ProjectSources(store, 6000))
        {
            sources.Add(A, pa, fa);
            sources.Add(B, pb, fb);
            WaitFor(sources, s => s.Sources.All(x => x.Stage == SourceStage.Ready), "both ready");
            var settled = WaitIdle(sources);
            Assert.True(settled.Export.FullResolutionAllowed);
            Assert.All(settled.Plan!.Sources, p => Assert.Equal(PyramidPlacement.OnDisk, p.Pyramid));
        }
    }

    [Fact]
    public void Changing_the_cache_directory_rebuilds_there_without_restart()
    {
        using var dir = new TempDir();
        var path = TestImages.WriteNoise(dir, "a", 3000, 2000, SourceFormat.Tiff);
        var fp = Fingerprint(path);
        var first = dir.File("cache1");
        var second = dir.File("cache2");
        using var store = CacheStore.Open(Settings(first));
        using var sources = new ProjectSources(store, 3000);
        var exports = new List<bool>();
        sources.Changed += (_, e) => { lock (exports) exports.Add(e.Snapshot.Export.FullResolutionAllowed); };
        sources.Add(A, path, fp);
        WaitStage(sources, A, SourceStage.Ready);
        lock (exports) exports.Clear();

        store.Reconfigure(Settings(second));
        WaitFor(sources, s => s[A]!.Stage == SourceStage.Ready && store.Contains(PyramidCache.KeyFor(fp)), "ready in new directory");
        var settled = WaitIdle(sources);
        Assert.True(settled.Export.FullResolutionAllowed);
        Assert.False(settled[A]!.ProxyInMemory);
        lock (exports) Assert.Contains(false, exports);
        Assert.True(File.Exists(Path.Combine(second, PyramidCache.KeyFor(fp).Stem + ".pwc")));
        Assert.True(File.Exists(Path.Combine(second, CacheKey.Proxy(fp, ProjectSources.ProxyKeyParameters).Stem + ".pwc")));
        Assert.True(File.Exists(Path.Combine(first, PyramidCache.KeyFor(fp).Stem + ".pwc")));
    }

    [Fact]
    public void Unusable_cache_keeps_the_proxy_in_ram_until_a_directory_works()
    {
        using var dir = new TempDir();
        var path = TestImages.WriteNoise(dir, "a", 3000, 2000, SourceFormat.Tiff);
        var fp = Fingerprint(path);
        var notADirectory = dir.File("cache-file");
        File.WriteAllText(notADirectory, "x");
        using var store = CacheStore.Open(Settings(notADirectory));
        Assert.False(store.IsAvailable);
        using var sources = new ProjectSources(store, 3000);
        sources.Add(A, path, fp);
        var settled = WaitFor(sources, s => s[A]!.Stage == SourceStage.ProxyOnly && sources.IsIdle, "proxy only");
        Assert.True(settled[A]!.ProxyInMemory);
        Assert.Equal(ProxyOnlyReason.CacheUnavailable, settled[A]!.ProxyOnlyReason);
        Assert.False(settled.Export.FullResolutionAllowed);
        Assert.True(settled.Export.Reasons.HasFlag(ExportBlockReasons.CacheUnavailable));
        Assert.NotNull(sources.GetProxy(A));

        store.Reconfigure(Settings(dir.File("cache")));
        settled = WaitFor(sources, s => s[A]!.Stage == SourceStage.Ready && !s[A]!.ProxyInMemory && sources.IsIdle, "ready");
        Assert.True(settled.Export.FullResolutionAllowed);
    }

    [Fact]
    public void Unreadable_source_fails_without_stopping_the_others()
    {
        using var dir = new TempDir();
        var good = TestImages.WriteNoise(dir, "a", 3000, 2000, SourceFormat.Tiff);
        var missing = dir.File("missing.tif");
        using var store = CacheStore.Open(Settings(dir.File("cache")));
        using var sources = new ProjectSources(store, 3000);
        sources.Add(A, missing, new SourceFingerprint(1, new string('0', 64)));
        sources.Add(B, good, Fingerprint(good));
        var settled = WaitFor(sources, s => s[B]!.Stage == SourceStage.Ready && s[A]!.Stage == SourceStage.Failed, "settled");
        Assert.Equal(ImportErrorCode.Inaccessible, settled[A]!.Error);
        Assert.Null(sources.GetProxy(A));
    }

    /// <summary>The limit always wins: a limit below the open project's entries removes
    /// pyramids from the end of the source order and puts those sources on the proxy only.</summary>
    [Fact]
    public void Lower_limit_below_the_project_removes_the_last_pyramid_and_puts_its_source_on_proxy_only()
    {
        using var dir = new TempDir();
        var pa = TestImages.WriteNoise(dir, "a", 3000, 2000, SourceFormat.Tiff);
        var pb = TestImages.WriteNoise(dir, "b", 3000, 2000, SourceFormat.Png);
        var (fa, fb) = (Fingerprint(pa), Fingerprint(pb));
        var cacheDir = dir.File("cache");
        var settings = Settings(cacheDir);
        using var store = CacheStore.Open(settings);
        using var sources = new ProjectSources(store, 3000);
        sources.Add(A, pa, fa);
        sources.Add(B, pb, fb);
        WaitFor(sources, s => s.Sources.All(x => x.Stage == SourceStage.Ready), "both ready");
        WaitIdle(sources);
        var keyA = PyramidCache.KeyFor(fa);
        var keyB = PyramidCache.KeyFor(fb);
        var pyramidB = new FileInfo(Path.Combine(cacheDir, keyB.Stem + ".pwc")).Length;
        var limit = store.GetStatus().UsedBytes - pyramidB / 2;
        var lease = sources.AcquirePyramid(B);
        Assert.NotNull(lease);

        store.Reconfigure(settings.WithLimit(limit));
        var lowered = sources.Current;
        Assert.Equal(SourceStage.Ready, lowered[A]!.Stage);
        Assert.Equal(SourceStage.ProxyOnly, lowered[B]!.Stage);
        Assert.Equal(ProxyOnlyReason.CacheLimit, lowered[B]!.ProxyOnlyReason);
        Assert.True(lowered[B]!.MissingBytes > 0);
        Assert.False(lowered.Export.FullResolutionAllowed);
        Assert.True(lowered.Export.Reasons.HasFlag(ExportBlockReasons.CacheLimit));
        Assert.Equal([B], lowered.Export.AffectedSources);
        Assert.Null(sources.AcquirePyramid(B));
        Assert.Equal(3000, lease!.Reader.Info.WidthPx);
        lease.Dispose();

        var settled = WaitIdle(sources);
        Assert.Equal(SourceStage.ProxyOnly, settled[B]!.Stage);
        Assert.Equal(SourceStage.Ready, settled[A]!.Stage);
        Assert.False(store.Contains(keyB));
        Assert.True(store.Contains(keyA));
        Assert.True(store.GetStatus().UsedBytes <= limit, $"used {store.GetStatus().UsedBytes} B over limit {limit} B");
        Assert.NotNull(sources.GetProxy(B));
        Assert.False(settled[B]!.ProxyInMemory);

        store.Reconfigure(settings);
        settled = WaitFor(sources, s => s[B]!.Stage == SourceStage.Ready && sources.IsIdle, "pyramid rebuilt");
        Assert.True(settled.Export.FullResolutionAllowed);
    }
}
