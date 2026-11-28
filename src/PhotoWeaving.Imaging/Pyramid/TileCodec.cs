using System.Buffers;
using System.IO.Compression;

namespace PhotoWeaving.Imaging.Pyramid;

internal enum TileEncoding : byte
{
    /// <summary>Samples as they are.</summary>
    Raw = 0,
    /// <summary>Horizontal delta per channel (modulo 2^bits), 16-bit samples split into a low-byte and a high-byte
    /// plane, then Deflate. Lossless.</summary>
    DeltaDeflate = 1,
}

/// <summary>Lossless tile coding. A tile that does not shrink is stored raw, so a tile is never larger than raw.</summary>
internal static class TileCodec
{
    /// <summary>
    /// Encodes <paramref name="raw"/> (rows of <paramref name="width"/> pixels) into a rented buffer of at least
    /// <c>raw.Length</c> bytes. The caller returns <c>Buffer</c> to <see cref="ArrayPool{T}.Shared"/>.
    /// </summary>
    public static (byte[] Buffer, int Length, TileEncoding Encoding) Encode(ReadOnlySpan<byte> raw, int width, int channels,
        int bytesPerSample)
    {
        var filtered = ArrayPool<byte>.Shared.Rent(raw.Length);
        var output = ArrayPool<byte>.Shared.Rent(raw.Length);
        try
        {
            Filter(raw, filtered.AsSpan(0, raw.Length), width, channels, bytesPerSample);
            int length;
            try
            {
                // A fixed-size stream: output that would not fit (no gain over raw) throws NotSupportedException.
                using var target = new MemoryStream(output, 0, raw.Length, writable: true);
                using (var deflate = new DeflateStream(target, CompressionLevel.Fastest, leaveOpen: true))
                    deflate.Write(filtered, 0, raw.Length);
                length = (int)target.Position;
            }
            catch (NotSupportedException)
            {
                length = -1;
            }
            if (length < 0 || length >= raw.Length)
            {
                raw.CopyTo(output);
                return (output, raw.Length, TileEncoding.Raw);
            }
            return (output, length, TileEncoding.DeltaDeflate);
        }
        catch
        {
            ArrayPool<byte>.Shared.Return(output);
            throw;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(filtered);
        }
    }

    /// <summary>Decodes into <paramref name="destination"/> (exactly the raw tile length). Throws <see cref="InvalidDataException"/>.</summary>
    public static void Decode(ReadOnlySpan<byte> encoded, TileEncoding encoding, Span<byte> destination, int width, int channels,
        int bytesPerSample)
    {
        switch (encoding)
        {
            case TileEncoding.Raw:
                if (encoded.Length != destination.Length) throw PyramidFormat.Bad("raw tile length");
                encoded.CopyTo(destination);
                return;
            case TileEncoding.DeltaDeflate:
                var filtered = ArrayPool<byte>.Shared.Rent(destination.Length);
                try
                {
                    Inflate(encoded, filtered.AsSpan(0, destination.Length));
                    Unfilter(filtered.AsSpan(0, destination.Length), destination, width, channels, bytesPerSample);
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(filtered);
                }
                return;
            default:
                throw PyramidFormat.Bad("tile encoding");
        }
    }

    private static unsafe void Inflate(ReadOnlySpan<byte> encoded, Span<byte> destination)
    {
        fixed (byte* p = encoded)
        {
            using var source = new UnmanagedMemoryStream(p, encoded.Length);
            using var inflate = new DeflateStream(source, CompressionMode.Decompress);
            try
            {
                inflate.ReadExactly(destination);
                Span<byte> extra = stackalloc byte[1];
                if (inflate.Read(extra) != 0) throw PyramidFormat.Bad("tile longer than expected");
            }
            catch (EndOfStreamException e)
            {
                throw new InvalidDataException("Not a valid pyramid: tile shorter than expected.", e);
            }
        }
    }

    private static void Filter(ReadOnlySpan<byte> raw, Span<byte> filtered, int width, int channels, int bytesPerSample)
    {
        var rowSamples = width * channels;
        if (bytesPerSample == 1)
        {
            for (var row = 0; row < raw.Length; row += rowSamples)
            {
                var src = raw.Slice(row, rowSamples);
                var dst = filtered.Slice(row, rowSamples);
                src[..channels].CopyTo(dst);
                for (var i = channels; i < rowSamples; i++) dst[i] = (byte)(src[i] - src[i - channels]);
            }
            return;
        }
        // 16 bit: delta on samples, low bytes first half, high bytes second half.
        var samples = raw.Length / 2;
        var low = filtered[..samples];
        var high = filtered[samples..];
        for (var row = 0; row < samples; row += rowSamples)
        {
            for (var i = 0; i < rowSamples; i++)
            {
                var at = (row + i) * 2;
                var v = (ushort)(raw[at] | raw[at + 1] << 8);
                if (i >= channels)
                {
                    var p = (row + i - channels) * 2;
                    v = (ushort)(v - (ushort)(raw[p] | raw[p + 1] << 8));
                }
                low[row + i] = (byte)v;
                high[row + i] = (byte)(v >> 8);
            }
        }
    }

    private static void Unfilter(ReadOnlySpan<byte> filtered, Span<byte> raw, int width, int channels, int bytesPerSample)
    {
        var rowSamples = width * channels;
        if (bytesPerSample == 1)
        {
            for (var row = 0; row < raw.Length; row += rowSamples)
            {
                var src = filtered.Slice(row, rowSamples);
                var dst = raw.Slice(row, rowSamples);
                src[..channels].CopyTo(dst);
                for (var i = channels; i < rowSamples; i++) dst[i] = (byte)(src[i] + dst[i - channels]);
            }
            return;
        }
        var samples = raw.Length / 2;
        var low = filtered[..samples];
        var high = filtered[samples..];
        for (var row = 0; row < samples; row += rowSamples)
        {
            for (var i = 0; i < rowSamples; i++)
            {
                var v = (ushort)(low[row + i] | high[row + i] << 8);
                var at = (row + i) * 2;
                if (i >= channels)
                {
                    var p = at - channels * 2;
                    v = (ushort)(v + (ushort)(raw[p] | raw[p + 1] << 8));
                }
                raw[at] = (byte)v;
                raw[at + 1] = (byte)(v >> 8);
            }
        }
    }
}
