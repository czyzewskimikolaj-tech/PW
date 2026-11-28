namespace PhotoWeaving.Imaging.Import;

/// <summary>Container format, detected from the file content (not the extension).</summary>
public enum SourceFormat
{
    Jpeg,
    Png,
    WebP,
    Tiff,
}

/// <summary>EXIF orientation tag (1–8): how the stored pixels must be transformed for display.</summary>
public enum ExifOrientation
{
    Normal = 1,
    FlipHorizontal = 2,
    Rotate180 = 3,
    FlipVertical = 4,
    /// <summary>Mirror about the top-left/bottom-right diagonal.</summary>
    Transpose = 5,
    /// <summary>Rotate 90° clockwise for display.</summary>
    Rotate90 = 6,
    /// <summary>Mirror about the top-right/bottom-left diagonal.</summary>
    Transverse = 7,
    /// <summary>Rotate 270° clockwise (90° counter-clockwise) for display.</summary>
    Rotate270 = 8,
}

/// <summary>
/// Source metadata read from the header without decoding pixels. <see cref="WidthPx"/>/<see cref="HeightPx"/> are the
/// size after EXIF orientation and go to <c>Core.Model.Source.WidthPx/HeightPx</c>.
/// </summary>
/// <param name="StoredWidthPx">Width as stored in the file, before orientation.</param>
/// <param name="BitsPerChannel">8 or 16.</param>
/// <param name="IsGrayscale">One colour channel (plus optional alpha); the proxy replicates it to R, G and B.</param>
public sealed record SourceInfo(
    SourceFormat Format,
    int WidthPx,
    int HeightPx,
    int StoredWidthPx,
    int StoredHeightPx,
    ExifOrientation Orientation,
    int BitsPerChannel,
    bool HasAlpha,
    bool IsGrayscale,
    SourceColorProfile Profile)
{
    public long PixelCount => (long)WidthPx * HeightPx;
    public int LongSidePx => Math.Max(WidthPx, HeightPx);
}
