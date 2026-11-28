using PhotoWeaving.Core.Model;

namespace PhotoWeaving.Imaging.Cache;

/// <summary>Why full-resolution export is disabled. Flags; texts are built by the UI.</summary>
[Flags]
public enum ExportBlockReasons
{
    None = 0,
    /// <summary>Some pyramids do not fit under the cache limit.</summary>
    CacheLimit = 1,
    /// <summary>Some pyramids do not fit on the cache disk above the free-space minimum.</summary>
    DiskSpace = 2,
    /// <summary>The cache directory cannot be used.</summary>
    CacheUnavailable = 4,
    /// <summary>Pyramids fit but are not built yet.</summary>
    PyramidsPending = 8,
}

/// <summary>
/// Whether full-resolution export is possible. In proxy-only mode export up to
/// <see cref="MaxProxyOnlyLongSidePx"/> works and larger is disabled: full resolution reads each source through its
/// pyramid, because decoding originals whole would break the 1.5 GB RAM limit.
/// </summary>
/// <param name="AffectedSources">Sources without a ready pyramid.</param>
/// <param name="MissingLimitBytes">Limit increase that lets every pyramid fit (0 when the limit is not the problem).</param>
/// <param name="MissingDiskBytes">Free disk space missing for every pyramid to fit.</param>
/// <param name="MaxProxyOnlyLongSidePx">Longest export side allowed while full resolution is blocked; the canvas long side when allowed.</param>
public sealed record ExportAvailability(
    bool FullResolutionAllowed,
    ExportBlockReasons Reasons,
    long MissingLimitBytes,
    long MissingDiskBytes,
    IReadOnlyList<SourceId> AffectedSources,
    int MaxProxyOnlyLongSidePx)
{
    public const int DefaultProxyLongSidePx = 2560;

    public static ExportAvailability From(CacheBudgetPlan plan, int canvasLongSidePx, int proxyLongSidePx = DefaultProxyLongSidePx)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(canvasLongSidePx);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(proxyLongSidePx);
        var affected = plan.Sources.Where(s => s.Pyramid != PyramidPlacement.OnDisk).ToList();
        if (affected.Count == 0)
            return new ExportAvailability(true, ExportBlockReasons.None, 0, 0, [], canvasLongSidePx);
        var reasons = ExportBlockReasons.None;
        foreach (var s in affected)
        {
            if (s.Shortfall.HasFlag(CacheShortfall.CacheLimit)) reasons |= ExportBlockReasons.CacheLimit;
            if (s.Shortfall.HasFlag(CacheShortfall.DiskSpace)) reasons |= ExportBlockReasons.DiskSpace;
            if (s.Shortfall.HasFlag(CacheShortfall.CacheUnavailable)) reasons |= ExportBlockReasons.CacheUnavailable;
            if (s.Pyramid is PyramidPlacement.ToBuild or PyramidPlacement.Building) reasons |= ExportBlockReasons.PyramidsPending;
        }
        return new ExportAvailability(false, reasons, plan.MissingLimitBytes, plan.MissingDiskBytes,
            affected.Select(s => s.Source).ToList(), Math.Min(canvasLongSidePx, proxyLongSidePx));
    }
}
