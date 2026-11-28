using System.Security.Cryptography;
using System.Text;
using PhotoWeaving.Core.Model;
using PhotoWeaving.Imaging.Cache;

namespace PhotoWeaving.Imaging.Tests.Cache;

/// <summary>Real files, simulated free space, denied directories and failing writes.</summary>
internal sealed class SimulatedFileSystem : ICacheFileSystem
{
    private readonly PhysicalCacheFileSystem _real = PhysicalCacheFileSystem.Instance;

    /// <summary>Free bytes per directory; null result = unknown. Default: plenty.</summary>
    public Func<string, long?> FreeSpace { get; set; } = _ => 1L << 50;
    public HashSet<string> DeniedDirectories { get; } = new(StringComparer.Ordinal);
    /// <summary>When set, a file from <see cref="CreateNew"/> throws IOException once it holds this many bytes.</summary>
    public long? FailWritesAfterBytes { get; set; }

    /// <summary>Volume of <paramref name="capacity"/> bytes holding only the entry and temporary files of <paramref name="directory"/>.</summary>
    public static Func<string, long?> Volume(string directory, long capacity) => d =>
        d == directory
            ? capacity - Directory.EnumerateFiles(directory).Where(f => f.EndsWith(".pwc") || f.EndsWith(".pwtmp"))
                .Sum(f => new FileInfo(f).Length)
            : 1L << 50;

    private void Check(string path)
    {
        if (DeniedDirectories.Any(d => path == d || path.StartsWith(d + Path.DirectorySeparatorChar, StringComparison.Ordinal)))
            throw new UnauthorizedAccessException($"Access to the path '{path}' is denied.");
    }

    public void CreateDirectory(string path)
    {
        Check(path);
        _real.CreateDirectory(path);
    }

    public bool FileExists(string path) => _real.FileExists(path);
    public IEnumerable<string> EnumerateFiles(string directory) => _real.EnumerateFiles(directory);

    public Stream OpenLock(string path)
    {
        Check(path);
        return _real.OpenLock(path);
    }

    public Stream CreateNew(string path)
    {
        Check(path);
        var inner = _real.CreateNew(path);
        return FailWritesAfterBytes is long limit ? new FailingStream(inner, limit) : inner;
    }

    /// <summary>Every stream handed out by <see cref="OpenRead"/>, in order.</summary>
    public List<Stream> ReadStreams { get; } = [];

    public Stream OpenRead(string path)
    {
        var stream = _real.OpenRead(path);
        lock (ReadStreams) ReadStreams.Add(stream);
        return stream;
    }
    public void Replace(string source, string destination) => _real.Replace(source, destination);
    public void Delete(string path) => _real.Delete(path);
    public DateTime GetLastWriteTimeUtc(string path) => _real.GetLastWriteTimeUtc(path);
    public long? GetAvailableFreeSpace(string directory) => FreeSpace(directory);
    public void FlushToDisk(Stream stream) => stream.Flush();

    private sealed class FailingStream(Stream inner, long limit) : Stream
    {
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => inner.Length;
        public override long Position { get => inner.Position; set => throw new NotSupportedException(); }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            if (inner.Length + buffer.Length > limit) throw new IOException("There is not enough space on the disk.");
            inner.Write(buffer);
        }

        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));
        public override void Flush() => inner.Flush();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing) inner.Dispose();
            base.Dispose(disposing);
        }
    }
}

internal sealed class TempDir : IDisposable
{
    public TempDir()
    {
        Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "pw-cch-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path);
    }

    public string Path { get; }
    public string Sub(string name) => System.IO.Path.Combine(Path, name);

    public void Dispose()
    {
        try
        {
            Directory.Delete(Path, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Best effort; the OS cleans the temp directory.
        }
    }
}

internal static class CacheTestData
{
    public static SourceFingerprint Fingerprint(int i) =>
        new(1000 + i, Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("source-" + i))));

    public static CacheKey Key(int i, string kind = CacheKinds.Pyramid) => new(Fingerprint(i), kind, "test=1");

    public static byte[] Payload(int seed, int length)
    {
        var data = new byte[length];
        new Random(seed).NextBytes(data);
        return data;
    }

    /// <summary>Writes and commits an entry in uneven chunks; asserts success.</summary>
    public static long Put(CacheStore store, CacheKey key, byte[] payload, long? estimate = null)
    {
        var start = store.BeginWrite(key, estimate ?? payload.Length);
        Assert.True(start.Started, $"BeginWrite refused: {start.Refusal}");
        using var writer = start.Writer!;
        var pos = 0;
        var step = 7919;
        while (pos < payload.Length)
        {
            var n = Math.Min(step, payload.Length - pos);
            Assert.True(writer.TryWrite(payload.AsSpan(pos, n)), $"TryWrite failed: {writer.Failure}");
            pos += n;
            step = step * 3 % 70001 + 1;
        }
        var result = writer.Commit();
        Assert.True(result.Committed, $"Commit failed: {result.Refusal}");
        return result.FileBytes;
    }

    public static byte[] ReadAll(CacheStore store, CacheKey key)
    {
        var open = store.TryOpen(key);
        Assert.Equal(CacheLookupStatus.Hit, open.Status);
        using var reader = open.Reader!;
        var data = new byte[reader.Length];
        Assert.True(reader.TryRead(0, data));
        return data;
    }

    public static long FileBytes(CacheKey key, long payload) => CacheEntryFormat.FileLength(payload, key);

    public static string EntryPath(string dir, CacheKey key) => System.IO.Path.Combine(dir, key.Stem + ".pwc");
}
