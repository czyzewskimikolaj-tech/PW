using System.Runtime.InteropServices;
using PhotoWeaving.Imaging.Color;
using PhotoWeaving.Render.Sources;

namespace PhotoWeaving.Export.Sources;

/// <summary>
/// <see cref="ISourceImage"/> over <see cref="IRawTiles"/>: each tile is converted from the source profile to the working
/// space when first needed (straight 16-bit RGBA; 16-bit sources are not cut to 8 bit). Tiles come from
/// <see cref="SourceTileCache"/> when one is given, otherwise every read converts again. Tile buffers are rented from
/// the cache's pool (or this image's own pool without a cache) and returned to it. Thread-safe.
/// </summary>
internal sealed class WorkingSpaceImage : ISourceImage
{
    private static int _nextId;

    private readonly IRawTiles _raw;
    private readonly SourceColorTransform _transform;
    private readonly SourceTileCache? _cache;
    private readonly TileBufferPool _buffers;
    private readonly int _id = Interlocked.Increment(ref _nextId);
    private readonly int _columns;
    private long _conversions;

    public WorkingSpaceImage(IRawTiles raw, SourceColorTransform transform, double scaleX, double scaleY, SourceTileCache? cache)
    {
        _raw = raw;
        _transform = transform;
        _cache = cache;
        _buffers = cache?.Buffers ?? new TileBufferPool();
        _columns = (raw.Width + raw.TileSize - 1) / raw.TileSize;
        ScaleX = scaleX;
        ScaleY = scaleY;
    }

    public int Width => _raw.Width;
    public int Height => _raw.Height;
    public double ScaleX { get; }
    public double ScaleY { get; }
    public SourceSampleType SampleType => SourceSampleType.UInt16;
    public SourceAlphaMode AlphaMode => SourceAlphaMode.Straight;

    /// <summary>Tiles decoded and converted so far (cache misses when a cache is used).</summary>
    public long Conversions => Interlocked.Read(ref _conversions);

    public void ReadRegion(int x, int y, int width, int height, Span<byte> destination, int strideBytes)
    {
        if (x < 0 || y < 0 || width < 0 || height < 0 || x + width > Width || y + height > Height)
            throw new ArgumentOutOfRangeException(nameof(x), "Region outside the image.");
        if (width == 0 || height == 0) return;
        var t = _raw.TileSize;
        for (var row = y / t; row <= (y + height - 1) / t; row++)
            for (var col = x / t; col <= (x + width - 1) / t; col++)
            {
                using var lease = Tile(col, row);
                var tile = lease.Samples;
                int tx = col * t, ty = row * t, tw = Math.Min(t, Width - tx);
                int x0 = Math.Max(x, tx), x1 = Math.Min(x + width, tx + tw);
                int y0 = Math.Max(y, ty), y1 = Math.Min(y + height, ty + Math.Min(t, Height - ty));
                var bytes = MemoryMarshal.AsBytes(tile.AsSpan());
                for (var py = y0; py < y1; py++)
                    bytes.Slice(((py - ty) * tw + (x0 - tx)) * 8, (x1 - x0) * 8)
                        .CopyTo(destination.Slice((py - y) * strideBytes + (x0 - x) * 8));
            }
    }

    private SourceTileLease Tile(int col, int row) =>
        _cache is null ? new SourceTileLease(Convert(col, row), _buffers) : _cache.Acquire(new SourceTileKey(_id, row * _columns + col), () => Convert(col, row));

    /// <summary>The converted tile in a buffer rented from the pool; every other buffer goes back, also on failure.</summary>
    private ushort[] Convert(int col, int row)
    {
        Interlocked.Increment(ref _conversions);
        var raw = _raw.Read(col, row, _buffers);
        ushort[]? input = null, output = null, kept = null;
        try
        {
            int n = raw.Width * raw.Height, want = _transform.InputChannels;
            input = raw.Samples;
            if (raw.Channels != want)
            {
                input = _buffers.Rent(n * want);
                for (var i = 0; i < n; i++)
                {
                    if (want == 4)
                    {
                        var g = raw.Samples[2 * i];
                        (input[4 * i], input[4 * i + 1], input[4 * i + 2], input[4 * i + 3]) = (g, g, g, raw.Samples[2 * i + 1]);
                    }
                    else
                    {
                        (input[2 * i], input[2 * i + 1]) = (raw.Samples[4 * i], raw.Samples[4 * i + 3]);
                    }
                }
            }

            // Four-channel input is converted in place.
            output = want == 4 ? input : _buffers.Rent(n * 4);
            _transform.Apply(input.AsSpan(0, n * want), raw.Width, raw.Height, output.AsSpan(0, n * 4));
            kept = output;
            return output;
        }
        finally
        {
            Drop(raw.Samples);
            if (!ReferenceEquals(input, raw.Samples)) Drop(input);
            if (!ReferenceEquals(output, input)) Drop(output);
        }

        void Drop(ushort[]? buffer)
        {
            if (buffer is not null && !ReferenceEquals(buffer, kept)) _buffers.Return(buffer);
        }
    }
}
