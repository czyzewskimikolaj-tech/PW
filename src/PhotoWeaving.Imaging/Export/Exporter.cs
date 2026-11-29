using System.Diagnostics;
using System.Runtime.ExceptionServices;
using NetVips;
using PhotoWeaving.Core.Geometry;
using PhotoWeaving.Imaging.Import;

namespace PhotoWeaving.Imaging.Export;

/// <summary>
/// Writes an export: one pass over the source tiles, band by band, feeds one libvips pipeline per target
/// (full resolution or downscaled), each reading its own virtual TIFF on its own thread. Every target is written to a
/// temporary file in its directory and renamed over the target only when all targets succeeded; on cancellation or error
/// the temporary files are deleted and existing target files stay untouched. RAM is bounded by two bands plus the
/// libvips pipelines, independent of the canvas height.
/// </summary>
public static class Exporter
{
    private static readonly int[] BandHeights = [1024, 512, 256, 128, 64, 32, 16];

    public static ExportResult Run(ExportJob job, IProgress<double>? progress = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(job);
        var src = job.Source;
        if (src.Width < 1 || src.Height < 1 || src.TileSize < 1) throw new ArgumentException("source has no pixels or no tile size", nameof(job));
        if (job.Targets.Count == 0) throw new ArgumentException("no targets", nameof(job));
        var blocks = ExportChecks.Check(job);
        if (blocks.Count > 0) throw new ExportBlockedException(blocks);
        cancellationToken.ThrowIfCancellationRequested();
        VipsSetup.Ensure();

        var sw = Stopwatch.StartNew();
        int bpp = src.PixelFormat == TilePixelFormat.RgbaF32Premultiplied ? 16 : 4;
        int bandHeight = ChooseBandHeight(job.Options, src, bpp);
        var plans = job.Targets.Select((t, i) => new TargetPlan(t, i, src)).ToList();
        long tileCalls = 0;

        using (var store = new BandStore(src.Width, src.Height, bandHeight, bpp, plans.Count))
        {
            var consumers = plans
                .Select(p => Task.Factory.StartNew(() => Consume(p, store, src.PixelFormat), CancellationToken.None,
                    TaskCreationOptions.LongRunning, TaskScheduler.Default))
                .ToArray();
            try
            {
                tileCalls = Produce(store, src, job.Options, progress, cancellationToken);
            }
            catch (Exception e)
            {
                store.Fail(e);
            }

            Task.WaitAll(consumers);
            var failure = store.Failure;
            if (failure is not null)
            {
                foreach (var p in plans) TryDelete(p.TempPath);
                if (failure is OperationCanceledException && cancellationToken.IsCancellationRequested)
                    throw new OperationCanceledException("export cancelled", failure, cancellationToken);
                ExceptionDispatchInfo.Capture(failure).Throw();
            }
        }

        var files = new List<ExportedFile>();
        try
        {
            foreach (var p in plans)
            {
                try
                {
                    File.Move(p.TempPath, p.FinalPath, overwrite: true);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    throw new ExportWriteException(p.FinalPath, e);
                }
                files.Add(new ExportedFile(p.FinalPath, p.Target.Format, p.Width, p.Height, new FileInfo(p.FinalPath).Length));
            }
        }
        catch
        {
            foreach (var p in plans) TryDelete(p.TempPath);
            throw;
        }

        progress?.Report(1.0);
        return new ExportResult(files, bandHeight, tileCalls, sw.Elapsed);
    }

    private static int ChooseBandHeight(ExportOptions options, ITileSource src, int bpp)
    {
        if (options.BandHeight is { } fixedHeight)
        {
            if (fixedHeight < 1 || fixedHeight > src.TileSize) throw new ArgumentOutOfRangeException(nameof(options), "BandHeight must be 1..TileSize");
            return fixedHeight;
        }

        foreach (int h in BandHeights)
            if (h <= src.TileSize && 2L * src.Width * h * bpp <= options.BandBufferBudgetBytes) return h;
        return Math.Min(BandHeights[^1], src.TileSize);
    }

    private static unsafe long Produce(BandStore store, ITileSource src, ExportOptions options, IProgress<double>? progress, CancellationToken ct)
    {
        int tileSize = src.TileSize;
        int tilesPerBand = (src.Width + tileSize - 1) / tileSize;
        int stride = checked((int)store.RowBytes);
        var po = new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = Math.Max(1, options.TileParallelism) };
        long calls = 0;
        for (int band = 0; band < store.BandCount; band++)
        {
            ct.ThrowIfCancellationRequested();
            byte* slot = store.BeginProduce(band);
            if (slot is null) return calls;
            int y0 = band * store.BandHeight, rows = Math.Min(store.BandHeight, src.Height - y0);
            try
            {
                Parallel.For(0, tilesPerBand, po, t =>
                {
                    int x0 = t * tileSize, w = Math.Min(tileSize, src.Width - x0);
                    int length = (rows - 1) * stride + w * store.BytesPerPixel;
                    var dest = new Span<byte>(slot + (long)x0 * store.BytesPerPixel, length);
                    src.RenderTile(new TileRect(x0, y0, w, rows), dest, stride, ct);
                    Interlocked.Increment(ref calls);
                });
            }
            catch (AggregateException ae) when (ae.InnerExceptions.Count >= 1)
            {
                ExceptionDispatchInfo.Capture(ae.InnerExceptions[0]).Throw();
            }

            store.Publish(band);
            progress?.Report(0.99 * (band + 1) / store.BandCount);
        }

