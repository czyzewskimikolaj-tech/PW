using SkiaSharp;

namespace PhotoWeaving.Render.Textures;

/// <summary>
/// Shadow sampling of one single Bézier strip as caster, already limited so blur + |offset| fits the strip's
/// shadow limit: the shadow it casts on pixel p uses its edge at q = p − offset, ramped over <see cref="RampWidthPx"/>.
/// </summary>
/// <param name="Casts">False: the strip casts no shadow (caster ramp 0).</param>
public readonly record struct BezierCasterSample(double OffsetXPx, double OffsetYPx, double RampWidthPx, bool Casts = true);

/// <summary>
/// One decoded layer texel. <see cref="SignedDistancePx"/> = half width − distance to the polyline at the pixel centre
/// (positive inside); <see cref="CasterRamp"/> = clamp(sd(q) / ramp width + 0.5, 0, 1) at q = p − offset of the strip,
/// 0 without caster samples.
/// </summary>
public readonly record struct BezierLayerTexel(int ListIndex, double SignedDistancePx, double CasterRamp);

/// <summary>Which of the two layer atlas textures.</summary>
public enum BezierLayerTexture
{
    /// <summary>RGB = signed distance at the pixel, 24-bit offset binary, R = high byte.</summary>
    Distance = 0,

    /// <summary>R = list index + 1 (0 = empty slot), GB = caster ramp, 16-bit unorm, G = high byte.</summary>
    Identity = 1,
}

/// <summary>
/// Layer atlases of the single Bézier strips of one tile: two RGBA8 textures of <see cref="Width"/> ×
/// <see cref="Height"/> with the same slot layout, A = 255 (so premultiplication leaves RGB intact), sampled without
/// filtering or colour management. A tile of size S (1024, 512, 256) uses slots of S × S, row by row from the top left;
/// tile-local pixel (x, y) of slot k is texel <see cref="SlotOrigin"/>(k, S) + (x, y) in both textures.
/// <para>
/// Slot k of a pixel holds the k-th strip, in list order, whose reach (half width + shadow limit,
/// <see cref="PhotoWeaving.Core.Geometry.BezierStripShape.ReachPx"/>) covers the pixel centre, so the slots of a pixel are
/// packed from 0 and the first empty slot ends its list. A self-crossing strip is one layer: its distance is that of the
/// nearest segment, so its alpha composites once. With several passes, pass j holds layers
/// [j · capacity, (j + 1) · capacity) in slots from 0.
/// </para>
/// </summary>
public sealed class BezierLayerAtlas
{
    public const int Width = 4096;
    public const int Height = 2048;
    public const int BytesPerTexel = 4;
    public const int BytesPerTexture = Width * Height * BytesPerTexel;

    /// <summary>Both textures, CPU side: 64 MiB.</summary>
    public const long BytesTotal = 2L * BytesPerTexture;

    /// <summary>Slots of a 1024 px tile; equals <see cref="PhotoWeaving.Core.Geometry.TilePlanOptions.Default"/>.</summary>
    public const int CapacityAt1024 = Width / 1024 * (Height / 1024);

    public const int FixedMax = (1 << 24) - 1;
    public const int DistanceZero = 1 << 23;
    public const double DistanceStepPx = 1.0 / 256;
    public const double MinDistancePx = -DistanceZero * DistanceStepPx;
    public const double MaxDistancePx = (FixedMax - DistanceZero) * DistanceStepPx;
    public const int RampMax = (1 << 16) - 1;

    private readonly byte[] _distance = new byte[BytesPerTexture];
    private readonly byte[] _identity = new byte[BytesPerTexture];

    public ReadOnlySpan<byte> Pixels(BezierLayerTexture texture) => Buffer(texture);

    private byte[] Buffer(BezierLayerTexture texture) => texture == BezierLayerTexture.Distance ? _distance : _identity;

    public static int SlotsAt(int size) => size is 1024 or 512 or 256
        ? Width / size * (Height / size)
        : throw new ArgumentOutOfRangeException(nameof(size), size, "Tile size must be 1024, 512 or 256.");

    public static (int X, int Y) SlotOrigin(int slot, int size)
    {
        var cols = Width / size;
        if (slot < 0 || slot >= SlotsAt(size)) throw new ArgumentOutOfRangeException(nameof(slot));
        return (slot % cols * size, slot / cols * size);
    }

