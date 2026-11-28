using System.Buffers.Binary;
using System.Security.Cryptography;

namespace PhotoWeaving.Imaging.Import;

/// <summary>Pixel layout of <see cref="ProxyImage.Pixels"/>.</summary>
public enum ProxyPixelFormat
{
    /// <summary>
    /// 4 bytes per pixel in memory order R, G, B, A; colour premultiplied by alpha (R, G, B ≤ A); rows top to bottom,
    /// no padding. Same layout as Skia <c>Rgba8888</c> with <c>Premul</c> alpha.
    /// </summary>
    Rgba8888Premultiplied = 1,
}

/// <summary>
/// Downscaled copy of a source for editing: longer side at most <see cref="SourceImporter.ProxyLongSidePx"/>,
/// EXIF orientation applied, alpha kept, colour still in the source's profile (<see cref="Profile"/>).
/// Immutable; <see cref="ToBytes"/>/<see cref="FromBytes"/> are a lossless round trip for the cache.
/// </summary>
public sealed class ProxyImage
{
    public const int BytesPerPixel = 4;

    private static ReadOnlySpan<byte> Magic => "PWPROXY\0"u8;
    private const int Version = 1;
    private const int HeaderLength = 8 + 4 * 8;
    private const int HashLength = 32;

    private readonly byte[] _pixels;

    /// <param name="pixels">Width × height × 4 bytes in <see cref="ProxyPixelFormat.Rgba8888Premultiplied"/>; the
    /// instance takes ownership of the array.</param>
    /// <param name="sourceWidthPx">Source size after orientation (<see cref="SourceInfo.WidthPx"/>).</param>
    public ProxyImage(int width, int height, byte[] pixels, SourceColorProfile profile, int sourceWidthPx, int sourceHeightPx)
    {
        ArgumentNullException.ThrowIfNull(pixels);
        ArgumentNullException.ThrowIfNull(profile);
        if (width <= 0 || height <= 0) throw new ArgumentOutOfRangeException(nameof(width), "Proxy size must be positive.");
        if (sourceWidthPx < width || sourceHeightPx < height)
            throw new ArgumentOutOfRangeException(nameof(sourceWidthPx), "A proxy is never larger than its source.");
        if (pixels.LongLength != (long)width * height * BytesPerPixel)
            throw new ArgumentException("Pixel buffer length does not match width × height × 4.", nameof(pixels));
        Width = width;
        Height = height;
        _pixels = pixels;
        Profile = profile;
        SourceWidthPx = sourceWidthPx;
        SourceHeightPx = sourceHeightPx;
    }

    public int Width { get; }
    public int Height { get; }
    public ProxyPixelFormat PixelFormat => ProxyPixelFormat.Rgba8888Premultiplied;
    public int RowBytes => Width * BytesPerPixel;
    public ReadOnlyMemory<byte> Pixels => _pixels;
    public SourceColorProfile Profile { get; }
    public int SourceWidthPx { get; }
    public int SourceHeightPx { get; }

    /// <summary>Proxy pixels per source pixel (≤ 1).</summary>
    public double Scale => (double)Math.Max(Width, Height) / Math.Max(SourceWidthPx, SourceHeightPx);

    /// <summary>Length of <see cref="ToBytes"/>.</summary>
    public long SerializedLength => HeaderLength + Profile.IccBytes.Length + _pixels.LongLength + HashLength;

