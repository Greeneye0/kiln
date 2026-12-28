// SPDX-License-Identifier: MIT
// "Is it that one?" for an item (since 1.0): by its id, its internal name, a mod's own name for it or the name players see, the same
// on a dedicated server, a host and a client that joined another's world, where Items.All is empty. The names come from
//  - the world's item list (Items.All) where there is one;
//  - on a game client GameItemCatalog, which has them in the player's language and in English;
//  - the list Kiln ships, until one of the two is read: internal and English names answer from the first moment on;
//  - kiln.content's new items (DefinedNames.ItemsCalled), on every side.
// A name is resolved once to its ids and again only when one of the lists changed (Generation); in between an ask compares ids.
using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.CompilerServices;

#pragma warning disable KILNX033 // GameItemCatalog

namespace Kiln;

/// <summary>Tells whether an item is a certain one, by name or id. Since 1.0.</summary>
public static class ItemMatches
{
    /// <summary>Whether this item is the one called <paramref name="nameOrId"/>, on a server, a host and a joined client
    /// alike.</summary>
    /// <remarks>Any thread; never waits. The name is looked up once and again when the item list changes; after that only ids are
    /// compared, so asking at every step is fine. A name no item has is one warning in the log, once the items are read. No item
    /// (<see cref="ItemId.None"/>) and an empty name are false.</remarks>
    /// <param name="item">The item.</param>
    /// <param name="nameOrId">What <see cref="Items.IdsOf"/> takes: an id (<c>"0x2b0cf1d5"</c>, <c>"722268629"</c>), the internal
    /// name, a mod's own item as that mod names it, or the name players see. Capitals don't matter.</param>
    /// <returns>True when it is one of the items called so.</returns>
    /// <example><code>
    /// bool logs = item.Is("Material_T1_Wood_Logs");
    /// </code></example>
    [AnyThread]
    public static bool Is(this ItemId item, string nameOrId) => ItemMatcher.Is(item, nameOrId);

    /// <summary>Whether the item in a player's hand or slot is the one called <paramref name="nameOrId"/>, as
    /// <see cref="Is(ItemId, string)"/>. In an equipment slot that is the piece the player has on, also when a cosmetic piece
    /// covers it.</summary>
    /// <remarks>Any thread; never waits. <c>==</c> with a text compares the internal name only.</remarks>
    /// <param name="item">The item, from <c>player.Equipment</c> or an event.</param>
    /// <param name="nameOrId">What <see cref="Items.IdsOf"/> takes.</param>
    /// <returns>True when it is one of the items called so; false for no item.</returns>
    /// <example><code>
    /// bool cap = player.Equipment?[PlayerEquipSlot.ArmourHead].Is("my-mod:frost_crown") == true;
    /// </code></example>
    [AnyThread]
    public static bool Is(this PlayerItem item, string nameOrId) => ItemMatcher.Is(new ItemId(item.Id), nameOrId);
}

public static unsafe partial class Items
{
    /// <summary>Every item called <paramref name="nameOrId"/>, on a server, a host and a joined client alike (where
    /// <see cref="Lookup"/> finds nothing). Most names are one item's; several items can share the name players see, and then all of
    /// them are here. Since 1.0.</summary>
    /// <remarks>Any thread; never waits, and quick to ask again: the answer is kept until the item list changes. Internal and
    /// English names are known from the start; a name in the player's own language once the game's texts are read, a few seconds
    /// after the game starts.</remarks>
    /// <param name="nameOrId">One of these, capitals ignored; the first that fits decides:
    /// an id (<c>"0x2b0cf1d5"</c>, <c>"722268629"</c>);
    /// a Kiln id (<c>"game:material_t1_wood_logs"</c>, <c>"my-mod:frost_crown"</c>);
    /// the internal name (<c>"Material_T1_Wood_Logs"</c>), or the name a mod gave its own item, with or without the mod's id in
    /// front;
    /// the name players see (<c>"Wood Logs"</c>): the English one everywhere, on a game client also the one in the player's
    /// language.</param>
    /// <returns>The items' ids; empty when no item is called so, or its mod hasn't defined it yet. An id is given back without a
    /// check.</returns>
    /// <example><code>
    /// foreach (ItemId item in Items.IdsOf("Wood Logs"))
    ///     Log.Info($"{Items.NameOf(item)} is {item}");
    /// </code></example>
    /// <seealso cref="ItemMatches.Is(ItemId, string)"/>
    [AnyThread]
    public static IReadOnlyList<ItemId> IdsOf(string nameOrId) => ItemMatcher.Resolve(nameOrId)?.List ?? Array.Empty<ItemId>();

