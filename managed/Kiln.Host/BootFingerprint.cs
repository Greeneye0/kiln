// SPDX-License-Identifier: MIT
// The boot content fingerprint of each boot mod a generation committed (docs/kiln/network.md "Boot content at the join"). OnBoot runs
// before the connection, so a setting it reads (a resource patch's value) gives each process its own game data, and a later config sync
// cannot rebuild the one-shot generation. The join compares this fingerprint instead: Kiln.Network reads Current() by reflection
// (Kiln.Network does not reference Kiln.Host) and sends it in HELLO and WELCOME.
//
// What it covers, for one mod: every document the IR envelope commits for it (each collector's {owner, key, document}: what its OnBoot
// staged, as Kiln.Blocks lowered it), and the "resourcePatches" (and "baseRules", keyed "baseRules@<name>") of its blocks/*.json and the "gearRules" of its content/*.json, read as
// kiln.content's prepare reads them (gamedata_bootpatch.cpp file_docs; a key the file and OnBoot both have stays the file's). What it leaves out, because it differs per
// machine or per role and changes no committed data: the envelope's owner entry (roles, the inputs hash over the whole folder, the
// requires list), object key order, file-system order (entries are sorted by collector and key, except patches keep application order; files by name), number spelling (1500,
// 1500.0, 1.5e3), and the mod's own folder inside a string (an item icon's full path counts as "$mod/<path>"). Other
// files of the mod (its assets, VFX, quests) are not in it: the mod's version stands for them.
//
// The shared fingerprint (SharedOf, EMBER #11 step 2a): the same rows, after the same file-over-staged precedence, minus each winning
// resource patch document marked "personal": true (the whole row; a personal blocks-file document still shadows the staged document of
// its key), hashed the same way under its own scheme line. Base rules, villager combat blocks and their bodies, gear rules and every other
// collector always count. It is published beside the legacy fingerprint (SharedCurrent, PersonalCurrent). Kiln.Network offers it in
// HELLO and compares it when selected by the server; older peers keep using the unchanged legacy fingerprint, personal documents counted.
using System.Globalization;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Kiln.Host;

internal static class BootFingerprint
{
    /// <summary>The value of a boot mod that is in the generation's graph and was left out (or faulted since).</summary>
    internal const string Out = "out";

    /// <summary>The scheme: a change of what is hashed gives every mod another fingerprint, so the line names it.</summary>
    private const string Scheme = "kiln-boot-fingerprint 1";

    /// <summary>The shared fingerprint's scheme (<see cref="SharedOf"/>): a line of its own, so a shared digest and a legacy one never match.</summary>
    private const string SharedScheme = "kiln-boot-shared 1";

    /// <summary>A mod's <see cref="SharedOf"/>: the digest of its shared rows (64 hex digits, also when every row was personal), and whether
    /// a winning resource patch document of it is personal.</summary>
    internal readonly record struct SharedFingerprint(string Hash, bool UsesPersonal);

    private static readonly object Gate = new();
    private static (ulong Generation, IReadOnlyDictionary<string, string?> Mods, IReadOnlyDictionary<string, SharedFingerprint?> Shared) _published =
        (0, new Dictionary<string, string?>(), new Dictionary<string, SharedFingerprint?>());

    /// <summary>What generation <paramref name="generation"/> committed, by mod id (side both only): the fingerprint, or null for a mod
    /// that was left out of it; and in <paramref name="shared"/> the same mods' <see cref="SharedOf"/> (null for a mod left out). Set once,
    /// when the generation is published; a publication without <paramref name="shared"/> publishes no shared values.</summary>
    internal static void Publish(ulong generation, IReadOnlyDictionary<string, string?> mods, IReadOnlyDictionary<string, SharedFingerprint?>? shared = null)
    {
        var s = shared is null ? new Dictionary<string, SharedFingerprint?>() : new Dictionary<string, SharedFingerprint?>(shared, StringComparer.Ordinal);
        lock (Gate) _published = (generation, new Dictionary<string, string?>(mods, StringComparer.Ordinal), s);
    }

