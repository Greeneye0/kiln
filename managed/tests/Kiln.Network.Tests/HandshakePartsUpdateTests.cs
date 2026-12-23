// SPDX-License-Identifier: MIT
using System.Reflection;
using Xunit;

namespace Kiln.Network.Tests;

/// <summary>What happens around a handshake in parts: updates of players in the game (one after the other, from another thread, from a
/// peer that never stops), retries and lost offers, a join's one deadline, and a world that changes while a WELCOME is on its way. The
/// other players meanwhile: <see cref="AdmissionTests"/>.</summary>
public sealed partial class HandshakeLimitTests
{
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
