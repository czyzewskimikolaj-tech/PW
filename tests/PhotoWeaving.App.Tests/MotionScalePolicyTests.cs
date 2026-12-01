using PhotoWeaving.App.CanvasView;

namespace PhotoWeaving.App.Tests;

public class MotionScalePolicyTests
{
    private static int Feed(MotionScalePolicy policy, double frameMs, int frames)
    {
        var changes = 0;
        for (var i = 0; i < frames; i++)
            if (policy.OnFrame(frameMs, policy.Current)) changes++;
        return changes;
    }

    [Theory]
    [InlineData(2, 0.7)]
    [InlineData(3, 0.7)]
    [InlineData(4, 0.5)]
    [InlineData(6, 0.5)]
    public void Slow_frames_never_take_the_scale_below_the_minimum(int sets, double minimum)
    {
        var policy = new MotionScalePolicy();
        Assert.Equal(1.0, policy.Current);
        policy.Begin(sets);
        Assert.Equal(minimum, policy.Current, 12);
        Assert.Equal(minimum, MotionScalePolicy.MinimumScale(sets));

        Assert.Equal(0, Feed(policy, 200, 500));
        Assert.Equal(minimum, policy.Current, 12);
    }

    [Fact]
    public void A_single_slow_frame_does_not_lower_the_scale()
    {
        var policy = new MotionScalePolicy();
        policy.Begin(2);
        Feed(policy, 5, MotionScalePolicy.FastFramesToStepUp * 3);
        var raised = policy.Current;
        Assert.True(raised > 0.7);

        // isolated spikes between normal frames (first frame of a gesture, newly built cells)
        for (var i = 0; i < 20; i++)
        {
            Assert.False(policy.OnFrame(60, policy.Current));
            Assert.False(policy.OnFrame(9, policy.Current));
        }
        Assert.Equal(raised, policy.Current, 12);

        // two slow frames in a row are not enough either; the third lowers the scale
        Assert.False(policy.OnFrame(30, policy.Current));
        Assert.False(policy.OnFrame(30, policy.Current));
        Assert.True(policy.OnFrame(30, policy.Current));
        Assert.True(policy.Current < raised);
        Assert.True(policy.Current >= 0.7);
    }

    [Fact]
    public void Fast_frames_raise_the_scale_step_by_step_up_to_full()
    {
        var policy = new MotionScalePolicy();
        policy.Begin(3);
        Assert.Equal(0, Feed(policy, 5, MotionScalePolicy.FastFramesToStepUp - 1));
        Assert.Equal(0.7, policy.Current, 12);
        Assert.True(policy.OnFrame(5, policy.Current));
        Assert.Equal(0.7 * MotionScalePolicy.StepUp, policy.Current, 12);

        Feed(policy, 5, 500);
        Assert.Equal(MotionScalePolicy.MaxMotionScale, policy.Current, 12);
    }

    [Fact]
    public void Frames_near_the_target_hold_the_scale()
    {
        // 9 ms at 0.7 would be ~11.9 ms one step up: over the target, so no step up; under it, so no step down
        var policy = new MotionScalePolicy();
        policy.Begin(2);
        Assert.Equal(0, Feed(policy, 9, 500));
        Assert.Equal(0.7, policy.Current, 12);

        // 8 ms at 0.7 predicts ~10.6 ms one step up: allowed
        Feed(policy, 8, MotionScalePolicy.FastFramesToStepUp);
        Assert.Equal(0.7 * MotionScalePolicy.StepUp, policy.Current, 12);
    }

    [Fact]
    public void A_fast_run_interrupted_by_a_slow_frame_starts_over()
    {
        var policy = new MotionScalePolicy();
        policy.Begin(2);
        Feed(policy, 5, MotionScalePolicy.FastFramesToStepUp - 1);
        Assert.False(policy.OnFrame(20, policy.Current));
        Assert.Equal(0, Feed(policy, 5, MotionScalePolicy.FastFramesToStepUp - 1));
        Assert.True(policy.OnFrame(5, policy.Current));
    }

    [Fact]
    public void Each_gesture_starts_again_at_the_minimum()
    {
        var policy = new MotionScalePolicy();
        policy.Begin(2);
        Feed(policy, 4, 200);
        Assert.Equal(1.0, policy.Current, 12);
        policy.End();
        Assert.Equal(1.0, policy.Current);
        Assert.False(policy.InMotion);

        policy.Begin(2);
        Assert.Equal(0.7, policy.Current, 12);
        Feed(policy, 200, 50);
        Assert.Equal(0.7, policy.Current, 12);
        policy.End();
        policy.Begin(4);
        Assert.Equal(0.5, policy.Current, 12);
    }

    [Fact]
    public void Scene_changes_during_a_gesture_keep_the_scale_and_the_frame_runs()
    {
        var policy = new MotionScalePolicy();
        policy.Begin(3);
        for (var i = 0; i < MotionScalePolicy.FastFramesToStepUp - 1; i++)
        {
            policy.OnFrame(5, policy.Current);
            Assert.False(policy.SetStripSets(3));
        }
        Assert.True(policy.OnFrame(5, policy.Current));
        var raised = policy.Current;

        Assert.False(policy.SetStripSets(4));
        Assert.Equal(raised, policy.Current, 12);
        Feed(policy, 100, 30);
        Assert.Equal(0.5, policy.Current, 12);

        Assert.True(policy.SetStripSets(2));
        Assert.Equal(0.7, policy.Current, 12);
    }

    [Fact]
    public void Frames_at_rest_or_at_a_stale_scale_change_nothing()
    {
        var policy = new MotionScalePolicy();
        Assert.False(policy.OnFrame(500, 1.0));
        Assert.False(policy.SetStripSets(4));
        Assert.Equal(1.0, policy.Current);

        policy.Begin(2);
        Feed(policy, 5, MotionScalePolicy.FastFramesToStepUp);
        Assert.Equal(0.7 * MotionScalePolicy.StepUp, policy.Current, 12);
        for (var i = 0; i < 10; i++) Assert.False(policy.OnFrame(100, 0.7));
        Assert.False(policy.OnFrame(double.NaN, policy.Current));
        Assert.Equal(0.7 * MotionScalePolicy.StepUp, policy.Current, 12);
    }
}
