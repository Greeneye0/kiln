// SPDX-License-Identifier: MIT
// What a placed thing does when used, beyond what its game components say, on the server world (dedicated server and host):
//  - the checks of an interaction on the player (states, code): kiln.gameplay's InteractEvent is the game's AcceptOfferedInteractionEvent in the Pre of the step that
//    handles it, and a cancel turns it into the game's own DeclinedInteraction, so the host never accepts and the guest's sequence ends (docs/re/gameplay.md 4).
//  - effects once the game accepted: InteractionResultEvent, the next step's Pre; so is a rarity upgrade (UpgradeStations) and a text window (PlacedTexts).
//  - beds: the last spawn bed a player slept in (in this world) is where a respawn's teleport goes (TeleportEvent), and a night ends when every player in the world sleeps in a bed that says so.
//  - doors that say Sides: a player on the other side of the door is declined as a failed check is.
// Nothing subscribes until a block needs it, and only on the server world. A player's action events (Kiln.Players) see the interaction sequence start, but the accept event is
// already sent by then, so they can't refuse it: the checks are on the accept itself.
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Kiln;

internal static class InteractRuntime
{
    internal sealed record Entry(string Mod, string Block, Guid? Effects, Guid? Refused, PlayerStateId[]? When, PlayerStateId[]? Unless, Func<Player, bool>? If,
        UpgradeStations.Station? Upgrade = null, string? Write = null);
    private sealed record Bed(string Mod, string Block, bool SpawnPoint, bool SkipsNight);
    private sealed record Door(string Mod, string Block, DoorSide Sides);

    private static readonly object Gate = new();
    private static readonly Dictionary<Guid, Entry> Entries = new();
    private static readonly Dictionary<Guid, Bed> Beds = new();
    private static readonly Dictionary<Guid, Door> Doors = new();
    private static IDisposable? _tick, _attempts, _results, _teleports, _saved;
    private static JsonObject? _spawns;
    private static string? _spawnFile, _pending;
    private static int _pendingSession;
    // set by tests: the open world's name, and whether a bed of this template stands there
    private static Func<string?>? _testWorld;
    private static Func<Guid, WorldPosition, bool>? _testStands;
    private static ulong _nightSkipped;

    private static bool ServerSide => Client.IsDedicatedServer || Client.IsHosting;

    /// <summary>What Kiln does for a template's interaction. A mod that makes its blocks again replaces it.</summary>
    public static void Add(ModBlocks mod, Guid template, Entry e)
    {
        lock (Gate)
        {
            Entries[template] = e;
            _tick ??= BlocksBridge.AddTick("kiln blocks interactions", OnTick);
        }
    }

    public static void AddBed(ModBlocks mod, Guid template, string block, bool spawnPoint, bool skipsNight)
    {
        lock (Gate)
        {
            Beds[template] = new Bed(mod.Id, block, spawnPoint, skipsNight);
            if (spawnPoint) _spawnFile ??= SpawnFile(mod.Id);
            _tick ??= BlocksBridge.AddTick("kiln blocks interactions", OnTick);
        }
    }

    /// <summary>A door that can be used from one side only: a player on the other is declined.</summary>
    public static void AddDoor(ModBlocks mod, Guid template, string block, DoorSide sides)
    {
        lock (Gate)
        {
            Doors[template] = new Door(mod.Id, block, sides);
            _tick ??= BlocksBridge.AddTick("kiln blocks interactions", OnTick);
        }
    }

    /// <summary>A mod makes its blocks again or goes: its interactions and beds say nothing until they are made again.</summary>
    internal static void Forget(string mod)
    {
        lock (Gate)
        {
            foreach (var k in Entries.Where(x => x.Value.Mod == mod).Select(x => x.Key).ToList()) Entries.Remove(k);
            foreach (var k in Beds.Where(x => x.Value.Mod == mod).Select(x => x.Key).ToList()) Beds.Remove(k);
            foreach (var k in Doors.Where(x => x.Value.Mod == mod).Select(x => x.Key).ToList()) Doors.Remove(k);
        }
    }

