// SPDX-License-Identifier: MIT
// The "revives" effect (since 0.2.0-dev.33.23, sailia's Resurrection for More Spells): a program signals each downed
// friend in its area or zone with a revive tag (the health share), and Kiln.Blocks hands it to Players.Revive. Checked by
// running the generated program on the zone tests' machine: a downed one (no health, the game's Dead state) gets the
// revive and nothing else; a living friend gets the other effects and no revive; an enemy gets neither.
using System.Numerics;
using Xunit;

namespace Kiln.BlockTests;

public sealed partial class DeliveryChannelZoneTests
{
    private static readonly PlayerReviveBlock Half = new() { Health = 0.5 };

    private static (Vm Vm, string Listing) Delivered(PlacedDelivery d, Vector3[] positions, uint[] friends, uint[] downed, string name = "revive")
    {
        var mod = new ModBlocks("revive-test", 1);
        var ctx = new BlockContext(mod, $"ability {name}") { Low = new Lowered(mod) };
        var (_, blob, _, listing) = EffectEmitter.DeliveryProgram(ctx, name, d, "delivery", null, "onCast", false);
        var vm = new Vm(blob) { Positions = positions, Friends = friends, Downed = downed, Low = ctx.Low };
        vm.Run(steps: 100, dt: 0.05);
        return (vm, listing);
    }

    private static readonly Vector3[] Four = [new(1, 0, 0), new(0, 0, 2), new(-2, 0, 0), new(0, 0, -3)];

    [Fact]
    public void An_area_on_friends_revives_its_downed_friends_and_heals_its_living_ones()
    {
        // 1 and 4 are living friends, 2 a downed friend, 3 a downed enemy
        var around = new AroundBlock { Radius = 5, Affects = AreaAffects.Friends, Effects = [new EffectBlock { Heal = 4, Revives = Half }] };
        var (vm, listing) = Delivered(around, Four, friends: [1, 2, 4], downed: [2, 3]);
        Assert.Equal([1u, 4u], vm.Heals.Select(h => h.Who));
        Assert.Equal([(2u, 0.5f)], vm.Revives);
        Assert.Contains("isInState(", listing);
    }

    [Fact]
    public void A_zone_of_revives_alone_revives_each_downed_friend_at_each_tick_and_does_nothing_else()
    {
        var zone = new ZoneBlock
        {
            Radius = 4, Seconds = 2, TickEvery = 1, Affects = AreaAffects.Friends,
            Effects = [new EffectBlock { Revives = new PlayerReviveBlock { Health = 1 } }],
        };
        var (vm, _) = Delivered(zone, Four, friends: [1, 2], downed: [2]);
        Assert.NotEmpty(vm.Revives);
        Assert.All(vm.Revives, r => Assert.Equal((2u, 1f), r));
        Assert.Empty(vm.Heals);
        Assert.Empty(vm.EntitySignals);
    }

    [Fact]
    public void An_area_without_revives_is_the_program_it_was_and_skips_the_downed_as_before()
    {
        var around = new AroundBlock { Radius = 5, Affects = AreaAffects.Friends, Effects = [new EffectBlock { Heal = 4 }] };
        var (vm, listing) = Delivered(around, Four, friends: [1, 2, 4], downed: [2, 3]);
        Assert.DoesNotContain("isInState(", listing);
        Assert.Equal([1u, 4u], vm.Heals.Select(h => h.Who));
        Assert.Empty(vm.Revives);
    }

    [Fact]
    public void An_effect_on_a_target_of_its_own_signals_its_revive_for_the_server_to_judge()
    {
        // the caster's own effects: the server revives only a downed player, so this one is answered "not downed"
        var (vm, _) = Delivered(new SelfBlock { Effects = [new EffectBlock { Revives = new PlayerReviveBlock { Health = 0.25 } }] }, [], [], []);
        Assert.Equal([(101u, 0.25f)], vm.Revives);
    }

    // lab 12-20 (lab-3323-final revive2): Birch's Resurrection revived Ash, but PlayerRevivedEvent said "by 0". An around's
    // program signals its revives and destroys its entity in the same step, and a signal's root is read a step later from that
    // entity (a signal carries no root, as EffectActions' By says). The program names its caster in the same step, before its revives.
    [Fact]
    public void An_areas_revive_names_its_caster_in_the_same_step()
    {
        var around = new AroundBlock { Radius = 5, Affects = AreaAffects.Friends, Effects = [new EffectBlock { Heal = 4, Revives = Half }] };
        var (vm, _) = Delivered(around, Four, friends: [1, 2, 4], downed: [2, 3]);
        Assert.Equal([(2u, 101u)], vm.RevivedBy);
    }

