// SPDX-License-Identifier: MIT
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Xunit;

namespace Kiln.Contract.Tests;

/// <summary>Ground decals over the relay (since 1.0): a relayed effect with decals goes to Kiln players who arrive after the play, with the age it has
/// by then, and to nobody twice. The server's view of its clients is replaced (who is connected, where they are, what is sent to whom): no network,
/// no game. `age` of a relayed effect is read and refused here too.</summary>
public sealed unsafe class VfxDecalRelayTests : FakeTableTest
{
    private static readonly VfxId Pool = VfxId.Named("decal-relay-test", "pool"), Spark = VfxId.Named("decal-relay-test", "spark"),
        Geyser = VfxId.Named("decal-relay-test", "geyser");  // 10 s at speed 1: 8 s on the play's clock ("time": "speed"), and 2 s until the last drop is gone
    private static readonly WorldPosition Here = new(10, 20, 30);
    private const float PoolLength = 20;
    private static int _plays;
    private static uint _state;
    private static ClientState _session;
    private static readonly List<VfxNative.Play> Played = [];
    private static readonly Dictionary<uint, (VfxState State, bool Attached)> Live = [];  // kiln.vfx's own answer for one handle
    private static readonly List<(uint Handle, int Immediate)> Stops = [];

    private readonly List<VfxRelay.Viewer> _viewers = [];
    private readonly List<(object Peer, VfxRelay.PlayMsg Msg)> _sent = [];
    private readonly Dictionary<EntityId, WorldPosition> _entities = [];

    public VfxDecalRelayTests()
    {
        _plays = 0;
        _state = (uint)VfxState.Playing;
        Played.Clear();
        Live.Clear();
        Stops.Clear();
        Swap(typeof(VfxRelay), nameof(VfxRelay.NowOverride), 1000.0);
        VfxRelay.ForgetRecords();
        var client = typeof(Client).GetField("_table", BindingFlags.Static | BindingFlags.NonPublic)!;
        Swap(typeof(Client), "_table", Pointer.Box(null, client.FieldType));  // a dedicated server
        Swap(typeof(VfxNative), "_table", Box<VfxNative.Table>(null));
        Swap(typeof(VfxNative), "_looked", 1);
        Swap(typeof(VfxRelay), nameof(VfxRelay.Viewers), (Func<List<VfxRelay.Viewer>>)(() => [.. _viewers]));
        Swap(typeof(VfxRelay), nameof(VfxRelay.SendPlay), (Func<VfxRelay.Viewer, VfxRelay.PlayMsg, bool>)((v, m) =>
        {
            _sent.Add((v.Peer, m));
            return true;
        }));
        Swap(typeof(VfxRelay), nameof(VfxRelay.EntityAt), (Func<EntityId, WorldPosition?>)(e => _entities.TryGetValue(e, out var p) ? p : null));
        VfxRelay.NoteDecals(Pool.Guid, new(PoolLength));
        VfxRelay.NoteDecals(Geyser.Guid, new(3, Emission: 8, After: 2));
        VfxRelay.NoteDecals(Spark.Guid, null);
    }

    private object Join(double x, object? peer = null)
    {
        peer ??= new object();
        _viewers.RemoveAll(v => ReferenceEquals(v.Peer, peer));
        _viewers.Add(new VfxRelay.Viewer(peer, new WorldPosition(x, 20, 30)));
        return peer;
    }

    private static float? Age(VfxRelay.PlayMsg m) =>
        m.Params.Where(p => p.Hash == VfxParam.Fnv1a("age")).Select(p => (float?)BitConverter.ToSingle(p.Data)).SingleOrDefault();

    [Fact]
    public void A_player_who_comes_later_gets_a_running_decal_effect_once_with_its_age()
    {
        var first = Join(12);
        var h = Vfx.PlayAt(Pool, Here, parameters: new VfxParams().Set("size", 2f));
        VfxRelay.Resend();
        Assert.Equal([first], _sent.Select(s => s.Peer));  // who got it with the play is not sent it again

        VfxRelay.NowOverride = 1005;
        var late = Join(20);
        VfxRelay.Resend();
        Assert.Equal(2, _sent.Count);
        var (peer, m) = _sent[^1];
        Assert.Same(late, peer);
        Assert.Equal((VfxRelay.KindAt, Pool.Guid, h.Value, 0L, Here), (m.Kind, m.Vfx, m.Token, m.LifetimeNs, m.At));
        Assert.Equal(5f, Age(m));
        Assert.Contains(m.Params, p => p.Hash == VfxParam.Fnv1a("size"));
        VfxRelay.Resend();
        Assert.Equal(2, _sent.Count);
    }

