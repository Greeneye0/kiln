// SPDX-License-Identifier: MIT
using System.Text;
using Xunit;

namespace Kiln.Network.Tests;

/// <summary>Nothing a HELLO, WELCOME or REJECT is given may cost the handshake: values, names and texts over the reader's limits,
/// frames over the transport's, and an older peer's values. Frames go through the engine's entry on a fake kiln.net.</summary>
[Collection(nameof(SteamGuardRelayTests))]  // the engine's statics: never at once with the other engine tests
public sealed partial class HandshakeLimitTests : IDisposable
{
    private const uint P = 0xC7, Q = 0xC8;
    private readonly AdmissionTests.FakeGate _gate = new();
    private readonly AdmissionTests.FakeNet _net = new() { MaxFrameBytes = 8000 };
    private readonly FakePlayerAnim _anim = new();
    private readonly IKilnBackend _previous = Backend.Current;
    private readonly bool _modsLoaded = Lifecycle.ModsLoaded;
    private readonly List<ModContext> _mods = [];
    private readonly List<NetChannel> _channels = [];
    private int _delivered;

    public HandshakeLimitTests()
    {
        Backend.Current = _anim;
        NetNative.TestTransport = _net;
        NetEngine.TestServerRole = true;
        NetAdmission.ResetForTests();
        NetAdmission.TestGate = _gate;
        ModsBackend.Current = new FakeMods();
        NetEngine.UseConfigForTests(new NetworkConfig { Advertise = false });
    }

    public void Dispose()
    {
        foreach (var p in new[] { P, Q, HostsOwn, NetNative.PeerServer }) NetEngine.OnPeer(p, false);
        foreach (var ch in _channels) NetEngine.Close(ch);
        foreach (var mod in _mods) mod.Retire();
        Lifecycle.ModsLoaded = _modsLoaded;
        NetEngine.TestHosting = null;
        NetEngine.TestPartsClock = null;
        NetAdmission.ResetForTests();
        NetAdmission.TestGate = null;
        NetEngine.UseConfigForTests(new NetworkConfig());
        NetNative.TestTransport = null;
        NetEngine.TestServerRole = null;
        ModsBackend.Current = null;
        Backend.Current = _previous;
        _anim.Dispose();
    }

    private sealed class FakeMods(params ModEntry[] mods) : IModsBackend
    {
        public IReadOnlyList<ModEntry> All => mods;
        public ModSide Side => ModSide.Server;
        public ModEntry? Get(string id) => mods.FirstOrDefault(m => m.Id == id);
        public ModStats Stats(string id) => default;
        public bool Send(ModContext? sender, string targetId, string method, object? payload) => false;
        public Task<ModOperationResult> Request(ModOperation op, string arg) => throw new NotSupportedException();
        public void Request(ModOperation op, string arg, Action<ModOperationResult> done, ModContext? caller) => throw new NotSupportedException();
    }

    private static Wire.Hello HelloWith(IReadOnlyDictionary<string, string>? properties = null, IReadOnlyList<Wire.ModEntry>? mods = null,
        IReadOnlyList<Wire.ChannelEntry>? channels = null) =>
        new(Wire.Protocol, "test", 7, mods ?? [], channels ?? [], properties ?? new Dictionary<string, string>());

    private void Join(uint peer, byte[] frame)
    {
        NetEngine.OnPeer(peer, true);
        NetEngine.OnFrame(peer, frame);
    }

    private byte[]? Last(uint peer, Wire.Type type) =>
        _net.Sent.Where(s => s.Peer == peer && Wire.TryHeader(s.Frame, out var t) && t == type).Select(s => s.Frame).LastOrDefault();

    private int Logged(string part) { lock (_anim.Lines) return _anim.Lines.Count(l => l.Contains(part, StringComparison.Ordinal)); }

