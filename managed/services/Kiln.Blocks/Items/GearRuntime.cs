// SPDX-License-Identifier: MIT
// What a weapon block's numbers need once content is ready (GearStats.cs):
//  - its tooltip rows merged into the rows its starter gave it: a row the item has (same row id) takes the block's value in place, a row it lacks
//    goes after the others. The merge reads the item's rows as they are and writes the whole list as the mod's rule, so a second pass reads its
//    own list and makes the same one again.
//  - attackSpeed: the item's factor of Kiln.ActionSpeed (ActionSpeed.SetItem), as the mod's own value, where a server world runs (a dedicated
//    server, a host); a game that only joined gets the server's rates through ActionSpeed's relay.
//  - extraArrows: the bow's extra arrows, by item id: one Combat.OnRelease handler (server worlds: a dedicated server, a host) adds them to the
//    shot's own arrow, free and fanned out, while any bow block has some. The handler reads an immutable snapshot (no lock, no allocation on
//    the game's worker threads).
//  - a mod attribute bonus (EquipBonus.Of, since lane modattr-equip): the item's data in kiln.combat's item table under the mod's owner, from the
//    commit (the item id is the block's own); kiln.combat applies it to whoever has the item active, and the mod's unload takes it back.
using System.Text.Json.Nodes;

namespace Kiln;

internal static class GearRuntime
{
    private sealed record Speed(ModBlocks Mod, ModContext? Context, string Item, double Rate)
    {
        public uint Applied;
    }

    private static readonly object Gate = new();
    private static readonly List<Speed> Speeds = new();
    private static readonly Dictionary<string, (ModBlocks Mod, int Count)> ExtraByName = new(StringComparer.Ordinal);
    private static readonly Dictionary<uint, (ModBlocks Mod, int Count)> ExtraById = new();
    private static volatile Dictionary<uint, int> _extraSnapshot = new();   // what the release handler reads (replaced whole)
    private static IDisposable? _release;
    /// <summary>The extra arrows' yaw step in degrees (ReleaseEvent.Spread): each extra a little to either side of the shot.</summary>
    internal const float ExtraArrowSpread = 4f;
    /// <summary>Subscribes the release handler (tests replace it; null: none).</summary>
    internal static Func<ReleaseHandler, IDisposable?> SubscribeRelease = handler => Combat.OnRelease(handler);

    /// <summary>A server world may run in this process: a dedicated server, or a game that hosts (tests set it).</summary>
    internal static Func<bool> ServerHere = () => !BlocksBridge.IsClient || Client.IsHosting;
    /// <summary>Sets or clears (null) the item's factor as the mod's (tests set it).</summary>
    internal static Action<ModContext?, uint, double?> SetItemSpeed = (context, item, rate) =>
    {
        var was = ModAttribution.Capture();
        if (context is not null) was.SwitchTo(context);
        try
        {
            if (rate is { } r) ActionSpeed.SetItem(new ItemId(item), r);
            else ActionSpeed.ClearItem(new ItemId(item));
        }
        finally { was.Restore(); }
    };

    public static void AddRowMerge(ModBlocks mod, string item, JsonArray rows)
    {
        lock (Gate) mod.RowMerges.Add((item, rows));
    }

    public static void AddItemSpeed(ModBlocks mod, string item, double rate)
    {
        lock (Gate) Speeds.Add(new Speed(mod, ModContext.CurrentMod, item, rate));
    }

    public static void AddExtraArrows(ModBlocks mod, string item, int count)
    {
        lock (Gate) ExtraByName[item] = (mod, count);
    }

    /// <summary>Sets (tests replace it) one mod attribute bonus of an item in kiln.combat's item table under the owner (0 removes).</summary>
    internal static Action<ulong, uint, uint, double> SetModBonus = ModAttributeItems.Set;
    /// <summary>Takes every bonus of the owner out of the table (tests replace it).</summary>
    internal static Action<ulong> ClearModBonuses = ModAttributeItems.Clear;

