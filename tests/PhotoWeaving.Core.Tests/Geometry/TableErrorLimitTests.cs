using System.Diagnostics;
using System.Text;
using PhotoWeaving.Core.Collections;
using PhotoWeaving.Core.Files;
using PhotoWeaving.Core.Geometry;
using PhotoWeaving.Core.Model;
using PhotoWeaving.Core.Tests.Files;
using PhotoWeaving.Core.Tests.Model;
using Xunit.Abstractions;

namespace PhotoWeaving.Core.Tests.Geometry;

/// <summary>Sine sets whose guide table error would exceed 0.1 px are rejected by the model.</summary>
public class TableErrorLimitTests(ITestOutputHelper output)
{
    private static readonly Canvas Wide = Canvas.TryCreate(30000, 5000).Canvas!;
    private static readonly SineGeometry R2Example = new(0, new RelLength(0.0125), 200, 0); // 0.138 px on 30000×5000

    private static (Project Project, StripSetId Id) WithSet(Canvas canvas)
    {
        var p = ProjectEdits.AddStripSet(Project.Create(canvas), out var id);
        return (ProjectEdits.SetStripSetWidth(p, id, new RelLength(0.01)), id);
    }

    [Fact]
    public void R2_example_is_rejected_and_typical_sines_are_accepted()
    {
        var (p, id) = WithSet(Wide);
        var set = p.GetStripSet(id);
        Assert.True(GuideTable.ErrorPx(set with { Geometry = R2Example }, PixelFrame.Of(Wide)) > GuideTable.MaxAllowedErrorPx);
        Assert.False(ProjectEdits.FitsTableError(p, set with { Geometry = R2Example }));
        var ex = Assert.Throws<ProjectEditException>(() => ProjectEdits.SetStripSetGeometry(p, id, R2Example));
        Assert.Equal(ProjectEditError.TableError, ex.Error);
        Assert.Equal(new[] { id }, ex.Sets);
        Assert.Contains("guide table error", ex.Message);

        foreach (var f in new[] { 0.5, 1, 3, 8, 12, 20 })
            foreach (var amp in new[] { 0.001, 0.02, 0.1, 0.3 })
            {
                var g = new SineGeometry(30, new RelLength(amp), f, 45);
                Assert.True(ProjectEdits.FitsTableError(p, set with { Geometry = g }), $"amp {amp}, f {f}");
                Assert.Empty(ProjectEdits.SetStripSetGeometry(p, id, g).Validate());
            }
    }

    [Fact]
    public void Canvas_change_names_the_sine_set_over_the_error_and_validation_reports_it()
    {
        var small = Canvas.TryCreate(4000, 3000).Canvas!;
        var (p, sine) = WithSet(small);
        p = ProjectEdits.SetStripSetGeometry(p, sine, R2Example); // 4000 px: about 0.02 px
        p = ProjectEdits.AddStripSet(p, out var straight);
        Assert.Empty(p.Validate());

        Assert.Equal(new[] { sine }, ProjectEdits.SetsOverTableError(p, Wide));
        Assert.Empty(ProjectEdits.SetsOverStripLimit(p, Wide));
        Assert.False(ProjectEdits.CanSetCanvas(p, Wide));
        var ex = Assert.Throws<ProjectEditException>(() => ProjectEdits.SetCanvas(p, Wide));
        Assert.Equal(ProjectEditError.TableError, ex.Error);
        Assert.Equal(new[] { sine }, ex.Sets);
        Assert.Contains($"{sine.Value} would exceed the guide table error", ex.Message);
        Assert.DoesNotContain($"{straight.Value} would", ex.Message);

        var bypass = p with { Canvas = Wide };
        Assert.Contains(bypass.Validate(), e => e.Contains("guide table error"));

        using var dir = new TempDir();
        var file = dir.PathOf("p.pweave");
        ProjectFile.Save(p, file);
        var json = File.ReadAllText(file, Encoding.UTF8);
        Assert.Contains("\"widthPx\":4000,\"heightPx\":3000", json);
        File.WriteAllText(file, json.Replace("\"widthPx\":4000,\"heightPx\":3000", "\"widthPx\":30000,\"heightPx\":5000"));
        Assert.Equal(ProjectFileError.InvalidModel, Assert.Throws<ProjectFileException>(() => ProjectFile.Load(file)).Error);
    }

    [Fact]
    public void One_check_is_fast_enough_for_slider_moves()
    {
        var (p, id) = WithSet(Wide);
        var set = p.GetStripSet(id) with { Geometry = new SineGeometry(10, new RelLength(0.05), 20, 0) };
        for (var i = 0; i < 20; i++) ProjectEdits.FitsTableError(p, set);
        const int runs = 200;
        var sw = Stopwatch.StartNew();
        for (var i = 0; i < runs; i++) ProjectEdits.FitsTableError(p, set);
        var ms = sw.Elapsed.TotalMilliseconds / runs;
        output.WriteLine($"FitsTableError: {ms:F3} ms per check");
        Assert.True(ms < 50, $"{ms:F3} ms per check");
    }
}
