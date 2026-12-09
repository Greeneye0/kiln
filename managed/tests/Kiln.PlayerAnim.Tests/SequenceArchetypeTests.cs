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
    private static uint _locoIdle, _locoMoving;
    private static int _captureFailOnce;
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
            ResetState();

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

    [Fact]
    public void Sequence_retries_next_tick_when_capture_is_transiently_unreadable_during_layout_move()
    {
        using var kiln = new KilnHarness();
        var mod = kiln.Load<ProbeMod>(new ModManifest("seq-retry"));
        kiln.Boot();
        var statesTable = typeof(PlayerAnimStates).GetField("_table", BindingFlags.Static | BindingFlags.NonPublic)!;
        var previousTable = statesTable.GetValue(null);
        Native.Table table = default;
        var tables = InstallNativeTable(kiln, &table);
        try
        {
            ResetState();

            var actor = new EntityId(16);
            var req = kiln.As(mod, () => ActorAnimations.Play(actor, "saddle-pose"));
            Assert.True(req.Ok, req.Reason);

            kiln.Step();
            kiln.Step();
            Assert.Equal(AnimationPlaybackStatus.Playing, req.Lease!.Status);

            // Archetype moves while Capture transiently returns Unreadable (103): layer must survive and stay Playing.
            _layout++;
            _captureFailOnce = 103;
            kiln.Step();
            Assert.Equal(0, _captureFailOnce);
            Assert.Equal(AnimationPlaybackStatus.Playing, req.Lease!.Status);

            // Next tick refreshes the layout and keeps playing cleanly.
            kiln.Step();
            Assert.Equal(AnimationPlaybackStatus.Playing, req.Lease!.Status);

            // Release while another layout move hits transient Unreadable (103): must retry next tick and stop cleanly.
            kiln.As(mod, () => Assert.True(ActorAnimations.Release(req.Lease!)));
            _layout++;
            _captureFailOnce = 103;
            kiln.Step();
            Assert.Equal(0, _captureFailOnce);
            Assert.Equal(0u, _stopCalls);
            Assert.NotEqual(0u, _activeAsset);

            kiln.Step();
            Assert.Equal(1u, _stopCalls);
            Assert.Equal(0u, _activeAsset);
        }
        finally
        {
            tables.Remove(Native.Service);
            statesTable.SetValue(null, previousTable);
        }
    }

    [Fact]
    public void Locomotion_retries_next_tick_when_capture_is_transiently_unreadable_during_layout_move()
    {
        using var kiln = new KilnHarness();
        var mod = kiln.Load<ProbeMod>(new ModManifest("loco-retry"));
        kiln.Boot();
        var statesTable = typeof(PlayerAnimStates).GetField("_table", BindingFlags.Static | BindingFlags.NonPublic)!;
        var previousTable = statesTable.GetValue(null);
        Native.Table table = default;
        var tables = InstallNativeTable(kiln, &table);
        try
        {
            ResetState();
            _locoIdle = 0x1490bed7;
            _locoMoving = 0x1a8dbbbb;

            var actor = new EntityId(16);
            var req = kiln.As(mod, () => ActorAnimations.OverrideLocomotionStates(actor, 0x28689701, 0x25369c6d));
            Assert.True(req.Ok, req.Reason);

            kiln.Step();
            Assert.Equal(AnimationPlaybackStatus.Playing, req.Lease!.Status);
            Assert.Equal(0x28689701u, _locoIdle);
            Assert.Equal(0x25369c6du, _locoMoving);

            // Archetype moves while Capture transiently returns Unreadable (103): locomotion layer must survive.
            _layout++;
            _captureFailOnce = 103;
            kiln.Step();
            Assert.Equal(0, _captureFailOnce);
            Assert.Equal(AnimationPlaybackStatus.Playing, req.Lease!.Status);

            // Next tick refreshes layout; release then restores original locomotion values cleanly.
            kiln.Step();
            Assert.Equal(AnimationPlaybackStatus.Playing, req.Lease!.Status);

            kiln.As(mod, () => Assert.True(ActorAnimations.Release(req.Lease!)));
            _layout++;
            _captureFailOnce = 103;
            kiln.Step();
            Assert.Equal(0, _captureFailOnce);
            Assert.Equal(0x28689701u, _locoIdle);

            kiln.Step();
            Assert.Equal(0x1490bed7u, _locoIdle);
            Assert.Equal(0x1a8dbbbbu, _locoMoving);
        }
        finally
        {
            tables.Remove(Native.Service);
            statesTable.SetValue(null, previousTable);
        }
    }

    private static void ResetState()
    {
        _layout = 1;
        _generation = 1;
        _activeAsset = 0;
        _stopCalls = 0;
        _startCalls = 0;
        _nextCall = 0;
        _locoIdle = 0;
        _locoMoving = 0;
        _captureFailOnce = 0;
        _activeTicket = default;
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
        if (_captureFailOnce != 0)
        {
            var rc = _captureFailOnce;
            _captureFailOnce = 0;
            return rc;
        }
        *target = new(actor, _generation, _session, _layout, 1);
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Locomotion(Native.Target* target, uint* idle, uint* move, uint* newIdle, uint* newMove)
    {
        if (target->Layout != _layout || target->Generation != _generation) return 101;
        if (idle != null) *idle = _locoIdle;
        if (move != null) *move = _locoMoving;
        if (newIdle != null) _locoIdle = *newIdle;
        if (newMove != null) _locoMoving = *newMove;
        return 0;
    }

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
