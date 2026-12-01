using System.Globalization;
using PhotoWeaving.App.Localization;
using PhotoWeaving.Core.Files;
using PhotoWeaving.Core.History;
using PhotoWeaving.Core.Model;
using PhotoWeaving.Imaging.Cache;

namespace PhotoWeaving.App.ViewModels;

/// <summary>Raised after the current project changed.</summary>
/// <param name="Replaced">True after New, Open or recovery (a different document); false after an edit, undo or redo.</param>
public sealed class ProjectChangedEventArgs(Project project, bool replaced) : EventArgs
{
    public Project Project { get; } = project;
    public bool Replaced { get; } = replaced;
}

/// <summary>
/// The open document: <c>.pweave</c> lifecycle (new, open, save, save as), autosave to a recovery file and
/// recovery after a crash, unlimited undo/redo over <see cref="ProjectHistory"/>, window title with an unsaved-changes
/// marker and the question before discarding changes. Every model change goes through <see cref="ApplyEdit(Project)"/>
/// (or a <see cref="BeginEdit"/> group for a drag), so it is undoable and reaches <see cref="ProjectChanged"/>.
/// Create and use on the UI thread. Owns the <see cref="CacheStore"/> opened from <see cref="AppSettings"/>.
/// </summary>
public sealed class ProjectViewModel : ObservableObject, IAsyncDisposable
{
    // Canvas of a new project; importing sources keeps it.
    public const int DefaultCanvasWidthPx = 3000;
    public const int DefaultCanvasHeightPx = 2000;

    private readonly IProjectDialogs _dialogs;
    private readonly SettingsStore? _settingsStore;
    private readonly TimeProvider _clock;
    private readonly ProjectHistory _history;
    private readonly Autosave _autosave;
    private readonly CacheStore _store;
    private AppSettings _settings;
    private ITimer? _autosaveTimer;
    private string? _filePath;
    /// <summary>State on disk (or of a fresh project); mirrors what <see cref="Autosave"/> compares against.</summary>
    private Project? _savedBaseline;
    private bool _isDirty;
    private bool _replacing;
    private bool _disposed;
    private (EditGroup Group, Action Close)? _settling;
    private bool _continuingSettling;

    /// <summary>Clock of the autosave and of the timed gestures that settle after a pause (Ctrl + wheel).</summary>
    public TimeProvider Clock => _clock;

    public ProjectViewModel(AppSettings settings, IProjectDialogs dialogs, TimeProvider? clock = null,
        SettingsStore? settingsStore = null)
    {
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _dialogs = dialogs ?? throw new ArgumentNullException(nameof(dialogs));
        _settingsStore = settingsStore;
        _clock = clock ?? TimeProvider.System;
        var initial = CreateEmptyProject();
        _history = new ProjectHistory(initial);
        _autosave = new Autosave(_clock, settings.RecoveryDirectory);
        _autosave.Reset(initial, null);
        _savedBaseline = initial;
        _store = CacheStore.Open(settings.ToCacheSettings());
        Sources = new SourcesViewModel(this, _store, dialogs, initial);
        Export = new ExportViewModel(this, dialogs);

        NewCommand = new AsyncRelayCommand(() => NewAsync());
        OpenCommand = new AsyncRelayCommand(() => OpenAsync());
        SaveCommand = new AsyncRelayCommand(() => SaveAsync());
        SaveAsCommand = new AsyncRelayCommand(() => SaveAsAsync());
        UndoCommand = new RelayCommand(() => Undo(), () => CanUndo);
        RedoCommand = new RelayCommand(() => Redo(), () => CanRedo);

        _history.Changed += OnHistoryChanged;
        Localizer.Instance.CultureChanged += OnCultureChanged;
    }

    public Project Project => _history.Current;
    internal CacheStore Store => _store;
    public SourcesViewModel Sources { get; }
    internal IProjectDialogs Dialogs => _dialogs;
    public ExportViewModel Export { get; }
    public AppSettings Settings => _settings;

    /// <summary>Full path of the project file; null for a project never saved.</summary>
    public string? FilePath
    {
        get => _filePath;
        private set
        {
            if (!SetField(ref _filePath, value)) return;
            OnPropertyChanged(nameof(DisplayName));
            OnPropertyChanged(nameof(Title));
        }
    }

