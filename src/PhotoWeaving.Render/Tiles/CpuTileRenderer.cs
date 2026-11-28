using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using PhotoWeaving.Core.Geometry;
using PhotoWeaving.Render.Reference;
using PhotoWeaving.Render.Shader;
using SkiaSharp;

namespace PhotoWeaving.Render.Tiles;

/// <summary>
/// CPU render of the weave shader on a SkiaSharp raster surface (the export path and the pattern for the
/// GPU preview). Output matches <see cref="Reference.ReferenceRenderer"/>: packed rows, RGBA premultiplied, encoded in
/// the working space; 8 bit (<see cref="SKColorType.Rgba8888"/>) or float32 (<see cref="SKColorType.RgbaF32"/>,
/// 16-bit export). Every pixel depends only on its frame position, so tiles assemble into the bytes of a
/// render in one piece. Thread-safe: tiles may be rendered concurrently.
/// <para>Without an explicit variant a tile reads its source crops once and is drawn in blocks of the frame grid of
/// <paramref name="variantBlock"/> px, each with the tile's variant reduced to the block's content
/// (<see cref="ShaderScene.Reduce"/>) and the tile's uniforms, so a block computes the bytes of the tile variant.</para>
/// <para>With <paramref name="fallback"/>, a grid cell whose <see cref="WeaveShader.CellVariant"/> (plus
/// its Bézier layers) exceeds the SkSL size limit is computed by the reference renderer instead. The verdict depends
/// on the cell alone, so the tile grid does not change which pixels take that path.</para>
/// </summary>
public sealed class CpuTileRenderer(WeaveShader shader, int variantBlock = CpuTileRenderer.DefaultVariantBlock,
    Func<ReferenceRenderer>? fallback = null)
{
    public const int TileSize = TilePlan.BaseTileSize;
    public const int DefaultVariantBlock = 128;

    private readonly int _block = Math.Max(1, variantBlock);
    private readonly Lazy<ReferenceRenderer>? _fallback = fallback is null ? null : new Lazy<ReferenceRenderer>(fallback);
    private readonly ConcurrentDictionary<(int X, int Y), bool> _cells = new();
    private long _referenceCells;

    public WeaveShader Shader { get; } = shader ?? throw new ArgumentNullException(nameof(shader));

    /// <summary>Grid cells drawn so far (with a fallback; each counted once).</summary>
    public long CheckedCells => _cells.Count;

    /// <summary>Of <see cref="CheckedCells"/>, the cells computed by the reference renderer.</summary>
    public long ReferenceCells => Interlocked.Read(ref _referenceCells);

    /// <summary>
    /// Surface for a tile instead of a raster surface (tests draw the same SkSL on a GPU surface); a surface
    /// without pixels in memory is read back with <see cref="SKSurface.ReadPixels"/>. Not thread-safe with a GPU context.
    /// </summary>
    internal Func<SKImageInfo, SKSurface?>? SurfaceFactory { get; init; }

    /// <summary>
    /// <paramref name="rect"/> with <paramref name="variant"/> in one draw, or by default with the reduced variants of
    /// its blocks (<see cref="WeaveShader.VariantFor(TileRect)"/>).
    /// </summary>
    public float[] RenderF32(TileRect rect, ShaderVariant? variant = null)
    {
        var result = new float[checked(rect.Width * rect.Height * 4)];
        Draw(rect, variant, SKColorType.RgbaF32, MemoryMarshal.AsBytes(result.AsSpan()));
        return result;
    }

    /// <inheritdoc cref="RenderF32(TileRect, ShaderVariant?)"/>
    public byte[] Render8(TileRect rect, ShaderVariant? variant = null)
    {
        var result = new byte[checked(rect.Width * rect.Height * 4)];
        Draw(rect, variant, SKColorType.Rgba8888, result);
        return result;
    }

    /// <summary><paramref name="rect"/> as tiles of <paramref name="tileSize"/> (each with its own variant), assembled.</summary>
    public float[] RenderF32Tiled(TileRect rect, int tileSize = TileSize)
    {
        var result = new float[checked(rect.Width * rect.Height * 4)];
        Parallel.ForEach(Tiles(rect, tileSize), t =>
        {
            var px = RenderF32(t);
            for (var row = 0; row < t.Height; row++)
                px.AsSpan(row * t.Width * 4, t.Width * 4).CopyTo(result.AsSpan(((t.Y - rect.Y + row) * rect.Width + t.X - rect.X) * 4));
        });
        return result;
    }

    /// <inheritdoc cref="RenderF32Tiled"/>
    public byte[] Render8Tiled(TileRect rect, int tileSize = TileSize)
    {
        var result = new byte[checked(rect.Width * rect.Height * 4)];
        Parallel.ForEach(Tiles(rect, tileSize), t =>
        {
            var px = Render8(t);
            for (var row = 0; row < t.Height; row++)
                px.AsSpan(row * t.Width * 4, t.Width * 4).CopyTo(result.AsSpan(((t.Y - rect.Y + row) * rect.Width + t.X - rect.X) * 4));
        });
        return result;
    }

    public static IEnumerable<TileRect> Tiles(TileRect rect, int tileSize)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(tileSize, 1);
        for (var y = rect.Y; y < rect.Y + rect.Height; y += tileSize)
            for (var x = rect.X; x < rect.X + rect.Width; x += tileSize)
                yield return new TileRect(x, y, Math.Min(tileSize, rect.X + rect.Width - x), Math.Min(tileSize, rect.Y + rect.Height - y));
    }

    private void Draw(TileRect rect, ShaderVariant? variant, SKColorType type, Span<byte> destination)
    {
        var f = Shader.Frame;
        if (rect.Width < 1 || rect.Height < 1 || rect.X < 0 || rect.Y < 0 || rect.X + rect.Width > f.WidthPx || rect.Y + rect.Height > f.HeightPx)
            throw new ArgumentOutOfRangeException(nameof(rect), $"Rectangle {rect} outside frame {f.WidthPx}x{f.HeightPx}.");
        if (!Shader.HasBeziers)
        {
            DrawTile(rect, null, variant, type, destination);
            return;
        }
        var bpp = type == SKColorType.RgbaF32 ? 16 : 4;
        foreach (var (piece, tile) in Shader.Pieces(rect))
        {
            var buffer = new byte[piece.Width * piece.Height * bpp];
            DrawTile(piece, tile, variant, type, buffer);
            for (var row = 0; row < piece.Height; row++)
                buffer.AsSpan(row * piece.Width * bpp, piece.Width * bpp)
                    .CopyTo(destination.Slice(((piece.Y - rect.Y + row) * rect.Width + piece.X - rect.X) * bpp));
        }
    }

    /// <summary>One tile, or the part of one plan tile (<paramref name="planned"/>) with its layer atlases.</summary>
    private void DrawTile(TileRect rect, PlannedTile? planned, ShaderVariant? variant, SKColorType type, Span<byte> destination)
    {
        var owned = new List<IDisposable>();
        try
        {
            var tileVariant = variant ?? Shader.VariantFor(rect);
            var crops = Shader.Crops(rect, tileVariant, owned);
            var layers = planned is null ? null : Shader.BakeLayers(rect, planned, owned);
            if (layers is not null) crops = crops with { Layers = layers };
            var info = new SKImageInfo(rect.Width, rect.Height, type, SKAlphaType.Premul);
            using var surface = (SurfaceFactory is null ? SKSurface.Create(info) : SurfaceFactory(info))
                ?? throw new InvalidOperationException("Surface failed.");
            var blocks = variant is null ? GridBlocks(rect) : [rect];
            List<TileRect>? reference = null;
            foreach (var block in blocks)
            {
                if (variant is null && _fallback is not null && NeedsReference(block, planned, layers))
                {
                    (reference ??= []).Add(block);
                    continue;
                }
                var v = variant ?? Shader.VariantFor(block, tileVariant, crops);
                if (layers is not null) v = Shader.WithLayers(v, block, layers);
                using var paint = new SKPaint { Shader = Shader.Build(v, crops, owned), BlendMode = SKBlendMode.Src };
                surface.Canvas.DrawRect(block.X - rect.X, block.Y - rect.Y, block.Width, block.Height, paint);
            }
            var rowBytes = info.RowBytes;
            using (var pixmap = surface.PeekPixels())
            {
                if (pixmap is null)
                    ReadBack(surface, info, destination);
                else
                {
                    var src = pixmap.GetPixelSpan();
                    for (var row = 0; row < rect.Height; row++)
                        src.Slice(row * pixmap.RowBytes, rowBytes).CopyTo(destination.Slice(row * rowBytes));
                }
            }
            if (reference is not null)
                foreach (var block in reference) DrawReference(block, rect, type, destination);
        }
        finally
        {
            for (var i = owned.Count - 1; i >= 0; i--) owned[i].Dispose();
        }
    }

    /// <summary>Parts of <paramref name="rect"/> in the cells of the frame grid of the variant block size.</summary>
    private IEnumerable<TileRect> GridBlocks(TileRect rect)
    {
        var s = _block;
        for (var y = rect.Y; y < rect.Y + rect.Height; y = (y / s + 1) * s)
            for (var x = rect.X; x < rect.X + rect.Width; x = (x / s + 1) * s)
                yield return new TileRect(x, y, Math.Min((x / s + 1) * s, rect.X + rect.Width) - x,
                    Math.Min((y / s + 1) * s, rect.Y + rect.Height) - y);
    }

    /// <summary>
    /// Whether the grid cell of <paramref name="block"/> (within plan tile <paramref name="planned"/>) is over the SkSL
    /// limit. The verdict is cached per cell and computed from the whole cell, never from the drawn part.
    /// </summary>
    private bool NeedsReference(TileRect block, PlannedTile? planned, BezierTileLayers? layers)
    {
        var f = Shader.Frame;
        int x0 = block.X / _block * _block, y0 = block.Y / _block * _block;
        int x1 = Math.Min(x0 + _block, f.WidthPx), y1 = Math.Min(y0 + _block, f.HeightPx);
        if (planned is not null)
        {
            var p = planned.Rect;
            (x0, y0) = (Math.Max(x0, p.X), Math.Max(y0, p.Y));
            (x1, y1) = (Math.Min(x1, p.X + p.Width), Math.Min(y1, p.Y + p.Height));
        }
        if (_cells.TryGetValue((x0, y0), out var known)) return known;
        var cell = new TileRect(x0, y0, x1 - x0, y1 - y0);
        var v = Shader.CellVariant(cell);
        if (planned is not null)
        {
            var t = layers?.Tile;
            if (layers is not null && t is { } r && cell.X >= r.X && cell.Y >= r.Y && x1 <= r.X + r.Width && y1 <= r.Y + r.Height)
                v = Shader.WithLayers(v, cell, layers);
            else
            {
                var owned = new List<IDisposable>();
                try { v = Shader.WithLayers(v, cell, Shader.BakeLayers(cell, planned, owned)); }
                finally { owned.ForEach(d => d.Dispose()); }
            }
        }
        var reference = !Shader.Fits(v);
        if (_cells.TryAdd((x0, y0), reference) && reference) Interlocked.Increment(ref _referenceCells);
        return reference;
    }

    private void DrawReference(TileRect block, TileRect rect, SKColorType type, Span<byte> destination)
    {
        var f32 = type == SKColorType.RgbaF32;
        var bpp = f32 ? 16 : 4;
        var stride = rect.Width * bpp;
        var dest = destination[((block.Y - rect.Y) * stride + (block.X - rect.X) * bpp)..];
        var renderer = _fallback!.Value;
        if (f32) renderer.RenderF32(block, MemoryMarshal.Cast<byte, float>(dest), stride / 4);
        else renderer.Render8(block, dest, stride);
    }

    private static unsafe void ReadBack(SKSurface surface, SKImageInfo info, Span<byte> destination)
    {
        fixed (byte* p = destination)
            if (!surface.ReadPixels(info, (IntPtr)p, info.RowBytes, 0, 0))
                throw new InvalidOperationException($"Reading {info.ColorType} pixels back failed.");
    }
}
