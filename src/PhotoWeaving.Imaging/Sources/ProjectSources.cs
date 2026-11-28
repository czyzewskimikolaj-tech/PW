using PhotoWeaving.Core.Files;
using PhotoWeaving.Core.Model;
using PhotoWeaving.Imaging.Cache;
using PhotoWeaving.Imaging.Import;
using PhotoWeaving.Imaging.Pyramid;

namespace PhotoWeaving.Imaging.Sources;

/// <summary>
/// Proxies and pyramids of the open project's sources. Each source gets its proxy from the cache or by
/// import, then its pyramid is built in the background when the budget plan lets it (the cache limit always wins);
/// otherwise the source works on the proxy only, and a proxy the cache cannot store stays in RAM. A changed source
/// (<see cref="SourceCheck.NeedsProxyRebuild"/>) or a damaged entry is rebuilt. Directory and limit changes on the
/// <see cref="CacheStore"/> recompute states and export availability at once.
/// <para>
/// Work runs on two background lanes, one proxy and one pyramid at a time, so peak RAM does not grow with the number
/// of sources. Each source has one shared <see cref="PyramidReader"/>, handed out as
/// <see cref="PyramidLease"/> and closed before its entry is rebuilt or removed. Thread-safe. <see cref="Changed"/>
/// fires on background threads; do not dispose the service from its handler.
/// </para>
/// </summary>
public sealed class ProjectSources : IDisposable, IAsyncDisposable
{
    /// <summary>Cache key parameters of a serialized <see cref="ProxyImage"/>.</summary>
    public const string ProxyKeyParameters = "proxy-v1-2560-rgba8p";

    /// <summary>After this many damaged pyramids of one source in a session, it stays on the proxy.</summary>
    internal const int MaxDamagedPyramids = 3;

    private const double ProgressStep = 0.01;

    private enum ProxyWork { None, Load, Write }
    private enum PyramidWork { None, Open, Build, Evict }

    private sealed class Entry(SourceId id, string path, SourceFingerprint fingerprint)
    {
        public SourceId Id { get; } = id;
        public string Path = path;
        public SourceFingerprint Fingerprint = fingerprint;
        public CacheKey ProxyKey = CacheKey.Proxy(fingerprint, ProxyKeyParameters);
        public CacheKey PyramidKey = PyramidCache.KeyFor(fingerprint);
        public int Generation;
        public CancellationTokenSource Cancel = new();
        public bool Removed;
        public bool ForceRebuild;
        public Task BeforeLoad = Task.CompletedTask;

        public SourceInfo? Info;
        public long PyramidEstimate;
        public ProxyImage? Proxy;
        public bool ProxyStored;
        public ImportErrorCode? ProxyError;
        public ImportErrorCode? PyramidError;
        public int DamagedPyramids;
        public ReaderSlot? Reader;
        public Task RetiredReaderClosed = Task.CompletedTask;

        public bool ProxyBusy;
        public bool PyramidBusy;
        public bool Building;
        public double Progress;
        public long ProxyBlockedEpoch = -1;
        public long PyramidBlockedEpoch = -1;
        public Task ProxyJob = Task.CompletedTask;
        public Task PyramidJob = Task.CompletedTask;
    }

    private sealed class Lane
    {
        public SemaphoreSlim Signal { get; } = new(0);
        public Task Loop { get; set; } = Task.CompletedTask;

        public void Kick()
        {
            if (Signal.CurrentCount == 0) Signal.Release();
        }
    }

    private sealed class BuildProgress(ProjectSources owner, Entry entry, int generation) : IProgress<double>
    {
        public void Report(double value)
        {
            lock (owner._gate)
            {
                if (generation != entry.Generation || value - entry.Progress < ProgressStep && value < 1) return;
                entry.Progress = Math.Clamp(value, 0, 1);
            }
            owner.Publish();
        }
    }

