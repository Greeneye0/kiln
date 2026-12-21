// SPDX-License-Identifier: MIT
// 0.2.0-dev.33.23 (sailia, More Spells' gas spells): damage as a share of the target's maximum health, per kind, with a cap and an
// elite's and a boss's own share or cap (DamageBlock.MaxHealthShare, MaxHealthCap, Elite, Boss; Kiln.Blocks MaxHealthShares). The
// arithmetic, the JSON, the program an effect compiles to and where a share is refused. The game's answers are the lab's
// (mods/tests/maxhealth-share-test).
using System.Buffers.Binary;
using System.Text.Json;
using Xunit;

namespace Kiln.BlockTests;

[Collection("max-health shares")]
public sealed class MaxHealthShareTests : IDisposable
{
    private const int Poison = 7, Fire = 3;   // DamageShares' order: cut pierce blunt fire ice shroud lightning poison

    public void Dispose() => MaxHealthShares.RankOf = CreatureRanks.RankOfEntity;

    private static BlockContext Ctx() => new(new ModBlocks("share-test", 1), "status sickened");

    private static MaxHealthShares.Spec Spec(DamageBlock d) => MaxHealthShares.SpecOf(Ctx(), d, "damage")!;

    private static float[] Amounts(DamageBlock d, CreatureRank? rank, int maxHealth)
    {
        var into = new float[MaxHealthShares.Kinds];
        MaxHealthShares.Amounts(Spec(d), rank, maxHealth, into);
        return into;
    }

    private static readonly DamageBlock Gas = new() { Poison = 6, MaxHealthShare = new DamageShares { Poison = 0.02f }, MaxHealthCap = 80 };

    // the first-hit test's rank answer, built once with the class (mhs-order-3324). The game's rank read returns a rank through
    // RankOfTemplate, which the warm-up runs on a catalog template; this test has no catalog, so a stand-in that built a
    // CreatureRank? at the hit compiled Nullable<CreatureRank>'s constructor inside the count when no earlier test had built one.
    private static readonly CreatureRank? BossRank = CreatureRank.Boss;

    // ---- the arithmetic ------------------------------------------------------------------------------------------------

    [Fact]
    public void The_share_is_that_part_of_the_maximum_health()
    {
        var d = new DamageBlock { MaxHealthShare = new DamageShares { Poison = 0.02f } };
        Assert.Equal(20f, Amounts(d, CreatureRank.Ordinary, 1000)[Poison], 3);
        Assert.Equal(0.02f * 37, Amounts(d, CreatureRank.Ordinary, 37)[Poison], 4);
        // every other kind takes nothing
        Assert.Equal(20f, Amounts(d, CreatureRank.Ordinary, 1000).Sum(), 3);
    }

    [Fact]
    public void The_cap_bounds_the_share_part_of_one_hit()
    {
        Assert.Equal(20f, Amounts(Gas, CreatureRank.Ordinary, 1000)[Poison], 3);      // under the cap: the share
        Assert.Equal(80f, Amounts(Gas, CreatureRank.Ordinary, 4000)[Poison], 3);      // exactly at it
        Assert.Equal(80f, Amounts(Gas, CreatureRank.Ordinary, 250_000)[Poison], 3);   // over it: the cap
        // a cap of 0: the share deals nothing
        Assert.Equal(0f, Amounts(Gas with { MaxHealthCap = 0 }, CreatureRank.Ordinary, 1000)[Poison]);
    }

    [Fact]
    public void Several_kinds_at_once_keep_their_proportions_under_the_cap()
    {
        var d = new DamageBlock { MaxHealthShare = new DamageShares { Poison = 0.02f, Fire = 0.01f }, MaxHealthCap = 150 };
        var a = Amounts(d, CreatureRank.Ordinary, 10_000);   // 200 poison + 100 fire = 300, over 150
        Assert.Equal(100f, a[Poison], 3);
        Assert.Equal(50f, a[Fire], 3);
        Assert.Equal(150f, a.Sum(), 3);
        var b = Amounts(d, CreatureRank.Ordinary, 1000);     // 20 + 10 = 30, under it
        Assert.Equal(20f, b[Poison], 3);
        Assert.Equal(10f, b[Fire], 3);
    }

    [Fact]
    public void A_boss_takes_its_own_cap_and_an_elite_its_own_share()
    {
        var d = Gas with
        {
            MaxHealthCap = null,
            Elite = new MaxHealthPart { MaxHealthShare = new DamageShares { Poison = 0.01f } },
            Boss = new MaxHealthPart { MaxHealthCap = 40 },
        };
        Assert.Equal(2000f, Amounts(d, CreatureRank.Ordinary, 100_000)[Poison], 2);   // no cap for an ordinary one
        Assert.Equal(1000f, Amounts(d, CreatureRank.Elite, 100_000)[Poison], 2);      // its own share, no cap
        Assert.Equal(40f, Amounts(d, CreatureRank.Boss, 100_000)[Poison], 3);         // elite's share, its own cap
        Assert.Equal(10f, Amounts(d, CreatureRank.Boss, 1000)[Poison], 3);            // under the cap: elite's share
    }

