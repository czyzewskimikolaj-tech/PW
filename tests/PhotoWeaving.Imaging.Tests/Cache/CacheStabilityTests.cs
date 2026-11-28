using PhotoWeaving.Imaging.Cache;
using Xunit.Abstractions;
using static PhotoWeaving.Imaging.Tests.Cache.CacheTestData;

namespace PhotoWeaving.Imaging.Tests.Cache;

/// <summary>Decision 41 (short stability tests): interrupted and damaged entries, descriptor leaks.</summary>
public class CacheStabilityTests
{
    [Fact]
    public void Truncated_entry_is_detected_removed_and_reported_missing()
    {
        using var dir = new TempDir();
        using var store = CacheStore.Open(new CacheSettings(dir.Path));
        Put(store, Key(0), Payload(0, 100_000));
        var path = EntryPath(dir.Path, Key(0));
        using (var f = new FileStream(path, FileMode.Open)) f.SetLength(f.Length - 7);
        var events = new List<CacheChangeKind>();
        store.Changed += (_, e) => events.Add(e.Kind);

        Assert.Equal(CacheLookupStatus.Corrupt, store.TryOpen(Key(0)).Status);
        Assert.False(File.Exists(path));
        Assert.False(store.Contains(Key(0)));
        Assert.Equal(0, store.GetStatus().UsedBytes);
        Assert.Equal([CacheChangeKind.Corrupt], events);
        Assert.Equal(CacheLookupStatus.Missing, store.TryOpen(Key(0)).Status);
        Put(store, Key(0), Payload(0, 100_000));
        Assert.Equal(Payload(0, 100_000), ReadAll(store, Key(0)));
    }

    [Fact]
    public void Damaged_entries_and_leftovers_are_removed_when_the_store_opens()
    {
        using var dir = new TempDir();
        using (var store = CacheStore.Open(new CacheSettings(dir.Path)))
        {
            for (var i = 0; i < 3; i++) Put(store, Key(i), Payload(i, 70_000));
        }
        using (var f = new FileStream(EntryPath(dir.Path, Key(0)), FileMode.Open)) f.SetLength(f.Length / 2);
        var bytes = File.ReadAllBytes(EntryPath(dir.Path, Key(1)));
        bytes[^40] ^= 0xFF; // block table
        File.WriteAllBytes(EntryPath(dir.Path, Key(1)), bytes);
        File.WriteAllBytes(EntryPath(dir.Path, Key(3)), Payload(9, 500)); // garbage under an entry name
        var tempEntry = dir.Sub(Key(4).Stem + ".0a1b2c3d.pwtmp");
        File.WriteAllBytes(tempEntry, Payload(4, 9000)); // interrupted write
        var tempIndex = dir.Sub("index.deadbeef.pwtmp");
        File.WriteAllText(tempIndex, "{");

        using (var store = CacheStore.Open(new CacheSettings(dir.Path)))
        {
            Assert.False(File.Exists(EntryPath(dir.Path, Key(0))));
            Assert.False(File.Exists(EntryPath(dir.Path, Key(1))));
            Assert.False(File.Exists(EntryPath(dir.Path, Key(3))));
            Assert.False(File.Exists(tempEntry));
            Assert.False(File.Exists(tempIndex));
            Assert.Equal(1, store.GetStatus().EntryCount);
            Assert.Equal(Payload(2, 70_000), ReadAll(store, Key(2)));
        }
    }

    [Fact]
    public void Bad_block_checksum_fails_the_read_and_removes_the_entry()
    {
        using var dir = new TempDir();
        using var store = CacheStore.Open(new CacheSettings(dir.Path));
        var payload = Payload(0, 5 * 65536);
        Put(store, Key(0), payload);
        var path = EntryPath(dir.Path, Key(0));
        var bytes = File.ReadAllBytes(path);
        var payloadOffset = bytes.Length - payload.Length - 4 * 5 - 32;
        bytes[payloadOffset + 3 * 65536 + 100] ^= 0x01;
        File.WriteAllBytes(path, bytes);
        var events = new List<CacheChangeKind>();
        store.Changed += (_, e) => events.Add(e.Kind);

        var open = store.TryOpen(Key(0));
        Assert.Equal(CacheLookupStatus.Hit, open.Status);
        using (var reader = open.Reader!)
        {
            var buffer = new byte[1000];
            Assert.True(reader.TryRead(65536, buffer));
            Assert.False(reader.TryRead(3 * 65536, buffer));
            Assert.True(reader.IsCorrupt);
            Assert.False(reader.TryRead(0, buffer));
            Assert.Throws<CacheEntryCorruptException>(() => reader.OpenStream().ReadExactly(buffer));
            Assert.False(store.Contains(Key(0)));
        }
        Assert.False(File.Exists(path));
        Assert.Equal([CacheChangeKind.Corrupt], events);
    }

    [Fact]
    public void Verify_all_detects_damage_anywhere()
    {
        using var dir = new TempDir();
        using var store = CacheStore.Open(new CacheSettings(dir.Path));
        var payload = Payload(0, 200_000);
        Put(store, Key(0), payload);
        var path = EntryPath(dir.Path, Key(0));
        var bytes = File.ReadAllBytes(path);
        bytes[bytes.Length - 32 - 4 * 4 - 10] ^= 0x80;
        File.WriteAllBytes(path, bytes);
        using var reader = store.TryOpen(Key(0)).Reader!;
        Assert.False(reader.VerifyAll());
        Assert.False(store.Contains(Key(0)));
    }
}

/// <summary>Counts process-wide descriptors in a child process (<see cref="IsolatedProcess"/>); serial, after the parallel collections.</summary>
[CollectionDefinition(nameof(DescriptorCountCollection), DisableParallelization = true)]
public class DescriptorCountCollection;

[Collection(nameof(DescriptorCountCollection))]
public class CacheDescriptorTests(ITestOutputHelper output)
{
    [LinuxFact]
    public void Repeated_write_and_delete_does_not_leak_file_descriptors()
    {
        IsolatedProcess.Run(output, typeof(CacheDescriptorTests), nameof(WriteAndDeleteScenario));
    }

    [IsolatedScenario]
    internal static void WriteAndDeleteScenario()
    {
        using var dir = new TempDir();
        using var store = CacheStore.Open(new CacheSettings(dir.Path, 1L << 20));
        var payload = Payload(0, 70_000);
        Put(store, Key(0), payload);
        ReadAll(store, Key(0));
        store.Remove(Key(0));
        var before = Directory.GetFiles("/proc/self/fd").Length;
        for (var i = 0; i < 200; i++)
        {
            var key = Key(i % 5);
            Put(store, key, payload);
            using (var reader = store.TryOpen(key).Reader!)
            {
                var buffer = new byte[1000];
                Assert.True(reader.TryRead(66_000, buffer));
            }
            var abandoned = store.BeginWrite(Key(100), 1000).Writer!;
            abandoned.TryWrite(payload.AsSpan(0, 1000));
            abandoned.Dispose();
            Assert.True(store.Remove(key));
        }
        var after = Directory.GetFiles("/proc/self/fd").Length;
        Assert.True(after <= before + 2, $"descriptors before {before}, after {after}");
        Assert.Empty(Directory.GetFiles(dir.Path, "*.pwtmp"));
        Assert.Empty(Directory.GetFiles(dir.Path, "*.pwc"));
    }
}
