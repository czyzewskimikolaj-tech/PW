using PhotoWeaving.Core.Model;
using PhotoWeaving.Imaging.Cache;
using PhotoWeaving.Imaging.Import;

namespace PhotoWeaving.Imaging.Sources;

/// <summary>Where a project source stands. Editing works from <see cref="Proxy"/> on.</summary>
public enum SourceStage
{
    /// <summary>The proxy is being read from the cache or imported.</summary>
    Loading,
    /// <summary>The proxy is available; the pyramid is queued or being opened.</summary>
    Proxy,
    /// <summary>The pyramid is being built; see <see cref="SourceStatus.BuildProgress"/>.</summary>
    Building,
    /// <summary>The pyramid is in the cache and open for reading.</summary>
    Ready,
    /// <summary>The source works on the proxy only; see <see cref="SourceStatus.ProxyOnlyReason"/>.</summary>
    ProxyOnly,
    /// <summary>No proxy: the source cannot be read; see <see cref="SourceStatus.Error"/>.</summary>
    Failed,
}

/// <summary>Why a source works on the proxy only. Flags: the limit and the disk can both be short.</summary>
[Flags]
public enum ProxyOnlyReason
{
    None = 0,
    /// <summary>The pyramid does not fit under the cache limit (<see cref="SourceStatus.MissingBytes"/>).</summary>
    CacheLimit = 1,
    /// <summary>The pyramid does not fit on the cache disk above the free-space minimum.</summary>
    DiskSpace = 2,
    /// <summary>The cache directory cannot be used.</summary>
    CacheUnavailable = 4,
    /// <summary>The source file could not be read for the pyramid (<see cref="SourceStatus.Error"/>).</summary>
    SourceUnreadable = 8,
    /// <summary>The pyramid was found damaged repeatedly in this session; it is not rebuilt again.</summary>
    DamagedRepeatedly = 16,
}

/// <summary>State of one source for the UI.</summary>
/// <param name="BuildProgress">Fraction 0–1 of the pyramid build while <see cref="Stage"/> is <see cref="SourceStage.Building"/>.</param>
/// <param name="ProxyInMemory">The proxy is held in RAM only: the cache cannot store it.</param>
/// <param name="MissingBytes">For <see cref="ProxyOnlyReason.CacheLimit"/> / <see cref="ProxyOnlyReason.DiskSpace"/>: bytes the source lacked at its turn in the budget plan.</param>
/// <param name="Info">Source metadata once inspected.</param>
public sealed record SourceStatus(
    SourceId Id,
    SourceStage Stage,
    double BuildProgress,
    bool ProxyInMemory,
    ProxyOnlyReason ProxyOnlyReason,
    long MissingBytes,
    ImportErrorCode? Error,
    SourceInfo? Info);

/// <summary>Consistent view of every project source plus the cache plan and export availability it was derived from.</summary>
/// <param name="Version">Increases with every change; a handler receiving an older version than it has seen can drop it.</param>
public sealed record SourcesSnapshot(long Version, IReadOnlyList<SourceStatus> Sources, CacheBudgetPlan? Plan,
    ExportAvailability Export)
{
    public SourceStatus? this[SourceId id] => Sources.FirstOrDefault(s => s.Id == id);
}

public sealed class SourcesChangedEventArgs(SourcesSnapshot snapshot) : EventArgs
{
    public SourcesSnapshot Snapshot { get; } = snapshot;
}
