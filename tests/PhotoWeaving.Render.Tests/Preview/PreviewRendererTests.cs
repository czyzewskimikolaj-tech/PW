using PhotoWeaving.Core.Model;
using PhotoWeaving.Render.Preview;
using PhotoWeaving.Render.Sources;
using PhotoWeaving.Render.Tests.Scenes;
using PhotoWeaving.Render.Tests.Shader;
using SkiaSharp;
using Xunit.Abstractions;

namespace PhotoWeaving.Render.Tests.Preview;

/// <summary>
/// The preview on a raster surface: it matches the CPU export path on the same frame
/// (ΔE2000 mean ≤ 1, p99 ≤ 3, settled), honours the render scale, keeps its caches between frames and rebuilds only
/// what a change touches.
/// </summary>
public class PreviewRendererTests(ITestOutputHelper output)
{
    [Theory, MemberData(nameof(PreviewKit.Cases), MemberType = typeof(PreviewKit))]
    public void Raster_preview_matches_the_cpu_render(string sceneName, string viewName)
    {
        var scene = PreviewKit.Scene(sceneName);
        using var preview = new PreviewRenderer();
        preview.SetScene(scene.Project, scene.Sources);
        var frame = PreviewKit.Settled(preview, PreviewKit.View(viewName));
        var stats = PreviewKit.CompareWithCpu(scene, preview, frame);
        output.WriteLine($"{sceneName} {viewName}: frame {frame.Frame.WidthPx}x{frame.Frame.HeightPx}, image {frame.Width}x{frame.Height}, "
            + $"reference cells {frame.ReferenceCells}/{frame.VisibleCells}, {stats}");
        Assert.True(stats.Mean <= 1 && stats.P99 <= 3, stats.ToString());
        PreviewKit.AssertTransparentOutside(preview, frame);
        // zoomed in, the gaps of FourSetsCycleTight are wide enough in frame px for every cell to fit the SkSL limit
        if (sceneName == nameof(ShaderScenes.FourSetsCycleTight) && viewName == "fit") Assert.True(frame.ReferenceCells > 0);
    }

    [Fact]
    public void Cells_over_the_sksl_limit_come_from_the_background_without_error()
    {
        var scene = ShaderScenes.FourSetsCycleTight();
        using var preview = new PreviewRenderer();
        var completed = 0;
        preview.ReferenceCellsCompleted += (_, _) => Interlocked.Increment(ref completed);
        preview.SetScene(scene.Project, scene.Sources);
        var view = PreviewKit.View("fit");
        var first = preview.RenderFrame(view);
        Assert.True(first.PendingCells > 0, "the first frame does not wait for reference pieces");
        PreviewKit.WaitIdle(preview);
        var settled = preview.RenderFrame(view);
        Assert.Equal(0, settled.PendingCells);
        Assert.Equal(first.ReferenceCells, settled.ReferenceCells);
        Assert.True(Volatile.Read(ref completed) >= first.PendingCells);
        Assert.Null(preview.LastReferenceError);
        output.WriteLine($"first frame {first.CpuMilliseconds:F1} ms with {first.PendingCells} pending; settled {settled.CpuMilliseconds:F1} ms");
    }

    /// <summary>
    /// With the GPU length cap on SkSL programs, a scene with shadow, gaps, an alpha source and single Bézier strips
    /// draws no piece over the cap; the longer pieces come from the reference renderer and the settled frame matches
    /// the CPU export path.
    /// </summary>
    [Theory]
    [InlineData("fit")]
    [InlineData("zoomed")]
    public void Pieces_over_the_length_cap_come_from_the_reference_and_match_the_cpu_render(string viewName)
    {
        var scene = ShadowBezierScene();
        const int cap = PreviewOptions.GpuShaderSkslLength;
        using var preview = new PreviewRenderer(options: new PreviewOptions { MaxShaderSkslLength = cap });
        preview.SetScene(scene.Project, scene.Sources);
        var frame = PreviewKit.Settled(preview, PreviewKit.View(viewName));
        var longest = preview.FrameStates.Max(s => s.LongestShaderSksl);
        var stats = PreviewKit.CompareWithCpu(scene, preview, frame);
        output.WriteLine($"{viewName}: reference pieces {frame.ReferenceCells}, cells {frame.VisibleCells}, longest shader piece {longest} chars (cap {cap}), {stats}");
        Assert.InRange(longest, 0, cap);
        Assert.True(frame.ReferenceCells > 0, "no piece over the cap");
        Assert.Null(preview.LastReferenceError);
        Assert.True(stats.Mean <= 1 && stats.P99 <= 3, stats.ToString());
        PreviewKit.AssertTransparentOutside(preview, frame);

        using var uncapped = new PreviewRenderer();
        uncapped.SetScene(scene.Project, scene.Sources);
        var plain = PreviewKit.Settled(uncapped, PreviewKit.View(viewName));
        Assert.True(plain.ReferenceCells < frame.ReferenceCells, "the cap moves no piece to the reference");
    }

