// SPDX-License-Identifier: MIT
// kiln.content's new items as a game client's UI needs them (0.2.0-dev.29.15): their name in a language (Kiln.Items'
// Items.DisplayName finds NameOf by reflection) and the UI texture the game draws for them (Kiln.Ui's item icons).
// Since 1.0 each item is asked of kiln.content by itself (ItemDefinitions): right at the first ask and after every change, on any
// thread, never waiting and never reading the other items. The listing below then only serves the live item references (ItemRefOf,
// in the background), and everything with an older kiln.content, as in 33.24: read from
// kiln.content's listing of definitions (definitions(): "displayName", the definition's "texts", "iconGuid", "baseGuid"),
// in the background: an answer never waits for the listing, which takes kiln.content's store lock. One exception (33.24): a miss
// for an item registered since the listing was read (NewContent.Define -> Defined) reads the listing once on the asking thread, so
// the item's name and description answer from its definition at once (Items.DisplayNameIn / DescriptionIn were null until a later
// background read, which looked like "until the world runs"). A miss for any other id never reads there.
using System.Text.Json;

namespace Kiln;

internal static class ContentNames
{
    /// <summary>One new item: its GUID, the UI texture the game looks its icon up under while kiln.assets serves no icon of
    /// its own (its base item's, or its "icon" item's; null until it is in a world), the item it was cloned from, its
    /// display name, and its names per language as the definition gives them.</summary>
    internal sealed record Def(uint Id, Guid Guid, Guid? IconGuid, Guid? BaseGuid, string? DisplayName,
        IReadOnlyDictionary<string, string> Names, bool HasIconFile)
    {
        /// <summary>Its descriptions per language as the definition gives them (since 0.2.0-dev.31.13): the texts' and, as
        /// <c>"*"</c>, the definition's own <c>description</c>. An empty one is "no description" (not the base item's).</summary>
        public IReadOnlyDictionary<string, string> Descriptions { get; init; } = new Dictionary<string, string>();

        /// <summary>The Kiln id a registry add gave it (its definition's <c>"registryId"</c>, since 0.2.0-dev.32.37); null for an
        /// item an older API defined.</summary>
        public string? RegistryId { get; init; }

        /// <summary>The mod that defined it, and the internal name it gave it (since 1.0: ItemsCalled); null when the definition
        /// here doesn't say.</summary>
        public string? Mod { get; init; }

        /// <inheritdoc cref="Mod"/>
        public string? Name { get; init; }

        /// <summary>The items registry ref for a live cost, including entries adopted from older front-ends.</summary>
        public string? ItemRef { get; init; }

        /// <summary>The game item at the end of its BaseOn chain as kiln.content recorded it when it built the item
        /// ("rootBase", since 0.2.0-dev.32.9: the client hooks on the game's shown-item swap decide by it); null until then.</summary>
        public uint? RootBase { get; init; }
    }

    private static readonly object Gate = new();
    private static Dictionary<uint, Def> _defs = new();
    private static long _readAt;      // Environment.TickCount64 of the last read, 0: never
    private static Task? _reading;
    private static string? _lastListing;
    private static int _unchanged;    // reads in a row that found the same listing (or none)
    private static bool _moved;       // a definition changed since the last read began (Moved)
    private static long _defines;        // items registered through NewContent.Define since the start (Defined)
    private static ulong _listingChanges;  // the published listings that differed from the one before
    private static long _listedDefines;  // _defines when the read of the published listing began: older reads never replace it
    // the items registered since the published listing's read began (id -> its registration's _defines): only a miss for one of them
    // reads on the asking thread; a miss for any other id (a game item, an unknown id) keeps to the background reads, never waits
    private static readonly Dictionary<uint, long> Fresh = new();

    /// <summary>NewContent.Define registered the item <paramref name="id"/>: the next miss for it reads the listing on the asking thread
    /// (once), whatever <see cref="Stale"/> says, so the item answers from its definition at once.</summary>
    internal static void Defined(uint id)
    {
        if (ItemDefinitions.On) return;  // kiln.content tells of every definition itself
        lock (Gate) Fresh[id] = ++_defines;
    }

    /// <summary>The list of definitions changed: a stand-in shows in an item's place, or the item is itself again. The next ask for a
    /// name reads it again in the background, also when it has an answer: that one can be the other's name.</summary>
    internal static void Moved()
    {
        lock (Gate) _moved = true;
    }

    /// <summary>How long a miss waits before the listing is read again: 2 s after a read that found something new, then
    /// twice as long after each read that found the same listing (an id that is no new item: a game item drawn or named, an
    /// unknown id), at most 2 minutes. A changed listing starts over at 2 s.</summary>
    internal static long Stale => 2000 + RetryDelay.Of(_unchanged, 2000, 118_000);

