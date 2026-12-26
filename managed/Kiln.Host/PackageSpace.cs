// SPDX-License-Identifier: MIT
using System.Runtime.InteropServices;

namespace Kiln;

// Common to the author tools and host. A rename is free. The available space already excludes
// the download and any older version. See also kiln-manage's data_folder::needed_bytes.
internal static class PackageSpace
{
    internal static (long Free, long Unit)? TestSpace { get; set; }

    internal static void Require(string directory, decimal bytes, long files, bool reserve = true)
    {
        if (bytes <= 0 || (TestSpace ?? Available(directory)) is not { } space) return;
        decimal needed = bytes + (decimal)files * space.Unit;
        if (reserve) needed += decimal.Floor(bytes / 20) + (256L << 20);
        if (space.Free < needed)
            throw new IOException($"Not enough space on the drive holding {directory}. {needed:N0} bytes needed, {space.Free:N0} bytes free.");
    }

    private static string Existing(string directory)
    {
        var path = Path.GetFullPath(directory);
        while (!Directory.Exists(path) && Path.GetDirectoryName(path) is { } parent) path = parent;
        return path;
    }

    // A project's intermediate and output paths may be on different volumes, including a volume
    // mounted below a Windows drive letter or a separate filesystem reached through a symlink.
    internal static string? Volume(string directory)
    {
        var path = Existing(directory);
        try
        {
            if (OperatingSystem.IsWindows())
            {
                var volume = new char[32768];
                return GetVolumePathNameW(path, volume, volume.Length)
                    ? new string(volume, 0, Array.IndexOf(volume, '\0')).ToUpperInvariant() : null;
            }
            if (OperatingSystem.IsLinux() && Environment.Is64BitProcess && statvfs(path, out var fs) == 0 && fs.Id != 0)
                return fs.Id.ToString(System.Globalization.CultureInfo.InvariantCulture);
            path += Path.DirectorySeparatorChar;
            return DriveInfo.GetDrives().Select(d => d.RootDirectory.FullName).OrderByDescending(d => d.Length)
                .FirstOrDefault(d => path.StartsWith(d, StringComparison.Ordinal));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or EntryPointNotFoundException)
        { return null; }
    }

    private static (long, long)? Available(string directory)
    {
        try
        {
            var path = Existing(directory);
            if (OperatingSystem.IsWindows())
            {
                if (!GetDiskFreeSpaceExW(path, out var free, out _, out _)) return null;
                long unit = 4096;
                if (Volume(path) is { } volume &&
                    GetDiskFreeSpaceW(volume, out var sectors, out var size, out _, out _))
                    unit = (long)sectors * size;
                return ((long)Math.Min((ulong)long.MaxValue, free), unit);
            }
            if (OperatingSystem.IsLinux() && Environment.Is64BitProcess && statvfs(path, out var fs) == 0 && fs.Unit != 0)
                return ((long)Math.Min(long.MaxValue, (decimal)fs.Available * fs.Unit), (long)fs.Unit);
            return (new DriveInfo(path).AvailableFreeSpace, 4096);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or EntryPointNotFoundException)
        { return null; } // an unavailable estimate does not block installation; actual write errors are handled normally
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool GetDiskFreeSpaceExW(string path, out ulong free, out ulong total, out ulong allFree);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool GetVolumePathNameW(string file, [Out] char[] root, int count);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool GetDiskFreeSpaceW(string path, out uint sectors, out uint size, out uint free, out uint total);
    [StructLayout(LayoutKind.Sequential, Size = 256)]
    private struct FileSystem { public ulong Block, Unit, Total, Free, Available, Files, FreeFiles, AvailableFiles, Id; }
    [DllImport("libc")]
    private static extern int statvfs(string path, out FileSystem fs);
}
