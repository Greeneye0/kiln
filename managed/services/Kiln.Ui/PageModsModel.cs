// SPDX-License-Identifier: MIT
// The Kiln shell's Mods page without drawing (lane C2 of the in-game UI rebuild, 0.2.0-dev.32.2; DESIGN.md "Reading the
// screen", "Browsing a long library", "Information architecture"; plates 01, 12, 15; the mock's ui.js filterList / rows /
// modDetail and library.js). Tests use it; PageMods.cs and PageModsDetail.cs draw it.
//  - The library: every mod of ModCatalog's snapshot in the catalog's order (engines in ModCatalog.EngineOrder, then load
//    order / profile order / name), filtered by the search (every word in the name, the authors, the id or the engine), the
//    engine selector (All / Kiln / ShroudForge / EML / XHL / Other: the mod-icon emblem families, so a native DLL mod is a
//    Kiln one and EMF, SET, ... are Other) and the state tabs (All, On, Off, Error, Needs restart: one state per package).
//  - The selection is a mod (its ModManagerLogic.KeyOf), kept across a refresh of the catalog; a search or filter change
//    starts at the first match; a programmatic open ("engine:shroudforge;mod:<id>") selects its mod once a list has it.
//  - The range counter "12–19 of 46" (the scroll list's rows in view and the filtered count, list_scroll.h's range_text in
//    the player's language).
//  - A mod's detail: what the eyeline, title, byline, description, problem, installation pairs, actions and the ids / paths
//    shown on demand say for each kind of mod.
//  - What a mod's manifest says beyond the catalog (authors, description, its own page: ModHomepage), read on a worker
//    (ModAboutCache).
// Nothing here draws or touches ImGui; ModAboutCache reads files on a worker only.
using System.Collections.Concurrent;
using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;


namespace Kiln;

/// <summary>The engine selector's choices, in its order.</summary>
internal enum ModsEngine
{
    All = 0,
    /// <summary>Kiln's own kinds: Kiln mods, native DLL mods, Kiln plugins (the flame emblem).</summary>
    Kiln = 1,
    ShroudForge = 2,
    Eml = 3,
    Xhl = 4,
    /// <summary>Every other engine (the compass rose emblem).</summary>
    Other = 5,
}

/// <summary>The state tabs, in their order. NO "Update": the launcher handles versions.</summary>
internal enum ModsStateTab
{
    All = 0,
    On = 1,
    Off = 2,
    Error = 3,
    NeedsRestart = 4,
}

/// <summary>A package's state in the player's words (DESIGN.md: On, Off, Error, Needs restart; and Not loaded, the
/// catalog's own word for a mod that is not switched off yet does not run this start: another side, a host that did not
/// start, an engine that stepped aside).</summary>
internal enum ModPackageState
{
    On = 0,
    Off = 1,
    Error = 2,
    NeedsRestart = 3,
    /// <summary>Not switched off, not running this start, nothing wrong (listed under the Off tab: it does not run).</summary>
    NotLoaded = 4,
}

/// <summary>The order the library shows its rows in. It changes the list only: the load order, and the position a mod's
/// detail names, are the catalog's.</summary>
internal enum ModsSort
{
    /// <summary>The catalog's order: grouped by engine, then the load order.</summary>
    LoadOrder = 0,
    NameAz = 1,
    NameZa = 2,
    /// <summary>By the authors line, then the name A to Z; mods without a known author last (also Z to A).</summary>
    AuthorAz = 3,
    AuthorZa = 4,
    /// <summary>By the day the launcher imported the version in use (<see cref="CatalogMod.Imported"/>), the newest first; mods
    /// without a known one last (also the oldest first).</summary>
    AddedNew = 5,
    AddedOld = 6,
}

/// <summary>What a mod's manifest says about it beyond the catalog: its authors (one line), its description and its own page
/// (<see cref="ModHomepage.Of"/>); each empty when the manifest has none.</summary>
internal sealed record ModAbout(string Authors, string Description, string Url = "")
{
    public static readonly ModAbout None = new("", "");
}

/// <summary>Why a mod's manifest metadata could not be read or refreshed.</summary>
internal enum ModAboutFailureKind
{
    InvalidJson = 0,
    NotObject = 1,
    TooLarge = 2,
    ChangedWhileReading = 3,
    Missing = 4,
    InvalidArchive = 5,
    Unreadable = 6,
}

/// <summary>The last failed read of a mod's manifest metadata (localized on demand so live language switches update it).</summary>
internal sealed record ModAboutFailure(ModAboutFailureKind Kind, string FileName, bool HasPrevious)
{
    public string Message()
    {
        var reason = Kind switch
        {
            ModAboutFailureKind.InvalidJson => KilnText.T("modspage.detail.metadata_reason_invalid"),
            ModAboutFailureKind.NotObject => KilnText.T("modspage.detail.metadata_reason_not_object"),
            ModAboutFailureKind.TooLarge => KilnText.T("modspage.detail.metadata_reason_too_large"),
            ModAboutFailureKind.ChangedWhileReading => KilnText.T("modspage.detail.metadata_reason_changing"),
            ModAboutFailureKind.Missing => KilnText.T("modspage.detail.metadata_reason_missing"),
            ModAboutFailureKind.InvalidArchive => KilnText.T("modspage.detail.metadata_reason_archive"),
            _ => KilnText.T("modspage.detail.metadata_reason_unreadable"),
        };
        return HasPrevious
            ? KilnText.T("modspage.detail.metadata_failed_kept", ("file", FileName), ("reason", reason))
            : KilnText.T("modspage.detail.metadata_failed", ("file", FileName), ("reason", reason));
    }
}

/// <summary>The answers the library asks for each mod beyond the catalog (the page's live sources; tests give fakes).</summary>
internal interface IModsFacts
{
    /// <summary>Changes whenever an answer below may have changed (the library rebuilds its rows then).</summary>
    long Stamp { get; }

    /// <summary>A saved launch-time setting of the mod differs from the value running this session.</summary>
    bool NeedsRestart(CatalogMod m);

    /// <summary>The mod's authors and description; null while not read yet.</summary>
    ModAbout? About(CatalogMod m);

    /// <summary>The last manifest metadata read failure for this mod, or null when healthy.</summary>
    ModAboutFailure? AboutFailure(CatalogMod m) => null;

    /// <summary>kiln-sfi's do-not-save warning for the package this start, or null.</summary>
    SfiWarning? DoNotSave(CatalogMod m);
}

/// <summary>One row of the library: its mod and what the row shows (<paramref name="Version"/>: the manifest's version as
/// one plain bounded line).</summary>
internal sealed record ModsRow(CatalogMod Mod, string Key, ModPackageState State, string Title, string Subtitle, string Badge,
    UiTone Tone, SfiWarning? DoNotSave, string Version)
{
    internal IReadOnlyList<CatalogMod> Duplicates { get; init; } = [];
}

/// <summary>The Mods page's rules as plain functions.</summary>
internal static class ModsRules
{
    /// <summary>The rows in <paramref name="sort"/>'s order, by the names the list shows, letter by letter and upper and lower
    /// case alike. The game runs .NET without any language's rules (invariant globalization), so an accented letter or another
    /// alphabet comes after Z in every language; ordinal comparison says so here and in the tests. By author: the authors line
    /// (<paramref name="authors"/>), then the name A to Z; by import: the time, then the name A to Z; the mods without a known
    /// one last in both directions. Equal rows go by the mod's id, then its key, in every order: never by how the catalog
    /// happened to list them.</summary>
    public static List<ModsRow> Sorted(List<ModsRow> rows, ModsSort sort, IReadOnlyDictionary<ModsRow, string>? authors)
    {
        string AuthorOf(ModsRow r) => authors is not null && authors.TryGetValue(r, out var a) ? a : "";
        var ordered = Order(rows, sort, r => r.Title, AuthorOf, r => r.Mod.Imported);
        return ordered is null ? rows : [.. ordered.ThenBy(r => r.Mod.Id, StringComparer.Ordinal).ThenBy(r => r.Key, StringComparer.Ordinal)];
    }

    internal static IOrderedEnumerable<T>? Order<T>(IEnumerable<T> rows, ModsSort sort, Func<T, string> title,
        Func<T, string> author, Func<T, DateTimeOffset?> added)
    {
        var text = StringComparer.OrdinalIgnoreCase;
        return sort switch
        {
            ModsSort.NameAz => rows.OrderBy(title, text),
            ModsSort.NameZa => rows.OrderByDescending(title, text),
            ModsSort.AuthorAz => rows.OrderBy(r => author(r).Length == 0).ThenBy(author, text).ThenBy(title, text),
            ModsSort.AuthorZa => rows.OrderBy(r => author(r).Length == 0).ThenByDescending(author, text).ThenBy(title, text),
            ModsSort.AddedNew => rows.OrderBy(r => added(r) is null).ThenByDescending(added).ThenBy(title, text),
            ModsSort.AddedOld => rows.OrderBy(r => added(r) is null).ThenBy(added).ThenBy(title, text),
            _ => null,
        };
    }

