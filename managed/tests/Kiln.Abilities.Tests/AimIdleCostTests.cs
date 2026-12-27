// SPDX-License-Identifier: MIT
// Red-on-base, green-after cost checks for AimCache.Refresh (zero allocations on unchanged steps, no rays for players
// who cannot cast an aimed spell). Counts allocations and rays directly; no wall-clock limits.
using System.Numerics;
using Xunit;

namespace Kiln.AbilitiesTests;

[Collection("aim step")]
public sealed class AimIdleCostTests : IDisposable
{
    private readonly bool _auto = AimCache.AutoStart;
    private long _now = 100_000;

    public AimIdleCostTests()
    {
        AimCache.AutoStart = false;
        AimCache.Reset();
        AimCache.Clock = () => _now;
    }

    public void Dispose()
    {
        AimCache.Clock = null;
        AimCache.Reset();
        AimCache.AutoStart = _auto;
    }

    private static readonly Player[] ThreePlayers =
    [
        new() { Entity = new EntityId(1), Handle = 1, JoinedStep = 1, AccountId = 10, State = PlayerState.InGame },
        new() { Entity = new EntityId(2), Handle = 2, JoinedStep = 1, AccountId = 20, State = PlayerState.InGame },
        new() { Entity = new EntityId(3), Handle = 3, JoinedStep = 1, AccountId = 30, State = PlayerState.InGame },
    ];
    private static readonly PlayerAim Camera = new(new WorldPosition(0, 1.5, -4), Vector3.UnitZ, Quaternion.Identity, 4, 1, default);
    private static readonly VoxelRayResult Miss = new(true, null, null);
    private static readonly VoxelRayResult Floor = new(true, null, new VoxelRayHit(new WorldPosition(0, 0, 20), 1.5, 0, 0));

    [Fact]
    public void Step_that_changes_nothing_allocates_zero_bytes()
    {
        AimCache.Want(40f, ground: true);
        var rays = 0;
        var reads = new AimReads(
            static () => true,
            static () => 1,
            static () => ThreePlayers,
            static _ => null,  // no camera -> nothing can be cast, nothing changes
            static _ => new WorldPosition(0, 0, 0),
            static _ => false,
            static _ => null,
            new AimQueries(
                (_, _) => { rays++; return Miss; },
                _ => { rays++; return Miss; },
                static (_, _, _, _) => null));

        for (ulong s = 1; s <= 20; s++)
        {
            _now += 16;
            AimCache.Refresh(s, previousPreComplete: true, reads);
        }

        rays = 0;
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (ulong s = 21; s <= 220; s++)
        {
            _now += 16;
            AimCache.Refresh(s, previousPreComplete: true, reads);
        }
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(0, rays);
        Assert.Equal(0, allocated);
    }

    [Fact]
    public void Spell_scoped_demand_casts_no_rays_and_allocates_zero_bytes_when_no_player_holds_the_spell()
    {
        const uint SpellId = 0x12345678u;
        const uint OtherSpell = 0x99999999u;
        const uint StaffId = 0x55555555u;
        AimCache.WantForSpells([SpellId], [(40f, true)]);

        var rays = 0;
        var aimCalls = 0;
        var reads = new AimReads(
            static () => true,
            static () => 1,
            static () => ThreePlayers,
            _ => { aimCalls++; return Camera; },
            static _ => new WorldPosition(0, 0, 0),
            static _ => false,
            static _ => null,
            new AimQueries(
                (_, _) => { rays++; return Miss; },
                _ => { rays++; return Floor; },
                static (_, _, _, _) => null),
            static (EntityId who, out uint spell, out uint ranged, out uint held, out bool unavailable) =>
            {
                // Player 1 holds a different spell with a staff; players 2 and 3 hold no spell.
                spell = who.Value == 1 ? OtherSpell : 0u;
                ranged = who.Value == 1 ? StaffId : 0u;
                held = who.Value == 1 ? StaffId : 0u;
                unavailable = false;
                return true;
            });

        for (ulong s = 1; s <= 20; s++)
        {
            _now += 16;
            AimCache.Refresh(s, previousPreComplete: true, reads);
        }

        rays = 0;
        aimCalls = 0;
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (ulong s = 21; s <= 220; s++)
        {
            _now += 16;
            AimCache.Refresh(s, previousPreComplete: true, reads);
        }
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(0, rays);
        Assert.Equal(0, aimCalls);
        Assert.Equal(0, allocated);
        Assert.Null(AimCache.EntryOf(1));
        Assert.Null(AimCache.EntryOf(2));
        Assert.Null(AimCache.EntryOf(3));
    }

