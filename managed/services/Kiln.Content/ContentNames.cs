// SPDX-License-Identifier: MIT
// kiln.content's new items as a game client's UI needs them (0.2.0-dev.29.15): their name in a language (Kiln.Items'
// Items.DisplayName finds NameOf by reflection) and the UI texture the game draws for them (Kiln.Ui's item icons). Read from
// kiln.content's listing of definitions (definitions(): "displayName", the definition's "texts", "iconGuid", "baseGuid"),
// in the background: an answer never waits for the listing, which takes kiln.content's store lock. One exception: an ask for a
// definition whose listing is older than kiln.content's definitions (definition_version, since 1.0) reads the listing once on the
// asking thread, so an item answers by its definition at once however it was added (NewContent.Define, a registry add, a data
// pack, content sync), and by its new one after a redefinition or a withdrawal. An ask for any other id (a game item, an unknown
// id) never reads there. With an older kiln.content, only an item NewContent.Define registered (Defined) does, as in 33.24.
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
    private static long _defines;        // items registered through NewContent.Define since the start (Defined)
    private static long _listedDefines;  // _defines when the read of the published listing began: older reads never replace it
    // kiln.content's definition version when the read of the published listing began (0: none, or an older kiln.content): older
    // reads never replace it, and a definition's ask reads again when the version has moved past it
    private static ulong _listedVersion;
    // Only for an older kiln.content, without definition_version (33.24's rule): the items NewContent.Define registered since the
    // published listing's read began (id -> its registration's _defines). A miss for one of them reads on the asking thread.
    private static readonly Dictionary<uint, long> Fresh = new();

    /// <summary>NewContent.Define registered the item <paramref name="id"/>: with an older kiln.content, the next miss for it reads the
    /// listing on the asking thread (once), whatever <see cref="Stale"/> says, so the item answers from its definition at once.
    /// (definition_version says the same of every definition.)</summary>
    internal static void Defined(uint id)
    {
        lock (Gate) Fresh[id] = ++_defines;
    }

    // kiln.content's definition_version (since 1.0) for an item id (0: every definition); null with an older kiln.content
    // (header.size smaller) or none. Never under Gate: it is a native call.
    private static unsafe (int Rc, ulong Version)? DefinitionVersion(uint id)
    {
        var t = Content.T;
        if (!ContentNative.HasDefinitionVersion(t)) return null;
        ulong version = 0;
        var rc = t->DefinitionVersion(id, &version);
        return (rc, version);
    }

    // Whether this ask for an item id reads the listing on the asking thread: it is a definition and the published listing is older
    // than the definitions, or the listing still has it and it is none now (taken out). Never for a game item or an unknown id.
    private static bool Outdated(uint id)
    {
        if (DefinitionVersion(id) is not { } now)
            lock (Gate) return Fresh.ContainsKey(id) && !_defs.ContainsKey(id);  // an older kiln.content: as in 33.24
        if (now.Rc == ContentNative.Ok)
            lock (Gate) return now.Version > _listedVersion;
        lock (Gate)
            if (!_defs.ContainsKey(id)) return false;
        return DefinitionsChanged();
    }

    // Whether the definitions changed since the published listing's read began (false with an older kiln.content).
    private static bool DefinitionsChanged()
    {
        if (DefinitionVersion(0) is not { Rc: ContentNative.Ok } all) return false;
        lock (Gate) return all.Version > _listedVersion;
    }

    // Reads the listing on this thread. A background read under way may have begun before the change: this one publishes over it,
    // never the other way round.
    private static void ReadHere()
    {
        bool running;
        lock (Gate)
        {
            running = _reading != null;
            if (!running) _reading = Task.CompletedTask;  // Find/FindNow meanwhile see a read under way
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
    /// answers). A definition whose listing is old is read now (<see cref="Outdated"/>); any other miss reads the listing again in
    /// the background, at most every <see cref="Stale"/>.</summary>
    public static Def? Find(uint id, bool refresh = false)
    {
        if (Outdated(id)) ReadHere();
        lock (Gate)
        {
            _defs.TryGetValue(id, out var d);
            if (d is null || refresh) RefreshIfDue(Stale);
            return d;
        }
    }

    // Gate held. One background read supplies names, icons and live item references.
    private static void RefreshIfDue(long age)
    {
        if (_reading == null && (_readAt == 0 || Clock() - _readAt >= age)) _reading = Task.Run(Read);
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
        if (Outdated(id)) ReadHere();
        Task running;
        // one look under the lock: a read that ended between a miss and a second look would leave no read to wait for
        // and a fresh read time, and the item that read found would be answered as missing
        lock (Gate)
        {
            if (_defs.TryGetValue(id, out var d)) return d;
            if (_reading == null)
            {
                if (_readAt != 0 && Clock() - _readAt < Stale) return null;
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
        // both taken before the listing is read, so a definition made during the read is read again
        var version = DefinitionVersion(0) is { Rc: ContentNative.Ok } all ? all.Version : 0;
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
            // a read that began before a later read's registration or change never replaces that read's listing
            if (from >= _listedDefines && version >= _listedVersion)
            {
                if (next != null) _defs = next;
                _unchanged = json != null && json != _lastListing ? 0 : _unchanged + 1;
                _lastListing = next == null ? null : json;
                _listedDefines = from;  // also when it failed: the misses go back to the background reads and their backoff,
                _listedVersion = version;  // and a version is read once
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
            _unchanged = 0;
            _defines = 0;
            _listedDefines = 0;
            _listedVersion = 0;
            Fresh.Clear();
            ListingOverride = null;
            Clock = () => Environment.TickCount64;
        }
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
            if (Str(e, "kind") != "item" || !Guid.TryParse(Str(e, "guid"), out var guid)) continue;
            var id = NewContent.IdOf(guid);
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
            map[id] = new Def(id, guid, Ref(Str(e, "iconGuid")), Ref(Str(e, "baseGuid")), display is { Length: > 0 } ? display : null, names,
                Str(e, "iconFile") is { Length: > 0 }) { Descriptions = descriptions, RootBase = Hex(Str(e, "rootBase")), RegistryId = registryId, ItemRef = itemRef };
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

    private static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static Guid? Ref(string? text) => Guid.TryParse(text, out var g) && g != Guid.Empty ? g : null;

    private static uint? Hex(string? text) =>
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

    /// <summary>Kiln.Items' items registry names ask this (by reflection, since 0.2.0-dev.32.37) for the item a registry add made
    /// under a mod's Kiln id (<c>"my-mod:frost_lance"</c>): its item id, or null (none, or another thread is reading the listing).
    /// A miss reads the listing again on this thread, at once when the definitions changed since it was read (since 1.0), else at
    /// most every <see cref="Stale"/> (one native copy of the definitions, no waiting on another thread): the registry's DisplayName
    /// of an item added a moment ago is its own at the first ask, not a name made from its id that Kiln.Api would keep for ten
    /// seconds (lane G review, lab run6).</summary>
    internal static uint? ItemOfRegistryId(string kilnId)
    {
        uint? hit;
        lock (Gate) hit = RegistryItem(kilnId);
        if (hit is { } id)
        {
            if (!Outdated(id)) return id;  // else it was redefined or taken out since the listing was read
        }
        else
        {
            var changed = DefinitionsChanged();  // only a name here: any change may have added it
            lock (Gate)
                if (!changed && (_reading != null || (_readAt != 0 && Clock() - _readAt < Stale))) return RegistryItem(kilnId);
        }
        ReadHere();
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
            lock (Gate) _defs.TryGetValue(baseId, out next);  // no read for a game item's id: it is the root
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
