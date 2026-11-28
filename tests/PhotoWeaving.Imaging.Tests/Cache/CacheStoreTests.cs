using PhotoWeaving.Imaging.Cache;
using static PhotoWeaving.Imaging.Tests.Cache.CacheTestData;

namespace PhotoWeaving.Imaging.Tests.Cache;

public class CacheStoreTests
{
    [Fact]
    public void Entry_round_trips_with_random_reads_and_stream()
    {
        using var dir = new TempDir();
        using var store = CacheStore.Open(new CacheSettings(dir.Path));
        var key = Key(1);
        var payload = Payload(1, 3 * 65536 + 12345);
        var fileBytes = Put(store, key, payload);

        Assert.Equal(FileBytes(key, payload.Length), fileBytes);
        Assert.Equal(fileBytes, new FileInfo(EntryPath(dir.Path, key)).Length);
        Assert.Empty(Directory.GetFiles(dir.Path, "*.pwtmp"));
        var open = store.TryOpen(key);
        Assert.Equal(CacheLookupStatus.Hit, open.Status);
        using var reader = open.Reader!;
        Assert.Equal(payload.Length, reader.Length);
        var rng = new Random(5);
        for (var i = 0; i < 50; i++)
        {
            var offset = rng.Next(payload.Length);
            var buffer = new byte[rng.Next(0, Math.Min(150_000, payload.Length - offset) + 1)];
            Assert.True(reader.TryRead(offset, buffer));
            Assert.True(payload.AsSpan(offset, buffer.Length).SequenceEqual(buffer));
        }
        using var stream = reader.OpenStream();
        var copy = new MemoryStream();
        stream.CopyTo(copy);
        Assert.Equal(payload, copy.ToArray());
        Assert.True(reader.VerifyAll());
    }

    [Fact]
    public void Empty_entry_round_trips()
    {
        using var dir = new TempDir();
        using var store = CacheStore.Open(new CacheSettings(dir.Path));
        Put(store, Key(1), []);
        Assert.Empty(ReadAll(store, Key(1)));
    }

    [Fact]
    public void Changed_source_fingerprint_misses_the_old_entry()
    {
        using var dir = new TempDir();
        using var store = CacheStore.Open(new CacheSettings(dir.Path));
        Put(store, new CacheKey(Fingerprint(1), CacheKinds.Proxy, "long=2560"), Payload(1, 100));
        Assert.Equal(CacheLookupStatus.Missing, store.TryOpen(new CacheKey(Fingerprint(2), CacheKinds.Proxy, "long=2560")).Status);
        Assert.Equal(CacheLookupStatus.Missing, store.TryOpen(new CacheKey(Fingerprint(1), CacheKinds.Proxy, "long=1024")).Status);
        Assert.Equal(CacheLookupStatus.Missing, store.TryOpen(new CacheKey(Fingerprint(1), CacheKinds.Pyramid, "long=2560")).Status);
        Assert.Equal(CacheLookupStatus.Hit, store.TryOpen(new CacheKey(Fingerprint(1), CacheKinds.Proxy, "long=2560")).Status);
    }

    [Fact]
    public void Entries_and_access_order_survive_reopening()
    {
        using var dir = new TempDir();
        var size = 10_000;
        var limit = 3 * FileBytes(Key(0), size);
        using (var store = CacheStore.Open(new CacheSettings(dir.Path, limit)))
        {
            for (var i = 0; i < 3; i++) Put(store, Key(i), Payload(i, size));
            ReadAll(store, Key(0));
        }
        using (var store = CacheStore.Open(new CacheSettings(dir.Path, limit)))
        {
            Assert.Equal(3, store.GetStatus().EntryCount);
            Put(store, Key(3), Payload(3, size));
            Assert.True(store.Contains(Key(0)));
            Assert.False(store.Contains(Key(1)));
            Assert.True(store.Contains(Key(2)));
            Assert.Equal(Payload(0, size), ReadAll(store, Key(0)));
        }
    }

    [Fact]
    public void Write_over_the_limit_is_refused_without_evicting()
    {
        using var dir = new TempDir();
        var limit = 2 * FileBytes(Key(0), 1000) + 100;
        using var store = CacheStore.Open(new CacheSettings(dir.Path, limit));
        Put(store, Key(0), Payload(0, 1000));
        using var pin = store.Pin([Key(0)]);
        Put(store, Key(1), Payload(1, 1000));
        var start = store.BeginWrite(Key(2), 5000);
        Assert.False(start.Started);
        Assert.Equal(CacheRefusalReason.CacheLimit, start.Refusal!.Reason);
        Assert.Equal(FileBytes(Key(2), 5000) + FileBytes(Key(0), 1000) - limit, start.Refusal.MissingLimitBytes);
        Assert.True(store.Contains(Key(0)));
        Assert.True(store.Contains(Key(1)));
    }