    /// <summary>A gear block's mod attribute bonuses (GearStats ModBonuses), after its commit: the item's data under the mod's owner.</summary>
    public static void AddModBonuses(ModBlocks mod, uint item, IReadOnlyList<(uint Attribute, double Value)> bonuses)
    {
        lock (Gate) mod.ModBonusItems.Add(item);
        foreach (var (attribute, value) in bonuses) SetModBonus(mod.Owner, item, attribute, value);
    }

    /// <summary>The extra arrows a bow block gives its shots, by the bow's item id (0: none). Any thread.</summary>
    internal static int ExtraArrowsOf(uint item)
    {
        return _extraSnapshot.TryGetValue(item, out var n) ? n : 0;
    }

    /// <summary>The mod reloads or is gone: its values go.</summary>
    public static void Forget(ModBlocks mod)
    {
        List<Speed> gone;
        bool bonuses;
        lock (Gate)
        {
            bonuses = mod.ModBonusItems.Count > 0;
            mod.ModBonusItems.Clear();
            gone = Speeds.Where(s => ReferenceEquals(s.Mod, mod)).ToList();
            Speeds.RemoveAll(s => ReferenceEquals(s.Mod, mod));
            foreach (var name in ExtraByName.Where(e => ReferenceEquals(e.Value.Mod, mod)).Select(e => e.Key).ToList()) ExtraByName.Remove(name);
            // only this mod's bows: another mod's keep their extra arrows until its own next pass
            foreach (var id in ExtraById.Where(e => ReferenceEquals(e.Value.Mod, mod)).Select(e => e.Key).ToList()) ExtraById.Remove(id);
            Publish();
        }
        Release(_ => { });   // the release handler goes with the last bow that had extra arrows
        if (bonuses) ClearModBonuses(mod.Owner);   // only this mod's: another mod's bonuses on the same items stay
        foreach (var s in gone)
            if (s.Applied != 0)
            {
                try { SetItemSpeed(s.Context, s.Applied, null); }
                catch (Exception e) when (e is InvalidOperationException or ArgumentException) { }
            }
    }

    /// <summary>The content-ready pass of a mod's blocks (BlockRuntime.ApplyRules): the merged rows go into its rules document, the item factors
    /// are set, the extra arrows find their items.</summary>
    public static void Ready(ModBlocks mod, JsonObject doc, Action<string> problem)
    {
        List<(string Item, JsonArray Rows)> merges;
        List<Speed> speeds;
        lock (Gate)
        {
            merges = [.. mod.RowMerges];
            speeds = Speeds.Where(s => ReferenceEquals(s.Mod, mod)).ToList();
            foreach (var (name, (owner, count)) in ExtraByName)
                if (ReferenceEquals(owner, mod) && BlockRuntime.Host.ItemId(name) is { } id) ExtraById[id] = (owner, count);
            Publish();
        }
        Release(problem);
        foreach (var (item, rows) in merges)
        {
            if (BlockRuntime.Host.ItemRows(item) is not { } have) continue;   // not there yet: the next pass
            var sec = (doc["itemdata"] ??= new JsonObject()).AsObject();
            ((sec[item] ??= new JsonObject()).AsObject())["uiValues"] = Merge(have, rows);
        }
        if (speeds.Count == 0 || !ServerHere()) return;
        foreach (var s in speeds)
        {
            if (BlockRuntime.Host.ItemId(s.Item) is not { } id || s.Applied == id) continue;
            try
            {
                SetItemSpeed(s.Context, id, s.Rate);
                s.Applied = id;
            }
            catch (Exception e) when (e is InvalidOperationException or ArgumentException)
            {
                problem($"{s.Item}: attackSpeed: {e.Message}");
            }
        }
    }

    // the handler's snapshot (under Gate)
    private static void Publish() => _extraSnapshot = ExtraById.Where(e => e.Value.Count > 0).ToDictionary(e => e.Key, e => e.Value.Count);