    /// <summary>The engine selector's choice a catalog engine kind is listed under: its mod-icon emblem family.</summary>
    public static ModsEngine GroupOf(string engine) => ModIcons.EmblemOf(engine) switch
    {
        "kiln" => ModsEngine.Kiln,
        "shroudforge" => ModsEngine.ShroudForge,
        "eml" => ModsEngine.Eml,
        "xhl" => ModsEngine.Xhl,
        _ => ModsEngine.Other,
    };

    /// <summary>A package's state: failed or missing is Error; switched off is Off; not loaded this start is Not loaded, unless
    /// its own loader runs it (<see cref="OwnLoaderRuns"/>: On); loaded or waiting for its turn is On, or Needs restart when a
    /// saved launch-time setting waits for the next start.</summary>
    public static ModPackageState StateOf(CatalogMod m, bool needsRestart)
    {
        if (m.Missing || m.State == ModRunState.Failed) return ModPackageState.Error;
        if (m.State == ModRunState.Disabled) return ModPackageState.Off;
        if (m.State == ModRunState.NotLoaded && !OwnLoaderRuns(m)) return ModPackageState.NotLoaded;
        return needsRestart ? ModPackageState.NeedsRestart : ModPackageState.On;
    }

    /// <summary>A mod the catalog lists as not loaded because Kiln does not load it, while the loader it belongs to runs it
    /// this start: an XHL-Core plugin while XHL-Core started (ModCatalog.Xhl: "placed" / "found" with no help to act on,
    /// the "Requires XHL-Core" help otherwise), a ShroudForge mod while ShroudForge's own loader runs them (SfiCatalog's
    /// "external"). Kiln cannot confirm such a mod started; its detail says who runs it and where to look.</summary>
    public static bool OwnLoaderRuns(CatalogMod m) => m.State == ModRunState.NotLoaded && !m.Missing && m.Engine switch
    {
        "xhl" => m.Word is "placed" or "found" && m.Help is null,
        "shroudforge" => m.Word == "external",
        _ => false,
    };

    /// <summary>Whether a state is listed under a tab.</summary>
    public static bool InTab(ModPackageState s, ModsStateTab tab) => tab switch
    {
        ModsStateTab.On => s == ModPackageState.On,
        ModsStateTab.Off => s is ModPackageState.Off or ModPackageState.NotLoaded,
        ModsStateTab.Error => s == ModPackageState.Error,
        ModsStateTab.NeedsRestart => s == ModPackageState.NeedsRestart,
        _ => true,
    };

    /// <summary>Every search word is in the mod's name, its authors, its id or its engine's name (case does not matter).</summary>
    public static bool Matches(CatalogMod m, ModAbout? about, string search)
    {
        if (string.IsNullOrWhiteSpace(search)) return true;
        var text = SearchText(m, about);
        foreach (var word in search.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            if (!text.Contains(word.ToLowerInvariant(), StringComparison.Ordinal)) return false;
        return true;
    }

    private static string SearchText(CatalogMod m, ModAbout? about)
    {
        var baseText = m.SearchText.Length > 0 ? m.SearchText : $"{m.Name} {m.Id} {ModCatalog.EngineName(m.Engine)}".ToLowerInvariant();
        return about is { Authors.Length: > 0 } a ? baseText + " " + a.Authors.ToLowerInvariant() : baseText;
    }

    /// <summary>The most of a name and of a version shown (characters; a longer one ends with "…").</summary>
    internal const int MaxName = 96, MaxVersion = 32;

    /// <summary>Text from a mod's manifest (a name, a version) as one plain line: control and direction characters out, line
    /// breaks and runs of white space as one space, at most <paramref name="max"/> characters (then "…").</summary>
    internal static string Line(string text, int max)
    {
        var line = ModAboutCache.Clean(text, false, max + 1);
        return line.Length <= max ? line : string.Concat(line.AsSpan(0, char.IsHighSurrogate(line[max - 1]) ? max - 1 : max).TrimEnd(), "…");
    }

    /// <summary>Words a mod gave (its menu entry's) as a button label of Kiln's: one plain bounded line in which "##" never
    /// starts ImGui's id part (the page appends its own id).</summary>
    internal static string ButtonWords(string words)
    {
        var text = Line(words, MaxName);
        while (text.Contains("##", StringComparison.Ordinal)) text = text.Replace("##", "# #", StringComparison.Ordinal);
        return text;
    }

    /// <summary>The version a player reads (the manifest's, as one plain bounded line; "" when it has none).</summary>
    public static string VersionText(CatalogMod m) => m.Version.Length == 0 ? "" : Line(m.Version, MaxVersion);

    /// <summary>The name a player reads: the mod's own name (one plain bounded line); one that is only its id or a file name
    /// ("flame-altars", "CarryOn.dll") in words ("Flame Altars", "CarryOn"). Never empty.</summary>
    public static string DisplayName(CatalogMod m)
    {
        var name = Line(m.Name, MaxName);
        if (name.Length == 0) name = Line(m.Id, MaxName);
        var file = name.Length > 4 && name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase);
        if (file) name = name[..^4];
        // a real name (words, or anything but the id) stays as the mod wrote it
        if (!file && (name.Contains(' ') || !string.Equals(name, m.Id, StringComparison.OrdinalIgnoreCase)))
            return name.Length > 0 ? name : "?";
        return Words(name);
    }

    /// <summary>An id in words: "workshop-library" -> "Workshop Library", "dye_ledger" -> "Dye Ledger"; a name without a
    /// separator keeps its letters, the first one a capital ("CarryOn", "tweaks" -> "Tweaks").</summary>
    public static string Words(string id)
    {
        if (id.Length == 0) return "?";
        if (id.IndexOfAny(['-', '_', '.']) < 0) return char.ToUpperInvariant(id[0]) + id[1..];
        var sb = new StringBuilder(id.Length);
        foreach (var part in id.Split(['-', '_', '.'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (sb.Length > 0) sb.Append(' ');
            sb.Append(char.ToUpperInvariant(part[0])).Append(part.AsSpan(1));
        }
        return sb.Length > 0 ? sb.ToString() : id;
    }

    /// <summary>A catalog engine kind in a row's words (singular: "Kiln", "ShroudForge", "Native DLL").</summary>
    public static string EngineLabel(string engine) => engine switch
    {
        "native" => KilnText.T("modspage.engine.native"),
        "plugin" => KilnText.T("modspage.engine.plugin"),
        "chain" => KilnText.T("modspage.engine.chain"),
        _ => ModCatalog.EngineName(engine),
    };

    /// <summary>A row's engines in its words: "Greeneye + Kiln" for a pair.</summary>
    public static string EnginesLabel(CatalogMod m) => string.Join(" + ", m.Parts().Select(p => EngineLabel(p.Engine)).Distinct());

    /// <summary>A row's second line: "Iona Vale · Kiln", or the engine alone while no author is known. A pair in trouble
    /// says which part: "Iona Vale · Kiln: Failed".</summary>
    public static string Subtitle(CatalogMod m, ModAbout? about)
    {
        var bad = m.Pair.Where(p => p.NeedsAttention).ToArray();
        var engines = bad.Length switch
        {
            0 => EnginesLabel(m),
            1 => (ModPairs.PartName(m.Pair, bad[0]) ?? EngineLabel(bad[0].Engine)) + ": " + bad[0].Chip,
            _ => EnginesLabel(m) + ": " + bad[0].Chip,
        };
        return about is { Authors.Length: > 0 } a ? a.Authors + " · " + engines : engines;
    }

    /// <summary>What a pair's detail says about its settings part: "Kiln · Version 1.0.0", and its state while it is not
    /// loaded.</summary>
    public static string SettingsLine(CatalogMod part)
    {
        var line = EngineLabel(part.Engine);
        if (part.Version.Length > 0) line += " · " + KilnText.T("modspage.detail.version", ("version", VersionText(part)));
        return part.State == ModRunState.Loaded && !part.Missing ? line : line + " · " + part.Chip;
    }

    /// <summary>The Kiln mod of a row whose notes per version the detail shows, or null.</summary>
    public static CatalogMod? ChangelogPart(CatalogMod m)
    {
        if (m.Engine == "kiln" && m.Changelog.Count > 0) return m;
        return m.Companion is { Engine: "kiln", Changelog.Count: > 0 } settings ? settings : null;
    }

    /// <summary>A row's badge: the state's words and tone; a package kiln-sfi warns about shows that warning instead (the
    /// do-not-save warning stays attached to its package).</summary>
    public static (string Text, UiTone Tone) Badge(ModPackageState s, SfiWarning? doNotSave)
    {
        if (doNotSave is { } w)
            return w.MustNotSave ? (KilnText.T("modspage.state.do_not_save"), UiTone.Bad) : (KilnText.T("modspage.state.off_this_start"), UiTone.Warn);
        return s switch
        {
            ModPackageState.On => (KilnText.T("modspage.state.on"), UiTone.Ok),
            ModPackageState.Error => (KilnText.T("modspage.state.error"), UiTone.Bad),
            ModPackageState.NeedsRestart => (KilnText.T("modspage.state.restart"), UiTone.Warn),
            ModPackageState.NotLoaded => (KilnText.T("modspage.state.not_loaded"), UiTone.Neutral),
            _ => (KilnText.T("modspage.state.off"), UiTone.Neutral),
        };
    }

    /// <summary>The range counter: the rows in view (partly visible ones included; 0-based <paramref name="first"/> to
    /// <paramref name="last"/>) of <paramref name="count"/> filtered rows, "12–19 of 46"; "0 of 46" with none in view.</summary>
    public static string RangeText(int first, int last, int count)
    {
        if (count <= 0 || first < 0 || last < first) return KilnText.T("modspage.list.range_none", ("count", Math.Max(count, 0)));
        return KilnText.T("modspage.list.range", ("first", first + 1), ("last", Math.Min(last, count - 1) + 1), ("count", count));
    }

    /// <summary>Reads a page target: "engine:&lt;kind&gt;", "mod:&lt;id&gt;" or both joined by ';' (ShroudForge's F9:
    /// "engine:shroudforge;mod:sf-id"). False for anything else.</summary>
    public static bool TryParseTarget(string target, out string? engine, out string? mod)
    {
        engine = mod = null;
        if (string.IsNullOrWhiteSpace(target)) return false;
        foreach (var part in target.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var colon = part.IndexOf(':');
            if (colon <= 0 || colon == part.Length - 1) return false;
            var (k, v) = (part[..colon], part[(colon + 1)..]);
            if (k == "engine" && engine is null) engine = v;
            else if (k == "mod" && mod is null) mod = v;
            else return false;
        }
        return engine is not null || mod is not null;
    }

    /// <summary>The Kiln mods with a launch-time setting ([RequiresRestart]) saved but not running yet, by mod id.</summary>
    public static HashSet<string> RestartPending(IEnumerable<(string ModId, IReadOnlyList<ConfigEntry> Entries)> configs)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (id, entries) in configs)
            if (!ids.Contains(id) && entries.Any(e => e.RequiresRestart && e.PendingRestart)) ids.Add(id);
        return ids;
    }
}

