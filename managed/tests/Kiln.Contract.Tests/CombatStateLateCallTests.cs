// SPDX-License-Identifier: MIT
// 1.0 late calls of Kiln.Combat's holds and writes: a mod that already unloaded leaves no player invulnerable, sheltered,
// hostile, healed differently or with a changed maximum or attribute. What a live mod holds from its own code with no mod
// on the thread is held under its own owner, so it goes when it unloads.
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using Kiln;
using Kiln.TestKit;
using Xunit;

namespace Kiln.Contract.Tests;

[Collection("damage")]
public sealed unsafe class CombatStateLateCallTests : FakeTableTest
{
    private static readonly List<string> Calls = [];

    private static void Note(string call)
    {
        lock (Calls) Calls.Add(call);
    }

    private static string Made()
    {
        lock (Calls) return string.Join("; ", Calls);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeSetGod(ulong owner, uint e, byte on) { Note($"god {owner} {e} {on}"); return 0; }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static byte FakeGod(uint e) => 0;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeReleaseOwner(ulong owner) { Note($"combat release {owner}"); return 0; }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeRead(uint e, uint id, CombatNative.AttributeValue* v) { v->Current = 40; return 0; }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeIds(uint kind, CombatNative.AttributeIds* ids) { ids->CurrentId = 7; return 0; }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeWrite(uint e, uint id, int value, CombatNative.AttributeValue* v) { Note($"attr {e} {value}"); return 0; }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeWriteBy(ulong owner, uint e, uint id, int value, CombatNative.AttributeValue* v)
    {
        Note($"attr {owner} {e} {value}");
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeRaise(ulong owner, uint e, int atLeast, CombatNative.MaxHealth* m) { Note($"raise {owner} {e}"); return 0; }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeLower(ulong owner, uint e, CombatNative.MaxHealth* m) { Note($"lower {owner} {e}"); return 0; }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeHold(ulong owner, uint player, ulong* id) { Note($"shelter {owner} {player}"); *id = 1; return 0; }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeEnd(ulong id) => 0;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint FakeEndOwner(ulong owner) { Note($"shelter release {owner}"); return 0; }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeShelterStatus(ShelterNative.Status* s) { s->Hits = 1; return 0; }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeSetGroup(ulong owner, uint player, uint group) { Note($"group {owner} {player} {group}"); return 0; }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeSetHostile(ulong owner, uint a, uint b, byte on) { Note($"hostile {owner} {a} {b} {on}"); return 0; }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeClearOwner(ulong owner) { Note($"hostility clear {owner}"); return 0; }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint FakeGroupOf(ulong owner, uint player) => owner == 0x9300 ? 7u : 0u;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeHostilityStatus(HostilityNative.Status* s) { s->Natives = 1; return 0; }

    private readonly bool _subscribes = HealingReceivedRuntime.Subscribes;

    public CombatStateLateCallTests()
    {
        lock (Calls) Calls.Clear();
        HealingReceivedRuntime.Subscribes = false;  // the shares alone: no heal handler
        var combat = Alloc<CombatNative.TableV5>();
        combat->V4.V3.V2.V1.Header = new ServiceHeader { Size = (uint)sizeof(CombatNative.TableV5), Version = 1 };
        combat->V4.V3.V2.V1.SetInvulnerable = &FakeSetGod;
        combat->V4.V3.V2.V1.Invulnerable = &FakeGod;
        combat->V4.V3.V2.V1.ReleaseOwner = &FakeReleaseOwner;
        combat->V4.V3.V2.AttributeIdsFn = &FakeIds;
        combat->V4.V3.V2.AttributeGet = &FakeRead;
        combat->V4.V3.V2.AttributeSet = &FakeWrite;
        combat->V4.V3.V2.AttributeAdd = &FakeWrite;
        combat->V4.AttributeSetBy = &FakeWriteBy;
        combat->V4.AttributeAddBy = &FakeWriteBy;
        combat->MaxHealthRaise = &FakeRaise;
        combat->MaxHealthRelease = &FakeLower;
        Swap(typeof(Combat), "_listening", 1);  // no native listener on a fake table
        Serve("kiln.combat", (CombatNative.Table*)combat, typeof(CombatNative), "_t");
        var shelter = Alloc<ShelterNative.Table>();
        shelter->Header = new ServiceHeader { Size = (uint)sizeof(ShelterNative.Table), Version = 1 };
        shelter->Hold = &FakeHold;
        shelter->Release = &FakeEnd;
        shelter->ReleaseOwner = &FakeEndOwner;
        shelter->GetStatus = &FakeShelterStatus;
        Serve("kiln.combat.shelter", shelter, typeof(ShelterNative), "_t");
        var hostility = Alloc<HostilityNative.Table>();
        hostility->Header = new ServiceHeader { Size = (uint)sizeof(HostilityNative.Table), Version = 1 };
        hostility->SetGroup = &FakeSetGroup;
        hostility->SetHostile = &FakeSetHostile;
        hostility->ClearOwner = &FakeClearOwner;
        hostility->GroupOf = &FakeGroupOf;
        hostility->GetStatus = &FakeHostilityStatus;
        Serve("kiln.combat.hostility", hostility, typeof(HostilityNative), "_t");
        Swap(typeof(ActionSpeedState), nameof(ActionSpeedState.IsJoinedClient), (Func<bool>)(() => false));
        HostAccess.Current = null;
    }

    public override void Dispose()
    {
        HealingReceivedRuntime.Subscribes = _subscribes;
        base.Dispose();
    }

    private static ModContext New(string id) => HostAccess.CreateContext(new ModInfo(id, id, "1.0.0", "."), 0x9300, ".");

    private static string Kept() => $"{Made()} | {HealingReceivedRuntime.Count}";

    private static readonly EntityId Alice = new(1), Vukah = new(5000);

    [Fact]
    public void A_mod_that_unloaded_holds_and_writes_nothing()
    {
        HostAccess.Current = Mod;
        Assert.True(Attributes.TrySet(Alice, GameAttribute.Stamina, 1, out _));  // the fake takes a live mod's write
        HostAccess.Current = null;
        lock (Calls) Calls.Clear();
        var old = New("late-state");
        LateCalls.LateCall(old, () =>
        {
            Combat.SetInvulnerable(Alice);
            Assert.Equal(MaxHealthRefusal.ModUnloaded, Combat.RaiseMaxHealth(Vukah, 500).Refusal);
            Assert.Equal(MaxHealthRefusal.ModUnloaded, Combat.SetMaxHealth(Vukah, 500).Refusal);
            Combat.Shelter(Alice).Dispose();
            PlayerHostility.SetGroup(Alice, 1);
            PlayerHostility.SetHostile(1, 2);
            Combat.AddHealingReceived(Alice, 0.5);
            Attributes.Set(Alice, 7u, 5);
            Attributes.Add(Alice, 7u, 5);
            Assert.False(Attributes.TrySet(Alice, GameAttribute.Stamina, 5, out _));
            Assert.False(Attributes.TryAdd(Alice, GameAttribute.Stamina, 5, out _));
        }, Kept);
        Assert.Equal(" | 0", Kept());
        Backend.AssertRetiredSaid(old, "Combat.SetInvulnerable", "Combat.RaiseMaxHealth", "Combat.SetMaxHealth", "Combat.Shelter",
            "PlayerHostility.SetGroup", "PlayerHostility.SetHostile", "Combat.AddHealingReceived", "Attributes.Set", "Attributes.Add",
            "Attributes.TrySet", "Attributes.TryAdd");
    }

    // With no mod on the thread a release goes to Kiln's own owner (0): a gone mod's timer must not end Kiln's holds.
    [Fact]
    public void A_late_release_ends_nothing_of_Kilns()
    {
        LateCalls.LateCall(New("late-release"), () =>
        {
            Combat.SetInvulnerable(Alice, false);
            Assert.Equal(MaxHealthRefusal.ModUnloaded, Combat.ReleaseMaxHealth(Vukah).Refusal);
            PlayerHostility.ClearGroup(Alice);
            PlayerHostility.SetHostile(1, 2, hostile: false);
            PlayerHostility.Clear();
        }, Made, LateCallShapes.NullUnderFlow);
        Assert.Equal("", Made());
    }

    [Fact]
    public void A_live_mods_holds_with_no_mod_on_the_thread_are_its_own_and_go_with_it()
    {
        var mod = New("own-state");
        // the mod's own code: a copy of this assembly in a load context that is the mod's, with no mod on the thread
        var context = new AssemblyLoadContext("own state code", isCollectible: true);
        var copy = context.LoadFromAssemblyPath(typeof(OwnCombatState).Assembly.Location);
        ModContext.Remember(copy, mod);
        var group = (int)copy.GetType(typeof(OwnCombatState).FullName!, throwOnError: true)!
            .GetMethod(nameof(OwnCombatState.Hold))!.Invoke(null, null)!;
        Assert.Equal(7, group);  // its own group reads back
        Assert.Equal(1, HealingReceivedRuntime.Count);
        Assert.Equal("god 37632 1 1; raise 37632 5000; raise 37632 5001; shelter 37632 1; group 37632 1 1; hostile 37632 1 2 1", Made());
        lock (Calls) Calls.Clear();
        mod.Retire();
        Assert.Equal(0, HealingReceivedRuntime.Count);
        Assert.Contains("combat release 37632", Made());
        Assert.Contains("shelter release 37632", Made());
        Assert.Contains("hostility clear 37632", Made());
    }
}

public static class OwnCombatState
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int Hold()
    {
        var alice = new EntityId(1);
        Combat.SetInvulnerable(alice);
        Combat.RaiseMaxHealth(new EntityId(5000), 500);
        Combat.SetMaxHealth(new EntityId(5001), 400);
        Combat.Shelter(alice);
        PlayerHostility.SetGroup(alice, 1);
        PlayerHostility.SetHostile(1, 2);
        Combat.AddHealingReceived(alice, 0.5);
        return PlayerHostility.GroupOf(alice);
    }
}