    /// <summary>Kiln.Network's view, by reflection (BootGate.cs): each side-both boot mod of this process's generation, id -> 64 hex
    /// digits, or <see cref="Out"/> when it was left out or its content faulted since (its state now). Empty without a published
    /// generation.</summary>
    internal static IReadOnlyDictionary<string, string> Current()
    {
        (ulong Generation, IReadOnlyDictionary<string, string?> Mods, IReadOnlyDictionary<string, SharedFingerprint?> Shared) p;
        lock (Gate) p = _published;
        var d = new Dictionary<string, string>(StringComparer.Ordinal);
        if (p.Generation == 0 || p.Generation != BootGeneration.Number) return d;
        foreach (var (id, fp) in p.Mods)
            d[id] = fp != null && BootGeneration.Report(id) is { State: BootModState.Committed } ? fp : Out;
        return d;
    }

    /// <summary><see cref="Current"/> for the shared fingerprint (<see cref="SharedOf"/>), on the same publication and the same rule: each
    /// side-both boot mod of this process's generation, id -> 64 hex digits, or <see cref="Out"/>. Empty without a published generation or
    /// shared values. Kiln.Network offers these in HELLO for the server to select.</summary>
    internal static IReadOnlyDictionary<string, string> SharedCurrent() =>
        SharedLive().ToDictionary(e => e.Key, e => e.Value?.Hash ?? Out, StringComparer.Ordinal);

    /// <summary>The same mods as <see cref="SharedCurrent"/>: true for a mod whose winning documents include a personal resource patch;
    /// false for one with none, and for one that is <see cref="Out"/> (its content is not compared).</summary>
    internal static IReadOnlyDictionary<string, bool> PersonalCurrent() =>
        SharedLive().ToDictionary(e => e.Key, e => e.Value is { UsesPersonal: true }, StringComparer.Ordinal);

    // The published shared values of this process's generation, as Current() reads the legacy ones: null for a mod left out or faulted since.
    private static Dictionary<string, SharedFingerprint?> SharedLive()
    {
        (ulong Generation, IReadOnlyDictionary<string, string?> Mods, IReadOnlyDictionary<string, SharedFingerprint?> Shared) p;
        lock (Gate) p = _published;
        var d = new Dictionary<string, SharedFingerprint?>(StringComparer.Ordinal);
        if (p.Generation == 0 || p.Generation != BootGeneration.Number) return d;
        foreach (var (id, s) in p.Shared)
            d[id] = s != null && BootGeneration.Report(id) is { State: BootModState.Committed } ? s : null;
        return d;
    }

    // Set by the registry dispatcher, read through the same reflection seam as Current(). No state-file reads:
    // a previous process's registry.json must never become this process's join fingerprint.
    internal static Func<string?>? RegistrySource;

    internal static string? RegistryCurrent()
    {
        try
        {
            if (RegistrySource?.Invoke() is not { } text) return null;
            using var doc = JsonDocument.Parse(text);
            if (!doc.RootElement.TryGetProperty("bootSync", out var sync) || sync.ValueKind != JsonValueKind.Object ||
                !sync.TryGetProperty("values", out var values) || !sync.TryGetProperty("order", out var order)) return null;
            static bool Hash(string? s) => s is { Length: 64 } && s.AsSpan().IndexOfAnyExcept("0123456789abcdef") < 0;
            var v = values.GetString(); var o = order.GetString();
            return Hash(v) && Hash(o) ? $"1:{v}:{o}" : null;
        }
        catch (Exception) { return null; } // an older/unavailable native service supplies no additive part
    }

