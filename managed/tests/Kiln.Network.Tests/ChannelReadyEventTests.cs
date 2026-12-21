// SPDX-License-Identifier: MIT
using Xunit;

namespace Kiln.Network.Tests;

/// <summary>EMBER #5: <see cref="NetChannel.Ready"/> and <see cref="NetChannel.ReachesServer"/> (0.2.0-dev.32.1), over
/// ChannelReadyTests' loopback.</summary>
public sealed partial class ChannelReadyTests
{
    [Fact]
    public void A_subscription_finishing_after_unload_does_not_keep_the_owner_or_handler_alive()
    {
        var ch = Open("ember:unload");
        var mod = HostAccess.CreateContext(new ModInfo("finished", "finished", "1.0.0", Path.GetTempPath()), 5165, Path.GetTempPath());
        var outer = ModContext.CurrentMod;
        Action<NetPeer> handler = _ => { };
        try
        {
            mod.Retire();
            ModContext.CurrentMod = mod;
            ch.Ready += handler;
            var field = typeof(NetChannelReady).GetField("_items", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
            var items = ((NetChannel Channel, Action<NetPeer> Handler, ModContext? Owner)[])field.GetValue(null)!;
            Assert.DoesNotContain(items, i => ReferenceEquals(i.Owner, mod));
        }
        finally
        {
            ch.Ready -= handler;
            ModContext.CurrentMod = outer;
        }
    }

    [Fact]
    public void Ready_comes_after_the_welcome_for_every_shared_channel_on_both_sides()
    {
        Hosting(false, 0x81);
        var ch = Open("ember:ready");
        var seen = new List<(bool IsServer, uint Id)>();
        ch.Ready += peer => seen.Add((peer.IsServer, peer.Id));
        Assert.False(ch.ReachesServer);
        Join();
        Assert.True(ch.ReachesServer);
        Assert.Contains((false, 0x81u), seen);                   // the server: this client has it
        Assert.Contains((true, NetNative.PeerServer), seen);     // the client: the server has it
        Assert.Equal(2, seen.Count);
    }

    [Fact]
    public void Ready_for_a_channel_opened_while_connected_comes_at_the_next_tick_so_the_opener_can_add_its_handler_first()
    {
        var p = Join();
        var ch = Open("ember:after");
        var seen = new List<bool>();
        ch.Ready += peer => seen.Add(peer.IsServer);  // added right after Network.Channel returned
        Assert.True(ch.ReachesServer);                 // usable already
        Assert.Empty(seen);                            // not raised inside Network.Channel
        ClientTimers();
        ServerTick();
        Assert.Contains(true, seen);   // the client's link
        Assert.Contains(false, seen);  // the server's record of the host's game
        _ = p;
    }

    [Fact]
    public void Opening_a_channel_in_ServerReady_raises_client_channel_ready_once()
    {
        var count = 0;
        void OpenLate(NetPeer server)
        {
            var ch = Open("ember:welcome");
            ch.Ready += peer => { if (peer.IsServer) count++; };
        }
        NetEngine.ServerReadyHandlers.Add(OpenLate, "Network.ServerReady");
        try
        {
            Join();
            ClientTimers();
            Assert.Equal(1, count);
        }
        finally { NetEngine.ServerReadyHandlers.Remove(OpenLate); }
    }

    [Fact]
    public void Readers_keep_a_complete_routing_table_while_a_new_one_is_built()
    {
        Open("ember:existing");
        var peer = Join();
        var serverRoutes = peer.Channels;
        var clientRoutes = NetEngine.ServerLink!.Channels;
        Open("ember:new");
        Assert.False(serverRoutes.ContainsKey("ember:new"));
        Assert.False(clientRoutes.ContainsKey("ember:new"));
        Assert.True(peer.HasChannel("ember:new"));
        Assert.True(NetEngine.ServerLink.HasChannel("ember:new"));
    }

    [Fact]
    public void A_channel_opened_between_the_hello_and_the_welcome_reaches_a_dedicated_server_both_ways()
    {
        Hosting(false, 0x81);
        NetEngine.OnPeer(_loop.Peer, true);
        var p = NetEngine.ServerPeers().Single(x => x.Id == _loop.Peer);
        NetEngine.RefreshInfo(p);
        NetEngine.OnPeer(NetNative.PeerServer, true);
        NetEngine.ServerLink!.NextHelloAt = DateTime.UtcNow.AddSeconds(-1);
        NetEngine.ClientUiFrame();  // the HELLO goes out without the channel
        var server = new List<int>();
        var ch = Open("ember:between", server);  // the server has it (its table says so); this game opens it now
        var seen = new List<bool>();
        ch.Ready += peer => seen.Add(peer.IsServer);
        for (var i = 0; i < 3; i++) _loop.Pump();
        Assert.Equal(NetPeerState.Ready, NetEngine.ServerLink.State);
        Assert.True(ch.ReachesServer);
        Assert.True(p.HasChannel("ember:between"), "the server never learnt that this client has the channel");
        Assert.True(ch.SendToServer(new Note(5)));
        _loop.Pump();
        Assert.Contains(5, server);
        ClientTimers();
        ServerTick();
        Assert.Equal(1, seen.Count(s => s));   // the client's link, once
        Assert.Equal(1, seen.Count(s => !s));  // the server's record of this client, once
    }

    [Fact]
    public void A_channel_closed_and_opened_again_between_two_server_steps_raises_the_new_channels_server_Ready()
    {
        var p = Join();
        _backend.OnTick = false;  // the hosting game's main thread: the server's table waits for its next step
        var old = Open("ember:again");
        ServerTick();
        old.Dispose();
        var ch = Open("ember:again");
        var seen = new List<bool>();
        ch.Ready += peer => seen.Add(peer.IsServer);
        ClientTimers();
        _backend.OnTick = true;
        ServerTick();
        Assert.True(p.HasChannel("ember:again"));
        Assert.Equal(1, seen.Count(s => !s));  // the server's record of the host's game, for the new channel
        Assert.Equal(1, seen.Count(s => s));   // the client's link
    }

    [Fact]
    public void A_handler_goes_with_its_channel_and_a_closed_channel_raises_nothing()
    {
        var ch = Open("ember:closed");
        var n = 0;
        ch.Ready += _ => n++;
        ch.Dispose();
        Join();
        ClientTimers();
        ServerTick();
        Assert.Equal(0, n);
        Assert.False(ch.ReachesServer);
    }

    [Fact]
    public void Before_the_handshake_nothing_reaches_the_server_as_before()
    {
        var ch = Open("ember:early");
        NetEngine.OnPeer(NetNative.PeerServer, true);  // connected, no WELCOME yet
        Assert.False(ch.SendToServer(new Note(1)));
        Assert.False(ch.ReachesServer);
    }
}