    [Fact]
    public void Spell_scoped_demand_casts_only_for_holder_keeps_hot_after_swap_then_drops_to_zero()
    {
        const uint SpellId = 0x22223333u;
        const uint StaffId = 0x55555555u;
        const uint SwordId = 0x77777777u;
        AimCache.WantForSpells([SpellId], [(40f, true)]);

        var p1Spell = SpellId;
        var p1Held = StaffId;
        var p2Held = 0u;
        var rays = 0;
        var reads = new AimReads(
            static () => true,
            static () => 1,
            static () => ThreePlayers,
            static _ => Camera,
            static _ => new WorldPosition(0, 0, 0),
            static _ => false,
            static _ => null,
            new AimQueries(
                (_, _) => { rays++; return Miss; },
                _ => { rays++; return Floor; },
                static (_, _, _, _) => null),
            (EntityId who, out uint spell, out uint ranged, out uint held, out bool unavailable) =>
            {
                unavailable = false;
                if (who.Value == 1) { spell = p1Spell; ranged = StaffId; held = p1Held; return true; }
                if (who.Value == 2) { spell = 0; ranged = 0; held = p2Held; return true; }
                spell = ranged = held = 0;
                return true;
            });

        // Player 1 equips the spell with staff: only player 1 gets cast; players 2 and 3 get nothing.
        _now += 16;
        AimCache.Refresh(1, previousPreComplete: true, reads);
        Assert.Equal(2, rays);  // 1 view ray + 1 downward ray for player 1 only
        Assert.NotNull(AimCache.EntryOf(1));
        Assert.Null(AimCache.EntryOf(2));
        Assert.Null(AimCache.EntryOf(3));

        // Player 1 casts (becomes hot) and immediately swaps to a sword: stays refreshed while hot.
        AimCache.Touch(1, 40f, ground: true);
        p1Spell = 0;
        p1Held = SwordId;
        rays = 0;
        _now += 16;
        AimCache.Refresh(2, previousPreComplete: true, reads);
        Assert.Equal(2, rays);
        Assert.NotNull(AimCache.EntryOf(1));

        // Player 2 holds the spell directly in hand: player 2 is cast too.
        p2Held = SpellId;
        rays = 0;
        _now += 16;
        AimCache.Refresh(3, previousPreComplete: true, reads);
        Assert.Equal(4, rays);
        Assert.NotNull(AimCache.EntryOf(2));

        // Both players swap away and cool past HotMs + MaxAgeMs -> entries expire and steady state is 0 rays / 0 bytes.
        p2Held = 0;
        _now += AimCache.HotMs + AimCache.MaxAgeMs + 100;
        AimCache.Refresh(4, previousPreComplete: true, reads);
        Assert.Null(AimCache.EntryOf(1));
        Assert.Null(AimCache.EntryOf(2));

        // Advance past 10*HotMs so Hot cleanup finishes, then verify zero rays and zero bytes.
        _now += 10 * AimCache.HotMs;
        AimCache.Refresh(5, previousPreComplete: true, reads);
        rays = 0;
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (ulong s = 6; s <= 105; s++)
        {
            _now += 16;
            AimCache.Refresh(s, previousPreComplete: true, reads);
        }
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(0, rays);
        Assert.Equal(0, allocated);
    }

