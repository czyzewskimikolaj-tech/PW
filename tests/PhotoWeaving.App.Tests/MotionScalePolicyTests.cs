using PhotoWeaving.App.CanvasView;

namespace PhotoWeaving.App.Tests;

public class MotionScalePolicyTests
{
    [Fact]
    public void Slow_frames_lower_the_scale_and_fast_frames_raise_it_back_to_the_base()
    {
        var policy = new MotionScalePolicy();
        Assert.Equal(1.0, policy.Current);
        policy.Begin(stripSets: 3);
        Assert.Equal(0.7, policy.Current, 12);

        Assert.False(policy.OnFrame(9, 0.7, 3));
        Assert.True(policy.OnFrame(44, 0.7, 3));
        Assert.Equal(0.7 * MotionScalePolicy.MaxStepDown, policy.Current, 9); // √(11/44) · 0.95 < 0.7: capped step
        var lowered = policy.Current;
        Assert.False(policy.OnFrame(44, 0.7, 3), "a frame at a stale scale is ignored");

        for (var i = 0; i < 100; i++) policy.OnFrame(200, policy.Current, 3);
        Assert.Equal(MotionScalePolicy.MinScale, policy.Current, 12);

        policy.End();
        Assert.Equal(1.0, policy.Current);
        policy.Begin(3);
        Assert.Equal(MotionScalePolicy.MinScale, policy.Current, 12); // carried over to the next gesture
        for (var i = 0; i < 1000; i++) policy.OnFrame(2, policy.Current, 3);
        Assert.Equal(0.7, policy.Current, 12);
        Assert.True(lowered < 0.7);
    }

    [Fact]
    public void Four_sets_start_at_half_scale_and_frames_at_rest_change_nothing()
    {
        var policy = new MotionScalePolicy();
        Assert.False(policy.OnFrame(500, 1.0, 4));
        Assert.Equal(1.0, policy.Current);
        policy.Begin(4);
        Assert.Equal(0.5, policy.Current, 12);
        Assert.Equal(0.5, MotionScalePolicy.BaseScale(4));
        Assert.Equal(0.7, MotionScalePolicy.BaseScale(2));
    }
}
