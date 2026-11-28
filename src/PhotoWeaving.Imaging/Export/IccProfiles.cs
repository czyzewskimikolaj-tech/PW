using System.Buffers.Binary;
using System.Text;
using NetVips;
using PhotoWeaving.Core.Model;

namespace PhotoWeaving.Imaging.Export;

/// <summary>
/// ICC profiles embedded by the exporter. sRGB is the libvips built-in profile (ICC v4, licence CC0, from
/// <c>vips_profile_load("srgb")</c>). Adobe RGB (1998) is not shipped: Adobe's profile may be bundled with software only
/// under a separate bundling agreement, and its name is reserved for Adobe's file. Instead a compatible matrix/TRC profile is
/// generated here from the encoding's published parameters: primaries (0.64, 0.33), (0.21, 0.71), (0.15, 0.06),
/// white D65, gamma 563/256, Bradford adaptation to the D50 PCS.
/// </summary>
public static class IccProfiles
{
    /// <summary>Description of the generated Adobe RGB (1998)-compatible profile.</summary>
    public const string AdobeRgbCompatibleDescription = "A98-compatible RGB (PhotoWeaving)";

    /// <summary>u8Fixed8 gamma of Adobe RGB (1998): 563/256 = 2.19921875.</summary>
    public const ushort AdobeRgbGammaU8F8 = 563;

    private static readonly Lazy<byte[]> SrgbBytes = new(() => Image.ProfileLoad("srgb").ToArray());
    private static readonly Lazy<byte[]> AdobeBytes = new(BuildAdobeRgbCompatible);

    // ICC PCS illuminant D50 as stored in s15Fixed16 (0.9642, 1.0, 0.8249).
    private static readonly double[] D50 = [0.9642, 1.0, 0.8249];

    public static byte[] Srgb => SrgbBytes.Value;

    public static byte[] AdobeRgbCompatible => AdobeBytes.Value;

    public static byte[] For(WorkingColorSpace space) => space switch
    {
        WorkingColorSpace.Srgb => Srgb,
        WorkingColorSpace.AdobeRgb => AdobeRgbCompatible,
        _ => throw new ArgumentOutOfRangeException(nameof(space)),
    };

    /// <summary>English text of the 'desc' tag (mluc or v2 textDescription).</summary>
    public static string Description(ReadOnlySpan<byte> profile)
    {
        var (off, len) = FindTag(profile, "desc");
        var tag = profile.Slice(off, len);
        string type = Encoding.ASCII.GetString(tag[..4]);
        if (type == "mluc")
        {
            int strLen = BinaryPrimitives.ReadInt32BigEndian(tag[20..]);
            int strOff = BinaryPrimitives.ReadInt32BigEndian(tag[24..]);
            return Encoding.BigEndianUnicode.GetString(tag.Slice(strOff, strLen));
        }

        int n = BinaryPrimitives.ReadInt32BigEndian(tag[8..]);
        return Encoding.ASCII.GetString(tag.Slice(12, Math.Max(0, n - 1)));
    }

    /// <summary>D50 colorants (rXYZ, gXYZ, bXYZ) as the columns of an RGB → XYZ matrix, row-major.</summary>
    public static double[] Colorants(ReadOnlySpan<byte> profile)
    {
        var m = new double[9];
        string[] tags = ["rXYZ", "gXYZ", "bXYZ"];
        for (int c = 0; c < 3; c++)
        {
            var (off, _) = FindTag(profile, tags[c]);
            for (int r = 0; r < 3; r++)
                m[r * 3 + c] = BinaryPrimitives.ReadInt32BigEndian(profile[(off + 8 + r * 4)..]) / 65536.0;
        }

        return m;
    }

    private static (int Offset, int Length) FindTag(ReadOnlySpan<byte> profile, string signature)
    {
        int count = BinaryPrimitives.ReadInt32BigEndian(profile[128..]);
        for (int i = 0; i < count; i++)
        {
            var e = profile[(132 + i * 12)..];
            if (Encoding.ASCII.GetString(e[..4]) == signature)
                return (BinaryPrimitives.ReadInt32BigEndian(e[4..]), BinaryPrimitives.ReadInt32BigEndian(e[8..]));
        }

        throw new InvalidDataException($"ICC tag '{signature}' not found");
    }

