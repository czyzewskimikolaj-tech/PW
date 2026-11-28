using PhotoWeaving.Core.Model;
using PhotoWeaving.Imaging.Import;

namespace PhotoWeaving.Imaging.Color;

/// <summary>
/// A whole <see cref="ProxyImage"/> converted from its profile to a working space: straight 16-bit R G B A, rows top to
/// bottom, no padding. The samples equal those the proxy-size export reads from the same proxy (unpremultiplied to
/// 16 bit as <c>Cli</c> <c>ProxyRawTiles</c>, then <see cref="SourceColorTransform"/>), so the preview and the export
/// start from the same working-space values. Immutable.
/// </summary>
public sealed class WorkingSpaceProxy
{
    private const int BandRows = 64;

    private readonly ushort[] _samples;

    private WorkingSpaceProxy(ProxyImage proxy, WorkingColorSpace space, ushort[] samples)
    {
        Proxy = proxy;
        Space = space;
        _samples = samples;
    }

    public ProxyImage Proxy { get; }

    public WorkingColorSpace Space { get; }

    public int Width => Proxy.Width;

    public int Height => Proxy.Height;

    /// <summary>Width × height × 4 samples.</summary>
    public ReadOnlyMemory<ushort> Samples => _samples;

    /// <summary>Memory held by <see cref="Samples"/>: 8 bytes per pixel.</summary>
    public long Bytes => (long)_samples.Length * sizeof(ushort);

    /// <summary>The proxy's pixels are already working-space values (no conversion needed).</summary>
    public static bool IsIdentity(ProxyImage proxy, WorkingColorSpace space)
    {
        ArgumentNullException.ThrowIfNull(proxy);
        return SourceColorTransform.IsIdentityFor(proxy.Profile, IsGray(proxy), space);
    }

    /// <summary>Converts the proxy; null when the profile is the working space (<see cref="IsIdentity"/>).</summary>
    public static WorkingSpaceProxy? Convert(ProxyImage proxy, WorkingColorSpace space, CancellationToken cancellation = default)
    {
        if (IsIdentity(proxy, space)) return null;
        var transform = SourceColorTransform.Create(proxy.Profile, IsGray(proxy), space);
        int w = proxy.Width, h = proxy.Height;
        var output = new ushort[(long)w * h * 4];
        var straight = new ushort[w * Math.Min(BandRows, h) * 4];
        var gray = transform.ExpectsGray ? new ushort[w * Math.Min(BandRows, h) * 2] : null;
        var pixels = proxy.Pixels.Span;
        for (var y = 0; y < h; y += BandRows)
        {
            cancellation.ThrowIfCancellationRequested();
            var rows = Math.Min(BandRows, h - y);
            int n = w * rows;
            var band = straight.AsSpan(0, n * 4);
            Unpremultiply(pixels.Slice(y * proxy.RowBytes, n * ProxyImage.BytesPerPixel), band);
            ReadOnlySpan<ushort> input = band;
            if (gray is not null)
            {
                for (var i = 0; i < n; i++) (gray[2 * i], gray[2 * i + 1]) = (band[4 * i], band[4 * i + 3]);
                input = gray.AsSpan(0, n * 2);
            }
            transform.Apply(input, w, rows, output.AsSpan(y * w * 4, n * 4));
        }

        return new WorkingSpaceProxy(proxy, space, output);
    }

    private static bool IsGray(ProxyImage proxy) => IccMatrixShaper.IsGrayProfile(proxy.Profile.IccBytes.Span);

    /// <summary>8-bit premultiplied to straight 16 bit; fully transparent pixels become 0 in every channel.</summary>
    private static void Unpremultiply(ReadOnlySpan<byte> src, Span<ushort> dst)
    {
        dst.Clear();
        for (var i = 0; i < dst.Length / 4; i++)
        {
            int a = src[4 * i + 3], o = 4 * i;
            if (a == 0) continue;
            for (var c = 0; c < 3; c++)
                dst[o + c] = (ushort)Math.Min(65535, (src[o + c] * 65535 + a / 2) / a);
            dst[o + 3] = (ushort)(a * 257);
        }
    }
}