/// <summary>The library: the rows the filters leave, the selected mod, and what the scroll list should do next. One per
/// page (render thread).</summary>
internal sealed class ModsLibrary
{
    private List<ModsRow> _rows = [];
    private long _snapVersion = long.MinValue, _factsStamp = long.MinValue;
    private int _generation = int.MinValue;
    private bool _filtersChanged = true, _wantChanged, _sortChanged;
    private (string? Engine, string Mod)? _pending;

    /// <summary>The search term.</summary>
    public string Search { get; private set; } = "";
    /// <summary>The engine selector's choice.</summary>
    public ModsEngine Engine { get; private set; }
    /// <summary>The state tab.</summary>
    public ModsStateTab Tab { get; private set; }

    /// <summary>The order of the rows (the Sort selector).</summary>
    public ModsSort Sort { get; private set; }

    /// <summary>The filtered rows, in <see cref="Sort"/>'s order.</summary>
    public IReadOnlyList<ModsRow> Rows => _rows;

    /// <summary>Every installed mod (the counter "46 mods": the catalog, not the filters).</summary>
    public int Total { get; private set; }

    /// <summary>The names of every Kiln mod in the catalog (whose menu entries their details offer; Ui.Menus names an entry's
    /// owner by its name).</summary>
    public IReadOnlySet<string> KilnNames { get; private set; } = new HashSet<string>(StringComparer.Ordinal);

    /// <summary>The selected mod's key (<see cref="ModManagerLogic.KeyOf"/>), or null with no rows.</summary>
    public string? SelectedKey { get; private set; }

    /// <summary>The selected row's index in <see cref="Rows"/>, -1 for none.</summary>
    public int SelectedIndex { get; private set; } = -1;

    /// <summary>The selected row, or null.</summary>
    public ModsRow? Selected => SelectedIndex >= 0 && SelectedIndex < _rows.Count ? _rows[SelectedIndex] : null;

    /// <summary>The filters are not the defaults (the empty list's "Clear filters").</summary>
    public bool Filtered => Search.Trim().Length > 0 || Engine != ModsEngine.All || Tab != ModsStateTab.All;

    private bool _top, _reveal;

    /// <summary>True once after a search or filter change: the scroll list starts at its first row (UiScrollList.ScrollToTop).</summary>
    public bool TakeTop()
    {
        var t = _top;
        _top = false;
        return t;
    }

    /// <summary>True once when the selection was set by something other than the list (a refresh moved it, an open asked for
    /// a mod): the scroll list scrolls it fully into view (UiScrollList.Reveal).</summary>
    public bool TakeReveal()
    {
        var r = _reveal;
        _reveal = false;
        return r;
    }

    /// <summary>Sets the filters; true when one changed (the list then starts at the first match).</summary>
    public bool SetFilters(string search, ModsEngine engine, ModsStateTab tab)
    {
        search ??= "";
        if (search == Search && engine == Engine && tab == Tab) return false;
        Search = search;
        Engine = engine;
        Tab = tab;
        _filtersChanged = true;
        _pending = null;  // the player chose: an open's wish is over
        return true;
    }

    /// <summary>Sets the order; true when it changed. The filters and the selected mod stay: the list brings the mod
    /// into view where it moved to.</summary>
    public bool SetSort(ModsSort sort)
    {
        if (sort == Sort || !Enum.IsDefined(sort)) return false;
        Sort = sort;
        _sortChanged = true;
        return true;
    }

    /// <summary>Back to every mod (the empty list's "Clear filters").</summary>
    public bool ClearFilters() => SetFilters("", ModsEngine.All, ModsStateTab.All);

    /// <summary>A programmatic open: the engine's mods (or all), no search, every state, and the mod <paramref name="mod"/>
    /// of engine kind <paramref name="engine"/> selected once a list has it.</summary>
    public void Want(string? engine, string? mod)
    {
        var group = engine is null ? ModsEngine.All : ModsRules.GroupOf(engine);
        SetFilters("", group, ModsStateTab.All);
        _pending = mod is null ? null : (engine, mod);
        _wantChanged = mod is not null;  // the same filters: the list still looks for the mod at its next update
    }

    /// <summary>The row the player chose (a click, the arrows, free scrolling: UiScrollList.Selected).</summary>
    public void SelectIndex(int index)
    {
        if (index < 0 || index >= _rows.Count)
        {
            if (_rows.Count == 0) (SelectedIndex, SelectedKey) = (-1, null);
            return;
        }
        SelectedIndex = index;
        SelectedKey = _rows[index].Key;
    }

    /// <summary>Rebuilds the rows when the snapshot, the facts, the language or the filters changed (not every frame).
    /// True when it rebuilt.</summary>
    public bool Update(CatalogSnapshot snap, IModsFacts facts)
    {
        var generation = KilnText.Generation;
        var stamp = facts.Stamp;
        if (!_filtersChanged && !_wantChanged && !_sortChanged && snap.Version == _snapVersion && stamp == _factsStamp &&
            generation == _generation)
            return false;
        var filtersChanged = _filtersChanged;
        _filtersChanged = _wantChanged = _sortChanged = false;
        _snapVersion = snap.Version;
        _factsStamp = stamp;
        _generation = generation;
        var duplicates = DuplicateInstalls.Group([.. snap.AllParts()]);
        Total = snap.Mods.Count - duplicates.Values.Count(v => v.Count == 0);
        var kiln = new HashSet<string>(StringComparer.Ordinal);
        foreach (var m in snap.AllParts())
            if (m.Engine == "kiln") kiln.Add(m.Name);
        KilnNames = kiln;

        var rows = new List<ModsRow>();
        Dictionary<ModsRow, string>? authors = Sort is ModsSort.AuthorAz or ModsSort.AuthorZa ? new(ReferenceEqualityComparer.Instance) : null;
        foreach (var m in snap.Mods)
        {
            if (duplicates.TryGetValue(m, out var under) && under.Count == 0) continue;
            if (Engine != ModsEngine.All && !m.Parts().Any(p => ModsRules.GroupOf(p.Engine) == Engine)) continue;
            var state = ModsRules.StateOf(m, facts.NeedsRestart(m));
            if (!ModsRules.InTab(state, Tab)) continue;
            var about = facts.About(m);
            if (!ModsRules.Matches(m, about, Search)) continue;
            var dns = facts.DoNotSave(m);
            // (a mod the crash guard skips says so on its row; a do-not-save warning stays first)
            var (badge, tone) = m.CrashSkipped && dns is null
                ? (KilnText.T("modspage.state.skipped"), UiTone.Warn) : ModsRules.Badge(state, dns);
            var subtitle = ModsRules.Subtitle(m, about);
            // a pair's copies are those of either part
            List<CatalogMod> copies = [];
            foreach (var part in m.Parts())
                if (duplicates.TryGetValue(part, out var found)) copies.AddRange(found);
            if (copies.Count > 0 || m.ExtraGameFolder is not null)
                subtitle = KilnText.T("modspage.detail.duplicate") + " · " + subtitle;
            rows.Add(new ModsRow(m, ModManagerLogic.KeyOf(m), state, ModsRules.DisplayName(m), subtitle, badge, tone, dns,
                ModsRules.VersionText(m)) { Duplicates = copies });
            authors?.Add(rows[^1], about?.Authors ?? "");
        }
        if (Sort != ModsSort.LoadOrder) rows = ModsRules.Sorted(rows, Sort, authors);
        _rows = rows;

        // an open's mod, once a real list has its engine's rows (before the first list nothing is known to be gone)
        if (_pending is { } want && !ReferenceEquals(snap, CatalogSnapshot.Empty) && snap.Mods.Count > 0)
        {
            _pending = null;
            var i = rows.FindIndex(r => r.Mod.Is(want.Engine, want.Mod));
            if (i >= 0)
            {
                SelectIndex(i);
                _reveal = true;
                return true;
            }
        }
        if (filtersChanged)
        {
            // a search or filter change starts at the first match
            if (rows.Count > 0) SelectIndex(0);
            else (SelectedIndex, SelectedKey) = (-1, null);
            _top = true;
            return true;
        }
        // a refresh: the same mod stays selected (and in view where it moved to); a mod that went gives way to the first row
        var keep = SelectedKey is null ? -1 : rows.FindIndex(r => r.Key == SelectedKey);
        if (keep >= 0)
        {
            if (keep != SelectedIndex) _reveal = true;
            SelectIndex(keep);
        }
        else if (rows.Count > 0)
        {
            SelectIndex(0);
            _reveal = SelectedKey is not null;
        }
        else (SelectedIndex, SelectedKey) = (-1, null);
        return true;
    }
}

