// SPDX-License-Identifier: MIT
// The production listener queues a bounded, Kiln-only warm-up on first combat interest.
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Xunit;

namespace Kiln.Contract.Tests;

public sealed class CombatWarmupTests : FakeTableTest
{
    private static nint _listener;
    private static int _filterPushes;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe int FakeHoldFilter(uint* ids, uint count, uint interest)
    {
        _filterPushes++;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe int FakeSetListener(delegate* unmanaged[Cdecl]<CombatNative.Event*, uint, void*, uint> fn, void* user)
    {
        _listener = (nint)fn;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe int FakeStatus(CombatNative.Status* s)
    {
        s->Health = s->Hits = s->Deaths = 1;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeRelease(ulong owner) => 0;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static byte FakeInvulnerable(uint e) => 0;

    private static unsafe uint InvokeEmptyBatch() =>
        ((delegate* unmanaged[Cdecl]<CombatNative.Event*, uint, void*, uint>)_listener)(null, 0, null);

    private sealed class GenericSubscriber<T>
    {
        public int Calls;
        public void OnDeath(EntityDeathEvent _) => Calls++;
    }

    public unsafe CombatWarmupTests()
    {
        _listener = 0;
        var t = Alloc<CombatNative.TableV3>();
        t->V2.V1.Header = new ServiceHeader { Size = (uint)sizeof(CombatNative.TableV3), Version = 1 };
        t->V2.V1.SetListener = &FakeSetListener;
        t->V2.V1.GetStatus = &FakeStatus;
        t->V2.V1.ReleaseOwner = &FakeRelease;
        t->V2.V1.Invulnerable = &FakeInvulnerable;
        t->HoldFilter = &FakeHoldFilter;  // a new subscription pushes its filter once the v3 table is bound
        Swap(typeof(Combat), "_listening", 0);
        Serve("kiln.combat", (CombatNative.Table*)t, typeof(CombatNative), "_t");
        CombatListenerWarmup.ResetForTest();
    }

    public override void Dispose()
    {
        CombatListenerWarmup.ResetForTest();
        Mod.Retire();
        base.Dispose();
    }

    [Fact]
    public void No_combat_interest_does_not_queue_any_background_work()
    {
        Assert.True(Combat.EnsureListener());
        Assert.Equal(0u, InvokeEmptyBatch());
        Assert.Null(CombatListenerWarmup.Started);
    }

    [Fact]
    public void WarmCore_prepares_listener_path_and_event_constructors_cleanly()
    {
        var methods = CombatListenerWarmup.Targets().ToArray();
        Assert.Contains(methods, m => m.DeclaringType == typeof(Combat) && m.Name == "Dispatch");
        Assert.Contains(methods, m => m.DeclaringType == typeof(EntityDeathEvent) && m.IsConstructor);
        Assert.Contains(methods, m => m.DeclaringType == typeof(EntityDropsEvent) && m.IsConstructor);
        Assert.Contains(methods, m => m.DeclaringType == typeof(Events) && m.Name == nameof(Events.Post));
        Assert.All(methods, m =>
        {
            Assert.True(m.DeclaringType == typeof(Events) || m.DeclaringType!.Assembly == typeof(Combat).Assembly);
            Assert.False(m.ContainsGenericParameters);
            Assert.NotEqual(".cctor", m.Name);
        });
        Assert.Equal((methods.Length, 0), CombatListenerWarmup.WarmCore());
    }

    [Fact]
    public async Task First_interest_prepares_only_Kiln_once_even_when_handlers_retire()
    {
        var targets = CombatListenerWarmup.Targets().ToArray();
        var generic = new GenericSubscriber<int>();
        var subscriptions = Enumerable.Range(0, 40).Select(_ => Events.On<EntityDeathEvent>(generic.OnDeath)).ToArray();
        var inherited = 0;
        var ambient = new AsyncLocal<object?>(change =>
        {
            if (change.ThreadContextChanged && change.CurrentValue != null) Interlocked.Increment(ref inherited);
        });
        try
        {
            Assert.True(Combat.EnsureListener());
            Assert.Null(CombatListenerWarmup.Started);
            ambient.Value = new object();
            Assert.NotEqual(0u, InvokeEmptyBatch());
        }
        finally
        {
            ambient.Value = null;
            foreach (var subscription in subscriptions) subscription.Dispose();
        }

        var task = CombatListenerWarmup.Started;
        Assert.NotNull(task);
        Assert.Equal((targets.Length, 0), await task);
        Assert.Equal(0, inherited);
        Assert.Equal(0, generic.Calls);
        var pushed = _filterPushes;
        using var replacement = Events.On<EntityDeathEvent>(_ => generic.Calls++);
        Assert.True(_filterPushes > pushed);
        Assert.NotEqual(0u, InvokeEmptyBatch());
        Assert.Same(task, CombatListenerWarmup.Started);
        Assert.Equal(0, generic.Calls);
    }
}
