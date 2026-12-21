// SPDX-License-Identifier: MIT
// Kiln 1.0 late calls (lane R3a, Saves): a call from code of a mod that already unloaded (its thread, a timer, an await that
// resumed after the unload) reads, writes, moves and deletes none of the saved data, which belongs to the next load of the
// same mod id, and never lands under another owner or Kiln. Before 1.0 the dead instance on the tick thread resolved to its
// own id's data (a late Set stored a live object of the unloaded assembly that no unload froze any more, a late Remove
// deleted the next load's key), and the other shapes threw "must be called from a mod's code".
using Kiln.TestKit;
using Xunit;

namespace Kiln;

[Collection("instance data")]
public sealed class SavesLateCallTests : IDisposable
{
    private const ulong Steam = 76561198000000001;
    private static readonly CharacterKey Hero = InstanceHarness.Hero;
    private readonly InstanceHarness _h = new();
    private readonly FakeSavesTable _native = new(barrier: false);

    public void Dispose()
    {
        _h.Dispose();
        _native.Dispose();
    }

    // R3a second review (the first review's "not fixed" InstanceData.Declare): a late Key of the mod's unloaded instance (a
    // delegate of it run on the tick after its unload) declared the key for that instance and kept it, with T (a type of the
    // gone mod's assembly), for the process: the drop of a mod's keys at its unload had run. Its uses were refused anyway (the
    // key's mod has unloaded). It declares nothing now, and its key is refused the same way.
    [Fact]
    public void A_late_Key_of_an_unloaded_mods_instance_declares_and_keeps_nothing()
    {
        var mod = TestMods.Create("late-key");
        var instances = InstanceHarness.Store.Instances;
        InstanceKey<Kills>? key = null;
        LateCalls.LateCall(mod, () => key = InstanceData.Key<Kills>("kills"), () => instances.HoldsKeysOf(mod), LateCallShapes.OnTick);
        Assert.NotNull(key);
        Assert.Equal("late-key", key.Mod);
        Assert.False(instances.HoldsKeysOf(mod));
        Assert.False(instances.IsDeclared(key.Info));
    }

