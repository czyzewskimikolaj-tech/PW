using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using NetVips;
using PhotoWeaving.Imaging.Import;

namespace PhotoWeaving.Imaging.Pyramid;

/// <summary>
/// Streams a source into the pyramid payload (<see cref="PyramidFormat"/>): the source is decoded once, top to
/// bottom, one tile row (256 rows) at a time; every level is produced on the fly from exact block sums, so memory is a
/// few tile rows per level whatever the source size. Level 0 keeps the decoded samples bit for bit; level k is the mean
/// of the premultiplied level-0 pixels of its 2^k × 2^k block (fewer at the right and bottom edges), rounded to nearest.
/// </summary>
internal static class PyramidBuilder
{
    /// <summary>Tiles of one strip are encoded in parallel on at most this many threads.</summary>
    private static readonly int EncodeThreads = Math.Clamp(Environment.ProcessorCount, 1, 4);

    /// <returns>Payload bytes written.</returns>
    /// <exception cref="ImportException">The source cannot be read or no longer matches <paramref name="source"/>.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancel"/> was signalled.</exception>
    public static long Build(string path, SourceInfo source, Stream output, IProgress<double>? progress, CancellationToken cancel)
    {
        if (!BitConverter.IsLittleEndian) throw new PlatformNotSupportedException("Pyramids assume a little-endian CPU.");
        cancel.ThrowIfCancellationRequested();
        using var image = SourceImporter.OpenFullResolution(path, source);
        try
        {
            return new Run(PyramidInfo.From(source), output, progress, cancel).Execute(image);
        }
        catch (VipsException e)
        {
            cancel.ThrowIfCancellationRequested();
            throw new ImportException(ImportErrorCode.Corrupt, Path.GetFullPath(path),
                $"Image data is damaged or truncated: {SourceImporter.FirstErrorLine(e)}", e);
        }
    }

    private readonly record struct TileEntry(long Offset, int Length, TileEncoding Encoding);

    private sealed class Level
    {
        public Level(int width, int height, int bytesPerPixel, bool ownStrip)
        {
            Width = width;
            Height = height;
            RowBytes = width * bytesPerPixel;
            TilesX = PyramidFormat.TilesAcross(width);
            Tiles = new TileEntry[TilesX * PyramidFormat.TilesAcross(height)];
            if (ownStrip) Strip = new byte[(long)RowBytes * Math.Min(PyramidFormat.TileSize, height)];
        }

        public int Width { get; }
        public int Height { get; }
        public int RowBytes { get; }
        public int TilesX { get; }
        public TileEntry[] Tiles { get; }
        public byte[]? Strip { get; set; }
    }

    /// <summary>Block sums of one output row of a level: colour × alpha (or × max without alpha), alpha × max.</summary>
    private sealed class Accumulator(int width, int channels)
    {
        public long[] Sums { get; } = new long[width * channels];
        public int[] Counts { get; } = new int[width];

        public void Clear()
        {
            Array.Clear(Sums);
            Array.Clear(Counts);
        }
    }

    private sealed class Run
    {
        private readonly PyramidInfo _info;
        private readonly Stream _output;
        private readonly IProgress<double>? _progress;
        private readonly CancellationToken _cancel;
        private readonly Level[] _levels;
        private readonly Accumulator[] _acc;
        private readonly int _channels;
        private readonly int _bytesPerSample;
        private readonly long _max;
        private long _position;

        public Run(PyramidInfo info, Stream output, IProgress<double>? progress, CancellationToken cancel)
        {
            _info = info;
            _output = output;
            _progress = progress;
            _cancel = cancel;
            _channels = info.Channels;
            _bytesPerSample = info.BytesPerSample;
            _max = info.BitsPerChannel == 16 ? 65535 : 255;
            var sizes = info.StoredLevels;
            _levels = sizes.Select((s, k) => new Level(s.Width, s.Height, info.BytesPerPixel, ownStrip: k > 0)).ToArray();
            // _acc[k] collects the sums of level k (k ≥ 1).
            _acc = sizes.Select((s, k) => k == 0 ? null! : new Accumulator(s.Width, _channels)).ToArray();
        }

