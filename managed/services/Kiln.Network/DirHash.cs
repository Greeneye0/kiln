// SPDX-License-Identifier: MIT
// kdh1, Kiln's directory hash (docs/kiln/launcher/contracts.md 5.11; reference schema/fixtures/dirhash/dirhash.py, the
// Rust port kiln_manage::hash::dirhash). The server advertises the identity of each mod players need (the kdh1 of the
// files that are the mod: a Kiln mod's cook outputs are left out); the launcher checks a modpack's folders against it.
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace Kiln;

/// <summary>A folder cannot be hashed (symlink inside, bad name, two names equal after NFC, not a folder).</summary>
public sealed class DirHashException(string message) : Exception(message);

/// <summary>kdh1 of a folder: sha256 over <c>path "\0" size "\0" sha256hex "\n"</c> for each regular file, paths
/// relative with <c>/</c>, NFC, sorted by their UTF-8 bytes; entries whose name starts with <c>.</c> are skipped with
/// everything below them; symlinks and reparse points below the root are refused.</summary>
public static class DirHash
{
    /// <summary>The prefix every kdh1 hash string starts with.</summary>
    public const string Prefix = "kdh1:";
    /// <summary>The kdh1 of an empty folder.</summary>
    public const string Empty = "kdh1:e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855";

    private static readonly EnumerationOptions Options = new()
    {
        RecurseSubdirectories = false, AttributesToSkip = 0, IgnoreInaccessible = false, ReturnSpecialDirectories = false,
        MatchType = MatchType.Win32,
    };

    /// <summary>The manifest that makes a folder a Kiln mod.</summary>
    internal const string ModManifest = "kiln.mod.json";

    /// <summary>A Kiln mod's cook outputs, as a kdh1 path: made on each machine from that machine's game, never part of the mod.</summary>
    internal const string Cooked = "assets/cooked";

    /// <summary>kdh1 of <paramref name="root"/>.</summary>
    public static string Compute(string root) => Hash(Files(root));

    /// <summary>A mod's identity: the kdh1 of the files that are the mod. For a Kiln mod (a folder with a regular file
    /// <c>kiln.mod.json</c> directly in it) the folder <c>assets/cooked</c> directly in it is not walked: the cook makes
    /// what is in it on each machine from that machine's game, so it differs between a server and a player's game.
    /// Names are compared as kdh1 writes them (no case folding). Any other folder's identity is its kdh1. This is what
    /// a server advertises for a Kiln mod and what a modpack and the launcher's library record for it.</summary>
    public static string ModIdentity(string root) => PackageIdentity(root) ?? Hash(Files(root, mod: true));

    // A Windows cache directory has only one spelling for e.g. Assets/ and assets/. Hash the admitted ZIP
    // names and bytes instead. A reload registers a new immutable view, so even same-size replacements rehash.
    private static readonly ConditionalWeakTable<ModFiles, string> PackageHashes = new();
    private static string? PackageIdentity(string root) =>
        string.Equals(Path.GetExtension(root), ".kiln", StringComparison.OrdinalIgnoreCase) && ModFiles.OfDirectory(root) is { IsPackage: true } files
            ? PackageHashes.GetValue(files, HashPackage) : null;

    private static string HashPackage(ModFiles files)
    {
        var entries = new List<(byte[] Key, string Name)>();
        foreach (var name in files.Enumerate())
        {
            if (name.Split('/').Any(p => p.StartsWith('.')) || name.StartsWith(Cooked + "/", StringComparison.Ordinal)) continue;
            var key = Nfc(name) ?? throw new DirHashException($"{name}: name is not valid Unicode");
            entries.Add((Encoding.UTF8.GetBytes(key), name));
        }
        entries.Sort((a, b) => a.Key.AsSpan().SequenceCompareTo(b.Key));
        using var h = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[1 << 16];
        byte[]? previous = null;
        foreach (var (key, name) in entries)
        {
            if (key.AsSpan().SequenceEqual(previous)) throw new DirHashException($"{name}: two names are equal after NFC normalization");
            previous = key;
            if (files.Recorded is { } recorded)  // the package's own sizes and digests: nothing is read for its identity
            {
                var entry = recorded(name);
                AppendRecord(h, key, entry.Size, entry.Sha256);
                continue;
            }
            using var stream = files.Open(name);
            long size = 0;
            int n;
            while ((n = stream.Read(buffer)) > 0) { size += n; digest.AppendData(buffer, 0, n); }
            AppendRecord(h, key, size, digest.GetHashAndReset());
        }
        return Prefix + Convert.ToHexStringLower(h.GetHashAndReset());
    }

    /// <summary>kdh1 of a list of <see cref="Files(string)"/> (a folder without some of its files).</summary>
    internal static string HashOf(List<(byte[] Key, string Path)> files) => Hash(files);