    [Fact]
    public void What_a_part_leaves_out_comes_from_the_next_one_down()
    {
        // only an elite's cap: a boss takes it too
        var d = Gas with { MaxHealthCap = null, Elite = new MaxHealthPart { MaxHealthCap = 50 } };
        var s = Spec(d);
        Assert.Equal(s.Elite, s.Boss);
        Assert.Equal(50f, Amounts(d, CreatureRank.Boss, 100_000)[Poison], 3);
        Assert.Equal(2000f, Amounts(d, CreatureRank.Ordinary, 100_000)[Poison], 2);
        // a boss's own share keeps the ordinary cap
        var e = Gas with { Boss = new MaxHealthPart { MaxHealthShare = new DamageShares { Poison = 0.005f } } };
        Assert.Equal(25f, Amounts(e, CreatureRank.Boss, 5000)[Poison], 3);
        Assert.Equal(80f, Amounts(e, CreatureRank.Boss, 100_000)[Poison], 3);
        Assert.False(Spec(Gas).ByRank);   // no elite or boss values: the native never reads the target's rank
        Assert.True(Spec(e).ByRank);
    }

    [Fact]
    public void A_target_whose_rank_cannot_be_told_takes_the_smallest_part()
    {
        var d = Gas with { MaxHealthCap = null, Boss = new MaxHealthPart { MaxHealthCap = 40 } };
        Assert.Equal(40f, Amounts(d, null, 100_000)[Poison], 3);
        Assert.Equal(20f, Amounts(d, null, 1000)[Poison], 3);
    }

    [Fact]
    public void No_maximum_no_share_and_missing_values_add_nothing()
    {
        Assert.All(Amounts(Gas, CreatureRank.Ordinary, 0), x => Assert.Equal(0f, x));
        Assert.All(Amounts(Gas, CreatureRank.Ordinary, -5), x => Assert.Equal(0f, x));
        // a share of 0 in a kind: nothing of it
        var zero = new DamageBlock { MaxHealthShare = new DamageShares { Poison = 0, Fire = 0.01f } };
        var a = Amounts(zero, CreatureRank.Ordinary, 1000);
        Assert.Equal(0f, a[Poison]);
        Assert.Equal(10f, a[Fire], 3);
        // no share at all: the damage has none and compiles as before
        Assert.Null(MaxHealthShares.SpecOf(Ctx(), new DamageBlock { Poison = 6 }, "damage"));
        Assert.Null(MaxHealthShares.SpecOf(Ctx(), null, "damage"));
    }

    [Fact]
    public void A_mod_reads_what_the_share_adds_to_a_hit_on_a_target()
    {
        // MaxHealthShareFor (since 0.2.0-dev.33.23): the same numbers the native adds, as a DamageBlock of the kinds
        var gas = Gas with { Boss = new MaxHealthPart { MaxHealthCap = 40 }, Elite = new MaxHealthPart { MaxHealthShare = new DamageShares { Poison = 0.01f } } };
        Assert.Equal(20f, gas.MaxHealthShareFor(1000, CreatureRank.Ordinary).Poison, 3);
        Assert.Equal(80f, gas.MaxHealthShareFor(9000, CreatureRank.Ordinary).Poison, 3);   // the cap
        Assert.Equal(40f, gas.MaxHealthShareFor(9000, CreatureRank.Boss).Poison, 3);       // the boss cap
        Assert.Equal(10f, gas.MaxHealthShareFor(1000, CreatureRank.Elite).Poison, 3);      // the elite share
        Assert.Equal(10f, gas.MaxHealthShareFor(1000, null).Poison, 3);                    // not known: the smallest
        var two = new DamageBlock { MaxHealthShare = new DamageShares { Fire = 0.03f, Poison = 0.01f }, MaxHealthCap = 20 };
        var r = two.MaxHealthShareFor(1000, CreatureRank.Ordinary);
        Assert.Equal(15f, r.Fire, 3);
        Assert.Equal(5f, r.Poison, 3);
        // only the kinds' numbers: the share's own fields stay out, as does everything else
        Assert.Null(r.MaxHealthShare);
        Assert.Null(r.MaxHealthCap);
        Assert.Equal(0f, r.Cut + r.Pierce + r.Blunt + r.Ice + r.Shroud + r.Lightning);
        // nothing without a share or a maximum
        Assert.Equal(0f, new DamageBlock { Poison = 6 }.MaxHealthShareFor(1000, CreatureRank.Ordinary).Total);
        Assert.Equal(0f, gas.MaxHealthShareFor(0, CreatureRank.Ordinary).Total);
        Assert.Equal(0f, new DamageBlock { MaxHealthCap = 5 }.MaxHealthShareFor(1000, CreatureRank.Ordinary).Total);
        // a share the block would refuse is refused here too, naming its field
        var e = Assert.Throws<ArgumentException>(() => new DamageBlock { MaxHealthShare = new DamageShares { Poison = -1 } }.MaxHealthShareFor(1000, CreatureRank.Ordinary));
        Assert.Contains("maxHealthShare.poison", e.Message);
    }

