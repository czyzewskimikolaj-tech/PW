namespace PhotoWeaving.Imaging.Cache;

/// <summary>
/// Cache state of the open project: pins its entries, keeps the budget plan and export availability current, and
/// recomputes them whenever the store changes (directory or limit changed, entry written, evicted or removed), so
/// full export unlocks without a restart. <see cref="Changed"/> fires on the thread that changed the store.
/// </summary>
public sealed class ProjectCacheState : IDisposable
{
    private readonly CacheStore _store;
    private readonly object _gate = new();
    private IReadOnlyList<SourceCacheNeed> _needs;
    private int _canvasLongSidePx;
    private readonly int _proxyLongSidePx;
    private CachePin _pin;
    private bool _disposed;

    public ProjectCacheState(CacheStore store, IReadOnlyList<SourceCacheNeed> needs, int canvasLongSidePx,
        int proxyLongSidePx = ExportAvailability.DefaultProxyLongSidePx)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(needs);
        _store = store;
        _needs = needs.ToList();
        _canvasLongSidePx = canvasLongSidePx;
        _proxyLongSidePx = proxyLongSidePx;
        _pin = store.Pin(Keys(_needs));
        (Plan, Export) = Compute();
        store.Changed += OnStoreChanged;
    }

    public CacheBudgetPlan Plan { get; private set; }
    public ExportAvailability Export { get; private set; }

    public event EventHandler? Changed;

    /// <summary>New sources, re-imported sources or a new canvas size: re-pins and recomputes.</summary>
    public void Update(IReadOnlyList<SourceCacheNeed> needs, int canvasLongSidePx)
    {
        ArgumentNullException.ThrowIfNull(needs);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var old = _pin;
            _needs = needs.ToList();
            _canvasLongSidePx = canvasLongSidePx;
            _pin = _store.Pin(Keys(_needs));
            old.Dispose();
        }
        Refresh();
    }

    /// <summary>Recomputes from the store now and raises <see cref="Changed"/>.</summary>
    public void Refresh()
    {
        lock (_gate)
        {
            if (_disposed) return;
            (Plan, Export) = Compute();
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _store.Changed -= OnStoreChanged;
            _pin.Dispose();
        }
    }

    private void OnStoreChanged(object? sender, CacheChangedEventArgs e) => Refresh();

    private (CacheBudgetPlan, ExportAvailability) Compute()
    {
        var plan = _store.Plan(_needs);
        return (plan, ExportAvailability.From(plan, _canvasLongSidePx, _proxyLongSidePx));
    }

    private static IEnumerable<CacheKey> Keys(IEnumerable<SourceCacheNeed> needs) =>
        needs.SelectMany(n => new[] { n.ProxyKey, n.PyramidKey });
}