    [Fact]
    public void The_server_takes_the_blocks_length_and_sends_what_is_left_of_a_given_lifetime()
    {
        var own = Vfx.PlayAt(Pool, Here);
        var given = Vfx.PlayAt(Pool, Here, lifetime: TimeSpan.FromSeconds(8));
        var aged = Vfx.PlayAt(Pool, Here, parameters: new VfxParams().Set("age", 15f));  // 5 s are left of it
        VfxRelay.NowOverride = 1003;
        Join(10);
        VfxRelay.Resend();
        var sent = _sent.ToDictionary(s => s.Msg.Token, s => s.Msg);
        Assert.Equal((0L, 3f), (sent[own.Value].LifetimeNs, Age(sent[own.Value])));
        Assert.Equal((5_000_000_000L, 3f), (sent[given.Value].LifetimeNs, Age(sent[given.Value])));
        Assert.Equal((0L, 18f), (sent[aged.Value].LifetimeNs, Age(sent[aged.Value])));

        VfxRelay.NowOverride = 1009;
        Assert.Equal((VfxState.Playing, VfxState.Stopped, VfxState.Stopped), (Vfx.State(own), Vfx.State(given), Vfx.State(aged)));
        _sent.Clear();
        Join(10);
        VfxRelay.Resend();
        Assert.Equal([own.Value], _sent.Select(s => s.Msg.Token));
        VfxRelay.NowOverride = 1021;
        Assert.Equal(VfxState.Stopped, Vfx.State(own));  // the block's 20 s, not the 60 s of an effect the server knows nothing of
    }

    [Theory]
    [InlineData(null, 0f, 10)]
    [InlineData(1f, 0f, 10)]
    [InlineData(0.5f, 0f, 18)]
    [InlineData(2f, 0f, 6)]
    [InlineData(0.5f, 7f, 11)]   // what its `age` says it has lived comes off
    [InlineData(2f, 5f, 1)]
    [InlineData(1000f, 0f, 3)]   // held to 16, and never shorter than what does not follow the speed
    [InlineData(0f, 0f, 130)]    // held to 1/16
    [InlineData(-1f, 0f, 130)]
    [InlineData(float.NaN, 0f, 10)]
    public void An_effect_whose_emitters_follow_the_speed_ends_at_the_speed_it_was_played_with(float? speed, float age, double seconds)
    {
        var values = new VfxParams();
        if (speed is { } v) values.Set("speed", v);
        if (age > 0) values.Set("age", age);
        var h = Vfx.PlayAt(Geyser, Here, parameters: values);
        var given = Vfx.PlayAt(Geyser, Here, lifetime: TimeSpan.FromSeconds(4), parameters: new VfxParams().Set("speed", speed ?? 1));

        VfxRelay.NowOverride = 1000 + seconds - 0.01;
        Assert.Equal(VfxState.Playing, Vfx.State(h));
        Join(10);
        VfxRelay.Resend();
        var m = Assert.Single(_sent, s => s.Msg.Token == h.Value).Msg;   // who comes in its last moment is sent it, and its game takes the length at that speed
        Assert.Equal(0, m.LifetimeNs);
        VfxRelay.NowOverride = 1000 + seconds + 0.01;
        Assert.Equal(VfxState.Stopped, Vfx.State(h));
        _sent.Clear();
        Join(10);
        VfxRelay.Resend();
        Assert.DoesNotContain(_sent, s => s.Msg.Token == h.Value);

        VfxRelay.NowOverride = 1003.9;
        Assert.Equal(VfxState.Playing, Vfx.State(given));   // a lifetime the play gave is as long at any speed
        VfxRelay.NowOverride = 1004.1;
        Assert.Equal(VfxState.Stopped, Vfx.State(given));
    }

