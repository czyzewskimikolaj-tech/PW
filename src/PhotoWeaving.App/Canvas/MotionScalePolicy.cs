namespace PhotoWeaving.App.CanvasView;

/// <summary>
/// Render scale of the canvas preview: 1.0 at rest. Every gesture starts at the minimum motion scale (0.7, 0.5 from
/// 4 strip sets) and never goes below it. A run of frames fast enough that the next step up still meets
/// <see cref="TargetFrameMs"/> raises the scale one step (up to <see cref="MaxMotionScale"/>); a run of frames over the
/// target lowers it again, so a single slow frame (the first frame of a gesture, newly built cells) changes nothing.
/// Not thread-safe (UI thread).
/// </summary>
public sealed class MotionScalePolicy
{
    /// <summary>Auxiliary target: 60 FPS.</summary>
    public const double TargetFrameMs = 11;

    public const double MotionScale = 0.7;
    public const double MotionScaleFourSets = 0.5;
    public const double MaxMotionScale = 1.0;

    /// <summary>Consecutive frames over the target before one step down.</summary>
    public const int SlowFramesToStepDown = 3;

    /// <summary>Largest single step down; pixel cost ~ scale², so the step aims at √(target / frame).</summary>
    public const double MaxStepDown = 0.7;

    /// <summary>Consecutive frames whose time, scaled by <see cref="StepUp"/>², stays within the target before one step up.</summary>
    public const int FastFramesToStepUp = 10;

    public const double StepUp = 1.15;

    private int _stripSets;
    private int _slowFrames;
    private int _fastFrames;

    /// <summary>Scale to render the next frame at.</summary>
    public double Current { get; private set; } = 1.0;

    public bool InMotion { get; private set; }

    public static double MinimumScale(int stripSets) => stripSets >= 4 ? MotionScaleFourSets : MotionScale;

    public void Begin(int stripSets)
    {
        InMotion = true;
        _stripSets = stripSets;
        ResetRuns();
        Current = MinimumScale(stripSets);
    }

    /// <summary>Back to full scale: the next frame is the full frame after the mouse is released.</summary>
    public void End()
    {
        InMotion = false;
        ResetRuns();
        Current = 1.0;
    }

    /// <summary>
    /// The scene changed during a gesture: the scale and the frame runs stay; only a higher minimum (fewer strip sets)
    /// raises the scale. True when <see cref="Current"/> changed.
    /// </summary>
    public bool SetStripSets(int stripSets)
    {
        _stripSets = stripSets;
        if (!InMotion) return false;
        var minimum = MinimumScale(stripSets);
        if (Current >= minimum) return false;
        ResetRuns();
        Current = minimum;
        return true;
    }

    /// <summary>Feeds the time of a frame rendered at <paramref name="renderedScale"/>; true when <see cref="Current"/> changed.</summary>
    public bool OnFrame(double frameMs, double renderedScale)
    {
        if (!InMotion || !double.IsFinite(frameMs) || Math.Abs(renderedScale - Current) > 1e-9) return false;
        var minimum = MinimumScale(_stripSets);
        var previous = Current;
        if (frameMs > TargetFrameMs)
        {
            _fastFrames = 0;
            if (Current > minimum && ++_slowFrames >= SlowFramesToStepDown)
            {
                _slowFrames = 0;
                var step = Math.Max(MaxStepDown, 0.95 * Math.Sqrt(TargetFrameMs / frameMs));
                Current = Math.Max(minimum, Current * step);
            }
        }
        else
        {
            _slowFrames = 0;
            var next = Math.Min(MaxMotionScale, Current * StepUp);
            var ratio = next / Current;
            if (next > Current && frameMs * ratio * ratio <= TargetFrameMs)
            {
                if (++_fastFrames >= FastFramesToStepUp)
                {
                    _fastFrames = 0;
                    Current = next;
                }
            }
            else _fastFrames = 0;
        }
        return Current != previous;
    }

    private void ResetRuns()
    {
        _slowFrames = 0;
        _fastFrames = 0;
    }
}