    /// <summary>The item's internal name (<c>"Material_T1_Wood_Logs"</c>), on a joined client too: from the world's items, else the
    /// list Kiln ships, else the definition of the mod that added it. Since 1.0.</summary>
    /// <remarks>Any thread; never waits. For the name to show a player use <see cref="DisplayName(ItemId)"/>.</remarks>
    /// <param name="item">The item's id.</param>
    /// <returns>The name; "" for no item and for one Kiln knows no internal name of.</returns>
    [AnyThread]
    public static string NameOf(ItemId item)
    {
        if (item.IsNone) return "";
        try
        {
            if (Get(item) is { Name.Length: > 0 } info) return info.Name;
        }
        catch (Exception e) when (e is InvalidOperationException or ArgumentException or NotSupportedException or KilnUnavailableException)
        {
            // the lists below
        }
        return ItemNames.DebugNameOf(item.Value) is { Length: > 0 } shipped ? shipped : DefinedNames.InternalNameOf(item.Value) ?? "";
    }
}

/// <summary>From a name to the ids it stands for, kept until an item list changes. Any thread.</summary>
internal static class ItemMatcher
{
    /// <summary>What an answer was made from: another world list, catalog or set of new items makes it old.</summary>
    internal readonly record struct Generation(long World, long Catalog, ulong Content);

    /// <summary>The ids of one name. Unknown: the items are read and none is called so.</summary>
    internal sealed class Entry
    {
        public required string Text { get; init; }
        public required ItemId[] Ids { get; init; }
        public required IReadOnlyList<ItemId> List { get; init; }
        public required bool Unknown { get; init; }
        public required Generation At { get; init; }
        internal int Warned;
    }

    private sealed record Names(Generation At, Dictionary<string, List<uint>> Own, Dictionary<string, List<uint>> Shown);

    private const int Kept = 4096;  // names; a mod that asks with texts it makes up must not fill the memory
    private static readonly ConcurrentDictionary<string, Entry> Entries = new(StringComparer.Ordinal);
    private static readonly Entry?[] Recent = new Entry?[64];  // by the text's object: a constant asked again isn't even read
    private static Names? _names;

    // the world's item lists, numbered: an answer that kept the list itself would keep a closed world's items in memory
    private sealed record Numbered(IReadOnlyList<ItemInfo> List, long No);

    private static readonly object WorldGate = new();
    private static Numbered _world = new(Array.Empty<ItemInfo>(), 0);

    /// <summary>Tests: whether this process is a game client (null: <see cref="Mods.Side"/>).</summary>
    internal static bool? ClientOverride;

    /// <summary>Tests: how often a name was resolved.</summary>
    internal static int Resolved;

    internal static bool Is(ItemId item, string? text)
    {
        if (item.IsNone || Resolve(text) is not { } entry) return false;
        if (Array.IndexOf(entry.Ids, item) >= 0) return true;
        if (entry.Unknown && Interlocked.Exchange(ref entry.Warned, 1) == 0) Warn(entry.Text);
        return false;
    }

    // apart from Is: its closure would cost every ask an allocation
    private static void Warn(string text) =>
        SoftLimits.WarnOnce("ItemMatcher:" + text, () => $"Kiln.Items: no item is called \"{text}\", so nothing is found by it. " +
            "Items.NameOf(id) and Items.DisplayName(id) say what an item is called (docs/kiln/modding/worn-effects.md)");

    /// <summary>The ids <paramref name="text"/> stands for now; null for an empty text.</summary>
    internal static Entry? Resolve(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var (now, world) = Now();
        ref var recent = ref Recent[(uint)RuntimeHelpers.GetHashCode(text) % (uint)Recent.Length];
        if (Volatile.Read(ref recent) is { } r && ReferenceEquals(r.Text, text) && r.At == now) return r;
        if (!Entries.TryGetValue(text, out var entry) || entry.At != now)
        {
            if (Entries.Count >= Kept) Entries.Clear();
            Entries[text] = entry = Make(text, now, world);
        }
        Volatile.Write(ref recent, entry);
        return entry;
    }

    private static (Generation, IReadOnlyList<ItemInfo>) Now()
    {
        IReadOnlyList<ItemInfo> world;
        try
        {
            world = Items.All;
        }
        catch (Exception e) when (e is InvalidOperationException or ArgumentException or NotSupportedException or KilnUnavailableException)
        {
            world = Array.Empty<ItemInfo>();
        }
        // a dedicated server has no list but the world's: asking the catalog there would read the game's data for nothing
        var catalog = (ClientOverride ?? Mods.Side == ModSide.Client) ? GameItemCatalog.Revision : 0;
        return (new Generation(NumberOf(world), catalog, DefinedNames.Changes()), world);
    }

