namespace PhotoWeaving.App.CanvasView;

/// <summary>
/// Render scale of the canvas preview: 1.0 at rest; in motion 0.7 (0.5 from 4 strip sets), lowered
/// further while a motion frame takes longer than <see cref="TargetFrameMs"/> and raised back towards the base after
/// a run of fast frames. The lowered scale carries over to the next gesture. Not thread-safe (UI thread).
/// </summary>
public sealed class MotionScalePolicy
{
    /// <summary>Auxiliary target: 60 FPS.</summary>
    public const double TargetFrameMs = 11;

    public const double MotionScale = 0.7;
    public const double MotionScaleFourSets = 0.5;
    public const double MinScale = 0.25;

    /// <summary>Largest single step down; pixel cost ~ scale², so the step aims at √(target / frame).</summary>
    public const double MaxStepDown = 0.7;

    /// <summary>Frames below half the target before one step up (× <see cref="StepUp"/>).</summary>
    public const int FastFramesToStepUp = 10;

    public const double StepUp = 1.15;

    private double _adapted = 1.0;
    private int _fastFrames;

    /// <summary>Scale to render the next frame at.</summary>
    public double Current { get; private set; } = 1.0;

    public bool InMotion { get; private set; }

    public static double BaseScale(int stripSets) => stripSets >= 4 ? MotionScaleFourSets : MotionScale;

    public void Begin(int stripSets)
    {
        InMotion = true;
        _fastFrames = 0;
        Current = Math.Min(BaseScale(stripSets), _adapted);
    }

    /// <summary>Back to full scale: the next frame is the full frame after the mouse is released.</summary>
    public void End()
    {
        InMotion = false;
        Current = 1.0;
    }

    /// <summary>Feeds the time of a frame rendered at <paramref name="renderedScale"/>; true when <see cref="Current"/> changed.</summary>
    public bool OnFrame(double frameMs, double renderedScale, int stripSets)
    {
        if (!InMotion || !double.IsFinite(frameMs) || Math.Abs(renderedScale - Current) > 1e-9) return false;
        var baseScale = BaseScale(stripSets);
        var previous = Current;
        if (frameMs > TargetFrameMs)
        {
            _fastFrames = 0;
            var step = Math.Max(MaxStepDown, 0.95 * Math.Sqrt(TargetFrameMs / frameMs));
            Current = _adapted = Math.Max(MinScale, Current * step);
        }
        else if (frameMs < TargetFrameMs / 2 && Current < baseScale)
        {
            if (++_fastFrames >= FastFramesToStepUp)
            {
                _fastFrames = 0;
                Current = _adapted = Math.Min(baseScale, Current * StepUp);
            }
        }
        else _fastFrames = 0;
        return Current != previous;
    }
}
