// SPDX-License-Identifier: MIT
using System.Runtime.InteropServices;

namespace Kiln.Host;

/// <summary>The process's and the machine's memory as Windows (and Wine) report it, and the .NET runtime's. Where a call
/// is not there, fails or answers 0 (no process and no machine has none), its values are null. Any thread.</summary>
internal static unsafe class MemoryReaders
{
    private static readonly delegate* unmanaged<nint, ProcessCounters*, uint, int> Counters;
    private static readonly delegate* unmanaged<MemoryStatus*, int> Status;

    static MemoryReaders()
    {
        if (!OperatingSystem.IsWindows() || !NativeLibrary.TryLoad("kernel32.dll", out var kernel)) return;
        if (NativeLibrary.TryGetExport(kernel, "K32GetProcessMemoryInfo", out var counters))
            Counters = (delegate* unmanaged<nint, ProcessCounters*, uint, int>)counters;
        if (NativeLibrary.TryGetExport(kernel, "GlobalMemoryStatusEx", out var status))
            Status = (delegate* unmanaged<MemoryStatus*, int>)status;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessCounters  // PROCESS_MEMORY_COUNTERS
    {
        public uint Size, PageFaults;
        public nuint PeakWorkingSet, WorkingSet, PeakPagedPool, PagedPool, PeakNonPagedPool, NonPagedPool, Pagefile, PeakPagefile;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatus  // MEMORYSTATUSEX
    {
        public uint Length, Load;
        public ulong TotalPhys, AvailPhys, TotalPageFile, AvailPageFile, TotalVirtual, AvailVirtual, AvailExtendedVirtual;
    }

    public static MemoryReading Read(bool wine)
    {
        var committed = GC.GetGCMemoryInfo().TotalCommittedBytes;  // as of the last collection; 0 before the first
        var r = new MemoryReading { Dotnet = committed > 0 ? committed : null };
        var process = new ProcessCounters { Size = (uint)sizeof(ProcessCounters) };
        if (Counters != null && Counters(-1, &process, process.Size) != 0 && process.WorkingSet > 0)  // -1: this process
            r = r with
            {
                Process = (long)process.WorkingSet,
                ProcessPeak = (long)Math.Max(process.PeakWorkingSet, process.WorkingSet),  // Linux counts the two apart, a little off
                // Wine has no commit charge: it answers with the pages the process has in memory and in swap
                ProcessCommit = wine || process.Pagefile == 0 ? null : (long)process.Pagefile,
                ProcessCommitPeak = wine || process.Pagefile == 0 ? null : (long)Math.Max(process.PeakPagefile, process.Pagefile),
            };
        var machine = new MemoryStatus { Length = (uint)sizeof(MemoryStatus) };
        if (Status != null && Status(&machine) != 0 && machine.TotalPhys > 0)
            r = r with
            {
                RamFree = (long)machine.AvailPhys,
                RamTotal = (long)machine.TotalPhys,
                CommitFree = wine || machine.TotalPageFile == 0 ? null : (long)machine.AvailPageFile,
                RamPlusSwapFree = wine && machine.AvailPageFile > 0 ? (long)Math.Max(machine.AvailPageFile, machine.AvailPhys) : null,
            };
        return r;
    }
}
