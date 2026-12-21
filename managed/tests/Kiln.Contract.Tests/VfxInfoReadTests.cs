// SPDX-License-Identifier: MIT
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Xunit;

namespace Kiln.Contract.Tests;

/// <summary>The VFX reads of 1.0 beside the parameters (VfxParameterReadTests): Vfx.Info's play values (kiln.vfx's KilnVfxInfo tail,
/// read only when kiln.vfx answers the whole struct), Vfx.Info and Vfx.State of a relayed handle from the relay's record (what the
/// server sent: the play, the last move, how it ended), and Vfx.IsPreloaded. kiln.vfx is a fake; the native tail's values are
/// native/services/vfx/tests/test_core.cpp's.</summary>
public sealed unsafe class VfxInfoReadTests : FakeTableTest
{
    private static readonly VfxId Fx = VfxId.Of("3f0d2a1e-5b6c-4d7e-8f90-a1b2c3d4e5f6");
    private static readonly WorldPosition Here = new(10, 20, 30);
    private const uint Local = 5;
    private static VfxNative.Info _info;
    private static int _infoWrites;  // how many bytes the fake kiln.vfx knows: 88 before 1.0
    private static readonly List<Guid> Preloads = [];
    private static int _preloadRc;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeStatus(VfxNative.Status* s)
    {
        s->Flags = VfxNative.HasGuard | VfxNative.HasPlay;
        return VfxNative.Ok;
    }

