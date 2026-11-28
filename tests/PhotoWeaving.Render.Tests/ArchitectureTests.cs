using System.Reflection;
using System.Text.Json;
using SkiaSharp;

namespace PhotoWeaving.Render.Tests;

/// <summary>Render is the SkiaSharp/SkSL layer; it must not pull in UI (Avalonia) or NetVips (Imaging).</summary>
public class ArchitectureTests
{
    private static readonly string[] ForbiddenPrefixes =
        ["Avalonia", "NetVips", "System.Drawing", "System.Windows.Forms", "PresentationCore", "PresentationFramework", "WindowsBase"];

    private static string RenderProjectDir() =>
        typeof(ArchitectureTests).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .Single(a => a.Key == "RenderProjectDir").Value!;

    [Fact]
    public void Render_nuget_graph_has_no_ui_or_vips()
    {
        var assetsPath = Path.Combine(RenderProjectDir(), "obj", "project.assets.json");
        Assert.True(File.Exists(assetsPath), $"NuGet assets file not found: {assetsPath}");
        using var assets = JsonDocument.Parse(File.ReadAllText(assetsPath));
        var names = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var lib in assets.RootElement.GetProperty("libraries").EnumerateObject())
            names.Add(lib.Name.Split('/')[0]);
        Assert.Contains("SkiaSharp", names);
        var forbidden = names.Where(n => ForbiddenPrefixes.Any(p => n.StartsWith(p, StringComparison.OrdinalIgnoreCase))).ToList();
        Assert.True(forbidden.Count == 0, "Render depends on: " + string.Join(", ", forbidden));
    }

    [Fact]
    public void Skia_native_is_3_119()
    {
        Assert.Equal(119, SkiaSharpVersion.Native.Major); // native milestone (m119) of SkiaSharp 3.119.x
        Assert.Equal(3, typeof(SKCanvas).Assembly.GetName().Version!.Major);
    }

    [Fact]
    public void Sksl_runtime_shader_renders_on_cpu_raster()
    {
        var px = RenderInfo.SmokeRenderCpu(new SKColor(10, 20, 30, 255));
        Assert.Equal(new SKColor(10, 20, 30, 255), px);
    }
}
