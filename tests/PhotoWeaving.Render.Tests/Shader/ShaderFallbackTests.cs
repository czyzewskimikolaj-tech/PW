using PhotoWeaving.Core.Geometry;
using PhotoWeaving.Render.Reference;
using PhotoWeaving.Render.Shader;
using PhotoWeaving.Render.Tests.Scenes;
using PhotoWeaving.Render.Tiles;
using Xunit.Abstractions;

namespace PhotoWeaving.Render.Tests.Shader;

/// <summary>
/// Cells whose SkSL variant exceeds the Skia size limit are computed by the reference renderer, the rest
/// by the shader; the whole frame matches the reference render, 8 bit and F32.
/// </summary>
public class ShaderFallbackTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Scene_over_the_sksl_limit_matches_the_reference(bool f32)
    {
        var scene = ShaderScenes.FourSetsCycleTight();
        var rect = new TileRect(0, 0, RenderScenes.Width, RenderScenes.Height);
        using var shader = WeaveShader.Create(scene.Project, scene.Sources);
        var cpu = new CpuTileRenderer(shader, fallback: scene.Renderer);
        var reference = ShaderReferenceMatchTests.Reference(scene);
        float[] expected, actual;
        if (f32)
        {
            expected = reference;
            actual = cpu.RenderF32Tiled(rect, 256);
        }
        else
        {
            expected = [.. reference.Select(v => ReferenceRenderer.To8(v) / 255f)];
            actual = [.. cpu.Render8Tiled(rect, 256).Select(b => b / 255f)];
        }
        var stats = ShaderReferenceMatchTests.Compare(expected, actual, rect.Width, TransferCurve.For(scene.Project.ColorSpace));
        output.WriteLine($"{scene.Name} {(f32 ? "F32" : "8bit")}: {cpu.ReferenceCells} of {cpu.CheckedCells} cells by the reference; {stats}");
        Assert.True(cpu.ReferenceCells > 0 && cpu.ReferenceCells < cpu.CheckedCells, $"{cpu.ReferenceCells} of {cpu.CheckedCells} reference cells");
        Assert.True(stats.Mean <= 1 && stats.P99 <= 3, stats.ToString());
    }

    /// <summary>Without a fallback a variant over the limit fails the render.</summary>
    [Fact]
    public void Without_a_fallback_the_limit_is_an_error()
    {
        var scene = ShaderScenes.FourSetsCycleTight();
        using var shader = WeaveShader.Create(scene.Project, scene.Sources);
        var e = Assert.Throws<InvalidOperationException>(() => new CpuTileRenderer(shader).Render8(new TileRect(0, 0, RenderScenes.Width, RenderScenes.Height)));
        Assert.Contains(WeaveShader.SizeLimitError, e.Message);
    }
}
