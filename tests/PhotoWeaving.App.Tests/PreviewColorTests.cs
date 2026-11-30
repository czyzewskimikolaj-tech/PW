using NetVips;
using PhotoWeaving.App.ViewModels;
using PhotoWeaving.Export;
using PhotoWeaving.Core.Files;
using PhotoWeaving.Core.Geometry;
using PhotoWeaving.Core.Model;
using PhotoWeaving.Imaging.Export;
using PhotoWeaving.Render.Preview;
using PhotoWeaving.Render.Reference;
using PhotoWeaving.Render.Sources;
using PhotoWeaving.Render.Tests.Scenes;
using Xunit.Abstractions;

namespace PhotoWeaving.App.Tests;

/// <summary>
/// The canvas scene feeds the preview proxies converted to the project working space, so the raster preview
/// matches the CPU export of the same scene (the CPU result is the reference).
/// Measured 2026-11-27: converted proxies 0.020 at 100 % (5.5 % of pixels one 8-bit level off), identity proxies 0.000.
/// The rest is the half-float source texture of <c>Render</c> <c>PreviewSourceTexture</c> (≤ 0.062 level on 16-bit
/// samples) against RgbaF32 crops of the export (measured 0.016-0.020). The acceptance threshold allows a mean of 1; the
/// guard below is a regression check far inside it.
/// </summary>
public class PreviewColorTests(ITestOutputHelper output)
{
    private const int Width = 300;
    private const int Height = 200;
    private const double MaxMeanDeltaE = 0.03;

    [Fact]
    public void Preview_of_proxies_in_another_profile_matches_the_cpu_export_and_follows_the_working_space() => UiAsync.Run(async () =>
    {
        var root = Directory.CreateTempSubdirectory("pw-icc-");
        var dialogs = new ScriptedDialogs();
        var vm = new ProjectViewModel(AppSettings.Defaults(Path.Combine(root.FullName, "app")), dialogs);
        var scene = new ProjectCanvasScene(vm);
        try
        {
            var adobe = WriteImage(root, "adobe.png", IccProfiles.AdobeRgbCompatible);
            var untagged = WriteImage(root, "untagged.png", null);
            dialogs.SourceFiles = [adobe, untagged];
            Assert.True(vm.ApplyEdit(ProjectEdits.SetCanvas(vm.Project, Core.Model.Canvas.TryCreate(Width, Height).Canvas!)));
            await vm.Sources.ImportAsync();
            await UiAsync.Until(() => vm.Project.Sources.Count == 2 && scene.Sources.Count == 2, "2 proxies in the scene");
            var p = vm.Project;
            var next = ProjectEdits.AddStripSet(p, out var a);
            next = ProjectEdits.AddStripSet(next, out var b);
            next = ProjectEdits.SetStripSetSources(next, a, [p.Sources[0].Id]);
            next = ProjectEdits.SetStripSetSources(next, b, [p.Sources[1].Id]);
            Assert.True(vm.ApplyEdit(next));
            SourceId adobeId = p.Sources[0].Id, untaggedId = p.Sources[1].Id;

            // sRGB project: the Adobe RGB proxy is converted, the untagged one is used as it is.
            await UntilConverted(scene, adobeId, WorkingColorSpace.Srgb);
            Assert.True(((ProxySourceImage)scene.Sources[untaggedId]).MatchesWorkingSpace);
            var srgb = Compare(vm, scene.Sources, "sRGB project");
            var raw = Compare(vm, Unconverted(vm, scene.Sources), "sRGB project, proxies unconverted");
            Assert.True(srgb <= MaxMeanDeltaE, $"sRGB project: mean ΔE2000 {srgb:F4}");
            Assert.True(raw > 20 * MaxMeanDeltaE, $"unconverted preview is already close to the export ({raw:F4}): the scene does not test the conversion");
            var converted = scene.ConvertedBytes;
            Assert.Equal((long)Width * Height * 8, converted);

            // Adobe RGB project: the conversion follows the working space.
            Assert.True(vm.ApplyEdit(ProjectEdits.SetColorSpace(vm.Project, WorkingColorSpace.AdobeRgb)));
            await UntilConverted(scene, untaggedId, WorkingColorSpace.AdobeRgb);
            Assert.True(((ProxySourceImage)scene.Sources[adobeId]).MatchesWorkingSpace);
            var adobeRgb = Compare(vm, scene.Sources, "Adobe RGB project");
            Assert.True(adobeRgb <= MaxMeanDeltaE, $"Adobe RGB project: mean ΔE2000 {adobeRgb:F4}");
            Assert.Equal(converted, scene.ConvertedBytes);

            Assert.True(vm.Undo());
            await UntilConverted(scene, adobeId, WorkingColorSpace.Srgb);
            Assert.IsType<ProxySourceImage>(scene.Sources[untaggedId]);
        }
        finally
        {
            scene.Dispose();
            await vm.DisposeAsync();
            try { root.Delete(recursive: true); } catch (IOException) { }
        }
    });