    /// <summary>Tests: the listing to read instead of kiln.content's (null: kiln.content's).</summary>
    internal static Func<string?>? ListingOverride;

    /// <summary>Tests: the clock (Environment.TickCount64).</summary>
    internal static Func<long> Clock = () => Environment.TickCount64;

    /// <summary>The definition of a new item with this id, or null (none, or the listing is being read: asked again, it
    /// answers). A miss reads the listing again in the background, at most every <see cref="Stale"/>. Since 1.0
    /// <see cref="ItemDefinitions"/> answers, with no listing at all.</summary>
    public static Def? Find(uint id, bool refresh = false)
    {
        if (ItemDefinitions.On) return ItemDefinitions.Find(id);
        bool running;
        lock (Gate)
        {
            _defs.TryGetValue(id, out var d);
            if (d is not null || !Fresh.ContainsKey(id))
            {
                if (d is not null && _moved) RefreshIfDue(0);
                else if (d is null || refresh) RefreshIfDue(Stale);
                return d;
            }
            // a miss for an item registered since the listing was read: read now, on this thread (a background read under way may
            // have begun before the registration; this one publishes over it, never the other way round)
            running = _reading != null;
            if (!running) _reading = Task.CompletedTask;
        }
        try
        {
            ReadListing(clearReading: !running);
        }
        finally
        {
            if (!running)
                lock (Gate)
                    if (ReferenceEquals(_reading, Task.CompletedTask)) _reading = null;
        }
        lock (Gate) return _defs.GetValueOrDefault(id);
    }

    // Gate held. One background read supplies names, icons and live item references.
    private static void RefreshIfDue(long age)
    {
        if (_reading != null || (_readAt != 0 && Clock() - _readAt < age)) return;
        _moved = false;
        _reading = Task.Run(Read);
    }

    /// <summary>The last successful listing's live reference for this item. A failed read leaves names usable
    /// for display, but invalidates references until the next good listing.</summary>
    internal static string? ItemRefOf(uint id, Guid guid, long refreshMs)
    {
        lock (Gate)
        {
            RefreshIfDue(Math.Min(Stale, refreshMs));
            return _lastListing is not null && _defs.TryGetValue(id, out var d) && d.Guid == guid ? d.ItemRef : null;
        }
    }

    /// <summary><see cref="Find"/> for a worker thread that may wait: a miss reads the listing now (at most every
    /// <see cref="Stale"/>) and looks again.</summary>
    public static Def? FindNow(uint id)
    {
        if (ItemDefinitions.On) return ItemDefinitions.Find(id);
        Task running;
        // one look under the lock: a read that ended between a miss and a second look would leave no read to wait for
        // and a fresh read time, and the item that read found would be answered as missing
        lock (Gate)
        {
            if (_defs.TryGetValue(id, out var d)) return d;
            if (_reading == null)
            {
                if (_readAt != 0 && Clock() - _readAt < Stale && !Fresh.ContainsKey(id)) return null;
                _reading = Task.Run(Read);
            }
            running = _reading;
        }
        running.Wait(TimeSpan.FromSeconds(5));
        lock (Gate) return _defs.GetValueOrDefault(id);
    }

    /// <summary>Reads the listing now (a worker thread; tests).</summary>
    internal static void Read() => ReadListing(clearReading: true);

    // clearReading: this read is the one _reading names (the background read, or a reader that marked it); false: another read
    // runs beside it and keeps its mark
    private static void ReadListing(bool clearReading)
    {
        long from;
        lock (Gate) from = _defines;
        Dictionary<uint, Def>? next = null;
        string? json = null;
        try
        {
            json = ListingOverride is { } o ? o() : NewContent.Available ? NewContent.DefinitionsJson() : null;
            if (json != null) next = Parse(json);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            Backend.Current.Log(0, LogLevel.Debug, $"Kiln.Content: new items' names and icons: the listing could not be read: {e.Message}");
        }
        lock (Gate)
        {
            // a read that began before a later read's registration never replaces that read's listing
            if (from >= _listedDefines)
            {
                if (next != null) _defs = next;
                if (next != null && json != _lastListing) _listingChanges++;
                _unchanged = json != null && json != _lastListing ? 0 : _unchanged + 1;
                _lastListing = next == null ? null : json;
                _listedDefines = from;  // also when it failed: the misses go back to the background reads and their backoff
                if (Fresh.Count > 0)
                    foreach (var (id, at) in Fresh.ToArray())
                        if (at <= from) Fresh.Remove(id);  // in this listing (registered before its read began)
            }
            _readAt = Clock();
            if (clearReading) _reading = null;
        }
    }

