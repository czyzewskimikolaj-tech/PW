using PhotoWeaving.Core.Geometry;
using PhotoWeaving.Render.Reference;
using PhotoWeaving.Render.Shader;
using PhotoWeaving.Render.Tests.Golden;
using PhotoWeaving.Render.Tests.Scenes;
using PhotoWeaving.Render.Tests.Shader;
using PhotoWeaving.Render.Tiles;
using SkiaSharp;
using Xunit.Abstractions;

namespace PhotoWeaving.Render.Tests.Gpu;

/// <summary>Runs when a GLX context with a SkiaSharp GPU backend can be created (Linux, <c>xvfb-run</c>); skipped with the reason otherwise.</summary>
internal sealed class GpuTheoryAttribute : TheoryAttribute
{
    private static readonly Lazy<string?> Unavailable = new(() =>
    {
        // probed on a dedicated thread: the context is current on the creating thread only
        string? reason = null;
        var probe = new Thread(() =>
        {
            using var gl = GlxContext.TryCreate(out var why);
            reason = gl is null ? why : null;
        });
        probe.Start();
        probe.Join();
        return reason;
    });

    /// <summary>Set to 1 (CI step under <c>xvfb-run</c>) to fail instead of skipping when there is no context.</summary>
    public const string RequireVariable = "PHOTOWEAVING_REQUIRE_GPU";

    public GpuTheoryAttribute()
    {
        if (Environment.GetEnvironmentVariable(RequireVariable) != "1" && Unavailable.Value is { } reason)
            Skip = $"No GPU context: {reason}. Run under xvfb-run on Linux.";
    }
}

/// <summary>
/// The same SkSL computes the preview (GPU) and the export (CPU); the CPU result is the reference. The same tiles drawn on a
/// GPU surface (OpenGL; llvmpipe in CI, correctness only, times are not a result) match the CPU render: CIEDE2000
/// mean ≤ 1, p99 ≤ 3. Scenes: the CPU pattern cases and ThreeBeziersWithSet.
/// </summary>
[Trait("Category", "Gpu")]
[Collection(GlxContext.Collection)]
public class GpuCpuMatchTests(ITestOutputHelper output)
{
    public static TheoryData<string, bool> Cases()
    {
        var data = new TheoryData<string, bool>();
        foreach (var name in CpuGoldenTests.All.Select(c => c.Name).Append(nameof(RenderScenes.ThreeBeziersWithSet)))
        {
            data.Add(name, false);
            data.Add(name, true);
        }
        return data;
    }

    private static GoldenCase Case(string name) => CpuGoldenTests.All.SingleOrDefault(c => c.Name == name)
        ?? new GoldenCase(name, RenderScenes.ThreeBeziersWithSet, new PixelFrame(RenderScenes.Width, RenderScenes.Height),
            new TileRect(0, 0, RenderScenes.Width, RenderScenes.Height));

    [GpuTheory, MemberData(nameof(Cases))]
    public void Gpu_render_matches_the_cpu_render(string name, bool f32)
    {
        var c = Case(name);
        var cpuBytes = CpuGoldenTests.Render(c, f32);

        using var gl = GlxContext.TryCreate(out var reason) ?? throw new InvalidOperationException($"No GPU context: {reason}");
        var scene = c.Scene();
        using var shader = WeaveShader.Create(scene.Project, scene.Sources, c.Frame);
        var gpu = new CpuTileRenderer(shader) { SurfaceFactory = gl.Surface };
        var gpuBytes = f32
            ? System.Runtime.InteropServices.MemoryMarshal.AsBytes(gpu.RenderF32(c.Rect).AsSpan()).ToArray()
            : gpu.Render8(c.Rect);

        var stats = ShaderReferenceMatchTests.Compare(CpuGoldenTests.Floats(cpuBytes, f32), CpuGoldenTests.Floats(gpuBytes, f32),
            c.Rect.Width, TransferCurve.For(scene.Project.ColorSpace));
        var label = $"{name} {(f32 ? "F32 (GPU surface F16)" : "8bit")} on {gl.Renderer}";
        output.WriteLine($"{label}: {stats}");
        Assert.True(stats.Mean <= 1 && stats.P99 <= 3, $"{label}: {stats}");
    }
}
