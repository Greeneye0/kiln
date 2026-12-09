// SPDX-License-Identifier: MIT
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Xunit;

namespace Kiln.Contract.Tests;

public sealed unsafe class TamingLayoutMappingTests : ManagedReflectionTest
{
    public TamingLayoutMappingTests()
    {
        Primitive("byte", 1, GameTypeKind.U8);
        Primitive("uint", 4, GameTypeKind.U32);
        Primitive("ulong", 8, GameTypeKind.U64);
        Primitive("sint", 8, GameTypeKind.S64);
        StructType("time", 8, ("value", "sint", 0));
        StructType("entity", 4, ("id", "uint", 0));
        var service = Alloc<ServiceHeader>();
        *service = new ServiceHeader { Size = (uint)sizeof(ServiceHeader), Version = 1 };
        Backend.Tables["kiln.creatures"] = (nint)service;
        Swap(typeof(NativeTamingRuntime), "Available", (Func<bool>)(() => true));
    }

    private static void Shapes(string? lost = null)
    {
        StructType("keen::ecs::DynamicWildlife", 32,
            ("state", "byte", 3), ("foodBaitEntityId", "entity", 16),
            (lost == "dynamic" ? "gone" : "tamingProgress", "byte", 30));
        StructType("host", 16, (lost == "actor" ? "gone" : "value", "ulong", 0), ("type", "byte", 8));
        StructType("trigger", 24, ("interactionHostId", "host", 8));
        StructType("action", 24, ("triggerContext", "trigger", 0));
        StructType("keen::ecs::Actor", 40, ("currentAction", "action", 8));
        StructType("accept", 8, (lost == "offer" ? "gone" : "guestId", "entity", 4));
        StructType("keen::ecs::InteractionOfferRuntime", 32, ("lastAcceptTime", "time", 8), ("lastAcceptData", "accept", 16));
    }

    private void On()
    {
        Backend.Features.UnionWith(["taming.native", "taming.native_flow", "taming.steps", "items.fuel"]);
        TamingCaps.Rows.Ensure();
    }

    [Fact]
    public void Taming_reads_the_named_offsets_and_size_once()
    {
        Shapes();
        Assert.Equal(32, NativeTamingRuntime.DynamicSize);
        Assert.Equal(3, NativeTamingRuntime.State);
        Assert.Equal(16, NativeTamingRuntime.Bait);
        Assert.Equal(30, NativeTamingRuntime.Progress);
        Assert.Equal(40, NativeTamingRuntime.ActorSize);
        Assert.Equal(16, NativeTamingRuntime.ActorHost);
        Assert.Equal(24, NativeTamingRuntime.ActorHostType);
        Assert.Equal(32, NativeTamingRuntime.OfferSize);
        Assert.Equal(8, NativeTamingRuntime.OfferAcceptTime);
        Assert.Equal(20, NativeTamingRuntime.OfferGuest);
        var lookups = Lookups;
        _ = NativeTamingRuntime.State;
        _ = NativeTamingRuntime.ActorHost;
        _ = NativeTamingRuntime.OfferGuest;
        Assert.Equal(lookups, Lookups);
    }

    [Theory]
    [InlineData("dynamic", "taming.native", "tamingProgress")]
    [InlineData("actor", "taming.native_observe", "interactionHostId.value")]
    [InlineData("offer", "taming.native_observe", "lastAcceptData.guestId")]
    public void A_lost_layout_holds_exactly_its_readers(string lost, string held, string member)
    {
        Shapes(lost);
        On();
        Assert.False(Capabilities.Is(held));
        Assert.Contains(member, Capabilities.Why(held));
        Assert.Equal(lost != "dynamic", Capabilities.Is("taming.native"));
        Assert.False(Capabilities.Is("taming.native_observe"));
        Assert.True(Capabilities.Is("taming.native_flow"));
        Assert.True(Capabilities.Is("items.fuel"));
        Assert.True(Capabilities.Is("kiln.taming"));
    }

    [Fact]
    public void A_native_probe_failure_keeps_its_own_reason_before_layout_checks()
    {
        Capabilities.Report("taming.native", CapabilityState.Unavailable, CapabilityReason.SymbolMissing, "original native probe failed");
        Backend.Features.Add("taming.native_flow");
        TamingCaps.Rows.Ensure();
        Assert.Equal("original native probe failed", Capabilities.Get("taming.native").ReasonText);
    }
}

