using System.Buffers;
using System.Buffers.Binary;
using PhotoWeaving.Imaging.Import;
using PhotoWeaving.Imaging.Pyramid;

namespace PhotoWeaving.Export.Sources;

/// <summary>
/// Straight 16-bit samples of one tile in the source's own profile: 2 channels (gray, alpha) or 4 (R, G, B, A).
/// <see cref="Samples"/> is rented from the pool given to <see cref="IRawTiles.Read"/> and may be longer than
/// <c>Width × Height × Channels</c>; the reader of the tile returns it.
/// </summary>
internal readonly record struct RawTile(ushort[] Samples, int Channels, int Width, int Height);

/// <summary>Pixels of a source on a square tile grid, in display orientation, before colour conversion. Thread-safe.</summary>
internal interface IRawTiles
{
    int Width { get; }

    int Height { get; }

    int TileSize { get; }

    /// <summary>Tile (<paramref name="column"/>, <paramref name="row"/>); its samples come from <paramref name="buffers"/>.</summary>
    RawTile Read(int column, int row, TileBufferPool buffers);
}

/// <summary>Level 0 of a pyramid: the decoded source samples, straight alpha.</summary>
internal sealed class PyramidRawTiles(PyramidReader reader) : IRawTiles
{
    private readonly PyramidInfo _info = reader.Info;

    public int Width => _info.WidthPx;

    public int Height => _info.HeightPx;

    public int TileSize => _info.TileSize;

    public RawTile Read(int column, int row, TileBufferPool buffers)
    {
        var level = _info.Levels[0];
        var tile = _info.TileSize;
        int x = column * tile, y = row * tile;
        if (column < 0 || row < 0 || x >= level.Width || y >= level.Height) throw new ArgumentOutOfRangeException(nameof(column));
        int w = Math.Min(tile, level.Width - x), h = Math.Min(tile, level.Height - y);
        int ch = _info.Channels, n = w * h;
        var pixels = ArrayPool<byte>.Shared.Rent(n * _info.BytesPerPixel);
        try
        {
            reader.ReadRegion(0, x, y, w, h, pixels.AsSpan(0, n * _info.BytesPerPixel));
            var gray = _info.IsGrayscale;
            var outCh = gray ? 2 : 4;
            var result = buffers.Rent(n * outCh);
            var sixteen = _info.BitsPerChannel == 16;
            var colour = _info.HasAlpha ? ch - 1 : ch;
            for (var i = 0; i < n; i++)
            {
                var o = i * outCh;
                for (var c = 0; c < colour; c++) result[o + c] = Sample(pixels, i * ch + c, sixteen);
                result[o + outCh - 1] = _info.HasAlpha ? Sample(pixels, i * ch + colour, sixteen) : ushort.MaxValue;
            }

            return new RawTile(result, outCh, w, h);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(pixels);
        }

        static ushort Sample(byte[] p, int index, bool sixteen) =>
            sixteen ? BinaryPrimitives.ReadUInt16LittleEndian(p.AsSpan(index * 2)) : (ushort)(p[index] * 257);
    }
}

/// <summary>A proxy (8-bit premultiplied RGBA) cut into tiles and unpremultiplied to straight 16 bit.</summary>
internal sealed class ProxyRawTiles(ProxyImage proxy, int tileSize = 256) : IRawTiles
{
    public int Width => proxy.Width;

    public int Height => proxy.Height;

    public int TileSize => tileSize;

    public RawTile Read(int column, int row, TileBufferPool buffers)
    {
        int x0 = column * tileSize, y0 = row * tileSize;
        int w = Math.Min(tileSize, proxy.Width - x0), h = Math.Min(tileSize, proxy.Height - y0);
        var src = proxy.Pixels.Span;
        var result = buffers.Rent(w * h * 4);
        for (var y = 0; y < h; y++)
        {
            var s = src.Slice(((y0 + y) * proxy.Width + x0) * 4, w * 4);
            for (var x = 0; x < w; x++)
            {
                int a = s[4 * x + 3], o = (y * w + x) * 4;
                if (a == 0)
                {
                    result.AsSpan(o, 4).Clear();
                    continue;
                }

                for (var c = 0; c < 3; c++)
                    result[o + c] = (ushort)Math.Min(65535, (s[4 * x + c] * 65535 + a / 2) / a);
                result[o + 3] = (ushort)(a * 257);
            }
        }

        return new RawTile(result, 4, w, h);
    }
}
