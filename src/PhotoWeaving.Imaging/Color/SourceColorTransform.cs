using NetVips;
using PhotoWeaving.Core.Model;
using PhotoWeaving.Imaging.Export;
using PhotoWeaving.Imaging.Import;

namespace PhotoWeaving.Imaging.Color;

/// <summary>
/// Source profile → working space (ICC conversion when a tile is rendered, in 16 bit or float), relative
/// colorimetric. Input: straight 16-bit samples, gray + alpha when <see cref="ExpectsGray"/>, else R G B A. Output:
/// straight 16-bit R G B A encoded in the working space (out-of-gamut colour clipped to 0–1, alpha unchanged).
/// Matrix/TRC and gray TRC profiles are evaluated in double precision (lcms tabulates 16-bit transforms, which is coarse
/// near black for steep curves); other profiles go through lcms (libvips <c>icc_transform</c>, depth 16).
/// Immutable and thread-safe.
/// </summary>
public abstract class SourceColorTransform
{
    private protected SourceColorTransform()
    {
    }

    /// <summary>Output equals input (the source profile is the working space): callers may use the samples as they are.</summary>
    public virtual bool IsIdentity => false;

    /// <summary>Input has 2 channels (gray, alpha) instead of 4.</summary>
    public bool ExpectsGray { get; protected init; }

    public int InputChannels => ExpectsGray ? 2 : 4;

    public abstract void Apply(ReadOnlySpan<ushort> input, int width, int height, Span<ushort> output);

    /// <param name="sourceIsGray">The decoded samples are gray (1–2 channels).</param>
    /// <param name="forceLcms">Use lcms even for matrix/TRC profiles (tests).</param>
    public static SourceColorTransform Create(SourceColorProfile profile, bool sourceIsGray, WorkingColorSpace working,
        bool forceLcms = false)
    {
        ArgumentNullException.ThrowIfNull(profile);
        if (!forceLcms && IsIdentityFor(profile, sourceIsGray, working)) return new Identity();
        var target = new TargetEncoding(working);
        if (!profile.IsEmbedded)
            return forceLcms ? new Lcms(IccProfiles.Srgb, false, working) : new MatrixShaper(Shaper(IccProfiles.Srgb), working, target);

        var icc = profile.IccBytes.Span;
        var shaper = forceLcms ? null : IccMatrixShaper.TryParse(icc);
        if (shaper is not null && (shaper.IsGray == sourceIsGray || !shaper.IsGray))
            return new MatrixShaper(shaper, working, target);
        return new Lcms(icc.ToArray(), sourceIsGray, working);
    }

    /// <summary>
    /// <see cref="Create"/> returns the identity (<see cref="IsIdentity"/>): an untagged RGB source in an sRGB working
    /// space, or an RGB source whose embedded ICC is the working-space profile byte for byte. Cheap (no tables).
    /// </summary>
    public static bool IsIdentityFor(SourceColorProfile profile, bool sourceIsGray, WorkingColorSpace working)
    {
        ArgumentNullException.ThrowIfNull(profile);
        if (!profile.IsEmbedded) return working == WorkingColorSpace.Srgb;
        return !sourceIsGray && profile.IccBytes.Span.SequenceEqual(IccProfiles.For(working));
    }

    private static IccMatrixShaper Shaper(byte[] icc) =>
        IccMatrixShaper.TryParse(icc) ?? throw new InvalidOperationException("Built-in profile is not matrix/TRC.");

    private static ushort Q(double v) => (ushort)Math.Round(Math.Clamp(v, 0, 1) * 65535.0, MidpointRounding.AwayFromZero);

    private sealed class Identity : SourceColorTransform
    {
        public override bool IsIdentity => true;

        public override void Apply(ReadOnlySpan<ushort> input, int width, int height, Span<ushort> output) =>
            input[..(width * height * 4)].CopyTo(output);
    }

    private sealed class MatrixShaper : SourceColorTransform
    {
        private readonly double[][] _decode;
        private readonly double[] _m = [];
        private readonly TargetEncoding _target;

        public MatrixShaper(IccMatrixShaper shaper, WorkingColorSpace working, TargetEncoding target)
        {
            ExpectsGray = shaper.IsGray;
            _target = target;
            _decode = shaper.Curves.Select(c =>
            {
                var lut = new double[65536];
                for (var i = 0; i < lut.Length; i++) lut[i] = c.ToLinear(i / 65535.0);
                return lut;
            }).ToArray();
            if (!shaper.IsGray)
            {
                var dst = IccProfiles.Colorants(IccProfiles.For(working));
                _m = Mul(Invert(dst), shaper.ToXyzD50);
            }
        }

