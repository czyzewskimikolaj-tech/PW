using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PhotoWeaving.Imaging.Cache;

/// <summary>
/// Disk cache of proxies and tile pyramids: one file per entry in the configured directory, a size limit,
/// a minimum of free disk space left after every write, LRU eviction by an access order kept by the store (not file
/// access times), pinning of entries used by the open project, atomic publication and damage detection.
/// A bad directory, denied access or a full disk never throw: the store reports them through <see cref="GetStatus"/>,
/// refusals and lookup results, and the caller keeps the proxy in memory or works on the proxy only.
/// Only files named by the store (<c>*.pwc</c>, <c>*.pwtmp</c>, <c>index.pwidx</c>, <c>cache.pwlock</c>) are ever
/// touched, so the directory may be shared with other files. Thread-safe.
/// </summary>
public sealed partial class CacheStore : IDisposable
{
    /// <summary>A growing entry reserves space in steps of this size (or the exact need when the step does not fit).</summary>
    internal const long GrowChunkBytes = 64L << 20;
    internal const string LockFileName = "cache.pwlock";
    internal const string IndexFileName = "index.pwidx";

    [GeneratedRegex("^[0-9a-f]{32}\\.pwc$")]
    private static partial Regex EntryFileName();

    [GeneratedRegex("^[0-9a-z]+\\.[0-9a-f]{8}\\.pwtmp$")]
    private static partial Regex TempFileName();

    private sealed class Entry(CacheKey key, long fileBytes, long accessSeq)
    {
        public CacheKey Key { get; } = key;
        public long FileBytes { get; } = fileBytes;
        public long AccessSeq { get; set; } = accessSeq;
        public int Readers { get; set; }
    }

    private readonly object _gate = new();
    private readonly ICacheFileSystem _fs;
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (CacheKey Key, int Count)> _pins = new(StringComparer.Ordinal);
    private readonly Dictionary<string, CacheEntryWriter> _writers = new(StringComparer.Ordinal);
    private CacheSettings _settings;
    private string _directory;
    private CacheUnavailableReason _unavailable;
    private Stream? _lock;
    private long _committed;
    private long _reserved;
    private long _nextSeq = 1;
    private long _generation;
    private bool _indexDirty;
    private bool _disposed;

    /// <summary>Raised after entries are added or removed and after <see cref="Reconfigure"/>; outside the store lock.</summary>
    public event EventHandler<CacheChangedEventArgs>? Changed;

    private CacheStore(CacheSettings settings, ICacheFileSystem fs)
    {
        _settings = settings;
        _directory = settings.Directory;
        _fs = fs;
    }

