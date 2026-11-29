using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using PhotoWeaving.App.CanvasView;
using PhotoWeaving.App.Views;
using PhotoWeaving.Core.Model;

namespace PhotoWeaving.App.Tests;

/// <summary>The canvas control on the headless raster platform.</summary>
public class CanvasTests
{
    private const uint Surround = 0xFF181818; // Pw.Color.Canvas (grey: same in RGBA and BGRA)

    // Raster frames cost in proportion to the drawn screen pixels: a small scene in a window just larger than the
    // scene plus the fit margins keeps every redraw short.
    private const int SceneWidth = 320;
    private const int SceneHeight = 200;
    private const int WindowWidth = SceneWidth + 40;
    private const int WindowHeight = SceneHeight + 20;

    private static (Window Window, PreviewCanvas Canvas) Open(CanvasScene scene, int width = WindowWidth, int height = WindowHeight)
    {
        var canvas = new PreviewCanvas { Scene = scene };
        var window = new Window { Width = width, Height = height, Content = canvas };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        return (window, canvas);
    }

    private static WriteableBitmap Frame(Window window)
    {
        var frame = window.CaptureRenderedFrame() ?? throw new InvalidOperationException("No frame.");
        Dispatcher.UIThread.RunJobs();
        return frame;
    }

    private static uint Pixel(WriteableBitmap frame, int x, int y)
    {
        using var fb = frame.Lock();
        return (uint)System.Runtime.InteropServices.Marshal.ReadInt32(fb.Address + y * fb.RowBytes + x * 4);
    }

    private static CanvasScene Demo(int sets = 2)
    {
        var (project, sources) = DemoScene.Create(SceneWidth, SceneHeight, sets);
        return new CanvasScene(project, sources);
    }

    [Fact]
    public void Raster_canvas_renders_the_scene() => Ui.Run(() =>
    {
        var (window, canvas) = Open(Demo());
        try
        {
            using var frame = Frame(window);
            Assert.Null(canvas.ViewModel.LastError);
            Assert.False(canvas.ViewModel.IsGpu);
            Assert.Equal(Surround, Pixel(frame, 2, 2));
            var centre = Pixel(frame, WindowWidth / 2, WindowHeight / 2);
            Assert.NotEqual(Surround, centre);
            Assert.Equal((SceneWidth, SceneHeight), (canvas.ViewModel.CanvasWidthPx, canvas.ViewModel.CanvasHeightPx));
            Assert.True(canvas.ViewModel.Zoom > 0.9 && canvas.ViewModel.Zoom < 1, $"fit zoom {canvas.ViewModel.Zoom}");
        }
        finally
        {
            window.Close();
        }
    });