    private static byte[] BuildAdobeRgbCompatible()
    {
        double[] d65 = WhiteXyz(0.3127, 0.3290);
        double[] chad = Bradford(d65, D50);
        double[] rgbToXyzD65 = RgbToXyz([0.64, 0.33, 0.21, 0.71, 0.15, 0.06], d65);
        double[] colorants = Mul(chad, rgbToXyzD65);

        var tags = new List<(string Sig, byte[] Data)>
        {
            ("desc", Mluc(AdobeRgbCompatibleDescription)),
            ("cprt", Mluc("No copyright, use freely (CC0)")),
            ("wtpt", Xyz(D50[0], D50[1], D50[2])),
            ("chad", Sf32(chad)),
            ("rXYZ", Xyz(colorants[0], colorants[3], colorants[6])),
            ("gXYZ", Xyz(colorants[1], colorants[4], colorants[7])),
            ("bXYZ", Xyz(colorants[2], colorants[5], colorants[8])),
        };
        byte[] curve = new byte[12 + 2];
        Encoding.ASCII.GetBytes("curv").CopyTo(curve, 0);
        BinaryPrimitives.WriteInt32BigEndian(curve.AsSpan(8), 1);
        BinaryPrimitives.WriteUInt16BigEndian(curve.AsSpan(12), AdobeRgbGammaU8F8);

        int tagCount = tags.Count + 3;
        int offset = 128 + 4 + tagCount * 12;
        var table = new List<(string Sig, int Offset, int Length)>();
        var data = new MemoryStream();
        foreach (var (sig, bytes) in tags)
        {
            table.Add((sig, offset + (int)data.Length, bytes.Length));
            data.Write(bytes);
            Pad4(data);
        }

        int curveOffset = offset + (int)data.Length;
        foreach (string sig in new[] { "rTRC", "gTRC", "bTRC" }) table.Add((sig, curveOffset, curve.Length));
        data.Write(curve);
        Pad4(data);

        int size = offset + (int)data.Length;
        var p = new byte[size];
        var s = p.AsSpan();
        BinaryPrimitives.WriteInt32BigEndian(s, size);
        BinaryPrimitives.WriteUInt32BigEndian(s[8..], 0x04200000); // version 4.2
        Encoding.ASCII.GetBytes("mntr").CopyTo(p, 12);
        Encoding.ASCII.GetBytes("RGB ").CopyTo(p, 16);
        Encoding.ASCII.GetBytes("XYZ ").CopyTo(p, 20);
        ushort[] date = [2026, 1, 1, 0, 0, 0];
        for (int i = 0; i < 6; i++) BinaryPrimitives.WriteUInt16BigEndian(s[(24 + i * 2)..], date[i]);
        Encoding.ASCII.GetBytes("acsp").CopyTo(p, 36);
        for (int i = 0; i < 3; i++) BinaryPrimitives.WriteInt32BigEndian(s[(68 + i * 4)..], S15F16(D50[i]));
        BinaryPrimitives.WriteInt32BigEndian(s[128..], tagCount);
        for (int i = 0; i < table.Count; i++)
        {
            var e = s[(132 + i * 12)..];
            Encoding.ASCII.GetBytes(table[i].Sig).CopyTo(e);
            BinaryPrimitives.WriteInt32BigEndian(e[4..], table[i].Offset);
            BinaryPrimitives.WriteInt32BigEndian(e[8..], table[i].Length);
        }

        data.ToArray().CopyTo(p, offset);
        return p;
    }

    private static void Pad4(MemoryStream s)
    {
        while (s.Length % 4 != 0) s.WriteByte(0);
    }

    private static int S15F16(double v) => (int)Math.Round(v * 65536.0);