    internal static void ResetForTests()
    {
        Task? running;
        lock (Gate) running = _reading;
        running?.Wait(TimeSpan.FromSeconds(10));  // it would end inside the next test otherwise
        lock (Gate)
        {
            _defs = new();
            _readAt = 0;
            _reading = null;
            _lastListing = null;
            _listingChanges = 0;
            _unchanged = 0;
            _moved = false;
            _defines = 0;
            _listedDefines = 0;
            Fresh.Clear();
            ListingOverride = null;
            Clock = () => Environment.TickCount64;
        }
        ItemDefinitions.ResetForTests();
    }

    /// <summary>The items of a definitions() listing.</summary>
    internal static Dictionary<uint, Def> Parse(string json)
    {
        var map = new Dictionary<uint, Def>();
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Array) return map;
        var taken = new HashSet<string>(StringComparer.Ordinal);
        var adopted = new List<(uint Id, string Name, bool Registered)>();
        foreach (var e in doc.RootElement.EnumerateArray())
        {
            if (ParseItem(e) is not { } item) continue;
            var (id, registryId) = (item.Id, item.RegistryId);
            string? itemRef = null;
            var state = Str(e, "state");
            if ((state is "registered" or "pending" or "error") && !(e.TryGetProperty("placeholder", out var ph) && ph.ValueKind == JsonValueKind.True)
                && Str(e, "mod") is { Length: > 0 } mod && Str(e, "name") is { } name)
            {
                if (registryId != null)
                {
                    if (registryId.StartsWith(mod + ":", StringComparison.OrdinalIgnoreCase) && taken.Add(registryId) && state == "registered")
                        itemRef = registryId;
                }
                else if (Str(e, "owner") != "server sync" && ItemRegistryNames.ModRef(mod, name) is { } legacy)
                    adopted.Add((id, legacy, state == "registered"));
            }
            map[id] = item with { ItemRef = itemRef };
        }
        // registry_entries_adopt reserves every explicit id first, then nc_front_end_entries walks the same store order.
        // Reserve names even before an item registers in a world. Only registered items supply cost references.
        foreach (var (id, name, registered) in adopted)
        {
            var d = map[id];
            var itemRef = taken.Add(name) ? name : name + "-" + d.Guid.ToString("N")[..8];
            if ((itemRef == name || taken.Add(itemRef)) && registered) map[id] = d with { ItemRef = itemRef };
        }
        return map;
    }

    /// <summary>One item as definitions() and item_definitions() give it, without its live reference; null for anything
    /// else.</summary>
    internal static Def? ParseItem(JsonElement e)
    {
        if (Str(e, "kind") != "item" || !Guid.TryParse(Str(e, "guid"), out var guid)) return null;
        var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var descriptions = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string? display = Str(e, "displayName"), registryId = null;
        if (e.TryGetProperty("definition", out var body) && body.ValueKind == JsonValueKind.Object)
        {
            display ??= Str(body, "displayName");
            if (Str(body, "registryKind") is "items" or null) registryId = Str(body, "registryId");
            if (Str(body, "description") is { } all) descriptions["*"] = all;
            if (body.TryGetProperty("texts", out var texts) && texts.ValueKind == JsonValueKind.Object)
                foreach (var t in texts.EnumerateObject())
                {
                    if (t.Value.ValueKind != JsonValueKind.Object) continue;
                    if (Str(t.Value, "name") is { Length: > 0 } n) names[t.Name.Trim()] = n;
                    if (Str(t.Value, "description") is { } d) descriptions[t.Name.Trim()] = d;
                }
        }
        return new Def(NewContent.IdOf(guid), guid, Ref(Str(e, "iconGuid")), Ref(Str(e, "baseGuid")), display is { Length: > 0 } ? display : null, names,
            Str(e, "iconFile") is { Length: > 0 }) { Descriptions = descriptions, RootBase = Hex(Str(e, "rootBase")), RegistryId = registryId,
            Mod = Str(e, "mod") is { Length: > 0 } mod ? mod : null, Name = Str(e, "name") is { Length: > 0 } own ? own : null };
    }

    private static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static Guid? Ref(string? text) => Guid.TryParse(text, out var g) && g != Guid.Empty ? g : null;

    internal static uint? Hex(string? text) =>
        text is { Length: > 2 } && text.StartsWith("0x", StringComparison.OrdinalIgnoreCase) &&
        uint.TryParse(text.AsSpan(2), System.Globalization.NumberStyles.HexNumber, null, out var v) && v != 0 ? v : null;

    /// <summary>A definition's name for a game language ("de-de"): that language, its primary language ("de"), every language
    /// ("*"), English ("en", "en-us"), then the display name; null when the definition names none (the item keeps its base
    /// item's name then).</summary>
    internal static string? NameFor(Def d, string language)
    {
        var lang = (language ?? "").Trim().Replace('_', '-').ToLowerInvariant();
        var dash = lang.IndexOf('-');
        foreach (var key in new[] { lang, dash > 0 ? lang[..dash] : "", "*", "en", "en-us" })
            if (key.Length > 0 && d.Names.TryGetValue(key, out var n)) return n;
        return d.DisplayName;
    }

    /// <summary>A definition's description for a game language, in <see cref="NameFor"/>'s order (that language, its primary
    /// language, <c>"*"</c>, English): the text, <c>""</c> for "no description", or null when the definition gives none (the
    /// item keeps its base item's then). Since 0.2.0-dev.31.13.</summary>
    internal static string? DescriptionFor(Def d, string language)
    {
        var lang = (language ?? "").Trim().Replace('_', '-').ToLowerInvariant();
        var dash = lang.IndexOf('-');
        foreach (var key in new[] { lang, dash > 0 ? lang[..dash] : "", "*", "en", "en-us" })
            if (key.Length > 0 && d.Descriptions.TryGetValue(key, out var text)) return text;
        return null;
    }

    /// <summary>Kiln.Items' <c>Items.Description</c> asks this (by reflection) for a new item's description: its definition's,
    /// else its base item's in the same language. Null: none, or no new item (yet) by this id. Since 0.2.0-dev.31.13.</summary>
    internal static string? DescriptionOf(uint id, string language)
    {
        if (Find(id) is not { } d) return null;
        if (DescriptionFor(d, language) is { } text) return text.Trim() is { Length: > 0 } t ? t : null;
        if (d.BaseGuid is not { } b || _depth > 4) return null;
        _depth++;
        try
        {
            return Items.DescriptionCore(new ItemId(NewContent.IdOf(b)), language, edited: false);
        }
        finally
        {
            _depth--;
        }
    }

    [ThreadStatic] private static int _depth;

    /// <summary>Kiln.Items' ShownItems asks this (by reflection, since 0.2.0-dev.32.1) for a new item's GUID: the GUID of its
    /// ItemInfo resource, whose flags say what a slot holding it shows on a client that joined another's world. Null: no new
    /// item (yet) by this id. Never waits (a miss reads the listing again in the background, as <see cref="Find"/>).</summary>
    internal static Guid? GuidOf(uint id) => Find(id)?.Guid;

    /// <summary>Kiln.Items' ItemMatcher asks this (by reflection, since 1.0): the internal name of a new item, or null.</summary>
    internal static string? InternalNameOf(uint id) => Find(id)?.Name;

    /// <summary>Kiln.Items' ItemClassReads asks this (by reflection, since 1.0): a new item's id in the items registry, or null.</summary>
    internal static string? RegistryIdOf(uint id) =>
        Find(id) is not { } d ? null : d.RegistryId ?? (d is { Mod: { } mod, Name: { } name } ? ItemRegistryNames.ModRef(mod, name) : null);

    /// <summary>Kiln.Items' ItemMatcher asks this (by reflection, since 1.0): a number that moves when <see cref="ItemsCalled"/> may
    /// answer differently. Any thread; never waits.</summary>
    internal static ulong Changes()
    {
        if (ItemDefinitions.On) return ItemDefinitions.Changes();
        lock (Gate)
        {
            RefreshIfDue(Stale);
            return _listingChanges;
        }
    }

    /// <summary>Kiln.Items' ItemMatcher asks this (by reflection, since 1.0): the new items called <paramref name="text"/>, capitals
    /// ignored. <paramref name="shown"/> false: by the names their mods gave them (the internal name with or without the mod's id in
    /// front, <c>mod:name</c>); true: by the names players see (their text here, the English one, the definition's
    /// <c>displayName</c>; the base item's for one without any). Any thread; never waits.</summary>
    internal static uint[] ItemsCalled(string text, bool shown)
    {
        IEnumerable<Def> all;
        if (ItemDefinitions.On) all = ItemDefinitions.All();
        else
            lock (Gate) all = [.. _defs.Values];
        var language = shown ? GameNames.Language : "";
        return [.. all.Where(d => shown ? IsShownAs(d, text, language) : IsCalled(d, text)).Select(static d => d.Id).Distinct().Order()];
    }

    /// <summary>The names a mod gave its item (pure; host-tested).</summary>
    internal static bool IsCalled(Def d, string text)
    {
        if (Same(d.Name, text) || Same(d.RegistryId, text)) return true;
        if (text.Contains(':')) return d is { Mod: { } mod, Name: { } name } && Same(ItemRegistryNames.ModRef(mod, name), text);
        return Same(After(d.RegistryId, d.RegistryId?.IndexOf(':') ?? -1), text) ||
               (d is { Mod: { } m, Name: { } n } && n.StartsWith(m + ".", StringComparison.OrdinalIgnoreCase) && Same(After(n, m.Length), text));
    }

    private static bool IsShownAs(Def d, string text, string language) =>
        NameFor(d, language) is { } name
            ? Same(name, text) || Same(NameFor(d, "en-us"), text) || Same(d.DisplayName, text)
            : Same(Items.DisplayName(new ItemId(d.Id)), text);

    private static bool Same(string? name, string text) => name is not null && name.Equals(text, StringComparison.OrdinalIgnoreCase);

    private static string? After(string? text, int at) => text is not null && at >= 0 ? text[(at + 1)..] : null;

    /// <summary>Kiln.Items' items registry names ask this (by reflection, since 0.2.0-dev.32.37) for the item a registry add made
    /// under a mod's Kiln id (<c>"my-mod:frost_lance"</c>): its item id, or null (none, or another thread is reading the listing).
    /// A miss reads the listing again on this thread, at most every <see cref="Stale"/> (one native copy of the definitions, no
    /// waiting on another thread): the registry's DisplayName of an item added a moment ago is its own at the first ask, not a
    /// name made from its id that Kiln.Api would keep for ten seconds (lane G review, lab run6). Since 1.0
    /// <see cref="ItemDefinitions"/> answers: a miss copies what changed since the last one, never the listing.</summary>
    internal static uint? ItemOfRegistryId(string kilnId)
    {
        if (ItemDefinitions.On) return ItemDefinitions.ItemOf(kilnId);
        lock (Gate)
        {
            if (RegistryItem(kilnId) is { } hit) return hit;
            if (_reading != null || (_readAt != 0 && Clock() - _readAt < Stale)) return null;
            _reading = Task.CompletedTask;  // this thread reads (Read clears it); Find/FindNow meanwhile see a read under way
        }
        try
        {
            Read();
        }
        finally
        {
            lock (Gate)
                if (ReferenceEquals(_reading, Task.CompletedTask)) _reading = null;
        }
        lock (Gate) return RegistryItem(kilnId);
    }

    private static uint? RegistryItem(string kilnId)  // Gate held
    {
        foreach (var d in _defs.Values)
            if (d.RegistryId == kilnId) return d.Id;
        return null;
    }

    /// <summary>Kiln.Items' ShownItems asks this (by reflection, since 0.2.0-dev.32.9) for a new item's root base: the game item at
    /// the end of its BaseOn chain, as kiln.content records it for the game's shown-item swap ("rootBase",
    /// native/services/content/shown_self.h), else through the "baseGuid" of the new items it copies. Null: no new item (yet) by
    /// this id, or its base not known yet. Never waits.</summary>
    internal static uint? RootBaseOf(uint id)
    {
        // The listing can precede construction, and a reload can change the root of an already cached definition. Unlike
        // immutable resource names, this metadata must refresh on a hit too (in the background, with the usual backoff).
        var d = Find(id, refresh: true);
        if (d?.RootBase is { } recorded) return recorded;  // kiln.content's own record, what its client hooks decide by
        if (d?.BaseGuid is not { } b) return null;
        for (var depth = 0; depth < 16; depth++)
        {
            var baseId = NewContent.IdOf(b);
            Def? next;
            if (ItemDefinitions.On) next = ItemDefinitions.Find(baseId);
            else lock (Gate) _defs.TryGetValue(baseId, out next);  // no read for a game item's id: it is the root
            if (next is null) return baseId;
            if (next.RootBase is { } r) return r;
            if (next.BaseGuid is not { } nb) return null;
            b = nb;
        }
        return null;
    }

    /// <summary>Kiln.Items' <c>Items.DisplayName</c> asks this (by reflection) for a new item's name: its definition's, else its
    /// base item's (a new item keeps the base's texts where its definition gives none). Null: no new item (yet) by this id.</summary>
    internal static string? NameOf(uint id, string language)
    {
        if (Find(id) is not { } d) return null;
        if (NameFor(d, language) is { } n) return n;
        if (d.BaseGuid is not { } b || _depth > 4) return null;
        _depth++;
        try
        {
            return Items.DisplayName(new ItemId(NewContent.IdOf(b)));
        }
        finally
        {
            _depth--;
        }
    }
}
