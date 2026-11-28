using PhotoWeaving.Core.Geometry;
using PhotoWeaving.Render.Shader;
using PhotoWeaving.Render.Tests.Scenes;
using PhotoWeaving.Render.Tiles;
using Xunit.Abstractions;

namespace PhotoWeaving.Render.Tests.Shader;

/// <summary>
/// The override resolution without cycles (override edges only) renders the bytes of the full
/// resolution (newest first, cycle check); a scene with an override cycle needs the full one.
/// </summary>
public class OverrideResolutionTests(ITestOutputHelper output)
{
    private static readonly TileRect Frame = new(0, 0, RenderScenes.Width, RenderScenes.Height);

    [Theory]
    [InlineData("ManualOverride", true)]
    [InlineData("FourSetsOverrides", false)]
    public void Without_cycles_edge_resolution_equals_full_resolution(string name, bool shadow)
    {
        var scene = ShaderScenes.Scene(name);
        using var shader = WeaveShader.Create(scene.Project, scene.Sources);
        Assert.True(shader.FullVariant.Overrides);
        Assert.False(shader.FullVariant.OverrideCycles);
        var edges = shader.FullVariant with { Shadow = shadow };
        var cpu = new CpuTileRenderer(shader);
        var expected = cpu.Render8(Frame, edges with { OverrideCycles = true });
        var actual = cpu.Render8(Frame, edges);
        Assert.Equal(0, expected.Zip(actual).Count(p => p.First != p.Second));
    }

    [Fact]
    public void Override_cycle_is_detected_and_changes_the_render()
    {
        var scene = ShaderScenes.Scene("OverrideCycle");
        using var shader = WeaveShader.Create(scene.Project, scene.Sources);
        Assert.True(shader.FullVariant.OverrideCycles);
        var cpu = new CpuTileRenderer(shader);
        var full = cpu.Render8(Frame, shader.FullVariant);
        var edgesOnly = cpu.Render8(Frame, shader.FullVariant with { OverrideCycles = false });
        var different = full.Zip(edgesOnly).Count(p => p.First != p.Second);
        output.WriteLine($"OverrideCycle: {different} bytes differ without the cycle check");
        Assert.True(different > 0);
    }
}
