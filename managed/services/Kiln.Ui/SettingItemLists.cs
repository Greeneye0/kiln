// SPDX-License-Identifier: MIT
// Settings that hold the game's items ([ItemPicker], mod API 0.2.82): one item or a list of them, as Kiln's settings form shows
// and changes them; the rules without drawing, so the tests reach them (the page that picks them: PageSettingsItems.cs):
//  - the setting's value stays the text every other setting of its type has (a debug name, an id, "[...]" for a list), so
//    Undo, Reset, the pending edit and ConfigFile.TrySet work on it as on any text;
//  - an item is written by its debug name where that is one of the shipped catalog's (known on every client), else by its id;
//    a uint entry holds the id;
//  - what no item matches (an item of a mod that is not here, a typing error in the file) stays in the list, is shown as it is
//    written and goes only when the player removes it; the others keep their order, a new one goes to the end;
//  - the page opens on what is chosen: every item of the game at once is too long a list to read. A search looks through every
//    item, a category lists its own.
// Any thread for the value rules; SettingItemRows on the render thread.
using System.Globalization;
using System.Text.Json;

namespace Kiln;

/// <summary>What an item setting holds: one item or many, texts or ids, whether it may hold none (one item only: its default is
/// none) and the categories it offers (empty: every item).</summary>
internal sealed record SettingItemSpec(bool Many, bool Ids, bool CanClear, IReadOnlyList<ItemCategory> Categories)
{
    /// <summary>The item is one it offers.</summary>
    public bool Offers(GameItemEntry e) => Categories.Count == 0 || e.Category is { } c && Categories.Contains(c);
}

/// <summary>An item setting's value: its texts, its words and its changes.</summary>
internal static class SettingItemLists
{
    /// <summary>The names said before "+3".</summary>
    internal const int NamesShown = 3;

