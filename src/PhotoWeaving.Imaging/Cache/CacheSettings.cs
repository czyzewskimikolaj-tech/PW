namespace PhotoWeaving.Imaging.Cache;

/// <summary>
/// User-configurable cache location and size. Sizes are binary: "4 GB" is 4 GiB, matching how
/// Windows Explorer reports folder sizes. The directory is validated when the store is opened (a bad path is a state).
/// </summary>
public sealed record CacheSettings
{
    public const long GiB = 1L << 30;
    public const long DefaultLimitBytes = 4 * GiB;
    public const long DefaultMinFreeDiskBytes = 2 * GiB;

    public string Directory { get; }
    public long LimitBytes { get; }
    /// <summary>Free space the cache always leaves on the disk after a write.</summary>
    public long MinFreeDiskBytes { get; }

    public CacheSettings(string directory, long limitBytes = DefaultLimitBytes, long minFreeDiskBytes = DefaultMinFreeDiskBytes)
    {
        ArgumentNullException.ThrowIfNull(directory);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limitBytes);
        ArgumentOutOfRangeException.ThrowIfNegative(minFreeDiskBytes);
        Directory = directory;
        LimitBytes = limitBytes;
        MinFreeDiskBytes = minFreeDiskBytes;
    }

    public CacheSettings WithDirectory(string directory) => new(directory, LimitBytes, MinFreeDiskBytes);
    public CacheSettings WithLimit(long limitBytes) => new(Directory, limitBytes, MinFreeDiskBytes);
}
