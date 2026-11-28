namespace PhotoWeaving.Imaging.Cache;

/// <summary>Why the cache directory cannot be used. The store then keeps working without a disk cache.</summary>
public enum CacheUnavailableReason
{
    None,
    /// <summary>Empty, relative or malformed path, or a missing drive.</summary>
    InvalidPath,
    AccessDenied,
    /// <summary>A file exists where the directory should be.</summary>
    NotADirectory,
    /// <summary>Another running instance holds the directory.</summary>
    InUseByAnotherInstance,
    IoError,
    Closed,
}

/// <summary>Store availability and usage for the status bar.</summary>
/// <param name="Directory">Full path of the configured directory (as given when it is invalid).</param>
/// <param name="UsedBytes">Committed entries plus space reserved by writes in progress.</param>
/// <param name="FreeDiskBytes">Free space on the cache volume; null when unknown or unavailable.</param>
public sealed record CacheStatus(
    bool IsAvailable,
    CacheUnavailableReason UnavailableReason,
    string Directory,
    long LimitBytes,
    long MinFreeDiskBytes,
    long UsedBytes,
    long CommittedBytes,
    long PinnedBytes,
    int EntryCount,
    long? FreeDiskBytes);

/// <summary>Why a write was refused or stopped.</summary>
public enum CacheRefusalReason
{
    /// <summary>The entry would push the cache over its size limit; see <see cref="CacheRefusal.MissingLimitBytes"/>.</summary>
    CacheLimit,
    /// <summary>The write would leave less than the minimum free space on the disk; see <see cref="CacheRefusal.MissingDiskBytes"/>.</summary>
    DiskSpace,
    /// <summary>Both the limit and the disk are short.</summary>
    CacheLimitAndDiskSpace,
    CacheUnavailable,
    AlreadyExists,
    WriteInProgress,
    IoError,
    /// <summary>Directory changed or store closed while writing; the entry was discarded.</summary>
    StoreChanged,
}

/// <param name="MissingLimitBytes">How much the limit would have to grow (0 when the limit is not the problem).</param>
/// <param name="MissingDiskBytes">How much free disk space is missing (0 when the disk is not the problem).</param>
public sealed record CacheRefusal(CacheRefusalReason Reason, long MissingLimitBytes = 0, long MissingDiskBytes = 0)
{
    public long MissingBytes => Math.Max(MissingLimitBytes, MissingDiskBytes);
}

/// <summary>Result of <see cref="CacheStore.BeginWrite"/>: a writer or the reason there is none.</summary>
public sealed record CacheWriteStart(CacheEntryWriter? Writer, CacheRefusal? Refusal)
{
    public bool Started => Writer is not null;
}

/// <summary>Result of <see cref="CacheEntryWriter.Commit"/>.</summary>
public sealed record CacheCommitResult(bool Committed, long FileBytes, CacheRefusal? Refusal);

public enum CacheLookupStatus
{
    Hit,
    Missing,
    /// <summary>The entry was damaged or incomplete; it has been removed. Treat as missing and rebuild.</summary>
    Corrupt,
    CacheUnavailable,
}

/// <summary>Result of <see cref="CacheStore.TryOpen"/>. Anything but <see cref="CacheLookupStatus.Hit"/> means "build it".</summary>
public sealed record CacheOpenResult(CacheLookupStatus Status, CacheEntryReader? Reader)
{
    public bool IsHit => Reader is not null;
}

public enum CacheChangeKind
{
    Committed,
    Removed,
    Evicted,
    Cleared,
    Corrupt,
    /// <summary>Directory or limit changed, or the store was closed.</summary>
    Reconfigured,
}

public sealed class CacheChangedEventArgs(CacheChangeKind kind, IReadOnlyList<CacheKey> keys) : EventArgs
{
    public CacheChangeKind Kind { get; } = kind;
    public IReadOnlyList<CacheKey> Keys { get; } = keys;
}

/// <summary>Thrown by <see cref="CacheEntryWriter.AsStream"/> when the store refuses or a write fails.</summary>
public sealed class CacheWriteException(CacheRefusal refusal, Exception? inner = null)
    : IOException($"Cache write stopped: {refusal.Reason}.", inner)
{
    public CacheRefusal Refusal { get; } = refusal;
}

/// <summary>Thrown by <see cref="CacheEntryReader.OpenStream"/> when a block fails its checksum; the entry is removed.</summary>
public sealed class CacheEntryCorruptException(CacheKey key)
    : IOException($"Cache entry is damaged and was removed: {key.Kind}.")
{
    public CacheKey Key { get; } = key;
}