    [Fact]
    public void A_zones_revive_names_its_caster_at_each_tick_and_so_does_one_on_a_target_of_its_own()
    {
        var zone = new ZoneBlock
        {
            Radius = 4, Seconds = 2, TickEvery = 1, Affects = AreaAffects.Friends,
            Effects = [new EffectBlock { Revives = new PlayerReviveBlock { Health = 1 } }],
        };
        var (vm, _) = Delivered(zone, Four, friends: [1, 2], downed: [2]);
        Assert.NotEmpty(vm.RevivedBy);
        Assert.All(vm.RevivedBy, r => Assert.Equal((2u, 101u), r));
        var (self, _) = Delivered(new SelfBlock { Effects = [new EffectBlock { Revives = Half }] }, [], [], []);
        Assert.Equal([(101u, 101u)], self.RevivedBy);
    }

    [Fact]
    public void The_server_credits_a_revive_to_the_caster_its_program_signalled_in_the_same_step()
    {
        var revived = new List<(EntityId Who, float Share, EntityId By)>();
        AbilityRuntime.ReviveOverride = (who, share, by) => revived.Add((who, share, by));
        try
        {
            var tag = AbilityRuntime.ReviveTag(0.6);
            // as in the lab: the one-shot area's entity is gone when its signals are read, so they carry no root
            AbilityRuntime.OnSignal(Signal(31, SignalTags.Revive, 15, step: 7, root: 0));
            AbilityRuntime.OnSignal(Signal(31, tag, 16, step: 7, root: 0));
            Assert.Equal([(new EntityId(16), 0.6f, new EntityId(15))], revived);

            // another impact's caster, or this impact's from another step, is not this revive's: it has the root (none here)
            revived.Clear();
            AbilityRuntime.OnSignal(Signal(32, tag, 17, step: 7, root: 0));
            AbilityRuntime.OnSignal(Signal(31, tag, 18, step: 9, root: 0));
            Assert.Equal([(new EntityId(17), 0.6f, EntityId.None), (new EntityId(18), 0.6f, EntityId.None)], revived);

            // a program that signalled no caster (a signal the core dropped) still has its root where it lasts (a zone's entity)
            revived.Clear();
            AbilityRuntime.OnSignal(Signal(34, tag, 21, step: 9, root: 15));
            Assert.Equal([(new EntityId(21), 0.6f, new EntityId(15))], revived);

            // a caster revived by their own effect names no reviver, as before
            revived.Clear();
            AbilityRuntime.OnSignal(Signal(33, SignalTags.Revive, 19, step: 9, root: 0));
            AbilityRuntime.OnSignal(Signal(33, tag, 19, step: 9, root: 0));
            Assert.Equal([(new EntityId(19), 0.6f, EntityId.None)], revived);
        }
        finally
        {
            AbilityRuntime.ReviveOverride = null;
        }
    }

    // review 12-20: one caster's area reaching two downed friends names that caster for each of them
    [Fact]
    public void An_areas_revive_of_two_downed_friends_names_its_caster_for_each()
    {
        var around = new AroundBlock { Radius = 5, Affects = AreaAffects.Friends, Effects = [new EffectBlock { Revives = Half }] };
        var (vm, _) = Delivered(around, Four, friends: [1, 2, 3], downed: [2, 3]);
        Assert.Equal([(2u, 101u), (3u, 101u)], vm.RevivedBy.OrderBy(r => r.Who));
    }

    // review 12-20: two one-shot spells in one step (their signals interleave: two job threads push them), and one caster
    // reviving two players, each named; a caster signal of none (a program with no root) does not hide the root
    [Fact]
    public void Two_casters_reviving_in_one_step_are_each_named_for_their_own_revives()
    {
        var revived = new List<(EntityId Who, float Share, EntityId By)>();
        AbilityRuntime.ReviveOverride = (who, share, by) => revived.Add((who, share, by));
        try
        {
            var tag = AbilityRuntime.ReviveTag(0.5);
            AbilityRuntime.OnSignal(Signal(41, SignalTags.Revive, 15, step: 20, root: 0));
            AbilityRuntime.OnSignal(Signal(42, SignalTags.Revive, 25, step: 20, root: 0));
            AbilityRuntime.OnSignal(Signal(41, tag, 16, step: 20, root: 0));
            AbilityRuntime.OnSignal(Signal(42, tag, 26, step: 20, root: 0));
            AbilityRuntime.OnSignal(Signal(41, SignalTags.Revive, 15, step: 20, root: 0));
            AbilityRuntime.OnSignal(Signal(41, tag, 17, step: 20, root: 0));
            Assert.Equal([(new EntityId(16), 0.5f, new EntityId(15)), (new EntityId(26), 0.5f, new EntityId(25)), (new EntityId(17), 0.5f, new EntityId(15))], revived);

            revived.Clear();
            AbilityRuntime.OnSignal(Signal(43, SignalTags.Revive, 0, step: 20, root: 15));
            AbilityRuntime.OnSignal(Signal(43, tag, 18, step: 20, root: 15));
            Assert.Equal([(new EntityId(18), 0.5f, new EntityId(15))], revived);
        }
        finally
        {
            AbilityRuntime.ReviveOverride = null;
        }
    }

