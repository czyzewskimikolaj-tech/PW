using System.Collections.Concurrent;
using PhotoWeaving.Core.Geometry;

namespace PhotoWeaving.Render.Preview;

/// <summary>
/// Background reference renders of preview pieces over the SkSL size limit: newest request first (the current view),
/// at most <see cref="PreviewOptions.ReferenceWorkers"/> pool threads, jobs of a replaced frame state skipped. While
/// <see cref="Throttled"/>, at most <c>throttledWorkers</c> workers run and each piece renders on its own thread only.
/// </summary>
internal sealed class PreviewReferenceJobs(int workers, int throttledWorkers, Action completed)
{
    private volatile bool _throttled;
    private readonly ConcurrentStack<(PreviewFrameState State, TileRect Piece)> _jobs = new();
    private readonly object _idleLock = new();
    private TaskCompletionSource? _idle;
    private int _running;
    private int _pending;
    private long _done;

    public int Pending => Volatile.Read(ref _pending);

    public long Done => Interlocked.Read(ref _done);

    /// <summary>The last exception of a reference job other than cancellation (diagnostics).</summary>
    public Exception? LastError { get => Volatile.Read(ref _lastError); private set => Volatile.Write(ref _lastError, value); }

    private Exception? _lastError;

    /// <summary>Limits the workers and the threads per piece (see the class); clearing it restarts the idle workers.</summary>
    public bool Throttled
    {
        get => _throttled;
        set
        {
            if (_throttled == value) return;
            _throttled = value;
            if (!value)
                while (!_jobs.IsEmpty && TryStartWorker()) { }
        }
    }

    private int MaxWorkers => _throttled ? Math.Min(workers, throttledWorkers) : workers;

    public void Enqueue(PreviewFrameState state, TileRect piece)
    {
        Interlocked.Increment(ref _pending);
        _jobs.Push((state, piece));
        TryStartWorker();
    }

    private bool TryStartWorker()
    {
        while (true)
        {
            var running = Volatile.Read(ref _running);
            if (running >= MaxWorkers) return false;
            if (Interlocked.CompareExchange(ref _running, running + 1, running) != running) continue;
            Task.Run(Work);
            return true;
        }
    }

    private void Work()
    {
        while (true)
        {
            while (Volatile.Read(ref _running) <= MaxWorkers && _jobs.TryPop(out var job))
            {
                try
                {
                    if (job.State.Cancellation.IsCancellationRequested) job.State.Unrequest(job.Piece);
                    else
                    {
                        job.State.RunReference(job.Piece, _throttled ? 1 : -1);
                        Interlocked.Increment(ref _done);
                    }
                }
                catch (Exception e)
                {
                    // a failed piece keeps its placeholder for this frame state (not retried every frame); the preview never throws for it
                    if (e is ObjectDisposedException or OperationCanceledException) job.State.Unrequest(job.Piece);
                    else
                    {
                        LastError = e;
                        job.State.MarkFailed(job.Piece);
                    }
                }
                if (Interlocked.Decrement(ref _pending) == 0) SignalIdle();
                completed();
            }
            Interlocked.Decrement(ref _running);
            // a job pushed between the last pop and the decrement must not be left without a worker
            if (_jobs.IsEmpty) return;
            var running = Volatile.Read(ref _running);
            if (running >= MaxWorkers || Interlocked.CompareExchange(ref _running, running + 1, running) != running) return;
        }
    }

    /// <summary>Completes when no job is queued or running.</summary>
    public Task WhenIdle()
    {
        lock (_idleLock)
        {
            if (Pending == 0) return Task.CompletedTask;
            _idle ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            return _idle.Task;
        }
    }

    private void SignalIdle()
    {
        TaskCompletionSource? idle;
        lock (_idleLock)
        {
            if (Pending != 0) return;
            (idle, _idle) = (_idle, null);
        }
        idle?.TrySetResult();
    }
}
