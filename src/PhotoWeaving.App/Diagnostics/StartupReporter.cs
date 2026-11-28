using System.Diagnostics;
using System.Globalization;
using Avalonia.Controls;
using Avalonia.Threading;
using PhotoWeaving.App.Localization;

namespace PhotoWeaving.App.Diagnostics;

/// <summary>
/// Writes the <c>--startup-report</c> file: after the first frame of the first opened window (<c>result=ok</c>),
/// on a startup exception (<c>result=error</c>), or at exit when no frame was rendered (<c>result=error</c>).
/// </summary>
public sealed class StartupReporter
{
    private readonly string _path;
    private readonly bool _software;
    private readonly long _mainTick = Environment.TickCount64;
    private readonly long? _processStartTick = ProcessStartTick();
    private int _attached;

    public StartupReporter(string path, bool software)
    {
        _path = path;
        _software = software;
    }

    /// <summary>
    /// Set by the canvas control once it knows whether it drew with a GRContext; null keeps <c>canvas_gpu=unknown</c>.
    /// </summary>
    public static Func<bool?>? CanvasGpuProbe { get; set; }

    /// <summary>The last report written to the file, or null.</summary>
    public StartupReport? Written { get; private set; }

    /// <summary>Reports on the first window that opens. Call after the Avalonia platform is set up.</summary>
    public void Install() => Window.WindowOpenedEvent.AddClassHandler<Window>((window, _) => Attach(window));

    /// <summary>Attaches the render probe to <paramref name="window"/>; only the first call has an effect.</summary>
    public void Attach(Window window)
    {
        if (Interlocked.Exchange(ref _attached, 1) != 0) return;
        long opened = Environment.TickCount64;
        var probe = new RenderProbe((info, frameTick) =>
            Dispatcher.UIThread.Post(() => OnFirstFrame(window, opened, frameTick, info)));
        if (!RenderProbe.AttachTo(window, probe))
            Write(StartupReport.FromError("NoCompositor", "the window has no composition visual", _software));
    }

    /// <summary>Exception that ended startup or the UI loop; replaces an earlier <c>ok</c> report.</summary>
    public void Fail(Exception exception) => Write(StartupReport.FromException(exception, _software));

    /// <summary>End of the UI loop: returns the process exit code (non-zero unless an <c>ok</c> report was written).</summary>
    public int Complete(int lifetimeExitCode)
    {
        if (Written is null)
            Write(StartupReport.FromError("NoFirstFrame", "the application exited before the first frame was rendered", _software));
        bool ok = Written?["result"] == StartupReport.ResultOk;
        return ok ? lifetimeExitCode : (lifetimeExitCode != 0 ? lifetimeExitCode : 1);
    }

    private void OnFirstFrame(Window window, long openedTick, long frameTick, RenderInfo info)
    {
        RenderProbe.Detach(window);
        var report = StartupReport.Create(StartupReport.ResultOk, _software)
            .Set("render_mode", info.Mode)
            .Set("render_context", info.ContextType)
            .Set("grcontext", info.GrContextBackend ?? "none")
            .Set("gl_version", info.GlVersion ?? "none")
            .Set("gl_renderer", info.GlRenderer ?? "none")
            .Set("canvas_gpu", CanvasGpuProbe?.Invoke())
            .Set("render_scaling", window.RenderScaling.ToString("0.##", CultureInfo.InvariantCulture))
            .Set("client_size", FormattableString.Invariant($"{window.ClientSize.Width:0}x{window.ClientSize.Height:0}"));
        if (_processStartTick is long start)
        {
            report.Set("opened_ms", openedTick - start).Set("first_frame_ms", frameTick - start);
        }
        else
        {
            report.Set("opened_ms", StartupReport.Unknown).Set("first_frame_ms", StartupReport.Unknown);
        }
        report.Set("first_frame_since_main_ms", frameTick - _mainTick)
            .SetCultures(CultureInfo.CurrentUICulture, Localizer.Instance.Culture, CultureInfo.CurrentCulture);
        Write(report);
    }

    private void Write(StartupReport report)
    {
        report.WriteTo(_path);
        Written = report;
    }

    /// <summary>Process start on the <see cref="Environment.TickCount64"/> clock (includes runtime start and single-file extraction).</summary>
    private static long? ProcessStartTick()
    {
        try
        {
            using var process = Process.GetCurrentProcess();
            return Environment.TickCount64 - (long)(DateTime.Now - process.StartTime).TotalMilliseconds;
        }
        catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException or System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }
}
