using NetVips;
using PhotoWeaving.Core.Model;

namespace PhotoWeaving.Imaging.Import;

/// <summary>Metadata and proxy of one imported source.</summary>
public sealed record ImportResult(SourceInfo Info, ProxyImage Proxy);

/// <summary>
/// Reads sources (JPEG, PNG, WebP, TIFF 8/16 bit) and builds proxies. Files are only read, never
/// written or locked beyond the call. Every failure is an <see cref="ImportException"/>, cancellation an
/// <see cref="OperationCanceledException"/>. Synchronous and thread-safe; call from a background thread.
/// </summary>
public static class SourceImporter
{
    /// <summary>Longer side of a proxy; smaller sources are not enlarged.</summary>
    public const int ProxyLongSidePx = 2560;

    private const string OrientationField = "orientation";
    private const string IccField = "icc-profile-data";

    /// <summary>Reads the header only: format, size after orientation, depth, alpha, ICC profile.</summary>
    /// <exception cref="ImportException">Inaccessible, unsupported, damaged header, CMYK or above 150 Mpx.</exception>
    public static SourceInfo Inspect(string path, CancellationToken cancel = default)
    {
        var full = FullPath(path);
        cancel.ThrowIfCancellationRequested();
        var format = Sniff(full);
        using var image = Open(full, format, shrink: 1);
        return ReadInfo(full, format, image);
    }

    /// <summary>
    /// Reads metadata and decodes the proxy: longer side <see cref="ProxyLongSidePx"/>, EXIF orientation applied,
    /// downscaled on premultiplied values, stored as <see cref="ProxyPixelFormat.Rgba8888Premultiplied"/> in the
    /// source's colour profile. Truncated or damaged pixel data is an error, never a silently grey image.
    /// </summary>
    /// <param name="progress">Fraction 0–1 of the decode, where libvips reports it; 1 at the end.</param>
    /// <exception cref="ImportException">See <see cref="ImportErrorCode"/>.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancel"/> was signalled.</exception>
    public static ImportResult Import(string path, IProgress<double>? progress = null, CancellationToken cancel = default)
    {
        var full = FullPath(path);
        cancel.ThrowIfCancellationRequested();
        var format = Sniff(full);
        var header = Open(full, format, shrink: 1);
        try
        {
            var info = ReadInfo(full, format, header);
            cancel.ThrowIfCancellationRequested();
            var shrink = format == SourceFormat.Jpeg ? JpegShrink(info) : 1;
            if (shrink > 1)
            {
                header.Dispose();
                header = Open(full, format, shrink);
            }
            var proxy = BuildProxy(header, info, progress, cancel);
            progress?.Report(1.0);
            return new ImportResult(info, proxy);
        }
        catch (VipsException e)
        {
            cancel.ThrowIfCancellationRequested();
            throw new ImportException(ImportErrorCode.Corrupt, full, $"Image data is damaged or truncated: {FirstLine(e)}", e);
        }
        finally
        {
            header.Dispose();
        }
    }

    /// <summary>
    /// Opens the full-resolution pixels in stored orientation for sequential reading (pyramid build) and checks they
    /// still match <paramref name="expected"/>. The caller disposes the image.
    /// </summary>
    /// <exception cref="ImportException">Unreadable, or the file no longer matches <paramref name="expected"/> (Corrupt).</exception>
    internal static Image OpenFullResolution(string path, SourceInfo expected)
    {
        var full = FullPath(path);
        var format = Sniff(full);
        var image = Open(full, format, shrink: 1);
        try
        {
            var info = ReadInfo(full, format, image);
            if (info.StoredWidthPx != expected.StoredWidthPx || info.StoredHeightPx != expected.StoredHeightPx
                || info.BitsPerChannel != expected.BitsPerChannel || info.HasAlpha != expected.HasAlpha
                || info.IsGrayscale != expected.IsGrayscale || info.Orientation != expected.Orientation)
                throw new ImportException(ImportErrorCode.Corrupt, full, "The file changed since it was inspected.");
            return image;
        }
        catch
        {
            image.Dispose();
            throw;
        }
    }

