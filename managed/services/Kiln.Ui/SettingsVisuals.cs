// SPDX-License-Identifier: MIT
// Visual pickers and units for typed config settings (the in-game UI redesign, 0.2.0-dev.32.2, lane C6; plate 16's "Compass
// colour" swatches, "Tracked offering" item slots and "180 m"; DESIGN.md "a colour uses labelled swatches, a known item uses
// named icon slots"). Kiln.Api's display tags (mod API 0.2.35: [Swatch], [ItemIcon], [Range(..., Unit = "m")]) become a
// SettingField's Visual and its choices' colours and items here; the rules without drawing, so the tests reach them:
//  - an enum whose options ALL carry a valid swatch is swatches; else one whose options all name an item Kiln knows is item
//    slots; anything else (mixed, partly tagged, an unknown item) stays the drop-down;
//  - the tiles fill at most the drop-down's width (45 % of the row), wrap to a second line, and past two lines the setting is
//    the drop-down again (SettingTiles.Layout);
//  - a unit follows a number after a no-break space ("180 m"), "%" and "°" right after it ("85%").
// Any thread for the pure parts; the item lookups are Kiln.Items' (any thread, never waiting).
using System.Collections.Concurrent;
using System.Globalization;

namespace Kiln;

/// <summary>How a choice setting is drawn: the drop-down, or one of the visual pickers.</summary>
internal enum SettingVisual
{
    /// <summary>The drop-down (also every setting that is not a choice).</summary>
    None = 0,
    /// <summary>A row of colour swatches.</summary>
    Swatches = 1,
    /// <summary>A row of item slots with the game's icons.</summary>
    Items = 2,
}

/// <summary>Where a row of tiles goes: <see cref="PerLine"/> tiles a line on <see cref="Lines"/> lines (1 or 2), the block
/// <see cref="Width"/> x <see cref="Height"/> UI units.</summary>
internal readonly record struct SettingTileLayout(int PerLine, int Lines, float Tile, float Gap)
{
    public float Width => PerLine * Tile + (PerLine - 1) * Gap;
    public float Height => Lines * Tile + (Lines - 1) * Gap;

    /// <summary>Tile <paramref name="i"/>'s place in the block, from its top left (UI units).</summary>
    public (float X, float Y) At(int i) => (i % PerLine * (Tile + Gap), i / PerLine * (Tile + Gap));
}

internal static class SettingTiles
{
    /// <summary>style.css .swatch: a 32-unit square; .slot: 47; .swatches/.slots gap: 8.</summary>
    public const float Swatch = 32, Slot = 47, Gap = 8;

    /// <summary>The most lines a row of tiles takes before the setting is a drop-down again.</summary>
    public const int MaxLines = 2;

    /// <summary>The share of the row the tiles may fill: the drop-down's widest (PageSettings.ControlWidth).</summary>
    public const float RowShare = 0.45f;

    /// <summary>The tile size of a visual.</summary>
    public static float TileOf(SettingVisual v) => v == SettingVisual.Items ? Slot : Swatch;

    /// <summary>The layout of <paramref name="count"/> tiles of <paramref name="tile"/> units in at most
    /// <paramref name="maxWidth"/> units: as many on a line as fit (all on one when they fit), on at most
    /// <see cref="MaxLines"/> lines; null when they do not fit (the drop-down then) or there are none.</summary>
    public static SettingTileLayout? Layout(int count, float tile, float maxWidth, float gap = Gap)
    {
        if (count <= 0 || !(tile > 0) || !(maxWidth >= tile)) return null;
        var fit = Math.Max(1, (int)MathF.Floor((maxWidth + gap) / (tile + gap) + 1e-4f));
        var lines = (count + fit - 1) / fit;
        if (lines > MaxLines) return null;
        // two lines share the tiles evenly-ish: the first line full, as the mock's flex-wrap would
        return new SettingTileLayout(Math.Min(count, fit), lines, tile, gap);
    }

    /// <summary>The layout of a field's tiles in a row <paramref name="rowUnits"/> wide; null when it is drawn as a
    /// drop-down (not a visual field, or too many choices).</summary>
    public static SettingTileLayout? Of(SettingField f, float rowUnits) =>
        f.Kind == SettingControl.Choice && f.Visual != SettingVisual.None
            ? Layout(f.Choices.Count, TileOf(f.Visual), rowUnits * RowShare)
            : null;

    /// <summary>What the tiles add to a row's height: the second line (none for one line or a drop-down).</summary>
    public static float ExtraHeight(SettingField f, float rowUnits) =>
        Of(f, rowUnits) is { Lines: > 1 } l ? l.Height - l.Tile : 0;
}

