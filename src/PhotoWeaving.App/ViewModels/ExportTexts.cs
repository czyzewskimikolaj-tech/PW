using System.Globalization;
using PhotoWeaving.App.Localization;
using PhotoWeaving.Core.Model;
using PhotoWeaving.Imaging.Cache;
using PhotoWeaving.Imaging.Export;

namespace PhotoWeaving.App.ViewModels;

/// <summary>User texts of the export: format names and the reasons why a target is blocked, in the current language.</summary>
internal static class ExportTexts
{
    public static string Format(ExportFormat format) => Localizer.Instance[format switch
    {
        ExportFormat.Jpeg => "Export_Format_Jpeg",
        ExportFormat.Png => "Export_Format_Png",
        ExportFormat.WebPLossy => "Export_Format_WebPLossy",
        ExportFormat.WebPLossless => "Export_Format_WebPLossless",
        ExportFormat.Tiff8 => "Export_Format_Tiff8",
        _ => "Export_Format_Tiff16",
    }];

    public static string Profile(WorkingColorSpace profile) =>
        Localizer.Instance[profile == WorkingColorSpace.AdobeRgb ? "Export_Profile_AdobeRgb" : "Export_Profile_Srgb"];

    /// <summary>
    /// Why a target is blocked. <paramref name="readiness"/> explains <see cref="ExportBlockReason.FullResolutionUnavailable"/>
    /// and <see cref="ExportBlockReason.SourceWithoutProxy"/>; <paramref name="sourceNumber"/> maps a source to its 1-based
    /// position in the project; <paramref name="canvasLongSidePx"/> bounds <see cref="ExportBlockReason.InvalidLongSide"/>.
    /// </summary>
    public static string Block(ExportBlock block, ExportReadiness? readiness, Func<SourceId, int> sourceNumber, int canvasLongSidePx)
    {
        var c = CultureInfo.CurrentCulture;
        var l = Localizer.Instance;
        return block.Reason switch
        {
            ExportBlockReason.JpegSideLimit => string.Format(c, l["Export_Block_JpegSideLimit"], ExportLimits.JpegMaxSide, block.Width, block.Height),
            ExportBlockReason.WebPSideLimit => string.Format(c, l["Export_Block_WebPSideLimit"], ExportLimits.WebPMaxSide, block.Width, block.Height),
            ExportBlockReason.WebPPixelLimit => string.Format(c, l["Export_Block_WebPPixelLimit"], ExportLimits.WebPMaxPixels / 1e6,
                (double)block.Width * block.Height / 1e6),
            ExportBlockReason.JpegNeedsBackground => l["Export_Block_JpegNeedsBackground"],
            ExportBlockReason.TargetIsProjectSource => l["Export_Block_TargetIsProjectSource"],
            ExportBlockReason.TargetIsProjectFile => l["Export_Block_TargetIsProjectFile"],
            ExportBlockReason.DuplicateTarget => l["Export_Block_DuplicateTarget"],
            ExportBlockReason.TargetDirectoryMissing => l["Export_Block_TargetDirectoryMissing"],
            ExportBlockReason.InvalidLongSide => string.Format(c, l["Export_Block_InvalidLongSide"], canvasLongSidePx),
            ExportBlockReason.InvalidQuality => l["Export_Block_InvalidQuality"],
            ExportBlockReason.InsufficientDiskSpace => string.Format(c, l["Export_Block_InsufficientDiskSpace"],
                SourceTexts.Size(block.RequiredBytes), SourceTexts.Size(block.AvailableBytes)),
            ExportBlockReason.SourceWithoutProxy => string.Format(c, l["Export_Block_SourceWithoutProxy"],
                string.Join(", ", (readiness?.WithoutProxy ?? []).Select(sourceNumber).Order())),
            _ => string.Format(c, l["Export_Block_FullResolutionUnavailable"],
                Reasons(readiness), readiness?.MaxLongSidePx ?? ExportAvailability.DefaultProxyLongSidePx),
        };
    }

    /// <summary>Why full resolution is unavailable: one sentence per reason.</summary>
    public static string Reasons(ExportReadiness? readiness)
    {
        var reasons = readiness?.Reasons ?? ExportBlockReasons.PyramidsPending;
        var c = CultureInfo.CurrentCulture;
        var parts = new List<string>();
        if (reasons.HasFlag(ExportBlockReasons.CacheLimit))
            parts.Add(string.Format(c, Localizer.Instance["Export_Reason_CacheLimit"], SourceTexts.Size(readiness?.MissingLimitBytes ?? 0)));
        if (reasons.HasFlag(ExportBlockReasons.DiskSpace))
            parts.Add(string.Format(c, Localizer.Instance["Export_Reason_DiskSpace"], SourceTexts.Size(readiness?.MissingDiskBytes ?? 0)));
        if (reasons.HasFlag(ExportBlockReasons.CacheUnavailable)) parts.Add(Localizer.Instance["Export_Reason_CacheUnavailable"]);
        if (reasons.HasFlag(ExportBlockReasons.PyramidsPending) || parts.Count == 0) parts.Add(Localizer.Instance["Export_Reason_PyramidsPending"]);
        return string.Join(" ", parts);
    }
}
