using System.Buffers.Binary;

namespace PhotoWeaving.Imaging.Color;

/// <summary>One-dimensional tone curve of an ICC profile ('curv' or 'para'), encoded 0–1 → linear 0–1.</summary>
public sealed class IccCurve
{
    private readonly double[]? _table;
    private readonly int _function = -1;
    private readonly double[] _p = [];

    private IccCurve(double[]? table, int function, double[] parameters)
    {
        _table = table;
        _function = function;
        _p = parameters;
    }

    public static IccCurve Identity { get; } = new(null, 0, [1.0]);

    public static IccCurve Gamma(double gamma) => new(null, 0, [gamma]);

    /// <summary>Parses a 'curv' or 'para' tag; null when the type is unknown or the data is short.</summary>
    public static IccCurve? Parse(ReadOnlySpan<byte> tag)
    {
        if (tag.Length < 12) return null;
        var type = BinaryPrimitives.ReadUInt32BigEndian(tag);
        if (type == Sig("curv"))
        {
            var count = BinaryPrimitives.ReadUInt32BigEndian(tag[8..]);
            if (count == 0) return Identity;
            if (count == 1) return tag.Length < 14 ? null : Gamma(BinaryPrimitives.ReadUInt16BigEndian(tag[12..]) / 256.0);
            if (count > 65536 || tag.Length < 12 + 2 * (long)count) return null;
            var table = new double[count];
            for (var i = 0; i < count; i++) table[i] = BinaryPrimitives.ReadUInt16BigEndian(tag[(12 + 2 * i)..]) / 65535.0;
            return new IccCurve(table, -1, []);
        }

        if (type == Sig("para"))
        {
            int function = BinaryPrimitives.ReadUInt16BigEndian(tag[8..]);
            int[] counts = [1, 3, 4, 5, 7];
            if (function >= counts.Length || tag.Length < 12 + 4 * counts[function]) return null;
            var p = new double[counts[function]];
            for (var i = 0; i < p.Length; i++) p[i] = BinaryPrimitives.ReadInt32BigEndian(tag[(12 + 4 * i)..]) / 65536.0;
            return new IccCurve(null, function, p);
        }

        return null;
    }

    /// <summary>Encoded value to linear (ICC.1:2022 §10.6 and §10.18), clamped to 0–1.</summary>
    public double ToLinear(double x)
    {
        x = Math.Clamp(x, 0, 1);
        double y;
        if (_table is { } t)
        {
            var pos = x * (t.Length - 1);
            var i = Math.Min((int)pos, t.Length - 2);
            var f = pos - i;
            y = t[i] + (t[i + 1] - t[i]) * f;
        }
        else
        {
            var p = _p;
            y = _function switch
            {
                0 => Math.Pow(x, p[0]),
                1 => x >= -p[2] / p[1] ? Math.Pow(p[1] * x + p[2], p[0]) : 0,
                2 => x >= -p[2] / p[1] ? Math.Pow(p[1] * x + p[2], p[0]) + p[3] : p[3],
                3 => x >= p[4] ? Math.Pow(p[1] * x + p[2], p[0]) : p[3] * x,
                _ => x >= p[4] ? Math.Pow(p[1] * x + p[2], p[0]) + p[5] : p[3] * x + p[6],
            };
        }

        return double.IsFinite(y) ? Math.Clamp(y, 0, 1) : 0;
    }

    internal static uint Sig(string s) => (uint)(s[0] << 24 | s[1] << 16 | s[2] << 8 | s[3]);
}

/// <summary>
/// Matrix/TRC or gray TRC content of an ICC profile: the model lcms evaluates for relative colorimetric intent when the
/// profile has no A2B tables. Other profiles (LUT based) return null from <see cref="TryParse"/> and go through lcms.
/// </summary>
public sealed class IccMatrixShaper
{
    private IccMatrixShaper(bool gray, IccCurve[] curves, double[] toXyz)
    {
        IsGray = gray;
        Curves = curves;
        ToXyzD50 = toXyz;
    }

    public bool IsGray { get; }

    /// <summary>One curve for gray, three (R, G, B) otherwise.</summary>
    public IccCurve[] Curves { get; }

    /// <summary>Linear RGB → XYZ (D50 PCS), row-major 3 × 3; empty for gray.</summary>
    public double[] ToXyzD50 { get; }

    /// <summary>The profile's data colour space is gray.</summary>
    public static bool IsGrayProfile(ReadOnlySpan<byte> profile) =>
        profile.Length >= 20 && BinaryPrimitives.ReadUInt32BigEndian(profile[16..]) == IccCurve.Sig("GRAY");

    public static IccMatrixShaper? TryParse(ReadOnlySpan<byte> profile)
    {
        if (profile.Length < 132) return null;
        var space = BinaryPrimitives.ReadUInt32BigEndian(profile[16..]);
        var pcs = BinaryPrimitives.ReadUInt32BigEndian(profile[20..]);
        if (pcs != IccCurve.Sig("XYZ ") && pcs != IccCurve.Sig("Lab ")) return null;
        if (Find(profile, "A2B0").Length > 0 || Find(profile, "A2B1").Length > 0) return null;

        if (space == IccCurve.Sig("GRAY"))
        {
            var k = IccCurve.Parse(Find(profile, "kTRC"));
            return k is null ? null : new IccMatrixShaper(true, [k], []);
        }

        if (space != IccCurve.Sig("RGB ")) return null;
        var curves = new IccCurve[3];
        var m = new double[9];
        string[] trc = ["rTRC", "gTRC", "bTRC"];
        string[] xyz = ["rXYZ", "gXYZ", "bXYZ"];
        for (var c = 0; c < 3; c++)
        {
            var curve = IccCurve.Parse(Find(profile, trc[c]));
            var col = Find(profile, xyz[c]);
            if (curve is null || col.Length < 20 || BinaryPrimitives.ReadUInt32BigEndian(col) != IccCurve.Sig("XYZ ")) return null;
            curves[c] = curve;
            for (var r = 0; r < 3; r++) m[r * 3 + c] = BinaryPrimitives.ReadInt32BigEndian(col[(8 + 4 * r)..]) / 65536.0;
        }

        return new IccMatrixShaper(false, curves, m);
    }

    private static ReadOnlySpan<byte> Find(ReadOnlySpan<byte> profile, string signature)
    {
        var count = BinaryPrimitives.ReadUInt32BigEndian(profile[128..]);
        var sig = IccCurve.Sig(signature);
        for (long i = 0; i < count; i++)
        {
            var e = 132 + 12 * i;
            if (e + 12 > profile.Length) return [];
            if (BinaryPrimitives.ReadUInt32BigEndian(profile[(int)e..]) != sig) continue;
            var offset = BinaryPrimitives.ReadUInt32BigEndian(profile[(int)(e + 4)..]);
            var size = BinaryPrimitives.ReadUInt32BigEndian(profile[(int)(e + 8)..]);
            return offset + (long)size <= profile.Length ? profile.Slice((int)offset, (int)size) : [];
        }

        return [];
    }
}