    private readonly CacheStore _store;
    private readonly object _gate = new();
    private readonly object _planGate = new();
    private readonly object _eventGate = new();
    private readonly List<Entry> _entries = [];
    private readonly Lane _proxyLane = new();
    private readonly Lane _pyramidLane = new();
    private int _canvasLongSidePx;
    private CacheBudgetPlan? _plan;
    private ExportAvailability _export;
    private CachePin? _pin;
    private HashSet<CacheKey> _pinnedKeys = [];
    private long _storeEpoch;
    private long _version;
    private long _raisedVersion;
    private bool _disposed;
    private Task? _disposal;

    /// <param name="store">Application cache; not owned (disposing the service leaves it open).</param>
    /// <param name="canvasLongSidePx">Longer canvas side for <see cref="ExportAvailability"/>.</param>
    public ProjectSources(CacheStore store, int canvasLongSidePx)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(canvasLongSidePx);
        _store = store;
        _canvasLongSidePx = canvasLongSidePx;
        _export = new ExportAvailability(true, ExportBlockReasons.None, 0, 0, [], canvasLongSidePx);
        _store.Changed += OnStoreChanged;
        _proxyLane.Loop = StartLane(_proxyLane, TakeProxyJob);
        _pyramidLane.Loop = StartLane(_pyramidLane, TakePyramidJob);
        Replan();
    }

    /// <summary>Raised after any state, plan or export change, with a consistent snapshot. An exception thrown by a
    /// handler is caught (the other handlers still run) and does not affect the service.</summary>
    public event EventHandler<SourcesChangedEventArgs>? Changed;

    public SourcesSnapshot Current
    {
        get { lock (_gate) return Snapshot(_version); }
    }

    public ExportAvailability Export
    {
        get { lock (_gate) return _export; }
    }

    /// <summary>
    /// Adds a project source: its proxy comes from the cache or is imported, then its pyramid is built. Use the
    /// fingerprint stored in the project after <see cref="SourceFiles.Check"/> (or <see cref="ApplyCheck"/> when it
    /// reports a change).
    /// </summary>
    public void Add(SourceId id, string path, SourceFingerprint fingerprint)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(fingerprint);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_entries.Any(e => e.Id == id)) throw new ArgumentException($"Source {id.Value} is already added.", nameof(id));
            _entries.Add(new Entry(id, path, fingerprint));
        }
        Replan();
    }

    /// <summary>Rebuilds the proxy and pyramid when the check says so (<see cref="SourceCheck.NeedsProxyRebuild"/>).</summary>
    /// <returns>True when a rebuild was started.</returns>
    public bool ApplyCheck(SourceCheck check, string path)
    {
        ArgumentNullException.ThrowIfNull(check);
        if (!check.NeedsProxyRebuild || check.Current is null) return false;
        Rebuild(check.Id, path, check.Current);
        return true;
    }

    /// <summary>
    /// Discards the source's proxy and pyramid under <paramref name="fingerprint"/> and builds them again from
    /// <paramref name="path"/>. A running build is cancelled and the open pyramid reader is closed first.
    /// </summary>
    public void Rebuild(SourceId id, string path, SourceFingerprint fingerprint)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(fingerprint);
        ReaderSlot? retired;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var e = Find(id) ?? throw new ArgumentException($"Unknown source {id.Value}.", nameof(id));
            e.Cancel.Cancel();
            e.Cancel = new CancellationTokenSource();
            e.Generation++;
            e.Path = path;
            e.Fingerprint = fingerprint;
            e.ProxyKey = CacheKey.Proxy(fingerprint, ProxyKeyParameters);
            e.PyramidKey = PyramidCache.KeyFor(fingerprint);
            e.ForceRebuild = true;
            e.Info = null;
            e.Proxy = null;
            e.ProxyStored = false;
            e.ProxyError = null;
            e.PyramidError = null;
            e.DamagedPyramids = 0;
            e.Building = false;
            e.Progress = 0;
            retired = RetireLocked(e);
            e.BeforeLoad = Task.WhenAll(e.PyramidJob, e.RetiredReaderClosed);
        }
        retired?.Retire();
        Replan();
    }

    /// <summary>
    /// Removes a source: cancels its work (a partial pyramid is discarded) and unpins its entries; committed entries
    /// stay in the cache under LRU, so undoing the removal finds them. Completes when its work has stopped.
    /// </summary>
    public Task RemoveAsync(SourceId id)
    {
        ReaderSlot? retired;
        Task work;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var e = Find(id);
            if (e is null) return Task.CompletedTask;
            e.Removed = true;
            e.Cancel.Cancel();
            _entries.Remove(e);
            retired = RetireLocked(e);
            work = Task.WhenAll(e.ProxyJob, e.PyramidJob);
        }
        retired?.Retire();
        Replan();
        return work;
    }

    public void SetCanvasLongSide(int canvasLongSidePx)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(canvasLongSidePx);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _canvasLongSidePx = canvasLongSidePx;
        }
        Replan();
    }

    /// <summary>The proxy for editing; null while loading or when the source failed.</summary>
    public ProxyImage? GetProxy(SourceId id)
    {
        lock (_gate) return Find(id)?.Proxy;
    }

    /// <summary>The shared pyramid reader of a <see cref="SourceStage.Ready"/> source; null otherwise. Dispose the lease after reading.</summary>
    public PyramidLease? AcquirePyramid(SourceId id)
    {
        lock (_gate) return Find(id)?.Reader?.TryAcquire();
    }

    /// <summary>Closes the project: cancels every build (partial entries are discarded), stops the lanes, closes
    /// pyramid readers (each as soon as its leases are released) and unpins the project's entries.</summary>
    public async ValueTask DisposeAsync()
    {
        TaskCompletionSource? mine = null;
        Task disposal;
        List<ReaderSlot> slots = [];
        lock (_gate)
        {
            if (_disposal is null)
            {
                mine = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _disposal = mine.Task;
                _disposed = true;
                foreach (var e in _entries)
                {
                    e.Cancel.Cancel();
                    if (RetireLocked(e) is { } slot) slots.Add(slot);
                }
            }
            disposal = _disposal;
        }
        if (mine is null)
        {
            await disposal.ConfigureAwait(false);
            return;
        }
        try
        {
            _store.Changed -= OnStoreChanged;
            _proxyLane.Kick();
            _pyramidLane.Kick();
            await Task.WhenAll(_proxyLane.Loop, _pyramidLane.Loop).ConfigureAwait(false);
            foreach (var slot in slots) slot.Retire();
            lock (_planGate)
            {
                _pin?.Dispose();
                _pin = null;
            }
        }
        finally
        {
            mine.TrySetResult();
        }
    }

    public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();

    // ---- test hooks ----

    /// <summary>No job running and none to start.</summary>
    internal bool IsIdle
    {
        get
        {
            lock (_gate)
                return _entries.All(e => !e.ProxyBusy && !e.PyramidBusy && NextProxyWork(e) == ProxyWork.None &&
                                         NextPyramidWork(e) == PyramidWork.None);
        }
    }

    /// <summary>Last unexpected exception caught by a lane or thrown by a <see cref="Changed"/> handler (a bug when not null).</summary>
    internal Exception? LastFault { get; private set; }

    // ---- planning ----

    private void OnStoreChanged(object? sender, CacheChangedEventArgs args)
    {
        lock (_gate)
        {
            if (args.Kind != CacheChangeKind.Committed) _storeEpoch++;
            if (args.Kind == CacheChangeKind.Corrupt)
                foreach (var e in _entries)
                    if (e.Reader is not null && args.Keys.Contains(e.PyramidKey)) e.DamagedPyramids++;
        }
        Replan();
    }

    /// <summary>Re-pins, recomputes the budget plan and export availability, retires readers whose entry left the
    /// cache, publishes a snapshot and wakes the lanes. Serialized so a later store state never loses to an earlier one.</summary>
    private void Replan()
    {
        List<ReaderSlot> retired = [];
        lock (_planGate)
        {
            List<SourceCacheNeed> needs;
            HashSet<CacheKey> keys;
            int canvas;
            lock (_gate)
            {
                if (_disposed) return;
                needs = _entries.Where(e => e.Info is not null && e.Proxy is not null)
                    .Select(e => new SourceCacheNeed(e.Id, e.ProxyKey, e.Proxy!.SerializedLength, e.PyramidKey, e.PyramidEstimate))
                    .ToList();
                keys = _entries.SelectMany(e => new[] { e.ProxyKey, e.PyramidKey }).ToHashSet();
                canvas = _canvasLongSidePx;
            }
            if (!keys.SetEquals(_pinnedKeys))
            {
                var pin = _store.Pin(keys);
                _pin?.Dispose();
                _pin = pin;
                _pinnedKeys = keys;
            }
            var plan = _store.Plan(needs);
            var export = ExportAvailability.From(plan, canvas);
            lock (_gate)
            {
                if (_disposed) return;
                _plan = plan;
                _export = export;
                foreach (var e in _entries)
                    if (e.Reader is not null && PlanFor(e) is { Pyramid: not PyramidPlacement.OnDisk } && RetireLocked(e) is { } slot)
                        retired.Add(slot);
            }
        }
        foreach (var slot in retired) slot.Retire();
        Publish();
        _proxyLane.Kick();
        _pyramidLane.Kick();
    }

    private SourceCachePlan? PlanFor(Entry e) => _plan?.Sources.FirstOrDefault(s => s.Source == e.Id);

    /// <summary>Detaches the reader; the caller retires the returned slot outside the lock.</summary>
    private static ReaderSlot? RetireLocked(Entry e)
    {
        var slot = e.Reader;
        if (slot is null) return null;
        e.Reader = null;
        e.RetiredReaderClosed = slot.Closed;
        return slot;
    }

    private Entry? Find(SourceId id) => _entries.FirstOrDefault(e => e.Id == id);

    // ---- snapshot ----

    private void Publish()
    {
        SourcesSnapshot snapshot;
        lock (_gate)
        {
            if (_disposed) return;
            snapshot = Snapshot(++_version);
        }
        lock (_eventGate)
        {
            if (snapshot.Version <= _raisedVersion) return;
            _raisedVersion = snapshot.Version;
            if (Changed is not { } changed) return;
            var args = new SourcesChangedEventArgs(snapshot);
            // A throwing subscriber (e.g. a UI handler touching controls from this thread) must not fail the job that
            // published, stop a lane or skip the other subscribers; it is a subscriber bug, kept in LastFault.
            foreach (var handler in changed.GetInvocationList().Cast<EventHandler<SourcesChangedEventArgs>>())
            {
                try
                {
                    handler(this, args);
                }
                catch (Exception ex)
                {
                    LastFault = ex;
                }
            }
        }
    }

    private SourcesSnapshot Snapshot(long version) =>
        new(version, _entries.Select(Status).ToList(), _plan, _export);

    private SourceStatus Status(Entry e)
    {
        if (e.Proxy is null)
            return new SourceStatus(e.Id, e.ProxyError is null ? SourceStage.Loading : SourceStage.Failed, 0, false,
                ProxyOnlyReason.None, 0, e.ProxyError, e.Info);
        var plan = PlanFor(e);
        var inMemory = plan is null ? !e.ProxyStored : plan.Proxy != ProxyPlacement.OnDisk;
        SourceStatus Make(SourceStage stage, ProxyOnlyReason reason = ProxyOnlyReason.None, long missing = 0,
            ImportErrorCode? error = null) =>
            new(e.Id, stage, stage == SourceStage.Building ? e.Progress : stage == SourceStage.Ready ? 1 : 0, inMemory,
                reason, missing, error, e.Info);

        if (e.Reader is not null) return Make(SourceStage.Ready);
        if (e.Building) return Make(SourceStage.Building);
        if (e.PyramidError is { } code) return Make(SourceStage.ProxyOnly, ProxyOnlyReason.SourceUnreadable, error: code);
        if (e.DamagedPyramids >= MaxDamagedPyramids) return Make(SourceStage.ProxyOnly, ProxyOnlyReason.DamagedRepeatedly);
        if (plan is { Pyramid: PyramidPlacement.ProxyOnly })
            return Make(SourceStage.ProxyOnly, Reason(plan.Shortfall), plan.MissingBytes);
        return Make(SourceStage.Proxy);
    }

    private static ProxyOnlyReason Reason(CacheShortfall shortfall) =>
        (shortfall.HasFlag(CacheShortfall.CacheLimit) ? ProxyOnlyReason.CacheLimit : 0) |
        (shortfall.HasFlag(CacheShortfall.DiskSpace) ? ProxyOnlyReason.DiskSpace : 0) |
        (shortfall.HasFlag(CacheShortfall.CacheUnavailable) ? ProxyOnlyReason.CacheUnavailable : 0);

    // ---- lanes ----

    private Task StartLane(Lane lane, Func<Action?> take) =>
        Task.Factory.StartNew(() =>
        {
            while (true)
            {
                Action? job;
                lock (_gate)
                {
                    if (_disposed) return;
                    job = take();
                }
                if (job is null)
                {
                    lane.Signal.Wait();
                    continue;
                }
                try
                {
                    job();
                }
                catch (Exception ex)
                {
                    // Jobs catch their own failures; this only keeps the lane alive after a bug in their cleanup.
                    LastFault = ex;
                }
            }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

    private ProxyWork NextProxyWork(Entry e)
    {
        if (e.ProxyBusy || e.Removed) return ProxyWork.None;
        if (e.Proxy is null) return e.ProxyError is null ? ProxyWork.Load : ProxyWork.None;
        return e.ProxyBlockedEpoch != _storeEpoch && PlanFor(e) is { Proxy: ProxyPlacement.ToWrite }
            ? ProxyWork.Write
            : ProxyWork.None;
    }

    private PyramidWork NextPyramidWork(Entry e)
    {
        if (e.PyramidBusy || e.Removed) return PyramidWork.None;
        if (PlanFor(e) is { EvictPyramid: true })
            return e.Reader is null && e.PyramidBlockedEpoch != _storeEpoch ? PyramidWork.Evict : PyramidWork.None;
        if (e.Proxy is null || e.Info is null || e.Reader is not null) return PyramidWork.None;
        if (e.PyramidError is not null || e.DamagedPyramids >= MaxDamagedPyramids) return PyramidWork.None;
        if (e.PyramidBlockedEpoch == _storeEpoch) return PyramidWork.None;
        return PlanFor(e)?.Pyramid switch
        {
            PyramidPlacement.OnDisk => PyramidWork.Open,
            PyramidPlacement.ToBuild => PyramidWork.Build,
            _ => PyramidWork.None,
        };
    }

    /// <summary>Called under the lock: claims the first proxy job in project order.</summary>
    private Action? TakeProxyJob()
    {
        foreach (var e in _entries)
        {
            var work = NextProxyWork(e);
            if (work == ProxyWork.None) continue;
            e.ProxyBusy = true;
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            e.ProxyJob = done.Task;
            var job = new Job(e, e.Generation, e.Cancel.Token, _storeEpoch);
            return () =>
            {
                try
                {
                    if (work == ProxyWork.Load) LoadProxy(job);
                    else WriteProxy(job);
                }
                catch (OperationCanceledException) { }
                catch (ImportException ex)
                {
                    lock (_gate) if (job.IsCurrent) e.ProxyError = ex.Code;
                }
                catch (Exception ex)
                {
                    LastFault = ex;
                    lock (_gate) if (job.IsCurrent) e.ProxyError = ImportErrorCode.Inaccessible;
                }
                finally
                {
                    lock (_gate) e.ProxyBusy = false;
                    done.TrySetResult();
                    Replan();
                }
            };
        }
        return null;
    }

    /// <summary>Called under the lock: claims the first pyramid job in project order.</summary>
    private Action? TakePyramidJob()
    {
        foreach (var e in _entries)
        {
            var work = NextPyramidWork(e);
            if (work == PyramidWork.None) continue;
            e.PyramidBusy = true;
            if (work == PyramidWork.Build)
            {
                e.Building = true;
                e.Progress = 0;
            }
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            e.PyramidJob = done.Task;
            var job = new Job(e, e.Generation, e.Cancel.Token, _storeEpoch);
            return () =>
            {
                try
                {
                    if (work == PyramidWork.Evict) EvictPyramid(job);
                    else if (work == PyramidWork.Open || BuildPyramid(job)) OpenPyramid(job);
                }
                catch (OperationCanceledException) { }
                catch (ImportException ex)
                {
                    lock (_gate) if (job.IsCurrent) e.PyramidError = ex.Code;
                }
                catch (Exception ex)
                {
                    LastFault = ex;
                    lock (_gate) if (job.IsCurrent) e.PyramidBlockedEpoch = job.Epoch;
                }
                finally
                {
                    lock (_gate)
                    {
                        e.PyramidBusy = false;
                        e.Building = false;
                    }
                    done.TrySetResult();
                    Replan();
                }
            };
        }
        return null;
    }

    /// <param name="Epoch">Store epoch when the job was claimed: a refusal blocks retries until the store changes.</param>
    private sealed record Job(Entry Entry, int Generation, CancellationToken Cancel, long Epoch)
    {
        public bool IsCurrent => Generation == Entry.Generation && !Entry.Removed;
    }

    // ---- jobs (run on a lane, outside the lock) ----

    private void LoadProxy(Job job)
    {
        var e = job.Entry;
        string path;
        CacheKey proxyKey, pyramidKey;
        bool force;
        Task before;
        lock (_gate)
        {
            if (!job.IsCurrent) return;
            (path, proxyKey, pyramidKey, force, before) = (e.Path, e.ProxyKey, e.PyramidKey, e.ForceRebuild, e.BeforeLoad);
        }
        if (force)
        {
            before.Wait(job.Cancel);
            _store.Remove(proxyKey);
            _store.Remove(pyramidKey);
        }
        var info = SourceImporter.Inspect(path, job.Cancel);
        var proxy = ReadCachedProxy(proxyKey, info);
        var stored = proxy is not null;
        if (proxy is null)
        {
            var imported = SourceImporter.Import(path, null, job.Cancel);
            (info, proxy) = (imported.Info, imported.Proxy);
            job.Cancel.ThrowIfCancellationRequested();
            stored = TryStoreProxy(proxyKey, proxy);
        }
        lock (_gate)
        {
            if (!job.IsCurrent) return;
            e.Info = info;
            e.PyramidEstimate = PyramidCache.EstimatePayloadBytes(info);
            e.Proxy = proxy;
            e.ProxyStored = stored;
            e.ForceRebuild = false;
            if (!stored) e.ProxyBlockedEpoch = job.Epoch;
        }
        // The proxy is shown before the plan lets the pyramid lane start, so "proxy" always precedes "building".
        Publish();
    }

    private void WriteProxy(Job job)
    {
        ProxyImage? proxy;
        CacheKey key;
        lock (_gate)
        {
            if (!job.IsCurrent) return;
            (proxy, key) = (job.Entry.Proxy, job.Entry.ProxyKey);
        }
        if (proxy is null) return;
        var stored = TryStoreProxy(key, proxy);
        lock (_gate)
        {
            if (!job.IsCurrent) return;
            job.Entry.ProxyStored = stored;
            if (!stored) job.Entry.ProxyBlockedEpoch = job.Epoch;
        }
    }

    /// <summary>A cached proxy of this source, or null (a damaged or mismatching entry is removed).</summary>
    private ProxyImage? ReadCachedProxy(CacheKey key, SourceInfo info)
    {
        var open = _store.TryOpen(key);
        if (!open.IsHit) return null;
        ProxyImage? proxy = null;
        var reader = open.Reader!;
        try
        {
            var bytes = new byte[checked((int)reader.Length)];
            if (!reader.TryRead(0, bytes)) return null;
            proxy = ProxyImage.FromBytes(bytes);
            if (proxy.SourceWidthPx != info.WidthPx || proxy.SourceHeightPx != info.HeightPx) proxy = null;
        }
        catch (InvalidDataException)
        {
            proxy = null;
        }
        finally
        {
            reader.Dispose();
        }
        if (proxy is null) _store.Remove(key);
        return proxy;
    }

    private bool TryStoreProxy(CacheKey key, ProxyImage proxy)
    {
        var bytes = proxy.ToBytes();
        var start = _store.BeginWrite(key, bytes.Length);
        if (!start.Started) return start.Refusal?.Reason == CacheRefusalReason.AlreadyExists;
        using var writer = start.Writer!;
        return writer.TryWrite(bytes) && writer.Commit().Committed;
    }

    /// <returns>True when the pyramid is in the cache afterwards.</returns>
    private bool BuildPyramid(Job job)
    {
        var e = job.Entry;
        string path;
        CacheKey key;
        SourceInfo? info;
        Task before;
        lock (_gate)
        {
            if (!job.IsCurrent) return false;
            (path, key, info, before) = (e.Path, e.PyramidKey, e.Info, e.RetiredReaderClosed);
        }
        if (info is null) return false;
        before.Wait(job.Cancel);
        var result = PyramidCache.Build(_store, key, path, info, new BuildProgress(this, e, job.Generation), job.Cancel);
        if (result.Committed || result.Refusal?.Reason == CacheRefusalReason.AlreadyExists) return true;
        lock (_gate) if (job.IsCurrent) e.PyramidBlockedEpoch = job.Epoch;
        return false;
    }

    /// <summary>Removes a pyramid the plan dropped to bring the project under a lowered limit, once
    /// its retired reader is closed; the source stays on the proxy only until the limit lets the pyramid back.</summary>
    private void EvictPyramid(Job job)
    {
        var e = job.Entry;
        CacheKey key;
        Task before;
        lock (_gate)
        {
            if (!job.IsCurrent) return;
            (key, before) = (e.PyramidKey, e.RetiredReaderClosed);
        }
        before.Wait(job.Cancel);
        lock (_gate)
        {
            if (!job.IsCurrent || PlanFor(e) is not { EvictPyramid: true }) return;
        }
        if (_store.Remove(key) || !_store.Contains(key)) return;
        lock (_gate) if (job.IsCurrent) e.PyramidBlockedEpoch = job.Epoch;
    }

    /// <summary>Opens the committed pyramid as the source's shared reader. A damaged entry is removed (counted) and
    /// the next plan schedules its rebuild.</summary>
    private void OpenPyramid(Job job)
    {
        var e = job.Entry;
        CacheKey key;
        lock (_gate)
        {
            if (!job.IsCurrent || e.Reader is not null) return;
            key = e.PyramidKey;
        }
        job.Cancel.ThrowIfCancellationRequested();
        var (status, reader) = PyramidCache.TryOpen(_store, key);
        lock (_gate)
        {
            if (reader is not null && job.IsCurrent && !_disposed && e.Reader is null)
            {
                e.Reader = new ReaderSlot(reader);
                return;
            }
            if (reader is null && job.IsCurrent)
            {
                if (status == CacheLookupStatus.Corrupt) e.DamagedPyramids++;
                else e.PyramidBlockedEpoch = job.Epoch;
            }
        }
        reader?.Dispose();
    }
}
