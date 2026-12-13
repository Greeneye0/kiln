// SPDX-License-Identifier: MIT
using System.Runtime.InteropServices;

namespace Kiln;

// The native path identifies ONE active save. Sidecars are keyed only by world GUID, so a
// copy in another slot, account or backend needs its own retention vote. Mirror the roots
// from native/services/saves/saves.cpp on the writer thread. Never write to these folders.
internal static class HostedSaveFolders
{
    internal static IEnumerable<DirectoryInfo> Inventory(DirectoryInfo active)
    {
        yield return active;
        var seen = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal) { active.FullName };
        if (active.Parent?.Parent?.Parent is { } users && users.Name.Equals("userdata", StringComparison.OrdinalIgnoreCase) &&
            active.Parent.Name == "1203620" && active.Name.Equals("remote", StringComparison.OrdinalIgnoreCase))
            foreach (var remote in Steam(users))
                if (seen.Add(remote.FullName)) yield return remote;

        foreach (var folder in OtherRoots())
            if (seen.Add(folder.FullName)) yield return folder;
    }

    // A failed listing must stop deletion. Directory.Exists also returns false on access errors.
    private static DirectoryInfo? DirectoryAt(string path)
    {
        try
        {
            if ((File.GetAttributes(path) & FileAttributes.Directory) == 0) throw new IOException("Expected a save directory");
            return new DirectoryInfo(path);
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return null; }
    }

    private static IEnumerable<DirectoryInfo> Steam(DirectoryInfo users)
    {
        foreach (var account in users.EnumerateDirectories())
            if (DirectoryAt(Path.Combine(account.FullName, "1203620", "remote")) is { } remote) yield return remote;
    }

    // Temporary-folder tests supply their own backends, even on a Windows runner.
    internal static Func<IEnumerable<DirectoryInfo>> OtherRoots = WindowsFolders;

    private static IEnumerable<DirectoryInfo> WindowsFolders()
    {
        if (!OperatingSystem.IsWindows()) yield break;
        var savedGames = new Guid("4C5C32FF-BB9D-43B0-B5B4-2D72E54EAAA4");
        if (SHGetKnownFolderPath(ref savedGames, 0, 0, out var path) != 0 || string.IsNullOrEmpty(path))
            throw new IOException("Cannot locate the local saved games folder");
        if (DirectoryAt(Path.Combine(path, "keen games", "Enshrouded", "default")) is { } local) yield return local;
        var compat = Environment.GetEnvironmentVariable("STEAM_COMPAT_CLIENT_INSTALL_PATH");
        if (compat?.StartsWith('/') == true) compat = "Z:" + compat.Replace('/', '\\');
        var steam = Microsoft.Win32.Registry.GetValue(@"HKEY_CURRENT_USER\Software\Valve\Steam", "SteamPath", null) as string;
        foreach (var root in new[] { compat, steam })
            if (!string.IsNullOrWhiteSpace(root) && DirectoryAt(Path.Combine(root, "userdata")) is { } users)
                foreach (var remote in Steam(users)) yield return remote;
    }

    [DllImport("shell32.dll", ExactSpelling = true)]
    private static extern int SHGetKnownFolderPath(ref Guid id, uint flags, nint token, [MarshalAs(UnmanagedType.LPWStr)] out string path);
}