    [Fact]
    public void A_later_speed_does_not_move_the_end_for_anybody()
    {
        Swap(typeof(VfxRelay), "_channel", VfxRelay.Register(new NetChannel(VfxRelay.ChannelName, VfxRelay.ChannelVersion, false, null, 65536)));
        var h = Vfx.PlayAt(Geyser, Here);
        VfxRelay.NowOverride = 1004;
        Vfx.Set(h, "speed", 0.5f);
        Join(10);
        VfxRelay.Resend();
        var m = Assert.Single(_sent).Msg;
        Assert.Equal((6_000_000_000L, 4f), (m.LifetimeNs, Age(m)));   // it would take 18 s for one that starts at half speed: it is told the 6 that are left
        VfxRelay.NowOverride = 1009.9;
        Assert.Equal(VfxState.Playing, Vfx.State(h));
        VfxRelay.NowOverride = 1010.1;
        Assert.Equal(VfxState.Stopped, Vfx.State(h));
    }

    [Fact]
    public void A_player_who_walks_into_range_gets_it_and_the_plays_radius_holds()
    {
        var walker = Join(500);
        var near = Vfx.PlayAt(Pool, Here, lifetime: Vfx.UntilStopped);
        var everyone = VfxRelay.Play(VfxRelay.KindAt, Pool.Guid, Here, null, 1f, EntityId.None, Slot.Root, default, -1, null, -1, EntityId.None);
        var close = VfxRelay.Play(VfxRelay.KindAt, Pool.Guid, Here, null, 1f, EntityId.None, Slot.Root, default, -1, null, 5, EntityId.None);
        Assert.Equal([everyone.Value], _sent.Select(s => s.Msg.Token));
        _sent.Clear();
        VfxRelay.NowOverride = 1100;
        Join(100, walker);
        VfxRelay.Resend();
        Assert.Equal([near.Value], _sent.Select(s => s.Msg.Token));
        _sent.Clear();
        Join(13, walker);
        VfxRelay.Resend();
        Assert.Equal([close.Value], _sent.Select(s => s.Msg.Token));
        Assert.Equal(100f, Age(_sent[0].Msg));
    }

    [Fact]
    public void A_moved_effect_is_sent_from_where_it_is_now_and_one_on_an_entity_from_the_entity()
    {
        Swap(typeof(VfxRelay), "_channel", VfxRelay.Register(new NetChannel(VfxRelay.ChannelName, VfxRelay.ChannelVersion, false, null, 65536)));
        var h = Vfx.PlayAt(Pool, Here, lifetime: Vfx.UntilStopped);
        var there = new WorldPosition(1000, 20, 30);
        Assert.Equal(VfxMoveResult.Sent, Vfx.Move(h, there));
        var bearer = new EntityId(0x55);
        _entities[bearer] = new WorldPosition(2000, 20, 30);
        var on = VfxRelay.Play(VfxRelay.KindOn, Pool.Guid, new WorldPosition(2000, 20, 30), null, 1f, bearer, Slot.HandL, default, -1, null, 0, EntityId.None);

        Join(10);  // where the first was played: nothing is there any more
        VfxRelay.Resend();
        Assert.Empty(_sent);
        Join(1001);
        VfxRelay.Resend();
        Assert.Equal((h.Value, there), (_sent[^1].Msg.Token, _sent[^1].Msg.At));
        _entities[bearer] = new WorldPosition(3000, 20, 30);  // the entity walked on
        Join(3002);
        VfxRelay.Resend();
        Assert.Equal((on.Value, VfxRelay.KindOn, new WorldPosition(3000, 20, 30), bearer),
            (_sent[^1].Msg.Token, _sent[^1].Msg.Kind, _sent[^1].Msg.At, _sent[^1].Msg.Entity));
        _entities.Clear();  // and is gone
        var count = _sent.Count;
        Join(3002);
        VfxRelay.Resend();
        Assert.Equal(count, _sent.Count);
    }

    [Fact]
    public void Stopped_unloaded_one_players_own_and_effects_without_decals_are_not_sent_again()
    {
        var stopped = Vfx.PlayAt(Pool, Here, lifetime: Vfx.UntilStopped);
        Vfx.Stop(stopped);
        Vfx.PlayFor(new EntityId(7), Pool, Here, lifetime: Vfx.UntilStopped);
        Vfx.PlayAt(Spark, Here, lifetime: Vfx.UntilStopped);
        Vfx.PlayAt(Pool, Here, lifetime: Vfx.UntilStopped);  // of the mod that unloads
        Mod.Retire();
        Join(10);
        VfxRelay.Resend();
        Assert.Empty(_sent);
    }

