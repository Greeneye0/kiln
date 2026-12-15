// SPDX-License-Identifier: MIT
// SpellEvents (0.2.0-dev.32.37) on fake native tables: the start and ready records a handler reads and what its decisions write
// back (cancel, abort, the charge and fire times), a staff without a spell, the handlers' order and a throwing handler,
// SpawnImpact releases (cancel, count), a spell's projectile through Combat.OnRelease (after every OnRelease handler, the
// last word on the count), its direction, speed and refund, non-spell ammunition, the handle and the links going when the
// last handler leaves, impacts (cancel, Apply, a world touch) on a fake call record, no allocation per event, and the
// mirror's layout.
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Kiln;
using Xunit;

namespace Kiln.Contract.Tests;

[Collection("damage")]
public sealed unsafe class SpellsTests : FakeTableTest
{
    private static readonly List<string> Calls = [];

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeSetPhase(delegate* unmanaged[Cdecl]<SpellsNative.Phase*, void*, void> fn, void* user, uint mask)
    {
        Calls.Add(fn == null ? "phase null" : $"phase mask {mask}");
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeSetRelease(delegate* unmanaged[Cdecl]<SpellsNative.Release*, void*, void> fn, void* user)
    {
        Calls.Add(fn == null ? "release null" : "release set");
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeCastStatus(SpellsNative.Status* s)
    {
        s->PhasesAvailable = 1;
        s->ReleaseAvailable = 1;
        s->RefundsAvailable = 1;
        s->Refunds = 2;
        s->PaymentsSkipped = 4;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeOnReleaseSet(delegate* unmanaged[Cdecl]<ReleaseNative.Event*, void*, void> fn, void* user)
    {
        Calls.Add(fn == null ? "onrelease null" : "onrelease set");
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeOnReleaseStatus(ReleaseNative.Status* s)
    {
        s->Available = 1;
        return 0;
    }

    // Ammo_T1_Spell_Fire_Ball_lvl10 and a level-1 staff (ids as the game's registry keys them); an arrow that is no spell
    private const uint Fireball = 0x5c0ffee1u, Staff = 0x57aff001u, Arrow = 0x9e01f00du;

    public SpellsTests()
    {
        Calls.Clear();
        SpellEvents.ResetForTest();
        ReleaseDispatch.Reset();
        var t = Alloc<SpellsNative.Table>();
        t->Header = new ServiceHeader { Size = (uint)sizeof(SpellsNative.Table), Version = 1 };
        t->SetPhaseDispatcher = &FakeSetPhase;
        t->SetReleaseDispatcher = &FakeSetRelease;
        t->GetStatus = &FakeCastStatus;
        Serve("kiln.combat.cast", t, typeof(SpellsNative), "_t");
        var r = Alloc<ReleaseNative.Table>();
        r->Header = new ServiceHeader { Size = (uint)sizeof(ReleaseNative.Table), Version = 1 };
        r->SetDispatcher = &FakeOnReleaseSet;
        r->GetStatus = &FakeOnReleaseStatus;
        Serve("kiln.combat.release", r, typeof(ReleaseNative), "_t");
        Swap(typeof(SpellEvents), nameof(SpellEvents.StaffMaskOf), (Func<uint?>)(() => 1u << 1));
        Swap(typeof(ActionSpeedState), nameof(ActionSpeedState.IsJoinedClient), (Func<bool>)(() => false));
        SpellEvents.SetCatalogForTest([Fireball], new Dictionary<uint, string>
        {
            [Fireball] = "Ammo_T1_Spell_Fire_Ball_lvl10", [Staff] = "Weapon_T1_2H_Staff_01", [Arrow] = "Ammo_T1_Arrow_Copper",
        });
    }

    public override void Dispose()
    {
        SpellEvents.ResetForTest();
        ReleaseDispatch.Reset();
        base.Dispose();
    }

    private static SpellsNative.Phase Phase(uint kind, uint ammo = Fireball, long charge = 2_500_000_000) => new()
    {
        Size = (uint)sizeof(SpellsNative.Phase), Kind = kind, Caster = 1, Weapon = Staff, Ammo = ammo, Channeling = 0,
        Input = SpellsNative.InputAim | SpellsNative.InputCharge, OldState = 1, NewState = 2,
        Decision = SpellsNative.DecisionGo, Now = 9_000_000_000, StateStart = 6_000_000_000, ChargeNs = charge, FireNs = 1_000_000_000,
    };

    private static void Run(ref SpellsNative.Phase p)
    {
        fixed (SpellsNative.Phase* q = &p) SpellEvents.RunPhase(q);
    }

    [Fact]
    public void A_start_handler_reads_the_cast_and_cancels_it()
    {
        var seen = "";
        using var sub = SpellEvents.OnCastStart((ref SpellCastStartEvent e) =>
        {
            Assert.Equal(new EntityId(1), e.Caster);
            Assert.Equal(new ItemId(Staff), e.Staff);
            Assert.Equal(new ItemId(Fireball), e.Spell);
            Assert.False(string.IsNullOrEmpty(e.SpellName));
            Assert.False(string.IsNullOrEmpty(e.StaffName));
            Assert.False(e.IsChanneling);
            Assert.Equal(TimeSpan.FromSeconds(2.5), e.ChargeTime);
            Assert.Equal(TimeSpan.FromSeconds(1), e.FireTime);
            Assert.False(e.IsCanceled);
            e.Cancel();
            Assert.True(e.IsCanceled);
            seen = e.ToString();
        });
        Assert.Equal(["phase mask 2"], Calls);
        var p = Phase(SpellsNative.PhaseStart);
        Run(ref p);
        Assert.Equal(SpellsNative.DecisionCancel, p.Decision);
        Assert.Contains("charge 2.5 s", seen);
    }

    [Fact]
    public void A_start_handler_sets_the_charge_and_fire_time()
    {
        using var sub = SpellEvents.OnCastStart((ref SpellCastStartEvent e) =>
        {
            e.ChargeTime = TimeSpan.FromMilliseconds(500);
            e.FireTime = TimeSpan.FromSeconds(-1);  // never negative: 0
        });
        var p = Phase(SpellsNative.PhaseStart);
        Run(ref p);
        Assert.Equal(500_000_000, p.ChargeNs);
        Assert.Equal(0, p.FireNs);
        Assert.Equal(SpellsNative.DecisionGo, p.Decision);
    }

    [Fact]
    public void A_staff_with_no_spell_or_another_ammunition_is_not_a_cast()
    {
        var calls = 0;
        using var sub = SpellEvents.OnCastStart((ref SpellCastStartEvent e) => calls++);
        var none = Phase(SpellsNative.PhaseStart, ammo: 0);
        Run(ref none);
        var arrow = Phase(SpellsNative.PhaseStart, ammo: Arrow);
        Run(ref arrow);
        Assert.Equal(0, calls);
        var spell = Phase(SpellsNative.PhaseStart);
        Run(ref spell);
        Assert.Equal(1, calls);
    }

    [Fact]
    public void A_ready_handler_holds_or_aborts()
    {
        var charged = TimeSpan.Zero;
        var mode = 0;
        using var sub = SpellEvents.OnCastReady((ref SpellCastReadyEvent e) =>
        {
            charged = e.Charged;
            if (mode == 1) e.Cancel();
            if (mode == 2) e.Abort();
        });
        var go = Phase(SpellsNative.PhaseReady);
        Run(ref go);
        Assert.Equal(SpellsNative.DecisionGo, go.Decision);
        Assert.Equal(TimeSpan.FromSeconds(3), charged);
        mode = 1;
        var hold = Phase(SpellsNative.PhaseReady);
        Run(ref hold);
        Assert.Equal(SpellsNative.DecisionCancel, hold.Decision);
        mode = 2;
        var abort = Phase(SpellsNative.PhaseReady);
        Run(ref abort);
        Assert.Equal(SpellsNative.DecisionAbort, abort.Decision);
    }

    [Fact]
    public void Handlers_run_by_priority_and_a_throwing_one_changes_nothing()
    {
        var order = new List<string>();
        using var low = SpellEvents.OnCastStart((ref SpellCastStartEvent e) => order.Add("low"), priority: -5);
        using var bad = SpellEvents.OnCastStart((ref SpellCastStartEvent e) =>
        {
            order.Add("bad");
            e.Cancel();
            e.ChargeTime = TimeSpan.Zero;
            throw new InvalidOperationException("boom");
        }, priority: 10);
        var p = Phase(SpellsNative.PhaseStart);
        Run(ref p);
        Assert.Equal(["bad", "low"], order);
        Assert.Equal(SpellsNative.DecisionGo, p.Decision);  // the throwing handler's writes were undone
        Assert.Equal(2_500_000_000, p.ChargeNs);
    }

    private static SpellsNative.Release Impact(uint ammo = Fireball)
    {
        var r = new SpellsNative.Release
        {
            Size = (uint)sizeof(SpellsNative.Release), Flags = SpellsNative.ReleaseIndexKnown | SpellsNative.ReleaseTargeting,
            Shooter = 1, Weapon = Staff, Ammo = ammo, Sequence = 0xfeedbeef, EventIndex = 0, GameCount = 1, Count = 1, SpawnTransform = 2,
        };
        var program = new Guid("e28f0d79-e2fe-46ba-8d82-9ba368cb30c7").ToByteArray();
        for (var i = 0; i < 16; i++) r.Program[i] = program[i];
        return r;
    }

    [Fact]
    public void A_SpawnImpact_release_is_read_and_cancelled()
    {
        var kind = (SpellReleaseKind)(-1);
        var program = Guid.Empty;
        using var sub = SpellEvents.OnCast((ref SpellCastEvent e) =>
        {
            kind = e.Kind;
            program = e.Program;
            Assert.Equal(new EntityId(1), e.Caster);
            Assert.False(e.IsNpc);
            Assert.Equal(new ItemId(Fireball), e.Spell);
            Assert.False(string.IsNullOrEmpty(e.SpellName));
            Assert.False(string.IsNullOrEmpty(e.StaffName));
            Assert.Equal(0xfeedbeefu, e.SequenceId);
            Assert.Equal(1, e.GameCount);
            Assert.Equal(0f, e.Spread);  // impacts have none
            e.Cancel();
            Assert.True(e.IsCanceled);
        });
        Assert.Contains("release set", Calls);
        Assert.Contains("onrelease set", Calls);
        var r = Impact();
        SpellEvents.RunCast(new SpellCastEvent(&r));
        Assert.Equal(SpellReleaseKind.Impact, kind);
        Assert.Equal(new Guid("e28f0d79-e2fe-46ba-8d82-9ba368cb30c7"), program);
        Assert.Equal(0, r.Count);
    }

    [Fact]
    public void A_release_count_is_kept_to_what_the_event_holds()
    {
        using var sub = SpellEvents.OnCast((ref SpellCastEvent e) => e.Count = 300);
        var r = Impact();
        SpellEvents.RunCast(new SpellCastEvent(&r));
        Assert.Equal(255, r.Count);
    }

    private static ReleaseNative.Event Shot(uint ammo) => new()
    {
        Size = (uint)sizeof(ReleaseNative.Event), Flags = ReleaseNative.FlagOwnProjectile | ReleaseNative.FlagIndexKnown, Shooter = 1,
        Weapon = Staff, Ammo = ammo, Sequence = 0x1234, EventIndex = 0, GameCount = 1, Count = 1, Spread = ReleaseNative.DefaultSpread,
        Chance = 1f, SpeedScale = 1f,
    };

    [Fact]
    public void A_spell_projectile_comes_through_OnRelease_after_every_OnRelease_handler()
    {
        var seen = new List<string>();
        // a mod's multishot handler at a high priority: the spell handler runs after it and sees (and can undo) its count
        using var multi = Combat.OnRelease((ref ReleaseEvent e) => { seen.Add("onrelease"); e.Count = 3; }, priority: 100);
        using var spell = SpellEvents.OnCast((ref SpellCastEvent e) =>
        {
            seen.Add($"spell {e.Kind} x{e.Count}");
            e.Cancel();
        });
        var s = Shot(Fireball);
        ReleaseDispatch.Run(&s);
        Assert.Equal(["onrelease", "spell Projectile x3"], seen);
        Assert.Equal(0, s.Count);
    }

    [Fact]
    public void Spell_handlers_have_the_last_word_even_over_an_OnRelease_handler_at_the_lowest_priority()
    {
        var seen = new List<string>();
        using var spell = SpellEvents.OnCast((ref SpellCastEvent e) => { seen.Add($"spell x{e.Count}"); e.Count = 1; });
        // added after the spell bridge, at the lowest priority there is
        using var low = Combat.OnRelease((ref ReleaseEvent e) => { seen.Add("lowest"); e.Count = 5; }, priority: int.MinValue);
        var s = Shot(Fireball);
        ReleaseDispatch.Run(&s);
        Assert.Equal(["lowest", "spell x5"], seen);
        Assert.Equal(1, s.Count);
    }

    [Fact]
    public void A_spell_projectile_is_steered_sped_up_and_its_refund_is_the_default_of_a_cancel()
    {
        var mode = 0;
        using var spell = SpellEvents.OnCast((ref SpellCastEvent e) =>
        {
            Assert.Null(e.Direction);
            Assert.Equal(1f, e.SpeedScale);
            Assert.True(e.Refund);  // a spell's default: a cancelled cast gives its costs back
            if (mode == 0)
            {
                e.Direction = new System.Numerics.Vector3(1, 0, 0);
                e.SpeedScale = 2f;
            }
            else if (mode == 1)
            {
                e.Cancel();
            }
            else
            {
                e.Cancel();
                e.Refund = false;  // the handler's choice: paid
            }
        });
        var s = Shot(Fireball);
        ReleaseDispatch.Run(&s);
        Assert.Equal((1f, 0f, 0f, 2f, 1), (s.DirectionX, s.DirectionY, s.DirectionZ, s.SpeedScale, s.Count));
        mode = 1;
        s = Shot(Fireball);
        ReleaseDispatch.Run(&s);
        Assert.Equal((0, (byte)1), (s.Count, s.Refund));
        mode = 2;
        s = Shot(Fireball);
        ReleaseDispatch.Run(&s);
        Assert.Equal((0, (byte)0), (s.Count, s.Refund));
    }

    [Fact]
    public void A_release_an_OnRelease_handler_refused_keeps_its_choice_of_refund()
    {
        bool? refund = null, canceled = null;
        using var multi = Combat.OnRelease((ref ReleaseEvent e) => e.Count = 0, priority: 100);
        using var spell = SpellEvents.OnCast((ref SpellCastEvent e) => (refund, canceled) = (e.Refund, e.IsCanceled));
        var s = Shot(Fireball);
        ReleaseDispatch.Run(&s);
        Assert.Equal(true, canceled);
        Assert.Equal(false, refund);
        Assert.Equal((byte)0, s.Refund);
    }

    [Fact]
    public void A_SpawnImpact_release_has_no_direction_or_speed_and_refunds_when_cancelled()
    {
        using var sub = SpellEvents.OnCast((ref SpellCastEvent e) =>
        {
            Assert.Null(e.Direction);
            Assert.Equal(1f, e.SpeedScale);
            e.Direction = System.Numerics.Vector3.UnitY;  // nothing to steer: it appears where its program aims
            e.SpeedScale = 4f;
            Assert.Null(e.Direction);
            Assert.Equal(1f, e.SpeedScale);
            Assert.True(e.Refund);
            e.Cancel();
        });
        var r = Impact();
        SpellEvents.RunCast(new SpellCastEvent(&r));
        Assert.Equal((0, (byte)1), (r.Count, r.Refund));
        // not cancelled: the refund the record carries is not used (the native refunds only a count of 0)
        using var keep = SpellEvents.OnCast((ref SpellCastEvent e) => e.Count = 1, priority: -1);
        var r2 = Impact();
        SpellEvents.RunCast(new SpellCastEvent(&r2));
        Assert.Equal(1, r2.Count);
    }

    [Fact]
    public void A_throwing_cast_handler_s_direction_speed_and_refund_are_undone()
    {
        using var bad = SpellEvents.OnCast((ref SpellCastEvent e) =>
        {
            e.Direction = System.Numerics.Vector3.UnitZ;
            e.SpeedScale = 7f;
            e.Cancel();
            e.Refund = false;
            throw new InvalidOperationException("boom");
        });
        var s = Shot(Fireball);
        ReleaseDispatch.Run(&s);
        Assert.Equal((0f, 0f, 0f, 1f, 1), (s.DirectionX, s.DirectionY, s.DirectionZ, s.SpeedScale, s.Count));
    }

    [Fact]
    public void The_status_says_whether_refunds_are_on()
    {
        var st = SpellEvents.Status;
        Assert.True(st.Refunds);
        Assert.Equal(2ul, st.Refunded);
        Assert.Equal(4ul, st.PaymentsSkipped);
    }

    // ---- impacts: a fake call record (applyDamage's 25 arguments, none connected) and a fake CallOriginal ----

    private static int _originals;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeSetListener(delegate* unmanaged[Cdecl]<AbilitiesNative.Event*, uint, void*, uint> fn, void* user) => 0;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeSetWrap(delegate* unmanaged[Cdecl]<AbilitiesNative.NativeCall*, void*, void> fn, void* user) => 0;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void FakeCallOriginal(AbilitiesNative.NativeCall* c)
    {
        if (c->OriginalCalled != 0) return;
        _originals++;
        c->OriginalCalled = 1;
        c->OutError = 0;
        c->OutValue = 1;  // the hit landed
    }

    private readonly uint* _args = (uint*)NativeMemory.AllocZeroed(25 * sizeof(uint));

    private AbilitiesNative.NativeCall* FakeCall()
    {
        _originals = 0;
        var t = Alloc<AbilitiesNative.Table>();
        t->Header = new ServiceHeader { Size = (uint)sizeof(AbilitiesNative.Table), Version = AbilitiesNative.Version };
        t->CallOriginal = &FakeCallOriginal;
        t->SetListener = &FakeSetListener;  // never reached (the handlers are set without the listener), safe if it were
        t->SetWrapDispatcher = &FakeSetWrap;
        Serve(AbilitiesNative.Name, t, typeof(AbilitiesNative), "_t");
        var c = Alloc<AbilitiesNative.NativeCall>();
        c->Size = (uint)sizeof(AbilitiesNative.NativeCall);
        c->Hash = Abilities.DamageHash;
        c->Argc = 25;
        c->Args = _args;
        c->Self = 0x5000;
        c->ProgramId = 0x7a120ee8;
        c->OutError = 0xFF;  // undecided
        return c;
    }

    private static void OnImpact(params SpellImpactHandler[] handlers)
    {
        SpellEvents.Impacts.Items = handlers.Select((h, i) => new SpellEvents.Entry<SpellImpactHandler>
        {
            Handler = h, Priority = 0, Order = i, Mod = null, Remove = _ => { },
        }).ToArray();
    }

    private static bool Raise(AbilitiesNative.NativeCall* c, SpellImpactKind kind) =>
        SpellEvents.RunImpact(new NativeCall(c, null, false), kind, new EntityId(1), Fireball, Staff);

    [Fact]
    public void A_cancelled_hit_does_not_run_and_later_handlers_see_it()
    {
        var c = FakeCall();
        bool? second = null;
        SpellImpactOutcome? outcome = null;
        OnImpact((ref SpellImpactEvent e) =>
        {
            Assert.Equal(SpellImpactKind.Hit, e.Kind);
            Assert.Equal(new EntityId(1), e.Caster);
            Assert.False(e.IsNpc);
            Assert.Equal(new ItemId(Fireball), e.Spell);
            Assert.Equal(new EntityId(0x5000), e.Delivery);
            Assert.False(string.IsNullOrEmpty(e.SpellName));
            Assert.False(string.IsNullOrEmpty(e.StaffName));
            e.Cancel();
        }, (ref SpellImpactEvent e) =>
        {
            second = e.IsCanceled;
            outcome = e.Apply();  // after a cancel: nothing runs
        });
        Assert.True(Raise(c, SpellImpactKind.Hit));
        Assert.Equal(true, second);
        Assert.Equal(new SpellImpactOutcome(false, false, false), outcome);
        Assert.Equal(0, _originals);
        Assert.Equal(((byte)0, (byte)0), (c->OutError, c->OutValue));  // the program gets 0: no hit
    }

    [Fact]
    public void Apply_runs_the_hit_once_and_a_cancel_after_it_changes_nothing()
    {
        var c = FakeCall();
        SpellImpactOutcome? first = null, again = null;
        bool? canceled = null;
        OnImpact((ref SpellImpactEvent e) => first = e.Apply(), (ref SpellImpactEvent e) =>
        {
            e.Cancel();  // too late: the hit happened
            canceled = e.IsCanceled;
            again = e.Apply();
        });
        Assert.False(Raise(c, SpellImpactKind.Hit));
        Assert.Equal(new SpellImpactOutcome(true, true, false), first);
        Assert.Equal(first, again);
        Assert.Equal(false, canceled);
        Assert.Equal(1, _originals);
    }

    [Fact]
    public void A_cancelled_world_touch_tells_the_link_to_pass_it_through()
    {
        var c = FakeCall();
        SpellImpactOutcome? before = null, after = null;
        OnImpact((ref SpellImpactEvent e) =>
        {
            Assert.Equal(EntityId.None, e.Target);
            before = e.Apply();  // a world touch was found already
            e.Cancel();
            after = e.Apply();
        });
        Assert.True(Raise(c, SpellImpactKind.Landed));
        Assert.Equal(new SpellImpactOutcome(true, true, false), before);
        Assert.Equal(new SpellImpactOutcome(false, false, false), after);
        Assert.Equal((byte)0xFF, c->OutError);  // the record is the collision link's to answer (it returns 0)
    }

    // A program that reads its whole stream (Kiln's projectiles since 32.37, the game's wand bolts) can touch the ground and a wall in one step:
    // one landing, reported once (OnCollision asks LandedAlready, and remembers a touch it let stand with Landing).
    [Fact]
    public void A_delivery_s_world_touches_of_one_step_are_one_landing()
    {
        var bolt = new EntityId(0x5000);
        Assert.False(SpellEvents.LandedAlready(bolt, 7));
        SpellEvents.Landing(bolt, 7);
        Assert.True(SpellEvents.LandedAlready(bolt, 7));
        Assert.False(SpellEvents.LandedAlready(new EntityId(0x5001), 7));  // another delivery lands of its own
        Assert.False(SpellEvents.LandedAlready(bolt, 8));  // the next step is a new landing
        SpellEvents.Landing(bolt, 7);  // a late word of the old step is not remembered in the new one
        Assert.False(SpellEvents.LandedAlready(bolt, 8));
    }

    [Fact]
    public void A_weak_spot_and_its_creature_are_one_impact_per_hit_with_the_part_as_data()
    {
        // 0x601 is a weak spot of 0x600; the same step until it moves on
        var step = 10UL;
        SpellEvents.RootOverride = e => e.Value == 0x601 ? new EntityId(0x600) : e;
        SpellEvents.StepOverride = () => step;
        try
        {
            var c = FakeCall();
            c->ImpactId = 0x77;
            var seen = new List<(EntityId Target, EntityId Part, bool WeakSpot, bool Repeat)>();
            var every = new List<(EntityId Target, EntityId Part, bool Repeat, bool Canceled)>();
            SpellEvents.Impacts.Items =
            [
                new SpellEvents.Entry<SpellImpactHandler>
                {
                    Handler = (ref SpellImpactEvent e) => seen.Add((e.Target, e.Part, e.IsWeakSpot, e.IsRepeat)), Priority = 1, Order = 0, Mod = null, Remove = _ => { },
                },
                new SpellEvents.Entry<SpellImpactHandler>
                {
                    Handler = (ref SpellImpactEvent e) => every.Add((e.Target, e.Part, e.IsRepeat, e.IsCanceled)), Priority = 0, Order = 1, Mod = null, Remove = _ => { },
                    EachPart = true,
                },
            ];
            bool Hit(uint target)
            {
                c->OriginalCalled = 0;
                c->OutError = 0xFF;
                return SpellEvents.RunImpact(new NativeCall(c, null, false), SpellImpactKind.Hit, new EntityId(1), Fireball, Staff, new EntityId(target));
            }
            // the bolt touches the weak spot, then the creature, in one step: one impact on the creature, the weak spot as its part
            Hit(0x601);
            Hit(0x600);
            Assert.Equal([(new EntityId(0x600), new EntityId(0x601), true, false)], seen);
            Assert.Equal([(new EntityId(0x600), new EntityId(0x601), false, false), (new EntityId(0x600), EntityId.None, true, false)], every);
            // the next step's hit is a new one; a hit on the creature itself has no part
            step++;
            Hit(0x600);
            Assert.Equal((new EntityId(0x600), EntityId.None, false, false), seen[^1]);
            Assert.Equal(2, seen.Count);
            // a hit cancelled on its first part stays cancelled on the others
            step++;
            SpellEvents.Impacts.Items[0].Handler = (ref SpellImpactEvent e) => { seen.Add((e.Target, e.Part, e.IsWeakSpot, e.IsRepeat)); e.Cancel(); };
            Assert.True(Hit(0x600));
            Assert.True(Hit(0x601));
            Assert.Equal(((byte)0, (byte)0), (c->OutError, c->OutValue));
            Assert.Equal(3, seen.Count);
            Assert.True(every[^1].Canceled);
            Assert.Equal(0, _originals);
            // a hit with no impact id has nothing to tell its parts from another hit's: each one is reported
            step++;
            c->ImpactId = 0;
            SpellEvents.Impacts.Items[0].Handler = (ref SpellImpactEvent e) => seen.Add((e.Target, e.Part, e.IsWeakSpot, e.IsRepeat));
            seen.Clear();
            Hit(0x601);
            Hit(0x600);
            Assert.Equal(2, seen.Count);
            // the table keeps one step's hits: the step moving on clears it
            step++;
            c->ImpactId = 0x77;
            seen.Clear();
            Hit(0x600);
            Hit(0x601);
            Assert.Single(seen);
        }
        finally
        {
            SpellEvents.RootOverride = null;
            SpellEvents.StepOverride = null;
        }
    }

    [Fact]
    public void A_throwing_impact_handler_is_skipped()
    {
        var c = FakeCall();
        var ran = false;
        OnImpact((ref SpellImpactEvent e) => throw new InvalidOperationException("boom"), (ref SpellImpactEvent e) => ran = true);
        Assert.False(Raise(c, SpellImpactKind.Buff));
        Assert.True(ran);
    }

    [Fact]
    public void A_spell_listener_runs_only_while_its_library_is_available_and_releases_admission_on_throw()
    {
        var client = new ServiceAttributionTests.FakeLibraryClient(allow: false);
#pragma warning disable KILNX036
        Mod.Libraries = new ModLibraries(client);
#pragma warning restore KILNX036
        var inside = new List<int>();
        using var sub = SpellEvents.OnCast((ref SpellCastEvent e) =>
        {
            inside.Add(client.Enters - client.Leaves);
            throw new InvalidOperationException("listener failed");
        });
        var r = Impact();
        SpellEvents.RunCast(new SpellCastEvent(&r));
        Assert.Empty(inside);
        client.Allow = true;
        SpellEvents.RunCast(new SpellCastEvent(&r));
        client.Allow = false;
        SpellEvents.RunCast(new SpellCastEvent(&r));
        Assert.Equal([1], inside);
        Assert.Equal(1, client.Leaves);
    }

    [Fact]
    public void Raising_an_event_allocates_nothing()
    {
        // a blizzard's 90 impacts in 8 s, a channel's releases, every start and ready: stack records, no garbage
        var seen = 0;
        using var start = SpellEvents.OnCastStart((ref SpellCastStartEvent e) => seen += e.IsRepeat ? 0 : 1);
        using var cast = SpellEvents.OnCast((ref SpellCastEvent e) => seen += e.Count);
        var c = FakeCall();  // after the handlers: their first registration may look for kiln.abilities' listener
        OnImpact((ref SpellImpactEvent e) => seen += e.IsCanceled ? 0 : 1);
        var p = Phase(SpellsNative.PhaseStart);
        var r = Impact();
        var shot = Shot(Fireball);
        long before = 0;
        for (var i = 0; i < 1050; i++)
        {
            if (i == 50) before = GC.GetAllocatedBytesForCurrentThread();  // the first 50 warm up the JIT and the statics
            c->OriginalCalled = 0;
            c->OutError = 0xFF;
            Raise(c, SpellImpactKind.Hit);
            p.Decision = SpellsNative.DecisionGo;
            Run(ref p);
            r.Count = 1;
            SpellEvents.RunCast(new SpellCastEvent(&r));
            shot.Count = 1;
            ReleaseDispatch.Run(&shot);
        }
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
        Assert.True(seen >= 3000);
    }

    [Fact]
    public void An_arrow_is_no_spell()
    {
        var calls = 0;
        using var spell = SpellEvents.OnCast((ref SpellCastEvent e) => calls++);
        var s = Shot(Arrow);
        ReleaseDispatch.Run(&s);
        Assert.Equal(0, calls);
        Assert.Equal(1, s.Count);
    }

    [Fact]
    public void The_links_go_when_the_last_handler_leaves()
    {
        var a = SpellEvents.OnCastStart((ref SpellCastStartEvent e) => { });
        var b = SpellEvents.OnCastReady((ref SpellCastReadyEvent e) => { });
        Assert.Equal(["phase mask 2"], Calls);  // one dispatcher for both phases
        a.Dispose();
        Assert.DoesNotContain("phase null", Calls);
        b.Dispose();
        Assert.Contains("phase null", Calls);
        var c = SpellEvents.OnCast((ref SpellCastEvent e) => { });
        c.Dispose();
        Assert.Contains("release null", Calls);
        Assert.Contains("onrelease null", Calls);
    }

    [Fact]
    public void A_disposed_handler_is_not_called()
    {
        var calls = 0;
        var sub = SpellEvents.OnCastStart((ref SpellCastStartEvent e) => calls++);
        using var keep = SpellEvents.OnCastReady((ref SpellCastReadyEvent e) => { });
        sub.Dispose();
        var p = Phase(SpellsNative.PhaseStart);
        Run(ref p);
        Assert.Equal(0, calls);
    }

    [Fact]
    public void The_mirror_matches_the_header()
    {
        Assert.Equal(64, sizeof(SpellsNative.Phase));
        Assert.Equal(28, (int)Marshal.OffsetOf<SpellsNative.Phase>(nameof(SpellsNative.Phase.Decision)));
        Assert.Equal(32, (int)Marshal.OffsetOf<SpellsNative.Phase>(nameof(SpellsNative.Phase.Now)));
        Assert.Equal(48, (int)Marshal.OffsetOf<SpellsNative.Phase>(nameof(SpellsNative.Phase.ChargeNs)));
        Assert.Equal(56, sizeof(SpellsNative.Release));
        Assert.Equal(32, (int)Marshal.OffsetOf<SpellsNative.Release>(nameof(SpellsNative.Release.Count)));
        Assert.Equal(36, (int)Marshal.OffsetOf<SpellsNative.Release>(nameof(SpellsNative.Release.SpawnTransform)));
        Assert.Equal(37, (int)Marshal.OffsetOf<SpellsNative.Release>(nameof(SpellsNative.Release.Refund)));
        Assert.Equal(40, (int)Marshal.OffsetOf<SpellsNative.Release>("Program"));
        Assert.Equal(280, sizeof(SpellsNative.Status));
        Assert.Equal(20, (int)Marshal.OffsetOf<SpellsNative.Status>(nameof(SpellsNative.Status.RefundsAvailable)));
        Assert.Equal(88, (int)Marshal.OffsetOf<SpellsNative.Status>(nameof(SpellsNative.Status.Refunds)));
        Assert.Equal(112, (int)Marshal.OffsetOf<SpellsNative.Status>("Detail"));
    }

    [Fact]
    public void Helpers_read_the_game_s_vectors_and_masks()
    {
        var b = new byte[12];
        BitConverter.TryWriteBytes(b.AsSpan(0), 1f);
        BitConverter.TryWriteBytes(b.AsSpan(4), 2f);
        BitConverter.TryWriteBytes(b.AsSpan(8), 3f);
        Assert.Equal(new System.Numerics.Vector3(1, 2, 3), SpellEvents.Float3(b));
        Assert.Null(SpellEvents.Float3(new byte[8]));
        Assert.Equal(4u, SpellEvents.Mask([4]));
        Assert.Equal(0x0104u, SpellEvents.Mask([4, 1]));
        Assert.Equal(0x04030201u, SpellEvents.Mask([1, 2, 3, 4]));
        Assert.Equal(0u, SpellEvents.Mask([]));
    }
}
