using System.Buffers;

namespace PhotoWeaving.Imaging.Cache;

/// <summary>
/// Random-access reader of a committed entry. Each payload block is checked against its CRC on its first read; a
/// mismatch removes the entry from the store and makes every further read fail, so the caller rebuilds it.
/// While a reader is open the entry is not evicted. Reads are thread-safe.
/// </summary>
public sealed class CacheEntryReader : IDisposable
{
    private readonly CacheStore _store;
    private readonly object _entry;
    private readonly Stream _stream;
    private readonly CacheEntryFormat.Layout _layout;
    private readonly long[] _verified;
    private volatile bool _corrupt;
    private int _disposed;

    internal CacheEntryReader(CacheStore store, object entry, CacheKey key, Stream stream, CacheEntryFormat.Layout layout)
    {
        _store = store;
        _entry = entry;
        Key = key;
        _stream = stream;
        _layout = layout;
        _verified = new long[(layout.BlockCrcs.Length + 63) / 64];
    }

    public CacheKey Key { get; }
    /// <summary>Payload length in bytes.</summary>
    public long Length => _layout.PayloadLength;
    /// <summary>True once a checksum failed; the entry has been removed from the store.</summary>
    public bool IsCorrupt => _corrupt;

    /// <summary>
    /// Fills <paramref name="destination"/> with payload bytes starting at <paramref name="offset"/>. False when the
    /// data is damaged (the entry is removed) or the file can no longer be read. Throws
    /// <see cref="ObjectDisposedException"/> when the reader is disposed, also during the read.
    /// </summary>
    public bool TryRead(long offset, Span<byte> destination)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        if (offset + destination.Length > Length) throw new ArgumentOutOfRangeException(nameof(destination), "Read past the end of the entry.");
        if (_corrupt) return false;
        if (destination.IsEmpty) return true;
        var blockSize = _layout.BlockSize;
        try
        {
            var pos = offset;
            var done = 0;
            while (done < destination.Length)
            {
                var block = (int)(pos / blockSize);
                var blockStart = (long)block * blockSize;
                var inBlock = (int)(pos - blockStart);
                var take = (int)Math.Min(destination.Length - done, Math.Min(blockSize, Length - blockStart) - inBlock);
                if (IsVerified(block))
                {
                    CacheEntryFormat.ReadAt(_stream, _layout.PayloadOffset + pos, destination.Slice(done, take));
                }
                else if (!VerifyBlockAndCopy(block, inBlock, destination.Slice(done, take)))
                {
                    MarkCorrupt();
                    return false;
                }
                pos += take;
                done += take;
            }
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            MarkCorrupt();
            return false;
        }
        // ObjectDisposedException (the reader was closed under a running read) is a caller bug, not damage: it
        // propagates and the entry stays.
    }

    /// <summary>Checks every block. False when the entry is damaged (it is removed).</summary>
    public bool VerifyAll()
    {
        try
        {
            for (var b = 0; b < _layout.BlockCrcs.Length && !_corrupt; b++)
            {
                if (IsVerified(b) || VerifyBlockAndCopy(b, 0, Span<byte>.Empty)) continue;
                MarkCorrupt();
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            MarkCorrupt();
        }
        return !_corrupt;
    }

    /// <summary>Sequential, seekable read-only view of the payload. Throws <see cref="CacheEntryCorruptException"/> on damage.</summary>
    public Stream OpenStream() => new ReadStream(this);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _stream.Dispose();
        _store.ReleaseReader(_entry);
    }

    private bool IsVerified(int block) => (Volatile.Read(ref _verified[block >> 6]) & (1L << (block & 63))) != 0;

    private bool VerifyBlockAndCopy(int block, int inBlock, Span<byte> destination)
    {
        var blockStart = (long)block * _layout.BlockSize;
        var blockLength = (int)Math.Min(_layout.BlockSize, Length - blockStart);
        var buffer = ArrayPool<byte>.Shared.Rent(blockLength);
        try
        {
            var span = buffer.AsSpan(0, blockLength);
            CacheEntryFormat.ReadAt(_stream, _layout.PayloadOffset + blockStart, span);
            if (Crc32C.Compute(span) != _layout.BlockCrcs[block]) return false;
            Interlocked.Or(ref _verified[block >> 6], 1L << (block & 63));
            span.Slice(inBlock, destination.Length).CopyTo(destination);
            return true;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private void MarkCorrupt()
    {
        if (_corrupt) return;
        _corrupt = true;
        _store.ReportCorrupt(_entry);
    }

    private sealed class ReadStream(CacheEntryReader reader) : Stream
    {
        private long _position;

        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => reader.Length;
        public override long Position
        {
            get => _position;
            set => _position = value >= 0 ? value : throw new ArgumentOutOfRangeException(nameof(value));
        }

        public override int Read(Span<byte> buffer)
        {
            var n = (int)Math.Min(buffer.Length, Math.Max(0, Length - _position));
            if (n == 0) return 0;
            if (!reader.TryRead(_position, buffer[..n])) throw new CacheEntryCorruptException(reader.Key);
            _position += n;
            return n;
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override long Seek(long offset, SeekOrigin origin)
        {
            Position = origin switch
            {
                SeekOrigin.Begin => offset,
                SeekOrigin.Current => _position + offset,
                SeekOrigin.End => Length + offset,
                _ => throw new ArgumentOutOfRangeException(nameof(origin)),
            };
            return _position;
        }

        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
