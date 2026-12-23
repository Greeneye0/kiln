// SPDX-License-Identifier: MIT
using System.Text;
using Xunit;

namespace Kiln.Network.Tests;

/// <summary>Both sides of the handshake in one process over a fake kiln.net that, like the real one, refuses a frame over its max: War
/// Horse's hosted world, big mod lists, channels nobody can be told of, and what a peer can make this side copy or log.</summary>
public sealed partial class HandshakeLimitTests
{
    private const uint HostsOwn = 0x80;  // machine slot 0, as in War Horse's log

    /// <summary>Runs <paramref name="action"/> as a mod's code. The mod unloads when the test ends, and what it registered goes with it.</summary>
    private void AsMod(string id, Action action)
    {
        var mod = HostAccess.CreateContext(new ModInfo(id, id, "1.0.0", Path.GetTempPath()), 7100, Path.GetTempPath());
        var outer = ModContext.CurrentMod;
        ModContext.CurrentMod = mod;
        try { action(); }
        finally { ModContext.CurrentMod = outer; }
        _mods.Add(mod);
    }

    private static void Forget(IEnumerable<string> keys)
    {
        var all = (System.Collections.IDictionary)typeof(NetEngine).GetField("Properties", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!.GetValue(null)!;
        foreach (var key in keys) all.Remove(key);
    }

    private NetChannel Opened(string name, string version = "1", bool required = false)
    {
        var ch = NetEngine.Open(name, version, required, 0);
        _channels.Add(ch);
        return ch;
    }

    private static Wire.ModEntry[] ModList(int n) => Enumerable.Range(0, n).Select(i => new Wire.ModEntry($"some-community-mod-{i:D3}", "1.2.3", ModSide.Both)).ToArray();

    private static FakeMods Loaded(int n) => new(Enumerable.Range(0, n)
        .Select(i => new ModEntry($"some-community-mod-{i:D3}", $"Mod {i}", "1.2.3", $"/mods/{i}", ModSide.Both, ModState.Loaded, null, [], 0, null)).ToArray());

    /// <summary>This process as a game client on a server, its own (<paramref name="hosted"/>) or a remote one that runs the same code: what
    /// either sends reaches the other, but for a frame over the transport's max.</summary>
    private NetPeer Connect(uint peer, bool hosted)
    {
        NetEngine.TestHosting = hosted;
        Lifecycle.ModsLoaded = true;
        NetEngine.OnPeer(peer, true);
        NetEngine.OnPeer(NetNative.PeerServer, true);
        ClientTry();
        Deliver(peer);
        return NetEngine.ServerPeers().Single(p => p.Id == peer);
    }

    private static void ClientTry()
    {
        var link = NetEngine.ServerLink!;
        link.NextHelloAt = DateTime.UtcNow.AddSeconds(-1);
        if (link.HelloAttempts >= 3) link.LastHelloAt = DateTime.UtcNow.AddSeconds(-5);
        NetEngine.ClientUiFrame();
    }

    private void Deliver(uint peer)
    {
        for (; _delivered < _net.Sent.Count; _delivered++)
        {
            var (to, frame) = _net.Sent.ElementAt(_delivered);
            if (frame.Length > _net.MaxFrameBytes) continue;  // KILN_ERR_BUFFER_TOO_SMALL
            // a 33.x server drops a type it does not know
            if (_serverIs33 && to == NetNative.PeerServer && Wire.TryHeader(frame, out var type) && type >= Wire.Type.Offer) continue;
            if (to == NetNative.PeerServer) NetEngine.OnFrame(peer, frame);
            else if (to == peer) NetEngine.OnFrame(NetNative.PeerServer, frame);
        }
    }

    private bool _serverIs33;  // what reaches this process's server role is what a 33.x one reads

    /// <summary>The first HELLO this process's client sent as one frame.</summary>
    private byte[] FirstHello() => _net.Sent.First(s => s.Peer == NetNative.PeerServer && Wire.TryHeader(s.Frame, out var t) && t == Wire.Type.Hello).Frame;

    // ------------------------------------------------------------------------------------------------ both sides at once

    [Theory]
    [InlineData(HostsOwn, true)]
    [InlineData(P, false)]
    public void War_Horses_145_states_reach_every_channel_of_a_hosted_world_and_of_a_server(uint peer, bool hosted)
    {
        _anim.Serve(FakePlayerAnim.Names(145, "rider-mounts"));
        Assert.True(Encoding.UTF8.GetByteCount(string.Join(',', FakePlayerAnim.Names(145, "rider-mounts"))) > 4096);
        ModsBackend.Current = Loaded(10);
        var channels = Enumerable.Range(0, 64).Select(i => Opened($"warhorse-test:{i:D2}")).ToList();

        var server = Connect(peer, hosted);

        Assert.Equal(NetPeerState.Ready, server.State);
        Assert.Equal(NetPeerState.Ready, NetEngine.ServerLink!.State);
        Assert.All(channels, ch => Assert.True(server.HasChannel(ch.Name) && ch.ReachesServer, ch.Name));
        Assert.Empty(server.Warnings);
        var hello = Dev28Wire.DecodeHello(FirstHello());  // a released Kiln reads the shortened one
        Assert.Equal("145", hello.Properties[PlayerGraphGate.KeyCount]);
        // between two 1.0 sides every name arrives, both ways, whatever it takes
        Assert.Equal(145, server.Properties[PlayerGraphGate.KeyStates].Split(',').Length);
        Assert.Equal(145, NetEngine.ServerLink!.Properties[PlayerGraphGate.KeyStates].Split(',').Length);
        Assert.Equal(10, NetEngine.ServerLink!.Mods.Count);
        Assert.Equal(0, Logged("dropped frame") + Logged("cannot be read") + Logged("vanilla server"));
    }

    [Fact]
    public void Twenty_five_mods_and_150_channels_join_with_every_channel()
    {
        _anim.Serve(FakePlayerAnim.Names(200, "mounted-rider-swing-to-the-left-heavy"));
        ModsBackend.Current = Loaded(25);
        var channels = Enumerable.Range(0, 150).Select(i => Opened($"some-community-mod-{i % 25:D3}:part-{i:D3}")).ToList();
        var server = Connect(P, hosted: false);
        Assert.Equal(NetPeerState.Ready, server.State);
        Assert.Equal(NetPeerState.Ready, NetEngine.ServerLink!.State);
        Assert.All(channels, ch => Assert.True(server.HasChannel(ch.Name) && ch.ReachesServer, ch.Name));
        Assert.Equal(25, server.Mods.Count);
        Assert.Equal(_anim.Hash, server.Properties[PlayerGraphGate.KeyHash]);
        // the mods and channels take 6,300 bytes of one frame: the names went in parts, beside a shortened HELLO without them
        Assert.False(Dev28Wire.DecodeHello(FirstHello()).Properties.ContainsKey(PlayerGraphGate.KeyStates));
        Assert.Equal(200, server.Properties[PlayerGraphGate.KeyStates].Split(',').Length);
        Assert.Equal("200", server.Properties[PlayerGraphGate.KeyCount]);
    }

    /// <summary>How much fits a HELLO of 8,000 bytes: 64 channels of Kiln's own (14 letters on average, as in War Horse's log), 1,100 bytes of
    /// properties, and per mod one entry and so many channels with names like "some-community-mod-007:part-012".</summary>
    [Theory]
    [InlineData(1, 83)]
    [InlineData(2, 53)]
    [InlineData(6, 22)]
    public void So_many_mods_fit_a_hello(int channelsPerMod, int mods)
    {
        Wire.Hello Of(int n) => HelloWith(new Dictionary<string, string> { ["kiln.rest"] = new string('r', 1100), [PlayerGraphGate.KeyStates] = new string('s', 2048) }, ModList(n),
        [
            .. Enumerable.Range(0, 64).Select(i => new Wire.ChannelEntry(0, $"kiln:channel{i:D2}", "1", false)),
            .. Enumerable.Range(0, n * channelsPerMod).Select(i => new Wire.ChannelEntry(0, $"some-community-mod-{i / channelsPerMod:D3}:part-{i:D3}", "1", true)),
        ]);
        Assert.Equal(mods, Enumerable.Range(1, 400).TakeWhile(n => NetEngine.HelloFrame(Of(n), 8000).Length <= 8000).Last());  // docs/kiln/network.md "Limits"
    }

    [Fact]
    public void A_hello_that_cannot_be_sent_is_said_once_and_the_server_is_not_called_vanilla()
    {
        ModsBackend.Current = Loaded(30);
        for (var i = 0; i < 300; i++) Opened($"some-community-mod-{i % 30:D3}:part-{i:D3}");
        _serverIs33 = true;  // a 33.x server takes nothing in parts
        NetEngine.TestHosting = false;
        Lifecycle.ModsLoaded = true;
        NetEngine.OnPeer(P, true);
        NetEngine.OnPeer(NetNative.PeerServer, true);
        ClientTry();
        Deliver(P);
        for (var i = 0; i < 4; i++) ClientTry();
        Deliver(P);
        Assert.Null(Last(P, Wire.Type.Welcome));
        Assert.Equal(NetPeerState.Vanilla, NetEngine.ServerLink!.State);
        // (Kiln's own channels that another test of this process opened are in the count too)
        Assert.Equal(1, Logged($"over the transport's 8000-byte frame, and cannot be sent: 30 mods and {NetEngine.AllChannels().Count} channels are too many for it"));
        Assert.Equal(1, Logged("this game's Kiln handshake could not be sent (the warning above)"));
        Assert.Equal(0, Logged("vanilla server"));
    }

    [Fact]
    public void A_welcome_that_cannot_be_sent_is_said_once_per_player_on_the_server()
    {
        ModsBackend.Current = Loaded(30);
        for (var i = 0; i < 300; i++) Opened($"some-community-mod-{i % 30:D3}:part-{i:D3}");
        var hello = Wire.EncodeHello(HelloWith(mods: ModList(30)));
        Join(P, hello);
        NetEngine.OnFrame(P, hello);
        Join(Q, hello);
        Assert.Equal(1, Logged($"(0x{P:x}): this server's answer to the Kiln handshake is "));
        Assert.Equal(1, Logged($"(0x{Q:x}): this server's answer to the Kiln handshake is "));
    }

    // ------------------------------------------------------------------------------------------------ a channel nobody can be told of

    [Theory]
    [InlineData(65, "1", "its name is 130 bytes, over the 128-byte limit")]
    [InlineData(200, "1", "its name is 400 bytes, over the 128-byte limit")]
    [InlineData(1, "ééééééééééééééééééééééééééééééééé", "its version is 66 bytes, over the 64-byte limit")]
    public void A_channel_over_the_limit_works_in_this_game_and_costs_nobody_the_handshake(int letters, string version, string said)
    {
        NetEngine.UseConfigForTests(new NetworkConfig { Advertise = false, ModSync = ModSyncPolicy.Refuse, ModSyncStated = true });
        var name = new string('é', letters);
        var tooLong = Opened(name, version, required: true);
        Assert.Same(tooLong, NetEngine.Open(name, version, true, 0));  // as every channel: the same mod gets the same one
        Opened("limit-test:ok", required: true);

        var own = Connect(HostsOwn, hosted: true);  // single player, or the host: the channel is there
        Assert.Equal(NetPeerState.Ready, own.State);
        Assert.True(own.HasChannel(name) && tooLong.ReachesServer);

        // another player: in, with every channel but this one, although the mod calls it required
        Join(P, Wire.EncodeHello(HelloWith(channels: [new Wire.ChannelEntry(0, "limit-test:ok", "1", true)])));
        Assert.Null(Last(P, Wire.Type.Reject));
        var remote = NetEngine.ServerPeers().Single(p => p.Id == P);
        Assert.True(remote.HasChannel("limit-test:ok") && !remote.HasChannel(name));

        foreach (var frame in new[] { Last(P, Wire.Type.Welcome)!, Last(HostsOwn, Wire.Type.Welcome)! })
            Assert.DoesNotContain(Dev28Wire.DecodeWelcome(frame).Channels, c => c.Name == name);
        Assert.DoesNotContain(Dev28Wire.DecodeHello(FirstHello()).Channels, c => c.Name == name);
        Assert.Equal(1, Logged(said));
    }

    // ------------------------------------------------------------------------------------------------ what goes first

    [Fact]
    public void Name_lists_go_before_the_language_and_the_offer_that_decides_a_join()
    {
        var props = new Dictionary<string, string>
        {
            [BootGate.Key] = "altars=1111111111111111", [BootGate.PersonalKey] = "1", [BootGate.SharedKey] = "altars=2222222222222222+p", [PlayerLanguage.Key] = "de",
            [PlayerGraphGate.KeyHash] = "1111111111111111", [PlayerGraphGate.KeyCount] = "145", [PlayerGraphGate.KeyStates] = new string('s', 2048),
            [WorldTablesGate.KeyIds] = new string('i', 1000),
        };
        var hello = HelloWith(props);
        var whole = Wire.EncodeHello(hello).Length;
        var back = Wire.DecodeHello(NetEngine.HelloFrame(hello, whole - 100, out var offerLeftOut)).Properties;
        Assert.False(offerLeftOut);
        Assert.False(back.ContainsKey(PlayerGraphGate.KeyStates));
        Assert.Equal(props[WorldTablesGate.KeyIds], back[WorldTablesGate.KeyIds]);  // an older server would call the materials missing
        Assert.Equal((props[BootGate.SharedKey], "de"), (back[BootGate.SharedKey], back[PlayerLanguage.Key]));

        back = Wire.DecodeHello(NetEngine.HelloFrame(hello, whole - 2600, out offerLeftOut)).Properties;
        Assert.False(offerLeftOut);
        Assert.Equal(("+", props[BootGate.SharedKey]), (back[WorldTablesGate.KeyIds], back[BootGate.SharedKey]));
    }

    [Fact]
    public void The_list_of_doors_goes_last_of_all_and_its_hash_stays()
    {
        var props = new Dictionary<string, string>
        {
            [BootGate.Key] = "altars=1111111111111111", [BootGate.PersonalKey] = "1", [BootGate.SharedKey] = "altars=2222222222222222+p", [PlayerLanguage.Key] = "de",
            [PlayerGraphGate.KeyHash] = "1111111111111111", [PlayerGraphGate.KeyStates] = new string('s', 500),
            ["kiln.furniture"] = new string('a', 64), ["kiln.furniture.count"] = "12", [HandshakeFit.DoorList] = new string('d', 1000),
        };
        var hello = HelloWith(props);
        var whole = Wire.EncodeHello(hello).Length;
        // the names, the language and the offer are enough: the list stays, since a server refuses a player with other doors without it
        var back = Wire.DecodeHello(NetEngine.HelloFrame(hello, whole - 560, out var offerLeftOut)).Properties;
        Assert.True(offerLeftOut);
        Assert.Equal(props[HandshakeFit.DoorList], back[HandshakeFit.DoorList]);
        // nothing else left to cut: a HELLO that arrives is worth more
        var frame = NetEngine.HelloFrame(hello, whole - 1200, out _);
        Assert.InRange(frame.Length, 1, whole - 1200);
        back = Wire.DecodeHello(frame).Properties;
        Assert.False(back.ContainsKey(HandshakeFit.DoorList));
        Assert.Equal((props["kiln.furniture"], "12", props[BootGate.Key]), (back["kiln.furniture"], back["kiln.furniture.count"], back[BootGate.Key]));

        var welcome = new Wire.Welcome(Wire.Protocol, "test", 7, "warn", 1024, [], [], [.. Enumerable.Repeat(new string('w', 100), 10)],
            new Dictionary<string, string> { ["kiln.furniture"] = props["kiln.furniture"], [HandshakeFit.DoorList] = props[HandshakeFit.DoorList] });
        var fitted = HandshakeFit.Fit(welcome, 1700);  // fewer warnings are enough
        Assert.True(fitted.Properties.ContainsKey(HandshakeFit.DoorList) && fitted.Warnings.Count < 10);
        fitted = HandshakeFit.Fit(welcome, 600);
        Assert.InRange(Wire.EncodeWelcome(fitted).Length, 1, 600);
        Assert.Equal(props["kiln.furniture"], Assert.Single(fitted.Properties).Value);
    }

    [Fact]
    public void A_property_a_Kiln_service_sets_while_a_mods_code_runs_is_Kilns_not_the_mods()
    {
        const string kilns = "limitTestKilns", mods = "limitTestMods";
        AsMod("starts-a-service", () =>
        {
            NetEngine.SetProperty(kilns, PlayerLanguage.Client!);  // Kiln.Network's own code
            NetEngine.SetProperty(mods, () => "1");
        });
        Assert.False(NetEngine.IsModProperty(kilns));
        Assert.True(NetEngine.IsModProperty(mods));
    }

    /// <summary>1.0's own part of a HELLO: two channels more than 33.x (kiln:carried-items, kiln:visuals_overlay) and, with doors of mods,
    /// three properties of at most 1,180 bytes. The list of doors goes when nothing else does, so doors cost no mod its place.</summary>
    [Theory]
    [InlineData(1, 82)]
    [InlineData(2, 53)]
    [InlineData(6, 21)]
    public void So_many_mods_fit_a_hello_of_1_0(int channelsPerMod, int mods)
    {
        Wire.Hello Of(int n, bool doors)
        {
            var props = new Dictionary<string, string> { ["kiln.rest"] = new string('r', 1100), [PlayerGraphGate.KeyStates] = new string('s', 2048) };
            if (doors)
                (props["kiln.furniture"], props["kiln.furniture.count"], props[HandshakeFit.DoorList]) = (new string('a', 64), "40", new string('d', 1024));
            return HelloWith(props, ModList(n),
            [
                .. Enumerable.Range(0, 64).Select(i => new Wire.ChannelEntry(0, $"kiln:channel{i:D2}", "1", false)),
                new Wire.ChannelEntry(0, "kiln:carried-items", "1", false), new Wire.ChannelEntry(0, "kiln:visuals_overlay", "1", false),
                .. Enumerable.Range(0, n * channelsPerMod).Select(i => new Wire.ChannelEntry(0, $"some-community-mod-{i / channelsPerMod:D3}:part-{i:D3}", "1", true)),
            ]);
        }
        int Fit(bool doors) => Enumerable.Range(1, 400).TakeWhile(n => NetEngine.HelloFrame(Of(n, doors), 8000).Length <= 8000).Last();
        Assert.Equal(mods, Fit(doors: false));
        Assert.InRange(Fit(doors: true), mods - 2, mods);  // the hash and the count stay
    }

    [Fact]
    public void A_body_waiting_for_a_restart_is_told_however_long_its_name()
    {
        var props = NpcBodyGate.Properties([], [new string('é', 3000)]);
        Assert.InRange(Encoding.UTF8.GetByteCount(props[NpcBodyGate.KeyPending]), 1, NpcBodyGate.MaxValueBytes);
        Assert.Contains("restart required", NpcBodyGate.Difference([], props));
    }

    // ------------------------------------------------------------------------------------------------ a hostile peer

    [Fact]
    public void Values_over_the_limit_are_passed_over_without_a_copy()
    {
        var frame = Wire.EncodeHello(HelloWith(new Dictionary<string, string> { [new string('k', 20_000)] = "v", ["a"] = new string('v', 20_000), ["b"] = "kept" },
            [new Wire.ModEntry("mod", new string('9', 10_000), ModSide.Both)], [new Wire.ChannelEntry(0, new string('c', 10_000), "1", false)]));
        Wire.DecodeHello(frame);  // compiled
        var before = GC.GetAllocatedBytesForCurrentThread();
        var hello = Wire.DecodeHello(frame);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.True(allocated < 10_000, $"{allocated} bytes for a frame of {frame.Length}");
        Assert.Equal("kept", Assert.Single(hello.Properties).Value);
        Assert.Equal([20_000, 20_000], hello.LeftOut.Select(x => x.Bytes));
        Assert.All(hello.LeftOut, x => Assert.True(x.Key.Length <= Wire.MaxPropertyKeyBytes));
    }

    [Fact]
    public void A_value_within_the_limit_is_read_as_before_even_when_it_is_not_text()
    {
        var bytes = Enumerable.Repeat((byte)0xFF, 4096).ToArray();  // every byte becomes a 3-byte character when decoded
        var frame = Frame(w => w.VarUInt(1).String("k").VarUInt(4096).Raw(bytes));
        Assert.Equal(Dev28Wire.DecodeHello(frame).Properties, Wire.DecodeHello(frame).Properties);
        Assert.Empty(Wire.DecodeHello(frame).LeftOut);
    }

    [Fact]
    public void A_text_is_cut_at_a_characters_end_when_received_and_when_sent()
    {
        var text = "a" + string.Concat(Enumerable.Repeat("🐎", 1000));  // the cut would fall inside a horse
        var received = Wire.DecodeReject(Wire.EncodeReject(new Wire.Reject(text, []))).Reason;
        Assert.Equal(Wire.Cut(text, Wire.MaxTextBytes), received);
        Assert.EndsWith("🐎...", received);
        var version = Wire.WireField(string.Concat(Enumerable.Repeat("é", 100)));
        Assert.Equal(new string('é', 27) + "~", version[..28]);
        Assert.Equal(version, Wire.WireField(version));  // cut once
    }

    [Fact]
    public void Names_and_keys_of_a_peer_stay_on_one_log_line()
    {
        _net.Names[P] = "Eve\n[E] forged line\u202E\r";
        Join(P, Wire.EncodeHello(HelloWith(new Dictionary<string, string> { ["key\n[E] forged"] = new string('v', 5000) }) with { KilnVersion = "1\n[E] forged" }));
        _net.Names[Q] = "Mallory\nforged";
        Join(Q, Frame(w => w.VarUInt(257)));
        lock (_anim.Lines) Assert.All(_anim.Lines, l => Assert.DoesNotContain(l, c => char.IsControl(c) || c == '\u202E'));
        Assert.Equal(1, Logged("Eve?[E] forged line??: handshake property over the size limit, left out (read as not sent): key?[E] forged (5000 bytes)"));
        Assert.Equal(1, Logged("Eve?[E] forged line?? (0xc7) joined with Kiln 1?[E] forged"));
        Assert.Equal(1, Logged("peer Mallory?forged (0xc8): its Kiln handshake cannot be read (too many properties)"));
    }

    [Fact]
    public void A_channel_named_twice_makes_the_hello_unreadable_not_the_engine_throw()
    {
        var frame = Wire.EncodeHello(HelloWith(channels: [new Wire.ChannelEntry(0, "twice:a", "1", false), new Wire.ChannelEntry(0, "twice:a", "2", false)]));
        Join(P, frame);
        NetEngine.OnFrame(P, frame);
        Assert.Null(Last(P, Wire.Type.Welcome));
        Assert.Equal(1, Logged("its Kiln handshake cannot be read (the same channel twice)"));
    }

    // ------------------------------------------------------------------------------------------------ this service's other messages

    [Fact]
    public void Other_messages_keep_their_texts_within_their_readers_limits()
    {
        var text = new string('é', 5000);
        var w = new NetWriter();
        new ConfigSync.Ack(1, 2, 3, text).Encode(w);
        var r = new NetReader(w.WrittenSpan);
        Assert.Equal(Wire.Cut(text, 4096), ConfigSync.Ack.Decode(ref r).Detail);
        w = new NetWriter();
        new SteamGuardRelay.LatchRequest(1, text).Encode(w);
        r = new NetReader(w.WrittenSpan);
        Assert.Equal(Wire.Cut(text, 256), SteamGuardRelay.LatchRequest.Decode(ref r).Reason);
        // a config whose id is over the reader's 256 bytes, in fewer characters: left out, not sent to lose the state
        var parts = ConfigSync.Split(1, [new ConfigSync.Item(new string('é', 200), "mod", ConfigKind.Common, "{}"), new ConfigSync.Item("mod:ok", "mod", ConfigKind.Common, "{}")], 8000, out var skipped);
        Assert.Equal("mod:ok", Assert.Single(Assert.Single(parts).Items).Id);
        Assert.Single(skipped);
    }
}
