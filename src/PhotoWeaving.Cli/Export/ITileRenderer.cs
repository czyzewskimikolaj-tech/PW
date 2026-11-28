using PhotoWeaving.Core.Geometry;
using PhotoWeaving.Core.Model;
using PhotoWeaving.Imaging.Export;
using PhotoWeaving.Render.Reference;

namespace PhotoWeaving.Cli.Export;

/// <summary>
/// Renders rectangles of a project frame: premultiplied RGBA, colour encoded in the working space, 8 bit or float32
/// (<see cref="TilePixelFormat"/>). Every pixel depends only on its position, so a tile equals the same region of a
/// full render. Thread-safe. Implemented by <see cref="ShaderTileRenderer"/> (the default) and
/// <see cref="ReferenceTileRenderer"/>.
/// </summary>
public interface ITileRenderer
{
    PixelFrame Frame { get; }

    WorkingColorSpace ColorSpace { get; }

    /// <summary>
    /// Renders <paramref name="rect"/> into <paramref name="destination"/>: row <c>y</c> starts at byte
    /// <c>y * strideBytes</c>. For <see cref="TilePixelFormat.RgbaF32Premultiplied"/> the span holds native-endian floats.
    /// </summary>
    void Render(TileRect rect, TilePixelFormat format, Span<byte> destination, int strideBytes, CancellationToken cancellationToken);
}

/// <summary><see cref="ITileRenderer"/> over the CPU <see cref="ReferenceRenderer"/>; cancellation is checked every <see cref="ChunkRows"/> rows.</summary>
public sealed class ReferenceTileRenderer(ReferenceRenderer renderer) : ITileRenderer
{
    public const int ChunkRows = 64;

    public PixelFrame Frame => renderer.Frame;

    public WorkingColorSpace ColorSpace => renderer.Project.ColorSpace;

    public ReferenceRenderer Renderer => renderer;

    public void Render(TileRect rect, TilePixelFormat format, Span<byte> destination, int strideBytes, CancellationToken cancellationToken)
    {
        if (rect.Width < 1 || rect.Height < 1 || rect.X < 0 || rect.Y < 0 || rect.X + rect.Width > Frame.WidthPx || rect.Y + rect.Height > Frame.HeightPx)
            throw new ArgumentOutOfRangeException(nameof(rect), rect, "Rectangle outside the frame.");
        var bpp = format == TilePixelFormat.RgbaF32Premultiplied ? 16 : 4;
        if (strideBytes < rect.Width * bpp || (format == TilePixelFormat.RgbaF32Premultiplied && strideBytes % 4 != 0))
            throw new ArgumentOutOfRangeException(nameof(strideBytes));
        for (var y = 0; y < rect.Height; y += ChunkRows)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var part = new TileRect(rect.X, rect.Y + y, rect.Width, Math.Min(ChunkRows, rect.Height - y));
            var dest = destination[(y * strideBytes)..];
            if (format == TilePixelFormat.RgbaF32Premultiplied)
                renderer.RenderF32(part, System.Runtime.InteropServices.MemoryMarshal.Cast<byte, float>(dest), strideBytes / 4);
            else
                renderer.Render8(part, dest, strideBytes);
        }
    }
}
