using CsCheck;
using PhotoWeaving.Core.Model;

namespace PhotoWeaving.Core.Tests.Model;

public class FramingTests
{
    private const double Eps = 1e-6; // px

    private static readonly Gen<(Canvas Canvas, Source Source)> Scene =
        from canvas in ModelGen.ValidCanvas
        from w in Gen.Int[1, 30_000]
        from h in Gen.Int[1, 30_000]
        from rot in Gen.Double[-720, 720]
        from x in Gen.Double[-1, 1]
        from y in Gen.Double[-1, 1]
        from s in Gen.Double[0.01, 10]
        select (canvas, new Source(new SourceId(1), w, h, new SourceFileRef("/s.jpg"), new SourceTransform(new RelPoint(x, y), s, rot)));

    private static (double X, double Y)[] Corners(double w, double h) => [(0, 0), (w, 0), (w, h), (0, h)];

    private static double Tol(Canvas c, Source s) => Eps * Math.Max(1, Math.Max(c.LongSidePx, s.LongSidePx));

    [Fact]
    public void Fill_covers_the_whole_canvas_and_is_minimal()
    {
        Scene.Sample(t =>
        {
            var (canvas, source) = t;
            var filled = source with { Transform = Framing.Fill(canvas, source) };
            Assert.Equal(source.Transform.RotationDeg, filled.Transform.RotationDeg);
            Assert.Equal(RelPoint.Zero, filled.Transform.Offset);
            var toSource = Framing.SourceToCanvas(canvas, filled).Inverse();
            var k = Framing.PixelMagnification(canvas, filled);
            var tol = Tol(canvas, source) / Math.Min(1, k);
            var touches = false;
            foreach (var (cx, cy) in Corners(canvas.WidthPx, canvas.HeightPx))
            {
                var (u, v) = toSource.Apply(cx, cy);
                Assert.InRange(u, -tol, source.WidthPx + tol);
                Assert.InRange(v, -tol, source.HeightPx + tol);
                touches |= Math.Abs(u) < tol || Math.Abs(u - source.WidthPx) < tol || Math.Abs(v) < tol || Math.Abs(v - source.HeightPx) < tol;
            }
            Assert.True(touches, "Fill scale is not minimal: no canvas corner touches the source edge.");
        }, iter: 3000);
    }

    [Fact]
    public void Fit_keeps_the_whole_source_inside_and_is_maximal()
    {
        Scene.Sample(t =>
        {
            var (canvas, source) = t;
            var fitted = source with { Transform = Framing.Fit(canvas, source) };
            Assert.Equal(RelPoint.Zero, fitted.Transform.Offset);
            var toCanvas = Framing.SourceToCanvas(canvas, fitted);
            var tol = Tol(canvas, source);
            var touches = false;
            foreach (var (sx, sy) in Corners(source.WidthPx, source.HeightPx))
            {
                var (x, y) = toCanvas.Apply(sx, sy);
                Assert.InRange(x, -tol, canvas.WidthPx + tol);
                Assert.InRange(y, -tol, canvas.HeightPx + tol);
                touches |= Math.Abs(x) < tol || Math.Abs(x - canvas.WidthPx) < tol || Math.Abs(y) < tol || Math.Abs(y - canvas.HeightPx) < tol;
            }
            Assert.True(touches, "Fit scale is not maximal: no source corner touches the canvas edge.");
        }, iter: 3000);
    }

    [Fact]
    public void Fit_is_never_larger_than_fill()
    {
        Scene.Sample(t => Assert.True(Framing.Fit(t.Canvas, t.Source).Scale <= Framing.Fill(t.Canvas, t.Source).Scale * (1 + 1e-12)), iter: 2000);
    }

    [Fact]
    public void Same_size_source_fills_at_100_percent_without_warning()
    {
        var (p, _) = Project.TryCreateFromBaseSource(6000, 4000, new SourceFileRef("/a.jpg"));
        var s = p!.Sources[0];
        Assert.Equal(1.0, Framing.PixelMagnification(p.Canvas, s), 12);
        Assert.Equal(1.0, Framing.Fit(p.Canvas, s).Scale, 12);
        Assert.Empty(Framing.UpscaledSources(p));
    }

    [Fact]
    public void Upscale_warning_lists_sources_above_100_percent()
    {
        var p = ModelGen.InitialProject(); // 4000 x 3000
        p = ProjectEdits.AddSource(p, 8000, 6000, new SourceFileRef("/big.jpg"), out var big);
        p = ProjectEdits.AddSource(p, 2000, 1500, new SourceFileRef("/small.jpg"), out var small);
        var warn = Framing.UpscaledSources(p);
        Assert.Equal([small], warn.Select(w => w.Id));
        Assert.Equal(2.0, warn[0].Magnification, 12);

        p = ProjectEdits.FitFrame(p, small);
        p = ProjectEdits.SetSourceTransform(p, small, p.GetSource(small).Transform with { Scale = p.GetSource(small).Transform.Scale / 2 });
        Assert.Empty(Framing.UpscaledSources(p));
        p = ProjectEdits.SetSourceTransform(p, big, p.GetSource(big).Transform with { Scale = 2.5 });
        Assert.Equal([big], Framing.UpscaledSources(p).Select(w => w.Id));
    }

    [Fact]
    public void Rotated_fill_of_square_on_square_needs_sqrt2()
    {
        var c = Canvas.TryCreate(1000, 1000).Canvas!;
        var s = new Source(new SourceId(1), 1000, 1000, new SourceFileRef("/s"), SourceTransform.Default with { RotationDeg = 45 });
        Assert.Equal(Math.Sqrt(2), Framing.Fill(c, s).Scale, 12);
        Assert.Equal(1 / Math.Sqrt(2), Framing.Fit(c, s).Scale, 12);
    }

    [Fact]
    public void Source_to_canvas_maps_centre_with_offset()
    {
        var c = Canvas.TryCreate(4000, 2000).Canvas!;
        var s = new Source(new SourceId(1), 1000, 500, new SourceFileRef("/s"), new SourceTransform(new RelPoint(0.1, -0.05), 0.5, 90));
        var m = Framing.SourceToCanvas(c, s);
        var (x, y) = m.Apply(500, 250);
        Assert.Equal(2000 + 400, x, 9);
        Assert.Equal(1000 - 200, y, 9);
        var (rx, ry) = m.Apply(1000, 250); // right edge midpoint, rotated 90° clockwise → below centre
        Assert.Equal(2400, rx, 9);
        Assert.Equal(800 + 1000, ry, 9);
    }
}
