using System.Text;
using Avalonia.Headless;
using Avalonia.Threading;
using PhotoWeaving.App.Diagnostics;
using PhotoWeaving.App.Views;

namespace PhotoWeaving.App.Tests;

public sealed class StartupReportTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "PhotoWeaving.App.Tests", "startup-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
    }

    [Fact]
    public void Options_parse_startup_report_path()
    {
        Assert.Equal(new StartupOptions(false, 4000, "out/start.txt"),
            StartupOptions.Parse([Program.ExitAfterSwitch, "4000", Program.StartupReportSwitch, "out/start.txt"]));
        Assert.Equal(new StartupOptions(true, null, "r.txt"),
            StartupOptions.Parse([Program.StartupReportSwitch, "r.txt", Program.SoftwareSwitch]));
        // missing value, or the next switch in its place, leaves the report off and the switch is still read
        Assert.Equal(new StartupOptions(false, null, null), StartupOptions.Parse([Program.StartupReportSwitch]));
        Assert.Equal(new StartupOptions(true, null, null),
            StartupOptions.Parse([Program.StartupReportSwitch, Program.SoftwareSwitch]));
        Assert.Equal(new StartupOptions(false, null, null), StartupOptions.Parse([Program.StartupReportSwitch, " "]));
    }

    [Fact]
    public void Report_is_written_as_utf8_key_value_lines_with_result_first()
    {
        string path = Path.Combine(_dir, "nested", "start.txt");
        StartupReport.Create(StartupReport.ResultOk, softwareRequested: true)
            .Set("render_mode", "Software")
            .Set("note", "Zażółć\r\ngęślą\njaźń")
            .Set("render_mode", "AngleEgl/D3D11")
            .Set("empty", "")
            .WriteTo(path);

        byte[] bytes = File.ReadAllBytes(path);
        Assert.False(bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF, "BOM written");
        string text = Encoding.UTF8.GetString(bytes);
        string[] lines = text.TrimEnd('\n').Split('\n');
        Assert.Equal("result=ok", lines[0]);
        Assert.All(lines, l => Assert.Contains('=', l));
        Assert.False(File.Exists(path + ".tmp"));

        var values = StartupReport.Parse(text);
        Assert.Equal("software", values["render_requested"]);
        Assert.Equal("AngleEgl/D3D11", values["render_mode"]);
        Assert.Equal("Zażółć gęślą jaźń", values["note"]);
        Assert.Equal(StartupReport.Unknown, values["empty"]);
        foreach (string key in new[] { "version", "os", "os_arch", "runtime", "single_file" })
            Assert.False(string.IsNullOrWhiteSpace(values[key]), key);
        Assert.Equal(1, lines.Count(l => l.StartsWith("render_mode=", StringComparison.Ordinal)));
    }

    [Fact]
    public void Exception_report_has_error_result_type_and_message()
    {
        var error = new InvalidOperationException("outer\nline", new IOException("inner"));
        var values = StartupReport.Parse(StartupReport.FromException(error, softwareRequested: false).ToString());
        Assert.Equal("error", values["result"]);
        Assert.Equal("System.InvalidOperationException", values["error_type"]);
        Assert.Equal("outer line --> System.IO.IOException: inner", values["error_message"]);
        Assert.Equal("gpu", values["render_requested"]);
    }

    [Fact]
    public void Exit_without_a_frame_writes_error_and_non_zero_exit_code()
    {
        string path = Path.Combine(_dir, "no-frame.txt");
        var reporter = new StartupReporter(path, software: false);
        Assert.Equal(1, reporter.Complete(0));
        var values = StartupReport.Parse(File.ReadAllText(path));
        Assert.Equal("error", values["result"]);
        Assert.Equal("NoFirstFrame", values["error_type"]);
    }

    [Fact]
    public void Exception_after_ok_report_replaces_it()
    {
        string path = Path.Combine(_dir, "fail.txt");
        var reporter = new StartupReporter(path, software: true);
        reporter.Fail(new NotSupportedException("boom"));
        Assert.Equal(1, reporter.Complete(0));
        var values = StartupReport.Parse(File.ReadAllText(path));
        Assert.Equal("error", values["result"]);
        Assert.Equal("System.NotSupportedException", values["error_type"]);
    }

    [Fact]
    public void First_frame_of_headless_window_writes_ok_report() => Ui.Run(() =>
    {
        string path = Path.Combine(_dir, "headless.txt");
        var reporter = new StartupReporter(path, software: false);
        var window = new MainWindow { Width = 1366, Height = 768 };
        window.Show();
        try
        {
            reporter.Attach(window);
            for (int i = 0; i < 10 && reporter.Written is null; i++)
            {
                using (window.CaptureRenderedFrame()) { }
                Dispatcher.UIThread.RunJobs();
            }
            Assert.NotNull(reporter.Written);
            Assert.Equal(0, reporter.Complete(0));

            var values = StartupReport.Parse(File.ReadAllText(path));
            Assert.Equal("ok", values["result"]);
            // headless Skia draws on the CPU: no platform graphics context, no GRContext
            Assert.Equal("Software", values["render_mode"]);
            Assert.Equal("none", values["grcontext"]);
            Assert.Equal("no", values["canvas_gpu"]); // the canvas drew on the raster path
            Assert.Equal("1366x768", values["client_size"]);
            Assert.True(long.Parse(values["first_frame_since_main_ms"], System.Globalization.CultureInfo.InvariantCulture) >= 0);
            Assert.Contains(values["ui_language"], new[] { "en", "pl" });
        }
        finally
        {
            window.Close();
        }
    });
}
