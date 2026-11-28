using PhotoWeaving.Core.Model;

namespace PhotoWeaving.Imaging.Cache;

/// <summary>Cache entries one project source needs, with payload size estimates from the importer and pyramid builder.</summary>
public sealed record SourceCacheNeed(
    SourceId Source,
    CacheKey ProxyKey,
    long ProxyPayloadBytes,
    CacheKey PyramidKey,
    long PyramidPayloadBytes)
{
    public SourceCacheNeed Validate()
    {
        ArgumentNullException.ThrowIfNull(ProxyKey);
        ArgumentNullException.ThrowIfNull(PyramidKey);
        ArgumentOutOfRangeException.ThrowIfNegative(ProxyPayloadBytes);
        ArgumentOutOfRangeException.ThrowIfNegative(PyramidPayloadBytes);
        return this;
    }
}

public enum ProxyPlacement
{
    /// <summary>In the cache already.</summary>
    OnDisk,
    /// <summary>Fits; write it to the cache.</summary>
    ToWrite,
    /// <summary>Cannot be stored (cache unavailable or no room): keep the proxy in RAM.</summary>
    InMemory,
}

public enum PyramidPlacement
{
    OnDisk,
    /// <summary>A write of this pyramid is in progress.</summary>
    Building,
    /// <summary>Fits; build it in the background.</summary>
    ToBuild,
    /// <summary>Does not fit: the source works on the proxy only.</summary>
    ProxyOnly,
}

/// <summary>Why an entry did not fit. Flags: the limit and the disk can both be short.</summary>
[Flags]
public enum CacheShortfall
{
    None = 0,
    CacheLimit = 1,
    DiskSpace = 2,
    CacheUnavailable = 4,
}

/// <param name="MissingBytes">For a source that did not fit: bytes its proxy and pyramid lacked at its turn.</param>
public sealed record SourceCachePlan(SourceId Source, ProxyPlacement Proxy, PyramidPlacement Pyramid, CacheShortfall Shortfall,
    long MissingBytes)
{
    /// <summary>
    /// The pyramid is in the cache, but the project's own entries exceed the limit: the owner of the project closes its
    /// reader and removes it (<see cref="Pyramid"/> is <see cref="PyramidPlacement.ProxyOnly"/>).
    /// </summary>
    public bool EvictPyramid { get; init; }

    public bool IsProxyOnly => Pyramid == PyramidPlacement.ProxyOnly;
    public bool IsProxyInMemory => Proxy == ProxyPlacement.InMemory;
}

/// <summary>
/// Budget decision for a project (the cache limit takes precedence): which sources get a pyramid,
/// which work on the proxy only and why. The limit always wins; nothing here enlarges it.
/// </summary>
/// <param name="MissingLimitBytes">How much larger the limit must be for every proxy and pyramid to fit.</param>
/// <param name="MissingDiskBytes">How much more free disk space is needed for every proxy and pyramid (beyond the minimum kept free).</param>
public sealed record CacheBudgetPlan(
    IReadOnlyList<SourceCachePlan> Sources,
    bool CacheAvailable,
    CacheUnavailableReason UnavailableReason,
    long LimitBytes,
    long MissingLimitBytes,
    long MissingDiskBytes)
{
    /// <summary>Limit at which the whole project fits (the "larger limit" choice).</summary>
    public long SuggestedLimitBytes => LimitBytes + MissingLimitBytes;
    public bool AnyProxyOnly => Sources.Any(s => s.IsProxyOnly);
    public IReadOnlyList<SourceId> ProxyOnlySources => Sources.Where(s => s.IsProxyOnly).Select(s => s.Source).ToList();
    public IReadOnlyList<SourceId> ProxyInMemorySources => Sources.Where(s => s.IsProxyInMemory).Select(s => s.Source).ToList();
    public CacheShortfall Shortfall => Sources.Aggregate(CacheShortfall.None, (a, s) => a | s.Shortfall);
}

/// <summary>
/// Greedy placement: all proxies first (editing needs them), then pyramids, both in project source order. Entries in the
/// cache keep their place, except when the project's own entries exceed the limit (it was lowered): then pyramids in the
/// cache are dropped from the end of the source order until the rest fits. Proxies in the cache always stay.
/// </summary>
internal static class CacheBudgetPlanner
{
    /// <param name="LimitCapacity">New file bytes that fit under the limit after evicting every evictable non-project
    /// entry; negative when the entries that cannot be evicted (the project's among them) exceed the limit.</param>
    /// <param name="DiskCapacity">New file bytes that fit on the disk above the free-space minimum, likewise.</param>
    /// <param name="PresentFileBytes">File size of each project entry in the cache, by stem.</param>
    internal sealed record Inputs(
        bool Available,
        CacheUnavailableReason UnavailableReason,
        long LimitBytes,
        long LimitCapacity,
        long DiskCapacity,
        long? FreeDiskBytes,
        IReadOnlyDictionary<string, long> PresentFileBytes,
        IReadOnlySet<string> WritingStems);

