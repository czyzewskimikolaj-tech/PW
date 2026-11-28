using PhotoWeaving.Core.Model;
using PhotoWeaving.Imaging.Cache;
using PhotoWeaving.Imaging.Import;

namespace PhotoWeaving.Imaging.Pyramid;

/// <summary>Outcome of <see cref="PyramidCache.Build"/>.</summary>
/// <param name="Refusal">Why the store refused or stopped the write (limit, disk, directory changed); null when committed.</param>
public sealed record PyramidBuildResult(bool Committed, long PayloadBytes, long FileBytes, CacheRefusal? Refusal);

/// <summary>Pyramids as cache entries (kind <see cref="CacheKinds.Pyramid"/>): key, size estimate, build, open.</summary>
public static class PyramidCache
{
    public static CacheKey KeyFor(SourceFingerprint source) => CacheKey.Pyramid(source, PyramidFormat.KeyParameters);

    /// <summary>
    /// Payload size for the budget plan (<see cref="SourceCacheNeed.PyramidPayloadBytes"/>): exact size with every
    /// tile stored raw. A real pyramid is never larger, so a build never outgrows its reservation.
    /// </summary>
    public static long EstimatePayloadBytes(SourceInfo source)
    {
        ArgumentNullException.ThrowIfNull(source);
        return PyramidFormat.MaxPayloadBytes(PyramidInfo.From(source));
    }

    /// <summary>Levels a pyramid of this source will have (display orientation).</summary>
    public static IReadOnlyList<PyramidLevel> LevelsFor(SourceInfo source) => PyramidInfo.From(source).Levels;

    /// <summary>
    /// Builds the pyramid of <paramref name="path"/> and commits it under <paramref name="key"/>, streaming into the
    /// store with the estimate reserved up front. A refusal (limit, disk, store changed) leaves no entry.
    /// </summary>
    /// <param name="progress">Fraction 0–1 of the source decoded.</param>
    /// <exception cref="ImportException">The source cannot be read or changed since <paramref name="source"/> was inspected.</exception>
    /// <exception cref="OperationCanceledException">Cancelled; the partial entry is discarded.</exception>
    public static PyramidBuildResult Build(CacheStore store, CacheKey key, string path, SourceInfo source,
        IProgress<double>? progress = null, CancellationToken cancel = default)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(source);
        var start = store.BeginWrite(key, EstimatePayloadBytes(source));
        if (!start.Started) return new PyramidBuildResult(false, 0, 0, start.Refusal);
        using var writer = start.Writer!;
        long payload;
        try
        {
            payload = PyramidBuilder.Build(path, source, writer.AsStream(), progress, cancel);
        }
        catch (CacheWriteException e)
        {
            return new PyramidBuildResult(false, 0, 0, e.Refusal);
        }
        var commit = writer.Commit();
        return commit.Committed
            ? new PyramidBuildResult(true, payload, commit.FileBytes, null)
            : new PyramidBuildResult(false, 0, 0, commit.Refusal);
    }

    /// <summary>
    /// Opens a committed pyramid. An entry that is not a valid pyramid is removed from the store and reported as
    /// <see cref="CacheLookupStatus.Corrupt"/>, like a damaged one.
    /// </summary>
    public static (CacheLookupStatus Status, PyramidReader? Reader) TryOpen(CacheStore store, CacheKey key)
    {
        ArgumentNullException.ThrowIfNull(store);
        var open = store.TryOpen(key);
        if (!open.IsHit) return (open.Status, null);
        try
        {
            return (CacheLookupStatus.Hit, PyramidReader.Open(open.Reader!));
        }
        catch (PyramidCorruptException)
        {
            store.Remove(key);
            return (CacheLookupStatus.Corrupt, null);
        }
    }
}
