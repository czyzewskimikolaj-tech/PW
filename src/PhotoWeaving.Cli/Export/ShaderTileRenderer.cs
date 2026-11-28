using PhotoWeaving.Core.Geometry;
using PhotoWeaving.Core.Model;
using PhotoWeaving.Imaging.Export;
using PhotoWeaving.Render.Reference;
using PhotoWeaving.Render.Shader;
using PhotoWeaving.Render.Sources;
using PhotoWeaving.Render.Tiles;

namespace PhotoWeaving.Cli.Export;

/// <summary>
/// <see cref="ITileRenderer"/> over the weave shader drawn on the CPU (<see cref="CpuTileRenderer"/>). A
/// rectangle is drawn in bands of <see cref="ChunkRows"/> rows, each with its own variant; cancellation is checked
/// between bands. Pixels depend only on their position, so the bands assemble into the same bytes.
/// Grid cells over the SkSL size limit are computed by the <see cref="ReferenceRenderer"/>.
/// </summary>
public sealed class ShaderTileRenderer : ITileRenderer, IDisposable
{
    public const int ChunkRows = 128;

    private readonly WeaveShader _shader;
    private readonly CpuTileRenderer _cpu;

    private ShaderTileRenderer(WeaveShader shader, Func<ReferenceRenderer> fallback)
    {
        _shader = shader;
        _cpu = new CpuTileRenderer(shader, fallback: fallback);
    }

    public static ShaderTileRenderer Create(Project project, IReadOnlyDictionary<SourceId, ISourceImage> sources, PixelFrame frame) =>
        new(WeaveShader.Create(project, sources, frame), () => ReferenceRenderer.Create(project, sources, frame));

    /// <summary>Variant grid cells drawn so far (<see cref="CpuTileRenderer.CheckedCells"/>).</summary>
    public long Blocks => _cpu.CheckedCells;

    /// <summary>Of <see cref="Blocks"/>, the cells computed by the reference renderer.</summary>
    public long ReferenceBlocks => _cpu.ReferenceCells;

    public PixelFrame Frame => _shader.Frame;

    public WorkingColorSpace ColorSpace => _shader.Project.ColorSpace;

    public void Render(TileRect rect, TilePixelFormat format, Span<byte> destination, int strideBytes, CancellationToken cancellationToken)
    {
        if (rect.Width < 1 || rect.Height < 1 || rect.X < 0 || rect.Y < 0 || rect.X + rect.Width > Frame.WidthPx || rect.Y + rect.Height > Frame.HeightPx)
            throw new ArgumentOutOfRangeException(nameof(rect), rect, "Rectangle outside the frame.");
        var f32 = format == TilePixelFormat.RgbaF32Premultiplied;
        var rowBytes = rect.Width * (f32 ? 16 : 4);
        if (strideBytes < rowBytes) throw new ArgumentOutOfRangeException(nameof(strideBytes));
        for (var y = 0; y < rect.Height; y += ChunkRows)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var part = new TileRect(rect.X, rect.Y + y, rect.Width, Math.Min(ChunkRows, rect.Height - y));
            ReadOnlySpan<byte> px = f32
                ? System.Runtime.InteropServices.MemoryMarshal.AsBytes(_cpu.RenderF32(part).AsSpan())
                : _cpu.Render8(part);
            for (var row = 0; row < part.Height; row++)
                px.Slice(row * rowBytes, rowBytes).CopyTo(destination[((y + row) * strideBytes)..]);
        }
    }

    public void Dispose() => _shader.Dispose();
}
