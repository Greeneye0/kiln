// SPDX-License-Identifier: MIT
// What a placed thing does when used, beyond what its game components say, on the server world (dedicated server and host):
//  - the checks of an interaction on the player (states, code): kiln.gameplay's InteractEvent is the game's AcceptOfferedInteractionEvent in the Pre of the step that
//    handles it, and a cancel turns it into the game's own DeclinedInteraction, so the host never accepts and the guest's sequence ends (docs/re/gameplay.md 4).
//  - effects once the game accepted: InteractionResultEvent, the next step's Pre; so is a rarity upgrade (UpgradeStations).
//  - beds: the last spawn bed a player slept in (in this world) is where a respawn's teleport goes (TeleportEvent), and a night ends when every player in the world sleeps in a bed that says so.
//  - doors that say Sides: a player on the other side of the door is declined as a failed check is.
// Nothing subscribes until a block needs it, and only on the server world. A player's action events (Kiln.Players) see the interaction sequence start, but the accept event is
// already sent by then, so they can't refuse it: the checks are on the accept itself.
using System.Text.Json.Nodes;

namespace Kiln;

internal static class InteractRuntime
{
    internal sealed record Entry(string Mod, string Block, Guid? Effects, Guid? Refused, PlayerStateId[]? When, PlayerStateId[]? Unless, Func<Player, bool>? If,
        UpgradeStations.Station? Upgrade = null);
    private sealed record Bed(string Mod, string Block, bool SpawnPoint, bool SkipsNight);
    private sealed record Door(string Mod, string Block, DoorSide Sides);

