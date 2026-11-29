using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using NetVips;
using PhotoWeaving.App.Diagnostics;
using PhotoWeaving.App.Localization;
using PhotoWeaving.App.ViewModels;
using PhotoWeaving.App.Views;
using PhotoWeaving.Core.Model;
using PhotoWeaving.Imaging.Export;

namespace PhotoWeaving.App.Tests;

/// <summary>
/// Preview problems reach the status bar as resource texts: a failed preview frame and sources whose colour conversion
/// failed, named by file, in English and Polish, styled as errors.
/// </summary>
public sealed class PreviewStatusTests
{
    [Fact]
    public void Failed_conversion_and_failed_frame_are_reported_with_file_names_in_both_languages() => UiAsync.Run(async () =>
    {
        var root = Directory.CreateTempSubdirectory("pw-preview-status-");
        var dialogs = new ScriptedDialogs();
        var vm = new ProjectViewModel(AppSettings.Defaults(Path.Combine(root.FullName, "app")), dialogs);
        var scene = new ProjectCanvasScene(vm, (_, _, _) => throw new InvalidDataException("profile unreadable"));
        var canvas = new CanvasViewModel();
        var log = new ErrorLog(Path.Combine(root.FullName, "settings"));
        var status = new PreviewStatusViewModel(canvas, scene, vm, log);
        try
        {
            Localizer.Instance.SetCulture(Localizer.English);
            Assert.Equal("", status.Text);
            Assert.False(status.HasProblem);

            dialogs.SourceFiles = [WriteImage(root, "tagged-adobe.png", IccProfiles.AdobeRgbCompatible), WriteImage(root, "plain.png", null)];
            await vm.Sources.ImportAsync();
            await UiAsync.Until(() => scene.FailedConversions.Count == 1, "conversion failed");
            Assert.Equal(vm.Project.Sources.Single(s => s.File.Path.EndsWith("tagged-adobe.png", StringComparison.Ordinal)).Id,
                scene.FailedConversions.Single());

            foreach (var culture in new[] { Localizer.English, Localizer.Polish })
            {
                Localizer.Instance.SetCulture(culture);
                var conversion = string.Format(culture, Localizer.Instance["Preview_Error_Conversion"], "tagged-adobe.png");
                Assert.Equal(conversion, status.Text);
                Assert.True(status.HasProblem);

                canvas.LastError = "InvalidOperationException: draw failed";
                Assert.Equal(Localizer.Instance["Preview_Error_Render"] + " " + conversion, status.Text);
                Assert.DoesNotContain("draw failed", status.Text, StringComparison.Ordinal);
                Assert.DoesNotContain("profile unreadable", status.Text, StringComparison.Ordinal);
                canvas.LastError = null;
                Assert.Equal(conversion, status.Text);
            }
            // exception type and message go to the log: the conversion once, each new frame error once
            var logged = File.ReadAllText(log.FilePath);
            Assert.Single(System.Text.RegularExpressions.Regex.Matches(logged, "preview colour conversion: tagged-adobe.png"));
            Assert.Single(System.Text.RegularExpressions.Regex.Matches(logged, "InvalidDataException: profile unreadable"));
            Assert.Equal(2, System.Text.RegularExpressions.Regex.Matches(logged, "InvalidOperationException: draw failed").Count);
            Assert.DoesNotContain("plain.png", logged, StringComparison.Ordinal);
            Assert.NotEqual(
                Localizer.Resources.GetString("Preview_Error_Render", Localizer.English),
                Localizer.Resources.GetString("Preview_Error_Render", Localizer.Polish));

            Assert.True(vm.ApplyEdit(ProjectEdits.RemoveSource(vm.Project, scene.FailedConversions.Single())));
            await UiAsync.Until(() => scene.FailedConversions.Count == 0, "failed source removed");
            Assert.Equal("", status.Text);
            Assert.False(status.HasProblem);
        }
        finally
        {
            Localizer.Instance.SetCulture(Localizer.English);
            status.Dispose();
            canvas.Dispose();
            scene.Dispose();
            await vm.DisposeAsync();
            try { root.Delete(recursive: true); } catch (IOException) { }
        }
    });

