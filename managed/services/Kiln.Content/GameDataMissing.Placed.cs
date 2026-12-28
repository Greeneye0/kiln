// SPDX-License-Identifier: MIT
// What a world was last saved with and this start does not have: placed things (chests, stations, decor, villagers) whose
// template a mod defined. The game knows a placed thing only by its template's GUID; loading a world, it leaves out every
// entity whose template it has not got, with what is in it, and its next save makes that final. So:
//  - every save records which templates of mods were in the game (GameDataMissing.Record.Placed);
//  - once the game has loaded a world, the record of that save is compared with the templates that are in the game now.
//    Whichever way one went missing (the mod is gone, failed, or was updated; one block was refused; the game did not take
//    a definition), it is missing when the game has no template under that GUID;
//  - a world that a Kiln before 0.2.0-dev.33.23 saved last has no such record: the items that place things name some, and
//    whether or not one is missing, the world is copied once;
//  - before the game reads the save, a missing mod's chest, decor, bench, bed, sign, door, lever or teleporter gets a
//    stand-in under its own GUID (StandInPlaced), so it stays, with what it holds, as a plain one of the game until the mod
//    is back;
//  - if one is missing, the world file as the game loaded it and Kiln's records of it are copied before the first save
//    (native/core/src/save_backup.h run_world, through kiln.internal.boot): off the tick thread, and the first save's
//    event waits for it, at most SaveWaitLimit.
// A start whose managed side cannot do this (Kiln idle, no .NET, no load event) gets its copy from the core before the
// game runs (save_backup.h run_idle). Docs: docs/kiln/services/gamedata.md "Missing content".
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Kiln;

// Only these starters are known to place transient wings before the game's item registry is ready.
// A shared prefix is insufficient evidence for skipping recovery of a missing world object.
internal static class GameGliders
{
    private static readonly HashSet<string> Names = new(StringComparer.OrdinalIgnoreCase)
        { "Tool_Glider_T1", "Tool_Glider_T2", "Tool_Glider_T3", "Tool_Glider_T4_REWARD" };

    internal static bool Known(string item) => Names.Contains(item);
}

internal static unsafe partial class GameDataMissing
{
    /// <summary>A template of a mod that was in the game when the world was saved.</summary>
    public sealed class SeenPlaced
    {
        public string Name { get; set; } = "";
        public string Base { get; set; } = "";
        public string? Mod { get; set; }
        public string? DisplayName { get; set; }
        /// <summary>The game's family of the template ("Container"), "" when the build does not name it.</summary>
        public string Family { get; set; } = "";
        /// <summary>The game's own template at the start of its chain of bases, as a definition names a base ("item:Prop_Storage_24_T1_Box",
        /// a template's name, GUID or 0x id): what a stand-in will be made from. Null: not known. Since 0.2.0-dev.33.23.</summary>
        public string? Root { get; set; }
        /// <summary>Its components by type name, in the game's order, as the game holds the template: what every entity of it carries
        /// into a save. Null: not read. Since 0.2.0-dev.33.23.</summary>
        public List<string>? Components { get; set; }
        /// <summary>The slots of a new inventory of it (InventorySetupOverwrite's genericSlotCount, else InventorySetup's). Null: it has no
        /// inventory, or it was not read. Since 0.2.0-dev.33.23.</summary>
        public int? Slots { get; set; }
        /// <summary>Its last save held it as a stand-in, with its mod missing: the world as it was with the mod's own is in the copy made
        /// then, so a start that finds it so again asks for no other. Since 1.0.</summary>
        public bool StoodIn { get; set; }
        /// <summary>Its mod defined it only after the game had read a world (a WorldLoadedEvent handler, a timer): with the mod there it
        /// is not missing at a load, only not here yet. Since 1.0.</summary>
        public bool Late { get; set; }
        /// <summary>Its placed things are still there when its mod is not: a stand-in is made of it, or it is one of the game's own
        /// (an altar, a tombstone). False, or not noted: the game drops them. kiln-core's crash guard reads it
        /// (native/core/src/save_backup.cpp, would_lose): a mod with such things in a world is not skipped. Since 1.0.</summary>
        public bool CanStandIn { get; set; }
        public DateTime FirstSeen { get; set; }
        public DateTime LastSeen { get; set; }
    }

    /// <summary>The first save waits this long for the copy of the world it is about to replace. The copy starts when the
    /// world is loaded, so the wait is only for a save that comes at once, or a disk that does not answer.</summary>
    internal static TimeSpan SaveWaitLimit = TimeSpan.FromSeconds(10);

    // The world the game loaded, and what came of the comparison with its last save.
    private sealed class LoadedWorld(string? id, uint revision, string? file)
    {
        public string? Id = id;
        public readonly uint Revision = revision;
        public readonly string? File = file;
        public bool Checked;
        public List<string> Missing = [];
        /// <summary>Copied only because nothing was noted at its last save, not because something is missing.</summary>
        public bool Unlisted;
        /// <summary>Copied because the comparison failed (why, in words): whether something is missing is not known.</summary>
        public string? Doubt;
        /// <summary>Copied because Kiln's record of it cannot be read.</summary>
        public bool Unread;
        /// <summary>Everything that is missing has a stand-in: nothing was lost when the game loaded it.</summary>
        public bool AllKept;
        public Task<CopyAnswer>? Copy;
        public bool Told;
        /// <summary>A save waited for the copy already: the saves after it do not wait again.</summary>
        public bool Waited;
    }

    internal sealed record CopyAnswer(string Outcome, string? Folder, string? Reason, double Ms)
    {
        /// <summary>The world as it was loaded is in a backup (made now, or by an earlier start).</summary>
        public bool Kept => Outcome is "made" or "done";
    }

