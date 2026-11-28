using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using Xunit.Abstractions;

namespace PhotoWeaving.Imaging.Tests;

/// <summary>Marks a static, parameterless method that <see cref="IsolatedProcess"/> may run in a child process.</summary>
[AttributeUsage(AttributeTargets.Method)]
internal sealed class IsolatedScenarioAttribute : Attribute;

/// <summary>A fact that measures something only Linux exposes (<c>/proc/self/fd</c>); reported as skipped elsewhere.</summary>
internal sealed class LinuxFactAttribute : FactAttribute
{
    public LinuxFactAttribute()
    {
        if (!OperatingSystem.IsLinux()) Skip = "Linux only: counts descriptors in /proc/self/fd.";
    }
}

/// <summary>
/// Runs a measurement scenario (process RSS, descriptors, handles) in a fresh child process started from this test
/// assembly, so the numbers do not depend on what other tests did before or in parallel in the test host.
/// The child is <c>dotnet exec PhotoWeaving.Imaging.Tests.dll --scenario &lt;type&gt; &lt;method&gt;</c>: same deps.json,
/// runtimeconfig.json and native libvips (runtimes/&lt;rid&gt;/native) as the test host. A failed assertion in the child
/// makes it exit with 1 and its exception text becomes the test failure.
/// </summary>
internal static class IsolatedProcess
{
    public const string ScenarioFlag = "--scenario";
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromMinutes(15);

    public static void Run(ITestOutputHelper output, Type type, string method, TimeSpan? timeout = null)
    {
        var psi = new ProcessStartInfo(DotnetHost())
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = AppContext.BaseDirectory,
        };
        foreach (var arg in new[] { "exec", typeof(IsolatedProcess).Assembly.Location, ScenarioFlag, type.FullName!, method })
            psi.ArgumentList.Add(arg);

        var stdout = new List<string>();
        var stderr = new List<string>();
        using var child = new Process { StartInfo = psi };
        child.OutputDataReceived += (_, e) => { if (e.Data is { } line) lock (stdout) stdout.Add(line); };
        child.ErrorDataReceived += (_, e) => { if (e.Data is { } line) lock (stderr) stderr.Add(line); };
        var watch = Stopwatch.StartNew();
        child.Start();
        child.BeginOutputReadLine();
        child.BeginErrorReadLine();
        var exited = child.WaitForExit(timeout ?? DefaultTimeout);
        if (!exited) child.Kill(entireProcessTree: true);
        child.WaitForExit();
        watch.Stop();

        // dotnet test hides test stdout by default; the lines also go to the test output, as before the isolation.
        foreach (var line in stdout)
        {
            output.WriteLine(line);
            Console.WriteLine(line);
        }
        output.WriteLine($"isolated {type.Name}.{method}: exit {(exited ? child.ExitCode : -1)}, {watch.Elapsed.TotalSeconds:0.0} s, " +
                         $"{stderr.Count} stderr lines");

        // Expected libvips warnings (damaged test files) also go to stderr; only the tail matters on failure.
        var tail = string.Join(Environment.NewLine, stderr.TakeLast(60));
        Assert.True(exited, $"isolated scenario {type.Name}.{method} timed out after {(timeout ?? DefaultTimeout).TotalMinutes:0} min:{Environment.NewLine}{tail}");
        Assert.True(child.ExitCode == 0, $"isolated scenario {type.Name}.{method} exited with {child.ExitCode}:{Environment.NewLine}{tail}");
    }

    /// <summary>Writes a <c>::notice::</c> line (forwarded by the parent) and, on GitHub, a job summary line.</summary>
    public static void Notice(string text, bool summary = true)
    {
        Console.WriteLine("::notice::" + text);
        if (summary && Environment.GetEnvironmentVariable("GITHUB_STEP_SUMMARY") is { Length: > 0 } file)
            File.AppendAllText(file, "- " + text + Environment.NewLine);
    }

    /// <summary>The dotnet muxer of the runtime that runs the tests (test host process, then its install root).</summary>
    private static string DotnetHost()
    {
        var exe = OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet";
        if (Environment.ProcessPath is { } self && Path.GetFileName(self).Equals(exe, StringComparison.OrdinalIgnoreCase))
            return self;
        // <root>/shared/Microsoft.NETCore.App/<version>/
        var root = Path.GetFullPath(Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", ".."));
        if (File.Exists(Path.Combine(root, exe))) return Path.Combine(root, exe);
        if (Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") is { Length: > 0 } host && File.Exists(host)) return host;
        return exe;
    }
}

/// <summary>Entry point of the test assembly (<c>GenerateProgramFile=false</c>); used only by <see cref="IsolatedProcess"/>.</summary>
internal static class ScenarioHost
{
    public static int Main(string[] args)
    {
        if (args is not [IsolatedProcess.ScenarioFlag, var typeName, var methodName])
        {
            Console.Error.WriteLine($"usage: dotnet exec PhotoWeaving.Imaging.Tests.dll {IsolatedProcess.ScenarioFlag} <type> <method>");
            return 2;
        }

        var method = typeof(ScenarioHost).Assembly.GetType(typeName)?
            .GetMethod(methodName, BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic, Type.EmptyTypes);
        if (method?.GetCustomAttribute<IsolatedScenarioAttribute>() is null)
        {
            Console.Error.WriteLine($"no [IsolatedScenario] static method {typeName}.{methodName}()");
            return 2;
        }

        // JIT of the probes loads System.Diagnostics.Process(.dll) and its dependencies: 2 mapped descriptors per assembly
        // on Linux. In the shared test host other tests had loaded them; here they must not appear between two readings.
        _ = Import.ProcessStats.RssBytes() + Import.ProcessStats.OpenHandles() + Export.RamProbe.CurrentRssBytes();
        // CI Linux (runtime 10.0.15) loads System.IO.Pipelines lazily in the middle of a scenario (run 45793142701:
        // "new: 70 -> .../System.IO.Pipelines.dll, 71 -> ..."); load it up front so it is not counted as a leak.
        _ = typeof(System.IO.Pipelines.Pipe).Assembly;

        try
        {
            method.Invoke(null, null);
            return 0;
        }
        catch (TargetInvocationException e) when (e.InnerException is { } inner)
        {
            Console.Error.WriteLine(inner.ToString());
            return 1;
        }
        finally
        {
            Console.Out.Flush();
        }
    }
}
