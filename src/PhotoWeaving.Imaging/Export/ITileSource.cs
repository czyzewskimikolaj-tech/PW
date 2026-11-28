using PhotoWeaving.Core.Geometry;
using PhotoWeaving.Core.Model;

namespace PhotoWeaving.Imaging.Export;

/// <summary>Pixel layout of a rendered tile. Both are premultiplied RGBA, colour values encoded in the working space.</summary>
public enum TilePixelFormat
{
    /// <summary>4 bytes per pixel, R G B A, 0–255.</summary>
    Rgba8Premultiplied,

    /// <summary>16 bytes per pixel, 4 × float32 R G B A, 0–1 (RgbaF32 for 16-bit export).</summary>
    RgbaF32Premultiplied,
}

/// <summary>
/// Canvas pixels for export, produced tile by tile (CPU render, tiles 1024 px). Implemented by the renderer.
/// The exporter requests each canvas pixel exactly once, band by band from the top; tiles of one band may be requested
/// concurrently from several threads, so <see cref="RenderTile"/> must be thread-safe.
/// </summary>
public interface ITileSource
{
    int Width { get; }

    int Height { get; }

    /// <summary>Largest tile edge the source renders in one call (1024, <see cref="TilePlan.BaseTileSize"/>).</summary>
    int TileSize { get; }

    TilePixelFormat PixelFormat { get; }

    /// <summary>Working space of the project; the colour values of the tiles are encoded in it.</summary>
    WorkingColorSpace ColorSpace { get; }

    /// <summary>
    /// Renders <paramref name="rect"/> (Width and Height ≤ <see cref="TileSize"/>) into <paramref name="destination"/>:
    /// row <c>y</c> of the tile starts at byte <c>y * strideBytes</c>, pixels are tightly packed within a row.
    /// For <see cref="TilePixelFormat.RgbaF32Premultiplied"/> the span is 16-byte aligned and holds native-endian floats.
    /// </summary>
    void RenderTile(TileRect rect, Span<byte> destination, int strideBytes, CancellationToken cancellationToken);
}
