// SPDX-License-Identifier: MIT
// Creatures.Spawn(..., DespawnOnUnload: true): the spawning mod's creatures go when it unloads, also for a mod that only
// spawns (nothing else of it registers Kiln.Creatures' unload cleanup) and for one that unloads while the spawn is under way.
using Xunit;
using Kiln;
using Kiln.TestKit;

namespace Kiln.CreaturesTests;

public sealed class CreatureDespawnOnUnloadTests
{
    private static readonly WorldPosition At = new(20, 0, 20);

    private static KilnHarness Start()
    {
        var kiln = new KilnHarness();
        kiln.Spawned.AddTemplate("Animal_Wolf_T1", TemplateKind.Creature, "Wolf");
        kiln.Spawned.AddTemplate("Enemy_Vukah_Melee", TemplateKind.Creature, "Vukah Melee");
        kiln.Step(2);
        return kiln;
    }

    private static EntityId Spawned(Task<EntityId> spawn)
    {
        Assert.True(spawn.IsCompletedSuccessfully, spawn.Exception?.ToString());
        return spawn.Result;
    }

    private static int Destroys(KilnHarness kiln, EntityId e) =>
        kiln.Spawned.Calls.Count(c => c.Kind == FakeSpawnKind.Destroy && c.Entity == e);

    private sealed class Serials : IEntitySerialSource
    {
        public EntityId Hidden, Reused, Unstamped;
        public bool TryGetSerial(EntityId entity, out ulong serial)
        {
            serial = entity == Unstamped ? 0UL : entity.Value + (entity == Reused ? 1UL : 0UL);
            return entity != Hidden;
        }
    }

    [Fact]
    public void Unloaded_creatures_that_return_still_belong_to_the_mod_but_reused_ids_do_not()
    {
        using var kiln = Start();
        var mod = kiln.Load<CreatureSpawnCommandTests.EmptyTestMod>(new ModManifest("despawn-return"));
        kiln.Step();
        var old = IdentitySources.Entities;
        var ids = new Serials();
        IdentitySources.Entities = ids;
        try
        {
            EntityId Wolf() => Spawned(kiln.As(mod, () => Creatures.Spawn("Animal_Wolf_T1", At)));
            var returns = Wolf();
            ids.Hidden = returns;
            ids.Reused = Wolf();
            for (var i = 0; i < 70; ++i) Wolf();
            ids.Hidden = default;
            kiln.Unload(mod, checkCollected: false);
            kiln.Step();
            Assert.Equal(1, Destroys(kiln, returns));
            Assert.Equal(0, Destroys(kiln, ids.Reused));
        }
        finally { IdentitySources.Entities = old; }
    }

    [Fact]
    public void An_id_alone_does_not_authorize_destroying_a_stamped_replacement()
    {
        using var kiln = Start();
        var mod = kiln.Load<CreatureSpawnCommandTests.EmptyTestMod>(new ModManifest("despawn-unknown"));
        kiln.Step();
        var id = Spawned(kiln.As(mod, () => Creatures.Spawn("Animal_Wolf_T1", At)));
        var old = IdentitySources.Entities;
        var ids = new Serials { Unstamped = id };
        IdentitySources.Entities = ids;
        try
        {
            kiln.Run(() => CreatureVariants.TrackDespawn(mod.Context, id));
            ids.Unstamped = default;
            kiln.Unload(mod, checkCollected: false);
            Assert.Equal(0, Destroys(kiln, id));
        }
        finally { IdentitySources.Entities = old; }
    }

