using SkiaSharp;

namespace PhotoWeaving.Render.Tests.Textures;

/// <summary>Draws a data texture 1:1 on a CPU raster (nearest, <see cref="SKBlendMode.Src"/>, no colour space) and reads it back.</summary>
internal static class RasterProbe
{
    public static byte[] Draw(SKImage image, bool rawShader)
    {
        var info = new SKImageInfo(image.Width, image.Height, SKColorType.Rgba8888, SKAlphaType.Premul);
        using var surface = SKSurface.Create(info) ?? throw new InvalidOperationException("Raster surface failed");
        surface.Canvas.Clear(new SKColor(7, 7, 7, 7));
        var sampling = new SKSamplingOptions(SKFilterMode.Nearest, SKMipmapMode.None);
        if (rawShader)
        {
            using var shader = image.ToRawShader(SKShaderTileMode.Clamp, SKShaderTileMode.Clamp, sampling);
            using var paint = new SKPaint { Shader = shader, BlendMode = SKBlendMode.Src };
            surface.Canvas.DrawRect(0, 0, image.Width, image.Height, paint);
        }
        else
        {
            using var paint = new SKPaint { BlendMode = SKBlendMode.Src };
            surface.Canvas.DrawImage(image, SKRect.Create(image.Width, image.Height), SKRect.Create(image.Width, image.Height), sampling, paint);
        }
        var bytes = new byte[info.BytesSize];
        unsafe
        {
            fixed (byte* p = bytes)
                if (!surface.ReadPixels(info, (IntPtr)p, info.RowBytes, 0, 0)) throw new InvalidOperationException("ReadPixels failed");
        }
        return bytes;
    }

    /// <summary>Index of the first texel whose RGB differs from <paramref name="rgb"/> (stride <paramref name="srcStride"/>) or whose A ≠ 255; −1 if none.</summary>
    public static int FirstMismatch(ReadOnlySpan<byte> rgba, ReadOnlySpan<byte> rgb, int srcStride, int texels)
    {
        for (var t = 0; t < texels; t++)
        {
            int d = t * 4, s = t * srcStride;
            if (rgba[d] != rgb[s] || rgba[d + 1] != rgb[s + 1] || rgba[d + 2] != rgb[s + 2] || rgba[d + 3] != 255) return t;
        }
        return -1;
    }
}