    // review 12-20: whatever carries the revive, its program signals its caster right before its revives. An around and a cone
    // destroy their entity in the step they signal; so do an item's use or a cast's spawned template (SelfProgram) and a target
    // Kiln names (TargetProgram); a projectile's flight ends at its hit. A zone, a wielder's hits and a leftover place too.
    [Fact]
    public void Every_program_that_revives_signals_its_caster_just_before_its_revives()
    {
        static BlockContext Ctx()
        {
            var mod = new ModBlocks("revive-test", 1);
            return new BlockContext(mod, "ability rez") { Low = new Lowered(mod) };
        }
        var listings = new (string Name, string Listing)[]
        {
            ("around", EffectEmitter.DeliveryProgram(Ctx(), "around", new AroundBlock { Radius = 5, Affects = AreaAffects.Friends, Effects = [new EffectBlock { Heal = 2, Revives = Half }] },
                "delivery", null, "onCast", false).Listing),
            ("cone", EffectEmitter.DeliveryProgram(Ctx(), "cone", new ConeBlock { Range = 5, Angle = 90, Affects = AreaAffects.Friends, Effects = [new EffectBlock { Revives = Half }] },
                "delivery", null, "onCast", false).Listing),
            ("zone", EffectEmitter.DeliveryProgram(Ctx(), "zone", new ZoneBlock { Radius = 4, Seconds = 2, TickEvery = 1, Affects = AreaAffects.Friends, Effects = [new EffectBlock { Revives = Half }] },
                "delivery", null, "onCast", false).Listing),
            ("self", EffectEmitter.SelfProgram(Ctx(), "self", [new EffectBlock { Revives = Half }], "onUse").Listing),
            ("target", EffectEmitter.TargetProgram(Ctx(), "target", [new EffectBlock { Revives = Half }], "effects").Listing),
            ("point", EffectEmitter.PointProgram(Ctx(), "point", [new EffectBlock { Area = new AreaBlock { Radius = 3, Affects = AreaAffects.Friends, Effects = [new EffectBlock { Revives = Half }] } }],
                "onImpact", false).Listing),
            ("projectile", EffectEmitter.ProjectileProgram(Ctx(), "bolt", [new EffectBlock { Revives = Half }], "onCast", [new EffectBlock { Revives = Half }], "onHit", false).Listing),
            ("wielder", EffectEmitter.OnHitProgram(Ctx(), "wield", [new EffectBlock { Revives = Half }], "onHit").Listing),
        };
        foreach (var (name, listing) in listings)
        {
            var lines = listing.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var revives = Enumerable.Range(0, lines.Length).Where(i => IsRevive(lines[i])).ToList();
            Assert.True(revives.Count > 0, $"{name}: no revive\n{listing}");
            foreach (var i in revives)
                Assert.True(i > 0 && (lines[i - 1] == "kiln.Signal(caster, reviver)" || IsRevive(lines[i - 1])), $"{name}: line {i}, a revive with no caster before it\n{listing}");
        }
        // a projectile's cast (on the caster) and its hit (on what it struck) both
        var flight = listings.Single(l => l.Name == "projectile").Listing.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        Assert.Contains(flight, l => IsRevive(l) && l.StartsWith("kiln.Signal(caster, ", StringComparison.Ordinal));
        Assert.Contains(flight, l => IsRevive(l) && !l.StartsWith("kiln.Signal(caster, ", StringComparison.Ordinal));

        static bool IsRevive(string line) =>
            line.StartsWith("kiln.Signal(", StringComparison.Ordinal) && line.Contains(", revive", StringComparison.Ordinal) && !line.EndsWith(", reviver)", StringComparison.Ordinal);
    }

    private static ImpactSignalEvent Signal(uint impact, uint tag, uint value, ulong step, uint root) =>
        new(new ImpactRef(impact, 1, new EntityId(100), new EntityId(root)), tag, 1, 0, BitConverter.GetBytes(value), step);

