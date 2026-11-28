using CsCheck;
using PhotoWeaving.Core.History;
using PhotoWeaving.Core.Model;

namespace PhotoWeaving.Core.Tests.Model;

/// <summary>Undo properties on random edit sequences, compared by value against an independent replay.</summary>
public class HistoryTests
{
    private static readonly Gen<List<Op>> OpSequence = ModelGen.AnyOp.List[1, 80];

    /// <summary>States after each effective edit, computed without the history (fresh instances, same values).</summary>
    private static List<Project> Replay(Project start, IEnumerable<Op> ops)
    {
        var states = new List<Project> { start };
        foreach (var op in ops)
        {
            var next = op.Apply(states[^1]);
            if (!next.Equals(states[^1]))
                states.Add(next);
        }
        return states;
    }

    [Fact]
    public void Undo_N_then_redo_N_restores_every_state_by_value()
    {
        OpSequence.Sample(ops =>
        {
            var history = new ProjectHistory(ModelGen.InitialProject());
            foreach (var op in ops)
                history.Apply(op.Apply);
            var expected = Replay(ModelGen.InitialProject(), ops);
            var n = expected.Count - 1;
            Assert.Equal(n, history.UndoCount);
            Assert.Equal(expected[n], history.Current);

            for (var i = n - 1; i >= 0; i--)
            {
                Assert.True(history.Undo());
                Assert.Equal(expected[i], history.Current);
                Assert.Equal(expected[i].GetHashCode(), history.Current.GetHashCode());
            }
            Assert.False(history.Undo());
            Assert.Equal(n, history.RedoCount);

            for (var i = 1; i <= n; i++)
            {
                Assert.True(history.Redo());
                Assert.Equal(expected[i], history.Current);
            }
            Assert.False(history.Redo());
            Assert.Equal(0, history.RedoCount);
        }, iter: 300);
    }

    private abstract record Cmd;
    private sealed record DoEdit(Op Op) : Cmd { public override string ToString() => Op.Name; }
    private sealed record DoUndo : Cmd { public override string ToString() => "Undo"; }
    private sealed record DoRedo : Cmd { public override string ToString() => "Redo"; }

    private static readonly Gen<Cmd> AnyCmd = Gen.Frequency(
        (3, ModelGen.AnyOp.Select(op => (Cmd)new DoEdit(op))),
        (1, Gen.Const((Cmd)new DoUndo())),
        (1, Gen.Const((Cmd)new DoRedo())));

    [Fact]
    public void Random_interleaving_of_edits_undo_and_redo_matches_reference_model()
    {
        AnyCmd.List[1, 120].Sample(cmds =>
        {
            var history = new ProjectHistory(ModelGen.InitialProject());
            // Reference: list of states with a cursor; edits truncate the redo tail.
            var states = new List<Project> { ModelGen.InitialProject() };
            var cursor = 0;
            foreach (var cmd in cmds)
            {
                switch (cmd)
                {
                    case DoEdit e:
                        var next = e.Op.Apply(states[cursor]);
                        var changed = history.Apply(e.Op.Apply);
                        Assert.Equal(!next.Equals(states[cursor]), changed);
                        if (changed)
                        {
                            states.RemoveRange(cursor + 1, states.Count - cursor - 1);
                            states.Add(next);
                            cursor++;
                        }
                        break;
                    case DoUndo:
                        Assert.Equal(cursor > 0, history.Undo());
                        if (cursor > 0) cursor--;
                        break;
                    case DoRedo:
                        Assert.Equal(cursor < states.Count - 1, history.Redo());
                        if (cursor < states.Count - 1) cursor++;
                        break;
                }
                Assert.Equal(states[cursor], history.Current);
                Assert.Equal(cursor, history.UndoCount);
                Assert.Equal(states.Count - 1 - cursor, history.RedoCount);
                Assert.Empty(history.Current.Validate());
            }
        }, iter: 300);
    }

    [Fact]
    public void Grouped_continuous_change_is_one_undo_step()
    {
        Gen.Select(OpSequence, OpSequence).Sample((before, drag) =>
        {
            var history = new ProjectHistory(ModelGen.InitialProject());
            foreach (var op in before) history.Apply(op.Apply);
            var start = history.Current;
            var stepsBefore = history.UndoCount;

            using (history.BeginGroup())
                foreach (var op in drag)
                    history.Apply(op.Apply);

            var end = ModelGen.ApplyAll(start, drag);
            Assert.Equal(end, history.Current);
            Assert.Equal(stepsBefore + (end.Equals(start) ? 0 : 1), history.UndoCount);
            if (!end.Equals(start))
            {
                history.Undo();
                Assert.Equal(start, history.Current);
                history.Redo();
                Assert.Equal(end, history.Current);
            }
        }, iter: 200);
    }

