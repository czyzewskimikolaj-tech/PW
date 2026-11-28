using PhotoWeaving.Core.Model;
using PhotoWeaving.Imaging.Cache;
using static PhotoWeaving.Imaging.Tests.Cache.CacheTestData;

namespace PhotoWeaving.Imaging.Tests.Cache;

/// <summary>Proxy-only state, proxy in RAM and full-export availability.</summary>
public class CacheBudgetTests
{
    private const long GiB = CacheSettings.GiB;
    private static readonly long ProxyPayload = CacheEstimates.ImageBytes(2560, 1707, 4, 2);
    private static readonly long PyramidPayload = CacheEstimates.PyramidBytes(15000, 10000, 4, 1);

    private static SourceCacheNeed Need(int i, long proxy, long pyramid) =>
        new(new SourceId(i), Key(i, CacheKinds.Proxy), proxy, Key(i, CacheKinds.Pyramid), pyramid);

    private static List<SourceCacheNeed> FourLargeSources() =>
        Enumerable.Range(1, 4).Select(i => Need(i, ProxyPayload, PyramidPayload)).ToList();

    private static long ProxyFile(int i) => FileBytes(Key(i, CacheKinds.Proxy), ProxyPayload);
    private static long PyramidFile(int i) => FileBytes(Key(i, CacheKinds.Pyramid), PyramidPayload);
    private static long AllFiles => Enumerable.Range(1, 4).Sum(i => ProxyFile(i) + PyramidFile(i));

    [Fact]
    public void Estimates_match_spec_sizes()
    {
        // 4 sources of 150 Mpx with pyramids are about 2.4 GB at 8 bit.
        var four = 4 * CacheEstimates.PyramidBytes(15000, 10000, 3, 1);
        Assert.InRange(four, 2.39e9, 2.41e9);
    }

    [Fact]
    public void Limit_of_1_GB_puts_the_sources_that_do_not_fit_on_proxy_only_and_a_larger_limit_unlocks_them()
    {
        using var dir = new TempDir();
        var fs = new SimulatedFileSystem { FreeSpace = _ => 1L << 40 };
        using var store = CacheStore.Open(new CacheSettings(dir.Path, 1 * GiB), fs);
        using var state = new ProjectCacheState(store, FourLargeSources(), canvasLongSidePx: 20000);

        var plan = state.Plan;
        Assert.All(plan.Sources, s => Assert.Equal(ProxyPlacement.ToWrite, s.Proxy));
        Assert.Equal(PyramidPlacement.ToBuild, plan.Sources[0].Pyramid);
        Assert.Equal([new SourceId(2), new SourceId(3), new SourceId(4)], plan.ProxyOnlySources);
        Assert.All(plan.Sources.Skip(1), s => Assert.Equal(CacheShortfall.CacheLimit, s.Shortfall));
        Assert.Equal(AllFiles - GiB, plan.MissingLimitBytes);
        Assert.Equal(0, plan.MissingDiskBytes);
        Assert.Equal(AllFiles, plan.SuggestedLimitBytes);

        var export = state.Export;
        Assert.False(export.FullResolutionAllowed);
        Assert.Equal(ExportBlockReasons.CacheLimit | ExportBlockReasons.PyramidsPending, export.Reasons);
        Assert.Equal(AllFiles - GiB, export.MissingLimitBytes);
        Assert.Equal(4, export.AffectedSources.Count);
        Assert.Equal(2560, export.MaxProxyOnlyLongSidePx);

        var changes = 0;
        state.Changed += (_, _) => changes++;
        store.Reconfigure(store.Settings.WithLimit(4 * GiB));
        Assert.True(changes > 0);
        Assert.False(state.Plan.AnyProxyOnly);
        Assert.Equal(CacheShortfall.None, state.Plan.Shortfall);
        Assert.Equal(ExportBlockReasons.PyramidsPending, state.Export.Reasons);
        Assert.Equal(0, state.Export.MissingLimitBytes);
    }

