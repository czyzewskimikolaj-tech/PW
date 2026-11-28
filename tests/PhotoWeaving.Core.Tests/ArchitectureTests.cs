using System.Reflection;
using System.Text.Json;
using System.Xml.Linq;
using CsCheck;
using PhotoWeaving.Core;

namespace PhotoWeaving.Core.Tests;

/// <summary>
/// Core has no UI and no image I/O, so it must not reference Avalonia, SkiaSharp or NetVips, nor the
/// imaging/UI libraries of the System/Microsoft family, neither directly nor transitively (packages, projects, assemblies).
/// </summary>
public class ArchitectureTests
{
    private static readonly string[] ForbiddenPrefixes =
    [
        "Avalonia", "SkiaSharp", "NetVips",
        // System/Microsoft imaging and UI stacks, which platform-assembly skipping would otherwise let through.
        "System.Drawing",                // GDI+ (System.Drawing.Common), Bitmap/Image I/O
        "System.Windows.Forms",
        "PresentationCore",              // WPF System.Windows.Media.Imaging (WIC codecs)
        "PresentationFramework",
        "WindowsBase",
        "Microsoft.WindowsDesktop.App",  // WPF/WinForms framework reference (UseWPF, UseWindowsForms)
        "Microsoft.Windows.SDK.NET",     // WinRT projections: Windows.Graphics.Imaging
        "Microsoft.Maui.Graphics",
        "Microsoft.Graphics.Win2D",
    ];

    internal static bool IsForbidden(string name) =>
        ForbiddenPrefixes.Any(p => name.StartsWith(p, StringComparison.OrdinalIgnoreCase));

    private static string CoreProjectDir()
    {
        var dir = typeof(ArchitectureTests).Assembly
            .GetCustomAttributes<AssemblyMetadataAttribute>()
            .Single(a => a.Key == "CoreProjectDir").Value;
        Assert.False(string.IsNullOrEmpty(dir), "CoreProjectDir metadata is missing");
        Assert.True(Directory.Exists(dir), $"Core project directory not found: {dir}");
        return dir!;
    }

    /// <summary>Library names (packages and projects, direct and transitive) from a NuGet assets file.</summary>
    internal static IReadOnlyList<string> LibraryNames(JsonDocument assets)
    {
        var names = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        var root = assets.RootElement;
        if (root.TryGetProperty("libraries", out var libraries))
            foreach (var lib in libraries.EnumerateObject())
                names.Add(lib.Name.Split('/')[0]);
        if (root.TryGetProperty("targets", out var targets))
            foreach (var target in targets.EnumerateObject())
                foreach (var lib in target.Value.EnumerateObject())
                    names.Add(lib.Name.Split('/')[0]);
        if (root.TryGetProperty("project", out var project) &&
            project.TryGetProperty("frameworks", out var frameworks))
            foreach (var fw in frameworks.EnumerateObject())
            {
                if (fw.Value.TryGetProperty("dependencies", out var deps))
                    foreach (var d in deps.EnumerateObject())
                        names.Add(d.Name);
                if (fw.Value.TryGetProperty("frameworkReferences", out var fwRefs))
                    foreach (var r in fwRefs.EnumerateObject())
                        names.Add(r.Name);
            }
        return names.ToList();
    }

    [Fact]
    public void Core_nuget_graph_has_no_forbidden_packages_or_projects()
    {
        var assetsPath = Path.Combine(CoreProjectDir(), "obj", "project.assets.json");
        Assert.True(File.Exists(assetsPath), $"NuGet assets file not found (restore Core first): {assetsPath}");
        using var assets = JsonDocument.Parse(File.ReadAllText(assetsPath));

        var projectName = assets.RootElement.GetProperty("project").GetProperty("restore")
            .GetProperty("projectName").GetString();
        Assert.Equal(CoreAssembly.Name, projectName);

        var forbidden = LibraryNames(assets).Where(IsForbidden).ToList();
        Assert.True(forbidden.Count == 0, "Core depends on: " + string.Join(", ", forbidden));
    }