    /// <summary>
    /// In motion the reference pieces run on one thread; they still complete and equal the pieces rendered at rest, and
    /// pieces queued in motion are finished by the workers after it ends.
    /// </summary>
    [Fact]
    public void Reference_pieces_in_motion_complete_and_equal_those_at_rest()
    {
        var scene = ShadowBezierScene();
        var options = new PreviewOptions { MaxShaderSkslLength = PreviewOptions.GpuShaderSkslLength, ReferenceWorkers = 3 };
        var view = PreviewKit.View("zoomed");

        using var rest = new PreviewRenderer(options: options);
        rest.SetScene(scene.Project, scene.Sources);
        var atRest = PreviewKit.Settled(rest, view);
        Assert.True(atRest.ReferenceCells > 0, "no reference piece");

        using var moving = new PreviewRenderer(options: options);
        moving.SetScene(scene.Project, scene.Sources);
        moving.InMotion = true;
        var inMotion = PreviewKit.Settled(moving, view);
        Assert.Null(moving.LastReferenceError);
        Assert.Equal(atRest.ReferenceCells, inMotion.ReferenceCells);
        Assert.Equal(Pixels(rest, atRest), Pixels(moving, inMotion));

        using var released = new PreviewRenderer(options: options);
        released.SetScene(scene.Project, scene.Sources);
        released.InMotion = true;
        var queued = released.RenderFrame(view);
        while (queued.DeferredCells > 0) queued = released.RenderFrame(view);
        Assert.True(queued.PendingCells > 0, "no piece queued");
        released.InMotion = false;
        PreviewKit.WaitIdle(released);
        Assert.Equal(0, released.RenderFrame(view).PendingCells);
    }

    [Fact]
    public void Motion_builds_a_budget_of_new_cells_per_frame_and_rest_builds_all()
    {
        var scene = ShadowBezierScene();
        var options = new PreviewOptions { MaxShaderSkslLength = PreviewOptions.GpuShaderSkslLength, MotionNewCellsPerFrame = 2 };
        var view = PreviewKit.View("zoomed");

        using var moving = new PreviewRenderer(options: options);
        moving.SetScene(scene.Project, scene.Sources);
        moving.RenderFrame(view, 0.5);
        moving.InMotion = true;
        var first = moving.RenderFrame(view); // a new frame of the same scene: no cell built yet
        Assert.True(first.VisibleCells > 4, "too few cells");
        Assert.Equal(first.VisibleCells - 2, first.DeferredCells);
        Assert.Equal(first.VisibleCells - 4, moving.RenderFrame(view).DeferredCells);
        moving.InMotion = false;
        Assert.Equal(0, moving.RenderFrame(view).DeferredCells);
        PreviewKit.WaitIdle(moving);
    }

    /// <summary>A tool drag edits the project on every move: each motion frame shows the new scene, never a stale image.</summary>
    [Fact]
    public void A_scene_change_in_every_motion_frame_builds_the_whole_frame()
    {
        var scene = ShaderScenes.Scene("AlphaEdge");
        var options = new PreviewOptions { MotionNewCellsPerFrame = 1 };
        var view = PreviewKit.View("fit");
        using var moving = new PreviewRenderer(options: options);
        moving.SetScene(scene.Project, scene.Sources);
        PreviewKit.Settled(moving, view);
        moving.InMotion = true;
        var project = scene.Project;
        var id = project.Sources[0].Id;
        PreviewFrame frame = null!;
        for (var i = 0; i < 4; i++)
        {
            project = ProjectEdits.MoveSourceBy(project, id, new RelPoint(0.01, 0.005));
            Assert.Equal(PreviewChange.SourceTransform, moving.SetScene(project, scene.Sources));
            frame = moving.RenderFrame(view, 0.7);
            Assert.Equal(0, frame.DeferredCells);
        }
        Assert.Equal(0, frame.PendingCells);

        using var fresh = new PreviewRenderer();
        fresh.SetScene(project, scene.Sources);
        var expected = PreviewKit.Settled(fresh, view, 0.7);
        Assert.Equal(Pixels(fresh, expected), Pixels(moving, frame));
        moving.InMotion = false;
    }

