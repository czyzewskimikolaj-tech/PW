using System.Runtime.InteropServices;

namespace PhotoWeaving.Imaging.Cache;

/// <summary>
/// Sequential writer of one entry into a temporary file in the cache directory; <see cref="Commit"/> appends the block
/// table and footer, flushes and renames the file into place. Space is reserved against the limit and the free-disk
/// minimum as the entry grows, so an entry of several GB is streamed without holding it in memory. A refused or failed
/// write discards the temporary file; <see cref="Dispose"/> without <see cref="Commit"/> does the same.
/// Not thread-safe: one producer per writer.
/// </summary>
public sealed class CacheEntryWriter : IDisposable
{
    private enum State { Open, Committed, Closed }

    private readonly CacheStore _store;
    private readonly ICacheFileSystem _fs;
    private readonly Stream _stream;
    private readonly int _keyBytes;
    private readonly uint _headerCrc;
    private readonly List<uint> _blockCrcs = [];
    private uint _blockState = Crc32C.Initial;
    private int _blockFill;
    private State _state;

    internal CacheEntryWriter(CacheStore store, ICacheFileSystem fs, CacheKey key, string tempPath, string finalPath,
        Stream stream, int keyBytes, uint headerCrc, long generation, long reserved)
    {
        _store = store;
        _fs = fs;
        Key = key;
        TempPath = tempPath;
        FinalPath = finalPath;
        _stream = stream;
        _keyBytes = keyBytes;
        _headerCrc = headerCrc;
        Generation = generation;
        ReservedBytes = reserved;
    }

    public CacheKey Key { get; }
    /// <summary>Payload bytes written so far.</summary>
    public long BytesWritten { get; private set; }
    /// <summary>Set when the store refused more space or the file system failed; the writer is then closed.</summary>
    public CacheRefusal? Failure { get; private set; }

    internal string TempPath { get; }
    internal string FinalPath { get; }
    internal long Generation { get; }
    /// <summary>Reserved file bytes; changed only by the store under its lock.</summary>
    internal long ReservedBytes { get; set; }
    /// <summary>Bytes already in the temporary file (header + payload).</summary>
    internal long FileBytesWritten => CacheEntryFormat.HeaderSize + _keyBytes + BytesWritten;
    internal long FileLengthFor(long payloadBytes) => CacheEntryFormat.FileLength(payloadBytes, _keyBytes);

    /// <summary>Appends payload bytes. False when the store refused the space or the write failed (see <see cref="Failure"/>).</summary>
    public bool TryWrite(ReadOnlySpan<byte> data)
    {
        if (_state != State.Open) return false;
        if (data.IsEmpty) return true;
        if (_store.IsStale(this))
        {
            // The directory changed (or the store closed): stop now instead of writing the whole entry to the old one.
            Fail(new CacheRefusal(CacheRefusalReason.StoreChanged));
            return false;
        }
        var needed = FileLengthFor(BytesWritten + data.Length);
        if (needed > ReservedBytes)
        {
            var refusal = _store.TryGrow(this, needed);
            if (refusal is not null)
            {
                Fail(refusal);
                return false;
            }
        }
        try
        {
            _stream.Write(data);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Fail(new CacheRefusal(CacheRefusalReason.IoError));
            return false;
        }
        UpdateCrcs(data);
        BytesWritten += data.Length;
        return true;
    }

    /// <summary>Write-only stream view (for encoders that take a stream). Throws <see cref="CacheWriteException"/> on refusal.</summary>
    public Stream AsStream() => new WriteStream(this);

    /// <summary>Finishes the entry and publishes it atomically. After a failure returns the failure.</summary>
    public CacheCommitResult Commit()
    {
        if (_state == State.Committed) throw new InvalidOperationException("Entry already committed.");
        if (_state == State.Closed) return new CacheCommitResult(false, 0, Failure ?? new CacheRefusal(CacheRefusalReason.StoreChanged));
        if (_blockFill > 0)
        {
            _blockCrcs.Add(Crc32C.Finish(_blockState));
            _blockFill = 0;
        }
        var table = MemoryMarshal.AsBytes(CollectionsMarshal.AsSpan(_blockCrcs));
        var tableCrc = Crc32C.Compute(table);
        try
        {
            _stream.Write(table);
            _stream.Write(CacheEntryFormat.BuildFooter(BytesWritten, _blockCrcs.Count, tableCrc, _headerCrc));
            _fs.FlushToDisk(_stream);
            _stream.Dispose();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Fail(new CacheRefusal(CacheRefusalReason.IoError));
            return new CacheCommitResult(false, 0, Failure);
        }
        var refusal = _store.CompleteWrite(this, FileLengthFor(BytesWritten));
        if (refusal is not null)
        {
            Failure = refusal;
            _state = State.Closed;
            return new CacheCommitResult(false, 0, refusal);
        }
        _state = State.Committed;
        return new CacheCommitResult(true, FileLengthFor(BytesWritten), null);
    }

    /// <summary>Abandons an uncommitted entry: closes and deletes the temporary file and releases its reservation.</summary>
    public void Dispose()
    {
        if (_state != State.Open) return;
        Close();
        _store.AbandonWrite(this);
    }

    private void Fail(CacheRefusal refusal)
    {
        Failure = refusal;
        Close();
        _store.AbandonWrite(this);
    }

    private void Close()
    {
        _state = State.Closed;
        try
        {
            _stream.Dispose();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // The temporary file is deleted next; a failing close only means the data is gone anyway.
        }
        CacheStore.TryDelete(_fs, TempPath);
    }

    private void UpdateCrcs(ReadOnlySpan<byte> data)
    {
        while (!data.IsEmpty)
        {
            var take = Math.Min(CacheEntryFormat.BlockSize - _blockFill, data.Length);
            _blockState = Crc32C.Append(_blockState, data[..take]);
            _blockFill += take;
            data = data[take..];
            if (_blockFill == CacheEntryFormat.BlockSize)
            {
                _blockCrcs.Add(Crc32C.Finish(_blockState));
                _blockState = Crc32C.Initial;
                _blockFill = 0;
            }
        }
    }

    private sealed class WriteStream(CacheEntryWriter writer) : Stream
    {
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => writer.BytesWritten;
        public override long Position
        {
            get => writer.BytesWritten;
            set => throw new NotSupportedException();
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            if (!writer.TryWrite(buffer))
                throw new CacheWriteException(writer.Failure ?? new CacheRefusal(CacheRefusalReason.StoreChanged));
        }

        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));
        public override void WriteByte(byte value) => Write([value]);
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}