    private static readonly object Gate = new();
    private static readonly Dictionary<Guid, Entry> Entries = new();
    private static readonly Dictionary<Guid, Bed> Beds = new();
    private static readonly Dictionary<Guid, Door> Doors = new();
    private static IDisposable? _tick, _attempts, _results, _teleports;
    private static JsonObject? _spawns;
    private static string? _spawnFile, _settled;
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
            _spawnFile ??= SpawnFile(mod.Id);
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
        if (step % 50 == 29) SettleNewWorld();
        if (step % 50 == 9) Night(step);
    }

    // From the service's own tick, so that the subscriptions are the service's.
    private static void Subscribe()
    {
        lock (Gate)
        {
            if (Doors.Count > 0 || Entries.Values.Any(e => e.When != null || e.Unless != null || e.If != null)) _attempts ??= Events.On<InteractEvent>(OnAttempt);
            if (Entries.Values.Any(e => e.Effects != null || e.Upgrade != null) || Beds.Values.Any(b => b.SpawnPoint)) _results ??= Events.On<InteractionResultEvent>(OnResult);
            if (Beds.Values.Any(b => b.SpawnPoint)) _teleports ??= Events.On<TeleportEvent>(OnTeleport);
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
        if ((entry?.Effects == null && entry?.Upgrade == null && bed is not { SpawnPoint: true }) || !IsPlayer(e.Guest)) return;
        Run(entry?.Effects, e.Guest, entry?.Block ?? "");
        if (entry?.Upgrade is { } upgrade) _ = UpgradeStations.Use(e.Guest, e.Host, upgrade);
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

    // The file: "worlds": { a world's id (Saves.WorldId, as kiln/data/worlds names it): { player: bed } }, and for a world that has no id before its
    // first save "new". A bed is kept by its place and template, so one that is gone is no spawn point. A player's bed at the top, beside "worlds", is of
    // a Kiln that kept one for all worlds: nothing says which world it was in, so it counts where such a bed stands, and stays in the file.
    private const string Worlds = "worlds", NewWorld = "new";

    private static JsonObject Spawns()
    {
        if (_spawns != null) return _spawns;
        _spawns = new();
        try
        {
            if (_spawnFile != null && File.Exists(_spawnFile) && JsonNode.Parse(File.ReadAllText(_spawnFile)) is JsonObject o) _spawns = o;
        }
        catch (Exception x) when (x is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            // the next bed writes the file: what is in it stays beside it
            var aside = _spawnFile + ".unreadable";
            try { File.Copy(_spawnFile!, aside, overwrite: true); }
            catch (Exception y) when (y is IOException or UnauthorizedAccessException) { aside = "(no copy: " + y.Message + ")"; }
            BlocksBridge.Log(LogLevel.Warn, $"blocks: spawn beds: {_spawnFile} is not readable: {x.Message}. It is kept as {aside}");
        }
        return _spawns;
    }

    private static string? WorldKey() => _testWorld != null ? _testWorld() : Saves.WorldId;

    // The beds of one world, by player. Null: it has none (and make is false).
    private static JsonObject? BedsOf(string world, bool make = false)
    {
        var all = Spawns();
        if (all[Worlds] is not JsonObject worlds)
        {
            if (!make) return null;
            all[Worlds] = worlds = new JsonObject();
        }
        if (worlds[world] is JsonObject beds) return beds;
        if (!make) return null;
        worlds[world] = beds = new JsonObject();
        return beds;
    }

    /// <summary>A new world has a name from its first save on: the beds slept in before are filed under it. One whose bed doesn't stand here is another new world's.</summary>
    internal static void SettleNewWorld()
    {
        if (WorldKey() is not { } world)
        {
            _settled = null;
            return;
        }
        List<(string Player, JsonObject Bed)> early;
        lock (Gate)
        {
            if (_settled == world) return;
            _settled = world;
            if (BedsOf(NewWorld) is not { Count: > 0 } beds) return;
            early = [.. beds.Where(x => x.Value is JsonObject).Select(x => (x.Key, x.Value!.AsObject()))];
        }
        early.RemoveAll(x => Standing(x.Bed) == null);
        lock (Gate)
        {
            var moved = false;
            foreach (var (player, bed) in early)
            {
                if (BedsOf(NewWorld)?[player] != bed || BedsOf(world)?[player] != null) continue;
                BedsOf(NewWorld)!.Remove(player);
                BedsOf(world, make: true)![player] = bed;
                moved = true;
            }
            if (moved) Save();
        }
    }

    /// <summary>Set by tests that run without a game: the file (read again), the open world's name and which beds stand in it. Null: the game's again.</summary>
    internal static void UseForTests(string? file, Func<string?>? world, Func<Guid, WorldPosition, bool>? stands)
    {
        lock (Gate) (_spawnFile, _spawns, _settled, _testWorld, _testStands) = (file, null, null, world, stands);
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
        var world = WorldKey() ?? NewWorld;
        lock (Gate)
        {
            BedsOf(world, make: true)![key] = new JsonObject { ["x"] = at.X, ["y"] = at.Y, ["z"] = at.Z, ["template"] = template.ToString(), ["entity"] = entity };
            Save();
        }
    }

    private static void SleptIn(EntityId guest, EntityId bed, Bed b)
    {
        if (PlayerKey(guest) is { } key) SleptIn(guest, bed, key);
    }

    private static void Save()
    {
        if (_spawnFile == null) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_spawnFile)!);
            File.WriteAllText(_spawnFile + ".tmp", Spawns().ToJsonString());
            File.Move(_spawnFile + ".tmp", _spawnFile, overwrite: true);
        }
        catch (Exception x) when (x is IOException or UnauthorizedAccessException)
        {
            BlocksBridge.Log(LogLevel.Warn, $"blocks: spawn beds: cannot write {_spawnFile}: {x.Message}");
        }
    }

    /// <summary>Where a player with this key comes back in the open world, if their bed still stands. For tests.</summary>
    internal static WorldPosition? SpawnOf(string key)
    {
        var world = WorldKey();
        JsonObject? own, early, old;
        lock (Gate)
        {
            own = world != null ? BedsOf(world)?[key] as JsonObject : null;
            early = BedsOf(NewWorld)?[key] as JsonObject;
            old = Spawns()[key] as JsonObject;
        }
        if (own != null) return Standing(own);
        return (early != null ? Standing(early) : null) ?? (old != null ? Standing(old) : null);
    }

    // Where one comes back at this bed. Null: it doesn't stand there any more, or not in this world.
    private static WorldPosition? Standing(JsonObject bed)
    {
        var at = new WorldPosition((double)bed["x"]!, (double)bed["y"]!, (double)bed["z"]!);
        var template = Guid.Parse((string)bed["template"]!);
        var up = new WorldPosition(at.X, at.Y + 0.6, at.Z);
        if (_testStands != null) return _testStands(template, at) ? up : null;
        // one within a quarter metre, of the same template
        foreach (var e in Spawn.Find(template, at, 0.25, 4))
            if (World.Position(e) is { } p && Math.Abs(p.X - at.X) < 0.25 && Math.Abs(p.Z - at.Z) < 0.25) return up;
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
