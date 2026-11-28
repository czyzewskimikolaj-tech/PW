using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace G0;

public static class Program
{
    public static readonly Stopwatch Clock = Stopwatch.StartNew();

    [STAThread]
    public static int Main(string[] args)
    {
        string outDir = Arg(args, "--out") ?? "g0-out";
        Directory.CreateDirectory(outDir);
        try
        {
            if (args.Contains("--startup")) return Startup(outDir);
            if (Arg(args, "--perf") is { } ps) return Perf(int.Parse(ps));
            if (args.Contains("--selftest")) return SelfTest.Run(outDir, args.Contains("--quick"));
            if (Arg(args, "--write150") is { } fmt) return Write150.Run(fmt, outDir);
            if (Arg(args, "--dump-sksl") is { } ds) { Console.WriteLine(Scene.BuildSksl(Scene.Create(int.Parse(ds), 1000, 800, Enumerable.Range(0, 4).Select(i => Scene.MakeProxy(i, 64, 48)).ToArray(), false).Set, 4, new SampleCount())); return 0; }
            if (args.Contains("--write108")) return Write150.Run108(outDir, bez: !args.Contains("--nobez"), perTile: args.Contains("--tile-shader"), opaque: args.Contains("--opaque"));
            if (Arg(args, "--snapshot") is { } ss) return Snapshot(int.Parse(ss), outDir, Arg(args, "--at"));
            if (args.Contains("--compare")) return Compare.Run(args[Array.IndexOf(args, "--compare") + 1], args[Array.IndexOf(args, "--compare") + 2], outDir);
            int sets = int.TryParse(Arg(args, "--bench"), out var n) ? n : 3;
            var opt = new BenchOptions
            {
                Opaque = args.Contains("--opaque"),
                NoBez = args.Contains("--nobez"),
                Fill = args.Contains("--fill"),
                BezDirty = args.Contains("--bez-dirty"),
                BezHalf = args.Contains("--bez-half"),
                MotionScale = Arg(args, "--motion-scale") is { } msa ? double.Parse(msa, System.Globalization.CultureInfo.InvariantCulture) : 1.0,
            };
            if (!(opt.MotionScale > 0 && opt.MotionScale <= 1)) throw new ArgumentException("--motion-scale: 0 < value <= 1");
            return BenchApp.Run(sets, args.Contains("--bench"), args.Contains("--software"), outDir, args, opt);
        }
        catch (Exception e)
        {
            Console.Error.WriteLine(e);
            Notice("G0 error", e.GetType().Name + ": " + e.Message, "error");
            return 2;
        }
    }

    public static double Num(JsonNode? n) => n == null ? double.NaN : double.Parse(n.ToJsonString(), System.Globalization.CultureInfo.InvariantCulture);

    public static void Log(string msg) => Console.Error.WriteLine($"[{Clock.Elapsed.TotalSeconds,7:F1} s] {msg}");

    public static string? Arg(string[] args, string name)
    {
        int i = Array.IndexOf(args, name);
        return i >= 0 && i + 1 < args.Length && !args[i + 1].StartsWith("--") ? args[i + 1] : null;
    }

