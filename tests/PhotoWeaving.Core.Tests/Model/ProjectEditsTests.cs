using CsCheck;
using PhotoWeaving.Core.Model;

namespace PhotoWeaving.Core.Tests.Model;

public class ProjectEditsTests
{
    [Fact]
    public void Random_edits_keep_the_model_consistent()
    {
        ModelGen.AnyOp.List[1, 120].Sample(ops =>
        {
            var p = ModelGen.InitialProject();
            foreach (var op in ops)
            {
                p = op.Apply(p);
                Assert.Empty(p.Validate());
            }
        }, iter: 300);
    }

    [Fact]
    public void Edits_do_not_mutate_their_input()
    {
        ModelGen.AnyOp.List[1, 60].Sample(ops =>
        {
            var p = ModelGen.InitialProject();
            for (var i = 0; i < ops.Count; i++)
            {
                var copy = ModelGen.ApplyAll(ModelGen.InitialProject(), ops.Take(i));
                ops[i].Apply(p);
                Assert.Equal(copy, p);
                p = ops[i].Apply(p);
            }
        }, iter: 100);
    }

    [Fact]
    public void Independently_built_equal_projects_are_equal_by_value()
    {
        Project Build()
        {
            var p = ModelGen.InitialProject();
            p = ProjectEdits.AddSource(p, 5000, 4000, new SourceFileRef("/a.jpg"), out var a);
            p = ProjectEdits.AddSource(p, 3000, 3000, new SourceFileRef("/b.jpg"), out var b);
            p = ProjectEdits.AddStripSet(p, out var s1);
            p = ProjectEdits.AddStripSet(p, out var s2);
            p = ProjectEdits.SetStripSetSources(p, s2, [b, a]);
            p = ProjectEdits.AddBezierStrip(p, new RelLength(0.01), b, out _);
            return ProjectEdits.SetPairPattern(p, new SetPair(s2, s1), WeavePattern.Satin5);
        }
        var x = Build();
        var y = Build();
        Assert.NotSame(x, y);
        Assert.NotSame(x.Sources, y.Sources);
        Assert.Equal(x, y);
        Assert.Equal(x.GetHashCode(), y.GetHashCode());
        Assert.NotEqual(x, ProjectEdits.MoveSourceBy(y, y.Sources[0].Id, new RelPoint(1e-12, 0)));
    }

    [Fact]
    public void Count_limits_are_enforced()
    {
        var p = ModelGen.InitialProject();
        for (var i = 0; i < ProjectLimits.MaxSources; i++)
            p = ProjectEdits.AddSource(p, 100, 100, new SourceFileRef($"/{i}"), out _);
        Assert.False(ProjectEdits.CanAddSource(p));
        Assert.Throws<InvalidOperationException>(() => ProjectEdits.AddSource(p, 100, 100, new SourceFileRef("/x"), out _));

        for (var i = 0; i < ProjectLimits.MaxStripSets; i++)
            p = ProjectEdits.AddStripSet(p, out _);
        Assert.Throws<InvalidOperationException>(() => ProjectEdits.AddStripSet(p, out _));

        for (var i = 0; i < ProjectLimits.MaxBezierStrips; i++)
            p = ProjectEdits.AddBezierStrip(p, new RelLength(0.01), null, out _);
        Assert.Throws<InvalidOperationException>(() => ProjectEdits.AddBezierStrip(p, new RelLength(0.01), null, out _));
        Assert.Empty(p.Validate());
    }

    [Fact]
    public void Ids_are_never_reused()
    {
        var p = ModelGen.InitialProject();
        p = ProjectEdits.AddSource(p, 100, 100, new SourceFileRef("/a"), out var a);
        p = ProjectEdits.RemoveSource(p, a);
        p = ProjectEdits.AddSource(p, 100, 100, new SourceFileRef("/b"), out var b);
        Assert.NotEqual(a, b);
        p = ProjectEdits.AddBezierStrip(p, new RelLength(0.01), b, out var s1);
        p = ProjectEdits.RemoveBezierStrip(p, s1);
        ProjectEdits.AddBezierStrip(p, new RelLength(0.01), b, out var s2);
        Assert.NotEqual(s1, s2);
    }

    [Fact]
    public void Removing_a_source_drops_its_references()
    {
        var p = ModelGen.InitialProject();
        p = ProjectEdits.AddSource(p, 100, 100, new SourceFileRef("/a"), out var a);
        p = ProjectEdits.AddSource(p, 100, 100, new SourceFileRef("/b"), out var b);
        p = ProjectEdits.AddStripSet(p, out var set);
        p = ProjectEdits.SetStripSetSources(p, set, [a, b, a]);
        p = ProjectEdits.AddBezierStrip(p, new RelLength(0.02), a, out var strip);
        p = ProjectEdits.RemoveSource(p, a);
        Assert.Equal([b], p.GetStripSet(set).SourceIds);
        Assert.Null(p.GetBezierStrip(strip).SourceId);
        Assert.Empty(p.Validate());
    }