    [Fact]
    public void Pinned_entries_survive_clear_and_eviction()
    {
        using var dir = new TempDir();
        var size = 4000;
        var limit = 3 * FileBytes(Key(0), size);
        using var store = CacheStore.Open(new CacheSettings(dir.Path, limit));
        for (var i = 0; i < 3; i++) Put(store, Key(i), Payload(i, size));
        var pin = store.Pin([Key(0)]);
        Put(store, Key(3), Payload(3, size));
        Assert.True(store.Contains(Key(0)));
        Assert.False(store.Contains(Key(1)));

        var status = store.GetStatus();
        Assert.Equal(FileBytes(Key(0), size), status.PinnedBytes);
        var freed = store.Clear();
        Assert.Equal(2 * FileBytes(Key(0), size), freed);
        Assert.True(store.Contains(Key(0)));
        Assert.Equal(1, store.GetStatus().EntryCount);
        pin.Dispose();
        pin.Dispose();
        Assert.False(store.IsPinned(Key(0)));
        store.Clear();
        Assert.Equal(0, store.GetStatus().UsedBytes);
    }

    [Fact]
    public void Open_reader_blocks_eviction()
    {
        using var dir = new TempDir();
        var size = 4000;
        using var store = CacheStore.Open(new CacheSettings(dir.Path, 2 * FileBytes(Key(0), size)));
        Put(store, Key(0), Payload(0, size));
        Put(store, Key(1), Payload(1, size));
        using (store.TryOpen(Key(0)).Reader)
        using (store.TryOpen(Key(1)).Reader)
        {
            Assert.Equal(CacheRefusalReason.CacheLimit, store.BeginWrite(Key(2), size).Refusal!.Reason);
        }
        Put(store, Key(2), Payload(2, size));
        Assert.False(store.Contains(Key(0)));
    }

    [Fact]
    public void Lower_limit_evicts_least_recently_used_at_once()
    {
        using var dir = new TempDir();
        var size = 4000;
        var one = FileBytes(Key(0), size);
        using var store = CacheStore.Open(new CacheSettings(dir.Path, 10 * one));
        for (var i = 0; i < 4; i++) Put(store, Key(i), Payload(i, size));
        ReadAll(store, Key(0));
        var events = new List<CacheChangedEventArgs>();
        store.Changed += (_, e) => events.Add(e);

        store.Reconfigure(store.Settings.WithLimit(2 * one));

        Assert.True(store.Contains(Key(0)));
        Assert.True(store.Contains(Key(3)));
        Assert.False(store.Contains(Key(1)));
        Assert.False(store.Contains(Key(2)));
        Assert.Equal(2 * one, store.GetStatus().UsedBytes);
        Assert.Equal([CacheChangeKind.Evicted, CacheChangeKind.Reconfigured], events.Select(e => e.Kind));
        Assert.Equal([Key(1), Key(2)], events[0].Keys);
    }

    [Fact]
    public void Growing_entry_reserves_more_space_and_stops_at_the_limit()
    {
        using var dir = new TempDir();
        var limit = FileBytes(Key(0), 300_000);
        using var store = CacheStore.Open(new CacheSettings(dir.Path, limit));
        Put(store, Key(0), Payload(0, 200_000), estimate: 0);
        Assert.Equal(FileBytes(Key(0), 200_000), store.GetStatus().UsedBytes);

        var writer = store.BeginWrite(Key(1), 0).Writer!;
        Assert.True(writer.TryWrite(Payload(1, 150_000)));
        Assert.False(store.Contains(Key(0)));
        Assert.False(writer.TryWrite(Payload(2, 200_000)));
        Assert.Equal(CacheRefusalReason.CacheLimit, writer.Failure!.Reason);
        Assert.False(writer.Commit().Committed);
        writer.Dispose();
        Assert.Empty(Directory.GetFiles(dir.Path, "*.pwtmp"));
        Assert.Equal(0, store.GetStatus().UsedBytes);
    }

