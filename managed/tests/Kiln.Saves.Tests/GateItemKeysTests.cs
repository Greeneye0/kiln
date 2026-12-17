// SPDX-License-Identifier: MIT
// The Gate's item keys saved with the world (G8p; GateKeys.cs, InstanceStore.Gate.cs): an itemState record names its item
// by the item's instance record ("i:<record id>"), whose mark is a value of Kiln's own owner kiln:gate in the instance
// bundles of the same generation, so the item is found again by InstanceData's own rules (holder, slot, fingerprint). Over
// the real store and the fake game, with a stand-in for the Gate core that stages and loads its records' keys through
// GateKeys.Shared as kiln.internal.gate.records does. Also: an old save without the mark loads as before, and a save with
// it keeps the mark on a build without the Gate (beta 2's instance data reads it as one more owner's data).
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;
using static Kiln.InstanceHarness;

namespace Kiln;

[Collection("instance data")]
public sealed class GateItemKeysTests : IDisposable
{
    private readonly InstanceHarness _h = new("gate-items");
    private readonly ItemCore _core = new();
    private readonly GateKeys _savedKeys = GateKeys.Shared;

    /// <summary>The Gate core's side, standing in: its live records' keys (staged through GateKeys.Persist), the keys of the
    /// records it loaded (asked through GateKeys.Match at the load and at every pump), a matched one adopted (live again) unless
    /// its mod is set aside, and the ones not adopted written back as they were loaded.</summary>
    private sealed class ItemCore : GateRecords.ICore
    {
        public readonly List<(string Registry, uint Kind, ulong A, ulong B)> Live = [];
        public readonly List<string> Saved = [];
        public readonly List<(string Registry, string Key)> Carried = [];
        public readonly HashSet<string> SetAside = [];  // records whose mod failed to load (Q2): matched, never adopted
        public bool Unread;  // the loaded bundles are a newer Kiln's format: kept and written back as they are, never asked
        public readonly Dictionary<string, (uint Answer, uint Kind, ulong A, ulong B)> Answers = [];
        public readonly List<((ulong A, ulong B) From, (ulong A, ulong B) To)> Rekeyed = [];

        /// <summary>The item binder's key_alive (review of G8p): whether the item entity with that serial is in the game now.</summary>
        public Func<ulong, ulong, bool>? ItemHere;

        /// <summary>The core's hold check of its live item keys: one whose item is gone keeps its records only while Kiln.Saves
        /// says AWAY (the record waits for the item), else they are dropped (GONE).</summary>
        public void Check()
        {
            if (ItemHere is not { } here) return;
            Live.RemoveAll(l => l.Kind == GateKeys.Item && !here(l.A, l.B) && GateKeys.Shared.KeyState(l.Registry, l.Kind, l.A, l.B) != GateKeys.KeyAway);
        }

        public void Rekey(uint kind, ulong fromA, ulong fromB, ulong toA, ulong toB)
        {
            Rekeyed.Add(((fromA, fromB), (toA, toB)));
            for (var i = 0; i < Live.Count; i++)
                if (Live[i].Kind == kind && Live[i].A == fromA && Live[i].B == fromB) Live[i] = (Live[i].Registry, kind, toA, toB);
        }

        public void Load(IReadOnlyList<(string Scope, string Text)> bundles, uint revision)
        {
            Carried.Clear();
            Answers.Clear();
            foreach (var (scope, text) in bundles)
                foreach (var k in JsonNode.Parse(text)!["keys"]!.AsArray())
                    Carried.Add((scope, k!.GetValue<string>()));
            Ask();
        }

        public IReadOnlyList<(string Scope, string Text)>? Stage(uint revision)
        {
            Check();
            Ask();  // the core's staging pumps first
            Saved.Clear();
            var keys = new Dictionary<string, List<string>>();
            foreach (var (registry, kind, a, b) in Live)
                if (GateKeys.Shared.Persist(registry, kind, a, b) is { } text)
                {
                    Saved.Add(text);
                    (keys.TryGetValue(registry, out var l) ? l : keys[registry] = []).Add(text);
                }
            foreach (var (registry, key) in Carried) (keys.TryGetValue(registry, out var l) ? l : keys[registry] = []).Add(key);
            return keys.Select(kv => (kv.Key, JsonSerializer.Serialize(new { keys = kv.Value }))).ToList();
        }