    [Fact]
    public void A_wrong_share_or_cap_is_a_block_error_naming_its_field()
    {
        string Field(DamageBlock d) => Assert.Throws<BlockError>(() => MaxHealthShares.SpecOf(Ctx(), d, "onTick[0].damage")).Field;
        Assert.Equal("onTick[0].damage.maxHealthShare.poison", Field(new DamageBlock { MaxHealthShare = new DamageShares { Poison = -0.1f } }));
        Assert.Equal("onTick[0].damage.maxHealthShare.fire", Field(new DamageBlock { MaxHealthShare = new DamageShares { Fire = float.NaN } }));
        Assert.Equal("onTick[0].damage.maxHealthCap", Field(Gas with { MaxHealthCap = -1 }));
        Assert.Equal("onTick[0].damage.boss.maxHealthCap", Field(Gas with { Boss = new MaxHealthPart { MaxHealthCap = float.PositiveInfinity } }));
        Assert.Equal("onTick[0].damage.elite.maxHealthShare.poison", Field(Gas with { Elite = new MaxHealthPart { MaxHealthShare = new DamageShares { Poison = -1 } } }));
        // a cap with no share anywhere bounds nothing
        Assert.Equal("onTick[0].damage.maxHealthShare", Field(new DamageBlock { Poison = 6, MaxHealthCap = 80 }));
        Assert.Equal("onTick[0].damage.maxHealthShare", Field(new DamageBlock { Poison = 6, Boss = new MaxHealthPart { MaxHealthCap = 80 } }));
        // only a boss's share is fine: ordinary targets and elites take none
        var bossOnly = new DamageBlock { Boss = new MaxHealthPart { MaxHealthShare = new DamageShares { Poison = 0.01f } } };
        Assert.Equal(0f, Amounts(bossOnly, CreatureRank.Ordinary, 1000)[Poison]);
        Assert.Equal(10f, Amounts(bossOnly, CreatureRank.Boss, 1000)[Poison], 3);
    }

    // ---- the native's work on the hit's damage setup --------------------------------------------------------------------