    [Fact]
    public void Removing_sets_and_strips_drops_their_patterns_and_overrides()
    {
        var p = ModelGen.InitialProject();
        p = ProjectEdits.AddStripSet(p, out var s1);
        p = ProjectEdits.AddStripSet(p, out var s2);
        p = ProjectEdits.AddBezierStrip(p, new RelLength(0.02), null, out var bz);
        p = ProjectEdits.SetPairPattern(p, new SetPair(s1, s2), WeavePattern.Twill2x2);
        p = ProjectEdits.SetPairPattern(p, new SetPair(s1, StripSetId.BezierStrips), WeavePattern.Basket2x2);
        var setPair = new StripPair(new StripRef(s1, 0), new StripRef(s2, -3));
        var bezPair = new StripPair(new StripRef(s2, 1), StripRef.OfBezier(bz));
        p = p with
        {
            Overrides = new OverrideMap(
                p.Overrides.Entries.SetItem(setPair, new CrossingOverride(setPair.First, 1))
                    .SetItem(bezPair, new CrossingOverride(bezPair.Second, 2)), 3),
        };
        Assert.Empty(p.Validate());

        var noBezier = ProjectEdits.RemoveBezierStrip(p, bz);
        Assert.False(noBezier.Overrides.Entries.ContainsKey(bezPair));
        Assert.True(noBezier.Overrides.Entries.ContainsKey(setPair));

        var noS1 = ProjectEdits.RemoveStripSet(p, s1);
        Assert.Empty(noS1.PairPatterns);
        Assert.Equal([bezPair], noS1.Overrides.Entries.Keys);
        Assert.Empty(noS1.Validate());
    }

    [Fact]
    public void Invalid_values_are_rejected()
    {
        var p = ModelGen.InitialProject();
        p = ProjectEdits.AddSource(p, 100, 100, new SourceFileRef("/a"), out var a);
        p = ProjectEdits.AddStripSet(p, out var s);
        Assert.Throws<ArgumentException>(() => ProjectEdits.SetSourceTransform(p, a, SourceTransform.Default with { Scale = 0 }));
        Assert.Throws<ArgumentException>(() => ProjectEdits.SetSourceTransform(p, a, SourceTransform.Default with { RotationDeg = double.NaN }));
        Assert.Throws<ArgumentOutOfRangeException>(() => ProjectEdits.SetStripSetWidth(p, s, new RelLength(0)));
        Assert.Throws<ArgumentOutOfRangeException>(() => ProjectEdits.SetStripSetGap(p, s, new GapSettings(true, new RelLength(-1))));
        Assert.Throws<ArgumentException>(() => ProjectEdits.SetShadow(p, ShadowSettings.Default with { Opacity = 1.5 }));
        Assert.Throws<KeyNotFoundException>(() => ProjectEdits.SetStripSetSources(p, s, [new SourceId(42)]));
        Assert.Throws<ArgumentException>(() => new SetPair(s, s));
    }

    [Fact]
    public void Gap_switch_keeps_the_width()
    {
        var p = ProjectEdits.AddStripSet(ModelGen.InitialProject(), out var s);
        var gap = new GapSettings(true, new RelLength(0.01));
        p = ProjectEdits.SetStripSetGap(p, s, gap);
        p = ProjectEdits.SetStripSetGap(p, s, p.GetStripSet(s).Gap with { Enabled = false });
        Assert.Equal(0.01, p.GetStripSet(s).Gap.Width.Value);
        Assert.Equal(RelLength.Zero, p.GetStripSet(s).Gap.EffectiveWidth);
    }

    [Fact]
    public void Changing_canvas_keeps_relative_composition()
    {
        var p = ModelGen.InitialProject();
        p = ProjectEdits.AddSource(p, 4000, 3000, new SourceFileRef("/a"), out var a);
        var before = Framing.SourceToCanvas(p.Canvas, p.GetSource(a)).Apply(4000, 3000);
        p = ProjectEdits.SetCanvas(p, Canvas.TryCreate(8000, 6000).Canvas!);
        var after = Framing.SourceToCanvas(p.Canvas, p.GetSource(a)).Apply(4000, 3000);
        Assert.Equal(before.X * 2, after.X, 9);
        Assert.Equal(before.Y * 2, after.Y, 9);
    }
}
