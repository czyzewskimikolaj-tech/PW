namespace PhotoWeaving.Imaging.Export;

/// <summary>Format limits. The WebP pixel limit comes from measurement.</summary>
public static class ExportLimits
{
    public const int JpegMaxSide = 65_500;
    public const int WebPMaxSide = 16_383;
    public const long WebPMaxPixels = 20_000_000;

    /// <summary>Added to the estimated size of each file (headers, metadata, ICC).</summary>
    public const long PerFileOverheadBytes = 1L << 20;

    /// <summary>Kept free on the target volume after the export.</summary>
    public const long FreeSpaceMarginBytes = 64L << 20;
}

/// <summary>Why a target cannot be exported.</summary>
public enum ExportBlockReason
{
    JpegSideLimit,
    WebPSideLimit,
    WebPPixelLimit,
    JpegNeedsBackground,
    TargetIsProjectSource,
    TargetIsProjectFile,
    DuplicateTarget,
    TargetDirectoryMissing,
    InvalidLongSide,
    InvalidQuality,
    InsufficientDiskSpace,

    /// <summary>A project source has no proxy (loading or failed), so nothing can be rendered (<see cref="ExportReadiness.WithoutProxy"/>).</summary>
    SourceWithoutProxy,

    /// <summary>
    /// The output is larger than <see cref="ExportReadiness.MaxLongSidePx"/> while some sources work on the proxy only
    ///; why: <see cref="ExportReadiness.Reasons"/>.
    /// </summary>
    FullResolutionUnavailable,
}

/// <summary>A blocked target. <see cref="RequiredBytes"/>/<see cref="AvailableBytes"/> are set for <see cref="ExportBlockReason.InsufficientDiskSpace"/>.</summary>
public sealed record ExportBlock(int TargetIndex, ExportBlockReason Reason, int Width = 0, int Height = 0, long RequiredBytes = 0, long AvailableBytes = 0);

public sealed class ExportBlockedException(IReadOnlyList<ExportBlock> blocks)
    : InvalidOperationException("Export blocked: " + string.Join(", ", blocks.Select(b => $"#{b.TargetIndex} {b.Reason}")))
{
    public IReadOnlyList<ExportBlock> Blocks { get; } = blocks;
}

/// <summary>Checks run before an export starts; the export dialog can call <see cref="Check"/> to grey out formats.</summary>
public static class ExportChecks
{
    private static readonly StringComparison PathComparison =
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    /// <summary>Output size of a target: the canvas, or the canvas scaled so that its longer side is <see cref="ExportTarget.LongSide"/>.</summary>
    public static (int Width, int Height) OutputSize(int canvasWidth, int canvasHeight, ExportTarget target)
    {
        if (target.LongSide is not { } side) return (canvasWidth, canvasHeight);
        int longSide = Math.Max(canvasWidth, canvasHeight);
        double scale = (double)side / longSide;
        int w = canvasWidth >= canvasHeight ? side : Math.Max(1, (int)Math.Round(canvasWidth * scale));
        int h = canvasWidth >= canvasHeight ? Math.Max(1, (int)Math.Round(canvasHeight * scale)) : side;
        return (w, h);
    }

    /// <summary>
    /// Upper estimate of the written file: uncompressed samples plus <see cref="ExportLimits.PerFileOverheadBytes"/>, for every
    /// format (deflate, PNG and lossless WebP stay below raw size plus a fraction of a percent; lossy formats far below).
    /// </summary>
    public static long EstimatedBytes(int width, int height, ExportTarget target)
    {
        int channels = target.KeepsAlpha ? 4 : 3;
        return (long)width * height * channels * (target.BitsPerSample / 8) + ExportLimits.PerFileOverheadBytes;
    }

    /// <summary>
    /// Blocks from the state of the project's sources (<see cref="ExportJob.Readiness"/>) for a render of
    /// <paramref name="width"/> × <paramref name="height"/>: every target when a source has no proxy, and targets above
    /// <see cref="ExportReadiness.MaxLongSidePx"/> when full resolution is unavailable.
    /// </summary>
    public static IReadOnlyList<ExportBlock> CheckReadiness(ExportReadiness readiness, int width, int height, IReadOnlyList<ExportTarget> targets)
    {
        ArgumentNullException.ThrowIfNull(readiness);
        ArgumentNullException.ThrowIfNull(targets);
        var blocks = new List<ExportBlock>();
        int longSide = Math.Max(width, height);
        for (int i = 0; i < targets.Count; i++)
        {
            var t = targets[i];
            if (t.LongSide is { } ls && (ls < 1 || ls > longSide)) continue;
            var (w, h) = OutputSize(width, height, t);
            if (readiness.WithoutProxy.Count > 0) blocks.Add(new ExportBlock(i, ExportBlockReason.SourceWithoutProxy, w, h));
            else if (!readiness.FullResolutionAllowed && Math.Max(w, h) > readiness.MaxLongSidePx)
                blocks.Add(new ExportBlock(i, ExportBlockReason.FullResolutionUnavailable, w, h));
        }

        return blocks;
    }

