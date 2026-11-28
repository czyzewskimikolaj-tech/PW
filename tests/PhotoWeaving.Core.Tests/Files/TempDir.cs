using System.Security.Cryptography;

namespace PhotoWeaving.Core.Tests.Files;

/// <summary>Per-test temporary directory with generated files; removed on dispose.</summary>
internal sealed class TempDir : IDisposable
{
    public string Root { get; } = Path.Combine(Path.GetTempPath(), "pweave-tests", Guid.NewGuid().ToString("N"));

    public TempDir() => Directory.CreateDirectory(Root);

    public string PathOf(params string[] parts) => Path.Combine([Root, .. parts]);

    /// <summary>Writes <paramref name="length"/> pseudo-random bytes (seeded) and returns the full path.</summary>
    public string CreateFile(string relative, int length, int seed = 1)
    {
        var path = PathOf(relative.Split('/'));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var bytes = new byte[length];
        new Random(seed).NextBytes(bytes);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    /// <summary>Content hash and write time, to prove a file was not touched.</summary>
    public static (string Sha256, DateTime WriteUtc, long Length) Snapshot(string path) =>
        (Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path))), File.GetLastWriteTimeUtc(path), new FileInfo(path).Length);

    public void Dispose()
    {
        try
        {
            Directory.Delete(Root, recursive: true);
        }
        catch (IOException)
        {
        }
    }
}