    /// <summary>The checks and effects for a template, for tests.</summary>
    internal static Entry? EntryOf(Guid template)
    {
        lock (Gate) return Entries.GetValueOrDefault(template);
    }

    private static Guid? TemplateOf(EntityId e) => Spawn.Inspect(e)?.Template;

    private static void OnTick(ulong step)
    {
        if (!ServerSide) return;
        if (step % 10 == 4) Subscribe();
        if (step % 50 == 29 && _pending != null) SettleNewWorld();
        if (step % 50 == 9) Night(step);
    }

    // From the service's own tick, so that the subscriptions are the service's.
    private static void Subscribe()
    {
        lock (Gate)
        {
            if (Doors.Count > 0 || Entries.Values.Any(e => e.When != null || e.Unless != null || e.If != null)) _attempts ??= Events.On<InteractEvent>(OnAttempt);
            if (Entries.Values.Any(e => e.Effects != null || e.Upgrade != null || e.Write != null) || Beds.Values.Any(b => b.SpawnPoint)) _results ??= Events.On<InteractionResultEvent>(OnResult);
            if (Beds.Values.Any(b => b.SpawnPoint))
            {
                _teleports ??= Events.On<TeleportEvent>(OnTeleport);
                // The first save may be the shutdown save. There need not be another tick before the next world opens.
                _saved ??= Events.On<WorldSavedEvent>(e => { if (e.Success && _pending != null) SettleNewWorld(); });
            }
        }
    }

    // ---- checks and effects --------------------------------------------------------------------------------------------

    /// <summary>Which side of a door a guest stands on: the door's +z is its front (the side the game's directional interaction takes for its front way), turned about the vertical by its yaw.
    /// Null: either is unknown (the door or the guest is gone).</summary>
    internal static DoorSide? SideOf(EntityId host, EntityId guest)
    {
        if (Spawn.Inspect(host) is not { } h || World.Position(guest) is not { } g) return null;
        var yaw = h.YawDegrees * Math.PI / 180;
        var along = (g.X - h.Position.X) * Math.Sin(yaw) + (g.Z - h.Position.Z) * Math.Cos(yaw);
        return along >= 0 ? DoorSide.Front : DoorSide.Back;
    }

    /// <summary>Whether a guest may use a thing of this template now. Null: Kiln has nothing to say about it. <paramref name="host"/>: the thing itself, for the checks that need where it stands.</summary>
    internal static bool? Allows(EntityId guest, Guid template, EntityId host = default)
    {
        Entry? e;
        Door? door;
        lock (Gate)
        {
            e = Entries.GetValueOrDefault(template);
            door = Doors.GetValueOrDefault(template);
        }
        // a guest the door can't place (no position) is let through: the game's own checks decide
        if (door is { Sides: not DoorSide.Both } && !host.IsNone && SideOf(host, guest) is { } side && side != door.Sides) return false;
        if (e == null || (e.When == null && e.Unless == null && e.If == null)) return door is { Sides: not DoorSide.Both } ? true : null;
        if (e.When is { } when && !when.Any(s => PlayerStates.Is(guest, s))) return false;
        if (e.Unless is { } unless && unless.Any(s => PlayerStates.Is(guest, s))) return false;
        if (e.If is { } check)
        {
            try
            {
                var player = (Players.Available ? Players.Find(guest) : null) ?? new Player { Entity = guest };
                if (!check(player)) return false;
            }
            catch (Exception x)
            {
                BlocksBridge.Log(LogLevel.Warn, $"blocks: block {e.Block}: its check threw: {x.Message}");
                return false;
            }
        }
        return true;
    }

    // A player is a guest that has a player's state: villagers use beds too, and get nothing here.
    private static bool IsPlayer(EntityId guest) => guest.IsPlayer || PlayerStates.Read(guest) != null;

    private static void OnAttempt(InteractEvent e)
    {
        if (e.Canceled || TemplateOf(e.Host) is not { } template) return;
        if (Allows(e.Guest, template, e.Host) != false || !IsPlayer(e.Guest)) return;
        e.Cancel();
        Entry? entry;
        lock (Gate) entry = Entries.GetValueOrDefault(template);
        Run(entry?.Refused, e.Guest, entry?.Block ?? "");
    }