        public void Pump()
        {
            Check();
            Ask();
        }
        public void Close() => Carried.Clear();
        public string? Report() => null;
        public void SessionEnding() { }

        private void Ask()
        {
            if (Unread) return;
            foreach (var (registry, key) in Carried.ToList())
            {
                var answer = GateKeys.Shared.Match(registry, key, out var kind, out var a, out var b);
                Answers[key] = (answer, kind, a, b);
                if (answer != GateKeys.Matched || SetAside.Contains(key)) continue;
                Carried.Remove((registry, key));
                Live.Add((registry, kind, a, b));
            }
        }
    }

    /// <summary>GateKeys over the harness's store and fake game (players in game from the fake).</summary>
    private sealed class StoreWorld(InstanceHarness h) : GateKeys.IWorld
    {
        public ServiceEntityData.IStore? Entities => null;
        public InstanceStore? Instances => Store.Instances;
        public (Guid Template, WorldPosition Position)? Identity(EntityId entity) => null;
        public CharacterKey CharacterOf(EntityId entity) => h.World.PlayersInGame().FirstOrDefault(p => p.Entity == entity).Character;
        public EntityId EntityOf(CharacterKey character) => h.World.PlayersInGame().FirstOrDefault(p => p.Character == character).Entity;
        public CharacterKey CharacterById(Guid id) => h.World.PlayersInGame().FirstOrDefault(p => p.Character.Id == id).Character;
        public ItemInstanceRef ItemAt(EntityId entity, ulong serial) =>
            h.World.Items.TryGetValue(entity.Value, out var i) && i.Ref.Entity.Serial == serial ? i.Ref : ItemInstanceRef.None;
        public ModEntry? Mod(string id) => null;
        public string? NativeModState(string id) => null;
    }

    public GateItemKeysTests()
    {
        _core.ItemHere = (a, b) => _h.World.Items.TryGetValue((uint)a, out var i) && i.Ref.Entity.Serial == b;
        GateRecords.Reset();
        GateRecords.CoreOverride = _core;
        GateKeys.Shared = new GateKeys(new StoreWorld(_h));
        GateRecords.Read(0);
        GateRecords.StartMatching();
    }

    public void Dispose()
    {
        GateRecords.CoreOverride = null;
        GateRecords.Reset();
        GateKeys.Shared = _savedKeys;
        _h.Dispose();
    }

    private void Hold(ItemInstanceRef item) => _core.Live.Add(("itemState", GateKeys.Item, item.Entity.Id.Value, item.Entity.Serial));

    /// <summary>A new process: the world file of <paramref name="revision"/> loads, the Gate's records are handed to the core
    /// before the store's first tick (as WorldStore does), then the tick and the pump.</summary>
    private FakeInstanceWorld Restart(uint revision, FakeInstanceWorld world, bool tick = true)
    {
        _core.Live.Clear();
        _h.Restart(revision, world, tick: false);
        GateRecords.StartMatching();
        if (tick)
        {
            _h.Tick();
            GateRecords.Pump();
        }
        return world;
    }

    private static JsonArray Records(JsonObject bundle) => bundle["holders"]![0]!["records"]!.AsArray();

