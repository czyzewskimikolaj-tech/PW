using PhotoWeaving.Core.Model;
using PhotoWeaving.Render.Sources;
using PhotoWeaving.Render.Tests.Scenes;

namespace PhotoWeaving.Render.Tests.Shader;

/// <summary>Scenes the set shader supports (no single Bézier strips), plus one with an alpha source edge in the frame.</summary>
internal static class ShaderScenes
{
    private static readonly Lazy<MemorySourceImage> AlphaSource = new(() => SyntheticSources.Create(200, 150,
        SyntheticSources.WithAlpha(SyntheticSources.Gradient(200, 150, 3), 200, 150), SourceSampleType.UInt8, SourceAlphaMode.Premultiplied));

    private static readonly Lazy<MemorySourceImage> OpaqueSource = new(() =>
        SyntheticSources.Create(400, 300, SyntheticSources.Gradient(400, 300, 0)));

    private static readonly Lazy<IReadOnlyList<RenderScene>> AllScenes = new(() =>
        [.. RenderScenes.All().Where(s => s.Project.BezierStrips.Count == 0), AlphaEdge(), FourSetsCycle()]);

    public static IReadOnlyList<RenderScene> All() => AllScenes.Value;

    public static RenderScene Scene(string name) => All().Single(s => s.Name == name);

    public static TheoryData<string> Names() => new(All().Select(s => s.Name));

    /// <summary>Two straight sets; one cycles a source with alpha, rotated and scaled down so its edges lie in the frame.</summary>
    private static RenderScene AlphaEdge()
    {
        var builder = new SceneBuilder(RenderScenes.Width, RenderScenes.Height);
        var a = builder.Source(OpaqueSource.Value);
        var d = builder.Source(AlphaSource.Value, new SourceTransform(new RelPoint(0.08, 0.04), 0.75, 15));
        builder.Background(40, 40, 48).Shadow(0.004, 0.6, 0.004, 0.003);
        var s1 = builder.Set(new StraightGeometry(45, RelLength.Zero), 0.06, 0.02, d);
        var s2 = builder.Set(new StraightGeometry(-30, RelLength.Zero), 0.07, 0.015, a, d);
        builder.Pattern(s1, s2, WeavePattern.Twill2x1);
        return builder.Build("AlphaEdge");
    }

    /// <summary>
    /// <see cref="RenderScenes.FourSets"/> (shadow on) with an override cycle of strips 0 of sets 0, 1, 2 at the centre
    /// (0 under 1 under 2 under 0, the newest closing it) and an override on set 3: 4 sets, shadow and the full override
    /// resolution in one variant.
    /// </summary>
    internal static RenderScene FourSetsCycle() => RenderScenes.FourSets().With(p =>
    {
        StripRef S(int set, int number = 0) => new(p.StripSets[set].Id, number);
        p = ProjectEdits.FlipCrossing(p, new StripPair(S(1, 1), S(3, 0)));
        p = ProjectEdits.SetOverride(p, new StripPair(S(0), S(1)), S(1));
        p = ProjectEdits.SetOverride(p, new StripPair(S(1), S(2)), S(2));
        return ProjectEdits.SetOverride(p, new StripPair(S(2), S(0)), S(0));
    }, "cycle") with { Name = nameof(FourSetsCycle) };

    /// <summary>
    /// <see cref="FourSetsCycle"/> with gaps of 0.002 (0.8 px, under G.y): every set keeps its neighbour slots ±1 as
    /// receiver and as caster, so the full variant exceeds the SkSL size limit. Not in <see cref="All"/>.
    /// </summary>
    internal static RenderScene FourSetsCycleTight() => FourSetsCycle().With(p => p.StripSets.Aggregate(p,
        (q, set) => ProjectEdits.SetStripSetGap(q, set.Id, new GapSettings(true, new RelLength(0.002))))) with { Name = nameof(FourSetsCycleTight) };
}