public sealed unsafe class ImpactLayoutMappingTests : ManagedReflectionTest
{
    private static void Shape(bool lost = false)
    {
        Primitive("ushort", 2, GameTypeKind.U16);
        Primitive("uint", 4, GameTypeKind.U32);
        StructType("hash", 4, ("value", "uint", 0));
        StructType("keen::ImpactVariable", 28, ("size", "ushort", 8),
            (lost ? "gone" : "offsetInBytes", "ushort", 10), ("type", "hash", 16));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Impact_variable_reads_follow_the_named_layout_and_refuse_a_lost_field(bool lost)
    {
        Shape(lost);
        var variables = stackalloc byte[56];
        new Span<byte>(variables, 56).Clear();
        *(ushort*)(variables + 28 + 8) = 4;
        *(ushort*)(variables + 28 + 10) = 4;
        *(uint*)(variables + 28 + 16) = 123;
        var data = stackalloc byte[12];
        new Span<byte>(data, 12).Clear();
        *(uint*)(data + 4) = 987;
        uint arg = 0xffff0001;
        var record = new AbilitiesNative.NativeCall { Args = &arg, Argc = 1, Layout = variables, LayoutCount = 2, Data = data, DataSize = 12 };
        var call = new NativeCall(&record, null, true);
        if (lost) Assert.True(call.BytesCore(0).IsEmpty);
        else Assert.Equal(987u, BitConverter.ToUInt32(call.BytesCore(0)));
        // The type read has its own probe: losing offsetInBytes must not hold this independent read.
        Assert.Equal(123u, call.VariableType(0));
        var lookups = Lookups;
        _ = call.BytesCore(0);
        _ = call.VariableType(0);
        Assert.Equal(lookups, Lookups);
        Assert.Equal(arg, call.Raw(0));
    }

    // An ability's native callback reads its arguments at every event: the layout is resolved once per backend, and a
    // translated read (layout lookup, bounds check, span) allocates nothing.
    [Fact]
    public void The_layout_is_resolved_once_and_a_translated_read_allocates_nothing()
    {
        Shape();
        var variables = stackalloc byte[56];
        new Span<byte>(variables, 56).Clear();
        *(ushort*)(variables + 28 + 8) = 4;
        *(ushort*)(variables + 28 + 10) = 4;
        *(uint*)(variables + 28 + 16) = 123;
        var data = stackalloc byte[12];
        new Span<byte>(data, 12).Clear();
        *(uint*)(data + 4) = 987;
        uint arg = 0xffff0001;
        var record = new AbilitiesNative.NativeCall { Args = &arg, Argc = 1, Layout = variables, LayoutCount = 2, Data = data, DataSize = 12 };
        var call = new NativeCall(&record, null, true);
        Assert.Equal(987u, call.GetU32(0));  // warm-up
        Assert.Equal(123u, call.VariableType(0));
        Assert.Same(ImpactVariableLayout.Data.Get(), ImpactVariableLayout.Data.Get());
        Assert.Same(ImpactVariableLayout.Type.Get(), ImpactVariableLayout.Type.Get());
        var lookups = Lookups;
        uint sum = 0;
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 1_000; i++) sum += call.GetU32(0) + call.VariableType(0);
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
        Assert.Equal(1_000u * (987u + 123u), sum);
        Assert.Equal(lookups, Lookups);
    }
}

public sealed unsafe class OfferLayoutMappingTests : ManagedReflectionTest
{
    private static byte* _bytes;
    [StructLayout(LayoutKind.Sequential)]
    private struct World
    {
        public ServiceHeader Header;
        public fixed ulong Prefix[13];
        public delegate* unmanaged[Cdecl]<uint, uint, uint*, void*> Component;
        public nint Exists, Transform, Position;
    }
    public OfferLayoutMappingTests()
    {
        _bytes = (byte*)NativeMemory.AllocZeroed(32);
        *(uint*)(_bytes + 4) = 456;
        *(uint*)(_bytes + 20) = 123;
        var world = Alloc<World>();
        world->Header = new ServiceHeader { Size = (uint)sizeof(World), Version = 1 };
        world->Component = &Component;
        Backend.Tables["kiln.world"] = (nint)world;
    }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void* Component(uint entity, uint hash, uint* size) { *size = 32; return _bytes; }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Offer_identity_reads_follow_names_and_a_lost_name_refuses_only_offers(bool lost)
    {
        Primitive("uint", 4, GameTypeKind.U32);
        StructType("hash", 4, ("value", "uint", 0));
        StructType("keen::ecs::InteractionOfferRuntime", 32, ("defaultSequence", "hash", 20),
            (lost ? "gone" : "defaultVerbId", "hash", 4));
        var world = new NativeOfferWorld();
        if (lost) Assert.Null(world.ReadRuntime(1));
        else Assert.Equal((123u, 456u), world.ReadRuntime(1));
        var lookups = Lookups;
        _ = world.ReadRuntime(1);
        Assert.Equal(lookups, Lookups);
        Assert.True(world.Has(1, 0));
    }
}
