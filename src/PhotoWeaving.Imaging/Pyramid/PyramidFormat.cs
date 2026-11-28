using System.Buffers.Binary;
using PhotoWeaving.Imaging.Import;

namespace PhotoWeaving.Imaging.Pyramid;

/// <summary>One level of a pyramid in display orientation (EXIF orientation applied).</summary>
/// <param name="Index">0 = full resolution; level k is the source reduced 2^k times (sizes rounded up).</param>
/// <param name="IsPremultiplied">
/// Level 0 holds the decoded source samples unchanged (straight alpha). Higher levels hold colour premultiplied by
/// alpha (colour ≤ alpha). Without alpha both are the same.
/// </param>
public sealed record PyramidLevel(int Index, int Width, int Height, bool IsPremultiplied)
{
    public int Scale => 1 << Index;
    public int LongSidePx => Math.Max(Width, Height);
}

/// <summary>
/// Description of a tiled pyramid: pixel layout, colour profile and levels. Pixels are interleaved samples of
/// <see cref="Channels"/> channels (1 gray, 2 gray + alpha, 3 RGB, 4 RGBA), 8 bit, or 16 bit little-endian, rows top
/// to bottom without padding, in the source's colour profile (no conversion).
/// </summary>
public sealed class PyramidInfo
{
    internal PyramidInfo(int storedWidth, int storedHeight, ExifOrientation orientation, int bits, int channels,
        bool hasAlpha, int tileSize, SourceColorProfile profile)
    {
        StoredWidthPx = storedWidth;
        StoredHeightPx = storedHeight;
        Orientation = orientation;
        BitsPerChannel = bits;
        Channels = channels;
        HasAlpha = hasAlpha;
        TileSize = tileSize;
        Profile = profile;
        var stored = PyramidFormat.StoredLevelSizes(storedWidth, storedHeight, PyramidFormat.LevelCount(storedWidth, storedHeight));
        StoredLevels = stored;
        var swap = orientation >= ExifOrientation.Transpose;
        Levels = stored.Select((s, i) => new PyramidLevel(i, swap ? s.Height : s.Width, swap ? s.Width : s.Height, i > 0 && hasAlpha))
            .ToList();
    }

    /// <summary>Full-resolution size after orientation (= <see cref="SourceInfo.WidthPx"/>).</summary>
    public int WidthPx => Levels[0].Width;
    public int HeightPx => Levels[0].Height;
    public int StoredWidthPx { get; }
    public int StoredHeightPx { get; }
    public ExifOrientation Orientation { get; }
    /// <summary>8 or 16.</summary>
    public int BitsPerChannel { get; }
    public int Channels { get; }
    public bool HasAlpha { get; }
    public bool IsGrayscale => Channels <= 2;
    public int BytesPerSample => BitsPerChannel / 8;
    public int BytesPerPixel => Channels * BytesPerSample;
    /// <summary>Side of a stored tile in pixels; <see cref="PyramidReader.ReadTile"/> uses the same grid in display orientation.</summary>
    public int TileSize { get; }
    /// <summary>ICC profile of the source, byte for byte.</summary>
    public SourceColorProfile Profile { get; }
    public IReadOnlyList<PyramidLevel> Levels { get; }

    internal IReadOnlyList<(int Width, int Height)> StoredLevels { get; }

    internal PyramidInfo WithProfile(SourceColorProfile profile) =>
        new(StoredWidthPx, StoredHeightPx, Orientation, BitsPerChannel, Channels, HasAlpha, TileSize, profile);

    internal static PyramidInfo From(SourceInfo source) => new(source.StoredWidthPx, source.StoredHeightPx, source.Orientation,
        source.BitsPerChannel, (source.IsGrayscale ? 1 : 3) + (source.HasAlpha ? 1 : 0), source.HasAlpha,
        PyramidFormat.TileSize, source.Profile);
}

/// <summary>
/// Payload of a pyramid cache entry (little-endian). The cache writer is sequential, so the tile index comes last:
/// <code>
/// header   "PWPYRMD1" | u32 version | u32 headerLength | i32 storedWidth | i32 storedHeight | u8 orientation | u8 bits
///          | u8 channels | u8 flags (bit 0 alpha) | u32 tileSize | u32 levelCount | u32 iccLength | ICC bytes
/// tiles    encoded tiles (<see cref="TileCodec"/>), in build order
/// index    per level: i32 width | i32 height, then per tile (row-major, stored orientation): u64 offset | u32 length
///          | u8 codec | 3 B zero
/// trailer  u64 indexOffset | u32 indexLength | u32 tileCount | "PWPYEND1"
/// </code>
/// Tiles and levels are in stored orientation; the reader applies EXIF orientation. Integrity of the bytes is the
/// cache entry's job (CRC-32C per 64 KiB block); this layer checks structure only.
/// </summary>
internal static class PyramidFormat
{
    public const int Version = 1;
    public const int TileSize = 256;
    public const int FixedHeaderLength = 40;
    public const int IndexLevelLength = 8;
    public const int IndexTileLength = 16;
    public const int TrailerLength = 24;

    /// <summary>Cache key parameters: format version and tile size (a new format never reads an old entry).</summary>
    public const string KeyParameters = "pyramid-v1-t256";

