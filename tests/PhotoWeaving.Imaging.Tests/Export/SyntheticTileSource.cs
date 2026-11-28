using System.Runtime.InteropServices;
using PhotoWeaving.Core.Geometry;
using PhotoWeaving.Core.Model;
using PhotoWeaving.Imaging.Export;

namespace PhotoWeaving.Imaging.Tests.Export;

/// <summary>
/// Deterministic test source: smooth gradients plus a fine ramp (16-bit steps that are not multiples of 257) and an alpha
/// field with fully transparent, partial and opaque areas. Counts calls and rendered pixels; can fail or cancel at a call.
/// </summary>
internal sealed class SyntheticTileSource(int width, int height, TilePixelFormat format,
    WorkingColorSpace colorSpace = WorkingColorSpace.Srgb, bool alpha = true) : ITileSource
{
    private long _calls, _pixels;

    public int Width => width;

    public int Height => height;

    public int TileSize => 1024;

    public TilePixelFormat PixelFormat => format;

    public WorkingColorSpace ColorSpace => colorSpace;

    public long Calls => Interlocked.Read(ref _calls);

    public long Pixels => Interlocked.Read(ref _pixels);

    /// <summary>Called with the 1-based call number before rendering; may throw or cancel.</summary>
    public Action<long>? OnCall { get; init; }

    /// <summary>Cheap integer-only content for the large RAM tests.</summary>
    public bool Cheap { get; init; }

    public void RenderTile(TileRect rect, Span<byte> destination, int strideBytes, CancellationToken cancellationToken)
    {
        long n = Interlocked.Increment(ref _calls);
        OnCall?.Invoke(n);
        Assert.InRange(rect.Width, 1, TileSize);
        Assert.InRange(rect.Height, 1, TileSize);
        Interlocked.Add(ref _pixels, rect.Area);
        for (int y = 0; y < rect.Height; y++)
        {
            var row = destination.Slice(y * strideBytes, rect.Width * (format == TilePixelFormat.RgbaF32Premultiplied ? 16 : 4));
            if (format == TilePixelFormat.RgbaF32Premultiplied)
            {
                var f = MemoryMarshal.Cast<byte, float>(row);
                for (int x = 0; x < rect.Width; x++)
                {
                    var (r, g, b, a) = PremultipliedF(rect.X + x, rect.Y + y);
                    f[x * 4] = r;
                    f[x * 4 + 1] = g;
                    f[x * 4 + 2] = b;
                    f[x * 4 + 3] = a;
                }
            }
            else
            {
                for (int x = 0; x < rect.Width; x++)
                {
                    var (r, g, b, a) = Premultiplied8(rect.X + x, rect.Y + y);
                    row[x * 4] = r;
                    row[x * 4 + 1] = g;
                    row[x * 4 + 2] = b;
                    row[x * 4 + 3] = a;
                }
            }
        }
    }

    /// <summary>Unpremultiplied colour 0–1 and alpha 0–1.</summary>
    public (float R, float G, float B, float A) Straight(int x, int y)
    {
        if (Cheap)
        {
            // gradients plus hash noise, so deflate/JPEG work on photo-like entropy, not on flat runs
            uint h = (uint)(x * 73856093) ^ (uint)(y * 19349663);
            h ^= h >> 13;
            h *= 0x5bd1e995;
            h ^= h >> 15;
            float n = (h & 255) * (1f / 255f / 24f);
            float cr = (x & 1023) / 1100f + n, cg = (y & 1023) / 1100f + n, cb = ((x + y) & 2047) / 2200f + n;
            return (cr, cg, cb, alpha ? (((x >> 6) + (y >> 6)) & 3) / 3f : 1f);
        }

        float r = (float)x / Math.Max(1, width - 1);
        float g = (float)y / Math.Max(1, height - 1);
        float b = 0.5f + 0.35f * MathF.Sin((x + 2 * y) / 97f) + ((x * 7 + y * 3) % 61) / 65535f * 50f;
        float a = 1f;
        if (alpha)
        {
            float field = 0.5f + 0.7f * MathF.Cos(x / 211f) * MathF.Sin(y / 157f);
            a = Math.Clamp(field, 0f, 1f);
        }

        return (r, g, Math.Clamp(b, 0f, 1f), a);
    }

    public (float R, float G, float B, float A) PremultipliedF(int x, int y)
    {
        var (r, g, b, a) = Straight(x, y);
        return (r * a, g * a, b * a, a);
    }

    public (byte R, byte G, byte B, byte A) Premultiplied8(int x, int y)
    {
        var (r, g, b, a) = Straight(x, y);
        int a8 = (int)MathF.Round(a * 255f);
        byte P(float v) => (byte)(((int)MathF.Round(v * 255f) * a8 + 127) / 255);
        return (P(r), P(g), P(b), (byte)a8);
    }
}
