// SPDX-License-Identifier: MIT
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;

namespace Kiln;

// One atomic file per world/key. A JSON header on its own line, then the game's uncompressed upload, without
// transcoding or an extra length prefix. Keep the account as text so an editor never rounds a 64-bit value.
internal sealed record CharacterHeader(int Format, Guid CharacterId, string Account, string Name, string Profile,
    int Revision, DateTimeOffset Created, DateTimeOffset LastSaved, long PlaySeconds, int? Level, string Sha256,
    string? Definition = null, CharacterChange? Pending = null, uint? RespawnScene = null, ItemOrigins Origins = default);

internal sealed record CharacterChange(string Profile, CharacterPart[] Parts, bool Recreate);

internal sealed record CharacterFile(CharacterHeader Header, byte[] Upload)
{
    internal CharacterKey Key => new(ulong.Parse(Header.Account, CultureInfo.InvariantCulture), Header.CharacterId);
}

internal sealed class ServerCharacterStore(string worldRoot, bool byAccount)
{
    internal const string Folder = "server-characters";
    internal const int Copies = 3;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { AllowDuplicateProperties = false };
    private readonly string _directory = Path.Combine(worldRoot, Folder);

    internal CharacterKey Key(CharacterKey actual) => byAccount ? new(actual.Account, Guid.Empty) : actual;

    internal string FileName(CharacterKey key)
    {
        if (key.Account == 0 || (!byAccount && key.Id == Guid.Empty))
            throw new ArgumentException("A server character needs an account and a character id.");
        return Path.Combine(_directory, byAccount ? $"account-{key.Account:x16}.ksc" : $"{key.Id:N}.ksc");
    }

    private static CharacterFile Decode(byte[] bytes)
    {
        int end = Array.IndexOf(bytes, (byte)'\n');
        if (end <= 0 || end + 1 == bytes.Length) throw new InvalidDataException("Missing character header or upload.");
        var h = JsonSerializer.Deserialize<CharacterHeader>(bytes.AsSpan(0, end), Json);
        var upload = bytes[(end + 1)..];
        if (h is not { Format: 1, Revision: > 0, PlaySeconds: >= 0 } || h.CharacterId == Guid.Empty ||
            !ulong.TryParse(h.Account, NumberStyles.None, CultureInfo.InvariantCulture, out var account) || account == 0 ||
            string.IsNullOrWhiteSpace(h.Profile) || h.Name is null || h.Created == default || h.LastSaved == default ||
            !string.Equals(h.Sha256, Convert.ToHexStringLower(SHA256.HashData(upload)), StringComparison.Ordinal))
            throw new InvalidDataException("Unreadable server character or upload checksum mismatch. Restore a backup.");
        if (h.Pending is { } change && (string.IsNullOrWhiteSpace(change.Profile) ||
            change.Parts is not { Length: > 0 } || change.Parts.Any(p => !Enum.IsDefined(p)) ||
            change.Parts.Distinct().Count() != change.Parts.Length))
            throw new InvalidDataException("Unreadable pending server character request. Restore a backup.");
        return new(h, upload);
    }

    internal CharacterFile? Read(CharacterKey key)
    {
        var path = FileName(key);
        CharacterFile file;
        try { file = Decode(File.ReadAllBytes(path)); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
        if (Key(file.Key) != Key(key)) throw new InvalidDataException("Server character belongs to a different player.");
        return file;
    }

    // A backup index can faithfully hash an already damaged or misfiled upload.
    // Check all rolling copies with the same decoder used at join, in either storage mode.
    internal static void ValidateCopy(string path)
    {
        var key = Decode(File.ReadAllBytes(path)).Key;
        var name = Path.GetFileName(path);
        var expected = name.StartsWith("account-", StringComparison.Ordinal)
            ? $"account-{key.Account:x16}.ksc" : $"{key.Id:N}.ksc";
        if (name != expected && !Enumerable.Range(1, Copies).Any(i => name == $"{expected}.{i}"))
            throw new InvalidDataException($"Character header does not match {name}.");
    }

    internal IEnumerable<CharacterFile> List()
    {
        if (!Directory.Exists(_directory)) yield break;
        foreach (var path in Directory.EnumerateFiles(_directory, "*.ksc").Order(StringComparer.Ordinal))
        {
            if (Path.GetFileName(path).StartsWith("account-", StringComparison.Ordinal) != byAccount) continue;
            var file = Decode(File.ReadAllBytes(path));
            if (!string.Equals(path, FileName(file.Key), StringComparison.Ordinal))
                throw new InvalidDataException($"Character header does not match {Path.GetFileName(path)}.");
            yield return file;
        }
    }

    private static byte[] Encode(CharacterHeader header, byte[] upload) =>
        [.. JsonSerializer.SerializeToUtf8Bytes(header, Json), (byte)'\n', .. upload];

    // A failed commit must never rotate its rejected candidate into the recovery copies.
    internal void RestorePrevious(CharacterFile previous) =>
        WorldStore.WriteAtomic(FileName(previous.Key), Encode(previous.Header, previous.Upload));

    internal CharacterFile Write(CharacterKey key, string name, string profile, int revision, DateTimeOffset created,
        DateTimeOffset saved, long playSeconds, int? level, byte[] upload, string? definition = null, CharacterChange? pending = null, uint? respawnScene = null, ItemOrigins origins = default)
    {
        var path = FileName(key);
        var h = new CharacterHeader(1, key.Id, key.Account.ToString(CultureInfo.InvariantCulture), name, profile, revision,
            created, saved, playSeconds, level, Convert.ToHexStringLower(SHA256.HashData(upload)), definition, pending, respawnScene, origins);
        var data = Encode(h, upload);
        var file = Decode(data);
        Directory.CreateDirectory(_directory);
        if (Read(key) != null)
        {
            for (int i = Copies; i > 1; --i)
            {
                string prior = $"{path}.{i - 1}";
                if (File.Exists(prior)) File.Move(prior, $"{path}.{i}", true);
            }
            WorldStore.WriteAtomic(path + ".1", File.ReadAllBytes(path));
        }
        WorldStore.WriteAtomic(path, data);
        return file;
    }

    internal static void Backup(string root, string worldId, Action<string, string> add)
    {
        var dir = Path.Combine(root, Folder);
        // Directory.Exists also reports false on access errors. Only an absent
        // store means there are no characters to include in this generation.
        FileAttributes attributes;
        try { attributes = File.GetAttributes(dir); }
        catch (FileNotFoundException) { return; }
        if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
            throw new IOException("Cannot back up a linked or invalid server character folder");
        foreach (var path in Directory.EnumerateFiles(dir, "*.ksc*"))
        {
            string name = Path.GetFileName(path);
            if (name.EndsWith(".ksc", StringComparison.Ordinal) ||
                Enumerable.Range(1, Copies).Any(i => name.EndsWith($".ksc.{i}", StringComparison.Ordinal)))
                add(path, Path.Combine("worlds", worldId, Folder, name));
        }
    }

    internal bool Delete(CharacterKey key)
    {
        if (Read(key) == null) return false;
        string path = FileName(key);
        for (int i = 1; i <= Copies; ++i) File.Delete($"{path}.{i}");
        File.Delete(path);
        return true;
    }
}