    /// <summary>The release handler on while some bow has extra arrows and a server world may run here; off when none is left.</summary>
    private static void Release(Action<string> problem)
    {
        IDisposable? off = null;
        bool subscribe;
        var want = _extraSnapshot.Count > 0 && ServerHere();
        lock (Gate)
        {
            if (!want && _release != null) (off, _release) = (_release, null);
            subscribe = want && _release == null;
        }
        off?.Dispose();
        if (!subscribe) return;
        try
        {
            var sub = SubscribeRelease(OnRelease);
            lock (Gate) _release = sub;
        }
        catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException)
        {
            problem($"extraArrows: the bows shoot as the game's do: {e.Message}");
        }
    }

    /// <summary>A bow block's shot: its own arrow (not a Multi Shot skill's, not a template's) gets the bow's extra arrows, free.</summary>
    internal static void OnRelease(ref ReleaseEvent e)
    {
        if (!e.IsOwnProjectile || e.IsSkillGated || !e.IsProjectile) return;
        if (!_extraSnapshot.TryGetValue(e.Weapon.Value, out var extra) || extra <= 0) return;
        e.Count += extra;
        e.Spread = ExtraArrowSpread;
    }

    /// <summary>The item's rows with the block's: a row of the same id takes the block's value (and format and sign), the others stay in their
    /// order with every field they had, and the block's new rows go after them. The rows as a kiln.gamedata "uiValues" rule takes them: each
    /// field by its path.</summary>
    internal static JsonArray Merge(JsonArray have, JsonArray mine)
    {
        var byId = new Dictionary<long, JsonObject>();
        foreach (var r in mine.OfType<JsonObject>())
            if (LocaId(r["locaId"]) is { } id) byId[id] = r;
        var done = new HashSet<long>();
        var list = new JsonArray();
        foreach (var r in have.OfType<JsonObject>())
        {
            var row = Flatten(r);
            if (LocaId(r["locaId"]) is { } id && byId.TryGetValue(id, out var m) && done.Add(id))
            {
                row["value"] = m["value"]?.DeepClone();
                if (m["valueFormat"] is { } f) row["valueFormat"] = f.DeepClone();
                if (m["isSigned"] is { } sg) row["isSigned"] = sg.DeepClone();
            }
            list.Add(row);
        }
        foreach (var r in mine.OfType<JsonObject>())
            if (LocaId(r["locaId"]) is { } id && done.Add(id)) list.Add(r.DeepClone());
        return list;
    }

    /// <summary>A row id written as a number or as <c>"0x…"</c>; a reflected one-member struct (<c>{"value": n}</c>) too.</summary>
    internal static long? LocaId(JsonNode? n) => n switch
    {
        JsonValue v when v.TryGetValue<long>(out var l) => (uint)l,
        JsonValue v when v.TryGetValue<string>(out var s) && s.StartsWith("0x", StringComparison.OrdinalIgnoreCase) && uint.TryParse(s[2..], System.Globalization.NumberStyles.HexNumber, null, out var h) => h,
        JsonObject o when o.Count == 1 && o["value"] is { } inner => LocaId(inner),
        _ => null,
    };

    private static bool IsZero(JsonNode n) => n is JsonValue v && (
        (v.TryGetValue<double>(out var d) && d == 0) || (v.TryGetValue<bool>(out var b) && !b) ||
        (v.TryGetValue<string>(out var s) && Guid.TryParse(s, out var g) && g == Guid.Empty));

    /// <summary>A row as kiln.gamedata reads it back (objects for structs) made into the paths a rule's row takes: <c>scaleData.scaleFactor</c>.</summary>
    internal static JsonObject Flatten(JsonObject row)
    {
        var flat = new JsonObject();
        void Walk(JsonNode? n, string path)
        {
            switch (n)
            {
                case JsonObject o when path == "locaId" && LocaId(o) is { } id:
                    flat[path] = id;
                    break;
                case JsonObject o:
                    foreach (var (k, v) in o) Walk(v, path.Length == 0 ? k : $"{path}.{k}");
                    break;
                case JsonArray a:
                    for (var i = 0; i < a.Count; i++) Walk(a[i], $"{path}[{i}]");
                    break;
                case null:
                    break;
                default:
                    // a field the row leaves at zero is zero in the list kiln.gamedata writes: only what is set goes in
                    if (path != "locaId" && IsZero(n)) break;
                    flat[path] = n.DeepClone();
                    break;
            }
        }
        Walk(row, "");
        return flat;
    }
}
