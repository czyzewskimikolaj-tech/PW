using PhotoWeaving.Core.Geometry;
using PhotoWeaving.Render.Preview;
using PhotoWeaving.Render.Reference;
using PhotoWeaving.Render.Shader;
using PhotoWeaving.Render.Tests.Scenes;
using PhotoWeaving.Render.Tests.Shader;
using PhotoWeaving.Render.Tiles;

namespace PhotoWeaving.Render.Tests.Preview;

/// <summary>Scenes, views and the CPU comparison shared by the raster and GPU preview tests.</summary>
internal static class PreviewKit
{
    /// <summary>Scenes: gap, shadow, alpha and a source edge in view; Bézier strips; cells over the SkSL limit.</summary>
    public static RenderScene Scene(string name) => name switch
    {
        nameof(ShaderScenes.FourSetsCycleTight) => ShaderScenes.FourSetsCycleTight(),
        nameof(RenderScenes.ThreeBeziersAlphaEdge) => RenderScenes.ThreeBeziersAlphaEdge(),
        nameof(RenderScenes.ThreeBeziersPartialShadow) => RenderScenes.ThreeBeziersPartialShadow(),
        _ => ShaderScenes.Scene(name),
    };

    public static readonly string[] SceneNames = ["AlphaEdge", nameof(RenderScenes.ThreeBeziersAlphaEdge), nameof(ShaderScenes.FourSetsCycleTight),
        nameof(RenderScenes.ThreeBeziersPartialShadow)];

    /// <summary>Views: the canvas fitted, and zoomed in 1.7× and panned so the canvas edge crosses the viewport.</summary>
    public static PreviewView View(string name) => name switch
    {
        "fit" => new PreviewView(RenderScenes.Width, RenderScenes.Height, 1, 0, 0),
        "zoomed" => new PreviewView(300, 200, 1.7, -140.25, 35.5),
        _ => throw new ArgumentOutOfRangeException(nameof(name)),
    };

    public static TheoryData<string, string> Cases()
    {
        var data = new TheoryData<string, string>();
        foreach (var scene in SceneNames)
        {
            data.Add(scene, "fit");
            data.Add(scene, "zoomed");
        }
        return data;
    }

    /// <summary>Renders until the background reference pieces are in, then once more (the settled frame).</summary>
    public static PreviewFrame Settled(PreviewRenderer preview, PreviewView view, double scale = 1)
    {
        var frame = preview.RenderFrame(view, scale);
        for (var i = 0; i < 10_000 && frame.DeferredCells > 0; i++) frame = preview.RenderFrame(view, scale);
        if (frame.PendingCells == 0 && frame.DeferredCells == 0) return frame;
        WaitIdle(preview);
        frame = preview.RenderFrame(view, scale);
        Assert.Equal(0, frame.PendingCells);
        Assert.Equal(0, frame.DeferredCells);
        return frame;
    }

    /// <summary>
    /// Blocks until the background reference pieces are done: GPU tests must stay on the thread their GL context is current on.
    /// </summary>
    public static void WaitIdle(PreviewRenderer preview) =>
        Assert.True(preview.WhenReferenceIdle().Wait(TimeSpan.FromSeconds(60)), "reference pieces did not finish");

    /// <summary>ΔE2000 of the preview's content against the CPU export path on the same frame (shader + reference fallback).</summary>
    public static ShaderReferenceMatchTests.Stats CompareWithCpu(RenderScene scene, PreviewRenderer preview, PreviewFrame frame)
    {
        var image = new byte[frame.Width * frame.Height * 4];
        preview.ReadPixels(frame, image);
        var c = frame.Content;
        Assert.True(c.Width > 0 && c.Height > 0);
        var actual = new byte[c.Width * c.Height * 4];
        for (var row = 0; row < c.Height; row++)
            image.AsSpan(((c.Y - frame.ImageY + row) * frame.Width + c.X - frame.ImageX) * 4, c.Width * 4).CopyTo(actual.AsSpan(row * c.Width * 4));

        using var shader = WeaveShader.Create(scene.Project, scene.Sources, frame.Frame);
        var cpu = new CpuTileRenderer(shader, fallback: () => ReferenceRenderer.Create(scene.Project, scene.Sources, frame.Frame));
        var expected = cpu.Render8(c);
        return ShaderReferenceMatchTests.Compare([.. expected.Select(b => b / 255f)], [.. actual.Select(b => b / 255f)], c.Width,
            TransferCurve.For(scene.Project.ColorSpace));
    }

    /// <summary>Pixels outside the content are transparent.</summary>
    public static void AssertTransparentOutside(PreviewRenderer preview, PreviewFrame frame)
    {
        var image = new byte[frame.Width * frame.Height * 4];
        preview.ReadPixels(frame, image);
        var c = frame.Content;
        for (var y = 0; y < frame.Height; y++)
            for (var x = 0; x < frame.Width; x++)
            {
                int fx = frame.ImageX + x, fy = frame.ImageY + y;
                if (fx >= c.X && fx < c.X + c.Width && fy >= c.Y && fy < c.Y + c.Height) continue;
                Assert.True(image[(y * frame.Width + x) * 4 + 3] == 0, $"opaque pixel ({x}, {y}) outside the canvas");
            }
    }
}
