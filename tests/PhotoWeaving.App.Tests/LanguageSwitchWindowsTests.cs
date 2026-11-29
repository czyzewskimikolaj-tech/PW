using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using PhotoWeaving.App.Localization;
using PhotoWeaving.App.ViewModels;
using PhotoWeaving.App.Views;
using PhotoWeaving.App.Views.Export;
using PhotoWeaving.Imaging.Export;

namespace PhotoWeaving.App.Tests;

/// <summary>Language switch from the menu while the export and cache settings windows are open over the main window.</summary>
public sealed class LanguageSwitchWindowsTests
{
    [Fact]
    public void Switching_language_updates_open_export_and_cache_windows() => ProjectWorld.Run(async w =>
    {
        await w.ImportAsync(w.WriteImage("img/a.png", 320, 200, 200, 60, 40));
        await w.UntilReady(1);
        w.Vm.Export.Folder = Directory.CreateDirectory(w.PathIn("out")).FullName;
        w.Vm.Export.Targets[0].Format = ExportFormat.WebPLossless;
        Localizer.Instance.SetCulture(Localizer.English);
        var window = new MainWindow();
        var closed = false;
        window.Closed += (_, _) => closed = true;
        window.AttachProject(w.Vm);
        LayoutTests.ShowOn(window, "1366x768");
        Settle(window);
        try
        {
            var export = window.ShowExportAsync();
            var cache = window.ShowCacheSettingsAsync();
            Settle(window);
            var exportDialog = Assert.IsType<ExportWindow>(window.ExportDialog);
            var cacheDialog = Assert.IsType<CacheSettingsWindow>(window.CacheSettingsDialog);
            Settle(exportDialog);
            Settle(cacheDialog);
            Assert.Contains(Text("Export_Format_WebPLossless", Localizer.English), Texts(exportDialog));
            Assert.Equal(Text("Export_Tip", Localizer.English), ToolTip.GetTip(window.ExportButton));

            window.LanguagePolishItem.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Settle(window);
            Settle(exportDialog);
            Settle(cacheDialog);

            Assert.Equal(Localizer.Polish, Localizer.Instance.Culture);
            var exportTexts = Texts(exportDialog);
            Assert.Contains(Text("Export_Format_WebPLossless", Localizer.Polish), exportTexts);
            Assert.DoesNotContain(Text("Export_Format_WebPLossless", Localizer.English), exportTexts);
            Assert.Equal(Text("Export_Tip", Localizer.Polish), ToolTip.GetTip(window.ExportButton));
            Assert.Equal(Text("Export_Tip", Localizer.Polish), ToolTip.GetTip(window.FileExportItem));
            Assert.Equal(Text("CacheSettings_Title", Localizer.Polish), cacheDialog.Title);
            Assert.Contains(Text("CacheSettings_Unit_GB", Localizer.Polish), Texts(cacheDialog));

            cacheDialog.Close();
            exportDialog.Close();
            await UiAsync.Until(() => export.IsCompleted && cache.IsCompleted, "dialogs closed");
        }
        finally
        {
            w.Dialogs.SaveChanges = SaveChangesAnswer.Discard;
            window.Close();
            await UiAsync.Until(() => closed, "window closed");
            Localizer.Instance.SetCulture(Localizer.English);
        }
    });

    private static string Text(string key, System.Globalization.CultureInfo culture) =>
        Localizer.Resources.GetString(key, culture)!;

    internal static List<string> Texts(Control root) =>
        root.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text ?? "").ToList();

    internal static void Settle(Window window)
    {
        Dispatcher.UIThread.RunJobs();
        window.CaptureRenderedFrame()?.Dispose();
        Dispatcher.UIThread.RunJobs();
    }
}
