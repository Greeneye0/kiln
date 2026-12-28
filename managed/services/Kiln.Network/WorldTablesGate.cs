// SPDX-License-Identifier: MIT
// Client and server have to agree on building-material ids: cells replicate as raw bytes with no table, so a different list would show the wrong walls. Each side's kiln.worldtables
// has a hash over its live materials' ids and GUIDs; HELLO carries the client's, and the server refuses a difference by name (docs/kiln/services/worldtables.md). Kept materials of absent
// mods aren't in it: they come after every live id, and no client draws them.
using System.Runtime.InteropServices;
using System.Text;

namespace Kiln;

internal static unsafe class WorldTablesGate
{
    public const string KeyHash = "kiln.worldtables", KeyIds = "kiln.worldtables.ids";
    /// <summary>Since 0.2.0-dev.29: each custom material pool's digest, "mod:key=digest" joined by commas. An older peer sends none
    /// and reads today's text.</summary>
    public const string KeyPools = "kiln.worldtables.pools";
    /// <summary>A side with no live material, or with no service at all (an older Kiln).</summary>
    public const string EmptyHash = "0000000000000000";
    /// <summary>The budget of each of the two lists in UTF-8 bytes: what every released Kiln's decoder accepts, so a list that joined
    /// before goes whole. A longer one (about a hundred materials) made it drop the whole frame; now whole entries go in and the
    /// list ends in the part "+" (<see cref="CutPart"/>), which an older Kiln skips. The hash still covers everything.</summary>
    public const int MaxValueBytes = Wire.MaxPropertyValueBytes;
    internal const string CutPart = "+";

