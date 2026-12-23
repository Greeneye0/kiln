// SPDX-License-Identifier: MIT
// Missing content (Forge's "missing registry entries"): every new item a world has seen is recorded in that world's
// WorldData (Kiln.Saves), with the definition needed to rebuild it. At world load, right after the registries are
// ready (before the game reads the save), an item whose mod is gone gets an inert placeholder "[Missing: mod:item]"
// under its own GUID: the same id, the same base and field values (max stack, gear), so saved stacks survive. When
// the mod comes back, its definition takes the id back (kiln.content: state "restored"). Usage and the lab test:
// docs/kiln/services/content.md "Missing content".
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Kiln;

internal static unsafe class MissingContent
{
    internal const string Key = "missing-content";
    /// <summary>Kiln.Saves' bundle of the record.</summary>
    internal const string Scope = "world/" + Id;
    private const string Id = "kiln.content";

    /// <summary>The record kept in the world's WorldData (key "missing-content" of Kiln's own "kiln.content" bundle).</summary>
    public sealed class Record
    {
        public int Format { get; set; } = 1;
        /// <summary>GUID text -> what is needed to rebuild a placeholder.</summary>
        public Dictionary<string, SeenItem> Items { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        /// <summary>When the record was last brought up to date for a save: the items with this <see cref="SeenItem.LastSeen"/>
        /// (or a later one) were defined then. Since 0.2.0-dev.33.23.</summary>
        public DateTime Saved { get; set; }
    }

    public sealed class SeenItem
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public string? Mod { get; set; }
        public string? DisplayName { get; set; }
        /// <summary>The definition as kiln.content normalized it (the data-pack form).</summary>
        public string Definition { get; set; } = "{}";
        public DateTime FirstSeen { get; set; }
        public DateTime LastSeen { get; set; }
    }

    private static ModContext? _ctx;   // Kiln's own data context: WorldData keys belong to "kiln.content"
    private static ulong _owner;
    private static int _lastCount = -1;
    private static string? _world;
    private static bool _stalled;  // the tick's last check for this world failed (logged): retried every ~4 s, not every step
    private static ulong? _seen;  // the definitions' revision the tick's last completed look had
    private static readonly List<string> _placed = new();
    private static EventSubscription? _saving, _loaded;
    private static readonly List<SavedItem> _atLastSave = new();

    /// <summary>An item that was defined at the world's last save, as that save's record has it.</summary>
    /// <param name="DisplayName">What players see it called; null: the record has none.</param>
    /// <param name="Lost">Nobody defines it now, and it got no stand-in before the game read the save: what lay in the
    /// world's chests is gone.</param>
    internal sealed record SavedItem(Guid Guid, string Name, string? Mod, string Definition, string? DisplayName, bool Lost);

    /// <summary>The items of the world's last save, read when its record was opened (GameDataMissing.Placed.cs).</summary>
    internal static IReadOnlyList<SavedItem> AtLastSave => _atLastSave;

    /// <summary>Placeholders registered at the last world load ("mod:item (0x...)").</summary>
    public static IReadOnlyList<string> Placed => _placed;

    private static void Log(LogLevel level, string text) => Backend.Current.Log(0, level, "missing content: " + text);

    private static bool Ensure()
    {
        if (_ctx != null) return true;
        if (!Saves.Available) return false;
        _ctx = HostAccess.CreateContext(new ModInfo(Id, "Kiln content", "4", AppContext.BaseDirectory), 0, AppContext.BaseDirectory);
        try
        {
            _owner = Backend.Current.OwnerCreate("content-missing");
            if (Content.T != null && _owner != 0)
            {
                using var s = new ContentNative.Utf8("missing content");
                Content.T->LabelOwner(_owner, s.Str);
            }
        }
        catch (Exception e)
        {
            Log(LogLevel.Warn, $"no owner for placeholders: {e.Message}");
        }
        AsKiln(() => _saving ??= Events.On<WorldSavingEvent>(_ => Snapshot(), EventPriority.Lowest));
        AsKiln(() => _loaded ??= Events.On<WorldLoadedEvent>(_ => OnWorldLoaded(), EventPriority.Highest));
        MissingStandIns.Listen();
        return true;
    }

