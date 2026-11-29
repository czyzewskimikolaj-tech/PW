using Avalonia.Threading;
using PhotoWeaving.App.Diagnostics;
using PhotoWeaving.App.Localization;
using PhotoWeaving.App.ViewModels;
using PhotoWeaving.Core.Files;
using PhotoWeaving.Core.Model;

namespace PhotoWeaving.App.Tests;

public class FatalErrorHandlerTests
{
    /// <summary>An exception thrown on the UI thread (here: New while a drag group is open) is logged, unsaved changes
    /// reach the recovery file, the message comes from the resources and the injected exit action runs once.</summary>
    [Theory]
    [InlineData("pl")]
    [InlineData("en")]
    public void UI_thread_exception_logs_writes_recovery_shows_the_message_and_exits(string language) => UiAsync.Run(async () =>
    {
        var root = Directory.CreateTempSubdirectory("pw-crash-");
        var dialogs = new ScriptedDialogs();
        var vm = new ProjectViewModel(AppSettings.Defaults(Path.Combine(root.FullName, "app")), dialogs);
        var log = new ErrorLog(Path.Combine(root.FullName, "app"));
        var exits = new List<int>();
        var handler = new FatalErrorHandler(log, vm.WriteRecoveryNow, dialogs.ShowMessageAsync, exits.Add);
        Localizer.Instance.SetCulture(language == "pl" ? Localizer.Polish : Localizer.English);
        try
        {
            handler.Install(Dispatcher.UIThread);
            vm.ApplyEdit(p => ProjectEdits.SetCanvas(p, Canvas.TryCreate(1000, 800).Canvas!));
            var group = vm.BeginEdit();
            vm.ApplyEdit(p => ProjectEdits.SetCanvas(p, Canvas.TryCreate(1200, 800).Canvas!));
            dialogs.SaveChanges = SaveChangesAnswer.Discard;
            vm.NewCommand.Execute(null); // replacing the project with the group open throws
            Dispatcher.UIThread.Post(() => throw new InvalidOperationException("second failure"));
            await UiAsync.Until(() => exits.Count > 0, "exit action");
            await Task.Delay(50);

            Assert.Equal([FatalErrorHandler.ExitCode], exits);
            Assert.True(handler.HasEnded);
            var text = File.ReadAllText(log.FilePath);
            Assert.Contains("UI thread", text);
            Assert.Contains(nameof(InvalidOperationException), text);
            var candidate = Assert.Single(Recovery.FindUntitled(vm.Settings.RecoveryDirectory));
            Assert.Equal(1200, Recovery.Load(candidate).Project.Canvas.WidthPx);
            var (title, message) = Assert.Single(dialogs.Messages);
            Assert.Equal(Localizer.Instance["Crash_Title"], title);
            Assert.Equal(FatalErrorHandler.Message(candidate.RecoveryPath, false, log.FilePath), message);
            Assert.Contains(Localizer.Instance["Crash_RecoverySaved"], message);
            Assert.Contains(log.FilePath, message);
            vm.EndEdit(group, cancel: true);
        }
        finally
        {
            handler.Dispose();
            Localizer.Instance.SetCulture(Localizer.English);
            await vm.DisposeAsync();
            try { root.Delete(recursive: true); } catch (IOException) { }
        }
    });

    [Fact]
    public void Message_texts_differ_between_Polish_and_English_and_name_the_recovery_outcome() => Ui.Run(() =>
    {
        try
        {
            Localizer.Instance.SetCulture(Localizer.Polish);
            var pl = FatalErrorHandler.Message(null, recoveryFailed: true, logPath: null);
            Assert.Contains(Localizer.Instance["Crash_RecoveryFailed"], pl);
            Localizer.Instance.SetCulture(Localizer.English);
            var en = FatalErrorHandler.Message(null, recoveryFailed: true, logPath: null);
            Assert.NotEqual(pl, en);
            Assert.Contains(Localizer.Instance["Crash_NoChanges"], FatalErrorHandler.Message(null, false, null));
        }
        finally
        {
            Localizer.Instance.SetCulture(Localizer.English);
        }
    });
}
