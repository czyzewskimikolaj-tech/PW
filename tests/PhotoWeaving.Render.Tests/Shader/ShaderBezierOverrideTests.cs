using PhotoWeaving.Core.Geometry;
using PhotoWeaving.Core.Model;
using PhotoWeaving.Core.Weave;
using PhotoWeaving.Render.Reference;
using PhotoWeaving.Render.Shader;
using PhotoWeaving.Render.Tests.Scenes;
using PhotoWeaving.Render.Tiles;
using Xunit.Abstractions;

namespace PhotoWeaving.Render.Tests.Shader;

/// <summary>On the CPU shader: an override of a single Bézier strip × set strip crossing.</summary>
public class ShaderBezierOverrideTests(ITestOutputHelper output)
{
    /// <summary>Shadow offset and blur of the scene (ca. 1.5 px each) plus antialiasing, rounded up.</summary>
    private const int Reach = 8;

    /// <summary>
    /// Flipping the crossing of a Bézier strip and a set strip nearest the centre changes pixels only within
    /// <see cref="Reach"/> px of where both strips cover the canvas, and the edited scene still matches the reference.
    /// </summary>
    [Fact]
    public void Bezier_set_override_changes_only_the_crossing()
    {
        var scene = RenderScenes.ThreeBeziersWithSet();
        int w = RenderScenes.Width, h = RenderScenes.Height;
        var geometry = WeaveScene.Create(scene.Project);
        var pick = Enumerable.Range(0, h / 4).SelectMany(j => Enumerable.Range(0, w / 4).Select(i => (X: i * 4 + 2.5, Y: j * 4 + 2.5)))
            .Select(c => (c.X, c.Y, Pick: CrossingQuery.CrossingAt(geometry, c.X, c.Y)))
            .Where(c => c.Pick is { CanOverride: true } p && p.Top.Strip.Set.IsBezierStrips != p.Below.Strip.Set.IsBezierStrips)
            .MinBy(c => Math.Abs(c.X - w / 2.0) + Math.Abs(c.Y - h / 2.0));
        Assert.NotNull(pick.Pick);
        var edited = scene with { Project = pick.Pick.Flip(scene.Project)!, Name = $"{scene.Name}+flip" };
        var rect = new TileRect(0, 0, w, h);

        using var before = WeaveShader.Create(scene.Project, scene.Sources);
        using var after = WeaveShader.Create(edited.Project, edited.Sources);
        var a = new CpuTileRenderer(before).Render8(rect);
        var b = new CpuTileRenderer(after).Render8(rect);

        var both = new bool[w * h];
        for (var y = 0; y < h; y++)
            for (var x = 0; x < w; x++)
            {
                var stack = geometry.StackAt(x + 0.5, y + 0.5);
                both[y * w + x] = stack.Any(l => l.Strip == pick.Pick.Top.Strip) && stack.Any(l => l.Strip == pick.Pick.Below.Strip);
            }
        var changed = Enumerable.Range(0, w * h).Where(i => !a.AsSpan(i * 4, 4).SequenceEqual(b.AsSpan(i * 4, 4))).ToArray();
        var outside = changed.Where(i => !Near(both, w, h, i % w, i / w)).ToArray();
        output.WriteLine($"flip {pick.Pick.Pair} at ({pick.X}, {pick.Y}): {changed.Length} px changed, {both.Count(v => v)} px under both strips, {outside.Length} changed beyond {Reach} px");
        Assert.NotEmpty(changed);
        Assert.True(outside.Length == 0, $"{outside.Length} px changed away from the crossing, first at ({outside.FirstOrDefault() % w}, {outside.FirstOrDefault() / w})");

        var reference = ShaderReferenceMatchTests.Reference(edited);
        var stats = ShaderReferenceMatchTests.Compare([.. reference.Select(v => ReferenceRenderer.To8(v) / 255f)], [.. b.Select(v => v / 255f)],
            w, TransferCurve.For(edited.Project.ColorSpace));
        output.WriteLine($"{edited.Name} 8bit: {stats}");
        Assert.True(stats.Mean <= 1 && stats.P99 <= 3, $"{edited.Name}: {stats}");
    }

    private static bool Near(bool[] mask, int w, int h, int x, int y)
    {
        for (var j = Math.Max(0, y - Reach); j <= Math.Min(h - 1, y + Reach); j++)
            for (var i = Math.Max(0, x - Reach); i <= Math.Min(w - 1, x + Reach); i++)
                if (mask[j * w + i]) return true;
        return false;
    }
}