    /// <summary>Offset binary with step 1/256 px, saturated to [<see cref="MinDistancePx"/>, <see cref="MaxDistancePx"/>].</summary>
    public static int EncodeDistance(double signedDistancePx) =>
        (int)Math.Clamp(Math.Round(signedDistancePx / DistanceStepPx) + DistanceZero, 0, FixedMax);

    public static double DecodeDistance(int q) => (q - DistanceZero) * DistanceStepPx;

    public static int EncodeRamp(double ramp) => (int)Math.Round(Math.Clamp(ramp, 0, 1) * RampMax);

    public static double DecodeRamp(int q) => (double)q / RampMax;

    /// <summary>Texel of slot <paramref name="slot"/> at tile-local pixel (x, y); null when the slot is empty there.</summary>
    public BezierLayerTexel? Read(int slot, int size, int x, int y)
    {
        if ((uint)x >= (uint)size || (uint)y >= (uint)size) throw new ArgumentOutOfRangeException(nameof(x));
        var i = TexelOffset(slot, size, x, y);
        var id = _identity[i];
        if (id == 0) return null;
        var d = (_distance[i] << 16) | (_distance[i + 1] << 8) | _distance[i + 2];
        var r = (_identity[i + 1] << 8) | _identity[i + 2];
        return new BezierLayerTexel(id - 1, DecodeDistance(d), DecodeRamp(r));
    }

    /// <summary>Reference decoder the shader mirrors: slots 0 .. <paramref name="slotCount"/> − 1 up to the first empty one.</summary>
    public IReadOnlyList<BezierLayerTexel> ReadLayers(int size, int slotCount, int x, int y)
    {
        var layers = new List<BezierLayerTexel>();
        for (var k = 0; k < slotCount; k++)
        {
            if (Read(k, size, x, y) is not { } t) break;
            layers.Add(t);
        }
        return layers;
    }

    /// <summary>Copy of one texture as an opaque RGBA8 Skia image (no colour space, bytes unchanged).</summary>
    public SKImage ToImage(BezierLayerTexture texture) =>
        SKImage.FromPixelCopy(new SKImageInfo(Width, Height, SKColorType.Rgba8888, SKAlphaType.Opaque), Buffer(texture))
        ?? throw new InvalidOperationException("Atlas image creation failed.");

    /// <summary>Copy of the top <paramref name="rows"/> texel rows of one texture (the slots a tile uses).</summary>
    public SKImage ToImage(BezierLayerTexture texture, int rows) =>
        SKImage.FromPixelCopy(new SKImageInfo(Width, rows, SKColorType.Rgba8888, SKAlphaType.Opaque), Buffer(texture).AsSpan(0, Width * rows * BytesPerTexel))
        ?? throw new InvalidOperationException("Atlas image creation failed.");

    internal static int TexelOffset(int slot, int size, int x, int y)
    {
        var (ox, oy) = SlotOrigin(slot, size);
        return ((oy + y) * Width + ox + x) * BytesPerTexel;
    }

    /// <summary>Clears the first <paramref name="height"/> rows of <paramref name="width"/> texels of a slot (empty, A = 255).</summary>
    internal void ClearSlot(int slot, int size, int width, int height)
    {
        for (var y = 0; y < height; y++)
        {
            var i = TexelOffset(slot, size, 0, y);
            for (var x = 0; x < width; x++, i += BytesPerTexel)
            {
                _distance[i] = _distance[i + 1] = _distance[i + 2] = 0;
                _identity[i] = _identity[i + 1] = _identity[i + 2] = 0;
                _distance[i + 3] = _identity[i + 3] = 255;
            }
        }
    }

    internal void Write(int offset, int listIndex, double signedDistancePx, double casterRamp)
    {
        var d = EncodeDistance(signedDistancePx);
        var r = EncodeRamp(casterRamp);
        _distance[offset] = (byte)(d >> 16);
        _distance[offset + 1] = (byte)(d >> 8);
        _distance[offset + 2] = (byte)d;
        _distance[offset + 3] = 255;
        _identity[offset] = checked((byte)(listIndex + 1));
        _identity[offset + 1] = (byte)(r >> 8);
        _identity[offset + 2] = (byte)r;
        _identity[offset + 3] = 255;
    }
}
