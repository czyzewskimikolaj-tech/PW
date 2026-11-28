using System.IO.Compression;
using System.Reflection;
using System.Runtime.InteropServices;
using PhotoWeaving.Core.Geometry;
using PhotoWeaving.Core.Model;
using PhotoWeaving.Render.Reference;
using PhotoWeaving.Render.Shader;
using PhotoWeaving.Render.Tests.Scenes;
using PhotoWeaving.Render.Tests.Shader;
using PhotoWeaving.Render.Tiles;
using Xunit.Abstractions;

namespace PhotoWeaving.Render.Tests.Golden;

/// <summary>A small CPU shader render compared byte for byte with a pattern file in the repo.</summary>
public sealed record GoldenCase(string Name, Func<RenderScene> Scene, PixelFrame Frame, TileRect Rect)
{
    public override string ToString() => Name;
}

/// <summary>Refreshes the pattern files when <see cref="CpuGoldenTests.RefreshVariable"/> is 1; skipped otherwise.</summary>
internal sealed class GoldenRefreshFactAttribute : FactAttribute
{
    public GoldenRefreshFactAttribute()
    {
        if (Environment.GetEnvironmentVariable(CpuGoldenTests.RefreshVariable) != "1")
            Skip = $"Pattern refresh tool: set {CpuGoldenTests.RefreshVariable}=1 to rewrite tests/PhotoWeaving.Render.Tests/Golden/*.br.";
    }
}

/// <summary>
/// Exact CPU image patterns on Linux and Windows: the CPU shader render
/// of small scenes (8 bit and F32) equals the pattern in <c>Golden/</c> byte for byte; on a difference the test reports
/// CIEDE2000 (mean, p99, max) and the first differing pixels. Pattern file: the packed RGBA rows split into byte planes
/// (byte k of every component together), Brotli. Refresh: see <see cref="Refresh_patterns"/>.
/// </summary>
public class CpuGoldenTests(ITestOutputHelper output)
{
    public const string RefreshVariable = "PHOTOWEAVING_REFRESH_GOLDEN";

    private static readonly PixelFrame Small = new(128, 96);
    private static readonly TileRect Whole = new(0, 0, 128, 96);

    public static IReadOnlyList<GoldenCase> All { get; } =
    [
        new("AlphaEdge", () => ShaderScenes.Scene("AlphaEdge"), Small, Whole),
        new("AlphaEdgeTransparent", () => ShaderScenes.Scene("AlphaEdge").With(p =>
            ProjectEdits.SetBackground(p, new Background(true, new ColorRgb8(0, 0, 0))), "transparent"), Small, Whole),
        new(nameof(RenderScenes.ThreeBeziersAlphaEdge), RenderScenes.ThreeBeziersAlphaEdge, Small, Whole),
        new(nameof(ShaderScenes.FourSetsCycle), ShaderScenes.FourSetsCycle, Small, Whole),
    ];

    public static TheoryData<string, bool> Cases()
    {
        var data = new TheoryData<string, bool>();
        foreach (var c in All)
        {
            data.Add(c.Name, false);
            data.Add(c.Name, true);
        }
        return data;
    }

    [Theory, MemberData(nameof(Cases))]
    public void Cpu_render_equals_the_pattern(string name, bool f32)
    {
        var c = All.Single(g => g.Name == name);
        var actual = Render(c, f32);
        var expected = Read(Path.Combine(AppContext.BaseDirectory, "Golden", FileName(c, f32)), actual.Length, f32);
        if (actual.AsSpan().SequenceEqual(expected)) return;

        var report = Describe(c, expected, actual, f32);
        output.WriteLine(report);
        Assert.Fail(report);
    }

    [GoldenRefreshFact]
    public void Refresh_patterns()
    {
        var dir = Path.Combine(TestProjectDir(), "Golden");
        long total = 0;
        foreach (var c in All)
            foreach (var f32 in new[] { false, true })
            {
                var path = Path.Combine(dir, FileName(c, f32));
                File.WriteAllBytes(path, Encode(Render(c, f32), f32 ? 4 : 1));
                total += new FileInfo(path).Length;
                output.WriteLine($"{Path.GetFileName(path)}: {new FileInfo(path).Length} B");
            }
        output.WriteLine($"total {total} B");
    }

