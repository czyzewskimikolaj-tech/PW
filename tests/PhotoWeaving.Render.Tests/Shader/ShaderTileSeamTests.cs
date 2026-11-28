using System.Diagnostics;
using System.Runtime.InteropServices;
using PhotoWeaving.Core.Geometry;
using PhotoWeaving.Render.Reference;
using PhotoWeaving.Render.Shader;
using PhotoWeaving.Render.Tests.Scenes;
using PhotoWeaving.Render.Tiles;
using Xunit.Abstractions;

namespace PhotoWeaving.Render.Tests.Shader;

/// <summary>
/// On the CPU shader: a region rendered as tiles (per-tile variants reduced per block) has the bytes of
/// the region rendered in one piece, 8 bit and F32, for several tile sizes and grid offsets.
/// </summary>
public class ShaderTileSeamTests(ITestOutputHelper output)
{
    /// <summary>Tile size and grid offset (the first row and column of tiles are partial).</summary>
    private static readonly (int Size, int Offset)[] Grids = [(128, 0), (100, 37), (77, 5)];

    public static TheoryData<string, bool> FastCases() => Cases("AlphaEdge", nameof(RenderScenes.Guide));

    public static TheoryData<string, bool> SlowCases() => Cases(nameof(ShaderScenes.FourSetsCycle));

    private static TheoryData<string, bool> Cases(params string[] names)
    {
        var data = new TheoryData<string, bool>();
        foreach (var name in names)
        {
            data.Add(name, false);
            data.Add(name, true);
        }
        return data;
    }

    /// <summary>
    /// 512² region of a 704×528 frame: AlphaEdge (shadow, a source with alpha and its edge in the region, F32 seams
    /// of crop origin 0 before <see cref="SourceCrop.CoordinateShift"/>) and Guide (guide texture, upscaled sources).
    /// </summary>
    [Theory, MemberData(nameof(FastCases))]
    public void Tiles_equal_the_render_in_one_piece(string name, bool f32) =>
        AssertSeamless(ShaderScenes.Scene(name), new PixelFrame(704, 528), new TileRect(96, 8, 512, 512), f32);

    /// <summary>The 512² case for 4 sets with shadow and an override cycle (ca. 20 s).</summary>
    [Theory, MemberData(nameof(SlowCases))]
    [Trait("Category", "Slow")]
    public void Tiles_equal_the_render_in_one_piece_slow_scenes(string name, bool f32) =>
        AssertSeamless(ShaderScenes.Scene(name), new PixelFrame(704, 528), new TileRect(96, 8, 512, 512), f32);

    /// <summary>
    /// The 512² case with single Bézier strips over a set (<see cref="RenderScenes.ThreeBeziersWithSet"/>): per-tile layer
    /// atlases baked for each rendered rectangle, block variants with layers, shadow of the strips.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Bezier_tiles_equal_the_render_in_one_piece(bool f32) =>
        AssertSeamless(RenderScenes.ThreeBeziersWithSet(), new PixelFrame(704, 528), new TileRect(96, 8, 512, 512), f32);

    public static TheoryData<string, bool> FullFrameCases() => Cases("AlphaEdge", nameof(RenderScenes.ThreeBeziersWithSet));

    /// <summary>
    /// At full size: the whole 4096² frame as export tiles (1024) against the frame rendered as one
    /// rectangle (single-threaded, ca. 50–67 s). AlphaEdge: the alpha source's edges cross the frame;
    /// ThreeBeziersWithSet: per-tile layer atlases baked for each rectangle.
    /// </summary>
    [Theory, MemberData(nameof(FullFrameCases))]
    [Trait("Category", "Slow")]
    public void Tiles_equal_the_render_in_one_piece_at_4096(string name, bool f32) =>
        AssertSeamless(ShaderScenes.All().Concat(RenderScenes.All()).First(s => s.Name == name), new PixelFrame(4096, 4096),
            new TileRect(0, 0, 4096, 4096), f32, [(CpuTileRenderer.TileSize, 0)]);

    /// <summary>
    /// Decision 33: <see cref="ShaderScenes.FourSetsCycleTight"/> in its 384×288 frame, whose cells over the SkSL limit
    /// are computed by the reference renderer; which pixels take that path does not depend on the tile grid.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Tiles_with_reference_cells_equal_the_render_in_one_piece(bool f32) =>
        AssertSeamless(ShaderScenes.FourSetsCycleTight(), new PixelFrame(RenderScenes.Width, RenderScenes.Height),
            new TileRect(0, 0, RenderScenes.Width, RenderScenes.Height), f32, [(128, 0), (100, 37)], fallback: true);

