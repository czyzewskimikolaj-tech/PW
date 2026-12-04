using PhotoWeaving.Core.Model;

namespace PhotoWeaving.Core.Tests.Model;

/// <summary>Limit of blur + offset as the UI reports it (same formula as the renderers).</summary>
public class ShadowLimitsTests
{
    [Fact]
    public void Factor_scales_blur_and_offset_to_the_limit()
    {
        var s = new ShadowSettings(true, new RelLength(0.01), 0.5, new RelLength(0.03), new RelLength(0.04));
        Assert.Equal(0.06, s.Reach.Value, 12);
        Assert.Equal(1, s.LimitFactor(new RelLength(0.07)));
        Assert.Equal(0.5, s.LimitFactor(new RelLength(0.03)), 12);
        Assert.Equal(0, s.LimitFactor(RelLength.Zero));
        Assert.Equal(1, (s with { Blur = RelLength.Zero, OffsetX = RelLength.Zero, OffsetY = RelLength.Zero }).LimitFactor(RelLength.Zero));
    }

    [Fact]
    public void Clamps_name_sets_over_half_the_pitch_and_bezier_strips_over_half_the_width()
    {
        var p = ProjectEdits.AddStripSet(ModelGen.InitialProject(), out var wide);
        p = ProjectEdits.AddStripSet(p, out var narrow);
        p = ProjectEdits.SetStripSetWidth(p, wide, new RelLength(0.1));
        p = ProjectEdits.SetStripSetWidth(p, narrow, new RelLength(0.02));
        p = ProjectEdits.SetStripSetGap(p, narrow, new GapSettings(true, new RelLength(0.02)));
        p = ProjectEdits.AddBezierStrip(p, new RelLength(0.04), null, out _);
        p = ProjectEdits.AddBezierStrip(p, new RelLength(0.01), null, out _);
        // Reach 0.025: wide set limit 0.05, narrow set limit 0.02 (pitch 0.04), Bézier limits 0.02 and 0.005.
        p = ProjectEdits.SetShadow(p, new ShadowSettings(false, new RelLength(0.005), 0.5, new RelLength(0.012), new RelLength(0.016)));

        var clamps = ShadowLimits.Clamps(p);

        Assert.Equal([narrow, StripSetId.BezierStrips], clamps.Select(c => c.Set));
        Assert.Equal(0.8, clamps[0].Factor, 12);
        Assert.Equal(0.2, clamps[1].Factor, 12);
        Assert.Empty(ShadowLimits.Clamps(ProjectEdits.SetShadow(p, p.Shadow with { Blur = RelLength.Zero, OffsetX = RelLength.Zero, OffsetY = RelLength.Zero })));

        // Casters whose own switch is off are not reported; the Bézier entry takes the smallest factor of the casting strips.
        var narrowOff = ProjectEdits.SetStripSetCastsShadow(p, narrow, false);
        narrowOff = ProjectEdits.SetBezierStripCastsShadow(narrowOff, narrowOff.BezierStrips[1].Id, false);
        var rest = ShadowLimits.Clamps(narrowOff);
        Assert.Equal([StripSetId.BezierStrips], rest.Select(c => c.Set));
        Assert.Equal(0.8, rest[0].Factor, 12);
    }
}