/// <summary>What the detail's main (gold) action does.</summary>
internal enum ModPrimaryAction
{
    /// <summary>Shows or hides the mod's ids and paths (the installation on demand).</summary>
    Installation = 0,
    /// <summary>Does what the mod's entry in the game's menu does (Flame Altars: "Open altar ledger").</summary>
    MenuEntry = 1,
    /// <summary>ShroudForge's switch, or an EMF mod's (EmfSwitch.cs), on.</summary>
    Enable = 2,
    /// <summary>ShroudForge's switch, or an EMF mod's, off.</summary>
    Disable = 3,
    /// <summary>The crash guard's: take a skipped mod off the list (<see cref="Mods.TryAgain"/>).</summary>
    TryAgain = 4,
}

/// <summary>The facts of the selected mod's detail beyond its row.</summary>
/// <param name="Process">client or server: where Kiln runs (the side words).</param>
/// <param name="Snapshot">The catalog (dependencies and their names).</param>
/// <param name="Entries">The mod's entries in the game's menu the player can open where they are.</param>
/// <param name="HasSettings">The mod has a settings form (the Settings action, S, X / Square).</param>
/// <param name="SwitchOn">ShroudForge's switch as saved, or an EMF mod's (EmfSwitchUi.SwitchOn); null when the mod has no
/// switch here (not read yet, a Library copy, unreadable, or another engine).</param>
/// <param name="RawShown">The ids and paths are shown (the installation action's state).</param>
/// <param name="ChangelogMuted">The player asked not to see this mod's updates in the main menu again (the seen file's mute).</param>
/// <param name="AboutFailure">The last manifest metadata read failure, or null when healthy.</param>
internal readonly record struct ModDetailFacts(string Process, CatalogSnapshot Snapshot, IReadOnlyList<GameMenuRow> Entries,
    bool HasSettings, bool? SwitchOn, bool RawShown, bool ChangelogMuted = false, ModAboutFailure? AboutFailure = null);

/// <summary>What the detail pane says about a mod (pure: tests check it per kind of mod).</summary>
internal sealed record ModDetail
{
    /// <summary>The eyeline's caption: "Kiln mod", "ShroudForge mod" (drawn in capitals).</summary>
    public required string Caption { get; init; }
    public required string Title { get; init; }
    /// <summary>"By Iona Vale · Version 1.4.2" (either part alone when the other is not known; empty with neither).</summary>
    public required string Byline { get; init; }
    /// <summary>The mod's own page (<see cref="ModHomepage.Of"/>) and the words of the line that opens it
    /// (<see cref="ModHomepage.Words"/>); null: the manifest gives none, no line.</summary>
    public string? Homepage { get; init; }
    public string HomepageLabel { get; init; } = "";
    public required string Description { get; init; }
    public required string Badge { get; init; }
    public required UiTone Tone { get; init; }
    /// <summary>The player-facing issue (before the diagnostics), its recovery, and their tone; null for none.</summary>
    public string? Problem { get; init; }
    public string? Help { get; init; }
    public UiTone ProblemTone { get; init; }
    /// <summary>A warning shown when refreshing the mod's manifest metadata failed (last good text stays shown); null when healthy.</summary>
    public string? MetadataError { get; init; }
    /// <summary>The installation pairs: Runs on, Load order / Missing requirement.</summary>
    public IReadOnlyList<(string Key, string Value)> Pairs { get; init; } = [];
    public ModPrimaryAction Primary { get; init; }
    public required string PrimaryLabel { get; init; }
    /// <summary>The main action shows but cannot be used (an EMF mod switched off in the launcher's profile).</summary>
    public bool PrimaryDisabled { get; init; }
    /// <summary>An EMF mod's lines about its switch (when it applies, the profile, the mods that stop with it).</summary>
    public IReadOnlyList<(string Text, UiTone Tone)> SwitchNotes { get; init; } = [];
    /// <summary>The menu entry the main action runs (<see cref="ModPrimaryAction.MenuEntry"/>).</summary>
    public GameMenuRow? PrimaryEntry { get; init; }
    /// <summary>The mod's other entries in the game's menu (each with an Open button).</summary>
    public IReadOnlyList<GameMenuRow> MoreEntries { get; init; } = [];
    /// <summary>The installation's own toggle shows (a quiet line under the pairs) because the main action is something else.</summary>
    public bool InstallationAction { get; init; }
    public string InstallationLabel { get; init; } = "";
    public bool Settings { get; init; }
    /// <summary>The ids and paths shown on demand (key, value), the dependencies after them.</summary>
    public IReadOnlyList<(string Key, string Value)> Raw { get; init; } = [];
    /// <summary>The mod's place on disk as the catalog has it, whole (its folder; the file of a mod that is one DLL): what
    /// "Copy path" puts on the clipboard, whatever the pane wraps. Null: no place known, no action.</summary>
    public string? Path { get; init; }
    /// <summary>The row of <see cref="Raw"/> that shows <see cref="Path"/> ("Copy path" goes under it); -1: none.</summary>
    public int PathRow { get; init; } = -1;
    public IReadOnlyList<(string Text, UiTone Tone)> Needs { get; init; } = [];
    /// <summary>What the engine is and what it says about itself this start (shown with the ids and paths).</summary>
    public string EngineNotes { get; init; } = "";
    public SfiWarning? DoNotSave { get; init; }
    /// <summary>A Kiln mod's notes per version, newest first (the WHAT'S NEW section); empty for the rest.</summary>
    public IReadOnlyList<ModChangelogEntry> Changelog { get; init; } = [];
    /// <summary>The player muted this mod's "What's new" window (the section's switch "Show after updates" is off).</summary>
    public bool ChangelogMuted { get; init; }

