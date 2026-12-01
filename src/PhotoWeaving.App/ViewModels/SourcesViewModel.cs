using System.Collections.ObjectModel;
using System.Globalization;
using PhotoWeaving.App.Localization;
using PhotoWeaving.Core.Files;
using PhotoWeaving.Core.Model;
using PhotoWeaving.Imaging.Cache;
using PhotoWeaving.Imaging.Import;
using PhotoWeaving.Imaging.Sources;

namespace PhotoWeaving.App.ViewModels;

/// <summary>
/// Sources section of the left panel. Mirrors the sources of the current project into one
/// <see cref="ProjectSources"/> service per opened project: every project change (edit, undo, redo) is synchronised
/// by id and path, so undoing an import removes the source from the service and redoing it finds the proxy in the
/// cache. Files are checked against their stored fingerprint in the background; a missing file is shown as
/// <see cref="SourceItemState.Missing"/> until relinked, a changed one gets a warning and a rebuilt proxy.
/// Must be created and used on the UI thread (the captured <see cref="SynchronizationContext"/>).
/// </summary>
public sealed class SourcesViewModel : ObservableObject, IAsyncDisposable
{
    public const int MaxSources = ProjectLimits.MaxSources;

    private readonly ProjectViewModel _owner;
    private readonly CacheStore _store;
    private readonly IProjectDialogs _dialogs;
    private readonly SynchronizationContext _ui;
    private readonly List<Task> _disposals = [];
    /// <summary>Sources added to the service, with the path they were added from.</summary>
    private readonly Dictionary<SourceId, string> _tracked = [];
    /// <summary>Latest file check per source and path; reused after undo/redo instead of hashing again.</summary>
    private readonly Dictionary<SourceId, (string Path, SourceCheck Check)> _checks = [];
    private readonly Dictionary<SourceId, string> _pending = [];
    private readonly HashSet<SourceId> _withProxy = [];
    private ProjectSources _service;
    private Project _project;
    private long _epoch;
    private long _snapshotVersion;
    private SourceItemViewModel? _selected;
    private string _cacheUsageText = "";
    private bool _disposed;

    internal SourcesViewModel(ProjectViewModel owner, CacheStore store, IProjectDialogs dialogs, Project project)
    {
        _owner = owner;
        _store = store;
        _dialogs = dialogs;
        _ui = SynchronizationContext.Current
              ?? throw new InvalidOperationException("Create the view model on the UI thread.");
        _project = project;
        _service = CreateService(project);
        ImportCommand = new AsyncRelayCommand(ImportAsync, () => CanImport);
        RemoveSelectedCommand = new RelayCommand(() =>
        {
            if (_selected is { } item) Remove(item);
        }, () => _selected is not null);
        _store.Changed += OnStoreChanged;
        Localizer.Instance.CultureChanged += OnCultureChanged;
        Sync(project);
        RefreshCacheUsage();
    }

    public ObservableCollection<SourceItemViewModel> Items { get; } = [];

    public SourceItemViewModel? SelectedItem
    {
        get => _selected;
        set
        {
            if (SetField(ref _selected, value)) RemoveSelectedCommand.Refresh();
        }
    }

    public int Count => Items.Count;
    public bool CanImport => Items.Count < MaxSources;
    public bool IsEmpty => Items.Count == 0;
    public string CountText => string.Format(CultureInfo.CurrentCulture, Localizer.Instance["Sources_Count"], Items.Count, MaxSources);
    /// <summary>Explains the limit once it is reached; empty below it.</summary>
    public string LimitText => CanImport ? "" : Localizer.Instance["Sources_LimitReached"];

    /// <summary>Cache usage for the status bar.</summary>
    public string CacheUsageText
    {
        get => _cacheUsageText;
        private set => SetField(ref _cacheUsageText, value);
    }

    public CacheStatus CacheStatus => _store.GetStatus();
    public ExportAvailability Export => _service.Export;
    public SourcesSnapshot Snapshot => _service.Current;

    /// <summary>Sources service of the current project; replaced when another project is opened or created.</summary>
    internal ProjectSources Service => _service;

    public AsyncRelayCommand ImportCommand { get; }
    public RelayCommand RemoveSelectedCommand { get; }

    /// <summary>Raised on the UI thread when a source gained, lost or replaced its proxy (the canvas re-reads them).</summary>
    public event EventHandler? ProxiesChanged;

    /// <summary>Editing proxy of a source; null while loading, missing or failed.</summary>
    public ProxyImage? GetProxy(SourceId id) => _service.GetProxy(id);

    /// <summary>Pyramid reader of a source whose pyramid is ready; dispose the lease after reading.</summary>
    public PyramidLease? AcquirePyramid(SourceId id) => _service.AcquirePyramid(id);

    public SourceItemViewModel? Find(SourceId id) => Items.FirstOrDefault(i => i.Id == id);