    private static long NumberOf(IReadOnlyList<ItemInfo> world)
    {
        var last = Volatile.Read(ref _world);
        if (ReferenceEquals(last.List, world)) return last.No;
        lock (WorldGate)
        {
            if (!ReferenceEquals(_world.List, world)) Volatile.Write(ref _world, new Numbered(world, _world.No + 1));
            return _world.No;
        }
    }

    private static Entry Make(string text, Generation at, IReadOnlyList<ItemInfo> world)
    {
        Interlocked.Increment(ref Resolved);
        var read = world.Count > 0 || at.Catalog > 0;
        var name = text.Trim();
        uint[] ids;
        bool unknown;
        if (IdIn(name) is { } id)
        {
            ids = id == 0 ? [] : [id];
            unknown = read && !(id != 0 && Known(id, at));
        }
        else
        {
            ids = Find(name, at, world);
            unknown = read && ids.Length == 0;
        }
        var items = Array.ConvertAll(ids, static i => new ItemId(i));
        return new Entry { Text = text, Ids = items, List = Array.AsReadOnly(items), Unknown = unknown, At = at };
    }

    /// <summary>An id as Items.Lookup reads one: 0x and hex digits, or decimal digits only.</summary>
    internal static uint? IdIn(string name) =>
        name.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            ? uint.TryParse(name.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var hex) ? hex : null
            : uint.TryParse(name, NumberStyles.None, CultureInfo.InvariantCulture, out var dec) ? dec : null;

    private static bool Known(uint id, Generation at)
    {
        var item = new ItemId(id);
        return Items.Get(item) is not null || (at.Catalog > 0 && GameItemCatalog.Get(item) is not null) || ItemCatalog.Ships(id) ||
               DefinedNames.GuidOf(id) is not null;
    }

    private static uint[] Find(string name, Generation at, IReadOnlyList<ItemInfo> world)
    {
        if (name.Contains(':') && ItemRegistryNames.IdOf(name.ToLowerInvariant()) is { } byKilnId) return [byKilnId];
        var names = Volatile.Read(ref _names);
        if (names is null || names.At.World != at.World || names.At.Catalog != at.Catalog)  // new items aren't in it
            Volatile.Write(ref _names, names = Read(at, world));
        var own = Both(names.Own.GetValueOrDefault(name), DefinedNames.ItemsCalled(name, shown: false));
        return own.Length > 0 ? own : Both(names.Shown.GetValueOrDefault(name), DefinedNames.ItemsCalled(name, shown: true));
    }

    private static uint[] Both(List<uint>? listed, uint[] added) =>
        listed is null ? added : [.. listed.Concat(added).Distinct().Order()];

    private static Names Read(Generation at, IReadOnlyList<ItemInfo> world)
    {
        var names = new Names(at, new(StringComparer.OrdinalIgnoreCase), new(StringComparer.OrdinalIgnoreCase));
        foreach (var i in world)
        {
            Add(names.Own, i.Name, i.Id.Value);
            Add(names.Shown, i.CatalogName ?? Made(i.Id.Value, i.Name), i.Id.Value);
        }
        if (at.Catalog > 0)
            foreach (var i in GameItemCatalog.All)
            {
                Add(names.Own, i.DebugName, i.Id.Value);
                Add(names.Shown, i.DisplayName, i.Id.Value);
                Add(names.Shown, i.EnglishName, i.Id.Value);
            }
        else if (world.Count == 0)
            foreach (var (id, debug, english) in ItemCatalog.ShippedRows())
            {
                Add(names.Own, debug, id);
                Add(names.Shown, english.Length > 0 ? english : Made(id, debug), id);
            }
        return names;
    }

    // a game item without a text of its own is shown by a name made from the internal one
    private static string? Made(uint id, string name) => ItemCatalog.Ships(id) ? DisplayNames.Derived(name, null) : null;

    private static void Add(Dictionary<string, List<uint>> names, string? name, uint id)
    {
        if (string.IsNullOrEmpty(name)) return;
        if (!names.TryGetValue(name, out var ids)) names[name] = [id];
        else if (!ids.Contains(id)) ids.Add(id);
    }

    internal static void ResetForTests()
    {
        Entries.Clear();
        Array.Clear(Recent);
        Volatile.Write(ref _names, null);
        ClientOverride = null;
        Resolved = 0;
    }
}