    /// <summary>The entry's item setting, or null: it has no [ItemPicker]. <paramref name="where"/> names the setting for the log
    /// when a category is not one of the game's.</summary>
    public static SettingItemSpec? Of(ConfigEntry e, Func<string>? where, Action<string>? warn = null)
    {
        if (e.ItemCategories is not { } names) return null;
        var categories = new List<ItemCategory>(names.Count);
        foreach (var name in names)
        {
            // by name only: Enum.TryParse also takes signed numbers ("+9") and comma-separated combinations ("Materials, Consumables")
            if (name.Length > 0 && char.IsAsciiLetter(name[0]) && !name.Contains(',') &&
                Enum.TryParse<ItemCategory>(name, ignoreCase: true, out var c) && Enum.IsDefined(c))
            {
                if (!categories.Contains(c)) categories.Add(c);
            }
            else if (where?.Invoke() is { } named)
                SettingItems.WarnOnce(named + "|category|" + name, () => $"{named}: [ItemPicker] names the item category \"{name}\", which " +
                    "there is not (Kiln.ItemCategory has the names); it is left out", warn);
        }
        var many = e.Type.StartsWith("list", StringComparison.Ordinal);
        var none = !many && Parse(false, e.ItemIds, ConfigScreens.Show(e, e.Default)).Count == 0;
        return new SettingItemSpec(many, e.ItemIds, none, categories);
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<(bool Many, bool Ids, string Text), IReadOnlyList<string>> Parsed = new();

    /// <summary>The texts of a value: a list's in its order, one item's alone; none for an empty text or 0, or a list that
    /// cannot be read. Cached so repeated per-frame reads of a long list do not re-parse JSON or allocate.</summary>
    public static IReadOnlyList<string> Parse(SettingItemSpec spec, object? value) => Parse(spec.Many, spec.Ids, value as string);

    private static IReadOnlyList<string> Parse(bool many, bool ids, string? value)
    {
        var text = value?.Trim() ?? "";
        if (text.Length == 0 || (!many && ids && text == "0")) return [];
        var key = (many, ids, text);
        if (Parsed.TryGetValue(key, out var cached)) return cached;
        IReadOnlyList<string> result;
        if (!many) result = [text];
        else
        {
            try
            {
                using var doc = JsonDocument.Parse(text, ConfigSchema.ReadOptions);
                result = doc.RootElement.ValueKind != JsonValueKind.Array
                    ? []
                    : [.. doc.RootElement.EnumerateArray().Select(x => x.ValueKind == JsonValueKind.String ? x.GetString() ?? "" : x.GetRawText())];
            }
            catch (JsonException)
            {
                result = [];
            }
        }
        if (Parsed.Count >= 64) Parsed.Clear();
        return Parsed[key] = result;
    }

    /// <summary>The ImGui widget id for a row in the item page (sanitizing "###" in unknown texts so they cannot reset the id).</summary>
    internal static string RowKey(ItemId? id, string? text)
    {
        if (id is { } known) return "##kiln.settings.item." + known.Value.ToString(CultureInfo.InvariantCulture);
        var raw = text ?? "";
        return "##kiln.settings.item." + (raw.Contains("###", StringComparison.Ordinal) ? raw.Replace("###", "#_#_#", StringComparison.Ordinal) : raw);
    }

    /// <summary>The value holding <paramref name="texts"/>, written as ConfigScreens.Show writes the entry's own.</summary>
    public static string Format(SettingItemSpec spec, IReadOnlyList<string> texts)
    {
        if (!spec.Many) return texts.Count > 0 ? texts[0] : spec.Ids ? "0" : "";
        return "[" + string.Join(", ", spec.Ids ? texts : texts.Select(ConfigScreens.Quoted)) + "]";
    }

    /// <summary>The item a text of a value names, or null when this game has none.</summary>
    public static ItemId? IdOf(string text) => SettingItems.Find(text);

    /// <summary>How the setting writes <paramref name="item"/>: a uint entry its id; else its debug name when Kiln ships it (every
    /// client then finds it), else "0x" and its id (a mod's item, one newer than Kiln's list).</summary>
    public static string TextOf(SettingItemSpec spec, ItemId item)
    {
        if (spec.Ids) return item.Value.ToString(CultureInfo.InvariantCulture);
        return ItemCatalog.Ships(item.Value) && GameItemCatalog.Get(item)?.DebugName is { Length: > 0 } name && IdOf(name) == item
            ? name
            : "0x" + item.Value.ToString("x8", CultureInfo.InvariantCulture);
    }

    /// <summary>The name of a value's text: its item's in the player's language, else the text as it is written.</summary>
    public static string NameOf(string text) =>
        IdOf(text) is { } id && (GameItemCatalog.Get(id)?.DisplayName ?? SettingItems.Name(id)) is { Length: > 0 } name ? name : text;

    /// <summary>The value has the item.</summary>
    public static bool Has(SettingItemSpec spec, object? value, ItemId item) => Parse(spec, value).Any(x => IdOf(x) == item);

    /// <summary>The value with <paramref name="item"/>: the one item, or at the end of the list (once).</summary>
    public static string With(SettingItemSpec spec, object? value, ItemId item)
    {
        if (!spec.Many) return Format(spec, [TextOf(spec, item)]);
        var texts = Parse(spec, value);
        return Format(spec, texts.Any(x => IdOf(x) == item) ? texts : [.. texts, TextOf(spec, item)]);
    }

    /// <summary>The value without <paramref name="text"/>, and without the other texts of the same item (a file may name one
    /// twice, by its name and by its id).</summary>
    public static string Without(SettingItemSpec spec, object? value, string text)
    {
        var id = IdOf(text);
        return Format(spec, [.. Parse(spec, value).Where(x => x != text && (id is null || IdOf(x) != id))]);
    }

    /// <summary>A value in words: "No item", up to <see cref="NamesShown"/> names, how many more ("Resin · Twigs · Stone · +4").</summary>
    public static string Words(SettingItemSpec spec, object? value)
    {
        var texts = Parse(spec, value);
        if (texts.Count == 0) return KilnText.T("settingspage.items.none");
        var words = string.Join(" · ", texts.Take(NamesShown).Select(NameOf));
        return texts.Count > NamesShown ? words + " · +" + (texts.Count - NamesShown).ToString(CultureInfo.CurrentCulture) : words;
    }

    /// <summary>The words on the button in the setting's row: how many a list has, else the item's name.</summary>
    public static string ButtonWords(SettingItemSpec spec, object? value) =>
        spec.Many && Parse(spec, value).Count is var n and > 0 ? KilnText.Plural("settingspage.items.count", n) : Words(spec, value);
}

/// <summary>A row of the item page: a category's caption (<see cref="Caption"/>), an item, or a text no item has
/// (<see cref="Id"/> null). <see cref="Text"/> is the value's own text of a chosen one.</summary>
internal readonly record struct SettingItemRow(string? Caption, int Count, ItemId? Id, string Name, string? Text)
{
    /// <summary>The item's debug name where another item has the same name for players (the game has a weapon once per level):
    /// what tells them apart.</summary>
    public string? Note { get; init; }

    /// <summary>Cached ImGui widget id for this row (computed once when rows are built).</summary>
    public string? Key { get; init; }

    public bool Chosen => Text is not null;
}

/// <summary>What the item page lists: the view (what is chosen, every item, a category), the search and the rows they make, made
/// again only when one of them, the value or the game's items changed.</summary>
internal sealed class SettingItemRows
{
    private (SettingItemSpec Spec, string? Value, string Search, int View, long Revision, bool Ready, int Language)? _of;
    private IReadOnlyList<SettingItemRow> _rows = [];
    private (SettingItemSpec Spec, long Revision, int Language)? _viewsOf;
    private (SettingItemSpec Spec, int ChosenCount, long Revision, int Language, string[] Names)? _viewsCache;
    private ItemCategory?[] _categories = [];
    private HashSet<string> _shared = new(StringComparer.CurrentCultureIgnoreCase);  // the names more than one item has

