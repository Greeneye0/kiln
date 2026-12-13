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
    private static ulong _layout;
    private static uint _generation, _idle, _move;
    private static int _writeFailure;

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void Revoked_gait_yields_and_cleanup_follows_only_the_same_spawn(bool moveArchetype, bool recycleOnStop)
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
            _layout = 1;
            _generation = 1;
            var current = true;
            var actor = new EntityId(2048);
            var ordinary = kiln.As(mod, () => ActorAnimations.OverrideLocomotionStates(actor, 10, 11));
            kiln.Step();
            Assert.Equal((10u, 11u), (_idle, _move));
            if (moveArchetype) _layout++;
            var gait = kiln.As(mod, () => ActorAnimations.OverrideLocomotionStates(actor, 20, 10, () => current));
            Assert.True(ordinary.Ok && gait.Ok);
            kiln.Step();
            Assert.Equal((20u, 20u), (_idle, _move));

            current = false;
            if (moveArchetype) _layout++;
            kiln.Step();
            Assert.Equal((10u, 11u), (_idle, _move));
            Assert.Equal(AnimationPlaybackStatus.Released, gait.Lease!.Status);

            kiln.As(mod, () => ActorAnimations.Release(ordinary.Lease!));
            if (moveArchetype) _layout++;
            if (recycleOnStop) _generation++;
            kiln.Step();
            Assert.Equal(recycleOnStop ? (10u, 11u) : (1u, 2u), (_idle, _move));
        }
        finally
        {
            tables.Remove(Native.Service);
            statesTable.SetValue(null, previousTable);
        }
    }

    [Theory]
    [InlineData(false, 103)]
    [InlineData(true, 103)]
    [InlineData(false, 101)]
    [InlineData(true, 101)]
    public void Failed_gait_write_keeps_the_original_restore_values(bool failOnRelease, int failure)
    {
        using var kiln = new KilnHarness();
        var mod = kiln.Load<ProbeMod>(new ModManifest("gait-retry"));
        kiln.Boot();
        Native.Table table = default;
        var tables = InstallNativeTable(kiln, &table);
        try
        {
            _layout = _generation = 1;
            (_idle, _move) = (1, 2);
            var gait = kiln.As(mod, () => ActorAnimations.OverrideLocomotionStates(new EntityId(2048), 10, 11));
            kiln.Step();
            Assert.Equal((10u, 11u), (_idle, _move));
            if (failOnRelease) kiln.As(mod, () => Assert.True(ActorAnimations.Release(gait.Lease!)));
            else kiln.As(mod, () => Assert.True(ActorAnimations.SetLocomotionStates(gait.Lease!, 20, 21)));
            _writeFailure = failure;
            kiln.Step();
            Assert.Equal(0, _writeFailure);
            Assert.Equal((10u, 11u), (_idle, _move));
            kiln.Step();
            if (!failOnRelease)
            {
                Assert.Equal((20u, 21u), (_idle, _move));
                kiln.As(mod, () => Assert.True(ActorAnimations.Release(gait.Lease!)));
                kiln.Step();
            }
            Assert.Equal((1u, 2u), (_idle, _move));
        }
        finally
        {
            _writeFailure = 0;
            tables.Remove(Native.Service);
        }
    }

    [Fact]
    public void Release_in_OnUnload_is_harmless_and_the_game_values_come_back()
    {
        using var kiln = new KilnHarness();
        var mod = kiln.Load<ReleaseOnUnloadMod>(new ModManifest("gait-unload"));
        kiln.Boot();
        Native.Table table = default;
        var tables = InstallNativeTable(kiln, &table);
        try
        {
            _layout = _generation = 1;
            (_idle, _move) = (1, 2);
            ReleaseOnUnloadMod.Reset();
            var gait = kiln.As(mod, () => ActorAnimations.OverrideLocomotionStates(new EntityId(2048), 10, 11));
            Assert.True(gait.Ok, gait.Reason);
            AppDomain.CurrentDomain.SetData(ReleaseOnUnloadMod.LeaseKey, gait.Lease);
            kiln.Step();
            Assert.Equal((10u, 11u), (_idle, _move));

            kiln.Unload(mod);
            Assert.Null(AppDomain.CurrentDomain.GetData(ReleaseOnUnloadMod.ErrorKey));
            // OnUnload ran and Release answered false: Kiln released the request when the unload began
            Assert.False(Assert.IsType<bool>(AppDomain.CurrentDomain.GetData(ReleaseOnUnloadMod.ReleasedKey)));
            Assert.Equal(AnimationPlaybackStatus.Released, gait.Lease!.Status);
            kiln.Step();
            Assert.Equal((1u, 2u), (_idle, _move));
        }
        finally
        {
            ReleaseOnUnloadMod.Reset();
            tables.Remove(Native.Service);
        }
    }

    // The harness loads a copy of this assembly for the mod, so the test and the mod share only process-wide data.
    public sealed class ReleaseOnUnloadMod : Mod
    {
        internal const string LeaseKey = "kiln.tests.unload-release.lease";
        internal const string ReleasedKey = "kiln.tests.unload-release.released";
        internal const string ErrorKey = "kiln.tests.unload-release.error";

        internal static void Reset()
        {
            foreach (var key in new[] { LeaseKey, ReleasedKey, ErrorKey }) AppDomain.CurrentDomain.SetData(key, null);
        }

        public override void OnLoad() { }

        public override void OnUnload()
        {
            try
            {
                var lease = (AnimationLease)AppDomain.CurrentDomain.GetData(LeaseKey)!;
                AppDomain.CurrentDomain.SetData(ReleasedKey, ActorAnimations.Release(lease));
            }
            catch (Exception e)
            {
                AppDomain.CurrentDomain.SetData(ErrorKey, $"{e.GetType().Name}: {e.Message}");
            }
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
    private static int Capture(uint actor, Native.Target* target) { *target = new(actor, _generation, _session, _layout, 0); return 0; }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Locomotion(Native.Target* target, uint* idle, uint* move, uint* newIdle, uint* newMove)
    {
        if (target->Layout != _layout || target->Generation != _generation) return 101;
        if (newIdle != null && _writeFailure != 0)
        {
            if (_writeFailure == 101) _layout++; // Same actor moved between the read and the checked write.
            return Interlocked.Exchange(ref _writeFailure, 0);
        }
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