    /// <summary>
    /// The first motion frame after a rest frame without reference pieces (a new, smaller frame: every cell deferred)
    /// shows the rest image resampled, not the background.
    /// </summary>
    [Fact]
    public void First_motion_frame_after_a_frame_without_reference_shows_the_previous_image()
    {
        var scene = ShaderScenes.Scene("AlphaEdge");
        var view = PreviewKit.View("fit");
        using var moving = new PreviewRenderer(options: new PreviewOptions { MotionNewCellsPerFrame = 1 });
        moving.SetScene(scene.Project, scene.Sources);
        var rest = PreviewKit.Settled(moving, view);
        Assert.Equal(0, rest.ReferenceCells);
        moving.InMotion = true;
        var first = moving.RenderFrame(view, 0.7);
        Assert.True(first.DeferredCells > first.VisibleCells / 2, $"deferred {first.DeferredCells} of {first.VisibleCells}");
        var shown = Pixels(moving, first);
        moving.InMotion = false;

        using var fresh = new PreviewRenderer();
        fresh.SetScene(scene.Project, scene.Sources);
        var settled = PreviewKit.Settled(fresh, view, 0.7);
        Assert.Equal((first.ImageX, first.ImageY, first.Width, first.Height), (settled.ImageX, settled.ImageY, settled.Width, settled.Height));
        var expected = Pixels(fresh, settled);
        long sum = 0, n = 0;
        var c = settled.Content;
        for (var y = c.Y + 2; y < c.Y + c.Height - 2; y++)
            for (var x = c.X + 2; x < c.X + c.Width - 2; x++)
            {
                var i = ((y - settled.ImageY) * settled.Width + x - settled.ImageX) * 4;
                for (var ch = 0; ch < 3; ch++) sum += Math.Abs(shown[i + ch] - expected[i + ch]);
                n += 3;
            }
        var mean = (double)sum / Math.Max(1, n);
        output.WriteLine($"deferred {first.DeferredCells}/{first.VisibleCells}; mean |first motion frame - settled| {mean:F2}");
        Assert.True(mean < 6, $"mean difference {mean:F2}");
    }

    [Fact]
    public void Zero_motion_limits_mean_no_limit()
    {
        var scene = ShaderScenes.Scene("AlphaEdge");
        var view = PreviewKit.View("fit");
        using var unlimited = new PreviewRenderer(options: new PreviewOptions { MotionNewCellsPerFrame = 0, MotionReferenceThreads = 0 });
        unlimited.SetScene(scene.Project, scene.Sources);
        unlimited.RenderFrame(view);
        unlimited.InMotion = true;
        Assert.False(unlimited.ReferenceThrottled);
        Assert.Equal(0, unlimited.RenderFrame(view, 0.7).DeferredCells);
        unlimited.InMotion = false;

        using var limited = new PreviewRenderer(options: new PreviewOptions { MotionNewCellsPerFrame = 1, MotionReferenceThreads = 1 });
        limited.SetScene(scene.Project, scene.Sources);
        limited.RenderFrame(view);
        limited.InMotion = true;
        Assert.True(limited.ReferenceThrottled);
        Assert.True(limited.RenderFrame(view, 0.7).DeferredCells > 0);
        limited.InMotion = false;
        Assert.False(limited.ReferenceThrottled);

        Assert.Throws<ArgumentOutOfRangeException>(() => new PreviewRenderer(options: new PreviewOptions { MotionNewCellsPerFrame = -1 }));
    }

    /// <summary>
    /// Without new programs in motion a piece whose program was never drawn comes from the reference while moving, its
    /// cell gets the shader at rest (the same image as the default), and programs drawn once are used in motion.
    /// </summary>
    [Fact]
    public void New_programs_wait_for_rest_when_not_allowed_in_motion()
    {
        var scene = ShaderScenes.Scene("AlphaEdge");
        var view = PreviewKit.View("fit");
        using var moving = new PreviewRenderer(options: new PreviewOptions { NewProgramsInMotion = false });
        moving.SetScene(scene.Project, scene.Sources);
        moving.InMotion = true;
        var first = moving.RenderFrame(view, 0.7);
        Assert.Equal(first.VisibleCells, first.ReferenceCells);
        PreviewKit.WaitIdle(moving);
        Assert.Equal(0, moving.RenderFrame(view, 0.7).PendingCells);

        moving.InMotion = false;
        var rest = moving.RenderFrame(view, 0.7);
        Assert.Equal(0, rest.ReferenceCells);
        using var fresh = new PreviewRenderer();
        fresh.SetScene(scene.Project, scene.Sources);
        var expected = PreviewKit.Settled(fresh, view, 0.7);
        Assert.Equal(Pixels(fresh, expected), Pixels(moving, rest));

        moving.InMotion = true;
        var project = ProjectEdits.MoveSourceBy(scene.Project, scene.Project.Sources[0].Id, new RelPoint(1e-7, 0));
        Assert.Equal(PreviewChange.SourceTransform, moving.SetScene(project, scene.Sources));
        var known = moving.RenderFrame(view, 0.7);
        Assert.Equal(0, known.ReferenceCells);
        moving.InMotion = false;

        using var allowed = new PreviewRenderer();
        allowed.SetScene(scene.Project, scene.Sources);
        allowed.InMotion = true;
        Assert.Equal(0, allowed.RenderFrame(view, 0.7).ReferenceCells);
        allowed.InMotion = false;
    }

