using System;
using System.Runtime.InteropServices;

namespace Snap;

internal sealed class TrayMemoryBudget(long now, Func<ulong?> readPrivateCommit, Action collect)
{
    internal const long IdleMilliseconds = 30_000;
    internal const long CooldownMilliseconds = 600_000;
    private const ulong TriggerBytes = 12 * 1024 * 1024;
    private long lastActivity = now;
    private long nextCollection = now;

    internal void MarkActivity(long now) => lastActivity = now;

    internal (ulong Before, ulong? After)? Check(long now, bool idle)
    {
        // Use process private commit, not the (partly shared) working set.
        if (!idle || now - lastActivity < IdleMilliseconds || now < nextCollection ||
            readPrivateCommit() is not { } before || before < TriggerBytes)
            return null;

        nextCollection = now + CooldownMilliseconds;
        collect();
        return (before, readPrivateCommit());
    }

    internal static void Collect() =>
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);

    internal static ulong? ReadPrivateCommit()
    {
        var size = (uint)Marshal.SizeOf<ProcessMemoryCounters>();
        return GetProcessMemoryInfo(new IntPtr(-1), out var counters, size) ? (ulong)counters.PrivateUsage : null;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessMemoryCounters
    {
        public uint Size, PageFaultCount;
        public nuint PeakWorkingSetSize, WorkingSetSize, QuotaPeakPagedPoolUsage, QuotaPagedPoolUsage;
        public nuint QuotaPeakNonPagedPoolUsage, QuotaNonPagedPoolUsage, PagefileUsage, PeakPagefileUsage, PrivateUsage;
    }

    [DllImport("psapi.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessMemoryInfo(IntPtr process, out ProcessMemoryCounters counters, uint size);
}