    private static Dictionary<string, string> PropertyValues(bool hello) =>
        (Dictionary<string, string>)typeof(NetEngine).GetMethod("PropertyValues", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!
            .Invoke(null, [hello])!;

    // ------------------------------------------------------------------------------------------------ War Horse's states

    [Theory]
    [InlineData("mounted-rider-swing-to-the-left-heavy")]
    [InlineData("reiter-schlägt-weit-über-den-Kopf-🐎")]
    public void Two_hundred_long_state_names_come_back_in_a_welcome_that_reads(string word)
    {
        _anim.Serve(FakePlayerAnim.Names(200, word));
        Join(P, Wire.EncodeHello(HelloWith(PlayerGraphGate.Properties())));
        var frame = Last(P, Wire.Type.Welcome)!;
        var welcome = Wire.DecodeWelcome(frame);
        Assert.Equal("200", welcome.Properties[PlayerGraphGate.KeyCount]);
        Assert.Equal(_anim.Hash, welcome.Properties[PlayerGraphGate.KeyHash]);
        Assert.InRange(Encoding.UTF8.GetByteCount(welcome.Properties[PlayerGraphGate.KeyStates]), 1, 2048);
        Assert.Empty(welcome.LeftOut);
        Assert.Equal(welcome.Properties, Dev28Wire.DecodeWelcome(frame).Properties);
    }

    [Fact]
    public void The_same_two_hundred_states_agree_and_one_more_is_still_found()
    {
        var names = FakePlayerAnim.Names(200, "mounted-rider-swing-to-the-left-heavy");
        _anim.Serve(names);
        var same = PlayerGraphGate.Properties();
        _anim.Serve([.. names, "zz-mod/one-more"]);
        var more = PlayerGraphGate.Properties();

        _anim.Serve(names);
        Join(P, Wire.EncodeHello(HelloWith(same)));
        Assert.NotNull(Last(P, Wire.Type.Welcome));
        Assert.Null(Last(P, Wire.Type.Reject));

        Join(Q, Wire.EncodeHello(HelloWith(more)));
        var reject = Wire.DecodeReject(Last(Q, Wire.Type.Reject)!);
        Assert.Contains("your game has 201 states (kiln-warhorse/", reject.Reason);
        Assert.Contains("the server has 200 states from mods (kiln-warhorse/", reject.Reason);
        Assert.DoesNotContain("you don't have", reject.Reason);
    }

    [Fact]
    public void An_older_clients_long_list_joins_and_the_log_says_it_was_left_out_once()
    {
        _anim.Serve(FakePlayerAnim.Names(145, "mounted-rider-swing"));
        var frame = Wire.EncodeHello(HelloWith(new Dictionary<string, string>
        {
            [PlayerGraphGate.KeyHash] = _anim.Hash,
            [PlayerGraphGate.KeyStates] = new string('s', 4450),
            [PlayerGraphGate.KeyCount] = "145",
        }));
        Assert.Equal([new Wire.LeftOutProperty(PlayerGraphGate.KeyStates, 4450)], Wire.DecodeHello(frame).LeftOut);
        Join(P, frame);
        NetEngine.OnFrame(P, frame);  // the client's next HELLO on the same connection
        Assert.NotNull(Last(P, Wire.Type.Welcome));
        Assert.Null(Last(P, Wire.Type.Reject));
        Assert.Equal(1, Logged("handshake property over the size limit, left out (read as not sent): kiln.playeranim.states (4450 bytes)"));
    }

    [Fact]
    public void An_older_servers_long_values_and_texts_read_on_the_client()
    {
        var welcome = new Wire.Welcome(Wire.Protocol, "0.2.0-dev.33.27", 7, "warn", 1024, [], [new Wire.ChannelEntry(1, new string('é', 100), "1", false),
            new Wire.ChannelEntry(2, "mod:ok", "1", false)], [new string('w', 3000), "short"],
            new Dictionary<string, string> { [PlayerGraphGate.KeyStates] = new string('s', 4450), ["a"] = "b" });
        var frame = Wire.EncodeWelcome(welcome);
        Assert.Throws<NetFormatException>(() => Dev28Wire.DecodeWelcome(frame));
        var back = Wire.DecodeWelcome(frame);
        Assert.Equal("mod:ok", Assert.Single(back.Channels).Name);
        Assert.Equal([new string('w', 2045) + "...", "short"], back.Warnings);
        Assert.Equal("b", Assert.Single(back.Properties).Value);
    }

    // ------------------------------------------------------------------------------------------------ what goes out

    [Fact]
    public void A_services_check_with_a_10000_byte_value_costs_only_that_value_and_one_warning()
    {
        using var check = NetHandshakeChecks.Register(new NetHandshakeChecks.Check("huge layout",
            () => new Dictionary<string, string> { ["kiln.test.huge"] = new string('x', 10_000), ["kiln.test.small"] = "1" }, _ => null));
        Join(P, Wire.EncodeHello(HelloWith()));
        Join(Q, Wire.EncodeHello(HelloWith()));
        foreach (var peer in new[] { P, Q })
        {
            var welcome = Dev28Wire.DecodeWelcome(Last(peer, Wire.Type.Welcome)!);
            Assert.False(welcome.Properties.ContainsKey("kiln.test.huge"));
            Assert.Equal("1", welcome.Properties["kiln.test.small"]);
        }
        Assert.False(PropertyValues(hello: true).ContainsKey("kiln.test.huge"));
        Assert.Equal(1, Logged("handshake property \"kiln.test.huge\" is not sent: its value is 10000 bytes, over the 4096-byte limit"));
    }

    [Fact]
    public void A_mods_property_with_too_long_a_value_or_name_is_not_sent()
    {
        var longName = "mymod." + new string('n', 130);
        var keys = new[] { "mymod.blob", longName, "mymod.fits" };
        try
        {
            NetEngine.SetProperty("mymod.blob", () => new string('é', 2049));  // 4,098 bytes in 2,049 characters
            NetEngine.SetProperty(longName, () => "v");
            NetEngine.SetProperty("mymod.fits", () => new string('é', 2048));
            var props = PropertyValues(hello: true);
            Assert.False(props.ContainsKey("mymod.blob") || props.ContainsKey(longName));
            Assert.Equal(2048, props["mymod.fits"].Length);
            Assert.Equal(1, Logged("handshake property \"mymod.blob\" is not sent: its value is 4098 bytes"));
            Assert.Equal(1, Logged("is not sent: its name is 136 bytes"));
        }
        finally
        {
            Forget(keys);
        }
    }

    [Fact]
    public void A_long_mod_version_is_cut_alike_on_both_sides()
    {
        var version = "1.0.0+" + new string('a', 80);
        ModsBackend.Current = new FakeMods(new ModEntry("longver", "Long Version", version, "/mods/longver", ModSide.Both, ModState.Loaded, null, [], 0, null));
        NetEngine.UseConfigForTests(new NetworkConfig { Advertise = false, ModSync = ModSyncPolicy.Refuse, ModSyncStated = true });
        // an older client sends the whole version; today's sends it cut
        Join(P, Wire.EncodeHello(HelloWith(mods: [new Wire.ModEntry("longver", version, ModSide.Both)])));
        Join(Q, Wire.EncodeHello(HelloWith(mods: [new Wire.ModEntry("longver", Wire.WireField(version), ModSide.Both)])));
        foreach (var peer in new[] { P, Q })
        {
            var welcome = Dev28Wire.DecodeWelcome(Last(peer, Wire.Type.Welcome)!);
            Assert.StartsWith(version[..55] + "~", Assert.Single(welcome.Mods).Version);
            Assert.Equal(64, welcome.Mods[0].Version.Length);
        }
        // another build of it, the same up to the cut: still another version
        const uint r = 0xC9;
        try
        {
            Join(r, Wire.EncodeHello(HelloWith(mods: [new Wire.ModEntry("longver", version + "b", ModSide.Both)])));
            Assert.Null(Last(r, Wire.Type.Welcome));
            Assert.NotNull(Last(r, Wire.Type.Reject));
        }
        finally { NetEngine.OnPeer(r, false); }
    }

    [Fact]
    public void A_hello_still_over_the_frame_goes_without_its_name_lists()
    {
        var props = new Dictionary<string, string>
        {
            [PlayerGraphGate.KeyHash] = "1111111111111111", [PlayerGraphGate.KeyStates] = new string('s', 2048),
            [WorldTablesGate.KeyIds] = new string('i', 4096), [NpcBodyGate.KeyList] = new string('n', 2048), [NpcBodyGate.KeyCount] = "20",
        };
        var frame = NetEngine.HelloFrame(HelloWith(props), 3000);
        Assert.InRange(frame.Length, 1, 3000);
        var back = Wire.DecodeHello(frame);
        Assert.Equal("+", back.Properties[WorldTablesGate.KeyIds]);  // the last to go, left as a list cut to nothing
        Assert.Equal("1111111111111111", back.Properties[PlayerGraphGate.KeyHash]);
        Assert.Equal("20", back.Properties[NpcBodyGate.KeyCount]);
        Assert.Equal(Wire.EncodeHello(HelloWith(props)), NetEngine.HelloFrame(HelloWith(props), 16_000));  // room: as it is
    }

    [Fact]
    public void A_hello_past_the_property_count_goes_without_mods_own()
    {
        // Kiln's own without "kiln." before it decide too: without voxelStoreDynamic a server with a big world refuses the player
        string[] kilns = [PlayerGraphGate.KeyHash, "voxelStoreDynamic", "voxelStoreAvailMiB", "repl.ext", "playerHolds"];
        var props = Enumerable.Range(0, 300).ToDictionary(i => $"mod.prop-{i:D3}", _ => "", StringComparer.Ordinal);
        AsMod("count", () => { foreach (var key in props.Keys.ToList()) NetEngine.SetProperty(key, () => ""); });
        foreach (var key in kilns) props[key] = "1";
        var back = Dev28Wire.DecodeHello(NetEngine.HelloFrame(HelloWith(props), 8000));
        Assert.Equal(Wire.MaxProperties, back.Properties.Count);
        Assert.All(kilns, key => Assert.True(back.Properties.ContainsKey(key), key));
        Assert.True(back.Properties.ContainsKey("mod.prop-000"));
    }

    [Fact]
    public void A_welcome_over_the_frame_or_the_limits_is_fitted()
    {
        var warnings = Enumerable.Range(0, 400).Select(i => $"server mod not on this client: a-community-mod-with-a-long-id-{i:D3} 1.2.3").ToList();
        warnings[0] = new string('é', 3000);
        var welcome = new Wire.Welcome(Wire.Protocol, "test", 7, "warn", 1024, [], [], warnings,
            new Dictionary<string, string> { [PlayerGraphGate.KeyStates] = new string('s', 2048), [PlayerGraphGate.KeyHash] = "1111111111111111" });
        var roomy = Dev28Wire.DecodeWelcome(Wire.EncodeWelcome(HandshakeFit.Fit(welcome, 1 << 20)));
        Assert.Equal(Wire.MaxTextLines, roomy.Warnings.Count);
        Assert.Equal("and 145 more", roomy.Warnings[^1]);
        Assert.InRange(Encoding.UTF8.GetByteCount(roomy.Warnings[0]), 2040, 2048);

        var frame = Wire.EncodeWelcome(HandshakeFit.Fit(welcome, 8000));
        Assert.InRange(frame.Length, 1, 8000);
        var back = Dev28Wire.DecodeWelcome(frame);
        Assert.False(back.Properties.ContainsKey(PlayerGraphGate.KeyStates));
        Assert.Equal("1111111111111111", back.Properties[PlayerGraphGate.KeyHash]);
        Assert.EndsWith(" more", back.Warnings[^1]);
        Assert.True(back.Warnings.Count > 1);
    }

    [Fact]
    public void A_refusal_too_long_for_the_reader_or_the_frame_still_says_why()
    {
        var details = Enumerable.Range(0, 400).Select(i => $"a-community-mod-with-a-long-id-{i:D3} 1.2.3 (missing)").ToList();
        var frame = NetEngine.EncodeRejectAdvertised(new Wire.Reject("This server requires mods you do not have: " + new string('é', 3000), details));
        Assert.InRange(frame.Length, 1, 8000);
        var (reason, listed) = Wire.DecodeRejectV1(frame);
        Assert.StartsWith("This server requires mods you do not have: é", reason);
        Assert.InRange(Encoding.UTF8.GetByteCount(reason), 2040, 2048);
        Assert.EndsWith(" more", listed[^1]);
    }

    // ------------------------------------------------------------------------------------------------ what is still refused

    private static byte[] Frame(Action<NetWriter> properties)
    {
        var w = Wire.Begin(Wire.Type.Hello);
        w.UInt16(Wire.Protocol).String("test").UInt32(7).VarUInt(0).VarUInt(0);
        properties(w);
        return w.ToArray();
    }

    public static TheoryData<string, byte[]> Malformed => new()
    {
        { "a value longer than the frame", Frame(w => w.VarUInt(1).String("k").VarUInt(5000).Raw("short"u8)) },
        { "a long key longer than the frame", Frame(w => w.VarUInt(1).VarUInt(9000).Raw("k"u8)) },
        { "a property missing", Frame(w => w.VarUInt(2).String("k").String("v")) },
        { "too many properties", Frame(w => w.VarUInt(257)) },
        { "a huge varint length", Frame(w => w.VarUInt(1).String("k").VarUInt(ulong.MaxValue)) },
    };

    [Theory]
    [MemberData(nameof(Malformed))]
    public void A_malformed_hello_is_refused_and_said_once_per_connection(string what, byte[] frame)
    {
        Assert.Throws<NetFormatException>(() => Wire.DecodeHello(frame));
        Join(P, frame);
        NetEngine.OnFrame(P, frame);
        NetEngine.OnFrame(P, frame);
        Assert.Null(Last(P, Wire.Type.Welcome));
        Assert.True(Logged("its Kiln handshake cannot be read (") == 1, what);
        Assert.Equal(1, Logged("Kiln and its mods stay off for this player"));
        Assert.Equal(0, Logged("dropped frame (bad hello"));
    }

    [Fact]
    public void A_strict_reader_refuses_what_it_would_otherwise_leave_out()
    {
        var long_ = Wire.EncodeHello(HelloWith(new Dictionary<string, string> { ["k"] = new string('v', 4097) }));
        var name = Wire.EncodeHello(HelloWith(channels: [new Wire.ChannelEntry(0, new string('c', 129), "1", false)]));
        foreach (var frame in new[] { long_, name })
        {
            Assert.Throws<NetFormatException>(() => Wire.DecodeHello(frame, strict: true));
            Wire.DecodeHello(frame);
        }
    }

    [Fact]
    public void An_unreadable_welcome_is_said_once_on_the_client()
    {
        NetEngine.OnPeer(NetNative.PeerServer, true);
        var w = Wire.Begin(Wire.Type.Welcome);
        w.UInt16(Wire.Protocol);
        for (var i = 0; i < 3; i++) NetEngine.OnFrame(NetNative.PeerServer, w.ToArray());
        Assert.Equal(1, Logged("the server answered the Kiln handshake, but this Kiln cannot read the answer"));
    }

    // ------------------------------------------------------------------------------------------------ building materials

    private static readonly List<(int Id, string Guid, string Label)> Materials =
        Enumerable.Range(0, 200).Select(i => (200 + i, $"{i:x32}", $"brick-{i:D3} (mod bricks)")).ToList();

    [Fact]
    public void A_material_hash_without_a_list_means_cut_only_when_the_list_was_left_out()
    {
        // this side has no materials; the client's hash differs (crafting props alone give one, and no ids)
        var client = new Dictionary<string, string> { [WorldTablesGate.KeyHash] = "aaaaaaaaaaaaaaaa" };
        Assert.Contains("the lists differ.", WorldTablesGate.Difference(client));
        Assert.Contains("too long to name each material", WorldTablesGate.Difference(client, [new(WorldTablesGate.KeyIds, 5000)]));
    }

    [Fact]
    public void A_long_material_list_is_cut_at_an_entry_and_names_nothing_as_missing()
    {
        var entries = Materials.Select(m => $"{m.Id}={m.Guid}").ToList();
        var ids = WorldTablesGate.Bounded(entries);
        Assert.InRange(Encoding.UTF8.GetByteCount(ids), 4000, 4096);
        var parts = ids.Split(',');
        Assert.Equal("+", parts[^1]);
        Assert.Equal(entries.Take(parts.Length - 1), parts[..^1]);
        Assert.Equal(string.Join(',', entries.Take(20)), WorldTablesGate.Bounded(entries.Take(20)));  // one that fits is as it was

        foreach (var sent in new[] { ids, null })
        {
            var text = WorldTablesGate.Describe(Materials, sent, null, null);
            Assert.DoesNotContain("you don't have", text);
            Assert.Contains("the lists differ (too long to name each material in the handshake)", text);
        }
        // what is listed and differs is still named
        var moved = WorldTablesGate.Describe(Materials, "999=" + Materials[0].Guid + ",+");
        Assert.Contains("brick-000 (mod bricks) is id 200 here and 999 on your game", moved);
        Assert.DoesNotContain("you don't have", moved);
        var pools = new Dictionary<string, string> { ["a:one"] = "1", ["b:two"] = "2" };
        Assert.DoesNotContain("you don't have the material pool", WorldTablesGate.Describe([], "", pools, "a:one=1,+"));
    }
}