    internal static string FirstErrorLine(Exception e) => FirstLine(e);

    private static string FullPath(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        VipsSetup.Ensure();
        return Path.GetFullPath(path);
    }

    /// <summary>Detects the container from its signature; also proves the file can be opened for reading.</summary>
    private static SourceFormat Sniff(string path)
    {
        Span<byte> head = stackalloc byte[12];
        int read;
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 1);
            read = fs.ReadAtLeast(head, head.Length, throwOnEndOfStream: false);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            throw new ImportException(ImportErrorCode.Inaccessible, path, $"Cannot read the file: {e.Message}", e);
        }
        head = head[..read];
        if (read == 0) throw new ImportException(ImportErrorCode.Corrupt, path, "The file is empty.");
        if (head.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xD8, 0xFF])) return SourceFormat.Jpeg;
        if (head.StartsWith((ReadOnlySpan<byte>)[0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A])) return SourceFormat.Png;
        if (head.Length >= 12 && head[..4].SequenceEqual("RIFF"u8) && head[8..12].SequenceEqual("WEBP"u8))
            return SourceFormat.WebP;
        // Classic TIFF (42) and BigTIFF (43), both byte orders.
        if (head.Length >= 4 && ((head[0] == 'I' && head[1] == 'I' && head[2] is 42 or 43 && head[3] == 0)
                              || (head[0] == 'M' && head[1] == 'M' && head[2] == 0 && head[3] is 42 or 43)))
            return SourceFormat.Tiff;
        if (read < 3 || IsPrefixOfKnownSignature(head))
            throw new ImportException(ImportErrorCode.Corrupt, path, "The file is too short to be an image.");
        throw new ImportException(ImportErrorCode.UnsupportedFormat, path,
            "Unsupported file content; supported formats are JPEG, PNG, WebP and TIFF.");
    }

    private static bool IsPrefixOfKnownSignature(ReadOnlySpan<byte> head)
    {
        ReadOnlySpan<byte> png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
        return head.Length < 8 && (png.StartsWith(head) || "RIFF"u8.StartsWith(head) || "II*\0"u8.StartsWith(head)
                                   || "MM\0*"u8.StartsWith(head) || ((ReadOnlySpan<byte>)[0xFF, 0xD8, 0xFF]).StartsWith(head));
    }

    /// <summary>
    /// Lazy libvips image (header read, pixels decoded on demand) with the loader for the sniffed format only.
    /// Sequential access keeps memory bounded; <c>fail-on truncated</c> turns a truncated file into an error.
    /// </summary>
    private static Image Open(string path, SourceFormat format, int shrink)
    {
        try
        {
            const Enums.Access seq = Enums.Access.Sequential;
            const Enums.FailOn fail = Enums.FailOn.Truncated;
            return format switch
            {
                SourceFormat.Jpeg => Image.Jpegload(path, shrink: shrink, access: seq, failOn: fail, revalidate: true),
                SourceFormat.Png => Image.Pngload(path, access: seq, failOn: fail, revalidate: true),
                SourceFormat.WebP => Image.Webpload(path, access: seq, failOn: fail, revalidate: true),
                SourceFormat.Tiff => Image.Tiffload(path, access: seq, failOn: fail, revalidate: true),
                _ => throw new ArgumentOutOfRangeException(nameof(format)),
            };
        }
        catch (VipsException e)
        {
            throw new ImportException(ImportErrorCode.Corrupt, path, $"Cannot read the {format} header: {FirstLine(e)}", e);
        }
    }

    private static SourceInfo ReadInfo(string path, SourceFormat format, Image image)
    {
        var w = image.Width;
        var h = image.Height;
        if ((long)w * h > CanvasLimits.MaxPixels)
            throw new ImportException(ImportErrorCode.TooLarge, path,
                $"The image has {w} × {h} px ({(long)w * h / 1e6:0.#} Mpx); the limit is {CanvasLimits.MaxPixels / 1_000_000} Mpx.");

        var interpretation = image.Interpretation;
        if (interpretation == Enums.Interpretation.Cmyk)
            throw new ImportException(ImportErrorCode.Cmyk, path, "CMYK images are not supported; convert the file to RGB.");
        if (interpretation is not (Enums.Interpretation.Srgb or Enums.Interpretation.Rgb or Enums.Interpretation.Rgb16
                or Enums.Interpretation.Bw or Enums.Interpretation.Grey16 or Enums.Interpretation.Multiband))
            throw new ImportException(ImportErrorCode.UnsupportedFormat, path, $"Unsupported colour space {interpretation}.");

        var bits = image.Format switch
        {
            Enums.BandFormat.Uchar => 8,
            Enums.BandFormat.Ushort => 16,
            _ => throw new ImportException(ImportErrorCode.UnsupportedFormat, path,
                $"Unsupported sample format {image.Format}; only 8 and 16 bit per channel are supported."),
        };
        var bands = image.Bands;
        if (bands is < 1 or > 4)
            throw new ImportException(ImportErrorCode.UnsupportedFormat, path, $"Unsupported number of channels: {bands}.");
        var hasAlpha = bands is 2 or 4;
        var gray = bands <= 2;

        var orientation = ExifOrientation.Normal;
        if (image.Contains(OrientationField) && image.Get(OrientationField) is int o && o is >= 1 and <= 8)
            orientation = (ExifOrientation)o;
        var swap = orientation >= ExifOrientation.Transpose;

        var profile = SourceColorProfile.AssumedSrgb;
        if (image.Contains(IccField) && image.Get(IccField) is byte[] { Length: > 0 } icc)
            profile = SourceColorProfile.Embedded(icc);

        return new SourceInfo(format, swap ? h : w, swap ? w : h, w, h, orientation, bits, hasAlpha, gray, profile);
    }

    /// <summary>
    /// JPEG shrink-on-load: DCT scaling by the largest of 1/2/4/8 that does not go below the proxy size; the Lanczos
    /// resize does the rest. Decoding a 108 Mpx JPEG at 1/4 instead of 1/2 saves about 15–25 % of the import time.
    /// </summary>
    private static int JpegShrink(SourceInfo info)
    {
        var factor = (double)info.LongSidePx / ProxyLongSidePx;
        return factor >= 8 ? 8 : factor >= 4 ? 4 : factor >= 2 ? 2 : 1;
    }

    /// <summary>Proxy size for a source of the given size: longer side <see cref="ProxyLongSidePx"/>, never enlarged.</summary>
    public static (int Width, int Height) ProxySize(int widthPx, int heightPx)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(widthPx);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(heightPx);
        var longSide = Math.Max(widthPx, heightPx);
        if (longSide <= ProxyLongSidePx) return (widthPx, heightPx);
        var scale = (double)ProxyLongSidePx / longSide;
        int Side(int s) => s == longSide ? ProxyLongSidePx : Math.Clamp((int)Math.Round(s * scale), 1, ProxyLongSidePx);
        return (Side(widthPx), Side(heightPx));
    }

    private static ProxyImage BuildProxy(Image loaded, SourceInfo info, IProgress<double>? progress, CancellationToken cancel)
    {
        var maxValue = info.BitsPerChannel == 16 ? 65535.0 : 255.0;
        var (storedW, storedH) = ProxySize(info.StoredWidthPx, info.StoredHeightPx);
        var colourBands = info.IsGrayscale ? 1 : 3;

        var resize = storedW != loaded.Width || storedH != loaded.Height;
        Image Resize(Image image) => resize
            ? image.Resize((double)storedW / loaded.Width, kernel: Enums.Kernel.Lanczos3, vscale: (double)storedH / loaded.Height)
            : image.Copy();

        // With alpha: premultiply at source depth, so transparent pixels' colour does not bleed into the edge when
        // resampling. Without alpha: resize in the native format (libvips' integer path is several times faster).
        Image resized;
        if (info.HasAlpha)
        {
            using var premultiplied = loaded.Premultiply(maxAlpha: maxValue);
            resized = Resize(premultiplied);
        }
        else
        {
            resized = Resize(loaded);
        }
        using var _ = resized;
        using var scaled = info.BitsPerChannel == 16 ? resized * (1.0 / 257.0) : resized.Copy();
        using var rounded = scaled.Format == Enums.BandFormat.Uchar ? scaled.Copy() : scaled.Rint();
        using var bytes = rounded.Cast(Enums.BandFormat.Uchar);
        using var rgba = ToRgba(bytes, colourBands, info.HasAlpha);
        using var tagged = rgba.Copy(interpretation: Enums.Interpretation.Srgb);

        if (progress is not null || cancel.CanBeCanceled)
            tagged.SetProgress(new PercentProgress(progress), cancel);

        byte[] pixels;
        int width = tagged.Width, height = tagged.Height;
        if (info.Orientation == ExifOrientation.Normal)
        {
            pixels = tagged.WriteToMemory<byte>();
        }
        else
        {
            // Rotation reads the image out of order, which a sequential loader cannot serve: render first, then rotate.
            using var buffered = tagged.CopyMemory();
            cancel.ThrowIfCancellationRequested();
            using var oriented = Orient(buffered, info.Orientation);
            pixels = oriented.WriteToMemory<byte>();
            (width, height) = (oriented.Width, oriented.Height);
        }
        cancel.ThrowIfCancellationRequested();
        return new ProxyImage(width, height, pixels, info.Profile, info.WidthPx, info.HeightPx);
    }

    /// <summary>Expands to 4 bands; with alpha, clamps colour to ≤ alpha (Lanczos overshoot) to keep valid premultiplied data.</summary>
    private static Image ToRgba(Image image, int colourBands, bool hasAlpha)
    {
        using var colour = image.ExtractBand(0, n: colourBands);
        using var rgb = colourBands == 1 ? colour.Bandjoin(colour, colour) : colour.Copy();
        if (!hasAlpha) return rgb.BandjoinConst([255.0]);
        using var alpha = image.ExtractBand(colourBands);
        using var over = rgb > alpha;
        using var clamped = over.Ifthenelse(alpha, rgb);
        return clamped.Bandjoin(alpha);
    }

    private static Image Orient(Image image, ExifOrientation orientation)
    {
        switch (orientation)
        {
            case ExifOrientation.Normal: return image.Copy();
            case ExifOrientation.FlipHorizontal: return image.FlipHor();
            case ExifOrientation.Rotate180: return image.Rot180();
            case ExifOrientation.FlipVertical: return image.FlipVer();
            case ExifOrientation.Rotate90: return image.Rot90();
            case ExifOrientation.Rotate270: return image.Rot270();
            case ExifOrientation.Transpose:
            {
                using var r = image.Rot90();
                return r.FlipHor();
            }
            case ExifOrientation.Transverse:
            {
                using var r = image.Rot270();
                return r.FlipHor();
            }
            default: throw new ArgumentOutOfRangeException(nameof(orientation));
        }
    }

    private static string FirstLine(Exception e)
    {
        var text = e.Message.Trim();
        var cut = text.IndexOf('\n');
        return cut < 0 ? text : text[..cut].Trim();
    }

    private sealed class PercentProgress(IProgress<double>? target) : IProgress<int>
    {
        public void Report(int value) => target?.Report(Math.Clamp(value / 100.0, 0.0, 1.0));
    }
}
