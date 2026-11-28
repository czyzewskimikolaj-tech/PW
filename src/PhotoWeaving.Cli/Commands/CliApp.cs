using System.Diagnostics;
using System.Globalization;
using PhotoWeaving.Cli.Export;
using PhotoWeaving.Core.Geometry;
using PhotoWeaving.Core.Model;
using PhotoWeaving.Imaging.Cache;
using PhotoWeaving.Imaging.Export;
using PhotoWeaving.Render;

namespace PhotoWeaving.Cli.Commands;

/// <summary>Streams and hooks of one Cli invocation; tests run commands in-process through it.</summary>
public sealed record CliContext(TextWriter Out, TextWriter Err, CancellationToken Cancellation)
{
    /// <summary>Export progress 0–1, in addition to the <c>--progress</c> lines.</summary>
    public IProgress<double>? Progress { get; init; }
}

/// <summary>Commands of <c>PhotoWeaving.Cli</c>: headless render and export of a <c>.pweave</c>.</summary>
public static class CliApp
{
    public const string Usage = """
        usage: PhotoWeaving.Cli <command> [options]

          version
          scene <dir> [--mpx M | --size WxH] [--sources 1-4] [--kind woven|sine|bezier]
                [--source-format jpeg|png|tiff8|tiff16] [--source-alpha] [--source-scale S]
              Generates source images and <dir>/scene.pweave; prints the project path.
          render <project.pweave> <out.png|out.tif> [--rect X,Y,W,H] [--bits 8|16] [common]
              Full-resolution render of the canvas or a rectangle of it.
          export <project.pweave> --target PATH [target options] [--target PATH ...] [--fragment F] [common]
              Target options apply to the preceding --target: --format jpeg|png|webp|webp-lossless|tiff8|tiff16
              --long-side N  --quality 1-100  --profile srgb|adobergb  --background white|black|#RRGGBB
              --fragment F: full-resolution targets only; exports a centred full-width band of F of the rows
              and reports the time extrapolated to the whole canvas.
          inspect <image> [--width N] [--height N] [--bits 8|16] [--alpha yes|no] [--profile srgb|adobergb|none]
              Prints the file's dimensions, depth, alpha and profile; exit 6 when an expected value differs.

          common: --renderer shader|reference (default shader; blocks over the SkSL size limit use reference)
                  --source ID=PATH (relink a moved source, repeatable)  --cache DIR  --cache-limit-gb N
                  --wait-timeout SECONDS  --threads N  --band-height N  --repeat N  --progress
                  --stats: one line per run (time, process peak RAM, RSS after a full GC) and the median of the runs

        exit codes: 0 ok, 1 failure, 2 usage, 3 project file, 4 sources, 5 export blocked, 6 inspect mismatch, 130 cancelled
        """;

    private static readonly HashSet<string> Flags = ["source-alpha", "progress", "stats"];

