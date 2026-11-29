using System.Reflection;

namespace PhotoWeaving.App.Tests;

/// <summary>Only App may depend on Avalonia; Core, Imaging, Render and Export stay UI-free.</summary>
public class ArchitectureTests
{
    [Theory]
    [InlineData("PhotoWeaving.Core")]
    [InlineData("PhotoWeaving.Imaging")]
    [InlineData("PhotoWeaving.Render")]
    [InlineData("PhotoWeaving.Export")]
    public void Library_does_not_reference_avalonia_transitively(string assemblyName)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var avalonia = new List<string>();
        var queue = new Queue<AssemblyName>([new AssemblyName(assemblyName)]);
        while (queue.Count > 0)
        {
            var name = queue.Dequeue();
            if (!seen.Add(name.Name!)) continue;
            if (name.Name!.StartsWith("Avalonia", StringComparison.OrdinalIgnoreCase)) { avalonia.Add(name.Name); continue; }
            if (name.Name.StartsWith("System", StringComparison.Ordinal) || name.Name.StartsWith("Microsoft", StringComparison.Ordinal)
                || name.Name is "mscorlib" or "netstandard") continue;
            foreach (var reference in Assembly.Load(name).GetReferencedAssemblies()) queue.Enqueue(reference);
        }
        Assert.True(avalonia.Count == 0, $"{assemblyName} references: {string.Join(", ", avalonia)}");
    }
}
