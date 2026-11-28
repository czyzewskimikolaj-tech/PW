using System.Runtime.InteropServices;

namespace PhotoWeaving.Imaging.Export;

/// <summary>
/// Two band buffers (native memory, freed on dispose) shared by one producer and the target pipelines (consumers).
/// The producer fills band b into slot b % 2 once every consumer has moved past band b − 2; a consumer reading a row of
/// band b waits until that band is published. Consumers read rows in non-decreasing order (sequential libvips access).
/// The first failure (source error, cancellation, writer error) wakes every waiter and stops the export.
/// </summary>
internal sealed unsafe class BandStore : IDisposable
{
    private const int Slots = 2;
    private readonly object _gate = new();
    private readonly byte*[] _slots = new byte*[Slots];
    private readonly int[] _consumerBand;
    private int _published;
    private Exception? _failure;
    private bool _disposed;

    public BandStore(int width, int height, int bandHeight, int bytesPerPixel, int consumers)
    {
        Width = width;
        Height = height;
        BandHeight = bandHeight;
        BytesPerPixel = bytesPerPixel;
        RowBytes = (long)width * bytesPerPixel;
        BandCount = (height + bandHeight - 1) / bandHeight;
        SlotBytes = RowBytes * bandHeight;
        for (int i = 0; i < Slots; i++) _slots[i] = (byte*)NativeMemory.AlignedAlloc((nuint)SlotBytes, 64);
        _consumerBand = new int[consumers];
    }

    public int Width { get; }

    public int Height { get; }

    public int BandHeight { get; }

    public int BytesPerPixel { get; }

    public long RowBytes { get; }

    public long SlotBytes { get; }

    public int BandCount { get; }

    public Exception? Failure
    {
        get
        {
            lock (_gate) return _failure;
        }
    }

    /// <summary>Waits until slot of <paramref name="band"/> is free; returns its address, or null after a failure.</summary>
    public byte* BeginProduce(int band)
    {
        lock (_gate)
        {
            while (_failure is null && MinConsumerBand() <= band - Slots) Monitor.Wait(_gate);
            return _failure is null ? _slots[band % Slots] : null;
        }
    }

    public void Publish(int band)
    {
        lock (_gate)
        {
            _published = band + 1;
            Monitor.PulseAll(_gate);
        }
    }

    /// <summary>Lowest band still needed by a consumer (BandCount when all are done).</summary>
    public int MinConsumerBand()
    {
        lock (_gate)
        {
            int min = int.MaxValue;
            foreach (int b in _consumerBand) min = Math.Min(min, b);
            return Math.Min(min, BandCount);
        }
    }

    /// <summary>Row <paramref name="row"/> of the canvas for consumer <paramref name="consumer"/>; throws after a failure.</summary>
    public ReadOnlySpan<byte> Row(int consumer, int row)
    {
        int band = row / BandHeight;
        lock (_gate)
        {
            if (band < _consumerBand[consumer])
                throw new InvalidOperationException($"non-sequential read: row {row} after band {_consumerBand[consumer]}");
            if (band != _consumerBand[consumer])
            {
                _consumerBand[consumer] = band;
                Monitor.PulseAll(_gate);
            }

            while (_failure is null && _published <= band) Monitor.Wait(_gate);
            if (_failure is not null) throw new OperationCanceledException("export stopped", _failure);
        }

        // Safe without the lock: the producer does not reuse this slot while this consumer is at this band.
        return new ReadOnlySpan<byte>(_slots[band % Slots] + (row - band * BandHeight) * RowBytes, checked((int)RowBytes));
    }

    public void Finish(int consumer)
    {
        lock (_gate)
        {
            _consumerBand[consumer] = int.MaxValue;
            Monitor.PulseAll(_gate);
        }
    }

    /// <summary>Records the first failure and wakes everybody.</summary>
    public void Fail(Exception failure)
    {
        lock (_gate)
        {
            _failure ??= failure;
            Monitor.PulseAll(_gate);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        for (int i = 0; i < Slots; i++)
        {
            NativeMemory.AlignedFree(_slots[i]);
            _slots[i] = null;
        }
    }
}