    public static CacheBudgetPlan Plan(Inputs inputs, IReadOnlyList<SourceCacheNeed> needs)
    {
        foreach (var n in needs) n.Validate();
        if (!inputs.Available)
        {
            var none = needs.Select(n => new SourceCachePlan(n.Source, ProxyPlacement.InMemory, PyramidPlacement.ProxyOnly,
                CacheShortfall.CacheUnavailable, 0)).ToList();
            return new CacheBudgetPlan(none, false, inputs.UnavailableReason, inputs.LimitBytes, 0, 0);
        }

        var present = inputs.PresentFileBytes;
        // Missing bytes at its turn of each pyramid in the cache that is dropped to bring the project under the limit.
        var evicted = new Dictionary<string, long>(StringComparer.Ordinal);
        long freed = 0;
        for (var i = needs.Count - 1; i >= 0 && inputs.LimitCapacity + freed < 0; i--)
        {
            var stem = needs[i].PyramidKey.Stem;
            if (evicted.ContainsKey(stem) || !present.TryGetValue(stem, out var bytes)) continue;
            evicted[stem] = Math.Min(bytes, -(inputs.LimitCapacity + freed));
            freed += bytes;
        }

        var remLimit = inputs.LimitCapacity + freed;
        var remDisk = inputs.DiskCapacity + freed;
        long total = 0;
        var placed = new Dictionary<string, (bool Fits, CacheShortfall Shortfall, long Missing)>(StringComparer.Ordinal);

        (bool Fits, CacheShortfall Shortfall, long Missing) Place(CacheKey key, long payload)
        {
            if (placed.TryGetValue(key.Stem, out var done)) return done;
            var bytes = CacheEntryFormat.FileLength(payload, key);
            total += bytes;
            var shortfall = (bytes > remLimit ? CacheShortfall.CacheLimit : 0) | (bytes > remDisk ? CacheShortfall.DiskSpace : 0);
            (bool, CacheShortfall, long) result;
            if (shortfall == CacheShortfall.None)
            {
                remLimit -= bytes;
                remDisk -= bytes;
                result = (true, CacheShortfall.None, 0);
            }
            else
            {
                result = (false, shortfall, Math.Max(0, Math.Max(bytes - remLimit, bytes - remDisk)));
            }
            placed[key.Stem] = result;
            return result;
        }

        var proxies = new (ProxyPlacement Placement, CacheShortfall Shortfall, long Missing)[needs.Count];
        for (var i = 0; i < needs.Count; i++)
        {
            var n = needs[i];
            if (present.ContainsKey(n.ProxyKey.Stem))
            {
                proxies[i] = (ProxyPlacement.OnDisk, CacheShortfall.None, 0);
                continue;
            }
            var (fits, shortfall, missing) = Place(n.ProxyKey, n.ProxyPayloadBytes);
            proxies[i] = (fits ? ProxyPlacement.ToWrite : ProxyPlacement.InMemory, shortfall, missing);
        }

        var sources = new List<SourceCachePlan>(needs.Count);
        for (var i = 0; i < needs.Count; i++)
        {
            var n = needs[i];
            var proxy = proxies[i];
            if (evicted.TryGetValue(n.PyramidKey.Stem, out var lacked))
            {
                sources.Add(new SourceCachePlan(n.Source, proxy.Placement, PyramidPlacement.ProxyOnly,
                    proxy.Shortfall | CacheShortfall.CacheLimit, proxy.Missing + lacked) { EvictPyramid = true });
                continue;
            }
            if (present.ContainsKey(n.PyramidKey.Stem))
            {
                sources.Add(new SourceCachePlan(n.Source, proxy.Placement, PyramidPlacement.OnDisk, proxy.Shortfall, proxy.Missing));
                continue;
            }
            var (fits, shortfall, missing) = Place(n.PyramidKey, n.PyramidPayloadBytes);
            var pyramid = !fits ? PyramidPlacement.ProxyOnly
                : inputs.WritingStems.Contains(n.PyramidKey.Stem) ? PyramidPlacement.Building : PyramidPlacement.ToBuild;
            sources.Add(new SourceCachePlan(n.Source, proxy.Placement, pyramid, proxy.Shortfall | shortfall,
                proxy.Missing + missing));
        }

        var missingLimit = Math.Max(0, total - inputs.LimitCapacity);
        var missingDisk = inputs.FreeDiskBytes is null ? 0 : Math.Max(0, total - inputs.DiskCapacity);
        return new CacheBudgetPlan(sources, true, CacheUnavailableReason.None, inputs.LimitBytes, missingLimit, missingDisk);
    }
}

/// <summary>Size estimates for planning before an entry exists (uncompressed upper bounds).</summary>
public static class CacheEstimates
{
    public static long ImageBytes(int widthPx, int heightPx, int channels, int bytesPerChannel)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(widthPx);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(heightPx);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(channels);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(bytesPerChannel);
        return (long)widthPx * heightPx * channels * bytesPerChannel;
    }

    /// <summary>All levels of a 2× pyramid down to 1 px, level 0 at full size (about 4/3 of the image).</summary>
    public static long PyramidBytes(int widthPx, int heightPx, int channels, int bytesPerChannel)
    {
        long total = 0;
        long w = widthPx, h = heightPx;
        while (true)
        {
            total += ImageBytes((int)w, (int)h, channels, bytesPerChannel);
            if (w == 1 && h == 1) return total;
            w = (w + 1) / 2;
            h = (h + 1) / 2;
        }
    }
}
