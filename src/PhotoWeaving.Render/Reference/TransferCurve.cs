using PhotoWeaving.Core.Model;

namespace PhotoWeaving.Render.Reference;

/// <summary>
/// Transfer curve of the working space (blending and shadow in linear light). sRGB: IEC 61966-2-1 piecewise
/// curve; Adobe RGB (1998): pure power 563/256.
/// </summary>
public sealed class TransferCurve
{
    public const double AdobeRgbGamma = 563.0 / 256.0;

    public static readonly TransferCurve Srgb = new(WorkingColorSpace.Srgb);
    public static readonly TransferCurve AdobeRgb = new(WorkingColorSpace.AdobeRgb);

    public WorkingColorSpace Space { get; }

    private TransferCurve(WorkingColorSpace space) => Space = space;

    public static TransferCurve For(WorkingColorSpace space) => space switch
    {
        WorkingColorSpace.Srgb => Srgb,
        WorkingColorSpace.AdobeRgb => AdobeRgb,
        _ => throw new ArgumentOutOfRangeException(nameof(space), space, null),
    };

    /// <summary>Encoded value in [0, 1] to linear light.</summary>
    public double ToLinear(double encoded)
    {
        var c = Math.Clamp(encoded, 0, 1);
        if (Space == WorkingColorSpace.AdobeRgb) return Math.Pow(c, AdobeRgbGamma);
        return c <= 0.04045 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
    }

    /// <summary>Linear light in [0, 1] to the encoded value.</summary>
    public double ToEncoded(double linear)
    {
        var c = Math.Clamp(linear, 0, 1);
        if (Space == WorkingColorSpace.AdobeRgb) return Math.Pow(c, 1 / AdobeRgbGamma);
        return c <= 0.0031308 ? c * 12.92 : 1.055 * Math.Pow(c, 1 / 2.4) - 0.055;
    }
}