    [Fact]
    public void An_item_key_is_its_instance_record_and_comes_back_after_a_restart()
    {
        var chest = _h.World.Chest(ChestTemplate, A);
        var sword = _h.World.Give(chest, 3, Rec.Of(Rec.Sword));
        Hold(sword);
        _h.Save(5);
        var key = Assert.Single(_core.Saved);
        var live = Store.Instances.LiveOf(sword)!;
        Assert.Equal("i:" + live.RecordId, key);
        // the mark rides the generation as Kiln's own owner, beside (never inside) the mods' item data
        var mark = _h.Bundle(5, "instances/" + InstanceStore.GateOwner)!;
        var rec = Assert.Single(Records(mark));
        Assert.Equal((live.RecordId, 3), (rec!["id"]!.GetValue<string>(), rec["slot"]!.GetValue<int>()));
        Assert.Equal(new[] { InstanceStore.GateKeyName }, rec["keys"]!.AsObject().Select(kv => kv.Key));
        Assert.Contains("gate/itemState", _h.Scopes(5));
        Assert.DoesNotContain("instances/sword-mod", _h.Scopes(5));  // no mod's item data was made for it

        var world = Restart(5, FakeInstanceWorld.Load(_h.World.SaveGame()), tick: false);
        Assert.Equal(GateKeys.Waiting, _core.Answers[key].Answer);  // the chest has not streamed in: asked again
        _h.Tick();
        GateRecords.Pump();
        var back = world.At(world.HolderAt(ChestTemplate, A), 3);
        Assert.Equal((GateKeys.Matched, GateKeys.Item, (ulong)back.Entity.Id.Value, back.Entity.Serial), _core.Answers[key]);
        Assert.Equal(live.RecordId, Store.Instances.LiveOf(back)!.RecordId);
        // Kiln's mark is no mod's: none of InstanceData's events name it
        Assert.DoesNotContain(_h.Events, e => e is InstanceDataRestoredEvent { Mod: InstanceStore.GateOwner });

        _h.Save(6);  // the adopted record is live again: the same key, on the item as it is now
        Assert.Equal(new[] { key }, _core.Saved);
    }

    [Fact]
    public void A_players_item_key_is_away_while_the_player_is_not_in_game()
    {
        var p = _h.World.Join(Hero);
        _h.Tick();
        var ring = _h.World.Give(p, 12, Rec.Of(Rec.Ring));
        Hold(ring);
        _h.Save(5);
        var key = Assert.Single(_core.Saved);
        Assert.Contains($"character-instances/{Hero.Text}/{InstanceStore.GateOwner}", _h.Scopes(5));

        var world = Restart(5, FakeInstanceWorld.Load(_h.World.SaveGame()));
        Assert.Equal(GateKeys.Away, _core.Answers[key].Answer);  // never a miss: it waits for the character
        var back = world.Join(Hero);
        _h.Tick();
        GateRecords.Pump();
        var now = world.At(back, 12);
        Assert.Equal((GateKeys.Matched, GateKeys.Item, (ulong)now.Entity.Id.Value, now.Entity.Serial), _core.Answers[key]);
    }

    private uint Key(ItemInstanceRef item) => (uint)GateKeys.Shared.KeyState("itemState", GateKeys.Item, item.Entity.Id.Value, item.Entity.Serial);

    /// <summary>A player's leave in the store's two steps: the item entities go (Gone), and once the leave window passed with
    /// the player out of game the records wait with the character.</summary>
    private void LeaveWith(EntityId player)
    {
        _h.World.Leave(player);
        _h.Tick();
        GateRecords.Pump();
        _h.World.Step += InstanceStore.LeaveWindowSteps + 1;
        _h.Tick();
        GateRecords.Pump();
    }

    // review of G8p (the lane's open seam): a hold on an item a player carries was dropped when the player left mid-session
    [Fact]
    public void A_players_item_hold_survives_leave_stop_restart_and_rejoin()
    {
        var p = _h.World.Join(Hero);
        _h.Tick();
        var ring = _h.World.Give(p, 12, Rec.Of(Rec.Ring));
        Hold(ring);
        _h.Save(5);
        var key = Assert.Single(_core.Saved);

        LeaveWith(p);
        Assert.Equal(GateKeys.KeyAway, (int)Key(ring));  // the record waits with the character: away, never gone
        Assert.Single(_core.Live);                        // so the core keeps the hold armed
        _h.Save(6);                                       // the server stops with the player away
        Assert.Equal(new[] { key }, _core.Saved);         // ... and saves the hold under the ring's record
        Assert.Contains($"character-instances/{Hero.Text}/{InstanceStore.GateOwner}", _h.Scopes(6));

        var world = Restart(6, FakeInstanceWorld.Load(_h.World.SaveGame()));
        Assert.Equal(GateKeys.Away, _core.Answers[key].Answer);
        var back = world.Join(Hero);
        _h.Tick();
        GateRecords.Pump();
        var now = world.At(back, 12);
        Assert.Equal((GateKeys.Matched, GateKeys.Item, (ulong)now.Entity.Id.Value, now.Entity.Serial), _core.Answers[key]);
    }