    /// <summary>CPU shader render of the case as bytes: RGBA 8 bit, or the float32 components' bytes (little endian).</summary>
    internal static byte[] Render(GoldenCase c, bool f32)
    {
        var scene = c.Scene();
        using var shader = WeaveShader.Create(scene.Project, scene.Sources, c.Frame);
        var cpu = new CpuTileRenderer(shader);
        return f32 ? MemoryMarshal.AsBytes(cpu.RenderF32(c.Rect).AsSpan()).ToArray() : cpu.Render8(c.Rect);
    }

    /// <summary>Pixels as floats 0..1 (8 bit divided by 255) for <see cref="ShaderReferenceMatchTests.Compare"/>.</summary>
    internal static float[] Floats(byte[] px, bool f32) =>
        f32 ? MemoryMarshal.Cast<byte, float>(px).ToArray() : [.. px.Select(b => b / 255f)];

    private static string Describe(GoldenCase c, byte[] expected, byte[] actual, bool f32)
    {
        var scene = c.Scene();
        var label = $"{c.Name} {(f32 ? "F32" : "8bit")}";
        var stats = ShaderReferenceMatchTests.Compare(Floats(expected, f32), Floats(actual, f32), c.Rect.Width,
            TransferCurve.For(scene.Project.ColorSpace));
        var pixel = f32 ? 16 : 4;
        var e = Floats(expected, f32);
        var a = Floats(actual, f32);
        var differing = Enumerable.Range(0, expected.Length / pixel)
            .Where(i => !expected.AsSpan(i * pixel, pixel).SequenceEqual(actual.AsSpan(i * pixel, pixel))).ToList();
        var first = differing.Take(5).Select(i =>
            $"({i % c.Rect.Width + c.Rect.X}, {i / c.Rect.Width + c.Rect.Y}) pattern {Show(e, i, f32)} actual {Show(a, i, f32)}");
        return $"{label}: {differing.Count} of {expected.Length / pixel} px differ from the pattern; {stats}; first: {string.Join("; ", first)}";
    }

    private static string Show(float[] px, int i, bool f32) => f32
        ? $"[{string.Join(" ", px.AsSpan(4 * i, 4).ToArray().Select(v => v.ToString("R")))}]"
        : $"[{string.Join(" ", px.AsSpan(4 * i, 4).ToArray().Select(v => (int)Math.Round(v * 255)))}]";

    private static string FileName(GoldenCase c, bool f32) => $"{c.Name}.{c.Frame.WidthPx}x{c.Frame.HeightPx}.{(f32 ? "f32" : "8")}.br";

    /// <summary>Byte planes (byte k of every <paramref name="component"/>-byte value together), Brotli at the best level.</summary>
    internal static byte[] Encode(byte[] px, int component)
    {
        var planes = new byte[px.Length];
        var n = px.Length / component;
        for (var i = 0; i < n; i++)
            for (var k = 0; k < component; k++)
                planes[k * n + i] = px[i * component + k];
        using var ms = new MemoryStream();
        using (var brotli = new BrotliStream(ms, CompressionLevel.SmallestSize))
            brotli.Write(planes);
        return ms.ToArray();
    }

    private static byte[] Read(string path, int length, bool f32)
    {
        Assert.True(File.Exists(path), $"Pattern {path} missing; refresh: {RefreshVariable}=1 dotnet test --filter Refresh_patterns");
        var planes = new byte[length];
        using (var brotli = new BrotliStream(File.OpenRead(path), CompressionMode.Decompress))
            brotli.ReadExactly(planes);
        var component = f32 ? 4 : 1;
        var n = length / component;
        var px = new byte[length];
        for (var i = 0; i < n; i++)
            for (var k = 0; k < component; k++)
                px[i * component + k] = planes[k * n + i];
        return px;
    }

    private static string TestProjectDir() =>
        typeof(CpuGoldenTests).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().Single(a => a.Key == "TestProjectDir").Value!;
}
