using PhotoWeaving.Core.Geometry;
using PhotoWeaving.Core.Model;
using PhotoWeaving.Render.Reference;
using PhotoWeaving.Render.Shader;
using PhotoWeaving.Render.Tests.Scenes;
using PhotoWeaving.Render.Tiles;
using Xunit.Abstractions;

namespace PhotoWeaving.Render.Tests.Shader;

/// <summary>Weave properties on the CPU shader image (next to the reference tests of the same properties).</summary>
public class ShaderSection6Tests(ITestOutputHelper output)
{
    private static readonly TileRect Frame = new(0, 0, RenderScenes.Width, RenderScenes.Height);

    private static float[] Render(RenderScene scene)
    {
        using var shader = WeaveShader.Create(scene.Project, scene.Sources);
        return new CpuTileRenderer(shader).RenderF32Tiled(Frame);
    }

    private static RenderScene WithBackground(RenderScene scene, bool transparent, byte level) =>
        scene.With(p => ProjectEdits.SetBackground(p, new Background(transparent, new ColorRgb8(level, level, level))));

    /// <summary>
    /// Layer weights and background weight sum to 1. The shader has no per-layer breakdown, so the sums are measured
    /// from three F32 renders: with a transparent background the alpha is Σ layer weights; with opaque white and black
    /// backgrounds the linear colours differ by the background weight in each channel (the composite is linear in the
    /// background colour). Tolerance 5e-4: the round trip through the shader's float32 encoding and the decoding here
    /// errs by up to ca. 1.6e-4 (measured, near white).
    /// </summary>
    [Theory]
    [InlineData("AlphaEdge")]
    [InlineData(nameof(RenderScenes.Guide))]
    public void Weights_with_background_sum_to_one(string name)
    {
        var scene = ShaderScenes.Scene(name);
        var curve = TransferCurve.For(scene.Project.ColorSpace);
        var layers = Render(WithBackground(scene, true, 0));
        var white = Render(WithBackground(scene, false, 255));
        var black = Render(WithBackground(scene, false, 0));
        double worst = 0, minLayers = 1;
        for (var i = 0; i < layers.Length; i += 4)
        {
            var sumLayers = layers[i + 3];
            Assert.InRange(sumLayers, 0f, 1f);
            minLayers = Math.Min(minLayers, sumLayers);
            for (var c = 0; c < 3; c++)
            {
                var background = curve.ToLinear(white[i + c]) - curve.ToLinear(black[i + c]);
                worst = Math.Max(worst, Math.Abs(sumLayers + background - 1));
            }
        }
        output.WriteLine($"{name}: max |Σ layers + background − 1| = {worst:E2}, min Σ layers {minLayers:F3}");
        Assert.True(minLayers < 0.5, "no pixel shows the background");
        Assert.True(worst <= 5e-4, $"{name}: max |Σ layers + background − 1| = {worst:E2}");
    }

    /// <summary>A set whose source is empty or lies outside the strips neither covers nor casts a shadow: same bytes as without it.</summary>
    [Theory]
    [InlineData("empty")]
    [InlineData("outside")]
    public void Transparent_or_outside_part_of_a_strip_neither_covers_nor_casts_shadow(string kind)
    {
        var builder = new SceneBuilder(RenderScenes.Width, RenderScenes.Height);
        var a = builder.Source(SyntheticSources.Create(400, 300, SyntheticSources.Gradient(400, 300, 0)));
        var hidden = kind == "empty"
            ? builder.Source(SyntheticSources.Create(64, 48, SyntheticSources.Empty))
            : builder.Source(SyntheticSources.Create(64, 48, SyntheticSources.Gradient(64, 48, 1)), new SourceTransform(new RelPoint(3, 3), 0.1, 0));
        builder.Background(30, 60, 90).Shadow(0.006, 1.0, 0.006, 0.004);
        builder.Set(new StraightGeometry(20, RelLength.Zero), 0.07, 0.02, a);
        var top = builder.Set(new StraightGeometry(110, RelLength.Zero), 0.06, 0.02, hidden);
        var scene = builder.Build("hidden-" + kind);
        var without = scene.With(p => ProjectEdits.RemoveStripSet(p, top));
        using var withShader = WeaveShader.Create(scene.Project, scene.Sources);
        using var withoutShader = WeaveShader.Create(without.Project, without.Sources);
        var w = new CpuTileRenderer(withShader);
        var wo = new CpuTileRenderer(withoutShader);
        Assert.Equal(wo.Render8Tiled(Frame), w.Render8Tiled(Frame));
        Assert.Equal(wo.RenderF32Tiled(Frame), w.RenderF32Tiled(Frame));
    }

    public static TheoryData<string> Edits() => new() { "width", "angle", "pattern" };

    /// <summary>
    /// The override of <see cref="RenderScenes.ManualOverride"/> stays in the shader image after a change of
    /// width, angle or pattern. Pixels where the shader image with the override differs from the one without it exist,
    /// and there the shader shows the reference's order (ΔE2000 ≤ 3).
    /// </summary>
    [Theory, MemberData(nameof(Edits))]
    public void Override_persists_in_the_image_after_width_angle_and_pattern_changes(string edit)
    {
        Func<Project, Project> change = edit switch
        {
            "width" => p => ProjectEdits.SetStripSetWidth(p, p.StripSets[0].Id, new RelLength(0.085)),
            "angle" => p => ProjectEdits.SetStripSetGeometry(p, p.StripSets[0].Id, new StraightGeometry(38, new RelLength(0.01))),
            _ => p => ProjectEdits.SetPairPattern(p, new SetPair(p.StripSets[0].Id, p.StripSets[1].Id), WeavePattern.Basket2x2),
        };
        var with = RenderScenes.ManualOverride().With(change, edit);
        var without = RenderScenes.StraightAngled().With(change, edit);
        var shaderWith = Render(with);
        var shaderWithout = Render(without);
        var reference = with.Renderer().RenderF32(Frame);
        var changed = Enumerable.Range(0, shaderWith.Length / 4)
            .Where(i => Enumerable.Range(0, 3).Any(c => Math.Abs(shaderWith[4 * i + c] - shaderWithout[4 * i + c]) > 0.05)).ToArray();
        float[] Pick(float[] image) => [.. changed.SelectMany(i => image.AsSpan(4 * i, 4).ToArray())];
        var stats = ShaderReferenceMatchTests.Compare(Pick(reference), Pick(shaderWith), Math.Max(1, changed.Length), TransferCurve.For(with.Project.ColorSpace));
        output.WriteLine($"{edit}: {changed.Length} px change with the override; shader vs reference there: {stats}");
        Assert.True(changed.Length > 100, $"{edit}: the override changes only {changed.Length} px");
        Assert.True(stats.Max <= 3, $"{edit}: {stats}");
    }
}
