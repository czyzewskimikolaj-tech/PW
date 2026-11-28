using PhotoWeaving.Core.Model;

namespace PhotoWeaving.Imaging.Export;

/// <summary>
/// Relative colorimetric conversion between the two matrix/TRC working spaces on encoded, unpremultiplied values 0–1:
/// decode TRC → linear RGB → XYZ (D50, colorants of the embedded profiles) → linear RGB → encode TRC, clipped to 0–1.
/// Same model as lcms for matrix-shaper profiles; checked against libvips <c>icc_transform</c> in the tests.
/// </summary>
internal sealed class RgbConverter
{
    private readonly float[] _m;
    private readonly WorkingColorSpace _from, _to;

    private RgbConverter(WorkingColorSpace from, WorkingColorSpace to)
    {
        _from = from;
        _to = to;
        double[] src = IccProfiles.Colorants(IccProfiles.For(from));
        double[] dst = IccProfiles.Colorants(IccProfiles.For(to));
        _m = IccProfiles.Mul(IccProfiles.Invert(dst), src).Select(v => (float)v).ToArray();
    }

    /// <summary>Null when no conversion is needed.</summary>
    public static RgbConverter? Create(WorkingColorSpace from, WorkingColorSpace to) => from == to ? null : new RgbConverter(from, to);

    public void Convert(ref float r, ref float g, ref float b)
    {
        float lr = Decode(_from, r), lg = Decode(_from, g), lb = Decode(_from, b);
        var m = _m;
        float or = m[0] * lr + m[1] * lg + m[2] * lb;
        float og = m[3] * lr + m[4] * lg + m[5] * lb;
        float ob = m[6] * lr + m[7] * lg + m[8] * lb;
        r = Encode(_to, Math.Clamp(or, 0f, 1f));
        g = Encode(_to, Math.Clamp(og, 0f, 1f));
        b = Encode(_to, Math.Clamp(ob, 0f, 1f));
    }

    private const float AdobeGamma = 563f / 256f;

    private static float Decode(WorkingColorSpace s, float v) => s == WorkingColorSpace.AdobeRgb
        ? MathF.Pow(v, AdobeGamma)
        : v <= 0.04045f ? v / 12.92f : MathF.Pow((v + 0.055f) / 1.055f, 2.4f);

    private static float Encode(WorkingColorSpace s, float v) => s == WorkingColorSpace.AdobeRgb
        ? MathF.Pow(v, 1f / AdobeGamma)
        : v <= 0.0031308f ? v * 12.92f : 1.055f * MathF.Pow(v, 1f / 2.4f) - 0.055f;
}
