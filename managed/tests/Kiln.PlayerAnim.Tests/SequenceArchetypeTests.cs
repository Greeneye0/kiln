// SPDX-License-Identifier: MIT
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Kiln.TestKit;
using Xunit;
using Native = Kiln.PlayerAnimNative;

namespace Kiln.PlayerAnimTests;

public sealed unsafe class SequenceArchetypeTests
{
    private static ulong _session;
    private static ulong _layout;
    private static uint _generation, _activeAsset, _stopCalls, _startCalls, _nextCall;
    private static Native.Ticket _activeTicket;

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void Released_sequence_stops_across_same_spawn_archetype_move_and_never_touches_reborn_entity(bool moveArchetype, bool recycleOnStop)
    {
        using var kiln = new KilnHarness();
        var mod = kiln.Load<ProbeMod>(new ModManifest("seq-archetype"));
        kiln.Boot();
        var statesTable = typeof(PlayerAnimStates).GetField("_table", BindingFlags.Static | BindingFlags.NonPublic)!;
        var previousTable = statesTable.GetValue(null);
        Native.Table table = default;
        var tables = InstallNativeTable(kiln, &table);
        try
        {
            _layout = 1;
            _generation = 1;
            _activeAsset = 0;
            _stopCalls = 0;
            _startCalls = 0;
            _nextCall = 0;
            _activeTicket = default;

            var actor = new EntityId(16);
            var req = kiln.As(mod, () => ActorAnimations.Play(actor, "saddle-pose"));
            Assert.True(req.Ok, req.Reason);

            // Step 1: starts the sequence; Step 2: observes it active and marks Playing.
            kiln.Step();
            Assert.Equal(1u, _startCalls);
            Assert.NotEqual(0u, _activeAsset);
            kiln.Step();
            Assert.Equal(AnimationPlaybackStatus.Playing, req.Lease!.Status);

            // Simulate EntityAttachment removal moving the player to a new ECS archetype layout on dismount.
            kiln.As(mod, () => Assert.True(ActorAnimations.Release(req.Lease!)));
            if (moveArchetype) _layout++;
            if (recycleOnStop) _generation++;
            kiln.Step();

            if (recycleOnStop)
            {
                Assert.Equal(0u, _stopCalls);
                Assert.NotEqual(0u, _activeAsset);
            }
            else
            {
                Assert.Equal(1u, _stopCalls);
                Assert.Equal(0u, _activeAsset);
            }
        }
        finally
        {
            tables.Remove(Native.Service);
            statesTable.SetValue(null, previousTable);
        }
    }

    private static Dictionary<string, nint> InstallNativeTable(KilnHarness kiln, Native.Table* table)
    {
        var pool = typeof(KilnHarness).GetProperty("TaskPool", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(kiln)!;
        _session = (ulong)pool.GetType().GetProperty("ServerSession")!.GetValue(pool)!;
        *(uint*)table = (uint)sizeof(Native.Table);
        ((uint*)table)[1] = Native.Version;
        table->Capture = &Capture;
        table->Locomotion = &Locomotion;
        table->SequenceAsset = &SequenceAsset;
        table->SequenceFrame = &SequenceFrame;
        table->SequenceChange = &SequenceChange;
        var backend = typeof(KilnHarness).Assembly.GetType("Kiln.TestKit.KitBackend")!;
        var tables = (Dictionary<string, nint>)backend.GetField("_tables", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(backend.GetProperty("Instance")!.GetValue(null))!;
        tables.Add(Native.Service, (nint)table);
        return tables;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Capture(uint actor, Native.Target* target)
    {
        *target = new(actor, _generation, _session, _layout, 1);
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Locomotion(Native.Target* target, uint* idle, uint* move, uint* newIdle, uint* newMove) => Native.Unavailable;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int SequenceAsset(byte* guid, uint* duration)
    {
        *duration = 3600;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int SequenceFrame(Native.Target* target, Native.Frame* frame)
    {
        if (target->Layout != _layout || target->Generation != _generation) return 101;
        *frame = new Native.Frame
        {
            Active = _activeAsset != 0 ? _activeTicket : default,
            Pending = default,
            Dead = 0,
            Playing = _activeAsset != 0 ? 1u : 0u,
        };
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int SequenceChange(Native.Target* target, uint asset, Native.Ticket* expected, Native.Ticket* queued)
    {
        if (target->Layout != _layout || target->Generation != _generation) return 101;
        if (asset == 0)
        {
            if (_activeAsset == 0 || *expected != _activeTicket) return 105;
            _activeAsset = 0;
            _activeTicket = default;
            _stopCalls++;
            *queued = default;
            return 0;
        }
        _activeAsset = asset;
        _activeTicket = new(asset, ++_nextCall, 100);
        _startCalls++;
        *queued = _activeTicket;
        return 0;
    }
}
