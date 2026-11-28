using System.Collections.Concurrent;
using PhotoWeaving.Core.Geometry;
using PhotoWeaving.Render.Reference;
using PhotoWeaving.Render.Shader;
using PhotoWeaving.Render.Tests.Scenes;
using PhotoWeaving.Render.Tiles;
using Xunit.Abstractions;

namespace PhotoWeaving.Render.Tests.Shader;

/// <summary>The CPU shader render matches the reference render (CIEDE2000 mean ≤ 1, p99 ≤ 3), 8 bit and F32.</summary>
public class ShaderReferenceMatchTests(ITestOutputHelper output)
{
    private static readonly ConcurrentDictionary<string, Lazy<float[]>> References = new();

    /// <summary>Reference render of the whole scene, F32 (8 bit is its <see cref="ReferenceRenderer.To8"/>).</summary>
    internal static float[] Reference(RenderScene scene) => References.GetOrAdd(scene.Name, _ => new Lazy<float[]>(() =>
        scene.Renderer().RenderF32(new TileRect(0, 0, RenderScenes.Width, RenderScenes.Height)))).Value;

    public static TheoryData<string, bool> Cases()
    {
        var data = new TheoryData<string, bool>();
        foreach (var name in ShaderScenes.All().Select(s => s.Name))
        {
            data.Add(name, false);
            data.Add(name, true);
        }
        return data;
    }

    [Theory, MemberData(nameof(Cases))]
    public void Shader_matches_reference(string name, bool f32)
    {
        var scene = ShaderScenes.Scene(name);
        var rect = new TileRect(0, 0, RenderScenes.Width, RenderScenes.Height);
        using var shader = WeaveShader.Create(scene.Project, scene.Sources);
        var cpu = new CpuTileRenderer(shader);
        float[] expected, actual;
        if (f32)
        {
            expected = Reference(scene);
            actual = cpu.RenderF32(rect, shader.FullVariant);
        }
        else
        {
            expected = [.. Reference(scene).Select(v => ReferenceRenderer.To8(v) / 255f)];
            actual = [.. cpu.Render8(rect, shader.FullVariant).Select(b => b / 255f)];
        }

        var stats = Compare(expected, actual, rect.Width, TransferCurve.For(scene.Project.ColorSpace));
        output.WriteLine($"{name} {(f32 ? "F32" : "8bit")}: {stats}");
        Assert.True(stats.Mean <= 1 && stats.P99 <= 3, $"{name} {(f32 ? "F32" : "8bit")}: {stats}");
    }

    internal sealed record Stats(double Mean, double P99, double Max, int MaxX, int MaxY, double MaxAlphaDiff)
    {
        public override string ToString() =>
            $"mean ΔE2000 {Mean:F3}, p99 {P99:F3}, max {Max:F3} at ({MaxX}, {MaxY}), max |Δalpha| {MaxAlphaDiff:F4}";
    }

    /// <summary>ΔE2000 of every pixel, colours compared as linear premultiplied values (over black).</summary>
    internal static Stats Compare(float[] expected, float[] actual, int width, TransferCurve curve)
    {
        Assert.Equal(expected.Length, actual.Length);
        var n = expected.Length / 4;
        var d = new double[n];
        double max = -1, maxAlpha = 0;
        int maxAt = 0;
        for (var i = 0; i < n; i++)
        {
            var p = Linear(expected, 4 * i, curve);
            var q = Linear(actual, 4 * i, curve);
            d[i] = ColorDifference.DeltaE2000(ColorDifference.FromLinearSrgb(p.R, p.G, p.B), ColorDifference.FromLinearSrgb(q.R, q.G, q.B));
            maxAlpha = Math.Max(maxAlpha, Math.Abs(p.A - q.A));
            if (d[i] > max) (max, maxAt) = (d[i], i);
        }
        var mean = d.Average();
        Array.Sort(d);
        return new Stats(mean, d[(int)Math.Ceiling(0.99 * n) - 1], max, maxAt % width, maxAt / width, maxAlpha);
    }

    private static Rgba Linear(float[] image, int o, TransferCurve curve)
    {
        double a = image[o + 3];
        if (a <= 0) return Rgba.Transparent;
        return new Rgba(curve.ToLinear(image[o] / a) * a, curve.ToLinear(image[o + 1] / a) * a, curve.ToLinear(image[o + 2] / a) * a, a);
    }
}
