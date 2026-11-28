using System.Runtime.InteropServices;
using PhotoWeaving.Core.Geometry;
using PhotoWeaving.Core.Model;
using PhotoWeaving.Render.Shader;
using PhotoWeaving.Render.Sources;
using SkiaSharp;

namespace PhotoWeaving.Render.Tiles;

/// <summary>
/// The part of a source image a tile samples, as a Skia image for the shader: RGBA float32, premultiplied encoded
/// values clamped like the reference sampler (alpha to [0, 1], colour to [0, alpha]), no colour space. The rectangle
/// covers the tile grown by the shadow sampling reach and 1 output pixel, mapped to image pixels, plus 2 image pixels
/// for the bilinear taps, clipped to the image; where it meets the image edge, Skia's clamp equals the reference's.
/// </summary>
internal sealed class SourceCrop : IDisposable
{
    public const int FilterMargin = 2;

    /// <summary>
    /// Image coordinates reach the crop shifted by this many pixels, the crop's local translation being its origin plus
    /// the shift. Skia's bilinear stage takes <c>fract(t + 0.5)</c> of the crop coordinate t = u + shift − origin; with
    /// the integer origin + shift ≥ 1 the subtraction and the sum are exact, so a pixel samples the same bits whatever
    /// tile its crop was read for. With origin 0 and no shift, u + 0.5 rounds where it crosses a power of 2.
    /// </summary>
    public const int CoordinateShift = 1;

    public SKImage Image { get; }
    public int X { get; }
    public int Y { get; }

    /// <summary>Every texel has alpha 1: bilinear taps inside the crop sample alpha 1 exactly.</summary>
    public bool Opaque { get; }

    private SourceCrop(SKImage image, int x, int y, bool opaque)
    {
        Image = image;
        X = x;
        Y = y;
        Opaque = opaque;
    }

    public int Width => Image.Width;
    public int Height => Image.Height;

    public static (int X, int Y, int Width, int Height) RegionFor(SourceSlot source, PixelFrame frame, TileRect tile, double reachPx)
    {
        var img = source.Image;
        double x0 = tile.X - reachPx - frame.CentreX, x1 = tile.X + tile.Width + reachPx - frame.CentreX;
        double y0 = tile.Y - reachPx - frame.CentreY, y1 = tile.Y + tile.Height + reachPx - frame.CentreY;
        double uMin = double.PositiveInfinity, uMax = double.NegativeInfinity, vMin = double.PositiveInfinity, vMax = double.NegativeInfinity;
        foreach (var (x, y) in new[] { (x0, y0), (x1, y0), (x0, y1), (x1, y1) })
        {
            var (sx, sy) = source.CentredToModel.Apply(x, y);
            double u = sx / img.ScaleX, v = sy / img.ScaleY;
            (uMin, uMax, vMin, vMax) = (Math.Min(uMin, u), Math.Max(uMax, u), Math.Min(vMin, v), Math.Max(vMax, v));
        }
        var left = (int)Math.Clamp(Math.Floor(uMin) - FilterMargin, 0, img.Width - 1);
        var top = (int)Math.Clamp(Math.Floor(vMin) - FilterMargin, 0, img.Height - 1);
        var right = (int)Math.Clamp(Math.Ceiling(uMax) + FilterMargin, left + 1, img.Width);
        var bottom = (int)Math.Clamp(Math.Ceiling(vMax) + FilterMargin, top + 1, img.Height);
        return (left, top, right - left, bottom - top);
    }

    public static SourceCrop Read(ISourceImage image, (int X, int Y, int Width, int Height) r)
    {
        var bpp = SourceImages.BytesPerPixel(image.SampleType);
        var stride = r.Width * bpp;
        var raw = new byte[(long)stride * r.Height];
        image.ReadRegion(r.X, r.Y, r.Width, r.Height, raw, stride);
        var info = new SKImageInfo(r.Width, r.Height, SKColorType.RgbaF32, SKAlphaType.Premul);
        var pixels = new float[r.Width * r.Height * 4];
        var opaque = ToPremultipliedF32(image, raw, pixels);
        using var data = SKData.CreateCopy(MemoryMarshal.AsBytes(pixels.AsSpan()));
        var skImage = SKImage.FromPixels(info, data, info.RowBytes) ?? throw new InvalidOperationException("Source crop image failed.");
        return new SourceCrop(skImage, r.X, r.Y, opaque);
    }

    /// <summary>The whole image as a crop at origin (0, 0) (preview textures); disposing the crop disposes <paramref name="image"/>.</summary>
    internal static SourceCrop Whole(SKImage image, bool opaque) => new(image, 0, 0, opaque);

    /// <summary>
    /// Converts packed pixels of <paramref name="image"/> (<paramref name="raw"/>, its sample type and alpha mode) into
    /// premultiplied float RGBA clamped as the reference sampler: alpha to [0, 1], colour to [0, alpha]. Returns whether
    /// every alpha is 1.
    /// </summary>
    internal static bool ToPremultipliedF32(ISourceImage image, ReadOnlySpan<byte> raw, Span<float> pixels)
    {
        var bpp = SourceImages.BytesPerPixel(image.SampleType);
        var premultiplied = image.AlphaMode == SourceAlphaMode.Premultiplied;
        var opaque = true;
        var n = pixels.Length / 4;
        for (var i = 0; i < n; i++)
        {
            var px = raw.Slice(i * bpp, bpp);
            double cr, cg, cb, ca;
            switch (image.SampleType)
            {
                case SourceSampleType.UInt8:
                    (cr, cg, cb, ca) = (px[0] / 255.0, px[1] / 255.0, px[2] / 255.0, px[3] / 255.0);
                    break;
                case SourceSampleType.UInt16:
                    var u16 = MemoryMarshal.Cast<byte, ushort>(px);
                    (cr, cg, cb, ca) = (u16[0] / 65535.0, u16[1] / 65535.0, u16[2] / 65535.0, u16[3] / 65535.0);
                    break;
                default:
                    var f = MemoryMarshal.Cast<byte, float>(px);
                    (cr, cg, cb, ca) = (f[0], f[1], f[2], f[3]);
                    break;
            }
            ca = Math.Clamp(ca, 0, 1);
            opaque &= (float)ca == 1f;
            if (!premultiplied) (cr, cg, cb) = (cr * ca, cg * ca, cb * ca);
            pixels[4 * i] = (float)Math.Clamp(cr, 0, ca);
            pixels[4 * i + 1] = (float)Math.Clamp(cg, 0, ca);
            pixels[4 * i + 2] = (float)Math.Clamp(cb, 0, ca);
            pixels[4 * i + 3] = (float)ca;
        }
        return opaque;
    }

    public void Dispose() => Image.Dispose();
}
