using System.Security.Cryptography;
using PhotoWeaving.Core.Model;

namespace PhotoWeaving.Core.Files;

/// <summary>State of a source file compared with the fingerprint stored in the project.</summary>
public enum SourceFileState
{
    /// <summary>Same size and SHA-256 as stored.</summary>
    Unchanged,
    /// <summary>No file at the source path: relink it (<see cref="SourceFiles.Relink"/>).</summary>
    Missing,
    /// <summary>Different size or SHA-256: warn and rebuild the proxy.</summary>
    Changed,
    /// <summary>The project stores no fingerprint, so the file cannot be compared; treat as changed for caches.</summary>
    Unverified,
}

/// <summary>Result of checking one source file.</summary>
/// <param name="Current">Fingerprint of the file now on disk (null when missing).</param>
public sealed record SourceCheck(SourceId Id, SourceFileState State, SourceFingerprint? Current)
{
    /// <summary>The proxy and tile cache built from the old content must be rebuilt.</summary>
    public bool NeedsProxyRebuild => State is SourceFileState.Changed or SourceFileState.Unverified;
}

/// <summary>Result of pointing a source at another file; transform, strip sets and overrides are kept.</summary>
public sealed record RelinkResult(Project Project, SourceCheck Check);

/// <summary>
/// Byte-level access to source files: fingerprints, change detection, relinking. Files are opened read-only and never
/// decoded (no image I/O in Core); reading sources never modifies them.
/// </summary>
public static class SourceFiles
{
    private const int BufferSize = 1 << 20;

    /// <summary>Size and SHA-256 of the file's bytes, read sequentially with a shared read-only handle.</summary>
    public static SourceFingerprint ComputeFingerprint(string path, CancellationToken cancel = default)
    {
        using var fs = OpenRead(path);
        return Hash(fs, cancel);
    }

    internal static FileStream OpenRead(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 0, FileOptions.SequentialScan);

    internal static SourceFingerprint Hash(Stream stream, CancellationToken cancel, Stream? copyTo = null,
        IProgress<long>? progress = null)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[BufferSize];
        long total = 0;
        int read;
        while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
        {
            cancel.ThrowIfCancellationRequested();
            sha.AppendData(buffer, 0, read);
            copyTo?.Write(buffer, 0, read);
            total += read;
            progress?.Report(read);
        }
        return new SourceFingerprint(total, Convert.ToHexStringLower(sha.GetHashAndReset()));
    }

    /// <summary>Compares the file at the source path with its stored fingerprint. A size difference skips hashing.</summary>
    public static SourceCheck Check(Source source, CancellationToken cancel = default)
    {
        var path = source.File.Path;
        var info = new FileInfo(path);
        if (!info.Exists)
            return new SourceCheck(source.Id, SourceFileState.Missing, null);
        var stored = source.File.Fingerprint;
        if (stored is not null && stored.SizeBytes != info.Length)
            return new SourceCheck(source.Id, SourceFileState.Changed, ComputeFingerprint(path, cancel));
        var current = ComputeFingerprint(path, cancel);
        var state = stored is null ? SourceFileState.Unverified
            : stored == current ? SourceFileState.Unchanged
            : SourceFileState.Changed;
        return new SourceCheck(source.Id, state, current);
    }

    public static IReadOnlyList<SourceCheck> CheckAll(Project project, CancellationToken cancel = default) =>
        project.Sources.Select(s => Check(s, cancel)).ToList();

    /// <summary>
    /// Points source <paramref name="id"/> at <paramref name="newPath"/> (a moved or replaced file) and stores the new
    /// fingerprint. Only the file reference changes, so the edit is undoable like any other. The check reports
    /// <see cref="SourceFileState.Changed"/> when the new file's content differs from the stored fingerprint.
    /// </summary>
    public static RelinkResult Relink(Project project, SourceId id, string newPath, CancellationToken cancel = default)
    {
        var source = project.GetSource(id);
        var full = Path.GetFullPath(newPath);
        var current = ComputeFingerprint(full, cancel);
        var stored = source.File.Fingerprint;
        var state = stored is null ? SourceFileState.Unverified
            : stored == current ? SourceFileState.Unchanged
            : SourceFileState.Changed;
        var next = ProjectEdits.SetSourceFile(project, id, new SourceFileRef(full) { Fingerprint = current });
        return new RelinkResult(next, new SourceCheck(id, state, current));
    }

    /// <summary>Accepts the content now on disk as the source (after the warning and proxy rebuild): stores its fingerprint.</summary>
    public static Project AcceptCurrent(Project project, SourceCheck check)
    {
        if (check.Current is null) throw new ArgumentException("Missing source has no current fingerprint.", nameof(check));
        var source = project.GetSource(check.Id);
        return ProjectEdits.SetSourceFile(project, check.Id, source.File with { Fingerprint = check.Current });
    }
}
