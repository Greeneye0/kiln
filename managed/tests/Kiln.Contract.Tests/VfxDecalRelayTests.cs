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
    private static readonly VfxId Pool = VfxId.Named("decal-relay-test", "pool"), Spark = VfxId.Named("decal-relay-test", "spark");
    private static readonly WorldPosition Here = new(10, 20, 30);
    private const float PoolLength = 20;
    private static int _plays;
    private static uint _state;

    private readonly List<VfxRelay.Viewer> _viewers = [];
    private readonly List<(object Peer, VfxRelay.PlayMsg Msg)> _sent = [];
    private readonly Dictionary<EntityId, WorldPosition> _entities = [];

    public VfxDecalRelayTests()
    {
        _plays = 0;
        _state = (uint)VfxState.Playing;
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
        VfxRelay.NoteDecals(Pool.Guid, PoolLength);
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
    private static uint FakePlay(ulong owner, VfxNative.Play* p) => (uint)++_plays;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint FakeState(uint h) => _state;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeSetParam(uint h, uint hash, uint type, void* data, nuint size) => VfxNative.Ok;

    [Fact]
    public void A_client_drops_a_token_it_already_plays()
    {
        var t = Alloc<VfxNative.Table>();
        t->Header = new ServiceHeader { Size = (uint)sizeof(VfxNative.Table), Version = 1 };
        t->GetStatus = &FakeStatus;
        t->Play = &FakePlay;
        t->State = &FakeState;
        t->SetParam = &FakeSetParam;
        Swap(typeof(VfxNative), "_table", Box(t));
        var m = new VfxRelay.PlayMsg(VfxRelay.KindAt, Pool.Guid, Here, Quaternion.Identity, 1f, EntityId.None, 0, default, default, Quaternion.Identity,
            0, VfxCore.RemoteBit | 77, []);
        var first = VfxRelay.Deliver(m);
        Assert.Equal(first, VfxRelay.Deliver(m));
        Assert.Equal(1, _plays);
        _state = (uint)VfxState.Stopped;  // over here: the same token again is a new start
        VfxRelay.Deliver(m);
        Assert.Equal(2, _plays);
    }
}
