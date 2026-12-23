// SPDX-License-Identifier: MIT
using System.Reflection;
using Xunit;

namespace Kiln.Network.Tests;

/// <summary>A handshake in parts (docs/kiln/network.md): any pack arrives whole between two 1.0 sides, a small one pays nothing, a 33.x
/// side gets what it always got, nothing is decided on a part, and no peer can make this side hold or send without a limit.</summary>
public sealed partial class HandshakeLimitTests
{
    private DateTime _clock = new(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);

    private void Clock() => NetEngine.TestPartsClock = () => _clock;

    private static void Call(string method, params object?[] args) =>
        typeof(NetEngine).GetMethod(method, BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, args.Length == 0 ? null : args);

    private void ServerStep() => Call("ServerTick", new TickInfo());

    private static void ClientStep() => Call("ClientTimers");

    private static Wire.Type TypeOf(byte[] frame) => Wire.TryHeader(frame, out var type) ? type : 0;

    private static bool InParts(byte[] frame) => TypeOf(frame) is Wire.Type.Offer or Wire.Type.Pull or Wire.Type.Part;

    private int Count(uint to, Wire.Type type) => _net.Sent.Count(s => s.Peer == to && TypeOf(s.Frame) == type);

    /// <summary>What is on its way now arrives (but what <paramref name="keep"/> drops); what it makes either side send waits.</summary>
    private void Round(uint peer, Func<uint, byte[], bool>? keep = null)
    {
        for (var end = _net.Sent.Count; _delivered < end; _delivered++)
        {
            var (to, frame) = _net.Sent.ElementAt(_delivered);
            if (frame.Length > _net.MaxFrameBytes || keep?.Invoke(to, frame) == false) continue;
            if (to == NetNative.PeerServer) NetEngine.OnFrame(peer, frame);
            else if (to == peer) NetEngine.OnFrame(NetNative.PeerServer, frame);
        }
    }

    /// <summary>A client of a remote server that runs the same code, its first HELLO sent and nothing delivered.</summary>
    private NetPeer Start(uint peer, bool held = false)
    {
        NetEngine.TestHosting = false;
        Lifecycle.ModsLoaded = true;
        if (held) _net.Flags[peer] = NetNative.PeerHeld;
        NetEngine.OnPeer(peer, true);
        NetEngine.OnPeer(NetNative.PeerServer, true);
        ClientTry();
        return NetEngine.ServerPeers().Single(p => p.Id == peer);
    }

    private List<NetChannel> BigPack(int mods = 300, int channels = 1000)
    {
        ModsBackend.Current = Loaded(mods);
        return Enumerable.Range(0, channels).Select(i => Opened($"some-community-mod-{i % mods:D3}:channel-{i:D4}")).ToList();
    }

    private static void Joined(NetPeer server, IEnumerable<NetChannel> channels)
    {
        Assert.Equal(NetPeerState.Ready, server.State);
        Assert.Equal(NetPeerState.Ready, NetEngine.ServerLink!.State);
        Assert.All(channels, ch => Assert.True(server.HasChannel(ch.Name) && ch.ReachesServer, ch.Name));
    }

    // ------------------------------------------------------------------------------------------------ whole between 1.0 sides

    [Theory]
    [InlineData(HostsOwn, true)]
    [InlineData(P, false)]
    public void A_pack_of_300_mods_and_1000_channels_joins_whole(uint peer, bool hosted)
    {
        var channels = BigPack();
        var server = Connect(peer, hosted);
        Joined(server, channels);
        Assert.Equal(300, server.Mods.Count);
        Assert.Equal(300, NetEngine.ServerLink!.Mods.Count);
        Assert.Empty(server.Warnings);
        Assert.Empty(NetEngine.ServerLink!.Warnings);
        Assert.Equal(0, Logged("dropped frame") + Logged("cannot be sent") + Logged("cannot be read") + Logged("did not arrive"));
        Assert.All(_net.Sent, s => Assert.True(s.Frame.Length <= 8000 || TypeOf(s.Frame) == Wire.Type.Hello));
    }

