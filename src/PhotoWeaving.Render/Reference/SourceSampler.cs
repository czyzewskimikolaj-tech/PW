using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using PhotoWeaving.Render.Sources;

namespace PhotoWeaving.Render.Reference;

/// <summary>Premultiplied RGBA in double precision (linear or encoded, as stated by the user).</summary>
public readonly record struct Rgba(double R, double G, double B, double A)
{
    public static readonly Rgba Transparent = new(0, 0, 0, 0);
    public Rgba Scale(double k) => new(R * k, G * k, B * k, A * k);
    public Rgba ScaleColor(double k) => new(R * k, G * k, B * k, A);
    public static Rgba operator +(Rgba x, Rgba y) => new(x.R + y.R, x.G + y.G, x.B + y.B, x.A + y.A);
}

/// <summary>
/// Reads an <see cref="ISourceImage"/> for one render call: blocks of <see cref="BlockSize"/>² pixels are fetched on
/// first use, converted to premultiplied encoded doubles and kept until the call ends (never the whole image unless the
/// tile needs it). Sampling follows the contract on <see cref="ISourceImage"/>. Thread-safe.
/// </summary>
internal sealed class SourceSampler
{
    public const int BlockSize = 64;

    private readonly ISourceImage _image;
    private readonly int _bytesPerPixel;
    private readonly int _blocksX;
    private readonly ConcurrentDictionary<int, Lazy<double[]>> _blocks = new();

    public SourceSampler(ISourceImage image)
    {
        _image = image;
        _bytesPerPixel = SourceImages.BytesPerPixel(image.SampleType);
        _blocksX = (image.Width + BlockSize - 1) / BlockSize;
    }

    /// <summary>Bilinear sample at source (model) pixel coordinates; premultiplied, encoded.</summary>
    public Rgba SampleEncoded(double sx, double sy)
    {
        var u = sx / _image.ScaleX - 0.5;
        var v = sy / _image.ScaleY - 0.5;
        var i0 = Math.Floor(u);
        var j0 = Math.Floor(v);
        var fx = u - i0;
        var fy = v - j0;
        var i = (int)Math.Clamp(i0, -1, _image.Width);
        var j = (int)Math.Clamp(j0, -1, _image.Height);
        var p00 = Fetch(i, j);
        var p10 = Fetch(i + 1, j);
        var p01 = Fetch(i, j + 1);
        var p11 = Fetch(i + 1, j + 1);
        double w00 = (1 - fx) * (1 - fy), w10 = fx * (1 - fy), w01 = (1 - fx) * fy, w11 = fx * fy;
        return new Rgba(
            w00 * p00.R + w10 * p10.R + w01 * p01.R + w11 * p11.R,
            w00 * p00.G + w10 * p10.G + w01 * p01.G + w11 * p11.G,
            w00 * p00.B + w10 * p10.B + w01 * p01.B + w11 * p11.B,
            w00 * p00.A + w10 * p10.A + w01 * p01.A + w11 * p11.A);
    }

    /// <summary>Pixel (i, j) clamped to the image, premultiplied encoded.</summary>
    private Rgba Fetch(int i, int j)
    {
        i = Math.Clamp(i, 0, _image.Width - 1);
        j = Math.Clamp(j, 0, _image.Height - 1);
        var bx = i / BlockSize;
        var by = j / BlockSize;
        var block = _blocks.GetOrAdd(by * _blocksX + bx, key => new Lazy<double[]>(() => LoadBlock(key % _blocksX, key / _blocksX))).Value;
        var o = ((j - by * BlockSize) * BlockSize + (i - bx * BlockSize)) * 4;
        return new Rgba(block[o], block[o + 1], block[o + 2], block[o + 3]);
    }

    private double[] LoadBlock(int bx, int by)
    {
        int x = bx * BlockSize, y = by * BlockSize;
        int w = Math.Min(BlockSize, _image.Width - x), h = Math.Min(BlockSize, _image.Height - y);
        var stride = w * _bytesPerPixel;
        var raw = new byte[stride * h];
        _image.ReadRegion(x, y, w, h, raw, stride);
        var result = new double[BlockSize * BlockSize * 4];
        var premultiplied = _image.AlphaMode == SourceAlphaMode.Premultiplied;
        for (var r = 0; r < h; r++)
            for (var c = 0; c < w; c++)
            {
                var px = raw.AsSpan(r * stride + c * _bytesPerPixel, _bytesPerPixel);
                var (cr, cg, cb, ca) = Decode(px);
                ca = Math.Clamp(ca, 0, 1);
                if (!premultiplied) (cr, cg, cb) = (cr * ca, cg * ca, cb * ca);
                var o = (r * BlockSize + c) * 4;
                result[o] = Math.Clamp(cr, 0, ca);
                result[o + 1] = Math.Clamp(cg, 0, ca);
                result[o + 2] = Math.Clamp(cb, 0, ca);
                result[o + 3] = ca;
            }
        return result;
    }

    private (double R, double G, double B, double A) Decode(ReadOnlySpan<byte> px)
    {
        switch (_image.SampleType)
        {
            case SourceSampleType.UInt8:
                return (px[0] / 255.0, px[1] / 255.0, px[2] / 255.0, px[3] / 255.0);
            case SourceSampleType.UInt16:
                return (U16(px, 0), U16(px, 1), U16(px, 2), U16(px, 3));
            default:
                return (F32(px, 0), F32(px, 1), F32(px, 2), F32(px, 3));
        }

        static double U16(ReadOnlySpan<byte> p, int k) => MemoryMarshal.Read<ushort>(p.Slice(2 * k)) / 65535.0;
        static double F32(ReadOnlySpan<byte> p, int k) => MemoryMarshal.Read<float>(p.Slice(4 * k));
    }
}