    private static void OnResult(InteractionResultEvent e)
    {
        if (!e.Accepted || TemplateOf(e.Host) is not { } template) return;
        Entry? entry;
        Bed? bed;
        lock (Gate)
        {
            entry = Entries.GetValueOrDefault(template);
            bed = Beds.GetValueOrDefault(template);
        }
        if ((entry?.Effects == null && entry?.Upgrade == null && entry?.Write == null && bed is not { SpawnPoint: true }) || !IsPlayer(e.Guest)) return;
        Run(entry?.Effects, e.Guest, entry?.Block ?? "");
        if (entry?.Upgrade is { } upgrade) _ = UpgradeStations.Use(e.Guest, e.Host, upgrade);
        if (entry?.Write is { } place) PlacedTextRules.Ask(e.Guest, e.Host, place, TextWriteOptions.Default, entry.Mod);
        if (bed is { SpawnPoint: true }) SleptIn(e.Guest, e.Host, bed);
    }

    internal static void Run(Guid? program, EntityId who, string block)
    {
        if (program is not { } g || !World.Exists(who) || World.Position(who) is not { } at) return;
        var started = Abilities.RunProgram(g, at, new ImpactOptions { Root = who, Tag = "blocks-interact" });
        if (started.IsFaulted) BlocksBridge.Log(LogLevel.Warn, $"blocks: block {block}: its program did not start on {who}: {started.Exception?.GetBaseException().Message}");
    }

    // ---- beds -----------------------------------------------------------------------------------------------------------

    private static string? SpawnFile(string mod)
    {
        try { return Path.Combine(Path.GetDirectoryName(BlocksBridge.BlockReportFile(mod))!, "spawn-beds.json"); }
        catch (InvalidOperationException) { return null; }
    }

    // The top level stays a map of objects: older Kiln reads and rewrites those intact. Entries without a world
    // belong to the first named world in which the player's saved template and position actually match.
    private const string Worlds = "worlds", PendingPrefix = "new:";

    // Under Gate. A read error must never turn into an empty cache and a later overwrite.
    private static JsonObject? Spawns()
    {
        if (_spawns != null) return _spawns;
        if (_spawnFile == null) return _spawns = new();
        try
        {
            string text;
            try { text = File.ReadAllText(_spawnFile); }
            catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return _spawns = new(); }
            JsonObject? all = null;
            try
            {
                all = JsonNode.Parse(text, documentOptions: new JsonDocumentOptions { AllowDuplicateProperties = false }) as JsonObject;
                if (all == null) throw new JsonException("expected a list of spawn beds");
                if (all[Worlds] is JsonObject worlds)
                {
                    var damaged = worlds.Where(w => w.Value is not JsonObject).Select(w => w.Key).ToList();
                    foreach (var world in damaged) worlds.Remove(world);
                    if (damaged.Count > 0) throw new JsonException("missing list of beds for a world");
                }
                else if (all.Remove(Worlds)) throw new JsonException("missing list of worlds");
                return _spawns = all;
            }
            catch (JsonException e)
            {
                // Do not replace any earlier recovery copy. If copying fails, the original is the only copy: leave it alone.
                var aside = _spawnFile + ".unreadable." + Guid.NewGuid().ToString("N");
                File.Copy(_spawnFile, aside);
                BlocksBridge.Log(LogLevel.Warn, $"blocks: cannot read the spawn beds. The original is kept at {aside}. {e.Message}");
                return _spawns = all ?? new();
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            BlocksBridge.Log(LogLevel.Warn, $"blocks: cannot read or back up {_spawnFile}. Leaving it alone and trying again on the next use. {e.Message}");
            return null;
        }
    }

    private static string? WorldKey() => _testWorld != null ? _testWorld() :
        SavesRuntime.Store.ProvisionalWorld != Guid.Empty ? null : Saves.WorldId;

    private static JsonObject BedsOf(JsonObject all, string world)
    {
        var worlds = (all[Worlds] ??= new JsonObject()).AsObject();
        return (worlds[world] ??= new JsonObject()).AsObject();
    }