    [Fact]
    public void A_new_world_cannot_lose_an_entity_to_the_last_worlds_unload()
    {
        using var kiln = Start();
        var mod = kiln.Load<CreatureSpawnCommandTests.EmptyTestMod>(new ModManifest("despawn-next"));
        kiln.Step();
        var e = Spawned(kiln.As(mod, () => Creatures.Spawn("Animal_Wolf_T1", At)));
        var session = typeof(Lifecycle).GetField("_serverSession", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!;
        var old = session.GetValue(null);
        try
        {
            session.SetValue(null, (long)old! + 1);
            kiln.Unload(mod, checkCollected: false);
            kiln.Step();
            Assert.Equal(0, Destroys(kiln, e));
        }
        finally { session.SetValue(null, old); }
    }

    [Fact]
    public void A_mod_that_only_spawns_loses_its_DespawnOnUnload_creatures_when_it_unloads()
    {
        using var kiln = Start();
        var mod = kiln.Load<CreatureSpawnCommandTests.EmptyTestMod>(new ModManifest("despawn-spawn-only"));
        kiln.Step();

        var goes = Spawned(kiln.As(mod, () => Creatures.Spawn("Animal_Wolf_T1", At)));
        var stays = Spawned(kiln.As(mod, () => Creatures.Spawn("Enemy_Vukah_Melee", At,
            options: new CreatureSpawnOptions { DespawnOnUnload = false })));
        Assert.Equal(2, kiln.Spawned.All.Count);

        kiln.Unload(mod, checkCollected: false);
        kiln.Step();

        var left = kiln.Spawned.All.Select(s => s.Entity).ToList();
        Assert.DoesNotContain(goes, left);
        Assert.Contains(stays, left);   // DespawnOnUnload false: unchanged, the creature stays
    }

    /// <summary>A creature that went before its mod unloads (killed, destroyed) is not destroyed again at the unload: by
    /// then its id can be another entity's (the game hands ids out again). One destroyed through Kiln leaves the record;
    /// one that merely isn't there now stays on it (its area may only be unloaded).</summary>
    [Fact]
    public void A_creature_gone_before_the_unload_is_not_destroyed_again()
    {
        using var kiln = Start();
        var mod = kiln.Load<CreatureSpawnCommandTests.EmptyTestMod>(new ModManifest("despawn-gone-first"));
        kiln.Step();
        var gone = Spawned(kiln.As(mod, () => Creatures.Spawn("Animal_Wolf_T1", At)));
        kiln.Run(() => Spawn.Destroy(gone));
        for (var i = 0; i < 300; i++)
        {
            var e = Spawned(kiln.As(mod, () => Creatures.Spawn("Animal_Wolf_T1", At)));
            kiln.Run(() => Spawn.Destroy(e));
        }
        var stays = Spawned(kiln.As(mod, () => Creatures.Spawn("Enemy_Vukah_Melee", At)));
        var record = (System.Collections.IDictionary)typeof(CreatureVariants)
            .GetField("Despawn", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!.GetValue(null)!;
        var kept = kiln.Run(() => ((System.Collections.ICollection)record[mod.Context]!).Count);
        Assert.Equal(1, kept);

        kiln.Unload(mod, checkCollected: false);
        kiln.Step();
        Assert.Equal(1, Destroys(kiln, gone));
        Assert.Equal(1, Destroys(kiln, stays));
        Assert.Empty(kiln.Spawned.All);
    }

    [Fact]
    public void A_mod_that_only_spawns_is_collected_after_its_unload()
    {
        using var kiln = Start();
        var mod = kiln.Load<CreatureSpawnCommandTests.EmptyTestMod>(new ModManifest("despawn-collected"));
        kiln.Step();
        Spawned(kiln.As(mod, () => Creatures.Spawn("Animal_Wolf_T1", At)));

        kiln.Unload(mod);   // checks the load context is collected: the despawn record must not pin the mod
        Assert.Empty(kiln.Spawned.All);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_mod_that_unloads_while_its_spawn_is_under_way_loses_the_creature_at_once(bool variant)
    {
        using var kiln = Start();
        var mod = kiln.Load<CreatureSpawnCommandTests.EmptyTestMod>(new ModManifest("despawn-mid-spawn"));
        kiln.Step();
        if (variant) kiln.As(mod, () => CreatureVariants.Register(new CreatureVariant { Id = "wolf_mid", Base = "Animal_Wolf_T1" }));
        var context = mod.Context;

        // The mod's unload lands between the spawn and its result (Kiln's own handler: no mod owns it).
        var retire = kiln.Run(() => Events.On<EntitySpawnedEvent>(_ => context.Retire()));
        var e = Spawned(kiln.As(mod, () => Creatures.Spawn(variant ? "wolf_mid" : "Animal_Wolf_T1", At)));
        kiln.Run(retire.Dispose);

        Assert.False(context.Alive);
        Assert.DoesNotContain(e, kiln.Spawned.All.Select(s => s.Entity));
        Assert.Equal(1, Destroys(kiln, e));
    }

    [Fact]
    public void A_hot_reload_takes_the_old_loads_creatures_and_leaves_the_new_loads_to_its_own_unload()
    {
        using var kiln = Start();
        var mod = kiln.Load<CreatureSpawnCommandTests.EmptyTestMod>(new ModManifest("despawn-reload"));
        kiln.Step();
        var oldContext = mod.Context;
        var old = Spawned(kiln.As(mod, () => Creatures.Spawn("Animal_Wolf_T1", At)));

        kiln.Reload(mod, checkCollected: false);
        kiln.Step();
        Assert.NotSame(oldContext, mod.Context);
        Assert.DoesNotContain(old, kiln.Spawned.All.Select(s => s.Entity));

        // same mod id, new instance: it subscribes its own cleanup and the old one's is spent
        var fresh = Spawned(kiln.As(mod, () => Creatures.Spawn("Enemy_Vukah_Melee", At)));
        kiln.Step();
        Assert.Contains(fresh, kiln.Spawned.All.Select(s => s.Entity));

        kiln.Unload(mod, checkCollected: false);
        kiln.Step();
        Assert.Empty(kiln.Spawned.All);
        Assert.Equal(1, Destroys(kiln, old));
        Assert.Equal(1, Destroys(kiln, fresh));
    }

    [Fact]
    public void A_mod_that_also_uses_Creatures_Of_gets_each_creature_destroyed_once()
    {
        using var kiln = Start();
        var mod = kiln.Load<CreatureSpawnCommandTests.EmptyTestMod>(new ModManifest("despawn-with-of"));
        kiln.Step();

        var first = Spawned(kiln.As(mod, () => Creatures.Spawn("Animal_Wolf_T1", At)));
        kiln.As(mod, () => { _ = Creatures.Of(first); });   // OwnerKey.Caller registers the same cleanup
        var second = Spawned(kiln.As(mod, () => Creatures.Spawn("Enemy_Vukah_Melee", At)));

        kiln.Unload(mod, checkCollected: false);
        kiln.Step();

        Assert.Empty(kiln.Spawned.All);
        Assert.Equal(1, Destroys(kiln, first));
        Assert.Equal(1, Destroys(kiln, second));
    }

    private sealed class MissingIdentity : IEntitySerialSource
    {
        public bool TryGetSerial(EntityId entity, out ulong serial) => throw new KilnUnavailableException("identity.entities");
    }

    [Fact]
    public void An_unstamped_spawn_still_despawns_when_identity_is_unavailable()
    {
        using var kiln = Start();
        var mod = kiln.Load<CreatureSpawnCommandTests.EmptyTestMod>(new ModManifest("despawn-no-identity"));
        kiln.Step();
        var previous = IdentitySources.Entities;
        try
        {
            IdentitySources.Entities = new MissingIdentity();
            var id = Spawned(kiln.As(mod, () => Creatures.Spawn("Animal_Wolf_T1", At)));
            kiln.Unload(mod, checkCollected: false);
            kiln.Step();
            Assert.Equal(1, Destroys(kiln, id));
            Assert.Empty(kiln.Spawned.All);
        }
        finally { IdentitySources.Entities = previous; }
    }
}
