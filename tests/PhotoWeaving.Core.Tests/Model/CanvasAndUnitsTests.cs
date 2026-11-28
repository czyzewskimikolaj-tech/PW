using CsCheck;
using PhotoWeaving.Core.Model;

namespace PhotoWeaving.Core.Tests.Model;

public class CanvasAndUnitsTests
{
    [Theory]
    [InlineData(30_000, 5_000, CanvasErrors.None)]
    [InlineData(12_247, 12_247, CanvasErrors.None)]
    [InlineData(12_248, 12_248, CanvasErrors.TooManyPixels)]
    [InlineData(30_000, 5_001, CanvasErrors.TooManyPixels)]
    [InlineData(30_001, 1, CanvasErrors.SideTooLong)]
    [InlineData(1, 30_001, CanvasErrors.SideTooLong)]
    [InlineData(40_000, 30_000, CanvasErrors.SideTooLong | CanvasErrors.TooManyPixels)]
    [InlineData(0, 100, CanvasErrors.NonPositiveSize)]
    [InlineData(100, -1, CanvasErrors.NonPositiveSize)]
    [InlineData(1, 1, CanvasErrors.None)]
    public void Canvas_limits_boundaries(long w, long h, CanvasErrors expected)
    {
        var r = Canvas.TryCreate(w, h);
        Assert.Equal(expected, r.Errors);
        Assert.Equal(expected == CanvasErrors.None, r.Canvas is not null);
        Assert.Equal(w, r.RequestedWidthPx);
        Assert.Equal(h, r.RequestedHeightPx);
    }

    [Fact]
    public void Canvas_limits_property_accepts_exactly_the_allowed_sizes()
    {
        Gen.Select(Gen.Long[-10, 60_000], Gen.Long[-10, 60_000]).Sample((w, h) =>
        {
            var r = Canvas.TryCreate(w, h);
            var positive = w >= 1 && h >= 1;
            var sideOk = w <= CanvasLimits.MaxSidePx && h <= CanvasLimits.MaxSidePx;
            var areaOk = w * h <= CanvasLimits.MaxPixels;
            Assert.Equal(positive && sideOk && areaOk, r.IsValid);
            if (positive)
            {
                Assert.Equal(!sideOk, r.Errors.HasFlag(CanvasErrors.SideTooLong));
                Assert.Equal(!areaOk, r.Errors.HasFlag(CanvasErrors.TooManyPixels));
            }
            if (r.Canvas is { } c)
                Assert.True(c.WidthPx == w && c.HeightPx == h && c.PixelCount <= CanvasLimits.MaxPixels);
        }, iter: 5000);
    }

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(0.0)]
    [InlineData(-300.0)]
    [InlineData(double.PositiveInfinity)]
    public void Canvas_rejects_invalid_dpi(double dpi)
    {
        Assert.True(Canvas.TryCreate(100, 100, dpi).Errors.HasFlag(CanvasErrors.InvalidDpi));
        Assert.True(Canvas.TryCreate(100, 100, PhysicalUnit.Millimeter, dpi).Errors.HasFlag(CanvasErrors.InvalidDpi));
    }

    [Fact]
    public void Physical_size_converts_to_pixels()
    {
        var a4 = Canvas.TryCreate(210, 297, PhysicalUnit.Millimeter, 300).Canvas!;
        Assert.Equal((2480, 3508), (a4.WidthPx, a4.HeightPx));
        var inch = Canvas.TryCreate(2.54, 2.54, PhysicalUnit.Centimeter, 300).Canvas!;
        Assert.Equal((300, 300), (inch.WidthPx, inch.HeightPx));
        Assert.Equal(25.4, inch.WidthIn(PhysicalUnit.Millimeter), 12);
        Assert.Equal(2.54, inch.HeightIn(PhysicalUnit.Centimeter), 12);
    }

    [Fact]
    public void Physical_size_over_limit_is_rejected_with_pixel_values()
    {
        var r = Canvas.TryCreate(3000, 100, PhysicalUnit.Millimeter, 300); // 35 433 px wide
        Assert.Equal(CanvasErrors.SideTooLong, r.Errors);
        Assert.Equal(35433, r.RequestedWidthPx);
        var tiny = Canvas.TryCreate(0.01, 10, PhysicalUnit.Millimeter, 72);
        Assert.Equal(CanvasErrors.NonPositiveSize, tiny.Errors);
        Assert.False(Canvas.TryCreate(1e300, 1e300, PhysicalUnit.Centimeter, 1e300).IsValid);
    }

    [Fact]
    public void Physical_round_trip_is_within_half_pixel()
    {
        Gen.Select(Gen.Double[1, 2000], Gen.Double[1, 2000], Gen.Double[50, 1200], Gen.OneOf(PhysicalUnit.Millimeter, PhysicalUnit.Centimeter))
            .Sample((w, h, dpi, unit) =>
            {
                var r = Canvas.TryCreate(w, h, unit, dpi);
                if (r.Canvas is not { } c) return;
                var halfPx = Units.PixelsToPhysical(0.5, unit, dpi) + 1e-9;
                Assert.InRange(c.WidthIn(unit), w - halfPx, w + halfPx);
                Assert.InRange(c.HeightIn(unit), h - halfPx, h + halfPx);
            }, iter: 2000);
    }

    [Fact]
    public void Default_canvas_comes_from_base_source()
    {
        var (project, request) = Project.TryCreateFromBaseSource(6000, 4000, new SourceFileRef("/a.jpg"));
        Assert.True(request.IsValid);
        Assert.Equal((6000, 4000), (project!.Canvas.WidthPx, project.Canvas.HeightPx));
        Assert.Single(project.Sources);
        Assert.Empty(Framing.UpscaledSources(project));

        var (none, tooWide) = Project.TryCreateFromBaseSource(40_000, 3_000, new SourceFileRef("/pano.jpg"));
        Assert.Null(none);
        Assert.Equal(CanvasErrors.SideTooLong, tooWide.Errors);
    }

    [Fact]
    public void Unit_conversion_round_trips_for_every_unit()
    {
        Gen.Select(ModelGen.ValidCanvas, Gen.Double[-5, 5], Gen.Enum<LengthUnit>()).Sample((canvas, rel, unit) =>
        {
            var value = Units.FromRelative(new RelLength(rel), unit, canvas);
            var back = Units.ToRelative(value, unit, canvas);
            Assert.Equal(rel, back.Value, 1e-12);
        }, iter: 3000);
    }

    [Fact]
    public void Unit_conversion_known_values()
    {
        var c = Canvas.TryCreate(6000, 3000, 300).Canvas!;
        Assert.Equal(0.5, Units.ToRelative(3000, LengthUnit.Pixel, c).Value, 12);
        Assert.Equal(25.0, Units.FromRelative(new RelLength(0.25), LengthUnit.Percent, c), 12);
        Assert.Equal(300.0 / 6000, Units.ToRelative(25.4, LengthUnit.Millimeter, c).Value, 12);
        Assert.Equal(300.0 / 6000, Units.ToRelative(2.54, LengthUnit.Centimeter, c).Value, 12);
        Assert.Equal(600.0, Units.ToPixels(new RelLength(0.1), c), 9);
    }

    [Fact]
    public void Relative_lengths_follow_the_longer_side_when_canvas_changes()
    {
        var landscape = Canvas.TryCreate(8000, 2000).Canvas!;
        var portrait = Canvas.TryCreate(1000, 4000).Canvas!;
        var width = Units.FromPixels(400, landscape);
        Assert.Equal(200, Units.ToPixels(width, portrait), 9);
    }
}