    [Fact]
    public void Full_disk_keeps_proxies_in_memory_and_another_directory_unlocks_without_a_new_store()
    {
        using var dir = new TempDir();
        var full = dir.Sub("full");
        var roomy = dir.Sub("roomy");
        var fs = new SimulatedFileSystem
        {
            FreeSpace = d => d == full ? CacheSettings.DefaultMinFreeDiskBytes + 50_000_000 : 100 * GiB,
        };
        using var store = CacheStore.Open(new CacheSettings(full), fs);
        using var state = new ProjectCacheState(store, FourLargeSources(), canvasLongSidePx: 12000);

        var plan = state.Plan;
        Assert.Equal(ProxyPlacement.ToWrite, plan.Sources[0].Proxy);
        Assert.Equal([new SourceId(2), new SourceId(3), new SourceId(4)], plan.ProxyInMemorySources);
        Assert.Equal(4, plan.ProxyOnlySources.Count);
        Assert.All(plan.Sources, s => Assert.Equal(CacheShortfall.DiskSpace, s.Shortfall));
        Assert.Equal(0, plan.MissingLimitBytes);
        Assert.Equal(AllFiles - 50_000_000, plan.MissingDiskBytes);
        Assert.False(state.Export.FullResolutionAllowed);
        Assert.Equal(ExportBlockReasons.DiskSpace, state.Export.Reasons);
        Assert.Equal(AllFiles - 50_000_000, state.Export.MissingDiskBytes);

        store.Reconfigure(store.Settings.WithDirectory(roomy));

        Assert.Equal(CacheShortfall.None, state.Plan.Shortfall);
        Assert.Empty(state.Plan.ProxyInMemorySources);
        Assert.Equal(ExportBlockReasons.PyramidsPending, state.Export.Reasons);
    }

    [Fact]
    public void Disk_below_the_free_minimum_keeps_every_proxy_in_memory()
    {
        using var dir = new TempDir();
        var fs = new SimulatedFileSystem { FreeSpace = _ => GiB };
        using var store = CacheStore.Open(new CacheSettings(dir.Path), fs);
        var plan = store.Plan(FourLargeSources());
        Assert.Equal(4, plan.ProxyInMemorySources.Count);
        Assert.Equal(AllFiles + GiB, plan.MissingDiskBytes);
    }

    [Fact]
    public void Limit_and_disk_both_short_report_both()
    {
        using var dir = new TempDir();
        var fs = new SimulatedFileSystem { FreeSpace = _ => CacheSettings.DefaultMinFreeDiskBytes + 600_000_000 };
        using var store = CacheStore.Open(new CacheSettings(dir.Path, GiB / 4), fs);
        var plan = store.Plan(FourLargeSources());
        Assert.All(plan.Sources, s => Assert.Equal(CacheShortfall.CacheLimit | CacheShortfall.DiskSpace, s.Shortfall));
        Assert.Equal(AllFiles - GiB / 4, plan.MissingLimitBytes);
        Assert.Equal(AllFiles - 600_000_000, plan.MissingDiskBytes);
        var export = ExportAvailability.From(plan, 8000);
        Assert.True(export.Reasons.HasFlag(ExportBlockReasons.CacheLimit));
        Assert.True(export.Reasons.HasFlag(ExportBlockReasons.DiskSpace));
    }

    public static TheoryData<string> BadDirectories => new() { "", "relative/cache", "\0bad" };

    [Theory]
    [MemberData(nameof(BadDirectories))]
    public void Invalid_path_is_a_state_not_an_exception(string directory)
    {
        using var store = CacheStore.Open(new CacheSettings(directory));
        AssertUnavailable(store, CacheUnavailableReason.InvalidPath);
    }

    [Fact]
    public void File_in_place_of_the_directory_is_reported()
    {
        using var dir = new TempDir();
        var file = dir.Sub("file");
        File.WriteAllText(file, "x");
        using (var store = CacheStore.Open(new CacheSettings(file))) AssertUnavailable(store, CacheUnavailableReason.NotADirectory);
        using (var store = CacheStore.Open(new CacheSettings(Path.Combine(file, "sub"))))
        {
            Assert.False(store.IsAvailable);
            AssertUnavailable(store, store.GetStatus().UnavailableReason);
        }
    }

