using PhotoWeaving.Core.Geometry;
using PhotoWeaving.Core.Model;
using PhotoWeaving.Core.Weave;
using PhotoWeaving.Render.Textures;

namespace PhotoWeaving.Render.Tests.Textures;

/// <summary>Order map and guide table as Skia images: texels read back from a CPU raster equal the Core bytes.</summary>
public class TextureTests
{
    private static Project Scene(int sets, int beziers)
    {
        var p = Project.Create(Canvas.TryCreate(1200, 900).Canvas!);
        for (var i = 0; i < sets; i++) p = ProjectEdits.AddStripSet(p, out _);
        for (var i = 0; i < beziers; i++) p = ProjectEdits.AddBezierStrip(p, new RelLength(0.02), null, out _);
        if (sets > 1) p = ProjectEdits.SetStripSetGeometry(p, p.StripSets[1].Id, new SineGeometry(35, new RelLength(0.04), 1.5, 20));
        if (sets > 2) p = ProjectEdits.SetStripSetGeometry(p, p.StripSets[2].Id, new StraightGeometry(-60, new RelLength(0.013)));
        if (sets > 1) p = ProjectEdits.SetPairPattern(p, new SetPair(p.StripSets[0].Id, p.StripSets[1].Id), WeavePattern.Satin5);
        return p;
    }

    private static int Min(Project p, int set) => StripSetLayout.Create(p.StripSets[set], PixelFrame.Of(p.Canvas)).NumberRange.Min;

    private static StripRef Strip(Project p, int set, int n) => new(p.StripSets[set].Id, n);

    private static void AssertSameTexels(OrderMap map, OrderMapTexture texture, bool rawShader)
    {
        var drawn = RasterProbe.Draw(texture.Image, rawShader);
        var bad = RasterProbe.FirstMismatch(drawn, map.Rgb, OrderMap.BytesPerTexel, OrderMap.Width * OrderMap.Height);
        Assert.True(bad < 0, $"texel ({bad % OrderMap.Width}, {bad / OrderMap.Width}) differs");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Order_map_texels_equal_core_bytes(bool rawShader)
    {
        var p = Scene(3, 2);
        p = ProjectEdits.SetOverride(p, new StripPair(Strip(p, 0, 2), Strip(p, 1, -3)), Strip(p, 1, -3));
        p = ProjectEdits.FlipCrossing(p, new StripPair(Strip(p, 0, Min(p, 0) - 1), Strip(p, 2, 4)));
        p = ProjectEdits.FlipCrossing(p, new StripPair(Strip(p, 2, 1), StripRef.OfBezier(p.BezierStrips[1].Id)));
        var map = OrderMap.Bake(p);
        using var texture = new OrderMapTexture(map);
        Assert.Equal((OrderMap.Width, OrderMap.Height), (texture.Image.Width, texture.Image.Height));
        Assert.Null(texture.Image.ColorSpace);
        Assert.Equal((long)OrderMap.Width * OrderMap.Height, texture.LastUpdatedTexels);
        AssertSameTexels(map, texture, rawShader);
    }

    /// <summary>An override converts only its rectangle; the new image again equals the Core bytes, also after undo.</summary>
    [Fact]
    public void Override_updates_only_its_rectangle()
    {
        var p = Scene(2, 1);
        var map = OrderMap.Bake(p);
        using var texture = new OrderMapTexture(map);
        var before = texture.Image.UniqueId;
        var pair = new StripPair(Strip(p, 0, Min(p, 0) + 7), Strip(p, 1, Min(p, 1) + 3));
        var q = ProjectEdits.FlipCrossing(p, pair);

        var dirty = map.Update(q);
        texture.Update(map, dirty);
        Assert.Equal(1, texture.LastUpdatedTexels);
        Assert.NotEqual(before, texture.Image.UniqueId);
        AssertSameTexels(map, texture, rawShader: true);

        texture.Update(map, map.Update(q));
        Assert.Equal(0, texture.LastUpdatedTexels);
        texture.Update(map, map.Update(p));
        Assert.Equal(1, texture.LastUpdatedTexels);
        AssertSameTexels(map, texture, rawShader: true);
    }

    [Theory]
    [InlineData(4, false)]
    [InlineData(4, true)]
    [InlineData(0, true)]
    public void Guide_texels_equal_core_bytes(int sets, bool rawShader)
    {
        var p = Scene(sets, 0);
        var table = GuideTable.Build(p.StripSets, PixelFrame.Of(p.Canvas));
        using var image = GuideTexture.Create(table);
        Assert.Equal((GuideTable.TexelsPerRow, Math.Max(1, 2 * sets)), (image.Width, image.Height));
        Assert.Null(image.ColorSpace);
        var drawn = RasterProbe.Draw(image, rawShader);
        var padded = new byte[drawn.Length];
        table.Pixels.CopyTo(padded, 0);
        var bad = RasterProbe.FirstMismatch(drawn, padded, GuideTable.BytesPerTexel, image.Width * image.Height);
        Assert.True(bad < 0, $"texel ({bad % image.Width}, {bad / image.Width}) differs");
        if (sets > 0) Assert.Equal(table.ReadFixed(1, 3), drawn[(3 + 2 * image.Width) * 4] << 16 | drawn[(3 + 2 * image.Width) * 4 + 1] << 8 | drawn[(3 + 2 * image.Width) * 4 + 2]);
    }
}