    [Fact]
    public void Spell_scoped_demand_falls_back_when_equipment_reads_are_unavailable()
    {
        AimCache.WantForSpells([0x44445555u], [(40f, true)]);
        var rays = 0;
        var reads = new AimReads(
            static () => true,
            static () => 1,
            static () => ThreePlayers,
            static _ => Camera,
            static _ => new WorldPosition(0, 0, 0),
            static _ => false,
            static _ => null,
            new AimQueries(
                (_, _) => { rays++; return Miss; },
                _ => { rays++; return Floor; },
                static (_, _, _, _) => null),
            static (EntityId _, out uint spell, out uint ranged, out uint held, out bool unavailable) =>
            {
                spell = ranged = held = 0;
                unavailable = true;
                return false;
            });

        _now += 16;
        AimCache.Refresh(1, previousPreComplete: true, reads);
        Assert.True(rays > 0);
        Assert.NotNull(AimCache.EntryOf(1));
    }

    private static AimReads WithSpell(uint equipped, uint inHand) => AimStepWorld.Reads with
    {
        Players = static () => ThreePlayers,
        Queries = new AimQueries(static (_, _) => Miss,
            static origin => new(true, null, new VoxelRayHit(origin with { Y = 0 }, origin.Y, 0, 0)),
            static (_, _, _, _) => null),
        SpellEquipment = (EntityId who, out uint spell, out uint ranged, out uint held, out bool unavailable) =>
        {
            spell = who.Value == 1 ? equipped : 0;
            ranged = 44;
            held = who.Value == 1 ? inHand : 0;
            unavailable = false;
            return true;
        },
    };

    [Fact]
    public void A_new_session_never_inherits_an_aim_when_the_slot_is_reused()
    {
        AimCache.WantForSpells([77], [(20f, true)]);
        AimCache.Refresh(1, true, WithSpell(77, 44) with { Session = static () => 1 });
        var old = AimCache.EntryOf(1);
        Assert.NotNull(old);
        AimCache.Refresh(2, true, WithSpell(0, 0) with { Session = static () => 2 });
        Assert.Null(AimCache.EntryOf(1));
        Assert.Null(AimCache.ZoneOf(new EntityId(1)));
        Assert.NotNull(old.Zone);
    }

    [Fact]
    public void A_replacement_in_the_same_world_or_an_empty_roster_ends_both_answers()
    {
        AimCache.WantForSpells([77], [(20f, true)]);
        var reads = WithSpell(77, 44);
        AimCache.Refresh(1, true, reads);
        var old = AimCache.EntryOf(1);
        Assert.NotNull(old);
        AimCache.Refresh(2, true, WithSpell(0, 0) with { Players = static () => [ThreePlayers[0] with { JoinedStep = 2 }] });
        Assert.Null(AimCache.EntryOf(1));
        Assert.Null(AimCache.ZoneOf(new EntityId(1)));
        Assert.NotNull(old.Zone);
        AimCache.Refresh(3, true, reads);
        Assert.NotNull(AimCache.ZoneOf(new EntityId(1)));
        AimCache.Refresh(4, true, reads with { Players = static () => [] });
        Assert.Null(AimCache.EntryOf(1));
        Assert.Null(AimCache.ZoneOf(new EntityId(1)));
    }