    static int Perf(int sets)
    {
        var proxies = Enumerable.Range(0, 4).Select(i => Scene.MakeProxy(i)).ToArray();
        Log("proxies");
        var scene = Scene.Create(sets, 14142, 10607, proxies, opaqueBackground: false);
        Log("scene");
        foreach (bool shadow in new[] { true, false })
        {
            scene.ShadowOn = shadow;
            scene.RenderCpu(5000, 4000, 64, 64, false);
            var sw0 = Stopwatch.StartNew();
            scene.RenderCpu(5000, 4000, 256, 256, false);
            Log($"shadow={shadow}: {sw0.Elapsed.TotalMilliseconds * 1000 / (256 * 256):F2} us/px (one thread)");
        }
        scene.ShadowOn = true;
        {
            // preview-sized bake with the per-strip cache, one strip dragged (as in the bench)
            var cache = new Scene.BezCache();
            double sc = 14142 / 1366.0;
            int bw = 1366, bh = (int)Math.Ceiling(10607 / sc);
            var times = new List<double>();
            for (int i = 0; i < 30; i++)
            {
                scene.Bez[1].Ctrl[1] = (5000 + 40 * i, 4000 + 30 * i);
                scene.RebuildBez(1);
                var swb = Stopwatch.StartNew();
                var b = scene.BakeBez(0, 0, sc, bw, bh, cache);
                times.Add(swb.Elapsed.TotalMilliseconds);
                b.A.Dispose(); b.B.Dispose();
            }
            var st = Stats(times.Skip(5).ToList());
            Log($"preview bake {bw}x{bh}, 1 of 4 strips re-baked: p50 {st.p50:F1} p95 {st.p95:F1} ms");
        }
        foreach (int size in new[] { 64, 64, 256, 1024 })
        {
            var sw = Stopwatch.StartNew();
            var b = scene.BakeBez(5000, 4000, 1.0, size, size);
            b.A.Dispose(); b.B.Dispose();
            Log($"bake {size}: {sw.Elapsed.TotalMilliseconds:F0} ms");
            sw.Restart();
            scene.RenderCpu(5000, 4000, size, size, false);
            Log($"{size}^2 render: {sw.Elapsed.TotalMilliseconds:F0} ms");
        }
        return 0;
    }