    /// <summary>
    /// With new programs only after a complete frame, a piece whose program was never drawn comes from the reference at
    /// rest too; only a render at rest after a complete one of the same view draws one new program per render, and the
    /// last of them shows the same image as the default.
    /// </summary>
    [Fact]
    public void New_programs_at_rest_wait_for_a_complete_frame()
    {
        var scene = ShaderScenes.Scene("AlphaEdge");
        var view = PreviewKit.View("fit");
        using var preview = new PreviewRenderer(options: new PreviewOptions { NewProgramsInMotion = false, NewProgramsAfterCompleteFrame = true });
        preview.SetScene(scene.Project, scene.Sources);
        var first = preview.RenderFrame(view);
        Assert.True(first.PendingCells > 0);
        Assert.Equal(first.VisibleCells, first.NewProgramCells);
        PreviewKit.WaitIdle(preview);
        var complete = preview.RenderFrame(view);
        Assert.Equal(0, complete.PendingCells);
        Assert.Equal(first.NewProgramCells, complete.NewProgramCells);

        preview.InMotion = true;
        Assert.Equal(first.NewProgramCells, preview.RenderFrame(view).NewProgramCells);
        preview.InMotion = false;
        Assert.Equal(first.NewProgramCells, preview.RenderFrame(view).NewProgramCells);
        Assert.True(preview.RenderFrame(view, 0.5).NewProgramCells > 0);
        PreviewKit.WaitIdle(preview);
        var frame = preview.RenderFrame(view);
        Assert.Equal(0, frame.PendingCells);
        Assert.Equal(first.NewProgramCells, frame.NewProgramCells);

        for (var i = 0; i < 1000 && frame.NewProgramCells > 0; i++)
        {
            var next = preview.RenderFrame(view);
            Assert.Equal(0, next.PendingCells);
            Assert.InRange(next.NewProgramCells, 0, frame.NewProgramCells - 1);
            Assert.Equal(next.NewProgramCells, next.ReferenceCells);
            frame = next;
        }
        Assert.Equal(0, frame.ReferenceCells);

        using var fresh = new PreviewRenderer();
        fresh.SetScene(scene.Project, scene.Sources);
        var expected = PreviewKit.Settled(fresh, view);
        Assert.Equal(Pixels(fresh, expected), Pixels(preview, frame));
    }

