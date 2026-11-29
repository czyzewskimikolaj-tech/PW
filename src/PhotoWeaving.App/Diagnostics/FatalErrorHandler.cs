using Avalonia.Threading;
using PhotoWeaving.App.Localization;

namespace PhotoWeaving.App.Diagnostics;

/// <summary>
/// Last line of defence for exceptions nobody caught. On the UI thread (<see cref="Dispatcher.UnhandledException"/>): the
/// error goes to the <see cref="ErrorLog"/>, unsaved changes to the recovery file, a message from the resources tells the
/// user what happened, then the application ends through the injected exit action with <see cref="ExitCode"/>. On another
/// thread (<see cref="AppDomain.UnhandledException"/>) the runtime ends the process anyway: log and recovery file only.
/// <see cref="TaskScheduler.UnobservedTaskException"/>: log only, the application keeps running.
/// Errors raised while one is being handled (the same failure repeating every frame, a failing dialog) are logged once and
/// never start a second round, so the handler cannot loop; every step is guarded and the exit always runs.
/// </summary>
public sealed class FatalErrorHandler : IDisposable
{
    /// <summary>Process exit code after an unexpected error.</summary>
    public const int ExitCode = 3;

    private readonly ErrorLog _log;
    private readonly Func<(string? Path, Exception? Error)> _writeRecovery;
    private readonly Func<string, string, Task> _showMessage;
    private readonly Action<int> _exit;
    private Dispatcher? _dispatcher;
    private int _handling;
    private int _repeats;
    private bool _logged;

    /// <param name="writeRecovery">Writes unsaved changes now; path of the recovery file (null: nothing unsaved) or the
    /// write error (<see cref="ViewModels.ProjectViewModel.WriteRecoveryNow"/>).</param>
    /// <param name="showMessage">Shows a modal message (title, text) on the UI thread.</param>
    /// <param name="exit">Ends the process with the given exit code.</param>
    public FatalErrorHandler(ErrorLog log, Func<(string? Path, Exception? Error)> writeRecovery,
        Func<string, string, Task> showMessage, Action<int> exit)
    {
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _writeRecovery = writeRecovery ?? throw new ArgumentNullException(nameof(writeRecovery));
        _showMessage = showMessage ?? throw new ArgumentNullException(nameof(showMessage));
        _exit = exit ?? throw new ArgumentNullException(nameof(exit));
    }

    /// <summary>The handler finished with an error and called the exit action.</summary>
    public bool HasEnded { get; private set; }

    public void Install(Dispatcher dispatcher)
    {
        ArgumentNullException.ThrowIfNull(dispatcher);
        if (_dispatcher is not null) throw new InvalidOperationException("Already installed.");
        _dispatcher = dispatcher;
        dispatcher.UnhandledException += OnDispatcherException;
        AppDomain.CurrentDomain.UnhandledException += OnDomainException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;
    }

    public void Dispose()
    {
        if (_dispatcher is null) return;
        _dispatcher.UnhandledException -= OnDispatcherException;
        AppDomain.CurrentDomain.UnhandledException -= OnDomainException;
        TaskScheduler.UnobservedTaskException -= OnUnobservedTaskException;
        _dispatcher = null;
    }

    private void OnDispatcherException(object? sender, DispatcherUnhandledExceptionEventArgs e)
    {
        e.Handled = true;
        _ = HandleOnUiThreadAsync(e.Exception);
    }

    private void OnDomainException(object? sender, UnhandledExceptionEventArgs e)
    {
        var error = e.ExceptionObject as Exception ?? new InvalidOperationException($"Non-exception object thrown: {e.ExceptionObject}");
        if (!Begin(error, "background thread")) return;
        TryWriteRecovery();
    }

    private void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        _log.TryWrite("unobserved task", e.Exception);
        e.SetObserved();
    }

    /// <summary>Log, recovery file, message, exit; a second error during this only reaches the log.</summary>
    internal async Task HandleOnUiThreadAsync(Exception error)
    {
        if (!Begin(error, "UI thread")) return;
        try
        {
            var (recoveryPath, recoveryError) = TryWriteRecovery();
            await _showMessage(Localizer.Instance["Crash_Title"],
                Message(recoveryPath, recoveryError is not null, _logged ? _log.FilePath : null));
        }
        catch (Exception e)
        {
            _log.TryWrite("error message", e);
        }
        finally
        {
            HasEnded = true;
            _exit(ExitCode);
        }
    }

    /// <summary>Text of the message: what happened, what became of unsaved changes, where the details are.</summary>
    public static string Message(string? recoveryPath, bool recoveryFailed, string? logPath)
    {
        var l = Localizer.Instance;
        var parts = new List<string> { l["Crash_Message"] };
        parts.Add(recoveryFailed ? l["Crash_RecoveryFailed"] : recoveryPath is null ? l["Crash_NoChanges"] : l["Crash_RecoverySaved"]);
        if (logPath is not null) parts.Add(string.Format(System.Globalization.CultureInfo.CurrentCulture, l["Crash_Log"], logPath));
        return string.Join(Environment.NewLine + Environment.NewLine, parts);
    }

    /// <summary>First error: logged, true. Any later one: logged once more at most, false.</summary>
    private bool Begin(Exception error, string kind)
    {
        if (Interlocked.Exchange(ref _handling, 1) == 0)
        {
            _logged = _log.TryWrite(kind, error);
            return true;
        }
        if (Interlocked.Increment(ref _repeats) == 1) _log.TryWrite(kind + ", while handling an earlier error (later ones not logged)", error);
        return false;
    }

    private (string? Path, Exception? Error) TryWriteRecovery()
    {
        try
        {
            var result = _writeRecovery();
            if (result.Error is { } error) _log.TryWrite("recovery file", error);
            return result;
        }
        catch (Exception e)
        {
            _log.TryWrite("recovery file", e);
            return (null, e);
        }
    }
}
