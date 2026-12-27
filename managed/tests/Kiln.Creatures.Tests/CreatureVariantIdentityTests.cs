// SPDX-License-Identifier: MIT
// CreatureVariants.Of: the variant of the creature that has the id, not of an earlier one. The game hands ids out again, and
// what reads Of (Kiln.Blocks' loot tables, the AI runtime, taming) would treat the next creature with the id as the variant.
using Xunit;
using Kiln;
using Kiln.TestKit;

namespace Kiln.CreaturesTests;

public sealed class CreatureVariantIdentityTests
{
    private static readonly WorldPosition At = new(20, 0, 20);

    private sealed class Away : IEntitySerialSource
    {
        public EntityId Hidden;
        public bool TryGetSerial(EntityId entity, out ulong serial)
        {
            serial = entity.Value;
            return entity != Hidden;
        }
    }

    [Fact]
    public void The_same_creature_can_return_after_an_area_unloads_during_a_prune()
    {
        using var kiln = new KilnHarness();
        kiln.Spawned.AddTemplate("Animal_Wolf_T1", TemplateKind.Creature, "Wolf");
        kiln.Step(2);
        var mod = kiln.Load<CreatureSpawnCommandTests.EmptyTestMod>(new ModManifest("variant-away"));
        kiln.Step();
        kiln.As(mod, () => CreatureVariants.Register(new CreatureVariant { Id = "wolf_away", Base = "Animal_Wolf_T1" }));
        var old = IdentitySources.Entities;
        var ids = new Away();
        IdentitySources.Entities = ids;
        try
        {
            EntityId Wolf() => kiln.As(mod, () => Creatures.Spawn("wolf_away", At)).Result;
            var e = Wolf();
            ids.Hidden = e;
            Assert.Null(kiln.Run(() => CreatureVariants.Of(e)));
            for (var i = 0; i < 140; i++) Wolf();
            ids.Hidden = default;
            Assert.Equal("wolf_away", kiln.Run(() => CreatureVariants.Of(e)?.Id));
        }
        finally { IdentitySources.Entities = old; }
    }

    [Fact]
    public void A_replacement_registration_does_not_claim_the_old_variants_body()
    {
        using var kiln = new KilnHarness();
        kiln.Spawned.AddTemplate("Animal_Wolf_T1", TemplateKind.Creature, "Wolf");
        kiln.Step(2);
        var mod = kiln.Load<CreatureSpawnCommandTests.EmptyTestMod>(new ModManifest("variant-one"));
        kiln.Step();
        kiln.As(mod, () => CreatureVariants.Register(new CreatureVariant { Id = "wolf_alpha", Base = "Animal_Wolf_T1" }));
        var e = kiln.As(mod, () => Creatures.Spawn("wolf_alpha", At, options: new CreatureSpawnOptions { DespawnOnUnload = false })).Result;
        kiln.Unload(mod, checkCollected: false);
        var other = kiln.Load<CreatureSpawnCommandTests.EmptyTestMod>(new ModManifest("variant-two"));
        kiln.Step();
        kiln.As(other, () => CreatureVariants.Register(new CreatureVariant { Id = "wolf_alpha", Base = "Animal_Wolf_T1" }));
        Assert.Null(kiln.Run(() => CreatureVariants.Of(e)));
    }