    public static int Run(string[] args, CliContext context)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(context);
        var command = args.Length > 0 ? args[0] : "help";
        try
        {
            var parsed = CliArgs.Parse(args.Skip(1), Flags);
            return command switch
            {
                "version" => Version(context),
                "scene" => Scene(parsed, context),
                "render" => Render(parsed, context),
                "export" => Export(parsed, context),
                "inspect" => Inspect.Run(parsed, context),
                "help" or "--help" or "-h" => Help(context, ExitCodes.Ok),
                _ => Help(context, ExitCodes.Usage),
            };
        }
        catch (CliException e)
        {
            context.Err.WriteLine("error: " + e.Message);
            return e.ExitCode;
        }
        catch (OperationCanceledException)
        {
            context.Err.WriteLine("cancelled");
            return ExitCodes.Cancelled;
        }
        catch (ExportBlockedException e)
        {
            context.Err.WriteLine("error: export blocked: " + string.Join(", ", e.Blocks.Select(b => b.Reason)));
            return ExitCodes.Blocked;
        }
        catch (SourcesNotReadyException e)
        {
            context.Err.WriteLine("error: " + e.Message);
            return ExitCodes.Sources;
        }
        catch (Exception e)
        {
            context.Err.WriteLine($"error: {e.GetType().Name}: {e.Message}");
            return ExitCodes.Failure;
        }
    }

    private static int Help(CliContext context, int code)
    {
        (code == ExitCodes.Ok ? context.Out : context.Err).WriteLine(Usage);
        return code;
    }

    private static int Version(CliContext context)
    {
        var px = RenderInfo.SmokeRenderCpu(new SkiaSharp.SKColor(10, 20, 30, 255));
        var version = typeof(CliApp).Assembly.GetName().Version;
        context.Out.WriteLine($"PhotoWeaving.Cli {version} skia={RenderInfo.SkiaVersion} vips={NetVips.NetVips.Version(0)}.{NetVips.NetVips.Version(1)} smoke={px}");
        return ExitCodes.Ok;
    }

    private static int Scene(CliArgs args, CliContext context)
    {
        var dir = args.Required(0, "scene directory");
        var mpx = args.Double("mpx", 0.0001, CanvasLimits.MaxPixels / 1e6);
        var size = args.Value("size");
        if (mpx is not null && size is not null) throw new CliException(ExitCodes.Usage, "Give --mpx or --size, not both.");
        var (w, h) = mpx is { } m ? SceneSpec.CanvasFor(m) : size is not null ? ParseSize(size) : (1500, 1000);
        var spec = new SceneSpec(w, h,
            args.Int("sources", 1, ProjectLimits.MaxSources) ?? 2,
            Enum<SceneKind>("kind", args.Value("kind") ?? "woven"),
            args.Value("source-format") is { } sf ? Enum<SceneSourceFormat>("source-format", sf) : SceneSourceFormat.Jpeg,
            args.Flag("source-alpha"))
        {
            SourceScale = args.Double("source-scale", 0.01, 4) ?? 1,
        };
        args.EnsureAllUsed(1);
        var watch = Stopwatch.StartNew();
        var path = SceneGenerator.Write(dir, spec, context.Cancellation);
        context.Out.WriteLine(path);
        context.Err.WriteLine(Invariant($"scene {w}x{h} ({w * (long)h / 1e6:F1} Mpx), {spec.Sources} sources {spec.SourceFormat}, {watch.Elapsed.TotalSeconds:F1} s"));
        return ExitCodes.Ok;
    }

    private static int Render(CliArgs args, CliContext context)
    {
        var project = args.Required(0, "project file");
        var output = args.Required(1, "output file");
        var bits = args.Int("bits", 8, 16) ?? 8;
        if (bits is not (8 or 16)) throw new CliException(ExitCodes.Usage, "--bits: expected 8 or 16.");
        var format = TargetOptions.FormatOf(output) switch
        {
            ExportFormat.Png when bits == 8 => ExportFormat.Png,
            ExportFormat.Tiff8 => bits == 16 ? ExportFormat.Tiff16 : ExportFormat.Tiff8,
            _ => throw new CliException(ExitCodes.Usage, "render writes .png (8 bit) or .tif (8 or 16 bit)."),
        };
        var rect = args.Value("rect") is { } r ? ParseRect(r) : (TileRect?)null;
        var common = Common.Read(args);
        args.EnsureAllUsed(2);
        return RunExport(project, [new ExportTarget(Path.GetFullPath(output), format)], common, context, rect is null ? null : _ => rect, null);
    }

    private static int Export(CliArgs args, CliContext context)
    {
        var project = args.Required(0, "project file");
        var targets = TargetOptions.Parse(args);
        var fragment = args.Double("fragment", 1e-6, 1);
        var common = Common.Read(args);
        args.EnsureAllUsed(1);
        Func<Canvas, TileRect?>? region = null;
        if (fragment is { } f)
        {
            if (targets.Any(t => t.LongSide is not null))
                throw new CliException(ExitCodes.Usage, "--fragment works with full-resolution targets only (no --long-side).");
            region = c =>
            {
                var rows = Math.Clamp((int)Math.Round(c.HeightPx * f), 1, c.HeightPx);
                return new TileRect(0, (c.HeightPx - rows) / 2, c.WidthPx, rows);
            };
        }

        return RunExport(project, targets, common, context, region, fragment);
    }

    private static int RunExport(string projectPath, IReadOnlyList<ExportTarget> targets, Common common, CliContext context,
        Func<Canvas, TileRect?>? region, double? fragment)
    {
        var total = Stopwatch.StartNew();
        using var session = ProjectSession.Open(projectPath, common.Relinks, common.Cache, common.Wait, context.Err, context.Cancellation);
        var prepare = total.Elapsed;
        var project = session.Project;
        var shaders = new List<ShaderTileRenderer>();
        var (rendererName, renderer) = common.RendererFor(shaders);
        var area = region?.Invoke(project.Canvas);
        if (area is { } r && (r.X + r.Width > project.Canvas.WidthPx || r.Y + r.Height > project.Canvas.HeightPx))
            throw new CliException(ExitCodes.Usage, $"--rect {r.X},{r.Y},{r.Width},{r.Height} is outside the canvas {project.Canvas.WidthPx}x{project.Canvas.HeightPx}.");
        var request = new ProjectExportRequest(project, session.Sources, targets)
        {
            ProjectFilePath = session.ProjectPath,
            Renderer = renderer,
            Region = area,
            Options = ExportOptions.Default with
            {
                TileParallelism = common.Threads ?? ExportOptions.Default.TileParallelism,
                BandHeight = common.BandHeight,
            },
        };

        var blocks = ProjectExport.Check(request);
        if (blocks.Count > 0)
        {
            foreach (var b in blocks) context.Err.WriteLine("error: " + Describe(b, targets));
            return ExitCodes.Blocked;
        }

        var times = new List<double>();
        for (var run = 1; run <= common.Repeat; run++)
        {
            lock (shaders) shaders.Clear();
            var progress = new ProgressLines(common.Progress ? context.Err : null, context.Progress);
            var result = ProjectExport.Run(request, progress, context.Cancellation);
            times.Add(result.Elapsed.TotalSeconds);
            foreach (var file in result.Files)
                context.Out.WriteLine(Invariant($"wrote {file.Path} {file.Width}x{file.Height} {file.Format} {file.Bytes} B"));
            if (!common.Stats) continue;

            using var self = Process.GetCurrentProcess();
            var peak = self.PeakWorkingSet64;
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
            self.Refresh();
            var (w, h) = area is { } a ? (a.Width, a.Height) : (project.Canvas.WidthPx, project.Canvas.HeightPx);
            var line = Invariant($"stats run={run}/{common.Repeat} renderer={rendererName} width={w} height={h} prepare_s={prepare.TotalSeconds:F2} export_s={result.Elapsed.TotalSeconds:F2} peak_ram_mb={peak >> 20} rss_after_mb={self.WorkingSet64 >> 20} private_after_mb={self.PrivateMemorySize64 >> 20}");
            lock (shaders)
                if (shaders.Count > 0)
                    line += Invariant($" reference_blocks={shaders.Sum(x => x.ReferenceBlocks)} blocks={shaders.Sum(x => x.Blocks)}");
            if (fragment is { } f)
                line += Invariant($" fragment={f:G4} canvas={project.Canvas.WidthPx}x{project.Canvas.HeightPx} export_s_full_estimate={result.Elapsed.TotalSeconds * project.Canvas.HeightPx / h:F2}");
            context.Out.WriteLine(line);
        }

        if (common.Stats && times.Count > 1)
        {
            var sorted = times.Order().ToList();
            var median = sorted.Count % 2 == 1 ? sorted[sorted.Count / 2] : (sorted[sorted.Count / 2 - 1] + sorted[sorted.Count / 2]) / 2;
            context.Out.WriteLine(Invariant($"stats-median runs={times.Count} export_s={median:F2}"));
        }

        return ExitCodes.Ok;
    }

    private static string Describe(ExportBlock b, IReadOnlyList<ExportTarget> targets)
    {
        var name = b.TargetIndex >= 0 && b.TargetIndex < targets.Count ? targets[b.TargetIndex].Path : "#" + b.TargetIndex;
        var detail = b.Reason switch
        {
            ExportBlockReason.JpegNeedsBackground => "JPEG needs --background",
            ExportBlockReason.InsufficientDiskSpace => Invariant($"needs {b.RequiredBytes >> 20} MB, {b.AvailableBytes >> 20} MB free"),
            ExportBlockReason.FullResolutionUnavailable => "some sources work on the proxy only (cache limit or disk); raise --cache-limit-gb",
            ExportBlockReason.SourceWithoutProxy => "a source has no proxy",
            ExportBlockReason.TargetDirectoryMissing => "the directory does not exist",
            _ when b.Width > 0 => Invariant($"{b.Width}x{b.Height}"),
            _ => "",
        };
        return $"export blocked for {name}: {b.Reason}" + (detail.Length > 0 ? $" ({detail})" : "");
    }

    internal static (int, int) ParseSize(string value)
    {
        var parts = value.ToLowerInvariant().Split('x');
        if (parts.Length != 2) throw new CliException(ExitCodes.Usage, $"--size: expected WxH, got '{value}'.");
        return (CliArgs.ParseInt("size", parts[0], 1, CanvasLimits.MaxSidePx), CliArgs.ParseInt("size", parts[1], 1, CanvasLimits.MaxSidePx));
    }

    private static TileRect ParseRect(string value)
    {
        var p = value.Split(',');
        if (p.Length != 4) throw new CliException(ExitCodes.Usage, $"--rect: expected X,Y,W,H, got '{value}'.");
        var n = p.Select(s => CliArgs.ParseInt("rect", s.Trim(), 0, CanvasLimits.MaxSidePx)).ToArray();
        if (n[2] < 1 || n[3] < 1) throw new CliException(ExitCodes.Usage, "--rect: width and height must be positive.");
        return new TileRect(n[0], n[1], n[2], n[3]);
    }

    internal static T Enum<T>(string option, string value) where T : struct, Enum =>
        System.Enum.TryParse<T>(value.Replace("-", "", StringComparison.Ordinal), ignoreCase: true, out var v) && System.Enum.IsDefined(v)
            ? v
            : throw new CliException(ExitCodes.Usage, $"--{option}: expected {string.Join(", ", System.Enum.GetNames<T>().Select(n => n.ToLowerInvariant()))}, got '{value}'.");

    internal static string Invariant(FormattableString s) => s.ToString(CultureInfo.InvariantCulture);

    /// <summary>Options shared by render and export.</summary>
    private sealed record Common(IReadOnlyDictionary<int, string> Relinks, CacheSettings Cache, TimeSpan Wait, string? Renderer,
        int? Threads, int? BandHeight, int Repeat, bool Progress, bool Stats)
    {
        public static readonly string DefaultCacheDirectory = Path.Combine(Path.GetTempPath(), "PhotoWeaving.Cli", "cache");

        public static Common Read(CliArgs args)
        {
            var relinks = new Dictionary<int, string>();
            foreach (var v in args.Values("source"))
            {
                var eq = v.IndexOf('=', StringComparison.Ordinal);
                if (eq <= 0) throw new CliException(ExitCodes.Usage, $"--source: expected ID=PATH, got '{v}'.");
                var id = CliArgs.ParseInt("source", v[..eq], 0, int.MaxValue);
                if (!relinks.TryAdd(id, Path.GetFullPath(v[(eq + 1)..]))) throw new CliException(ExitCodes.Usage, $"--source {id} given twice.");
            }

            var limit = args.Double("cache-limit-gb", 0.01, 1 << 20);
            var cache = new CacheSettings(Path.GetFullPath(args.Value("cache") ?? DefaultCacheDirectory),
                limit is { } gb ? (long)(gb * CacheSettings.GiB) : CacheSettings.DefaultLimitBytes);
            var renderer = args.Value("renderer");
            if (renderer is not (null or "shader" or "reference"))
                throw new CliException(ExitCodes.Usage, $"--renderer: expected shader or reference, got '{renderer}'.");
            return new Common(relinks, cache, TimeSpan.FromSeconds(args.Int("wait-timeout", 1, 86_400) ?? 3600), renderer,
                args.Int("threads", 1, 256), args.Int("band-height", 16, 4096), args.Int("repeat", 1, 100) ?? 1,
                args.Flag("progress"), args.Flag("stats"));
        }

        /// <summary>Renderer factory; shader renderers it creates are added to <paramref name="created"/> (for <c>--stats</c>).</summary>
        public (string Name, TileRendererFactory Factory) RendererFor(ICollection<ShaderTileRenderer> created)
        {
            if (Renderer == "reference") return ("reference", ProjectRender.ReferenceRenderer);
            return ("shader", (project, sources, frame) =>
            {
                var r = ShaderTileRenderer.Create(project, sources, frame);
                lock (created) created.Add(r);
                return r;
            });
        }
    }

    /// <summary>Progress forwarded to a hook and, with <c>--progress</c>, printed every 10%.</summary>
    private sealed class ProgressLines(TextWriter? err, IProgress<double>? hook) : IProgress<double>
    {
        private readonly Lock _gate = new();
        private int _printed = -1;

        public void Report(double value)
        {
            hook?.Report(value);
            if (err is null) return;
            var step = (int)Math.Floor(value * 10);
            lock (_gate)
            {
                if (step <= _printed) return;
                _printed = step;
                err.WriteLine(Invariant($"progress {step * 10}%"));
            }
        }
    }
}
