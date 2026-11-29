using PhotoWeaving.Core.Model;

namespace PhotoWeaving.Core.Files;

/// <summary>Result of <see cref="Autosave.Tick"/>.</summary>
public enum AutosaveOutcome
{
    /// <summary>The project equals the last saved or autosaved state; nothing written.</summary>
    NoChanges,
    /// <summary>Unsaved changes, but less than <see cref="Autosave.Interval"/> since the last save or autosave.</summary>
    NotDue,
    /// <summary>The recovery file was written (<see cref="Autosave.LastRecoveryPath"/>).</summary>
    Written,
    /// <summary>The project returned to the saved state (e.g. undo); the recovery files this instance wrote were deleted.</summary>
    Removed,
    /// <summary>The recovery file could not be written; <see cref="Autosave.LastError"/> says why. Retried after the interval.</summary>
    Failed,
}

/// <summary>
/// Autosave logic: every <see cref="Interval"/> (60 s) the current project is written to a recovery file,
/// only when it has unsaved changes. The caller (UI timer) calls <see cref="Tick"/> at any rate; time comes from the
/// injected <see cref="TimeProvider"/>. Writes are atomic, by the same code as <see cref="ProjectFile.Save"/>.
/// Only recovery files written by this instance (or adopted after recovery) are ever deleted. Not thread-safe.
/// </summary>
public sealed class Autosave
{
    public static readonly TimeSpan DefaultInterval = TimeSpan.FromSeconds(60);

    private static readonly StringComparer PathComparer =
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private readonly TimeProvider _clock;
    private readonly string _recoveryDirectory;
    private readonly HashSet<string> _owned = new(PathComparer);
    private Project? _saved;
    private Project? _autosaved;
    private DateTimeOffset _last;

    /// <param name="recoveryDirectory">Where all recovery files go; created when needed.</param>
    /// <param name="session">Names the untitled recovery file; one per application session.</param>
    public Autosave(TimeProvider clock, string recoveryDirectory, Guid? session = null, TimeSpan? interval = null)
    {
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        ArgumentException.ThrowIfNullOrWhiteSpace(recoveryDirectory);
        _recoveryDirectory = Path.GetFullPath(recoveryDirectory);
        Session = session ?? Guid.NewGuid();
        Interval = interval ?? DefaultInterval;
        if (Interval <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(interval));
        _last = _clock.GetUtcNow();
    }

    public TimeSpan Interval { get; }
    public Guid Session { get; }
    /// <summary>Full path of the project file, or null for a project that was never saved.</summary>
    public string? ProjectPath { get; private set; }
    public string? LastRecoveryPath { get; private set; }
    public Exception? LastError { get; private set; }
    /// <summary>Recovery files this instance wrote or adopted and has not deleted yet.</summary>
    public IReadOnlyCollection<string> OwnedRecoveryFiles => _owned;

    /// <summary>
    /// Starts tracking after New, Open or accepting a recovery file. <paramref name="saved"/> is the state on disk
    /// (null: nothing saved, every state is unsaved). <paramref name="adoptedRecoveryPath"/>: the recovery file just
    /// opened; it is deleted by the next successful <see cref="Save"/>. Files owned before are kept, not deleted.
    /// </summary>
    public void Reset(Project? saved, string? projectPath, string? adoptedRecoveryPath = null)
    {
        _owned.Clear();
        if (adoptedRecoveryPath is not null) _owned.Add(Path.GetFullPath(adoptedRecoveryPath));
        _saved = saved;
        _autosaved = null;
        ProjectPath = projectPath is null ? null : Path.GetFullPath(projectPath);
        LastRecoveryPath = null;
        LastError = null;
        _last = _clock.GetUtcNow();
    }

    public bool HasUnsavedChanges(Project current) => !Same(current, _saved);

    public AutosaveOutcome Tick(Project current)
    {
        ArgumentNullException.ThrowIfNull(current);
        if (Same(current, _saved))
        {
            if (_owned.Count == 0) return AutosaveOutcome.NoChanges;
            DeleteOwned();
            _autosaved = null;
            return AutosaveOutcome.Removed;
        }
        if (Same(current, _autosaved)) return AutosaveOutcome.NoChanges;

        var now = _clock.GetUtcNow();
        if (now - _last < Interval) return AutosaveOutcome.NotDue;
        _last = now;
        return Write(current);
    }

    /// <summary>
    /// Writes the recovery file now when <paramref name="current"/> has unsaved changes not yet written, without waiting for
    /// <see cref="Interval"/> (e.g. before the application ends after an unexpected error). Never deletes files.
    /// </summary>
    public AutosaveOutcome Flush(Project current)
    {
        ArgumentNullException.ThrowIfNull(current);
        if (Same(current, _saved) || Same(current, _autosaved)) return AutosaveOutcome.NoChanges;
        _last = _clock.GetUtcNow();
        return Write(current);
    }

    private AutosaveOutcome Write(Project current)
    {
        var (path, baseDirectory) = Target();
        try
        {
            Directory.CreateDirectory(_recoveryDirectory);
            ProjectFile.Save(current, path, baseDirectory);
        }
        catch (Exception e) when (e is ProjectFileException or IOException or UnauthorizedAccessException)
        {
            LastError = e;
            return AutosaveOutcome.Failed;
        }
        _owned.Add(path);
        _autosaved = current;
        LastRecoveryPath = path;
        LastError = null;
        return AutosaveOutcome.Written;
    }

    /// <summary>
    /// "Zapisz": saves <paramref name="current"/> to <paramref name="path"/> with <see cref="ProjectFile.Save"/>; after
    /// success deletes the owned recovery files. On failure throws and keeps everything as it was.
    /// </summary>
    /// <exception cref="ProjectFileException">The save failed.</exception>
    public void Save(Project current, string path)
    {
        ArgumentNullException.ThrowIfNull(current);
        ProjectFile.Save(current, path);
        DeleteOwned();
        _saved = current;
        _autosaved = null;
        ProjectPath = Path.GetFullPath(path);
        _last = _clock.GetUtcNow();
    }

    /// <summary>Deletes the owned recovery files (e.g. closing with "do not save").</summary>
    public void DiscardRecovery()
    {
        DeleteOwned();
        _autosaved = null;
    }

    /// <summary>Recovery file path and the folder relative source paths are written against.</summary>
    private (string Path, string BaseDirectory) Target() => ProjectPath is null
        ? (Recovery.UntitledPath(_recoveryDirectory, Session), _recoveryDirectory)
        : (Recovery.PathFor(_recoveryDirectory, ProjectPath), Path.GetDirectoryName(ProjectPath)!);

    private void DeleteOwned()
    {
        foreach (var path in _owned) AtomicFile.TryDelete(path);
        _owned.RemoveWhere(p => !File.Exists(p));
    }

    private static bool Same(Project a, Project? b) => ReferenceEquals(a, b) || (b is not null && a.Equals(b));
}
