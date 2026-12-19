// SPDX-License-Identifier: MIT
// An item's name for players, never null (since 0.2.0-dev.31.35): ItemInfo.DisplayName / DisplayNameSource (and Label),
// InventorySlot.DisplayName,
// and Kiln.Api's DisplayNames.Item (found by reflection: PlayerItem.DisplayName in Kiln.Players). The chain
// (docs/kiln/modding/display-names.md): the game's text of the item's name tag (the client's own table in the game's text
// language; English from a Kiln catalog on a server) -> the English name Kiln ships -> the name a mod's definition gives a
// new item -> a name made from the debug name.
//
// Two names since 0.2.0-dev.32.1 (lane items-shownas, review by work-cm): the chain names the item itself (ItemInfo.DisplayName,
// Items.DisplayName, the registries' entries, DisplayNames.Item), so every shape and blueprint keeps a name of its own in
// catalogs, search and the Conflicts rows; what sits in a slot or a hand is named as the game shows it there (OfShown:
// InventorySlot.DisplayName; KnownAsShown: Kiln.Api's DisplayNames.ItemAsShown, PlayerItem.DisplayName), the name of
// ShownItems' item (a building tool's slot holds the shape or brush last picked with it and shows the tool).
namespace Kiln;

internal static class ItemNames
{
    /// <summary>The name of a known source, or null when only a derived name is left (the caller makes it from the debug
    /// name it has). Any thread; never waits. Kiln.Api's <c>DisplayNames.Item</c> calls this by reflection.</summary>
    internal static (string Name, DisplayNameSource Source)? Known(uint id, string? language) => Known(id, null, language);

    /// <summary>As <see cref="Known(uint, string?)"/>, with the catalog name the caller already has (an ItemInfo's
    /// CatalogName).</summary>
    internal static (string Name, DisplayNameSource Source)? Known(uint id, string? catalog, string? language, bool edited = true)
    {
        if (id == 0) return null;
        string? game = null, mod = null;
        try
        {
            // kiln#322 follow-up: the first read starts the item list AND the language's text table, so a caching mod's second
            // read does not wait for a table that only the second read would have started
            GameNames.PreloadOnce();
            var item = new ItemId(id);
            if (edited && GameItemTexts.Edited(id, false, language) is { } text) return (text, DisplayNameSource.Mod);
            if (GameItemTexts.Of(item) is { } tags) game = DisplayNames.GameText(tags.Name, language);
            catalog ??= ItemCatalog.ShippedName(id);
            // a game item never asks kiln.content (its listing is read again on a miss); a new item is no game item
            if (game is null && catalog is null && GameNames.ItemGuid(item) is null)
            {
                mod = DefinedNames.Of(id, GameTextStore.Resolve(language));
                // 0.2.0-dev.32.37 (lane G): a new item its definition names not (a registry add without a name) keeps its base
                // item's name tag, so a game client shows the base's text: so does its name here (the root base is a game item)
                if (mod is null && DefinedNames.RootBaseOf(id) is { } root && root != id && Known(root, null, language, false) is { } inherited)
                    return inherited;
            }
        }
        catch (Exception e) when (e is InvalidOperationException or ArgumentException or NotSupportedException or KilnUnavailableException)
        {
            // what is known so far
        }
        var (name, source) = DisplayNames.Pick(game, catalog, mod, null, "");
        return source == DisplayNameSource.Derived ? null : (name, source);
    }

    /// <summary>The shipped catalog's debug name of an item (<c>Animal_Farming_Goat</c>), or null when the catalog Kiln
    /// ships (Data/items.tsv) does not have the item. Reads the catalog's own row, not the world's item registry: any
    /// thread, no world needed (a mod gating on an item's identity — kiln#354's animal items — asks this before the
    /// world's registry is read). Kiln.Api's <c>DisplayNames.ItemDebugName</c> calls this by reflection.</summary>
    internal static string? DebugNameOf(uint id) => ItemCatalog.ShippedRow(id)?.Debug;

    /// <summary>The full chain for an item id, with the catalog's debug name of it when the catalog has the item.</summary>
    internal static (string Name, DisplayNameSource Source) Of(ItemId item, string? language = null)
    {
        ItemInfo? info = null;
        try
        {
            info = Items.Get(item);
        }
        catch (Exception e) when (e is InvalidOperationException or ArgumentException or NotSupportedException or KilnUnavailableException)
        {
            // named from its id below
        }
        return Of(item.Value, info?.CatalogName, info?.Name, language);
    }

    /// <summary>The full chain for an item with this debug name: never null or empty.</summary>
    internal static (string Name, DisplayNameSource Source) Of(uint id, string? catalog, string? debugName, string? language = null) =>
        Known(id, catalog, language) ?? (DisplayNames.Derived(debugName, id == 0 ? null : $"item_{id:x8}"), DisplayNameSource.Derived);

    /// <summary>The name of what a slot or a hand holding <paramref name="item"/> shows (since 0.2.0-dev.32.1): the full chain
    /// of <see cref="ShownItems.Of"/>'s item. Never null or empty. InventorySlot.DisplayName.</summary>
    internal static (string Name, DisplayNameSource Source) OfShown(ItemId item, string? language = null) =>
        Of(new ItemId(ShownItems.Of(item.Value)), language);

    /// <summary>As <see cref="Known(uint, string?)"/> for what a slot or a hand holding <paramref name="id"/> shows (since
    /// 0.2.0-dev.32.1): an item shown as another is named in full by that one (a building tool: always named). Kiln.Api's
    /// <c>DisplayNames.ItemAsShown</c> calls this by reflection (PlayerItem.DisplayName). Any thread; never waits.</summary>
    internal static (string Name, DisplayNameSource Source)? KnownAsShown(uint id, string? language)
    {
        var shown = ShownItems.Of(id);
        return shown == id ? Known(id, language) : Of(new ItemId(shown), language);
    }
}
