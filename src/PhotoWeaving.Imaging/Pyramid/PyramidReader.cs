using System.Buffers;
using System.Buffers.Binary;
using PhotoWeaving.Imaging.Cache;
using PhotoWeaving.Imaging.Import;

namespace PhotoWeaving.Imaging.Pyramid;

/// <summary>The pyramid's bytes are damaged or unreadable; the cache entry is gone or must be removed and rebuilt.</summary>
public sealed class PyramidCorruptException(string message, Exception? inner = null) : IOException(message, inner);

/// <summary>
/// Random access to a pyramid: any rectangle of any level in display orientation, decoding only the tiles it touches
/// (render tiles, zoom refinement). Thread-safe: concurrent reads share nothing mutable.
/// </summary>
public sealed class PyramidReader : IDisposable
{
    private readonly IPayload _payload;
    private readonly (long Offset, int Length, TileEncoding Encoding)[][] _tiles;
    private int _disposed;

    internal interface IPayload : IDisposable
    {
        long Length { get; }
        bool TryRead(long offset, Span<byte> destination);
    }

    private PyramidReader(IPayload payload, PyramidInfo info, (long, int, TileEncoding)[][] tiles)
    {
        _payload = payload;
        Info = info;
        _tiles = tiles;
    }

    public PyramidInfo Info { get; }

    /// <summary>Opens a pyramid over a cache entry and takes ownership of it (disposed with the reader).</summary>
    /// <exception cref="PyramidCorruptException">The entry is not a valid pyramid (the entry is disposed).</exception>
    public static PyramidReader Open(CacheEntryReader entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        return Open(new EntryPayload(entry));
    }

