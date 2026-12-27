// SPDX-License-Identifier: MIT
// CombatListenerWarmup: prepares Kiln.Combat's managed listener dispatch path, event constructors, Events.Post and
// subscribed combat handler delegates off the tick thread once the listener starts, without invoking any handler.
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Xunit;

namespace Kiln.Contract.Tests;

public sealed class CombatWarmupTests : FakeTableTest
{
    private static nint _listener;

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
    public void WarmCore_prepares_listener_path_and_event_constructors_cleanly()
    {
        var (prepared, failed) = CombatListenerWarmup.WarmCore();
        Assert.True(prepared >= 40, $"expected >= 40 prepared methods, got {prepared}");
        Assert.Equal(0, failed);
    }

    [Fact]
    public void WarmHandlers_prepares_subscribed_delegates_without_invoking_them()
    {
        var lambdaCalls = 0;
        var generic = new GenericSubscriber<int>();
        using var sub1 = Events.On<EntityDeathEvent>(_ => lambdaCalls++);
        using var sub2 = Events.On<EntityDeathEvent>(generic.OnDeath);
        using var sub3 = Events.On<EntityDropsEvent>(_ => lambdaCalls++);

        var (prepared, failed) = CombatListenerWarmup.WarmHandlers();
        Assert.True(prepared >= 4, $"expected >= 4 prepared handler/invoker methods, got {prepared}");
        Assert.Equal(0, failed);
        Assert.Equal(0, lambdaCalls);
        Assert.Equal(0, generic.Calls);
    }

    [Fact]
    public async Task EnsureListener_and_first_active_step_start_warmups_once()
    {
        var calls = 0;
        using var sub = Events.On<EntityDeathEvent>(_ => calls++);
        Assert.Null(CombatListenerWarmup.Started);
        Assert.Null(CombatListenerWarmup.HandlersStarted);

        Assert.True(Combat.EnsureListener());
        var coreTask = CombatListenerWarmup.Started;
        Assert.NotNull(coreTask);
        await coreTask;

        // First OnEvents batch with active interest kicks off handler warm-up once.
        var interest = InvokeEmptyBatch();
        Assert.NotEqual(0u, interest);
        var handlersTask = CombatListenerWarmup.HandlersStarted;
        Assert.NotNull(handlersTask);
        await handlersTask;

        // Calling again keeps the exact same tasks and never invokes subscribed handlers.
        CombatListenerWarmup.StartOnce();
        InvokeEmptyBatch();
        Assert.Same(coreTask, CombatListenerWarmup.Started);
        Assert.Same(handlersTask, CombatListenerWarmup.HandlersStarted);
        Assert.Equal(0, calls);
    }
}
