// SPDX-License-Identifier: MIT
// The names of the items, loot and stations registries' entries and of the itemInfo view's (since 0.2.0-dev.32, lane
// displayname-reg; docs/kiln/modding/display-names.md): a Kiln id is the item's debug name in lower case (game:item_<id>
// without one, game:<name>~<first 8 hex digits of the GUID> for a later item of a name already held), a station's the id of
// the item that builds it (game:station_<id> without one), and the name is ItemNames' chain (the game's text, Kiln's
// shipped name, the mod's name, one made from the debug name). Kiln.Items' start registers them (ItemsStartup); Kiln.Api asks
// Register() itself when a name is read before that start. Any thread; never waits: the index is made once per item list.
using System.Text.Json;

namespace Kiln;

internal static class ItemRegistryNames
{
    /// <summary>Puts the resolvers into Kiln.Api's table (Kiln.Items' start; Kiln.Api's DisplayNames.Entry before it).</summary>
    internal static void Register()
    {
        DisplayNames.RegisterEntries("items", Item);
        DisplayNames.RegisterEntries("loot", Item);
        DisplayNames.RegisterEntries("itemInfo", Item);
        DisplayNames.RegisterEntries("stations", Station);
    }

    /// <summary>Tests: the world's item list (null: Items.All).</summary>
    internal static Func<IReadOnlyList<ItemInfo>>? ListOverride;

    private static readonly object Gate = new();
    private static (IReadOnlyList<ItemInfo> List, Dictionary<string, uint> Ids)? _world;
    private static Dictionary<string, uint>? _shipped;
    private sealed record Ledger(WatchedFiles.Text Stamp, Dictionary<Guid, string> Items);
    private static Task<Ledger?>? _ledger;

    /// <summary>An item's (or its loot entry's) name by its Kiln id, or null when no item has the id.</summary>
    internal static (string Name, DisplayNameSource Source)? Item(string id)
    {
        if (IdOf(id) is not { } item) return null;
        ItemInfo? info = null;
        try
        {
            info = Items.Get(new ItemId(item));
        }
        catch (Exception e) when (e is InvalidOperationException or ArgumentException or NotSupportedException or KilnUnavailableException)
        {
            // the shipped catalog's debug name below
        }
        var named = ItemNames.Of(item, info?.CatalogName, info?.Name ?? ShippedDebug(item));
        // 0.2.0-dev.32.37 (lane G): a mod's entry nothing names (an added item without a name of its own whose like item's text
        // is not readable here) is named from its Kiln id ("my-mod:frost_lance" is "Frost Lance"), never from the internal debug
        // name a registry add gives its definition (Kiln_Registry_items_<GUID>)
        return named.Source == DisplayNameSource.Derived && !id.StartsWith("game:", StringComparison.Ordinal) ? null : named;
    }

    /// <summary>A station's name: the name of the item that builds it, else (game:station_&lt;id&gt;) the game's text of its
    /// workshop's name or its workshop item's name; null when neither is known.</summary>
    internal static (string Name, DisplayNameSource Source)? Station(string id)
    {
        if (DisplayNames.HexId(id, "station_") is { } workshop)
        {
            if (GameNames.Workshop(workshop) is not { } w) return null;
            if (DisplayNames.GameText(w.NameTag) is { } text) return (text, DisplayNameSource.Game);
            return w.Item.IsNone ? null : ItemNames.Known(w.Item.Value, null);
        }
        return Item(id);
    }

    // regmap and front_end_id replace each byte outside the ASCII id grammar with '_'.
    private static string Stable(string name) => DisplayNames.StableName(System.Text.Ascii.IsValid(name)
        ? name : System.Text.Encoding.ASCII.GetString(System.Text.Encoding.UTF8.GetBytes(name)));

    private static string GameKey(string name, uint item) => name.Length == 0 ? $"game:item_{item:x8}" : "game:" + Stable(name);

    /// <summary>The game item's actual key, using the same first holder and GUID suffixes as the display-name index.</summary>
    internal static string? GameRef(string name, uint item, Guid guid)
    {
        // The native stage's id table also knows which names were pinned before a game update renamed an item.
        // A view's guid: selector is only available for advanced views, not for the items registry.
        if (guid != Guid.Empty && RunningGame.Identity is { } game)
        {
            var path = Path.Combine(KilnPaths.Root, "data", "content", "registry", $"ids-{game.Side}-{game.Sha}.json");
            var stamp = WatchedFiles.Get(path, read: false);
            if (stamp.Exists || stamp.Pending)
            {
                lock (Gate)
                {
                    if (_ledger is { IsCompleted: false }) return null;
                    if (_ledger is { IsCompletedSuccessfully: true, Result: { } have } && ReferenceEquals(have.Stamp, stamp))
                        return have.Items.GetValueOrDefault(guid);
                    _ledger = OffTickPoller.InlineForTests ? Task.FromResult(ReadLedger(path, game))
                        : Task.Run(() => ReadLedger(path, game));
                    return _ledger.IsCompletedSuccessfully ? _ledger.Result?.Items.GetValueOrDefault(guid) : null;
                }
            }
        }
        var key = GameKey(name, item);
        var ids = WorldIndex();
        if (!ids.TryGetValue(key, out var first) || first == item) return key;
        if (guid == Guid.Empty) return null;
        var suffix = $"{key}~{guid.ToString("N")[..8]}";
        return ids.GetValueOrDefault(suffix) == item ? suffix : null;
    }