    /// <summary>The detail of <paramref name="row"/>'s mod.</summary>
    public static ModDetail For(ModsRow row, ModAbout? about, in ModDetailFacts f)
    {
        var m = row.Mod;
        var author = about?.Authors ?? "";
        var version = row.Version;
        var byline = author.Length > 0 && version.Length > 0 ? KilnText.T("modspage.detail.by_version", ("author", author), ("version", version))
            : author.Length > 0 ? KilnText.T("modspage.detail.by", ("author", author))
            : version.Length > 0 ? KilnText.T("modspage.detail.version", ("version", version)) : "";
        var description = about is { Description.Length: > 0 } a ? a.Description : ModCatalog.EngineAbout(m.Engine);

        // the problem first: what went wrong and what to do about it
        string? problem = null, help = m.Help;
        var problemTone = UiTone.Info;
        if (row.State == ModPackageState.Error)
        {
            problem = m.Reason ?? KilnText.T("modspage.detail.failed");
            problemTone = UiTone.Bad;
        }
        else if (m.Warn && m.Reason is not null)
        {
            problem = m.Reason;
            problemTone = UiTone.Warn;
        }
        else if (m.CrashSkipped && m.Reason is not null)
        {
            problem = m.Reason;
            problemTone = UiTone.Warn;
        }
        else if (m.Reason is not null) problem = m.Reason;  // (a restart the badge says: no box, plate 01)
        if (problem is null && help is not null) problem = "";

        // dependencies (Kiln mods): the first required one that is not loaded names the error
        var needs = new List<(string, UiTone)>();
        string? missing = null;
        foreach (var part in m.Parts())
            foreach (var d in part.Engine == "kiln" ? part.Dependencies : [])
            {
                var dep = d.Id == "kiln" ? null : f.Snapshot.AllParts().FirstOrDefault(x => x.Engine == "kiln" && x.Id == d.Id);
                var have = d.Id == "kiln" || dep is { State: ModRunState.Loaded };
                var name = d.Id == "kiln" ? "Kiln" : dep is not null ? ModsRules.DisplayName(dep) : ModsRules.Words(d.Id);
                var range = d.VersionRange is "*" or "" ? "" : d.VersionRange;
                var key = have ? d.Optional ? "mods.details.dependency_optional" : "mods.details.dependency"
                    : d.Optional ? "mods.details.dependency_optional_off" : "mods.details.dependency_missing";
                // without a range the words close up ("Workshop Library: missing", not "Workshop Library : missing")
                var text = KilnText.T(key, ("id", name), ("range", range));
                if (range.Length == 0) text = text.Replace("  ", " ").Replace(" :", ":");
                needs.Add((text.Trim(), have ? UiTone.Neutral : d.Optional ? UiTone.Info : UiTone.Bad));
                if (!have && !d.Optional) missing ??= name;
            }

        var pairs = new List<(string, string)>();
        if (m.Side.Length > 0) pairs.Add((KilnText.T("modspage.detail.runs_on"), ModManagerLogic.SideText(m.Side, f.Process, m.Engine)));
        if (row.State == ModPackageState.Error && missing is not null)
            pairs.Add((KilnText.T("modspage.detail.missing_requirement"), missing));
        else if (m.Engine == "kiln")
            pairs.Add((KilnText.T("modspage.detail.load_order"), m.LoadIndex >= 0
                ? KilnText.T("modspage.detail.position", ("number", m.LoadIndex + 1)) : KilnText.T("modspage.detail.not_loaded")));

        if (m.Companion is { } controls) pairs.Add((KilnText.T("modspage.detail.settings"), ModsRules.SettingsLine(controls)));

        // the main action: the mod's own entry in the game's menu, else ShroudForge's or an EMF mod's switch, else the
        // installation
        var installLabel = f.RawShown ? KilnText.T("modspage.detail.hide_installation")
            : row.State == ModPackageState.Error ? KilnText.T("modspage.detail.view_error") : KilnText.T("modspage.detail.view_installation");
        var primary = ModPrimaryAction.Installation;
        var primaryLabel = installLabel;
        GameMenuRow? entry = null;
        IReadOnlyList<GameMenuRow> more = [];
        if (m.CrashSkipped)
        {
            primary = ModPrimaryAction.TryAgain;
            primaryLabel = KilnText.T("modspage.detail.try_again");
        }
        else if (f.Entries.Count > 0)
        {
            primary = ModPrimaryAction.MenuEntry;
            entry = f.Entries[0];
            primaryLabel = entry.Text;
            more = f.Entries.Skip(1).ToArray();
        }
        else if (m.Engine == "shroudforge" && f.SwitchOn is { } on)
        {
            primary = on ? ModPrimaryAction.Disable : ModPrimaryAction.Enable;
            primaryLabel = on ? KilnText.T("modspage.detail.disable") : KilnText.T("modspage.detail.enable");
        }
        // an EMF mod's: kiln-emf's ini, at the next start; one the launcher's profile has off shows it, disabled
        var switchNotes = new List<(string, UiTone)>();
        var disabled = false;
        if (EmfSwitch.KindOf(m) == EmfSwitchKind.OffInProfile)
        {
            (primary, primaryLabel, disabled) = (ModPrimaryAction.Enable, KilnText.T("modspage.detail.enable"), true);
            switchNotes.Add((KilnText.T("emf.switch.profile_off"), UiTone.Warn));
        }
        else if (!m.CrashSkipped && EmfSwitch.KindOf(m) == EmfSwitchKind.Switch && f.SwitchOn is { } emfOn)
        {
            primary = emfOn ? ModPrimaryAction.Disable : ModPrimaryAction.Enable;
            primaryLabel = emfOn ? KilnText.T("modspage.detail.disable") : KilnText.T("modspage.detail.enable");
            switchNotes.Add((KilnText.T("emf.switch.next"), UiTone.Neutral));
            if (EmfSwitch.Dependants(m, f.Snapshot) is { Count: > 0 } stop)
                switchNotes.Add((KilnText.T("emf.switch.dependants", ("mods", string.Join(", ", stop))), UiTone.Warn));
        }
        // a switch or Try again has the main action's place: the menu entries of the mod's Kiln settings are all in the list
        // below it
        if (primary != ModPrimaryAction.MenuEntry) (entry, more) = (null, f.Entries);

        var raw = new List<(string, string)> { (KilnText.T("modspage.detail.raw_id"), m.Id) };
        var word = m.Parts()[0].Word;  // (a pair's row has the worse part's)
        var engineWord = word.Length > 0 && !string.Equals(word, m.Engine, StringComparison.OrdinalIgnoreCase)
            ? ModCatalog.EngineName(m.Engine) + " · " + word : ModCatalog.EngineName(m.Engine);
        raw.Add((KilnText.T("modspage.detail.raw_engine"), engineWord));
        var path = m.Folder is { Length: > 0 } folder ? folder : null;
        var pathRow = path is null ? -1 : raw.Count;
        if (path is not null) raw.Add((KilnText.T("modspage.detail.raw_folder"), path));
        if (m.Imported is { } imported) raw.Add((KilnText.T("modspage.detail.raw_added"), ModImported.Day(imported)));
        if (m.Companion is { } second)
        {
            raw.Add((KilnText.T("modspage.detail.raw_id"), second.Id));
            raw.Add((KilnText.T("modspage.detail.raw_engine"), second.Word.Length > 0
                ? ModCatalog.EngineName(second.Engine) + " · " + second.Word : ModCatalog.EngineName(second.Engine)));
            if (second.Folder is { Length: > 0 } theirs) raw.Add((KilnText.T("modspage.detail.raw_folder"), theirs));
        }
        var note = f.Snapshot.Engines.FirstOrDefault(e => e.Kind == m.Engine)?.Note;
        var notes = string.Join(" ", new[] { ModCatalog.EngineAbout(m.Engine), note ?? "" }.Where(t => t.Length > 0));

        return new ModDetail
        {
            Caption = KilnText.T("modspage.detail.kind", ("engine", ModsRules.EnginesLabel(m))),
            Title = row.Title,
            Byline = byline,
            Homepage = about is { Url.Length: > 0 } ? about.Url : null,
            HomepageLabel = about is { Url.Length: > 0 } ? ModHomepage.Words(about.Url) : "",
            Description = description,
            Badge = row.Badge,
            Tone = row.Tone,
            Problem = problem,
            Help = help,
            ProblemTone = problemTone,
            MetadataError = f.AboutFailure?.Message(),
            Pairs = pairs,
            Primary = primary,
            PrimaryLabel = primaryLabel,
            PrimaryDisabled = disabled,
            SwitchNotes = switchNotes,
            PrimaryEntry = entry,
            MoreEntries = more,
            InstallationAction = primary != ModPrimaryAction.Installation,
            InstallationLabel = installLabel,
            Settings = f.HasSettings,
            Raw = raw,
            Path = path,
            PathRow = pathRow,
            Needs = needs,
            EngineNotes = notes,
            DoNotSave = row.DoNotSave,
            Changelog = ModsRules.ChangelogPart(m)?.Changelog ?? [],
            ChangelogMuted = f.ChangelogMuted,
        };
    }
}

/// <summary>The authors and descriptions of the mods, read from their manifests on a worker (kiln.mod.json or .kiln
/// archive for Kiln mods, native.json for native mods, mod.json for ShroudForge, EML, XHL, EMF, Shroudtopia and
/// Greeneye mods). The render thread asks <see cref="Get"/> / <see cref="Failure"/> and never waits for a file:
/// <see cref="Want"/> says which mods there are (a removed one is dropped, one not known yet is read),
/// <see cref="Refresh"/> looks whether a known mod's manifest changed (the open page, every two seconds: its place, size
/// and time; only a changed one is read), and <see cref="InvalidateAll"/> / <see cref="InvalidateModIds"/> (the page opens,
/// a mod reloads) read again and compare the content, also where size and time stayed the same.</summary>
internal sealed partial class ModAboutCache
{
    /// <summary>The largest manifest read, in bytes.</summary>
    internal const int MaxBytes = 1 << 20;
    /// <summary>The most of an authors line and a description kept.</summary>
    internal const int MaxAuthors = 160, MaxDescription = 1200;

    private const string AbsentDigest = "<absent>";

    // the coarsest file time there is (FAT)
    private static readonly TimeSpan CoarseTime = TimeSpan.FromSeconds(2);

    internal enum ProbeStatus
    {
        Ok = 0,
        Absent = 1,
        Failed = 2,
        /// <summary>Nothing changed since the known look: not read.</summary>
        Same = 3,
    }

    /// <summary>What a look compares without reading a manifest: where the mod's content is, the manifest's name, and the
    /// size and time of its file (a package's archive, a link's target); -1 and no time where there is no file.</summary>
    internal sealed record FileLook(string ContentDir, string FileName, string Path, long Length, DateTime Written,
        DateTime Created, bool FollowLinks);

    /// <summary>One manifest on disk. <paramref name="Look"/>: what a later look may compare instead of reading it again;
    /// null when only another read can tell (it could not be read, or was written just now).</summary>
    internal readonly record struct ProbeResult(
        ProbeStatus Status,
        string ContentDir,
        string FileName,
        byte[]? Bytes,
        string? Digest,
        ModAboutFailureKind? FailureKind,
        string? LogDetail,
        FileLook? Look = null);