    private static LoadedWorld? _loadedWorld;
    private static Task<CopyAnswer>? _lastCopy;       // copies run one after another (one lock for the folder)
    private static EventSubscription? _onLoaded, _onSaving;
    private static Record? _updated;                  // the record Update last brought up to date
    private static readonly HashSet<string> _live = new(StringComparer.OrdinalIgnoreCase);  // its templates that are in the game
    // Templates whose IsSaved answer is not known yet (kiln.spawn has not loaded or refreshed them yet, or the build omits
    // flags/family): deferred from rec.Placed during normal ticks, re-asked when kiln.spawn's template list changes or past
    // its 5 s refresh cooldown, and written conservatively if a save or shutdown happens before the answer arrives.
    internal static long UnsureCooldownMs = 5_500;
    private static readonly Dictionary<string, GameDataDefinition> _unsure = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, GameDataDefinition> _nextUnsure = new(StringComparer.OrdinalIgnoreCase);
    private static bool _unsureMissing, _nextUnsureMissing, _unsureGrew;
    private static int _unsureTries, _unsureCooldownTries;
    private static long _unsureAt;
    private static int _lastSpawnTemplates;
    private static int _unidentified;
    private static bool _unidentifiedAsked;
    private static (string File, Task<CopyAnswer> Copy)? _blind;  // the copy of a world Kiln could not tell, until its end is told
    private static readonly Dictionary<string, string> _shapeOf = new(StringComparer.OrdinalIgnoreCase);  // GUID -> the definition its Root and shape were read for
    private static readonly HashSet<Guid> _standIns = [];  // the templates that are stand-ins and were in the game for the load
    private static readonly HashSet<Guid> _metStandIn = [];  // those their mod defined while a stand-in was in the game (DefinedLate)
    private static HashSet<Guid>? _firstLoad;  // mods' templates that were in the game when it had read this process's first world

    private enum UnsureRetry { None, ListChanged, Quick, Cooldown }

    private static void ClearUnsure()
    {
        _unsure.Clear();
        _nextUnsure.Clear();
        _unsureMissing = _nextUnsureMissing = _unsureGrew = false;
        _unsureTries = _unsureCooldownTries = 0;
        _unsureAt = 0;
        _lastSpawnTemplates = 0;
    }

    private static void ResetPlacedForTests()
    {
        _onLoaded?.Dispose();
        _onSaving?.Dispose();
        _onLoaded = _onSaving = null;
        _loadedWorld = null;
        _lastCopy = null;
        _updated = null;
        _live.Clear();
        ClearUnsure();
        _unidentified = 0;
        _unidentifiedAsked = false;
        _blind = null;
        _shapeOf.Clear();
        _standIns.Clear();
        _metStandIn.Clear();
        _firstLoad = null;
        SaveWaitLimit = TimeSpan.FromSeconds(10);
        UnsureCooldownMs = 5_500;
    }

    /// <summary>The copy asked for the world that is loaded, for tests.</summary>
    internal static Task<CopyAnswer>? CopyOfLoadedWorld => _loadedWorld?.Copy ?? _blind?.Copy;

    // Kiln's own subscriptions (no mod current), before every mod's handlers: a mod that defines something as late as its
    // own WorldLoadedEvent handler does not make it look as if the game had had it for the load.
    private static void Watch()
    {
        if (_onSaving is not null || !Saves.Available) return;
        var prev = ModAttribution.Capture();
        prev.SwitchTo(null);
        try
        {
            _onLoaded ??= Events.OnBeforeMods<WorldLoadedEvent>(OnWorldLoaded);
            _onSaving ??= Events.OnBeforeMods<WorldSavingEvent>(OnWorldSaving);
        }
        finally
        {
            prev.Restore();
        }
    }

    private static void OnWorldLoaded(WorldLoadedEvent e)
    {
        try
        {
            _unidentified = _unsureTries = _unsureCooldownTries = 0;
            if (_unsure.Count > 0) _unsureAt = Environment.TickCount64;
            _unidentifiedAsked = false;
            _loadedWorld = new LoadedWorld(e.WorldId, e.Revision, e.WorldFile) { Checked = e.NewWorld };
            if (_firstLoad is null && HasServerWorld && Content.TryGameDataDefinitions(out var now)) _firstLoad = [.. now.Where(InGame).Select(d => d.Guid)];
            if (!HasServerWorld) return;
            MissingContent.WorldLoaded(e.NewWorld);  // a hosted world's item stand-ins are placed now: which came too late is part of the answer
            if (e.NewWorld) return;
            // Whichever arrives last, the hosted world's record or the registries, places the stand-ins.
            if (Saves.WorldDataReady && Saves.WorldId is { } id && id != _world && TryReadStatus(out var status) && status.Ready != 0)
                OnReady(false);
            CheckLoaded(force: false);
        }
        catch (Exception ex)
        {
            Log(LogLevel.Error, $"comparing the loaded world with its last save failed: {ex}");
        }
    }

    private static void OnWorldSaving(WorldSavingEvent e)
    {
        try
        {
            if (!HasServerWorld) return;
            if (_loadedWorld is null || (_loadedWorld.Id is { } have && e.WorldId is { } now && !Same(have, now)))
                // no load was reported for this world (it is first known by its save): the file still is the save before this one
                _loadedWorld = new LoadedWorld(e.WorldId, e.Revision - 1, e.WorldFile) { Checked = e.Revision <= 1 };
            _loadedWorld.Id ??= e.WorldId;
            CheckLoaded(force: true);
            WaitForCopy();
            RecordSaved(e.Revision);
        }
        catch (Exception ex)
        {
            Log(LogLevel.Error, $"before the save of revision {e.Revision}: {ex}");
        }
    }

    private static void PlacedTick(ulong step)
    {
        if (step % 25 == 5) Watch();
        if (_loadedWorld is { } w)
        {
            if (!w.Checked && step % 25 == 5 && HasServerWorld) CheckLoaded(force: false);
            if (w is { Told: false, Copy.IsCompleted: true }) Tell(w);
        }
        if (_blind is { Copy.IsCompleted: true } blind)
        {
            _blind = null;
            TellBlind(blind.File, blind.Copy.Result);
        }
        if (step % 25 == 5) WatchUnidentified();
    }

