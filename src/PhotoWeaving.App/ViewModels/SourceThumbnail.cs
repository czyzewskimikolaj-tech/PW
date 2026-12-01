using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using PhotoWeaving.Core.Model;
using PhotoWeaving.Imaging.Color;
using PhotoWeaving.Imaging.Import;

namespace PhotoWeaving.App.ViewModels;

/// <summary>
/// Small picture of a source for the sources list, downscaled from its editing proxy. Owns a copy of the pixels only
/// (<see cref="Bytes"/>), never the proxy. Create and dispose on the UI thread.
/// </summary>
public sealed class SourceThumbnail : IDisposable
{
    /// <summary>Longer side in pixels; the shorter side keeps the proxy's aspect ratio.</summary>
    public const int SizePx = 32;

    /// <summary>Samples per axis averaged into one thumbnail pixel (a box filter without reading the whole proxy).</summary>
    private const int SamplesPerAxis = 8;

    private WriteableBitmap? _image;

    private SourceThumbnail(WriteableBitmap image, int width, int height)
    {
        _image = image;
        Width = width;
        Height = height;
    }

    public int Width { get; }
    public int Height { get; }

    /// <summary>Pixel memory held by the thumbnail.</summary>
    public long Bytes => (long)Width * Height * ProxyImage.BytesPerPixel;

    /// <summary>The picture to show; null once disposed.</summary>
    public Bitmap? Image => _image;

    public bool IsDisposed => _image is null;

    /// <summary>
    /// Thumbnail of <paramref name="proxy"/> in the working space <paramref name="space"/>, so it shows the colours the
    /// canvas shows. The downscaled pixels are converted, not the whole proxy.
    /// </summary>
    public static SourceThumbnail FromProxy(ProxyImage proxy, WorkingColorSpace space = WorkingColorSpace.Srgb)
    {
        ArgumentNullException.ThrowIfNull(proxy);
        var pixels = InWorkingSpace(proxy, Downscale(proxy, out int width, out int height), width, height, space);
        var image = new WriteableBitmap(new PixelSize(width, height), new Vector(96, 96), PixelFormat.Rgba8888, AlphaFormat.Premul);
        using (var frame = image.Lock())
        {
            int rowBytes = width * ProxyImage.BytesPerPixel;
            for (int y = 0; y < height; y++)
                Marshal.Copy(pixels, y * rowBytes, frame.Address + y * frame.RowBytes, rowBytes);
        }
        return new SourceThumbnail(image, width, height);
    }

    /// <summary>Thumbnail size for a proxy: longer side <see cref="SizePx"/> (or the proxy's own, if smaller).</summary>
    internal static (int Width, int Height) SizeFor(int proxyWidth, int proxyHeight)
    {
        int longSide = Math.Max(proxyWidth, proxyHeight);
        if (longSide <= SizePx) return (proxyWidth, proxyHeight);
        double scale = (double)SizePx / longSide;
        return (Math.Max(1, (int)Math.Round(proxyWidth * scale)), Math.Max(1, (int)Math.Round(proxyHeight * scale)));
    }

    /// <summary>
    /// Premultiplied RGBA thumbnail pixels of <paramref name="proxy"/> converted from its profile to
    /// <paramref name="space"/>; returned as they are when no conversion is needed.
    /// </summary>
    internal static byte[] InWorkingSpace(ProxyImage proxy, byte[] pixels, int width, int height, WorkingColorSpace space)
    {
        var small = new ProxyImage(width, height, pixels, proxy.Profile, Math.Max(width, proxy.SourceWidthPx),
            Math.Max(height, proxy.SourceHeightPx));
        if (WorkingSpaceProxy.Convert(small, space) is not { } converted) return pixels;
        var samples = converted.Samples.Span;
        var result = new byte[pixels.Length];
        for (int i = 0; i < result.Length; i += 4)
        {
            int alpha = (samples[i + 3] + 128) / 257;
            for (int c = 0; c < 3; c++) result[i + c] = (byte)((samples[i + c] * alpha + 65535 / 2) / 65535);
            result[i + 3] = (byte)alpha;
        }
        return result;
    }

    /// <summary>Premultiplied RGBA pixels of the thumbnail, rows top to bottom without padding.</summary>
    internal static byte[] Downscale(ProxyImage proxy, out int width, out int height)
    {
        (width, height) = SizeFor(proxy.Width, proxy.Height);
        var source = proxy.Pixels.Span;
        int sourceRow = proxy.RowBytes;
        var result = new byte[width * height * ProxyImage.BytesPerPixel];
        double cellW = (double)proxy.Width / width, cellH = (double)proxy.Height / height;
        int nx = Math.Clamp((int)Math.Ceiling(cellW), 1, SamplesPerAxis);
        int ny = Math.Clamp((int)Math.Ceiling(cellH), 1, SamplesPerAxis);
        Span<int> sum = stackalloc int[4];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                sum.Clear();
                for (int j = 0; j < ny; j++)
                {
                    int sy = Math.Min(proxy.Height - 1, (int)((y + (j + 0.5) / ny) * cellH));
                    for (int i = 0; i < nx; i++)
                    {
                        int sx = Math.Min(proxy.Width - 1, (int)((x + (i + 0.5) / nx) * cellW));
                        int at = sy * sourceRow + sx * ProxyImage.BytesPerPixel;
                        for (int c = 0; c < 4; c++) sum[c] += source[at + c];
                    }
                }
                int count = nx * ny, to = (y * width + x) * ProxyImage.BytesPerPixel;
                for (int c = 0; c < 4; c++) result[to + c] = (byte)((sum[c] + count / 2) / count);
            }
        }
        return result;
    }

    public void Dispose()
    {
        _image?.Dispose();
        _image = null;
    }
}
