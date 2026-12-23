// SPDX-License-Identifier: MIT
using System.Reflection;
using Xunit;

namespace Kiln.Network.Tests;

/// <summary>What happens around a handshake in parts: updates of players in the game (one after the other, from another thread, from a
/// peer that never stops), retries and lost offers, a join's one deadline, and a world that changes while a WELCOME is on its way. The
/// other players meanwhile: <see cref="AdmissionTests"/>.</summary>
public sealed partial class HandshakeLimitTests
{
    /// <summary>Runs <paramref name="action"/> on a thread that is neither the game's nor the server's.</summary>
    private void OnAnotherThread(Action action)
    {
        _anim.Tick = Thread.CurrentThread;
        Exception? thrown = null;
        var thread = new Thread(() =>
        {
            try { action(); }
            catch (Exception e) { thrown = e; }
        });
        thread.Start();
        thread.Join();
        _anim.Tick = null;
        Assert.Null(thrown);
    }

    private byte[] MarkedHello(params string[] channels) =>
        Wire.EncodeHello(HelloWith(new Dictionary<string, string> { [HandshakeParts.Mark] = HandshakeParts.MarkValue },
            channels: channels.Select(c => new Wire.ChannelEntry(0, c, "1", false)).ToList()));

    /// <summary>Time goes on, a second at a time, and everything sent arrives.</summary>
    private void Settle(uint peer, int seconds = 6)
    {
        for (var i = 0; i < seconds; i++)
        {
            Deliver(peer);
            _clock = _clock.AddSeconds(1);
            ServerStep();
            ClientStep();
        }
        Deliver(peer);
    }

    // ------------------------------------------------------------------------------------------------ channels opened in the game

    [Theory]
    [InlineData(3, 6)]
    [InlineData(300, 1000)]
    public void A_channel_opened_on_a_mods_own_thread_is_announced_by_the_games_own(int mods, int channels)
    {
        Clock();
        var all = BigPack(mods, channels);
        var server = Connect(P, hosted: false);
        Settle(P);
        int hellos = Count(NetNative.PeerServer, Wire.Type.Hello), offers = Count(NetNative.PeerServer, Wire.Type.Offer);
        NetChannel? late = null;
        OnAnotherThread(() => late = Opened("parts-test:late"));
        // the game's thread owns the handshake: a second thread in it would take its lists apart
        Assert.Equal((hellos, offers), (Count(NetNative.PeerServer, Wire.Type.Hello), Count(NetNative.PeerServer, Wire.Type.Offer)));
        Assert.False(late!.ReachesServer);
        Settle(P);
        Joined(server, [.. all, late]);
    }

    [Fact]
    public void In_a_hosted_world_a_channel_of_another_thread_works_at_once()
    {
        BigPack(mods: 3, channels: 6);
        var server = Connect(HostsOwn, hosted: true);
        var got = new List<byte>();
        NetChannel? late = null;
        OnAnotherThread(() =>
        {
            late = Opened("parts-test:late").OnRaw((_, _, body) => got.Add(body[0]));
            Assert.True(late.ReachesServer);
            Assert.True(late.SendRaw(NetEngine.ServerLink!, 1, [42]));
        });
        Deliver(HostsOwn);  // the message arrives before the server's next step
        Assert.Equal([42], got);
        ClientStep();
        Deliver(HostsOwn);
        Joined(server, [late!]);
        Assert.Contains(late!.Name, server.Declared.Keys);
    }

    [Fact]
    public void Channels_opened_one_after_the_other_go_in_one_update()
    {
        Clock();
        var channels = BigPack();
        var server = Connect(P, hosted: false);
        Settle(P);
        var before = Count(NetNative.PeerServer, Wire.Type.Offer);
        var late = Enumerable.Range(0, 60).Select(i => Opened($"parts-test:late-{i:D2}")).ToList();
        Assert.Equal(before + 1, Count(NetNative.PeerServer, Wire.Type.Offer));
        Settle(P);
        Joined(server, [.. channels, .. late]);
        Assert.InRange(Count(NetNative.PeerServer, Wire.Type.Offer), before + 1, before + 2);  // the first, and one with all the others
        Assert.Equal(0, Logged("dropped frame"));
    }

