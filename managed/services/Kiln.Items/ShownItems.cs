// SPDX-License-Identifier: MIT
// The item the game shows for an item (since 0.2.0-dev.32.1, Flamebound Ledger, reported by Oryx593): Items.ShownAs,
// ItemInfo.ShownAs, InventorySlot.ShownItem, and the names of what sits in a slot or a hand (ItemNames.OfShown and
// KnownAsShown: InventorySlot.DisplayName, PlayerItem.DisplayName); an item's own names (ItemInfo.DisplayName,
// Items.DisplayName, the registries' entries) stay the item's, so shapes stay apart in catalogs and search. A building
// tool's slot stores the shape or brush last picked with it (docs/re/building.md "The pick"): the Construction Hammer's slot
// holds e.g. Blueprint_Terrain_05m, the Decay Tool's Building_Decay_Shape_Big. The game's item view helper (client 26430625
// 0xd3e130, docs/re/building.md "In an inventory") names and draws such an item as its tool, by the item's ItemFlag bits:
// the first of these it finds, in this order, picks the item shown, whatever item holds the flag (the tool itself, its
// improved form, a mod's clone); an item with none of them is shown as itself. tools/sigport/tests/test_items_shownas.py
// checks the table against the client exe.
//
// A kiln.content copy of a building tool (since 0.2.0-dev.32.9, belka_strelka's copy of the Construction Hammer): the copy keeps
// the tool's flag, and the game named it after its base until kiln.content's client hooks (content.shown_self*,
// native/services/content/shown_self.h) showed a new item the game would show as its root base (the game item at the end of its
// BaseOn chain) as itself. Of() and ItemInfo.ShownAs follow that rule: a copy of the hammer is shown as itself, a copy of a
// shape as the hammer, a copy of the improved hammer as the hammer (as the game shows the improved one).
//
// Where the flags come from: the world's item registry (Items.Get: the game's items, new items, runtime clones) on the host;
// without one (a client that joined another's world, the main menu) the item's own ItemInfo resource, `flags` at its
// reflected offset, which every game client has: the client's item view reads the same flags from the same data, so a
// remote client derives the same answer without the host sending anything. A build whose reflection lacks the field
// reads no flags there (no offset is compiled in: it moved in game update 27054986). Any thread; never waits.
namespace Kiln;

internal static class ShownItems
{
    /// <summary>The item view's table (client 26430625 0xd3e130): an ItemFlag bit and the item shown for an item that has
    /// it; the first match wins.</summary>
    internal static readonly (uint Flag, uint Shown)[] Table =
    [
        (1u << 3, 0x2950da8d),  // IsBlueprint: Tool_Quickbuilder_Hammer (Construction Hammer)
        (1u << 4, 0xbe8b0750),  // IsBuildingOvergrowthTool: Tool_Building_Overgrowth (Overgrowth Tool)
        (1u << 5, 0xc3dd790f),  // IsBuildingDecayTool: Tool_Building_Decay (Decay Tool)
        (1u << 6, 0x8501d2a1),  // IsBuildingScrewdriverTool: Tool_Building_Screwdriver (Sparkworks Tool)
        (1u << 8, 0x46783e00),  // IsNpc: NpcSummoner_Intro (Summoning Staff)
    ];

    private const uint ItemInfoType = 0xb5ce8765;

    /// <summary>Tests: an item's flags (null: the item's flags are not known).</summary>
    internal static Func<uint, uint?>? FlagsOverride;

    private static readonly object Gate = new();
    private static readonly Dictionary<uint, uint> ResourceFlags = new();  // flags read from ItemInfo resources (never change)
    private static int _flagsOffset = -2;                                  // -2: not looked up yet

    /// <summary>The item shown for an item of <paramref name="id"/> with <paramref name="flags"/> (pure; host-tested).</summary>
    internal static uint ShownOf(uint id, uint flags)
    {
        if (id == 0) return 0;
        foreach (var (flag, shown) in Table)
            if ((flags & flag) != 0) return shown;
        return id;
    }

    /// <summary>The item shown for <paramref name="id"/> with <paramref name="flags"/> when <paramref name="rootBase"/> is its root
    /// base (a kiln.content item's, else null): the table's item, but the item itself where that is its root base (pure;
    /// host-tested).</summary>
    internal static uint ShownOf(uint id, uint flags, uint? rootBase)
    {
        var shown = ShownOf(id, flags);
        return shown != id && rootBase == shown ? id : shown;
    }

