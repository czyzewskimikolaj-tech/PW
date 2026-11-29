using Avalonia;
using Avalonia.Win32;
using PhotoWeaving.App.Diagnostics;
using Velopack;

namespace PhotoWeaving.App;

/// <summary>Desktop entry point.</summary>
public static class Program
{
    /// <summary>Command-line switch that forces CPU (software) rendering of the window.</summary>
    public const string SoftwareSwitch = "--software";

    /// <summary>Test switch: close the main window this many milliseconds after it opens (smoke start in CI).</summary>
    public const string ExitAfterSwitch = "--exit-after";

    /// <summary>Diagnostic switch: write a key=value startup report (render mode, first frame time) to this path.</summary>
    public const string StartupReportSwitch = "--startup-report";

    [STAThread]
    public static int Main(string[] args)
    {
        // Installer hooks: when Setup.exe or Update.exe starts the app with an install, update or uninstall
        // argument, this handles it and exits the process. A portable copy (not installed) passes through
        // unchanged. No update source is configured, so nothing is downloaded.
        VelopackApp.Build().SetArgs(args).Run();

        var options = StartupOptions.Parse(args);
        App.Startup = options;
        if (options.StartupReportPath is not { } reportPath)
            return BuildAvaloniaApp(options.Software).StartWithClassicDesktopLifetime(args);

        var reporter = new StartupReporter(reportPath, options.Software);
        try
        {
            int code = BuildAvaloniaApp(options.Software)
                .AfterSetup(_ => reporter.Install())
                .StartWithClassicDesktopLifetime(args);
            return reporter.Complete(code);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
            try
            {
                reporter.Fail(ex);
            }
            catch (Exception writeError) when (writeError is IOException or UnauthorizedAccessException)
            {
                Console.Error.WriteLine(writeError);
            }
            return 1;
        }
    }

    /// <summary>Used by the Avalonia previewer; always the GPU configuration.</summary>
    public static AppBuilder BuildAvaloniaApp() => BuildAvaloniaApp(software: false);

    public static AppBuilder BuildAvaloniaApp(bool software) =>
        AppBuilder.Configure<App>()
            .UsePlatformDetect()
            // Windows: ANGLE restricted to Direct3D 11 (Vulkan crashes on the HD 520).
            .With(new Win32PlatformOptions
            {
                RenderingMode = software
                    ? [Win32RenderingMode.Software]
                    : [Win32RenderingMode.AngleEgl, Win32RenderingMode.Software],
            })
            .With(new AngleOptions { AllowedPlatformApis = [AngleOptions.PlatformApi.DirectX11] })
            .With(new X11PlatformOptions
            {
                RenderingMode = software
                    ? [X11RenderingMode.Software]
                    : [X11RenderingMode.Glx, X11RenderingMode.Egl, X11RenderingMode.Software],
            })
            .LogToTrace();
}

/// <summary>Parsed command line of the desktop app.</summary>
public sealed record StartupOptions(bool Software, int? ExitAfterMs, string? StartupReportPath = null)
{
    public static StartupOptions Parse(IReadOnlyList<string> args)
    {
        bool software = false;
        int? exitAfter = null;
        string? reportPath = null;
        for (int i = 0; i < args.Count; i++)
        {
            if (string.Equals(args[i], Program.SoftwareSwitch, StringComparison.OrdinalIgnoreCase))
                software = true;
            else if (string.Equals(args[i], Program.ExitAfterSwitch, StringComparison.OrdinalIgnoreCase)
                     && i + 1 < args.Count
                     && int.TryParse(args[i + 1], System.Globalization.NumberStyles.None,
                                     System.Globalization.CultureInfo.InvariantCulture, out int ms))
            {
                exitAfter = ms;
                i++;
            }
            else if (string.Equals(args[i], Program.StartupReportSwitch, StringComparison.OrdinalIgnoreCase)
                     && i + 1 < args.Count
                     && !string.IsNullOrWhiteSpace(args[i + 1])
                     && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
            {
                reportPath = args[i + 1];
                i++;
            }
        }
        return new StartupOptions(software, exitAfter, reportPath);
    }
}