    [Fact]
    public void A_channel_whose_HELLO_a_33x_server_cannot_get_is_not_said_to_reach_it()
    {
        var channels = BigPack(mods: 3, channels: 120);
        _serverIs33 = true;
        Start(P);
        var late = Enumerable.Range(0, 120).Select(i => Opened($"some-community-mod-{i:D3}:late-{i:D4}")).ToList();
        var table = channels.Concat(late).Select((c, i) => new Wire.ChannelEntry((ushort)(i + 1), c.Name, c.Version, false)).ToList();
        NetEngine.OnFrame(NetNative.PeerServer, Wire.EncodeWelcome(new Wire.Welcome(Wire.Protocol, "0.2.0-dev.33.28", 0, "warn", 1024, [], table, [],
            new Dictionary<string, string>())));
        Assert.Equal(1, Logged("The server keeps what this game announced before"));
        Assert.All(channels, ch => Assert.True(ch.ReachesServer, ch.Name));
        Assert.All(late, ch => Assert.False(ch.ReachesServer, ch.Name));  // it would drop their messages
    }

    [Fact]
    public void An_update_the_server_never_takes_is_given_up_and_said()
    {
        Clock();
        BigPack();
        Connect(P, hosted: false);
        Settle(P);
        var before = Count(NetNative.PeerServer, Wire.Type.Offer);
        Opened("parts-test:late");
        for (var i = 0; i < 8; i++)
        {
            _clock = _clock.AddSeconds(3);
            ClientStep();
        }
        Assert.Equal(before + HandshakeParts.MaxOffers, Count(NetNative.PeerServer, Wire.Type.Offer));
        Assert.False(NetEngine.ServerLink!.Parts.Open);
        Assert.Equal(NetPeerState.Ready, NetEngine.ServerLink!.State);
        Assert.Equal(1, Logged("the server did not take an update of this game's Kiln handshake whole in 20 s (0 of "));
    }

    [Fact]
    public void A_mod_reloaded_and_a_channel_opened_during_a_slow_join_are_used_only_when_the_other_side_has_them()
    {
        Clock();
        var channels = BigPack();
        var server = Start(P);
        var table = typeof(NetEngine).GetField("_serverTable", BindingFlags.Static | BindingFlags.NonPublic)!;
        for (var i = 0; i < 60; i++)
        {
            Round(P);
            if (i == 3 || server.Parts.TableOpen && i % 5 == 0 && i < 20)
            {
                // a mod reload: the same channel under another id
                NetEngine.Close(channels[7]);
                channels[7] = Opened(channels[7].Name);
                channels.Add(Opened($"parts-test:late-{i}"));
            }
            if (i == 4) ClientTry();  // and a HELLO retry
            if (server.State == NetPeerState.Ready)
            {
                var has = ((IEnumerable<Wire.ChannelEntry>)table.GetValue(null)!).Select(c => (c.Name, c.Id)).ToHashSet();
                var sent = _net.Sent.Skip(_delivered).Where(s => s.Peer == P && TypeOf(s.Frame) == Wire.Type.Channels)
                    .SelectMany(s => TableOf(s.Frame)).ToHashSet();  // one already sent arrives before any message on its channels
                Assert.All(server.Channels, c => Assert.True(has.Contains((c.Key, c.Value)) || sent.Contains((c.Key, c.Value)), c.Key));
            }
            _clock = _clock.AddSeconds(0.25);
            ServerStep();
            ClientStep();
        }
        Joined(server, channels);
        Assert.Equal(channels[7].ServerId, server.Channels[channels[7].Name]);
        Assert.Equal(channels[7].Name, NetEngine.ServerLink!.ChannelNames[channels[7].ServerId]);
        Assert.Equal(0, Logged("dropped frame") + Logged("did not arrive"));
    }

