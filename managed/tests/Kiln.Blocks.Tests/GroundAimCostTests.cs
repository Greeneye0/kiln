// SPDX-License-Identifier: MIT
// Verifies that SpellBlock ground-aim / aim-placed deliveries register spell-scoped aim demand (on commit, for the
// spell and its eternal twin) rather than global AimCache demand, while AbilityBlock keeps global demand.
using Kiln;
using Kiln.BlockTests;
using Xunit;

namespace GroundAimRegistration;

[Collection("aim cache")]
public sealed class GroundAimCostTests : IDisposable
{
    private readonly Lowered.ILoweredSink? _priorSink = Lowered._sinkOverride;
    private readonly bool _auto = AimCache.AutoStart;

    public GroundAimCostTests()
    {
        Lowered._sinkOverride = new NullSink();
        AimCache.AutoStart = false;
        AimCache.Reset();
    }

    public void Dispose()
    {
        AimCache.Reset();
        AimCache.AutoStart = _auto;
        Lowered._sinkOverride = _priorSink;
    }

    [Fact]
    public void Ground_aim_spell_scopes_demand_to_spell_and_eternal_items_not_global()
    {
        var mod = new ModBlocks("ground-aim-cost-test", 1);
        var handle = (SpellHandle)Compiler.Define(mod, "probe_zone", new SpellBlock
        {
            Name = "Probe Zone",
            Cast = new CastBlock(),
            Eternal = new EternalSpell { Rarity = Rarity.Rare },
            Delivery = new ZoneBlock
            {
                At = PlaceAt.Aim,
                GroundAim = true,
                AimRange = 40,
                Radius = 3,
                Seconds = 5,
                Effects = [new EffectBlock { Heal = 1 }],
            },
        });

        Assert.True(AimCache.Demand);
        Assert.False(AimCache.HasGlobalDemand);
        Assert.Empty(AimCache.WantedRanges);
        Assert.True(AimCache.HasSpellDemand(BlockIds.Fnv(handle.Guid)));
        Assert.NotNull(handle.Eternal);
        Assert.True(AimCache.HasSpellDemand(handle.Eternal!.Id));
    }

    [Fact]
    public void Ground_aim_ability_keeps_global_demand()
    {
        var mod = new ModBlocks("ground-aim-ability-test", 1);
        Compiler.Define(mod, "balm", new AbilityBlock
        {
            Name = "Balm",
            Delivery = new ZoneBlock
            {
                At = PlaceAt.Aim,
                GroundAim = true,
                AimRange = 40,
                Radius = 3,
                Seconds = 5,
                Effects = [new EffectBlock { Heal = 1 }],
            },
        });

        Assert.True(AimCache.Demand);
        Assert.True(AimCache.HasGlobalDemand);
        Assert.Contains(40f, AimCache.WantedRanges);
    }
}