    // stage.cpp writes this once per build (Model::id_table_json). Keep only the item ids, never the whole document.
    private static Ledger? ReadLedger(string path, (string Side, string Sha) game)
    {
        var seen = WatchedFiles.Get(path, read: false);
        try
        {
            using var file = File.OpenRead(path);
            using var doc = JsonDocument.Parse(file);
            var root = doc.RootElement;
            var ids = new Dictionary<Guid, string>();
            if (root.GetProperty("format").GetInt32() == 1 && root.GetProperty("side").GetString() == game.Side &&
                string.Equals(root.GetProperty("exeSha256").GetString(), game.Sha, StringComparison.OrdinalIgnoreCase))
                foreach (var e in root.GetProperty("registries").GetProperty("items").EnumerateObject())
                    if (Guid.TryParse(e.Name, out var guid) && e.Value.GetString() is { } id && id.StartsWith("game:", StringComparison.Ordinal))
                        ids[guid] = id;
            return new Ledger(seen, ids);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
        catch (Exception e) when (e is JsonException or InvalidOperationException or KeyNotFoundException or FormatException)
        {
            return new Ledger(seen, []);
        }
    }

    /// <summary>The id of an older front-end's item (registry_entries.cpp, front_end_id). The owner may itself contain dots.</summary>
    internal static string? ModRef(string mod, string name)
    {
        if (name.StartsWith(mod + ".", StringComparison.OrdinalIgnoreCase) || name.StartsWith(mod + ":", StringComparison.OrdinalIgnoreCase))
            name = name[(mod.Length + 1)..];
        var key = mod.ToLowerInvariant() + ":" + Stable(name);
        return name.Length > 0 && key.Length <= 200 ? key : null;
    }

    private static Dictionary<string, uint> WorldIndex()
    {
        IReadOnlyList<ItemInfo> list;
        try
        {
            list = ListOverride?.Invoke() ?? Items.All;
        }
        catch (Exception e) when (e is InvalidOperationException or ArgumentException or NotSupportedException or KilnUnavailableException)
        {
            list = [];
        }
        lock (Gate)
        {
            if (_world is not { } w || !ReferenceEquals(w.List, list)) _world = w = (list, Index(list));
            return w.Ids;
        }
    }

    /// <summary>The item id of a Kiln id of the items registry: the world's item list first, then the shipped catalog.</summary>
    internal static uint? IdOf(string id)
    {
        if (DisplayNames.HexId(id, "item_") is { } hex) return hex;
        if (WorldIndex().TryGetValue(id, out var item)) return item;
        // 0.2.0-dev.32.37 (lane G): a mod's item a registry add made (its definition carries its Kiln id)
        if (!id.StartsWith("game:", StringComparison.Ordinal) && DefinedNames.ItemOfRegistryId(id) is { } added) return added;
        if (Volatile.Read(ref _shipped) is not { } shipped)
            Volatile.Write(ref _shipped, shipped = Index(ItemCatalog.ShippedDebugNames().Select(static s => (s.Id, s.Debug, Guid.Empty))));
        return shipped.TryGetValue(id, out item) ? item : null;
    }

    private static string? ShippedDebug(uint item)
    {
        foreach (var (id, debug) in ItemCatalog.ShippedDebugNames())
            if (id == item) return debug;
        return null;
    }

    /// <summary>The items registry's ids of a list (pure; host-tested): the debug name in lower case, item_&lt;id&gt;
    /// without one; of items sharing a name the first keeps it, and each of them also has its GUID-suffixed id.</summary>
    internal static Dictionary<string, uint> Index(IReadOnlyList<ItemInfo> list) => Index(list.Select(static i => (i.Id.Value, i.Name, i.Guid)));

    private static Dictionary<string, uint> Index(IEnumerable<(uint Id, string Name, Guid Guid)> items)
    {
        var ids = new Dictionary<string, uint>(StringComparer.Ordinal);
        var shared = new HashSet<string>(StringComparer.Ordinal);
        var all = items.ToList();
        foreach (var (item, name, _) in all)
        {
            if (item == 0) continue;
            var key = GameKey(name, item);
            if (!ids.TryAdd(key, item)) shared.Add(key);
        }
        foreach (var (item, name, guid) in all)
            if (item != 0 && name.Length > 0 && guid != Guid.Empty && shared.Contains(GameKey(name, item)))
                ids.TryAdd($"{GameKey(name, item)}~{guid.ToString("N")[..8]}", item);
        return ids;
    }

    /// <summary>Tests: forget the indexes.</summary>
    internal static void ResetForTests()
    {
        lock (Gate) { _world = null; _ledger = null; }
        Volatile.Write(ref _shipped, null);
        ListOverride = null;
    }
}
