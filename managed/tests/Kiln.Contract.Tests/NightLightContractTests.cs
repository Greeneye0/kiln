// SPDX-License-Identifier: MIT
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Xunit;

namespace Kiln.Contract.Tests;

/// <summary>NightLight and ClientNightLight on a fake kiln.nightlight table (native/core/abi/services/kiln_nightlight.h), and the
/// server's way to a player over Kiln.Network's real engine on a loopback: one hold per mod, the newest wins and the one beneath
/// comes back, a player's own goes before everyone's, holds end with their mod and their player, and the game is told only when
/// what is in force changes.</summary>
public sealed unsafe class NightLightContractTests : FakeTableTest
{
    private sealed record Given(bool GameNight, float Moon, float Sky, float Ambient, float FogGlow, float EyeLimit, float Fade);

    private static readonly List<Given> Set = [];
    private static byte _hooked = 1, _available = 1, _source = 2;
    private static int _setRc;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeSet(NightLightNative.Values* v, float fade)
    {
        Set.Add(v == null ? new Given(true, 1, 1, 1, 1, 0, fade) : new Given(false, v->Moon, v->Sky, v->Ambient, v->FogGlow, v->EyeLimit, fade));
        Assert.True(v == null || v->Size == sizeof(NightLightNative.Values));
        return _setRc;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeStatus(NightLightNative.Status* s)
    {
        var size = s->Size;
        *s = default;
        s->Size = size;
        (s->Available, s->FogAvailable, s->Hooked, s->Drawing) = (_available, _available, _hooked, 1);
        (s->EyeKnown, s->EyeBrightness, s->EyeExposure, s->EyeUsed, s->EyeLimit, s->EyeShare, s->Night) = (1, -5f, 4f, 2.5f, 2.25f, 1f, 1f);
        (s->Moon, s->Sky, s->Ambient, s->FogGlow, s->EyeBlack) = (0.5f, 0.6f, 0.7f, 0.8f, 0.4f);  // half way there
        (s->LimitSource, s->SkyPercent) = (_source, 40);
        if (_available == 0) "not this game build"u8.CopyTo(new Span<byte>(s->Reason, 160));
        return 0;
    }

    private readonly ModContext _other = HostAccess.CreateContext(new ModInfo("second", "Second Mod", "1.0.0", "."), 78, ".");

    public NightLightContractTests()
    {
        Set.Clear();
        (_hooked, _available, _setRc, _source) = (1, 1, 0, 2);
        NightLightRelay.ResetForTests();
        var table = Alloc<NightLightNative.Table>();
        table->Header = new ServiceHeader { Size = (uint)sizeof(NightLightNative.Table), Version = NightLightNative.Version };
        table->Set = &FakeSet;
        table->GetStatus = &FakeStatus;
        Serve(NightLightNative.Name, table, typeof(NightLightNative), "_table");
        Swap(typeof(NightLightNative), "_looked", 0);
    }

    public override void Dispose()
    {
        NightLightRelay.ResetForTests();
        base.Dispose();
    }

    private static void As(ModContext mod, Action work)
    {
        var was = HostAccess.Current;
        HostAccess.Current = mod;
        try { work(); }
        finally { HostAccess.Current = was; }
    }

    [Fact]
    public void The_table_is_the_headers() => Assert.Equal((24, 216, 24), NightLightNative.Sizes);

    [Fact]
    public void Nothing_reaches_the_game_before_the_first_hold_and_the_same_night_is_given_once()
    {
        NightLightRelay.Apply();
        NightLightRelay.Apply(retryNow: true);
        ClientNightLight.Release();
        Assert.Empty(Set);

        ClientNightLight.Hold(0.25f);
        Assert.Equal(new Given(false, 0.25f, 0.25f, 1, 0.25f, 0, 2), Assert.Single(Set));
        ClientNightLight.Hold(0.25f);
        NightLightRelay.Apply();
        NightLightRelay.Apply(retryNow: true);
        Assert.Single(Set);

        ClientNightLight.Hold(new NightLightOptions { Moon = 0, Ambient = 0.5f, EyeLimit = 1.5f, Fade = TimeSpan.FromSeconds(5) });
        Assert.Equal(new Given(false, 0, 1, 0.5f, 1, 1.5f, 5), Set[^1]);
        ClientNightLight.Release();
        Assert.Equal(new Given(true, 1, 1, 1, 1, 0, 5), Set[^1]);  // back over the released hold's fade
        NightLightRelay.Apply(retryNow: true);
        Assert.Equal(3, Set.Count);
    }

    [Fact]
    public void The_newest_hold_wins_and_the_one_beneath_comes_back_and_a_mod_takes_its_holds_with_it()
    {
        ClientNightLight.Hold(0.5f);
        As(_other, () => ClientNightLight.Hold(0.2f));
        Assert.Equal(0.2f, Set[^1].Moon);
        var state = ClientNightLight.State;
        Assert.Equal((true, "second", "Second Mod", false, 0.2f), (state.Held, state.HeldBy, state.DisplayName, state.FromServer, state.Moon));
        Assert.Equal(0.5f, state.OwnHold!.Moon);  // the calling mod's, though another is in force

        As(_other, ClientNightLight.Release);
        Assert.Equal(0.5f, Set[^1].Moon);
        Assert.Equal("writer", ClientNightLight.State.HeldBy);

        As(_other, () => ClientNightLight.Hold(0.1f));
        _other.Retire();
        Assert.Equal(0.5f, Set[^1].Moon);
        Mod.Retire();
        Assert.True(Set[^1].GameNight);
        var none = new NightLightState();
        Assert.Equal(none, ClientNightLight.State);
        Assert.Equal((false, "", "The game's night"), (none.Held, none.HeldBy, none.DisplayName));
    }

    /// <summary>Seen in a real game (2026-12-25): a hold from a System.Threading.Timer had no mod. It was called Kiln's, would have
    /// outlived the mod, and was one with every other mod's hold made that way.</summary>
    [Fact]
    public void A_hold_from_a_mods_own_thread_is_the_mods()
    {
        void OnThreadOf(ModContext mod, Action work)
        {
            // as a timer or a task made in a mod's handler runs: the flow is the mod's, CurrentMod is empty
            Exception? failed = null;
            var before = ModAttribution.Enter(mod);
            Backend.TickThread = false;  // as a timer's thread in the game (unless told, the fake says every thread ticks)
            try
            {
                var t = new Thread(() => { try { work(); } catch (Exception e) { failed = e; } });
                t.Start();
                t.Join();
            }
            finally
            {
                Backend.TickThread = true;
                ModAttribution.Restore(before);
            }
            if (failed is not null) throw failed;
        }

        NightLightRelay.LocalState = static () => (true, EntityId.None);
        OnThreadOf(_other, () => ClientNightLight.Hold(0.25f));
        Assert.Equal(("second", "Second Mod"), (ClientNightLight.State.HeldBy, ClientNightLight.State.DisplayName));
        OnThreadOf(_other, () => Assert.Equal(0.25f, ClientNightLight.State.OwnHold!.Moon));
        OnThreadOf(Mod, () => ClientNightLight.Hold(0.5f));  // beside it, not in its place
        OnThreadOf(Mod, ClientNightLight.Release);
        Assert.Equal((0.25f, "second"), (ClientNightLight.State.Moon, ClientNightLight.State.HeldBy));

        OnThreadOf(_other, () => NightLight.Hold(0.1f));
        Assert.Equal((0.1f, "second"), (NightLight.State.Moon, NightLight.State.HeldBy));
        OnThreadOf(_other, () => Assert.Equal(0.1f, NightLight.State.OwnHold!.Moon));
        _other.Retire();
        Assert.False(NightLight.State.Held);
        Assert.True(Set[^1].GameNight);
    }

    [Fact]
    public void A_host_draws_its_servers_holds_and_a_players_own_goes_before_everyones()
    {
        var me = new EntityId(5);
        NightLightRelay.LocalState = () => (true, me);
        NightLight.Hold(0.5f);
        Assert.Equal(0.5f, Set[^1].Moon);
        NightLight.HoldFor(me, NightLightOptions.Of(0.1f));
        Assert.Equal(0.1f, Set[^1].Moon);
        As(_other, () => NightLight.Hold(0.3f));
        Assert.Equal(0.1f, Set[^1].Moon);  // newer, but for everyone
        Assert.Equal((0.3f, "second"), (NightLight.State.Moon, NightLight.State.HeldBy));
        Assert.Equal((0.1f, "writer"), (NightLight.StateFor(me).Moon, NightLight.StateFor(me).HeldBy));
        Assert.Equal(0.3f, NightLight.StateFor(new EntityId(6)).Moon);
        Assert.Equal(0.5f, NightLight.State.OwnHold!.Moon);
        Assert.Null(NightLight.StateFor(new EntityId(6)).OwnHold);
        Assert.True(ClientNightLight.State.FromServer);

        // a client mod's own goes before the server's
        ClientNightLight.Hold(1f);
        Assert.Equal(1f, Set[^1].Moon);
        Assert.False(ClientNightLight.State.FromServer);
        ClientNightLight.Release();
        Assert.Equal(0.1f, Set[^1].Moon);

        NightLight.ReleaseFor(me);
        Assert.Equal(0.3f, Set[^1].Moon);
        _other.Retire();
        Assert.Equal(0.5f, Set[^1].Moon);
        NightLight.Release();
        Assert.True(Set[^1].GameNight);
    }

    [Fact]
    public void A_player_who_leaves_takes_their_holds_with_them()
    {
        var guest = new EntityId(7);
        NightLight.HoldFor(guest, NightLightOptions.Of(0));
        As(_other, () => NightLight.HoldFor(guest, NightLightOptions.Of(0.2f)));
        NightLight.Hold(0.8f);
        NightLightRelay.PlayerLeft(guest);
        Assert.Equal(0.8f, NightLight.StateFor(guest).Moon);
        Assert.Null(NightLight.StateFor(guest).OwnHold);
    }

    [Fact]
    public void A_mod_that_unloaded_holds_nothing()
    {
        _other.Retire();
        As(_other, () =>
        {
            ClientNightLight.Hold(0.1f);
            NightLight.Hold(0.1f);
            NightLight.HoldFor(new EntityId(5), NightLightOptions.Of(0.1f));
            ClientNightLight.Release();
            Assert.Null(ClientNightLight.State.OwnHold);
        });
        Assert.False(NightLight.State.Held);
        Assert.False(NightLight.StateFor(new EntityId(5)).Held);
        Assert.False(ClientNightLight.State.Held);
        Assert.Empty(Set);
    }

    [Fact]
    public void Hooks_not_placed_yet_are_tried_again_until_they_are()
    {
        _hooked = 0;
        ClientNightLight.Hold(0);
        Assert.Single(Set);
        NightLightRelay.Apply();  // not its turn
        Assert.Single(Set);
        NightLightRelay.Apply(retryNow: true);
        Assert.Equal(2, Set.Count);
        Assert.Equal(Set[0], Set[1]);
        _hooked = 1;
        NightLightRelay.Apply(retryNow: true);
        NightLightRelay.Apply(retryNow: true);
        Assert.Equal(3, Set.Count);
    }

    [Fact]
    public void Levers_that_are_off_say_why_and_are_not_asked_again()
    {
        (_available, _setRc) = (0, -1);
        Assert.False(ClientNightLight.Available);
        Assert.Equal("not this game build", ClientNightLight.Reason);
        ClientNightLight.Hold(0);
        NightLightRelay.Apply(retryNow: true);
        Assert.Single(Set);
        Assert.True(ClientNightLight.State.Held);  // what was asked for is still read back
    }

    [Fact]
    public void Without_the_table_the_holds_are_kept_and_the_reason_says_what_is_missing()
    {
        Swap(typeof(NightLightNative), "_looked", 1);
        Assert.False(ClientNightLight.Available);
        Assert.Contains("kiln-nightlight.dll", ClientNightLight.Reason);
        ClientNightLight.Hold(0.5f);
        Assert.Equal(0.5f, ClientNightLight.State.Moon);
        Assert.Equal((false, -1f), (ClientNightLight.Eye.Known, ClientNightLight.Eye.Night));
        Assert.Equal((false, 1f, 1f, 1f, 1f), (ClientNightLight.Drawn.Drawing, ClientNightLight.Drawn.Moon, ClientNightLight.Drawn.Sky, ClientNightLight.Drawn.Ambient, ClientNightLight.Drawn.FogGlow));
        Assert.Empty(Set);
    }

    [Fact]
    public void The_eyes_numbers_are_read_back()
    {
        var eye = ClientNightLight.Eye;
        Assert.Equal((true, -5f, 4f, 2.5f, 2.25f, 1f, 1f, true),
            (eye.Known, eye.Brightness, eye.Exposure, eye.Used, eye.Limit, eye.LimitShare, eye.Night, eye.Drawing));
        Assert.Equal(0.4f, eye.Black);
        Assert.Equal(NightLightLimitSource.Sky, eye.LimitSource);
        Assert.Equal(0.4f, eye.OpenSky);
        foreach (var source in new[] { NightLightLimitSource.None, NightLightLimitSource.Mod, NightLightLimitSource.Default })
        {
            _source = (byte)source;
            eye = ClientNightLight.Eye;
            Assert.Equal(source, eye.LimitSource);
            Assert.Null(eye.OpenSky);
        }
    }

    [Fact]
    public void What_is_drawn_is_the_games_answer_not_what_was_asked_for()
    {
        ClientNightLight.Hold(0);
        Assert.Equal(new NightLightDrawn { Drawing = true, Night = 1, Moon = 0.5f, Sky = 0.6f, Ambient = 0.7f, FogGlow = 0.8f }, ClientNightLight.Drawn);
        Assert.Equal(0, ClientNightLight.State.Moon);
    }

    [Theory]
    [InlineData(float.NaN)]
    [InlineData(-0.1f)]
    [InlineData(float.PositiveInfinity)]
    public void A_strength_that_is_none_is_refused_and_holds_nothing(float bad)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => ClientNightLight.Hold(bad));
        Assert.Throws<ArgumentOutOfRangeException>(() => NightLight.Hold(new NightLightOptions { Ambient = bad }));
        Assert.Throws<ArgumentOutOfRangeException>(() => NightLight.Hold(new NightLightOptions { EyeLimit = bad }));
        Assert.False(ClientNightLight.State.Held);
        Assert.False(NightLight.State.Held);
        Assert.Empty(Set);
    }

    [Fact]
    public void An_unclear_limit_fade_or_player_is_refused()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => NightLight.Hold(new NightLightOptions { EyeLimit = 0 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => NightLight.Hold(new NightLightOptions { Fade = TimeSpan.FromSeconds(-1) }));
        Assert.Throws<ArgumentException>(() => NightLight.HoldFor(EntityId.None, new NightLightOptions()));
        Assert.Throws<ArgumentNullException>(() => ClientNightLight.Hold(null!));
        Assert.False(NightLight.State.Held);
    }

    [Fact]
    public void A_host_that_leaves_its_world_draws_the_games_night_again()
    {
        NightLightRelay.LocalState = () => (true, EntityId.None);
        NightLight.Hold(0);
        Assert.Equal(0, Set[^1].Moon);
        // the client's world ends first: its server's still runs then, and the main menu steps no client world to look again
        NightLightRelay.Forget();
        Assert.Equal(new Given(true, 1, 1, 1, 1, 0, 0), Set[^1]);
        Assert.True(NightLight.State.Held);  // the mod still holds it, for the next world it hosts
        Assert.False(ClientNightLight.State.Held);
        As(_other, () => NightLight.Hold(0.5f));  // a server mod's last act in the world that is ending
        Assert.True(Set[^1].GameNight);
        ClientNightLight.Hold(0.75f);  // a client mod's own is drawn wherever the player is
        Assert.Equal(0.75f, Set[^1].Moon);
        ClientNightLight.Release();
        Assert.True(Set[^1].GameNight);

        NightLightRelay.ClientStep(1);  // the next world
        Assert.Equal((0.5f, "second"), (Set[^1].Moon, ClientNightLight.State.HeldBy));
    }

    [Fact]
    public void The_same_night_asked_for_quicker_gets_there_quicker()
    {
        ClientNightLight.Hold(NightLightOptions.Of(0.2f) with { Fade = TimeSpan.FromSeconds(60) });
        ClientNightLight.Hold(NightLightOptions.Of(0.2f) with { Fade = TimeSpan.FromSeconds(90) });
        Assert.Single(Set);  // slower: it is on its way already
        ClientNightLight.Hold(NightLightOptions.Of(0.2f) with { Fade = TimeSpan.Zero });
        Assert.Equal(2, Set.Count);
        Assert.Equal((0.2f, 0f), (Set[^1].Moon, Set[^1].Fade));
        NightLightRelay.Apply();
        Assert.Equal(2, Set.Count);
    }

    [Fact]
    public void A_mod_that_unloads_goes_back_over_the_hold_that_was_drawn()
    {
        NightLightRelay.LocalState = static () => (true, EntityId.None);
        NightLight.Hold(NightLightOptions.Of(0.5f) with { Fade = TimeSpan.FromSeconds(9) });
        ClientNightLight.Hold(NightLightOptions.Of(0.2f) with { Fade = TimeSpan.FromSeconds(3) });
        Mod.Retire();
        Assert.Equal(new Given(true, 1, 1, 1, 1, 0, 3), Set[^1]);
    }

    [Fact]
    public void A_game_that_joined_a_server_says_its_server_holds_reach_nobody()
    {
        Assert.True(NightLight.Available);  // this game draws it itself
        NightLightRelay.Joined = static () => true;
        Assert.False(NightLight.Available);
        Assert.True(ClientNightLight.Available);
    }

    // ---- the server's way to a player ----

    private sealed class Loop : INetTransport
    {
        public const uint Peer = 0x81;
        public uint Entity = 12;
        public readonly Queue<(uint From, byte[] Frame)> Inbox = new();
        public int ToPlayer;

        public int Send(uint to, byte[] frame)
        {
            if (to == NetNative.PeerServer) Inbox.Enqueue((Peer, frame));
            else if (to == Peer)
            {
                ToPlayer++;
                Inbox.Enqueue((NetNative.PeerServer, frame));
            }
            return NetNative.Ok;
        }

        public NetNative.Status Status() => new() { Roles = NetNative.RoleServer | NetNative.RoleClient, MaxFrame = 1200 };
        public NetNative.PeerInfo? Info(uint p) => new NetNative.PeerInfo
            { Peer = p, Flags = p == Peer ? NetNative.PeerProved | NetNative.PeerHasPlayer : 0, Entity = p == Peer ? Entity : 0 };
        public int Kick(uint p, uint reason) => NetNative.Ok;

        public void Pump()
        {
            for (var i = 0; i < 64 && Inbox.Count > 0; i++)
                while (Inbox.TryDequeue(out var f)) NetEngine.OnFrame(f.From, f.Frame);
        }
    }

    private sealed class Gate : NetAdmission.IGate
    {
        public int Set(uint mode) => NetNative.Ok;
        public int Release(uint peer) => NetNative.Ok;
        public NetNative.GateInfo Read() => new() { Caps = NetNative.GateCanHold | NetAdmission.GateCanHoldAll, Mode = uint.MaxValue };
        public int Kick(uint peer, uint reason) => NetNative.Ok;
    }

    /// <summary>One engine in both roles: the server side of this process holds, the client side draws what it was sent.</summary>
    private void OverLoopback(Action<Loop, NetPeer> test)
    {
        var loop = new Loop();
        var modsLoaded = Lifecycle.ModsLoaded;
        NetNative.TestTransport = loop;
        NetEngine.TestServerRole = true;
        NetEngine.TestHosting = false;
        NetAdmission.ResetForTests();
        NetAdmission.TestGate = new Gate();
        Lifecycle.ModsLoaded = true;
        try
        {
            NightLightRelay.Start();
            Assert.True(NightLightRelay.Open);
            NetEngine.OnPeer(Loop.Peer, true);
            var peer = NetEngine.ServerPeers().Single(x => x.Id == Loop.Peer);
            NetEngine.RefreshInfo(peer);
            NetEngine.OnPeer(NetNative.PeerServer, true);
            NetEngine.ServerLink!.NextHelloAt = DateTime.UtcNow.AddSeconds(-1);
            for (var frame = 0; frame < 3; frame++)
            {
                NetEngine.ClientUiFrame();
                loop.Pump();
            }
            Assert.Equal(NetPeerState.Ready, peer.State);
            Assert.True(peer.HasChannel(NightLightRelay.ChannelName));
            loop.ToPlayer = 0;
            test(loop, peer);
        }
        finally
        {
            NetEngine.OnPeer(NetNative.PeerServer, false);
            NetEngine.OnPeer(Loop.Peer, false);
            NetEngine.TestHosting = null;
            NetAdmission.ResetForTests();
            NetAdmission.TestGate = null;
            NetEngine.UseConfigForTests(new NetworkConfig());
            NetNative.TestTransport = null;
            NetEngine.TestServerRole = null;
            Lifecycle.ModsLoaded = modsLoaded;
        }
    }

    private void Tick(Loop loop)
    {
        NightLightRelay.Sweep(0);
        loop.Pump();
        NetEngine.ClientUiFrame();
    }

    [Fact]
    public void A_joined_client_draws_what_its_server_holds_for_its_player_and_is_told_only_of_changes() => OverLoopback((loop, peer) =>
    {
        Tick(loop);
        Assert.Equal(0, loop.ToPlayer);  // nothing is held: nothing is said
        NightLight.Hold(new NightLightOptions { Moon = 0.5f, Sky = 0.25f, Fade = TimeSpan.FromSeconds(4) });
        Assert.Empty(Set);  // this side is no host: its own holds are not drawn here
        Tick(loop);
        Assert.Equal(1, loop.ToPlayer);
        Assert.Equal(new Given(false, 0.5f, 0.25f, 1, 1, 0, 4), Assert.Single(Set));
        var here = ClientNightLight.State;
        Assert.Equal((true, true, "writer", "Writer"), (here.Held, here.FromServer, here.HeldBy, here.DisplayName));
        Tick(loop);
        Assert.Equal(1, loop.ToPlayer);

        NightLight.HoldFor(new EntityId(99), NightLightOptions.Of(0));  // another player's
        Tick(loop);
        Assert.Equal(1, loop.ToPlayer);
        NightLight.HoldFor(new EntityId(loop.Entity), NightLightOptions.Of(0.1f));
        Tick(loop);
        Assert.Equal((2, 0.1f), (loop.ToPlayer, Set[^1].Moon));

        NightLight.ReleaseFor(new EntityId(loop.Entity));
        Tick(loop);
        Assert.Equal((3, 0.5f), (loop.ToPlayer, Set[^1].Moon));
        NightLight.Release();
        Tick(loop);
        Assert.Equal(4, loop.ToPlayer);
        Assert.True(Set[^1].GameNight);
        Assert.False(ClientNightLight.State.Held);
        Tick(loop);
        Assert.Equal(4, loop.ToPlayer);
    });

    [Fact]
    public void A_joined_client_takes_as_long_as_a_host_would() => OverLoopback((loop, peer) =>
    {
        static NightLightOptions Over(float strength, int seconds) => NightLightOptions.Of(strength) with { Fade = TimeSpan.FromSeconds(seconds) };
        var me = new EntityId(loop.Entity);
        NightLight.Hold(Over(0.5f, 30));
        Tick(loop);
        Assert.Equal((0.5f, 30f), (Set[^1].Moon, Set[^1].Fade));
        NightLight.HoldFor(me, Over(0.1f, 1));
        NightLight.HoldFor(new EntityId(99), Over(0, 60));  // another player's, in the same tick
        Tick(loop);
        Assert.Equal((0.1f, 1f), (Set[^1].Moon, Set[^1].Fade));
        NightLight.ReleaseFor(me);  // back over the ended hold's fade, not the one beneath's
        Tick(loop);
        Assert.Equal((0.5f, 1f), (Set[^1].Moon, Set[^1].Fade));
        NightLight.Hold(Over(0.5f, 40));  // the same night, slower: nothing to say, but it is what ends now
        Tick(loop);
        Assert.Equal(3, loop.ToPlayer);
        NightLight.HoldFor(new EntityId(99), Over(0, 7));
        NightLight.Release();
        NightLight.ReleaseFor(new EntityId(99));
        Tick(loop);
        Assert.Equal(new Given(true, 1, 1, 1, 1, 0, 40), Set[^1]);

        NightLight.Hold(Over(0.5f, 30));
        Tick(loop);
        NightLight.Hold(Over(0.5f, 0));  // the same night, now
        Tick(loop);
        Assert.Equal((6, 0.5f, 0f), (loop.ToPlayer, Set[^1].Moon, Set[^1].Fade));
    });

    [Fact]
    public void A_mod_that_unloads_releases_on_the_players_screens_at_once() => OverLoopback((loop, peer) =>
    {
        NightLight.Hold(0);
        Tick(loop);
        Mod.Retire();  // on the tick thread: sent from the unload itself
        loop.Pump();
        NetEngine.ClientUiFrame();
        Assert.Equal(2, loop.ToPlayer);
        Assert.True(Set[^1].GameNight);
    });

    [Fact]
    public void The_servers_night_goes_with_the_connection() => OverLoopback((loop, peer) =>
    {
        NightLight.Hold(0);
        Tick(loop);
        Assert.Equal(0, Set[^1].Moon);
        NightLightRelay.Forget();
        Assert.True(Set[^1].GameNight);
        Assert.False(ClientNightLight.State.Held);
    });
}