    /// <summary>Test seam: runs on the worker thread before a picked file is inspected and hashed.</summary>
    internal Action<string>? BeforeInspect { get; set; }

    /// <summary>False once the view model was disposed or another project was opened or created since <paramref name="epoch"/>.</summary>
    private bool IsCurrent(long epoch) => !_disposed && epoch == _epoch;

    // ---- project lifecycle (called by ProjectViewModel) ----

    /// <summary>A different project was opened or created: a new service, nothing carried over.</summary>
    internal void Reset(Project project)
    {
        _epoch++;
        RetireService();
        _tracked.Clear();
        _checks.Clear();
        _pending.Clear();
        _withProxy.Clear();
        _snapshotVersion = 0;
        ReleaseThumbnails();
        Items.Clear();
        SelectedItem = null;
        _project = project;
        _service = CreateService(project);
        Sync(project);
        ProxiesChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>The current project changed (edit, undo, redo): bring the service and the rows in line with it.</summary>
    internal void Sync(Project project)
    {
        _project = project;
        _service.SetCanvasLongSide(project.Canvas.LongSidePx);
        var ids = project.Sources.Select(s => s.Id).ToHashSet();

        foreach (var item in Items.Where(i => !ids.Contains(i.Id)).ToList())
        {
            Items.Remove(item);
            item.ShowThumbnailOf(null);
            if (ReferenceEquals(item, _selected)) SelectedItem = null;
        }
        foreach (var id in _tracked.Keys.Where(id => !ids.Contains(id)).ToList()) Untrack(id);
        foreach (var id in _pending.Keys.Where(id => !ids.Contains(id)).ToList()) _pending.Remove(id);

        for (int index = 0; index < project.Sources.Count; index++)
        {
            var source = project.Sources[index];
            var path = source.File.Path;
            var item = Find(source.Id);
            if (item is null)
            {
                item = new SourceItemViewModel(source.Id, path, this);
                Items.Insert(Math.Min(index, Items.Count), item);
            }
            else if (Items.IndexOf(item) != index)
            {
                Items.Move(Items.IndexOf(item), index);
            }
            item.Number = index + 1;

            if (_tracked.TryGetValue(source.Id, out var trackedPath))
            {
                if (SamePath(trackedPath, path))
                {
                    item.ShowThumbnailOf(_service.GetProxy(source.Id), project.ColorSpace);
                    continue;
                }
                Untrack(source.Id);
            }
            item.Path = path;
            if (_checks.TryGetValue(source.Id, out var known) && SamePath(known.Path, path))
                ApplyCheck(item, source, known.Check);
            else
                StartCheck(item, source);
        }
        RaiseCountChanged();
    }

    // ---- commands ----

    internal async Task ImportAsync()
    {
        if (!CanImport)
        {
            await _dialogs.ShowMessageAsync(Localizer.Instance["Sources_Title"], Localizer.Instance["Sources_LimitReached"]);
            return;
        }
        // A project opened or created while files are picked or hashed must not receive them.
        var epoch = _epoch;
        var files = await _dialogs.PickSourceFilesAsync();
        if (files.Count == 0 || !IsCurrent(epoch)) return;
        await ImportFilesAsync(files, epoch);
    }

    /// <summary>Imports image files dropped on the window, with the same limit and messages as <see cref="ImportCommand"/>.</summary>
    internal async Task ImportDroppedAsync(IReadOnlyList<string> files)
    {
        if (files.Count == 0) return;
        if (!CanImport)
        {
            await _dialogs.ShowMessageAsync(Localizer.Instance["Sources_Title"], Localizer.Instance["Sources_LimitReached"]);
            return;
        }
        await ImportFilesAsync(files, _epoch);
    }

    // Adds the files as sources in one undo step; with the first two photos the project gets its starting weave.
    private async Task ImportFilesAsync(IReadOnlyList<string> files, long epoch)
    {
        var free = MaxSources - _owner.Current.Sources.Count;
        var chosen = files.Take(Math.Max(0, free)).Select(Path.GetFullPath).ToList();
        var skipped = files.Count - chosen.Count;

        var inspected = await Task.Run(() => chosen.Select(Inspect).ToList());
        if (!IsCurrent(epoch)) return;

        var next = _owner.Current;
        var messages = new List<string>();
        var seeded = new List<(SourceId Id, string Path, SourceCheck Check)>();
        foreach (var (path, info, fingerprint, error) in inspected)
        {
            if (error is { } code)
            {
                messages.Add($"{Path.GetFileName(path)}: {SourceTexts.ImportError(code)}");
                continue;
            }
            if (!ProjectEdits.CanAddSource(next))
            {
                skipped++;
                continue;
            }
            next = ProjectEdits.AddSource(next, info!.WidthPx, info.HeightPx, new SourceFileRef(path) { Fingerprint = fingerprint },
                out var id);
            seeded.Add((id, path, new SourceCheck(id, SourceFileState.Unchanged, fingerprint)));
        }
        foreach (var (id, path, check) in seeded) _checks[id] = (path, check);
        if (seeded.Count > 0) _owner.ApplyEdit(ProjectEdits.WeaveImported(next, seeded.Select(x => x.Id).ToList()));

        if (skipped > 0)
            messages.Add(string.Format(CultureInfo.CurrentCulture, Localizer.Instance["Sources_LimitSkipped"], MaxSources, skipped));
        if (messages.Count > 0)
            await _dialogs.ShowMessageAsync(Localizer.Instance["Import_Failed_Title"], string.Join(Environment.NewLine, messages));
    }

    internal void Remove(SourceItemViewModel item)
    {
        if (_owner.Current.Sources.Any(s => s.Id == item.Id))
            _owner.ApplyEdit(ProjectEdits.RemoveSource(_owner.Current, item.Id));
    }

    internal async Task RelinkAsync(SourceItemViewModel item)
    {
        // Source ids repeat across projects: a result must not reach a project opened or created meanwhile.
        var epoch = _epoch;
        var picked = await _dialogs.PickRelinkTargetAsync(item.Path);
        if (picked is null || !IsCurrent(epoch)) return;
        var path = Path.GetFullPath(picked);
        var snapshot = _owner.Current;
        if (snapshot.Sources.All(s => s.Id != item.Id)) return;

        var (result, error) = await Task.Run(() =>
        {
            var (_, _, _, inspectError) = Inspect(path);
            if (inspectError is { } code) return ((RelinkResult?)null, (ImportErrorCode?)code);
            try
            {
                return (SourceFiles.Relink(snapshot, item.Id, path), null);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return (null, ImportErrorCode.Inaccessible);
            }
        });
        if (!IsCurrent(epoch)) return;
        if (result is null)
        {
            await _dialogs.ShowMessageAsync(Localizer.Instance["Relink_Failed_Title"],
                $"{Path.GetFileName(path)}: {SourceTexts.ImportError(error ?? ImportErrorCode.Inaccessible)}");
            return;
        }

        var current = _owner.Current;
        if (current.Sources.All(s => s.Id != item.Id)) return;
        var file = result.Project.GetSource(item.Id).File;
        _checks[item.Id] = (file.Path, new SourceCheck(item.Id, SourceFileState.Unchanged, result.Check.Current));
        _owner.ApplyEdit(ProjectEdits.SetSourceFile(current, item.Id, file));
        if (Find(item.Id) is { } row)
            row.Warning = result.Check.State == SourceFileState.Changed ? SourceWarning.RelinkedDifferentContent : SourceWarning.None;
    }

    internal void AcknowledgeWarning(SourceItemViewModel item)
    {
        var warning = item.Warning;
        item.Warning = SourceWarning.None;
        if (warning != SourceWarning.ChangedSinceSave) return;
        if (!_checks.TryGetValue(item.Id, out var known) || known.Check.Current is null) return;
        var current = _owner.Current;
        if (current.Sources.FirstOrDefault(s => s.Id == item.Id) is not { } source || !SamePath(source.File.Path, known.Path)) return;
        _checks[item.Id] = (known.Path, known.Check with { State = SourceFileState.Unchanged });
        _owner.ApplyEdit(SourceFiles.AcceptCurrent(current, known.Check));
    }

    // ---- internals ----

    private (string Path, SourceInfo? Info, SourceFingerprint? Fingerprint, ImportErrorCode? Error) Inspect(string path)
    {
        BeforeInspect?.Invoke(path);
        return InspectFile(path);
    }

    private static (string Path, SourceInfo? Info, SourceFingerprint? Fingerprint, ImportErrorCode? Error) InspectFile(string path)
    {
        try
        {
            var info = SourceImporter.Inspect(path);
            var fingerprint = SourceFiles.ComputeFingerprint(path);
            return (path, info, fingerprint, null);
        }
        catch (ImportException e)
        {
            return (path, null, null, e.Code);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return (path, null, null, ImportErrorCode.Inaccessible);
        }
    }

    private void StartCheck(SourceItemViewModel item, Source source)
    {
        var path = source.File.Path;
        if (_pending.TryGetValue(source.Id, out var pendingPath) && SamePath(pendingPath, path)) return;
        _pending[source.Id] = path;
        item.State = SourceItemState.Checking;
        var epoch = _epoch;
        _ = RunCheckAsync(source, epoch);
    }

    private async Task RunCheckAsync(Source source, long epoch)
    {
        SourceCheck check;
        try
        {
            check = await Task.Run(() => SourceFiles.Check(source));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            check = new SourceCheck(source.Id, SourceFileState.Missing, null);
        }
        if (_disposed || epoch != _epoch) return;
        if (!_pending.TryGetValue(source.Id, out var pendingPath) || !SamePath(pendingPath, source.File.Path)) return;
        _pending.Remove(source.Id);
        _checks[source.Id] = (source.File.Path, check);
        var current = _project.Sources.FirstOrDefault(s => s.Id == source.Id);
        if (current is null || !SamePath(current.File.Path, source.File.Path) || Find(source.Id) is not { } item) return;
        ApplyCheck(item, current, check);
    }

    private void ApplyCheck(SourceItemViewModel item, Source source, SourceCheck check)
    {
        if (check.State == SourceFileState.Missing || check.Current is null)
        {
            item.State = SourceItemState.Missing;
            item.ShowThumbnailOf(null);
            return;
        }
        if (check.State == SourceFileState.Changed) item.Warning = SourceWarning.ChangedSinceSave;
        _service.Add(source.Id, source.File.Path, check.Current);
        _tracked[source.Id] = source.File.Path;
        if (_service.Current[source.Id] is { } status) item.Apply(status);
        else item.State = SourceItemState.Loading;
        item.ShowThumbnailOf(_service.GetProxy(source.Id), _project.ColorSpace);
    }

    private void Untrack(SourceId id)
    {
        _tracked.Remove(id);
        _disposals.Add(_service.RemoveAsync(id));
        _disposals.RemoveAll(t => t.IsCompleted);
        Find(id)?.ShowThumbnailOf(null);
        if (_withProxy.Remove(id)) ProxiesChanged?.Invoke(this, EventArgs.Empty);
    }

    private ProjectSources CreateService(Project project)
    {
        var service = new ProjectSources(_store, project.Canvas.LongSidePx);
        service.Changed += OnServiceChanged;
        return service;
    }

    private void RetireService()
    {
        _service.Changed -= OnServiceChanged;
        _disposals.Add(_service.DisposeAsync().AsTask());
    }

    private void OnServiceChanged(object? sender, SourcesChangedEventArgs e) =>
        _ui.Post(_ => ApplySnapshot(sender, e.Snapshot), null);

    private void ApplySnapshot(object? sender, SourcesSnapshot snapshot)
    {
        if (_disposed || !ReferenceEquals(sender, _service) || snapshot.Version <= _snapshotVersion) return;
        _snapshotVersion = snapshot.Version;
        var proxiesChanged = false;
        foreach (var item in Items)
        {
            if (!_tracked.ContainsKey(item.Id) || snapshot[item.Id] is not { } status) continue;
            var hadProxy = _withProxy.Contains(item.Id);
            var wasLoading = item.State == SourceItemState.Loading;
            item.Apply(status);
            item.ShowThumbnailOf(_service.GetProxy(item.Id), _project.ColorSpace);
            var hasProxy = status.Stage is not (SourceStage.Loading or SourceStage.Failed);
            if (hasProxy != hadProxy || (hasProxy && wasLoading))
            {
                proxiesChanged = true;
                if (hasProxy) _withProxy.Add(item.Id);
                else _withProxy.Remove(item.Id);
            }
        }
        RefreshCacheUsage();
        if (proxiesChanged) ProxiesChanged?.Invoke(this, EventArgs.Empty);
    }

    private void OnStoreChanged(object? sender, CacheChangedEventArgs e) => _ui.Post(_ =>
    {
        if (!_disposed) RefreshCacheUsage();
    }, null);

    internal void RefreshCacheUsage()
    {
        var status = _store.GetStatus();
        CacheUsageText = status.IsAvailable
            ? string.Format(CultureInfo.CurrentCulture, Localizer.Instance["Status_CacheUsage"],
                SourceTexts.Size(status.UsedBytes), SourceTexts.Size(status.LimitBytes))
            : Localizer.Instance["Status_CacheUnavailable"];
        OnPropertyChanged(nameof(CacheStatus));
    }

    private void OnCultureChanged(object? sender, EventArgs e)
    {
        foreach (var item in Items) item.RefreshTexts();
        RaiseCountChanged();
        RefreshCacheUsage();
    }

    private void RaiseCountChanged()
    {
        OnPropertyChanged(nameof(Count));
        OnPropertyChanged(nameof(CanImport));
        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(CountText));
        OnPropertyChanged(nameof(LimitText));
        ImportCommand.Refresh();
    }

    private void ReleaseThumbnails()
    {
        foreach (var item in Items) item.ShowThumbnailOf(null);
    }

    private static bool SamePath(string a, string b) =>
        string.Equals(a, b, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        _store.Changed -= OnStoreChanged;
        Localizer.Instance.CultureChanged -= OnCultureChanged;
        ReleaseThumbnails();
        RetireService();
        await Task.WhenAll(_disposals).ConfigureAwait(false);
    }
}
