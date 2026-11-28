using PhotoWeaving.Core.Geometry;
using SkiaSharp;

namespace PhotoWeaving.Render.Textures;

/// <summary>
/// Guide table (<see cref="GuideTable.Pixels"/>) as a Skia image for the shader: RGBA8888 without a colour
/// space, <see cref="GuideTable.TexelsPerRow"/> wide, <see cref="GuideTable.RowsPerSet"/> rows per set (one row of zeros
/// without sets), A forced to 255 (unused texels of the table are 0,0,0,0), sampled like <see cref="OrderMapTexture"/>.
/// The table is rebuilt whole on a geometry change, so the image is a copy without partial updates.
/// </summary>
public static class GuideTexture
{
    public static int Width => GuideTable.TexelsPerRow;

    public static int HeightFor(int sets) => Math.Max(1, sets * GuideTable.RowsPerSet);

    public static SKImage Create(GuideTable table)
    {
        ArgumentNullException.ThrowIfNull(table);
        var info = new SKImageInfo(Width, HeightFor(table.Rows.Count), SKColorType.Rgba8888, SKAlphaType.Opaque);
        var pixels = new byte[info.BytesSize];
        table.Pixels.CopyTo(pixels, 0);
        for (var i = 3; i < pixels.Length; i += GuideTable.BytesPerTexel) pixels[i] = 255;
        using var data = SKData.CreateCopy(pixels);
        return SKImage.FromPixels(info, data, info.RowBytes) ?? throw new InvalidOperationException("Guide image failed.");
    }
}