    [Fact]
    public void A_player_back_in_the_same_session_finds_the_hold_on_the_items_new_entity()
    {
        var p = _h.World.Join(Hero);
        _h.Tick();
        var ring = _h.World.Give(p, 12, Rec.Of(Rec.Ring));
        Hold(ring);
        _h.Save(5);
        var key = Assert.Single(_core.Saved);
        LeaveWith(p);
        Assert.Single(_core.Live);

        var back = _h.World.Join(Hero);
        _h.Tick();
        GateRecords.Pump();
        var now = _h.World.At(back, 12);
        Assert.Equal(((ulong)ring.Entity.Id.Value, ring.Entity.Serial), Assert.Single(_core.Rekeyed).From);
        Assert.Equal(((ulong)now.Entity.Id.Value, now.Entity.Serial), _core.Rekeyed[0].To);
        Assert.Equal(("itemState", GateKeys.Item, (ulong)now.Entity.Id.Value, now.Entity.Serial), Assert.Single(_core.Live));
        Assert.Equal(GateKeys.KeyGone, (int)Key(ring));  // the old key names nothing any more
        _h.Save(6);
        Assert.Equal(new[] { key }, _core.Saved);         // the same record, on the ring as it is now
    }

    [Fact]
    public void A_hold_found_again_by_a_mods_touch_is_never_taken_for_gone_before_the_pump()
    {
        var p = _h.World.Join(Hero);
        _h.Tick();
        var ring = _h.World.Give(p, 12, Rec.Of(Rec.Ring));
        Hold(ring);
        _h.Save(5);
        LeaveWith(p);
        var back = _h.World.Join(Hero);
        var now = _h.World.At(back, 12);
        _h.Tag(now, 1);  // a mod touches the ring before the store's tick: its record attaches now, outside the tick
        _core.Check();   // the Gate's next turn checks its holds before the next pump
        Assert.Equal(("itemState", GateKeys.Item, (ulong)now.Entity.Id.Value, now.Entity.Serial), Assert.Single(_core.Live));
    }

    // owner 11-29: a hold on an item in a chest outside a base survives its area's unload
    [Fact]
    public void A_chest_items_hold_survives_its_area_unloading_and_loading_again()
    {
        var chest = _h.World.Chest(ChestTemplate, A);
        var sword = _h.World.Give(chest, 3, Rec.Of(Rec.Sword));
        Hold(sword);
        _h.Save(5);
        var key = Assert.Single(_core.Saved);
        var area = _h.World.Unload(chest);
        GateRecords.Pump();
        Assert.Equal(GateKeys.KeyAway, (int)Key(sword));
        Assert.Single(_core.Live);
        _h.Save(6);
        Assert.Equal(new[] { key }, _core.Saved);  // saved under the sword's record meanwhile
        var back = _h.World.Reload(area);
        _h.Tick();
        var now = _h.World.At(back, 3);
        Assert.Equal(("itemState", GateKeys.Item, (ulong)now.Entity.Id.Value, now.Entity.Serial), Assert.Single(_core.Live));
    }

    [Fact]
    public void An_item_destroyed_while_its_player_stays_loses_its_hold()
    {
        var p = _h.World.Join(Hero);
        _h.Tick();
        var ring = _h.World.Give(p, 12, Rec.Of(Rec.Ring));
        Hold(ring);
        _h.Save(5);
        _h.World.Destroy(ring);
        _h.Tick();
        Assert.Equal(GateKeys.KeyAway, (int)Key(ring));  // not decided yet: destroyed, or its player leaving
        GateRecords.Pump();
        Assert.Single(_core.Live);
        _h.World.Step += InstanceStore.LeaveWindowSteps + 1;
        _h.Tick();                                        // the player stayed: it was destroyed
        Assert.Equal(GateKeys.KeyGone, (int)Key(ring));
        GateRecords.Pump();
        Assert.Empty(_core.Live);
        _h.Save(6);
        Assert.Empty(_core.Saved);
    }