    public static IReadOnlyList<ExportBlock> Check(ExportJob job)
    {
        ArgumentNullException.ThrowIfNull(job);
        var blocks = new List<ExportBlock>();
        var src = job.Source;
        if (job.Readiness is { } readiness) blocks.AddRange(CheckReadiness(readiness, src.Width, src.Height, job.Targets));
        int longSide = Math.Max(src.Width, src.Height);
        var protectedSources = job.SourcePaths.Select(Full).ToList();
        string? projectFile = job.ProjectFilePath is null ? null : Full(job.ProjectFilePath);
        var seen = new List<string>();
        var needByRoot = new Dictionary<string, (long Bytes, string Dir, List<int> Targets)>(StringComparer.FromComparison(PathComparison));

        for (int i = 0; i < job.Targets.Count; i++)
        {
            var t = job.Targets[i];
            if (t.LongSide is { } ls && (ls < 1 || ls > longSide))
            {
                blocks.Add(new ExportBlock(i, ExportBlockReason.InvalidLongSide));
                continue;
            }

            var (w, h) = OutputSize(src.Width, src.Height, t);
            if (t.Quality is < 1 or > 100) blocks.Add(new ExportBlock(i, ExportBlockReason.InvalidQuality, w, h));
            if (t.Format == ExportFormat.Jpeg)
            {
                if (Math.Max(w, h) > ExportLimits.JpegMaxSide) blocks.Add(new ExportBlock(i, ExportBlockReason.JpegSideLimit, w, h));
                if (t.Background is null) blocks.Add(new ExportBlock(i, ExportBlockReason.JpegNeedsBackground, w, h));
            }
            else if (t.Format is ExportFormat.WebPLossy or ExportFormat.WebPLossless)
            {
                if (Math.Max(w, h) > ExportLimits.WebPMaxSide) blocks.Add(new ExportBlock(i, ExportBlockReason.WebPSideLimit, w, h));
                if ((long)w * h > ExportLimits.WebPMaxPixels) blocks.Add(new ExportBlock(i, ExportBlockReason.WebPPixelLimit, w, h));
            }

            string path = Full(t.Path);
            if (protectedSources.Any(s => string.Equals(s, path, PathComparison)))
                blocks.Add(new ExportBlock(i, ExportBlockReason.TargetIsProjectSource, w, h));
            if (projectFile is not null && string.Equals(projectFile, path, PathComparison))
                blocks.Add(new ExportBlock(i, ExportBlockReason.TargetIsProjectFile, w, h));
            if (seen.Any(s => string.Equals(s, path, PathComparison)))
                blocks.Add(new ExportBlock(i, ExportBlockReason.DuplicateTarget, w, h));
            seen.Add(path);

            string dir = System.IO.Path.GetDirectoryName(path)!;
            if (!Directory.Exists(dir))
            {
                blocks.Add(new ExportBlock(i, ExportBlockReason.TargetDirectoryMissing, w, h));
                continue;
            }

            // Targets on one root are summed (on Linux every path has root "/": conservative).
            string root = System.IO.Path.GetPathRoot(path) ?? dir;
            var need = needByRoot.TryGetValue(root, out var n) ? n : (0L, dir, new List<int>());
            need.Item3.Add(i);
            needByRoot[root] = (need.Item1 + EstimatedBytes(w, h, t), need.Item2, need.Item3);
        }

        foreach (var (_, (bytes, dir, targets)) in needByRoot)
        {
            long? free = job.Options.FreeSpace(dir);
            long required = bytes + ExportLimits.FreeSpaceMarginBytes;
            if (free is { } f && f < required)
            {
                foreach (int i in targets)
                {
                    var (w, h) = OutputSize(src.Width, src.Height, job.Targets[i]);
                    blocks.Add(new ExportBlock(i, ExportBlockReason.InsufficientDiskSpace, w, h, required, f));
                }
            }
        }

        return blocks;
    }

    public static long? DefaultFreeSpace(string directory)
    {
        try
        {
            return new DriveInfo(directory).AvailableFreeSpace;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    private static string Full(string path) => System.IO.Path.GetFullPath(path);
}