    // A hosted world Kiln could not tell apart (two accounts own the slot): its record stays closed until a save names it, and
    // that save may be the one that loses things. Its file may be known all the same: then the core reads from it which save it
    // is, and copies it only if Kiln's record of that save holds things from mods.
    private static void WatchUnidentified()
    {
        if (!Kiln.Client.IsHosting || Saves.WorldDataReady || Saves.Status is not { State: "running" or "saving" })
        {
            _unidentified = 0;
            _unidentifiedAsked = false;
            return;
        }
        if (_unidentifiedAsked || ++_unidentified < 3) return;
        _unidentifiedAsked = true;
        if (Saves.WorldFile is not { } file)
        {
            Log(LogLevel.Error, "Kiln cannot tell which world the game loaded, nor its file: whether everything mods placed in it is still " +
                                "there is not known, and the world is NOT copied before its first save");
            return;
        }
        Log(LogLevel.Warn, $"Kiln cannot tell which world the game loaded, only its file ({file}): it is copied before its first save if " +
                           "Kiln's record of its last save holds things from mods");
        // unknown: nothing is compared, and it is so at every start of this world: the core keeps the first such copy like a loss
        _blind = (file, StartCopy(new JsonObject { ["world"] = "", ["revision"] = 0, ["file"] = file, ["note"] = "Made because Kiln could not tell which world was loaded", ["unknown"] = true }));
    }

    private static void TellBlind(string file, CopyAnswer a)
    {
        if (a.Kept) Log(LogLevel.Warn, $"{file} as it was loaded is copied in {CopyFolder(a)} ({a.Ms:F0} ms)");
        else if (a.Outcome == "nothing") Log(LogLevel.Info, $"{file}: Kiln has no record of things from mods in its last save, so no copy is made");
        else Log(LogLevel.Error, $"{file} is NOT copied ({WhyNot(a)})");
    }

    private static string WhyNot(CopyAnswer a) => a.Outcome == "off" ? "kiln.json new_build_backup.enabled is false" : a.Reason ?? a.Outcome;

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    // A template of a mod that is in the game (an orphaned one, whose mod was unloaded in this run, stays in it until the end).
    private static bool InGame(GameDataDefinition d) =>
        d.Section == GameDataSection.Templates && d.State is "registered" or "orphaned" && !d.IsPlaceholder;

    private static bool IsPlaceable(GameDataDefinition d) => InGame(d) && d.Owner is not ("server sync" or "sync");

    private static TemplateInfo? TemplateOf(Guid id)
    {
        try { return Spawn.Template(id); }
        catch (Exception e) when (e is NotSupportedException or InvalidOperationException) { return null; }  // kiln.spawn is off here
    }

    // Whether the game may have entities of the template in a save: not those it never saves (DoNotSave: projectiles, effects),
    // those it removes by itself (LifeTime), nor those of no family. Null: not known (yet).
    private static bool? IsSaved(TemplateInfo? t)
    {
        if (t is null) return null;
        if (t.NeverSaved == true || t.Expires || t.Family == "None") return false;
        return t.NeverSaved == false && t.Family.Length > 0 ? true : null;
    }

    private static int SpawnTemplateCount()
    {
        try { return Spawn.TemplateCount; }
        catch (Exception e) when (e is NotSupportedException or InvalidOperationException) { return 0; }
    }

    private static bool ShouldRetryUnsure(out UnsureRetry kind)
    {
        kind = UnsureRetry.None;
        if (_unsure.Count == 0) return false;
        if (SpawnTemplateCount() != _lastSpawnTemplates)
        {
            kind = UnsureRetry.ListChanged;
            return true;
        }
        if (!_unsureMissing) return false;
        if (Spawn.TemplateOverride is null && !Spawn.Available) return false;
        if (_unsureTries < 5)
        {
            kind = UnsureRetry.Quick;
            return true;
        }
        if (_unsureCooldownTries < 2 && Environment.TickCount64 - _unsureAt >= UnsureCooldownMs)
        {
            kind = UnsureRetry.Cooldown;
            return true;
        }
        return false;
    }

    private static void NoteUnsureRetry(UnsureRetry kind)
    {
        switch (kind)
        {
            case UnsureRetry.ListChanged:
                _unsureTries = _unsureCooldownTries = 0;
                _unsureAt = Environment.TickCount64;
                break;
            case UnsureRetry.Quick:
                _unsureTries++;
                break;
            case UnsureRetry.Cooldown:
                _unsureCooldownTries++;
                _unsureAt = Environment.TickCount64;
                break;
        }
    }

    private static void BeginUnsure()
    {
        _nextUnsure.Clear();
        _nextUnsureMissing = false;
        _unsureGrew = false;
    }

    private static void FinishUnsure()
    {
        _unsure.Clear();
        foreach (var kv in _nextUnsure) _unsure[kv.Key] = kv.Value;
        _nextUnsure.Clear();
        _unsureMissing = _nextUnsureMissing;
        _lastSpawnTemplates = SpawnTemplateCount();
        if (_unsure.Count == 0)
        {
            _unsureTries = _unsureCooldownTries = 0;
            _unsureAt = 0;
        }
        else if (_unsureGrew || _unsureAt == 0)
        {
            _unsureTries = _unsureCooldownTries = 0;
            _unsureAt = Environment.TickCount64;
        }
    }

    // Update's part for templates: adds and refreshes what is known to be saved; defers unsure ones until known, unless a
    // save is running now (saving = true, so a saved template is never missing from the record). Never-saved templates leave
    // the record at once once known.
    private static int UpdatePlaced(Record rec, GameDataDefinition d, IReadOnlyList<GameDataDefinition> defs, DateTime now, bool saving)
    {
        var key = d.Guid.ToString("D");
        var info = TemplateOf(d.Guid);
        var saved = IsSaved(info);
        if (saved == false)
        {
            rec.Placed.Remove(key);
            return 0;
        }
        if (saved is null)
        {
            _nextUnsure[key] = d;
            if (!_unsure.ContainsKey(key)) _unsureGrew = true;
            if (info is null || !info.LoadedByGame) _nextUnsureMissing = true;
            if (!saving) return 0;  // not written as needed until known; written conservatively if a save runs first
        }
        return WritePlaced(rec, key, d, info, defs, now);
    }

