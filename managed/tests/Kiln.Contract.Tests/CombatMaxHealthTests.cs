// SPDX-License-Identifier: MIT
// creature-maxhealth (0.2.0-dev.32.11): Combat.RaiseMaxHealth / ReleaseMaxHealth / GetMaxHealth over kiln_combat.h's
// max_health_raise / _release / _get. The calling mod's owner goes to the native, the values and typed refusals come
// back, an older runtime (a table that ends before the members) is a typed Unavailable, and the mod's unload ends its
// raises (release_owner).
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Xunit;

namespace Kiln.Contract.Tests;

public sealed unsafe class CombatMaxHealthTests : FakeTableTest
{
    private static readonly List<string> Calls = [];
    private static int _rc;
    private static uint _refusal;

    private static int Answer(CombatNative.MaxHealth* m, int target)
    {
        if (_rc != 0)
        {
            m->Refusal = _refusal;
            return _rc;
        }
        // a Vukah: natural 119, Kiln's share up to the target
        m->Natural = 119;
        m->Bonus = Math.Max(0, target - 119);
        m->Max = m->Natural + m->Bonus;
        m->Current = m->Max;
        m->Target = target;
        m->OwnTarget = target;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeRaise(ulong owner, uint e, int atLeast, CombatNative.MaxHealth* m)
    {
        Calls.Add($"raise {owner} {e} {atLeast} size {m->Size}");
        return Answer(m, atLeast);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeRelease(ulong owner, uint e, CombatNative.MaxHealth* m)
    {
        Calls.Add($"release {owner} {e}");
        return Answer(m, 0);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeGet(ulong owner, uint e, CombatNative.MaxHealth* m)
    {
        Calls.Add($"get {owner} {e}");
        return Answer(m, 400);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeReleaseOwner(ulong owner)
    {
        Calls.Add($"release_owner {owner}");
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static byte FakeInvulnerable(uint e) => 0;

    private void ServeTable(bool withMaxHealth)
    {
        Calls.Clear();
        _rc = 0;
        _refusal = 0;
        var t = Alloc<CombatNative.TableV5>();
        var size = withMaxHealth ? (uint)sizeof(CombatNative.TableV5) : (uint)sizeof(CombatNative.TableV4);
        t->V4.V3.V2.V1.Header = new ServiceHeader { Size = size, Version = 1 };
        t->V4.V3.V2.V1.ReleaseOwner = &FakeReleaseOwner;
        t->V4.V3.V2.V1.Invulnerable = &FakeInvulnerable;
        t->MaxHealthRaise = &FakeRaise;
        t->MaxHealthRelease = &FakeRelease;
        t->MaxHealthGet = &FakeGet;
        Swap(typeof(Combat), "_listening", 1);  // no native listener on a fake table
        Serve("kiln.combat", (CombatNative.Table*)t, typeof(CombatNative), "_t");
    }

    [Fact]
    public void The_layout_mirrors_kiln_combat_h()
    {
        Assert.Equal(32, sizeof(CombatNative.MaxHealth));
        Assert.Equal(184, sizeof(CombatNative.TableV5));  // offsetof(max_health_get) 176 + 8
        Assert.Equal(160, (int)Marshal.OffsetOf<CombatNative.TableV5>(nameof(CombatNative.TableV5.MaxHealthRaise)));
    }

    [Fact]
    public void A_raise_carries_the_mods_owner_and_returns_the_values()
    {
        ServeTable(withMaxHealth: true);
        var r = Combat.RaiseMaxHealth(new EntityId(5000), 400);
        Assert.True(r.Ok);
        Assert.Null(r.Reason);
        Assert.Equal((400, 400, 119, 281, 400, 400), (r.Current, r.Max, r.Natural, r.Bonus, r.Target, r.OwnTarget));
        Assert.Equal(new EntityId(5000), r.Entity);
        Assert.Equal(["raise 77 5000 400 size 32"], Calls);
        Assert.Contains("natural 119 + Kiln 281", r.ToString());

        Calls.Clear();
        Assert.True(Combat.ReleaseMaxHealth(new EntityId(5000)).Ok);
        Assert.True(Combat.GetMaxHealth(new EntityId(5000)).Ok);
        Assert.Equal(["release 77 5000", "get 77 5000"], Calls);
    }

    // the native takes no raise and no release of owner 0; /creature's max-health and Kiln's health floors call with no mod
    [Fact]
    public void Kilns_own_calls_with_no_mod_are_held_under_Kilns_owner()
    {
        ServeTable(withMaxHealth: true);
        HostAccess.Current = null;
        Assert.True(Combat.RaiseMaxHealth(new EntityId(5000), 400).Ok);
        Assert.True(Combat.ReleaseMaxHealth(new EntityId(5000)).Ok);
        Assert.True(Combat.GetMaxHealth(new EntityId(5000)).Ok);
        Assert.Equal([$"raise {Combat.KilnOwnOwner} 5000 400 size 32", $"release {Combat.KilnOwnOwner} 5000", "get 0 5000"], Calls);
    }

    [Fact]
    public void Refusals_are_typed()
    {
        ServeTable(withMaxHealth: true);
        (_rc, _refusal) = (1, 2);  // INVALID_ARGUMENT, PLAYER
        var r = Combat.RaiseMaxHealth(new EntityId(3), 400);
        Assert.False(r.Ok);
        Assert.Equal(MaxHealthRefusal.Player, r.Refusal);
        Assert.NotNull(r.Reason);
        (_rc, _refusal) = (2, 1);
        Assert.Equal(MaxHealthRefusal.NoHealth, Combat.RaiseMaxHealth(new EntityId(9), 400).Refusal);
        (_rc, _refusal) = (3, 4);
        Assert.Equal(MaxHealthRefusal.Unavailable, Combat.GetMaxHealth(new EntityId(9)).Refusal);
        (_rc, _refusal) = (3, 6);
        Assert.Equal(MaxHealthRefusal.NoWorld, Combat.ReleaseMaxHealth(new EntityId(9)).Refusal);
        (_rc, _refusal) = (5, 5);
        Assert.Equal(MaxHealthRefusal.TooMany, Combat.RaiseMaxHealth(new EntityId(9), 400).Refusal);
        (_rc, _refusal) = (1, 7);  // INVALID_ARGUMENT, NO_IDENTITY (Sol review: an entity Kiln cannot identify is never raised)
        var ni = Combat.RaiseMaxHealth(new EntityId(9), 400);
        Assert.Equal(MaxHealthRefusal.NoIdentity, ni.Refusal);
        Assert.False(ni.Ok);
        Assert.NotNull(ni.Reason);
        (_rc, _refusal) = (6, 0);  // REVOKED: the mod unloaded during the call
        var gone = Combat.RaiseMaxHealth(new EntityId(9), 400);
        Assert.Equal(MaxHealthRefusal.ModUnloaded, gone.Refusal);
        Assert.Contains("has unloaded", gone.Reason);
        (_rc, _refusal) = (4, 0);  // WRONG_THREAD (inside a world program's step): an exception, as every tick-thread member
        Assert.Throws<InvalidOperationException>(() => Combat.RaiseMaxHealth(new EntityId(9), 400));
        _rc = 0;
        // out of range: refused here, the native is not asked
        Calls.Clear();
        _rc = 0;
        Assert.Equal(MaxHealthRefusal.InvalidValue, Combat.RaiseMaxHealth(new EntityId(9), 1_000_000_001).Refusal);
        // 0 and negatives are refused too, never a release (the lab's first session caught a 0 taken as one)
        Assert.Equal(MaxHealthRefusal.InvalidValue, Combat.RaiseMaxHealth(new EntityId(9), 0).Refusal);
        Assert.Equal(MaxHealthRefusal.InvalidValue, Combat.RaiseMaxHealth(new EntityId(9), -5).Refusal);
        Assert.Empty(Calls);
    }

    [Fact]
    public void A_set_is_sent_as_exactly_and_is_the_mods_like_a_raise()
    {
        ServeTable(withMaxHealth: true);
        var r = Combat.SetMaxHealth(new EntityId(5000), 60);
        Assert.True(r.Ok);
        Assert.Equal(["raise 77 5000 -60 size 32"], Calls);  // kiln_combat.h: a negative value is "exactly"

        // out of range: refused here, never sent (0 is no release, a negative is not a way round the range)
        Calls.Clear();
        foreach (var bad in new[] { 0, -60, 1_000_000_001 })
            Assert.Equal(MaxHealthRefusal.InvalidValue, Combat.SetMaxHealth(new EntityId(5000), bad).Refusal);
        Assert.Empty(Calls);

        Mod.Retire();
        Assert.Contains("release_owner 77", Calls);
    }

    [Fact]
    public void A_services_own_set_is_held_under_its_owner_and_outlives_the_mod()
    {
        ServeTable(withMaxHealth: true);
        Assert.True(Combat.SetMaxHealthAs(9001, new EntityId(5000), 60, "Pets").Ok);
        Assert.True(Combat.SetMaxHealthAs(9001, new EntityId(5000), 0, "Pets").Ok);  // 0 ends it
        Assert.Equal(["raise 9001 5000 -60 size 32", "release 9001 5000"], Calls);
        Calls.Clear();
        Mod.Retire();
        Assert.DoesNotContain(Calls, c => c.StartsWith("release_owner", StringComparison.Ordinal));
    }

    [Fact]
    public void An_older_runtime_is_a_typed_unavailable()
    {
        ServeTable(withMaxHealth: false);
        var r = Combat.RaiseMaxHealth(new EntityId(5000), 400);
        Assert.Equal(MaxHealthRefusal.Unavailable, r.Refusal);
        Assert.Empty(Calls);
    }

    [Fact]
    public void The_mods_unload_ends_its_raises()
    {
        ServeTable(withMaxHealth: true);
        Assert.True(Combat.RaiseMaxHealth(new EntityId(5000), 400).Ok);
        Calls.Clear();
        Mod.Retire();
        Assert.Contains("release_owner 77", Calls);
    }
}