    /// <summary>
    /// As <see cref="Tiles_with_reference_cells_equal_the_render_in_one_piece"/> with 8 single Bézier strips over 2 sets:
    /// cells over the limit are judged with their own layer bake when a tile holds only part of them.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Bezier_tiles_with_reference_cells_equal_the_render_in_one_piece(bool f32) =>
        AssertSeamless(RenderScenes.StraightAngled().With(p => ShaderBezierSkslSizeTests.WithStar(p, 8)) with { Name = "TwoSets+Star8" },
            new PixelFrame(RenderScenes.Width, RenderScenes.Height), new TileRect(0, 0, RenderScenes.Width, RenderScenes.Height), f32,
            [(128, 0), (100, 37)], fallback: true);

    /// <summary><paramref name="rect"/> as each grid of <paramref name="grids"/> equals it rendered in one piece.</summary>
    private void AssertSeamless(RenderScene scene, PixelFrame frame, TileRect rect, bool f32, (int Size, int Offset)[]? grids = null,
        bool fallback = false)
    {
        using var shader = WeaveShader.Create(scene.Project, scene.Sources, frame);
        var cpu = new CpuTileRenderer(shader, fallback: fallback ? () => ReferenceRenderer.Create(scene.Project, scene.Sources, frame) : null);
        var label = $"{scene.Name} {(f32 ? "F32" : "8bit")}";
        var sw = Stopwatch.StartNew();
        var whole = Render(cpu, rect, f32);
        output.WriteLine($"{label} one piece {rect.Width}x{rect.Height}: {sw.Elapsed.TotalSeconds:F1} s");
        var component = f32 ? 4 : 1;
        var pixel = 4 * component;
        foreach (var (size, offset) in grids ?? Grids)
        {
            var lap = Stopwatch.StartNew();
            var tiled = RenderGrid(cpu, rect, f32, size, offset);
            var diff = 0L;
            var firstAt = -1;
            for (var i = 0; i < whole.Length; i += component)
                if (!whole.AsSpan(i, component).SequenceEqual(tiled.AsSpan(i, component)))
                {
                    diff++;
                    if (firstAt < 0) firstAt = i;
                }
            var first = firstAt < 0 ? "" : $", first at ({firstAt / pixel % rect.Width + rect.X}, {firstAt / pixel / rect.Width + rect.Y}) " +
                $"{Value(whole, firstAt, f32)} vs {Value(tiled, firstAt, f32)}";
            var message = $"{label} tiles {size} offset {offset}: {diff} values differ{first}";
            output.WriteLine($"{message} ({lap.Elapsed.TotalSeconds:F1} s)");
            Assert.True(diff == 0, message);
        }
        if (fallback)
        {
            output.WriteLine($"{label}: {cpu.ReferenceCells} of {cpu.CheckedCells} cells by the reference renderer");
            Assert.True(cpu.ReferenceCells > 0 && cpu.ReferenceCells < cpu.CheckedCells, $"{cpu.ReferenceCells} of {cpu.CheckedCells} reference cells");
        }
        output.WriteLine($"{label}: {sw.Elapsed.TotalSeconds:F1} s, process working set {Environment.WorkingSet / 1048576} MB, " +
            $"{System.Diagnostics.Process.GetCurrentProcess().PeakWorkingSet64 / 1048576} MB peak");
    }

    private static byte[] RenderGrid(CpuTileRenderer cpu, TileRect rect, bool f32, int size, int offset)
    {
        var pixel = f32 ? 16 : 4;
        var result = new byte[checked((long)rect.Width * rect.Height * pixel)];
        Parallel.ForEach(Grid(rect, size, offset), t =>
        {
            var px = Render(cpu, t, f32);
            for (var row = 0; row < t.Height; row++)
                px.AsSpan(row * t.Width * pixel, t.Width * pixel).CopyTo(result.AsSpan(((t.Y - rect.Y + row) * rect.Width + t.X - rect.X) * pixel));
        });
        return result;
    }

    private static byte[] Render(CpuTileRenderer cpu, TileRect t, bool f32) =>
        f32 ? MemoryMarshal.AsBytes(cpu.RenderF32(t).AsSpan()).ToArray() : cpu.Render8(t);

    private static string Value(byte[] px, int at, bool f32) => f32 ? BitConverter.ToSingle(px, at).ToString("R") : px[at].ToString();

    /// <summary>Tiles of <paramref name="size"/> whose grid starts <paramref name="offset"/> px before the region's origin.</summary>
    internal static IEnumerable<TileRect> Grid(TileRect rect, int size, int offset)
    {
        for (var y = rect.Y - offset; y < rect.Y + rect.Height; y += size)
            for (var x = rect.X - offset; x < rect.X + rect.Width; x += size)
            {
                int x0 = Math.Max(x, rect.X), y0 = Math.Max(y, rect.Y);
                yield return new TileRect(x0, y0, Math.Min(x + size, rect.X + rect.Width) - x0, Math.Min(y + size, rect.Y + rect.Height) - y0);
            }
    }
}
