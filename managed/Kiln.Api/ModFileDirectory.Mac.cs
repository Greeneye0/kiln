// SPDX-License-Identifier: MIT
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Kiln;

internal sealed partial class ModFileDirectory
{
    // Darwin's /dev/fd/N cannot be traversed as a directory. Open "." relative to the
    // pinned directory for each listing. dup would share its cursor with other lookups.
    private IEnumerable<(string Name, FileAttributes Attributes)> MacEntries(string? wanted)
    {
        using var fd = OpenHandle(".", directory: true) ?? throw new DirectoryNotFoundException(_path);
        using var stream = Mac.X64 ? Mac.Open64(fd) : Mac.Open(fd);
        if (stream.IsInvalid) throw Error(Marshal.GetLastPInvokeError(), _path);
        fd.SetHandleAsInvalid(); // fdopendir owns the fd until closedir
        while (true)
        {
            var item = Mac.X64 ? Mac.Read64(stream) : Mac.Read(stream);
            if (item == 0)
            {
                var error = Marshal.GetLastPInvokeError();
                if (error != 0) throw Error(error, _path);
                yield break;
            }
            // Darwin dirent with 64-bit inodes: ino, seekoff, reclen, namlen, type, UTF-8 name.
            var recordLength = (ushort)Marshal.ReadInt16(item, 16);
            var nameLength = (ushort)Marshal.ReadInt16(item, 18);
            if (nameLength is 0 or >= 1024 || recordLength < 21 + nameLength + 1)
                throw new IOException("invalid mod directory entry in " + _path);
            var name = Marshal.PtrToStringUTF8(item + 21, nameLength)!;
            if (name is "." or ".." || (wanted is not null && name != wanted)) continue;
            if (Mac.Attributes(Handle, name, _followLinks) is { } attributes)
                yield return (name, attributes);
        }
    }

    private static class Mac
    {
        // Intel macOS exports the 64-bit inode variants under suffixed names.
        internal static readonly bool X64 = RuntimeInformation.ProcessArchitecture == Architecture.X64;
        private const int NoFollow = 0x20; // AT_SYMLINK_NOFOLLOW
        private const ushort TypeMask = 0xf000, DirectoryType = 0x4000, LinkType = 0xa000;

        internal static FileAttributes? Attributes(SafeFileHandle directory, string name, bool followLinks)
        {
            if (ReadMode(directory, name, NoFollow) is not { } mode) return null;
            var link = (mode & TypeMask) == LinkType;
            if (link && followLinks)
            {
                if (ReadMode(directory, name, 0) is not { } target) return null;
                mode = target;
            }
            FileAttributes result = link ? FileAttributes.ReparsePoint : 0;
            if ((mode & TypeMask) == DirectoryType) result |= FileAttributes.Directory;
            if (name[0] == '.') result |= FileAttributes.Hidden;
            return result == 0 ? FileAttributes.Normal : result;
        }

        private static ushort? ReadMode(SafeFileHandle directory, string name, int flags)
        {
            var rc = X64 ? Stat64(directory, name, out var stat, flags) : Stat(directory, name, out stat, flags);
            if (rc == 0) return stat.Mode;
            var error = Marshal.GetLastPInvokeError();
            // An entry may disappear during a listing. A folder link can be dangling or cyclic.
            if (error is 2 or 20 || (flags == 0 && error == 62)) return null;
            throw Error(error, name);
        }

        [StructLayout(LayoutKind.Explicit, Size = 144)]
        private struct FileStat { [FieldOffset(4)] public ushort Mode; }

        internal sealed class DirectoryStream : SafeHandleZeroOrMinusOneIsInvalid
        {
            public DirectoryStream() : base(true) { }
            protected override bool ReleaseHandle() => closedir(handle) == 0;
        }

        [DllImport("libc", EntryPoint = "fdopendir", SetLastError = true)]
        internal static extern DirectoryStream Open(SafeFileHandle fd);
        [DllImport("libc", EntryPoint = "fdopendir$INODE64", SetLastError = true)]
        internal static extern DirectoryStream Open64(SafeFileHandle fd);
        [DllImport("libc", EntryPoint = "readdir", SetLastError = true)]
        internal static extern nint Read(DirectoryStream stream);
        [DllImport("libc", EntryPoint = "readdir$INODE64", SetLastError = true)]
        internal static extern nint Read64(DirectoryStream stream);
        [DllImport("libc", EntryPoint = "fstatat", SetLastError = true)]
        private static extern int Stat(SafeFileHandle directory, string name, out FileStat stat, int flags);
        [DllImport("libc", EntryPoint = "fstatat$INODE64", SetLastError = true)]
        private static extern int Stat64(SafeFileHandle directory, string name, out FileStat stat, int flags);
        [DllImport("libc")]
        private static extern int closedir(nint stream);
    }
}