    private readonly record struct ReadOutcome(
        bool Ok,
        bool Absent,
        ModAbout About,
        ModAboutFailureKind? FailureKind,
        string ContentDir,
        string FileName,
        string? CheckedDigest,
        bool EverHadManifest,
        string? LogDetail);

    // CheckedGen: the newest invalidation there was when its read began
    private sealed record Entry(
        ModAbout About,
        bool HasGood,
        bool EverHadManifest,
        ModAboutFailure? Failure,
        string ContentDir,
        string? CheckedDigest,
        long CheckedGen,
        FileLook? Look);

    private readonly record struct Wanted(string Engine, string Folder, string ModId)
    {
        public (string Engine, string Folder) Key => (Engine, Folder);
    }

    private readonly object _gate = new();
    private readonly ConcurrentDictionary<(string Engine, string Folder), Entry> _entries = new();
    private readonly Func<string, string, ModAbout>? _customRead;
    private readonly Func<string, string, FileLook?, ProbeResult> _probe;
    private IReadOnlyList<Wanted> _wanted = [];
    private HashSet<(string Engine, string Folder)> _active = [];
    // invalidations, counted: an entry whose read began before the newest one of its mod (or of all) is stale
    private readonly Dictionary<string, long> _modGen = new(StringComparer.OrdinalIgnoreCase);
    private long _gen, _allGen;
    private Task? _worker;
    private bool _passWanted, _lookWanted;  // another pass after this one; that pass looks at the known mods too
    private long _stamp;
    private int _failSaid;

    public ModAboutCache(Func<string, string, ModAbout>? read = null)
        : this(read, ProbeDisk) { }

    private ModAboutCache(Func<string, string, ModAbout>? read, Func<string, string, FileLook?, ProbeResult> probe)
    {
        _customRead = read;
        _probe = probe;
    }

    /// <summary>A cache on another disk (tests): each probe reads, whatever is known.</summary>
    internal static ModAboutCache WithProbe(Func<string, string, ProbeResult> probe) => new(null, (engine, folder, _) => probe(engine, folder));

    /// <summary>The same with the known look, which the probe may answer with <see cref="ProbeStatus.Same"/> (tests).</summary>
    internal static ModAboutCache WithProbe(Func<string, string, FileLook?, ProbeResult> probe) => new(null, probe);

    /// <summary>Bumped when a read changed known metadata or failures, or when a removed mod was dropped.</summary>
    public long Stamp => Interlocked.Read(ref _stamp);

    /// <summary>Number of cached entries (tests).</summary>
    internal int Count => _entries.Count;

    /// <summary>The engines whose mods have a manifest Kiln reads here.</summary>
    public static bool HasManifest(string engine) =>
        engine is "kiln" or "native" or "shroudforge" or "eml" or "xhl" or "emf" or "shroudtopia" or "greeneye";

    internal static string ManifestFileName(string engine) => engine switch
    {
        "kiln" => "kiln.mod.json",
        "native" => "native.json",
        _ => "mod.json",
    };

    /// <summary>What is known of a mod: its manifest's words (preserving the last good result across transient failures),
    /// <see cref="ModAbout.None"/> for a mod without a manifest here, null while it is not read yet. Render thread: never touches disk.</summary>
    public ModAbout? Get(CatalogMod m)
    {
        if (m.Folder is not { Length: > 0 } folder || !HasManifest(m.Engine)) return ModAbout.None;
        return _entries.TryGetValue((m.Engine, folder), out var e) ? e.About : null;
    }

    /// <summary>The last failed metadata read for <paramref name="m"/>, or null when healthy or not read yet. Render thread: never touches disk.</summary>
    public ModAboutFailure? Failure(CatalogMod m)
    {
        if (m.Folder is not { Length: > 0 } folder || !HasManifest(m.Engine)) return null;
        return _entries.TryGetValue((m.Engine, folder), out var e) ? e.Failure : null;
    }

    /// <summary>The mods there are now: drops what is known of the others at once, and starts a read of those not known yet
    /// (render thread: no file I/O). A known mod's manifest is not read again for this, so the page can ask at every new
    /// catalog snapshot.</summary>
    public void Want(IReadOnlyList<CatalogMod> mods) => SetWanted(mods, readNew: true);

    private void SetWanted(IReadOnlyList<CatalogMod> mods, bool readNew)
    {
        var wanted = new List<Wanted>();
        var active = new HashSet<(string Engine, string Folder)>();
        foreach (var m in mods)
            if (!m.Missing && m.Folder is { Length: > 0 } folder && HasManifest(m.Engine) && active.Add((m.Engine, folder)))
                wanted.Add(new Wanted(m.Engine, folder, m.Id));

        var dropped = false;
        lock (_gate)
        {
            (_wanted, _active) = (wanted, active);
            foreach (var key in _entries.Keys)
                if (!active.Contains(key) && _entries.TryRemove(key, out _)) dropped = true;
            if (readNew && wanted.Any(StaleLocked)) StartLocked(look: false);
        }
        if (dropped) Interlocked.Increment(ref _stamp);
    }

    /// <summary>Starts a look at the manifests of the mods last wanted: one whose place, size or time is not what it was at
    /// its read is read again, as is one that could not be read (render thread: no file I/O). One look at a time, and none
    /// while a read runs: a slow disk is never asked faster than it answers. <see cref="Stamp"/> moves when what a mod says
    /// changed.</summary>
    public void Refresh()
    {
        lock (_gate)
            if (_worker is null && _wanted.Count > 0) StartLocked(look: true);
    }

    /// <summary>Reads every wanted mod's manifest again and compares its content, also where size and time stayed the same.</summary>
    public void InvalidateAll()
    {
        lock (_gate)
        {
            _allGen = ++_gen;
            if (_wanted.Count > 0) StartLocked(look: false);
        }
    }

    /// <summary>The same for the mods of <paramref name="modIds"/>, each row of an id (<see cref="ModReloadedEvent"/>). A read
    /// of one that is still running began before the reload: its result is dropped.</summary>
    public void InvalidateModIds(IEnumerable<string> modIds)
    {
        lock (_gate)
        {
            var gen = _gen + 1;
            foreach (var id in modIds)
                if (!string.IsNullOrEmpty(id)) _modGen[id] = _gen = gen;
            if (_gen != gen) return;
            if (_modGen.Count > 4096)  // far more ids than mods: all of them instead
            {
                _modGen.Clear();
                _allGen = gen;
            }
            if (_wanted.Count > 0) StartLocked(look: false);
        }
    }

    /// <summary>Waits for all running and coalesced reads to finish (tests, the preview).</summary>
    internal void WaitForReads()
    {
        while (true)
        {
            Task? t;
            lock (_gate) t = _worker;
            if (t is null) return;
            // Not t.Wait() alone: a worker not started yet, queued from this (pool) thread, would run inline here and
            // read manifests on the caller's (render) thread. Block on its handle first; the Wait then only observes it.
            ((IAsyncResult)t).AsyncWaitHandle.WaitOne();
            t.Wait();
        }
    }

    /// <summary>Clears all cached state (tests).</summary>
    internal void ResetForTests()
    {
        lock (_gate)
        {
            (_wanted, _active) = ([], []);
            _commandReads = [];
            _entries.Clear();
            _modGen.Clear();
            _allGen = 0;
        }
        WaitForReads();
        Interlocked.Exchange(ref _failSaid, 0);
    }

    private long RequiredLocked(Wanted mod) => Math.Max(_allGen, _modGen.GetValueOrDefault(mod.ModId));

    private bool StaleLocked(Wanted mod) => !_entries.TryGetValue(mod.Key, out var e) || e.CheckedGen < RequiredLocked(mod);

    private void StartLocked(bool look)
    {
        _passWanted = true;
        _lookWanted |= look;
        _worker ??= Task.Run(RunWorker);
    }

    private void RunWorker()
    {
        try
        {
            while (true)
            {
                IReadOnlyList<Wanted> mods;
                bool look;
                lock (_gate)
                {
                    (mods, look) = (_passWanted ? _wanted : _commandReads, _lookWanted);
                    _commandReads = [];
                    _passWanted = _lookWanted = false;
                    if (mods.Count == 0)
                    {
                        _worker = null;
                        return;
                    }
                }
                var changed = false;
                foreach (var mod in mods) changed |= Check(mod, look);
                if (changed) Interlocked.Increment(ref _stamp);
            }
        }
        catch
        {
            lock (_gate) _worker = null;
            throw;
        }
    }

