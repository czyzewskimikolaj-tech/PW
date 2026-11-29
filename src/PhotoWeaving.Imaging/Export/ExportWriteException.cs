namespace PhotoWeaving.Imaging.Export;

/// <summary>
/// Writing one output file failed (encoder error, access denied, disk full, locked target). <see cref="Path"/> names the
/// final file; <see cref="Exception.InnerException"/> holds the original failure.
/// </summary>
public sealed class ExportWriteException(string path, Exception inner, bool diskFull = false)
    : IOException($"Cannot write {path}: {inner.Message}", inner)
{
    /// <summary>Full path of the output file that was being written.</summary>
    public string Path { get; } = path;

    /// <summary>
    /// The target volume had almost no free space left when the write failed. The encoder writes natively and reports
    /// a full disk only as a general save error, so the free space is checked when the failure is caught.
    /// </summary>
    public bool DiskFull { get; } = diskFull;
}