    /// <summary>0.2.0-dev.32: bootSync's per-field digests ("&lt;registry&gt;.&lt;field&gt;" -> 64 hex digits), read by Kiln.Network
    /// (BootGate) through the same seam so a join whose registry values differ can name the registry and field. Null without a
    /// published registry part or from an older native stage; malformed rows are left out.</summary>
    internal static IReadOnlyDictionary<string, string>? RegistryFieldsCurrent()
    {
        try
        {
            if (RegistryCurrent() is null || RegistrySource?.Invoke() is not { } text) return null;
            using var doc = JsonDocument.Parse(text);
            if (!doc.RootElement.TryGetProperty("bootSync", out var sync) || !sync.TryGetProperty("fields", out var fields) ||
                fields.ValueKind != JsonValueKind.Object) return null;
            var d = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var f in fields.EnumerateObject())
                if (f.Value.ValueKind == JsonValueKind.String && f.Value.GetString() is { Length: 64 } h && h.AsSpan().IndexOfAnyExcept("0123456789abcdef") < 0)
                    d[f.Name] = h;
            return d;
        }
        catch (Exception) { return null; }
    }

    /// <summary>Effect replay at the join (0.2.0-dev.32): the start snapshot's <c>replaySync</c> object, as JSON text (Kiln.Network's
    /// ReplayGate encodes it for the handshake), or null when the native stage gives none (an older kiln-content.dll).</summary>
    internal static string? ReplayCurrent()
    {
        try
        {
            if (RegistrySource?.Invoke() is not { } text) return null;
            using var doc = JsonDocument.Parse(text);
            return doc.RootElement.TryGetProperty("replaySync", out var sync) && sync.ValueKind == JsonValueKind.Object ? sync.GetRawText() : null;
        }
        catch (Exception) { return null; }
    }

    /// <summary>The fingerprint of mod <paramref name="modId"/> (folder <paramref name="directory"/>) over the envelope's
    /// <paramref name="collectors"/> (collector -> [{owner, key, document}]) and its blocks files' resource patches: lower-case SHA-256 hex.</summary>
    internal static string Of(string modId, string directory, JsonObject collectors, string? bodies = null)
    {
        var entries = Entries(modId, directory, collectors);
        WithBodies(modId, entries, bodies);
        var text = CanonicalText(entries, Roots(directory));
        LabDump(modId, text);
        return Sha(text);
    }

    /// <summary>The shared fingerprint of mod <paramref name="modId"/> (EMBER #11): <see cref="Of"/>'s rows after the file-over-staged
    /// precedence, minus each resource patch row whose document is <see cref="Personal"/>, under <see cref="SharedScheme"/>. A mod whose
    /// rows are all personal gets the digest of no rows. Nothing else is left out: villager bodies, base rules and other collectors count.</summary>
    internal static SharedFingerprint SharedOf(string modId, string directory, JsonObject collectors, string? bodies = null)
    {
        var rows = Rows(modId, directory, collectors);
        var personal = rows.Any(r => r.ResourcePatch && Personal(r.Document));
        var entries = rows.Where(r => !(r.ResourcePatch && Personal(r.Document))).Select(r => (r.Collector, r.Key, r.Document)).ToList();
        WithBodies(modId, entries, bodies);
        return new SharedFingerprint(Sha(CanonicalText(entries, Roots(directory), SharedScheme)), personal);
    }

    /// <summary>A resource patch document marked personal (EMBER #11 step 1): an object whose <c>"personal"</c> is the JSON boolean true.
    /// Any other value is not a marker (kiln.content refuses it), so that document counts as shared.</summary>
    internal static bool Personal(JsonNode? document) =>
        document is JsonObject o && o.TryGetPropertyValue("personal", out var marker) && marker is JsonValue v && v.GetValueKind() == JsonValueKind.True;

    // villager combat bodies (since 0.2.0-dev.31.33): what kiln.content made of them in this process counts too, for a mod with a
    // villagerCombat block: a process whose villager death guard was off made none (fail closed) from the same block, and its
    // villagers' templates differ from those of a process that made them
    private static void WithBodies(string modId, List<(string Collector, string Key, JsonNode? Document)> entries, string? bodies)
    {
        // An NpcBlock can come from the previous start's C# export. Hash the resolved clone, source, brain and
        // styles from the native plan even when its author has no separate villagerCombat document.
        if (bodies == null) return;
        var ownsClone = bodies.StartsWith("made ", StringComparison.Ordinal) &&
            bodies[5..].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Any(id => id.StartsWith(modId + ":", StringComparison.Ordinal));
        if (ownsClone || entries.Any(e => e.Collector == "patches" && e.Key.StartsWith(VillagerCombatPrefix, StringComparison.Ordinal)))
            entries.Add(("outcome", VillagerBodyRow, JsonValue.Create(bodies)));
    }

    /// <summary>kiln.content's row of this start's villager combat bodies, and their documents' key prefix.</summary>
    internal const string VillagerBodyRow = "villagers.combat.body", VillagerCombatPrefix = "villagerCombat@";

    /// <summary>A base rule's document key prefix in the patches collector (as kiln.content and Kiln.Blocks key it).</summary>
    private const string BaseRulesPrefix = "baseRules@";

    /// <summary>A resource copy's document key prefix in the patches collector (as kiln.content and Kiln.Blocks key it).</summary>
    private const string ResourceCopiesPrefix = "resourceCopies@";

    /// <summary>This process's villager combat bodies as <see cref="Of"/> counts them; null without the row (no block in this start).</summary>
    internal static string? VillagerBodies()
    {
        var row = Capabilities.Get(VillagerBodyRow);
        return row.Reason == CapabilityReason.Unknown ? null : BodyOutcome(row.State == CapabilityState.Available, row.ReasonText);
    }

    /// <summary>The row as it is hashed: "made" and the villager ids, sorted (mods are read in folder order, which can differ between
    /// machines), or "none" whatever the reason (a reason differs per process and changes nothing in the game's data).</summary>
    internal static string BodyOutcome(bool made, string? text)
    {
        if (!made) return "none";
        var t = text ?? "";
        var at = t.IndexOf(": ", StringComparison.Ordinal);
        var ids = (at < 0 ? t : t[(at + 2)..]).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return "made " + string.Join(",", ids.Order(StringComparer.Ordinal));
    }

    /// <summary>Labs only: while <c>kiln/control/boot-fingerprint.dump</c> exists, each fingerprint's hashed text is written to
    /// <c>kiln/state/boot-fingerprints/&lt;id&gt;.txt</c> (UTF-8, the exact bytes), so two processes' inputs can be compared line by line.
    /// Nothing creates the file in a release.</summary>
    internal const string DumpSwitch = "boot-fingerprint.dump";

    private static void LabDump(string modId, string text)
    {
        try
        {
            if (!File.Exists(Path.Combine(KilnPaths.Root, "control", DumpSwitch))) return;
            var dir = Directory.CreateDirectory(Path.Combine(KilnPaths.State, "boot-fingerprints")).FullName;
            File.WriteAllBytes(Path.Combine(dir, modId + ".txt"), Encoding.UTF8.GetBytes(text));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            // a lab aid: the fingerprint stands without it
        }
    }

    /// <summary>The mod folder as a path inside a document may name it: as given, and with its links resolved (Kiln.Blocks names a mod
    /// file by its resolved path, BlockFiles.InMod).</summary>
    internal static string[] Roots(string directory)
    {
        var full = Path.GetFullPath(directory);
        return new[] { NormalizeRoot(full), NormalizeRoot(Resolved(full)) }.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    // The fingerprint can fall back to the path as written. A load needs an answer for every link.
    internal static string Resolved(string path, bool required = false, int links = 64)
    {
        try
        {
            if (links == 0 && required) throw new IOException("too many links in the mod path");
            if (links == 0) return path;
            var current = Path.GetPathRoot(path)!;
            foreach (var part in path[current.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
            {
                current = Path.Combine(current, part);
                FileSystemInfo info = Directory.Exists(current) ? new DirectoryInfo(current) : new FileInfo(current);
                if (info.LinkTarget != null)
                {
                    var target = info.ResolveLinkTarget(true) ?? throw new IOException("cannot resolve a mod path link");
                    current = Resolved(target.FullName, required, links - 1);
                }
            }
            return current;
        }
        catch (Exception e) when (!required && e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return path;
        }
    }

    /// <summary>The documents counted, as (collector, key, document), not yet sorted.</summary>
    internal static List<(string Collector, string Key, JsonNode? Document)> Entries(string modId, string directory, JsonObject collectors) =>
        Rows(modId, directory, collectors).Select(r => (r.Collector, r.Key, r.Document)).ToList();

    // Entries' rows, after the file-over-staged precedence, each with whether kiln.content's prepare reads it as a resource patch (the
    // only document a "personal" marker covers): an entry of a blocks file's "resourcePatches", or a staged patches document that is
    // neither a base rule nor a villager combat block (gamedata_bootpatch.cpp routes a staged document by those key prefixes). A data
    // pack's gearRules are lowered to a patch without the marker, so they are not one.
    private static List<(string Collector, string Key, JsonNode? Document, bool ResourcePatch)> Rows(string modId, string directory, JsonObject collectors)
    {
        var list = new List<(string, string, JsonNode?, bool)>();
        var fileKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (key, doc, patch) in FileRows(directory))
        {
            list.Add(("patches", key, doc, patch));
            fileKeys.Add(key);
        }
        foreach (var (collector, docs) in collectors)
        {
            if (docs is not JsonArray array) continue;
            foreach (var d in array)
            {
                if (d is not JsonObject o || o["owner"] is not JsonValue owner || !owner.TryGetValue<string>(out var id) || id != modId) continue;
                var key = o["key"] is JsonValue k && k.TryGetValue<string>(out var ks) ? ks : "";
                if (collector == "patches" && fileKeys.Contains(key)) continue;  // kiln.content keeps the file's (also a personal one)
                var patch = collector == "patches" && !key.StartsWith(BaseRulesPrefix, StringComparison.Ordinal) &&
                            !key.StartsWith(VillagerCombatPrefix, StringComparison.Ordinal);
                list.Add((collector, key, o["document"], patch));
            }
        }
        return list;
    }

    /// <summary>The hash of <paramref name="entries"/>: sorted by collector and key (ordinal), except patches retain native application order (files by
    /// name, then keys within each file), each document in its canonical form against the mod folder's <paramref name="roots"/> (<see cref="NormalizeRoot"/>).</summary>
    internal static string Hash(IEnumerable<(string Collector, string Key, JsonNode? Document)> entries, IReadOnlyList<string> roots) =>
        Sha(CanonicalText(entries, roots));

    private static string Sha(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    /// <summary>What <see cref="Hash"/> hashes: the scheme line, then one line per document (collector, key, canonical JSON).</summary>
    internal static string CanonicalText(IEnumerable<(string Collector, string Key, JsonNode? Document)> entries, IReadOnlyList<string> roots) =>
        CanonicalText(entries, roots, Scheme);

    private static string CanonicalText(IEnumerable<(string Collector, string Key, JsonNode? Document)> entries, IReadOnlyList<string> roots, string scheme)
    {
        var sb = new StringBuilder(scheme).Append('\n');
        foreach (var (collector, key, doc) in entries.OrderBy(e => e.Collector, StringComparer.Ordinal)
                     .ThenBy(e => e.Collector == "patches" ? "" : e.Key, StringComparer.Ordinal))
        {
            Str(sb, collector);
            sb.Append(' ');
            Str(sb, key);
            sb.Append(' ');
            Canonical(sb, doc, roots);
            sb.Append('\n');
        }
        return sb.ToString();
    }

    /// <summary>The "resourcePatches" and "baseRules" sections of the mod's blocks/*.json (files by name, ordinal), as kiln.content reads them
    /// (a base rule keyed "baseRules@&lt;name&gt;", a villager combat block "villagerCombat@&lt;name&gt;"): a file that does not name a section, or is not JSON with comments and trailing commas, gives none. Then the "gearRules" of its data packs
    /// (content/*.json, any case of .json, comments but no trailing commas), one entry "gearRules@&lt;file&gt;" each: kiln.content lowers
    /// them to a BalancingTable patch at the boot (gamedata_bootpatch.cpp gear_rule_docs); the section as written is what is hashed.</summary>
    internal static List<(string Key, JsonNode? Document)> FilePatches(string directory) =>
        FileRows(directory).Select(r => (r.Key, r.Document)).ToList();

    // FilePatches, each row with whether it is an entry of a blocks file's "resourcePatches".
    private static List<(string Key, JsonNode? Document, bool ResourcePatch)> FileRows(string directory)
    {
        var list = new List<(string, JsonNode?, bool)>();
        var blocks = Path.Combine(directory, "blocks");
        var relaxed = new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true, MaxDepth = 64 };
        foreach (var (_, text) in Files(blocks, f => Path.GetExtension(f) == ".json"))
        {
            try
            {
                if (!text.Contains("resourcePatches", StringComparison.Ordinal) && !text.Contains("resourceCopies", StringComparison.Ordinal) &&
                    !text.Contains("baseRules", StringComparison.Ordinal) && !text.Contains("villagerCombat", StringComparison.Ordinal)) continue;
                using var parsed = JsonDocument.Parse(text, relaxed);
                if (LastValues(parsed.RootElement) is not JsonObject root) continue;
                // base rules (since 0.2.0-dev.31): keyed "baseRules@<name>", as kiln.content keys them and a staged rule
                if (root["baseRules"] is JsonObject rules)
                    foreach (var (key, doc) in rules.OrderBy(p => p.Key, StringComparer.Ordinal)) list.Add((BaseRulesPrefix + key, doc, false));
                // villager combat bodies (since 0.2.0-dev.31.33): keyed "villagerCombat@<name>"; a client without the same bodies is told apart
                if (root["villagerCombat"] is JsonObject bodies)
                    foreach (var (key, doc) in bodies.OrderBy(p => p.Key, StringComparer.Ordinal)) list.Add((VillagerCombatPrefix + key, doc, false));
                // resource copies (since 1.0): keyed "resourceCopies@<name>", personal marker supported as on resourcePatches
                if (root["resourceCopies"] is JsonObject copies)
                    foreach (var (key, doc) in copies.OrderBy(p => p.Key, StringComparer.Ordinal)) list.Add((ResourceCopiesPrefix + key, doc, true));
                if (root["resourcePatches"] is not JsonObject section) continue;
                foreach (var (key, doc) in section.OrderBy(p => p.Key, StringComparer.Ordinal)) list.Add((key, doc, true));
            }
            catch (Exception e) when (e is JsonException or ArgumentException or InvalidOperationException)
            {
                // kiln.content reports such a file (and refuses a required mod for it); it adds no patch
            }
        }
        var packs = new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = false, MaxDepth = 64 };
        foreach (var (name, text) in Files(Path.Combine(directory, "content"), f => Path.GetExtension(f).Equals(".json", StringComparison.OrdinalIgnoreCase)))
        {
            try
            {
                if (!text.Contains("gearRules", StringComparison.Ordinal)) continue;
                using var parsed = JsonDocument.Parse(text, packs);
                if (LastValues(parsed.RootElement) is JsonObject root && root["gearRules"] is { } rules) list.Add(("gearRules@" + name, rules.DeepClone(), false));
            }
            catch (Exception e) when (e is JsonException or ArgumentException or InvalidOperationException)
            {
                // kiln.content's packs report such a file at the world's load; the boot reads no gearRules from it
            }
        }
        return list;
    }

    // A folder's files that match, by name (ordinal), with their text; unreadable ones are left out.
    private static IEnumerable<(string Name, string Text)> Files(string folder, Func<string, bool> match)
    {
        if (!Directory.Exists(folder)) yield break;
        string[] files;
        try { files = Directory.GetFiles(folder).Where(match).OrderBy(Path.GetFileName, StringComparer.Ordinal).ToArray(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { yield break; }
        foreach (var f in files)
        {
            string text;
            try { text = File.ReadAllText(f); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { continue; }
            yield return (Path.GetFileName(f), text);
        }
    }

    // nlohmann::json keeps the last occurrence of duplicate object keys, including nested keys.
    private static JsonNode? LastValues(JsonElement e)
    {
        if (e.ValueKind == JsonValueKind.Object)
        {
            var o = new JsonObject();
            foreach (var p in e.EnumerateObject()) o[p.Name] = LastValues(p.Value);
            return o;
        }
        if (e.ValueKind == JsonValueKind.Array) return new JsonArray(e.EnumerateArray().Select(LastValues).ToArray());
        return JsonNode.Parse(e.GetRawText());
    }

    /// <summary>A mod folder as strings are compared with it: forward slashes, no <c>\\?\</c> prefix, no trailing slash.</summary>
    internal static string NormalizeRoot(string fullPath) => Slashes(fullPath).TrimEnd('/');

    private static string Slashes(string p)
    {
        var s = p.Replace('\\', '/');
        if (s.StartsWith("//?/UNC/", StringComparison.OrdinalIgnoreCase)) return "//" + s[8..];
        return s.StartsWith("//?/", StringComparison.Ordinal) ? s[4..] : s;
    }

    /// <summary>A string as it is hashed: text unchanged, except a path inside the mod folder <paramref name="root"/> as <c>$mod/&lt;path&gt;</c>
    /// (any separator, the folder's case ignored: Windows paths).</summary>
    internal static string Text(string s, string root) => Text(s, [root]);

    /// <inheritdoc cref="Text(string, string)"/>
    internal static string Text(string s, IReadOnlyList<string> roots)
    {
        if (s.IndexOf('/') < 0 && s.IndexOf('\\') < 0) return s;
        var p = Slashes(s);
        foreach (var root in roots)
            if (root.Length > 0 && p.Length > root.Length && p[root.Length] == '/' && p.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                return "$mod" + p[root.Length..];
        return s;
    }

    /// <summary>An exact decimal value, without rounding through a binary floating-point type or expanding a huge exponent.</summary>
    internal static string Number(string raw)
    {
        var negative = raw.StartsWith('-');
        var value = negative ? raw[1..] : raw;
        var at = value.IndexOfAny(['e', 'E']);
        var exponent = at < 0 ? BigInteger.Zero : BigInteger.Parse(value[(at + 1)..], CultureInfo.InvariantCulture);
        var mantissa = at < 0 ? value : value[..at];
        var dot = mantissa.IndexOf('.');
        if (dot >= 0) exponent -= mantissa.Length - dot - 1;
        var digits = mantissa.Replace(".", "", StringComparison.Ordinal).TrimStart('0');
        if (digits.Length == 0) return "0";
        var trimmed = digits.TrimEnd('0');
        exponent += digits.Length - trimmed.Length;
        digits = trimmed;
        var position = digits.Length + exponent;
        string result;
        if (exponent >= 0 && position <= 32) result = digits + new string('0', (int)exponent);
        else if (exponent < 0 && position > 0 && position < digits.Length) result = digits.Insert((int)position, ".");
        else if (position <= 0 && position >= -16) result = "0." + new string('0', (int)-position) + digits;
        else result = digits + "e" + exponent.ToString(CultureInfo.InvariantCulture);
        return negative ? "-" + result : result;
    }

    private static void Canonical(StringBuilder sb, JsonNode? node, IReadOnlyList<string> roots)
    {
        if (node is null)
        {
            sb.Append("null");
            return;
        }
        using var doc = JsonDocument.Parse(node.ToJsonString());
        Canonical(sb, doc.RootElement, roots);
    }

    private static void Canonical(StringBuilder sb, JsonElement e, IReadOnlyList<string> roots)
    {
        switch (e.ValueKind)
        {
            case JsonValueKind.Object:
            {
                sb.Append('{');
                var first = true;
                foreach (var p in e.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal))
                {
                    if (!first) sb.Append(',');
                    first = false;
                    Str(sb, p.Name);
                    sb.Append(':');
                    Canonical(sb, p.Value, roots);
                }
                sb.Append('}');
                return;
            }
            case JsonValueKind.Array:
            {
                sb.Append('[');
                var first = true;
                foreach (var x in e.EnumerateArray())
                {
                    if (!first) sb.Append(',');
                    first = false;
                    Canonical(sb, x, roots);
                }
                sb.Append(']');
                return;
            }
            case JsonValueKind.String: Str(sb, Text(e.GetString()!, roots)); return;
            case JsonValueKind.Number: sb.Append(Number(e.GetRawText())); return;
            case JsonValueKind.True: sb.Append("true"); return;
            case JsonValueKind.False: sb.Append("false"); return;
            default: sb.Append("null"); return;
        }
    }

    // A JSON string with a fixed escaping of its own (quote, backslash, control characters), so no encoder's version changes the bytes.
    private static void Str(StringBuilder sb, string s)
    {
        sb.Append('"');
        foreach (var c in s)
        {
            if (c == '"') sb.Append("\\\"");
            else if (c == '\\') sb.Append("\\\\");
            else if (c < 0x20) sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
            else sb.Append(c);
        }
        sb.Append('"');
    }
}
