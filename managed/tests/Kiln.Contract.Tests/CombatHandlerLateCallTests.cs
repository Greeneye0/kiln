// SPDX-License-Identifier: MIT
// 1.0 late calls of Kiln.Combat's handlers (OnDamageCalculated, OnCost, OnRegen, OnRelease): a handler of a mod that already
// unloaded is not kept, so no hit, cost or shot goes through a gone mod's code. A live mod's handler added with no mod on
// the thread goes when it unloads.
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using Kiln;
using Kiln.TestKit;
using Xunit;

namespace Kiln.Contract.Tests;

[Collection("damage")]
public sealed unsafe class CombatHandlerLateCallTests : FakeTableTest
{
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int SetDamage(delegate* unmanaged[Cdecl]<DamageNative.Hit*, void*, void> fn, void* user) => 0;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int SetRelease(delegate* unmanaged[Cdecl]<ReleaseNative.Event*, void*, void> fn, void* user) => 0;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int SetCost(delegate* unmanaged[Cdecl]<ResourcesNative.CostRead*, void*, void> fn, void* user) => 0;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int SetRegen(delegate* unmanaged[Cdecl]<ResourcesNative.RegenStep*, void*, void> fn, void* user) => 0;

    public CombatHandlerLateCallTests()
    {
        ResetAll();
        var damage = Alloc<DamageNative.Table>();
        damage->Header = new ServiceHeader { Size = (uint)sizeof(DamageNative.Table), Version = 1 };
        damage->SetDispatcher = &SetDamage;
        Serve("kiln.combat.damage", damage, typeof(DamageNative), "_t");
        var release = Alloc<ReleaseNative.Table>();
        release->Header = new ServiceHeader { Size = (uint)sizeof(ReleaseNative.Table), Version = 1 };
        release->SetDispatcher = &SetRelease;
        Serve("kiln.combat.release", release, typeof(ReleaseNative), "_t");
        var resources = Alloc<ResourcesNative.Table>();
        resources->Header = new ServiceHeader { Size = (uint)sizeof(ResourcesNative.Table), Version = 1 };
        resources->SetCostDispatcher = &SetCost;
        resources->SetRegenDispatcher = &SetRegen;
        Serve("kiln.combat.resources", resources, typeof(ResourcesNative), "_t");
        Swap(typeof(ActionSpeedState), nameof(ActionSpeedState.IsJoinedClient), (Func<bool>)(() => false));
        HostAccess.Current = null;
    }

    public override void Dispose()
    {
        ResetAll();
        base.Dispose();
    }

    private static void ResetAll()
    {
        DamageDispatch.Reset();
        ReleaseDispatch.Reset();
        CostDispatch.Handlers.Reset();
        RegenDispatch.Handlers.Reset();
    }

    private static string Kept() =>
        $"{DamageDispatch.Count} {CostDispatch.Handlers.Count} {RegenDispatch.Handlers.Count} {ReleaseDispatch.Count}";

    private static ModContext New(string id) => HostAccess.CreateContext(new ModInfo(id, id, "1.0.0", "."), 0x9100, ".");

    private static void AddAll()
    {
        Combat.OnDamageCalculated(static (ref DamageCalculation _) => { });
        Combat.OnCost(static (ref CostEvent _) => { });
        Combat.OnRegen(static (ref RegenEvent _) => { });
        Combat.OnRelease(static (ref ReleaseEvent _) => { }).Dispose();
        Combat.OnRelease(static (ref ReleaseEvent _) => { });
    }

    [Fact]
    public void Late_handlers_are_not_kept()
    {
        var old = New("late-combat");
        LateCalls.LateCall(old, AddAll, Kept);
        Assert.Equal("0 0 0 0", Kept());
        Backend.AssertRetiredSaid(old, "Combat.OnDamageCalculated", "Combat.OnCost", "Combat.OnRegen", "Combat.OnRelease");
    }

    [Fact]
    public void A_live_mods_handlers_go_when_it_unloads_also_added_with_no_mod_on_the_thread()
    {
        var mod = New("live-combat");
        // the mod's own code: a copy of this assembly in a load context that is the mod's, with no mod on the thread
        var context = new AssemblyLoadContext("own combat code", isCollectible: true);
        var copy = context.LoadFromAssemblyPath(typeof(OwnCombatHandlers).Assembly.Location);
        ModContext.Remember(copy, mod);
        var add = copy.GetType(typeof(OwnCombatHandlers).FullName!, throwOnError: true)!.GetMethod(nameof(OwnCombatHandlers.Add))!;
        add.Invoke(null, null);
        Assert.Equal("1 1 1 1", Kept());
        mod.Retire();
        Assert.Equal("0 0 0 0", Kept());
    }
}

public static class OwnCombatHandlers
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void Add()
    {
        Combat.OnDamageCalculated(static (ref DamageCalculation _) => { });
        Combat.OnCost(static (ref CostEvent _) => { });
        Combat.OnRegen(static (ref RegenEvent _) => { });
        Combat.OnRelease(static (ref ReleaseEvent _) => { });
    }
}
