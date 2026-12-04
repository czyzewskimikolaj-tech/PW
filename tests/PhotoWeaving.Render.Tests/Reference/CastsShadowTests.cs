using PhotoWeaving.Core.Geometry;
using PhotoWeaving.Core.Model;
using PhotoWeaving.Render.Shader;
using PhotoWeaving.Render.Tests.Scenes;
using PhotoWeaving.Render.Tiles;

namespace PhotoWeaving.Render.Tests.Reference;

/// <summary>Shadow switch of a set or a single Bézier strip: only casters whose switch is on darken lower strips.</summary>
public class CastsShadowTests
{
    private static readonly TileRect Frame = new(0, 0, RenderScenes.Width, RenderScenes.Height);

    public static TheoryData<bool> Renderers() => new(false, true);

    private static byte[] Render(RenderScene scene, bool shader)
    {
        if (!shader) return scene.Renderer().Render8(Frame);
        using var weave = WeaveShader.Create(scene.Project, scene.Sources);
        return new CpuTileRenderer(weave).Render8(Frame);
    }

    private static Project ShadowOff(Project p) => ProjectEdits.SetShadow(p, p.Shadow with { Enabled = false });

    [Theory, MemberData(nameof(Renderers))]
    public void Upper_bezier_strip_with_its_switch_off_casts_nothing_and_with_it_on_casts(bool shader)
    {
        var scene = RenderScenes.TwoBeziersCrossing();
        var lower = scene.Project.BezierStrips[0].Id;
        var upper = scene.Project.BezierStrips[1].Id;
        var all = Render(scene, shader);
        var none = Render(scene.With(ShadowOff), shader);
        var upperOff = Render(scene.With(p => ProjectEdits.SetBezierStripCastsShadow(p, upper, false)), shader);
        var lowerOff = Render(scene.With(p => ProjectEdits.SetBezierStripCastsShadow(p, lower, false)), shader);

        Assert.NotEqual(none, all);
        Assert.Equal(none, upperOff);
        Assert.Equal(all, lowerOff);
    }

    [Theory, MemberData(nameof(Renderers))]
    public void Each_set_casts_only_with_its_switch_on(bool shader)
    {
        var scene = RenderScenes.StraightAngled();
        var a = scene.Project.StripSets[0].Id;
        var b = scene.Project.StripSets[1].Id;
        var all = Render(scene, shader);
        var none = Render(scene.With(ShadowOff), shader);
        var onlyA = Render(scene.With(p => ProjectEdits.SetStripSetCastsShadow(p, b, false)), shader);
        var onlyB = Render(scene.With(p => ProjectEdits.SetStripSetCastsShadow(p, a, false)), shader);
        var neither = Render(scene.With(p => ProjectEdits.SetStripSetCastsShadow(ProjectEdits.SetStripSetCastsShadow(p, a, false), b, false)), shader);

        Assert.Equal(none, neither);
        var darkA = Darkened(none, onlyA, 1);
        var darkB = Darkened(none, onlyB, 1);
        var darkAll = Darkened(none, all, 1);
        Assert.NotEmpty(darkA);
        Assert.NotEmpty(darkB);
        Assert.NotEqual(darkAll, darkA);
        Assert.NotEqual(darkAll, darkB);
        // Shadows of several casters multiply: a pixel clearly darkened with both switches on is darkened by one of the sets.
        Assert.Subset(Darkened(none, onlyA, 0).Union(Darkened(none, onlyB, 0)).ToHashSet(), Darkened(none, all, 3).ToHashSet());
        for (var i = 0; i < all.Length; i++)
        {
            Assert.True(onlyA[i] <= none[i] + 1 && onlyB[i] <= none[i] + 1, $"byte {i}: a single caster brightens");
            Assert.True(all[i] <= onlyA[i] + 1 && all[i] <= onlyB[i] + 1, $"byte {i}: both casters lighter than one");
        }
    }

    /// <summary>Pixels with a colour channel darker than in <paramref name="unshadowed"/> by more than <paramref name="levels"/>.</summary>
    private static int[] Darkened(byte[] unshadowed, byte[] shadowed, int levels)
    {
        var result = new List<int>();
        for (var px = 0; px < unshadowed.Length / 4; px++)
        {
            var o = px * 4;
            if (shadowed[o] + levels < unshadowed[o] || shadowed[o + 1] + levels < unshadowed[o + 1] || shadowed[o + 2] + levels < unshadowed[o + 2])
                result.Add(px);
        }
        return [.. result];
    }
}