    /// <summary>
    /// A conversion that throws leaves the conversion dictionary, is reported in <see cref="ProjectCanvasScene.ConversionError"/>,
    /// keeps the proxy unconverted without a retry loop, and is tried again when the working space changes.
    /// </summary>
    [Fact]
    public void Failed_conversion_is_reported_and_not_kept() => UiAsync.Run(async () =>
    {
        var root = Directory.CreateTempSubdirectory("pw-icc-fail-");
        var dialogs = new ScriptedDialogs();
        var vm = new ProjectViewModel(AppSettings.Defaults(Path.Combine(root.FullName, "app")), dialogs);
        var calls = 0;
        var scene = new ProjectCanvasScene(vm, (proxy, space, token) =>
        {
            Interlocked.Increment(ref calls);
            throw new InvalidDataException("profile unreadable");
        });
        try
        {
            dialogs.SourceFiles = [WriteImage(root, "adobe.png", IccProfiles.AdobeRgbCompatible)];
            await vm.Sources.ImportAsync();
            await UiAsync.Until(() => scene.ConversionError is not null, "conversion error reported");
            var id = vm.Project.Sources[0].Id;
            Assert.IsType<InvalidDataException>(scene.ConversionError);
            Assert.Equal(0, scene.PendingConversions);
            Assert.Equal(0, scene.ConvertedBytes);
            Assert.False(((ProxySourceImage)scene.Sources[id]).MatchesWorkingSpace);
            await Task.Delay(200);
            Assert.Equal(1, Volatile.Read(ref calls));

            Assert.True(vm.ApplyEdit(ProjectEdits.SetColorSpace(vm.Project, WorkingColorSpace.AdobeRgb)));
            Assert.True(vm.ApplyEdit(ProjectEdits.SetColorSpace(vm.Project, WorkingColorSpace.Srgb)));
            await UiAsync.Until(() => Volatile.Read(ref calls) == 2 && scene.PendingConversions == 0, "retried after the working space changed");
        }
        finally
        {
            scene.Dispose();
            await vm.DisposeAsync();
            try { root.Delete(recursive: true); } catch (IOException) { }
        }
    });

    private static Task UntilConverted(ProjectCanvasScene scene, SourceId id, WorkingColorSpace space) => UiAsync.Until(
        () => scene.PendingConversions == 0 && scene.Sources.TryGetValue(id, out var i)
              && i is WorkingSpaceProxySourceImage w && w.WorkingSpace == space,
        $"{id.Value} converted to {space}");

    private static Dictionary<SourceId, ISourceImage> Unconverted(ProjectViewModel vm, IReadOnlyDictionary<SourceId, ISourceImage> sources) =>
        vm.Project.Sources.Where(s => sources.ContainsKey(s.Id))
            .ToDictionary(s => s.Id, s => (ISourceImage)new ProxySourceImage(vm.Sources.GetProxy(s.Id)!, s, vm.Project.ColorSpace));