    // A pool can lie for as long as its block says, up to a day: the unload tells the clients, as it does for a loop.
    [Fact]
    public void An_unload_stops_the_decal_effects_that_still_run_on_the_clients()
    {
        Swap(typeof(VfxRelay), "_channel", VfxRelay.Register(new NetChannel(VfxRelay.ChannelName, VfxRelay.ChannelVersion, false, null, 65536)));
        var entity = new EntityId(55);
        _entities[entity] = Here;
        Vfx.PlayAt(Pool, Here, lifetime: TimeSpan.FromSeconds(2));  // over by the unload
        VfxRelay.NowOverride = 1003;
        Vfx.PlayAt(Pool, Here);
        VfxRelay.Play(VfxRelay.KindOn, Pool.Guid, Here, null, 1f, entity, Slot.Root, default, 600_000_000_000L, null, 0, EntityId.None);
        Vfx.PlayFor(new EntityId(7), Pool, Here);
        Vfx.PlayAt(Pool, Here, lifetime: Vfx.UntilStopped);  // a loop, stopped once and not twice
        Vfx.PlayAt(Spark, Here);  // no decals: it ends by itself in seconds, as in 0.x
        try
        {
            Mod.Retire();
            Assert.Equal(4, VfxRelay.QueuedStops);
        }
        finally
        {
            while (VfxRelay.QueuedStops > 0) VfxRelay.Flush();  // the queue is static: nothing left for the next test
        }
    }

    [Fact]
    public void A_thousand_effects_reach_a_player_who_joins_a_few_at_a_time_nearest_first()
    {
        var played = new List<uint>();
        for (var i = 0; i < 1000; i++) played.Add(Vfx.PlayAt(Pool, new WorldPosition(10 + i * 0.1, 20, 30), lifetime: Vfx.UntilStopped).Value);
        Join(10);
        VfxRelay.Resend();
        Assert.Equal(played.Take(VfxRelay.ResendPerPeer), _sent.Select(s => s.Msg.Token));
        for (var pass = 1; pass < 32; pass++) VfxRelay.Resend();
        Assert.Equal(played, _sent.Select(s => s.Msg.Token));
    }

