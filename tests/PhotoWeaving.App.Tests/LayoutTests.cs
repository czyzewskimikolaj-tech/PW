using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using PhotoWeaving.App.Localization;
using PhotoWeaving.App.Views;
using Xunit.Abstractions;

namespace PhotoWeaving.App.Tests;

/// <summary>
/// Window layout on the target screens, PL and EN. Every variant is the client
/// area of a maximised window on Windows 10: screen minus the taskbar (40 DIP) minus the caption (23 DIP).
/// </summary>
public class LayoutTests(ITestOutputHelper output)
{
    /// <summary>Taskbar of Windows 10 at default settings: 40 px at 100 %, scaled with the display (40 DIP).</summary>
    private const double TaskbarDip = 40;

    /// <summary>Caption of a maximised Windows 10 window: SM_CYCAPTION 23 px at 96 DPI (23 DIP).</summary>
    private const double CaptionDip = 23;

    /// <summary>Canvas share of the window with both panels open in 1366×768.</summary>
    private const double MinCanvasShare = 0.55;

    public static TheoryData<string, string> Variants()
    {
        var data = new TheoryData<string, string>();
        foreach (string variant in Screens.Keys)
            foreach (string language in new[] { "pl", "en" })
                data.Add(variant, language);
        return data;
    }

    internal sealed record Screen(int PixelWidth, int PixelHeight, double Scaling, bool Maximised = true)
    {
        public Size Client => Maximised
            ? new Size(PixelWidth / Scaling, PixelHeight / Scaling - TaskbarDip - CaptionDip)
            : new Size(PixelWidth, PixelHeight);
    }

    internal static readonly Dictionary<string, Screen> Screens = new()
    {
        ["1366x768"] = new(1366, 768, 1.0),
        ["1920x1080"] = new(1920, 1080, 1.0),
        ["1920x1080-125"] = new(1920, 1080, 1.25),
        ["1920x1080-150"] = new(1920, 1080, 1.5),
        // Smallest window the app allows (MainWindow.MinimumClientSize), not maximised.
        ["min"] = new((int)MainWindow.MinimumClientSize.Width, (int)MainWindow.MinimumClientSize.Height, 1.0, Maximised: false),
    };

    [Theory]
    [MemberData(nameof(Variants))]
    public void Nothing_leaves_the_window_or_is_cut(string variant, string language) => Ui.Run(() =>
    {
        var screen = Screens[variant];
        using var session = Open(screen, language);
        var window = session.Window;

        using (var frame = window.CaptureRenderedFrame())
        {
            Assert.NotNull(frame);
            Assert.Equal(screen.PixelWidth, frame.PixelSize.Width, 1.0);
            frame.Save(Path.Combine(Ui.SnapshotDir(), $"layout-{variant}-{language}.png"), PngBitmapEncoderOptions.Default);
        }

        var problems = LayoutInspector.FindProblems(window, out int texts);
        Assert.True(texts >= 10, $"Only {texts} texts inspected in the window");
        foreach (var menu in window.MainMenu.Items.OfType<MenuItem>())
            problems.AddRange(InspectSubmenu(window, menu));
        window.ViewMenu.IsSubMenuOpen = true;
        Settle(window);
        problems.AddRange(InspectSubmenu(window, window.LanguageMenu));
        window.ViewMenu.IsSubMenuOpen = false;
        Settle(window);
        Assert.True(problems.Count == 0, $"{variant} {language}:\n" + string.Join("\n", problems));

        double share = CanvasShare(window);
        output.WriteLine($"{variant} {language}: client {screen.Client.Width:0.##}×{screen.Client.Height:0.##} DIP, canvas {share:P1}");
        if (variant == "1366x768")
            Assert.True(share >= MinCanvasShare, $"Canvas share {share:P1} < {MinCanvasShare:P0}");
    });

    [Theory]
    [InlineData("1366x768", false)]
    [InlineData("1920x1080", true)]
    [InlineData("1920x1080-125", false)]
    [InlineData("1920x1080-150", false)]
    public void Panels_use_wide_sizes_from_1680_dip(string variant, bool wide) => Ui.Run(() =>
    {
        using var session = Open(Screens[variant], "en");
        var window = session.Window;
        Assert.Equal(wide, window.LeftPanelArea.Classes.Contains("wide"));
        Assert.Equal(wide ? 260 : 208, window.LeftPanelArea.Bounds.Width, 0.01);
        Assert.Equal(wide ? 300 : 248, window.RightPanelArea.Bounds.Width, 0.01);
    });

    [Fact]
    public void Tab_hides_and_restores_both_panels() => Ui.Run(() =>
    {
        using var session = Open(Screens["1366x768"], "en");
        var window = session.Window;
        double openWidth = window.CanvasArea.Bounds.Width;

        PressTab(window);
        Assert.False(window.LeftPanelArea.IsVisible);
        Assert.False(window.RightPanelArea.IsVisible);
        Assert.False(window.LeftPanelToggle.IsChecked);
        Assert.False(window.ViewRightPanelItem.IsChecked);
        Assert.Equal(window.ClientSize.Width, window.CanvasArea.Bounds.Width, 0.01);

        PressTab(window);
        Assert.True(window.LeftPanelArea.IsVisible);
        Assert.True(window.RightPanelArea.IsVisible);
        Assert.True(window.RightPanelToggle.IsChecked);
        Assert.Equal(openWidth, window.CanvasArea.Bounds.Width, 0.01);

        // One panel closed by hand: Tab hides the other, the next Tab shows both.
        window.LeftPanelCollapseButton.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Assert.False(window.LeftPanelArea.IsVisible);
        PressTab(window);
        Assert.False(window.RightPanelArea.IsVisible);
        PressTab(window);
        Assert.True(window.LeftPanelArea.IsVisible && window.RightPanelArea.IsVisible);
    });

