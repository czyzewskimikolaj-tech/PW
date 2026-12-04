using PhotoWeaving.Core.Geometry;
using PhotoWeaving.Render.Reference;
using PhotoWeaving.Render.Shader;
using PhotoWeaving.Render.Tests.Scenes;
using PhotoWeaving.Render.Tiles;
using Xunit.Abstractions;

namespace PhotoWeaving.Render.Tests.Shader;

/// <summary>Single Bézier strips: the CPU shader (layer atlases, block variants) against the reference.</summary>
public class ShaderBezierTests(ITestOutputHelper output)
{
    public static TheoryData<string, bool> Cases()
    {
        var data = new TheoryData<string, bool>();
        foreach (var name in new[] { nameof(RenderScenes.ThreeBeziersWithSet), nameof(RenderScenes.ThreeBeziersAlphaEdge), nameof(RenderScenes.SelfCrossing),
            nameof(RenderScenes.ThreeBeziersPartialShadow) })
        {
            data.Add(name, false);
            data.Add(name, true);
        }
        return data;
    }

    [Theory, MemberData(nameof(Cases))]
    public void Bezier_shader_matches_reference(string name, bool f32)
    {
        var scene = RenderScenes.All().Single(s => s.Name == name);
        var rect = new TileRect(0, 0, RenderScenes.Width, RenderScenes.Height);
        using var shader = WeaveShader.Create(scene.Project, scene.Sources);
        var cpu = new CpuTileRenderer(shader);
        var reference = ShaderReferenceMatchTests.Reference(scene);
        float[] expected, actual;
        if (f32)
        {
            expected = reference;
            actual = cpu.RenderF32(rect);
        }
        else
        {
            expected = [.. reference.Select(v => ReferenceRenderer.To8(v) / 255f)];
            actual = [.. cpu.Render8(rect).Select(b => b / 255f)];
        }
        var stats = ShaderReferenceMatchTests.Compare(expected, actual, rect.Width, TransferCurve.For(scene.Project.ColorSpace));
        output.WriteLine($"{name} {(f32 ? "F32" : "8bit")}: {stats}");
        Assert.True(stats.Mean <= 1 && stats.P99 <= 3, $"{name} {(f32 ? "F32" : "8bit")}: {stats}");
    }
}