    [StructLayout(LayoutKind.Sequential)]
    private struct Str
    {
        public byte* Ptr;
        public nuint Len;
        public readonly string Text() => Ptr == null || Len == 0 ? "" : Encoding.UTF8.GetString(Ptr, (int)Len);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Material
    {
        public uint Size, State;
        public fixed byte Guid[16];
        public uint CellId, Reused, ItemId, Reserved;
        public Str Mod, Block, ModDir, Definition;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Table
    {
        public uint Size, Version;
        public delegate* unmanaged[Cdecl]<int> State;
        public delegate* unmanaged[Cdecl]<Str> TableHash;
        public delegate* unmanaged[Cdecl]<uint> MaterialCount;
        public delegate* unmanaged[Cdecl]<uint, Material*, int> MaterialAt;
        public void* MaterialId, FirstNewId, AddWriter, DefineJson, PrunePending;
        public delegate* unmanaged[Cdecl]<byte*, nuint, nuint*, int> Status;
    }

    private static Table* Native => Services.Get<Table>("kiln.worldtables", 1);

    /// <summary>This side's live materials, by id: (id, GUID without dashes, "block (mod x)").</summary>
    private static List<(int Id, string Guid, string Label)> Live()
    {
        var list = new List<(int, string, string)>();
        var t = Native;
        if (t == null) return list;
        var n = t->MaterialCount();
        for (uint i = 0; i < n; i++)
        {
            Material m = default;
            m.Size = (uint)sizeof(Material);
            if (t->MaterialAt(i, &m) != 0 || m.State != 0) continue;
            list.Add(((int)m.CellId, new Guid(new ReadOnlySpan<byte>(m.Guid, 16)).ToString("N"), $"{m.Block.Text()} (mod {m.Mod.Text()})"));
        }
        return list;
    }

    /// <summary>A new material this side keeps for its next start (<paramref name="Pool"/> null), or a new or changed material pool
    /// ("mod:key"). <paramref name="Guid"/>: without dashes, as the handshake has it.</summary>
    internal readonly record struct Waiting(string Guid, string? Pool, string Label, string Mod);

    private static readonly Dictionary<string, Waiting> Waits = new(StringComparer.Ordinal);

    /// <summary>Kiln.Blocks says so when kiln.worldtables answers "pending". It stays until the process ends, as the game's tables do.</summary>
    internal static void MaterialWaits(string mod, string block, Guid guid)
    {
        lock (Waits) Waits[guid.ToString("N")] = new(guid.ToString("N"), null, $"{block} (mod {mod})", mod);
    }

    internal static void PoolWaits(string mod, string key)
    {
        lock (Waits) Waits[$"{mod}:{key}"] = new("", $"{mod}:{key}", $"the material pool {mod}:{key}", mod);
    }

    internal static void PoolGone(string mod, string key)
    {
        lock (Waits) Waits.Remove($"{mod}:{key}");
    }

    /// <summary>What waits, without the materials the tables have already (a changed one keeps its id and GUID, so it stops no join).</summary>
    internal static List<Waiting> WaitingNow()
    {
        List<Waiting> all;
        lock (Waits) all = [.. Waits.Values];
        if (all.Count == 0) return all;
        var live = Live().Select(m => m.Guid).ToHashSet(StringComparer.Ordinal);
        return [.. all.Where(w => w.Pool != null || !live.Contains(w.Guid)).OrderBy(w => w.Label, StringComparer.Ordinal)];
    }

    /// <summary>The mods' display names, by name ("A, B and 2 more").</summary>
    private static string ModNames(IEnumerable<string> ids)
    {
        var names = ids.Distinct(StringComparer.Ordinal).Select(id => Mods.Get(id)?.Name is { } n && !string.IsNullOrWhiteSpace(n) ? n : id)
            .Order(StringComparer.Ordinal).ToList();
        return string.Join(", ", names.Take(4)) + (names.Count > 4 ? $" and {names.Count - 4} more" : "");
    }

    private static int _seen, _said, _steady;

    /// <summary>A dedicated server's one line about what waits, about once a second: said when the number held for five looks (mods define
    /// one by one), and again only when it changes.</summary>
    internal static void Tick(bool refuses)
    {
        lock (Waits) if (Waits.Count == 0 && _said == 0) return;
        var waiting = WaitingNow();
        if (RestartLineDue(waiting.Count)) Backend.Current.Log(0, LogLevel.Warn, RestartLine(waiting, refuses));
    }

    internal static bool RestartLineDue(int count)
    {
        _steady = count == _seen ? _steady + 1 : 1;
        _seen = count;
        if (_steady < 5 || count == _said) return false;
        _said = count;
        return count > 0;
    }

    /// <summary>For whoever runs the server. <paramref name="refuses"/>: false with modSync off, when a difference stops nobody.</summary>
    internal static string RestartLine(IReadOnlyList<Waiting> waiting, bool refuses)
    {
        var materials = waiting.Count(w => w.Pool == null);
        var pools = waiting.Count - materials;
        var what = new List<string>();
        if (materials > 0) what.Add($"{materials} new material{(materials == 1 ? "" : "s")}");
        if (pools > 0) what.Add($"{pools} new or changed material pool{(pools == 1 ? "" : "s")}");
        return $"restart needed: {string.Join(" and ", what)} (from {ModNames(waiting.Select(w => w.Mod))}) {(waiting.Count == 1 ? "waits" : "wait")} for the server's next start" +
            (refuses ? "; until then nobody with these mods can join" : "");
    }

    private static string OwnHash()
    {
        var t = Native;
        return t == null ? EmptyHash : t->TableHash().Text();
    }

    /// <summary>What goes in a HELLO or WELCOME of one frame.</summary>
    public static Dictionary<string, string> Properties()
    {
        var forms = new HandshakeForms();
        Add(forms);
        return forms.Framed;
    }

    public static void Add(HandshakeForms forms)
    {
        forms[KeyHash] = OwnHash();
        var live = Live().Select(m => $"{m.Id}={m.Guid}").ToList();
        if (live.Count > 0) forms.Set(KeyIds, string.Join(',', live), Bounded(live));
        // Empty is a current peer with no pools. Absent is an older peer that cannot describe them.
        var pools = Pools().OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => $"{p.Key}={p.Value}").ToList();
        forms.Set(KeyPools, string.Join(',', pools), Bounded(pools));
    }

    /// <summary>The entries joined by commas, within <see cref="MaxValueBytes"/>.</summary>
    internal static string Bounded(IEnumerable<string> entries)
    {
        var all = entries.ToList();
        var whole = string.Join(',', all);
        if (Encoding.UTF8.GetByteCount(whole) <= MaxValueBytes) return whole;
        var room = MaxValueBytes - CutPart.Length;
        var kept = new StringBuilder();
        foreach (var entry in all)
        {
            var add = Encoding.UTF8.GetByteCount(entry) + 1;  // and the comma after it
            if (add > room) break;
            kept.Append(entry).Append(',');
            room -= add;
        }
        return kept.Append(CutPart).ToString();
    }