    public bool IsDirty
    {
        get => _isDirty;
        private set
        {
            if (SetField(ref _isDirty, value)) OnPropertyChanged(nameof(Title));
        }
    }

    public string DisplayName => _filePath is null
        ? Localizer.Instance["Project_Untitled"]
        : Path.GetFileNameWithoutExtension(_filePath);

    /// <summary>Window title: project name, <c>*</c> while there are unsaved changes, application name.</summary>
    public string Title => string.Format(CultureInfo.CurrentCulture, Localizer.Instance["Window_TitleFormat"],
        DisplayName, _isDirty ? "*" : "", Localizer.Instance["App_Title"]);

    /// <summary>True also during the pause of a Ctrl + wheel group: <see cref="Undo"/> closes it and undoes it.</summary>
    public bool CanUndo => _history.CanUndo || _settling is not null;
    public bool CanRedo => _history.CanRedo;
    public int UndoCount => _history.UndoCount;
    public int RedoCount => _history.RedoCount;

    public AutosaveOutcome LastAutosaveOutcome { get; private set; } = AutosaveOutcome.NoChanges;
    public string? LastAutosavePath => _autosave.LastRecoveryPath;
    public Exception? LastAutosaveError => _autosave.LastError;

    public AsyncRelayCommand NewCommand { get; }
    public AsyncRelayCommand OpenCommand { get; }
    public AsyncRelayCommand SaveCommand { get; }
    public AsyncRelayCommand SaveAsCommand { get; }
    public RelayCommand UndoCommand { get; }
    public RelayCommand RedoCommand { get; }

    /// <summary>Raised on the UI thread after every change of <see cref="Project"/> (canvas and panels redraw from it).</summary>
    public event EventHandler<ProjectChangedEventArgs>? ProjectChanged;

    public static Project CreateEmptyProject() =>
        Project.Create(Canvas.TryCreate(DefaultCanvasWidthPx, DefaultCanvasHeightPx).Canvas!);

    // ---- editing ----

    /// <summary>Applies an edit as one undo step (or as part of an open <see cref="BeginEdit"/> group). A pausing
    /// Ctrl + wheel group is closed first, unless the edit comes through <see cref="ContinueSettlingEdit"/>.</summary>
    public bool ApplyEdit(Project next)
    {
        if (!_continuingSettling) CloseSettlingEdit();
        return _history.Apply(next);
    }

    /// <inheritdoc cref="ApplyEdit(Project)"/>
    public bool ApplyEdit(Func<Project, Project> edit)
    {
        if (!_continuingSettling) CloseSettlingEdit();
        return _history.Apply(edit);
    }

    /// <summary>Starts a continuous change (drag): every edit until the group is committed is one undo step;
    /// <see cref="EditGroup.Cancel"/> restores the start (Esc).</summary>
    public EditGroup BeginEdit()
    {
        CloseSettlingEdit();
        var group = _history.BeginGroup();
        RefreshHistoryState();
        return group;
    }

    /// <summary>
    /// Starts a group that ends by itself after a pause (Ctrl + wheel). Before any other group opens or closes, and before the
    /// project is replaced, <paramref name="close"/> runs; it must end the group with <see cref="EndEdit"/>. So groups always
    /// close in reverse order of opening and each gesture stays one undo step.
    /// </summary>
    public EditGroup BeginSettlingEdit(Action close)
    {
        ArgumentNullException.ThrowIfNull(close);
        var group = BeginEdit();
        _settling = (group, close);
        return group;
    }

    /// <summary>Runs <paramref name="apply"/> (edits of the gesture that opened <paramref name="group"/>) inside that open
    /// settling group; <see cref="ApplyEdit(Func{Project, Project})"/> calls from it do not close the group.</summary>
    public bool ContinueSettlingEdit(EditGroup group, Func<bool> apply)
    {
        ArgumentNullException.ThrowIfNull(group);
        ArgumentNullException.ThrowIfNull(apply);
        if (_settling is not { } settling || !ReferenceEquals(settling.Group, group))
            throw new InvalidOperationException("The settling group is not open.");
        _continuingSettling = true;
        try
        {
            return apply();
        }
        finally
        {
            _continuingSettling = false;
        }
    }

