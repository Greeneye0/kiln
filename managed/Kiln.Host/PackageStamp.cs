// SPDX-License-Identifier: MIT
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Kiln.Host;

/// <summary>Read identity, write and change times from the open handle. Renaming a replacement over
/// the same path and resetting its write time must not turn it into a cache hit.</summary>
internal static class PackageStamp
{
    internal static string? Of(Stream stream)
    {
        if (stream is not FileStream file) return null;
        var h = file.SafeFileHandle;
        try
        {
            if (OperatingSystem.IsWindows() && GetFileInformationByHandleEx(h, 18, out Identity id, 24)
                && (id.Low | id.High) != 0 && GetFileInformationByHandleEx(h, 0, out Basic time, 40)
                && time.Change > 0 && time.Write > 0)
                return $"w:{id.Volume}:{id.High}:{id.Low}:{time.Created}:{time.Write}:{time.Change}";
            const uint fields = 0x1c0; // STATX_MTIME | STATX_CTIME | STATX_INO
            if (OperatingSystem.IsLinux() && statx(h, "", 0x1000, fields, out var info) == 0 &&
                (info.Mask & fields) == fields && info.Inode != 0 && info.Change > 0)
                return $"u:{info.Device}:{info.Inode}:{info.Modified}:{info.ModifiedNs}:{info.Change}:{info.ChangeNs}";
        }
        catch (EntryPointNotFoundException) { } // Older system. Always check the whole file.
        return null;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Identity { public ulong Volume, Low, High; }
    [StructLayout(LayoutKind.Sequential, Size = 40)]
    private struct Basic { public long Created, Access, Write, Change; }
    [DllImport("kernel32.dll")]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int kind, out Identity info, int bytes);
    [DllImport("kernel32.dll")]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int kind, out Basic info, int bytes);

    // Linux statx has a fixed layout on all architectures. AT_EMPTY_PATH asks about the fd itself.
    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct Stat
    {
        [FieldOffset(0)] public uint Mask;
        [FieldOffset(32)] public ulong Inode;
        [FieldOffset(96)] public long Change;
        [FieldOffset(104)] public uint ChangeNs;
        [FieldOffset(112)] public long Modified;
        [FieldOffset(120)] public uint ModifiedNs;
        [FieldOffset(136)] public ulong Device;
    }
    [DllImport("libc")]
    private static extern int statx(SafeFileHandle file, string path, int flags, uint fields, out Stat stat);
}
