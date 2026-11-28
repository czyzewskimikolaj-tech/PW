using PhotoWeaving.Core.Model;

namespace PhotoWeaving.Render.Sources;

/// <summary>Sample type of <see cref="ISourceImage"/> pixels; always 4 interleaved channels R, G, B, A.</summary>
public enum SourceSampleType
{
    /// <summary>1 byte per channel, 0–255.</summary>
    UInt8,

    /// <summary>2 bytes per channel, native-endian, 0–65535.</summary>
    UInt16,

    /// <summary>4 bytes per channel, native-endian IEEE float, 0–1.</summary>
    Float32,
}

/// <summary>How colour relates to alpha in <see cref="ISourceImage"/> pixels.</summary>
public enum SourceAlphaMode
{
    /// <summary>Colour independent of alpha (pyramid level 0 holds the decoded samples like this).</summary>
    Straight,

    /// <summary>Encoded colour multiplied by alpha, colour ≤ alpha (proxy and pyramid levels ≥ 1).</summary>
    Premultiplied,
}

/// <summary>
/// Pixels of one project source as the renderer reads them. Render never decodes files: the
/// caller (Cli/Imaging adapter) supplies the pixels of a proxy, a pyramid level or the original.
/// <list type="bullet">
/// <item><b>Layout:</b> 4 channels R, G, B, A per pixel (<see cref="SampleType"/>); rows top to bottom, display
/// orientation (EXIF applied). Sources without alpha report A = maximum.</item>
/// <item><b>Colour:</b> already converted to the project's working space (<see cref="WorkingColorSpace"/>, ICC by the
/// caller in 16 bit or float), still encoded with that space's transfer curve (not linear). Render linearises.</item>
/// <item><b>Alpha:</b> straight or premultiplied as <see cref="AlphaMode"/> says; premultiplied means encoded colour × alpha.</item>
/// <item><b>Geometry:</b> the image may be a reduced copy. Image pixel (i, j) covers source pixels
/// [i·<see cref="ScaleX"/>, (i + 1)·<see cref="ScaleX"/>) × [j·<see cref="ScaleY"/>, (j + 1)·<see cref="ScaleY"/>) of
/// the model grid <see cref="Source.WidthPx"/> × <see cref="Source.HeightPx"/> (1 for the original and pyramid level 0,
/// 2^k for level k, source size / proxy size per axis for the proxy). The source edge is that model rectangle, not
/// the image size (pyramid levels round their size up).</item>
/// <item><b>Sampling (done by Render):</b> bilinear between pixel centres on premultiplied encoded values, clamped to
/// the image edge; then unpremultiply, linearise, premultiply. Outside the model rectangle alpha falls to 0 over
/// 1 output pixel at each side (coverage = ramp across x × ramp across y). Which pyramid level suits the
/// output scale is the caller's choice.</item>
/// <item><b>Threading:</b> <see cref="ReadRegion"/> may be called concurrently and must not depend on call order.
/// Render reads only the regions a tile needs, so a pyramid level never has to be copied whole.</item>
/// </list>
/// </summary>
public interface ISourceImage
{
    int Width { get; }

    int Height { get; }

    /// <summary>Source (model) pixels per image pixel along X; ≥ 1 for reduced copies.</summary>
    double ScaleX { get; }

    /// <summary>Source (model) pixels per image pixel along Y.</summary>
    double ScaleY { get; }

    SourceSampleType SampleType { get; }

    SourceAlphaMode AlphaMode { get; }

    /// <summary>
    /// Copies image rectangle [x, x + width) × [y, y + height) (always inside the image) into <paramref name="destination"/>:
    /// row r starts at byte r · <paramref name="strideBytes"/>, pixels packed within a row (<see cref="SourceImages.BytesPerPixel"/>).
    /// </summary>
    void ReadRegion(int x, int y, int width, int height, Span<byte> destination, int strideBytes);
}

/// <summary>Helpers for <see cref="ISourceImage"/>.</summary>
public static class SourceImages
{
    public static int BytesPerPixel(SourceSampleType type) => type switch
    {
        SourceSampleType.UInt8 => 4,
        SourceSampleType.UInt16 => 8,
        SourceSampleType.Float32 => 16,
        _ => throw new ArgumentOutOfRangeException(nameof(type), type, null),
    };

    /// <summary>
    /// Throws when <paramref name="image"/> cannot hold the pixels of <paramref name="source"/>: the image must span the
    /// model rectangle to within one image pixel on each axis.
    /// </summary>
    public static void Validate(ISourceImage image, Source source)
    {
        ArgumentNullException.ThrowIfNull(image);
        ArgumentNullException.ThrowIfNull(source);
        if (image.Width < 1 || image.Height < 1) throw new ArgumentException($"{source.Id}: empty image.", nameof(image));
        if (!(double.IsFinite(image.ScaleX) && image.ScaleX > 0 && double.IsFinite(image.ScaleY) && image.ScaleY > 0))
            throw new ArgumentException($"{source.Id}: invalid image scale.", nameof(image));
        if (!Spans(image.Width, image.ScaleX, source.WidthPx) || !Spans(image.Height, image.ScaleY, source.HeightPx))
            throw new ArgumentException(
                $"{source.Id}: image {image.Width}x{image.Height} at scale ({image.ScaleX}, {image.ScaleY}) does not match source {source.WidthPx}x{source.HeightPx}.",
                nameof(image));
        BytesPerPixel(image.SampleType);
        if (!Enum.IsDefined(image.AlphaMode)) throw new ArgumentException($"{source.Id}: invalid alpha mode.", nameof(image));

        static bool Spans(int size, double scale, int modelSize)
        {
            var covered = size * scale;
            return covered >= modelSize - 1e-9 * modelSize && covered < modelSize + scale;
        }
    }
}
