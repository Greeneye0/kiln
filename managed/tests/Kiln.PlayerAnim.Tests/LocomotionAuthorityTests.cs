// SPDX-License-Identifier: MIT
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Kiln.TestKit;
using Xunit;
using Native = Kiln.PlayerAnimNative;

namespace Kiln.PlayerAnimTests;

public sealed unsafe class LocomotionAuthorityTests
{
    private static ulong _session;
    private static uint _idle, _move;

    [Fact]
    public void Revoked_gait_request_yields_before_any_mod_pre_runs()
    {
        using var kiln = new KilnHarness();
        var mod = kiln.Load<ProbeMod>(new ModManifest("gait-authority"));
        kiln.Boot();
        var statesTable = typeof(PlayerAnimStates).GetField("_table", BindingFlags.Static | BindingFlags.NonPublic)!;
        var previousTable = statesTable.GetValue(null);
        Native.Table table = default;
        var tables = InstallNativeTable(kiln, &table);
        try
        {
            (_idle, _move) = (1, 2);
            var current = true;
            var actor = new EntityId(2048);
            var ordinary = kiln.As(mod, () => ActorAnimations.OverrideLocomotionStates(actor, 10, 11));
            var gait = kiln.As(mod, () => ActorAnimations.OverrideLocomotionStates(actor, 20, 10, () => current));
            Assert.True(ordinary.Ok && gait.Ok);
            kiln.Step();
            Assert.Equal((20u, 20u), (_idle, _move));

            current = false;
            kiln.Step();
            Assert.Equal((10u, 11u), (_idle, _move));
            Assert.Equal(AnimationPlaybackStatus.Released, gait.Lease!.Status);

            kiln.As(mod, () => ActorAnimations.Release(ordinary.Lease!));
            kiln.Step();
            Assert.Equal((1u, 2u), (_idle, _move));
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
    private static int Capture(uint actor, Native.Target* target) { *target = new(actor, 1, _session, 1); return 0; }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Locomotion(Native.Target* target, uint* idle, uint* move, uint* newIdle, uint* newMove)
    {
        *idle = _idle;
        *move = _move;
        if (newIdle != null) _idle = *newIdle;
        if (newMove != null) _move = *newMove;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int SequenceAsset(byte* guid, uint* asset) => Native.Unavailable;
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int SequenceFrame(Native.Target* target, Native.Frame* frame) => Native.Unavailable;
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int SequenceChange(Native.Target* target, uint asset, Native.Ticket* active, Native.Ticket* pending) => Native.Unavailable;
}
