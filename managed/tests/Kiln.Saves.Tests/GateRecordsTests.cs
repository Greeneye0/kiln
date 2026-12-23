// SPDX-License-Identifier: MIT
// The Gate's records saved with the world (G1b; GateRecords.cs, GateKeys.cs, DESIGN 2.5): the gate/<registry> bundles ride
// the same generation as every mod's data and come back to the core at the next load; without the core the loaded bundles
// are written back unchanged; and Kiln.Saves' keys: a creature's place through the strict EntityData scope kiln:gate (found
// after a restart, waiting while it streams in, never a guess between two), characters (away while not in game), the world,
// pets, and the mod states of the load rules (Q2: installed but not loaded is set aside).
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;
using static Kiln.InstanceHarness;

namespace Kiln;

[Collection("instance data")]
public sealed class GateRecordsTests : IDisposable
{
    private readonly InstanceHarness _h = new("gate-unit");
    private readonly FakeCore _core = new();

    private sealed class FakeCore : GateRecords.ICore
    {
        public readonly List<(List<(string Scope, string Text)> Bundles, uint Revision)> Loads = [];
        public List<(string Scope, string Text)>? Next = [];
        public int Pumps, Closes, Stages, SessionEnds;

        public void Load(IReadOnlyList<(string Scope, string Text)> bundles, uint revision) => Loads.Add((bundles.ToList(), revision));

        public IReadOnlyList<(string Scope, string Text)>? Stage(uint revision)
        {
            Stages++;
            return Next;
        }

        public void Pump() => Pumps++;
        public void Close() => Closes++;
        public string? Report() => "{\"fake\":true}";
        public void SessionEnding() => SessionEnds++;
    }

    private const string Wolf = """{"format":1,"registry":"creatureState","schema":"0.1.0","kiln":"test","records":[{"key":"world","field":7,"name":"attributes.stamina","owner":"my-mod","generation":1,"kind":"hold","hold":"min","lo":50.0,"removal":"revert","base":120.0,"last":120.0,"since":3011}]}""";

    public GateRecordsTests()
    {
        GateRecords.Reset();
        GateRecords.CoreOverride = _core;
        GateRecords.Read(0);
        GateRecords.StartMatching();
    }

    public void Dispose()
    {
        GateRecords.CoreOverride = null;
        GateRecords.Reset();
        _h.Dispose();
    }

    [Fact]
    public void The_bundles_ride_the_generation_and_come_back_at_the_next_load()
    {
        Assert.Single(_core.Loads);
        Assert.Empty(_core.Loads[0].Bundles);  // a world with no saved records
        _core.Next = [("creatureState", Wolf), ("worldState~1", "{\"format\":1,\"registry\":\"worldState\",\"records\":[]}")];
        _h.Save(5);
        Assert.Contains("gate/creatureState", _h.Scopes(5));
        Assert.Contains("gate/worldState~1", _h.Scopes(5));
        Assert.Equal(JsonNode.Parse(Wolf)!.ToJsonString(), _h.Bundle(5, "gate/creatureState")!.ToJsonString());
        Assert.Equal(2, _core.Stages);  // both stagings of the save

        _h.Restart(5, _h.World);
        GateRecords.StartMatching();
        var load = _core.Loads[^1];
        Assert.Equal(5u, load.Revision);
        Assert.Equal(2, load.Bundles.Count);
        var wolf = load.Bundles.Single(b => b.Scope == "creatureState").Text;
        Assert.Equal(JsonNode.Parse(Wolf)!.ToJsonString(), JsonNode.Parse(wolf)!.ToJsonString());
        Assert.True(_core.Closes >= 1);  // the load let the old world's records go first
    }

    [Fact]
    public void A_server_stop_tells_the_core_the_session_ends_before_the_mods_unload()
    {
        // review of G1b (G9's lab1): the mods unload between ServerStopping and the final save; the core must know first
        GateRecords.ServerStopping();
        Assert.Equal(1, _core.SessionEnds);
        GateRecords.CoreOverride = null;
        GateRecords.Reset();
        GateRecords.ServerStopping();  // no core: nothing to tell, nothing thrown
    }

    [Fact]
    public void Matching_starts_once_per_load_and_the_pump_reaches_the_core()
    {
        GateRecords.StartMatching();
        Assert.Single(_core.Loads);
        GateRecords.Pump();
        GateRecords.Pump();
        Assert.Equal(2, _core.Pumps);
        Assert.Equal("{\"fake\":true}", GateRecords.Report());
    }