    public static ReadOnlySpan<byte> HeaderMagic => "PWPYRMD1"u8;
    public static ReadOnlySpan<byte> TrailerMagic => "PWPYEND1"u8;

    /// <summary>
    /// Level 0 plus every halving whose longer side is still above the proxy (2560 px). Smaller levels would add
    /// nothing: up to proxy resolution the view uses the proxy.
    /// </summary>
    public static int LevelCount(int width, int height)
    {
        var count = 1;
        long w = width, h = height;
        while (true)
        {
            w = (w + 1) / 2;
            h = (h + 1) / 2;
            if (Math.Max(w, h) <= SourceImporter.ProxyLongSidePx) return count;
            count++;
        }
    }

    public static IReadOnlyList<(int Width, int Height)> StoredLevelSizes(int width, int height, int levels)
    {
        var sizes = new (int, int)[levels];
        for (var k = 0; k < levels; k++)
        {
            sizes[k] = (width, height);
            width = (width + 1) / 2;
            height = (height + 1) / 2;
        }
        return sizes;
    }

    public static int TilesAcross(int size) => (size + TileSize - 1) / TileSize;

    public static int HeaderLength(PyramidInfo info) => FixedHeaderLength + info.Profile.IccBytes.Length;

    public static long IndexLength(PyramidInfo info)
    {
        long length = 0;
        foreach (var (w, h) in info.StoredLevels)
            length += IndexLevelLength + (long)IndexTileLength * TilesAcross(w) * TilesAcross(h);
        return length;
    }

    /// <summary>
    /// Exact payload size when every tile is stored raw; tiles are never stored larger than raw, so this is an upper
    /// bound of the real payload and the reservation a build never exceeds.
    /// </summary>
    public static long MaxPayloadBytes(PyramidInfo info)
    {
        long pixels = 0;
        foreach (var (w, h) in info.StoredLevels) pixels += (long)w * h;
        return HeaderLength(info) + pixels * info.BytesPerPixel + IndexLength(info) + TrailerLength;
    }

    public static byte[] BuildHeader(PyramidInfo info)
    {
        var icc = info.Profile.IccBytes.Span;
        var header = new byte[FixedHeaderLength + icc.Length];
        var s = header.AsSpan();
        HeaderMagic.CopyTo(s);
        BinaryPrimitives.WriteUInt32LittleEndian(s[8..], Version);
        BinaryPrimitives.WriteUInt32LittleEndian(s[12..], (uint)header.Length);
        BinaryPrimitives.WriteInt32LittleEndian(s[16..], info.StoredWidthPx);
        BinaryPrimitives.WriteInt32LittleEndian(s[20..], info.StoredHeightPx);
        s[24] = (byte)info.Orientation;
        s[25] = (byte)info.BitsPerChannel;
        s[26] = (byte)info.Channels;
        s[27] = (byte)(info.HasAlpha ? 1 : 0);
        BinaryPrimitives.WriteUInt32LittleEndian(s[28..], (uint)info.TileSize);
        BinaryPrimitives.WriteUInt32LittleEndian(s[32..], (uint)info.Levels.Count);
        BinaryPrimitives.WriteUInt32LittleEndian(s[36..], (uint)icc.Length);
        icc.CopyTo(s[FixedHeaderLength..]);
        return header;
    }

    /// <summary>Parses the fixed header; returns the ICC length to read next. Throws <see cref="InvalidDataException"/>.</summary>
    public static (PyramidInfo Partial, int IccLength, int LevelCount) ParseFixedHeader(ReadOnlySpan<byte> s)
    {
        if (s.Length < FixedHeaderLength || !s[..8].SequenceEqual(HeaderMagic)) throw Bad("header magic");
        if (BinaryPrimitives.ReadUInt32LittleEndian(s[8..]) != Version) throw Bad("version");
        var w = BinaryPrimitives.ReadInt32LittleEndian(s[16..]);
        var h = BinaryPrimitives.ReadInt32LittleEndian(s[20..]);
        var orientation = s[24];
        var bits = s[25];
        var channels = s[26];
        var alpha = (s[27] & 1) != 0;
        var tile = BinaryPrimitives.ReadUInt32LittleEndian(s[28..]);
        var levels = BinaryPrimitives.ReadUInt32LittleEndian(s[32..]);
        var icc = BinaryPrimitives.ReadUInt32LittleEndian(s[36..]);
        if (w <= 0 || h <= 0 || orientation is < 1 or > 8 || bits is not (8 or 16) || channels is < 1 or > 4
            || alpha != (channels is 2 or 4) || tile != TileSize || icc > 64 << 20
            || BinaryPrimitives.ReadUInt32LittleEndian(s[12..]) != FixedHeaderLength + icc)
            throw Bad("header fields");
        if (levels != LevelCount(w, h)) throw Bad("level count");
        var info = new PyramidInfo(w, h, (ExifOrientation)orientation, bits, channels, alpha, TileSize, SourceColorProfile.AssumedSrgb);
        return (info, (int)icc, (int)levels);
    }

    public static InvalidDataException Bad(string what) => new($"Not a valid pyramid: {what}.");
}
