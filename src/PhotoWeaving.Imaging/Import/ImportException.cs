namespace PhotoWeaving.Imaging.Import;

/// <summary>Why a source cannot be imported. The UI maps the code to a localised message.</summary>
public enum ImportErrorCode
{
    /// <summary>Content is not JPEG, PNG, WebP or TIFF, or its pixel layout is outside v1 (e.g. float TIFF, Lab).</summary>
    UnsupportedFormat,
    /// <summary>Damaged or truncated file (includes an empty file).</summary>
    Corrupt,
    /// <summary>Width × height above 150 Mpx (<see cref="Core.Model.CanvasLimits.MaxPixels"/>).</summary>
    TooLarge,
    /// <summary>CMYK image; CMYK is outside v1.</summary>
    Cmyk,
    /// <summary>File missing, a directory, locked or not readable.</summary>
    Inaccessible,
}

/// <summary>Typed import failure. Native libvips errors never escape the importer in any other form.</summary>
public sealed class ImportException : Exception
{
    public ImportException(ImportErrorCode code, string path, string message, Exception? inner = null)
        : base(message, inner)
    {
        Code = code;
        Path = path;
    }

    public ImportErrorCode Code { get; }

    /// <summary>Full path of the source the error refers to.</summary>
    public string Path { get; }
}
