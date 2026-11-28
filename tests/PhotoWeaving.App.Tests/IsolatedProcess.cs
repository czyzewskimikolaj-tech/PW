using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using Xunit.Abstractions;

namespace PhotoWeaving.App.Tests;

/// <summary>Marks a static, parameterless method that <see cref="IsolatedProcess"/> may run in a child process.</summary>
[AttributeUsage(AttributeTargets.Method)]
internal sealed class IsolatedScenarioAttribute : Attribute;

/// <summary>
/// Runs a measurement scenario in a fresh child process of this test assembly (pattern: Imaging tests,
/// <c>IsolatedProcess</c>), so process memory does not depend on the other tests in the host. The child gets its own
/// temporary directory (TMPDIR, TMP, TEMP); everything the scenario, libvips or the cache leave there fails the test.
/// </summary>
internal static class IsolatedProcess
{
    public const string ScenarioFlag = "--scenario";

    public static void Run(ITestOutputHelper output, Type type, string method, TimeSpan timeout)
    {
        var temp = Directory.CreateTempSubdirectory("pw-stb-child-");
        try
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
            foreach (var name in new[] { "TMPDIR", "TMP", "TEMP" }) psi.Environment[name] = temp.FullName;

            var stdout = new List<string>();
            var stderr = new List<string>();
            using var child = new Process { StartInfo = psi };
            child.OutputDataReceived += (_, e) => { if (e.Data is { } line) lock (stdout) stdout.Add(line); };
            child.ErrorDataReceived += (_, e) => { if (e.Data is { } line) lock (stderr) stderr.Add(line); };
            var watch = Stopwatch.StartNew();
            child.Start();
            child.BeginOutputReadLine();
            child.BeginErrorReadLine();
            var exited = child.WaitForExit(timeout);
            if (!exited) child.Kill(entireProcessTree: true);
            child.WaitForExit();
            watch.Stop();

            foreach (var line in stdout)
            {
                output.WriteLine(line);
                Console.WriteLine(line);
            }
            output.WriteLine($"isolated {type.Name}.{method}: exit {(exited ? child.ExitCode : -1)}, {watch.Elapsed.TotalSeconds:0.0} s");
            var tail = string.Join(Environment.NewLine, stderr.TakeLast(60));
            Assert.True(exited, $"isolated scenario {type.Name}.{method} timed out after {timeout.TotalSeconds:0} s:{Environment.NewLine}{tail}");
            Assert.True(child.ExitCode == 0, $"isolated scenario {type.Name}.{method} exited with {child.ExitCode}:{Environment.NewLine}{tail}");
            var left = Directory.GetFileSystemEntries(temp.FullName, "*", SearchOption.AllDirectories);
            Assert.True(left.Length == 0, "left in the temporary directory: " + string.Join(", ", left.Select(p => Path.GetRelativePath(temp.FullName, p))));
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    /// <summary>Writes a <c>::notice::</c> line (forwarded by the parent) and, on GitHub, a job summary line.</summary>
    public static void Notice(string text)
    {
        Console.WriteLine("::notice::" + text);
        if (Environment.GetEnvironmentVariable("GITHUB_STEP_SUMMARY") is { Length: > 0 } file)
            File.AppendAllText(file, "- " + text + Environment.NewLine);
    }

    private static string DotnetHost()
    {
        var exe = OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet";
        if (Environment.ProcessPath is { } self && Path.GetFileName(self).Equals(exe, StringComparison.OrdinalIgnoreCase))
            return self;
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
            Console.Error.WriteLine($"usage: dotnet exec PhotoWeaving.App.Tests.dll {IsolatedProcess.ScenarioFlag} <type> <method>");
            return 2;
        }
        var method = typeof(ScenarioHost).Assembly.GetType(typeName)?
            .GetMethod(methodName, BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic, Type.EmptyTypes);
        if (method?.GetCustomAttribute<IsolatedScenarioAttribute>() is null)
        {
            Console.Error.WriteLine($"no [IsolatedScenario] static method {typeName}.{methodName}()");
            return 2;
        }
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