    [Fact]
    public void Mods_values_over_4096_bytes_arrive_whole_both_ways()
    {
        const string key = "parts-test:big";
        var value = new string('v', 20_000);
        AsMod("big-value", () => NetEngine.SetProperty(key, () => value));
        try
        {
            var server = Connect(P, hosted: false);
            Assert.Equal(value, server.Properties[key]);
            Assert.Equal(value, NetEngine.ServerLink!.Properties[key]);
            Assert.Equal(0, Logged(key));  // nothing was left out, so nothing is said
        }
        finally { Forget([key]); }
    }

    [Fact]
    public void A_channel_opened_in_the_game_reaches_the_server_by_parts_and_is_not_used_before()
    {
        Clock();
        var channels = BigPack();
        var server = Connect(P, hosted: false);
        Joined(server, channels);
        var late = Opened("parts-test:late");
        Assert.False(late.ReachesServer);  // the server does not have the HELLO that names it
        Assert.False(server.HasChannel(late.Name));  // nor the client the table
        Deliver(P);
        _clock = _clock.AddSeconds(1);  // a server starts one new whole a second from each player
        ServerStep();
        Deliver(P);
        Joined(server, [.. channels, late]);
        Assert.Equal(0, Logged("dropped frame") + Logged("cannot be sent"));
    }

    [Fact]
    public void The_advert_of_a_WELCOME_in_parts_names_every_required_mod()
    {
        var required = Enumerable.Range(0, 300).Select(i => new NetRequiredMod($"some-community-mod-{i:D3}", "1.2.3", new string('a', 64))).ToList();
        var config = new NetworkConfig { ServerId = "srv-test", ServerName = "test" };  // nothing is read or made on disk for them
        // the budget a WELCOME in parts has for them: that of a whole
        var whole = NetAdvertise.Properties(config, NetAdvertise.FrameBudget - HandshakeParts.MaxWhole, required, true, out var truncated);
        Assert.False(truncated);
        Assert.Equal(required.Select(m => m.Id), NetAdvertise.Parse(whole, null).Required.Select(m => m.Id));
        NetAdvertise.Properties(config, 0, required, true, out truncated);
        Assert.True(truncated);  // one frame holds about fifty
    }

    // ------------------------------------------------------------------------------------------------ a small pack pays nothing

    [Theory]
    [InlineData(HostsOwn, true)]
    [InlineData(P, false)]
    public void A_small_pack_sends_one_HELLO_and_one_WELCOME_and_nothing_new(uint peer, bool hosted)
    {
        var channels = BigPack(mods: 3, channels: 6);
        var server = Connect(peer, hosted);
        Joined(server, channels);
        Assert.DoesNotContain(_net.Sent, s => InParts(s.Frame));
        Assert.Equal((1, 1), (Count(NetNative.PeerServer, Wire.Type.Hello), Count(peer, Wire.Type.Welcome)));
        // the one property more, which a released Kiln keeps and ignores
        Assert.Equal(HandshakeParts.MarkValue, Dev28Wire.DecodeHello(FirstHello()).Properties[HandshakeParts.Mark]);
        Assert.Equal(HandshakeParts.MarkValue, Dev28Wire.DecodeWelcome(Last(peer, Wire.Type.Welcome)!).Properties[HandshakeParts.Mark]);
    }

    [Fact]
    public void A_HELLO_that_fits_only_without_the_mark_keeps_fitting_and_the_whole_still_arrives()
    {
        var channels = BigPack(mods: 20, channels: 60);
        Connect(P, hosted: false);
        var length = FirstHello().Length;
        Assert.InRange(length, 1300, 8000);  // the engine takes a frame's limit for no less than 1,200
        NetEngine.OnPeer(P, false);
        NetEngine.OnPeer(NetNative.PeerServer, false);
        while (_net.Sent.TryDequeue(out _)) { }
        _delivered = 0;
        _net.MaxFrameBytes = (uint)length - 8;  // under with the mark, over without it

        var server = Connect(P, hosted: false);

        var hello = Dev28Wire.DecodeHello(FirstHello());
        Assert.False(hello.Properties.ContainsKey(HandshakeParts.Mark));  // a 33.x server reads what it read before
        Assert.Equal(channels.Count, hello.Channels.Count(c => channels.Any(x => x.Name == c.Name)));
        Assert.Equal(1, Count(NetNative.PeerServer, Wire.Type.Offer));
        Joined(server, channels);
    }

