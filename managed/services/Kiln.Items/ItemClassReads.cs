// SPDX-License-Identifier: MIT
// Items.ClassOf (since 1.0): an item's class on every side. Where there is a world's item list it is ItemInfo.Class. A client that
// joined another's world has none, so there it is read from the item's own ItemInfo resource in the game's data (kiln.assets), as
// ShownItems reads the flags, with what the items registry of this machine changed on top. The field's place comes from the running
// game's types; a build whose types don't have it answers null.
namespace Kiln;

public static unsafe partial class Items
{
    /// <summary>The class the game names for an item (<see cref="ItemInfo.Class"/>), on a joined client too, where
    /// <see cref="Get"/> has no items. Since 1.0.</summary>
    /// <remarks>Any thread; never waits. On a joined client it comes from the game's own data and from the mods on that machine: a
    /// class only the server changed isn't in it. Null says Kiln can't tell (yet): the game's data is read in the first seconds
    /// after the start. <see cref="ItemClass.None"/> says the game names no class for it.</remarks>
    /// <param name="item">The item's id.</param>
    /// <returns>The class, or null when it can't be read (yet) or there is no such item.</returns>
    /// <example><code>
    /// bool mage = Items.ClassOf(seen.Item) == ItemClass.Mage;
    /// </code></example>
    /// <seealso cref="ItemInfo.Class"/>
    [AnyThread]
    public static ItemClass? ClassOf(ItemId item) => ItemClassReads.Of(item);
}

internal static class ItemClassReads
{
    /// <summary>Tests and the kit: an item's class in the game's data (null: not known).</summary>
    internal static Func<uint, ItemClass?>? DataOverride;

    private static readonly object Gate = new();
    private static readonly Dictionary<uint, ItemClass> Read = new();  // from ItemInfo resources (the game's data doesn't change)
    private static int _offset = -2;                                    // -2: not looked up yet, -1: this build has none

    internal static ItemClass? Of(ItemId item)
    {
        if (item.IsNone) return null;
        try
        {
            if (Items.Get(item) is { } info) return info.Class;
            return Changed(item) ?? InData(item.Value);
        }
        catch (Exception e) when (e is InvalidOperationException or ArgumentException or NotSupportedException or KilnUnavailableException)
        {
            return null;
        }
    }

    // what a mod of this machine wrote into the items registry
    private static ItemClass? Changed(ItemId item)
    {
        if (RegistryReads.Rows is not { } rows || !rows.Any("items") || Items.NameOf(item) is not { Length: > 0 } name) return null;
        var fields = rows.Entry("items", DefinedNames.RegistryIdOf(item.Value) ?? "game:" + name.ToLowerInvariant());
        return fields is not null && fields.TryGetValue("itemClass", out var node) ? ItemCatalog.ClassIn(node) : null;
    }

    private static ItemClass? InData(uint id)
    {
        if (DataOverride is { } o) return o(id);
        lock (Gate)
            if (Read.TryGetValue(id, out var have)) return have;
        if (Offset() is not { } at || ShownItems.ResourceBytes(id) is not { } bytes || ClassAt(bytes, at) is not { } read) return null;
        lock (Gate) Read[id] = read;
        return read;
    }

    /// <summary>The class in an ItemInfo's bytes at <paramref name="offset"/> (pure; host-tested): one byte, None for a number the
    /// game has no class for; null outside the bytes.</summary>
    internal static ItemClass? ClassAt(ReadOnlySpan<byte> itemInfo, int offset) =>
        offset < 0 || offset >= itemInfo.Length ? null : itemInfo[offset] <= 3 ? (ItemClass)itemInfo[offset] : ItemClass.None;

    private static int? Offset()
    {
        lock (Gate)
        {
            if (_offset == -2)
            {
                if (!GameTypes.Available) return null;  // asked again once the types are read
                _offset = GameTypes.Find("keen::ItemInfo")?.Field("itemClassAlignment") is { Type.Size: 1 } f ? f.Offset : -1;
            }
            return _offset >= 0 ? _offset : null;
        }
    }

    internal static void ResetForTests()
    {
        lock (Gate)
        {
            DataOverride = null;
            Read.Clear();
            _offset = -2;
        }
    }
}