        public override void Apply(ReadOnlySpan<ushort> input, int width, int height, Span<ushort> output)
        {
            var n = width * height;
            if (ExpectsGray)
            {
                var k = _decode[0];
                for (var i = 0; i < n; i++)
                {
                    var v = Q(_target.ToEncoded(k[input[2 * i]]));
                    var o = 4 * i;
                    output[o] = output[o + 1] = output[o + 2] = v;
                    output[o + 3] = input[2 * i + 1];
                }
                return;
            }

            double[] dr = _decode[0], dg = _decode[1], db = _decode[2], m = _m;
            for (var i = 0; i < n; i++)
            {
                var o = 4 * i;
                double r = dr[input[o]], g = dg[input[o + 1]], b = db[input[o + 2]];
                output[o] = Q(_target.ToEncoded(m[0] * r + m[1] * g + m[2] * b));
                output[o + 1] = Q(_target.ToEncoded(m[3] * r + m[4] * g + m[5] * b));
                output[o + 2] = Q(_target.ToEncoded(m[6] * r + m[7] * g + m[8] * b));
                output[o + 3] = input[o + 3];
            }
        }
    }

    private sealed class Lcms : SourceColorTransform
    {
        private static readonly Lazy<string> AdobeProfilePath = new(() =>
        {
            var dir = Path.Combine(Path.GetTempPath(), "photoweaving-icc");
            Directory.CreateDirectory(dir);
            var bytes = IccProfiles.AdobeRgbCompatible;
            var path = Path.Combine(dir, $"a98-{Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes))[..16]}.icc");
            if (!File.Exists(path) || !File.ReadAllBytes(path).AsSpan().SequenceEqual(bytes))
            {
                var tmp = path + "." + Environment.ProcessId + ".tmp";
                File.WriteAllBytes(tmp, bytes);
                File.Move(tmp, path, overwrite: true);
            }
            return path;
        });

        private readonly byte[] _icc;
        private readonly WorkingColorSpace _working;

        public Lcms(byte[] icc, bool gray, WorkingColorSpace working)
        {
            _icc = icc;
            _working = working;
            ExpectsGray = gray;
        }

        public override void Apply(ReadOnlySpan<ushort> input, int width, int height, Span<ushort> output)
        {
            var bands = InputChannels;
            var samples = input[..(width * height * bands)].ToArray();
            using var raw = Image.NewFromMemory(samples, width, height, bands, Enums.BandFormat.Ushort);
            using var tagged = raw.Copy(interpretation: ExpectsGray ? Enums.Interpretation.Grey16 : Enums.Interpretation.Rgb16);
            using var withProfile = tagged.Mutate(m => m.Set(GValue.BlobType, "icc-profile-data", _icc));
            var outputProfile = _working == WorkingColorSpace.Srgb ? "srgb" : AdobeProfilePath.Value;
            using var converted = withProfile.IccTransform(outputProfile, embedded: true, intent: Enums.Intent.Relative, depth: 16);
            using var rgba = converted.Bands switch
            {
                4 => converted.Cast(Enums.BandFormat.Ushort),
                2 => converted[0].Bandjoin(converted[0], converted[0], converted[1]).Cast(Enums.BandFormat.Ushort),
                _ => throw new InvalidOperationException($"lcms returned {converted.Bands} bands for a {bands}-band input."),
            };
            var result = rgba.WriteToMemory<ushort>();
            result.AsSpan(0, width * height * 4).CopyTo(output);
        }
    }

    /// <summary>Linear light to the working-space encoding; the same arithmetic as <c>Render</c> <c>TransferCurve.ToEncoded</c>.</summary>
    private sealed class TargetEncoding(WorkingColorSpace space)
    {
        private const double AdobeRgbGamma = 563.0 / 256.0;

        private readonly bool _adobe = space switch
        {
            WorkingColorSpace.Srgb => false,
            WorkingColorSpace.AdobeRgb => true,
            _ => throw new ArgumentOutOfRangeException(nameof(space), space, null),
        };

        public double ToEncoded(double linear)
        {
            var c = Math.Clamp(linear, 0, 1);
            if (_adobe) return Math.Pow(c, 1 / AdobeRgbGamma);
            return c <= 0.0031308 ? c * 12.92 : 1.055 * Math.Pow(c, 1 / 2.4) - 0.055;
        }
    }

    private static double[] Mul(double[] a, double[] b)
    {
        var r = new double[9];
        for (var i = 0; i < 3; i++)
            for (var j = 0; j < 3; j++)
                r[i * 3 + j] = a[i * 3] * b[j] + a[i * 3 + 1] * b[3 + j] + a[i * 3 + 2] * b[6 + j];
        return r;
    }

    private static double[] Invert(double[] m)
    {
        double a = m[0], b = m[1], c = m[2], d = m[3], e = m[4], f = m[5], g = m[6], h = m[7], i = m[8];
        var det = a * (e * i - f * h) - b * (d * i - f * g) + c * (d * h - e * g);
        if (Math.Abs(det) < 1e-12) throw new InvalidOperationException("Singular colorant matrix.");
        return
        [
            (e * i - f * h) / det, (c * h - b * i) / det, (b * f - c * e) / det,
            (f * g - d * i) / det, (a * i - c * g) / det, (c * d - a * f) / det,
            (d * h - e * g) / det, (b * g - a * h) / det, (a * e - b * d) / det,
        ];
    }
}
