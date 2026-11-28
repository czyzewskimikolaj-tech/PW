using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace PhotoWeaving.Imaging.Export;

/// <summary>
/// Pixel conversions of one target: optional flattening onto the background and optional working space → profile
/// conversion, then quantisation to the file's unpremultiplied 8- or 16-bit samples (3 channels when flattened, else 4).
/// </summary>
internal sealed class RowEncoder
{
    private readonly bool _masterFloat;
    private readonly float _bgR, _bgG, _bgB;
    private readonly bool _flatten;
    private readonly RgbConverter? _converter;

    public RowEncoder(TilePixelFormat master, ExportBackground? background, RgbConverter? converter, int bits)
    {
        _masterFloat = master == TilePixelFormat.RgbaF32Premultiplied;
        _flatten = background is not null;
        if (background is { } bg)
        {
            _bgR = (float)Math.Clamp(bg.R, 0, 1);
            _bgG = (float)Math.Clamp(bg.G, 0, 1);
            _bgB = (float)Math.Clamp(bg.B, 0, 1);
        }

        _converter = converter;
        Bits = bits;
        Channels = _flatten ? 3 : 4;
    }

    public int Bits { get; }

    public int Channels { get; }

    public int OutputBytesPerPixel => Channels * Bits / 8;

    /// <summary>Master row (premultiplied) → file samples.</summary>
    public void Encode(ReadOnlySpan<byte> masterRow, Span<byte> output, int width)
    {
        if (!_masterFloat && Bits == 8 && !_flatten && _converter is null)
        {
            UnpremultiplyBytes(masterRow, output, width);
            return;
        }

        var f = _masterFloat ? MemoryMarshal.Cast<byte, float>(masterRow) : default;
        for (int x = 0; x < width; x++)
        {
            var (r, g, b, a) = Read(masterRow, f, x);
            Flatten(ref r, ref g, ref b, ref a);
            Unpremultiply(ref r, ref g, ref b, a);
            _converter?.Convert(ref r, ref g, ref b);
            Write(output, x, r, g, b, a);
        }
    }

    /// <summary>Master row → premultiplied RGBA float after flattening and conversion (input of the downscaler).</summary>
    public void ToPremultipliedFloat(ReadOnlySpan<byte> masterRow, Span<float> output, int width)
    {
        var f = _masterFloat ? MemoryMarshal.Cast<byte, float>(masterRow) : default;
        for (int x = 0; x < width; x++)
        {
            var (r, g, b, a) = Read(masterRow, f, x);
            Flatten(ref r, ref g, ref b, ref a);
            if (_converter is not null)
            {
                Unpremultiply(ref r, ref g, ref b, a);
                _converter.Convert(ref r, ref g, ref b);
                r *= a;
                g *= a;
                b *= a;
            }

            output[x * 4] = r;
            output[x * 4 + 1] = g;
            output[x * 4 + 2] = b;
            output[x * 4 + 3] = a;
        }
    }

    /// <summary>Premultiplied RGBA (already flattened and converted) → file samples.</summary>
    public void Quantize(ReadOnlySpan<double> premultiplied, Span<byte> output, int width)
    {
        for (int x = 0; x < width; x++)
        {
            float r = (float)premultiplied[x * 4], g = (float)premultiplied[x * 4 + 1], b = (float)premultiplied[x * 4 + 2];
            float a = Math.Clamp((float)premultiplied[x * 4 + 3], 0f, 1f);
            Unpremultiply(ref r, ref g, ref b, a);
            Write(output, x, r, g, b, a);
        }
    }

    private (float R, float G, float B, float A) Read(ReadOnlySpan<byte> bytes, ReadOnlySpan<float> f, int x)
    {
        if (_masterFloat) return (f[x * 4], f[x * 4 + 1], f[x * 4 + 2], Math.Clamp(f[x * 4 + 3], 0f, 1f));
        return (bytes[x * 4] * (1f / 255f), bytes[x * 4 + 1] * (1f / 255f), bytes[x * 4 + 2] * (1f / 255f), bytes[x * 4 + 3] * (1f / 255f));
    }

    private void Flatten(ref float r, ref float g, ref float b, ref float a)
    {
        if (!_flatten) return;
        float k = 1f - a;
        r += _bgR * k;
        g += _bgG * k;
        b += _bgB * k;
        a = 1f;
    }

    private static void Unpremultiply(ref float r, ref float g, ref float b, float a)
    {
        if (a > 0f)
        {
            float inv = 1f / a;
            r = Math.Clamp(r * inv, 0f, 1f);
            g = Math.Clamp(g * inv, 0f, 1f);
            b = Math.Clamp(b * inv, 0f, 1f);
        }
        else
        {
            r = g = b = 0f;
        }
    }

    private void Write(Span<byte> output, int x, float r, float g, float b, float a)
    {
        int ch = Channels;
        if (Bits == 8)
        {
            int o = x * ch;
            output[o] = Q8(r);
            output[o + 1] = Q8(g);
            output[o + 2] = Q8(b);
            if (ch == 4) output[o + 3] = Q8(a);
        }
        else
        {
            var o = output[(x * ch * 2)..];
            BinaryPrimitives.WriteUInt16LittleEndian(o, Q16(r));
            BinaryPrimitives.WriteUInt16LittleEndian(o[2..], Q16(g));
            BinaryPrimitives.WriteUInt16LittleEndian(o[4..], Q16(b));
            if (ch == 4) BinaryPrimitives.WriteUInt16LittleEndian(o[6..], Q16(a));
        }
    }

    private static void UnpremultiplyBytes(ReadOnlySpan<byte> src, Span<byte> dst, int width)
    {
        for (int x = 0; x < width; x++)
        {
            int o = x * 4;
            int a = src[o + 3];
            dst[o + 3] = (byte)a;
            for (int c = 0; c < 3; c++)
            {
                int p = src[o + c];
                dst[o + c] = (byte)(a == 255 ? p : a == 0 ? 0 : Math.Min(255, (p * 255 + a / 2) / a));
            }
        }
    }

    private static byte Q8(float v) => (byte)Math.Clamp((int)(v * 255f + 0.5f), 0, 255);

    private static ushort Q16(float v) => (ushort)Math.Clamp((int)(v * 65535f + 0.5f), 0, 65535);
}
