// SPDX-License-Identifier: MIT
using System.Buffers.Binary;
using System.Reflection;
using System.Runtime.InteropServices;
using Xunit;

namespace Kiln.Blocks.Tests;

/// <summary>kiln.AimPoint (0.2.0-dev.32.37) as the core calls it: Kiln's own sync native, registered with no mod, through the
/// managed dispatcher (a static function and an id, on another thread), with the four variables a program passes. The cache it
/// reads is put in by hand; the rays are the lab's (mods/tests/aim-effects-test).</summary>
[Collection("raw gates")]
public sealed unsafe class AimNativeDispatchTests : IDisposable
{
    static readonly delegate* unmanaged[Cdecl]<AbilitiesNative.NativeCall*, void*, void> SyncDispatch =
        (delegate* unmanaged[Cdecl]<AbilitiesNative.NativeCall*, void*, void>)typeof(AbilitiesDispatch)
            .GetMethod("SyncDispatch", BindingFlags.NonPublic | BindingFlags.Static)!.MethodHandle.GetFunctionPointer();

    private long _now = 50_000;

    public AimNativeDispatchTests()
    {
        AimCache.Reset();
        AimCache.Clock = () => _now;
    }

    public void Dispose()
    {
        AimCache.Clock = null;
        AimCache.Reset();
    }

    // entity (ecs.EntityId), range (float32, or not connected), point (WorldTransform), position (float3, or not connected)
    sealed class Call : IDisposable
    {
        private readonly ImpactReflection _types = new();
        public readonly AbilitiesNative.NativeCall* C;
        readonly uint* _args;
        readonly byte* _layout, _data;
        static readonly (uint Type, ushort Size, ushort Offset)[] Vars =
            [(0x737c8f86, 4, 0), (0xe89f7410, 4, 16), (0x9493a8c5, 56, 32), (0x3d1f8582, 12, 96)];

        public Call(uint entity, float? range, bool position)
        {
            _args = (uint*)NativeMemory.AllocZeroed(4 * sizeof(uint));
            _args[0] = 0xFFFF0000;
            _args[1] = range is null ? 0 : 0xFFFF0001;
            _args[2] = 0xFFFF0002;
            _args[3] = position ? 0xFFFF0003 : 0;
            _layout = (byte*)NativeMemory.AllocZeroed(24 * 4);
            for (var i = 0; i < Vars.Length; i++)
            {
                *(uint*)(_layout + 24 * i + 8) = Vars[i].Type;
                *(ushort*)(_layout + 24 * i + 12) = Vars[i].Size;
                *(ushort*)(_layout + 24 * i + 14) = Vars[i].Offset;
            }
            _data = (byte*)NativeMemory.AllocZeroed(112);
            *(uint*)_data = entity;
            if (range is { } r) *(float*)(_data + 16) = r;
            *(long*)(_data + 32) = 0x1234;  // a fallback place the native must not touch when it answers 0
            C = (AbilitiesNative.NativeCall*)NativeMemory.AllocZeroed((nuint)sizeof(AbilitiesNative.NativeCall));
            C->Size = (uint)sizeof(AbilitiesNative.NativeCall);
            C->Argc = 4;
            C->Args = _args;
            C->Layout = _layout;
            C->LayoutCount = 4;
            C->Data = _data;
            C->DataSize = 112;
            C->OutError = 0xFF;
        }

        public ReadOnlySpan<byte> Point => new(_data + 32, 56);
        public ReadOnlySpan<byte> Position => new(_data + 96, 12);

        public void Dispose()
        {
            NativeMemory.Free(C);
            NativeMemory.Free(_data);
            NativeMemory.Free(_layout);
            NativeMemory.Free(_args);
            _types.Dispose();
        }
    }

    static void Run(Call call, long id)
    {
        var t = new Thread(() => SyncDispatch(call.C, (void*)id));
        t.Start();
        t.Join();
    }

    private AimEntry Entry(WorldPosition? surface, double distance) =>
        new(_now, 1, new WorldPosition(0, 1.5, 0), 0, 50, surface, distance, new Dictionary<float, WorldPosition?>());