    [Fact]
    public void Repeated_job_calls_to_an_unchanged_range_do_not_allocate_or_change_order()
    {
        for (var i = 1; i <= 7; ++i) AimCache.Touch(1, i);
        for (var i = 0; i < 30; ++i) AimCache.Touch(1, 7);
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 100; ++i) AimCache.Touch(1, 7);
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
        Assert.Equal([2f, 3f, 4f, 5f, 6f, 7f], AimCache.RangesFor(1));
    }

    [Fact]
    public void Direct_aim_calls_still_warm_the_next_player_and_keep_the_caller_ready_after_cooling()
    {
        var reads = WithSpell(0, 0);
        Assert.Equal(0, AimCache.Fill(1, 20, new byte[56], []));
        AimCache.Refresh(1, true, reads);
        Assert.NotNull(AimCache.EntryOf(2));
        _now += AimCache.HotMs + AimCache.MaxAgeMs + 1;
        for (ulong i = 2; i <= 5; ++i) AimCache.Refresh(i, true, reads);
        Assert.Equal(1, AimCache.Fill(1, 20, new byte[56], []));
    }

    [Fact]
    public void Late_spell_is_ready_while_the_ranged_weapon_is_being_drawn()
    {
        AimCache.WantForSpells([77], [(10f, true)]);
        var reads = WithSpell(88, 22);  // sword, staff in ranged slot
        AimCache.Refresh(1, true, reads);
        Assert.Null(AimCache.EntryOf(1));
        AimCache.WantForSpells([88], [(20.125f, true)]);
        AimCache.Refresh(2, true, reads);
        var pre = AimCache.ZoneOf(new EntityId(1));
        Assert.NotNull(pre?.Zone);
        Assert.True(pre.Zone.Floors.ContainsKey(20.125f));
        Assert.False(pre.Zone.Floors.ContainsKey(10f));
        Assert.Null(AimCache.EntryOf(2));
        AimCache.Refresh(3, true, WithSpell(88, 44));
        var drawn = AimCache.ZoneOf(new EntityId(1));
        Assert.NotSame(pre, drawn);
        Assert.Equal(2ul, pre.Step);
        Assert.Equal(1, ZoneGround.Fill(drawn, new EntityId(1), drawn!.Zone!.Session, 20.125f, _now,
            new byte[56], new byte[12]));
    }

    [Fact]
    public void Other_spells_cannot_evict_the_equipped_spells_exact_floor()
    {
        AimCache.WantForSpells([77], [(20.125f, true)]);
        for (uint i = 1; i <= AimCache.MaxRanges; i++)
        {
            ++_now;
            AimCache.WantForSpells([100 + i], [(40f + i, true)]);
        }
        AimCache.Refresh(1, true, WithSpell(77, 44));
        Assert.True(AimCache.ZoneOf(new EntityId(1))?.Zone?.Floors.ContainsKey(20.125f));
    }

    [Fact]
    public void A_reloaded_spell_and_a_second_item_in_hand_get_first_cast_floors_after_six_other_calls()
    {
        for (var i = 1; i <= 7; ++i)
        {
            AimCache.Touch(1, i, ground: true);
            AimCache.WantForSpells([77], [(i, true)]);
        }
        AimCache.WantForSpells([77], [(20.125f, true)]);
        AimCache.WantForSpells([88], [(30.25f, true)]);
        AimCache.Refresh(1, true, WithSpell(77, 88));
        var floor = AimCache.ZoneOf(new EntityId(1))!.Zone!.Floors;
        Assert.True(floor.ContainsKey(20.125f));
        Assert.True(floor.ContainsKey(30.25f));
        Assert.Equal(AimCache.MaxPlayerRanges, floor.Count);
    }

    [Fact]
    public void A_cast_uses_the_same_equipment_snapshot_for_eligibility_and_the_ring()
    {
        AimCache.WantForSpells([77], [(25f, true)]);
        var ring = new WorldPosition(1, 0, 15);
        int checkedSlots = 0, rings = 0;
        var reads = WithSpell(77, 44) with
        {
            ShowsGroundSpell = (spell, ranged, held) =>
            {
                ++checkedSlots;
                return spell == 77 && ranged == held;
            },
            HoldsGroundSpell = static _ => throw new InvalidOperationException("second equipment read"),
            Ring = _ => { ++rings; return ring; },
        };
        AimCache.Refresh(1, true, reads);
        Assert.Equal((1, 1), (checkedSlots, rings));
        Assert.Equal(ring, AimCache.EntryOf(1)!.Ring);
        AimCache.Refresh(2, true, reads with { SpellEquipment = WithSpell(77, 12).SpellEquipment });
        Assert.Equal((2, 1), (checkedSlots, rings));
        Assert.Null(AimCache.EntryOf(1)!.Ring);
    }

    [Fact]
    public void Spell_registrations_preserve_the_exact_floor_of_a_global_ability()
    {
        AimCache.Want(27.125f, ground: true);
        for (uint i = 1; i <= AimCache.MaxRanges; ++i)
            AimCache.WantForSpells([100 + i], [(40f + i, true)]);
        AimCache.Refresh(1, true, WithSpell(0, 0));
        Assert.True(AimCache.ZoneOf(new EntityId(1))?.Zone?.Floors.ContainsKey(27.125f));
    }

    [Fact]
    public void A_late_equip_and_draw_get_a_spare_cold_turn_in_a_full_roster()
    {
        var roster = Enumerable.Range(1, 16).Select(i => ThreePlayers[0] with
        {
            Entity = new EntityId((uint)i), Handle = (uint)i,
        }).ToArray();
        AimCache.WantForSpells([77], [(18.25f, true)]);
        uint lastSpell = 0, lastHand = 22;
        var reads = WithSpell(0, 0) with
        {
            Players = () => roster,
            SpellEquipment = (EntityId player, out uint spell, out uint ranged, out uint held, out bool unavailable) =>
            {
                spell = player.Value == 16 ? lastSpell : 77;
                ranged = 44;
                held = player.Value == 16 ? lastHand : ranged;
                unavailable = false;
                return true;
            },
            ShowsGroundSpell = static (spell, ranged, held) => held == ranged,
        };
        for (ulong i = 1; i <= 8; ++i) AimCache.Refresh(i, true, reads);
        for (uint i = 1; i <= 15; ++i) Assert.NotNull(AimCache.EntryOf(i));
        Assert.Null(AimCache.EntryOf(16));
        AimCache.WantForSpells([88], [(24.125f, true)]);
        lastSpell = 88;
        AimCache.Refresh(9, true, reads);
        Assert.True(AimCache.ZoneOf(new EntityId(16))?.Zone?.Floors.ContainsKey(24.125f));
        lastHand = 44;
        AimCache.Refresh(10, true, reads);
        Assert.True(AimCache.EntryOf(16)!.GroundSpell);
        // Always make progress on the ordinary rotation, even with someone continually drawing and stowing.
        for (ulong i = 11; i <= 26; i++)
        {
            lastHand = lastHand == 22 ? 44u : 22u;
            AimCache.Refresh(i, true, reads);
        }
        for (uint i = 1; i <= 16; ++i) Assert.True(AimCache.EntryOf(i)!.Step >= 11);
    }

    [Fact]
    public void A_late_unload_cannot_clear_the_next_load_of_the_same_spell()
    {
        var old = new object();
        var next = new object();
        const uint spell = 0x12987654;
        AimCache.WantForSpells([spell], [(20f, true)], old);
        AimCache.FollowRing(spell, old);
        AimCache.WantForSpells([spell], [(40f, true)], next);
        AimCache.FollowRing(spell, next);
        AimCache.ForgetSpells(old);
        Assert.True(AimCache.HasSpellDemand(spell));
        Assert.True(GroundCursor.Follows(spell));
        AimCache.ForgetSpells(next);
        Assert.False(GroundCursor.Follows(spell));
        Assert.False(AimCache.Demand);
    }

    [Fact]
    public void An_unavailable_roster_at_rehost_must_not_leave_a_previous_combat_answer()
    {
        AimCache.WantForSpells([77], [(20f, true)]);
        var reads = WithSpell(77, 44);
        AimCache.Refresh(1, true, reads with { Session = static () => 1 });
        Assert.NotNull(AimCache.EntryOf(1));
        AimCache.Refresh(2, true, reads with
        {
            Session = static () => 2, Available = static () => false,
            Players = static () => throw new InvalidOperationException("roster unavailable"),
        });
        Assert.Equal(0, AimCache.Fill(1, 20f, new byte[56], []));
        Assert.Null(AimCache.ZoneOf(new EntityId(1)));
    }
}