    [Fact]
    public void Cancelled_group_restores_start_and_records_nothing()
    {
        Gen.Select(OpSequence, OpSequence).Sample((before, drag) =>
        {
            var history = new ProjectHistory(ModelGen.InitialProject());
            foreach (var op in before) history.Apply(op.Apply);
            history.Undo();
            var start = history.Current;
            var (undo, redo) = (history.UndoCount, history.RedoCount);

            var group = history.BeginGroup();
            foreach (var op in drag) history.Apply(op.Apply);
            group.Cancel();

            Assert.Equal(start, history.Current);
            Assert.Equal((undo, redo), (history.UndoCount, history.RedoCount));
        }, iter: 200);
    }

    [Fact]
    public void Nested_groups_record_a_single_step()
    {
        var history = new ProjectHistory(ModelGen.InitialProject());
        using (history.BeginGroup())
        {
            history.Apply(p => ProjectEdits.AddSource(p, 100, 100, new SourceFileRef("/a"), out _));
            using (history.BeginGroup())
                history.Apply(p => ProjectEdits.AddStripSet(p, out _));
            Assert.Equal(0, history.UndoCount);
        }
        Assert.Equal(1, history.UndoCount);
        history.Undo();
        Assert.Equal(ModelGen.InitialProject(), history.Current);
    }

    [Fact]
    public void Undo_and_redo_are_refused_while_a_group_is_open()
    {
        var history = new ProjectHistory(ModelGen.InitialProject());
        history.Apply(p => ProjectEdits.AddStripSet(p, out _));
        using var group = history.BeginGroup();
        Assert.False(history.CanUndo);
        Assert.Throws<InvalidOperationException>(() => history.Undo());
        Assert.Throws<InvalidOperationException>(() => history.Redo());
    }

    [Fact]
    public void Groups_must_close_in_reverse_order()
    {
        var history = new ProjectHistory(ModelGen.InitialProject());
        var outer = history.BeginGroup();
        var inner = history.BeginGroup();
        Assert.Throws<InvalidOperationException>(() => outer.Commit());
        inner.Commit();
        outer.Commit();
        Assert.Throws<InvalidOperationException>(() => outer.Commit());
    }

    [Fact]
    public void Edit_equal_to_current_records_nothing_and_keeps_redo()
    {
        var history = new ProjectHistory(ModelGen.InitialProject());
        history.Apply(p => ProjectEdits.AddStripSet(p, out _));
        history.Apply(p => ProjectEdits.SetColorSpace(p, WorkingColorSpace.AdobeRgb));
        history.Undo();
        Assert.False(history.Apply(p => p with { }));
        Assert.False(history.Apply(p => ProjectEdits.SetColorSpace(p, WorkingColorSpace.Srgb)));
        Assert.Equal((1, 1), (history.UndoCount, history.RedoCount));
        Assert.True(history.Apply(p => ProjectEdits.SetBackground(p, p.Background with { IsTransparent = true })));
        Assert.Equal((2, 0), (history.UndoCount, history.RedoCount));
    }

    [Fact]
    public void Failing_edit_leaves_state_and_history_unchanged()
    {
        var history = new ProjectHistory(ModelGen.InitialProject());
        history.Apply(p => ProjectEdits.AddStripSet(p, out _));
        var before = history.Current;
        Assert.Throws<KeyNotFoundException>(() => history.Apply(p => ProjectEdits.RemoveSource(p, new SourceId(99))));
        Assert.Same(before, history.Current);
        Assert.Equal(1, history.UndoCount);
    }

    [Fact]
    public void Changed_event_fires_on_every_state_change()
    {
        var history = new ProjectHistory(ModelGen.InitialProject());
        var count = 0;
        history.Changed += (_, _) => count++;
        history.Apply(p => ProjectEdits.AddStripSet(p, out _));
        history.Apply(p => p with { });
        history.Undo();
        history.Redo();
        Assert.Equal(3, count);
    }

    [Fact]
    public void Undo_is_unbounded()
    {
        var history = new ProjectHistory(ModelGen.InitialProject());
        history.Apply(p => ProjectEdits.AddSource(p, 1000, 1000, new SourceFileRef("/a"), out _));
        var id = history.Current.Sources[0].Id;
        const int steps = 20_000;
        for (var i = 0; i < steps; i++)
            history.Apply(p => ProjectEdits.MoveSourceBy(p, id, new RelPoint(1e-5, 0)));
        Assert.Equal(steps + 1, history.UndoCount);
        while (history.Undo()) { }
        Assert.Equal(ModelGen.InitialProject(), history.Current);
    }
}
