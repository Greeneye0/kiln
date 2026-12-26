// SPDX-License-Identifier: MIT
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Kiln.Host;

internal sealed partial class ModPackage
{
    // A last-good record in host state, outside the mod's data and its unpacked files. Written only for
    // an admitted version. Never discover mods from records, and never follow a path supplied by one.
    private sealed record Receipt(int Format, string Source, string Id, long Length, string Hash,
        Dictionary<string, Entry> Entries, byte[][] Blocks, string? Stamp, int Next);

    internal static string ReceiptPath(string state, string path, string data)
    {
        var key = Path.GetFullPath(path) + "\0" + Path.GetFullPath(data);
        if (OperatingSystem.IsWindows()) key = key.ToUpperInvariant();
        return Path.Combine(state, "packages", Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key))));
    }

    internal void SaveReceipt(string path, string id)
    {
        if (_source == null || Recovered) return;
        var dir = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(dir);
        ModPackageCache.NoLinks(path, dir);
        var temp = path + "." + Guid.NewGuid().ToString("N");
        try
        {
            using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
            {
                file.Position = 32;
                JsonSerializer.Serialize(file, new Receipt(1, _source, id, _length, Hash, _entries, _blocks, _stamp, _next));
                file.Position = 32;
                var sum = SHA256.HashData(file);
                file.Position = 0;
                file.Write(sum);
            }
            File.Move(temp, path, true);
        }
        finally { File.Delete(temp); }
    }

    internal bool Recovered { get; private set; }
    internal string? RecoveryReason { get; set; }

    private string? _stamp;
    private int _next;
    private bool _reused;
    internal static long? TestLarge;
    private static bool Large(long length) => length > (TestLarge ?? Array.MaxLength);

    // Only an archive the old reader could not hold may take this shortcut. Check the central and
    // local headers as usual. Recheck both ends and a rotating eighth of the original blocks on each
    // successful start. The entire unpacked tree still has to pass its normal SHA-256 walk.
    private bool Reuse(ModPackage? saved)
    {
        if (saved == null || _stamp == null || saved._stamp != _stamp || _length != saved._length ||
            _entries.Count != saved._entries.Count || _input == null) return false;
        foreach (var (name, e) in _entries)
            if (!saved._entries.TryGetValue(name, out var old) || e.Offset != old.Offset || e.Size != old.Size ||
                e.Compressed != old.Compressed || e.Method != old.Method || e.Crc != old.Crc) return false;
        using var buffer = new OnCores.Buffer();
        for (int i = 0; i < saved._blocks.Length; ++i)
        {
            if (i != 0 && i != saved._blocks.Length - 1 && i % 8 != saved._next) continue;
            long at = (long)i * Block;
            var part = buffer.Piece[..(int)Math.Min(Block, _length - at)];
            _input.Read(at, part);
            if (!SHA256.HashData(part).AsSpan().SequenceEqual(saved._blocks[i])) return false;
        }
        foreach (var (name, e) in _entries) e.Digest = saved._entries[name].Digest;
        Hash = saved.Hash;
        _blocks = saved._blocks;
        _next = (saved._next + 1) % 8;
        _reused = true;
        return true;
    }

    private static ModPackage? Prior(string? receipt, string? source)
    {
        if (receipt == null || source == null) return null;
        try { return LastGood(receipt, source, out _); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        { return null; }
    }

    internal static ModPackage? LastGood(string path, string source, out string id)
    {
        id = "";
        if (!File.Exists(path)) return null;
        ModPackageCache.NoLinks(path, Path.GetDirectoryName(path)!);
        using var file = File.OpenRead(path);
        Span<byte> sum = stackalloc byte[32];
        file.ReadExactly(sum);
        if (!SHA256.HashData(file).AsSpan().SequenceEqual(sum)) return null;
        file.Position = 32;
        var r = JsonSerializer.Deserialize<Receipt>(file);
        if (r is not { Format: 1, Source: not null, Id: not null, Hash.Length: 64, Length: > 0, Entries: not null, Blocks: not null }
            || !string.Equals(r.Source, Path.GetFullPath(source), OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)
            || !Manifest.IdPattern.IsMatch(r.Id) || !ModFiles.PortablePart(r.Id) || !r.Hash.All(Uri.IsHexDigit)
            || r.Blocks.LongLength != 1 + (r.Length - 1) / Block || r.Blocks.Any(b => b is not { Length: 32 })
            || r.Next is < 0 or >= 8 || !r.Entries.ContainsKey(Manifest.FileName)) return null;
        var package = new ModPackage(r.Length, null, null)
            { _source = r.Source, _stamp = r.Stamp, _next = r.Next, _blocks = r.Blocks, Hash = r.Hash, Recovered = true };
        long total = 0;
        foreach (var (name, e) in r.Entries)
        {
            if (!(name.EndsWith('/') ? name[..^1] : name).Split('/').All(ModFiles.PortablePart)
                || e is not { Digest.Length: 32, Method: 0 or 8, Size: >= 0, Offset: >= 0, Compressed: >= 0 }
                || e.Offset > r.Length || e.Compressed > r.Length - e.Offset || e.Size > long.MaxValue - total
                || (name.EndsWith('/') && e.Size != 0)) return null;
            total += e.Size;
            package._entries.Add(name, e);
        }
        id = r.Id;
        return package;
    }
}

internal sealed partial class ModManager
{
    private string ReceiptFor(string path) => ModPackage.ReceiptPath(Path.Combine(Path.GetDirectoryName(_modsDirectory)!, "state"), path, _dataDirectory);

    // A source that disappeared is an uninstall. An incomplete replacement at the same path is recoverable
    // only if the exact old tree still passes the full cache walk, and its manifest still passes normal admission.
    private ModCandidate RecoverPackage(string path, string why, string? expectedId = null)
    {
        ModCandidate failed = new() { Directory = path, Error = $"mod package {Path.GetFileName(path)}: {why}" };
        if (!File.Exists(path)) return failed;
        try
        {
            var old = ModPackage.LastGood(ReceiptFor(path), path, out var id);
            if (old == null || (expectedId != null && id != expectedId)) return failed;
            var root = Path.Combine(_dataDirectory, id, ModPackageCache.Folder, old.Hash);
            if (!_packages.Leases.ContainsKey(root))
            {
                var lease = ModPackageCache.TryExisting(old, root);
                if (lease == null) return failed;
                _packages.Leases.Add(root, lease);
            }
            old.ReadFrom(root);
            old.RecoveryReason = why;
            var restored = ModCandidate.Read(path, null, taken: old);
            if (restored.Manifest?.Id != id) return failed;
            _host.Log(LogLevel.Warn, $"mod package {Path.GetFileName(path)}: {why}. Kiln is using the previous version ({restored.Manifest.Version}).");
            return restored;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        { return failed; }
    }
}
