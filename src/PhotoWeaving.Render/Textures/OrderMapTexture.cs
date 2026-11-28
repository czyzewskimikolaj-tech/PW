using PhotoWeaving.Core.Weave;
using SkiaSharp;

namespace PhotoWeaving.Render.Textures;

/// <summary>
/// Order map (<see cref="OrderMap"/>) as a Skia image for the shader: RGBA8888 without a colour space,
/// R G B = the 24 bits of <see cref="OrderTexel.Pack"/>, A = 255 (opaque, so neither premultiplication nor colour
/// management touches RGB). The shader samples it with <see cref="SKImage.ToRawShader(SKShaderTileMode, SKShaderTileMode, SKSamplingOptions)"/>
/// and <see cref="Sampling"/>.
/// <para>
/// The pixels live in one CPU buffer; <see cref="Update"/> converts only the rectangles that <see cref="OrderMap.Update"/>
/// returned and replaces <see cref="Image"/> by a new image over the same buffer (new unique ID, so a GPU cache keyed
/// by it uploads again). Callers fetch <see cref="Image"/> after each update and do not update during a render that
/// still reads the previous image.
/// </para>
/// </summary>
public sealed class OrderMapTexture : IDisposable
{
    public const int BytesPerTexel = 4;

    public static readonly SKSamplingOptions Sampling = new(SKFilterMode.Nearest, SKMipmapMode.None);

    public static SKImageInfo Info => new(OrderMap.Width, OrderMap.Height, SKColorType.Rgba8888, SKAlphaType.Opaque);

    private readonly SKBitmap _bitmap;
    private SKImage? _image;

    public OrderMapTexture(OrderMap map)
    {
        ArgumentNullException.ThrowIfNull(map);
        _bitmap = new SKBitmap(Info);
        if (_bitmap.RowBytes != OrderMap.Width * BytesPerTexel) throw new InvalidOperationException("Unexpected row stride.");
        Update(map, [new TexelRect(0, 0, OrderMap.Width, OrderMap.Height)]);
    }

    /// <summary>Texels converted by the last <see cref="Update"/> (or the constructor).</summary>
    public long LastUpdatedTexels { get; private set; }

    /// <summary>Current image of the map; replaced by each non-empty <see cref="Update"/>.</summary>
    public SKImage Image => _image ??= SKImage.FromPixels(_bitmap.PeekPixels())
        ?? throw new InvalidOperationException("Order map image failed.");

    /// <summary>Copies the rectangles <paramref name="dirty"/> of <paramref name="map"/> into the texture.</summary>
    public void Update(OrderMap map, IReadOnlyList<TexelRect> dirty)
    {
        ArgumentNullException.ThrowIfNull(map);
        ArgumentNullException.ThrowIfNull(dirty);
        LastUpdatedTexels = 0;
        if (dirty.Count == 0) return;
        _image?.Dispose();
        _image = null;
        var src = map.Rgb;
        var dst = _bitmap.GetPixelSpan();
        foreach (var r in dirty)
        {
            if (r.X < 0 || r.Y < 0 || r.Width < 0 || r.Height < 0 || r.X + r.Width > OrderMap.Width || r.Y + r.Height > OrderMap.Height)
                throw new ArgumentOutOfRangeException(nameof(dirty), r, "Rectangle outside the order map.");
            for (var y = r.Y; y < r.Y + r.Height; y++)
            {
                var s = src.Slice((y * OrderMap.Width + r.X) * OrderMap.BytesPerTexel, r.Width * OrderMap.BytesPerTexel);
                var d = dst.Slice((y * OrderMap.Width + r.X) * BytesPerTexel, r.Width * BytesPerTexel);
                for (int i = 0, j = 0; i < s.Length; i += OrderMap.BytesPerTexel, j += BytesPerTexel)
                {
                    d[j] = s[i];
                    d[j + 1] = s[i + 1];
                    d[j + 2] = s[i + 2];
                    d[j + 3] = 255;
                }
            }
            LastUpdatedTexels += (long)r.Width * r.Height;
        }
    }

    public void Dispose()
    {
        _image?.Dispose();
        _image = null;
        _bitmap.Dispose();
    }
}
