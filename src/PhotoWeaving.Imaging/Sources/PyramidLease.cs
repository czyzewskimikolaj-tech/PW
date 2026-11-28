using PhotoWeaving.Imaging.Pyramid;

namespace PhotoWeaving.Imaging.Sources;

/// <summary>
/// Use of a source's shared <see cref="PyramidReader"/>. The reader stays open while any lease is held; when the
/// service retires it (rebuild, removal, directory change, damage) no new leases are given and the reader closes once
/// the last lease is disposed. Dispose every lease promptly: a rebuild of the same entry waits for it, because on
/// Windows an open reader keeps the entry file from being replaced.
/// </summary>
public sealed class PyramidLease : IDisposable
{
    private ReaderSlot? _slot;

    internal PyramidLease(ReaderSlot slot)
    {
        _slot = slot;
        Reader = slot.Reader;
    }

    /// <summary>Thread-safe; valid until this lease is disposed.</summary>
    public PyramidReader Reader { get; }

    public void Dispose() => Interlocked.Exchange(ref _slot, null)?.Release();
}

/// <summary>Reference-counted holder of one open <see cref="PyramidReader"/>.</summary>
internal sealed class ReaderSlot(PyramidReader reader)
{
    private readonly object _gate = new();
    private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _leases;
    private bool _retired;

    public PyramidReader Reader { get; } = reader;

    /// <summary>Completes when the reader has been closed.</summary>
    public Task Closed => _closed.Task;

    public PyramidLease? TryAcquire()
    {
        lock (_gate)
        {
            if (_retired) return null;
            _leases++;
        }
        return new PyramidLease(this);
    }

    public void Release()
    {
        bool close;
        lock (_gate)
        {
            _leases--;
            close = _retired && _leases == 0;
        }
        if (close) Close();
    }

    /// <summary>No new leases; the reader closes now or when the last lease is released.</summary>
    public void Retire()
    {
        bool close;
        lock (_gate)
        {
            if (_retired) return;
            _retired = true;
            close = _leases == 0;
        }
        if (close) Close();
    }

    private void Close()
    {
        Reader.Dispose();
        _closed.TrySetResult();
    }
}