    // kiln.vfx's info(): the size-versioned record, as core_info writes it
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeInfo(uint h, VfxNative.Info* o)
    {
        if (o == null || o->Size < VfxNative.InfoV1Size) return VfxNative.InvalidArgument;
        if (h != Local) return VfxNative.NotFound;
        var n = Math.Min((int)o->Size, _infoWrites);
        var copy = _info;
        Buffer.MemoryCopy(&copy, o, n, n);
        o->Size = _infoWrites == VfxNative.InfoV1Size ? o->Size : (uint)n;  // a kiln.vfx before 1.0 kept the caller's size
        return VfxNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakePreload(byte* g)
    {
        Preloads.Add(new Guid(new ReadOnlySpan<byte>(g, 16)));
        return _preloadRc;
    }

    public VfxInfoReadTests()
    {
        Preloads.Clear();
        _preloadRc = VfxNative.Ok;
        _info = default;
        _infoWrites = sizeof(VfxNative.Info);
        Swap(typeof(VfxRelay), nameof(VfxRelay.NowOverride), 1000.0);
        VfxRelay.ForgetRecords();
        // no kiln.client: a dedicated server, unless a test serves kiln.vfx as a game client's
        var client = typeof(Client).GetField("_table", BindingFlags.Static | BindingFlags.NonPublic)!;
        Swap(typeof(Client), "_table", Pointer.Box(null, client.FieldType));
    }

    public override void Dispose()
    {
        VfxRelay.ForgetRecords();
        base.Dispose();
    }

    private void ClientVfx()
    {
        var t = Alloc<VfxNative.Table>();
        t->Header = new ServiceHeader { Size = (uint)sizeof(VfxNative.Table), Version = 1 };
        t->GetStatus = &FakeStatus;
        t->GetInfo = &FakeInfo;
        t->Preload = &FakePreload;
        Swap(typeof(VfxNative), "_table", Box(t));
    }

    private void NoVfx()
    {
        Swap(typeof(VfxNative), "_table", Box<VfxNative.Table>(null));
        Swap(typeof(VfxNative), "_looked", 1);
    }

    private static void Base(uint state = 2)
    {
        _info.State = state;
        _info.FxHandle = 41;
        _info.Instance = 42;
        _info.Thread = 7;
        _info.Position = new VfxNative.Vec3(Here);
        _info.LifetimeNs = -1;
    }

    // ---- the managed mirror of KilnVfxInfo ----

    [Fact]
    public void The_info_mirror_is_the_size_versioned_C_struct()
    {
        Assert.Equal(160, sizeof(VfxNative.Info));
        Assert.Equal(88, VfxNative.InfoV1Size);
        Assert.Equal(88, (int)Marshal.OffsetOf<VfxNative.Info>(nameof(VfxNative.Info.PlayFlags)));
        Assert.Equal(92, (int)Marshal.OffsetOf<VfxNative.Info>(nameof(VfxNative.Info.Slot)));
        Assert.Equal(96, (int)Marshal.OffsetOf<VfxNative.Info>(nameof(VfxNative.Info.Rotation)));
        Assert.Equal(112, (int)Marshal.OffsetOf<VfxNative.Info>(nameof(VfxNative.Info.Scale)));
        Assert.Equal(116, (int)Marshal.OffsetOf<VfxNative.Info>(nameof(VfxNative.Info.Local)));
        Assert.Equal(128, (int)Marshal.OffsetOf<VfxNative.Info>(nameof(VfxNative.Info.World)));
        Assert.Equal(140, (int)Marshal.OffsetOf<VfxNative.Info>(nameof(VfxNative.Info.OffsetRotation)));
        Assert.Equal(156, (int)Marshal.OffsetOf<VfxNative.Info>(nameof(VfxNative.Info.Pad)));
        Assert.Equal((128, 160, 64, 112), VfxNative.Sizes);  // what the vfx-test mod checks in game
    }

    // ---- a client: kiln.vfx's tail ----

    [Fact]
    public void A_client_play_at_a_position_reads_its_rotation_and_scale_as_given()
    {
        ClientVfx();
        Base();
        _info.PlayFlags = VfxNative.At;
        _info.Rotation[1] = 2;  // as given: kiln.vfx keeps it unnormalized
        _info.Scale = 0;        // as given: the game plays it as 1
        var i = Vfx.Info(new VfxHandle(Local))!;
        Assert.Equal(VfxState.Playing, i.State);
        Assert.Equal(new Quaternion(0, 2, 0, 0), i.Rotation);
        Assert.Equal(0f, i.Scale);
        Assert.Null(i.Slot);    // a play at a position has no slot
        Assert.Null(i.Offset);
        Assert.Equal(41u, i.FxHandle);  // the positional fields as before
        Assert.Equal(Here, i.Position);
        _info.Rotation[1] = 0;  // none given (all zero)
        _info.Scale = 1;
        i = Vfx.Info(new VfxHandle(Local))!;
        Assert.Null(i.Rotation);
        Assert.Equal(1f, i.Scale);
    }

    [Fact]
    public void A_client_play_on_an_entity_reads_its_slot_and_offset_as_given()
    {
        ClientVfx();
        Base();
        Slots(("Root", 0), ("HandR", 8));
        _info.PlayFlags = VfxNative.On;
        _info.Entity = 77;
        _info.Slot = 8;  // the game's number: read back as Kiln's slot
        _info.Local[0] = 0.5f;
        _info.Local[2] = -1;
        _info.World[1] = 0.25f;
        _info.OffsetRotation[3] = 2;
        var i = Vfx.Info(new VfxHandle(Local))!;
        Assert.Equal(Slot.HandR, i.Slot);
        Assert.Equal(new Offset(new Vector3(0.5f, 0, -1), new Vector3(0, 0.25f, 0), new Quaternion(0, 0, 0, 2)), i.Offset);
        Assert.Null(i.Rotation);  // PlayOn takes no rotation or scale
        Assert.Null(i.Scale);
        Assert.Equal(new EntityId(77), i.Entity);
        _info.OffsetRotation[3] = 0;  // no offset rotation given
        Assert.Null(Vfx.Info(new VfxHandle(Local))!.Offset!.Value.Rotation);
        _info.Slot = 30;  // a game number no Kiln slot resolves to on this build
        Assert.Null(Vfx.Info(new VfxHandle(Local))!.Slot);
    }

    [Fact]
    public void A_kiln_vfx_before_1_0_answers_88_bytes_and_the_play_values_read_null()
    {
        ClientVfx();
        Base();
        _info.PlayFlags = VfxNative.At;
        _info.Rotation[3] = 1;
        _info.Scale = 2;
        _infoWrites = VfxNative.InfoV1Size;
        var i = Vfx.Info(new VfxHandle(Local))!;
        Assert.Equal(VfxState.Playing, i.State);  // what it has reads as before
        Assert.Equal(Here, i.Position);
        Assert.Null(i.Rotation);
        Assert.Null(i.Scale);
        Assert.Null(i.Slot);
        Assert.Null(i.Offset);
        Assert.Null(Vfx.Info(new VfxHandle(Local + 1)));  // unknown handle
    }

    private void Slots(params (string Name, long Value)[] values) => SlotTypes.Reflect(Backend, values);

    // ---- a server: the relay's record ----

    [Fact]
    public void A_relayed_play_at_reads_what_the_server_sent_and_its_last_move()
    {
        NoVfx();
        var turn = new Quaternion(0, 0.6f, 0, 0.8f);
        var h = Vfx.PlayAt(Fx, Here, turn, 2.5f, lifetime: Vfx.UntilStopped);
        Assert.True(h.IsRemote);
        Assert.Equal(VfxState.Playing, Vfx.State(h));
        Assert.True(Vfx.IsPlaying(h));
        var i = Vfx.Info(h)!;
        Assert.Equal(h, i.Handle);
        Assert.Equal(VfxEndReason.None, i.Reason);
        Assert.Equal(Here, i.Position);
        Assert.Equal(turn, i.Rotation);
        Assert.Equal(2.5f, i.Scale);
        Assert.Null(i.Slot);
        Assert.Null(i.Offset);
        Assert.Equal(EntityId.None, i.Entity);
        Assert.Equal(Vfx.UntilStopped, i.Lifetime);
        // the game's side is each client's own
        Assert.Equal((0u, 0u, 0, false, false), (i.FxHandle, i.Instance, i.Thread, i.Attached, i.Unmatched));
        Assert.Null(i.StartDelay);

        // a move the server sent: its position, its rotation when it gives one
        Swap(typeof(VfxRelay), "_channel", VfxRelay.Register(new NetChannel(VfxRelay.ChannelName, VfxRelay.ChannelVersion, false, null, 65536)));
        var there = new WorldPosition(-4, 5, 6.5);
        Assert.Equal(VfxMoveResult.Sent, Vfx.Move(h, there));
        i = Vfx.Info(h)!;
        Assert.Equal(there, i.Position);
        Assert.Equal(turn, i.Rotation);  // kept
        Assert.Equal(2.5f, i.Scale);     // Move keeps the scale
        var turn2 = new Quaternion(0, 0, 1, 0);
        Assert.Equal(VfxMoveResult.Sent, Vfx.Move(h, Here, turn2));
        Assert.Equal(turn2, Vfx.Info(h)!.Rotation);
        Assert.Equal(VfxMoveResult.Invalid, Vfx.Move(h, there, new Quaternion(0, 0, 0, 0)));  // refused: nothing changes
        Assert.Equal(Here, Vfx.Info(h)!.Position);

        // the stop: stopped for 60 s, then none
        Vfx.Stop(h);
        Assert.Equal(VfxState.Stopped, Vfx.State(h));
        Assert.False(Vfx.IsPlaying(h));
        i = Vfx.Info(h)!;
        Assert.Equal((VfxState.Stopped, VfxEndReason.Stopped), (i.State, i.Reason));
        Assert.Equal(turn2, i.Rotation);  // what it played with last
        Vfx.Move(h, there);  // an ended effect's record does not move
        Assert.Equal(Here, Vfx.Info(h)!.Position);
        VfxRelay.NowOverride = 1000 + VfxRelay.KeepEndedSeconds - 0.1;
        Assert.Equal(VfxState.Stopped, Vfx.State(h));
        VfxRelay.NowOverride = 1000 + VfxRelay.KeepEndedSeconds;
        Assert.Equal(VfxState.None, Vfx.State(h));
        Assert.Null(Vfx.Info(h));
    }

    [Fact]
    public void A_relayed_play_for_a_player_has_no_rotation_and_scale_1()
    {
        NoVfx();
        var h = Vfx.PlayFor(new EntityId(0x91), Fx, Here);
        var i = Vfx.Info(h)!;
        Assert.Null(i.Rotation);
        Assert.Equal(1f, i.Scale);
        Assert.Null(i.Lifetime);  // a one-shot: only the client's VFX knows its length
        Assert.Equal(VfxState.Playing, i.State);
    }

    [Fact]
    public void A_relayed_play_on_an_entity_reads_its_entity_slot_and_offset()
    {
        NoVfx();
        var offset = new Offset(new Vector3(0, 1.5f, 0), new Vector3(0.25f, 0, 0), new Quaternion(0, 0, 0, 2));
        var h = VfxRelay.Play(VfxRelay.KindOn, Fx.Guid, Here, null, 1f, new EntityId(0x55), Slot.HandL, offset, -1, null, 0, EntityId.None);
        var i = Vfx.Info(h)!;
        Assert.Equal(new EntityId(0x55), i.Entity);
        Assert.Equal(Slot.HandL, i.Slot);
        Assert.Equal(offset, i.Offset);
        Assert.Null(i.Rotation);
        Assert.Null(i.Scale);
        Assert.Equal(Here, i.Position);  // the entity's position at the play: the effect follows the entity
        Swap(typeof(VfxRelay), "_channel", VfxRelay.Register(new NetChannel(VfxRelay.ChannelName, VfxRelay.ChannelVersion, false, null, 65536)));
        Assert.Equal(VfxMoveResult.Sent, Vfx.Move(h, new WorldPosition(1, 2, 3)));
        Assert.Equal(Here, Vfx.Info(h)!.Position);  // the server's view: it follows the entity
        var noTurn = VfxRelay.Play(VfxRelay.KindOn, Fx.Guid, Here, null, 1f, new EntityId(0x55), Slot.Root, default, -1, null, 0, EntityId.None);
        Assert.Equal(new Offset(), Vfx.Info(noTurn)!.Offset);  // none given: zero offsets, no rotation
        Assert.Null(Vfx.Info(noTurn)!.Offset!.Value.Rotation);
        Vfx.Stop(h);
        Vfx.Stop(noTurn);
    }

    [Fact]
    public void A_relayed_effect_ends_with_its_lifetime_and_reads_finished()
    {
        NoVfx();
        var timed = Vfx.PlayAt(Fx, Here, lifetime: TimeSpan.FromSeconds(3));
        var oneShot = Vfx.PlayAt(Fx, Here);
        Assert.Equal(TimeSpan.FromSeconds(3), Vfx.Info(timed)!.Lifetime);
        VfxRelay.NowOverride = 1002.9;
        Assert.Equal(VfxState.Playing, Vfx.State(timed));
        VfxRelay.NowOverride = 1003;
        Assert.Equal(VfxState.Stopped, Vfx.State(timed));
        Assert.Equal(VfxEndReason.Finished, Vfx.Info(timed)!.Reason);
        Assert.Equal(VfxState.Playing, Vfx.State(oneShot));  // a one-shot without a lifetime: 60 s
        VfxRelay.NowOverride = 1000 + VfxRelay.OneShotSeconds;
        Assert.Equal((VfxState.Stopped, VfxEndReason.Finished), (Vfx.Info(oneShot)!.State, Vfx.Info(oneShot)!.Reason));
        VfxRelay.NowOverride = 1003 + VfxRelay.KeepEndedSeconds;
        Assert.Equal(VfxState.None, Vfx.State(timed));  // 60 s after its end
        Assert.Equal(VfxState.Stopped, Vfx.State(oneShot));
        Vfx.Stop(oneShot);  // a stop after its end keeps it finished
        Assert.Equal(VfxEndReason.Finished, Vfx.Info(oneShot)!.Reason);
    }

    [Fact]
    public void A_mods_unload_ends_its_relayed_effects_and_its_late_reads_answer_nothing()
    {
        NoVfx();
        var other = HostAccess.CreateContext(new ModInfo("reader", "Reader", "1.0.0", "."), 78, ".");
        var loop = Vfx.PlayAt(Fx, Here, lifetime: Vfx.UntilStopped);
        HostAccess.Current = other;
        var kept = Vfx.PlayAt(Fx, Here, lifetime: Vfx.UntilStopped);
        HostAccess.Current = Mod;
        Mod.Retire();
        Assert.Equal(VfxState.None, Vfx.State(loop));  // its own late calls: nothing, no throw
        Assert.Null(Vfx.Info(loop));
        Assert.False(Vfx.IsPlaying(loop));
        HostAccess.Current = other;
        Assert.Equal(VfxState.Stopped, Vfx.State(loop));  // another mod sees it stopped by the unload
        Assert.Equal(VfxEndReason.Stopped, Vfx.Info(loop)!.Reason);
        Assert.Equal(VfxState.Playing, Vfx.State(kept));  // another mod's stays
        Vfx.Stop(kept);
        HostAccess.Current = Mod;
    }

    // A play that raced its mod's unload: Play's late-call check passed, then the unload ended the mod's records before this one was
    // added. The record ends at once (it reads stopped, not playing for good) and holds no gone mod.
    [Fact]
    public void A_record_added_after_its_mods_unload_ended_its_records_ends_at_once()
    {
        NoVfx();
        var gone = HostAccess.CreateContext(new ModInfo("racer", "Racer", "1.0.0", "."), 79, ".");
        gone.Retire();
        var token = VfxCore.RemoteBit | 0x7000_0001u;
        VfxRelay.Remember(token, gone, -1, [], VfxRelay.KindAt, Here, null, 1f, EntityId.None, Slot.Root, default);
        Assert.Equal(VfxState.Stopped, VfxRelay.StateOf(token));
        Assert.Equal(VfxEndReason.Stopped, VfxRelay.InfoOf(new VfxHandle(token))!.Reason);
        var live = VfxCore.RemoteBit | 0x7000_0002u;  // a live mod's record plays on
        VfxRelay.Remember(live, Mod, -1, [], VfxRelay.KindAt, Here, null, 1f, EntityId.None, Slot.Root, default);
        Assert.Equal(VfxState.Playing, VfxRelay.StateOf(live));
    }

    // Fresh look 6a: the loop Play noted for its mod's unload (Loops) goes with that record too: the unload already ran, so the
    // static map would keep the gone mod's entry for good.
    [Fact]
    public void A_loop_added_after_its_mods_unload_is_not_kept_for_that_unload()
    {
        NoVfx();
        var gone = HostAccess.CreateContext(new ModInfo("racer", "Racer", "1.0.0", "."), 79, ".");
        gone.Retire();
        var loops = (System.Collections.IDictionary)typeof(VfxRelay).GetField("Loops", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
        var token = VfxCore.RemoteBit | 0x7000_0021u;
        loops[token] = gone;  // what Play notes before it adds the record
        VfxRelay.Remember(token, gone, -1, [], VfxRelay.KindAt, Here, null, 1f, EntityId.None, Slot.Root, default);
        Assert.False(loops.Contains(token));
    }

    // Fresh look 6a: the server stops with loop stops an earlier unload left waiting (more than a tick's worth). No tick follows, so
    // they go out at once at ServerStopping, also when no mod Kiln.Vfx watches unloads in that stop (as Kiln.Audio's).
    [Fact]
    public void When_the_server_stops_the_loop_stops_an_earlier_unload_left_waiting_go_out_at_once()
    {
        NoVfx();
        Swap(typeof(VfxRelay), "_channel", VfxRelay.Register(new NetChannel(VfxRelay.ChannelName, VfxRelay.ChannelVersion, false, null, 65536)));
        HostAccess.Current = null;  // Kiln's own subscription, as Start makes it: the test's mod retires below
        using var stopping = VfxRelay.WatchStop();
        HostAccess.Current = Mod;
        try
        {
            for (var i = 0; i < VfxRelay.StopsPerTick + 10; i++) Vfx.PlayAt(Fx, Here, lifetime: Vfx.UntilStopped);
            Mod.Retire();  // a reload while the world runs: its stops go out over the next ticks
            VfxRelay.Flush();
            Assert.Equal(10, VfxRelay.QueuedStops);
            Swap(typeof(Lifecycle), "_phase", (int)ServerPhase.Stopping);
            Events.Post(new ServerStoppingEvent(1, "SIGINT"));  // then the unloads, none of them a mod Kiln.Vfx watches
            Assert.Equal(0, VfxRelay.QueuedStops);
        }
        finally
        {
            while (VfxRelay.QueuedStops > 0) VfxRelay.Flush();  // the queue is static: nothing left for the next test
        }
    }

    // Fresh look 6a: a both-sides mod's loop of a hosted world that closed, which nothing read before the mod unloaded: its record keeps
    // the world's end (WorldEnded), not the unload's (Stopped).
    [Fact]
    public void A_record_of_a_world_that_ended_keeps_that_end_when_its_mod_unloads_later()
    {
        NoVfx();
        using var phase = new ServerPhaseScope();
        Lifecycle.Phase = ServerPhase.Running;
        var loop = Vfx.PlayAt(Fx, Here, lifetime: Vfx.UntilStopped);
        Lifecycle.Phase = ServerPhase.Idle;  // the menu: nothing reads it there
        Mod.Retire();
        Assert.Equal(VfxEndReason.WorldEnded, VfxRelay.InfoOf(loop)!.Reason);  // read as Kiln (the mod's own read is a late call)
        Assert.Equal(VfxState.Stopped, VfxRelay.StateOf(loop.Value));
    }

    // A hosted world closed: its "both" mods stay loaded, so no unload ends their loops' records, and the effects went with the world.
    // A record of the world before reads stopped (reason WorldEnded) in the menu and in the next world, never playing for good.
    [Fact]
    public void A_relayed_loop_ends_with_its_hosted_world()
    {
        NoVfx();
        using var phase = new ServerPhaseScope();
        Lifecycle.Phase = ServerPhase.Running;
        var loop = Vfx.PlayAt(Fx, Here, lifetime: Vfx.UntilStopped);
        var token = VfxCore.RemoteBit | 0x7000_0011u;
        VfxRelay.Remember(token, Mod, -1, [new VfxParam(7, VfxLayouts.TypeFloat, BitConverter.GetBytes(2.5f))], VfxRelay.KindAt, Here, null, 1f,
            EntityId.None, Slot.Root, default);
        Span<byte> value = stackalloc byte[4];
        Assert.True(VfxRelay.TryRead(token, 7, VfxLayouts.TypeFloat, value));
        Assert.Equal(VfxState.Playing, Vfx.State(loop));

        Lifecycle.Phase = ServerPhase.Idle;  // the hosted world ended: the menu, the mod still loaded
        Assert.Equal(VfxState.Stopped, Vfx.State(loop));
        Assert.False(Vfx.IsPlaying(loop));
        Assert.Equal(VfxEndReason.WorldEnded, Vfx.Info(loop)!.Reason);
        Assert.False(VfxRelay.TryRead(token, 7, VfxLayouts.TypeFloat, value));

        // the next hosted world: what played in the one before reads stopped, also when nothing read it in between
        Lifecycle.Phase = ServerPhase.Booting;
        Lifecycle.Phase = ServerPhase.Running;
        var unread = Vfx.PlayAt(Fx, Here, lifetime: Vfx.UntilStopped);
        Assert.Equal(VfxState.Playing, Vfx.State(unread));
        Lifecycle.Phase = ServerPhase.Booting;
        Lifecycle.Phase = ServerPhase.Running;
        Assert.Equal(VfxState.Stopped, Vfx.State(unread));
        Assert.Equal(VfxEndReason.WorldEnded, Vfx.Info(unread)!.Reason);
        Vfx.Stop(unread);  // a late stop keeps the world's end
        Assert.Equal(VfxEndReason.WorldEnded, Vfx.Info(unread)!.Reason);
        var next = Vfx.PlayAt(Fx, Here, lifetime: Vfx.UntilStopped);
        Assert.Equal(VfxState.Playing, Vfx.State(next));
        VfxRelay.NowOverride = 1000 + VfxRelay.KeepEndedSeconds;  // then none, as any ended record
        Assert.Equal(VfxState.None, Vfx.State(loop));
        Assert.Equal(VfxState.Playing, Vfx.State(next));
        Vfx.Stop(next);
    }

    [Fact]
    public void Unknown_relayed_handles_read_none()
    {
        NoVfx();
        var never = new VfxHandle(VfxCore.RemoteBit | 0x7fff_fff0);
        Assert.Equal(VfxState.None, Vfx.State(never));
        Assert.Null(Vfx.Info(never));
        Assert.Equal(VfxState.None, Vfx.State(VfxHandle.None));
        Assert.Null(Vfx.Info(VfxHandle.None));
    }

    [Fact]
    public void A_relayed_read_works_from_any_thread()
    {
        NoVfx();
        var h = Vfx.PlayAt(Fx, Here, lifetime: Vfx.UntilStopped);
        var mod = Mod;
        var (state, info) = Task.Run(() =>
        {
            HostAccess.Current = mod;
            try
            {
                return (Vfx.State(h), Vfx.Info(h));
            }
            finally
            {
                HostAccess.Current = null;
            }
        }).Result;
        Assert.Equal(VfxState.Playing, state);
        Assert.Equal(Here, info!.Position);
        Vfx.Stop(h);
    }

    [Fact]
    public void The_relay_record_stays_bounded_with_ended_effects_in_it()
    {
        NoVfx();
        for (var i = 0; i <= 3 * VfxRelay.KeepNewest; i++) Vfx.Stop(Vfx.PlayAt(Fx, Here, lifetime: Vfx.UntilStopped));
        Assert.True(VfxRelay.Recorded <= 2 * VfxRelay.KeepNewest);
        var live = Vfx.PlayAt(Fx, Here, lifetime: Vfx.UntilStopped);
        Assert.Equal(VfxState.Playing, Vfx.State(live));
        Vfx.Stop(live);
    }

    // ---- IsPreloaded ----

    [Fact]
    public void IsPreloaded_reads_back_a_preload_kiln_vfx_took()
    {
        ClientVfx();
        var fx = VfxId.Of(Guid.NewGuid());
        Assert.False(Vfx.IsPreloaded(fx));
        Vfx.Preload(fx);
        Assert.Equal(new[] { fx.Guid }, Preloads.ToArray());
        Assert.True(Vfx.IsPreloaded(fx));
        Assert.False(Vfx.IsPreloaded(VfxId.Of(Guid.NewGuid())));  // another VFX
        Assert.False(Vfx.IsPreloaded(VfxId.None));
        _preloadRc = VfxNative.Unavailable;  // kiln.vfx can't reach the game: nothing held
        var refused = VfxId.Of(Guid.NewGuid());
        Vfx.Preload(refused);
        Assert.False(Vfx.IsPreloaded(refused));
        Assert.True(Task.Run(() => Vfx.IsPreloaded(fx)).Result);  // any thread
    }

    [Fact]
    public void A_preload_is_process_wide_and_outlives_the_mod_that_asked()
    {
        ClientVfx();
        var fx = VfxId.Of(Guid.NewGuid());
        Vfx.Preload(fx);
        var other = HostAccess.CreateContext(new ModInfo("reader", "Reader", "1.0.0", "."), 78, ".");
        HostAccess.Current = other;
        Assert.True(Vfx.IsPreloaded(fx));  // every mod's answer: kiln.vfx holds it for the session
        HostAccess.Current = Mod;
        Mod.Retire();
        Assert.False(Vfx.IsPreloaded(fx));  // the unloaded mod's late call: false, no throw
        HostAccess.Current = other;
        Assert.True(Vfx.IsPreloaded(fx));  // still held
        HostAccess.Current = Mod;
    }

    [Fact]
    public void A_server_preloads_nothing()
    {
        NoVfx();
        var fx = VfxId.Of(Guid.NewGuid());
        Vfx.Preload(fx);
        Assert.False(Vfx.IsPreloaded(fx));
        var preloaded = typeof(Vfx).GetMethod(nameof(Vfx.IsPreloaded))!;
        Assert.NotNull(preloaded.GetCustomAttribute<AnyThreadAttribute>());
        Assert.NotNull(typeof(Vfx).GetMethod(nameof(Vfx.Info))!.GetCustomAttribute<AnyThreadAttribute>());
        Assert.NotNull(typeof(Vfx).GetMethod(nameof(Vfx.State))!.GetCustomAttribute<AnyThreadAttribute>());
    }
}

/// <summary>A fake kiln.types with keen::AttachmentSlot's values (as VfxSlotTests').</summary>
internal static unsafe class SlotTypes
{
    private static void* _type;
    private static NativeStr _typeName;
    private static (NativeStr Name, long Value)[] _values = [];

    private static NativeStr Text(string text)
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes(text);
        var p = (byte*)NativeMemory.Alloc((nuint)bytes.Length);
        bytes.CopyTo(new Span<byte>(p, bytes.Length));
        return new NativeStr { Ptr = p, Len = (nuint)bytes.Length };
    }

    public static void Reflect(OfflineBackend backend, params (string Name, long Value)[] values)
    {
        _type = NativeMemory.AllocZeroed(1);
        _typeName = Text(VfxSlots.Type);
        _values = values.Select(v => (Text(v.Name), v.Value)).ToArray();
        var t = (TypesNative.Table*)NativeMemory.AllocZeroed((nuint)sizeof(TypesNative.Table));
        t->Header = new ServiceHeader { Size = (uint)sizeof(TypesNative.Table), Version = 1 };
        t->TypeByName = &ByName;
        t->TypeInfo = &Info;
        t->TypeEnum = &EnumValue;
        backend.Tables["kiln.types"] = (nint)t;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void* ByName(NativeStr name) => name.ToString() == VfxSlots.Type ? _type : null;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Info(void* type, TypesNative.TypeInfo* info)
    {
        info->Name = info->QualifiedName = _typeName;
        info->TypeSize = 1;
        info->Kind = (byte)GameTypeKind.Enum;
        info->FieldCount = (uint)_values.Length;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int EnumValue(void* type, uint index, NativeStr* name, long* value)
    {
        if (index >= _values.Length) return 2;
        (*name, *value) = _values[index];
        return 0;
    }
}
