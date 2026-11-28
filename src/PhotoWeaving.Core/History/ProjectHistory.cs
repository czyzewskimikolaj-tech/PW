using PhotoWeaving.Core.Model;

namespace PhotoWeaving.Core.History;

/// <summary>
/// Undo/redo without a limit within a session over immutable <see cref="Project"/> snapshots.
/// <see cref="Current"/> changes only through <see cref="Apply(Func{Project, Project})"/>, <see cref="Undo"/>,
/// <see cref="Redo"/> and groups, so every model change is undoable. Snapshots share unchanged parts structurally.
/// A continuous change (e.g. a drag) is wrapped in <see cref="BeginGroup"/> and becomes one undo step.
/// Not thread-safe: use from the UI thread; other threads may read <see cref="Current"/> snapshots.
/// </summary>
public sealed class ProjectHistory
{
    private readonly List<Project> _undo = [];
    private readonly List<Project> _redo = [];
    private readonly Stack<Project> _groupStarts = new();
    private Project _current;

    public ProjectHistory(Project initial) => _current = initial ?? throw new ArgumentNullException(nameof(initial));

    public Project Current => _current;
    public int UndoCount => _undo.Count;
    public int RedoCount => _redo.Count;
    public bool CanUndo => _undo.Count > 0 && !IsGroupOpen;
    public bool CanRedo => _redo.Count > 0 && !IsGroupOpen;
    public bool IsGroupOpen => _groupStarts.Count > 0;

    /// <summary>Raised after <see cref="Current"/> changes.</summary>
    public event EventHandler? Changed;

    /// <summary>
    /// Applies an edit. A result equal to <see cref="Current"/> records nothing. Returns whether the state changed.
    /// If the edit throws, the state stays unchanged.
    /// </summary>
    public bool Apply(Func<Project, Project> edit)
    {
        ArgumentNullException.ThrowIfNull(edit);
        return Apply(edit(_current));
    }

    /// <inheritdoc cref="Apply(Func{Project, Project})"/>
    public bool Apply(Project next)
    {
        ArgumentNullException.ThrowIfNull(next);
        if (next.Equals(_current))
            return false;
        if (!IsGroupOpen)
        {
            _undo.Add(_current);
            _redo.Clear();
        }
        SetCurrent(next);
        return true;
    }

    public bool Undo()
    {
        ThrowIfGroupOpen();
        if (_undo.Count == 0) return false;
        _redo.Add(_current);
        SetCurrent(Pop(_undo));
        return true;
    }

    public bool Redo()
    {
        ThrowIfGroupOpen();
        if (_redo.Count == 0) return false;
        _undo.Add(_current);
        SetCurrent(Pop(_redo));
        return true;
    }

    /// <summary>
    /// Starts a group: all changes until the group is committed form one undo step (none if the state ends equal to the start).
    /// Groups nest; only the outermost one records a step. Dispose commits.
    /// </summary>
    public EditGroup BeginGroup()
    {
        _groupStarts.Push(_current);
        return new EditGroup(this, _groupStarts.Count);
    }

    /// <summary>Drops the whole history and starts from <paramref name="project"/> (e.g. after opening a file).</summary>
    public void Reset(Project project)
    {
        ArgumentNullException.ThrowIfNull(project);
        ThrowIfGroupOpen();
        _undo.Clear();
        _redo.Clear();
        SetCurrent(project);
    }

    internal void EndGroup(int depth, bool cancel)
    {
        if (_groupStarts.Count != depth)
            throw new InvalidOperationException("Edit groups must be closed in reverse order of opening.");
        var start = _groupStarts.Pop();
        if (cancel)
        {
            SetCurrent(start);
            return;
        }
        if (!IsGroupOpen && !start.Equals(_current))
        {
            _undo.Add(start);
            _redo.Clear();
        }
    }

    private void SetCurrent(Project next)
    {
        if (ReferenceEquals(next, _current)) return;
        _current = next;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private void ThrowIfGroupOpen()
    {
        if (IsGroupOpen) throw new InvalidOperationException("Close the open edit group first.");
    }

    private static Project Pop(List<Project> list)
    {
        var last = list[^1];
        list.RemoveAt(list.Count - 1);
        return last;
    }
}

/// <summary>Open group of <see cref="ProjectHistory"/>. <see cref="Commit"/> or <see cref="Dispose"/> closes it; <see cref="Cancel"/> restores the start state.</summary>
public sealed class EditGroup : IDisposable
{
    private readonly ProjectHistory _history;
    private readonly int _depth;
    private bool _closed;

    internal EditGroup(ProjectHistory history, int depth)
    {
        _history = history;
        _depth = depth;
    }

    public void Commit() => Close(cancel: false);

    /// <summary>Restores the state from the start of this group (e.g. Esc during a drag); records nothing.</summary>
    public void Cancel() => Close(cancel: true);

    public void Dispose()
    {
        if (!_closed) Close(cancel: false);
    }

    private void Close(bool cancel)
    {
        if (_closed) throw new InvalidOperationException("Edit group already closed.");
        _history.EndGroup(_depth, cancel);
        _closed = true;
    }
}