    // ------------------------------------------------------------------------------------------------ Kiln 33.x

    [Fact]
    public void A_33x_server_is_answered_in_one_frame_and_later_updates_are_too()
    {
        var channels = BigPack(mods: 3, channels: 6);
        AsMod("big-value", () => NetEngine.SetProperty("parts-test:old", () => new string('v', 5000)));
        try
        {
            _serverIs33 = true;
            Start(P);
            Assert.Equal(1, Count(NetNative.PeerServer, Wire.Type.Offer));  // it ignores this, and reads the HELLO beside it
            Assert.Equal(0, Logged("parts-test:old"));
            var welcome = new Wire.Welcome(Wire.Protocol, "0.2.0-dev.33.28", 0, "warn", 1024, [],
                channels.Select((c, i) => new Wire.ChannelEntry((ushort)(i + 1), c.Name, c.Version, false)).ToList(), [], new Dictionary<string, string>());
            NetEngine.OnFrame(NetNative.PeerServer, Wire.EncodeWelcome(welcome));
            Assert.Equal(NetPeerState.Ready, NetEngine.ServerLink!.State);
            Assert.All(channels, ch => Assert.True(ch.ReachesServer, ch.Name));
            Assert.Equal(1, Logged("parts-test:old"));  // now it is known to be left out

            var late = Opened("parts-test:late");
            Assert.Equal(1, Count(NetNative.PeerServer, Wire.Type.Offer));
            Assert.Equal(2, Count(NetNative.PeerServer, Wire.Type.Hello));
            Assert.Contains(Dev28Wire.DecodeHello(_net.Sent.Last(s => TypeOf(s.Frame) == Wire.Type.Hello).Frame).Channels, c => c.Name == late.Name);
        }
        finally { Forget(["parts-test:old"]); }
    }

    [Fact]
    public void A_33x_client_of_a_big_server_gets_one_WELCOME_and_no_new_message()
    {
        const string key = "parts-test:big-server";
        ModsBackend.Current = Loaded(100);
        for (var i = 0; i < 80; i++) Opened($"some-community-mod-{i:D3}:channel-{i:D4}");
        AsMod("big-value", () => NetEngine.SetProperty(key, () => new string('v', 5000)));
        try
        {
            Join(P, Wire.EncodeHello(HelloWith(mods: ModList(100))));
            Assert.DoesNotContain(_net.Sent, s => InParts(s.Frame));
            Assert.Equal(1, Count(P, Wire.Type.Welcome));
            Assert.InRange(Last(P, Wire.Type.Welcome)!.Length, 1, 8000);
            var welcome = Dev28Wire.DecodeWelcome(Last(P, Wire.Type.Welcome)!);
            Assert.Equal(100, welcome.Mods.Count);
            Assert.False(welcome.Properties.ContainsKey(key));
            Assert.Equal(1, Logged(key));  // left out of the one frame a 33.x game gets, and said
        }
        finally { Forget([key]); }
    }

    [Fact]
    public void A_long_refusal_arrives_and_says_how_many_more()
    {
        NetEngine.UseConfigForTests(new NetworkConfig { Advertise = false, ModSync = ModSyncPolicy.Refuse, ModSyncStated = true });
        ModsBackend.Current = Loaded(300);
        Join(P, Wire.EncodeHello(HelloWith()));
        var frame = Last(P, Wire.Type.Reject)!;
        Assert.InRange(frame.Length, 1, 8000);
        Assert.Contains("some-community-mod-007 1.2.3 (missing) and 292 more", Wire.DecodeReject(frame).Reason);
    }

    // ------------------------------------------------------------------------------------------------ the wait