        public long Execute(Image image)
        {
            if (image.Width != _info.StoredWidthPx || image.Height != _info.StoredHeightPx || image.Bands != _channels)
                throw new InvalidOperationException("Decoded image does not match the source description.");
            Write(PyramidFormat.BuildHeader(_info));

            var top = _levels[0];
            for (var y0 = 0; y0 < top.Height; y0 += PyramidFormat.TileSize)
            {
                _cancel.ThrowIfCancellationRequested();
                var rows = Math.Min(PyramidFormat.TileSize, top.Height - y0);
                // Native strip, freed right after use: a managed copy per strip would grow the large object heap by
                // hundreds of MB before the GC returns it.
                using var crop = image.Crop(0, y0, top.Width, rows);
                using var strip = new NativeStrip(crop.WriteToMemory(out var size), size);
                if (strip.Length != (long)rows * top.RowBytes)
                    throw new InvalidOperationException("libvips returned an unexpected strip size.");
                var data = strip.Memory;
                if (_levels.Length > 1)
                {
                    for (var r = 0; r < rows; r++)
                    {
                        var y = y0 + r;
                        AddSamples(data.Span.Slice(r * top.RowBytes, top.RowBytes), _acc[1]);
                        if ((y & 1) == 1 || y == top.Height - 1) Emit(1, y >> 1);
                    }
                }
                FlushStrip(top, data, y0 / PyramidFormat.TileSize, rows);
                _progress?.Report((double)(y0 + rows) / top.Height);
            }

            WriteIndexAndTrailer();
            return _position;
        }

        /// <summary>Adds one level-0 row (straight samples) to the sums of level 1.</summary>
        private void AddSamples(ReadOnlySpan<byte> row, Accumulator acc)
        {
            var ch = _channels;
            var colour = _info.HasAlpha ? ch - 1 : ch;
            var sums = acc.Sums;
            var counts = acc.Counts;
            var width = _levels[0].Width;
            if (_bytesPerSample == 1)
            {
                for (var x = 0; x < width; x++)
                {
                    var s = x * ch;
                    var d = (x >> 1) * ch;
                    long a = _info.HasAlpha ? row[s + colour] : _max;
                    for (var c = 0; c < colour; c++) sums[d + c] += row[s + c] * a;
                    if (_info.HasAlpha) sums[d + colour] += a * _max;
                    counts[x >> 1]++;
                }
            }
            else
            {
                var samples = MemoryMarshal.Cast<byte, ushort>(row);
                for (var x = 0; x < width; x++)
                {
                    var s = x * ch;
                    var d = (x >> 1) * ch;
                    long a = _info.HasAlpha ? samples[s + colour] : _max;
                    for (var c = 0; c < colour; c++) sums[d + c] += samples[s + c] * a;
                    if (_info.HasAlpha) sums[d + colour] += a * _max;
                    counts[x >> 1]++;
                }
            }
        }

        /// <summary>Row <paramref name="row"/> of level <paramref name="k"/> is complete: store it, pass its sums up, flush full strips.</summary>
        private void Emit(int k, int row)
        {
            var level = _levels[k];
            var acc = _acc[k];
            var strip = level.Strip!;
            var inStrip = row % PyramidFormat.TileSize;
            var dst = strip.AsSpan(inStrip * level.RowBytes, level.RowBytes);
            var ch = _channels;
            var sums = acc.Sums;
            var counts = acc.Counts;
            if (_bytesPerSample == 1)
            {
                for (var x = 0; x < level.Width; x++)
                {
                    var div = _max * counts[x];
                    for (var c = 0; c < ch; c++) dst[x * ch + c] = (byte)((2 * sums[x * ch + c] + div) / (2 * div));
                }
            }
            else
            {
                var samples = MemoryMarshal.Cast<byte, ushort>(dst);
                for (var x = 0; x < level.Width; x++)
                {
                    var div = _max * counts[x];
                    for (var c = 0; c < ch; c++) samples[x * ch + c] = (ushort)((2 * sums[x * ch + c] + div) / (2 * div));
                }
            }

            if (k + 1 < _levels.Length)
            {
                var up = _acc[k + 1];
                for (var x = 0; x < level.Width; x++)
                {
                    var d = (x >> 1) * ch;
                    for (var c = 0; c < ch; c++) up.Sums[d + c] += sums[x * ch + c];
                    up.Counts[x >> 1] += counts[x];
                }
                if ((row & 1) == 1 || row == level.Height - 1) Emit(k + 1, row >> 1);
            }
            acc.Clear();

            if (inStrip == PyramidFormat.TileSize - 1 || row == level.Height - 1)
                FlushStrip(level, strip, row / PyramidFormat.TileSize, inStrip + 1);
        }