        return calls;
    }

    private static void Consume(TargetPlan plan, BandStore store, TilePixelFormat master)
    {
        var tiff = new VirtualTiff(plan.CreateRows(store, master));
        var owned = new List<Image>();
        try
        {
            using var source = new SourceCustom();
            source.OnRead += tiff.Read;
            source.OnSeek += tiff.Seek;
            var loaded = Image.NewFromSource(source, access: Enums.Access.Sequential, failOn: Enums.FailOn.Error);
            owned.Add(loaded);
            var image = loaded.Copy(interpretation: plan.Target.BitsPerSample == 16 ? Enums.Interpretation.Rgb16 : Enums.Interpretation.Srgb);
            owned.Add(image);
            var tagged = image.Mutate(m => m.Set(GValue.BlobType, "icc-profile-data", IccProfiles.For(plan.Target.Profile)));
            owned.Add(tagged);
            plan.Save(tagged);
            if (tiff.ReadFailure is not null) store.Fail(Unwrap(tiff.ReadFailure));
        }
        catch (Exception e)
        {
            store.Fail(tiff.ReadFailure is not null ? Unwrap(tiff.ReadFailure) : new ExportWriteException(plan.FinalPath, e, LowOnSpace(plan.TempPath)));
        }
        finally
        {
            for (int i = owned.Count - 1; i >= 0; i--) owned[i].Dispose();
            store.Finish(plan.Index);
        }
    }

    // A read that failed because the export stopped carries the original failure as inner exception.
    private static Exception Unwrap(Exception e) =>
        e is OperationCanceledException { InnerException: { } inner } && e.Message == "export stopped" ? inner : e;

    // Below this much free space a failed encoder write is taken as a full disk; one encoder buffer is far smaller.
    private const long LowSpaceBytes = 16L * 1024 * 1024;

    /// <summary>Whether the volume of <paramref name="path"/> is nearly full; false when the free space cannot be read.</summary>
    private static bool LowOnSpace(string path)
    {
        try
        {
            string? dir = Path.GetDirectoryName(path);
            return dir is not null && new DriveInfo(dir).AvailableFreeSpace < LowSpaceBytes;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private sealed class TargetPlan
    {
        public TargetPlan(ExportTarget target, int index, ITileSource src)
        {
            Target = target;
            Index = index;
            SourceColorSpace = src.ColorSpace;
            CanvasWidth = src.Width;
            CanvasHeight = src.Height;
            (Width, Height) = ExportChecks.OutputSize(src.Width, src.Height, target);
            FinalPath = Path.GetFullPath(target.Path);
            string dir = Path.GetDirectoryName(FinalPath)!;
            TempPath = Path.Combine(dir, $".{Path.GetFileName(FinalPath)}.{Guid.NewGuid():N}.part");
        }

        public ExportTarget Target { get; }

        public int Index { get; }

        public Core.Model.WorkingColorSpace SourceColorSpace { get; }

        public int CanvasWidth { get; }

        public int CanvasHeight { get; }

        public int Width { get; }

        public int Height { get; }

        public string FinalPath { get; }

        public string TempPath { get; }

        private bool Downscaled => Width != CanvasWidth || Height != CanvasHeight;

        public IRowProducer CreateRows(BandStore store, TilePixelFormat master)
        {
            var encoder = new RowEncoder(
                master,
                Target.KeepsAlpha ? null : Target.Background ?? ExportBackground.White,
                RgbConverter.Create(SourceColorSpace, Target.Profile),
                Target.BitsPerSample);
            return Downscaled
                ? new DownscaleRowProducer(store, encoder, Index, Width, Height)
                : new FullRowProducer(store, encoder, Index);
        }

        public void Save(Image image)
        {
            var t = Target;
            switch (t.Format)
            {
                case ExportFormat.Jpeg:
                    // No optimize_coding: libjpeg then buffers the DCT coefficients of the whole image (+1.2 GB at 108 Mpx).
                    image.Jpegsave(TempPath, q: t.Quality);
                    break;
                case ExportFormat.Png:
                    image.Pngsave(TempPath, compression: 6);
                    break;
                case ExportFormat.WebPLossy:
                    image.Webpsave(TempPath, q: t.Quality, effort: 4);
                    break;
                case ExportFormat.WebPLossless:
                    image.Webpsave(TempPath, lossless: true, effort: 4);
                    break;
                case ExportFormat.Tiff8:
                case ExportFormat.Tiff16:
                    bool big = ExportChecks.EstimatedBytes(Width, Height, t) > 3_500_000_000L;
                    image.Tiffsave(TempPath, compression: Enums.ForeignTiffCompression.Deflate, predictor: Enums.ForeignTiffPredictor.Horizontal, bigtiff: big);
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(image), t.Format, "unknown format");
            }
        }
    }
}