    // One mod on the worker: read when it is stale, looked at when the pass is a look. True when what it says changed.
    private bool Check(Wanted mod, bool look)
    {
        Entry? known;
        long gen;
        bool stale;
        lock (_gate)
        {
            if (!_active.Contains(mod.Key)) return false;
            _entries.TryGetValue(mod.Key, out known);
            (gen, stale) = (_gen, StaleLocked(mod));
        }
        if (!stale && !look) return false;

        var outcome = ReadOne(mod.Engine, mod.Folder, known, stale, out var seen);
        Entry next;
        lock (_gate)
        {
            // Removed meanwhile, or reloaded: this read is not the newest. The pass that Want or the reload asked for reads it.
            _entries.TryGetValue(mod.Key, out var current);
            if (!_active.Contains(mod.Key) || !ReferenceEquals(current, known) || gen < RequiredLocked(mod)) return false;
            next = outcome is { } o ? CommitEntry(known, o, gen, seen) : known! with { Look = seen };
            _entries[mod.Key] = next;
        }
        if (known is not null && known.About == next.About && known.Failure == next.Failure) return false;
        if (next.Failure is { } failure && failure != known?.Failure) LogFailure(mod.Engine, mod.Folder, failure, outcome?.LogDetail);
        return true;
    }

    private static Entry CommitEntry(Entry? current, in ReadOutcome o, long gen, FileLook? look)
    {
        if (o.Ok)
        {
            return new Entry(
                About: o.About,
                HasGood: !o.Absent && o.About != ModAbout.None,
                EverHadManifest: o.EverHadManifest,
                Failure: null,
                ContentDir: o.ContentDir,
                CheckedDigest: o.CheckedDigest,
                CheckedGen: gen,
                Look: look);
        }
        var keptAbout = current?.About ?? ModAbout.None;
        var hasGood = current?.HasGood ?? false;
        var everHad = (current?.EverHadManifest ?? false) || o.EverHadManifest;
        return new Entry(
            About: keptAbout,
            HasGood: hasGood,
            EverHadManifest: everHad,
            Failure: new ModAboutFailure(o.FailureKind ?? ModAboutFailureKind.Unreadable, o.FileName, HasPrevious: hasGood),
            ContentDir: o.ContentDir,
            CheckedDigest: o.CheckedDigest,
            CheckedGen: gen,
            Look: look);
    }

    private void LogFailure(string engine, string folder, ModAboutFailure failure, string? detail)
    {
        if (Interlocked.Exchange(ref _failSaid, 1) == 0 || failure.Kind != ModAboutFailureKind.Unreadable)
            UiEngine.Log(LogLevel.Warn, $"Mods page: could not read {engine} manifest {failure.FileName} in {folder} ({failure.Kind}{(string.IsNullOrEmpty(detail) ? "" : ": " + detail)})");
    }

    // null: the manifest says what it said. `look`: what the next look may compare (ProbeResult.Look).
    private ReadOutcome? ReadOne(string engine, string folder, Entry? existing, bool forceReread, out FileLook? look)
    {
        ProbeResult probe;
        try { probe = _probe(engine, folder, forceReread ? null : existing?.Look); }
        catch (Exception e)
        {
            look = null;
            return new ReadOutcome(false, false, ModAbout.None, ModAboutFailureKind.Unreadable, folder, ManifestFileName(engine), null, false, $"{e.GetType().Name}: {e.Message}");
        }

        look = probe.Look;
        if (probe.Status == ProbeStatus.Same)
        {
            look = existing?.Look;
            return null;
        }

        if (_customRead is not null)
        {
            var probeDigest = probe.Status == ProbeStatus.Ok ? probe.Digest : probe.Status == ProbeStatus.Absent ? AbsentDigest : null;
            if (!forceReread && existing is not null && existing.ContentDir == probe.ContentDir &&
                probeDigest is not null && existing.CheckedDigest == probeDigest)
                return null;
            if (probe.Status == ProbeStatus.Absent && existing is { EverHadManifest: true })
                return new ReadOutcome(false, false, ModAbout.None, ModAboutFailureKind.Missing,
                    probe.ContentDir, probe.FileName, null, true, "manifest disappeared");
            try
            {
                var about = _customRead(engine, probe.ContentDir);
                return new ReadOutcome(true, probe.Status == ProbeStatus.Absent, about, null, probe.ContentDir, probe.FileName,
                    probeDigest, probe.Status == ProbeStatus.Ok, null);
            }
            catch (Exception e)
            {
                return new ReadOutcome(false, false, ModAbout.None, ModAboutFailureKind.Unreadable, probe.ContentDir, probe.FileName,
                    probeDigest, probe.Status == ProbeStatus.Ok, $"{e.GetType().Name}: {e.Message}");
            }
        }

        switch (probe.Status)
        {
            case ProbeStatus.Ok:
                if (!forceReread && existing is not null && existing.ContentDir == probe.ContentDir &&
                    existing.CheckedDigest == probe.Digest)
                    return null;
                if (TryParse(probe.Bytes, out var parsed, out var parseFailure, out var parseDetail))
                    return new ReadOutcome(true, false, parsed, null, probe.ContentDir, probe.FileName, probe.Digest, true, null);
                return new ReadOutcome(false, false, ModAbout.None, parseFailure ?? ModAboutFailureKind.InvalidJson,
                    probe.ContentDir, probe.FileName, probe.Digest, true, parseDetail);

            case ProbeStatus.Absent:
                if (existing is { EverHadManifest: true })
                    return new ReadOutcome(false, false, ModAbout.None, ModAboutFailureKind.Missing,
                        probe.ContentDir, probe.FileName, null, true, "manifest disappeared");
                if (!forceReread && existing is not null && existing.ContentDir == probe.ContentDir &&
                    existing.CheckedDigest == AbsentDigest && existing.Failure is null)
                    return null;
                return new ReadOutcome(true, true, ModAbout.None, null, probe.ContentDir, probe.FileName, AbsentDigest, false, null);

            default:
                return new ReadOutcome(false, false, ModAbout.None, probe.FailureKind ?? ModAboutFailureKind.Unreadable,
                    probe.ContentDir, probe.FileName, null, true, probe.LogDetail);
        }
    }

    /// <summary>Reads a mod's manifest from disk (a worker), or only looks at its file and answers
    /// <see cref="ProbeStatus.Same"/> when that is still <paramref name="known"/>.</summary>
    internal static ProbeResult ProbeDisk(string engine, string rawFolder, FileLook? known = null)
    {
        var file = ManifestFileName(engine);
        var contentDir = rawFolder;
        var followLinks = true;
        if (engine == "kiln") contentDir = ModFiles.ContentDirectory(rawFolder, out followLinks);

        // Unregistered .kiln archive file on disk (not materialized via ModFiles.Views).
        var archive = engine == "kiln" && followLinks && contentDir.EndsWith(".kiln", StringComparison.OrdinalIgnoreCase) && !Directory.Exists(contentDir);
        if (engine == "shroudtopia" && !File.Exists(Path.Combine(contentDir, file)) &&
            File.Exists(Path.Combine(contentDir, "shroudtopia.json"))) file = "shroudtopia.json";
        return ProbeManifest(contentDir, file, followLinks, archive, known, MaxBytes);
    }

    // The catalog's display name and version use the same disk checks and bounded reads as the details.
    internal static ProbeResult ProbeManifest(string contentDir, string file, bool followLinks, bool archive,
        FileLook? known, int maxBytes, Action<string>? opened = null)
    {
        var path = archive ? contentDir : Path.Combine(contentDir, file);
        var now = DateTime.UtcNow;
        var look = LookAt(contentDir, file, path, followLinks);  // before the read: a change during it is seen at the next look
        if (look is not null && look == known) return new ProbeResult(ProbeStatus.Same, contentDir, file, null, null, null, null, known);
        var read = archive ? ProbeKilnArchive(contentDir, file, maxBytes, opened)
            : ProbeFile(contentDir, file, path, followLinks, maxBytes, opened);
        // What the file system says is not to be trusted about a file that could not be read, one that came or went
        // meanwhile, and one written just now: where times are kept to two seconds, the next write can have the same time.
        var settled = look is not null && read.FailureKind is not (ModAboutFailureKind.Unreadable or ModAboutFailureKind.ChangedWhileReading)
            && (look.Length < 0 ? read.Status == ProbeStatus.Absent
                : read.Status != ProbeStatus.Absent && (now - look.Written).Duration() > CoarseTime);
        return read with { Look = settled ? look : null };
    }