    [Fact]
    public void Nothing_is_decided_on_a_part_and_both_sides_say_when_the_rest_does_not_come()
    {
        Clock();
        BigPack();
        var server = Start(P);
        Round(P);                      // the offer (and the shortened HELLO, which this server passes over)
        Round(P);                      // the pull
        var parts = 0;
        Round(P, (_, f) => TypeOf(f) != Wire.Type.Part || parts++ == 0);  // one part, then silence
        Assert.Equal(NetPeerState.Connecting, server.State);
        Assert.Equal(0, Count(P, Wire.Type.Welcome) + Count(P, Wire.Type.Reject) + Logged("joined with Kiln"));

        _clock = _clock.AddSeconds(19);
        ServerStep();
        ClientStep();
        Assert.Equal(0, Logged("did not arrive whole"));
        _clock = _clock.AddSeconds(2);
        ServerStep();
        ClientStep();
        Assert.Equal(1, Logged($"(0x{P:x}): its Kiln handshake did not arrive whole in 20 s (7985 of "));
        Assert.Equal(1, Logged("the server has Kiln, but it did not take this game's handshake whole in 20 s"));
        Assert.Equal(NetPeerState.Connecting, server.State);
        Assert.Equal(NetPeerState.Vanilla, NetEngine.ServerLink!.State);
    }

    [Fact]
    public void A_slow_but_honest_client_joins_and_is_not_called_vanilla_while_its_handshake_arrives()
    {
        NetEngine.UseConfigForTests(new NetworkConfig { Advertise = false, VanillaHoldSeconds = 0.0001 });
        Clock();
        var channels = BigPack();
        var server = Start(P, held: true);
        server.HeldSince = DateTime.UtcNow.AddSeconds(-1);
        for (var i = 0; i < 40 && server.State != NetPeerState.Ready; i++)
        {
            Round(P);
            _clock = _clock.AddSeconds(0.1);  // 200 ms there and back
            ServerStep();
            ClientStep();
            Assert.NotEqual(NetPeerState.Vanilla, server.State);
        }
        Round(P);
        Joined(server, channels);
        Assert.Equal(0, Logged("has no Kiln"));
        Assert.Empty(HoldsOf(P));  // this side's hold ended with the join
        ServerStep();
        Assert.NotEqual(NetAdmission.GateHoldAll, _gate.Mode);  // and nothing keeps kiln.net from letting the player in
    }

    private static IEnumerable<AdmissionEntry> HoldsOf(uint peer) => NetAdmission.Active.Where(e => e.Kind == AdmissionKind.PeerHold && e.Peer == peer);

    [Fact]
    public void Offering_again_and_again_does_not_keep_a_peer_from_being_judged()
    {
        NetEngine.UseConfigForTests(new NetworkConfig { Advertise = false, VanillaHoldSeconds = 0.0001 });
        Clock();
        _net.Flags[P] = NetNative.PeerHeld;
        NetEngine.OnPeer(P, true);
        var peer = NetEngine.ServerPeers().Single(p => p.Id == P);
        peer.HeldSince = DateTime.UtcNow.AddSeconds(-1);
        for (var id = 1u; id <= 3; id++)
        {
            NetEngine.OnFrame(P, OfferFrame(id, 5000));
            ServerStep();
            if (id == 1) Assert.Equal(NetPeerState.Connecting, peer.State);
            _clock = _clock.AddSeconds(21);
        }
        ServerStep();
        Assert.Equal(1, Logged("has no Kiln"));
        Assert.NotEqual(NetPeerState.Connecting, peer.State);
    }

    [Fact]
    public void A_channel_only_a_retried_HELLO_named_reaches_the_server_whose_WELCOME_answers_the_one_before()
    {
        ModsBackend.Current = new FakeMods();
        Start(P);
        var first = Dev28Wire.DecodeHello(FirstHello());
        Thread.Sleep(30);  // another nonce
        var late = Opened("parts-test:late");
        ClientTry();
        Assert.Equal(2, Count(NetNative.PeerServer, Wire.Type.Hello));
        var welcome = Wire.EncodeWelcome(new Wire.Welcome(Wire.Protocol, "test", first.Nonce, "warn", 1024, [], [], [],
            new Dictionary<string, string> { [HandshakeParts.Mark] = "1", ["parts-test:pad"] = new string('p', 900) }));
        NetEngine.OnFrame(NetNative.PeerServer, OfferFrame(1, (uint)welcome.Length, Wire.Type.Welcome));
        var w = Wire.Begin(Wire.Type.Part, HandshakeParts.PartHeader + welcome.Length);
        w.Byte((byte)Wire.Type.Welcome).UInt32(1).UInt32(0).UInt16((ushort)welcome.Length).Raw(welcome);
        NetEngine.OnFrame(NetNative.PeerServer, w.ToArray());
        Assert.Equal(NetPeerState.Ready, NetEngine.ServerLink!.State);
        Assert.Equal(3, Count(NetNative.PeerServer, Wire.Type.Hello));
        Assert.Contains(Dev28Wire.DecodeHello(_net.Sent.Last(s => TypeOf(s.Frame) == Wire.Type.Hello).Frame).Channels, c => c.Name == late.Name);
    }