    [Fact]
    public void Without_the_core_the_loaded_bundles_are_written_back_unchanged()
    {
        _core.Next = [("creatureState", Wolf)];
        _h.Save(5);
        // the next process has no Gate core (an older core, or kiln.saves without gate_save_table): nothing is lost
        GateRecords.CoreOverride = null;
        GateRecords.Reset();
        _h.Restart(5, _h.World);
        GateRecords.StartMatching();
        _h.Save(6);
        Assert.Equal(JsonNode.Parse(Wolf)!.ToJsonString(), _h.Bundle(6, "gate/creatureState")!.ToJsonString());
    }

    [Fact]
    public void A_core_that_cannot_stage_keeps_what_was_loaded()
    {
        _core.Next = [("creatureState", Wolf)];
        _h.Save(5);
        _h.Restart(5, _h.World);
        GateRecords.StartMatching();
        _core.Next = null;  // the core's staging failed
        SaveFailures.Reset();
        PackageFileNotices.Pending.Clear();
        _h.Save(6);
        Assert.Contains("Kiln could not save some mod data; kiln.log says which.", PackageFileNotices.Pending);
        Assert.Equal(JsonNode.Parse(Wolf)!.ToJsonString(), _h.Bundle(6, "gate/creatureState")!.ToJsonString());
    }

    [Fact]
    public void A_hosted_world_closes_its_records_with_it()
    {
        _core.Next = [("creatureState", Wolf)];
        _h.Save(5);
        var closes = _core.Closes;
        Store.CloseWorld();  // a hosted world's close: the next world must not see this one's records
        Assert.Equal(closes + 1, _core.Closes);
        GateRecords.Pump();
        Assert.Equal(0, _core.Pumps);  // nothing is pumped for a world that is not there
        Assert.Null(GateRecords.Report());
        Store.Reopenable();
    }

    [Fact]
    public void Bundle_pairs_round_trip()
    {
        var pairs = new List<(string, string)> { ("creatureState", Wolf), ("worldState~1", "{\"a\":\"\\\"quoted\\\" é\"}") };
        Assert.Equal(pairs, GateSaveNative.ParsePairs(GateSaveNative.Pairs(pairs)));
        Assert.Null(GateSaveNative.ParsePairs("{}"));
    }
}

[Collection("entity identity")]
public sealed class GateKeysTests
{
    private static readonly Guid WolfTemplate = Guid.Parse("6a1f0000-0000-0000-0000-000000000001");

    private sealed class World : GateKeys.IWorld
    {
        public ServiceEntityData.IStore? Entities { get; set; }
        public InstanceStore? Instances => null;
        public readonly Dictionary<EntityId, CharacterKey> Players = [];
        public readonly Dictionary<string, ModEntry> ModList = [];

        public (Guid Template, WorldPosition Position)? Identity(EntityId entity) =>
            SpawnLink.Inspect(entity) is { Template: { } t } info ? (t, info.Position) : null;

        public CharacterKey CharacterOf(EntityId entity) => Players.GetValueOrDefault(entity);

        public EntityId EntityOf(CharacterKey character) => Players.FirstOrDefault(p => p.Value == character).Key;

        public CharacterKey CharacterById(Guid id) => Players.Values.FirstOrDefault(c => c.Id == id);

        public ItemInstanceRef ItemAt(EntityId entity, ulong serial) => ItemInstanceRef.None;

        public ModEntry? Mod(string id) => ModList.GetValueOrDefault(id);

        public readonly Dictionary<string, string> Native = [];
        public string? NativeModState(string id) => Native.GetValueOrDefault(id);
    }

    public GateKeysTests()
    {
        TestWorld.Reset();
        TestWorld.Templates[WolfTemplate] = new(3, 9, "Wolf");
        ServiceEntityData.UseStrict(GateKeys.Scope);
    }

    // ids from 1024 on: 1 to 1023 are players' entities (EntityId.IsPlayer), which never carry a saved place
    private static EntityId Place(uint id, double x, double y = 88, double z = -310.2)
    {
        var e = new EntityId(id);
        TestWorld.World[id] = new SpawnLink.Ent(e, WolfTemplate, null, new WorldPosition(x, y, z), 0);
        return e;
    }

