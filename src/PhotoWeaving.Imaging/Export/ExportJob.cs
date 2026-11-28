using PhotoWeaving.Core.Model;

namespace PhotoWeaving.Imaging.Export;

/// <summary>Output file formats. PNG and TIFF are lossless, WebP has both modes.</summary>
public enum ExportFormat
{
    Jpeg,
    Png,
    WebPLossy,
    WebPLossless,
    Tiff8,
    Tiff16,
}

/// <summary>Background for flattening transparency, encoded in the working space, each channel 0–1.</summary>
public readonly record struct ExportBackground(double R, double G, double B)
{
    public static readonly ExportBackground White = new(1, 1, 1);
}

/// <summary>
/// One output file of an export.
/// <paramref name="LongSide"/>: null = full resolution, otherwise the longer side of a downscaled version (≤ canvas long side).
/// <paramref name="Quality"/>: 1–100, used by JPEG and lossy WebP.
/// <paramref name="Profile"/>: ICC profile embedded in the file; pixels are converted from the working space when it differs.
/// <paramref name="Background"/>: flattens transparency (RGB output); required for JPEG, optional for the other formats,
/// which keep alpha when it is null.
/// </summary>
public sealed record ExportTarget(
    string Path,
    ExportFormat Format,
    WorkingColorSpace Profile = WorkingColorSpace.Srgb,
    int? LongSide = null,
    int Quality = 90,
    ExportBackground? Background = null)
{
    public bool KeepsAlpha => Background is null && Format != ExportFormat.Jpeg;

    public int BitsPerSample => Format == ExportFormat.Tiff16 ? 16 : 8;
}

/// <summary>Tuning knobs; defaults suit the reference laptop (process RAM ≤ 1536 MB).</summary>
public sealed record ExportOptions
{
    public static readonly ExportOptions Default = new();

    /// <summary>Rows rendered per band; null = the largest of 1024, 512, … 16 whose two band buffers fit <see cref="BandBufferBudgetBytes"/>.</summary>
    public int? BandHeight { get; init; }

    /// <summary>Memory for the two band buffers shared by all targets.</summary>
    public long BandBufferBudgetBytes { get; init; } = 256L << 20;

    /// <summary>Tiles of one band rendered concurrently.</summary>
    public int TileParallelism { get; init; } = Environment.ProcessorCount;

    /// <summary>Free bytes for a directory; null = unknown (no block). Default: <see cref="DriveInfo.AvailableFreeSpace"/>.</summary>
    public Func<string, long?> FreeSpace { get; init; } = ExportChecks.DefaultFreeSpace;
}

/// <summary>
/// One export: one pass over the tiles of <see cref="Source"/> feeds every target.
/// <see cref="ProjectFilePath"/> and <see cref="SourcePaths"/> are never overwritten.
/// </summary>
public sealed record ExportJob(ITileSource Source, IReadOnlyList<ExportTarget> Targets)
{
    public string? ProjectFilePath { get; init; }

    public IReadOnlyList<string> SourcePaths { get; init; } = [];

    /// <summary>State of the project's sources; null = not checked (the caller guarantees every source can be read).</summary>
    public ExportReadiness? Readiness { get; init; }

    public ExportOptions Options { get; init; } = ExportOptions.Default;
}

public sealed record ExportedFile(string Path, ExportFormat Format, int Width, int Height, long Bytes);

/// <param name="TileCalls">Calls of <see cref="ITileSource.RenderTile"/> made by the export.</param>
public sealed record ExportResult(IReadOnlyList<ExportedFile> Files, int BandHeight, long TileCalls, TimeSpan Elapsed);
