using System.Diagnostics;
using System.Runtime.InteropServices;
using PhotoWeaving.Cli.Commands;
using Xunit.Abstractions;

namespace PhotoWeaving.Cli.Tests;

internal sealed record CliResult(int Code, string Out, string Err)
{
    public override string ToString() => $"exit {Code}\nstdout:\n{Out}\nstderr:\n{Err}";

    /// <summary>Values of <c>key=value</c> on the stdout lines starting with <paramref name="prefix"/>.</summary>
    public List<Dictionary<string, string>> Lines(string prefix) =>
        Out.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Where(l => l.StartsWith(prefix + " ", StringComparison.Ordinal))
            .Select(l => l.Split(' ').Skip(1).Select(kv => kv.Split('=', 2)).Where(kv => kv.Length == 2).ToDictionary(kv => kv[0], kv => kv[1]))
            .ToList();
}

/// <summary>Runs Cli commands in-process (<see cref="CliApp.Run"/>) or as the built executable in a child process.</summary>
internal static class CliRunner
{
    public static CliResult Run(ITestOutputHelper? output, params string[] args) => Run(output, CancellationToken.None, null, args);

    public static CliResult Run(ITestOutputHelper? output, CancellationToken cancellation, IProgress<double>? progress, params string[] args)
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var code = CliApp.Run(args, new CliContext(TextWriter.Synchronized(stdout), TextWriter.Synchronized(stderr), cancellation) { Progress = progress });
        var result = new CliResult(code, stdout.ToString(), stderr.ToString());
        output?.WriteLine($"> {string.Join(' ', args)}\n{result}");
        return result;
    }

    /// <summary><c>dotnet exec PhotoWeaving.Cli.dll</c> from the test output (same native libvips as the tests).</summary>
    public static CliResult RunProcess(ITestOutputHelper? output, TimeSpan timeout, params string[] args)
    {
        var psi = new ProcessStartInfo(DotnetHost())
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = AppContext.BaseDirectory,
        };
        psi.ArgumentList.Add("exec");
        psi.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "PhotoWeaving.Cli.dll"));
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var child = Process.Start(psi) ?? throw new InvalidOperationException("Cli did not start.");
        var stdout = child.StandardOutput.ReadToEndAsync();
        var stderr = child.StandardError.ReadToEndAsync();
        if (!child.WaitForExit(timeout))
        {
            child.Kill(entireProcessTree: true);
            Assert.Fail($"Cli {string.Join(' ', args)} timed out after {timeout.TotalSeconds:F0} s");
        }

        child.WaitForExit();
        var result = new CliResult(child.ExitCode, stdout.Result, stderr.Result);
        output?.WriteLine($"> (process) {string.Join(' ', args)}\n{result}");
        return result;
    }

    private static string DotnetHost()
    {
        var exe = OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet";
        if (Environment.ProcessPath is { } self && Path.GetFileName(self).Equals(exe, StringComparison.OrdinalIgnoreCase)) return self;
        var root = Path.GetFullPath(Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", ".."));
        if (File.Exists(Path.Combine(root, exe))) return Path.Combine(root, exe);
        if (Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") is { Length: > 0 } host && File.Exists(host)) return host;
        return exe;
    }
}
