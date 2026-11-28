using PhotoWeaving.Core.Geometry;
using PhotoWeaving.Core.Model;
using PhotoWeaving.Core.Weave;
using PhotoWeaving.Render.Textures;

namespace PhotoWeaving.Render.Tests.Textures;

/// <summary>Texture budget of a scene: at most 8 textures, no side above 16 384.</summary>
public class TextureBudgetTests
{
    private static readonly SourceTextureSize Proxy = new(2560, 1707);

    [Fact]
    public void Four_sources_four_sets_and_64_bezier_strips_use_all_8_textures()
    {
        var plan = TextureBudget.Plan([Proxy, Proxy, Proxy, new SourceTextureSize(1440, 2560)], 4, 64);
        Assert.Equal(TextureBudget.MaxTextures, plan.Count);
        Assert.Equal(
            new[]
            {
                new SceneTexture(SceneTextureKind.Source, 0, 2560, 1707, 4),
                new SceneTexture(SceneTextureKind.Source, 1, 2560, 1707, 4),
                new SceneTexture(SceneTextureKind.Source, 2, 2560, 1707, 4),
                new SceneTexture(SceneTextureKind.Source, 3, 1440, 2560, 4),
                new SceneTexture(SceneTextureKind.OrderMap, 0, 2048, 1120, 4),
                new SceneTexture(SceneTextureKind.Guides, 0, 12288, 8, 4),
                new SceneTexture(SceneTextureKind.LayerAtlas, 0, 4096, 2048, 4),
                new SceneTexture(SceneTextureKind.LayerAtlas, 1, 4096, 2048, 4),
            },
            plan);
        Assert.All(plan, t => Assert.True(t.Width <= TextureBudget.MaxSide && t.Height <= TextureBudget.MaxSide));
        Assert.Equal(3L * 2560 * 1707 * 4 + 1440L * 2560 * 4 + 2048L * 1120 * 4 + 12288L * 8 * 4 + 2L * 4096 * 2048 * 4,
            TextureBudget.TotalBytes(plan));
    }

    /// <summary>The planned sizes are those of the real textures.</summary>
    [Fact]
    public void Planned_sizes_match_the_textures()
    {
        var p = Project.Create(Canvas.TryCreate(1200, 900).Canvas!);
        for (var i = 0; i < 4; i++) p = ProjectEdits.AddStripSet(p, out _);
        p = ProjectEdits.AddBezierStrip(p, new RelLength(0.02), null, out _);
        var plan = TextureBudget.Plan([Proxy], p.StripSets.Count, p.BezierStrips.Count);
        using var map = new OrderMapTexture(OrderMap.Bake(p));
        using var guides = GuideTexture.Create(GuideTable.Build(p.StripSets, PixelFrame.Of(p.Canvas)));
        var m = Assert.Single(plan, t => t.Kind == SceneTextureKind.OrderMap);
        var g = Assert.Single(plan, t => t.Kind == SceneTextureKind.Guides);
        Assert.Equal((m.Width, m.Height, m.Bytes), (map.Image.Width, map.Image.Height, (long)map.Image.Info.BytesSize));
        Assert.Equal((g.Width, g.Height, g.Bytes), (guides.Width, guides.Height, (long)guides.Info.BytesSize));
    }

    [Theory]
    [InlineData(1, 0, new[] { SceneTextureKind.Source, SceneTextureKind.Guides })]
    [InlineData(2, 0, new[] { SceneTextureKind.Source, SceneTextureKind.OrderMap, SceneTextureKind.Guides })]
    [InlineData(1, 1, new[] { SceneTextureKind.Source, SceneTextureKind.OrderMap, SceneTextureKind.Guides, SceneTextureKind.LayerAtlas, SceneTextureKind.LayerAtlas })]
    [InlineData(0, 3, new[] { SceneTextureKind.Source, SceneTextureKind.LayerAtlas, SceneTextureKind.LayerAtlas })]
    public void Scene_uses_only_the_textures_it_needs(int sets, int beziers, SceneTextureKind[] kinds) =>
        Assert.Equal(kinds, TextureBudget.Plan([Proxy], sets, beziers).Select(t => t.Kind));

    [Fact]
    public void Side_over_16384_is_a_typed_error()
    {
        Assert.Single(TextureBudget.Plan([new SourceTextureSize(16_384, 100)], 1, 0), t => t.Width == 16_384);
        var e = Assert.Throws<TextureBudgetException>(() => TextureBudget.Plan([Proxy, new SourceTextureSize(100, 16_385)], 2, 0));
        Assert.Equal(TextureBudgetError.SideTooLarge, e.Error);
        Assert.Equal(new SceneTexture(SceneTextureKind.Source, 1, 100, 16_385, 4), e.Texture);
    }

    [Fact]
    public void More_than_8_textures_is_a_typed_error()
    {
        var e = Assert.Throws<TextureBudgetException>(() => TextureBudget.Plan(Enumerable.Repeat(Proxy, 5).ToArray(), 4, 1));
        Assert.Equal(TextureBudgetError.TooManyTextures, e.Error);
        Assert.Equal(9, e.Count);
        Assert.Null(e.Texture);
    }
}
