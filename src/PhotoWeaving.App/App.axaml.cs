using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using PhotoWeaving.App.Diagnostics;
using PhotoWeaving.App.Localization;
using PhotoWeaving.App.Themes;
using PhotoWeaving.App.ViewModels;
using PhotoWeaving.App.Views;
using PhotoWeaving.App.Views.Dialogs;

namespace PhotoWeaving.App;

public sealed class App : Application
{
    /// <summary>Command line of the current process; default when started by tests or the previewer.</summary>
    public static StartupOptions Startup { get; set; } = new(Software: false, ExitAfterMs: null);

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
        EditModeTheme.Apply(this, EditModeTheme.FromEnvironment());
    }

    public override void OnFrameworkInitializationCompleted()
    {
        var settingsStore = new SettingsStore(AppSettings.DefaultRoot);
        var settings = settingsStore.Load();
        Localizer.Instance.SetCulture(
            Localizer.FromSetting(settings.Language, System.Globalization.CultureInfo.CurrentUICulture));
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            // Maximised start: on 1366×768 the layout is designed for the full work area.
            var window = new MainWindow { WindowState = Avalonia.Controls.WindowState.Maximized };
            desktop.MainWindow = window;
            AttachProject(window, desktop, settingsStore, settings);
            if (Startup.ExitAfterMs is int ms)
                window.Opened += (_, _) => DispatcherTimer.RunOnce(window.Close, TimeSpan.FromMilliseconds(ms));
        }
        base.OnFrameworkInitializationCompleted();
    }

    /// <summary>Autosave check period; <see cref="Core.Files.Autosave"/> writes only every 60 s.</summary>
    private static readonly TimeSpan AutosaveCheckPeriod = TimeSpan.FromSeconds(5);

    private static void AttachProject(MainWindow window, IClassicDesktopStyleApplicationLifetime desktop,
        SettingsStore settingsStore, AppSettings settings)
    {
        var dialogs = new AvaloniaProjectDialogs(window);
        var project = new ProjectViewModel(settings, dialogs, settingsStore: settingsStore);
        // Installed for the life of the process: an uncaught error is logged, unsaved changes go to the recovery file,
        // the user gets a message and the process ends (the recovery file is offered at the next start).
        var errorLog = new ErrorLog(AppSettings.DefaultRoot);
        ErrorTexts.Log = errorLog;
        new FatalErrorHandler(errorLog, project.WriteRecoveryNow, dialogs.ShowMessageAsync,
            Environment.Exit).Install(Dispatcher.UIThread);
        window.AttachProject(project, errorLog);
        project.StartAutosaveTimer(AutosaveCheckPeriod);
        if (Startup.ExitAfterMs is null)
            window.Opened += async (_, _) => await project.OfferStartupRecoveryAsync();
        desktop.Exit += (_, _) => Task.Run(() => project.DisposeAsync().AsTask()).Wait(TimeSpan.FromSeconds(10));
    }
}
