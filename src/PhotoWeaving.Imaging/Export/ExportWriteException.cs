namespace PhotoWeaving.Imaging.Export;

/// <summary>
/// Writing one output file failed (encoder error, access denied, disk full, locked target). <see cref="Path"/> names the
/// final file; <see cref="Exception.InnerException"/> holds the original failure.
/// </summary>
public sealed class ExportWriteException(string path, Exception inner)
    : IOException($"Cannot write {path}: {inner.Message}", inner)
{
    /// <summary>Full path of the output file that was being written.</summary>
    public string Path { get; } = path;
}