    [Fact]
    public void A_server_reads_the_age_now_and_refuses_to_set_it()
    {
        HostAccess.Current = HostAccess.CreateContext(new ModInfo("relay-ager", "Ager", "1.0.0", "."), 78, ".");
        var h = Vfx.PlayAt(Pool, Here, lifetime: Vfx.UntilStopped);
        var aged = Vfx.PlayAt(Spark, Here, parameters: new VfxParams().Set("age", 3f), lifetime: Vfx.UntilStopped);  // any Kiln effect
        VfxRelay.NowOverride = 1007.5;
        Assert.True(Vfx.TryGet(h, "age", out float age));
        Assert.Equal(7.5f, age);
        Assert.True(Vfx.TryGet(aged, "age", out age));
        Assert.Equal(10.5f, age);
        Vfx.Set(h, "age", 1f);
        Assert.True(Vfx.TryGet(h, "age", out age));
        Assert.Equal(7.5f, age);
        Assert.Single(Backend.Lines, l => l.Contains("relay-ager") && l.Contains("give it at the start"));
        // a game VFX's own parameter of that name is its own
        var game = Vfx.PlayAt(VfxId.Of(Guid.NewGuid()), Here, lifetime: Vfx.UntilStopped);
        Assert.False(Vfx.TryGet(game, "age", out age));
        Vfx.Set(game, "age", 4f);
        Assert.True(Vfx.TryGet(game, "age", out age));
        Assert.Equal(4f, age);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeStatus(VfxNative.Status* s)
    {
        s->Flags = VfxNative.HasGuard | VfxNative.HasPlay | VfxNative.HasStrictAttach;
        return VfxNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint FakePlay(ulong owner, VfxNative.Play* p)
    {
        Played.Add(*p);
        return (uint)++_plays;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint FakeState(uint h) => Live.TryGetValue(h, out var l) ? (uint)l.State : _state;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeInfo(uint h, VfxNative.Info* i)
    {
        if (!Live.TryGetValue(h, out var l)) return VfxNative.NotFound;
        i->State = (uint)l.State;
        i->Flags = l.Attached ? 1u : 2u;
        return VfxNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeStop(uint h, int immediate)
    {
        Stops.Add((h, immediate));
        Live[h] = (VfxState.Stopped, false);
        return VfxNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeBind(uint h, byte* guid) => VfxNative.Ok;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeClientState(ClientStateMirror* s)
    {
        s->Side = 1;  // a game client
        s->Session = (uint)_session;
        s->LocalPlayer = Host.Value;
        s->Flags = 1;  // the local player is known
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static byte FakeOnClientThread() => 0;  // the server world's code

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeSetParam(uint h, uint hash, uint type, void* data, nuint size) => VfxNative.Ok;

    [Fact]
    public void A_client_drops_a_token_it_already_plays()
    {
        KilnVfx();
        var m = new VfxRelay.PlayMsg(VfxRelay.KindAt, Pool.Guid, Here, Quaternion.Identity, 1f, EntityId.None, 0, default, default, Quaternion.Identity,
            0, VfxCore.RemoteBit | 77, []);
        var first = VfxRelay.Deliver(m);
        Assert.Equal(first, VfxRelay.Deliver(m));
        Assert.Equal(1, _plays);
        _state = (uint)VfxState.Stopped;  // over here: the same token again is a new start
        VfxRelay.Deliver(m);
        Assert.Equal(2, _plays);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ClientStateMirror
    {
        public uint Size, Side, Session, Generation, LocalPlayer, Flags, ClientSession, ServerSession;
        public ulong ClientSteps, ServerSteps;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ClientTableMirror
    {
        public ServiceHeader Header;
        public delegate* unmanaged[Cdecl]<ClientStateMirror*, int> State;
        public nint SubscribeTick, Unsubscribe, Post;
        public delegate* unmanaged[Cdecl]<byte> OnClientThread;
        public nint ClientWorld;
    }

    private static readonly EntityId Bearer = new(0x55), Host = new(0x77);

    // kiln.vfx as a fake: what is played, stopped, and what it says of each handle
    private void KilnVfx()
    {
        var t = Alloc<VfxNative.Table>();
        t->Header = new ServiceHeader { Size = (uint)sizeof(VfxNative.Table), Version = 1 };
        t->GetStatus = &FakeStatus;
        t->Play = &FakePlay;
        t->State = &FakeState;
        t->SetParam = &FakeSetParam;
        t->GetInfo = &FakeInfo;
        t->Stop = &FakeStop;
        t->BindGuid = &FakeBind;
        Swap(typeof(VfxNative), "_table", Box(t));
        SlotTypes.Reflect(Backend, [("Root", 0)]);
    }

    private static VfxHandle Ring(EntityId on, long lifetimeNs = -1) => VfxRelay.Play(VfxRelay.KindOn, Pool.Guid, Here, null, 1f, on, Slot.Root,
        default, lifetimeNs, null, 0, EntityId.None);

    private List<VfxRelay.PlayMsg> SentAt(double now)
    {
        _sent.Clear();
        VfxRelay.NowOverride = now;
        VfxRelay.Resend();
        return [.. _sent.Select(s => s.Msg)];
    }

    [Fact]
    public void An_effect_on_an_entity_is_sent_again_while_it_runs()
    {
        _entities[Bearer] = Here;
        Join(12);
        var on = Ring(Bearer);
        Vfx.PlayAt(Pool, Here, lifetime: Vfx.UntilStopped);  // one on the ground stays where it is: once is enough
        Assert.Equal(2, _sent.Count);
        Assert.Empty(SentAt(1000.5));
        // soon after the play: a client that got the entity after the effect plays it at the position, and it must follow
        var m = Assert.Single(SentAt(1001));
        Assert.Equal((on.Value, VfxRelay.KindOn, 1f), (m.Token, m.Kind, Age(m)));
        Assert.Empty(SentAt(1004));
        // then now and again: a client loses the entity, and the effect with it, when it goes out of sight
        Assert.Equal([on.Value], SentAt(1006).Select(x => x.Token));
        _entities[Bearer] = new WorldPosition(900, 20, 30);
        Assert.Empty(SentAt(1050));
        _entities[Bearer] = Here;
        Assert.Equal([on.Value], SentAt(1050.5).Select(x => x.Token));
        Vfx.Stop(on);
        Assert.Empty(SentAt(1100));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void An_effect_on_an_entity_is_not_sent_again_for_another_entity_that_got_its_id(bool delayedStamp)
    {
        // the bearer went and another entity got its id: the clients and the host played the effect on that one
        ulong serial = delayedStamp ? 0u : 7u;
        Swap(typeof(VfxRelay), nameof(VfxRelay.SerialOf), (Func<EntityId, ulong>)(e => e == Bearer ? serial : 0));
        _entities[Bearer] = Here;
        Join(12);
        var on = Ring(Bearer);
        serial = 7;
        Assert.Single(SentAt(1001));  // the same bearer: sent again, to follow it
        serial = 8;                   // another one has the id now, in the same place
        Assert.Empty(SentAt(1006));
        Assert.Empty(SentAt(1011));
        Assert.Equal(VfxState.Playing, Vfx.State(on));  // its mod still has to stop it
    }

    [Fact]
    public void What_a_player_lacks_goes_before_what_is_sent_again()
    {
        var peer = Join(90);
        for (var i = 0; i < 40; i++)
        {
            var on = new EntityId(0x100u + (uint)i);
            _entities[on] = new WorldPosition(100, 20, 30);
            Ring(on);
        }
        var pools = Enumerable.Range(0, 5).Select(i => Vfx.PlayAt(Pool, new WorldPosition(220 + i, 20, 30), lifetime: Vfx.UntilStopped).Value).ToList();
        Join(150, peer);  // the rings are 50 m away, the pools 70
        var sent = SentAt(1010).Select(m => m.Token).ToList();
        Assert.Equal(VfxRelay.ResendPerPeer, sent.Count);
        Assert.Equal(pools, sent.Take(5));
        Assert.Equal(13, SentAt(1010.5).Count);  // the other rings: each once in 5 s
        Assert.Empty(SentAt(1011));
    }

    [Fact]
    public void An_entity_that_is_gone_is_not_looked_for_for_ever()
    {
        var asked = 0;
        Swap(typeof(VfxRelay), nameof(VfxRelay.EntityAt), (Func<EntityId, WorldPosition?>)(e =>
        {
            asked++;
            return _entities.TryGetValue(e, out var p) ? p : null;
        }));
        _entities[Bearer] = Here;
        Join(12);
        var on = Ring(Bearer);
        _entities.Clear();
        SentAt(1001);
        _entities[Bearer] = Here;  // it was away for a moment
        Assert.Equal([on.Value], SentAt(1005).Select(m => m.Token));
        _entities.Clear();
        SentAt(1006);
        SentAt(1070);
        asked = 0;
        Assert.Empty(SentAt(1071));
        Assert.Equal(0, asked);
        Assert.Equal(VfxState.Playing, Vfx.State(on));  // its mod still has to stop it
    }

    [Fact]
    public void A_client_plays_an_effect_on_an_entity_again_until_it_follows()
    {
        const uint kinds = VfxNative.On | VfxNative.At | VfxNative.Verify;
        KilnVfx();
        VfxRelay.PlayMsg Msg(uint token, Guid vfx, float? age) => new(VfxRelay.KindOn, vfx, Here, Quaternion.Identity, 1f, Bearer, (byte)Slot.Root, default, default,
            Quaternion.Identity, -1, VfxCore.RemoteBit | token, age is { } a ? [VfxParam.Of("age", a)] : []);

        // the play itself: at the position while the entity is not here, as every PlayOn
        var first = VfxRelay.Deliver(Msg(80, Pool.Guid, null));
        Assert.Equal(kinds, Played[^1].Flags & kinds);
        Live[first.Value] = (VfxState.Playing, false);
        // sent again: that copy would stay behind, so it goes, and the next one only starts on the entity
        var second = VfxRelay.Deliver(Msg(80, Pool.Guid, 1));
        Assert.NotEqual(first, second);
        Assert.Equal([(first.Value, 1)], Stops);
        Assert.Equal(VfxNative.On | VfxNative.Verify, Played[^1].Flags & kinds);
        Live[second.Value] = (VfxState.Pending, false);
        Assert.Equal(second, VfxRelay.Deliver(Msg(80, Pool.Guid, 6)));  // still waits for the game
        Live[second.Value] = (VfxState.Failed, false);  // the entity is still not here
        var third = VfxRelay.Deliver(Msg(80, Pool.Guid, 11));
        Assert.Equal(VfxNative.On | VfxNative.Verify, Played[^1].Flags & kinds);
        Live[third.Value] = (VfxState.Playing, true);
        Assert.Equal(third, VfxRelay.Deliver(Msg(80, Pool.Guid, 16)));  // it follows
        Assert.Equal(3, Played.Count);
        Live[third.Value] = (VfxState.Stopped, true);  // the entity went out of sight
        VfxRelay.Deliver(Msg(80, Pool.Guid, 21));
        Assert.Equal((4, VfxNative.On | VfxNative.Verify), (Played.Count, Played[^1].Flags & kinds));
        Assert.Single(Stops);

        // a player who comes later never sees it lie where the entity was
        VfxRelay.Deliver(Msg(81, Pool.Guid, 30));
        Assert.Equal(VfxNative.On | VfxNative.Verify, Played[^1].Flags & kinds);
        // an effect without decals is sent once: a mod's own `age` changes nothing for it
        VfxRelay.Deliver(Msg(82, Spark.Guid, 2));
        Assert.Equal(kinds, Played[^1].Flags & kinds);
    }

    [Fact]
    public void A_hosts_own_copies_of_effects_that_ended_are_not_kept()
    {
        // each relayed effect a hosting client plays itself was noted by token and forgotten only by a stop: every spark of a
        // long session stayed
        KilnVfx();
        var field = typeof(Client).GetField("_table", BindingFlags.Static | BindingFlags.NonPublic)!;
        var c = Alloc<ClientTableMirror>();
        c->Header = new ServiceHeader { Size = (uint)sizeof(ClientTableMirror), Version = 1 };
        c->State = &FakeClientState;
        c->OnClientThread = &FakeOnClientThread;
        Swap(typeof(Client), "_table", Pointer.Box(c, field.FieldType));
        _session = ClientState.Hosting;
        for (var i = 0; i < 3000; i++)
        {
            Vfx.PlayAt(Spark, Here);
            Live[(uint)_plays] = (VfxState.Stopped, false);  // it ended
        }
        Assert.True(VfxRelay.HostLocalCount <= VfxRelay.HostLocalPruneAt, $"{VfxRelay.HostLocalCount} kept");
    }

    [Fact]
    public void A_hosts_own_copy_follows_too()
    {
        KilnVfx();
        var field = typeof(Client).GetField("_table", BindingFlags.Static | BindingFlags.NonPublic)!;
        var c = Alloc<ClientTableMirror>();
        c->Header = new ServiceHeader { Size = (uint)sizeof(ClientTableMirror), Version = 1 };
        c->State = &FakeClientState;
        c->OnClientThread = &FakeOnClientThread;
        Swap(typeof(Client), "_table", Pointer.Box(c, field.FieldType));
        _session = ClientState.Hosting;
        Swap(typeof(VfxRelay), "_channel", VfxRelay.Register(new NetChannel(VfxRelay.ChannelName, VfxRelay.ChannelVersion, false, null, 65536)));
        Swap(typeof(VfxRelay), nameof(VfxRelay.Viewers), typeof(VfxRelay).GetMethod("ServerViewers", BindingFlags.Static | BindingFlags.NonPublic)!
            .CreateDelegate<Func<List<VfxRelay.Viewer>>>());
        _entities[Bearer] = Here;
        _entities[Host] = Here;
        var on = Ring(Bearer);
        Vfx.PlayAt(Pool, Here, lifetime: Vfx.UntilStopped);
        Assert.Equal(2, Played.Count);
        Live[1] = (VfxState.Playing, false);  // the entity was not in the host's client world yet
        Live[2] = (VfxState.Playing, false);
        Assert.Empty(SentAt(1001));  // nothing goes over the network for it
        Assert.Equal((3, VfxNative.On | VfxNative.Verify), (Played.Count, Played[^1].Flags & (VfxNative.On | VfxNative.At | VfxNative.Verify)));
        Assert.Equal([(1u, 1)], Stops);
        Live[3] = (VfxState.Playing, true);
        SentAt(1006);
        Assert.Equal(3, Played.Count);
        Live[3] = (VfxState.Stopped, true);
        SentAt(1011);
        Assert.Equal(4, Played.Count);
        Vfx.Stop(on);
        Assert.Equal((4u, 0), Stops[^1]);  // the newest copy is the one a stop ends
    }

    [Fact]
    public void Age_above_one_million_is_not_clamped_by_the_relay()
    {
        var h = Vfx.PlayAt(Pool, Here, lifetime: Vfx.UntilStopped, parameters: new VfxParams().Set("age", 1_500_000f));
        VfxRelay.NowOverride = 1010;
        Join(10);
        VfxRelay.Resend();
        var m = Assert.Single(_sent, s => s.Msg.Token == h.Value).Msg;
        Assert.Equal(1_500_010f, Age(m));
    }
}