    [Fact]
    public void An_uncertain_record_is_ambiguous_and_a_record_nothing_carries_is_unmatched()
    {
        var a = _h.World.Chest(ChestTemplate, A);
        _h.World.Chest(ChestTemplate, new WorldPosition(A.X + 0.03, A.Y, A.Z));  // a twin at the save: that holder is never a guess
        Hold(_h.World.Give(a, 3, Rec.Of(Rec.Ring)));
        _h.Save(5);
        var key = Assert.Single(_core.Saved);
        Restart(5, FakeInstanceWorld.Load(_h.World.SaveGame()));
        Assert.Equal(GateKeys.Ambiguous, _core.Answers[key].Answer);
        Assert.Empty(_h.Of<InstanceDataLostEvent>());  // Kiln's mark is no mod's: nothing is reported lost to the mods
        Assert.Equal(GateKeys.Unmatched, GateKeys.Shared.Match("itemState", "i:0123456789abcdef", out _, out _, out _));
        Assert.Equal(GateKeys.Unmatched, GateKeys.Shared.Match("itemState", "i:", out _, out _, out _));
    }

    [Fact]
    public void A_mark_stays_while_a_record_of_the_gate_may_name_it_and_goes_after()
    {
        var chest = _h.World.Chest(ChestTemplate, A);
        Hold(_h.World.Give(chest, 3, Rec.Of(Rec.Sword)));
        Hold(_h.World.Give(chest, 4, Rec.Of(Rec.Ring)));
        _h.Save(5);
        Assert.Equal(2, Records(_h.Bundle(5, "instances/" + InstanceStore.GateOwner)!).Count);
        var (sword, ring) = (_core.Saved[0], _core.Saved[1]);

        // the next session: the sword's record is adopted, then released; the ring's stays carried (its mod failed to load:
        // set aside, Q2), so the saves keep its record, which names the ring by its mark
        _core.SetAside.Add(ring);
        var world = Restart(5, FakeInstanceWorld.Load(_h.World.SaveGame()));
        Assert.Equal(GateKeys.Matched, _core.Answers[sword].Answer);
        Assert.Equal(GateKeys.Matched, _core.Answers[ring].Answer);
        _core.Live.Clear();
        _h.Save(6);
        Assert.Equal(2, Records(_h.Bundle(6, "instances/" + InstanceStore.GateOwner)!).Count);  // both named by this load's records

        // the session after: no record of the Gate names the sword any more; its mark goes at the first save, and the item
        // data made for the mark alone with it. The ring's carried record still names it (in whatever format its bundle is:
        // this fake core's is not format 1)
        var w3 = Restart(6, FakeInstanceWorld.Load(world.SaveGame()));
        Assert.DoesNotContain(sword, _core.Answers.Keys);
        _h.Save(7);
        var left = Assert.Single(Records(_h.Bundle(7, "instances/" + InstanceStore.GateOwner)!));
        Assert.Equal(4, left!["slot"]!.GetValue<int>());
        var n = w3.HolderAt(ChestTemplate, A);
        Assert.Null(Store.Instances.LiveOf(w3.At(n, 3)));
        Assert.Equal("i:" + Store.Instances.LiveOf(w3.At(n, 4))!.RecordId, ring);
    }

    [Fact]
    public void A_mark_named_by_a_bundle_the_core_cannot_read_stays()
    {
        var chest = _h.World.Chest(ChestTemplate, A);
        Hold(_h.World.Give(chest, 3, Rec.Of(Rec.Sword)));
        _h.Save(5);
        _core.Unread = true;  // the next process has a core that keeps the bundle as it is (a newer Kiln wrote it)
        Restart(5, FakeInstanceWorld.Load(_h.World.SaveGame()));
        Assert.Empty(_core.Answers);  // nothing was asked
        _h.Save(6);
        Assert.Single(Records(_h.Bundle(6, "instances/" + InstanceStore.GateOwner)!));  // its record still finds the sword later
    }