    // Each unsaved world has its own provisional key. Adopt only this session's beds, even if they aren't
    // visible during the save. A later session can recover an interrupted first save by matching a standing bed.
    internal static void SettleNewWorld(bool persist = true)
    {
        lock (Gate)
        {
            if (_pending == null) return;
            if (_pendingSession != SavesRuntime.Store.Session) { _pending = null; return; }
            if (WorldKey() is not { } world || _spawns?[Worlds] is not JsonObject worlds || worlds[_pending] is not JsonObject early) return;
            var name = _pending;
            _pending = null;
            // A world with saved beds already had an id. Never replace them with an unconfirmed set.
            if (worlds.ContainsKey(world)) return;
            worlds.Remove(name);
            worlds[world] = early;
            if (persist) Save();
        }
    }

    /// <summary>Set by tests that run without a game: the file (read again), the open world's name and which beds stand in it. Null: the game's again.</summary>
    internal static void UseForTests(string? file, Func<string?>? world, Func<Guid, WorldPosition, bool>? stands)
    {
        lock (Gate) (_spawnFile, _spawns, _pending, _testWorld, _testStands) = (file, null, null, world, stands);
    }

    private static string? PlayerKey(EntityId guest)
    {
        if (!Players.Available || Players.Find(guest) is not { } p) return null;
        return p.SteamId != 0 ? $"steam:{p.SteamId}" : p.AccountId != 0 ? $"account:{p.AccountId}" : null;
    }

    /// <summary>A player slept in a spawn bed: where they come back after dying. Only players of the roster: others have nothing to come back as.</summary>
    internal static void SleptIn(EntityId guest, EntityId bed, string key)
    {
        if (World.Position(bed) is not { } at || TemplateOf(bed) is not { } template) return;
        Remember(key, at, template, bed.Value);
    }

    internal static void Remember(string key, WorldPosition at, Guid template, uint entity)
    {
        lock (Gate)
        {
            if (Spawns() is not { } all) return;
            SettleNewWorld(persist: false);
            var world = WorldKey();
            if (world == null)
            {
                _pendingSession = SavesRuntime.Store.Session;
                world = _pending ??= PendingPrefix + Guid.NewGuid().ToString("N");
            }
            else if (all[key] is JsonObject old && Standing(old, out _) != null) all.Remove(key);
            BedsOf(all, world)[key] = new JsonObject { ["x"] = at.X, ["y"] = at.Y, ["z"] = at.Z, ["template"] = template.ToString(), ["entity"] = entity };
            Save();
        }
    }

    private static void SleptIn(EntityId guest, EntityId bed, Bed b)
    {
        if (PlayerKey(guest) is { } key) SleptIn(guest, bed, key);
    }

