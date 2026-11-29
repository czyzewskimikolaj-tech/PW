using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Globalization;
using PhotoWeaving.App.Localization;
using PhotoWeaving.Core.Model;
using PhotoWeaving.Export;
using PhotoWeaving.Imaging.Export;

namespace PhotoWeaving.App.ViewModels;

/// <summary>A reason the export cannot start; <see cref="TargetIndex"/> is -1 for the folder and the name.</summary>
public sealed record ExportBlockItem(int TargetIndex, ExportBlockReason? Reason, string Text);

/// <summary>A written file of the last export.</summary>
public sealed record ExportedFileItem(string Path, string FileName, ExportFormat Format, int Width, int Height, long Bytes)
{
    public string Text => string.Format(CultureInfo.CurrentCulture, Localizer.Instance["Export_Result_File"],
        FileName, Width, Height, SourceTexts.Size(Bytes));
}

/// <summary>
/// Export of the open project, for the export window: a list of targets (full resolution and any number of downscaled
/// versions, all from one render), folder and base name, the reasons that block the start
/// (<see cref="ProjectExport.Check"/>), the files that would be replaced, the change of the cache folder, and the export
/// itself in the background with progress and cancellation. The export renders a snapshot of the project taken at the
/// start, so editing stays possible while it runs; one export runs at a time. Create and use on the UI thread.
/// </summary>
public sealed class ExportViewModel : ObservableObject, IAsyncDisposable
{
    public const int DefaultVersionLongSidePx = 2048;

    private static readonly char[] InvalidNameChars =
        [.. Path.GetInvalidFileNameChars().Union(['\\', '/', ':', '*', '?', '"', '<', '>', '|'])];

    private readonly ProjectViewModel _owner;
    private readonly IProjectDialogs _dialogs;
    private readonly SynchronizationContext _ui;
    private IReadOnlyList<ExportBlockItem> _blocks = [];
    private IReadOnlyList<ExportedFileItem> _results = [];
    private IReadOnlyList<string> _existingFiles = [];
    private string _folder;
    private string _baseName;
    private bool _folderChosen;
    private bool _baseNameChosen;
    private bool _refreshing;
    private bool _isRunning;
    private bool _starting;
    private double _progress;
    private string _statusText = "";
    private string? _errorText;
    private CancellationTokenSource? _cancel;
    private Task _running = Task.CompletedTask;
    private long _run;
    private bool _disposed;

    internal ExportViewModel(ProjectViewModel owner, IProjectDialogs dialogs)
    {
        _owner = owner;
        _dialogs = dialogs;
        _ui = SynchronizationContext.Current ?? throw new InvalidOperationException("Create the view model on the UI thread.");
        _folder = DefaultFolder();
        _baseName = owner.DisplayName;
        Targets.Add(NewTarget(ExportFormat.Png, null));
        Targets.CollectionChanged += OnTargetsChanged;

        AddVersionCommand = new RelayCommand(() => AddVersion(), () => !_isRunning);
        RemoveTargetCommand = new RelayCommand(p =>
        {
            if (p is ExportTargetViewModel t) Remove(t);
        }, p => !_isRunning && Targets.Count > 1 && p is ExportTargetViewModel);
        PickFolderCommand = new AsyncRelayCommand(PickFolderAsync, () => !_isRunning);
        ChangeCacheDirectoryCommand = new AsyncRelayCommand(ChangeCacheDirectoryAsync, () => !_isRunning);
        ExportCommand = new AsyncRelayCommand(() => ExportAsync(), () => CanExport);
        CancelCommand = new RelayCommand(Cancel, () => _isRunning);

        owner.ProjectChanged += OnProjectChanged;
        owner.PropertyChanged += OnOwnerPropertyChanged;
        owner.Sources.PropertyChanged += OnSourcesPropertyChanged;
        Localizer.Instance.CultureChanged += OnCultureChanged;
        Refresh();
    }

    public ObservableCollection<ExportTargetViewModel> Targets { get; } = [];

    /// <summary>Folder of the exported files; by default the folder of the project file, else the user's pictures.</summary>
    public string Folder
    {
        get => _folder;
        set
        {
            _folderChosen = true;
            if (SetField(ref _folder, value ?? "")) Refresh();
        }
    }

    /// <summary>Name of the files without suffix and extension; by default the project name.</summary>
    public string BaseName
    {
        get => _baseName;
        set
        {
            _baseNameChosen = true;
            if (SetField(ref _baseName, value ?? "")) Refresh();
        }
    }