    /// <summary>
    /// Lossless serialisation: header (magic, version, format, sizes, profile kind), ICC bytes, raw pixels, SHA-256 of
    /// everything before it. All integers little-endian.
    /// </summary>
    public void WriteTo(Stream output)
    {
        ArgumentNullException.ThrowIfNull(output);
        var icc = Profile.IccBytes.Span;
        Span<byte> header = stackalloc byte[HeaderLength];
        Magic.CopyTo(header);
        var fields = header[8..];
        BinaryPrimitives.WriteInt32LittleEndian(fields[0..], Version);
        BinaryPrimitives.WriteInt32LittleEndian(fields[4..], (int)PixelFormat);
        BinaryPrimitives.WriteInt32LittleEndian(fields[8..], Width);
        BinaryPrimitives.WriteInt32LittleEndian(fields[12..], Height);
        BinaryPrimitives.WriteInt32LittleEndian(fields[16..], SourceWidthPx);
        BinaryPrimitives.WriteInt32LittleEndian(fields[20..], SourceHeightPx);
        BinaryPrimitives.WriteInt32LittleEndian(fields[24..], Profile.IsEmbedded ? 1 : 0);
        BinaryPrimitives.WriteInt32LittleEndian(fields[28..], icc.Length);

        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        sha.AppendData(header);
        sha.AppendData(icc);
        sha.AppendData(_pixels);
        Span<byte> hash = stackalloc byte[HashLength];
        sha.GetHashAndReset(hash);

        output.Write(header);
        output.Write(icc);
        output.Write(_pixels);
        output.Write(hash);
    }

    public byte[] ToBytes()
    {
        var buffer = new byte[SerializedLength];
        using var stream = new MemoryStream(buffer, writable: true);
        WriteTo(stream);
        return buffer;
    }

    /// <summary>Reads <see cref="ToBytes"/> output.</summary>
    /// <exception cref="InvalidDataException">Not a proxy, unknown version, truncated or damaged (hash mismatch).</exception>
    public static ProxyImage FromBytes(ReadOnlySpan<byte> data)
    {
        if (data.Length < HeaderLength + HashLength || !data[..8].SequenceEqual(Magic))
            throw new InvalidDataException("Not a proxy image.");
        var fields = data[8..HeaderLength];
        var version = BinaryPrimitives.ReadInt32LittleEndian(fields[0..]);
        if (version != Version) throw new InvalidDataException($"Unsupported proxy version {version}.");
        var format = BinaryPrimitives.ReadInt32LittleEndian(fields[4..]);
        if (format != (int)ProxyPixelFormat.Rgba8888Premultiplied)
            throw new InvalidDataException($"Unsupported proxy pixel format {format}.");
        var width = BinaryPrimitives.ReadInt32LittleEndian(fields[8..]);
        var height = BinaryPrimitives.ReadInt32LittleEndian(fields[12..]);
        var sourceWidth = BinaryPrimitives.ReadInt32LittleEndian(fields[16..]);
        var sourceHeight = BinaryPrimitives.ReadInt32LittleEndian(fields[20..]);
        var embedded = BinaryPrimitives.ReadInt32LittleEndian(fields[24..]);
        var iccLength = BinaryPrimitives.ReadInt32LittleEndian(fields[28..]);
        if (width <= 0 || height <= 0 || sourceWidth < width || sourceHeight < height || iccLength < 0
            || embedded is not (0 or 1) || (embedded == 1) != (iccLength > 0))
            throw new InvalidDataException("Proxy header is damaged.");
        var pixelLength = (long)width * height * BytesPerPixel;
        if (HeaderLength + (long)iccLength + pixelLength + HashLength != data.Length)
            throw new InvalidDataException("Proxy data is truncated or has trailing bytes.");

        var bodyLength = data.Length - HashLength;
        Span<byte> hash = stackalloc byte[HashLength];
        SHA256.HashData(data[..bodyLength], hash);
        if (!hash.SequenceEqual(data[bodyLength..]))
            throw new InvalidDataException("Proxy data is damaged (checksum mismatch).");

        var icc = data.Slice(HeaderLength, iccLength);
        var profile = iccLength > 0 ? SourceColorProfile.Embedded(icc) : SourceColorProfile.AssumedSrgb;
        var pixels = data.Slice(HeaderLength + iccLength, (int)pixelLength).ToArray();
        return new ProxyImage(width, height, pixels, profile, sourceWidth, sourceHeight);
    }
}
