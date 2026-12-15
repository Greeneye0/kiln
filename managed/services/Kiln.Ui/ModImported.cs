// SPDX-License-Identifier: MIT
// When the version of a mod in use came to this PC (the Mods page's "Newest added" / "Oldest added", kiln#309): the import
// date the launcher's Library keeps beside each version's folder (kiln-manage library.rs ImportRecord:
// <data>/library/<kind>/<id>/<version>+<hash8>.json, "imported"). A mod that runs from the Library is found by its own path, a
// copy the launcher placed in an engine's folder by its marker (.kiln-library.json) and the active profile's Library.
// Anything else (a mod put there by hand, a game folder made by Copy mode, a server's) has no date: a folder's own times say
// when it was copied, unpacked or synced, so they are never used. Read on the catalog's worker, with the mod's icon.
using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;

namespace Kiln;

/// <summary>The import date of a mod's version, from the launcher's Library.</summary>
internal static class ModImported
{
    private const long MaxRecord = 64 << 10;
    private const int MaxKnown = 4096;

    // the records read so far, by path: read again when the file's length or time is another one
    private static readonly ConcurrentDictionary<string, (long Length, DateTime Written, string? Hash, DateTimeOffset? Imported)> Known =
        new(StringComparer.Ordinal);

    /// <summary>When the launcher imported the mod in <paramref name="folder"/>, or null when that is not known.
    /// <paramref name="config"/>: the active profile's config folder (<c>&lt;data&gt;/profiles/&lt;id&gt;/config</c>), which says
    /// where the Library of a placed copy is. Never throws.</summary>
    public static DateTimeOffset? Of(string? folder, string? config)
    {
        if (folder is not { Length: > 0 }) return null;
        try
        {
            // the version's folder itself, or a mod one folder down in it (a package with the mod's folder inside)
            var entry = folder.TrimEnd('/', '\\');
            for (var up = 0; up < 2 && entry.Length > 0; up++)
            {
                if (EntryOf(entry) is { } e) return Record(entry + ".json", e.Kind, e.Id, e.Version, e.Hash8, null);
                var cut = entry.LastIndexOfAny(['/', '\\']);
                if (cut <= 0) break;
                entry = entry[..cut];
            }
            return ModCatalog.PlacedMarker(folder) is { Kind: { } kind, Id: { } id, Version: { } version, Hash: { } hash } &&
                   IsName(kind) && IsName(id) && IsName(version) && Hash8(hash) is { } hash8 && LibraryOf(config) is { } library
                ? Record(Path.Combine(library, kind, id, version + "+" + hash8 + ".json"), kind, id, version, hash8, hash) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or
                                      System.Security.SecurityException)
        {
            return null;
        }
    }

    // ".../library/<kind>/<id>/<version>+<hash8>": the Library's folder of one version (both kinds of separators: Wine's paths)
    private static (string Kind, string Id, string Version, string Hash8)? EntryOf(string folder)
    {
        var parts = folder.Split('/', '\\');
        if (parts.Length < 5 || !parts[^4].Equals("library", StringComparison.OrdinalIgnoreCase)) return null;
        var plus = parts[^1].LastIndexOf('+');
        if (plus <= 0 || !IsHash8(parts[^1].AsSpan(plus + 1)) || parts[^2].Length == 0 || parts[^3].Length == 0) return null;
        return (parts[^3], parts[^2], parts[^1][..plus], parts[^1][(plus + 1)..]);
    }

    // <data>/library of the profile whose config folder this is; null for a config folder of another shape
    private static string? LibraryOf(string? config)
    {
        var profile = Path.GetDirectoryName(config?.TrimEnd('/', '\\'));
        var profiles = Path.GetDirectoryName(profile);
        if (!string.Equals(Path.GetFileName(profiles), "profiles", StringComparison.OrdinalIgnoreCase)) return null;
        return Path.GetDirectoryName(profiles) is { Length: > 0 } data ? Path.Combine(data, "library") : null;
    }

    private static DateTimeOffset? Record(string path, string kind, string id, string version, string hash8, string? hash)
    {
        var file = new FileInfo(path);
        if (!file.Exists || file.Length > MaxRecord) return null;
        if (!Known.TryGetValue(path, out var known) || known.Length != file.Length || known.Written != file.LastWriteTimeUtc)
        {
            if (Known.Count >= MaxKnown) Known.Clear();
            var (own, imported) = Read(path, kind, id, version, hash8);
            Known[path] = known = (file.Length, file.LastWriteTimeUtc, own, imported);
        }
        // (a marker names the whole hash: other files whose hash only begins alike are another version)
        return hash is null || hash == known.Hash ? known.Imported : null;
    }

    private static (string? Hash, DateTimeOffset? Imported) Read(string path, string kind, string id, string version, string hash8)
    {
        if (ModCatalog.ReadJson(path, out _) is not { ValueKind: JsonValueKind.Object } d) return default;
        string? Text(string name) => d.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        try
        {
            // the record is this version's: what its place says is what it says
            if (!d.TryGetProperty("format", out var f) || f.ValueKind != JsonValueKind.Number || !f.TryGetInt32(out var format) || format != 1 ||
                Text("kind") != kind || Text("id") != id || Text("version") != version || Text("hash") is not { } own || Hash8(own) != hash8) return default;
            return (own, Time(Text("imported")));
        }
        catch (InvalidOperationException) { return default; }  // a lone surrogate escape: no string to read
    }

    private static readonly string[] Formats = ["yyyy-MM-dd'T'HH:mm:ssK", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFK"];

    /// <summary>An RFC 3339 time with its zone ("2026-12-15T20:40:53Z"), as the launcher writes it, in UTC; null for anything
    /// else (a time without a zone is no moment).</summary>
    internal static DateTimeOffset? Time(string? s) =>
        s is { Length: >= 20 } && (s[^1] == 'Z' || s[^6] is '+' or '-') &&
        DateTimeOffset.TryParseExact(s, Formats, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal, out var t) ? t : null;

    /// <summary>The day of an import as the details show it, where the player is: "2026-12-15", the same in every language.</summary>
    internal static string Day(DateTimeOffset imported) => imported.ToLocalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    // the first 8 characters of a kdh1 or a bare sha256, as the Library names its folders (hash.rs hash8)
    private static string? Hash8(string hash)
    {
        var hex = hash.StartsWith("kdh1:", StringComparison.Ordinal) ? hash[5..] : hash;
        return hex.Length == 64 && IsHash8(hex.AsSpan(0, 8)) ? hex[..8] : null;
    }

    private static bool IsHash8(ReadOnlySpan<char> s)
    {
        if (s.Length != 8) return false;
        foreach (var c in s)
            if (!char.IsAsciiHexDigitLower(c)) return false;
        return true;
    }

    // one folder's name and nothing that leaves it (the marker is a file anyone can write)
    private static bool IsName(string s) => s.Length is > 0 and <= 200 && s is not ("." or "..") && s.IndexOfAny(['/', '\\', ':', '\0']) < 0;
}
