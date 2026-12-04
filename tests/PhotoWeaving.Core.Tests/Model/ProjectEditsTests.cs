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
    public void Shadow_switches_default_to_on_and_change_only_their_own_set_or_strip()
    {
        var p = ProjectEdits.AddStripSet(ModelGen.InitialProject(), out var a);
        p = ProjectEdits.AddStripSet(p, out var b);
        p = ProjectEdits.AddBezierStrip(p, new RelLength(0.04), null, out var c);
        p = ProjectEdits.AddBezierStrip(p, new RelLength(0.04), null, out var d);
        Assert.All(p.StripSets, s => Assert.True(s.CastsShadow));
        Assert.All(p.BezierStrips, s => Assert.True(s.CastsShadow));

        var q = ProjectEdits.SetStripSetCastsShadow(p, b, false);
        q = ProjectEdits.SetBezierStripCastsShadow(q, d, false);
        Assert.True(q.GetStripSet(a).CastsShadow);
        Assert.False(q.GetStripSet(b).CastsShadow);
        Assert.True(q.GetBezierStrip(c).CastsShadow);
        Assert.False(q.GetBezierStrip(d).CastsShadow);
        Assert.Equal(p.Shadow, q.Shadow);
        Assert.NotEqual(p, q);
        Assert.Equal(p, ProjectEdits.SetBezierStripCastsShadow(ProjectEdits.SetStripSetCastsShadow(q, b, true), d, true));
        Assert.Empty(q.Validate());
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

    [Fact]
    public void A_new_set_takes_the_smallest_free_number_and_keeps_it_through_reorder_and_removal()
    {
        var p = ModelGen.InitialProject();
        p = ProjectEdits.AddStripSet(p, out var a);
        p = ProjectEdits.AddStripSet(p, out var b);
        p = ProjectEdits.AddStripSet(p, out var c);
        Assert.Equal([1, 2, 3], p.StripSets.Select(s => s.Number));

        p = p with { StripSets = p.StripSets.RemoveAt(0).Insert(2, p.GetStripSet(a)) };
        Assert.Equal([2, 3, 1], p.StripSets.Select(s => s.Number));

        p = ProjectEdits.RemoveStripSet(p, b);
        Assert.Equal([3, 1], p.StripSets.Select(s => s.Number));
        p = ProjectEdits.AddStripSet(p, out var d);
        Assert.Equal(2, p.GetStripSet(d).Number);
        Assert.Equal(1, p.GetStripSet(a).Number);
        Assert.Equal(3, p.GetStripSet(c).Number);
        Assert.Empty(p.Validate());
    }

    [Fact]
    public void Rename_sets_a_valid_name_and_null_restores_the_default()
    {
        var p = ProjectEdits.AddStripSet(ModelGen.InitialProject(), out var a);
        Assert.Null(p.GetStripSet(a).Name);
        p = ProjectEdits.RenameStripSet(p, a, "Tło ż");
        Assert.Equal("Tło ż", p.GetStripSet(a).Name);
        Assert.Equal(1, p.GetStripSet(a).Number);
        Assert.Empty(p.Validate());
        Assert.Null(ProjectEdits.RenameStripSet(p, a, null).GetStripSet(a).Name);
        foreach (var bad in new[] { "", " ", " x", "x ", new string('x', StripSet.MaxNameLength + 1) })
            Assert.Throws<ArgumentException>(() => ProjectEdits.RenameStripSet(p, a, bad));
    }

    [Fact]
    public void Validate_rejects_duplicate_and_non_positive_set_numbers()
    {
        var p = ProjectEdits.AddStripSet(ModelGen.InitialProject(), out var a);
        p = ProjectEdits.AddStripSet(p, out var b);
        var dup = p with { StripSets = p.StripSets.SetItem(1, p.GetStripSet(b) with { Number = 1 }) };
        Assert.Contains("Duplicate strip set numbers.", dup.Validate());
        var zero = p with { StripSets = p.StripSets.SetItem(0, p.GetStripSet(a) with { Number = 0 }) };
        Assert.Contains(zero.Validate(), e => e.Contains("number below 1"));
    }

    [Fact]
    public void Validate_reports_invalid_geometry_once_without_a_strip_count_error()
    {
        var p = ProjectEdits.AddStripSet(ModelGen.InitialProject(), out var a);
        var bad = p with { StripSets = p.StripSets.SetItem(0, p.GetStripSet(a) with { Geometry = new StraightGeometry(double.NaN, new RelLength(0)) }) };
        var errors = bad.Validate();
        Assert.Equal([$"{a}: invalid geometry."], errors);

        var badAndNamed = bad with { StripSets = bad.StripSets.SetItem(0, bad.GetStripSet(a) with { Name = "x " }) };
        Assert.Equal([$"{a}: invalid name.", $"{a}: invalid geometry."], badAndNamed.Validate());
    }

    [Fact]
    public void Validate_rejects_untrimmed_too_long_and_malformed_names()
    {
        var p = ProjectEdits.AddStripSet(ModelGen.InitialProject(), out var a);
        Assert.True(StripSet.IsValidName(new string('x', StripSet.MaxNameLength)));
        Assert.True(StripSet.IsValidName(new string('x', StripSet.MaxNameLength - 2) + "\U0001F600"));
        var loneHigh = new string('x', StripSet.MaxNameLength - 1) + "\uD83D";
        foreach (var bad in new[] { "x ", " x", "", new string('x', StripSet.MaxNameLength + 1), loneHigh, "a\uDE00b" })
        {
            Assert.False(StripSet.IsValidName(bad));
            var named = p with { StripSets = p.StripSets.SetItem(0, p.GetStripSet(a) with { Name = bad }) };
            Assert.Equal([$"{a}: invalid name."], named.Validate());
        }
    }

    private static Project WithSources(int count, out SourceId[] ids)
    {
        var p = ModelGen.InitialProject();
        ids = new SourceId[count];
        for (var i = 0; i < count; i++)
            p = ProjectEdits.AddSource(p, 100, 100, new SourceFileRef($"/{i}.jpg"), out ids[i]);
        return p;
    }

    [Fact]
    public void New_sets_take_the_sources_in_turn()
    {
        var p = WithSources(3, out var ids);
        for (var i = 0; i < 4; i++)
            p = ProjectEdits.AddStripSet(p, out _);
        Assert.Equal([ids[0], ids[1], ids[2], ids[0]], p.StripSets.Select(s => Assert.Single(s.SourceIds)));
    }

    [Fact]
    public void Two_imported_photos_get_a_straight_weave_at_0_and_90_degrees()
    {
        var p = WithSources(2, out var ids);
        var woven = ProjectEdits.WeaveImported(p, ids);
        Assert.Equal(2, woven.StripSets.Count);
        Assert.Equal([0.0, 90.0], woven.StripSets.Select(s => Assert.IsType<StraightGeometry>(s.Geometry).AngleDeg));
        Assert.Equal([ids[0], ids[1]], woven.StripSets.Select(s => Assert.Single(s.SourceIds)));
        Assert.Empty(woven.PairPatterns);
        Assert.Empty(woven.Validate());
    }

    [Fact]
    public void A_second_photo_added_later_also_starts_the_weave()
    {
        var p = WithSources(2, out var ids);
        var woven = ProjectEdits.WeaveImported(p, [ids[1]]);
        Assert.Equal([ids[0], ids[1]], woven.StripSets.Select(s => Assert.Single(s.SourceIds)));
    }

    [Fact]
    public void One_photo_or_existing_strips_get_no_starting_sets()
    {
        var one = WithSources(1, out var single);
        Assert.Same(one, ProjectEdits.WeaveImported(one, single));

        var p = WithSources(2, out var ids);
        p = ProjectEdits.AddBezierStrip(p, new RelLength(0.01), ids[0], out _);
        Assert.Same(p, ProjectEdits.WeaveImported(p, ids));

        var q = WithSources(2, out ids);
        q = ProjectEdits.AddStripSet(q, out _);
        Assert.Same(q, ProjectEdits.WeaveImported(q, ids));
    }

    [Fact]
    public void Sets_without_sources_get_the_imported_photos_in_turn()
    {
        var p = ModelGen.InitialProject();
        p = ProjectEdits.AddStripSet(p, out var s1);
        p = ProjectEdits.AddStripSet(p, out var s2);
        p = ProjectEdits.AddStripSet(p, out var s3);
        p = ProjectEdits.AddSource(p, 100, 100, new SourceFileRef("/a.jpg"), out var a);
        p = ProjectEdits.SetStripSetSources(p, s2, [a]);
        p = ProjectEdits.AddSource(p, 100, 100, new SourceFileRef("/b.jpg"), out var b);
        p = ProjectEdits.AddSource(p, 100, 100, new SourceFileRef("/c.jpg"), out var c);
        var woven = ProjectEdits.WeaveImported(p, [b, c]);
        Assert.Equal([b], woven.GetStripSet(s1).SourceIds);
        Assert.Equal([a], woven.GetStripSet(s2).SourceIds);
        Assert.Equal([c], woven.GetStripSet(s3).SourceIds);
        Assert.Equal(3, woven.StripSets.Count);
    }
}