    [Fact]
    public void Wheel_zooms_about_the_cursor() => Ui.Run(() =>
    {
        var (window, canvas) = Open(Demo());
        try
        {
            var cursor = new Point(100, 75);
            var before = canvas.View!.Value;
            var anchor = canvas.ScreenToCanvas(cursor);
            window.MouseMove(cursor, RawInputModifiers.None);
            window.MouseWheel(cursor, new Vector(0, 1), RawInputModifiers.None);
            var after = canvas.View!.Value;
            Assert.Equal(before.Zoom * PreviewCanvas.WheelZoomStep, after.Zoom, 9);
            var moved = canvas.ScreenToCanvas(cursor);
            Assert.Equal(anchor.X, moved.X, 6);
            Assert.Equal(anchor.Y, moved.Y, 6);
            Assert.Equal(after.Zoom, canvas.ViewModel.Zoom, 9);

            window.MouseWheel(cursor, new Vector(0, -1), RawInputModifiers.None);
            Assert.Equal(before.Zoom, canvas.View!.Value.Zoom, 9);
        }
        finally
        {
            window.Close();
        }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Middle_drag_or_space_drag_pans_the_view_at_motion_scale(bool space) => Ui.Run(() =>
    {
        var (window, canvas) = Open(Demo());
        try
        {
            var before = canvas.View!.Value;
            var start = new Point(150, 110);
            var button = space ? MouseButton.Left : MouseButton.Middle;
            window.MouseMove(start, RawInputModifiers.None);
            if (space) window.KeyPress(Key.Space, RawInputModifiers.None, PhysicalKey.Space, " ");
            window.MouseDown(start, button, RawInputModifiers.None);
            Assert.True(canvas.IsInteracting);
            Assert.InRange(canvas.RenderScale, MotionScalePolicy.MinScale, MotionScalePolicy.MotionScale); // slow raster frames lower it
            window.MouseMove(start + new Vector(40, -25), space ? RawInputModifiers.LeftMouseButton : RawInputModifiers.MiddleMouseButton);
            using (Frame(window))
                Assert.InRange(canvas.ViewModel.RenderScale, MotionScalePolicy.MinScale, MotionScalePolicy.MotionScale);
            window.MouseUp(start + new Vector(40, -25), button, RawInputModifiers.None);
            if (space) window.KeyRelease(Key.Space, RawInputModifiers.None, PhysicalKey.Space, " ");

            var after = canvas.View!.Value;
            var s = canvas.Scaling;
            Assert.Equal(before.PanX + 40 * s, after.PanX, 6);
            Assert.Equal(before.PanY - 25 * s, after.PanY, 6);
            Assert.Equal(before.Zoom, after.Zoom, 12);
            Assert.False(canvas.IsInteracting);
            Assert.Equal(1.0, canvas.RenderScale);
            using (Frame(window))
                Assert.Equal(1.0, canvas.ViewModel.RenderScale);
        }
        finally
        {
            window.Close();
        }
    });

    [Theory]
    [InlineData(2, MotionScalePolicy.MotionScale)]
    [InlineData(4, MotionScalePolicy.MotionScaleFourSets)]
    public void Begin_interaction_lowers_the_scale_and_end_restores_full(int sets, double expected) => Ui.Run(() =>
    {
        var (window, canvas) = Open(Demo(sets));
        try
        {
            Assert.Equal(1.0, canvas.RenderScale);
            canvas.BeginInteraction();
            Assert.Equal(expected, canvas.RenderScale, 9);
            canvas.BeginInteraction();
            using (Frame(window))
                Assert.InRange(canvas.ViewModel.RenderScale, MotionScalePolicy.MinScale, expected); // raster frames > 11 ms lower it
            canvas.EndInteraction();
            Assert.True(canvas.RenderScale <= expected);
            canvas.EndInteraction();
            Assert.Equal(1.0, canvas.RenderScale);
            using (Frame(window))
                Assert.Equal(1.0, canvas.ViewModel.RenderScale);
        }
        finally
        {
            window.Close();
        }
    });

    [Fact]
    public void Fit_and_actual_size_commands_set_the_view() => Ui.Run(() =>
    {
        var (window, canvas) = Open(Demo());
        try
        {
            var fit = canvas.View!.Value.Zoom;
            canvas.ViewModel.ActualSize();
            Assert.Equal(1.0, canvas.View!.Value.Zoom, 12);
            Assert.Equal("100%", canvas.ViewModel.ZoomText);
            canvas.ViewModel.FitView();
            Assert.Equal(fit, canvas.View!.Value.Zoom, 12);
            var view = canvas.View!.Value;
            var (w, h) = (view.ViewportWidth, view.ViewportHeight);
            Assert.Equal(w / 2.0, view.PanX + SceneWidth * view.Zoom / 2, 6);
            Assert.Equal(h / 2.0, view.PanY + SceneHeight * view.Zoom / 2, 6);
        }
        finally
        {
            window.Close();
        }
    });

    [Fact]
    public void Project_change_refreshes_the_image_and_transparency_shows_the_checkerboard() => Ui.Run(() =>
    {
        var scene = Demo();
        var (window, canvas) = Open(scene);
        try
        {
            // the shadow may darken gap pixels: match by hue, not by exact value
            static bool Red(uint px)
            {
                uint r = px & 0xFF, g = (px >> 8) & 0xFF, b = (px >> 16) & 0xFF; // RGBA in memory
                return r > 2 * g + 40 && r > 2 * b + 40;
            }
            static bool Checker(uint px)
            {
                uint r = (px >> 16) & 0xFF, g = (px >> 8) & 0xFF, b = px & 0xFF;
                return r == g && g == b && r is >= 0x1C and <= 0x3A;
            }
            int red0;
            using (var frame = Frame(window))
            {
                red0 = Count(frame, Red);
                Assert.Equal(0, Count(frame, Checker));
            }
            scene.Set(ProjectEdits.SetBackground(scene.Project!, new Background(false, new ColorRgb8(0xC8, 0x1E, 0x1E))));
            using (var frame = Frame(window))
            {
                var red1 = Count(frame, Red);
                Assert.True(red1 > red0 + 1000, $"the new background colour does not show in the gaps ({red0} -> {red1} px)");
            }
            scene.Set(ProjectEdits.SetBackground(scene.Project!, new Background(true, new ColorRgb8(0, 0, 0))));
            using (var frame = Frame(window))
            {
                Assert.True(Count(frame, Checker) > 100, "no checkerboard under a transparent background");
            }
        }
        finally
        {
            window.Close();
        }
    });

    [Fact]
    public void Main_window_shows_the_canvas_at_1366x768() => Ui.Run(() =>
    {
        var window = new MainWindow { Width = 1366, Height = 768 };
        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            var canvas = window.FindControl<PreviewCanvas>("PreviewCanvas");
            Assert.NotNull(canvas);
            canvas.Scene = DemoScene.Shared;
            Dispatcher.UIThread.RunJobs();
            using var frame = Frame(window);
            Assert.Null(canvas.ViewModel.LastError);
            var centre = canvas.TranslatePoint(new Point(canvas.Bounds.Width / 2, canvas.Bounds.Height / 2), window)!.Value;
            Assert.NotEqual(Surround, Pixel(frame, (int)centre.X, (int)centre.Y));
            frame.Save(Path.Combine(Ui.SnapshotDir(), "canvas-1366x768.png"), Avalonia.Media.Imaging.PngBitmapEncoderOptions.Default);
        }
        finally
        {
            window.Close();
        }
    });

    [Fact]
    public void Status_texts_come_from_the_resources() => Ui.Run(() =>
    {
        using var vm = new ViewModels.CanvasViewModel();
        try
        {
            Localization.Localizer.Instance.SetCulture(Localization.Localizer.Polish);
            vm.PendingCells = 3;
            Assert.True(vm.IsComputing);
            Assert.Equal(string.Format(Localization.Localizer.Instance["Canvas_PendingFormat"], 3), vm.PendingText);
            var polish = vm.PendingText;
            Localization.Localizer.Instance.SetCulture(Localization.Localizer.English);
            Assert.NotEqual(polish, vm.PendingText);
            Assert.Contains("3", vm.PendingText);
            vm.PendingCells = 0;
            Assert.Equal("", vm.PendingText);
            vm.CanvasWidthPx = 1200;
            vm.CanvasHeightPx = 800;
            Assert.Contains("1200", vm.CanvasSizeText);
        }
        finally
        {
            Localization.Localizer.Instance.SetCulture(Localization.Localizer.English);
        }
    });

    /// <summary>A frame with failed reference pieces carries the renderer's error to the canvas view model.</summary>
    [Fact]
    public void Failed_reference_pieces_report_the_error()
    {
        static Render.Preview.PreviewFrame Frame(int pending, int failed) => new(new Core.Geometry.PixelFrame(10, 10), 1, 0, 0, 10, 10,
            new Core.Geometry.TileRect(0, 0, 10, 10), SkiaSharp.SKRect.Create(10, 10), 1, pending, pending + failed, [], 0, failed);
        var error = new IOException("source unreadable");
        Assert.Equal("IOException: source unreadable", CanvasRenderHost.ReferenceError(Frame(0, 1), error));
        Assert.Null(CanvasRenderHost.ReferenceError(Frame(1, 0), error));
        Assert.Null(CanvasRenderHost.ReferenceError(Frame(0, 1), null));
    }

    private static int Count(WriteableBitmap frame, Func<uint, bool> match)
    {
        using var fb = frame.Lock();
        var count = 0;
        var row = new int[fb.Size.Width];
        for (var y = 0; y < fb.Size.Height; y++)
        {
            System.Runtime.InteropServices.Marshal.Copy(fb.Address + y * fb.RowBytes, row, 0, row.Length);
            foreach (var px in row)
                if (match((uint)px)) count++;
        }
        return count;
    }
}