    private static void Save()
    {
        if (_spawnFile == null || _spawns == null) return;
        var tmp = _spawnFile + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_spawnFile)!);
            using (var file = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(file, _spawns);
                file.Flush(flushToDisk: true);
            }
            File.Move(tmp, _spawnFile, overwrite: true);
        }
        catch (Exception x) when (x is IOException or UnauthorizedAccessException)
        {
            try { File.Delete(tmp); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            BlocksBridge.Log(LogLevel.Warn, $"blocks: spawn beds: cannot write {_spawnFile}: {x.Message}");
        }
    }

    /// <summary>Where a player with this key comes back in the open world, if their bed still stands.</summary>
    internal static WorldPosition? SpawnOf(string key)
    {
        lock (Gate)
        {
            if (Spawns() is not { } all) return null;
            SettleNewWorld();
            var world = WorldKey() ?? _pending;
            if (world == null) return null;
            if (all[Worlds]?[world] is JsonObject beds && beds[key] is JsonObject own)
            {
                var at = Standing(own, out var gone);
                if (gone)
                {
                    beds.Remove(key);
                    Save();
                }
                return at;
            }
            if (world == _pending) return null;
            if (all[Worlds] is JsonObject worlds)
                foreach (var (name, value) in worlds)
                    if ((name == "new" || name.StartsWith(PendingPrefix, StringComparison.Ordinal)) && value is JsonObject pending &&
                        Claim(pending) is { } at) return at;
            return Claim(all);

            WorldPosition? Claim(JsonObject source)
            {
                if (source[key] is not JsonObject bed || Standing(bed, out _) is not { } at) return null;
                source.Remove(key);
                BedsOf(all, world)[key] = bed;
                Save();
                return at;
            }
        }
    }

    private static bool Coordinate(JsonNode? node, out double value)
    {
        value = 0;
        return node is JsonValue v && v.TryGetValue(out value) && double.IsFinite(value);
    }

    // A corrupt row, an unloaded mod and a world object whose area streamed out are not evidence of removal.
    private static WorldPosition? Standing(JsonObject bed, out bool gone)
    {
        gone = false;
        if (!Coordinate(bed["x"], out var x) || !Coordinate(bed["y"], out var y) || !Coordinate(bed["z"], out var z) ||
            bed["template"] is not JsonValue id || !id.TryGetValue<string>(out var text) || !Guid.TryParse(text, out var template) || template == Guid.Empty)
            return null;
        var at = new WorldPosition(x, y, z);
        var up = new WorldPosition(x, y + 0.6, z);
        if (_testStands != null)
        {
            if (_testStands(template, at)) return up;
        }
        else
        {
            if (Beds.GetValueOrDefault(template) is not { SpawnPoint: true } || !Spawn.Available || !Spawn.WorldRunning) return null;
            var found = Spawn.Find(template, at, 0.25, 4);
            foreach (var e in found)
                if (World.Position(e) is { } p && Math.Abs(p.X - x) < 0.25 && Math.Abs(p.Z - z) < 0.25) return up;
            if (found.Count > 0) return null; // The position could not be confirmed.
        }
        // As in Kiln.Saves' entity attachments, only a normal placed entity stays loaded across the whole world.
        gone = bed["entity"] is JsonValue entity && entity.TryGetValue<uint>(out var n) && n is > 0 and <= int.MaxValue;
        return null;
    }

    // A respawn is a teleport of a dead player; fast travel is one of a living one.
    private static void OnTeleport(TeleportEvent e)
    {
        if (!e.IsPlayer || !PlayerStates.Is(e.Entity, PlayerStateId.Dead) || PlayerKey(e.Entity) is not { } key || SpawnOf(key) is not { } bed) return;
        BlocksBridge.Log(LogLevel.Info, $"blocks: {key} comes back at their bed ({bed.X:F1}, {bed.Y:F1}, {bed.Z:F1}) instead of ({e.Target.X:F1}, {e.Target.Y:F1}, {e.Target.Z:F1})");
        e.Target = bed;
    }

    /// <summary>Whether this character sleeps in a bed that ends the night.</summary>
    internal static bool SleepsThroughNight(EntityId who)
    {
        if (PlayerStates.Read(who) is not { } s || !s.Is(PlayerStateId.Sleeping) || s.Action is not { Host: var host } || host.IsNone) return false;
        if (TemplateOf(host) is not { } template) return false;
        lock (Gate) return Beds.GetValueOrDefault(template) is { SkipsNight: true };
    }

    // Every 50 steps at night: when every player in the world sleeps in such a bed, the clock goes forward to the morning, as the admin menu's time does. Once a night.
    private static void Night(ulong step)
    {
        lock (Gate)
            if (!Beds.Values.Any(b => b.SkipsNight)) return;
        if (!Time.Available || !Time.TryGetState(out var t) || t.IsDay || !Players.Available) return;
        var players = Players.All.Where(p => p.InGame && !p.Entity.IsNone).ToList();
        if (players.Count == 0 || !players.All(p => SleepsThroughNight(p.Entity))) return;
        if (_nightSkipped != 0 && step - _nightSkipped < 600) return;
        _nightSkipped = step;
        BlocksBridge.Log(LogLevel.Info, $"blocks: all {players.Count} player(s) sleep at {t.Clock}: morning comes ({Time.Format(t.DayStart)})");
        Time.Set(t.DayStart);
    }
}