    private static byte[] Setup(float poison = 0, float fire = 0, int wood = 0)
    {
        var b = new byte[MaxHealthShares.SetupBytes];
        BinaryPrimitives.WriteSingleLittleEndian(b.AsSpan(8 * 4), poison);   // the game's 9th float is poison (8th healing)
        BinaryPrimitives.WriteSingleLittleEndian(b.AsSpan(3 * 4), fire);
        BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(9 * 4), wood);
        return b;
    }

    private static float At(byte[] setup, int floatIndex) => BinaryPrimitives.ReadSingleLittleEndian(setup.AsSpan(floatIndex * 4));

    [Fact]
    public void The_native_adds_the_share_to_a_copy_of_the_effects_damage()
    {
        var id = MaxHealthShares.Add(Spec(Gas));
        var damage = Setup(poison: 6, fire: 2, wood: 3);
        var hit = new byte[MaxHealthShares.SetupBytes];
        MaxHealthShares.RankOf = _ => throw new InvalidOperationException("no elite or boss values: the rank is not read");
        Assert.Equal(1, MaxHealthShares.Fill(hit, damage, 5000, 1000, id));
        Assert.Equal(26f, At(hit, 8), 3);        // 6 + 2% of 1000
        Assert.Equal(2f, At(hit, 3), 3);         // the other kinds as written
        Assert.Equal(3, BinaryPrimitives.ReadInt32LittleEndian(hit.AsSpan(9 * 4)));
        Assert.Equal(6f, At(damage, 8));         // the effect's own setup unchanged: an area's next target starts from it again
        // the next tick: the maximum it has then (it grew), the cap
        MaxHealthShares.Fill(hit, damage, 5000, 9000, id);
        Assert.Equal(86f, At(hit, 8), 3);
        // a target with no maximum, an unknown spec: the effect's damage only
        MaxHealthShares.Fill(hit, damage, 5000, 0, id);
        Assert.Equal(6f, At(hit, 8));
        MaxHealthShares.Fill(hit, damage, 5000, 1000, id ^ 0x5a5a5a5a);
        Assert.Equal(6f, At(hit, 8));
        // variables that are no damage setups: nothing written past them
        Assert.Equal(1, MaxHealthShares.Fill(new byte[8], damage, 5000, 1000, id));
    }

    [Fact]
    public void The_native_reads_the_rank_only_for_elite_or_boss_values()
    {
        var id = MaxHealthShares.Add(Spec(Gas with { MaxHealthCap = null, Boss = new MaxHealthPart { MaxHealthCap = 40 } }));
        var damage = Setup(poison: 6);
        var hit = new byte[MaxHealthShares.SetupBytes];
        var asked = new List<uint>();
        MaxHealthShares.RankOf = e => { asked.Add(e.Value); return e.Value == 9000 ? CreatureRank.Boss : CreatureRank.Ordinary; };
        MaxHealthShares.Fill(hit, damage, 9000, 100_000, id);
        Assert.Equal(46f, At(hit, 8), 3);        // 6 + the boss's cap
        MaxHealthShares.Fill(hit, damage, 5000, 100_000, id);
        Assert.Equal(2006f, At(hit, 8), 2);      // 6 + 2%
        Assert.Equal([9000u, 5000u], asked);
        // the magnitude: the game deals |setup| of a kind, the share adds to it
        MaxHealthShares.Fill(hit, Setup(poison: -6), 5000, 1000, id);
        Assert.Equal(26f, At(hit, 8), 3);
    }

    [Fact]
    public void The_same_share_gets_the_same_id()
    {
        var a = MaxHealthShares.Add(Spec(Gas));
        Assert.Equal(a, MaxHealthShares.Add(Spec(Gas with { Poison = 99 })));   // the fixed number is no part of the share
        Assert.NotEqual(a, MaxHealthShares.Add(Spec(Gas with { MaxHealthCap = 81 })));
        Assert.Equal(Spec(Gas).Key, MaxHealthShares.Get(a)!.Key);
        Assert.Equal("2% poison (at most 80) of maximum health", MaxHealthShares.Describe(Spec(Gas)));
        Assert.Equal("2% poison of maximum health; bosses 2% poison (at most 40)",
            MaxHealthShares.Describe(Spec(Gas with { MaxHealthCap = null, Boss = new MaxHealthPart { MaxHealthCap = 40 } })));
    }

    [Fact]
    public void The_native_is_kilns_own_with_its_typed_arguments()
    {
        Assert.Equal("kiln.MaxHealthShare", MaxHealthShares.NativeName);
        Assert.Equal(0x5abbb6ecu, MaxHealthShares.NativeHash);
        Assert.Contains("kiln.MaxHealthShare", Abilities.Natives.KilnOwned);
        Assert.Equal(["impact.DamageSetup", "impact.DamageSetup", "ecs.EntityId", "sint32", "uint32"], MaxHealthShares.NativeArgs.Select(a => a.Type));
        Assert.Equal(NativeArgDirection.Out, MaxHealthShares.NativeArgs[0].Direction);
    }

    // ---- JSON -----------------------------------------------------------------------------------------------------------

    [Fact]
    public void The_json_reads_and_writes_the_share_the_cap_and_the_elite_and_boss_values()
    {
        var d = JsonSerializer.Deserialize<DamageBlock>("""
            { "poison": 6, "maxHealthShare": { "poison": 0.02 }, "maxHealthCap": 80,
              "elite": { "maxHealthCap": 120 }, "boss": { "maxHealthShare": { "poison": 0.01 }, "maxHealthCap": 150 } }
            """, BlockJson.SharedOptions)!;
        Assert.Equal(6, d.Poison);
        Assert.Equal(0.02f, d.MaxHealthShare!.Poison);
        Assert.Equal(80f, d.MaxHealthCap);
        Assert.Equal(120f, d.Elite!.MaxHealthCap);
        Assert.Null(d.Elite.MaxHealthShare);
        Assert.Equal(0.01f, d.Boss!.MaxHealthShare!.Poison);
        Assert.Equal(150f, d.Boss.MaxHealthCap);
        // a damage without them writes as before
        var plain = JsonSerializer.Serialize(new DamageBlock { Poison = 6 }, BlockJson.SharedOptions);
        Assert.DoesNotContain("maxHealth", plain);
        Assert.DoesNotContain("boss", plain);
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<DamageBlock>("""{ "maxHealthShare": { "wood": 0.1 } }""", BlockJson.SharedOptions));
    }

    [Fact]
    public void Two_damages_add_their_shares_and_caps()
    {
        var a = new DamageBlock { MaxHealthShare = new DamageShares { Poison = 0.02f }, MaxHealthCap = 80 };
        var b = new DamageBlock { MaxHealthShare = new DamageShares { Fire = 0.01f }, MaxHealthCap = 20, Boss = new MaxHealthPart { MaxHealthCap = 5 } };
        var s = a + b;
        Assert.Equal(0.02f, s.MaxHealthShare!.Poison);
        Assert.Equal(0.01f, s.MaxHealthShare.Fire);
        Assert.Equal(100f, s.MaxHealthCap);
        // a boss took a's 80 and b's own 5: the sum's boss cap is both (review 33.23: it was b's 5 alone, which bounded a's share too)
        Assert.Equal(85f, s.Boss!.MaxHealthCap);
        Assert.Null((a + (b with { MaxHealthCap = null })).MaxHealthCap);        // one uncapped share: the sum has no cap
        Assert.Equal(80f, (a + new DamageBlock { Poison = 3 }).MaxHealthCap);    // a damage with no share keeps the other's cap
        Assert.Null((new DamageBlock { Poison = 1 } + new DamageBlock { Fire = 1 }).MaxHealthShare);
        Assert.Null((new DamageBlock { Poison = 1 } + new DamageBlock { Fire = 1 }).Boss);
    }

    [Fact]
    public void Two_damages_add_their_shares_rank_by_rank()
    {
        // review 33.23: an elite's or a boss's part of one damage bounds only that damage's share; the other damage's elites and bosses
        // take what it gives them (its ordinary part here). The sum's share and cap on each rank are the two's on that rank added up.
        var a = new DamageBlock { MaxHealthShare = new DamageShares { Poison = 0.1f }, MaxHealthCap = 80, Elite = new MaxHealthPart { MaxHealthCap = 20 } };
        var b = new DamageBlock { MaxHealthShare = new DamageShares { Poison = 0.05f }, MaxHealthCap = 30 };
        var s = a + b;
        foreach (var (rank, max) in new (CreatureRank, int)[] { (CreatureRank.Ordinary, 100_000), (CreatureRank.Elite, 1000), (CreatureRank.Boss, 100_000), (CreatureRank.Elite, 100) })
            Assert.Equal(a.MaxHealthShareFor(max, rank).Poison + b.MaxHealthShareFor(max, rank).Poison, s.MaxHealthShareFor(max, rank).Poison, 3);
        Assert.Equal(110f, s.MaxHealthShareFor(100_000, CreatureRank.Ordinary).Poison, 3);
        Assert.Equal(50f, s.MaxHealthShareFor(1000, CreatureRank.Elite).Poison, 3);   // 20 + 30, not a's 20 for both
        Assert.Equal(50f, s.MaxHealthShareFor(100_000, CreatureRank.Boss).Poison, 3); // a boss without values takes the elites'
        // an elite's own share on one side: the other side's elites take its ordinary share
        var c = new DamageBlock { Elite = new MaxHealthPart { MaxHealthShare = new DamageShares { Fire = 0.01f }, MaxHealthCap = 15 } };
        var t = b + c;
        Assert.Equal(45f, t.MaxHealthShareFor(100_000, CreatureRank.Elite).Total, 3);   // b's 30 and c's 15 (one cap, kinds in proportion)
        Assert.True(t.MaxHealthShareFor(100_000, CreatureRank.Elite).Fire > 0);
        Assert.Equal(30f, t.MaxHealthShareFor(100_000, CreatureRank.Ordinary).Poison, 3);
        Assert.Equal(0f, t.MaxHealthShareFor(100_000, CreatureRank.Ordinary).Fire);
    }

    [Fact]
    public void A_huge_share_never_hands_the_game_a_number_that_is_not_one()
    {
        // review 33.23: share x maximum overflowed a float (1e36 x 1000), and the cap's scaling made it NaN (inf x 0); the game's damage
        // sum then was no number. Kiln works it out in doubles, and one hit's share is at most 1e9 (MaxHealthShares.MostAdded).
        var huge = new DamageBlock { MaxHealthShare = new DamageShares { Poison = 1e36f, Fire = 1e36f }, MaxHealthCap = 50 };
        foreach (var rank in new CreatureRank?[] { CreatureRank.Ordinary, CreatureRank.Elite, CreatureRank.Boss, null })
        {
            var r = huge.MaxHealthShareFor(1000, rank);
            Assert.Equal(25f, r.Poison, 3);
            Assert.Equal(25f, r.Fire, 3);
            var open = (huge with { MaxHealthCap = null }).MaxHealthShareFor(int.MaxValue, rank);
            Assert.True(float.IsFinite(open.Poison) && float.IsFinite(open.Fire), $"{open.Poison} {open.Fire}");
            Assert.Equal(1e9f, open.Poison + open.Fire, 1e3f);
        }
        // an ordinary share is exact as before
        Assert.Equal(0.02f * 37, new DamageBlock { MaxHealthShare = new DamageShares { Poison = 0.02f } }.MaxHealthShareFor(37, CreatureRank.Ordinary).Poison, 4);
    }

    [Fact]
    public void A_share_of_0_for_every_kind_says_it_adds_nothing()
    {
        // review 33.23: the message spoke of a cap or an elite's part the block did not have
        var e = Assert.Throws<BlockError>(() => MaxHealthShares.SpecOf(Ctx(), new DamageBlock { Poison = 6, MaxHealthShare = new DamageShares { Poison = 0 } }, "onTick[0].damage"));
        Assert.Equal("onTick[0].damage.maxHealthShare", e.Field);
        Assert.Contains("adds nothing", e.Message);
        Assert.DoesNotContain("cap", e.Message);
        // a cap without a share still says the cap bounds nothing
        e = Assert.Throws<BlockError>(() => MaxHealthShares.SpecOf(Ctx(), new DamageBlock { Poison = 6, MaxHealthCap = 80 }, "onTick[0].damage"));
        Assert.Contains("cap", e.Message);
    }

    [Fact]
    public void A_mod_reads_what_the_share_adds_to_the_next_hit_on_a_target_it_has()
    {
        // review 33.23 (every do gets a get): the read by the target itself, its maximum and rank as a hit takes them now
        var gas = Gas with { Boss = new MaxHealthPart { MaxHealthCap = 40 } };
        var wasMax = MaxHealthShares.MaxHealthOf;
        try
        {
            MaxHealthShares.MaxHealthOf = e => e.Value switch { 9000 => 100_000, 5000 => 1000, _ => 0 };
            MaxHealthShares.RankOf = e => e.Value == 9000 ? CreatureRank.Boss : e.Value == 5000 ? CreatureRank.Ordinary : null;
            Assert.Equal(40f, gas.MaxHealthShareFor(new EntityId(9000)).Poison, 3);   // the boss cap
            Assert.Equal(20f, gas.MaxHealthShareFor(new EntityId(5000)).Poison, 3);   // 2% of 1000
            Assert.Equal(0f, gas.MaxHealthShareFor(new EntityId(77)).Total);          // no health: nothing
            Assert.Equal(gas.MaxHealthShareFor(100_000, CreatureRank.Boss), gas.MaxHealthShareFor(new EntityId(9000)));
            // a damage without a share reads nothing of the target
            MaxHealthShares.MaxHealthOf = _ => throw new InvalidOperationException("no share: the target is not read");
            Assert.Equal(0f, new DamageBlock { Poison = 6 }.MaxHealthShareFor(new EntityId(9000)).Total);
        }
        finally
        {
            MaxHealthShares.MaxHealthOf = wasMax;
        }
    }

    [Fact]
    public void The_creature_catalog_is_read_on_the_tick_not_in_a_hit()
    {
        // review 33.23 (lab 1's kiln.log: "kiln.MaxHealthShare took 15.064 ms (budget 0.2 ms): impact_simulation waits for it"): the first
        // hit that read a rank loaded the creature catalog inside the world's impact step. The share's service tick reads it first, before
        // the native registers, and again every CatalogEvery steps (a template a mod makes later gets its rank).
        var was = MaxHealthShares.ReadCatalog;
        var reads = 0;
        try
        {
            MaxHealthShares.ReadCatalog = () => reads++;
            MaxHealthShares.ResetTickForTest();
            MaxHealthShares.Tick(1000);
            Assert.Equal(1, reads);
            for (ulong s = 1001; s < 1000 + MaxHealthShares.CatalogEvery; s++) MaxHealthShares.Tick(s);
            Assert.Equal(1, reads);
            MaxHealthShares.Tick(1000 + MaxHealthShares.CatalogEvery);
            Assert.Equal(2, reads);
        }
        finally
        {
            MaxHealthShares.ReadCatalog = was;
            MaxHealthShares.ResetTickForTest();
        }
    }

    [Fact]
    public unsafe void The_first_hit_compiles_nothing_the_tick_ran_its_code_before_the_native_registered()
    {
        // 33.24 (labs-3323-end card A, the 33.23 lab: "kiln.MaxHealthShare took 7.594 ms (budget 0.2 ms)", the other run 13.255 ms, at
        // the first hit only, after the catalog was read on the tick): Kiln's assemblies are JIT-compiled, so the first hit compiled the
        // native's dispatch, its handler and the share's arithmetic inside the world's impact step, which waits for it. The share's
        // service tick runs that code once before the native registers.
        var was = MaxHealthShares.ReadCatalog;
        try
        {
            MaxHealthShares.ReadCatalog = static () => { };
            // this test's own rank read: no other test has compiled it (the warm-up does; its answer is BossRank)
            MaxHealthShares.RankOf = static e => e.Value == 9000 ? BossRank : null;
            var id = MaxHealthShares.Add(Spec(Gas with { Boss = new MaxHealthPart { MaxHealthCap = 40 } }));
            MaxHealthShares.ResetTickForTest();
            MaxHealthShares.Tick(1);
            var damage = Setup(poison: 6);
            var hit = new byte[MaxHealthShares.SetupBytes];
            var args = stackalloc uint[MaxHealthShares.NativeArgs.Length];
            new Span<uint>(args, MaxHealthShares.NativeArgs.Length).Clear();   // no variables connected: the handler reads nothing
            var c = new AbilitiesNative.NativeCall
            {
                Size = (uint)sizeof(AbilitiesNative.NativeCall), Argc = (uint)MaxHealthShares.NativeArgs.Length, Args = args, OutError = 0xFF,
            };
            // the call as the dispatcher hands it to the handler, built before the count (mhs-order-3324): in the game SyncDispatch
            // builds it, and the warm-up compiled SyncDispatch whole (a Release build inlines this constructor there, so no hit
            // compiles it). Inside the count, the constructor compiled here in every test order where no earlier test had built a
            // NativeCall: the 33.24 check's "1 method(s)". The dispatcher half: The_warm_up_runs_the_handler_through_the_dispatcher.
            var call = new NativeCall(&c, null, sync: true);
            // the hit as the game makes it (in this method: a helper would be compiled in it): the handler on the program's call,
            // then the share's work on the hit's setup, a boss's
            var before = System.Runtime.JitInfo.GetCompiledMethodCount(currentThread: true);
            MaxHealthShares.Call(ref call);
            MaxHealthShares.Fill(hit, damage, 9000, 100_000, id);
            var compiled = System.Runtime.JitInfo.GetCompiledMethodCount(currentThread: true) - before;
            Assert.Equal(46f, At(hit, 8), 3);   // 6 + the boss's cap
            Assert.True(compiled == 0, $"the first hit compiled {compiled} method(s) inside the impact step");
        }
        finally
        {
            MaxHealthShares.ReadCatalog = was;
            MaxHealthShares.ResetTickForTest();
        }
    }

    [Fact]
    public void The_warm_up_runs_the_handler_through_the_dispatcher()
    {
        // mhs-order-3324: the first-hit test counts from the handler on. Before it, the warm-up goes through SyncDispatch, the
        // dispatcher the core calls, to the handler, once, on a call of the native's arguments with none connected.
        var calls = 0;
        int argc = -1, connected = 0;
        AbilitiesDispatch.Warm((ref NativeCall call) =>
        {
            calls++;
            argc = call.ArgCount;
            for (var i = 0; i < call.ArgCount; i++)
                if (call.IsConnected(i)) connected++;
            return 1;
        }, MaxHealthShares.NativeArgs.Length);
        Assert.Equal(1, calls);
        Assert.Equal(MaxHealthShares.NativeArgs.Length, argc);
        Assert.Equal(0, connected);
    }

    [Fact]
    public void A_hit_with_elite_or_boss_values_allocates_nothing()
    {
        // 33.24 (card A's steady state, 0.2 ms a hit in the lab): a hit told whether elites or bosses take something else by building
        // the three parts' text (four strings of eight round-trip floats each) at every call. It is worked out once, with the share.
        var id = MaxHealthShares.Add(Spec(Gas with { Elite = new MaxHealthPart { MaxHealthCap = 60 }, Boss = new MaxHealthPart { MaxHealthCap = 40 } }));
        MaxHealthShares.RankOf = static e => e.Value == 9000 ? CreatureRank.Boss : CreatureRank.Elite;
        var damage = Setup(poison: 6);
        var hit = new byte[MaxHealthShares.SetupBytes];
        MaxHealthShares.Fill(hit, damage, 9000, 100_000, id);   // compiled
        var before = GC.GetAllocatedBytesForCurrentThread();
        MaxHealthShares.Fill(hit, damage, 9000, 100_000, id);
        MaxHealthShares.Fill(hit, damage, 5000, 100_000, id);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(66f, At(hit, 8), 3);   // 6 + the elite's cap
        Assert.Equal(0, allocated);
    }

    // ---- the program ----------------------------------------------------------------------------------------------------

    private static string[] Lines(string listing) => listing.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    [Fact]
    public void A_statuss_tick_reads_the_maximum_and_deals_the_share_in_its_own_hit()
    {
        var sickened = new StatusBlock { Name = "Sickened", Seconds = 6, TickEvery = 1, OnTick = [new EffectBlock { Damage = Gas with { Flat = true } }] };
        var (_, _, e, listing) = EffectEmitter.StatusProgram(Ctx(), "sickened", sickened);
        var lines = Lines(listing);
        var fetch = Array.FindIndex(lines, l => l.StartsWith("fetchOptionalAttribute(", StringComparison.Ordinal) && l.Contains("maxHealth1"));
        var share = Array.FindIndex(lines, l => l.StartsWith("kiln.MaxHealthShare(", StringComparison.Ordinal));
        var hit = Array.FindIndex(lines, l => l.StartsWith("applyDamage(", StringComparison.Ordinal));
        Assert.True(fetch >= 0 && share > fetch && hit > share, string.Join("\n", lines));
        Assert.Contains("attrHealthMax", lines[fetch]);
        Assert.Matches(@"^kiln\.MaxHealthShare\(hitDamage1, \w+, target, maxHealth1, shareSpec1\)$", lines[share]);
        Assert.Contains("hitDamage1", lines[hit]);       // the hit deals the setup with the share in it
        Assert.Single(lines, l => l.StartsWith("applyDamage(", StringComparison.Ordinal));   // one hit, not a second one the game would drop
        Assert.Equal([Spec(Gas).Key], e.Shares.Select(x => x.Key));
    }

    [Fact]
    public void An_effect_without_a_share_compiles_as_before()
    {
        var (_, _, e, listing) = EffectEmitter.StatusProgram(Ctx(), "plain", new StatusBlock { Name = "Plain", Seconds = 6, TickEvery = 1, OnTick = [new EffectBlock { Damage = new DamageBlock { Poison = 6 } }] });
        Assert.DoesNotContain("kiln.MaxHealthShare", listing);
        Assert.DoesNotContain("Health_Max", listing);
        Assert.DoesNotContain("attrHealthMax", listing);
        Assert.Empty(e.Shares);
    }

    [Fact]
    public void Where_kilns_synchronous_natives_are_off_the_hit_compiles_without_its_share()
    {
        // a program calling a native that never registers stops (0x1F): the whole hit would be lost, so the share goes instead
        var was = MaxHealthShares.NativesOff;
        MaxHealthShares.NativesOff = static () => true;
        try
        {
            var sickened = new StatusBlock { Name = "Sickened", Seconds = 6, TickEvery = 1, OnTick = [new EffectBlock { Damage = Gas with { Flat = true } }] };
            var (_, _, e, listing) = EffectEmitter.StatusProgram(Ctx(), "sickened", sickened);
            Assert.DoesNotContain("kiln.MaxHealthShare", listing);
            Assert.DoesNotContain("attrHealthMax", listing);
            Assert.DoesNotContain("hitDamage", listing);
            Assert.Single(Lines(listing), l => l.StartsWith("applyDamage(", StringComparison.Ordinal));   // the effect's own numbers still hit
            Assert.Empty(e.Shares);
            // a wrong share is still the author's error there
            Assert.Throws<BlockError>(() => EffectEmitter.StatusProgram(Ctx(), "bad", sickened with
            {
                OnTick = [new EffectBlock { Damage = new DamageBlock { MaxHealthShare = new DamageShares { Poison = -1 } } }],
            }));
        }
        finally
        {
            MaxHealthShares.NativesOff = was;
        }
    }

    [Fact]
    public void An_areas_targets_each_take_their_own_maximum()
    {
        var (_, _, _, listing) = EffectEmitter.PointProgram(Ctx(), "cloud",
            [new EffectBlock { Area = new AreaBlock { Radius = 4, Effects = [new EffectBlock { Damage = Gas }] } }], "onImpact", false);
        var lines = Lines(listing);
        // inside the loop over the targets: the maximum read, the share added and the hit dealt, for each one
        var fetch = Array.FindIndex(lines, l => l.StartsWith("fetchOptionalAttribute(", StringComparison.Ordinal));
        var share = Array.FindIndex(lines, l => l.StartsWith("kiln.MaxHealthShare(", StringComparison.Ordinal));
        var hit = Array.FindIndex(lines, l => l.StartsWith("applyDamage(", StringComparison.Ordinal));
        Assert.True(fetch >= 0 && share > fetch && hit > share, string.Join("\n", lines));
        Assert.Contains("hitDamage", lines[hit]);
    }

    [Fact]
    public void A_weapons_onHit_takes_a_share_but_not_its_own_damage()
    {
        var mod = new ModBlocks("share-test", 1) { ManifestClients = "mod" };
        Compiler.Lower(mod, "gasblade", new WeaponBlock { Name = "Gas Blade", Class = WeaponClass.Sword, OnHit = [new EffectBlock { Damage = Gas }] });
        Assert.Contains(mod.Programs.Values, p => p.Listing.Contains("kiln.MaxHealthShare("));
        var e = Assert.Throws<BlockError>(() => Compiler.Lower(new ModBlocks("share-test", 1) { ManifestClients = "mod" }, "gassword",
            new WeaponBlock { Name = "Gas Sword", Class = WeaponClass.Sword, Stats = new WeaponStats { Damage = Gas } }));
        Assert.Equal("stats.damage.maxHealthShare", e.Field);
    }

    [Fact]
    public void A_spells_own_item_damage_takes_no_share()
    {
        // a spell that keeps the game's delivery: its damage is the item's, which the game's own hit deals
        var lance = new SpellBlock
        {
            Name = "Gas Lance", Like = "Ammo_T5_Spell_Fog_Beam_Channel_lvl30", Cast = new CastBlock { ManaCost = 8 }, Delivery = GameDelivery.Keep, Damage = Gas,
        };
        var e = Assert.Throws<BlockError>(() => Compiler.Lower(ItemCompileGoldenTests.NewMod(), "lance", lance));
        Assert.Equal("damage.maxHealthShare", e.Field);
        // a delivery's effects may
        var cloud = new SpellBlock
        {
            Name = "Stinking Cloud", Cast = new CastBlock { ManaCost = 5 },
            Delivery = new ProjectileBlock { OnImpact = [new EffectBlock { Area = new AreaBlock { Radius = 3, Effects = [new EffectBlock { Damage = Gas }] } }] },
        };
        var mod = ItemCompileGoldenTests.NewMod();
        Compiler.Lower(mod, "cloud", cloud);
        Assert.Contains(mod.Programs.Values, p => p.Listing.Contains("kiln.MaxHealthShare("));
    }
}