/// <summary>A config entry's display tags as the form's visual and choices.</summary>
internal static class SettingVisuals
{
    /// <summary>The game's rarity colours (globalColors.rarity: common to legendary), the item slot's tint.</summary>
    public static Color? RarityColor(ItemRarity? r) => r switch
    {
        ItemRarity.Common => new Color(0xa1, 0xae, 0x96),
        ItemRarity.Uncommon => new Color(0x3c, 0x9b, 0x5a),
        ItemRarity.Rare => new Color(0x78, 0xa1, 0xdb),
        ItemRarity.Epic => new Color(0x9c, 0x84, 0xd9),
        ItemRarity.Legendary => new Color(0xf6, 0xa0, 0x2c),
        _ => null,
    };

    /// <summary>"#RRGGBB" as a colour; null when it is not one.</summary>
    public static Color? ParseColor(string? hex) =>
        hex is { Length: 7 } && hex[0] == '#' && uint.TryParse(hex.AsSpan(1), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var v)
            ? new Color((byte)(v >> 16), (byte)(v >> 8), (byte)v)
            : null;

    /// <summary>The visual and the choices of an enum entry: swatches when every option has a colour, else item slots when
    /// every option names an item Kiln knows (named by the item, in the player's language), else the plain choices (the
    /// drop-down. <paramref name="where"/> names the setting for the log ("Flame Altars (flame-altars): setting 'Tracked
    /// offering' (flame-altars appearanceAndOfferings.trackedOffering)") when an item is not known; null logs nothing.
    /// <paramref name="label"/>: an option's words (the mod's own, <see cref="SettingsWords.Option"/>); null: its name in
    /// words.</summary>
    public static (SettingVisual Visual, SettingChoice[] Choices) Of(ConfigEntry e, Func<string>? where, Action<string>? warn = null,
        Func<string, string>? label = null)
    {
        IReadOnlyList<string> options = e.Options;
        IReadOnlyList<string?> colors = e.OptionColors, items = e.OptionItems;
#pragma warning disable KILNX033
        IReadOnlyList<ConfigPreview?> previews = e.OptionPreviews;
#pragma warning restore KILNX033
        var plain = new SettingChoice[options.Count];
        for (var i = 0; i < plain.Length; i++)
            plain[i] = new SettingChoice(options[i], label?.Invoke(options[i]) ?? SettingsText.Humanize(options[i]))
            {
#pragma warning disable KILNX033
                Preview = previews.Count == options.Count ? previews[i] : null,
#pragma warning restore KILNX033
            };
        if (options.Count == 0) return (SettingVisual.None, plain);
        if (colors.Count == options.Count && colors.All(c => ParseColor(c) is not null))
            return (SettingVisual.Swatches, plain.Select((c, i) => c with { Swatch = ParseColor(colors[i]) }).ToArray());
        if (items.Count == options.Count && items.All(x => x is not null))
        {
            var withItems = new SettingChoice[plain.Length];
            for (var i = 0; i < plain.Length; i++)
            {
                if (SettingItems.Find(items[i]!) is not { } id)
                {
                    if (where?.Invoke() is { } named)
                        SettingItems.WarnOnce(named + "|" + items[i], () => $"{named}: the item \"{items[i]}\" of option {options[i]} is not known " +
                            "here (a debug name like \"Material_T1_Resin\" or an id like \"0xf4f57bb1\"; a mod's new item is known by " +
                            "its debug name only once the world's items are loaded, by its id wherever Kiln knows its name); the setting " +
                            "shows a list instead of item slots", warn);
                    return (SettingVisual.None, plain);
                }
                withItems[i] = plain[i] with
                {
                    Label = SettingItems.Name(id) is { Length: > 0 } name ? name : plain[i].Label,
                    Item = id,
                    Rarity = RarityColor(SettingItems.Rarity(id)),
                };
            }
            return (SettingVisual.Items, withItems);
        }
        return (SettingVisual.None, plain);
    }
}

/// <summary>[ItemIcon]'s item text as an item, its name and rarity: through Kiln.Items (the shipped catalog's debug names on
/// any client; the world's registry, kiln.content's items) with seams for the tests and the preview.</summary>
internal static class SettingItems
{
    /// <summary>The item a text names, or null when Kiln knows none (yet).</summary>
    internal static Func<string, ItemId?> Lookup = LookupItem;

    /// <summary>An item's name for players (Items.DisplayName), or null.</summary>
    internal static Func<ItemId, string?> NameOf = id => Items.DisplayName(id);

