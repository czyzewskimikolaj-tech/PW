using System.Buffers.Binary;

namespace PhotoWeaving.Imaging.Export;

/// <summary>
/// Uncompressed, stripped, little-endian BigTIFF served to libvips through <c>SourceCustom</c> (pattern from
/// <c>spikes/g0/Write150.cs</c>): the header is built up front, pixel rows come from the row producer on demand, so no
/// full-size buffer exists. Alpha, when present, is marked unassociated (ExtraSamples = 2).
/// </summary>
internal sealed class VirtualTiff
{
    private const int StripRows = 16;
    private readonly IRowProducer _rows;
    private readonly byte[] _header;
    private readonly long _dataStart, _rowBytes, _total;
    private readonly byte[] _row;
    private int _rowIndex = -1;
    private long _pos;

    public VirtualTiff(IRowProducer rows)
    {
        _rows = rows;
        int w = rows.Width, h = rows.Height, spp = rows.Encoder.Channels, bps = rows.Encoder.Bits;
        _rowBytes = (long)w * rows.Encoder.OutputBytesPerPixel;
        _row = new byte[_rowBytes];
        int strips = (h + StripRows - 1) / StripRows;

        var entries = new List<(ushort Tag, ushort Type, ulong Count, ulong Value)>();
        int nTags = spp == 4 ? 11 : 10;
        ulong ifdSize = (ulong)(8 + nTags * 20 + 8);
        ulong bpsOff = 16 + ifdSize, offOff = bpsOff + (ulong)(spp * 2), cntOff = offOff + (ulong)strips * 8;
        _dataStart = (long)((cntOff + (ulong)strips * 8 + 15) / 16 * 16);
        _total = _dataStart + _rowBytes * h;
        const ushort Short = 3, Long = 4, Long8 = 16;
        entries.Add((256, Long, 1, (ulong)w));
        entries.Add((257, Long, 1, (ulong)h));
        entries.Add((258, Short, (ulong)spp, spp * 2 <= 8 ? PackShorts(spp, (ushort)bps) : bpsOff));
        entries.Add((259, Short, 1, 1));
        entries.Add((262, Short, 1, 2));
        entries.Add((273, Long8, (ulong)strips, offOff));
        entries.Add((277, Short, 1, (ulong)spp));
        entries.Add((278, Long, 1, StripRows));
        entries.Add((279, Long8, (ulong)strips, cntOff));
        entries.Add((284, Short, 1, 1));
        if (spp == 4) entries.Add((338, Short, 1, 2));

        _header = new byte[_dataStart];
        var s = _header.AsSpan();
        s[0] = (byte)'I';
        s[1] = (byte)'I';
        BinaryPrimitives.WriteUInt16LittleEndian(s[2..], 43);
        BinaryPrimitives.WriteUInt16LittleEndian(s[4..], 8);
        BinaryPrimitives.WriteUInt64LittleEndian(s[8..], 16);
        BinaryPrimitives.WriteUInt64LittleEndian(s[16..], (ulong)entries.Count);
        for (int i = 0; i < entries.Count; i++)
        {
            var e = s[(24 + i * 20)..];
            var (tag, type, count, value) = entries[i];
            BinaryPrimitives.WriteUInt16LittleEndian(e, tag);
            BinaryPrimitives.WriteUInt16LittleEndian(e[2..], type);
            BinaryPrimitives.WriteUInt64LittleEndian(e[4..], count);
            if (type == Short && count == 1) BinaryPrimitives.WriteUInt16LittleEndian(e[12..], (ushort)value);
            else if (type == Long && count == 1) BinaryPrimitives.WriteUInt32LittleEndian(e[12..], (uint)value);
            else BinaryPrimitives.WriteUInt64LittleEndian(e[12..], value);
        }

        BinaryPrimitives.WriteUInt64LittleEndian(s[(int)(16 + ifdSize - 8)..], 0);
        for (int i = 0; i < spp; i++) BinaryPrimitives.WriteUInt16LittleEndian(s[(int)(bpsOff + (ulong)i * 2)..], (ushort)bps);
        for (int k = 0; k < strips; k++)
        {
            int stripRows = Math.Min(StripRows, h - k * StripRows);
            BinaryPrimitives.WriteUInt64LittleEndian(s[(int)(offOff + (ulong)k * 8)..], (ulong)(_dataStart + _rowBytes * k * StripRows));
            BinaryPrimitives.WriteUInt64LittleEndian(s[(int)(cntOff + (ulong)k * 8)..], (ulong)(_rowBytes * stripRows));
        }
    }

    /// <summary>First failure inside a read callback (exceptions must not cross into native code).</summary>
    public Exception? ReadFailure { get; private set; }

    public long Seek(long offset, SeekOrigin origin)
    {
        _pos = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => _pos + offset,
            _ => _total + offset,
        };
        return _pos;
    }

    public int Read(byte[] buffer, int length)
    {
        if (ReadFailure is not null) return -1;
        try
        {
            int done = 0;
            while (done < length && _pos < _total)
            {
                int n;
                if (_pos < _dataStart)
                {
                    n = (int)Math.Min(length - done, _dataStart - _pos);
                    Array.Copy(_header, _pos, buffer, done, n);
                }
                else
                {
                    long rel = _pos - _dataStart;
                    int row = (int)(rel / _rowBytes);
                    if (row != _rowIndex)
                    {
                        _rows.ProduceRow(row, _row);
                        _rowIndex = row;
                    }

                    long inRow = rel - row * _rowBytes;
                    n = (int)Math.Min(length - done, _rowBytes - inRow);
                    Array.Copy(_row, inRow, buffer, done, n);
                }

                done += n;
                _pos += n;
            }

            return done;
        }
        catch (Exception e)
        {
            ReadFailure = e;
            return -1;
        }
    }

    private static ulong PackShorts(int count, ushort value)
    {
        ulong v = 0;
        for (int i = 0; i < count; i++) v |= (ulong)value << (16 * i);
        return v;
    }
}