    internal static void ResetForTests()
    {
        _saving?.Dispose();
        _loaded?.Dispose();
        _saving = _loaded = null;
        _ctx = null;
        _owner = 0;
        _lastCount = -1;
        _world = null;
        _stalled = false;
        _seen = null;
        _placed.Clear();
        _atLastSave.Clear();
        MissingStandIns.ResetForTests();
    }

    /// <summary>The save the game is about to read (MissingStandIns): a stand-in for every recorded item that nothing defines
    /// and has none yet, before the game reads the chests.</summary>
    internal static void BeforeLoad(Record rec)
    {
        if (!NewContent.Available || !Ensure()) return;
        var have = new HashSet<Guid>(NewContent.Definitions().Where(d => d.Kind == ContentKind.Items && d.State != "orphaned").Select(d => d.Guid));
        var before = _placed.Count;
        var places = new List<string>();
        foreach (var (g, seen) in rec.Items)
        {
            if (!Guid.TryParse(g, out var guid) || have.Contains(guid)) continue;
            if (Place(guid, seen) && GameDataMissing.PlacedEntity(seen.Definition) is not null)
                places.Add(GameDataMissing.Friendly(seen.DisplayName, seen.Mod, seen.Name));
        }
        if (_placed.Count > before) Log(LogLevel.Warn, StandInText(_placed.GetRange(before, _placed.Count - before), places, late: false));
    }

    /// <summary>The game has loaded the world: a hosted world's record can be read only now, so stand-ins placed here come
    /// after the game has read its chests (<see cref="SavedItem.Lost"/>).</summary>
    internal static void WorldLoaded()
    {
        if (!Ensure()) return;
        if (Kiln.Client.IsClient) _world = null;  // a hosted world's record opens with every load, the same world's again too
        OnWorldLoaded();
    }

    private static void OnWorldLoaded()
    {
        try
        {
            if (_ctx is null || !HasServerWorld || !Content.Ready || !Saves.WorldDataReady) return;
            if (Saves.WorldId is not null && Saves.WorldId != _world) OnReady(false, late: true);
        }
        catch (Exception e) { Log(LogLevel.Warn, $"world load placeholder check failed: {e.Message}"); }
    }

    private static void Snapshot()
    {
        try
        {
            if (_ctx is null || !HasServerWorld || !Saves.WorldDataReady || Saves.WorldId != _world) return;
            Update(AsKiln(() => WorldData.Get<Record>(Key)), NewContent.Definitions(), saving: true);
        }
        catch (Exception e) { Log(LogLevel.Warn, $"save record update failed: {e.Message}"); }
    }

    /// <summary>Runs <paramref name="fn"/> with WorldData scoped to Kiln's own bundle (tick thread).</summary>
    private static T AsKiln<T>(Func<T> fn)
    {
        var prev = ModAttribution.Capture();
        prev.SwitchTo(_ctx);
        try
        {
            return fn();
        }
        finally
        {
            prev.Restore();
        }
    }

    private static bool HasServerWorld => !Kiln.Client.IsClient || Kiln.Client.IsHosting;

