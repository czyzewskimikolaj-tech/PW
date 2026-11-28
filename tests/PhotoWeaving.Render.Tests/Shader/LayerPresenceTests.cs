using PhotoWeaving.Core.Geometry;
using PhotoWeaving.Core.Model;
using PhotoWeaving.Render.Reference;
using PhotoWeaving.Render.Shader;
using PhotoWeaving.Render.Tests.Scenes;
using PhotoWeaving.Render.Tiles;
using Xunit.Abstractions;

namespace PhotoWeaving.Render.Tests.Shader;

/// <summary>
/// Layer presence (<see cref="ReferenceRenderer.PresenceThreshold"/>) is the same in the reference and the shader: a
/// strip whose edge ramp is at its threshold enters neither stack, so it cannot reorder the other layers of a pattern cycle.
/// </summary>
public class LayerPresenceTests(ITestOutputHelper output)
{
    /// <summary>
    /// <see cref="RenderScenes.OverrideCycle"/> with set 0 of width 0.09: an edge of set 0 lies on the frame's top edge,
    /// so row 0 has sd = −0.5 (in float32 the ramp is ≈ 1e-7 instead of 0). Before the common threshold the shader put
    /// the strip into the stack and the pattern cycle reordered the others (ΔE 87 on 177 px of row 0).
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Edge_on_the_ramp_end_does_not_reorder_a_pattern_cycle(bool f32)
    {
        var scene = RenderScenes.OverrideCycle().With(p => ProjectEdits.SetStripSetWidth(p, p.StripSets[0].Id, new RelLength(0.09)), "width 0.09");
        var rect = new TileRect(0, 0, RenderScenes.Width, RenderScenes.Height);
        using var shader = WeaveShader.Create(scene.Project, scene.Sources);
        var cpu = new CpuTileRenderer(shader);
        var reference = scene.Renderer().RenderF32(rect);
        float[] expected, actual;
        if (f32)
        {
            expected = reference;
            actual = cpu.RenderF32Tiled(rect);
        }
        else
        {
            expected = [.. reference.Select(v => ReferenceRenderer.To8(v) / 255f)];
            actual = [.. cpu.Render8Tiled(rect).Select(b => b / 255f)];
        }
        var curve = TransferCurve.For(scene.Project.ColorSpace);
        var all = ShaderReferenceMatchTests.Compare(expected, actual, rect.Width, curve);
        var row0 = ShaderReferenceMatchTests.Compare(expected[..(rect.Width * 4)], actual[..(rect.Width * 4)], rect.Width, curve);
        output.WriteLine($"{scene.Name} {(f32 ? "F32" : "8bit")}: {all}; row 0: {row0}");
        Assert.True(all.Mean <= 1 && all.P99 <= 3, $"{(f32 ? "F32" : "8bit")}: {all}");
        Assert.True(row0.Max <= 3, $"{(f32 ? "F32" : "8bit")} row 0: {row0}");
    }
}