    [Fact]
    public void A_known_aim_is_written_and_answers_1()
    {
        var e = AbilitiesDispatch.AddSync(AimCache.NativeName, AimCache.Call, null);
        try
        {
            AimCache.Put(7, Entry(new WorldPosition(3, 0.5, 4), 5));
            using var call = new Call(7, 30, position: true);
            Run(call, e.Id);
            Assert.Equal(0, call.C->OutError);
            Assert.Equal(1, call.C->OutValue);
            Assert.Equal((long)(3 * 4294967296.0), BinaryPrimitives.ReadInt64LittleEndian(call.Point));
            Assert.Equal((long)(0.5 * 4294967296.0), BinaryPrimitives.ReadInt64LittleEndian(call.Point[8..]));
            Assert.Equal(1f, BinaryPrimitives.ReadSingleLittleEndian(call.Point[40..]));  // scale
            Assert.Equal(4f, BinaryPrimitives.ReadSingleLittleEndian(call.Position[8..]));
            Assert.Contains(30f, AimCache.WantedRanges);  // the call keeps its range cast from now on
        }
        finally { AbilitiesDispatch.RemoveSync(e); }
    }

    [Fact]
    public void ZoneGround_requires_a_live_world_and_exact_precomputed_floor_and_writes_both_results_together()
    {
        var e = AbilitiesDispatch.AddSync(ZoneGround.NativeName, ZoneGround.Call, null);
        var phase = Lifecycle.Phase;
        try
        {
            Lifecycle.Phase = ServerPhase.Running;
            var player = new Player { Entity = new(7), State = PlayerState.InGame, JoinedStep = 1 };
            AimCache.Put(7, Entry(new WorldPosition(6, 18, 9), 20) with
            {
                Zone = new ZoneGround(Lifecycle.ServerSession, player, new Dictionary<float, ZoneGround.Anchor>
                {
                    [30] = new(new(6, 18, 9), new(6, 3, 9)),
                }),
            });
            using (var placed = new Call(7, 30, position: true))
            {
                Run(placed, e.Id);
                Assert.Equal((0, 1), (placed.C->OutError, placed.C->OutValue));
                Assert.Equal(3L << 32, BinaryPrimitives.ReadInt64LittleEndian(placed.Point[8..]));
                Assert.Equal(3f, BinaryPrimitives.ReadSingleLittleEndian(placed.Position[4..]));
            }
            void Refused(uint who, float range, bool position = true)
            {
                using var call = new Call(who, range, position);
                Run(call, e.Id);
                Assert.Equal((0, 0), (call.C->OutError, call.C->OutValue));
                Assert.Equal(0x1234, BinaryPrimitives.ReadInt64LittleEndian(call.Point));
                Assert.Equal(0f, BinaryPrimitives.ReadSingleLittleEndian(call.Position[4..]));
            }
            Refused(8, 30);
            Refused(7, 29.9f);
            Refused(7, float.NaN);
            Refused(7, 30, position: false);
            Lifecycle.Phase = ServerPhase.Stopping;
            Refused(7, 30);
        }
        finally
        {
            Lifecycle.Phase = phase;
            AbilitiesDispatch.RemoveSync(e);
        }
    }

    [Fact]
    public void No_aim_answers_0_and_leaves_the_place_as_it_was()
    {
        var e = AbilitiesDispatch.AddSync(AimCache.NativeName, AimCache.Call, null);
        try
        {
            using (var call = new Call(8, null, position: false))   // no entry; the range not connected (50)
            {
                Run(call, e.Id);
                Assert.Equal((0, 0), (call.C->OutError, call.C->OutValue));
                Assert.Equal(0x1234, BinaryPrimitives.ReadInt64LittleEndian(call.Point));
                Assert.Contains(AimCache.DefaultRange, AimCache.WantedRanges);
                Assert.True(AimCache.Demand);  // the first call starts the cache
            }
            AimCache.Put(9, Entry(new WorldPosition(30, 0, 0), 30));
            using (var call = new Call(9, 10, position: true))      // the surface is beyond a 10 m reach, whose ground was not cast
            {
                Run(call, e.Id);
                Assert.Equal(0, call.C->OutValue);
            }
            _now += AimCache.MaxAgeMs + 1;
            using (var call = new Call(9, 50, position: true))      // too old
            {
                Run(call, e.Id);
                Assert.Equal(0, call.C->OutValue);
            }
        }
        finally { AbilitiesDispatch.RemoveSync(e); }
    }
}