    private static byte[] Xyz(double x, double y, double z)
    {
        var b = new byte[20];
        Encoding.ASCII.GetBytes("XYZ ").CopyTo(b, 0);
        BinaryPrimitives.WriteInt32BigEndian(b.AsSpan(8), S15F16(x));
        BinaryPrimitives.WriteInt32BigEndian(b.AsSpan(12), S15F16(y));
        BinaryPrimitives.WriteInt32BigEndian(b.AsSpan(16), S15F16(z));
        return b;
    }

    private static byte[] Sf32(double[] m)
    {
        var b = new byte[8 + m.Length * 4];
        Encoding.ASCII.GetBytes("sf32").CopyTo(b, 0);
        for (int i = 0; i < m.Length; i++) BinaryPrimitives.WriteInt32BigEndian(b.AsSpan(8 + i * 4), S15F16(m[i]));
        return b;
    }

    private static byte[] Mluc(string text)
    {
        byte[] str = Encoding.BigEndianUnicode.GetBytes(text);
        var b = new byte[28 + str.Length];
        Encoding.ASCII.GetBytes("mluc").CopyTo(b, 0);
        BinaryPrimitives.WriteInt32BigEndian(b.AsSpan(8), 1);
        BinaryPrimitives.WriteInt32BigEndian(b.AsSpan(12), 12);
        Encoding.ASCII.GetBytes("enUS").CopyTo(b, 16);
        BinaryPrimitives.WriteInt32BigEndian(b.AsSpan(20), str.Length);
        BinaryPrimitives.WriteInt32BigEndian(b.AsSpan(24), 28);
        str.CopyTo(b, 28);
        return b;
    }

    private static double[] WhiteXyz(double x, double y) => [x / y, 1.0, (1 - x - y) / y];

    /// <summary>RGB → XYZ (row-major) from xy chromaticities r, g, b and the XYZ of white.</summary>
    internal static double[] RgbToXyz(double[] xy, double[] white)
    {
        var p = new double[9];
        for (int c = 0; c < 3; c++)
        {
            double x = xy[c * 2], y = xy[c * 2 + 1];
            p[0 * 3 + c] = x / y;
            p[1 * 3 + c] = 1;
            p[2 * 3 + c] = (1 - x - y) / y;
        }

        double[] s = Mul(Invert(p), white);
        for (int r = 0; r < 3; r++)
            for (int c = 0; c < 3; c++)
                p[r * 3 + c] *= s[c];
        return p;
    }

    private static double[] Bradford(double[] src, double[] dst)
    {
        double[] b = [0.8951, 0.2664, -0.1614, -0.7502, 1.7135, 0.0367, 0.0389, -0.0685, 1.0296];
        double[] cs = Mul(b, src), cd = Mul(b, dst);
        double[] d = [cd[0] / cs[0], 0, 0, 0, cd[1] / cs[1], 0, 0, 0, cd[2] / cs[2]];
        return Mul(Invert(b), Mul(d, b));
    }

    internal static double[] Mul(double[] a, double[] b)
    {
        if (b.Length == 3)
            return [a[0] * b[0] + a[1] * b[1] + a[2] * b[2], a[3] * b[0] + a[4] * b[1] + a[5] * b[2], a[6] * b[0] + a[7] * b[1] + a[8] * b[2]];
        var r = new double[9];
        for (int i = 0; i < 3; i++)
            for (int j = 0; j < 3; j++)
                r[i * 3 + j] = a[i * 3] * b[j] + a[i * 3 + 1] * b[3 + j] + a[i * 3 + 2] * b[6 + j];
        return r;
    }

    internal static double[] Invert(double[] m)
    {
        double a = m[0], b = m[1], c = m[2], d = m[3], e = m[4], f = m[5], g = m[6], h = m[7], i = m[8];
        double det = a * (e * i - f * h) - b * (d * i - f * g) + c * (d * h - e * g);
        return
        [
            (e * i - f * h) / det, (c * h - b * i) / det, (b * f - c * e) / det,
            (f * g - d * i) / det, (a * i - c * g) / det, (c * d - a * f) / det,
            (d * h - e * g) / det, (b * g - a * h) / det, (a * e - b * d) / det,
        ];
    }
}