    [Fact]
    public void Denied_directory_is_reported()
    {
        using var dir = new TempDir();
        var fs = new SimulatedFileSystem();
        fs.DeniedDirectories.Add(dir.Path);
        using var store = CacheStore.Open(new CacheSettings(dir.Sub("cache")), fs);
        AssertUnavailable(store, CacheUnavailableReason.AccessDenied);
    }

    private static void AssertUnavailable(CacheStore store, CacheUnavailableReason reason)
    {
        Assert.False(store.IsAvailable);
        Assert.Equal(reason, store.GetStatus().UnavailableReason);
        Assert.NotEqual(CacheUnavailableReason.None, reason);
        Assert.Equal(CacheRefusalReason.CacheUnavailable, store.BeginWrite(Key(0), 10).Refusal!.Reason);
        Assert.Equal(CacheLookupStatus.CacheUnavailable, store.TryOpen(Key(0)).Status);
        Assert.Equal(0, store.Clear());
        var plan = store.Plan(FourLargeSources());
        Assert.False(plan.CacheAvailable);
        Assert.All(plan.Sources, s =>
        {
            Assert.Equal(ProxyPlacement.InMemory, s.Proxy);
            Assert.Equal(PyramidPlacement.ProxyOnly, s.Pyramid);
            Assert.Equal(CacheShortfall.CacheUnavailable, s.Shortfall);
        });
        var export = ExportAvailability.From(plan, 20000);
        Assert.False(export.FullResolutionAllowed);
        Assert.Equal(ExportBlockReasons.CacheUnavailable, export.Reasons);
    }

    [Fact]
    public void Changing_a_bad_directory_unlocks_full_export_on_the_same_objects()
    {
        using var dir = new TempDir();
        var fs = new SimulatedFileSystem();
        fs.DeniedDirectories.Add(dir.Sub("denied"));
        using var store = CacheStore.Open(new CacheSettings(dir.Sub("denied")), fs);
        var needs = Enumerable.Range(1, 3).Select(i => Need(i, 5000, 20000)).ToList();
        using var state = new ProjectCacheState(store, needs, canvasLongSidePx: 9000);
        Assert.Equal(ExportBlockReasons.CacheUnavailable, state.Export.Reasons);
        Assert.Equal(1000, ExportAvailability.From(state.Plan, 1000).MaxProxyOnlyLongSidePx);

        var changes = 0;
        state.Changed += (_, _) => changes++;
        store.Reconfigure(store.Settings.WithDirectory(dir.Sub("good")));
        Assert.Equal(1, changes);
        Assert.All(state.Plan.Sources, s => Assert.Equal(ProxyPlacement.ToWrite, s.Proxy));
        Assert.Equal(ExportBlockReasons.PyramidsPending, state.Export.Reasons);

        foreach (var n in needs)
        {
            Put(store, n.ProxyKey, Payload(n.Source.Value, 5000));
            Put(store, n.PyramidKey, Payload(-n.Source.Value, 20000));
        }
        Assert.True(state.Export.FullResolutionAllowed);
        Assert.Equal(ExportBlockReasons.None, state.Export.Reasons);
        Assert.Empty(state.Export.AffectedSources);
        Assert.Equal(9000, state.Export.MaxProxyOnlyLongSidePx);
        Assert.All(state.Plan.Sources, s => Assert.Equal(ProxyPlacement.OnDisk, s.Proxy));
        Assert.True(changes >= 7);
    }