    [Fact]
    public void Tab_in_a_text_field_moves_focus_instead_of_hiding_panels() => Ui.Run(() =>
    {
        using var session = Open(Screens["1366x768"], "en");
        var window = session.Window;
        var field = new TextBox();
        window.LeftPanelSlot.Content = field;
        Settle(window);
        Assert.True(field.Focus());

        PressTab(window);
        Assert.True(window.LeftPanelArea.IsVisible);
        Assert.True(window.RightPanelArea.IsVisible);
    });

    [Fact]
    public void Commands_without_action_in_E4_are_disabled_with_a_tooltip() => Ui.Run(() =>
    {
        using var session = Open(Screens["1366x768"], "en");
        var window = session.Window;
        Control[] pending = [window.CurveToolButton, window.BrushToolButton, window.ExportButton, window.FileExportItem];
        foreach (var control in pending)
        {
            Assert.True(control.IsVisible, control.Name);
            Assert.False(control.IsEnabled, control.Name);
            Assert.True(ToolTip.GetShowOnDisabled(control), control.Name);
            Assert.False(string.IsNullOrWhiteSpace(ToolTip.GetTip(control) as string), control.Name);
        }
        Assert.True(window.SelectToolButton.IsEnabled);
        Assert.True(window.SelectToolButton.IsChecked);
    });

    [Fact]
    public void Window_minimum_is_not_larger_than_the_smallest_tested_screen()
    {
        var smallest = Screens.Values.Where(s => s.Maximised).Select(s => s.Client).ToList();
        Assert.True(smallest.All(s => s.Width >= MainWindow.MinimumClientSize.Width && s.Height >= MainWindow.MinimumClientSize.Height));
    }

    /// <summary>Sizes <paramref name="window"/> as the client area of screen <paramref name="variant"/>, shows it and sets its scaling.</summary>
    internal static void ShowOn(Window window, string variant)
    {
        var screen = Screens[variant];
        window.Width = screen.Client.Width;
        window.Height = screen.Client.Height;
        window.Show();
        window.SetRenderScaling(screen.Scaling);
    }

    private static List<string> InspectSubmenu(MainWindow window, MenuItem menu)
    {
        var problems = new List<string>();
        var items = menu.Items.OfType<MenuItem>().ToList();
        if (items.Count == 0) return problems;
        menu.IsSubMenuOpen = true;
        Settle(window);
        if (items[0].GetVisualAncestors().LastOrDefault() is not Visual popupRoot || ReferenceEquals(popupRoot, window))
        {
            problems.Add($"{menu.Name}: submenu did not open");
        }
        else
        {
            problems.AddRange(LayoutInspector.FindProblems(popupRoot, out int texts).Select(p => $"{menu.Name}: {p}"));
            if (texts < items.Count)
                problems.Add($"{menu.Name}: only {texts} texts inspected for {items.Count} items");
            var topLeft = popupRoot.PointToScreen(default);
            var origin = window.PointToScreen(default);
            double scale = window.RenderScaling;
            var popup = new Rect((topLeft.X - origin.X) / scale, (topLeft.Y - origin.Y) / scale,
                popupRoot.Bounds.Width, popupRoot.Bounds.Height);
            if (popup.Right > window.ClientSize.Width + 1 || popup.Bottom > window.ClientSize.Height + 1)
                problems.Add($"{menu.Name}: submenu {popup} leaves the window");
        }
        menu.IsSubMenuOpen = false;
        Settle(window);
        return problems;
    }

    private static double CanvasShare(MainWindow window)
    {
        var canvas = window.CanvasArea.Bounds;
        return canvas.Width * canvas.Height / (window.ClientSize.Width * window.ClientSize.Height);
    }

    private static void PressTab(MainWindow window)
    {
        window.KeyPress(Key.Tab, RawInputModifiersNone, PhysicalKey.Tab, null);
        window.KeyRelease(Key.Tab, RawInputModifiersNone, PhysicalKey.Tab, null);
        Settle(window);
    }

    private const Avalonia.Input.RawInputModifiers RawInputModifiersNone = Avalonia.Input.RawInputModifiers.None;

    private static void Settle(Window window)
    {
        Dispatcher.UIThread.RunJobs();
        window.CaptureRenderedFrame()?.Dispose();
    }

    private static WindowSession Open(Screen screen, string language)
    {
        Localizer.Instance.SetCulture(CultureInfo.GetCultureInfo(language));
        var window = new MainWindow { Width = screen.Client.Width, Height = screen.Client.Height };
        window.Show();
        window.SetRenderScaling(screen.Scaling);
        Settle(window);
        Assert.Equal(screen.Client.Width, window.ClientSize.Width, 0.01);
        Assert.Equal(screen.Client.Height, window.ClientSize.Height, 0.01);
        return new WindowSession(window);
    }

    private sealed class WindowSession(MainWindow window) : IDisposable
    {
        public MainWindow Window { get; } = window;

        public void Dispose()
        {
            Window.Close();
            Localizer.Instance.SetCulture(Localizer.English);
        }
    }
}
