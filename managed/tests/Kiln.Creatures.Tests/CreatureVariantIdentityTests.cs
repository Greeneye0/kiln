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

    [Fact]
    public void A_live_replacement_gets_neither_the_variant_nor_the_unload_of_its_predecessor()
    {
        using var kiln = new KilnHarness();
        kiln.Spawned.AddTemplate("Animal_Wolf_T1", TemplateKind.Creature, "Wolf");
        kiln.Step(2);
        var mod = kiln.Load<CreatureSpawnCommandTests.EmptyTestMod>(new ModManifest("variant-reuse"));
        kiln.Step();
        var previous = IdentitySources.Entities;
        var serials = new Serials();
        try
        {
            IdentitySources.Entities = serials;
            kiln.As(mod, () => CreatureVariants.Register(new CreatureVariant { Id = "wolf_reuse", Base = "Animal_Wolf_T1" }));
            var spawn = kiln.As(mod, () => Creatures.Spawn("wolf_reuse", At));
            Assert.True(spawn.IsCompletedSuccessfully, spawn.Exception?.ToString());
            var id = spawn.Result;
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