    /// <summary>This side's custom pools: "mod:key" to a digest of what a player's menu gets from it (its GUID, roof, members in
    /// order, and the shapes bound to it). Read from kiln.worldtables' status once a handshake asks; no pool, no entry.</summary>
    private static Dictionary<string, string> Pools()
    {
        var t = Native;
        var pools = new Dictionary<string, string>(StringComparer.Ordinal);
        if (t == null || t->Size < 88 || t->Status == null) return pools;  // status_json is at +80
        try
        {
            var status = System.Text.Json.Nodes.JsonNode.Parse(Status(t)) as System.Text.Json.Nodes.JsonObject;
            var bindings = (status?["shapeBindings"] as System.Text.Json.Nodes.JsonArray ?? [])
                .Select(b => ((string?)b?["pool"] ?? "", (string?)b?["item"] ?? "")).ToList();
            foreach (var row in status?["customPools"] as System.Text.Json.Nodes.JsonArray ?? [])
            {
                var guid = (string?)row?["guid"] ?? "";
                var items = (row?["items"] as System.Text.Json.Nodes.JsonArray ?? []).Select(i => (uint?)i ?? 0);
                var bound = bindings.Where(b => b.Item1 == guid).Select(b => b.Item2).Order(StringComparer.Ordinal);
                pools[(string?)row?["name"] ?? guid] = PoolDigest(guid, (bool?)row?["roof"] ?? false, items, bound);
            }
        }
        catch (System.Text.Json.JsonException) { }
        return pools;
    }

    private static string Status(Table* t)
    {
        nuint n = 0;
        for (var attempt = 0; attempt < 8; attempt++)
        {
            var buffer = new byte[(int)Math.Min(n + 1, 64u << 20)];
            nuint got = 0;
            int rc;
            fixed (byte* b = buffer) rc = t->Status(b, (nuint)buffer.Length, &got);
            if (rc == 0 && got < (nuint)buffer.Length) return Encoding.UTF8.GetString(buffer, 0, (int)got);
            if (got <= n) break;
            n = got;
        }
        return "{}";
    }

