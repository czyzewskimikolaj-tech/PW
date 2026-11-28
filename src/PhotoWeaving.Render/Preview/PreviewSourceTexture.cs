using System.Runtime.InteropServices;
using PhotoWeaving.Render.Sources;
using PhotoWeaving.Render.Tiles;
using SkiaSharp;

namespace PhotoWeaving.Render.Preview;

/// <summary>
/// A whole source image (proxy) as one shader texture of the preview: premultiplied encoded values clamped as
/// <see cref="SourceCrop"/>, RGBA half float (<see cref="SKColorType.RgbaF16"/>, 8 B/texel), no colour space. On a GPU
/// context the texture is uploaded once and the CPU copy freed. Converted in bands, so no full-size float buffer.
/// </summary>
internal sealed class PreviewSourceTexture : IDisposable
{
    private const int BandRows = 64;

    public ISourceImage Source { get; }

    /// <summary>The texture as a crop of the whole image (origin 0, 0) for <see cref="Shader.WeaveShader"/>.</summary>
    public SourceCrop Crop { get; }

    public long Bytes => (long)Crop.Width * Crop.Height * 8;

    private PreviewSourceTexture(ISourceImage source, SourceCrop crop) => (Source, Crop) = (source, crop);

    public static PreviewSourceTexture Create(ISourceImage source, GRContext? gpu)
    {
        ArgumentNullException.ThrowIfNull(source);
        int w = source.Width, h = source.Height;
        var info = new SKImageInfo(w, h, SKColorType.RgbaF16, SKAlphaType.Premul);
        var bitmap = new SKBitmap(info);
        var opaque = true;
        try
        {
            var bpp = SourceImages.BytesPerPixel(source.SampleType);
            var rows = Math.Min(BandRows, h);
            var raw = new byte[(long)w * bpp * rows];
            var floats = new float[w * 4 * rows];
            var dst = bitmap.GetPixelSpan();
            for (var y = 0; y < h; y += rows)
            {
                var n = Math.Min(rows, h - y);
                source.ReadRegion(0, y, w, n, raw.AsSpan(0, w * bpp * n), w * bpp);
                var f = floats.AsSpan(0, w * 4 * n);
                opaque &= SourceCrop.ToPremultipliedF32(source, raw.AsSpan(0, w * bpp * n), f);
                for (var r = 0; r < n; r++)
                {
                    var row = MemoryMarshal.Cast<byte, Half>(dst.Slice((y + r) * bitmap.RowBytes, w * 8));
                    var src = f.Slice(r * w * 4, w * 4);
                    for (var i = 0; i < src.Length; i++) row[i] = (Half)src[i];
                }
            }
            bitmap.SetImmutable();
            var image = SKImage.FromBitmap(bitmap) ?? throw new InvalidOperationException("Source texture image failed.");
            if (gpu is not null)
            {
                var texture = image.ToTextureImage(gpu, false);
                image.Dispose();
                image = texture ?? throw new InvalidOperationException("Source texture upload failed.");
            }
            return new PreviewSourceTexture(source, SourceCrop.Whole(image, opaque));
        }
        finally
        {
            bitmap.Dispose();
        }
    }

    public void Dispose() => Crop.Dispose();
}