    [Fact]
    public void Free_disk_minimum_is_kept_after_every_write()
    {
        using var dir = new TempDir();
        var fs = new SimulatedFileSystem();
        var minFree = 100_000L;
        fs.FreeSpace = SimulatedFileSystem.Volume(dir.Path, minFree + 50_000);
        using var store = CacheStore.Open(new CacheSettings(dir.Path, 1L << 40, minFree), fs);
        Put(store, Key(0), Payload(0, 20_000));
        var start = store.BeginWrite(Key(1), 60_000);
        Assert.False(start.Started);
        Assert.Equal(CacheRefusalReason.DiskSpace, start.Refusal!.Reason);
        Assert.Equal(0, start.Refusal.MissingLimitBytes);
        Assert.Equal(FileBytes(Key(1), 60_000) - (50_000 - FileBytes(Key(0), 20_000)) - FileBytes(Key(0), 20_000),
            start.Refusal.MissingDiskBytes);

        Put(store, Key(2), Payload(2, 40_000));
        Assert.False(store.Contains(Key(0)));
        Assert.True(fs.FreeSpace(dir.Path) >= minFree);
    }

    [Fact]
    public void Stream_view_throws_typed_exception_on_refusal()
    {
        using var dir = new TempDir();
        using var store = CacheStore.Open(new CacheSettings(dir.Path, FileBytes(Key(0), 1000)));
        using var writer = store.BeginWrite(Key(0), 0).Writer!;
        var stream = writer.AsStream();
        stream.Write(Payload(0, 1000));
        var e = Assert.Throws<CacheWriteException>(() => stream.Write(Payload(1, 10)));
        Assert.Equal(CacheRefusalReason.CacheLimit, e.Refusal.Reason);
    }

    [Fact]
    public void Disk_error_during_write_discards_the_entry()
    {
        using var dir = new TempDir();
        var fs = new SimulatedFileSystem { FailWritesAfterBytes = 50_000 };
        using var store = CacheStore.Open(new CacheSettings(dir.Path), fs);
        using var writer = store.BeginWrite(Key(0), 100_000).Writer!;
        Assert.False(writer.TryWrite(Payload(0, 100_000)));
        Assert.Equal(CacheRefusalReason.IoError, writer.Failure!.Reason);
        Assert.Empty(Directory.GetFiles(dir.Path, "*.pwtmp"));
        Assert.Equal(0, store.GetStatus().UsedBytes);
        Assert.False(store.Contains(Key(0)));
    }

    [Fact]
    public void Abandoned_writer_leaves_nothing()
    {
        using var dir = new TempDir();
        using var store = CacheStore.Open(new CacheSettings(dir.Path));
        var writer = store.BeginWrite(Key(0), 1000).Writer!;
        writer.TryWrite(Payload(0, 500));
        Assert.Equal(CacheRefusalReason.WriteInProgress, store.BeginWrite(Key(0), 1000).Refusal!.Reason);
        writer.Dispose();
        Assert.Empty(Directory.GetFiles(dir.Path, "*.pwtmp"));
        Assert.Equal(0, store.GetStatus().UsedBytes);
        Put(store, Key(0), Payload(0, 500));
        Assert.Equal(CacheRefusalReason.AlreadyExists, store.BeginWrite(Key(0), 10).Refusal!.Reason);
        Assert.True(store.Remove(Key(0)));
        Put(store, Key(0), Payload(1, 10));
    }

    [Fact]
    public void Write_in_progress_is_discarded_when_the_directory_changes()
    {
        using var dir = new TempDir();
        using var store = CacheStore.Open(new CacheSettings(dir.Sub("a")));
        var writer = store.BeginWrite(Key(0), 1000).Writer!;
        writer.TryWrite(Payload(0, 1000));
        store.Reconfigure(store.Settings.WithDirectory(dir.Sub("b")));
        var result = writer.Commit();
        Assert.False(result.Committed);
        Assert.Equal(CacheRefusalReason.StoreChanged, result.Refusal!.Reason);
        Assert.Empty(Directory.GetFiles(dir.Sub("a"), "*.pwtmp"));
        Assert.False(store.Contains(Key(0)));
        Assert.Equal(0, store.GetStatus().UsedBytes);
    }

    /// <summary>A write within its reservation stops at the next call after a directory change,
    /// not only at <see cref="CacheEntryWriter.Commit"/>.</summary>
    [Fact]
    public void Write_in_progress_stops_at_its_next_write_when_the_directory_changes()
    {
        using var dir = new TempDir();
        using var store = CacheStore.Open(new CacheSettings(dir.Sub("a")));
        using var writer = store.BeginWrite(Key(0), 100_000).Writer!;
        Assert.True(writer.TryWrite(Payload(0, 1000)));
        store.Reconfigure(store.Settings.WithDirectory(dir.Sub("b")));

        Assert.False(writer.TryWrite(Payload(1, 1000)));
        Assert.Equal(CacheRefusalReason.StoreChanged, writer.Failure!.Reason);
        Assert.Equal(1000, writer.BytesWritten);
        Assert.Empty(Directory.GetFiles(dir.Sub("a"), "*.pwtmp"));
        Assert.Equal(CacheRefusalReason.StoreChanged, writer.Commit().Refusal!.Reason);
        Assert.Equal(0, store.GetStatus().UsedBytes);
        Put(store, Key(0), Payload(0, 1000));
        Assert.True(store.Contains(Key(0)));
    }

