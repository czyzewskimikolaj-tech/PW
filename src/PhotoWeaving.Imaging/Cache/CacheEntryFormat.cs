using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;

namespace PhotoWeaving.Imaging.Cache;

/// <summary>CRC-32C (Castagnoli), hardware-accelerated where available.</summary>
internal static class Crc32C
{
    public const uint Initial = 0xFFFF_FFFFu;

    public static uint Append(uint state, ReadOnlySpan<byte> data)
    {
        var words = MemoryMarshal.Cast<byte, ulong>(data);
        foreach (var w in words) state = BitOperations.Crc32C(state, w);
        foreach (var b in data[(words.Length * sizeof(ulong))..]) state = BitOperations.Crc32C(state, b);
        return state;
    }

    public static uint Finish(uint state) => ~state;
    public static uint Compute(ReadOnlySpan<byte> data) => Finish(Append(Initial, data));
}

/// <summary>
/// One entry = one file "&lt;stem&gt;.pwc":
/// <code>
/// header  32 B: "PWCACHE1" | u32 version | u32 blockSize | u32 keyLength | u32 headerCrc | 8 B zero
/// key     keyLength B: UTF-8 canonical key
/// payload N B (written sequentially by the caller, read at any offset)
/// table   4 B per block: CRC-32C of each blockSize slice of the payload (last block may be short)
/// footer  32 B: i64 payloadLength | u32 blockCount | u32 tableCrc | u32 headerCrc | 4 B zero | "PWCEND01"
/// </code>
/// headerCrc covers the header with its CRC field zeroed plus the key. Opening checks magic numbers, total length,
/// header and table CRCs; each payload block is checked on its first read. Little-endian.
/// </summary>
internal static class CacheEntryFormat
{
    public const int Version = 1;
    public const int BlockSize = 64 * 1024;
    public const int HeaderSize = 32;
    public const int FooterSize = 32;
    public const int MaxKeyBytes = 4096;
    public const string EntryExtension = ".pwc";
    public const string TempExtension = ".pwtmp";

    public static ReadOnlySpan<byte> HeaderMagic => "PWCACHE1"u8;
    public static ReadOnlySpan<byte> FooterMagic => "PWCEND01"u8;

    public static long BlockCount(long payloadBytes, int blockSize = BlockSize) => (payloadBytes + blockSize - 1) / blockSize;

    /// <summary>Size of the file holding <paramref name="payloadBytes"/> under a key of <paramref name="keyBytes"/> bytes.</summary>
    public static long FileLength(long payloadBytes, int keyBytes, int blockSize = BlockSize) =>
        HeaderSize + keyBytes + payloadBytes + 4 * BlockCount(payloadBytes, blockSize) + FooterSize;

    public static long FileLength(long payloadBytes, CacheKey key) => FileLength(payloadBytes, KeyBytes(key).Length);

    public static byte[] KeyBytes(CacheKey key) => Encoding.UTF8.GetBytes(key.Canonical);

    public static byte[] BuildHeader(byte[] keyBytes, out uint headerCrc)
    {
        var h = new byte[HeaderSize + keyBytes.Length];
        HeaderMagic.CopyTo(h);
        BinaryPrimitives.WriteInt32LittleEndian(h.AsSpan(8), Version);
        BinaryPrimitives.WriteInt32LittleEndian(h.AsSpan(12), BlockSize);
        BinaryPrimitives.WriteInt32LittleEndian(h.AsSpan(16), keyBytes.Length);
        keyBytes.CopyTo(h, HeaderSize);
        headerCrc = Crc32C.Compute(h);
        BinaryPrimitives.WriteUInt32LittleEndian(h.AsSpan(20), headerCrc);
        return h;
    }