    /// <summary>The registries were (re)applied. World load: placeholders for recorded items that nobody defines, then
    /// the record is brought up to date. Native ready callback (world thread), before mods' OnReady handlers.</summary>
    /// <param name="late">The game has loaded the world already.</param>
    internal static void OnReady(bool reload, bool late = false)
    {
        try
        {
            if (!NewContent.Available || !HasServerWorld || !Ensure()) return;
            var world = Saves.WorldId;
            var rec = AsKiln(() => WorldData.Get<Record>(Key));
            var defs = NewContent.Definitions();
            if (!reload || world != _world)
            {
                _world = world;
                _stalled = false;
                _seen = null;
                _placed.Clear();
                _atLastSave.Clear();
                // a record of before 0.2.0-dev.33.23 has no time of its save: its items of then share the newest time in it
                var saved = rec.Saved != default || rec.Items.Count == 0 ? rec.Saved : rec.Items.Values.Max(i => i.LastSeen);
                void Keep(Guid g, SeenItem i, bool lost)
                {
                    if (i.LastSeen >= saved) _atLastSave.Add(new SavedItem(g, i.Name, i.Mod, i.Definition, i.DisplayName, lost));
                }
                var defined = new HashSet<Guid>(defs.Where(d => d.Kind == ContentKind.Items && d.State != "orphaned" && !d.IsPlaceholder).Select(d => d.Guid));
                var have = new HashSet<Guid>(defs.Where(d => d.Kind == ContentKind.Items).Select(d => d.Guid));
                var places = new List<string>();  // the stand-ins of items that place something in the world
                var standing = 0;                 // stand-ins there already: a hosted world's, placed before its load
                foreach (var (g, seen) in rec.Items)
                {
                    if (!Guid.TryParse(g, out var guid)) continue;
                    var standsIn = !defined.Contains(guid) && have.Contains(guid) && defs.Any(d => d.Guid == guid && d.IsPlaceholder && d.State != "orphaned");
                    if (defined.Contains(guid) || standsIn)
                    {
                        if (standsIn) standing++;
                        Keep(guid, seen, lost: false);
                        continue;
                    }
                    var standIn = Place(guid, seen);
                    Keep(guid, seen, lost: !standIn || late);
                    if (standIn && GameDataMissing.PlacedEntity(seen.Definition) is not null) places.Add(GameDataMissing.Friendly(seen.DisplayName, seen.Mod, seen.Name));
                }
                if (_placed.Count > 0)
                    Log(LogLevel.Warn, StandInText(_placed, places, late));
                else if (rec.Items.Count > 0 && standing == 0)
                    Log(LogLevel.Info, $"world {world}: {rec.Items.Count} new item(s) recorded, all defined");
                defs = NewContent.Definitions();
            }
            Update(rec, defs);
        }
        catch (Exception e)
        {
            Log(LogLevel.Error, $"failed: {e}");
        }
    }

    /// <summary>What a stand-in keeps, and what not: an item's says nothing about the things placed in the world from it.</summary>
    internal static string StandInText(IReadOnlyList<string> standIns, IReadOnlyCollection<string> places, bool late)
    {
        var text = $"{standIns.Count} item(s) that nothing defines in this start have a stand-in, \"[Missing: ...]\": " +
                   (late ? "stacks of them in bags stay, but stacks in this hosted world's chests may be gone from it (the game read the chests before the stand-ins were there)"
                         : "stacks of them in bags and chests stay") + $": {string.Join(", ", standIns)}";
        return places.Count == 0 ? text : text + $". For what was placed in the world from {GameDataMissing.Names([.. places])}, see the \"missing gamedata\" " +
                                                 "lines of the world's load: what of it stays, what does not, and where the world is copied";
    }

    /// <summary>Every ~4 s: items registered since (a hot-loaded mod, a pack) join the record. While a hosted world
    /// still waits for its world id, checks every step once its data reads (one status read a step before that) so
    /// placeholders register before the local character joins; a check that threw goes back to the ~4 s pace.</summary>
    internal static void Tick(ulong step)
    {
        if (_ctx == null || !HasServerWorld) return;
        var due = step % 100 == 17;
        try
        {
            if (!due && (_world != null || _stalled || !Saves.WorldDataReady)) return;
            if (!Content.Ready) return;
            if (Saves.WorldId != _world)
            {
                // a hosted world's registries come up before the game loads it: now its own record is there
                if (Saves.WorldDataReady && Saves.WorldId is { } id)
                {
                    OnReady(false, late: true);
                    _stalled = _world != id;  // it failed (logged): tried again at the ~4 s pace, not every step
                }
                return;
            }
            if (_world == null || !due || !NewContent.DefinitionsMoved(_seen, out var now)) return;
            var defs = NewContent.Definitions();
            var n = defs.Count(d => d.Kind == ContentKind.Items && d.Worlds.Contains("server") && !d.IsPlaceholder);
            if (n != _lastCount) Update(AsKiln(() => WorldData.Get<Record>(Key)), defs);
            _seen = now;  // after the record has them: a failed update is tried again
        }
        catch (Exception e)
        {
            Log(LogLevel.Warn, $"record update failed: {e.Message}");
        }
    }