    [Fact]
    public void A_late_call_of_an_unloaded_mod_reads_writes_and_deletes_no_saved_data_of_its_next_load()
    {
        var mod = TestMods.Create("late-saves");
        var record = TestMods.As(mod, () =>
        {
            WorldData.Set("kept", new Note { Text = "world" });
            PlayerData.Set(Steam, "kept", new Note { Text = "player" });
            CharacterData.Set(Hero, "kept", new Note { Text = "character" });
            return OwnedEntityRecords.Create(Hero, "late-saves:horse", "Ash", 1, "{}", desiredPresence: true).Record;
        });
        var entity = new EntityId(0x10000);
        var steamIds = new[] { Steam };

        string State()
        {
            var store = InstanceHarness.Store;
            var bundles = store.BundlesWithPrefix("").Where(b => b.Mod == mod.Info.Id).OrderBy(b => b.Scope, StringComparer.Ordinal)
                .Select(b => b.Scope + "{" + string.Join(",", b.Keys.Select(k =>
                    k.Key + "=" + (k.Value.Value is { } v ? "live " + v.GetType().Name : k.Value.Json))) + "}");
            var records = store.OwnedRecords.For(Hero, mod.Info.Id).Select(r => $"{r.Id}@{r.Revision}");
            return string.Join(";", bundles) + " | records " + string.Join(",", records) +
                " | entities " + store.Entities.LiveRecs.Count(r => r.ByMod.ContainsKey(mod.Info.Id));
        }

        var wrong = new List<string>();
        var answers = 0;
        void Nothing(bool nothing, string member)
        {
            answers++;
            if (!nothing) wrong.Add(member);
        }

        LateCalls.LateCall(mod, () =>
        {
            Nothing(WorldData.Get<Note>("kept").Text == "", "WorldData.Get");
            Nothing(!WorldData.TryGet<Note>("kept", out var w) && w is null, "WorldData.TryGet");
            WorldData.Set("late", new Note { Text = "late" });
            Nothing(!WorldData.Remove("kept"), "WorldData.Remove");
            Nothing(!WorldData.Contains("kept"), "WorldData.Contains");
            Nothing(WorldData.Keys.Count == 0, "WorldData.Keys");

            Nothing(PlayerData.Get<Note>(Steam, "kept").Text == "", "PlayerData.Get");
            Nothing(!PlayerData.TryGet<Note>(Steam, "kept", out var p) && p is null, "PlayerData.TryGet");
            PlayerData.Set(Steam, "late", new Note { Text = "late" });
            Nothing(!PlayerData.Remove(Steam, "kept"), "PlayerData.Remove");
            Nothing(!PlayerData.Contains(Steam, "kept"), "PlayerData.Contains");
            Nothing(PlayerData.Keys(Steam).Count == 0, "PlayerData.Keys");
            Nothing(PlayerData.Players.Count == 0, "PlayerData.Players");

            Nothing(CharacterData.Get<Note>(Hero, "kept").Text == "", "CharacterData.Get");
            Nothing(!CharacterData.TryGet<Note>(Hero, "kept", out var c) && c is null, "CharacterData.TryGet");
            CharacterData.Set(Hero, "late", new Note { Text = "late" });
            Nothing(!CharacterData.Remove(Hero, "kept"), "CharacterData.Remove");
            Nothing(!CharacterData.Contains(Hero, "kept"), "CharacterData.Contains");
            Nothing(CharacterData.Keys(Hero).Count == 0, "CharacterData.Keys");
            Nothing(CharacterData.Characters.Count == 0, "CharacterData.Characters");
            Nothing(!CharacterData.MigrateFromPlayerData(Hero, "moved", steamIds), "CharacterData.MigrateFromPlayerData");
            Nothing(CharacterData.Carried.Get<Note>(Hero, "kept").Text == "", "CharacterData.Carried.Get");
            CharacterData.Carried.Set(Hero, "late", new Note { Text = "late" });
            Nothing(!CharacterData.Carried.Remove(Hero, "kept"), "CharacterData.Carried.Remove");

            Nothing(EntityData.Get<Note>(entity, "kept").Text == "", "EntityData.Get");
            Nothing(!EntityData.TryGet<Note>(entity, "kept", out var e) && e is null, "EntityData.TryGet");
            EntityData.Set(entity, "late", new Note { Text = "late" });
            Nothing(!EntityData.Remove(entity, "kept"), "EntityData.Remove");
            Nothing(!EntityData.Has(entity, "kept"), "EntityData.Has");
            Nothing(!EntityData.Clear(entity), "EntityData.Clear");
            Nothing(EntityData.Entities.Count == 0, "EntityData.Entities");
            Nothing(EntityData.Waiting == 0, "EntityData.Waiting");
            Nothing(EntityData.Matched == 0, "EntityData.Matched");

            Nothing(OwnedEntityRecords.For(Hero).Count == 0, "OwnedEntityRecords.For");
            Nothing(OwnedEntityRecords.Find(Hero, record.Id) is null, "OwnedEntityRecords.Find");
            var made = OwnedEntityRecords.Create(Hero, "late-saves:horse", "Late", 1, "{}", desiredPresence: true);
            Nothing(made.Record.Id == Guid.Empty && made.Record.Revision == 0 && made.Receipt.IsCompleted && made.Receipt.Result is null,
                "OwnedEntityRecords.Create");
            Nothing(OwnedEntityRecords.Update(record, "Late", 1, "{}", false) is null, "OwnedEntityRecords.Update");
            Nothing(OwnedEntityRecords.Delete(record) is null, "OwnedEntityRecords.Delete");
            var restored = OwnedEntityRecords.Restore(record, new WorldPosition(1, 2, 3));
            Nothing(restored.Body.IsNone && restored.Reason == "OwnedRecordUnavailable", "OwnedEntityRecords.Restore");
            OwnedEntityRecords.DefineBody(new OwnedEntityBodyDefinition("late-saves:horse", null!, 1, 1, 1, 1));
        }, State);

        Assert.Empty(wrong);
        Assert.Equal(3 * 34, answers);
        // what the next load of late-saves reads: the values its last live instance left, frozen at its unload
        Assert.Contains("world/late-saves{kept={\"Text\":\"world\"}}", State());
        Assert.Contains($"player/{Steam}/late-saves{{kept={{\"Text\":\"player\"}}}}", State());
    }

    // R3a review: on a player entity, EntityData looked the player's Steam id up before PlayerData's late check, so a late call
    // for a player whose Steam id is not known (kiln.players unavailable, the player gone) threw, where EntityData's docs say a
    // late call does not throw. The late check comes first now.
    [Fact]
    public void A_late_call_on_a_player_entity_with_no_known_Steam_id_does_nothing_and_does_not_throw()
    {
        var mod = TestMods.Create("late-player-entity");
        var player = new EntityId(5);
        Assert.True(player.IsPlayer);
        var wrong = new List<string>();
        LateCalls.LateCall(mod, () =>
        {
            if (EntityData.Get<Note>(player, "kept").Text != "") wrong.Add("EntityData.Get");
            if (EntityData.TryGet<Note>(player, "kept", out var v) || v is not null) wrong.Add("EntityData.TryGet");
            EntityData.Set(player, "late", new Note { Text = "late" });
            if (EntityData.Remove(player, "kept")) wrong.Add("EntityData.Remove");
            if (EntityData.Has(player, "kept")) wrong.Add("EntityData.Has");
        }, () => InstanceHarness.Store.BundlesWithPrefix("").Count(b => b.Mod == mod.Info.Id));
        Assert.Empty(wrong);
    }
}