    [Fact]
    public void A_creature_is_saved_by_its_place_and_found_again_after_a_restart()
    {
        var table = new EntityTable();
        var world = new World { Entities = new ServiceEntities(table) };
        var keys = new GateKeys(world);
        var wolf = Place(2010, 1024.5);
        var twin = Place(2011, 1024.52);  // the same place at 0.1 m
        keys.BeginStage();
        var a = keys.Persist("creatureState", GateKeys.Entity, wolf.Value, 3);
        Assert.Equal($"t:{WolfTemplate:D}@1024.5,88.0,-310.2", a);
        Assert.Equal(a, keys.Persist("creatureState", GateKeys.Entity, wolf.Value, 3));  // a second record of the same creature
        Assert.Equal(a + "#2", keys.Persist("creatureState", GateKeys.Entity, twin.Value, 1));
        keys.EndStage();
        Assert.Null(keys.Persist("creatureState", GateKeys.Entity, 2999, 1));  // no such entity: no saved identity

        // the next save has no record of the twin: its attachment goes
        keys.BeginStage();
        keys.Persist("creatureState", GateKeys.Entity, wolf.Value, 3);
        keys.EndStage();
        Assert.Null(world.Entities.Get(twin, GateKeys.Scope, GateKeys.ValueKey));

        // a restart: the entity table is saved and read again, the creature comes back with another id
        var next = new EntityTable();
        foreach (var (scope, data) in table.Stage(new Dictionary<string, JsonSerializerOptions>())) next.Absorb(scope, JsonNode.Parse(data)!.AsObject());
        TestWorld.World.Clear();
        var keys2 = new GateKeys(new World { Entities = new ServiceEntities(next) });
        next.StartMatching();
        keys2.BeginLoad();
        Assert.Equal(GateKeys.Waiting, keys2.Match("creatureState", a!, out _, out _, out _));  // not streamed in yet
        Assert.Equal(GateKeys.Unmatched, keys2.Match("creatureState", a + "#7", out _, out _, out _));
        var back = Place(4711, 1024.5);
        next.Tick();
        keys2.Refresh();
        Assert.Equal(GateKeys.Matched, keys2.Match("creatureState", a!, out var kind, out var id, out _));
        Assert.Equal((GateKeys.Entity, (ulong)back.Value), (kind, id));
    }

    private static EntityTable Restart(EntityTable table)
    {
        var next = new EntityTable();
        foreach (var (scope, data) in table.Stage(new Dictionary<string, JsonSerializerOptions>())) next.Absorb(scope, JsonNode.Parse(data)!.AsObject());
        TestWorld.World.Clear();
        return next;
    }

    [Fact]
    public void A_creature_keeps_the_key_its_saved_records_name()
    {
        // review of G1b: two mods' records on one creature, one of them set aside at a load (its mod failed: Q2). The record
        // that stays in the saves names the creature's key from the load; the creature moves, the other mod's live record is
        // staged, then released: the creature must still carry that key, or the set-aside record never finds it again
        var table = new EntityTable();
        var keys = new GateKeys(new World { Entities = new ServiceEntities(table) });
        var wolf = Place(2010, 1024.5);
        keys.BeginStage();
        var a = keys.Persist("creatureState", GateKeys.Entity, wolf.Value, 0)!;
        keys.EndStage();

        var t2 = Restart(table);
        var w2 = new World { Entities = new ServiceEntities(t2) };
        var keys2 = new GateKeys(w2);
        t2.StartMatching();
        var back = Place(4711, 1024.5);
        t2.Tick();
        keys2.BeginLoad();
        Assert.Equal(GateKeys.Matched, keys2.Match("creatureState", a, out _, out var id, out _));
        Assert.Equal((ulong)back.Value, id);
        Place(4711, 1031.2);  // it wanders off
        keys2.BeginStage();
        Assert.Equal(a, keys2.Persist("creatureState", GateKeys.Entity, back.Value, 0));  // the key it has, not one from where it stands
        keys2.EndStage();
        keys2.BeginStage();  // the live record was released: only the set-aside one names the creature now
        keys2.EndStage();
        Assert.Equal(JsonSerializer.Serialize(a), w2.Entities!.Get(back, GateKeys.Scope, GateKeys.ValueKey));

        var t3 = Restart(t2);
        var keys3 = new GateKeys(new World { Entities = new ServiceEntities(t3) });
        t3.StartMatching();
        var again = Place(5000, 1031.2);
        t3.Tick();
        keys3.BeginLoad();
        Assert.Equal(GateKeys.Matched, keys3.Match("creatureState", a, out _, out id, out _));
        Assert.Equal((ulong)again.Value, id);
    }