    private static IEnumerable<(string, ushort)> TableOf(byte[] frame)
    {
        var r = new NetReader(frame.AsSpan(Wire.HeaderSize));
        return Wire.ReadChannels(ref r, whole: true).Select(c => (c.Name, c.Id)).ToList();
    }

    [Fact]
    public void A_join_whose_offer_was_lost_uses_the_channels_of_the_HELLO_beside_it_and_not_a_newer_one()
    {
        Clock();
        const string key = "parts-test:big";
        AsMod("big-value", () => NetEngine.SetProperty(key, () => new string('v', 5000)));
        try
        {
            var channels = BigPack(mods: 3, channels: 6);
            var server = Start(P);
            var late = Opened("parts-test:late");
            for (var i = 0; i < 20 && server.State != NetPeerState.Ready; i++) Round(P, (to, f) => to == P || TypeOf(f) != Wire.Type.Offer);
            Joined(server, channels);
            Assert.False(late.ReachesServer);  // the HELLO the server read does not name it
            Settle(P);
            Joined(server, [.. channels, late]);
        }
        finally { Forget([key]); }
    }

    [Fact]
    public void A_WELCOME_the_player_does_not_fetch_is_said_in_those_words()
    {
        Clock();
        BigPack();
        Join(P, MarkedHello());
        _clock = _clock.AddSeconds(21);
        ServerStep();
        Assert.Equal(1, Logged($"(0x{P:x}): it did not take this server's Kiln handshake whole in 20 s (0 of "));
    }

    [Fact]
    public void A_WELCOME_for_the_HELLO_before_a_retry_that_is_on_its_way_asks_for_no_third_one()
    {
        Clock();
        var channels = BigPack();
        var server = Start(P);
        for (var i = 0; i < 20 && Count(P, Wire.Type.Offer) == 0; i++) Round(P);
        Round(P, (_, f) => TypeOf(f) != Wire.Type.Offer);  // the server has the whole HELLO; its WELCOME's offer is lost
        var link = NetEngine.ServerLink!;
        Assert.False(link.Parts.Open);
        Thread.Sleep(30);  // another nonce
        ClientTry();
        Assert.Equal(2, HellosOffered());
        // the retry waits on the way while the first answer arrives
        for (var i = 0; i < 20 && link.State != NetPeerState.Ready; i++)
        {
            Round(P, (to, f) => to == P || TypeOf(f) == Wire.Type.Pull);
            _clock = _clock.AddSeconds(1);
            ServerStep();
        }
        Assert.Equal(NetPeerState.Ready, link.State);
        Assert.Equal(2, HellosOffered());
        Settle(P, seconds: 10);
        Joined(server, channels);

        int HellosOffered() => _net.Sent.Where(s => s.Peer == NetNative.PeerServer && TypeOf(s.Frame) == Wire.Type.Offer)
            .Select(s => HandshakeParts.DecodeOffer(s.Frame).Id).Distinct().Count();
    }

    // ------------------------------------------------------------------------------------------------ a small pack, as servers are set up

    [Fact]
    public void A_small_pack_on_a_server_that_advertises_itself_sends_nothing_in_parts()
    {
        NetEngine.UseConfigForTests(new NetworkConfig { ServerId = "srv-test", ServerName = "test" });
        var channels = BigPack(mods: 3, channels: 6);
        Joined(Connect(P, hosted: false), channels);
        Assert.DoesNotContain(_net.Sent, s => InParts(s.Frame));
        Assert.Equal("srv-test", Dev28Wire.DecodeWelcome(Last(P, Wire.Type.Welcome)!).Properties[NetAdvertise.KeyId]);
    }

    // ------------------------------------------------------------------------------------------------ a peer that never stops