    internal static PyramidReader Open(IPayload payload)
    {
        try
        {
            var (info, tiles) = ReadStructure(payload);
            return new PyramidReader(payload, info, tiles);
        }
        catch (Exception e) when (e is InvalidDataException or PyramidCorruptException or ArgumentOutOfRangeException)
        {
            payload.Dispose();
            throw e as PyramidCorruptException ?? new PyramidCorruptException(e.Message, e);
        }
        catch
        {
            payload.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Copies a rectangle of level <paramref name="level"/> (display orientation) into <paramref name="destination"/>:
    /// <c>height</c> rows of <c>width × BytesPerPixel</c> bytes, <paramref name="destinationStride"/> bytes apart
    /// (0 = packed). Pixel format: <see cref="PyramidInfo"/>; premultiplied per <see cref="PyramidLevel.IsPremultiplied"/>.
    /// </summary>
    /// <exception cref="PyramidCorruptException">Tile data is damaged; stop using this reader.</exception>
    public void ReadRegion(int level, int x, int y, int width, int height, Span<byte> destination, int destinationStride = 0)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ArgumentOutOfRangeException.ThrowIfNegative(level);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(level, Info.Levels.Count);
        var lv = Info.Levels[level];
        if (width <= 0 || height <= 0 || x < 0 || y < 0 || x + width > lv.Width || y + height > lv.Height)
            throw new ArgumentOutOfRangeException(nameof(width), $"Rectangle outside level {level} ({lv.Width} × {lv.Height}).");
        var bpp = Info.BytesPerPixel;
        var stride = destinationStride == 0 ? width * bpp : destinationStride;
        if (stride < width * bpp || destination.Length < (long)stride * (height - 1) + width * bpp)
            throw new ArgumentException("Destination is too small for the rectangle.", nameof(destination));

        var (sw, sh) = Info.StoredLevels[level];
        var o = Info.Orientation;
        // Stored rectangle covering the requested one: map two opposite corners back.
        var (ax, ay) = ToStored(o, x, y, sw, sh);
        var (bx, by) = ToStored(o, x + width - 1, y + height - 1, sw, sh);
        int sx0 = Math.Min(ax, bx), sx1 = Math.Max(ax, bx), sy0 = Math.Min(ay, by), sy1 = Math.Max(ay, by);

        var tile = Info.TileSize;
        var tilesX = PyramidFormat.TilesAcross(sw);
        var buffer = ArrayPool<byte>.Shared.Rent(tile * tile * bpp);
        try
        {
            for (var ty = sy0 / tile; ty <= sy1 / tile; ty++)
            for (var tx = sx0 / tile; tx <= sx1 / tile; tx++)
            {
                var tx0 = tx * tile;
                var ty0 = ty * tile;
                var tw = Math.Min(tile, sw - tx0);
                var th = Math.Min(tile, sh - ty0);
                DecodeTile(level, ty * tilesX + tx, buffer.AsSpan(0, tw * th * bpp), tw);
                // Intersection with the requested stored rectangle.
                int ix0 = Math.Max(sx0, tx0), ix1 = Math.Min(sx1, tx0 + tw - 1);
                int iy0 = Math.Max(sy0, ty0), iy1 = Math.Min(sy1, ty0 + th - 1);
                var src = buffer.AsSpan(0, tw * th * bpp);
                if (o == ExifOrientation.Normal)
                {
                    var n = (ix1 - ix0 + 1) * bpp;
                    for (var sy = iy0; sy <= iy1; sy++)
                        src.Slice(((sy - ty0) * tw + ix0 - tx0) * bpp, n)
                            .CopyTo(destination.Slice((sy - y) * stride + (ix0 - x) * bpp, n));
                    continue;
                }
                for (var sy = iy0; sy <= iy1; sy++)
                for (var sx = ix0; sx <= ix1; sx++)
                {
                    var (dx, dy) = ToDisplay(o, sx, sy, sw, sh);
                    src.Slice(((sy - ty0) * tw + sx - tx0) * bpp, bpp)
                        .CopyTo(destination.Slice((dy - y) * stride + (dx - x) * bpp, bpp));
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>Packed copy of a rectangle; see <see cref="ReadRegion(int,int,int,int,int,Span{byte},int)"/>.</summary>
    public byte[] ReadRegion(int level, int x, int y, int width, int height)
    {
        var data = new byte[(long)width * height * Info.BytesPerPixel];
        ReadRegion(level, x, y, width, height, data);
        return data;
    }

    /// <summary>Tile (<paramref name="column"/>, <paramref name="row"/>) of the <see cref="PyramidInfo.TileSize"/> grid in
    /// display orientation; edge tiles are smaller. Returns its rectangle too.</summary>
    public (byte[] Pixels, int X, int Y, int Width, int Height) ReadTile(int level, int column, int row)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(level, Info.Levels.Count);
        var lv = Info.Levels[level];
        var tile = Info.TileSize;
        int x = column * tile, y = row * tile;
        if (column < 0 || row < 0 || x >= lv.Width || y >= lv.Height) throw new ArgumentOutOfRangeException(nameof(column));
        int w = Math.Min(tile, lv.Width - x), h = Math.Min(tile, lv.Height - y);
        return (ReadRegion(level, x, y, w, h), x, y, w, h);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _payload.Dispose();
    }

    private void DecodeTile(int level, int index, Span<byte> destination, int tileWidth)
    {
        var (offset, length, encoding) = _tiles[level][index];
        var encoded = ArrayPool<byte>.Shared.Rent(length);
        try
        {
            if (!_payload.TryRead(offset, encoded.AsSpan(0, length)))
                throw new PyramidCorruptException("Pyramid tile data is damaged or unreadable.");
            TileCodec.Decode(encoded.AsSpan(0, length), encoding, destination, tileWidth, Info.Channels, Info.BytesPerSample);
        }
        catch (InvalidDataException e)
        {
            throw new PyramidCorruptException(e.Message, e);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(encoded);
        }
    }

    /// <summary>Stored pixel shown at display pixel (x, y); <paramref name="sw"/>, <paramref name="sh"/> = stored size.</summary>
    internal static (int X, int Y) ToStored(ExifOrientation o, int x, int y, int sw, int sh) => o switch
    {
        ExifOrientation.Normal => (x, y),
        ExifOrientation.FlipHorizontal => (sw - 1 - x, y),
        ExifOrientation.Rotate180 => (sw - 1 - x, sh - 1 - y),
        ExifOrientation.FlipVertical => (x, sh - 1 - y),
        ExifOrientation.Transpose => (y, x),
        ExifOrientation.Rotate90 => (y, sh - 1 - x),
        ExifOrientation.Transverse => (sw - 1 - y, sh - 1 - x),
        ExifOrientation.Rotate270 => (sw - 1 - y, x),
        _ => throw new ArgumentOutOfRangeException(nameof(o)),
    };

    /// <summary>Display position of stored pixel (x, y).</summary>
    internal static (int X, int Y) ToDisplay(ExifOrientation o, int x, int y, int sw, int sh) => o switch
    {
        ExifOrientation.Normal => (x, y),
        ExifOrientation.FlipHorizontal => (sw - 1 - x, y),
        ExifOrientation.Rotate180 => (sw - 1 - x, sh - 1 - y),
        ExifOrientation.FlipVertical => (x, sh - 1 - y),
        ExifOrientation.Transpose => (y, x),
        ExifOrientation.Rotate90 => (sh - 1 - y, x),
        ExifOrientation.Transverse => (sh - 1 - y, sw - 1 - x),
        ExifOrientation.Rotate270 => (y, sw - 1 - x),
        _ => throw new ArgumentOutOfRangeException(nameof(o)),
    };

    private static (PyramidInfo, (long, int, TileEncoding)[][]) ReadStructure(IPayload payload)
    {
        var length = payload.Length;
        if (length < PyramidFormat.FixedHeaderLength + PyramidFormat.TrailerLength) throw PyramidFormat.Bad("too short");
        var fixedHeader = new byte[PyramidFormat.FixedHeaderLength];
        Read(payload, 0, fixedHeader);
        var (partial, iccLength, levelCount) = PyramidFormat.ParseFixedHeader(fixedHeader);
        var profile = SourceColorProfile.AssumedSrgb;
        if (iccLength > 0)
        {
            if (PyramidFormat.FixedHeaderLength + iccLength > length) throw PyramidFormat.Bad("ICC length");
            var icc = new byte[iccLength];
            Read(payload, PyramidFormat.FixedHeaderLength, icc);
            profile = SourceColorProfile.Embedded(icc);
        }
        var info = partial.WithProfile(profile);

        var trailer = new byte[PyramidFormat.TrailerLength];
        Read(payload, length - PyramidFormat.TrailerLength, trailer);
        if (!trailer.AsSpan(16).SequenceEqual(PyramidFormat.TrailerMagic)) throw PyramidFormat.Bad("trailer magic");
        var indexOffset = BinaryPrimitives.ReadInt64LittleEndian(trailer);
        var indexLength = BinaryPrimitives.ReadInt32LittleEndian(trailer.AsSpan(8));
        if (indexLength != PyramidFormat.IndexLength(info) || indexOffset + indexLength != length - PyramidFormat.TrailerLength
            || indexOffset < PyramidFormat.HeaderLength(info))
            throw PyramidFormat.Bad("index position");
        var index = new byte[indexLength];
        Read(payload, indexOffset, index);

        var tiles = new (long, int, TileEncoding)[levelCount][];
        var at = 0;
        var maxTile = info.TileSize * info.TileSize * info.BytesPerPixel;
        for (var k = 0; k < levelCount; k++)
        {
            var (w, h) = info.StoredLevels[k];
            if (BinaryPrimitives.ReadInt32LittleEndian(index.AsSpan(at)) != w
                || BinaryPrimitives.ReadInt32LittleEndian(index.AsSpan(at + 4)) != h)
                throw PyramidFormat.Bad("level size");
            at += PyramidFormat.IndexLevelLength;
            var count = PyramidFormat.TilesAcross(w) * PyramidFormat.TilesAcross(h);
            var level = new (long, int, TileEncoding)[count];
            for (var i = 0; i < count; i++, at += PyramidFormat.IndexTileLength)
            {
                var s = index.AsSpan(at);
                var offset = BinaryPrimitives.ReadInt64LittleEndian(s);
                var len = BinaryPrimitives.ReadInt32LittleEndian(s[8..]);
                var enc = (TileEncoding)s[12];
                if (len <= 0 || len > maxTile || offset < PyramidFormat.HeaderLength(info) || offset + len > indexOffset
                    || enc is not (TileEncoding.Raw or TileEncoding.DeltaDeflate))
                    throw PyramidFormat.Bad("tile entry");
                level[i] = (offset, len, enc);
            }
            tiles[k] = level;
        }
        return (info, tiles);
    }

    private static void Read(IPayload payload, long offset, Span<byte> destination)
    {
        if (!payload.TryRead(offset, destination)) throw new PyramidCorruptException("Pyramid data is damaged or unreadable.");
    }

    private sealed class EntryPayload(CacheEntryReader entry) : IPayload
    {
        public long Length => entry.Length;
        public bool TryRead(long offset, Span<byte> destination) => entry.TryRead(offset, destination);
        public void Dispose() => entry.Dispose();
    }

    internal sealed class MemoryPayload(byte[] data) : IPayload
    {
        public long Length => data.LongLength;

        public bool TryRead(long offset, Span<byte> destination)
        {
            data.AsSpan((int)offset, destination.Length).CopyTo(destination);
            return true;
        }

        public void Dispose() { }
    }
}