    /// <summary>A reader closed under a running read is a caller bug, not damage; the entry stays.</summary>
    [Fact]
    public void Read_from_a_closed_stream_throws_and_keeps_the_entry()
    {
        using var dir = new TempDir();
        var fs = new SimulatedFileSystem();
        using var store = CacheStore.Open(new CacheSettings(dir.Path), fs);
        var payload = Payload(3, 70_000);
        Put(store, Key(3), payload);
        var changes = new List<CacheChangeKind>();
        store.Changed += (_, e) => changes.Add(e.Kind);
        var reader = store.TryOpen(Key(3)).Reader!;
        fs.ReadStreams[^1].Dispose();

        Assert.Throws<ObjectDisposedException>(() => reader.TryRead(0, new byte[100]));
        Assert.False(reader.IsCorrupt);
        reader.Dispose();
        Assert.True(store.Contains(Key(3)));
        Assert.Empty(changes);
        Assert.Equal(payload, ReadAll(store, Key(3)));
    }

    [Fact]
    public void Second_instance_on_the_same_directory_is_reported_and_recovers()
    {
        using var dir = new TempDir();
        var first = CacheStore.Open(new CacheSettings(dir.Path));
        using var second = CacheStore.Open(new CacheSettings(dir.Path));
        Assert.False(second.IsAvailable);
        Assert.Equal(CacheUnavailableReason.InUseByAnotherInstance, second.GetStatus().UnavailableReason);
        Assert.Equal(CacheRefusalReason.CacheUnavailable, second.BeginWrite(Key(0), 1).Refusal!.Reason);
        Assert.Equal(CacheLookupStatus.CacheUnavailable, second.TryOpen(Key(0)).Status);
        first.Dispose();
        second.Reconfigure(second.Settings);
        Assert.True(second.IsAvailable);
    }

    [Fact]
    public void Foreign_files_in_the_directory_are_never_touched()
    {
        using var dir = new TempDir();
        var foreign = new[] { "photo.jpg", "notes.tmp", "abc.pwc", "x.y.pwtmp" }.Select(dir.Sub).ToArray();
        foreach (var f in foreign) File.WriteAllBytes(f, [1, 2, 3]);
        using (var store = CacheStore.Open(new CacheSettings(dir.Path)))
        {
            Put(store, Key(0), Payload(0, 10));
            store.Clear();
        }
        Assert.All(foreign, f => Assert.True(File.Exists(f), f));
    }

    [Fact]
    public void Status_reports_usage_for_the_status_bar()
    {
        using var dir = new TempDir();
        var fs = new SimulatedFileSystem { FreeSpace = _ => 123_456_789 };
        using var store = CacheStore.Open(new CacheSettings(dir.Path, 5_000_000, minFreeDiskBytes: 0), fs);
        var bytes = Put(store, Key(0), Payload(0, 1000)) + Put(store, Key(1), Payload(1, 2000));
        using var pin = store.Pin([Key(1)]);
        var s = store.GetStatus();
        Assert.True(s.IsAvailable);
        Assert.Equal(dir.Path, s.Directory);
        Assert.Equal(bytes, s.UsedBytes);
        Assert.Equal(2, s.EntryCount);
        Assert.Equal(FileBytes(Key(1), 2000), s.PinnedBytes);
        Assert.Equal(5_000_000, s.LimitBytes);
        Assert.Equal(123_456_789, s.FreeDiskBytes);
    }

    [Fact]
    public void Physical_file_system_reports_free_space()
    {
        using var dir = new TempDir();
        Assert.True(PhysicalCacheFileSystem.Instance.GetAvailableFreeSpace(dir.Path) > 0);
    }

    [Fact]
    public void Default_settings_match_spec()
    {
        var s = new CacheSettings("/x");
        Assert.Equal(4L << 30, s.LimitBytes);
        Assert.Equal(2L << 30, s.MinFreeDiskBytes);
        Assert.Throws<ArgumentOutOfRangeException>(() => new CacheSettings("/x", 0));
    }
}