    /// <summary>A data pack that is loaded again, or a mod that registers its variant again, keeps the creatures that are there:
    /// they are that variant with the new values. One that is left out of the pack has none.</summary>
    [Fact]
    public void Creatures_keep_their_variant_when_its_owner_applies_it_again()
    {
        using var kiln = new KilnHarness();
        kiln.Spawned.AddTemplate("Animal_Wolf_T1", TemplateKind.Creature, "Wolf");
        kiln.Step(2);
        var mod = kiln.Load<CreatureSpawnCommandTests.EmptyTestMod>(new ModManifest("variant-again"));
        kiln.Step();
        EntityId Spawned(string id) => kiln.As(mod, () => Creatures.Spawn(id, At, options: new CreatureSpawnOptions { DespawnOnUnload = false })).Result;
        void Pack(string variants) => Assert.Empty(kiln.Run(() => Creatures.ApplyJson($"{{\"variants\": [{variants}]}}", "pack:variant-again", "a.json")).Errors);

        Pack("""{"id": "wolf_pack", "base": "Animal_Wolf_T1", "level": 3}""");
        var packed = Spawned("wolf_pack");
        Assert.Equal(3, kiln.Run(() => CreatureVariants.Of(packed)?.Level));
        Pack("""{"id": "WOLF_pack", "base": "Animal_Wolf_T1", "level": 5}""");
        Assert.Equal(5, kiln.Run(() => CreatureVariants.Of(packed)?.Level));
        Pack("");
        Assert.Null(kiln.Run(() => CreatureVariants.Of(packed)));

        kiln.As(mod, () => CreatureVariants.Register(new CreatureVariant { Id = "wolf_code", Base = "Animal_Wolf_T1", Level = 3 }));
        var coded = Spawned("wolf_code");
        kiln.As(mod, () => CreatureVariants.Register(new CreatureVariant { Id = "wolf_code", Base = "Animal_Wolf_T1", Level = 5 }));
        Assert.Equal(5, kiln.Run(() => CreatureVariants.Of(coded)?.Level));
    }

    [Fact]
    public void A_variant_is_no_longer_the_ids_once_its_creature_went()
    {
        using var kiln = new KilnHarness();
        kiln.Spawned.AddTemplate("Animal_Wolf_T1", TemplateKind.Creature, "Wolf");
        kiln.Step(2);
        var mod = kiln.Load<CreatureSpawnCommandTests.EmptyTestMod>(new ModManifest("variant-gone"));
        kiln.Step();
        kiln.As(mod, () => CreatureVariants.Register(new CreatureVariant { Id = "wolf_alpha", Base = "Animal_Wolf_T1" }));
        var spawn = kiln.As(mod, () => Creatures.Spawn("wolf_alpha", At, options: new CreatureSpawnOptions { DespawnOnUnload = false }));
        Assert.True(spawn.IsCompletedSuccessfully, spawn.Exception?.ToString());
        var e = spawn.Result;
        Assert.Equal("wolf_alpha", kiln.Run(() => CreatureVariants.Of(e)?.Id));

        kiln.Run(() => Spawn.Destroy(e));
        Assert.Null(kiln.Run(() => CreatureVariants.Of(e)));
    }

    private sealed class Serials : IEntitySerialSource
    {
        internal ulong Current = 1;
        public bool TryGetSerial(EntityId entity, out ulong serial) { serial = Current; return true; }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_live_replacement_gets_neither_the_variant_nor_the_unload_of_its_predecessor(bool delayed)
    {
        using var kiln = new KilnHarness();
        kiln.Spawned.AddTemplate("Animal_Wolf_T1", TemplateKind.Creature, "Wolf");
        kiln.Step(2);
        var mod = kiln.Load<CreatureSpawnCommandTests.EmptyTestMod>(new ModManifest("variant-reuse"));
        kiln.Step();
        var previous = IdentitySources.Entities;
        var serials = new Serials { Current = delayed ? 0UL : 1UL };
        try
        {
            IdentitySources.Entities = serials;
            kiln.As(mod, () => CreatureVariants.Register(new CreatureVariant { Id = "wolf_reuse", Base = "Animal_Wolf_T1" }));
            var spawn = kiln.As(mod, () => Creatures.Spawn("wolf_reuse", At));
            Assert.True(spawn.IsCompletedSuccessfully, spawn.Exception?.ToString());
            var id = spawn.Result;
            serials.Current = 1;
            Assert.Equal("wolf_reuse", kiln.Run(() => CreatureVariants.Of(id)?.Id));
            serials.Current++;
            var variant = kiln.Run(() => CreatureVariants.Of(id));
            kiln.Unload(mod, checkCollected: false);
            kiln.Step();
            Assert.Contains(kiln.Spawned.All, x => x.Entity == id);
            Assert.Null(variant);
        }
        finally { IdentitySources.Entities = previous; }
    }
}
