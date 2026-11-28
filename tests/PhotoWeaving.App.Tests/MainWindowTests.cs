using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using PhotoWeaving.App.Localization;
using PhotoWeaving.App.Views;

namespace PhotoWeaving.App.Tests;

public class MainWindowTests
{
    private static readonly string[] Regions =
        ["MenuArea", "ToolbarArea", "LeftPanelArea", "CanvasArea", "RightPanelArea", "StatusBarArea"];

    [Theory]
    [InlineData(1366, 768, "en")]
    [InlineData(1366, 768, "pl")]
    [InlineData(1920, 1080, "en")]
    [InlineData(1920, 1080, "pl")]
    public void Window_opens_headless_and_renders_a_frame(int width, int height, string language) => Ui.Run(() =>
    {
        Localizer.Instance.SetCulture(System.Globalization.CultureInfo.GetCultureInfo(language));
        var window = new MainWindow { Width = width, Height = height };
        window.Show();
        try
        {
            foreach (string name in Regions)
                Assert.NotNull(window.FindControl<Border>(name));

            using var frame = window.CaptureRenderedFrame();
            Assert.NotNull(frame);
            Assert.Equal(width, frame.PixelSize.Width);
            Assert.Equal(height, frame.PixelSize.Height);
            Assert.True(DistinctColors(frame) >= 2, "Captured frame is a single flat colour: nothing was drawn.");
            frame.Save(Path.Combine(Ui.SnapshotDir(), $"main-{width}x{height}-{language}.png"), PngBitmapEncoderOptions.Default);
        }
        finally
        {
            window.Close();
        }
    });

    [Fact]
    public void Startup_options_parse_software_and_exit_after()
    {
        Assert.Equal(new StartupOptions(false, null), StartupOptions.Parse([]));
        Assert.Equal(new StartupOptions(true, 500), StartupOptions.Parse([Program.SoftwareSwitch, Program.ExitAfterSwitch, "500"]));
        Assert.Equal(new StartupOptions(false, null), StartupOptions.Parse([Program.ExitAfterSwitch, "x"]));
    }

    private static int DistinctColors(WriteableBitmap frame)
    {
        using var fb = frame.Lock();
        var seen = new HashSet<uint>();
        int stride = fb.RowBytes;
        var row = new byte[stride];
        for (int y = 0; y < fb.Size.Height; y += 4)
        {
            System.Runtime.InteropServices.Marshal.Copy(fb.Address + y * stride, row, 0, stride);
            for (int x = 0; x < fb.Size.Width; x += 2)
            {
                seen.Add(BitConverter.ToUInt32(row, x * 4));
                if (seen.Count >= 16) return seen.Count;
            }
        }
        return seen.Count;
    }
}
