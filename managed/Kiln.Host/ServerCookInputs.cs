// SPDX-License-Identifier: MIT
using System.Security.Cryptography;
using System.Text.Json;

namespace Kiln.Host;

/// <summary>Inputs to kdh1, never a cached directory identity. Each walk still checks the set of
/// paths. Only a matching open file, length, identity, change time and write time can reuse a digest.</summary>
internal sealed class ServerCookInputs
{
    private sealed record Entry(long Length, string Stamp, string Digest);
    private readonly ModPackage? _package;
    private readonly Func<string, (long Size, byte[] Sha256)>? _recorded;
    private readonly string? _game, _cache;
    private Dictionary<string, Entry>? _entries;
    private bool _changed;

    // Private work copies only use digests obtained while streaming this very copy.
    internal ServerCookInputs() { }

    internal ServerCookInputs(string game, string folder, ModPackage? package)
    {
        _package = package;
        if (package is not null) _recorded = package.CreateFiles(folder, "").Recorded;
        else
        {
            _game = game;
            _cache = Path.Combine(game, "kiln", "state", "server-cook-inputs", ServerCookTransaction.Key(folder));
        }
    }

    internal (string Hex, long Size) Digest(string name, string path, OnCores.Buffer buffer)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var length = file.Length;
        if (_package is not null && _recorded is not null && _package.Exists(name))
        {
            // Matches checks the package's unpack stamp, or verifies the bytes against its digest.
            if (!_package.Matches(name, file, buffer)) throw new IOException($"Mod package input changed: {name}");
            var recorded = _recorded(name);
            return (Convert.ToHexStringLower(recorded.Sha256), recorded.Size);
        }
        var stamp = length > ModPackage.Block && !name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
            ? PackageStamp.Of(file) : null;
        if (stamp is not null)
        {
            _entries ??= Read();
            if (_entries.TryGetValue(name, out var old) && old is { Digest.Length: 64 } &&
                old.Length == length && stamp == old.Stamp && old.Digest.All(Uri.IsHexDigit))
                return (old.Digest, length);
        }
        var digest = Convert.ToHexStringLower(SHA256.HashData(file));
        if (length != file.Position || file.Length != length || (stamp is not null && stamp != PackageStamp.Of(file)))
            throw new IOException($"Mod input changed while reading: {name}");
        if (stamp is not null)
        {
            _entries![name] = new(length, stamp, digest);
            _changed = true;
        }
        return (digest, length);
    }

    internal void Copied(string name, FileStream output, byte[] digest)
    {
        output.Flush();
        if (PackageStamp.Of(output) is { } stamp)
            (_entries ??= new())[name.Replace(Path.DirectorySeparatorChar, '/')] =
                new(output.Length, stamp, Convert.ToHexStringLower(digest));
    }

    // A lost or damaged cache only costs another full read. Never trust a path from the cache.
    private Dictionary<string, Entry> Read()
    {
        if (_cache is null || !File.Exists(_cache) || !ServerCookHash.PlainPathUnder(_game!, _cache)) return new();
        try
        {
            using var input = File.OpenRead(_cache);
            Span<byte> checksum = stackalloc byte[32];
            input.ReadExactly(checksum);
            if (!checksum.SequenceEqual(SHA256.HashData(input))) return new();
            input.Position = 32;
            return JsonSerializer.Deserialize<Dictionary<string, Entry>>(input) ?? new();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return new(); }
    }

    internal void Save()
    {
        if (!_changed || _cache is null || !ServerCookHash.PlainPathUnder(_game!, _cache)) return;
        var temp = _cache + "." + Guid.NewGuid().ToString("N");
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_cache)!);
            using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
            {
                file.Position = 32;
                JsonSerializer.Serialize(file, _entries);
                file.Position = 32;
                var sum = SHA256.HashData(file);
                file.Position = 0;
                file.Write(sum);
            }
            File.Move(temp, _cache, overwrite: true);
            _changed = false;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            try { File.Delete(temp); } catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException) { }
        }
    }
}
