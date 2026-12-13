// SPDX-License-Identifier: MIT
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Xunit;

namespace Kiln.Contract.Tests;

public sealed unsafe class NativeOfferReadinessTests : FakeTableTest
{
    [StructLayout(LayoutKind.Sequential)]
    private struct GameplayTable
    {
        public GameplayNative.Table Table;
        public nint EntityFilter, SpawnReplace, SpawnReplaceClear;
        public delegate* unmanaged[Cdecl]<ulong, uint, uint, void*, uint, uint, int> ComponentChange;
    }

    private readonly ServerPhase _previous = Lifecycle.Phase;

    public NativeOfferReadinessTests()
    {
        Lifecycle.Phase = ServerPhase.Running;
        Swap(typeof(Offers), "_world", new NativeOfferWorld());
        Swap(typeof(Gameplay), "_listening", 0);
        var gameplay = Alloc<GameplayTable>();
        gameplay->Table.Header = new ServiceHeader { Size = (uint)sizeof(GameplayTable), Version = 1 };
        gameplay->Table.Status = &Status;
        gameplay->Table.Subscribe = &RefuseSubscription;
        gameplay->ComponentChange = &Change;
        Serve("kiln.gameplay", &gameplay->Table, typeof(GameplayNative), "_table");
    }

    public override void Dispose()
    {
        Lifecycle.Phase = _previous;
        base.Dispose();
    }

    private void PublishWorld()
    {
        var world = Alloc<WorldNative.Table>();
        world->Header = new ServiceHeader { Size = (uint)sizeof(WorldNative.Table), Version = WorldNative.Version };
        world->GetPosition = &Position;
        world->Exists = &Exists;
        world->Component = &Component;
        Backend.Tables[WorldNative.Name] = (nint)world;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int RefuseSubscription(ulong owner, uint mask, delegate* unmanaged[Cdecl]<GameplayNative.Event*, void*, uint> fn,
        void* user, ulong* handle) => 3;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Status(GameplayNative.Status* status) { status->Intercept = 1; return 0; }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Position(uint entity, WorldNative.Vec3* result) { *result = default; return 0; }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static byte Exists(uint entity) => 1;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void* Component(uint entity, uint hash, uint* size) => null;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Change(ulong owner, uint entity, uint hash, void* data, uint size, uint op) => 0;

    [Fact]
    public void Offers_require_a_listener_even_when_interception_is_available()
    {
        PublishWorld();
        Assert.False(Offers.Available);
        Assert.False(Offers.TryAdd(new EntityId(2048), null, OfferVerbs.Open, _ => { }, out var why));
        Assert.Contains("interaction events", why);
        Swap(typeof(Gameplay), "_listening", 1);
        Assert.True(Offers.Available);
    }

    [Fact]
    public void Offers_recover_when_the_world_table_arrives_after_the_first_probe()
    {
        Swap(typeof(Gameplay), "_listening", 1);
        Assert.False(Offers.Available);
        PublishWorld();
        Assert.True(Offers.Available);
    }
}