    [Fact]
    public void HELLO_after_HELLO_from_a_player_in_the_game_makes_one_big_WELCOME_a_second()
    {
        Clock();
        var channels = BigPack();
        var server = Connect(P, hosted: false);
        Settle(P);
        var before = Count(P, Wire.Type.Offer);
        var hello = MarkedHello([.. channels.Take(100).Select(c => c.Name)]);
        for (var i = 0; i < 50; i++) NetEngine.OnFrame(P, hello);
        Assert.Equal(before + 1, Count(P, Wire.Type.Offer));
        Assert.Equal(100, server.Channels.Count);  // what it said counts at once
        for (var i = 0; i < 50; i++) NetEngine.OnFrame(P, hello);
        ServerStep();
        Assert.Equal(before + 1, Count(P, Wire.Type.Offer));  // the first is still on its way
        Deliver(P);
        ServerStep();
        Assert.Equal(before + 1, Count(P, Wire.Type.Offer));  // and a second has not passed
        _clock = _clock.AddSeconds(1);
        ServerStep();
        Assert.Equal(before + 2, Count(P, Wire.Type.Offer));  // the last HELLO is answered all the same
        Settle(P);
        Assert.Equal(before + 2, Count(P, Wire.Type.Offer));  // once
        Assert.False(server.Parts.Open);
        Assert.Equal(100, server.Channels.Count);
    }

    [Fact]
    public void A_peer_judged_to_have_no_Kiln_gets_one_WELCOME_for_all_its_HELLOs_too()
    {
        Clock();
        BigPack();
        Join(P, MarkedHello());
        NetEngine.ServerPeers().Single(p => p.Id == P).State = NetPeerState.Vanilla;  // its WELCOME took too long
        for (var i = 0; i < 20; i++) NetEngine.OnFrame(P, MarkedHello());
        var offers = _net.Sent.Where(s => s.Peer == P && TypeOf(s.Frame) == Wire.Type.Offer).Select(s => HandshakeParts.DecodeOffer(s.Frame).Id);
        Assert.Single(offers.Distinct());
    }

    [Fact]
    public void Offering_again_late_in_a_join_holds_the_player_no_longer()
    {
        Clock();
        _net.Flags[P] = NetNative.PeerHeld;
        NetEngine.OnPeer(P, true);
        NetEngine.OnFrame(P, OfferFrame(1, 2000));
        NetEngine.OnFrame(P, PartFrame(1, 0, 100));  // no such part: that transfer ends
        Assert.Empty(HoldsOf(P));
        _clock = _clock.AddSeconds(19);
        NetEngine.OnFrame(P, OfferFrame(2, 2000));
        ServerStep();
        Assert.Single(HoldsOf(P));
        _clock = _clock.AddSeconds(1.5);
        ServerStep();
        Assert.Empty(HoldsOf(P));
        Assert.False(NetEngine.ServerPeers().Single(p => p.Id == P).Parts.Open);
    }

    // ------------------------------------------------------------------------------------------------ the world changes meanwhile

    [Fact]
    public void A_world_that_outgrew_the_players_game_while_the_WELCOME_was_on_its_way_refuses_it()
    {
        var over = false;
        VoxelStoreGate.TestStatsProvider = () => new VoxelStoreGate.Snapshot
        {
            ServerActive = true, DynamicEnabled = true, ServerPoolCount = 1, ServerChunks = over ? 31_000u : 20_000u, ServerTruePhysical = 28UL << 20,
        };
        try
        {
            BigPack();
            var server = Start(P);
            for (var i = 0; i < 20 && Count(P, Wire.Type.Offer) == 0; i++) Round(P);
            Assert.Equal(NetPeerState.Connecting, server.State);
            over = true;
            server.Properties = new Dictionary<string, string>();  // a game that cannot hold such a world
            Deliver(P);
            Assert.Equal(NetPeerState.Rejected, server.State);
            Assert.Equal(1, Count(P, Wire.Type.Reject));
            Assert.Equal(0, Logged("joined with Kiln"));
        }
        finally { VoxelStoreGate.ResetForTests(); }
    }
}
