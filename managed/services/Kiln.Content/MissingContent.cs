// SPDX-License-Identifier: MIT
// Missing content (Forge's "missing registry entries"): every new item a world has seen is recorded in that world's
// WorldData (Kiln.Saves), with the definition needed to rebuild it. At world load, right after the registries are
// ready (before the game reads the save), an item whose mod is gone gets an inert placeholder "[Missing: mod:item]"
// under its own GUID: the same id, the same base and field values (max stack, gear), so saved stacks survive. When
// the mod comes back, its definition takes the id back (kiln.content: state "restored"). An item whose mod is here but which
// the world refused (a wrong value in its pack) is kept the same way; kiln.content keeps both, and every world tries the item
// itself first. A world hosted in the game client
// opens its record only after the game has read it, so a client also reads the records of all its local worlds ahead of
// that (InMenu, AsHostedWorldComesUp). Usage and the lab test: docs/kiln/services/content.md "Missing content".
using System.Diagnostics;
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
    private static readonly TimeSpan MenuSlice = TimeSpan.FromMilliseconds(4);
    private static Task<LocalItems>? _reading;  // the menu's look at the local worlds
    private static Queue<(Guid Guid, SeenItem Item)>? _due;  // what of it still gets a stand-in
    private static readonly List<string> _duePlaced = new();
    private static readonly HashSet<Guid> _ahead = new();  // items with a stand-in from the local worlds' records
    private static readonly HashSet<Guid> _beforeLoad = new();  // items BeforeLoad already placed and logged for this load
    private static HashSet<Guid>? _needed;  // the items this world's record names; null: not read
    private static readonly List<RefusedItem> _refused = new();  // of this world, not said yet
    private static Queue<EntityId>? _toCount;  // the inventories still to look into for their stacks
    private static int _stacks;
    private static int _countTries;  // how often the count could not be made yet
    private static bool _runs;  // the game has loaded the world
    private static string _refusedSaid = "";
    private static EventSubscription? _saving, _loaded;
    private static readonly List<SavedItem> _atLastSave = new();

    /// <summary>An item that was defined at the world's last save, as that save's record has it.</summary>
    /// <param name="DisplayName">What players see it called; null: the record has none.</param>
    /// <param name="Lost">Nobody defines it now, and it got no stand-in before the game read the save: what lay in the
    /// world's chests is gone.</param>
    internal sealed record SavedItem(Guid Guid, string Name, string? Mod, string Definition, string? DisplayName, bool Lost);

    /// <summary>The items of the world's last save, read when its record was opened (GameDataMissing.Placed.cs).</summary>
    internal static IReadOnlyList<SavedItem> AtLastSave => _atLastSave;

    /// <summary>An item whose mod is here, but which this world refused.</summary>
    /// <param name="Kept">Its stand-in was in the registry before the game read the save.</param>
    private sealed record RefusedItem(Guid Guid, uint Id, string Label, string Why, bool Kept);

    /// <summary>A game client's pass in the menu is over (once a process).</summary>
    internal static bool MenuDone { get; private set; }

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
        AsKiln(() => _loaded ??= Events.On<WorldLoadedEvent>(e => OnWorldLoaded(e.NewWorld), EventPriority.Highest));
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
        MenuDone = false;
        (_reading, _due) = (null, null);
        _duePlaced.Clear();
        _ahead.Clear();
        _beforeLoad.Clear();
        _needed = null;
        ForgetRefused();
        (_runs, _refusedSaid) = (false, "");
    }

    /// <summary>The save the game is about to read (MissingStandIns): a stand-in for every recorded item that nothing defines
    /// and has none yet, before the game reads the chests.</summary>
    internal static void BeforeLoad(Record rec)
    {
        if (!NewContent.Available || !Ensure()) return;
        var have = new HashSet<Guid>();
        var refused = new Dictionary<Guid, ContentDefinition>();  // the mod is here, this world did not take its item
        foreach (var d in NewContent.Definitions())
            if (d.Kind != ContentKind.Items || d.State == "orphaned") continue;
            else if (d.Refused && !d.IsPlaceholder) refused[d.Guid] = d;
            else have.Add(d.Guid);
        var placed = new List<string>();
        var places = new List<string>();
        foreach (var (g, seen) in rec.Items)
        {
            if (!Guid.TryParse(g, out var guid) || have.Contains(guid)) continue;
            if (refused.TryGetValue(guid, out var item))
            {
                StandsInFor(item, seen);  // its own line, with the reason, is OnReady's (SayRefused)
                continue;
            }
            var before = placed.Count;
            if (Place(guid, seen, placed) && placed.Count > before)
            {
                _beforeLoad.Add(guid);
                if (Kiln.Client.IsClient) _ahead.Add(guid);
                if (GameDataMissing.PlacedEntity(seen.Definition) is not null)
                    places.Add(GameDataMissing.Friendly(seen.DisplayName, seen.Mod, seen.Name));
            }
        }
        _placed.AddRange(placed);
        if (placed.Count > 0) Log(LogLevel.Warn, StandInText(placed, places, late: false));
    }

    /// <summary>False: a stand-in that only other worlds of this client need. Joined players are not sent it (it would only
    /// take room in what a hosted world sends) and this world's warnings do not count it.</summary>
    internal static bool ForThisWorld(ContentDefinition d) => !d.IsPlaceholder || d.Refused || _needed is null || !_ahead.Contains(d.Guid) || _needed.Contains(d.Guid);

    /// <summary>The game has loaded the world: a hosted world's record can be read only now, so stand-ins placed here come
    /// after the game has read its chests (<see cref="SavedItem.Lost"/>).</summary>
    internal static void WorldLoaded(bool newWorld = false)
    {
        if (!Ensure()) return;
        if (Kiln.Client.IsClient) _world = null;  // a hosted world's record opens with every load, the same world's again too
        OnWorldLoaded(newWorld);
    }

    private static void OnWorldLoaded(bool newWorld = false)
    {
        try
        {
            if (_ctx is null || !HasServerWorld || !Content.Ready) return;
            if (newWorld && Kiln.Client.IsClient && Saves.WorldId is null)
            {
                // a brand-new hosted world has no world id or saved record yet: nothing from earlier worlds' stand-ins belongs to it
                _world = null;
                _stalled = false;
                _seen = null;
                _placed.Clear();
                _atLastSave.Clear();
                _beforeLoad.Clear();
                _needed = [];
                return;
            }
            if (!Saves.WorldDataReady) return;
            if (Saves.WorldId is not null && Saves.WorldId != _world) OnReady(false, late: true);
            else if (!_runs && _refused.Count != 0) Refused(NewContent.Definitions(), late: true);
        }
        catch (Exception e) { Log(LogLevel.Warn, $"world load placeholder check failed: {e.Message}"); }
        finally { _runs = true; }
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
            // a hosted world, before the game reads it: what the files of the local worlds name (its own among them)
            if (!reload && !late && Kiln.Client.IsClient) AsHostedWorldComesUp();
            if (!reload && !late) (_runs, _refusedSaid) = (false, "");
            var world = Saves.WorldId;
            var rec = AsKiln(() => WorldData.Get<Record>(Key));
            var version = StandInItems.Version;
            var defs = NewContent.Definitions();
            // This list already knows which items the world refused, even when their stand-ins are still queued.
            // A previous version still registered on reload does not count as refused.
            StandInItems.Set([.. defs.Where(d => d.Kind == ContentKind.Items && (d.IsPlaceholder || d.Refused) &&
                d.State != "orphaned" && d.Id != 0).Select(d => d.Id)], version);
            if (!reload || world != _world)
            {
                _world = world;
                _stalled = false;
                _seen = null;
                _placed.Clear();
                _atLastSave.Clear();
                _needed = Saves.WorldDataReady ? [] : null;
                // a record of before 0.2.0-dev.33.23 has no time of its save: its items of then share the newest time in it
                var saved = rec.Saved != default || rec.Items.Count == 0 ? rec.Saved : rec.Items.Values.Max(i => i.LastSeen);
                void Keep(Guid g, SeenItem i, bool lost)
                {
                    if (i.LastSeen >= saved) _atLastSave.Add(new SavedItem(g, i.Name, i.Mod, i.Definition, i.DisplayName, lost));
                }
                ForgetRefused();
                var refused = defs.Where(d => d.Refused).ToDictionary(d => d.Guid);  // the mod is here, this world did not take its item
                var defined = new HashSet<Guid>(defs.Where(d => d.Kind == ContentKind.Items && d.State != "orphaned" && !d.IsPlaceholder && !d.Refused).Select(d => d.Guid));
                var there = new Dictionary<Guid, ContentDefinition>();  // stand-ins registered before this look
                foreach (var d in defs)
                    if (d.Kind == ContentKind.Items && d.IsPlaceholder && d.State != "orphaned") there[d.Guid] = d;
                var ahead = new List<string>();  // those of them this world's record names (not already logged by BeforeLoad)
                var placed = new List<string>();  // the stand-ins placed now
                var aheadPlaces = new List<string>();  // of each, the items that place something in the world
                var places = new List<string>();
                void Places(List<string> to, SeenItem i)
                {
                    if (GameDataMissing.PlacedEntity(i.Definition) is not null) to.Add(GameDataMissing.Friendly(i.DisplayName, i.Mod, i.Name));
                }
                foreach (var (g, seen) in rec.Items)
                {
                    if (!Guid.TryParse(g, out var guid)) continue;
                    _needed?.Add(guid);
                    if (refused.Remove(guid, out var item))
                    {
                        Keep(guid, seen, lost: !KeepRefused(item, seen, late));
                        continue;
                    }
                    if (defined.Contains(guid))
                    {
                        Keep(guid, seen, lost: false);
                        continue;
                    }
                    if (there.TryGetValue(guid, out var had))
                    {
                        Keep(guid, seen, lost: false);
                        var entry = $"{Label(seen)} (0x{had.Id:x8})";
                        _placed.Add(entry);
                        if (!_beforeLoad.Remove(guid))
                        {
                            ahead.Add(entry);
                            Places(aheadPlaces, seen);
                        }
                        continue;
                    }
                    var before = placed.Count;
                    var standIn = Place(guid, seen, placed);
                    Keep(guid, seen, lost: !standIn || late);
                    if (standIn)
                    {
                        if (Kiln.Client.IsClient && placed.Count > before) _ahead.Add(guid);
                        Places(places, seen);
                    }
                }
                // Refused, and this world has no record of them: they can still lie in the bag of a player who brings them.
                foreach (var (guid, item) in refused)
                {
                    var own = new SeenItem
                    {
                        Id = $"0x{item.Id:x8}", Name = item.Name, Mod = item.Mod, Definition = item.DefinitionJson ?? "{}",
                        DisplayName = DisplayOf(item.DefinitionJson ?? "{}"), FirstSeen = DateTime.UtcNow,
                    };
                    KeepRefused(item, own, late: false);  // Update records the version the registry actually took
                }
                _beforeLoad.Clear();
                _placed.AddRange(placed);
                if (ahead.Count > 0) Log(LogLevel.Warn, StandInText(ahead, aheadPlaces, late: false));
                if (placed.Count > 0) Log(LogLevel.Warn, StandInText(placed, places, late));
                if (_placed.Count == 0 && _refused.Count == 0 && rec.Items.Count > 0)
                    Log(LogLevel.Info, $"world {world}: {rec.Items.Count} new item(s) recorded, all defined");
                defs = NewContent.Definitions();
                Refused(defs, late);
            }
            Update(rec, defs);
        }
        catch (Exception e)
        {
            Log(LogLevel.Error, $"failed: {e}");
        }
    }

    /// <summary>A stand-in for an item whose mod is here and which this world refused: made from the record's definition, the last
    /// one a world took. If the world refuses that too, from the item's own, then from its base alone.</summary>
    /// <returns>False: it has none, or only since after the game read the save.</returns>
    private static bool KeepRefused(ContentDefinition item, SeenItem seen, bool late)
    {
        var label = Label(seen);
        var kept = item.IsPlaceholder;  // since before this look
        if (!kept)
        {
            kept = StandsInFor(item, seen) && !late;
            if (kept) _placed.Add($"{label} (0x{item.Id:x8})");
        }
        _refused.Add(new RefusedItem(item.Guid, item.Id, label, item.Problem ?? "no reason given", kept));
        return kept;
    }

    private static bool StandsInFor(ContentDefinition item, SeenItem seen)
    {
        return Bodies().Any(In);

        IEnumerable<JsonObject> Bodies()
        {
            var recorded = Body(seen.Definition);
            var own = Body(item.DefinitionJson);
            if (recorded is not null) yield return recorded;
            if (own is not null && seen.Definition != item.DefinitionJson) yield return own;
            foreach (var from in new[] { recorded, own })
                if (from?["base"] is { } on)
                    yield return new JsonObject { ["base"] = on.DeepClone(), ["registryId"] = from["registryId"]?.DeepClone() };
        }

        bool In(JsonObject body)
        {
            try { return NewContent.Define(ContentKind.Items, Placeholder(item.Guid, seen, body), _owner).Problem is null; }
            catch (Exception e) when (e is ArgumentException or InvalidOperationException) { return false; }
        }
    }

    private static JsonObject? Body(string? json)
    {
        try { return json is null ? null : JsonNode.Parse(json) as JsonObject; }
        catch (JsonException) { return null; }
    }

    private static void ForgetRefused()
    {
        _refused.Clear();
        (_toCount, _stacks, _countTries) = (null, 0, 0);
    }

    /// <summary>Tests: the world's inventories and the items in one's slots, instead of kiln.items'.</summary>
    internal static (Func<IReadOnlyList<EntityId>> Find, Func<EntityId, IEnumerable<uint>> Read)? InventoriesOverride;

    /// <summary>One line for all items this world refused, once it runs: how many stacks of them it has is counted first, a few
    /// milliseconds of it per step. kiln.items reads no inventory before its own first step in the world, which comes after the game
    /// read the save: until then this asks again every ~4 s, for about half a minute.</summary>
    private static void SayRefused(bool due)
    {
        if (_refused.Count == 0 || !_runs || Saves.WorldId != _world) return;
        if (_countTries > 0 && _toCount is null && !due) return;
        var all = string.Join(", ", _refused.Select(r => r.Label));
        if (all != _refusedSaid)
        {
            string? stacks = null;
            try
            {
                if (InventoriesOverride is not null || Items.Available)
                {
                    _toCount ??= new(InventoriesOverride?.Find() ??
                                     Items.FindInventories(InventoryKinds.Containers | InventoryKinds.Npcs | InventoryKinds.NonEmpty));
                    var start = Stopwatch.GetTimestamp();
                    while (_toCount.TryDequeue(out var entity))
                    {
                        var items = InventoriesOverride?.Read(entity) ?? Items.Read(entity)?.Slots.Select(s => s.Item.Value) ?? [];
                        _stacks += items.Count(i => _refused.Any(r => r.Id == i));
                        if (_toCount.Count > 0 && Stopwatch.GetElapsedTime(start) >= MenuSlice) return;
                    }
                    stacks = $"{_stacks}";
                }
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                (_toCount, _stacks) = (null, 0);
                if (++_countTries < 8) return;  // else said without the number
            }
            Log(LogLevel.Warn, RefusedText(_refused, stacks));
            _refusedSaid = all;
        }
        ForgetRefused();
    }

    private static string RefusedText(IReadOnlyList<RefusedItem> refused, string? stacks)
    {
        const int most = 12;
        static string Some(IEnumerable<string> of, int n) => string.Join("; ", of.Take(most)) + (n > most ? $"; and {n - most} more" : "");
        var text = $"{refused.Count} item(s) of mods that are here were refused at this start: " +
                   Some(refused.Select(r => $"{r.Label} (0x{r.Id:x8}): {r.Why}"), refused.Count);
        if (refused.Any(r => r.Kept))
            text += ". Their stacks stay, as \"[Missing: ...]\", and are the items again at the first start that takes them" +
                    (stacks is null ? "" : $". In this world's chests, stations and other things there are {stacks} stack(s) of them");
        var not = refused.Where(r => !r.Kept).Select(r => r.Label).ToList();
        return not.Count == 0 ? text : text + $". No stand-in was there in time for {Some(not, not.Count)}: the game leaves their stacks out of the world";
    }

    /// <summary>A stand-in the world's registry did not take keeps nothing: its item counts as lost, so the world is copied
    /// before its next save (GameDataMissing.Placed.cs). After the game's load every stand-in has to be in the registry.</summary>
    private static void Refused(IReadOnlyList<ContentDefinition> defs, bool late)
    {
        var refused = defs.Where(d => d.Kind == ContentKind.Items && d.IsPlaceholder && (d.State == "error" || (late && !d.Worlds.Contains("server"))))
            .Select(d => d.Guid).ToHashSet();
        if (late && _refused.Count != 0)
        {
            // Define can queue a stand-in while perk identities settle. Until it registers the listing still shows the mod's item.
            var registered = defs.Where(d => d.Kind == ContentKind.Items && d.Worlds.Contains("server")).Select(d => d.Guid).ToHashSet();
            for (var i = 0; i < _refused.Count; i++)
            {
                var item = _refused[i];
                if (!item.Kept || registered.Contains(item.Guid)) continue;
                refused.Add(item.Guid);
                _refused[i] = item with { Kept = false };
                _placed.Remove($"{item.Label} (0x{item.Id:x8})");
            }
        }
        for (var i = 0; i < _atLastSave.Count; i++)
            if (!_atLastSave[i].Lost && refused.Contains(_atLastSave[i].Guid)) _atLastSave[i] = _atLastSave[i] with { Lost = true };
    }

    /// <summary>A game client reads a hosted world's own data only after the game has read its chests: stand-ins from that
    /// record alone come too late for what lies in them. So the records of every local world are read ahead of it: in the
    /// menu (<see cref="InMenu"/>), and again here, as each hosted world comes up: every recorded item nobody defines by
    /// then (a world that arrived since, a mod that no longer defines an item, or did not load with the world).</summary>
    private static void AsHostedWorldComesUp()
    {
        try
        {
            if (WorldRecords.Folder() is not { } folder) return;
            var due = Due(ReadLocal(folder), coming: []);
            var placed = new List<string>();
            PlaceAhead(due, placed, TimeSpan.MaxValue);
            Say(placed);
        }
        catch (Exception e)
        {
            Log(LogLevel.Warn, $"no stand-ins ahead of a hosted world's load: {e.Message}");
        }
    }

    /// <summary>The recorded items nobody defines now, but for those of the mods in <paramref name="coming"/>.</summary>
    private static Queue<(Guid Guid, SeenItem Item)> Due(LocalItems local, HashSet<string> coming)
    {
        foreach (var warning in local.Warnings) Log(LogLevel.Warn, warning + ": its items of mods that are not loaded get no stand-in before it is loaded");
        if (local.Items.Count == 0) return new();
        var have = NewContent.Definitions().Where(d => d.Kind == ContentKind.Items && d.State != "orphaned" && (!d.Refused || d.IsPlaceholder)).Select(d => d.Guid).ToHashSet();
        return new(local.Items.Where(i => !have.Contains(i.Key) && (i.Value.Mod is not { } mod || !coming.Contains(mod))).Select(i => (i.Key, i.Value)));
    }

    /// <summary>Stand-ins for the first of <paramref name="due"/>, for about <paramref name="budget"/>.</summary>
    private static void PlaceAhead(Queue<(Guid Guid, SeenItem Item)> due, List<string> placed, TimeSpan budget)
    {
        var start = Stopwatch.GetTimestamp();
        while (due.TryDequeue(out var next))
        {
            var before = placed.Count;
            if (Place(next.Guid, next.Item, placed) && placed.Count > before) _ahead.Add(next.Guid);
            if (Stopwatch.GetElapsedTime(start) >= budget) return;
        }
    }

    private static void Say(List<string> placed)
    {
        if (placed.Count > 0)
            Log(LogLevel.Info, $"stand-ins ready before a world is read, {placed.Count} of them, for items recorded in this client's worlds " +
                               $"that nothing defines now: {GameDataMissing.Names(placed)}");
    }

    /// <summary>What the records of the local worlds name.</summary>
    /// <param name="Warnings">One per world that could not be read.</param>
    private sealed record LocalItems(Dictionary<Guid, SeenItem> Items, List<string> Warnings);

    /// <summary>Every item the records of the local worlds name; where two differ, the one of the later save wins. (A stack
    /// above that one's limit stays whole: kiln.content switches the stack guard on with the first stand-in.) Any thread.</summary>
    private static LocalItems ReadLocal(string folder)
    {
        var local = new LocalItems([], []);
        foreach (var found in WorldRecords.Read(folder, "world/kiln.content", Key, local.Warnings.Add))
        {
            try
            {
                if (JsonSerializer.Deserialize<Record>(found.Json, RecordJson)?.Items is not { } recorded) continue;
                foreach (var (g, seen) in recorded)
                    if (Guid.TryParse(g, out var guid) && !string.IsNullOrEmpty(seen?.Definition) &&
                        (!local.Items.TryGetValue(guid, out var had) || seen.LastSeen > had.LastSeen)) local.Items[guid] = seen;
            }
            catch (JsonException e)
            {
                local.Warnings.Add($"world {found.World}: its record of mods' items is unreadable ({e.Message})");
            }
        }
        return local;
    }

    private static readonly JsonSerializerOptions RecordJson = new() { IncludeFields = true };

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
        if (!MenuDone) InMenu();
        if (_ctx == null || !HasServerWorld) return;
        var due = step % 100 == 17;
        try
        {
            SayRefused(due);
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
            ContentNames.Moved();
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

    /// <summary>A game client in its menu: the local worlds' records are read on a pool thread (many worlds on a slow disk take
    /// a while), then, once the mods have loaded, their items get stand-ins, a few milliseconds of them per step. Not the items
    /// of mods that are here or load when this client hosts: those bring them themselves. A world hosted before this is done
    /// gets its stand-ins as it comes up (<see cref="AsHostedWorldComesUp"/>).</summary>
    private static void InMenu()
    {
        try
        {
            if (!Kiln.Client.IsClient || !NewContent.Available || !Ensure()) return;
            if (!Kiln.Client.IsHosting)
                _reading ??= WorldRecords.Folder() is { } folder ? Task.Run(() => ReadLocal(folder)) : Task.FromResult(new LocalItems([], []));
            if (!Lifecycle.ModsLoaded) return;
            if (!Kiln.Client.IsHosting)
            {
                if (!_reading!.IsCompleted) return;
                _due ??= Due(_reading.GetAwaiter().GetResult(), Mods.All.Where(m => m.IsLoaded || m.State == ModState.Pending ||
                    (m.State == ModState.Skipped && m.Error == HostedReasons.Waiting)).Select(m => m.Id).ToHashSet(StringComparer.OrdinalIgnoreCase));
                PlaceAhead(_due, _duePlaced, MenuSlice);
                if (_due.Count > 0) return;
            }
            Say(_duePlaced);
        }
        catch (Exception e)
        {
            Log(LogLevel.Warn, $"no stand-ins in the menu: {e.Message}");
        }
        MenuDone = true;
        (_reading, _due) = (null, null);
        _duePlaced.Clear();
    }

    private static void Update(Record rec, IReadOnlyList<ContentDefinition> defs, bool saving = false)
    {
        var now = DateTime.UtcNow;
        if (saving) rec.Saved = now;
        var added = 0;
        var count = 0;
        foreach (var d in defs)
        {
            if (d.Kind != ContentKind.Items || !d.Worlds.Contains("server") || (d.IsPlaceholder && !d.Refused) || d.DefinitionJson == null) continue;
            if (!d.IsPlaceholder) count++;
            var key = d.Guid.ToString("D");
            if (!rec.Items.TryGetValue(key, out var s))
            {
                rec.Items[key] = s = new SeenItem { FirstSeen = now };
                added++;
            }
            s.LastSeen = now;
            // a new version the world refused while it still has the one before: that one is what a stand-in can be made from
            if ((d.Refused || d.Problem is not null) && s.Definition.Length > 2) continue;
            s.Id = $"0x{d.Id:x8}";
            s.Name = d.Name;
            s.Mod = d.Mod;
            s.Definition = d.DefinitionJson;
            // Without an earlier record (also on a host), keep the working stand-in, never the rejected fields.
            s.DisplayName = d.IsPlaceholder ? (string?)Body(s.Definition)?["placeholder"]?["displayName"] : DisplayOf(s.Definition);
        }
        // a stand-in that was there before the game read the save kept its stacks: they are in this save too
        if (saving)
            foreach (var i in _atLastSave)
                if (!i.Lost && rec.Items.TryGetValue(i.Guid.ToString("D"), out var kept)) kept.LastSeen = now;
        _lastCount = count;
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

    private static string Label(SeenItem seen)
    {
        try
        {
            if ((JsonNode.Parse(seen.Definition) as JsonObject)?["registryId"] is JsonValue v && v.TryGetValue<string>(out var id)) return id;
        }
        catch (JsonException) { }
        return $"{seen.Mod ?? "?"}:{seen.Name}";
    }

    /// <summary>An inert placeholder: the recorded base and field values (so stacks, gear and max stack stay valid) and
    /// the recorded references (it looks the same), no loot / drops / knowledge, no recipes, a "[Missing: ...]" name.</summary>
    /// <returns>False: it got none.</returns>
    private static bool Place(Guid guid, SeenItem seen, List<string> placed)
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
        var label = Label(seen);
        try
        {
            var d = NewContent.Define(ContentKind.Items, ph, _owner);
            if (d.State != "unchanged")  // else its mod has it by now
            {
                placed.Add($"{label} (0x{d.Id:x8})");
                StandInItems.Add(d.Id);
            }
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
        var mod = seen.Mod ?? ((string?)body["registryId"])?.Split(':')[0] ?? "?";  // kiln.content refuses an entry of another mod
        var label = (string?)body["registryId"] ?? $"{mod}:{seen.Name}";
        var ph = new JsonObject
        {
            ["guid"] = guid.ToString("D"),
            ["name"] = seen.Name,
            ["base"] = body["base"]?.DeepClone(),
            ["displayName"] = $"[Missing: {label}]",
            // a mod that is here made its other things: only this one's block was left out (Kiln.Blocks' LeftOut.cs, kiln.log says why)
            ["description"] = $"This item ({seen.DisplayName ?? seen.Name}) comes from the mod \"{mod}\", " + (Mods.IsLoaded(mod)
                ? "which could not make it this time. It is kept so that nothing is lost: once the mod can make it, it is back."
                : "which is not installed. It is kept so that nothing is lost: install the mod again and it is back."),
            ["placeholder"] = new JsonObject { ["mod"] = mod, ["item"] = seen.Name, ["displayName"] = seen.DisplayName },
        };
        foreach (var k in new[] { "fields", "model", "visual", "perks", "weaponType", "impact", "program", "animation", "collectionModel", "iconModel", "refs", "registryId", "registryKind", "registryFields" })
            if (body[k] is { } v) ph[k] = v.DeepClone();
        if (SharedIcons.WithoutFile(body) is { } icon) ph["icon"] = icon;  // the PNG went with its mod
        return ph;
    }
}