    [Fact]
    public void Main_window_shows_a_failed_frame_in_the_status_bar_in_the_error_colour() => ProjectWorld.Run(async w =>
    {
        var window = new MainWindow();
        window.AttachProject(w.Vm);
        LayoutTests.ShowOn(window, "1366x768");
        Dispatcher.UIThread.RunJobs();
        try
        {
            foreach (var culture in new[] { Localizer.English, Localizer.Polish })
            {
                Localizer.Instance.SetCulture(culture);
                Assert.False(window.PreviewErrorText.IsVisible);
                Assert.False(window.PreviewErrorSeparator.IsVisible);

                // no RunJobs here: the next frame of the canvas would report its own (empty) error
                window.PreviewCanvas.ViewModel.LastError = "draw failed";
                Assert.True(window.PreviewErrorText.IsEffectivelyVisible);
                Assert.True(window.PreviewErrorSeparator.IsVisible);
                Assert.Equal(Localizer.Instance["Preview_Error_Render"], window.PreviewErrorText.Text);
                Assert.Equal(window.PreviewErrorText.Text, ToolTip.GetTip(window.PreviewErrorText) as string);
                Assert.True(window.TryFindResource("Pw.Brush.TextError", window.ActualThemeVariant, out var error));
                Assert.Equal(((ISolidColorBrush)error!).Color, ((ISolidColorBrush)window.PreviewErrorText.Foreground!).Color);
                Assert.NotEqual(((ISolidColorBrush)window.ZoomValue.Foreground!).Color, ((ISolidColorBrush)window.PreviewErrorText.Foreground!).Color);

                window.PreviewCanvas.ViewModel.LastError = null;
                Dispatcher.UIThread.RunJobs();
            }
            Assert.False(window.PreviewErrorText.IsVisible);

            // A long list of failed files, set as the window sets it: shortened at the window edge, whole in the tooltip.
            Localizer.Instance.SetCulture(Localizer.Polish);
            string names = string.Join(Localizer.Instance["List_Separator"], Enumerable.Range(1, 12).Select(i => $"zdjecie-o-dlugiej-nazwie-{i}.tif"));
            string text = string.Format(Localizer.Polish, Localizer.Instance["Preview_Error_Conversion"], names);
            window.PreviewErrorText.Text = text;
            ToolTip.SetTip(window.PreviewErrorText, text);
            window.PreviewErrorText.IsVisible = window.PreviewErrorSeparator.IsVisible = true;
            Avalonia.Headless.HeadlessWindowExtensions.CaptureRenderedFrame(window)?.Dispose();
            var bar = LayoutInspector.FindProblems(window.StatusBarArea);
            Assert.True(bar.Count == 0, string.Join("\n", bar));
            Assert.True(window.PreviewErrorText.TextLayout.TextLines[0].HasCollapsed, "the long list is shortened");
            Assert.True(LayoutInspector.RectIn(window.PreviewErrorText, window)!.Value.Right <= window.ClientSize.Width + 0.75);
        }
        finally
        {
            Localizer.Instance.SetCulture(Localizer.English);
            window.Close();
            Dispatcher.UIThread.RunJobs();
        }
        await Task.CompletedTask;
    });

    private static string WriteImage(DirectoryInfo root, string name, byte[]? icc)
    {
        var path = Path.Combine(root.FullName, name);
        using var xy = NetVips.Image.Xyz(64, 48);
        using var r = xy[0] * 4.0;
        using var g = xy[1] * 5.0;
        using var b = (xy[0] + xy[1]) * 2.0;
        using var rgb = r.Bandjoin(g, b).Cast(Enums.BandFormat.Uchar).Copy(interpretation: Enums.Interpretation.Srgb);
        using var tagged = icc is null ? rgb.Copy() : rgb.Mutate(m => m.Set(GValue.BlobType, "icc-profile-data", icc));
        tagged.Pngsave(path, compression: 1);
        return path;
    }
}