    /// <summary>Closes a group from <see cref="BeginEdit"/> and refreshes the undo state (commands, title).</summary>
    public void EndEdit(EditGroup group, bool cancel = false)
    {
        ArgumentNullException.ThrowIfNull(group);
        if (_settling is { } settling && ReferenceEquals(settling.Group, group)) _settling = null;
        else CloseSettlingEdit();
        if (cancel) group.Cancel();
        else group.Commit();
        RefreshHistoryState();
    }

    private void CloseSettlingEdit()
    {
        if (_settling is not { } settling) return;
        settling.Close();
        if (_settling is { } stale && ReferenceEquals(stale.Group, settling.Group))
        {
            _settling = null;
            settling.Group.Commit();
            RefreshHistoryState();
        }
    }

    public bool Undo()
    {
        CloseSettlingEdit();
        return _history.CanUndo && _history.Undo();
    }

    public bool Redo()
    {
        CloseSettlingEdit();
        return _history.CanRedo && _history.Redo();
    }

    // ---- document lifecycle ----

    public async Task<bool> NewAsync()
    {
        if (!await ConfirmDiscardChangesAsync()) return false;
        var project = CreateEmptyProject();
        Replace(project, saved: project, path: null);
        return true;
    }

    /// <summary>Opens <paramref name="path"/>, or the file picked in the dialog. Offers a newer recovery file of it.</summary>
    public async Task<bool> OpenAsync(string? path = null)
    {
        if (!await ConfirmDiscardChangesAsync()) return false;
        path ??= await _dialogs.PickProjectToOpenAsync();
        if (path is null) return false;
        path = Path.GetFullPath(path);

        LoadedProject loaded;
        try
        {
            loaded = ProjectFile.Load(path);
        }
        catch (ProjectFileException e)
        {
            await _dialogs.ShowMessageAsync(Localizer.Instance["Open_Failed_Title"], ProjectFileText(e));
            return false;
        }

        if (Recovery.Find(path, _settings.RecoveryDirectory) is { } candidate
            && await OfferRecoveryAsync(candidate, loaded.Project))
            return true;
        Replace(loaded.Project, saved: loaded.Project, path);
        return true;
    }

    public async Task<bool> SaveAsync()
    {
        if (_filePath is null) return await SaveAsAsync();
        return await SaveToAsync(_filePath);
    }

    public async Task<bool> SaveAsAsync()
    {
        var suggested = (_filePath is null ? Localizer.Instance["Project_Untitled"] : Path.GetFileNameWithoutExtension(_filePath))
                        + ProjectFile.Extension;
        var path = await _dialogs.PickProjectToSaveAsync(suggested);
        if (path is null) return false;
        if (!path.EndsWith(ProjectFile.Extension, StringComparison.OrdinalIgnoreCase)) path += ProjectFile.Extension;
        return await SaveToAsync(Path.GetFullPath(path));
    }

    /// <summary>Before closing the window: asks about unsaved changes. True when the window may close.</summary>
    public async Task<bool> ConfirmCloseAsync()
    {
        if (!await ConfirmDiscardChangesAsync()) return false;
        _autosave.DiscardRecovery();
        return true;
    }

    /// <summary>Closing without unsaved changes needs no question; drops leftover recovery files. False when dirty.</summary>
    public bool TryCloseWithoutQuestion()
    {
        if (_isDirty) return false;
        _autosave.DiscardRecovery();
        return true;
    }

    /// <summary>
    /// At start: offers recovery files left by a crash, newest first (untitled projects and the last project). Stops
    /// at the first recovered one; files answered "later" stay for the next start.
    /// </summary>
    public async Task<bool> OfferStartupRecoveryAsync()
    {
        var candidates = Recovery.FindUntitled(_settings.RecoveryDirectory).ToList();
        if (_settings.LastProjectPath is { } last && Recovery.Find(last, _settings.RecoveryDirectory) is { } forLast)
            candidates.Add(forLast);
        foreach (var candidate in candidates.OrderByDescending(c => c.WrittenUtc))
        {
            Project? saved = null;
            if (candidate.ProjectPath is { } projectPath && File.Exists(projectPath))
            {
                try
                {
                    saved = ProjectFile.Load(projectPath).Project;
                }
                catch (ProjectFileException)
                {
                    saved = null;
                }
            }
            if (await OfferRecoveryAsync(candidate, saved)) return true;
        }
        return false;
    }