    /// <summary>Whole canvas on the CPU, downscaled to 1366 px, as PNG (visual check of the scene).</summary>
    static int Snapshot(int sets, string outDir, string? at)
    {
        var proxies = Enumerable.Range(0, 4).Select(i => Scene.MakeProxy(i)).ToArray();
        var scene = Scene.Create(sets, Write150.W, Write150.H, proxies, opaqueBackground: true);
        double scale = Write150.W / 1366.0, ox = 0, oy = 0;
        int w = 1366, h = (int)Math.Ceiling(Write150.H / scale);
        if (at != null) // "x,y,scale": 1366x768 view with top-left at canvas (x, y)
        {
            var v = at.Split(',').Select(t => double.Parse(t, System.Globalization.CultureInfo.InvariantCulture)).ToArray();
            (ox, oy, scale, h) = (v[0], v[1], v[2], 768);
        }
        var px = scene.RenderCpu(ox, oy, scale, w, h, false);
        var info = new SkiaSharp.SKImageInfo(w, h, SkiaSharp.SKColorType.Rgba8888, SkiaSharp.SKAlphaType.Premul);
        using var img = SkiaSharp.SKImage.FromPixelCopy(info, px);
        using var data = img.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100);
        File.WriteAllBytes(Path.Combine(outDir, $"snapshot-{sets}.png"), data.ToArray());
        Log($"snapshot {sets}: {w}x{h}, tex samples/px <= {scene.Samples.Total}");
        return 0;
    }

    static int Startup(string outDir)
    {
        using (var s = SkiaSharp.SKSurface.Create(new SkiaSharp.SKImageInfo(16, 16)))
            s.Canvas.Clear(SkiaSharp.SKColors.White);
        string vips = NetVips.NetVips.Version(0) + "." + NetVips.NetVips.Version(1) + "." + NetVips.NetVips.Version(2);
        var o = new JsonObject
        {
            ["mode"] = "startup",
            ["sinceProcessStartMs"] = (DateTime.Now - Process.GetCurrentProcess().StartTime).TotalMilliseconds,
            ["vips"] = vips,
            ["modules"] = ModuleReport(),
        };
        WriteJson(outDir, "startup.json", o, $"since start {o["sinceProcessStartMs"]!.GetValue<double>():F0} ms, vips {vips}, {o["modules"]!["summary"]}");
        return 0;
    }

    /// <summary>Native modules loaded by the process and whether any comes from an installed .NET.</summary>
    public static JsonObject ModuleReport()
    {
        var paths = new List<string>();
        try
        {
            foreach (ProcessModule m in Process.GetCurrentProcess().Modules) paths.Add(m.FileName ?? "");
        }
        catch (Exception e) { paths.Add("error: " + e.Message); }
        var fromDotnet = paths.Where(p => p.Contains(Path.DirectorySeparatorChar + "dotnet" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                                       && (p.Contains("shared", StringComparison.OrdinalIgnoreCase) || p.Contains("host", StringComparison.OrdinalIgnoreCase))).ToList();
        string baseDir = AppContext.BaseDirectory;
        var own = paths.Where(p => p.StartsWith(baseDir, StringComparison.OrdinalIgnoreCase) || p.EndsWith("G0.exe", StringComparison.OrdinalIgnoreCase)).ToList();
        return new JsonObject
        {
            ["baseDirectory"] = baseDir,
            ["processPath"] = Environment.ProcessPath,
            ["count"] = paths.Count,
            ["fromInstalledDotnet"] = new JsonArray(fromDotnet.Select(p => (JsonNode)p!).ToArray()),
            ["fromAppOrExtractDir"] = new JsonArray(own.Select(p => (JsonNode)Path.GetFileName(p)!).ToArray()),
            ["summary"] = $"modules {paths.Count}, from installed dotnet {fromDotnet.Count}",
        };
    }

    public static JsonObject Env() => new()
    {
        ["os"] = RuntimeInformation.OSDescription,
        ["rid"] = RuntimeInformation.RuntimeIdentifier,
        ["framework"] = RuntimeInformation.FrameworkDescription,
        ["cpus"] = Environment.ProcessorCount,
        ["skiasharp"] = typeof(SkiaSharp.SKImage).Assembly.GetName().Version?.ToString(),
        ["machine"] = RuntimeInformation.ProcessArchitecture.ToString(),
    };

    public static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    public static void WriteJson(string dir, string name, JsonObject o, string summary)
    {
        o["env"] ??= Env();
        File.WriteAllText(Path.Combine(dir, name), o.ToJsonString(JsonOpts));
        Console.WriteLine($"[{name}] {summary}");
        Notice("G0 " + Path.GetFileNameWithoutExtension(name), summary);
    }

    /// <summary>GitHub Actions annotation (only when running in Actions).</summary>
    public static void Notice(string title, string message, string level = "notice")
    {
        if (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true") return;
        string esc = message.Replace("%", "%25").Replace("\r", "%0D").Replace("\n", "%0A");
        Console.WriteLine($"::{level} title={title}::{esc}");
    }

    public static (double p50, double p95, double max, double mean) Stats(IReadOnlyList<double> v)
    {
        if (v.Count == 0) return (double.NaN, double.NaN, double.NaN, double.NaN);
        var s = v.OrderBy(x => x).ToArray();
        double P(double q) => s[Math.Min(s.Length - 1, (int)Math.Ceiling(q * s.Length) - 1)];
        return (P(0.50), P(0.95), s[^1], s.Average());
    }
}

/// <summary>Samples process memory on a background thread.</summary>
public sealed class MemSampler : IDisposable
{
    readonly Thread _t;
    volatile bool _stop;
    public long PeakWorkingSet, PeakPrivate;

    public MemSampler()
    {
        _t = new Thread(() =>
        {
            var p = Process.GetCurrentProcess();
            while (!_stop)
            {
                p.Refresh();
                PeakWorkingSet = Math.Max(PeakWorkingSet, p.WorkingSet64);
                PeakPrivate = Math.Max(PeakPrivate, p.PrivateMemorySize64);
                Thread.Sleep(25);
            }
        }) { IsBackground = true, Name = "mem" };
        _t.Start();
    }

    public void Dispose() { _stop = true; _t.Join(); }

    public static long OsPeakWorkingSet()
    {
        var p = Process.GetCurrentProcess();
        p.Refresh();
        return p.PeakWorkingSet64;
    }
}