    [Fact]
    public void Project_entries_are_pinned_present_ones_need_no_room_and_writes_show_as_building()
    {
        using var dir = new TempDir();
        var needs = new List<SourceCacheNeed> { Need(1, 1000, 30_000), Need(2, 1000, 30_000) };
        var proxy = FileBytes(needs[0].ProxyKey, 1000);
        var pyramid = FileBytes(needs[0].PyramidKey, 30_000);
        using var store = CacheStore.Open(new CacheSettings(dir.Path, 2 * proxy + 2 * pyramid));
        Put(store, needs[0].ProxyKey, Payload(1, 1000));
        Put(store, Key(9), Payload(9, 30_000)); // not part of the project, unpinned: evictable

        using var state = new ProjectCacheState(store, needs, 5000);
        Assert.True(store.IsPinned(needs[0].ProxyKey));
        Assert.True(store.IsPinned(needs[1].PyramidKey));
        Assert.False(store.IsPinned(Key(9)));
        Assert.Equal(ProxyPlacement.OnDisk, state.Plan.Sources[0].Proxy);
        Assert.Equal(ProxyPlacement.ToWrite, state.Plan.Sources[1].Proxy);
        Assert.False(state.Plan.AnyProxyOnly);

        using (var writer = store.BeginWrite(needs[0].PyramidKey, 30_000).Writer!)
        {
            state.Refresh();
            Assert.Equal(PyramidPlacement.Building, state.Plan.Sources[0].Pyramid);
            Assert.Equal(PyramidPlacement.ToBuild, state.Plan.Sources[1].Pyramid);
        }

        using var foreignPin = store.Pin([Key(9)]);
        state.Refresh();
        Assert.Equal(PyramidPlacement.ProxyOnly, state.Plan.Sources[1].Pyramid);
        Assert.Equal(CacheShortfall.CacheLimit, state.Plan.Sources[1].Shortfall);

        state.Dispose();
        Assert.False(store.IsPinned(needs[0].ProxyKey));
    }

    /// <summary>The limit wins over pinned project entries; pyramids go from the end of the source
    /// order, proxies stay (the project cannot open without them).</summary>
    [Fact]
    public void Limit_below_the_pinned_project_puts_the_last_pyramids_on_proxy_only()
    {
        using var dir = new TempDir();
        var needs = Enumerable.Range(1, 3).Select(i => Need(i, 1000, 30_000)).ToList();
        var proxy = FileBytes(needs[0].ProxyKey, 1000);
        var pyramid = FileBytes(needs[0].PyramidKey, 30_000);
        using var store = CacheStore.Open(new CacheSettings(dir.Path, 10 * (proxy + pyramid)));
        foreach (var n in needs)
        {
            Put(store, n.ProxyKey, Payload(n.Source.Value, 1000));
            Put(store, n.PyramidKey, Payload(-n.Source.Value, 30_000));
        }
        using var state = new ProjectCacheState(store, needs, 5000);
        Assert.True(state.Export.FullResolutionAllowed);

        var limit = 3 * proxy + pyramid + pyramid / 2;
        store.Reconfigure(store.Settings.WithLimit(limit));
        var plan = state.Plan;
        Assert.Equal(PyramidPlacement.OnDisk, plan.Sources[0].Pyramid);
        Assert.Equal([new SourceId(2), new SourceId(3)], plan.ProxyOnlySources);
        Assert.All(plan.Sources.Skip(1), s =>
        {
            Assert.Equal(CacheShortfall.CacheLimit, s.Shortfall);
            Assert.True(s.MissingBytes > 0);
        });
        Assert.All(plan.Sources, s => Assert.Equal(ProxyPlacement.OnDisk, s.Proxy));
        Assert.Equal(3 * proxy + 3 * pyramid, plan.SuggestedLimitBytes);
        Assert.False(state.Export.FullResolutionAllowed);
        Assert.Equal(ExportBlockReasons.CacheLimit, state.Export.Reasons);

        // The owner of the project (ProjectSources) removes the pyramids the plan dropped; the plan then stays put.
        store.Remove(needs[2].PyramidKey);
        store.Remove(needs[1].PyramidKey);
        Assert.True(store.GetStatus().UsedBytes <= limit);
        Assert.Equal([new SourceId(2), new SourceId(3)], state.Plan.ProxyOnlySources);
        Assert.Equal(PyramidPlacement.OnDisk, state.Plan.Sources[0].Pyramid);

        // Proxies alone over the limit: every pyramid goes, the proxies stay and the plan reports the shortfall.
        store.Reconfigure(store.Settings.WithLimit(2 * proxy));
        Assert.Equal(needs.Select(n => n.Source), state.Plan.ProxyOnlySources);
        Assert.All(state.Plan.Sources, s => Assert.Equal(ProxyPlacement.OnDisk, s.Proxy));
        Assert.True(state.Plan.MissingLimitBytes > 0);
    }
}