    public static byte[] BuildFooter(long payloadBytes, int blockCount, uint tableCrc, uint headerCrc)
    {
        var f = new byte[FooterSize];
        BinaryPrimitives.WriteInt64LittleEndian(f, payloadBytes);
        BinaryPrimitives.WriteInt32LittleEndian(f.AsSpan(8), blockCount);
        BinaryPrimitives.WriteUInt32LittleEndian(f.AsSpan(12), tableCrc);
        BinaryPrimitives.WriteUInt32LittleEndian(f.AsSpan(16), headerCrc);
        FooterMagic.CopyTo(f.AsSpan(24));
        return f;
    }

    /// <summary>Validated layout of an entry file.</summary>
    internal sealed record Layout(string Canonical, int KeyBytes, int BlockSize, long PayloadOffset, long PayloadLength, uint[] BlockCrcs);

    /// <summary>Reads and checks header, footer and block table. Null when the file is truncated or damaged.</summary>
    public static Layout? ReadLayout(Stream stream)
    {
        var length = stream.Length;
        if (length < HeaderSize + FooterSize) return null;
        Span<byte> fixedHeader = stackalloc byte[HeaderSize];
        ReadAt(stream, 0, fixedHeader);
        if (!fixedHeader[..8].SequenceEqual(HeaderMagic)) return null;
        if (BinaryPrimitives.ReadInt32LittleEndian(fixedHeader[8..]) != Version) return null;
        var blockSize = BinaryPrimitives.ReadInt32LittleEndian(fixedHeader[12..]);
        var keyLength = BinaryPrimitives.ReadInt32LittleEndian(fixedHeader[16..]);
        var headerCrc = BinaryPrimitives.ReadUInt32LittleEndian(fixedHeader[20..]);
        if (blockSize is < 4096 or > (1 << 24) || !BitOperations.IsPow2(blockSize)) return null;
        if (keyLength is < 1 or > MaxKeyBytes || HeaderSize + keyLength + FooterSize > length) return null;

        var header = new byte[HeaderSize + keyLength];
        fixedHeader.CopyTo(header);
        ReadAt(stream, HeaderSize, header.AsSpan(HeaderSize));
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(20), 0);
        if (Crc32C.Compute(header) != headerCrc) return null;

        Span<byte> footer = stackalloc byte[FooterSize];
        ReadAt(stream, length - FooterSize, footer);
        if (!footer[24..].SequenceEqual(FooterMagic)) return null;
        var payloadLength = BinaryPrimitives.ReadInt64LittleEndian(footer);
        var blockCount = BinaryPrimitives.ReadInt32LittleEndian(footer[8..]);
        var tableCrc = BinaryPrimitives.ReadUInt32LittleEndian(footer[12..]);
        if (BinaryPrimitives.ReadUInt32LittleEndian(footer[16..]) != headerCrc) return null;
        if (payloadLength < 0 || blockCount < 0 || BlockCount(payloadLength, blockSize) != blockCount) return null;
        if (FileLength(payloadLength, keyLength, blockSize) != length) return null;

        var crcs = new uint[blockCount];
        var tableBytes = MemoryMarshal.AsBytes(crcs.AsSpan());
        ReadAt(stream, HeaderSize + keyLength + payloadLength, tableBytes);
        if (Crc32C.Compute(tableBytes) != tableCrc) return null;

        string canonical;
        try
        {
            canonical = new UTF8Encoding(false, true).GetString(header, HeaderSize, keyLength);
        }
        catch (DecoderFallbackException)
        {
            return null;
        }
        return new Layout(canonical, keyLength, blockSize, HeaderSize + keyLength, payloadLength, crcs);
    }

    public static void ReadAt(Stream stream, long offset, Span<byte> destination)
    {
        if (stream is FileStream fs)
        {
            var done = 0;
            while (done < destination.Length)
            {
                var n = RandomAccess.Read(fs.SafeFileHandle, destination[done..], offset + done);
                if (n <= 0) throw new EndOfStreamException();
                done += n;
            }
            return;
        }
        lock (stream)
        {
            stream.Position = offset;
            stream.ReadExactly(destination);
        }
    }
}