    /// <summary>The search's text.</summary>
    public string Search { get; private set; } = "";

    /// <summary>The view's place among <see cref="Views"/>.</summary>
    public int View { get; set; }

    /// <summary>The rows that are captions.</summary>
    public IReadOnlyList<int> Captions { get; private set; } = [];

    /// <summary>A row has a <see cref="SettingItemRow.Note"/>.</summary>
    public bool HasNotes { get; private set; }

    /// <summary>Counts up when the rows are other ones.</summary>
    public int Revision { get; private set; }

    private bool _fromChosen;  // the search left the view of what is chosen; ending it goes back there

    /// <summary>A setting is opened: no search, the first view (what is chosen; one item: every item).</summary>
    public void Open()
    {
        Search = "";
        View = 0;
        _fromChosen = false;
        _of = null;
    }

    /// <summary>The player changed the search. From what is chosen it looks through every item, and the view says so; emptied, the
    /// view is what is chosen again. In a category it stays in it.</summary>
    public void SetSearch(SettingItemSpec spec, string search)
    {
        var (was, now) = (SettingsDirectory.Term(Search).Length > 0, SettingsDirectory.Term(search).Length > 0);
        Search = search;
        if (!spec.Many || was == now) return;
        if (now && View == 0) (View, _fromChosen) = (1, true);
        else if (!now && _fromChosen && View == 1) (View, _fromChosen) = (0, false);
        else _fromChosen = false;
    }

    /// <summary>The view is what is chosen (a search in it narrows it).</summary>
    public bool ShowsChosen(SettingItemSpec spec) => spec.Many && View == 0;

    /// <summary>The views' names: a list's "Chosen" first, then every item, then the categories the setting offers.</summary>
    public string[] Views(SettingItemSpec spec, object? value)
    {
        Categories(spec);
        var count = spec.Many ? SettingItemLists.Parse(spec, value).Count : -1;
        var rev = GameItemCatalog.Revision;
        var lang = KilnText.Generation;
        if (_viewsCache is { } hit && SameSpec(hit.Spec, spec) && hit.ChosenCount == count && hit.Revision == rev && hit.Language == lang)
            return hit.Names;
        var names = _categories.Select(c => c is { } known ? UiItemPicker.CategoryName(known) : KilnText.T("settingspage.items.all"));
        string[] built = spec.Many
            ? [KilnText.T("settingspage.items.chosen_count", ("count", count.ToString(CultureInfo.CurrentCulture))), .. names]
            : [.. names];
        _viewsCache = (spec, count, rev, lang, built);
        return built;
    }

    // every item (null), then the categories that have items; one category alone needs no choice
    private void Categories(SettingItemSpec spec)
    {
        var key = (spec, GameItemCatalog.Revision, KilnText.Generation);
        if (_viewsOf is { } of && SameSpec(of.Spec, spec) && of.Item2 == key.Item2 && of.Item3 == key.Item3) return;
        _viewsOf = key;
        var some = GameItemCatalog.Named.Where(spec.Offers).Select(e => e.Category).OfType<ItemCategory>().Distinct().ToArray();
        _shared = new HashSet<string>(
            GameItemCatalog.Named.GroupBy(e => e.DisplayName, StringComparer.CurrentCultureIgnoreCase).Where(n => n.Skip(1).Any()).Select(n => n.Key),
            StringComparer.CurrentCultureIgnoreCase);
        _categories = [null, .. some.Length > 1 ? some.Select(c => (ItemCategory?)c) : []];
        if (View >= _categories.Length + (spec.Many ? 1 : 0)) View = 0;
    }