    private static string Hash(List<(byte[] Key, string Path)> files)
    {
        using var h = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var (key, path) in files)
        {
            long size;
            byte[] sha;
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16))
            {
                size = fs.Length;
                sha = SHA256.HashData(fs);
            }
            AppendRecord(h, key, size, sha);
        }
        return Prefix + Convert.ToHexStringLower(h.GetHashAndReset());
    }

    private static void AppendRecord(IncrementalHash h, byte[] key, long size, byte[] sha)
    {
        h.AppendData(key);
        h.AppendData("\0"u8);
        h.AppendData(Encoding.ASCII.GetBytes(size.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        h.AppendData("\0"u8);
        h.AppendData(Encoding.ASCII.GetBytes(Convert.ToHexStringLower(sha)));
        h.AppendData("\n"u8);
    }

    /// <summary>A cheap fingerprint of the folder's tree (paths, sizes, write times) to know when to hash again.</summary>
    public static string Signature(string root) => Signature(root, mod: false);

    /// <summary><see cref="Signature(string)"/> over the files <see cref="ModIdentity"/> counts when <paramref name="mod"/> is set.</summary>
    internal static string Signature(string root, bool mod)
    {
        if (mod && PackageIdentity(root) is { } identity) return identity;
        var sb = new StringBuilder();
        foreach (var (key, path) in Files(root, mod))
        {
            var fi = new FileInfo(path);
            sb.Append(Encoding.UTF8.GetString(key)).Append('\0').Append(fi.Length).Append('\0').Append(fi.LastWriteTimeUtc.Ticks).Append('\n');
        }
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString())));
    }

    /// <summary>The regular files of the tree, sorted by their kdh1 key (relative NFC path, UTF-8).</summary>
    public static List<(byte[] Key, string Path)> Files(string root) => Files(root, mod: false);

    /// <summary>The files kdh1 counts; with <paramref name="mod"/>, the files that are the mod (<see cref="ModIdentity"/>).</summary>
    internal static List<(byte[] Key, string Path)> Files(string root, bool mod)
    {
        root = ModFiles.ContentDirectory(root);
        if (!Directory.Exists(root)) throw new DirHashException($"{root}: not a folder");
        var list = new List<(byte[] Key, string Path)>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        Walk(root, "", list, seen, mod && IsKilnMod(root));
        list.Sort((a, b) => a.Key.AsSpan().SequenceCompareTo(b.Key));
        return list;
    }

    /// <summary>A regular file named <c>kiln.mod.json</c> (exactly: the name as the folder lists it) directly in the folder.</summary>
    internal static bool IsKilnMod(string root)
    {
        foreach (var e in new DirectoryInfo(root).EnumerateFileSystemInfos("*", Options))
            if (e is FileInfo f && (f.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) == 0 && f.LinkTarget == null &&
                string.Equals(Nfc(e.Name), ModManifest, StringComparison.Ordinal))
                return true;
        return false;
    }

    /// <summary>NFC of <paramref name="s"/>, null when it is not valid Unicode. Kiln's host runs with invariant
    /// globalization, where string.Normalize leaves non-ASCII text unchanged: on Windows (and Wine) this calls the
    /// OS's NormalizeString instead.</summary>
    internal static string? Nfc(string s)
    {
        var ascii = true;
        foreach (var c in s)
            if (c >= 0x80)
            {
                ascii = false;
                break;
            }
        if (ascii) return s;
        if (OperatingSystem.IsWindows())
        {
            try
            {
                var len = NormalizeString(1 /* NormalizationC */, s, s.Length, null, 0);
                for (var tries = 0; len > 0 && tries < 4; tries++)
                {
                    var buf = new char[len];
                    var n = NormalizeString(1, s, s.Length, buf, buf.Length);
                    if (n > 0) return new string(buf, 0, n);
                    var err = Marshal.GetLastPInvokeError();
                    if (err != 122 /* ERROR_INSUFFICIENT_BUFFER */) return err == 1113 /* ERROR_NO_UNICODE_TRANSLATION */ ? null : Managed(s);
                    len = -n > len ? -n : len * 2;
                }
                if (len <= 0 && Marshal.GetLastPInvokeError() == 1113) return null;
            }
            catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
            {
            }
        }
        return Managed(s);

        static string? Managed(string s)
        {
            try
            {
                return s.Normalize(NormalizationForm.FormC);
            }
            catch (ArgumentException)
            {
                return null;
            }
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern int NormalizeString(int normForm, string source, int sourceLength, char[]? destination, int destinationLength);

    private static void Walk(string dir, string rel, List<(byte[] Key, string Path)> list, HashSet<string> seen, bool skipCooked)
    {
        foreach (var e in new DirectoryInfo(dir).EnumerateFileSystemInfos("*", Options))
        {
            var name = e.Name;
            if (name.StartsWith('.')) continue;
            if ((e.Attributes & FileAttributes.ReparsePoint) != 0 || e.LinkTarget != null)
                throw new DirHashException($"{e.FullName}: its folder contains links, which server sync does not send. Install the mod as a normal copy instead: switch Vortex to hardlink deployment, or copy the folder");
            var nfc = Nfc(name) ?? throw new DirHashException($"{e.FullName}: name is not valid Unicode");
            var path = rel.Length == 0 ? nfc : rel + "/" + nfc;
            if (e is DirectoryInfo d)
            {
                if (skipCooked && string.Equals(path, Cooked, StringComparison.Ordinal)) continue;
                Walk(d.FullName, path, list, seen, skipCooked);
            }
            else if (e is FileInfo f && (f.Attributes & FileAttributes.Device) == 0)
            {
                if (!seen.Add(path)) throw new DirHashException($"{e.FullName}: two names are equal after NFC normalization");
                list.Add((Encoding.UTF8.GetBytes(path), f.FullName));
            }
            else
            {
                throw new DirHashException($"{e.FullName}: not a regular file or folder");
            }
        }
    }
}
