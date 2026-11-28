using Avalonia;
using Avalonia.Headless;

[assembly: AvaloniaTestApplication(typeof(PhotoWeaving.App.Tests.TestAppBuilder))]
// UI tests share the Avalonia dispatcher and the process-wide language; run them one at a time.
[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace PhotoWeaving.App.Tests;

/// <summary>Headless Avalonia with real Skia drawing, so captured frames contain pixels.</summary>
public static class TestAppBuilder
{
    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>()
            .UseSkia()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });
}

/// <summary>Runs test bodies on the headless UI thread (Avalonia.Headless.XUnit 12 requires xunit v3).</summary>
internal static class Ui
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);

    private static HeadlessUnitTestSession Session =>
        HeadlessUnitTestSession.GetOrStartForAssembly(typeof(Ui).Assembly);

    public static void Run(Action body)
    {
        using var cts = new CancellationTokenSource(Timeout);
        Session.Dispatch(body, cts.Token).GetAwaiter().GetResult();
    }

    /// <summary>PW_SNAPSHOT_DIR is set: tests that check layout also save their report snapshots (each costs a frame and a PNG).</summary>
    public static bool SnapshotsRequested => Environment.GetEnvironmentVariable("PW_SNAPSHOT_DIR") is { Length: > 0 };

    /// <summary>Directory for PNG snapshots: PW_SNAPSHOT_DIR, else a folder in the temp directory.</summary>
    public static string SnapshotDir()
    {
        string dir = Environment.GetEnvironmentVariable("PW_SNAPSHOT_DIR") is { Length: > 0 } d
            ? d
            : Path.Combine(Path.GetTempPath(), "PhotoWeaving.App.Tests");
        Directory.CreateDirectory(dir);
        return dir;
    }
}
