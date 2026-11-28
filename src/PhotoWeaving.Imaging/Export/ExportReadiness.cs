using PhotoWeaving.Core.Model;
using PhotoWeaving.Imaging.Cache;
using PhotoWeaving.Imaging.Sources;

namespace PhotoWeaving.Imaging.Export;

/// <summary>
/// What the project's sources allow an export to read: full resolution needs every source's pyramid
/// open (<see cref="SourceStage.Ready"/>); otherwise renders come from the proxies and outputs up to
/// <see cref="MaxLongSidePx"/> work. A source without a proxy (loading, failed or unknown to the service) blocks
/// everything.
/// </summary>
/// <param name="WithoutProxy">Project sources with no proxy.</param>
/// <param name="WithoutPyramid">Project sources whose pyramid is not open for reading (includes <paramref name="WithoutProxy"/>).</param>
/// <param name="MaxLongSidePx">Longest output side allowed; the canvas long side when full resolution is allowed.</param>
/// <param name="Reasons">Why full resolution is unavailable (cache limit, disk, cache directory, pyramids still pending).</param>
/// <param name="MissingLimitBytes">Limit increase that lets every pyramid fit (from the cache plan).</param>
/// <param name="MissingDiskBytes">Free disk space missing for every pyramid (from the cache plan).</param>
public sealed record ExportReadiness(
    IReadOnlyList<SourceId> WithoutProxy,
    IReadOnlyList<SourceId> WithoutPyramid,
    int MaxLongSidePx,
    ExportBlockReasons Reasons,
    long MissingLimitBytes,
    long MissingDiskBytes)
{
    public bool FullResolutionAllowed => WithoutPyramid.Count == 0;

    public static ExportReadiness From(SourcesSnapshot snapshot, IEnumerable<SourceId> projectSources, int canvasLongSidePx)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(projectSources);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(canvasLongSidePx);
        var withoutProxy = new List<SourceId>();
        var withoutPyramid = new List<SourceId>();
        foreach (var id in projectSources)
        {
            var stage = snapshot[id]?.Stage;
            if (stage is null or SourceStage.Loading or SourceStage.Failed) withoutProxy.Add(id);
            if (stage != SourceStage.Ready) withoutPyramid.Add(id);
        }

        var export = snapshot.Export;
        if (withoutPyramid.Count == 0) return new ExportReadiness([], [], canvasLongSidePx, ExportBlockReasons.None, 0, 0);
        var reasons = export.Reasons;
        if (reasons == ExportBlockReasons.None) reasons = ExportBlockReasons.PyramidsPending;
        return new ExportReadiness(withoutProxy, withoutPyramid, Math.Min(canvasLongSidePx, ExportAvailability.DefaultProxyLongSidePx),
            reasons, export.MissingLimitBytes, export.MissingDiskBytes);
    }
}
