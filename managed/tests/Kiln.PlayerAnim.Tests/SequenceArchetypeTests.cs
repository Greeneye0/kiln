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
    private static uint _generation, _activeAsset, _stopCalls, _startCalls, _swapCalls, _nextCall;
    private static uint _locoIdle, _locoMoving;
    private static int _captureFailOnce;
    private static bool _rangedBusy;
    private static bool _deferSwapToPending, _deferStopToPending;
    private static ulong _playerSession;
    private static Native.Ticket _activeTicket;
    private static Native.Ticket _pendingTicket;
    private static Native.Ticket _lastExpected;

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void Released_sequence_stops_across_same_spawn_archetype_move_and_never_touches_reborn_entity(bool moveArchetype, bool recycleOnStop)
    {
        using var kiln = new KilnHarness();
        var mod = kiln.Load<ProbeMod>(new ModManifest("seq-archetype"));
        kiln.Boot();
        Native.Table table = default;
        var animation = InstallNativeTable(kiln, &table);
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
            animation.Dispose();
        }
    }

    [Theory]
    [InlineData(102)] // Unreadable
    [InlineData(103)] // Busy
    public void Sequence_retries_next_tick_when_capture_is_transiently_unavailable_during_layout_move(int failure)
    {
        using var kiln = new KilnHarness();
        var mod = kiln.Load<ProbeMod>(new ModManifest("seq-retry"));
        kiln.Boot();
        Native.Table table = default;
        var animation = InstallNativeTable(kiln, &table);
        try
        {
            ResetState();

            var actor = new EntityId(16);
            var req = kiln.As(mod, () => ActorAnimations.Play(actor, "saddle-pose"));
            Assert.True(req.Ok, req.Reason);

            kiln.Step();
            kiln.Step();
            Assert.Equal(AnimationPlaybackStatus.Playing, req.Lease!.Status);

            // The layer must stay Playing through a transient capture failure.
            _layout++;
            _captureFailOnce = failure;
            kiln.Step();
            Assert.Equal(0, _captureFailOnce);
            Assert.Equal(AnimationPlaybackStatus.Playing, req.Lease!.Status);

            // Next tick refreshes the layout and keeps playing cleanly.
            kiln.Step();
            Assert.Equal(AnimationPlaybackStatus.Playing, req.Lease!.Status);

            // A release during another layout move must retry and stop cleanly.
            kiln.As(mod, () => Assert.True(ActorAnimations.Release(req.Lease!)));
            _layout++;
            _captureFailOnce = failure;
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
            animation.Dispose();
        }
    }

    [Theory]
    [InlineData(102)] // Unreadable
    [InlineData(103)] // Busy
    public void Locomotion_retries_next_tick_when_capture_is_transiently_unavailable_during_layout_move(int failure)
    {
        using var kiln = new KilnHarness();
        var mod = kiln.Load<ProbeMod>(new ModManifest("loco-retry"));
        kiln.Boot();
        Native.Table table = default;
        var animation = InstallNativeTable(kiln, &table);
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

            // The locomotion layer must survive a transient capture failure.
            _layout++;
            _captureFailOnce = failure;
            kiln.Step();
            Assert.Equal(0, _captureFailOnce);
            Assert.Equal(AnimationPlaybackStatus.Playing, req.Lease!.Status);

            // Next tick refreshes layout; release then restores original locomotion values cleanly.
            kiln.Step();
            Assert.Equal(AnimationPlaybackStatus.Playing, req.Lease!.Status);

            kiln.As(mod, () => Assert.True(ActorAnimations.Release(req.Lease!)));
            _layout++;
            _captureFailOnce = failure;
            kiln.Step();
            Assert.Equal(0, _captureFailOnce);
            Assert.Equal(0x28689701u, _locoIdle);

            kiln.Step();
            Assert.Equal(0x1490bed7u, _locoIdle);
            Assert.Equal(0x1a8dbbbbu, _locoMoving);
        }
        finally
        {
            animation.Dispose();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Pose_switches_directly_in_one_step_without_stop_gap(bool moveArchetype)
    {
        using var kiln = new KilnHarness();
        var mod = kiln.Load<ProbeMod>(new ModManifest("pose-swap"));
        kiln.Boot();
        Native.Table table = default;
        var animation = InstallNativeTable(kiln, &table);
        try
        {
            ResetState();

            var player = new EntityId(1);
            var saddle = kiln.As(mod, () => PlayerAnimStates.RequestPose(player, "saddle"));
            Assert.True(saddle.Ok, saddle.Reason);

            kiln.Step();
            kiln.Step();
            Assert.Equal(AnimationPlaybackStatus.Playing, saddle.Lease!.Status);
            var oldTicket = _activeTicket;
            var trotId = PlayerAnimStates.IdOf(PlayerAnimStates.GuidOf("pose-swap", "player-pose/saddle_trot"));

            // Release old pose and request new gait pose on the same tick (SaddlePresentation.UpdateGaitPose pattern).
            var trot = kiln.As(mod, () =>
            {
                Assert.True(ActorAnimations.Release(saddle.Lease!));
                return PlayerAnimStates.RequestPose(player, "saddle_trot");
            });
            Assert.True(trot.Ok, trot.Reason);
            if (moveArchetype) _layout++;

            kiln.Step();
            Assert.Equal(0u, _stopCalls);
            Assert.Equal(1u, _swapCalls);
            Assert.Equal(oldTicket, _lastExpected);
            Assert.Equal(trotId, _activeAsset);
            Assert.Equal(AnimationPlaybackStatus.Released, saddle.Lease!.Status);
            Assert.Equal(AnimationPlaybackStatus.Waiting, trot.Lease!.Status);

            kiln.Step();
            Assert.Equal(AnimationPlaybackStatus.Playing, trot.Lease!.Status);
        }
        finally
        {
            animation.Dispose();
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Pose_preempted_before_first_seen_tick_after_direct_swap_waits_and_resumes(bool nativeAttackSequence)
    {
        using var kiln = new KilnHarness();
        var mod = kiln.Load<ProbeMod>(new ModManifest("pose-preempt"));
        kiln.Boot();
        Native.Table table = default;
        var animation = InstallNativeTable(kiln, &table);
        try
        {
            ResetState();

            var player = new EntityId(1);
            var saddle = kiln.As(mod, () => PlayerAnimStates.RequestPose(player, "saddle"));
            Assert.True(saddle.Ok, saddle.Reason);

            kiln.Step();
            kiln.Step();
            Assert.Equal(AnimationPlaybackStatus.Playing, saddle.Lease!.Status);

            var trot = kiln.As(mod, () =>
            {
                Assert.True(ActorAnimations.Release(saddle.Lease!));
                return PlayerAnimStates.RequestPose(player, "saddle_trot");
            });
            Assert.True(trot.Ok, trot.Reason);
            var trotId = PlayerAnimStates.IdOf(PlayerAnimStates.GuidOf("pose-preempt", "player-pose/saddle_trot"));

            // Step queues the direct swap (active.Seen is still false for trot).
            kiln.Step();
            Assert.Equal(1u, _swapCalls);
            Assert.Equal(AnimationPlaybackStatus.Released, saddle.Lease!.Status);
            Assert.Equal(AnimationPlaybackStatus.Waiting, trot.Lease!.Status);

            // Player clicks attack or aims a bow/staff on that exact tick before trot is ever observed active.
            if (nativeAttackSequence)
            {
                _activeAsset = 0xDEAD0001u;
                _activeTicket = new(0xDEAD0001u, 99, 200);
            }
            else
            {
                _activeAsset = 0;
                _activeTicket = default;
                _rangedBusy = true;
            }

            var startsBeforePreempt = _startCalls;
            kiln.Step();
            Assert.Equal(AnimationPlaybackStatus.Released, saddle.Lease!.Status);
            Assert.Equal(AnimationPlaybackStatus.Waiting, trot.Lease!.Status);
            Assert.Equal(startsBeforePreempt, _startCalls);

            // Remains Waiting without re-triggering while combat or ranged state stays busy.
            kiln.Step();
            Assert.Equal(AnimationPlaybackStatus.Waiting, trot.Lease!.Status);
            Assert.Equal(startsBeforePreempt, _startCalls);

            // Combat / ranged finishes -> trot resumes cleanly and reaches Playing.
            _activeAsset = 0;
            _activeTicket = default;
            _rangedBusy = false;

            kiln.Step();
            Assert.Equal(startsBeforePreempt + 1, _startCalls);
            Assert.Equal(trotId, _activeAsset);

            kiln.Step();
            Assert.Equal(AnimationPlaybackStatus.Playing, trot.Lease!.Status);
        }
        finally
        {
            animation.Dispose();
        }
    }

    // A creature begins an action of its own in the step in which a mod's was queued: the mod's was never shown, so it waits as
    // Play promises. It used to end as Interrupted after a step or two.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_sequence_the_game_forestalls_before_it_is_shown_waits_and_plays_afterwards(bool onlyPending)
    {
        using var kiln = new KilnHarness();
        var mod = kiln.Load<ProbeMod>(new ModManifest("seq-forestalled"));
        kiln.Boot();
        Native.Table table = default;
        var animation = InstallNativeTable(kiln, &table);
        try
        {
            ResetState();
            var request = kiln.As(mod, () => ActorAnimations.Play(new EntityId(16), "shout"));
            Assert.True(request.Ok, request.Reason);
            var lease = request.Lease!;
            kiln.Step();  // queued, not yet seen
            Assert.Equal(1u, _startCalls);
            var asset = _activeAsset;

            _activeAsset = onlyPending ? 0 : 0xDEAD0001u;
            _activeTicket = onlyPending ? default : new(0xDEAD0001u, 99, 200);
            _pendingTicket = onlyPending ? new(0xDEAD0001u, 99, 200) : default;
            for (var i = 0; i < 3; i++)
            {
                kiln.Step();
                Assert.Equal(AnimationPlaybackStatus.Waiting, lease.Status);
                Assert.Equal(1u, _startCalls);
                if (!onlyPending) Assert.False(string.IsNullOrEmpty(kiln.As(mod, () => lease.Reason)));
            }

            _activeAsset = 0;
            _activeTicket = _pendingTicket = default;
            kiln.Step();
            Assert.Equal(2u, _startCalls);
            Assert.Equal(asset, _activeAsset);
            kiln.Step();
            Assert.Equal(AnimationPlaybackStatus.Playing, lease.Status);

            // once it was shown, an action of the game's still ends it
            _activeAsset = 0xDEAD0001u;
            _activeTicket = new(0xDEAD0001u, 99, 200);
            kiln.Step();
            Assert.Equal(AnimationPlaybackStatus.Interrupted, lease.Status);
            Assert.Equal(2u, _startCalls);
        }
        finally
        {
            animation.Dispose();
        }
    }

    [Fact]
    public void Pose_rejected_before_seen_with_nothing_playing_becomes_unavailable()
    {
        using var kiln = new KilnHarness();
        var mod = kiln.Load<ProbeMod>(new ModManifest("pose-reject"));
        kiln.Boot();
        Native.Table table = default;
        var animation = InstallNativeTable(kiln, &table);
        try
        {
            ResetState();

            var player = new EntityId(1);
            var saddle = kiln.As(mod, () => PlayerAnimStates.RequestPose(player, "saddle"));
            Assert.True(saddle.Ok, saddle.Reason);

            // Step queues the pose (active.Seen is false).
            kiln.Step();
            Assert.Equal(1u, _startCalls);

            // Simulate the engine ignoring the trigger with nothing playing or pending.
            _activeAsset = 0;
            _activeTicket = default;
            _rangedBusy = false;

            kiln.Step();
            Assert.Equal(AnimationPlaybackStatus.Unavailable, saddle.Lease!.Status);

            // Must fail closed and not retry in a loop.
            kiln.Step();
            Assert.Equal(1u, _startCalls);
        }
        finally
        {
            animation.Dispose();
        }
    }

    [Fact]
    public void Multi_gait_pose_chain_switches_directly_without_stop_frames()
    {
        using var kiln = new KilnHarness();
        var mod = kiln.Load<ProbeMod>(new ModManifest("pose-chain"));
        kiln.Boot();
        Native.Table table = default;
        var animation = InstallNativeTable(kiln, &table);
        try
        {
            ResetState();
            var player = new EntityId(1);
            var saddle = kiln.As(mod, () => PlayerAnimStates.RequestPose(player, "saddle"));
            Assert.True(saddle.Ok, saddle.Reason);
            kiln.Step();
            kiln.Step();
            Assert.Equal(AnimationPlaybackStatus.Playing, saddle.Lease!.Status);

            var current = saddle.Lease!;
            foreach (var nextName in new[] { "saddle_trot", "saddle_gallop", "saddle" })
            {
                var prev = current;
                var next = kiln.As(mod, () =>
                {
                    Assert.True(ActorAnimations.Release(prev));
                    return PlayerAnimStates.RequestPose(player, nextName);
                });
                Assert.True(next.Ok, next.Reason);
                kiln.Step();
                kiln.Step();
                Assert.Equal(AnimationPlaybackStatus.Playing, next.Lease!.Status);
                Assert.Equal(PlayerAnimStates.IdOf(PlayerAnimStates.GuidOf("pose-chain", "player-pose/" + nextName)), _activeAsset);
                current = next.Lease!;
            }
            Assert.Equal(0u, _stopCalls);
            Assert.Equal(3u, _swapCalls);

            // Dismount tears down cleanly.
            kiln.As(mod, () => Assert.True(ActorAnimations.Release(current)));
            kiln.Step();
            Assert.Equal(1u, _stopCalls);
            Assert.Equal(0u, _activeAsset);
        }
        finally
        {
            animation.Dispose();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Pending_direct_swap_cancelled_before_activation_never_orphans_previous_pose(bool swapToThirdGait)
    {
        using var kiln = new KilnHarness();
        var mod = kiln.Load<ProbeMod>(new ModManifest("pose-pending-cancel"));
        kiln.Boot();
        Native.Table table = default;
        var animation = InstallNativeTable(kiln, &table);
        try
        {
            ResetState();
            var player = new EntityId(1);
            var saddle = kiln.As(mod, () => PlayerAnimStates.RequestPose(player, "saddle"));
            Assert.True(saddle.Ok, saddle.Reason);
            kiln.Step();
            kiln.Step();
            Assert.Equal(AnimationPlaybackStatus.Playing, saddle.Lease!.Status);
            var saddleTicket = _activeTicket;

            // Queue saddle -> saddle_trot, keeping saddle_trot pending while saddle stays active on Actor.
            _deferSwapToPending = true;
            var trot = kiln.As(mod, () =>
            {
                Assert.True(ActorAnimations.Release(saddle.Lease!));
                return PlayerAnimStates.RequestPose(player, "saddle_trot");
            });
            Assert.True(trot.Ok, trot.Reason);
            kiln.Step();
            Assert.Equal(saddleTicket, _activeTicket);
            Assert.NotEqual(0u, _pendingTicket.Id);

            if (swapToThirdGait)
            {
                // Gait changes again to saddle_gallop before trot takes effect: clears pending trot and swaps saddle -> gallop.
                _deferSwapToPending = false;
                var gallop = kiln.As(mod, () =>
                {
                    Assert.True(ActorAnimations.Release(trot.Lease!));
                    return PlayerAnimStates.RequestPose(player, "saddle_gallop");
                });
                Assert.True(gallop.Ok, gallop.Reason);
                kiln.Step();
                Assert.Equal(0u, _stopCalls);
                Assert.Equal(PlayerAnimStates.IdOf(PlayerAnimStates.GuidOf("pose-pending-cancel", "player-pose/saddle_gallop")), _activeAsset);
                kiln.Step();
                Assert.Equal(AnimationPlaybackStatus.Playing, gallop.Lease!.Status);
            }
            else
            {
                // Dismount before trot takes effect: clears pending trot AND stops active saddle on the same tick.
                kiln.As(mod, () => Assert.True(ActorAnimations.Release(trot.Lease!)));
                kiln.Step();
                Assert.Equal(0u, _pendingTicket.Id);
                Assert.Equal(1u, _stopCalls);
                Assert.Equal(0u, _activeAsset);
            }
        }
        finally
        {
            animation.Dispose();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Dropped_pending_swap_stops_previous_pose_instead_of_orphaning_it(bool released)
    {
        using var kiln = new KilnHarness();
        var mod = kiln.Load<ProbeMod>(new ModManifest("pose-dropped-swap"));
        kiln.Boot();
        Native.Table table = default;
        var animation = InstallNativeTable(kiln, &table);
        try
        {
            ResetState();
            var player = new EntityId(1);
            var saddle = kiln.As(mod, () => PlayerAnimStates.RequestPose(player, "saddle"));
            Assert.True(saddle.Ok, saddle.Reason);
            kiln.Step();
            kiln.Step();
            Assert.Equal(AnimationPlaybackStatus.Playing, saddle.Lease!.Status);

            _deferSwapToPending = true;
            var trot = kiln.As(mod, () =>
            {
                Assert.True(ActorAnimations.Release(saddle.Lease!));
                return PlayerAnimStates.RequestPose(player, "saddle_trot");
            });
            Assert.True(trot.Ok, trot.Reason);
            kiln.Step();
            Assert.NotEqual(0u, _pendingTicket.Id);

            // Engine drops pending trot without replacing active saddle.
            _pendingTicket = default;
            if (released) kiln.As(mod, () => Assert.True(ActorAnimations.Release(trot.Lease!)));
            kiln.Step();
            Assert.Equal(released ? AnimationPlaybackStatus.Released : AnimationPlaybackStatus.Unavailable, trot.Lease!.Status);
            Assert.Equal(1u, _stopCalls);
            Assert.Equal(0u, _activeAsset);
        }
        finally
        {
            animation.Dispose();
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void Dropped_stop_retries_only_for_the_original_rider(bool pendingSwap, bool rejoin)
    {
        using var kiln = new KilnHarness();
        var mod = kiln.Load<ProbeMod>(new ModManifest("pose-stop"));
        kiln.Boot();
        Native.Table table = default;
        var animation = InstallNativeTable(kiln, &table);
        try
        {
            ResetState();
            var player = new EntityId(1);
            var pose = kiln.As(mod, () => PlayerAnimStates.RequestPose(player, "saddle"));
            kiln.Step();
            kiln.Step();
            Assert.Equal(AnimationPlaybackStatus.Playing, pose.Lease!.Status);
            var original = _activeTicket;
            if (pendingSwap)
            {
                _deferSwapToPending = true;
                kiln.As(mod, () => Assert.True(ActorAnimations.Release(pose.Lease!)));
                pose = kiln.As(mod, () => PlayerAnimStates.RequestPose(player, "trot"));
                kiln.Step();
                Assert.NotEqual(0u, _pendingTicket.Id);
                Assert.Equal(original, _activeTicket);
            }
            _deferStopToPending = true;
            kiln.As(mod, () => Assert.True(ActorAnimations.Release(pose.Lease!)));
            kiln.Step();
            Assert.Equal(1u, _stopCalls);
            Assert.Equal(original, _activeTicket);
            Assert.NotEqual(0u, _pendingTicket.Id);
            kiln.Step(); // Stop still pending. Never queue a duplicate.
            Assert.Equal(1u, _stopCalls);

            // Input cleared before the engine consumed the stop. A new connection can reuse even the same ticket.
            _pendingTicket = default;
            _deferStopToPending = false;
            if (rejoin) _playerSession++;
            else _layout++;
            kiln.Step();
            Assert.Equal(rejoin ? 1u : 2u, _stopCalls);
            Assert.Equal(rejoin ? original : default, _activeTicket);
            Assert.Equal(AnimationPlaybackStatus.Released, pose.Lease!.Status);
            kiln.Step();
            Assert.Equal(rejoin ? 1u : 2u, _stopCalls);
        }
        finally
        {
            animation.Dispose();
        }
    }

    private static void ResetState()
    {
        _layout = 1;
        _generation = 1;
        _activeAsset = 0;
        _stopCalls = 0;
        _startCalls = 0;
        _swapCalls = 0;
        _nextCall = 0;
        _locoIdle = 0;
        _locoMoving = 0;
        _captureFailOnce = 0;
        _rangedBusy = false;
        _deferSwapToPending = _deferStopToPending = false;
        _playerSession = 1;
        _activeTicket = default;
        _pendingTicket = default;
        _lastExpected = default;
    }

    private static AnimationTableScope InstallNativeTable(KilnHarness kiln, Native.Table* table)
    {
        var pool = typeof(KilnHarness).GetProperty("TaskPool", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(kiln)!;
        _session = (ulong)pool.GetType().GetProperty("ServerSession")!.GetValue(pool)!;
        *(uint*)table = (uint)sizeof(Native.Table);
        ((uint*)table)[1] = Native.Version;
        *(nint*)&table->ModState = (nint)(delegate* unmanaged[Cdecl]<Str, Str, Native.State*, int>)&ModState;
        table->Capture = &Capture;
        table->Locomotion = &Locomotion;
        table->SequenceAsset = &SequenceAsset;
        table->SequenceFrame = &SequenceFrame;
        table->SequenceChange = &SequenceChange;
        return new AnimationTableScope(kiln, (nint)table);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Str { public byte* Ptr; public nuint Len; }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int ModState(Str mod, Str name, Native.State* state)
    {
        state->Status = (uint)PlayerAnimStateStatus.Live;
        state->Kind = (uint)PlayerAnimStateKind.Pose;
        *(Str*)((byte*)state + 32) = mod;
        *(Str*)((byte*)state + 48) = name;
        return 0;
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
        *target = new(actor, _generation, _session, _layout, _playerSession);
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Locomotion(Native.Target* target, uint* idle, uint* move, uint* newIdle, uint* newMove)
    {
        if (target->Layout != _layout || target->Generation != _generation || target->PlayerSession != _playerSession) return 101;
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
        if (target->Layout != _layout || target->Generation != _generation || target->PlayerSession != _playerSession) return 101;
        *frame = new Native.Frame
        {
            Active = _activeAsset != 0 ? _activeTicket : default,
            Pending = _pendingTicket,
            Dead = 0,
            Playing = (_activeAsset != 0 || _rangedBusy) ? 1u : 0u,
        };
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int SequenceChange(Native.Target* target, uint asset, Native.Ticket* expected, Native.Ticket* queued)
    {
        if (target->Layout != _layout || target->Generation != _generation || target->PlayerSession != _playerSession) return 101;
        if (asset == 0)
        {
            if (expected->Id != 0 && _pendingTicket == *expected)
            {
                _pendingTicket = default;
                if (_activeAsset == 0 || _activeTicket != *expected)
                {
                    *queued = default;
                    return 0;
                }
            }
            if (_pendingTicket.Id != 0 || _activeAsset == 0 || *expected != _activeTicket) return 105;
            _stopCalls++;
            if (_deferStopToPending)
            {
                _pendingTicket = new Native.Ticket(42, ++_nextCall, 100);
                *queued = _pendingTicket;
                return 0;
            }
            _activeAsset = 0;
            _activeTicket = default;
            *queued = default;
            return 0;
        }
        if (_pendingTicket.Id != 0) return 105;
        if (expected->Id != 0)
        {
            if (_rangedBusy || _activeAsset == 0 || *expected != _activeTicket) return 105;
            _lastExpected = *expected;
            _swapCalls++;
        }
        else if (_activeAsset != 0 || _rangedBusy)
        {
            return 105;
        }
        var ticket = new Native.Ticket(asset, ++_nextCall, 100);
        _startCalls++;
        if (_deferSwapToPending && expected->Id != 0)
        {
            _pendingTicket = ticket;
        }
        else
        {
            _activeAsset = asset;
            _activeTicket = ticket;
        }
        *queued = ticket;
        return 0;
    }
}