    [Fact]
    public void A_lost_part_is_pulled_again_and_a_doubled_one_is_passed_over()
    {
        Clock();
        var channels = BigPack();
        var server = Start(P);
        var lost = 0;
        for (var i = 0; i < 20 && server.State != NetPeerState.Ready; i++)
        {
            var doubled = new List<byte[]>();
            Round(P, (to, f) =>
            {
                if (TypeOf(f) != Wire.Type.Part) return true;
                if (to == NetNative.PeerServer && lost++ == 1) return false;
                if (to == NetNative.PeerServer) doubled.Add(f);
                return true;
            });
            foreach (var again in doubled) NetEngine.OnFrame(P, again);
            _clock = _clock.AddSeconds(2.5);
            ServerStep();
            ClientStep();
        }
        Round(P);
        Joined(server, channels);
        Assert.Equal(0, Logged("dropped frame"));
    }

    [Fact]
    public void Padded_frames_read_as_the_frames_they_are()
    {
        var channels = BigPack();
        var server = Start(P);
        for (var i = 0; i < 20 && server.State != NetPeerState.Ready; i++)
            for (var end = _net.Sent.Count; _delivered < end; _delivered++)
            {
                var (to, frame) = _net.Sent.ElementAt(_delivered);
                if (InParts(frame)) frame = [.. frame, 0, 0, 0];  // the game transport pads to 4 bytes
                NetEngine.OnFrame(to == NetNative.PeerServer ? P : NetNative.PeerServer, frame);
            }
        Deliver(P);
        Joined(server, channels);
    }

    // ------------------------------------------------------------------------------------------------ a hostile peer

    private static byte[] OfferFrame(uint id, uint length, Wire.Type what = Wire.Type.Hello) =>
        HandshakeParts.Encode(new HandshakeParts.Offer(what, id, length, false));

    private static byte[] PartFrame(uint id, uint offset, int count, Wire.Type what = Wire.Type.Hello)
    {
        var w = Wire.Begin(Wire.Type.Part, HandshakeParts.PartHeader + count);
        w.Byte((byte)what).UInt32(id).UInt32(offset).UInt16((ushort)count).Raw(new byte[count]);
        return w.ToArray();
    }

    [Theory]
    [InlineData((byte)Wire.Type.Hello, HandshakeParts.MaxWhole + 1u)]
    [InlineData((byte)Wire.Type.Hello, uint.MaxValue)]
    [InlineData((byte)Wire.Type.Hello, 3u)]
    [InlineData((byte)Wire.Type.Welcome, 9000u)]
    public void An_offer_this_side_does_not_take_is_dropped(byte what, uint length)
    {
        Join(P, OfferFrame(1, length, (Wire.Type)what));
        Assert.Equal(0, Count(P, Wire.Type.Pull));
        Assert.Null(NetEngine.ServerPeers().Single(p => p.Id == P).Parts.In);
    }