    [Fact]
    public void Two_candidates_are_never_a_guess()
    {
        var table = new EntityTable();
        var keys = new GateKeys(new World { Entities = new ServiceEntities(table) });
        var wolf = Place(2010, 1024.5);
        keys.BeginStage();
        var a = keys.Persist("creatureState", GateKeys.Entity, wolf.Value, 0)!;
        keys.EndStage();
        var next = new EntityTable();
        foreach (var (scope, data) in table.Stage(new Dictionary<string, JsonSerializerOptions>())) next.Absorb(scope, JsonNode.Parse(data)!.AsObject());
        TestWorld.World.Clear();
        Place(2020, 1024.5);
        Place(2021, 1024.8);  // two of the template within the radius of the saved place (0.5 m for a prop, 16 m for a creature)
        next.StartMatching();
        next.Tick();
        var keys2 = new GateKeys(new World { Entities = new ServiceEntities(next) });
        var m = keys2.Match("creatureState", a, out _, out var id, out _);
        Assert.True(m is GateKeys.Ambiguous or GateKeys.Waiting, $"answer {m} (entity {id}): two candidates must never be a match");
        next.Tick();
        keys2.Refresh();
        Assert.NotEqual(GateKeys.Matched, keys2.Match("creatureState", a, out _, out _, out _));
    }

    [Fact]
    public void Characters_the_world_and_pets()
    {
        var world = new World();
        var keys = new GateKeys(world);
        var hero = InstanceHarness.Hero;
        var player = new EntityId(7);
        world.Players[player] = hero;
        var (wa, wb) = GateKeys.Words(hero);
        // a character this session never matched, in game now (a playerState hold made on its key)
        Assert.Equal("c:" + hero.Text, new GateKeys(world).Persist("playerState", GateKeys.Character, wa, wb));
        Assert.Equal("c:" + hero.Text, keys.Persist("creatureState", GateKeys.Entity, player.Value, 0));  // a player's entity
        Assert.Equal("c:" + hero.Text, keys.Persist("playerState", GateKeys.Character, wa, wb));
        Assert.Equal(GateKeys.Matched, keys.Match("playerState", "c:" + hero.Text, out var kind, out var a, out var b));
        Assert.Equal((GateKeys.Character, wa, wb), (kind, a, b));
        Assert.Equal(GateKeys.Matched, keys.Match("creatureState", "c:" + hero.Text, out kind, out a, out _));
        Assert.Equal((GateKeys.Entity, 7UL), (kind, a));
        world.Players.Clear();  // the player left
        Assert.Equal(GateKeys.Away, keys.Match("creatureState", "c:" + hero.Text, out _, out _, out _));
        Assert.Equal(GateKeys.Matched, keys.Match("playerState", "c:" + hero.Text, out _, out _, out _));  // the character itself
        Assert.Equal("world", keys.Persist("worldState", GateKeys.World, 0, 0));
        Assert.Equal(GateKeys.Matched, keys.Match("worldState", "world", out kind, out _, out _));
        Assert.Equal(GateKeys.World, kind);
        Assert.Equal("pet:42", keys.Persist("petState", GateKeys.Pet, 42, 0));
        Assert.Equal(GateKeys.Matched, keys.Match("petState", "pet:42", out kind, out a, out _));
        Assert.Equal((GateKeys.Pet, 42UL), (kind, a));
        // items without the instance store (an item key is its instance record: GateItemKeysTests): no saved identity here
        Assert.Null(keys.Persist("itemState", GateKeys.Item, 9120, 7));
        Assert.Equal(GateKeys.NoMatcher, keys.Match("itemState", "i:5f1c09aa31d2e0b4", out _, out _, out _));
        Assert.Equal(GateKeys.Unmatched, keys.Match("creatureState", "c:not-a-key", out _, out _, out _));
    }