    /// <summary>Mean ΔE2000 of the raster preview at 100 % against the proxy-size CPU export of the same project.</summary>
    private double Compare(ProjectViewModel vm, IReadOnlyDictionary<SourceId, ISourceImage> sources, string label)
    {
        var project = vm.Project;
        using var preview = new PreviewRenderer();
        preview.SetScene(project, sources);
        var view = new PreviewView(Width, Height, 1.0, 0, 0);
        var frame = preview.RenderFrame(view);
        if (frame.PendingCells > 0)
        {
            Assert.True(preview.WhenReferenceIdle().Wait(TimeSpan.FromSeconds(30)), "reference pieces did not finish");
            frame = preview.RenderFrame(view);
        }
        Assert.Equal(0, frame.PendingCells);
        Assert.Equal((Width, Height), (frame.Frame.WidthPx, frame.Frame.HeightPx));
        var image = new byte[frame.Width * frame.Height * 4];
        preview.ReadPixels(frame, image);

        var c = frame.Content;
        using var export = ProjectRender.FromProxies(project, vm.Sources.GetProxy, frame.Frame.LongSidePx, TilePixelFormat.Rgba8Premultiplied);
        Assert.Equal((Width, Height), (export.Width, export.Height));
        var expected = new byte[c.Width * c.Height * 4];
        export.RenderTile(new TileRect(c.X, c.Y, c.Width, c.Height), expected, c.Width * 4, CancellationToken.None);

        var curve = TransferCurve.For(project.ColorSpace);
        double sum = 0, max = 0;
        int n = 0, differing = 0;
        for (var y = 0; y < c.Height; y++)
            for (var x = 0; x < c.Width; x++)
            {
                int e = (y * c.Width + x) * 4, q = ((c.Y - frame.ImageY + y) * frame.Width + c.X - frame.ImageX + x) * 4;
                if (expected[e + 3] == 0 && image[q + 3] == 0) continue;
                var d = ColorDifference.DeltaE2000(Lab(curve, expected, e), Lab(curve, image, q));
                sum += d;
                var level = 0;
                for (var k = 0; k < 4; k++) level = Math.Max(level, Math.Abs(expected[e + k] - image[q + k]));
                if (level > 0) differing++;
                max = Math.Max(max, d);
                n++;
            }
        Assert.True(n > c.Width * c.Height / 2, $"{label}: only {n} pixels compared");
        var mean = sum / n;
        output.WriteLine($"{label}: mean ΔE2000 {mean:F4}, max {max:F3}, {n} px, {differing} differ by ≥ 1 level");
        return mean;
    }

    private static ColorDifference.Lab Lab(TransferCurve curve, byte[] premultiplied, int o)
    {
        double a = premultiplied[o + 3] / 255.0;
        double C(int i) => a == 0 ? 0 : curve.ToLinear(premultiplied[o + i] / 255.0 / a);
        return ColorDifference.FromLinearSrgb(C(0), C(1), C(2));
    }

    /// <summary>Saturated RGB ramps (red across, green down, blue diagonal), optionally tagged with an ICC profile.</summary>
    private static string WriteImage(DirectoryInfo root, string name, byte[]? icc)
    {
        var path = Path.Combine(root.FullName, name);
        using var xy = NetVips.Image.Xyz(Width, Height);
        using var r = xy[0] * (255.0 / (Width - 1));
        using var g = xy[1] * (255.0 / (Height - 1));
        using var bl = (xy[0] + xy[1]) * (255.0 / (Width + Height - 2));
        using var rgb = r.Bandjoin(g, bl).Cast(Enums.BandFormat.Uchar).Copy(interpretation: Enums.Interpretation.Srgb);
        using var tagged = icc is null ? rgb.Copy() : rgb.Mutate(m => m.Set(GValue.BlobType, "icc-profile-data", icc));
        tagged.Pngsave(path, compression: 1);
        return path;
    }
}