    [Fact]
    public void A_flood_of_offers_is_pulled_once_a_second_and_holds_one_whole()
    {
        Clock();
        NetEngine.OnPeer(P, true);
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var id = 1u; id <= 30; id++) NetEngine.OnFrame(P, OfferFrame(id, HandshakeParts.MaxWhole));
        Assert.True(GC.GetAllocatedBytesForCurrentThread() - before < HandshakeParts.MaxWhole);  // nothing is set aside for an offer
        Assert.Equal(1, Count(P, Wire.Type.Pull));
        var peer = NetEngine.ServerPeers().Single(p => p.Id == P);
        Assert.Equal(30u, peer.Parts.In!.Id);
        _clock = _clock.AddSeconds(1);
        ServerStep();
        Assert.Equal(2, Count(P, Wire.Type.Pull));
        NetEngine.OnPeer(P, false);
        Assert.DoesNotContain(NetEngine.ServerPeers(), p => p.Id == P);
        Assert.Empty(HoldsOf(P));
    }

    [Theory]
    [InlineData(100)]                                // shorter than a part may be, and not the last
    [InlineData(4000)]                               // past the end of the whole
    public void A_part_that_cannot_belong_to_the_whole_ends_it(int count)
    {
        Join(P, OfferFrame(1, 2000));
        NetEngine.OnFrame(P, PartFrame(1, 0, count));
        Assert.Null(NetEngine.ServerPeers().Single(p => p.Id == P).Parts.In);
        Assert.Equal(1, Logged("dropped frame (bad handshake part)"));
    }

    [Fact]
    public void Parts_of_another_whole_or_out_of_order_are_not_taken()
    {
        Join(P, OfferFrame(2, 3000));
        var parts = NetEngine.ServerPeers().Single(p => p.Id == P).Parts;
        NetEngine.OnFrame(P, PartFrame(1, 0, 1000));                        // an older offer's
        NetEngine.OnFrame(P, PartFrame(2, 1000, 1000));                     // not the next
        NetEngine.OnFrame(P, PartFrame(2, 0, 1000, Wire.Type.Welcome));     // another kind
        Assert.Equal(0, parts.In!.Have);
        NetEngine.OnFrame(P, PartFrame(2, 0, 1000));
        NetEngine.OnFrame(P, PartFrame(2, 0, 1000));                        // twice
        Assert.Equal(1000, parts.In!.Have);
    }

    [Fact]
    public void A_whole_that_is_no_HELLO_is_said_as_an_unreadable_one()
    {
        Join(P, OfferFrame(1, 1000));
        NetEngine.OnFrame(P, PartFrame(1, 0, 1000));
        Assert.Equal(1, Logged("its Kiln handshake cannot be read (its parts are no hello)"));
    }

    [Fact]
    public void A_repeated_pull_is_served_five_times_more_at_most()
    {
        Clock();
        BigPack();
        Join(P, Wire.EncodeHello(HelloWith(new Dictionary<string, string> { [HandshakeParts.Mark] = "1" })));
        var offer = HandshakeParts.DecodeOffer(Last(P, Wire.Type.Offer)!);
        var pull = HandshakeParts.Encode(new HandshakeParts.Pull(offer.What, offer.Id, 0));
        NetEngine.OnFrame(P, pull);
        var window = Count(P, Wire.Type.Part);
        Assert.InRange(window, 2, HandshakeParts.Window);
        for (var i = 0; i < 20; i++) NetEngine.OnFrame(P, pull);      // at once: nothing
        Assert.Equal(window, Count(P, Wire.Type.Part));
        for (var i = 0; i < 20; i++)
        {
            _clock = _clock.AddSeconds(2.1);
            NetEngine.OnFrame(P, pull);
        }
        Assert.Equal(window * (1 + HandshakeParts.MaxResends), Count(P, Wire.Type.Part));
        // nor can one ask for what was never sent, or for a whole that is not offered
        NetEngine.OnFrame(P, HandshakeParts.Encode(new HandshakeParts.Pull(offer.What, offer.Id, offer.Length + 1)));
        NetEngine.OnFrame(P, HandshakeParts.Encode(new HandshakeParts.Pull(offer.What, offer.Id + 1, 0)));
        Assert.Equal(window * (1 + HandshakeParts.MaxResends), Count(P, Wire.Type.Part));
    }

    [Fact]
    public void An_offer_nobody_pulls_is_sent_three_times()
    {
        Clock();
        BigPack();
        var server = Connect(P, hosted: false);
        var offers = Count(P, Wire.Type.Offer);
        Opened("parts-test:late");  // the table goes in parts, and this time nothing answers
        for (var i = 0; i < 10; i++)
        {
            _clock = _clock.AddSeconds(3.1);
            ServerStep();
        }
        Assert.Equal(offers + HandshakeParts.MaxOffers, Count(P, Wire.Type.Offer));
        Assert.Equal(NetPeerState.Ready, server.State);
        Assert.False(server.Parts.Open);
    }
}