    // ---- autosave ----

    /// <summary>One autosave step: writes the recovery file when there are unsaved changes and 60 s passed.</summary>
    public AutosaveOutcome AutosaveTick()
    {
        LastAutosaveOutcome = _autosave.Tick(Project);
        OnPropertyChanged(nameof(LastAutosaveOutcome));
        return LastAutosaveOutcome;
    }

    /// <summary>
    /// Writes unsaved changes to the recovery file right away (before the application ends after an unexpected error),
    /// including the state of an edit group still open. Raises no change notifications, so it may run off the UI thread
    /// while the process is going down. Path: the recovery file holding the changes; null when there are none.
    /// </summary>
    public (string? Path, Exception? Error) WriteRecoveryNow()
    {
        var current = _history.Current;
        if (!_autosave.HasUnsavedChanges(current)) return (null, null);
        return _autosave.Flush(current) == AutosaveOutcome.Failed
            ? (null, _autosave.LastError)
            : (_autosave.LastRecoveryPath, null);
    }

    /// <summary>Calls <see cref="AutosaveTick"/> every <paramref name="period"/> on the UI thread.</summary>
    public void StartAutosaveTimer(TimeSpan period)
    {
        var ui = SynchronizationContext.Current ?? throw new InvalidOperationException("Start the timer on the UI thread.");
        _autosaveTimer?.Dispose();
        _autosaveTimer = _clock.CreateTimer(_ => ui.Post(_ =>
        {
            if (!_disposed && !_history.IsGroupOpen) AutosaveTick();
        }, null), null, period, period);
    }

    // ---- settings ----

    /// <summary>Editor of the cache folder and limit, filled with the current settings.</summary>
    public CacheSettingsViewModel CreateCacheSettings() => new(this, _dialogs);

    /// <summary>Applies a new cache directory and limit at once and stores them in the settings.</summary>
    public void ApplyCacheSettings(string directory, long limitBytes)
    {
        _settings = _settings with { CacheDirectory = directory, CacheLimitBytes = limitBytes };
        _store.Reconfigure(_settings.ToCacheSettings());
        _settingsStore?.Save(_settings);
        OnPropertyChanged(nameof(Settings));
    }

    /// <summary>
    /// Deletes the cache entries the open project does not use: its proxies and pyramids are pinned and entries being
    /// read are kept. Returns the bytes freed.
    /// </summary>
    public long ClearUnusedCache()
    {
        long freed = _store.Clear();
        Sources.RefreshCacheUsage();
        return freed;
    }

    /// <summary>Switches the interface language and remembers the choice in the settings.</summary>
    public void SetLanguage(CultureInfo culture)
    {
        Localizer.Instance.SetCulture(culture);
        string language = Localizer.Instance.Culture.Name;
        if (_settings.Language == language) return;
        _settings = _settings with { Language = language };
        _settingsStore?.Save(_settings);
        OnPropertyChanged(nameof(Settings));
    }

    // ---- internals ----

    private async Task<bool> OfferRecoveryAsync(RecoveryCandidate candidate, Project? saved)
    {
        switch (await _dialogs.AskRecoverAsync(candidate))
        {
            case RecoveryAnswer.Recover:
                LoadedProject recovered;
                try
                {
                    recovered = Recovery.Load(candidate);
                }
                catch (ProjectFileException e)
                {
                    await _dialogs.ShowMessageAsync(Localizer.Instance["Recovery_Failed_Title"], ProjectFileText(e));
                    return false;
                }
                Replace(recovered.Project, saved, candidate.ProjectPath, candidate.RecoveryPath);
                return true;
            case RecoveryAnswer.Discard:
                // Adopting the file makes it owned by this Autosave, so Core deletes it (only owned files are deleted).
                _autosave.Reset(saved, candidate.ProjectPath, candidate.RecoveryPath);
                _autosave.DiscardRecovery();
                _autosave.Reset(_savedBaseline, _filePath);
                return false;
            default:
                return false;
        }
    }