    [Fact]
    public void A_mark_made_this_session_goes_when_its_record_does()
    {
        var chest = _h.World.Chest(ChestTemplate, A);
        var sword = _h.World.Give(chest, 3, Rec.Of(Rec.Sword));
        _h.Tag(sword, 7);  // a mod's own data on the same item
        Hold(sword);
        _h.Save(5);
        Assert.NotNull(_h.Bundle(5, "instances/" + InstanceStore.GateOwner));
        var modData = _h.Bundle(5, "instances/sword-mod")!.ToJsonString();
        Assert.DoesNotContain(InstanceStore.GateOwner, modData);  // the mod's bundle carries nothing of the Gate
        _core.Live.Clear();  // the hold was released
        _h.Save(6);
        Assert.DoesNotContain("instances/" + InstanceStore.GateOwner, _h.Scopes(6));
        Assert.Equal(7, _h.Count(sword));  // the mod's value is untouched
        // and its bundle is the one it was with the mark, but for the generation that read the item
        Assert.Equal(modData.Replace("\"seen\":5", "\"seen\":6").Replace("\"5\":{", "\"6\":{"), _h.Bundle(6, "instances/sword-mod")!.ToJsonString());
    }

    [Fact]
    public void An_old_save_without_the_mark_loads_exactly_as_before()
    {
        // a generation of a build before G8p: a mod's item data, and no item records of the Gate (they were session only)
        var chest = _h.World.Chest(ChestTemplate, A);
        _h.Tag(_h.World.Give(chest, 3, Rec.Of(Rec.Sword)), 4);
        _h.Save(5);
        var scopes = _h.Scopes(5);
        var before = Records(_h.Bundle(5, "instances/sword-mod")!).ToJsonString();
        Assert.DoesNotContain(scopes, s => s.Contains(InstanceStore.GateOwner));

        var world = Restart(5, FakeInstanceWorld.Load(_h.World.SaveGame()));
        Assert.Equal(4, _h.Count(world.At(world.HolderAt(ChestTemplate, A), 3)));
        Assert.Equal("sword-mod", Assert.Single(_h.Of<InstanceDataRestoredEvent>()).Mod);
        Assert.Null(Store.Instances.KeyOf(InstanceStore.GateOwner, InstanceStore.GateKeyName));  // Kiln's owner is not declared
        _h.Save(6);
        Assert.Equal(scopes, _h.Scopes(6));
        Assert.Equal(before, Records(_h.Bundle(6, "instances/sword-mod")!).ToJsonString().Replace("\"seen\":6", "\"seen\":5"));
    }

    [Fact]
    public void Without_the_gate_the_marks_are_kept_as_they_were_loaded()
    {
        // a save of this build read where no Gate core runs (an older core; beta 2, whose instance data reads kiln:gate as
        // one more owner's data and its gate/ bundles as unknown ones): the marks stay with their items and are written back
        var chest = _h.World.Chest(ChestTemplate, A);
        Hold(_h.World.Give(chest, 3, Rec.Of(Rec.Sword)));
        _h.Save(5);
        var mark = Records(_h.Bundle(5, "instances/" + InstanceStore.GateOwner)!)[0]!;
        GateRecords.CoreOverride = null;
        GateRecords.Reset();
        _h.Restart(5, FakeInstanceWorld.Load(_h.World.SaveGame()));
        GateRecords.StartMatching();
        _h.Save(6);
        var again = Records(_h.Bundle(6, "instances/" + InstanceStore.GateOwner)!)[0]!;
        Assert.Equal((mark["id"]!.GetValue<string>(), mark["keys"]!.ToJsonString()), (again["id"]!.GetValue<string>(), again["keys"]!.ToJsonString()));
    }
}