    /// <summary>Opens the store: creates the directory, takes the directory lock, removes leftovers of interrupted writes
    /// and damaged entries, loads the access order. Never throws for directory problems; see <see cref="GetStatus"/>.</summary>
    public static CacheStore Open(CacheSettings settings, ICacheFileSystem? fileSystem = null)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var store = new CacheStore(settings, fileSystem ?? PhysicalCacheFileSystem.Instance);
        lock (store._gate) store.Activate();
        return store;
    }

    public CacheSettings Settings
    {
        get { lock (_gate) return _settings; }
    }

    public bool IsAvailable
    {
        get { lock (_gate) return Available; }
    }

    private bool Available => _unavailable == CacheUnavailableReason.None;

    public CacheStatus GetStatus()
    {
        lock (_gate)
        {
            long pinned = 0;
            foreach (var (stem, e) in _entries)
                if (_pins.ContainsKey(stem)) pinned += e.FileBytes;
            return new CacheStatus(Available, _unavailable, _directory, _settings.LimitBytes, _settings.MinFreeDiskBytes,
                _committed + _reserved, _committed, pinned, _entries.Count,
                Available ? _fs.GetAvailableFreeSpace(_directory) : null);
        }
    }

    /// <summary>Applies a new directory or limit without a restart. A lower limit evicts least recently used unpinned
    /// entries at once; when pinned entries alone exceed it, <see cref="Plan"/> marks the project's pyramids to drop
    /// (<see cref="SourceCachePlan.EvictPyramid"/>) and their owner removes them. A new directory releases the old one (its files stay) and opens the new one. Writes in progress
    /// in the old directory are discarded on their next call (<see cref="CacheRefusalReason.StoreChanged"/>).</summary>
    public void Reconfigure(CacheSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        List<CacheKey>? evicted = null;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var sameDirectory = Available && SameDirectory(settings.Directory);
            _settings = settings;
            if (!sameDirectory)
            {
                WriteIndex();
                Deactivate();
                Interlocked.Increment(ref _generation);
                Activate();
            }
            EnforceLimit(ref evicted);
        }
        Raise(CacheChangeKind.Evicted, evicted);
        Raise(CacheChangeKind.Reconfigured, []);
    }

    public bool Contains(CacheKey key)
    {
        ArgumentNullException.ThrowIfNull(key);
        lock (_gate) return Available && _entries.ContainsKey(key.Stem);
    }

    /// <summary>
    /// Starts writing an entry, reserving the file size for <paramref name="estimatedPayloadBytes"/>. Least recently used
    /// unpinned entries are evicted only when the reservation can then be met; otherwise nothing is evicted and the
    /// refusal gives the missing bytes. An existing entry must be removed first (<see cref="Remove"/>).
    /// </summary>
    public CacheWriteStart BeginWrite(CacheKey key, long estimatedPayloadBytes)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentOutOfRangeException.ThrowIfNegative(estimatedPayloadBytes);
        List<CacheKey>? evicted = null;
        CacheWriteStart result;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            result = BeginWriteLocked(key, estimatedPayloadBytes, ref evicted);
        }
        Raise(CacheChangeKind.Evicted, evicted);
        return result;
    }

    /// <summary>
    /// Opens an entry for reading and marks it most recently used. A truncated or damaged entry is removed and reported
    /// as <see cref="CacheLookupStatus.Corrupt"/>; the caller rebuilds it like a missing one.
    /// </summary>
    public CacheOpenResult TryOpen(CacheKey key)
    {
        ArgumentNullException.ThrowIfNull(key);
        Entry entry;
        string path;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!Available) return new CacheOpenResult(CacheLookupStatus.CacheUnavailable, null);
            if (!_entries.TryGetValue(key.Stem, out entry!)) return new CacheOpenResult(CacheLookupStatus.Missing, null);
            entry.Readers++;
            entry.AccessSeq = _nextSeq++;
            _indexDirty = true;
            path = EntryPath(key.Stem);
        }
        Stream? stream = null;
        CacheEntryFormat.Layout? layout = null;
        var missing = false;
        try
        {
            stream = _fs.OpenRead(path);
            layout = CacheEntryFormat.ReadLayout(stream);
        }
        catch (FileNotFoundException)
        {
            missing = true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            layout = null;
        }
        if (layout is not null && layout.Canonical == key.Canonical)
            return new CacheOpenResult(CacheLookupStatus.Hit, new CacheEntryReader(this, entry, key, stream!, layout));
        stream?.Dispose();
        ReleaseReader(entry);
        ReportCorrupt(entry, missing ? CacheChangeKind.Removed : CacheChangeKind.Corrupt);
        return new CacheOpenResult(missing ? CacheLookupStatus.Missing : CacheLookupStatus.Corrupt, null);
    }

    /// <summary>Deletes an entry on request (also a pinned one, e.g. before rebuilding it). Open readers keep working.</summary>
    public bool Remove(CacheKey key)
    {
        ArgumentNullException.ThrowIfNull(key);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!Available || !_entries.TryGetValue(key.Stem, out var entry)) return false;
            if (!TryDelete(_fs, EntryPath(key.Stem))) return false;
            Forget(entry);
            WriteIndex();
        }
        Raise(CacheChangeKind.Removed, [key]);
        return true;
    }

    /// <summary>"Clear cache": deletes every entry that is neither pinned nor being read. Returns the bytes freed.</summary>
    public long Clear()
    {
        var removed = new List<CacheKey>();
        long freed = 0;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!Available) return 0;
            foreach (var entry in _entries.Values.Where(IsEvictable).ToList())
            {
                if (!TryDelete(_fs, EntryPath(entry.Key.Stem))) continue;
                Forget(entry);
                freed += entry.FileBytes;
                removed.Add(entry.Key);
            }
            WriteIndex();
        }
        Raise(CacheChangeKind.Cleared, removed);
        return freed;
    }

    /// <summary>Protects the keys from eviction and <see cref="Clear"/> until the returned pin is disposed. Keys may be
    /// absent (an entry written later is protected too). Pins are counted and survive <see cref="Reconfigure"/>.</summary>
    public CachePin Pin(IEnumerable<CacheKey> keys)
    {
        ArgumentNullException.ThrowIfNull(keys);
        var list = keys.Distinct().ToList();
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            foreach (var key in list)
                _pins[key.Stem] = _pins.TryGetValue(key.Stem, out var p) ? (key, p.Count + 1) : (key, 1);
        }
        return new CachePin(this, list);
    }

    public bool IsPinned(CacheKey key)
    {
        ArgumentNullException.ThrowIfNull(key);
        lock (_gate) return _pins.ContainsKey(key.Stem);
    }

    /// <summary>Decides which project sources get a pyramid and which work on the proxy only.</summary>
    public CacheBudgetPlan Plan(IReadOnlyList<SourceCacheNeed> needs)
    {
        ArgumentNullException.ThrowIfNull(needs);
        var inputs = GetBudgetInputs(needs.SelectMany(n => new[] { n.ProxyKey, n.PyramidKey }));
        return CacheBudgetPlanner.Plan(inputs, needs);
    }

    /// <summary>Writes the access order to disk now (it is also written on every commit, removal and on dispose).</summary>
    public void Flush()
    {
        lock (_gate) WriteIndex();
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            WriteIndex();
            Deactivate();
            Interlocked.Increment(ref _generation);
            _disposed = true;
            _unavailable = CacheUnavailableReason.Closed;
        }
    }

    // ---- writer and reader callbacks ----

    /// <summary>Lock-free check on every write: the writer belongs to an earlier directory or a closed store.</summary>
    internal bool IsStale(CacheEntryWriter writer) => Interlocked.Read(ref _generation) != writer.Generation;

    internal CacheRefusal? TryGrow(CacheEntryWriter writer, long neededFileBytes)
    {
        List<CacheKey>? evicted = null;
        CacheRefusal? refusal;
        lock (_gate)
        {
            if (!IsCurrent(writer)) return new CacheRefusal(CacheRefusalReason.StoreChanged);
            var extra = neededFileBytes - writer.ReservedBytes;
            if (extra <= 0) return null;
            var chunk = Math.Max(extra, GrowChunkBytes);
            refusal = Reserve(chunk, ref evicted);
            if (refusal is not null && chunk > extra)
            {
                chunk = extra;
                refusal = Reserve(chunk, ref evicted);
            }
            if (refusal is null) writer.ReservedBytes += chunk;
        }
        Raise(CacheChangeKind.Evicted, evicted);
        return refusal;
    }

    internal CacheRefusal? CompleteWrite(CacheEntryWriter writer, long fileBytes)
    {
        lock (_gate)
        {
            if (!IsCurrent(writer))
            {
                TryDelete(_fs, writer.TempPath);
                return new CacheRefusal(CacheRefusalReason.StoreChanged);
            }
            var stem = writer.Key.Stem;
            _writers.Remove(stem);
            _reserved -= writer.ReservedBytes;
            try
            {
                _fs.Replace(writer.TempPath, writer.FinalPath);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                TryDelete(_fs, writer.TempPath);
                return new CacheRefusal(CacheRefusalReason.IoError);
            }
            _entries[stem] = new Entry(writer.Key, fileBytes, _nextSeq++);
            _committed += fileBytes;
            _indexDirty = true;
            WriteIndex();
        }
        Raise(CacheChangeKind.Committed, [writer.Key]);
        return null;
    }

    internal void AbandonWrite(CacheEntryWriter writer)
    {
        lock (_gate)
        {
            if (!IsCurrent(writer)) return;
            _writers.Remove(writer.Key.Stem);
            _reserved -= writer.ReservedBytes;
        }
    }

    internal void ReleaseReader(object entry)
    {
        lock (_gate) ((Entry)entry).Readers--;
    }

    internal void ReportCorrupt(object entry) => ReportCorrupt((Entry)entry, CacheChangeKind.Corrupt);

    internal void Unpin(IReadOnlyList<CacheKey> keys)
    {
        lock (_gate)
        {
            foreach (var key in keys)
            {
                if (!_pins.TryGetValue(key.Stem, out var p)) continue;
                if (p.Count <= 1) _pins.Remove(key.Stem);
                else _pins[key.Stem] = (p.Key, p.Count - 1);
            }
        }
    }

    internal static bool TryDelete(ICacheFileSystem fs, string path)
    {
        try
        {
            fs.Delete(path);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Inputs of <see cref="CacheBudgetPlanner"/>, taken under the lock.</summary>
    internal CacheBudgetPlanner.Inputs GetBudgetInputs(IEnumerable<CacheKey> projectKeys)
    {
        var stems = projectKeys.Select(k => k.Stem).ToHashSet(StringComparer.Ordinal);
        lock (_gate)
        {
            if (!Available)
                return new CacheBudgetPlanner.Inputs(false, _unavailable, _settings.LimitBytes, 0, 0, null, new Dictionary<string, long>(), new HashSet<string>());
            long evictable = 0;
            foreach (var (stem, e) in _entries)
                if (!stems.Contains(stem) && IsEvictable(e)) evictable += e.FileBytes;
            long projectReserved = 0, projectWritten = 0, otherUnwritten = 0;
            var writing = new HashSet<string>(StringComparer.Ordinal);
            foreach (var (stem, w) in _writers)
            {
                if (stems.Contains(stem))
                {
                    projectReserved += w.ReservedBytes;
                    projectWritten += w.FileBytesWritten;
                    writing.Add(stem);
                }
                else
                {
                    otherUnwritten += Math.Max(0, w.ReservedBytes - w.FileBytesWritten);
                }
            }
            var limitCapacity = _settings.LimitBytes - (_committed + _reserved - evictable - projectReserved);
            var free = _fs.GetAvailableFreeSpace(_directory);
            var diskCapacity = free is long f
                ? f + evictable + projectWritten - otherUnwritten - _settings.MinFreeDiskBytes
                : long.MaxValue / 4;
            var present = new Dictionary<string, long>(StringComparer.Ordinal);
            foreach (var stem in stems)
                if (_entries.TryGetValue(stem, out var e)) present[stem] = e.FileBytes;
            return new CacheBudgetPlanner.Inputs(true, CacheUnavailableReason.None, _settings.LimitBytes, limitCapacity,
                diskCapacity, free, present, writing);
        }
    }

    // ---- internals (called under _gate) ----

    private CacheWriteStart BeginWriteLocked(CacheKey key, long estimatedPayloadBytes, ref List<CacheKey>? evicted)
    {
        if (!Available) return Refused(CacheRefusalReason.CacheUnavailable);
        var stem = key.Stem;
        if (_entries.ContainsKey(stem)) return Refused(CacheRefusalReason.AlreadyExists);
        if (_writers.ContainsKey(stem)) return Refused(CacheRefusalReason.WriteInProgress);
        var keyBytes = CacheEntryFormat.KeyBytes(key);
        var need = CacheEntryFormat.FileLength(estimatedPayloadBytes, keyBytes.Length);
        var refusal = Reserve(need, ref evicted);
        if (refusal is not null) return new CacheWriteStart(null, refusal);
        var temp = Path.Combine(_directory, $"{stem}.{RandomSuffix()}{CacheEntryFormat.TempExtension}");
        Stream? stream = null;
        uint headerCrc;
        try
        {
            stream = _fs.CreateNew(temp);
            stream.Write(CacheEntryFormat.BuildHeader(keyBytes, out headerCrc));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            stream?.Dispose();
            TryDelete(_fs, temp);
            _reserved -= need;
            return Refused(CacheRefusalReason.IoError);
        }
        var writer = new CacheEntryWriter(this, _fs, key, temp, EntryPath(stem), stream, keyBytes.Length, headerCrc,
            _generation, need);
        _writers[stem] = writer;
        return new CacheWriteStart(writer, null);
    }

    private static CacheWriteStart Refused(CacheRefusalReason reason) => new(null, new CacheRefusal(reason));

    /// <summary>Reserves <paramref name="extra"/> file bytes under the limit and the free-disk minimum, evicting least
    /// recently used unpinned entries only if that is enough. Returns null on success.</summary>
    private CacheRefusal? Reserve(long extra, ref List<CacheKey>? evicted)
    {
        long evictable = 0;
        foreach (var e in _entries.Values)
            if (IsEvictable(e)) evictable += e.FileBytes;
        var limitExcess = _committed + _reserved + extra - _settings.LimitBytes;
        var free = _fs.GetAvailableFreeSpace(_directory);
        var diskExcess = long.MinValue;
        if (free is long f)
        {
            long unwritten = 0;
            foreach (var w in _writers.Values) unwritten += Math.Max(0, w.ReservedBytes - w.FileBytesWritten);
            diskExcess = _settings.MinFreeDiskBytes + unwritten + extra - f;
        }
        var missingLimit = Math.Max(0, limitExcess - evictable);
        var missingDisk = free is null ? 0 : Math.Max(0, diskExcess - evictable);
        if (missingLimit > 0 || missingDisk > 0)
        {
            var reason = missingLimit > 0 && missingDisk > 0 ? CacheRefusalReason.CacheLimitAndDiskSpace
                : missingLimit > 0 ? CacheRefusalReason.CacheLimit : CacheRefusalReason.DiskSpace;
            return new CacheRefusal(reason, missingLimit, missingDisk);
        }
        var toFree = Math.Max(Math.Max(limitExcess, diskExcess), 0);
        if (toFree > 0 && EvictLru(toFree, ref evicted) < toFree) return new CacheRefusal(CacheRefusalReason.IoError);
        _reserved += extra;
        return null;
    }

    private long EvictLru(long bytes, ref List<CacheKey>? evicted)
    {
        long freed = 0;
        foreach (var entry in _entries.Values.Where(IsEvictable).OrderBy(e => e.AccessSeq).ToList())
        {
            if (freed >= bytes) break;
            if (!TryDelete(_fs, EntryPath(entry.Key.Stem))) continue;
            Forget(entry);
            freed += entry.FileBytes;
            (evicted ??= []).Add(entry.Key);
        }
        if (freed > 0) WriteIndex();
        return freed;
    }

    private void EnforceLimit(ref List<CacheKey>? evicted)
    {
        if (!Available) return;
        var excess = _committed + _reserved - _settings.LimitBytes;
        if (excess > 0) EvictLru(excess, ref evicted);
    }

    private bool IsEvictable(Entry e) => e.Readers == 0 && !_pins.ContainsKey(e.Key.Stem);

    private bool IsCurrent(CacheEntryWriter writer) =>
        !_disposed && writer.Generation == _generation
        && _writers.TryGetValue(writer.Key.Stem, out var w) && ReferenceEquals(w, writer);

    private void Forget(Entry entry)
    {
        _entries.Remove(entry.Key.Stem);
        _committed -= entry.FileBytes;
        _indexDirty = true;
    }

    private void ReportCorrupt(Entry entry, CacheChangeKind kind)
    {
        lock (_gate)
        {
            if (!_entries.TryGetValue(entry.Key.Stem, out var current) || !ReferenceEquals(current, entry)) return;
            TryDelete(_fs, EntryPath(entry.Key.Stem));
            Forget(entry);
            WriteIndex();
        }
        Raise(kind, [entry.Key]);
    }

    private string EntryPath(string stem) => Path.Combine(_directory, stem + CacheEntryFormat.EntryExtension);

    private static string RandomSuffix() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(4));

    private bool SameDirectory(string directory)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(directory) || !Path.IsPathFullyQualified(directory)) return false;
            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            return string.Equals(full, Path.TrimEndingDirectorySeparator(_directory), comparison);
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    private void Activate()
    {
        _entries.Clear();
        _committed = 0;
        _reserved = 0;
        _indexDirty = false;
        _unavailable = CacheUnavailableReason.None;
        _directory = _settings.Directory;
        var raw = _settings.Directory;
        string full;
        try
        {
            if (string.IsNullOrWhiteSpace(raw) || !Path.IsPathFullyQualified(raw))
            {
                _unavailable = CacheUnavailableReason.InvalidPath;
                return;
            }
            full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(raw));
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            _unavailable = CacheUnavailableReason.InvalidPath;
            return;
        }
        _directory = full;
        try
        {
            _fs.CreateDirectory(full);
        }
        catch (UnauthorizedAccessException)
        {
            _unavailable = CacheUnavailableReason.AccessDenied;
            return;
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException or DirectoryNotFoundException)
        {
            _unavailable = CacheUnavailableReason.InvalidPath;
            return;
        }
        catch (IOException)
        {
            _unavailable = SafeFileExists(full) ? CacheUnavailableReason.NotADirectory : CacheUnavailableReason.IoError;
            return;
        }
        var lockPath = Path.Combine(full, LockFileName);
        try
        {
            _lock = _fs.OpenLock(lockPath);
        }
        catch (UnauthorizedAccessException)
        {
            _unavailable = CacheUnavailableReason.AccessDenied;
            return;
        }
        catch (IOException)
        {
            _unavailable = SafeFileExists(lockPath) ? CacheUnavailableReason.InUseByAnotherInstance : CacheUnavailableReason.IoError;
            return;
        }
        try
        {
            LoadEntries(full);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Deactivate();
            _unavailable = e is UnauthorizedAccessException ? CacheUnavailableReason.AccessDenied : CacheUnavailableReason.IoError;
        }
    }

    private void Deactivate()
    {
        _writers.Clear();
        _reserved = 0;
        _entries.Clear();
        _committed = 0;
        _indexDirty = false;
        try
        {
            _lock?.Dispose();
        }
        catch (IOException)
        {
            // Releasing the lock file can only fail if the directory vanished.
        }
        _lock = null;
    }

    private bool SafeFileExists(string path)
    {
        try
        {
            return _fs.FileExists(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }

    private void LoadEntries(string directory)
    {
        var known = ReadIndex(Path.Combine(directory, IndexFileName), out var indexNext);
        var unknown = new List<(Entry Entry, DateTime Written)>();
        var minKnown = long.MaxValue;
        foreach (var path in _fs.EnumerateFiles(directory).ToList())
        {
            var name = Path.GetFileName(path);
            if (TempFileName().IsMatch(name))
            {
                TryDelete(_fs, path);
                continue;
            }
            if (!EntryFileName().IsMatch(name)) continue;
            var stem = name[..32];
            var inspected = Inspect(path, stem);
            if (inspected is null) continue;
            var (key, fileBytes) = inspected.Value;
            if (key is null)
            {
                TryDelete(_fs, path);
                continue;
            }
            var entry = new Entry(key, fileBytes, 0);
            if (known.TryGetValue(stem, out var seq))
            {
                entry.AccessSeq = seq;
                minKnown = Math.Min(minKnown, seq);
            }
            else unknown.Add((entry, SafeLastWrite(path)));
            _entries[stem] = entry;
            _committed += fileBytes;
        }
        if (unknown.Count > 0)
        {
            // Entries missing from the index (index lost or stale) count as older than every indexed one, by write time.
            var first = (minKnown == long.MaxValue ? 1 : minKnown) - unknown.Count;
            var i = 0;
            foreach (var (entry, _) in unknown.OrderBy(u => u.Written)) entry.AccessSeq = first + i++;
            _indexDirty = true;
        }
        _nextSeq = Math.Max(indexNext, _entries.Count == 0 ? 1 : _entries.Values.Max(e => e.AccessSeq) + 1);
    }

    /// <summary>Null: the file cannot be read now (left alone). Key null: damaged or incomplete (to delete).</summary>
    private (CacheKey? Key, long FileBytes)? Inspect(string path, string stem)
    {
        try
        {
            using var stream = _fs.OpenRead(path);
            var layout = CacheEntryFormat.ReadLayout(stream);
            var key = layout is null ? null : CacheKey.TryParseCanonical(layout.Canonical);
            return key is not null && key.Stem == stem ? (key, stream.Length) : (null, 0);
        }
        catch (FileNotFoundException)
        {
            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private DateTime SafeLastWrite(string path)
    {
        try
        {
            return _fs.GetLastWriteTimeUtc(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return DateTime.MinValue;
        }
    }

    private Dictionary<string, long> ReadIndex(string path, out long next)
    {
        var result = new Dictionary<string, long>(StringComparer.Ordinal);
        next = 1;
        try
        {
            if (!_fs.FileExists(path)) return result;
            using var stream = _fs.OpenRead(path);
            using var doc = JsonDocument.Parse(stream);
            var root = doc.RootElement;
            if (root.GetProperty("version").GetInt32() != 1) return result;
            next = root.GetProperty("nextSeq").GetInt64();
            foreach (var p in root.GetProperty("entries").EnumerateObject()) result[p.Name] = p.Value.GetInt64();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException
                                      or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            result.Clear();
            next = 1;
        }
        return result;
    }

    private void WriteIndex()
    {
        if (!_indexDirty || !Available) return;
        var buffer = new MemoryStream();
        using (var json = new Utf8JsonWriter(buffer))
        {
            json.WriteStartObject();
            json.WriteNumber("version", 1);
            json.WriteNumber("nextSeq", _nextSeq);
            json.WriteStartObject("entries");
            foreach (var (stem, e) in _entries) json.WriteNumber(stem, e.AccessSeq);
            json.WriteEndObject();
            json.WriteEndObject();
        }
        var temp = Path.Combine(_directory, $"index.{RandomSuffix()}{CacheEntryFormat.TempExtension}");
        try
        {
            using (var stream = _fs.CreateNew(temp)) stream.Write(buffer.GetBuffer(), 0, (int)buffer.Length);
            _fs.Replace(temp, Path.Combine(_directory, IndexFileName));
            _indexDirty = false;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // The index is only the LRU order; a lost write makes entries look older, nothing else.
            TryDelete(_fs, temp);
        }
    }

    private void Raise(CacheChangeKind kind, IReadOnlyList<CacheKey>? keys)
    {
        if (keys is null || (keys.Count == 0 && kind != CacheChangeKind.Reconfigured)) return;
        Changed?.Invoke(this, new CacheChangedEventArgs(kind, keys));
    }
}

/// <summary>Pin lease from <see cref="CacheStore.Pin"/>; dispose to release.</summary>
public sealed class CachePin : IDisposable
{
    private CacheStore? _store;
    private readonly IReadOnlyList<CacheKey> _keys;

    internal CachePin(CacheStore store, IReadOnlyList<CacheKey> keys)
    {
        _store = store;
        _keys = keys;
    }

    public IReadOnlyList<CacheKey> Keys => _keys;

    public void Dispose() => Interlocked.Exchange(ref _store, null)?.Unpin(_keys);
}