    /// <summary>FNV-1a 64 over what a pool gives a player's menu, as hex: the same on both sides for the same pool.</summary>
    internal static string PoolDigest(string guid, bool roof, IEnumerable<uint> items, IEnumerable<string> boundShapes)
    {
        var h = 0xcbf29ce484222325ul;
        void Add(string text) { foreach (var b in Encoding.UTF8.GetBytes(text + "\n")) h = (h ^ b) * 0x100000001b3ul; }
        Add(guid);
        Add(roof ? "roof" : "wall");
        foreach (var i in items) Add(i.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Add("shapes");
        foreach (var s in boundShapes) Add(s);
        return h.ToString("x16");
    }

    /// <summary>Null when a client with these handshake properties has this server's ids; else what a player reads.
    /// <paramref name="leftOut"/>: what the decoder left out of them (an older Kiln's list over its limit).</summary>
    public static string? Difference(IReadOnlyDictionary<string, string> client, IReadOnlyList<Wire.LeftOutProperty>? leftOut = null)
    {
        var mine = OwnHash();
        var theirs = client.GetValueOrDefault(KeyHash, EmptyHash);
        if (mine == theirs) return null;
        // no list: no materials (a hash over crafting props or pools alone comes without one), unless the decoder left it out
        var ids = client.GetValueOrDefault(KeyIds) ?? (leftOut?.Any(x => x.Key == KeyIds) == true ? null : "");
        // pools the decoder left out are a list cut to nothing: they name nothing, and nobody can say that they agree
        var pools = client.GetValueOrDefault(KeyPools) ?? (leftOut?.Any(x => x.Key == KeyPools) == true ? CutPart : null);
        return Describe(Live(), ids, Pools(), pools, WaitingNow());
    }

    /// <summary>The difference in words: which materials, by name where this side knows it. Plain text, no game state: the handshake tests read it.</summary>
    internal static string Describe(IReadOnlyList<(int Id, string Guid, string Label)> server, string clientIds) => Describe(server, clientIds, null, null);

    /// <summary>The same, and the custom pools by name when the client sent its pools (a peer older than dev.29 sends none: then
    /// the pools say nothing of their own and the text is as before). <paramref name="clientPools"/>: "mod:key=digest,...", "" for a
    /// client with no pool. A list the client cut (<see cref="CutPart"/>) or could not send (<paramref name="clientIds"/> null) never
    /// makes a material or pool "missing". <paramref name="waiting"/>: what this server keeps for its next start. When the client has some
    /// of it, the text says first that the server needs a restart, and then only what that restart doesn't settle.</summary>
    internal static string Describe(IReadOnlyList<(int Id, string Guid, string Label)> server, string? clientIds,
        IReadOnlyDictionary<string, string>? serverPools, string? clientPools, IReadOnlyList<Waiting>? waiting = null)
    {
        var theirs = new Dictionary<string, int>(StringComparer.Ordinal);
        var parts = (clientIds ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries);
        var cut = clientIds is null || parts.Contains(CutPart);
        foreach (var part in parts)
        {
            var eq = part.IndexOf('=');
            if (eq > 0 && int.TryParse(part[..eq], out var id)) theirs[part[(eq + 1)..]] = id;
        }
        var notes = new List<string>();
        // what waits here and the client has. Ids go in the order of the GUIDs, apart for terrain (below 128) and building materials: each
        // of these moves others of its kind, and with the same materials on both sides the next start gives the client's ids.
        var comes = new List<Waiting>();
        bool newTerrain = false, newBuilding = false;
        foreach (var w in waiting ?? [])
            if (w.Pool == null && theirs.Remove(w.Guid, out var id))
            {
                comes.Add(w);
                if (id < 128) newTerrain = true;
                else newBuilding = true;
            }
        var sameMaterials = theirs.Keys.All(g => server.Any(m => m.Guid == g)) && (cut || server.All(m => theirs.ContainsKey(m.Guid)) &&
            (waiting ?? []).All(w => w.Pool != null || comes.Contains(w)));
        bool Settles(int id) => sameMaterials && (id < 128 ? newTerrain : newBuilding);
        foreach (var m in server)
        {
            if (!theirs.TryGetValue(m.Guid, out var id))
            {
                if (!cut) notes.Add($"you don't have {m.Label}");
            }
            else if (id != m.Id && !Settles(m.Id)) notes.Add($"{m.Label} is id {m.Id} here and {id} on your game");
            theirs.Remove(m.Guid);
        }
        foreach (var (guid, id) in theirs.OrderBy(x => x.Value)) notes.Add($"your game has material {guid} (id {id}), and this server doesn't");
        if (serverPools != null && clientPools != null)
        {
            var yours = new Dictionary<string, string>(StringComparer.Ordinal);
            var sent = clientPools.Split(',', StringSplitOptions.RemoveEmptyEntries);
            var poolsCut = sent.Contains(CutPart);
            foreach (var part in sent)
                if (part.LastIndexOf('=') is var eq and > 0) yours[part[..eq]] = part[(eq + 1)..];
            foreach (var w in waiting ?? [])
                if (w.Pool != null && yours.TryGetValue(w.Pool, out var has) && serverPools.GetValueOrDefault(w.Pool) != has)
                {
                    comes.Add(w);
                    yours.Remove(w.Pool);
                }
            string ModOf(string name) => name.Contains(':') ? name[..name.IndexOf(':')] : name;
            foreach (var (name, digest) in serverPools.OrderBy(p => p.Key, StringComparer.Ordinal))
            {
                if (comes.Any(w => w.Pool == name)) continue;
                if (!yours.TryGetValue(name, out var other))
                {
                    if (!poolsCut) notes.Add($"you don't have the material pool {name} (mod {ModOf(name)} is missing, another version, or your Kiln refused the pool: your kiln.log says why)");
                }
                else if (other != digest)
                    notes.Add($"the material pool {name} differs between this server and your game (another version of mod {ModOf(name)}, or a game material one side lacks)");
                yours.Remove(name);
            }
            foreach (var name in yours.Keys.Order(StringComparer.Ordinal))
                notes.Add($"your game has the material pool {name}, and this server doesn't (another version of mod {ModOf(name)}, or a pool your game kept from an earlier version)");
        }
        var first = "";
        if (comes.Count > 0)
        {
            // still missing on the client once the server has restarted
            if (!cut) notes.AddRange((waiting ?? []).Where(w => w.Pool == null && !comes.Contains(w)).Select(w => $"you don't have {w.Label}"));
            // The server alone has to act only when everything could be compared: whole lists, and no pool (its content here isn't known before the restart).
            var compared = !cut && comes.All(w => w.Pool == null) && !(clientPools == null ? serverPools is { Count: > 0 } : clientPools.Split(',').Contains(CutPart));
            var things = comes.Any(w => w.Pool == null) ? "new building or terrain materials" : "new building material choices";
            first = $"This server has {things} from {ModNames(comes.Select(w => w.Mod))} that come in when it starts again. The server needs one more restart" +
                (compared && notes.Count == 0 ? "; restarting your game doesn't help." : ".");
            if (notes.Count == 0) return first;
            first += " Apart from that: ";
        }
        var unnamed = cut ? "the lists differ (too long to name each material in the handshake)" : "the lists differ";
        var what = notes.Count == 0 ? unnamed : string.Join("; ", notes.Take(6)) + (notes.Count > 6 ? $"; and {notes.Count - 6} more" : "");
        return $"{first}This server's building and terrain materials don't match your game's: {what}. Join with the same mods, and restart if you just changed them.";
    }
}
