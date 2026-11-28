using PhotoWeaving.Render.Preview;
using PhotoWeaving.Render.Tests.Preview;
using PhotoWeaving.Render.Tests.Scenes;
using Xunit.Abstractions;

namespace PhotoWeaving.Render.Tests.Gpu;

/// <summary>
/// The GPU preview (OpenGL; llvmpipe in CI, correctness only) of a view matches the CPU
/// render of the same frame (ΔE2000 mean ≤ 1, p99 ≤ 3, settled, cells over the SkSL limit included); scale 0.5 gives half
/// the size; repeated frames do not grow the GPU resource cache.
/// </summary>
[Trait("Category", "Gpu")]
[Collection(GlxContext.Collection)]
public class GpuPreviewTests(ITestOutputHelper output)
{
    [GpuTheory, MemberData(nameof(PreviewKit.Cases), MemberType = typeof(PreviewKit))]
    public void Gpu_preview_matches_the_cpu_render(string sceneName, string viewName)
    {
        var scene = PreviewKit.Scene(sceneName);
        using var gl = GlxContext.TryCreate(out var reason) ?? throw new InvalidOperationException($"No GPU context: {reason}");
        using var preview = new PreviewRenderer(gl.Context);
        preview.SetScene(scene.Project, scene.Sources);
        var frame = PreviewKit.Settled(preview, PreviewKit.View(viewName));
        var stats = PreviewKit.CompareWithCpu(scene, preview, frame);
        var label = $"{sceneName} {viewName} on {gl.Renderer}";
        output.WriteLine($"{label}: image {frame.Width}x{frame.Height}, reference cells {frame.ReferenceCells}/{frame.VisibleCells}, {stats}");
        Assert.True(stats.Mean <= 1 && stats.P99 <= 3, $"{label}: {stats}");
        PreviewKit.AssertTransparentOutside(preview, frame);
    }

    [GpuTheory]
    [InlineData("AlphaEdge")]
    [InlineData("FourSetsCycleTight")]
    public void Gpu_half_scale_gives_half_the_size(string sceneName)
    {
        var scene = PreviewKit.Scene(sceneName);
        using var gl = GlxContext.TryCreate(out var reason) ?? throw new InvalidOperationException($"No GPU context: {reason}");
        using var preview = new PreviewRenderer(gl.Context);
        preview.SetScene(scene.Project, scene.Sources);
        var frame = PreviewKit.Settled(preview, PreviewKit.View("fit"), 0.5);
        Assert.Equal((RenderScenes.Width / 2, RenderScenes.Height / 2), (frame.Width, frame.Height));
        var stats = PreviewKit.CompareWithCpu(scene, preview, frame);
        output.WriteLine($"{sceneName} at 0.5: {stats}");
        Assert.True(stats.Mean <= 1 && stats.P99 <= 3, stats.ToString());
    }

    [GpuTheory]
    [InlineData("AlphaEdge")]
    [InlineData("ThreeBeziersAlphaEdge")]
    public void Gpu_repeated_frames_do_not_grow_memory(string sceneName)
    {
        var scene = PreviewKit.Scene(sceneName);
        using var gl = GlxContext.TryCreate(out var reason) ?? throw new InvalidOperationException($"No GPU context: {reason}");
        using var preview = new PreviewRenderer(gl.Context);
        preview.SetScene(scene.Project, scene.Sources);
        var view = PreviewKit.View("zoomed");
        using var target = SkiaSharp.SKSurface.Create(gl.Context, false, new SkiaSharp.SKImageInfo(view.ViewportWidth, view.ViewportHeight));
        for (var i = 0; i < 6; i++)
        {
            preview.Render(target.Canvas, view, i % 2 == 0 ? 1 : 0.5);
            gl.Context.Flush();
        }
        gl.Context.GetResourceCacheUsage(out var resources0, out var bytes0);
        var stats0 = preview.Stats;
        for (var i = 0; i < 60; i++)
        {
            preview.Render(target.Canvas, view, i % 2 == 0 ? 1 : 0.5);
            gl.Context.Flush();
        }
        gl.Context.GetResourceCacheUsage(out var resources1, out var bytes1);
        var stats1 = preview.Stats;
        output.WriteLine($"{sceneName}: GPU cache {resources0} / {bytes0} B -> {resources1} / {bytes1} B; {stats0} -> {stats1}");
        Assert.True(bytes1 <= bytes0, $"GPU resource cache grew from {bytes0} to {bytes1} B");
        Assert.Equal((stats0.SourceUploads, stats0.PieceBuilds, stats0.LayerBakes, stats0.FrameStates),
            (stats1.SourceUploads, stats1.PieceBuilds, stats1.LayerBakes, stats1.FrameStates));
    }
}