        /// <summary>Cuts a strip into tiles, encodes them in parallel and appends them in column order.</summary>
        private void FlushStrip(Level level, ReadOnlyMemory<byte> strip, int tileRow, int rows)
        {
            var tile = PyramidFormat.TileSize;
            var bpp = _info.BytesPerPixel;
            var results = new (byte[] Buffer, int Length, TileEncoding Encoding)[level.TilesX];
            try
            {
                Parallel.For(0, level.TilesX, new ParallelOptions { MaxDegreeOfParallelism = EncodeThreads, CancellationToken = _cancel },
                    tx =>
                    {
                        var x0 = tx * tile;
                        var w = Math.Min(tile, level.Width - x0);
                        var rowBytes = w * bpp;
                        var raw = ArrayPool<byte>.Shared.Rent(rowBytes * rows);
                        try
                        {
                            for (var r = 0; r < rows; r++)
                                strip.Span.Slice(r * level.RowBytes + x0 * bpp, rowBytes).CopyTo(raw.AsSpan(r * rowBytes));
                            results[tx] = TileCodec.Encode(raw.AsSpan(0, rowBytes * rows), w, _channels, _bytesPerSample);
                        }
                        finally
                        {
                            ArrayPool<byte>.Shared.Return(raw);
                        }
                    });
                for (var tx = 0; tx < level.TilesX; tx++)
                {
                    var (buffer, length, encoding) = results[tx];
                    level.Tiles[tileRow * level.TilesX + tx] = new TileEntry(_position, length, encoding);
                    Write(buffer.AsSpan(0, length));
                }
            }
            finally
            {
                foreach (var r in results)
                    if (r.Buffer is not null) ArrayPool<byte>.Shared.Return(r.Buffer);
            }
        }

        private void WriteIndexAndTrailer()
        {
            var indexOffset = _position;
            var tileCount = 0;
            Span<byte> head = stackalloc byte[PyramidFormat.IndexLevelLength];
            foreach (var level in _levels)
            {
                BinaryPrimitives.WriteInt32LittleEndian(head, level.Width);
                BinaryPrimitives.WriteInt32LittleEndian(head[4..], level.Height);
                Write(head);
                var entries = new byte[level.Tiles.Length * PyramidFormat.IndexTileLength];
                for (var i = 0; i < level.Tiles.Length; i++)
                {
                    var e = level.Tiles[i];
                    if (e.Length == 0) throw new InvalidOperationException($"Tile {i} of a level was not written.");
                    var s = entries.AsSpan(i * PyramidFormat.IndexTileLength);
                    BinaryPrimitives.WriteInt64LittleEndian(s, e.Offset);
                    BinaryPrimitives.WriteInt32LittleEndian(s[8..], e.Length);
                    s[12] = (byte)e.Encoding;
                }
                Write(entries);
                tileCount += level.Tiles.Length;
            }
            Span<byte> trailer = stackalloc byte[PyramidFormat.TrailerLength];
            BinaryPrimitives.WriteInt64LittleEndian(trailer, indexOffset);
            BinaryPrimitives.WriteInt32LittleEndian(trailer[8..], (int)(_position - indexOffset));
            BinaryPrimitives.WriteInt32LittleEndian(trailer[12..], tileCount);
            PyramidFormat.TrailerMagic.CopyTo(trailer[16..]);
            Write(trailer);
        }

        private void Write(ReadOnlySpan<byte> data)
        {
            _output.Write(data);
            _position += data.Length;
        }
    }

    /// <summary>Memory returned by libvips' <c>write_to_memory</c>, exposed as <see cref="Memory{T}"/> and freed on dispose.</summary>
    private sealed unsafe class NativeStrip(nint pointer, ulong length) : MemoryManager<byte>
    {
        private nint _pointer = pointer;

        public long Length { get; } = checked((long)length);

        public override Span<byte> GetSpan() => new((void*)_pointer, checked((int)Length));
        public override MemoryHandle Pin(int elementIndex = 0) => new((byte*)_pointer + elementIndex);
        public override void Unpin() { }

        protected override void Dispose(bool disposing)
        {
            var p = Interlocked.Exchange(ref _pointer, 0);
            if (p != 0) NetVips.NetVips.Free(p);
        }
    }
}