    /// <summary>
    /// A program counts as drawn by its SkSL: when the shared compiled-effect cache is emptied and the same scene
    /// comes back, its recompiled effects are not new programs.
    /// </summary>
    [Fact]
    public void Drawn_programs_stay_known_after_the_effect_cache_is_emptied()
    {
        var scene = ShaderScenes.Scene("AlphaEdge");
        var other = ShaderScenes.Scene("OverrideCycle");
        var view = PreviewKit.View("fit");
        using var preview = new PreviewRenderer(options: new PreviewOptions { NewProgramsInMotion = false, NewProgramsAfterCompleteFrame = true });
        preview.SetScene(scene.Project, scene.Sources);
        var frame = preview.RenderFrame(view);
        for (var i = 0; i < 1000 && (frame.NewProgramCells > 0 || frame.PendingCells > 0); i++)
        {
            PreviewKit.WaitIdle(preview);
            frame = preview.RenderFrame(view);
        }
        Assert.Equal(0, frame.NewProgramCells);

        preview.SetScene(other.Project, other.Sources);
        preview.RenderFrame(view);
        var effects = (System.Collections.IDictionary)typeof(PhotoWeaving.Render.Shader.WeaveShader)
            .GetField("Effects", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.GetValue(null)!;
        effects.Clear();
        preview.SetScene(scene.Project, scene.Sources);
        Assert.Equal(0, preview.RenderFrame(view).NewProgramCells);
    }

    private static byte[] Pixels(PreviewRenderer preview, PreviewFrame frame)
    {
        var image = new byte[frame.Width * frame.Height * 4];
        preview.ReadPixels(frame, image);
        return image;
    }

    /// <summary>Three sets (two straight with gaps, a sine), two single Bézier strips, shadow, transparent background, an alpha source.</summary>
    private static RenderScene ShadowBezierScene()
    {
        var builder = new SceneBuilder(RenderScenes.Width, RenderScenes.Height);
        var a = builder.Source(SyntheticSources.Create(400, 300, SyntheticSources.Gradient(400, 300, 0)));
        var b = builder.Source(SyntheticSources.Create(900, 600, SyntheticSources.Gradient(900, 600, 1), SourceSampleType.UInt16));
        var d = builder.Source(SyntheticSources.Create(200, 150, SyntheticSources.WithAlpha(SyntheticSources.Gradient(200, 150, 3), 200, 150),
            SourceSampleType.UInt8, SourceAlphaMode.Premultiplied), new SourceTransform(new RelPoint(0.08, 0.04), 0.75, 15));
        builder.TransparentBackground();
        builder.Shadow(0.004, 0.5, 0.004, 0.003);
        var s1 = builder.Set(new StraightGeometry(45, RelLength.Zero), 0.06, 0.01, a, d);
        var s2 = builder.Set(new StraightGeometry(-45, RelLength.Zero), 0.06, 0.01, b, a);
        builder.Set(new SineGeometry(0, new RelLength(0.03), 2, 0), 0.05, null, b);
        builder.Pattern(s1, s2, WeavePattern.Twill2x1);
        builder.Bezier(0.05, d, (-0.4, -0.25), (-0.15, -0.1), (0.1, 0.15), (0.4, 0.25));
        builder.Bezier(0.05, b, (-0.4, 0.28), (-0.1, 0.05), (0.15, -0.1), (0.4, -0.22));
        return builder.Build(nameof(ShadowBezierScene));
    }

    [Fact]
    public void Pending_cells_show_a_placeholder_instead_of_transparency()
    {
        // last image of the area, at first the project background colour
        var scene = ShaderScenes.FourSetsCycleTight();
        Assert.False(scene.Project.Background.IsTransparent);
        using var preview = new PreviewRenderer();
        preview.SetScene(scene.Project, scene.Sources);
        var view = PreviewKit.View("fit");
        var first = preview.RenderFrame(view);
        Assert.True(first.PendingCells > 0);
        var firstPixels = OpaqueContent(preview, first);
        PreviewKit.WaitIdle(preview);
        var settled = preview.RenderFrame(view);
        Assert.Equal(0, settled.PendingCells);

        var shadow = scene.Project.Shadow;
        var changed = ProjectEdits.SetShadow(scene.Project, shadow with { Opacity = shadow.Opacity * 0.5 });
        Assert.Equal(PreviewChange.Appearance, preview.SetScene(changed, scene.Sources));
        var after = preview.RenderFrame(view);
        Assert.True(after.PendingCells > 0, "the change does not wait for reference pieces");
        var afterPixels = OpaqueContent(preview, after);

        // the first frame fills whole pending cells with the background colour; after the change they show the old image
        var bg = scene.Project.Background.Color;
        int Flat(byte[] px) => Enumerable.Range(0, px.Length / 4).Count(i => px[i * 4] == bg.R && px[i * 4 + 1] == bg.G && px[i * 4 + 2] == bg.B);
        var (flatFirst, flatAfter) = (Flat(firstPixels), Flat(afterPixels));
        output.WriteLine($"pending {first.PendingCells} / {after.PendingCells}; background-coloured px {flatFirst} / {flatAfter}");
        Assert.True(flatFirst >= first.PendingCells * 64 * 64, $"{flatFirst} background px on the first frame");
        Assert.True(flatAfter * 4 < flatFirst, $"{flatAfter} background px after the change");
        PreviewKit.WaitIdle(preview);
    }

    /// <summary>
    /// After a pan and zoom between frames, a pending cell shows the previous image of the same canvas area
    /// (close to its settled pixels); where the previous frame did not cover the canvas, it shows the background colour.
    /// </summary>
    [Fact]
    public void Placeholder_follows_the_canvas_when_the_view_pans_and_zooms()
    {
        var scene = ShaderScenes.FourSetsCycleTight();
        using var preview = new PreviewRenderer();
        preview.SetScene(scene.Project, scene.Sources);
        var viewA = new PreviewView(250, 200, 1, -40, -20);
        var a = PreviewKit.Settled(preview, viewA);
        Assert.True(a.ReferenceCells > 0);
        var viewB = new PreviewView(300, 240, 0.8, 10, 5);
        var placeholder = preview.RenderFrame(viewB);
        Assert.True(placeholder.PendingCells > 0, "the new zoom does not wait for reference pieces");
        var shown = OpaqueContent(preview, placeholder);
        PreviewKit.WaitIdle(preview);
        var settled = preview.RenderFrame(viewB);
        Assert.Equal(0, settled.PendingCells);
        Assert.Equal((placeholder.ImageX, placeholder.ImageY, placeholder.Width), (settled.ImageX, settled.ImageY, settled.Width));
        var final = OpaqueContent(preview, settled);

        // frame px per canvas px of each frame; canvas area of A's content (2 canvas px inside its edge)
        double fa = (double)a.Frame.WidthPx / RenderScenes.Width, fb = (double)settled.Frame.WidthPx / RenderScenes.Width;
        double ax0 = a.Content.X / fa + 2, ay0 = a.Content.Y / fa + 2;
        double ax1 = (a.Content.X + a.Content.Width) / fa - 2, ay1 = (a.Content.Y + a.Content.Height) / fa - 2;
        double ax0Out = ax0 - 4, ay0Out = ay0 - 4, ax1Out = ax1 + 4, ay1Out = ay1 + 4;
        var bg = scene.Project.Background.Color;
        long coveredSum = 0, covered = 0, uncovered = 0, foreign = 0;
        var c = settled.Content;
        for (var y = c.Y; y < c.Y + c.Height; y++)
            for (var x = c.X; x < c.X + c.Width; x++)
            {
                var i = ((y - settled.ImageY) * settled.Width + x - settled.ImageX) * 4;
                if (shown.AsSpan(i, 4).SequenceEqual(final.AsSpan(i, 4))) continue; // a shader piece or an exact match
                double px = (x + 0.5) / fb, py = (y + 0.5) / fb;
                if (px >= ax0 && px <= ax1 && py >= ay0 && py <= ay1)
                {
                    covered++;
                    for (var ch = 0; ch < 3; ch++) coveredSum += Math.Abs(shown[i + ch] - final[i + ch]);
                }
                else if (px < ax0Out || px > ax1Out || py < ay0Out || py > ay1Out)
                {
                    uncovered++;
                    if (shown[i] != bg.R || shown[i + 1] != bg.G || shown[i + 2] != bg.B) foreign++;
                }
            }
        var mean = (double)coveredSum / (3 * Math.Max(1, covered));
        output.WriteLine($"pending {placeholder.PendingCells}/{placeholder.ReferenceCells}; differing px under A {covered}, "
            + $"mean |placeholder - settled| {mean:F2}; differing px outside A {uncovered}, not background {foreign}");
        Assert.True(covered > 0 && uncovered > 0, $"covered {covered}, uncovered {uncovered}: pick views with pending cells on both sides");
        Assert.True(mean < 6, $"mean difference {mean:F2} in the area the previous frame covered");
        Assert.Equal(0, foreign);
    }

    /// <summary>
    /// A smaller frame reuses the larger surface, which keeps older pixels outside the smaller image. After a pan,
    /// pending cells beyond the previous frame's content show the background, never those leftover pixels.
    /// </summary>
    [Fact]
    public void Placeholder_ignores_leftover_pixels_of_a_larger_earlier_frame()
    {
        var scene = ShaderScenes.FourSetsCycleTight();
        using var preview = new PreviewRenderer();
        preview.SetScene(scene.Project, scene.Sources);
        var large = PreviewKit.Settled(preview, new PreviewView(384, 288, 0.8, 0, 0));
        Assert.True(large.ReferenceCells > 0);
        var small = preview.RenderFrame(new PreviewView(128, 128, 1, -128, 0));
        Assert.True(small.ReferenceCells > 0);
        Assert.Equal((small.Width, small.Height), (small.Content.Width, small.Content.Height));
        Assert.True((long)small.Width * small.Height * 8 >= (long)large.Width * large.Height, "the small frame must reuse the surface");
        PreviewKit.WaitIdle(preview);
        var viewC = new PreviewView(128, 128, 1, -128, -128);
        var placeholder = preview.RenderFrame(viewC);
        Assert.True(placeholder.PendingCells > 0, "the pan does not reveal pending cells");
        var shown = OpaqueContent(preview, placeholder);
        PreviewKit.WaitIdle(preview);
        var settled = preview.RenderFrame(viewC);
        Assert.Equal(0, settled.PendingCells);
        Assert.Equal((placeholder.ImageX, placeholder.ImageY), (settled.ImageX, settled.ImageY));
        var final = OpaqueContent(preview, settled);

        // same zoom: frame px of the small frame and of the panned one coincide (one cell each, both with reference
        // pieces, the second one below the first); 2 px margin for bilinear sampling
        var had = small.Content;
        var bg = scene.Project.Background.Color;
        long outside = 0, foreign = 0;
        var c = settled.Content;
        for (var y = c.Y; y < c.Y + c.Height; y++)
            for (var x = c.X; x < c.X + c.Width; x++)
            {
                if (x >= had.X - 2 && x < had.X + had.Width + 2 && y >= had.Y - 2 && y < had.Y + had.Height + 2) continue;
                var i = ((y - settled.ImageY) * settled.Width + x - settled.ImageX) * 4;
                if (shown.AsSpan(i, 4).SequenceEqual(final.AsSpan(i, 4))) continue; // a shader piece or an exact match
                outside++;
                if (shown[i] != bg.R || shown[i + 1] != bg.G || shown[i + 2] != bg.B) foreign++;
            }
        output.WriteLine($"pending {placeholder.PendingCells}/{placeholder.ReferenceCells}; differing px outside the small frame {outside}, "
            + $"not background {foreign}");
        Assert.True(outside > 0, "no pending pixels outside the small frame: pick another pan");
        Assert.Equal(0, foreign);
    }

    /// <summary>After a canvas size change the previous image no longer maps to the canvas; pending cells show the background.</summary>
    [Fact]
    public void Canvas_size_change_drops_the_previous_image_from_placeholders()
    {
        var scene = ShaderScenes.FourSetsCycleTight();
        using var preview = new PreviewRenderer();
        preview.SetScene(scene.Project, scene.Sources);
        var a = PreviewKit.Settled(preview, PreviewKit.View("fit"));
        Assert.True(a.ReferenceCells > 0);
        var resized = ProjectEdits.SetCanvas(scene.Project, Core.Model.Canvas.TryCreate(420, 315).Canvas!);
        Assert.True(preview.SetScene(resized, scene.Sources).HasFlag(PreviewChange.Canvas));
        var view = PreviewView.Fit(resized.Canvas, RenderScenes.Width, RenderScenes.Height);
        var placeholder = preview.RenderFrame(view);
        Assert.True(placeholder.PendingCells > 0);
        var shown = OpaqueContent(preview, placeholder);
        PreviewKit.WaitIdle(preview);
        var settled = preview.RenderFrame(view);
        Assert.Equal(0, settled.PendingCells);
        var final = OpaqueContent(preview, settled);

        var bg = scene.Project.Background.Color;
        int differing = 0, foreign = 0;
        for (var i = 0; i < shown.Length; i += 4)
        {
            if (shown.AsSpan(i, 4).SequenceEqual(final.AsSpan(i, 4))) continue;
            differing++;
            if (shown[i] != bg.R || shown[i + 1] != bg.G || shown[i + 2] != bg.B) foreign++;
        }
        output.WriteLine($"pending {placeholder.PendingCells}; differing px {differing}, not background {foreign}");
        Assert.True(differing > 0);
        Assert.Equal(0, foreign);
    }

    /// <summary>
    /// A piece whose reference render throws is reported as failed, not pending (the status bar indicator goes
    /// off), is not requested again and leaves <see cref="PreviewRenderer.LastReferenceError"/>.
    /// </summary>
    [Fact]
    public void Failed_reference_pieces_are_not_left_pending()
    {
        var scene = ShaderScenes.FourSetsCycleTight();
        var sources = scene.Sources.ToDictionary(s => s.Key, s => (ISourceImage)new FailingOffThread(s.Value));
        using var preview = new PreviewRenderer();
        preview.SetScene(scene.Project, sources);
        var view = PreviewKit.View("fit");
        var first = preview.RenderFrame(view);
        Assert.True(first.PendingCells > 0);
        PreviewKit.WaitIdle(preview);
        var after = preview.RenderFrame(view);
        Assert.Equal(0, after.PendingCells);
        Assert.Equal(first.PendingCells, after.FailedCells);
        Assert.Contains("source unreadable", preview.LastReferenceError?.ToString());
        var again = preview.RenderFrame(view);
        Assert.Equal((0, first.PendingCells, 0), (again.PendingCells, again.FailedCells, preview.PendingReferenceCells));
        OpaqueContent(preview, again);
    }

    /// <summary>Source that reads on the thread that created it (texture upload) and throws on any other (reference workers).</summary>
    private sealed class FailingOffThread(ISourceImage inner) : ISourceImage
    {
        private readonly int _owner = Environment.CurrentManagedThreadId;

        public int Width => inner.Width;
        public int Height => inner.Height;
        public double ScaleX => inner.ScaleX;
        public double ScaleY => inner.ScaleY;
        public SourceSampleType SampleType => inner.SampleType;
        public SourceAlphaMode AlphaMode => inner.AlphaMode;

        public void ReadRegion(int x, int y, int width, int height, Span<byte> destination, int strideBytes)
        {
            if (Environment.CurrentManagedThreadId != _owner) throw new IOException("source unreadable");
            inner.ReadRegion(x, y, width, height, destination, strideBytes);
        }
    }

    /// <summary>The frame's pixels, asserting every pixel inside the canvas is opaque (opaque project background).</summary>
    private static byte[] OpaqueContent(PreviewRenderer preview, PreviewFrame frame)
    {
        var image = new byte[frame.Width * frame.Height * 4];
        preview.ReadPixels(frame, image);
        var c = frame.Content;
        for (var y = c.Y; y < c.Y + c.Height; y++)
            for (var x = c.X; x < c.X + c.Width; x++)
            {
                var a = image[((y - frame.ImageY) * frame.Width + x - frame.ImageX) * 4 + 3];
                Assert.True(a == 255, $"pixel ({x}, {y}) alpha {a} inside the canvas");
            }
        return image;
    }

    [Theory]
    [InlineData("AlphaEdge")]
    [InlineData(nameof(ShaderScenes.FourSetsCycleTight))]
    [InlineData(nameof(RenderScenes.ThreeBeziersAlphaEdge))]
    public void Render_scale_sets_the_image_size(string sceneName)
    {
        var scene = PreviewKit.Scene(sceneName);
        using var preview = new PreviewRenderer();
        preview.SetScene(scene.Project, scene.Sources);
        var view = PreviewKit.View("fit");
        var half = preview.RenderFrame(view, 0.5);
        Assert.Equal((RenderScenes.Width / 2, RenderScenes.Height / 2), (half.Width, half.Height));
        Assert.Equal((RenderScenes.Width / 2, RenderScenes.Height / 2), (half.Frame.WidthPx, half.Frame.HeightPx));
        Assert.Equal(SKRect.Create(RenderScenes.Width, RenderScenes.Height), half.Destination);
        foreach (var scale in new[] { 0.7, 0.33 })
        {
            var f = preview.RenderFrame(view, scale);
            Assert.Equal((int)Math.Round(RenderScenes.Width * scale), f.Frame.WidthPx);
            Assert.InRange(f.Width, f.Frame.WidthPx, f.Frame.WidthPx + 1);
        }
        var settled = PreviewKit.Settled(preview, view, 0.5);
        var stats = PreviewKit.CompareWithCpu(scene, preview, settled);
        output.WriteLine($"{sceneName} at 0.5: {stats}");
        Assert.True(stats.Mean <= 1 && stats.P99 <= 3, stats.ToString());
    }

    [Fact]
    public void Repeated_frames_reuse_the_caches_and_allocate_little()
    {
        var scene = PreviewKit.Scene("AlphaEdge");
        using var preview = new PreviewRenderer();
        preview.SetScene(scene.Project, scene.Sources);
        var view = PreviewKit.View("zoomed");
        for (var i = 0; i < 5; i++) preview.RenderFrame(view, i % 2 == 0 ? 1 : 0.5);
        var before = preview.Stats;
        var allocated = GC.GetAllocatedBytesForCurrentThread();
        const int frames = 30;
        for (var i = 0; i < frames; i++)
            preview.RenderFrame(view with { PanX = view.PanX - i % 7 }, i % 2 == 0 ? 1 : 0.5);
        var perFrame = (GC.GetAllocatedBytesForCurrentThread() - allocated) / frames;
        var after = preview.Stats;
        output.WriteLine($"{perFrame} B managed per frame; {before} -> {after}");
        Assert.Equal(before.SourceUploads, after.SourceUploads);
        Assert.Equal(before.FrameStates, after.FrameStates);
        Assert.Equal(before.SurfaceAllocations, after.SurfaceAllocations);
        Assert.Equal(before.OrderMapUpdates, after.OrderMapUpdates);
        Assert.True(after.PieceBuilds - before.PieceBuilds <= 8, "panning by a few px rebuilds at most the newly visible column");
        Assert.True(perFrame < 32 * 1024, $"{perFrame} B per frame");
    }

    [Fact]
    public void A_change_rebuilds_only_what_it_touches()
    {
        var scene = PreviewKit.Scene("AlphaEdge");
        using var preview = new PreviewRenderer();
        var view = PreviewKit.View("fit");
        Assert.True(preview.SetScene(scene.Project, scene.Sources).HasFlag(PreviewChange.SourcePixels));
        preview.RenderFrame(view);
        var s0 = preview.Stats;
        Assert.Equal(2, s0.SourceUploads);

        Assert.Equal(PreviewChange.None, preview.SetScene(scene.Project, new Dictionary<SourceId, ISourceImage>(scene.Sources)));
        preview.RenderFrame(view);
        Assert.Equal(s0.FrameStates, preview.Stats.FrameStates);

        var source = scene.Project.Sources[1];
        var moved = ProjectEdits.SetSourceTransform(scene.Project, source.Id, source.Transform with { RotationDeg = source.Transform.RotationDeg + 5 });
        Assert.Equal(PreviewChange.SourceTransform, preview.SetScene(moved, scene.Sources));
        preview.RenderFrame(view);
        var s1 = preview.Stats;
        Assert.Equal((s0.SourceUploads, s0.OrderMapUpdates, s0.FrameStates + 1), (s1.SourceUploads, s1.OrderMapUpdates, s1.FrameStates));

        var set = moved.StripSets[0];
        var flipped = ProjectEdits.FlipCrossing(moved, new StripPair(new StripRef(set.Id, 0), new StripRef(moved.StripSets[1].Id, 0)));
        Assert.Equal(PreviewChange.Overrides, preview.SetScene(flipped, scene.Sources));
        preview.RenderFrame(view);
        var s2 = preview.Stats;
        Assert.Equal((s1.SourceUploads, s1.OrderMapUpdates + 1), (s2.SourceUploads, s2.OrderMapUpdates));

        var sources = new Dictionary<SourceId, ISourceImage>(scene.Sources)
        {
            [source.Id] = SyntheticSources.Create(200, 150, SyntheticSources.Flat(0.2, 0.5, 0.7)),
        };
        Assert.Equal(PreviewChange.SourcePixels, preview.SetScene(flipped, sources));
        var frame = preview.RenderFrame(view);
        var s3 = preview.Stats;
        Assert.Equal((s2.SourceUploads + 1, s2.OrderMapUpdates), (s3.SourceUploads, s3.OrderMapUpdates));
        var stats = PreviewKit.CompareWithCpu(scene with { Project = flipped, Sources = sources }, preview, frame);
        Assert.True(stats.Mean <= 1 && stats.P99 <= 3, stats.ToString());
    }

    [Fact]
    public void Canvas_out_of_view_renders_transparent()
    {
        var scene = PreviewKit.Scene("AlphaEdge");
        using var preview = new PreviewRenderer();
        preview.SetScene(scene.Project, scene.Sources);
        var frame = preview.RenderFrame(new PreviewView(200, 100, 1, 1000, 0));
        Assert.Equal(0, frame.VisibleCells);
        PreviewKit.AssertTransparentOutside(preview, frame);
    }
}
