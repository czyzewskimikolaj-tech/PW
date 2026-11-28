namespace PhotoWeaving.Core.Model;

/// <summary>
/// Reference to a source file as plain data. <see cref="Path"/> is the resolved (absolute) location; the path relative to
/// the project file is derived when saving (<see cref="Files.ProjectFile"/>). <see cref="Fingerprint"/> identifies the
/// file content seen at import or relink; null when not computed yet.
/// </summary>
public sealed record SourceFileRef(string Path)
{
    public SourceFingerprint? Fingerprint { get; init; }
}

/// <summary>Size and SHA-256 of a source file's bytes, used to detect a changed source.</summary>
/// <param name="Sha256">64 lower-case hexadecimal digits.</param>
public sealed record SourceFingerprint(long SizeBytes, string Sha256)
{
    public bool IsValid => SizeBytes >= 0 && Sha256 is { Length: 64 } && Sha256.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
}

/// <summary>
/// Placement of a source under the strip grid.
/// <list type="bullet">
/// <item><see cref="Offset"/>: source centre minus canvas centre, relative to the longer canvas side; +X right, +Y down.</item>
/// <item><see cref="Scale"/>: displayed length of the source's longer side divided by the canvas's longer side.</item>
/// <item><see cref="RotationDeg"/>: rotation about the source centre in degrees, clockwise on screen (y down). Not normalised.</item>
/// </list>
/// </summary>
public sealed record SourceTransform(RelPoint Offset, double Scale, double RotationDeg)
{
    public static readonly SourceTransform Default = new(RelPoint.Zero, 1.0, 0.0);
    public bool IsValid => Offset.IsFinite && double.IsFinite(Scale) && Scale > 0 && double.IsFinite(RotationDeg);
}

/// <summary>
/// Source image as data. <see cref="WidthPx"/>/<see cref="HeightPx"/> are the pixel size after EXIF orientation
///, as reported by the importer.
/// </summary>
public sealed record Source(SourceId Id, int WidthPx, int HeightPx, SourceFileRef File, SourceTransform Transform)
{
    public int LongSidePx => Math.Max(WidthPx, HeightPx);
}
