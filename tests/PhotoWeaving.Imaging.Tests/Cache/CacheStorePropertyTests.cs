using CsCheck;
using PhotoWeaving.Imaging.Cache;
using static PhotoWeaving.Imaging.Tests.Cache.CacheTestData;

namespace PhotoWeaving.Imaging.Tests.Cache;

/// <summary>
/// Any sequence of writes, reads, pins and unpins matches a reference LRU model exactly: size never exceeds the limit,
/// the entry evicted is always the least recently used unpinned one, and a pinned entry is never removed.
/// </summary>
public class CacheStorePropertyTests
{
    private enum OpKind { Write, Read, Pin, Unpin }

    private sealed record Op(OpKind Kind, int Key, int Size);

    private const int Keys = 8;
    private const int MaxSize = 20_000;

    private static readonly Gen<Op> AnyOp =
        Gen.Select(Gen.Frequency((4, Gen.Const(OpKind.Write)), (3, Gen.Const(OpKind.Read)), (1, Gen.Const(OpKind.Pin)),
                (1, Gen.Const(OpKind.Unpin))),
            Gen.Int[0, Keys - 1], Gen.Int[0, MaxSize], (k, key, size) => new Op(k, key, size));

    private sealed class Model
    {
        public readonly Dictionary<int, (long Bytes, long Seq, int Size)> Entries = [];
        public readonly int[] Pins = new int[Keys];
        public long Seq;
        public long Used => Entries.Values.Sum(e => e.Bytes);
    }

    [Fact]
    public void Store_matches_reference_lru_model()
    {
        var limit = 3L * MaxSize;
        var evictions = 0;
        AnyOp.List[1, 60].Sample(ops =>
        {
            using var dir = new TempDir();
            using var store = CacheStore.Open(new CacheSettings(dir.Path, limit));
            var evicted = new List<CacheKey>();
            store.Changed += (_, e) =>
            {
                if (e.Kind == CacheChangeKind.Evicted) evicted.AddRange(e.Keys);
            };
            var pins = Enumerable.Range(0, Keys).Select(_ => new Stack<CachePin>()).ToArray();
            var model = new Model();
            foreach (var op in ops)
            {
                evicted.Clear();
                var key = Key(op.Key);
                var expectedEvicted = new List<CacheKey>();
                switch (op.Kind)
                {
                    case OpKind.Write:
                    {
                        var bytes = FileBytes(key, op.Size);
                        var start = store.BeginWrite(key, op.Size);
                        if (model.Entries.ContainsKey(op.Key))
                        {
                            Assert.Equal(CacheRefusalReason.AlreadyExists, start.Refusal?.Reason);
                            break;
                        }
                        var evictable = model.Entries.Where(e => model.Pins[e.Key] == 0).OrderBy(e => e.Value.Seq).ToList();
                        if (model.Used + bytes - evictable.Sum(e => e.Value.Bytes) > limit)
                        {
                            Assert.Equal(CacheRefusalReason.CacheLimit, start.Refusal?.Reason);
                            break;
                        }
                        foreach (var e in evictable)
                        {
                            if (model.Used + bytes <= limit) break;
                            model.Entries.Remove(e.Key);
                            expectedEvicted.Add(Key(e.Key));
                        }
                        Assert.True(start.Started, $"refused: {start.Refusal}");
                        using (var writer = start.Writer!)
                        {
                            Assert.True(writer.TryWrite(Payload(op.Key * 100_000 + op.Size, op.Size)));
                            Assert.True(writer.Commit().Committed);
                        }
                        model.Entries[op.Key] = (bytes, ++model.Seq, op.Size);
                        break;
                    }
                    case OpKind.Read:
                        if (model.Entries.TryGetValue(op.Key, out var entry))
                        {
                            Assert.Equal(Payload(op.Key * 100_000 + entry.Size, entry.Size), ReadAll(store, key));
                            model.Entries[op.Key] = entry with { Seq = ++model.Seq };
                        }
                        else
                        {
                            Assert.Equal(CacheLookupStatus.Missing, store.TryOpen(key).Status);
                        }
                        break;
                    case OpKind.Pin:
                        pins[op.Key].Push(store.Pin([key]));
                        model.Pins[op.Key]++;
                        break;
                    case OpKind.Unpin:
                        if (pins[op.Key].Count > 0)
                        {
                            pins[op.Key].Pop().Dispose();
                            model.Pins[op.Key]--;
                        }
                        break;
                }

                Assert.Equal(expectedEvicted, evicted);
                evictions += evicted.Count;
                var status = store.GetStatus();
                Assert.True(status.UsedBytes <= limit, $"used {status.UsedBytes} > limit {limit}");
                Assert.Equal(model.Used, status.UsedBytes);
                for (var k = 0; k < Keys; k++)
                {
                    Assert.Equal(model.Entries.ContainsKey(k), store.Contains(Key(k)));
                    Assert.Equal(model.Pins[k] > 0, store.IsPinned(Key(k)));
                }
                Assert.Empty(Directory.GetFiles(dir.Path, "*.pwtmp"));
            }
        }, iter: 150, threads: 1);
        Assert.True(evictions > 0, "the generated sequences never evicted");
    }
}