    // The file a manifest is in, without opening it; null when that cannot be asked.
    private static FileLook? LookAt(string contentDir, string file, string path, bool followLinks)
    {
        try
        {
            var info = new FileInfo(path);
            if (info.Exists && (info.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                if (!followLinks) return null;  // refused by the read
                if (info.ResolveLinkTarget(returnFinalTarget: true) is not FileInfo target) return null;
                info = target;
            }
            if (!info.Exists) return new FileLook(contentDir, file, path, -1, default, default, followLinks);
            return new FileLook(contentDir, file, info.FullName, info.Length, info.LastWriteTimeUtc, info.CreationTimeUtc, followLinks);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    private static ProbeResult ProbeFile(string contentDir, string file, string path, bool followLinks, int maxBytes, Action<string>? opened)
    {
        try
        {
            if (!followLinks)
            {
                using var parent = ModFileDirectory.OpenPackage(contentDir, "");
                if (parent is null) return new ProbeResult(ProbeStatus.Absent, contentDir, file, null, null, null, null);
                using var stream = parent.Read(file);
                if (stream is null) return new ProbeResult(ProbeStatus.Absent, contentDir, file, null, null, null, null);
                opened?.Invoke(path);
                return ReadBoundedStream(stream, contentDir, file, maxBytes);
            }

            if (!Directory.Exists(contentDir))
                return new ProbeResult(ProbeStatus.Absent, contentDir, file, null, null, null, null);

            // Shared with a launcher or editor writing it; never more than MaxBytes read, however large the file is or grows meanwhile.
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            opened?.Invoke(path);
            return ReadBoundedStream(fs, contentDir, file, maxBytes);
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            return new ProbeResult(ProbeStatus.Absent, contentDir, file, null, null, null, null);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return new ProbeResult(ProbeStatus.Failed, contentDir, file, null, null, ModAboutFailureKind.Unreadable, e.Message);
        }
    }

    private static ProbeResult ReadBoundedStream(Stream stream, string contentDir, string file, int maxBytes)
    {
        if (stream.CanSeek)
        {
            var expected = stream.Length;
            if (expected > maxBytes)
                return new ProbeResult(ProbeStatus.Failed, contentDir, file, null, null, ModAboutFailureKind.TooLarge, $"{expected} bytes");
            var buffer = new byte[(int)expected + 1];  // one more: detects concurrent growth while reading
            int read = 0, n;
            while (read < buffer.Length && (n = stream.Read(buffer, read, buffer.Length - read)) > 0) read += n;
            if (read != expected)
                return new ProbeResult(ProbeStatus.Failed, contentDir, file, null, null, ModAboutFailureKind.ChangedWhileReading, $"expected {expected}, read {read}");
            var bytes = read == 0 ? Array.Empty<byte>() : buffer.AsSpan(0, read).ToArray();
            return new ProbeResult(ProbeStatus.Ok, contentDir, file, bytes, DigestOf(bytes), null, null);
        }
        var chunks = new MemoryStream();
        var scratch = new byte[8192];
        int total = 0, count;
        while ((count = stream.Read(scratch, 0, scratch.Length)) > 0)
        {
            total += count;
            if (total > maxBytes)
                return new ProbeResult(ProbeStatus.Failed, contentDir, file, null, null, ModAboutFailureKind.TooLarge, $">{maxBytes} bytes");
            chunks.Write(scratch, 0, count);
        }
        var result = chunks.ToArray();
        return new ProbeResult(ProbeStatus.Ok, contentDir, file, result, DigestOf(result), null, null);
    }

    private static ProbeResult ProbeKilnArchive(string archivePath, string file, int maxBytes, Action<string>? opened)
    {
        try
        {
            using var fs = new FileStream(archivePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            opened?.Invoke(archivePath);
            using var zip = new ZipArchive(fs, ZipArchiveMode.Read);
            ZipArchiveEntry? match = null;
            var matches = 0;
            foreach (var entry in zip.Entries)
            {
                var name = entry.FullName.Replace('\\', '/');
                if (name.Equals(file, StringComparison.OrdinalIgnoreCase))
                {
                    matches++;
                    if (name == file) match = entry;
                }
            }
            if (matches > 1)
                return new ProbeResult(ProbeStatus.Failed, archivePath, file, null, null, ModAboutFailureKind.InvalidArchive, "duplicate manifest entry");
            if (match is null)
                return new ProbeResult(ProbeStatus.Failed, archivePath, file, null, null, ModAboutFailureKind.Missing, "missing root manifest in package");
            if (match.Length > maxBytes)
                return new ProbeResult(ProbeStatus.Failed, archivePath, file, null, null, ModAboutFailureKind.TooLarge, $"{match.Length} bytes");
            using var entryStream = match.Open();
            return ReadBoundedStream(entryStream, archivePath, file, maxBytes);
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            return new ProbeResult(ProbeStatus.Absent, archivePath, file, null, null, null, null);
        }
        catch (Exception e) when (e is InvalidDataException or NotSupportedException)
        {
            return new ProbeResult(ProbeStatus.Failed, archivePath, file, null, null, ModAboutFailureKind.InvalidArchive, e.Message);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return new ProbeResult(ProbeStatus.Failed, archivePath, file, null, null, ModAboutFailureKind.Unreadable, e.Message);
        }
    }

    internal static string DigestOf(ReadOnlySpan<byte> bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    /// <summary>Reads one mod's manifest (a worker): <see cref="ModAbout.None"/> when there is none or it cannot be read.</summary>
    public static ModAbout Read(string engine, string folder) =>
        TryRead(engine, folder, out var about, out _) ? about : ModAbout.None;

    /// <summary>Reads one mod's manifest (a worker). Returns true on a valid manifest (or an absent manifest with
    /// <paramref name="failure"/> null); false when the manifest exists or archive is present and failed to read or parse.</summary>
    internal static bool TryRead(string engine, string folder, out ModAbout about, out ModAboutFailure? failure)
    {
        about = ModAbout.None;
        failure = null;
        var probe = ProbeDisk(engine, folder);
        if (probe.Status == ProbeStatus.Absent) return true;
        if (probe.Status == ProbeStatus.Failed)
        {
            failure = new ModAboutFailure(probe.FailureKind ?? ModAboutFailureKind.Unreadable, probe.FileName, false);
            return false;
        }
        if (TryParse(probe.Bytes, out about, out var kind, out _)) return true;
        failure = new ModAboutFailure(kind ?? ModAboutFailureKind.InvalidJson, probe.FileName, false);
        return false;
    }

    /// <summary>A manifest's authors ("authors": a string or a list; else "author") and description, as one plain line each
    /// (control characters out, runs of spaces as one; a description keeps its line breaks), and the mod's own page. None for
    /// anything else.</summary>
    public static ModAbout Parse(ReadOnlySpan<byte> json) =>
        TryParse(json, out var about, out _, out _) ? about : ModAbout.None;

    /// <summary>Parses a manifest's authors, description and page; false when the bytes are not a valid JSON object.</summary>
    internal static bool TryParse(ReadOnlySpan<byte> json, out ModAbout about, out ModAboutFailureKind? failure, out string? detail)
    {
        about = ModAbout.None;
        failure = null;
        detail = null;
        if (json.StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF])) json = json[3..];
        if (json.Length == 0)
        {
            failure = ModAboutFailureKind.InvalidJson;
            detail = "empty manifest";
            return false;
        }
        try
        {
            var reader = new Utf8JsonReader(json, new JsonReaderOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            using var doc = JsonDocument.ParseValue(ref reader);
            if (reader.Read())
            {
                failure = ModAboutFailureKind.InvalidJson;
                detail = "trailing content after JSON object";
                return false;
            }
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                failure = ModAboutFailureKind.NotObject;
                detail = $"root is {root.ValueKind}";
                return false;
            }
            var authors = new List<string>();
            if (root.TryGetProperty("authors", out var list))
            {
                if (list.ValueKind == JsonValueKind.String) authors.Add(list.GetString() ?? "");
                else if (list.ValueKind == JsonValueKind.Array)
                    foreach (var x in list.EnumerateArray())
                        if (x.ValueKind == JsonValueKind.String) authors.Add(x.GetString() ?? "");
            }
            if (authors.Count == 0 && root.TryGetProperty("author", out var one) && one.ValueKind == JsonValueKind.String)
                authors.Add(one.GetString() ?? "");
            var line = Clean(string.Join(", ", authors.Select(a => Clean(a, false, MaxAuthors)).Where(a => a.Length > 0)), false, MaxAuthors);
            var description = root.TryGetProperty("description", out var d) && d.ValueKind == JsonValueKind.String
                ? Clean(d.GetString() ?? "", true, MaxDescription) : "";
            var said = new ModAbout(line, description, ModHomepage.Of(root));
            if (said != ModAbout.None) about = said;
            return true;
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or ArgumentException)
        {
            failure = ModAboutFailureKind.InvalidJson;
            detail = e.Message;
            return false;  // a lone surrogate escape, a broken file
        }
    }

    // Control and format characters out (a direction override would turn the rest of the line, a zero-width one hide
    // text), runs of white space as one space (line breaks kept for a description), at most `max` chars.
    internal static string Clean(string s, bool keepLines, int max)
    {
        var sb = new StringBuilder(Math.Min(s.Length, max + 1));
        var space = false;
        foreach (var c in s)
        {
            if (c == '\n' && keepLines)
            {
                while (sb.Length > 0 && sb[^1] == ' ') sb.Length--;
                if (sb.Length > 0 && !(sb.Length >= 2 && sb[^1] == '\n' && sb[^2] == '\n')) sb.Append('\n');
                space = false;
                continue;
            }
            if (char.IsWhiteSpace(c))
            {
                space = sb.Length > 0 && sb[^1] != '\n';
                continue;
            }
            if (char.IsControl(c) || char.GetUnicodeCategory(c) == UnicodeCategory.Format) continue;
            if (space) sb.Append(' ');
            space = false;
            sb.Append(c);
            if (sb.Length >= max) break;
        }
        var text = sb.ToString().TrimEnd('\n', ' ');
        if (text.Length >= max && char.IsHighSurrogate(text[^1])) text = text[..^1];
        return text;
    }
}