    /// <summary>The item shown for <paramref name="id"/> with <paramref name="flags"/>, a kiln.content item's root base asked
    /// only when the table swaps it and the item is no game item (as
    /// ItemNames.Known does). Any thread; never waits.</summary>
    internal static uint AsShown(uint id, uint flags)
    {
        var shown = ShownOf(id, flags);
        if (shown == id) return id;
        uint? root = null;
        try
        {
            if (GameNames.ItemGuid(new ItemId(id)) is null) root = DefinedNames.RootBaseOf(id);
        }
        catch (Exception e) when (e is InvalidOperationException or ArgumentException or NotSupportedException or KilnUnavailableException)
        {
            // the game's table
        }
        return ShownOf(id, flags, root);
    }

    /// <summary>The item shown for <paramref name="id"/>; the id itself when its flags are not known.</summary>
    internal static uint Of(uint id) => id == 0 || Flags(id) is not { } flags ? id : AsShown(id, flags);

    /// <summary>The item's ItemFlag bits: the world's registry, else its ItemInfo resource; null when neither has it.</summary>
    internal static uint? Flags(uint id)
    {
        if (id == 0) return null;
        if (FlagsOverride is { } o) return o(id);
        try
        {
            if (Items.Get(new ItemId(id)) is { } info) return info.Flags;
        }
        catch (Exception e) when (e is InvalidOperationException or ArgumentException or NotSupportedException or KilnUnavailableException)
        {
            // the resource below
        }
        return FromResource(id);
    }

    private static uint? FromResource(uint id)
    {
        lock (Gate)
            if (ResourceFlags.TryGetValue(id, out var have)) return have;
        try
        {
            if (!ResourceStore.Available || FlagsOffset() is not { } at || ResourceBytes(id) is not { } bytes || FlagsIn(bytes, at) is not { } flags)
                return null;
            lock (Gate) ResourceFlags[id] = flags;
            return flags;
        }
        catch (Exception e) when (e is InvalidOperationException or ArgumentException or NotSupportedException or KilnUnavailableException)
        {
            return null;
        }
    }

    /// <summary>The item's ItemInfo resource; null when it is not known (yet) or there is none. Never waits. Throws as
    /// ResourceStore.Read does.</summary>
    internal static byte[]? ResourceBytes(uint id) =>
        ResourceStore.Available && ResourceGuid(id) is { } guid ? ResourceStore.Read(new ResourceId(guid, ItemInfoType, 0)) : null;

    /// <summary>The GUID of the item's ItemInfo resource: a game item's, or a kiln.content item's listed with the game's
    /// (GameNames); else, once the game's list is read, a kiln.content item defined after that read (a mod's clone of a
    /// shape: from its definition). Null: not known (yet). Never waits.</summary>
    internal static Guid? ResourceGuid(uint id)
    {
        var item = new ItemId(id);
        if (GameNames.AnyItemGuid(item) is { } listed) return listed;
        return GameNames.DataReady() ? DefinedNames.GuidOf(id) : null;
    }

    /// <summary>The flags of an ItemInfo's bytes at <paramref name="offset"/> (pure; host-tested); null outside them.</summary>
    internal static uint? FlagsIn(ReadOnlySpan<byte> itemInfo, int offset) =>
        offset >= 0 && offset <= itemInfo.Length - 4 ? System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(itemInfo[offset..]) : null;

    /// <summary>ItemInfo.flags' offset from the build's reflected one (pure; host-tested): that offset, or null when the
    /// build's reflection has none. No offset is compiled in: 0x5d8 on client 26430625 and server 26430253, 0x5dc on server
    /// 27054986 (its ItemInfo grew by 4 bytes before the field), so a fixed one reads the wrong bytes on some build.</summary>
    internal static int? FlagsOffsetFrom(int? reflected) => reflected is >= 0 ? reflected : null;

    private static int? FlagsOffset()
    {
        lock (Gate)
        {
            if (_flagsOffset == -2)
            {
                if (!GameTypes.Available) return null;  // asked again once the types are read
                _flagsOffset = FlagsOffsetFrom(GameTypes.Find("keen::ItemInfo")?.Field("flags") is { Type.Size: 4 } f ? f.Offset : null) ?? -1;
            }
            return _flagsOffset >= 0 ? _flagsOffset : null;
        }
    }

    internal static void ResetForTests()
    {
        lock (Gate)
        {
            FlagsOverride = null;
            ResourceFlags.Clear();
            _flagsOffset = -2;
        }
    }
}
