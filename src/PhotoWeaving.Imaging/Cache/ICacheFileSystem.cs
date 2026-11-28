namespace PhotoWeaving.Imaging.Cache;

/// <summary>
/// File-system operations used by <see cref="CacheStore"/>; replaced in tests to simulate a full disk, denied access or
/// failing writes. Methods throw the usual BCL exceptions (<see cref="IOException"/>, <see cref="UnauthorizedAccessException"/>).
/// </summary>
public interface ICacheFileSystem
{
    void CreateDirectory(string path);
    bool FileExists(string path);
    /// <summary>Full paths of the files directly in <paramref name="directory"/>.</summary>
    IEnumerable<string> EnumerateFiles(string directory);
    /// <summary>Exclusive handle that marks the directory as used by this process; the file is removed on dispose.</summary>
    Stream OpenLock(string path);
    /// <summary>New file for writing; fails if it exists.</summary>
    Stream CreateNew(string path);
    /// <summary>Read-only, shared for reading and deleting, random access.</summary>
    Stream OpenRead(string path);
    /// <summary>Atomic rename within the directory, replacing <paramref name="destination"/>.</summary>
    void Replace(string source, string destination);
    /// <summary>Deletes the file; no error when it does not exist.</summary>
    void Delete(string path);
    DateTime GetLastWriteTimeUtc(string path);
    /// <summary>Bytes available to this user on the volume holding <paramref name="directory"/>; null when unknown.</summary>
    long? GetAvailableFreeSpace(string directory);
    /// <summary>Flushes a stream from <see cref="CreateNew"/> to the device before it is renamed.</summary>
    void FlushToDisk(Stream stream);
}

/// <summary>The real file system.</summary>
public sealed class PhysicalCacheFileSystem : ICacheFileSystem
{
    public static readonly PhysicalCacheFileSystem Instance = new();

    public void CreateDirectory(string path) => Directory.CreateDirectory(path);
    public bool FileExists(string path) => File.Exists(path);
    public IEnumerable<string> EnumerateFiles(string directory) => Directory.EnumerateFiles(directory);

    public Stream OpenLock(string path) =>
        new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);

    public Stream CreateNew(string path) =>
        new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16);

    public Stream OpenRead(string path) =>
        new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 0, FileOptions.RandomAccess);

    public void Replace(string source, string destination) => File.Move(source, destination, overwrite: true);
    public void Delete(string path) => File.Delete(path);
    public DateTime GetLastWriteTimeUtc(string path) => File.GetLastWriteTimeUtc(path);

    public long? GetAvailableFreeSpace(string directory)
    {
        try
        {
            var full = Path.GetFullPath(directory);
            if (OperatingSystem.IsWindows())
            {
                var root = Path.GetPathRoot(full);
                if (string.IsNullOrEmpty(root) || root.StartsWith(@"\\", StringComparison.Ordinal)) return null;
                return new DriveInfo(root).AvailableFreeSpace;
            }
            // Unix: the volume is the mount point with the longest matching prefix.
            DriveInfo? best = null;
            var bestLength = -1;
            foreach (var drive in DriveInfo.GetDrives())
            {
                var root = drive.RootDirectory.FullName;
                var prefix = root.EndsWith('/') ? root : root + "/";
                if ((full == root.TrimEnd('/') || full.StartsWith(prefix, StringComparison.Ordinal) || root == "/")
                    && root.Length > bestLength)
                {
                    best = drive;
                    bestLength = root.Length;
                }
            }
            return best?.AvailableFreeSpace;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    public void FlushToDisk(Stream stream)
    {
        if (stream is FileStream fs) fs.Flush(flushToDisk: true);
        else stream.Flush();
    }
}
