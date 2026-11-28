using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;

namespace PhotoWeaving.Imaging.Tests.Sources;

/// <summary>
/// Process memory for leak comparisons (before/after N cycles), as opposed to peak checks. Each reading first returns
/// free memory to the OS: a compacting aggressive GC (decommits free GC regions at once instead of over time),
/// finalizers, then the native heaps (glibc <c>malloc_trim</c>; Windows <c>HeapCompact</c> on every writable process
/// heap, which libvips' CRT heap is one of). The metric is RSS on Linux and private commit on Windows, where the working set
/// is residency that the memory manager trims and refaults independently of what the process allocated.
/// </summary>
internal static partial class LeakMeter
{
    public readonly record struct Reading(long Bytes, long WorkingSetBytes, long GcCommittedBytes, int PoolThreads)
    {
        public override string ToString() => string.Create(CultureInfo.InvariantCulture,
            $"{Bytes >> 20} MB (ws {WorkingSetBytes >> 20}, gc {GcCommittedBytes >> 20}, pool threads {PoolThreads})");
    }

    public static string MetricName => OperatingSystem.IsWindows() ? "private commit" : "RSS";

    public static Reading Read()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        if (OperatingSystem.IsLinux()) MallocTrim(0);
        else if (OperatingSystem.IsWindows()) CompactHeaps();
        using var p = Process.GetCurrentProcess();
        var bytes = OperatingSystem.IsWindows() ? p.PrivateMemorySize64 : p.WorkingSet64;
        return new Reading(bytes, p.WorkingSet64, GC.GetGCMemoryInfo(GCKind.Any).TotalCommittedBytes, ThreadPool.ThreadCount);
    }

    private static void CompactHeaps()
    {
        var count = GetProcessHeaps(0, null);
        var heaps = new nint[count + 16];
        count = GetProcessHeaps((uint)heaps.Length, heaps);
        for (var i = 0; i < (int)Math.Min(count, (uint)heaps.Length); i++)
            if (IsWritable(heaps[i])) HeapCompact(heaps[i], 0);
    }

    // Some process heaps are kept read-only by their owner (on Windows 10 a PAGE_READONLY heap holds the runtime's
    // mscordaccore.dll path, apparently its WER exception-module registration); HeapCompact writes the heap header, so compacting such a heap faults.
    private static bool IsWritable(nint heap)
    {
        const uint MemCommit = 0x1000, PageGuard = 0x100;
        const uint WritableMask = 0x04 | 0x08 | 0x40 | 0x80; // READWRITE, WRITECOPY, EXECUTE_READWRITE, EXECUTE_WRITECOPY
        if (VirtualQuery(heap, out var info, (nuint)Marshal.SizeOf<MemoryBasicInformation>()) == 0) return false;
        return info.State == MemCommit && (info.Protect & PageGuard) == 0 && (info.Protect & WritableMask) != 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryBasicInformation
    {
        public nint BaseAddress;
        public nint AllocationBase;
        public uint AllocationProtect;
        public ushort PartitionId;
        public nuint RegionSize;
        public uint State;
        public uint Protect;
        public uint Type;
    }

    [LibraryImport("kernel32.dll")]
    private static partial nuint VirtualQuery(nint address, out MemoryBasicInformation buffer, nuint length);

    [LibraryImport("libc", EntryPoint = "malloc_trim")]
    private static partial int MallocTrim(nuint pad);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial uint GetProcessHeaps(uint numberOfHeaps, [Out] nint[]? processHeaps);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial nuint HeapCompact(nint heap, uint flags);
}