    private async Task<bool> SaveToAsync(string path)
    {
        try
        {
            _autosave.Save(Project, path);
        }
        catch (ProjectFileException e)
        {
            await _dialogs.ShowMessageAsync(Localizer.Instance["Save_Failed_Title"], ProjectFileText(e));
            return false;
        }
        _savedBaseline = Project;
        FilePath = path;
        RememberProject(path);
        RefreshHistoryState();
        return true;
    }

    private async Task<bool> ConfirmDiscardChangesAsync()
    {
        if (!_isDirty) return true;
        switch (await _dialogs.AskSaveChangesAsync(DisplayName))
        {
            case SaveChangesAnswer.Save:
                return await SaveAsync();
            case SaveChangesAnswer.Discard:
                _autosave.DiscardRecovery();
                return true;
            default:
                return false;
        }
    }

    private void Replace(Project project, Project? saved, string? path, string? adoptedRecovery = null)
    {
        CloseSettlingEdit();
        _replacing = true;
        try
        {
            _history.Reset(project);
        }
        finally
        {
            _replacing = false;
        }
        _autosave.Reset(saved, path, adoptedRecovery);
        _savedBaseline = saved;
        FilePath = path;
        if (path is not null) RememberProject(path);
        Sources.Reset(project);
        RefreshHistoryState();
        ProjectChanged?.Invoke(this, new ProjectChangedEventArgs(project, replaced: true));
    }

    private void RememberProject(string path)
    {
        if (_settings.LastProjectPath == path) return;
        _settings = _settings with { LastProjectPath = path };
        _settingsStore?.Save(_settings);
    }

    private void OnHistoryChanged(object? sender, EventArgs e)
    {
        if (_replacing) return;
        Sources.Sync(Project);
        RefreshHistoryState();
        ProjectChanged?.Invoke(this, new ProjectChangedEventArgs(Project, replaced: false));
    }

    private void RefreshHistoryState()
    {
        IsDirty = _autosave.HasUnsavedChanges(Project);
        OnPropertyChanged(nameof(Project));
        OnPropertyChanged(nameof(CanUndo));
        OnPropertyChanged(nameof(CanRedo));
        OnPropertyChanged(nameof(UndoCount));
        OnPropertyChanged(nameof(RedoCount));
        UndoCommand.Refresh();
        RedoCommand.Refresh();
    }

    private void OnCultureChanged(object? sender, EventArgs e)
    {
        OnPropertyChanged(nameof(DisplayName));
        OnPropertyChanged(nameof(Title));
    }

    internal Project Current => _history.Current;

    internal static string ProjectFileText(ProjectFileException e)
    {
        var reason = e.Error switch
        {
            ProjectFileError.NotFound => Localizer.Instance["ProjectFile_Error_NotFound"],
            ProjectFileError.Unreadable => Localizer.Instance["ProjectFile_Error_Unreadable"],
            ProjectFileError.NotProjectFile => Localizer.Instance["ProjectFile_Error_NotProjectFile"],
            ProjectFileError.NewerVersion => Localizer.Instance["ProjectFile_Error_NewerVersion"],
            ProjectFileError.Corrupt => Localizer.Instance["ProjectFile_Error_Corrupt"],
            ProjectFileError.InvalidModel => Localizer.Instance["ProjectFile_Error_InvalidModel"],
            ProjectFileError.TargetIsSource => Localizer.Instance["ProjectFile_Error_TargetIsSource"],
            _ => Localizer.Instance["ProjectFile_Error_WriteFailed"],
        };
        return $"{Path.GetFileName(e.FilePath)}: {reason}";
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        _autosaveTimer?.Dispose();
        _history.Changed -= OnHistoryChanged;
        Localizer.Instance.CultureChanged -= OnCultureChanged;
        await Export.DisposeAsync().ConfigureAwait(false);
        await Sources.DisposeAsync().ConfigureAwait(false);
        _store.Dispose();
    }
}