    [Fact]
    public void Core_project_file_has_no_forbidden_references()
    {
        var csproj = Path.Combine(CoreProjectDir(), CoreAssembly.Name + ".csproj");
        var itemTypes = new[] { "Reference", "PackageReference", "ProjectReference", "FrameworkReference" };
        var forbidden = XDocument.Load(csproj).Descendants()
            .Where(e => itemTypes.Contains(e.Name.LocalName))
            .Select(e => (string?)e.Attribute("Include") ?? (string?)e.Attribute("Update") ?? "")
            .Select(include => Path.GetFileNameWithoutExtension(include.Split(',')[0].Trim()))
            .Where(IsForbidden)
            .ToList();
        Assert.True(forbidden.Count == 0, "Core.csproj references: " + string.Join(", ", forbidden));
    }

    [Fact]
    public void Core_assembly_references_are_free_of_forbidden_assemblies_transitively()
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var forbidden = new List<string>();
        var queue = new Queue<Assembly>([typeof(CoreAssembly).Assembly]);
        while (queue.Count > 0)
        {
            foreach (var reference in queue.Dequeue().GetReferencedAssemblies())
            {
                var name = reference.Name ?? "";
                if (!seen.Add(name)) continue;
                if (IsForbidden(name)) { forbidden.Add(name); continue; }
                if (IsPlatformAssembly(name)) continue;
                try { queue.Enqueue(Assembly.Load(reference)); }
                catch (FileNotFoundException) { /* not deployed; its name was already checked */ }
            }
        }
        Assert.True(forbidden.Count == 0, "Core assembly references: " + string.Join(", ", forbidden));
    }

    private static bool IsPlatformAssembly(string name) =>
        name is "netstandard" or "mscorlib" ||
        name.StartsWith("System", StringComparison.Ordinal) ||
        name.StartsWith("Microsoft.", StringComparison.Ordinal);

    [Fact]
    public void Assets_parser_detects_forbidden_transitive_package()
    {
        const string json = """
            {
              "targets": { "net10.0": { "Avalonia.Base/12.2.0": {}, "Some.Lib/1.0.0": {} } },
              "libraries": { "SkiaSharp.NativeAssets.Linux/3.119.4": {}, "Some.Lib/1.0.0": {} },
              "project": { "frameworks": { "net10.0": { "dependencies": { "NetVips": {} } } } }
            }
            """;
        using var doc = JsonDocument.Parse(json);
        var forbidden = LibraryNames(doc).Where(IsForbidden).ToList();
        Assert.Equal(["Avalonia.Base", "NetVips", "SkiaSharp.NativeAssets.Linux"], forbidden);
    }

    [Theory]
    [InlineData("System.Drawing.Common", true)]
    [InlineData("System.Drawing", true)]
    [InlineData("System.Windows.Forms", true)]
    [InlineData("PresentationCore", true)]
    [InlineData("WindowsBase", true)]
    [InlineData("Microsoft.WindowsDesktop.App.WPF", true)]
    [InlineData("Microsoft.Windows.SDK.NET.Ref", true)]
    [InlineData("Microsoft.Maui.Graphics", true)]
    [InlineData("Microsoft.Graphics.Win2D", true)]
    [InlineData("System.Runtime", false)]
    [InlineData("System.Text.Json", false)]
    [InlineData("System.Collections.Immutable", false)]
    [InlineData("Microsoft.Win32.Primitives", false)]
    [InlineData("Microsoft.NETCore.App", false)]
    public void Platform_imaging_libraries_are_forbidden_and_core_platform_is_not(string name, bool forbidden) =>
        Assert.Equal(forbidden, IsForbidden(name));

    [Fact]
    public void Forbidden_match_ignores_case_and_suffix()
    {
        var gen =
            from prefix in Gen.OneOf(ForbiddenPrefixes)
            from flips in Gen.Bool.Array[prefix.Length]
            from suffix in Gen.String[Gen.Char.AlphaNumeric, 0, 12]
            select (new string(prefix.Select((c, i) => flips[i] ? char.ToUpperInvariant(c) : char.ToLowerInvariant(c)).ToArray()), suffix);
        gen.Sample(t => IsForbidden(t.Item1 + "." + t.suffix) && IsForbidden(t.Item1 + t.suffix));
    }
}