    /// <summary>Reasons the export cannot start now; empty when it can.</summary>
    public IReadOnlyList<ExportBlockItem> Blocks
    {
        get => _blocks;
        private set
        {
            _blocks = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasBlocks));
            OnPropertyChanged(nameof(FullResolutionNeedsCache));
            RefreshCommands();
        }
    }

    public bool HasBlocks => _blocks.Count > 0;

    /// <summary>A target is blocked because the sources are on the proxy only; another cache folder may unlock it.</summary>
    public bool FullResolutionNeedsCache => _blocks.Any(b => b.Reason == ExportBlockReason.FullResolutionUnavailable);

    /// <summary>Names of target files that already exist; the export asks before replacing them.</summary>
    public IReadOnlyList<string> ExistingFiles
    {
        get => _existingFiles;
        private set
        {
            _existingFiles = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasExistingFiles));
            OnPropertyChanged(nameof(OverwriteWarning));
        }
    }

    public bool HasExistingFiles => _existingFiles.Count > 0;

    public string OverwriteWarning => _existingFiles.Count == 0
        ? ""
        : string.Format(CultureInfo.CurrentCulture, Localizer.Instance["Export_Overwrite_Warning"], string.Join(", ", _existingFiles));

    public bool IsRunning
    {
        get => _isRunning;
        private set
        {
            if (!SetField(ref _isRunning, value)) return;
            RefreshCommands();
        }
    }

    /// <summary>0–1 while running, updated on the UI thread.</summary>
    public double Progress
    {
        get => _progress;
        private set => SetField(ref _progress, value);
    }

    /// <summary>Running, finished or cancelled; empty before the first export.</summary>
    public string StatusText
    {
        get => _statusText;
        private set => SetField(ref _statusText, value);
    }

    /// <summary>Why the last export failed; null after a success, a cancellation or before the first export.</summary>
    public string? ErrorText
    {
        get => _errorText;
        private set => SetField(ref _errorText, value);
    }

    /// <summary>Exception behind <see cref="ErrorText"/>, for diagnostics.</summary>
    public Exception? LastError { get; private set; }

    /// <summary>Files written by the last successful export.</summary>
    public IReadOnlyList<ExportedFileItem> Results
    {
        get => _results;
        private set => SetField(ref _results, value);
    }

    public bool CanExport => !_isRunning && _blocks.Count == 0 && Targets.Count > 0;

    /// <summary>Current cache folder, for the explanation next to <see cref="ChangeCacheDirectoryCommand"/>.</summary>
    public string CacheDirectory => _owner.Settings.CacheDirectory;

    public RelayCommand AddVersionCommand { get; }
    public RelayCommand RemoveTargetCommand { get; }
    public AsyncRelayCommand PickFolderCommand { get; }
    public AsyncRelayCommand ChangeCacheDirectoryCommand { get; }
    public AsyncRelayCommand ExportCommand { get; }
    public RelayCommand CancelCommand { get; }

    /// <summary>Test seam: tile renderer of the export; null = the shader renderer (as the command line).</summary>
    internal TileRendererFactory? Renderer { get; set; }

    /// <summary>Test seam: knobs of the export.</summary>
    internal ExportOptions Options { get; set; } = ExportOptions.Default;

    /// <summary>The running export, or a completed task.</summary>
    internal Task Running => _running;

    // ---- targets ----

    /// <summary>Adds a downscaled version: JPEG with a white background, longer side 2048 px or the canvas when smaller.</summary>
    public ExportTargetViewModel AddVersion()
    {
        var side = Math.Min(DefaultVersionLongSidePx, _owner.Project.Canvas.LongSidePx);
        var target = NewTarget(ExportFormat.Jpeg, side);
        Targets.Add(target);
        return target;
    }

    public void Remove(ExportTargetViewModel target)
    {
        if (_isRunning || Targets.Count <= 1) return;
        Targets.Remove(target);
    }

    /// <summary>Recomputes file names, existing files and blocks from the project, the sources and the targets.</summary>
    public void Refresh()
    {
        if (_refreshing || _disposed) return;
        _refreshing = true;
        try
        {
            var project = _owner.Project;
            var canvas = project.Canvas;
            var nameBlocks = new List<ExportBlockItem>();
            var folder = _folder.Trim();
            var name = _baseName.Trim();
            if (folder.Length == 0) nameBlocks.Add(new ExportBlockItem(-1, null, Localizer.Instance["Export_Block_NoFolder"]));
            if (name.Length == 0 || name.IndexOfAny(InvalidNameChars) >= 0 || name is "." or "..")
                nameBlocks.Add(new ExportBlockItem(-1, null, Localizer.Instance["Export_Block_InvalidName"]));

            var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var t in Targets)
            {
                var stem = t.IsFullResolution ? name : string.Create(CultureInfo.InvariantCulture, $"{name}-{t.LongSidePx}px");
                var ext = ExportTargetViewModel.Extension(t.Format);
                var file = stem + ext;
                for (var n = 2; !used.Add(file); n++) file = string.Create(CultureInfo.InvariantCulture, $"{stem}-{n}{ext}");
                var path = nameBlocks.Count == 0 ? Path.GetFullPath(Path.Combine(folder, file)) : "";
                var size = ExportChecks.OutputSize(canvas.WidthPx, canvas.HeightPx,
                    new ExportTarget(file, t.Format, LongSide: t.IsFullResolution ? null : t.LongSidePx));
                t.Assign(file, path, path.Length > 0 && File.Exists(path), size);
            }

            ExistingFiles = Targets.Where(t => t.FileExists).Select(t => t.FileName).ToList();
            if (nameBlocks.Count > 0)
            {
                Blocks = nameBlocks;
                return;
            }

            var request = Request(project);
            var readiness = ProjectExport.Readiness(request);
            var numbers = project.Sources.Select((s, i) => (s.Id, i + 1)).ToDictionary(p => p.Id, p => p.Item2);
            Blocks = ProjectExport.Check(request, readiness)
                .Select(b => new ExportBlockItem(b.TargetIndex, b.Reason, string.Format(CultureInfo.CurrentCulture,
                    Localizer.Instance["Export_Block_Format"], Targets[b.TargetIndex].Label,
                    ExportTexts.Block(b, readiness, id => numbers.GetValueOrDefault(id), canvas.LongSidePx))))
                .ToList();
        }
        finally
        {
            _refreshing = false;
        }
    }

    // ---- export ----

    /// <summary>
    /// Starts the export when nothing blocks it, after asking about files that would be replaced, and completes when it
    /// ended. True when every file was written.
    /// </summary>
    public async Task<bool> ExportAsync()
    {
        if (_isRunning || _starting || _disposed) return false;
        _starting = true;
        try
        {
            Refresh();
            if (_blocks.Count > 0) return false;
            if (_existingFiles.Count > 0 && !await _dialogs.ConfirmOverwriteAsync(_existingFiles)) return false;
            if (_disposed) return false;
            Refresh();
            if (_blocks.Count > 0) return false;
        }
        finally
        {
            _starting = false;
        }

        var request = Request(_owner.Project);
        var run = ++_run;
        var cancel = new CancellationTokenSource();
        _cancel = cancel;
        var progress = new UiProgress(this, run);
        IsRunning = true;
        Progress = 0;
        ErrorText = null;
        LastError = null;
        Results = [];
        StatusText = string.Format(CultureInfo.CurrentCulture, Localizer.Instance["Export_Status_Running"], 0.0);
        var work = Task.Run(() => ProjectExport.Run(request, progress, cancel.Token), CancellationToken.None);
        _running = work;
        try
        {
            var result = await work;
            Results = result.Files.Select(f => new ExportedFileItem(f.Path, Path.GetFileName(f.Path), f.Format, f.Width, f.Height, f.Bytes)).ToList();
            Progress = 1;
            StatusText = string.Format(CultureInfo.CurrentCulture, Localizer.Instance["Export_Status_Done"], result.Files.Count);
            return true;
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            StatusText = Localizer.Instance["Export_Status_Cancelled"];
            return false;
        }
        catch (Exception e)
        {
            LastError = e;
            ErrorText = ErrorTextFor(e);
            StatusText = Localizer.Instance["Export_Status_Failed"];
            return false;
        }
        finally
        {
            _cancel = null;
            cancel.Dispose();
            IsRunning = false;
            Refresh();
        }
    }

    /// <summary>Stops the running export; no target file and no temporary file stays behind.</summary>
    public void Cancel()
    {
        try
        {
            _cancel?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // The export ended meanwhile.
        }
    }

    // ---- folders ----

    private async Task PickFolderAsync()
    {
        var picked = await _dialogs.PickExportFolderAsync(_folder);
        if (picked is null || _disposed) return;
        Folder = Path.GetFullPath(picked);
    }

    /// <summary>Picks another cache folder, keeps the limit and recomputes the blocks.</summary>
    private async Task ChangeCacheDirectoryAsync()
    {
        var picked = await _dialogs.PickCacheDirectoryAsync(_owner.Settings.CacheDirectory);
        if (picked is null || _disposed || _isRunning) return;
        _owner.ApplyCacheSettings(Path.GetFullPath(picked), _owner.Settings.CacheLimitBytes);
        OnPropertyChanged(nameof(CacheDirectory));
        Refresh();
    }

    // ---- internals ----

    private ProjectExportRequest Request(Project project) =>
        new(project, _owner.Sources.Service, Targets.Select(t => t.ToTarget()).ToList())
        {
            ProjectFilePath = _owner.FilePath,
            Options = Options,
            Renderer = Renderer,
        };

    private ExportTargetViewModel NewTarget(ExportFormat format, int? longSide) =>
        new(Refresh, format, longSide, _owner.Project.ColorSpace);

    private string DefaultFolder()
    {
        if (_owner.FilePath is { } path && Path.GetDirectoryName(path) is { Length: > 0 } dir) return dir;
        var pictures = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures, Environment.SpecialFolderOption.DoNotVerify);
        return pictures.Length > 0 ? pictures : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    }

    private static string ErrorTextFor(Exception e) => ErrorTexts.Export(e);

    private void OnProgress(long run, double value)
    {
        if (run != _run || !_isRunning) return;
        Progress = Math.Clamp(Math.Max(_progress, value), 0, 1);
        StatusText = string.Format(CultureInfo.CurrentCulture, Localizer.Instance["Export_Status_Running"], _progress);
    }

    private void RefreshCommands()
    {
        OnPropertyChanged(nameof(CanExport));
        ExportCommand.Refresh();
        CancelCommand.Refresh();
        AddVersionCommand.Refresh();
        RemoveTargetCommand.Refresh();
        PickFolderCommand.Refresh();
        ChangeCacheDirectoryCommand.Refresh();
    }

    private void OnTargetsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        RemoveTargetCommand.Refresh();
        Refresh();
    }

    private void OnProjectChanged(object? sender, ProjectChangedEventArgs e)
    {
        if (e.Replaced)
        {
            if (!_folderChosen) SetField(ref _folder, DefaultFolder(), nameof(Folder));
            if (!_baseNameChosen) SetField(ref _baseName, _owner.DisplayName, nameof(BaseName));
        }
        Refresh();
    }

    private void OnOwnerPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(ProjectViewModel.FilePath):
                if (!_folderChosen) SetField(ref _folder, DefaultFolder(), nameof(Folder));
                if (!_baseNameChosen) SetField(ref _baseName, _owner.DisplayName, nameof(BaseName));
                Refresh();
                break;
            case nameof(ProjectViewModel.Settings):
                OnPropertyChanged(nameof(CacheDirectory));
                Refresh();
                break;
        }
    }

    private void OnSourcesPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SourcesViewModel.CacheStatus)) Refresh();
    }

    private void OnCultureChanged(object? sender, EventArgs e)
    {
        if (!_baseNameChosen) SetField(ref _baseName, _owner.DisplayName, nameof(BaseName));
        foreach (var t in Targets) t.RefreshTexts();
        Refresh();
        OnPropertyChanged(nameof(OverwriteWarning));
        if (_results.Count > 0) Results = [.. _results];
    }

    /// <summary>Cancels a running export and waits for it.</summary>
    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        _owner.ProjectChanged -= OnProjectChanged;
        _owner.PropertyChanged -= OnOwnerPropertyChanged;
        _owner.Sources.PropertyChanged -= OnSourcesPropertyChanged;
        Localizer.Instance.CultureChanged -= OnCultureChanged;
        Cancel();
        try
        {
            await _running.ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Outcome already reported, or irrelevant after disposal.
        }
    }

    /// <summary>Progress from the export threads; posts at most one update at a time to the UI thread.</summary>
    private sealed class UiProgress(ExportViewModel owner, long run) : IProgress<double>
    {
        private double _latest;
        private int _posted;

        public void Report(double value)
        {
            Volatile.Write(ref _latest, value);
            if (Interlocked.Exchange(ref _posted, 1) != 0) return;
            owner._ui.Post(_ =>
            {
                Volatile.Write(ref _posted, 0);
                owner.OnProgress(run, Volatile.Read(ref _latest));
            }, null);
        }
    }
}