    /// <summary>An item's rarity when the world's catalog has it, or null.</summary>
    internal static Func<ItemId, ItemRarity?> RarityOf = id => Items.Get(id)?.Rarity;

    /// <summary>The picture of an item for its slot (Ui.ItemImage; the preview gives the plates' pictures).</summary>
    internal static Func<ItemId, UiImage?> Picture = Ui.ItemImage;

    /// <summary>The world's item by a text (Items.Lookup: ids, debug names, display names; tests replace it).</summary>
    internal static Func<string, ItemInfo?> WorldLookup = Items.Lookup;

    /// <summary>How long a text no item matched waits before it is looked up again (the world's items arrive later).</summary>
    internal const long RetryMs = 5000;

    private static readonly ConcurrentDictionary<string, (ItemId? Id, long At, long CatalogRev)> Found = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<uint, (string? Name, long At)> Names = new();
    private static readonly ConcurrentDictionary<string, byte> Warned = new(StringComparer.Ordinal);
    private static Dictionary<string, uint>? _debug;
    internal static Func<long> Clock = () => Environment.TickCount64;

    /// <summary>The item <paramref name="text"/> names (cached; a miss is looked up again after <see cref="RetryMs"/> or once
    /// <see cref="GameItemCatalog"/> rebuilds).</summary>
    public static ItemId? Find(string text)
    {
        var now = Clock();
        var rev = GameItemCatalog.Revision;
        if (Found.TryGetValue(text, out var hit) && (hit.Id is not null || (hit.CatalogRev == rev && now - hit.At < RetryMs))) return hit.Id;
        ItemId? id;
        try { id = Lookup(text); }
        catch (Exception e) when (e is not OutOfMemoryException) { id = null; }
        if (Found.Count > 1024) Found.Clear();
        Found[text] = (id, now, rev);
        return id;
    }

    /// <summary>The item's name for players, kept two seconds (a form is built again a few times a second).</summary>
    public static string? Name(ItemId id)
    {
        var now = Clock();
        if (Names.TryGetValue(id.Value, out var n) && now - n.At < 2000) return n.Name;
        string? name;
        try { name = NameOf(id); }
        catch (Exception e) when (e is not OutOfMemoryException) { name = null; }
        if (Names.Count > 1024) Names.Clear();
        Names[id.Value] = (name, now);
        return name;
    }

    public static ItemRarity? Rarity(ItemId id)
    {
        try { return RarityOf(id); }
        catch (Exception e) when (e is not OutOfMemoryException) { return null; }
    }

    /// <summary>Logs <paramref name="text"/> once per <paramref name="key"/> (a setting and its item) for the session.</summary>
    public static void WarnOnce(string key, Func<string> text, Action<string>? warn)
    {
        if (!Warned.TryAdd(key, 0)) return;
        (warn ?? (s => UiEngine.Log(LogLevel.Warn, s)))(text());
    }

    /// <summary>Tests: forget what was looked up and logged.</summary>
    internal static void Reset()
    {
        Found.Clear();
        Names.Clear();
        Warned.Clear();
    }

    // "0x5b9329b8" or a decimal id: that item when Kiln knows its name (a game item or kiln.content's); else a debug name of
    // the catalog Kiln ships (any client, no world needed), then of the world's registry (a mod's new items). Never a display
    // name: Items.Lookup also takes "Resin", but only where a world's catalog is loaded, so an option named that way would be
    // item slots in the host's world and a list on a joined client or in the main menu.
    internal static ItemId? LookupItem(string text)
    {
        var s = text.Trim();
        uint raw;
        var numeric = s.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            ? uint.TryParse(s.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out raw)
            : uint.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out raw);
        // (ItemCatalog.Ships: an item of the shipped list without a name of its own, a character look, is an item too;
        // GameItemCatalog.Get: a mod item whose name comes from its definition or inherited root base)
        if (numeric) return raw != 0 && (ItemCatalog.Ships(raw) || GameItemCatalog.Get(new ItemId(raw)) is { Named: true } || Items.DisplayName(new ItemId(raw)) is not null) ? new ItemId(raw) : null;
        var debug = Volatile.Read(ref _debug);
        if (debug is null)
        {
            debug = new Dictionary<string, uint>(StringComparer.OrdinalIgnoreCase);
            foreach (var (id, name) in ItemCatalog.ShippedDebugNames()) debug.TryAdd(name, id);
            Volatile.Write(ref _debug, debug);
        }
        if (debug.TryGetValue(s, out var shipped)) return new ItemId(shipped);
        return WorldLookup(s) is { } world && string.Equals(world.Name, s, StringComparison.OrdinalIgnoreCase) ? world.Id : null;
    }
}