    // (a record's own equality compares the list of categories by reference, and a form is read again a few times a second)
    private static bool SameSpec(SettingItemSpec a, SettingItemSpec b) =>
        a.Many == b.Many && a.Ids == b.Ids && a.CanClear == b.CanClear && a.Categories.SequenceEqual(b.Categories);

    /// <summary>The rows for the setting's value now.</summary>
    public IReadOnlyList<SettingItemRow> Rows(SettingItemSpec spec, object? value)
    {
        Categories(spec);
        var term = SettingsDirectory.Term(Search);
        var key = (Spec: spec, Value: value as string, Search: term, View, GameItemCatalog.Revision, GameItemCatalog.Ready, KilnText.Generation);
        if (_of is { } of && SameSpec(of.Spec, spec) && of.Value == key.Value && of.Search == key.Search && of.View == key.View &&
            of.Revision == key.Revision && of.Ready == key.Ready && of.Language == key.Generation) return _rows;
        _of = key;
        Revision++;
        var chosen = new Dictionary<uint, string>();
        var unknown = new List<string>();
        foreach (var text in SettingItemLists.Parse(spec, value))
            if (SettingItemLists.IdOf(text) is { } id) chosen.TryAdd(id.Value, text);
            else unknown.Add(text);
        if (ShowsChosen(spec))
        {
            // by name, as every other list of the page; what no item has last, as it is written
            _rows = [.. chosen.Select(c => Item(new ItemId(c.Key), SettingItemLists.NameOf(c.Value), c.Value))
                    .OrderBy(r => r.Name, StringComparer.CurrentCultureIgnoreCase),
                .. unknown.Distinct().Select(text => new SettingItemRow(null, 0, null, text, text) { Key = SettingItemLists.RowKey(null, text) })];
            if (term.Length > 0) _rows = [.. _rows.Where(r => Found(r, term))];
            HasNotes = _rows.Any(r => r.Note is not null);
            Captions = [];
            return _rows;
        }
        var at = View - (spec.Many ? 1 : 0);
        var category = at >= 0 && at < _categories.Length ? _categories[at] : null;
        var found = GameItemCatalog.Search(term, category).Where(spec.Offers).ToList();
        if (term.Length > 0 && TryParseItemId(term, out var wantedId) &&
            GameItemCatalog.Get(new ItemId(wantedId)) is { Named: true } byId &&
            (category is null || byId.Category == category) && spec.Offers(byId) &&
            found.All(e => e.Id.Value != wantedId))
            found.Add(byId);
        var rows = new List<SettingItemRow>(found.Count + 20);
        var captions = new List<int>();
        var groups = found.GroupBy(e => e.Category).ToList();
        foreach (var g in groups)
        {
            if (groups.Count > 1)
            {
                captions.Add(rows.Count);
                rows.Add(new SettingItemRow(UiItemPicker.CategoryName(g.Key), g.Count(), null, "", null));
            }
            rows.AddRange(g.Select(e => Item(e.Id, e.DisplayName, chosen.GetValueOrDefault(e.Id.Value))));
        }
        HasNotes = rows.Any(r => r.Note is not null);
        Captions = captions;
        return _rows = rows;
    }

    private SettingItemRow Item(ItemId id, string name, string? text) => new(null, 0, id, name, text)
    {
        Note = _shared.Contains(name) ? GameItemCatalog.Get(id)?.DebugName ?? "0x" + id.Value.ToString("x8", CultureInfo.InvariantCulture) : null,
        Key = SettingItemLists.RowKey(id, text),
    };

    private static bool TryParseItemId(string term, out uint id)
    {
        if (term.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            return uint.TryParse(term.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out id) && id != 0;
        if (uint.TryParse(term, NumberStyles.None, CultureInfo.InvariantCulture, out id) && id != 0)
            return true;
        return term.Length == 8 && uint.TryParse(term, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out id) && id != 0;
    }

    private static bool Found(SettingItemRow r, string term) =>
        r.Id is { } byId && TryParseItemId(term, out var wanted) && byId.Value == wanted ||
        (r.Id is { } id && GameItemCatalog.Get(id) is { } e ? e.Matches(term) : r.Name.Contains(term, StringComparison.CurrentCultureIgnoreCase));
}
