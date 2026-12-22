// SPDX-License-Identifier: MIT
// Kiln 1.0 late calls (lanes R3a and R6a, Saves): a call from code of a mod that already unloaded (its thread, a timer, an
// await that resumed after the unload) reads, writes, moves and deletes none of the saved data, which belongs to the next
// load of the same mod id, and never lands under another owner or Kiln. Those shapes threw "must be called from a mod's
// code" before 1.0. The retired instance itself (Kiln running its code as it unloads) still saves a player's data, as in
// 0.2.0-dev.33.23, but as JSON at once: 33.23 kept the live object, which no unload froze any more.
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
    private static readonly TemplateInfo Horse = new(Guid.Parse("70c1d2e3-f4a5-4b6c-8d7e-9f8a7b6c5d4e"), "Mount_Horse", "Horse",
        TemplateKind.Creature, false, true);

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

    // R6 (DECISIONS "Late calls R6", rule (b); For R6 C5): code Kiln runs for a mod as it unloads (a Retiring handler, the
    // retired instance on the thread) gets Key's 0.2.0-dev.33.23 throws, a name the mod declared with another type
    // included, then declares nothing (33.23 declared it for the retired instance and kept it, with T, for the process).
    [Fact]
    public void The_retired_instances_Key_gets_33_23s_throw_for_a_name_declared_with_another_type_then_declares_nothing()
    {
        var mod = TestMods.Create("retired-key");
        var instances = InstanceHarness.Store.Instances;
        string? thrown = null;
        InstanceKey<Kills>? again = null;
        mod.Retiring += () => TestMods.As(mod, () =>  // before the store's own cleanup, which drops the mod's keys: still declared
        {
            try { InstanceData.Key<Note>("kills"); }
            catch (ArgumentException e) { thrown = e.Message; }
            again = InstanceData.Key<Kills>("kills");
        });
        var declared = TestMods.As(mod, () => InstanceData.Key<Kills>("kills"));
        TestMods.Retire(mod);
        Assert.Contains("instance key 'kills' of retired-key is already declared with type", thrown);
        Assert.NotNull(again);
        Assert.NotSame(declared, again);  // declared nowhere: a key its uses refuse as an unloaded mod's
        Assert.False(instances.IsDeclared(again.Info));
        Assert.False(instances.HoldsKeysOf(mod));
    }

    // R6 (the R3a review 2 note on InstanceData.cs:226): a boot author's Key after its OnBoot returned (its code still running:
    // its thread, a timer) declared the key and kept it, with T (a type of its assembly), for the process. It declares
    // nothing now, logged once, as any late call.
    [Fact]
    public void A_boot_authors_Key_after_its_OnBoot_declares_nothing()
    {
        var boot = TestMods.Create("boot-key");
        boot.EndBoot();
        var instances = InstanceHarness.Store.Instances;
        var key = TestMods.As(boot, () => InstanceData.Key<Kills>("kills"));
        Assert.Equal("boot-key", key.Mod);
        Assert.False(instances.HoldsKeysOf(boot));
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
            // a valid definition: the retired instance gets DefineBody's checks since R6 (rule (b)), a null template's throw
            // included (OwnedEntityBodyReadTests)
            OwnedEntityRecords.DefineBody(new OwnedEntityBodyDefinition("late-saves:horse", Horse, 1, 1, 1, 1));
        }, State, LateCallShapes.NullUnderFlow);  // the retired instance itself (the other two shapes) saves: below

        Assert.Empty(wrong);
        Assert.Equal(34, answers);
        // what the next load of late-saves reads: the values its last live instance left, frozen at its unload
        Assert.Contains("world/late-saves{kept={\"Text\":\"world\"}}", State());
        Assert.Contains($"player/{Steam}/late-saves{{kept={{\"Text\":\"player\"}}}}", State());
    }

    // R6 (DECISIONS "Late calls R6: the retired instance's saved-data writes act again"): what the mod's code saves while Kiln
    // runs it for the unloading instance is in the next save, stored as JSON at once, and the next load reads it.
    [Fact]
    public void The_retired_instances_saves_are_stored_at_once_and_the_next_load_reads_them()
    {
        TestWorld.Reset();
        var chest = InstanceHarness.ChestTemplate;
        TestWorld.Templates[chest] = new(3, 9, "PropChest");
        var entity = new EntityId(0x10000);
        TestWorld.World[entity.Value] = new SpawnLink.Ent(entity, chest, null, new WorldPosition(10, 0, 10), 0);
        try
        {
            var mod = TestMods.Create("retired-saves");
            var (record, doomed) = TestMods.As(mod, () =>
            {
                WorldData.Set("gone", new Note { Text = "before" });
                PlayerData.Set(Steam, "gone", new Note { Text = "before" });
                CharacterData.Set(Hero, "gone", new Note { Text = "before" });
                CharacterData.Carried.Set(Hero, "stays", new Note { Text = "before" });
                EntityData.Set(entity, "gone", new Note { Text = "before" });
                EntityData.Set(entity, "stays", new Note { Text = "before" });
                return (OwnedEntityRecords.Create(Hero, "retired-saves:horse", "Ash", 1, "{}", true).Record,
                    OwnedEntityRecords.Create(Hero, "retired-saves:horse", "Birch", 1, "{}", true).Record);
            });
            // a handler Kiln runs for the unloading instance, before the store's own cleanup froze what the mod holds
            mod.Retiring += () => TestMods.As(mod, () => WorldData.Set("handler", new Note { Text = "handler" }));
            TestMods.Retire(mod);

            TestMods.As(mod, () =>
            {
                Assert.True(WorldData.Contains("handler"));
                WorldData.Set("kept", new Note { Text = "world" });
                Assert.True(WorldData.Remove("gone"));
                PlayerData.Set(Steam, "kept", new Note { Text = "player" });
                Assert.True(PlayerData.Remove(Steam, "gone"));
                CharacterData.Set(Hero, "kept", new Note { Text = "character" });
                Assert.True(CharacterData.Remove(Hero, "gone"));
                CharacterData.Carried.Set(Hero, "kept", new Note { Text = "carried" });
                EntityData.Set(entity, "kept", new Note { Text = "entity" });
                Assert.True(EntityData.Remove(entity, "gone"));
                Assert.NotEqual(Guid.Empty, OwnedEntityRecords.Create(Hero, "retired-saves:horse", "Cedar", 1, "{}", true).Record.Id);
                var current = OwnedEntityRecords.Find(Hero, record.Id);
                Assert.NotNull(current);
                Assert.NotNull(OwnedEntityRecords.Update(current, "Ash the second", 1, "{}", true));
                Assert.NotNull(OwnedEntityRecords.Delete(doomed));

                // its reads are copies (33.23 kept them live): changing one saves nothing
                var copy = WorldData.Get<Note>("kept");
                Assert.Equal("world", copy.Text);
                copy.Text = "changed";
                Assert.Equal("world", WorldData.Get<Note>("kept").Text);
                Assert.True(WorldData.TryGet<Note>("kept", out var again) && !ReferenceEquals(again, copy));
                Assert.Equal("", WorldData.Get<Note>("absent").Text);
                Assert.False(WorldData.Contains("absent"));  // a read makes nothing
                Assert.Equal(["handler", "kept"], WorldData.Keys);
                Assert.Equal([Steam], PlayerData.Players);
                Assert.Equal([Hero], CharacterData.Characters);
                Assert.True(EntityData.Has(entity, "kept"));
                Assert.Equal(2, OwnedEntityRecords.For(Hero).Count);
            });

            var store = InstanceHarness.Store;
            Assert.All(store.BundlesWithPrefix("").Where(b => b.Mod == mod.Info.Id).SelectMany(b => b.Keys.Values),
                slot => Assert.Null(slot.Value));
            Assert.All(store.Entities.LiveRecs.SelectMany(r => r.ByMod["retired-saves"].Values), slot => Assert.Null(slot.Value));

            _h.Save(1);
            _h.Restart(1, new FakeInstanceWorld());
            var next = TestMods.Create("retired-saves");
            TestMods.As(next, () =>
            {
                Assert.Equal(["handler", "kept"], WorldData.Keys);
                Assert.Equal("world", WorldData.Get<Note>("kept").Text);
                Assert.Equal(["kept"], PlayerData.Keys(Steam));
                Assert.Equal("player", PlayerData.Get<Note>(Steam, "kept").Text);
                Assert.Equal(["kept"], CharacterData.Keys(Hero));
                Assert.Equal("character", CharacterData.Get<Note>(Hero, "kept").Text);
                Assert.Equal(["kept", "stays"], CharacterData.Carried.Keys(Hero));
                Assert.Equal("carried", CharacterData.Carried.Get<Note>(Hero, "kept").Text);
                Assert.Equal(["Ash the second", "Cedar"], OwnedEntityRecords.For(Hero).Select(r => r.DisplayName).Order());
                Assert.Equal("entity", EntityData.Get<Note>(entity, "kept").Text);
                Assert.True(EntityData.Has(entity, "stays"));
                Assert.False(EntityData.Has(entity, "gone"));
            });
            TestMods.Retire(next);
        }
        finally
        {
            TestWorld.Reset();
            TestWorld.Available = false;
        }
    }

    // CharacterData.Carried.Remove and EntityData.Clear are deletes of the mod's own data and act as Remove does (DECISIONS,
    // the answers to R6a's open questions): before that they passed 33.23's checks and removed nothing.
    [Fact]
    public void The_retired_instances_Carried_Remove_and_entity_Clear_act_and_the_next_load_finds_nothing()
    {
        TestWorld.Reset();
        var chest = InstanceHarness.ChestTemplate;
        TestWorld.Templates[chest] = new(3, 9, "PropChest");
        var (cleared, kept) = (new EntityId(0x10000), new EntityId(0x10001));
        TestWorld.World[cleared.Value] = new SpawnLink.Ent(cleared, chest, null, new WorldPosition(10, 0, 10), 0);
        TestWorld.World[kept.Value] = new SpawnLink.Ent(kept, chest, null, new WorldPosition(30, 0, 30), 0);
        try
        {
            var other = TestMods.Create("retired-deletes-other");
            TestMods.As(other, () =>
            {
                CharacterData.Carried.Set(Hero, "gone", new Note { Text = "theirs" });
                EntityData.Set(cleared, "gone", new Note { Text = "theirs" });
            });
            var mod = TestMods.Create("retired-deletes");
            TestMods.As(mod, () =>
            {
                CharacterData.Carried.Set(Hero, "gone", new Note { Text = "before" });
                CharacterData.Carried.Set(Hero, "stays", new Note { Text = "before" });
                EntityData.Set(cleared, "gone", new Note { Text = "before" });
                EntityData.Set(cleared, "gone too", new Note { Text = "before" });
                EntityData.Set(kept, "stays", new Note { Text = "before" });
            });
            _h.Save(1);  // the values are in a save already: the deletes reach the next one
            TestMods.Retire(mod);

            TestMods.As(mod, () =>
            {
                Assert.True(CharacterData.Carried.Remove(Hero, "gone"));
                Assert.False(CharacterData.Carried.Remove(Hero, "gone"));  // gone already
                Assert.False(CharacterData.Carried.Contains(Hero, "gone"));
                Assert.True(EntityData.Clear(cleared));
                Assert.False(EntityData.Clear(cleared));
                Assert.False(EntityData.Has(cleared, "gone"));
                // 33.23's checks stay
                Assert.Throws<ArgumentException>(() => CharacterData.Carried.Remove(default, "stays"));
                Assert.Throws<ArgumentException>(() => CharacterData.Carried.Remove(Hero, ""));
            });

            _h.Save(2);
            _h.Restart(2, new FakeInstanceWorld());
            var next = TestMods.Create("retired-deletes");
            TestMods.As(next, () =>
            {
                Assert.Equal(["stays"], CharacterData.Carried.Keys(Hero));
                Assert.False(EntityData.Has(cleared, "gone"));
                Assert.False(EntityData.Has(cleared, "gone too"));
                Assert.True(EntityData.Has(kept, "stays"));
            });
            TestMods.As(other, () =>  // another mod's data under the same names is not touched
            {
                Assert.Equal("theirs", CharacterData.Carried.Get<Note>(Hero, "gone").Text);
                Assert.Equal("theirs", EntityData.Get<Note>(cleared, "gone").Text);
            });
            TestMods.Retire(next);
            TestMods.Retire(other);
        }
        finally
        {
            TestWorld.Reset();
            TestWorld.Available = false;
        }
    }

    // MigrateFromPlayerData stays "the checks, then nothing" for the retired instance (DECISIONS). It moves a value from one
    // place to another, so a refused one must leave the value where it was, in memory and in the next save, and the next load
    // moves it as if nothing had been asked.
    [Fact]
    public void The_retired_instances_migration_moves_nothing_and_the_next_load_moves_the_value()
    {
        var mod = TestMods.Create("retired-migrate");
        TestMods.As(mod, () =>
        {
            PlayerData.Set(Steam, "legacy", new Note { Text = "account" });
            PlayerData.Set(Steam, "carried", new Note { Text = "account too" });
        });
        TestMods.Retire(mod);
        TestMods.As(mod, () =>
        {
            Assert.False(CharacterData.MigrateFromPlayerData(Hero, "legacy", Steam));
            Assert.False(CharacterData.Carried.MigrateFromPlayerData(Hero, "carried", Steam));
            Assert.Throws<ArgumentException>(() => CharacterData.MigrateFromPlayerData(default, "legacy", Steam));
            Assert.Throws<ArgumentException>(() => CharacterData.MigrateFromPlayerData(Hero, "", Steam));
            Assert.True(PlayerData.Contains(Steam, "legacy"));
            Assert.True(PlayerData.Contains(Steam, "carried"));
            Assert.False(CharacterData.Contains(Hero, "legacy"));
            Assert.False(CharacterData.Carried.Contains(Hero, "carried"));
        });
        _h.Save(1);
        _h.Restart(1, new FakeInstanceWorld());
        var next = TestMods.Create("retired-migrate");
        TestMods.As(next, () =>
        {
            Assert.Equal("account", PlayerData.Get<Note>(Steam, "legacy").Text);
            Assert.True(CharacterData.MigrateFromPlayerData(Hero, "legacy", Steam));
            Assert.True(CharacterData.Carried.MigrateFromPlayerData(Hero, "carried", Steam));
            Assert.Equal("account", CharacterData.Get<Note>(Hero, "legacy").Text);
            Assert.Equal("account too", CharacterData.Carried.Get<Note>(Hero, "carried").Text);
            Assert.Empty(PlayerData.Keys(Steam));
        });
        TestMods.Retire(next);
    }

    // ... and while a reload of the mod already runs, the old instance's writes do nothing: the new instance's data wins.
    [Fact]
    public void The_retired_instances_saves_do_nothing_while_a_reload_of_the_mod_runs()
    {
        TestWorld.Reset();
        TestWorld.Templates[InstanceHarness.ChestTemplate] = new(3, 9, "PropChest");
        var entity = new EntityId(0x10000);
        TestWorld.World[entity.Value] = new SpawnLink.Ent(entity, InstanceHarness.ChestTemplate, null, new WorldPosition(10, 0, 10), 0);
        var old = TestMods.Create("reloaded-saves");
        var record = TestMods.As(old, () =>
        {
            WorldData.Set("kept", new Note { Text = "old" });
            return OwnedEntityRecords.Create(Hero, "reloaded-saves:horse", "Ash", 1, "{}", true).Record;
        });
        TestMods.Retire(old);
        var next = TestMods.Create("reloaded-saves");
        ModContext.TrackLive(next);
        try
        {
            TestMods.As(next, () =>
            {
                WorldData.Set("kept", new Note { Text = "new" });
                PlayerData.Set(Steam, "kept", new Note { Text = "new" });
                CharacterData.Set(Hero, "kept", new Note { Text = "new" });
                CharacterData.Carried.Set(Hero, "kept", new Note { Text = "new" });
                EntityData.Set(entity, "kept", new Note { Text = "new" });
            });

            TestMods.As(old, () =>
            {
                WorldData.Set("kept", new Note { Text = "stale" });
                Assert.False(WorldData.Remove("kept"));
                PlayerData.Set(Steam, "kept", new Note { Text = "stale" });
                Assert.False(PlayerData.Remove(Steam, "kept"));
                CharacterData.Set(Hero, "kept", new Note { Text = "stale" });
                Assert.False(CharacterData.Remove(Hero, "kept"));
                CharacterData.Carried.Set(Hero, "kept", new Note { Text = "stale" });
                Assert.False(CharacterData.Carried.Remove(Hero, "kept"));
                Assert.False(EntityData.Clear(entity));
                var made = OwnedEntityRecords.Create(Hero, "reloaded-saves:horse", "Late", 1, "{}", true);
                Assert.True(made.Record.Id == Guid.Empty && made.Receipt.IsCompleted && made.Receipt.Result is null);
                Assert.Null(OwnedEntityRecords.Update(record, "Stale", 1, "{}", true));
                Assert.Null(OwnedEntityRecords.Delete(record));
                Assert.Equal("new", WorldData.Get<Note>("kept").Text);  // reading it is harmless
                // 33.23's checks still come first
                Assert.Throws<ArgumentException>(() => WorldData.Set("", new Note()));
                Assert.Throws<ArgumentException>(() => OwnedEntityRecords.Create(Hero, "other:horse", "Late", 1, "{}", true));
            });

            TestMods.As(next, () =>
            {
                Assert.Equal("new", WorldData.Get<Note>("kept").Text);
                Assert.Equal("new", PlayerData.Get<Note>(Steam, "kept").Text);
                Assert.Equal("new", CharacterData.Get<Note>(Hero, "kept").Text);
                Assert.Equal("new", CharacterData.Carried.Get<Note>(Hero, "kept").Text);
                Assert.Equal("new", EntityData.Get<Note>(entity, "kept").Text);
                Assert.Equal(["Ash"], OwnedEntityRecords.For(Hero).Select(r => r.DisplayName));
            });
        }
        finally
        {
            TestMods.Retire(next);
            TestWorld.Reset();
            TestWorld.Available = false;
        }
    }

    // The mod was reloaded twice, or its reload unloaded too: the first instance's save must not write over what the second one
    // left, also when no instance runs at that moment.
    [Fact]
    public void A_retired_instance_does_not_write_over_what_a_later_retired_instance_saved()
    {
        var first = TestMods.Create("twice-reloaded");
        ModContext.TrackLive(first);
        TestMods.As(first, () => WorldData.Set("kept", new Note { Text = "first" }));
        TestMods.Retire(first);
        TestMods.As(first, () => WorldData.Set("kept", new Note { Text = "first, unloading" }));  // no reload yet: saved
        var second = TestMods.Create("twice-reloaded");
        ModContext.TrackLive(second);
        TestMods.As(second, () =>
        {
            Assert.Equal("first, unloading", WorldData.Get<Note>("kept").Text);
            WorldData.Set("kept", new Note { Text = "second" });
        });
        TestMods.Retire(second);
        TestMods.As(first, () =>
        {
            WorldData.Set("kept", new Note { Text = "stale" });
            Assert.False(WorldData.Remove("kept"));
        });
        TestMods.As(second, () => WorldData.Set("last", new Note { Text = "second, unloading" }));  // the last one's still acts
        var third = TestMods.Create("twice-reloaded");
        ModContext.TrackLive(third);
        TestMods.As(third, () =>
        {
            Assert.Equal("second", WorldData.Get<Note>("kept").Text);
            Assert.Equal("second, unloading", WorldData.Get<Note>("last").Text);
        });
        TestMods.Retire(third);
    }

    // A value of the retired instance that cannot be written as JSON leaves the stored one, as the freeze at an unload does.
    [Fact]
    public void The_retired_instances_value_that_does_not_serialize_keeps_the_stored_one()
    {
        var mod = TestMods.Create("unserializable-saves");
        TestMods.As(mod, () => WorldData.Set("kept", new Note { Text = "stored" }));
        TestMods.Retire(mod);
        TestMods.As(mod, () => WorldData.Set("kept", new Unwritable()));
        Assert.Equal("{\"Text\":\"stored\"}", InstanceHarness.Store.FindBundle("world/unserializable-saves")!.Keys["kept"].Json);
    }

    private sealed class Unwritable
    {
        public string Text => throw new InvalidOperationException("this value cannot be written");
    }

    // The mod's own type: neither storing the retired instance's value nor reading a copy of it keeps the type, and so the
    // mod's load context, loaded (a live object in the store would, and so would the serializer's process-wide caches).
    [Fact]
    public void The_retired_instances_save_of_its_own_type_does_not_keep_the_type_loaded()
    {
        var mod = TestMods.Create("retired-type");
        TestMods.Retire(mod);
        var type = SaveItsOwnType(mod);
        for (var i = 0; type.IsAlive && i < 20; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }
        Assert.False(type.IsAlive, "the retired instance's save keeps the mod's type loaded");
        Assert.Equal("{\"Text\":\"mine\"}", InstanceHarness.Store.FindBundle("world/retired-type")!.Keys["mine"].Json);
    }

    // A collectible type, as a mod's is (emitted: a second load of this test assembly would stay loaded through its module
    // initializers).
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static WeakReference SaveItsOwnType(ModContext mod)
    {
        var builder = System.Reflection.Emit.AssemblyBuilder
            .DefineDynamicAssembly(new System.Reflection.AssemblyName("RetiredMod"), System.Reflection.Emit.AssemblyBuilderAccess.RunAndCollect)
            .DefineDynamicModule("RetiredMod").DefineType("ModNote", System.Reflection.TypeAttributes.Public);
        builder.DefineField("Text", typeof(string), System.Reflection.FieldAttributes.Public);
        var type = builder.CreateType();
        var value = Activator.CreateInstance(type)!;
        type.GetField("Text")!.SetValue(value, "mine");
        TestMods.As(mod, () =>
        {
            typeof(WorldData).GetMethod(nameof(WorldData.Set))!.MakeGenericMethod(type).Invoke(null, ["mine", value]);
            typeof(WorldData).GetMethod(nameof(WorldData.Get))!.MakeGenericMethod(type).Invoke(null, ["mine"]);
        });
        return new WeakReference(type);
    }

    // InstanceData's value writes need no change: a key belongs to its declaring instance, so 0.2.0-dev.33.23 threw for the
    // retired instance's write already, and it still does.
    [Fact]
    public void The_retired_instances_instance_value_write_throws_as_in_33_23()
    {
        var mod = TestMods.Create("retired-values");
        var key = TestMods.As(mod, () => InstanceData.Key<Kills>("kills"));
        var sword = _h.World.Give(_h.World.Chest(InstanceHarness.ChestTemplate, InstanceHarness.A), 0, Rec.Of(Rec.Sword));
        TestMods.Retire(mod);
        var thrown = Assert.Throws<InvalidOperationException>(() => TestMods.As(mod, () => sword.Set(key, new Kills())));
        Assert.Contains("belongs to a mod instance that has unloaded", thrown.Message);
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
        }, () => InstanceHarness.Store.BundlesWithPrefix("").Count(b => b.Mod == mod.Info.Id), LateCallShapes.NullUnderFlow);
        Assert.Empty(wrong);
        // the retired instance itself gets 33.23's answer: the player's Steam id is looked up first
        var thrown = Assert.Throws<InvalidOperationException>(() => TestMods.As(mod, () => EntityData.Set(player, "kept", new Note())));
        Assert.Contains("without a known Steam id", thrown.Message);
    }
}