    [Theory]
    [InlineData(0)]
    [InlineData(-0.5)]
    [InlineData(1.5)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    public void A_revive_share_that_is_not_above_0_and_at_most_1_is_an_error_at_its_health(double health)
    {
        var around = new AroundBlock { Radius = 5, Affects = AreaAffects.Friends, Effects = [new EffectBlock { Revives = new PlayerReviveBlock { Health = health } }] };
        var e = Assert.Throws<BlockError>(() => Delivered(around, Four, [], []));
        Assert.Equal("delivery.effects[0].revives.health", e.Field);
    }

    [Fact]
    public void A_revive_on_a_place_with_no_target_is_an_error_like_a_heal()
    {
        // a projectile's leftover place (PointProgram) has no target of its own: as with a heal, the revive goes in an Area
        var ctx = new BlockContext(new ModBlocks("revive-test", 1), "ability rez");
        var e = Assert.Throws<BlockError>(() => EffectEmitter.PointProgram(ctx, "rez", [new EffectBlock { Revives = Half }], "onImpact", false));
        Assert.Equal("onImpact[0]", e.Field);
        Assert.Contains("revives", e.Message);
        Assert.Equal(e.Message, Assert.Throws<BlockError>(() => EffectEmitter.PointProgram(ctx, "heal", [new EffectBlock { Heal = 3 }], "onImpact", false)).Message);
        var ok = EffectEmitter.PointProgram(ctx, "area", [new EffectBlock { Area = new AreaBlock { Radius = 3, Affects = AreaAffects.Friends, Effects = [new EffectBlock { Revives = Half }] } }], "onImpact", false);
        Assert.Contains("isInState(", ok.Listing);
    }

    [Fact]
    public void A_spell_reads_revives_from_json_and_lowers()
    {
        const string Json = """
            { "name": "Resurrection", "cast": { "manaCost": 30 },
              "delivery": { "type": "around", "radius": 6, "affects": "friends", "effects": [ { "revives": { "health": 0.5 } } ] } }
            """;
        var spell = BlockJson.Parse<SpellBlock>(Json);
        var effect = Assert.Single(Assert.IsType<AroundBlock>(spell.Delivery).Effects).Inline!;
        Assert.Equal(0.5, effect.Revives!.Health);
        Assert.Equal("Revive at 50% health", effect.Revives.DisplayName);
        Assert.NotNull(Spell(Json)["templates"]);
    }

    // review 12-20: an effect with no revive is written as it was (no "revives": null), as the other optional parts since
    // 0.2.0-dev.32.37 are: every frozen effect of every mod kept its JSON, and a plan of wide effects fits its byte budget
    // as before (KindCompileTests.A_plan_has_at_most_4096_objects_and_lists went over 1 MiB with the null written)
    [Fact]
    public void An_effect_without_a_revive_is_written_as_before_and_one_with_it_names_it()
    {
        Assert.DoesNotContain("revives", KindCompiler.Freeze("t", "e", new EffectBlock { Heal = 1 }).Json);
        var with = KindCompiler.Freeze("t", "e", new EffectBlock { Revives = Half }).Json;
        Assert.Contains("\"revives\":{", with);
        Assert.Contains("\"health\":0.5", with);
    }

    [Fact]
    public void A_revive_tag_carries_its_share_in_thousandths_in_a_space_of_its_own()
    {
        Assert.Equal(0.5f, AbilityRuntime.ReviveShareOf(AbilityRuntime.ReviveTag(0.5)));
        Assert.Equal(1f, AbilityRuntime.ReviveShareOf(AbilityRuntime.ReviveTag(1)));
        Assert.Equal(0.001f, AbilityRuntime.ReviveShareOf(AbilityRuntime.ReviveTag(0.0001)));  // never 0: at least 1 health
        Assert.Equal(0.333f, AbilityRuntime.ReviveShareOf(AbilityRuntime.ReviveTag(1 / 3.0)));
        Assert.Null(AbilityRuntime.ReviveShareOf(SignalTags.Revive));          // no share
        Assert.Null(AbilityRuntime.ReviveShareOf(SignalTags.Revive | 1001));   // more than all
        Assert.Null(AbilityRuntime.ReviveShareOf(SignalTags.Status | 500));    // another space
        Assert.Null(AbilityRuntime.ReviveShareOf(SignalTags.Cleanse | 500));
        Assert.Equal(SignalTags.Revive, AbilityRuntime.ReviveTag(0.5) & 0xFFFF8000);
    }
}