    private static int WritePlaced(Record rec, string key, GameDataDefinition d, TemplateInfo? info, IReadOnlyList<GameDataDefinition> defs, DateTime now)
    {
        _live.Add(key);
        var added = 0;
        if (!rec.Placed.TryGetValue(key, out var s))
        {
            rec.Placed[key] = s = new SeenPlaced { FirstSeen = now };
            added = 1;
        }
        s.Name = d.Name;
        s.Base = d.Base;
        s.Mod = d.Mod;
        s.DisplayName = DisplayOf(d.DefinitionJson);
        s.Family = info?.Family ?? "";
        s.StoodIn = false;  // the mod's own is in the game
        NoteShape(s, d, defs);
        s.CanStandIn = s.Family is "Altar" or "Tombstone" || NoStandIn(s) is null;
        s.LastSeen = now;
        return added;
    }

    private static void FlushUnsureForSave(Record rec)
    {
        if (_unsure.Count == 0) return;
        var now = DateTime.UtcNow;
        IReadOnlyList<GameDataDefinition> pending = [.. _unsure.Values];
        var stillMissing = false;
        foreach (var d in pending)
        {
            var key = d.Guid.ToString("D");
            var info = TemplateOf(d.Guid);
            var saved = IsSaved(info);
            if (saved == false)
            {
                rec.Placed.Remove(key);
                _unsure.Remove(key);
                continue;
            }
            WritePlaced(rec, key, d, info, pending, now);
            if (saved == true) _unsure.Remove(key);
            else if (info is null || !info.LoadedByGame) stillMissing = true;
        }
        _unsureMissing = stillMissing;
        _lastSpawnTemplates = SpawnTemplateCount();
    }

    // What a stand-in needs, noted for a later Kiln: nothing in this one reads it. Read once for each definition (a mod's update
    // reads it again); what the game cannot tell keeps what an earlier save noted.
    private static void NoteShape(SeenPlaced s, GameDataDefinition d, IReadOnlyList<GameDataDefinition> defs)
    {
        var key = d.Guid.ToString("D");
        var definition = d.Base + "\n" + d.DefinitionJson;
        if (_shapeOf.TryGetValue(key, out var read) && read == definition && s.Components != null) return;
        if (RootOf(d, defs) is { } root) s.Root = root;
        if (ReadShape(d.Id) is not { } shape) return;
        (s.Components, s.Slots) = shape;
        _shapeOf[key] = definition;
    }

    /// <summary>The first base in the chain of <paramref name="d"/> that is no template of a mod, as its definition names it; null for a
    /// chain that goes round or is longer than kiln.gamedata follows. An <c>item:</c> base is taken as it is (the item's template).</summary>
    internal static string? RootOf(GameDataDefinition d, IReadOnlyList<GameDataDefinition> defs)
    {
        var at = d;
        for (var depth = 0; depth < 8; depth++)
        {
            var name = at.Base;
            if (name.Length == 0 || Names(at, name)) return null;
            var parent = name.StartsWith("item:", StringComparison.Ordinal) ? null
                : defs.FirstOrDefault(p => p.Section == GameDataSection.Templates && !ReferenceEquals(p, at) && Names(p, name));
            if (parent is null) return name;
            if (ReferenceEquals(parent, d)) return null;
            at = parent;
        }
        return null;
    }

