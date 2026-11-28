using System.Reflection;
using System.Text.Json;

namespace PhotoWeaving.Imaging.Tests;

/// <summary>Imaging is the NetVips layer; it must not pull in UI (Avalonia) or the renderer's SkiaSharp.</summary>
public class ArchitectureTests
{
    private static readonly string[] ForbiddenPrefixes =
        ["Avalonia", "SkiaSharp", "System.Drawing", "System.Windows.Forms", "PresentationCore", "PresentationFramework", "WindowsBase"];

    private static bool IsForbidden(string name) =>
        ForbiddenPrefixes.Any(p => name.StartsWith(p, StringComparison.OrdinalIgnoreCase));

    private static string ImagingProjectDir() =>
        typeof(ArchitectureTests).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .Single(a => a.Key == "ImagingProjectDir").Value!;

    [Fact]
    public void Imaging_nuget_graph_has_no_ui_or_skia()
    {
        var assetsPath = Path.Combine(ImagingProjectDir(), "obj", "project.assets.json");
        Assert.True(File.Exists(assetsPath), $"NuGet assets file not found: {assetsPath}");
        using var assets = JsonDocument.Parse(File.ReadAllText(assetsPath));
        var names = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var lib in assets.RootElement.GetProperty("libraries").EnumerateObject())
            names.Add(lib.Name.Split('/')[0]);
        Assert.Contains("NetVips", names);
        var forbidden = names.Where(IsForbidden).ToList();
        Assert.True(forbidden.Count == 0, "Imaging depends on: " + string.Join(", ", forbidden));
    }
}