    [Fact]
    public void Holders_are_saved_by_their_place_or_their_character()
    {
        var table = new EntityTable();
        var world = new World { Entities = new ServiceEntities(table) };
        var keys = new GateKeys(world);
        var chest = Place(2010, 1024.5);
        var player = new EntityId(7);
        world.Players[player] = InstanceHarness.Hero;
        keys.BeginStage();
        var h = keys.Persist("inventoryState", GateKeys.Holder, chest.Value, 0);
        Assert.Equal($"h:t:{WolfTemplate:D}@1024.5,88.0,-310.2", h);  // the entity's kiln:gate place, as a creature's
        Assert.Equal(h, keys.Persist("inventoryState", GateKeys.Entity, chest.Value, 0));  // GateKey.Of(EntityId) names the holder too
        Assert.Equal(h, "h:" + keys.Persist("creatureState", GateKeys.Entity, chest.Value, 0));  // one attachment for both
        Assert.Equal("h:c:" + InstanceHarness.Hero.Text, keys.Persist("inventoryState", GateKeys.Holder, player.Value, 0));
        Assert.Null(keys.Persist("inventoryState", GateKeys.Holder, 2999, 0));  // no such entity: session only
        keys.EndStage();
        Assert.Equal(GateKeys.Matched, keys.Match("inventoryState", "h:c:" + InstanceHarness.Hero.Text, out var kind, out var a, out _));
        Assert.Equal((GateKeys.Holder, 7UL), (kind, a));
        world.Players.Clear();
        Assert.Equal(GateKeys.Away, keys.Match("inventoryState", "h:c:" + InstanceHarness.Hero.Text, out _, out _, out _));
        Assert.Equal(GateKeys.Unmatched, keys.Match("inventoryState", "h:4711", out _, out _, out _));
        Assert.Equal(GateKeys.Unmatched, keys.Match("inventoryState", "h:c:not-a-key", out _, out _, out _));

        // a restart: the chest comes back with another id at its place
        var next = Restart(table);
        var keys2 = new GateKeys(new World { Entities = new ServiceEntities(next) });
        next.StartMatching();
        keys2.BeginLoad();
        Assert.Equal(GateKeys.Waiting, keys2.Match("inventoryState", h!, out _, out _, out _));
        var back = Place(4711, 1024.5);
        next.Tick();
        keys2.Refresh();
        Assert.Equal(GateKeys.Matched, keys2.Match("inventoryState", h!, out kind, out a, out _));
        Assert.Equal((GateKeys.Holder, (ulong)back.Value), (kind, a));
    }

    private static ModEntry Entry(string id, ModState state, string? error = null) =>
        new(id, id, "1.0.0", "", ModSide.Server, state, error, [], state == ModState.Loaded ? 0 : -1, null);

    [Fact]
    public void Mod_states_for_the_load_rules()
    {
        var world = new World();
        foreach (var e in new[]
                 {
                     Entry("loaded", ModState.Loaded), Entry("failed", ModState.Failed, "bad manifest"), Entry("pending", ModState.Pending),
                     Entry("faulted", ModState.Disabled), Entry("unloaded", ModState.Unloaded),
                     Entry("hosted-off", ModState.Skipped, HostedReasons.Off), Entry("hosted-waiting", ModState.Skipped, HostedReasons.Waiting),
                     Entry("disabled-file", ModState.Skipped, "switched off with a .disabled file"),
                 })
            world.ModList[e.Id] = e;
        var keys = new GateKeys(world);
        Assert.Equal(GateKeys.OwnerLoaded, keys.OwnerState("loaded"));
        foreach (var id in new[] { "failed", "pending", "faulted", "unloaded", "hosted-off", "hosted-waiting" })
            Assert.Equal(GateKeys.OwnerInstalled, keys.OwnerState(id));  // Q2: set aside, never reverted
        Assert.Equal(GateKeys.OwnerAbsent, keys.OwnerState("disabled-file"));
        Assert.Equal(GateKeys.OwnerUnknown, keys.OwnerState("in-no-list"));  // uninstalled, or the core's to say
        // native mods, as kiln-core's kiln/state/native.json lists them
        world.Native["native-ok"] = "loaded";
        world.Native["native-broken"] = "failed";
        world.Native["native-off"] = "disabled";
        Assert.Equal(GateKeys.OwnerLoaded, keys.OwnerState("native-ok"));
        Assert.Equal(GateKeys.OwnerInstalled, keys.OwnerState("native-broken"));  // Q2: set aside, never reverted
        Assert.Equal(GateKeys.OwnerAbsent, keys.OwnerState("native-off"));
    }
}