    // A base names a template by its name, its GUID or its 0x id (kiln.gamedata's lookup).
    private static bool Names(GameDataDefinition p, string name) =>
        string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase) || Guid.TryParse(name, out var g) && g == p.Guid ||
        string.Equals($"0x{p.Id:x8}", name, StringComparison.OrdinalIgnoreCase);

    /// <summary>What the game holds of a template: its components by type name, in order, and the slots of a new inventory (null:
    /// none). Null: kiln.gamedata cannot say, or names a component it has no type for (the list would be wrong).</summary>
    internal static (List<string> Components, int? Slots)? ReadShape(uint id)
    {
        if (Content.GD is null || Content.GD->GetJson == null) return null;
        try
        {
            using var path = new ContentNative.Utf8("");
            var (rc, text) = GameDataNative.Json((b, c, l) => Content.GD->GetJson((uint)GameDataSection.Templates, id, path.Str, (byte*)b, c, (nuint*)l));
            if (rc != ContentNative.Ok || JsonNode.Parse(text)?["value"]?["components"] is not JsonArray list) return null;
            var names = new List<string>(list.Count);
            int? setup = null, overwrite = null;
            foreach (var c in list)
            {
                if (c is not JsonObject o || (string?)o["$type"] is not { Length: > 0 } type) return null;
                names.Add(type);
                if (type == "InventorySetup") setup ??= Count(o["genericSlotCount"]);
                else if (type == "InventorySetupOverwrite") overwrite ??= Count(o["genericSlotCount"]);
            }
            return (names, overwrite ?? setup);
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or FormatException)
        {
            return null;
        }
    }

    private static int? Count(JsonNode? n) => n is JsonValue v && v.TryGetValue<int>(out var x) ? x : null;

    // A thing a mod defined stays in the world while the mod is missing: a stand-in under the thing's own GUID, a clone of the
    // game's template the mod's one was built on, with exactly its components (kiln.gamedata shapes it from
    // "placeholder"."components") and at least its slots. The save keeps the same records, so the mod's return needs nothing.
    // Whatever is not sure gets none, and is copied and told as before.

    // The families a stand-in can hold still, chests first (they get the room first). A station that works on its own takes its
    // inputs when a cycle starts, a plant grows into the next template, a water source writes into the world: none of those gets one.
    private static readonly string[] StandInFamilies = ["Container", "Prop", "Sign", "Switch", "Teleporter"];

    // Components that do something by themselves, whatever the family: a stand-in would run them with the base's values (a spawner
    // makes the base's creatures, a trap hurts, what turns into something else or goes away does so).
    internal static readonly string[] RunsByItself =
    [
        "FactoryStation", "Growth", "Upgrade", "Fuel", "FuelSetup", "InteractionLootRefill", "TransformToLoot",
        "WaterDispenser", "WaterDrain", "WaterEffector",
        "BasicSpawnerComponent", "TriggerSpawner", "TriggerBoxMultiSpawner", "WhiteboxRandomSpawner", "RayCastSpawner",
        "RandomSpawner", "RandomSpawnerCommands", "RandomSpawnerSettings", "RandomLootEntitySpawner",
        "SimpleTrapActor", "LogicLauncher", "UnitTransformer", "WildlifeTransformer",
        "ConditionalDespawn", "DespawnAfterSequence", "DestroyOnState",
    ];

    private static bool HasInventory(List<string> components) =>
        components.Contains("InventorySetup") || components.Contains("InventorySetupOverwrite");

    // Why a thing of the record gets no stand-in; null: it gets one.
    private static string? NoStandIn(SeenPlaced seen)
    {
        if (seen.Family is "Animal" or "Npc") return "a pet or a villager gets none";
        if (seen.Family is "Factory" or "Plant" or "Water" || seen.Components?.Any(RunsByItself.Contains) == true)
            return "it goes on by itself, which a stand-in cannot hold still";
        if (!StandInFamilies.Contains(seen.Family) || seen is not { Root: not null, Components.Count: > 0 } ||
            seen.Slots is null && (seen.Family == "Container" || HasInventory(seen.Components)))
            return "its record does not say what it was built of";
        return null;
    }

    private enum ForWhom { All, ModsNotLoaded, LoadedMods }

    /// <summary>What <see cref="BeforeLoad"/> left out for a loaded mod and that mod has not defined since.</summary>
    internal static void StandInForLoadedMods(Record rec)
    {
        if (Content.GD != null && Ensure() && Content.TryGameDataDefinitions(out var defs)) StandInPlaced(rec, defs, ForWhom.LoadedMods);
    }

    // True: things of loaded mods that are not defined yet were left out (ModsNotLoaded).
    private static bool StandInPlaced(Record rec, IReadOnlyList<GameDataDefinition> defs, ForWhom whom)
    {
        var waits = false;
        var todo = new List<(Guid Guid, SeenPlaced Seen)>();
        var none = new List<string>();
        foreach (var (key, seen) in rec.Placed)
        {
            // an altar is the game's own template in a save, and tombstones are made by the game
            if (seen.Family is "Altar" or "Tombstone" || !Guid.TryParse(key, out var guid)) continue;
            // the mod's own (or an earlier world's stand-in) is in the game; a definition it refused is not
            if (defs.FirstOrDefault(d => d.Section == GameDataSection.Templates && d.Guid == guid && d.State != "error") is { } have)
            {
                if (have.IsPlaceholder) _standIns.Add(guid);
                continue;
            }
            if (TemplateOf(guid) is { LoadedByGame: true }) continue;
            // (one its mod defined and was refused is missing, whenever it was defined before)
            var its = seen.Mod is { } mod && Mods.IsLoaded(mod) && !defs.Any(d => d.Section == GameDataSection.Templates && d.Guid == guid);
            if (whom != ForWhom.All && its != (whom == ForWhom.LoadedMods))
            {
                waits |= its;
                continue;
            }
            var late = seen.Late && its;
            if ((late ? "its mod adds it only after the game has read the world, and a stand-in would keep the mod's own out" : NoStandIn(seen)) is { } why) none.Add($"{seen.Mod ?? "?"}:{seen.Name}: {why}");
            else todo.Add((guid, seen));
        }
        if (todo.Count > 0) DefineStandIns([.. todo.OrderBy(t => Array.IndexOf(StandInFamilies, t.Seen.Family))], none);
        if (none.Count > 0)
            Log(LogLevel.Warn, $"{none.Count} placed thing(s) of mods that are not in the game get no stand-in, so the game leaves them out with " +
                               $"what is in them (the world is copied first): {string.Join("; ", none)}");
        return waits;
    }

    private static void DefineStandIns(List<(Guid Guid, SeenPlaced Seen)> todo, List<string> none)
    {
        var t = Content.T;
        var errors = new List<string>();
        if (t != null)
        {
            var list = new JsonArray();
            foreach (var (g, seen) in todo) list.Add(StandIn(g, seen));
            errors = ApplyAdds(t, new() { ["templates"] = list }).Errors;
        }
        // only what the game really holds now counts
        var held = Content.TryGameDataDefinitions(out var defs) ? Held(defs) : [];
        var made = new List<string>(todo.Count);
        foreach (var (g, seen) in todo)
        {
            if (held.Contains(g))
            {
                _standIns.Add(g);
                made.Add($"{seen.Mod ?? "?"}:{seen.Name}");
                continue;
            }
            var prefix = $"templates.add {seen.Name}: ";
            var why = errors.FirstOrDefault(e => e.StartsWith(prefix, StringComparison.Ordinal))?[prefix.Length..] ??
                      defs.FirstOrDefault(d => d.Guid == g)?.Error ?? "kiln.gamedata did not register it";
            none.Add($"{seen.Mod ?? "?"}:{seen.Name}: {why}");
        }
        if (made.Count > 0) Log(LogLevel.Info, $"{made.Count} stand-in(s) for placed things of mods that are not loaded: {Names(made)}");
    }

    private static HashSet<Guid> Held(IReadOnlyList<GameDataDefinition> defs) =>
        [.. defs.Where(d => d.Section == GameDataSection.Templates && d is { IsPlaceholder: true, State: "registered" }).Select(d => d.Guid)];

    /// <summary>A mod defined a template that a stand-in is in the game for: kiln.gamedata keeps the stand-in for this run. A mod that
    /// does so at every start would never have its own again, so the next save notes it (<see cref="SeenPlaced.Late"/>).</summary>
    internal static void DefinedLate(Guid guid) => _metStandIn.Add(guid);

    private static JsonObject StandIn(Guid guid, SeenPlaced seen)
    {
        var components = seen.Components!;
        var fields = new JsonObject();  // the slots of a new inventory, where the game reads them
        if (components.Contains("InventorySetup") && seen.Slots is not null)
        {
            fields["InventorySetup.genericSlotCount"] = seen.Slots;
            fields["InventorySetup.availableSlotCount"] = seen.Slots;
        }
        if (components.Contains("InventorySetupOverwrite") && seen.Slots is not null) fields["InventorySetupOverwrite.genericSlotCount"] = seen.Slots;
        return new JsonObject
        {
            ["guid"] = guid.ToString("D"),
            ["name"] = seen.Name,
            ["base"] = seen.Root,
            ["fields"] = fields,
            ["placeholder"] = new JsonObject { ["mod"] = seen.Mod ?? "?", ["components"] = new JsonArray([.. components.Select(c => (JsonNode)c)]) },
        };
    }

    // The save about to be made holds no placed thing of a template the game has not got: the record says the same from here on.
    private static void RecordSaved(uint revision)
    {
        if (!Ensure() || !Saves.WorldDataReady) return;
        var rec = AsKiln(() => WorldData.Get<Record>(Key));
        var dirty = Interlocked.Exchange(ref _dirty, 0) != 0;
        if (Content.TryGameDataDefinitions(out var defs))
        {
            Update(rec, defs, saving: true);
        }
        else if (Content.GD != null)
        {
            if (dirty) Volatile.Write(ref _dirty, 1);
            FlushUnsureForSave(rec);  // not known what else the game has: keep existing record plus deferred unsure templates
            return;
        }
        else
        {
            _live.Clear();  // no game data service in this run: no mod's template is in the game
        }
        // a template the game still has stays, whatever Kiln's list says of it now (a reload refused its new definition): the save
        // keeps its placed things unless the template is never saved. So does a stand-in's: the next start needs the record to make it again
        foreach (var key in rec.Placed.Keys.Where(k => !_live.Contains(k)).ToList())
            if (!Guid.TryParse(key, out var g) || !_standIns.Contains(g) && (TemplateOf(g) is not { LoadedByGame: true } info || IsSaved(info) == false))
                rec.Placed.Remove(key);
        // not while this load's copy failed or is still being made: the next start asks for it again
        if (_loadedWorld?.Copy is not { } copy || copy.IsCompletedSuccessfully && copy.Result.Kept)
            foreach (var (key, seen) in rec.Placed)
                if (Guid.TryParse(key, out var g) && _standIns.Contains(g)) seen.StoodIn = true;
        foreach (var (key, seen) in rec.Placed)
            if (!Guid.TryParse(key, out var g)) continue;
            else if (_live.Contains(key)) seen.Late = _firstLoad?.Contains(g) == false;
            else if (_metStandIn.Contains(g)) seen.Late = true;
        rec.PlacedAt = revision;
    }

    private static void CheckLoaded(bool force)
    {
        if (_loadedWorld is not { Checked: false } w) return;
        if (!Ensure()) return;
        if (!Saves.WorldDataReady)
        {
            if (!force) return;  // its record is read again and again; at the first save at the latest the core looks itself
            w.Checked = true;
            w.Unread = true;
            StartCopy(w, [], []);
            return;
        }
        if (Content.TryGameDataDefinitions(out var defs)) _standIns.IntersectWith(Held(defs));  // one of an earlier world the game did not take again is none
        else if (Content.GD != null && !force) return;
        w.Checked = true;
        try
        {
            Compare(w, defs);
        }
        catch (Exception e)
        {
            w.Doubt = $"could not be compared with its last save ({e.Message})";
            StartCopy(w, [], []);
        }
    }

    private static void Compare(LoadedWorld w, IReadOnlyList<GameDataDefinition> defs)
    {
        var rec = AsKiln(() => WorldData.Get<Record>(Key));
        var here = new HashSet<Guid>(defs.Where(InGame).Select(d => d.Guid));
        bool Gone(Guid g) => !here.Contains(g) && TemplateOf(g) is not { LoadedByGame: true };
        var placed = new List<MissingThing>();
        var kept = new List<MissingThing>();  // missing, but in the world as stand-ins
        var items = new List<MissingThing>();
        var newlyKept = false;  // one that no earlier save held as a stand-in: the world with the mod's own is not copied yet
        // players know a thing by the item that places it: a template has no name of its own for them
        var placedBy = new Dictionary<Guid, MissingContent.SavedItem>();
        foreach (var item in MissingContent.AtLastSave)
        {
            if (PlacedEntity(item.Definition) is { } g) placedBy.TryAdd(g, item);
            if (item.Lost) items.Add(new(item.Mod, item.Name, item.DisplayName));
        }
        foreach (var (key, seen) in rec.Placed)
        {
            if (!Guid.TryParse(key, out var g) || !_standIns.Contains(g) && !Gone(g)) continue;
            (_standIns.Contains(g) ? kept : placed).Add(new(seen.Mod, seen.Name, seen.DisplayName ?? placedBy.GetValueOrDefault(g)?.DisplayName));
            newlyKept |= _standIns.Contains(g) && !seen.StoodIn;
        }
        // a world last saved by a Kiln before 0.2.0-dev.33.23 has no templates in its record: the items that place them name them
        if (rec.PlacedAt == 0)
            foreach (var (g, item) in placedBy)
                if (!rec.Placed.ContainsKey(g.ToString("D")) && Gone(g)) placed.Add(new(item.Mod, item.Name, item.DisplayName));
        if (placed.Count == 0 && items.Count == 0 && kept.Count == 0)
        {
            var match = WorldData.Loaded;
            if (match == DataMatch.None)
            {
                Log(LogLevel.Info, $"world {w.Id}: Kiln has no record of its saves (it was never saved with Kiln in this game folder, or its " +
                                   "kiln/data folder was not kept with it), so whether things from mods are missing from it is not known; Kiln " +
                                   "makes no copy of it before its first save");
                return;
            }
            if (rec.PlacedAt != 0)
            {
                // noted and all there; a record of an earlier save only knows what was there then
                if (match == DataMatch.Older)
                    Log(LogLevel.Info, $"world {w.Id} was saved without this Kiln since Kiln's last record of it (from another game folder, or " +
                                       "without Kiln): nothing that record names is missing, what mods placed after it is not known, and Kiln makes " +
                                       "no copy of it before its first save");
                return;
            }
            w.Unlisted = true;
        }
        // nothing is lost and nothing stands in for the first time: no copy. One at every start would in time push out a copy that
        // holds something lost later (save_backup.h kKeepPerWorld)
        else if (placed.Count == 0 && items.Count == 0 && !newlyKept)
        {
            SayKept(w, kept, "");
            return;
        }
        StartCopy(w, placed, items, kept);
    }

    private static void SayKept(LoadedWorld w, IReadOnlyCollection<MissingThing> kept, string end) =>
        Log(LogLevel.Warn, $"world {w.Id} holds things from mods that this start does not have, which stay in it as plain ones of the " +
                           $"game until the mod is back: {ByMod(kept)}{end}");

    /// <summary>Something of a mod that the world was saved with and this start does not have.</summary>
    internal sealed record MissingThing(string? Mod, string Name, string? DisplayName)
    {
        /// <summary>"mod:name", for the copy's backup.json and a support report.</summary>
        public string Label => $"{Mod ?? "?"}:{Name}";
        public string Friendly => GameDataMissing.Friendly(DisplayName, Mod, Name);
    }

    /// <summary>What players know it by, else its name without the parts Kiln adds ("chestmod.big_chest.prop": "big_chest").</summary>
    internal static string Friendly(string? displayName, string? mod, string name)
    {
        // on one line, as kiln.log and the Doctor read it: a name a mod wrote on two lines would cut its line in two
        if (displayName is not null && System.Text.RegularExpressions.Regex.Replace(displayName, @"[\s\p{Cc}]+", " ").Trim() is { Length: > 0 } shown)
            return shown;
        if (mod is not null && name.StartsWith(mod + ".", StringComparison.OrdinalIgnoreCase)) name = name[(mod.Length + 1)..];
        foreach (var kind in (string[])[".prop", ".station"])
            if (name.Length > kind.Length && name.EndsWith(kind, StringComparison.Ordinal)) return name[..^kind.Length];
        return name;
    }

    /// <summary>The things by mod, and what is wrong with the mod: "chestmod (not loaded): Big Chest, Small Chest".</summary>
    internal static string ByMod(IReadOnlyCollection<MissingThing> things) =>
        string.Join("; ", things.GroupBy(t => t.Mod ?? "?", StringComparer.OrdinalIgnoreCase).OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
            .Select(g => $"{g.Key} ({(Mods.IsLoaded(g.Key) ? "loaded, but without these: see its errors and warnings above" : "not loaded")}): " +
                         Names([.. g.Select(t => t.Friendly).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)])));

    /// <summary>The template an item places (its equipment.placedEntity), from its recorded definition; null: none of its
    /// own, one it throws or shoots, or a glider's wing (those are gone before any save).</summary>
    internal static Guid? PlacedEntity(string definition)
    {
        if (!definition.Contains("placedEntity", StringComparison.Ordinal)) return null;
        try
        {
            if (JsonNode.Parse(definition) is not JsonObject o) return null;
            if (o["fields"] is JsonObject fields && fields.Any(f => f.Key.StartsWith("equipment.placedEntityLocalSpawnVelocity", StringComparison.Ordinal)))
                return null;
            if (o["base"] is JsonValue b && b.TryGetValue<string>(out var item) && GameGliders.Known(item)) return null;
            return (o["refs"] as JsonObject)?["equipment.placedEntity"] is JsonValue v && v.TryGetValue<string>(out var text) &&
                   Guid.TryParse(text, out var g) && g != Guid.Empty ? g : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    internal static string Names(IReadOnlyCollection<string> names, int most = 12) =>
        string.Join(", ", names.Take(most)) + (names.Count > most ? $" and {names.Count - most} more" : "");

    private static string Capital(string text) => text.Length == 0 ? text : char.ToUpperInvariant(text[0]) + text[1..];

    // The launcher's Doctor reads these lines (crates/kiln-manage/src/doctor/missing_content.rs): "world <id> was saved with things
    // from mods that this start does not have. <What>. Whatever of them ...",
    // "the copy of world <id> from before that is <folder> in the game folder" and "world <id> is NOT copied (<why>)".
    private static void StartCopy(LoadedWorld w, IReadOnlyCollection<MissingThing> placed, IReadOnlyCollection<MissingThing> items,
                                  IReadOnlyCollection<MissingThing>? kept = null)
    {
        kept ??= [];
        var gone = placed.Concat(items).Concat(kept).ToList();
        w.Missing = [.. gone.Select(t => t.Label).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];
        w.AllKept = kept.Count > 0 && placed.Count == 0 && items.Count == 0 && w is { Doubt: null, Unread: false, Unlisted: false };
        var what = new List<string>(2);
        if (placed.Count > 0) what.Add($"placeable things: {ByMod(placed)}");
        if (items.Count > 0) what.Add($"items that may have been in its chests: {ByMod(items)}");
        // these two: the core copies the world only if Kiln's record of that save holds things from mods (save_backup.cpp run_world);
        // it reads the record's files itself. No record of that save (the game saved the world without Kiln since) is no copy
        if (w.Doubt is { } doubt)
            Log(LogLevel.Error, $"world {w.Id} {doubt}: whether everything mods placed in it is still there is not known, so it is copied " +
                                "before its first save if Kiln's record of its last save holds things from mods");
        else if (w.Unread)
            Log(LogLevel.Warn, $"Kiln's record of world {w.Id ?? "(not known)"} cannot be read now, so whether something from a mod is missing is not known: the world " +
                               "is copied before its first save if Kiln's record of its last save holds things from mods");
        else if (w.Unlisted)
            Log(LogLevel.Info, $"world {w.Id} was last saved by a Kiln before 0.2.0-dev.33.23, which did not note what mods placed in it: whether " +
                               "all of it is still there is not known, so the world is copied once, before its first save");
        else if (placed.Count > 0 || items.Count > 0)
            Log(LogLevel.Warn, $"world {w.Id} was saved with things from mods that this start does not have. " +
                               $"{Capital(string.Join("; and ", what))}. Whatever of them was placed in it" +
                               $"{(items.Count > 0 ? ", or lay in its chests" : "")}, the game left out when it loaded the world, with what was " +
                               "inside. Its next save makes that final, so Kiln copies the world first");
        if (kept.Count > 0) SayKept(w, kept, w.AllKept ? ". Kiln copies the world first all the same" : "");
        if (w.File is not { } file)
        {
            w.Copy = Task.FromResult(new CopyAnswer("failed", null, "Kiln does not know which file the world was loaded from", 0));
            return;
        }
        w.Copy = StartCopy(new JsonObject
        {
            ["world"] = w.Id ?? "",
            ["revision"] = w.Revision,
            ["file"] = file,
            ["note"] = w.Doubt is not null ? "Made because Kiln could not tell whether things from mods are missing from this world"
                : w.Unread ? "Made because Kiln could not read its record of this world"
                : w.Unlisted ? "Made once, before the first save by a Kiln that notes what mods placed in a world"
                : $"Made before this world was saved without: {Names([.. gone.Select(t => $"{t.Friendly} ({t.Mod ?? "?"})").Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)])}",
            ["missing"] = new JsonArray([.. w.Missing.Select(m => (JsonNode)m)]),
            ["unknown"] = w.Doubt is not null || w.Unread,  // nothing known, so pruned like a loss: this may repeat at every start
        });
    }

    private static Task<CopyAnswer> StartCopy(JsonObject request)
    {
        var table = Backend.Current.Service(CopyTable.Service, CopyTable.Version);
        var text = request.ToJsonString();
        var before = _lastCopy;
        return _lastCopy = Task.Run(() =>
        {
            before?.Wait();  // never faults (Copy catches)
            return Copy(table, text);
        });
    }

    // At most SaveWaitLimit, and only in the first save after a load that missed something. Past it the save goes on, and the
    // game writes over the file in place while the copy may still read it: the copy reads the file a second time at its end
    // (save_backup.cpp run_world), so one that was overtaken is thrown away and said to have failed. The saves after that one
    // do not wait again: the file they write over is not the loaded one any more.
    private static void WaitForCopy()
    {
        if (_loadedWorld is not { Told: false, Waited: false, Copy: { } copy } w) return;
        w.Waited = true;
        var began = System.Diagnostics.Stopwatch.GetTimestamp();
        if (!copy.IsCompleted && !copy.Wait(SaveWaitLimit))
        {
            Log(LogLevel.Error, $"the copy of world {w.Id} is not finished after {SaveWaitLimit.TotalSeconds:F0} s; the game saves now");
            return;
        }
        var ms = System.Diagnostics.Stopwatch.GetElapsedTime(began).TotalMilliseconds;
        if (ms > 5) Log(LogLevel.Info, $"the first save waited {ms:F0} ms for the copy of the world");
        Tell(w);
    }

    private static void Tell(LoadedWorld w)
    {
        w.Told = true;
        var a = w.Copy!.Result;
        // nothing is known to be missing from these: the copy is all there is to say
        var id = w.Id ?? "(not known)";
        // "nothing": Kiln's record of that save holds nothing from mods, or there is no record of that save (not that it held nothing)
        if ((w.Unread || w.Doubt is not null) && a.Outcome == "nothing")
            Log(LogLevel.Info, $"world {id}: Kiln has no record of things from mods in its last save, so no copy is made");
        else if (w.Unlisted || w.Unread || w.Doubt is not null)
            Log(a.Kept ? LogLevel.Info : LogLevel.Error, a.Kept
                ? $"world {id} as it was loaded (revision {w.Revision}) is copied in {CopyFolder(a)} ({a.Ms:F0} ms)"
                : $"world {id} is NOT copied ({WhyNot(a)})");
        else if (w.AllKept)
            Log(a.Kept ? LogLevel.Info : LogLevel.Warn, a.Kept
                ? $"world {id} as it was loaded (revision {w.Revision}) is copied in {CopyFolder(a)} ({a.Ms:F0} ms); nothing was lost when it was loaded"
                : $"world {id} is NOT copied ({WhyNot(a)}); nothing was lost when it was loaded");
        else if (a.Kept)
            Log(LogLevel.Warn, $"the copy of world {id} from before that is {CopyFolder(a)} ({a.Ms:F0} ms). To have the things back: stop the game or " +
                               "the server, install the mod again or repair its block, restore that copy in the Kiln Launcher (Backups), then start. Do it before " +
                               "you play on: the copy has nothing of what happens in the world from now on");
        else
            Log(LogLevel.Error, $"world {id} is NOT copied ({WhyNot(a)}). Whatever the world held of the missing things is gone from it with " +
                                "its next save. Copy the save folder yourself now; its \"backup\" folder has the game's own older saves");
    }

    // The copy's folder as the player finds it: the core's full path is Wine's on Linux, and names the player's folders.
    private static string CopyFolder(CopyAnswer a)
    {
        var folder = a.Folder ?? "";
        return $"kiln/backups/new-build/{folder[(folder.LastIndexOfAny(['/', '\\']) + 1)..]} in the game folder";
    }

    /// <summary>kiln.internal.boot (native/core/src/boot_internal.h) up to copy_world.</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct CopyTable
    {
        public const string Service = "kiln.internal.boot";
        public const uint Version = 1;
        public uint Size, V;
        public nint BootId;
        public delegate* unmanaged[Cdecl]<NativeStr, byte*, nuint, nuint*, int> CopyWorld;
    }

    // A pool thread: reads and writes files until the copy is complete.
    private static CopyAnswer Copy(nint table, string request)
    {
        var t = (CopyTable*)table;
        if (t == null || t->Size < (uint)sizeof(CopyTable) || t->CopyWorld == null)
            return new CopyAnswer("failed", null, "this Kiln core cannot copy a world (kiln-core.dll is older than kiln/host)", 0);
        const int cap = 1 << 16;
        var buf = (byte*)NativeMemory.Alloc(cap);
        try
        {
            using var q = new ContentNative.Utf8(request);
            nuint len = 0;
            var rc = t->CopyWorld(q.Str, buf, cap, &len);
            if (rc != ContentNative.Ok) return new CopyAnswer("failed", null, $"the core refused the copy ({ContentNative.Message(rc)})", 0);
            var o = JsonNode.Parse(System.Text.Encoding.UTF8.GetString(buf, (int)len)) as JsonObject;
            return new CopyAnswer((string?)o?["outcome"] ?? "failed", (string?)o?["folder"], (string?)o?["reason"], (double?)o?["ms"] ?? 0);
        }
        catch (Exception e)
        {
            return new CopyAnswer("failed", null, e.Message, 0);
        }
        finally
        {
            NativeMemory.Free(buf);
        }
    }
}