    private static void Update(Record rec, IReadOnlyList<ContentDefinition> defs, bool saving = false)
    {
        var now = DateTime.UtcNow;
        if (saving) rec.Saved = now;
        var added = 0;
        var items = defs.Where(d => d.Kind == ContentKind.Items && d.Worlds.Contains("server") && !d.IsPlaceholder && d.DefinitionJson != null).ToList();
        foreach (var d in items)
        {
            var key = d.Guid.ToString("D");
            if (!rec.Items.TryGetValue(key, out var s))
            {
                rec.Items[key] = s = new SeenItem { FirstSeen = now };
                added++;
            }
            s.Id = $"0x{d.Id:x8}";
            s.Name = d.Name;
            s.Mod = d.Mod;
            s.Definition = d.DefinitionJson!;
            s.DisplayName = DisplayOf(d.DefinitionJson!);
            s.LastSeen = now;
        }
        // a stand-in that was there before the game read the save kept its stacks: they are in this save too
        if (saving)
            foreach (var i in _atLastSave)
                if (!i.Lost && rec.Items.TryGetValue(i.Guid.ToString("D"), out var kept)) kept.LastSeen = now;
        _lastCount = items.Count;
        if (added > 0) Log(LogLevel.Info, $"world {_world}: {added} new item(s) recorded ({rec.Items.Count} in all): their stacks get a stand-in if their mod goes away");
    }

    internal static string? DisplayOf(string json)
    {
        try
        {
            var o = JsonNode.Parse(json) as JsonObject;
            return (string?)o?["displayName"] ?? (string?)o?["texts"]?["en"]?["name"] ?? (string?)o?["texts"]?["*"]?["name"];
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>An inert placeholder: the recorded base and field values (so stacks, gear and max stack stay valid) and
    /// the recorded references (it looks the same), no loot / drops / knowledge, no recipes, a "[Missing: ...]" name.</summary>
    /// <returns>False: it got none.</returns>
    private static bool Place(Guid guid, SeenItem seen)
    {
        JsonObject body;
        try
        {
            body = JsonNode.Parse(seen.Definition) as JsonObject ?? throw new JsonException("not an object");
        }
        catch (JsonException e)
        {
            Log(LogLevel.Warn, $"{seen.Name} ({guid}): the recorded definition is unreadable ({e.Message}); its stacks are lost at load");
            return false;
        }
        var ph = Placeholder(guid, seen, body);
        var label = (string?)body["registryId"] ?? $"{seen.Mod ?? "?"}:{seen.Name}";
        try
        {
            var d = NewContent.Define(ContentKind.Items, ph, _owner);
            _placed.Add($"{label} (0x{d.Id:x8})");
            return true;
        }
        catch (Exception e)
        {
            Log(LogLevel.Warn, $"{label} ({guid}): no placeholder: {e.Message}");
            return false;
        }
    }

    internal static JsonObject Placeholder(Guid guid, SeenItem seen, JsonObject body)
    {
        var mod = seen.Mod ?? "?";
        var label = (string?)body["registryId"] ?? $"{mod}:{seen.Name}";
        var ph = new JsonObject
        {
            ["guid"] = guid.ToString("D"),
            ["name"] = seen.Name,
            ["base"] = body["base"]?.DeepClone(),
            ["displayName"] = $"[Missing: {label}]",
            ["description"] = $"This item ({seen.DisplayName ?? seen.Name}) comes from the mod \"{mod}\", which is not installed. " +
                              "It is kept so that nothing is lost: install the mod again and it is back.",
            ["placeholder"] = new JsonObject { ["mod"] = mod, ["item"] = seen.Name, ["displayName"] = seen.DisplayName },
        };
        foreach (var k in new[] { "fields", "model", "visual", "perks", "weaponType", "impact", "program", "animation", "collectionModel", "iconModel", "refs", "registryId", "registryKind", "registryFields" })
            if (body[k] is { } v) ph[k] = v.DeepClone();
        if (SharedIcons.WithoutFile(body) is { } icon) ph["icon"] = icon;  // the PNG went with its mod
        return ph;
    }
}
