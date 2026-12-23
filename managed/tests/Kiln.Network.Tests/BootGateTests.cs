// SPDX-License-Identifier: MIT
using Xunit;

namespace Kiln.Network.Tests;

/// <summary>Boot content at the join (docs/kiln/network.md "Boot content at the join"): the <c>kiln.boot</c> handshake property, peers
/// of 0.2.0-dev.28 in both directions (frames recorded as that release writes them, and its decoder), and the server's decision for
/// each <c>modSync</c> value and each side that sends no fingerprint. Hellos go through the engine's frame entry on a fake kiln.net.</summary>
[Collection(nameof(SteamGuardRelayTests))]  // the engine's statics and ModsBackend: never at once with the other engine tests
public sealed class BootGateTests : IDisposable
{
    private const uint P = 0xB7;
    private const string Altars = "more-flame-altars";
    private const string ServerFp = "1111111111111111222222222222222233333333333333334444444444444444";
    private const string Same = "1111111111111111";
    private const string Other = "9999999999999999";

    // HELLO and WELCOME as Kiln 0.2.0-dev.28 writes them (Wire.cs at the dev.28 cut 8e0303af; out/bootfp/scripts/dev28frames.py):
    // a client with more-flame-altars 1.0.0 (both) and minimap 2.1.0 (client), the channel kiln:content 1, the world-table and
    // player-graph hashes; a server under refuse with more-flame-altars, kiln:content and its advertised properties.
    private const string Dev28Hello =
        "4b4e010101000c302e322e302d6465762e32380128000002116d6f72652d666c616d652d616c7461727305312e302e3002076d696e696d617005322e312e30" +
        "010100000c6b696c6e3a636f6e74656e7401310002106b696c6e2e776f726c647461626c657310303030303030303030303030303030300f6b696c6e2e70" +
        "6c61796572616e696d1030303030303030303030303030303030";
    private const string Dev28Welcome =
        "4b4e010201000c302e322e302d6465762e323801280000067265667573650000040001116d6f72652d666c616d652d616c7461727305312e302e3002010100" +
        "0c6b696c6e3a636f6e74656e740131000005106b696c6e2e776f726c647461626c657310303030303030303030303030303030300f6b696c6e2e706c617965" +
        "72616e696d10303030303030303030303030303030300e6b696c6e2e7365727665722e6964107372762d303132333435363738396162106b696c6e2e73657276" +
        "65722e6b696c6e0c302e322e302d6465762e3238136b696c6e2e72657175697265642e636f756e740130";

    private readonly AdmissionTests.FakeGate _gate = new();
    private readonly AdmissionTests.FakeNet _net = new();
    private readonly LogBackend _log = new();
    private readonly IKilnBackend _previousBackend = Backend.Current;
    private Dictionary<string, string> _serverBoot = new(StringComparer.Ordinal);

    public BootGateTests()
    {
        Backend.Current = _log;
        NetNative.TestTransport = _net;
        NetEngine.TestServerRole = true;
        NetAdmission.ResetForTests();
        NetAdmission.TestGate = _gate;
        BootGate.TestSource = () => _serverBoot;
        ModsBackend.Current = new FakeMods(new ModEntry(Altars, "More Flame Altars", "1.0.0", "/mods/altars", ModSide.Both, ModState.Loaded, null, [], 0, null));
    }

    public void Dispose()
    {
        NetEngine.OnPeer(P, false);
        NetAdmission.ResetForTests();
        NetAdmission.TestGate = null;
        NetEngine.UseConfigForTests(new NetworkConfig());
        NetNative.TestTransport = null;
        NetEngine.TestServerRole = null;
        BootGate.TestSource = null;
        BootGate.TestSharedSource = null;
        global::Kiln.Host.BootFingerprint.RegistrySource = null;
        ModsBackend.Current = null;
        Backend.Current = _previousBackend;
    }

    private sealed class LogBackend : IKilnBackend
    {
        public readonly List<string> Lines = [];
        public string Version => "0.2.0-dev.29";
        public bool IsTickThread => true;
        public bool HasFeature(string name) => false;
        public void Log(ulong owner, LogLevel level, string text) { lock (Lines) Lines.Add($"[{level}] {text}"); }
        public nint Service(string name, uint minVersion) => 0;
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

    private static byte[] Hex(string s) => Convert.FromHexString(s);

    private static NetworkConfig Policy(ModSyncPolicy? policy) => policy is { } p
        ? new NetworkConfig { ModSync = p, ModSyncStated = true, Advertise = false }
        : new NetworkConfig { Advertise = false };  // modSync not set: the default (warn, plus the stated clients: "mod" rule)

    private NetPeer Up()
    {
        NetEngine.OnPeer(P, true);
        return NetEngine.ServerPeers().Single(x => x.Id == P);
    }

    private void Hello(string? boot, string version = "1.0.0", bool withMod = true)
    {
        var props = new Dictionary<string, string>(StringComparer.Ordinal);
        if (boot != null) props[BootGate.Key] = boot;
        var mods = withMod ? new List<Wire.ModEntry> { new(Altars, version, ModSide.Both) } : [];
        NetEngine.OnFrame(P, Wire.EncodeHello(new Wire.Hello(Wire.Protocol, "0.2.0-dev.29", 7, mods, [], props)));
    }

    [Theory]
    [InlineData(ModSyncPolicy.Refuse, true, true)]
    [InlineData(ModSyncPolicy.Warn, false, true)]
    [InlineData(ModSyncPolicy.Off, false, false)]
    public void Registry_boot_values_follow_modSync_and_report_the_difference(ModSyncPolicy policy, bool rejected, bool warned)
    {
        RegistryHello(policy, "1:" + new string('c', 64) + ":" + new string('b', 64));
        Assert.Equal(rejected, LastReject() != null);
        var text = rejected ? LastReject()!.Reason : string.Join(" ", LastWelcome()!.Warnings);
        Assert.Equal(warned, text.Contains("registry", StringComparison.Ordinal));
        if (warned) { Assert.Contains("restart", text); Assert.Contains("registry", Log()); }
    }

    // The values part covers every compared field's resolved value, so equal values mean the client runs what the server runs: another
    // order or other intermediate contributions (a setting a later mod overrides) change nothing the player could see or fix.
    [Theory]
    [InlineData(ModSyncPolicy.Refuse)]
    [InlineData(ModSyncPolicy.Warn)]
    [InlineData(null)]
    public void Registry_order_difference_alone_neither_refuses_nor_warns(ModSyncPolicy? policy)
    {
        RegistryHello(policy, "1:" + new string('a', 64) + ":" + new string('d', 64));
        Assert.Null(LastReject());
        Assert.Empty(LastWelcome()!.Warnings);
        Assert.Contains("registry boot edits or load order differ", Log());  // the operator's log still says it
    }

    [Fact]
    public void Registry_order_difference_stays_out_of_the_handshake_events_missing_list()
    {
        IReadOnlyList<string>? missing = null;
        using var sub = Events.On<NetClientHandshakeEvent>(e => missing = e.Missing);
        RegistryHello(ModSyncPolicy.Refuse, "1:" + new string('a', 64) + ":" + new string('d', 64));
        Assert.NotNull(missing);
        Assert.DoesNotContain(missing!, m => m.Contains("registry", StringComparison.Ordinal));
        Assert.Null(LastReject());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("malformed")]
    [InlineData("2:future")]
    public void Older_or_unknown_registry_fingerprints_do_not_change_admission(string? remote)
    {
        RegistryHello(ModSyncPolicy.Refuse, remote);
        Assert.Null(LastReject());
        Assert.Empty(LastWelcome()!.Warnings);
    }

    [Fact]
    public void Matching_registry_fingerprints_join_without_warning()
    {
        RegistryHello(ModSyncPolicy.Refuse, "1:" + new string('a', 64) + ":" + new string('b', 64));
        Assert.Null(LastReject());
        Assert.Empty(LastWelcome()!.Warnings);
    }

    [Fact]
    public void A_new_client_keeps_joining_a_server_without_the_extension()
    {
        RegistryHello(ModSyncPolicy.Refuse, "1:" + new string('c', 64) + ":" + new string('d', 64), own: false);
        Assert.Null(LastReject());
        Assert.Empty(LastWelcome()!.Warnings);
    }

    // The registry part is one hash over every participating mod, so it cannot honour the mod-list rules per mod. When the
    // side-both mod lists differ, those rules (missing, versionMatch, optionalMods, extra) decide alone, as they did before.
    private const string Pack = "balance-pack";
    private static readonly string OtherValues = "1:" + new string('c', 64) + ":" + new string('b', 64);

    [Fact]
    public void Registry_part_is_not_compared_when_the_client_lacks_an_optional_server_mod()
    {
        ModsBackend.Current = new FakeMods(Loaded(Altars, "1.0.0"), Loaded(Pack, "1.0.0"));
        RegistryHello(ModSyncPolicy.Refuse, OtherValues, config: c => c with { OptionalMods = [Pack] });
        Assert.Null(LastReject());
        Assert.DoesNotContain(LastWelcome()!.Warnings, w => w.Contains("registry", StringComparison.Ordinal));
    }

    [Fact]
    public void Registry_part_is_not_compared_for_another_version_versionMatch_accepts()
    {
        RegistryHello(ModSyncPolicy.Refuse, OtherValues, [new(Altars, "1.4.0", ModSide.Both)], c => c with { VersionMatch = ModVersionMatch.Major });
        Assert.Null(LastReject());
        Assert.DoesNotContain(LastWelcome()!.Warnings, w => w.Contains("registry", StringComparison.Ordinal));
    }

    [Fact]
    public void Registry_part_is_not_compared_when_the_client_has_an_extra_shared_mod()
    {
        RegistryHello(ModSyncPolicy.Refuse, OtherValues, [new(Altars, "1.0.0", ModSide.Both), new(Pack, "1.0.0", ModSide.Both)]);
        Assert.Null(LastReject());
        Assert.Equal([$"client mod not on the server: {Pack} 1.0.0"], LastWelcome()!.Warnings);
    }

    [Fact]
    public void A_missing_required_mod_is_named_alone_without_a_registry_line()
    {
        RegistryHello(ModSyncPolicy.Refuse, OtherValues, []);
        Assert.Contains(Altars, LastReject()!.Reason);
        Assert.DoesNotContain("registry", LastReject()!.Reason);
    }

    [Fact]
    public void Client_side_mods_do_not_stop_the_registry_comparison()
    {
        RegistryHello(ModSyncPolicy.Refuse, OtherValues, [new(Altars, "1.0.0", ModSide.Both), new("minimap", "2.1.0", ModSide.Client)]);
        Assert.Contains("registry boot values differ", LastReject()!.Reason);
    }

    private static ModEntry Loaded(string id, string version) =>
        new(id, id, version, "/mods/" + id, ModSide.Both, ModState.Loaded, null, [], 0, null);

    // P3x (0.2.0-dev.32): a values difference names the registry and field, from the client's kiln.registry.boot.fields in its HELLO
    // and the server's own bootSync.fields. The decision is the same as before; only the words change.
    private static readonly Dictionary<string, string> ServerFields = new(StringComparer.Ordinal)
    {
        ["difficulty.enemyDamageFactor.max"] = new string('1', 64),
        ["limits.maxAltars"] = new string('2', 64),
        ["world.noBuildZones"] = new string('3', 64),
    };

    [Fact]
    public void A_registry_values_difference_names_the_registry_and_field()
    {
        var client = "1:3:difficulty.enemyDamageFactor.max=" + new string('9', 16) + ",limits.maxAltars=" + new string('2', 16) + ",world.noBuildZones=" + new string('3', 16);
        RegistryHello(ModSyncPolicy.Refuse, OtherValues, ownFields: ServerFields, remoteFields: client);
        var reason = LastReject()!.Reason;
        Assert.Contains("registry boot values differ", reason);
        Assert.Contains("difficulty.enemyDamageFactor.max", reason);
        Assert.DoesNotContain("limits.maxAltars", reason);
        Assert.DoesNotContain("world.noBuildZones", reason);
    }

    [Fact]
    public void A_field_only_one_side_changes_is_named_too()
    {
        // the client's list is whole (3 of 3): the server's world.noBuildZones is not among its fields, so only the server changes it
        var client = "1:3:difficulty.enemyDamageFactor.max=" + new string('1', 16) + ",limits.maxAltars=" + new string('2', 16) + ",balance.levelCap=" + new string('4', 16);
        RegistryHello(ModSyncPolicy.Warn, OtherValues, ownFields: ServerFields, remoteFields: client);
        var warning = string.Join(" ", LastWelcome()!.Warnings);
        Assert.Contains("registry boot values differ", warning);
        Assert.Contains("balance.levelCap and world.noBuildZones", warning);
    }

    [Fact]
    public void A_field_a_cut_list_does_not_hold_is_not_named()
    {
        // the client had 5 fields and sent 1 (its property's budget): the server's other fields may be among the 4 it left out
        RegistryHello(ModSyncPolicy.Refuse, OtherValues, ownFields: ServerFields, remoteFields: "1:5:difficulty.enemyDamageFactor.max=" + new string('9', 16));
        var reason = LastReject()!.Reason;
        Assert.Contains(" in difficulty.enemyDamageFactor.max.", reason);
        Assert.DoesNotContain("limits.maxAltars", reason);
    }

    [Theory]
    [InlineData(null)]                    // a client of 0.2.0-dev.31.x
    [InlineData("2:future")]
    [InlineData("1:2:not a field=xyz")]
    public void Without_the_clients_fields_the_difference_keeps_its_old_words(string? remoteFields)
    {
        RegistryHello(ModSyncPolicy.Refuse, OtherValues, ownFields: ServerFields, remoteFields: remoteFields);
        Assert.Contains("The registry boot values differ from this server's. Use the server's modpack and settings, then restart the game.", LastReject()!.Reason);
    }

    [Fact]
    public void Equal_values_never_name_a_field()
    {
        RegistryHello(ModSyncPolicy.Refuse, "1:" + new string('a', 64) + ":" + new string('b', 64), ownFields: ServerFields,
            remoteFields: "1:1:balance.levelCap=" + new string('4', 16));
        Assert.Null(LastReject());
        Assert.Empty(LastWelcome()!.Warnings);
    }

    [Fact]
    public void Only_a_hello_carries_the_fields_and_within_the_budget()
    {
        var many = Enumerable.Range(0, 200).ToDictionary(i => $"difficulty.field{i:D3}.max", _ => new string('c', 64), StringComparer.Ordinal);
        global::Kiln.Host.BootFingerprint.RegistrySource = () => RegistryJson(many);
        try
        {
            var hello = BootGate.Properties(hello: true);
            Assert.True(hello.ContainsKey(BootGate.RegistryKey));
            var value = hello[BootGate.RegistryFieldsKey];
            Assert.True(value.Length <= BootGate.MaxValueBytes, value.Length.ToString());
            var decoded = BootGate.DecodeRegistryFields(value);
            Assert.NotNull(decoded);
            Assert.Equal(200, decoded!.Value.Count);
            Assert.InRange(decoded.Value.Fields.Count, 30, 199);
            Assert.All(decoded.Value.Fields, kv => Assert.Equal(new string('c', 16), kv.Value));
            var welcome = BootGate.Properties();
            Assert.True(welcome.ContainsKey(BootGate.RegistryKey));
            Assert.False(welcome.ContainsKey(BootGate.RegistryFieldsKey));
        }
        finally { global::Kiln.Host.BootFingerprint.RegistrySource = null; }
    }

    // review-p3x: a HELLO is one frame of the transport's (kiln.net refuses a frame over its max frame, 8000 bytes or the
    // channel's capacity, and the client takes a server it never got a HELLO to for a vanilla one). The registry part's fields
    // only name the fields of a values difference, so they are cut to the room the frame has left, or left out: they never push a
    // HELLO that fits without them past the frame, and the decision's own part (kiln.registry.boot) always goes.
    [Theory]
    [InlineData(8000, 5)]     // fits whole
    [InlineData(8000, 220)]   // a big modpack: the whole list does not fit, part of it does
    [InlineData(8000, 255)]   // room for a few fields only
    [InlineData(8000, 300)]   // too big without the fields too (not this part's to fix): at least it adds nothing
    [InlineData(1200, 5)]     // the smallest frame kiln.net reports
    public void The_registry_fields_never_push_a_hello_past_the_frame(int max, int modCount)
    {
        var many = Enumerable.Range(0, 200).ToDictionary(i => $"difficulty.field{i:D3}.max", _ => new string('c', 64), StringComparer.Ordinal);
        var props = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["kiln.registry.boot"] = "1:" + new string('a', 64) + ":" + new string('b', 64),
            [BootGate.RegistryFieldsKey] = BootGate.EncodeRegistryFields(many),
        };
        var mods = Enumerable.Range(0, modCount).Select(i => new Wire.ModEntry($"some-community-mod-{i:D3}", "1.2.3", ModSide.Both)).ToList();
        var hello = new Wire.Hello(Wire.Protocol, "0.2.0-dev.32", 7, mods, [], props);
        var whole = Wire.EncodeHello(hello);
        var plain = Wire.EncodeHello(hello with { Properties = props.Where(kv => kv.Key != BootGate.RegistryFieldsKey).ToDictionary(kv => kv.Key, kv => kv.Value) });

        var frame = NetEngine.HelloFrame(hello, max);

        var back = Wire.DecodeHello(frame);
        Assert.Equal(props["kiln.registry.boot"], back.Properties["kiln.registry.boot"]);
        Assert.Equal(mods.Count, back.Mods.Count);
        if (whole.Length <= max) Assert.Equal(whole, frame);  // it fits: as it was
        else if (plain.Length <= max) Assert.True(frame.Length <= max, $"{frame.Length} bytes over a {max}-byte frame");
        else Assert.Equal(plain, frame);
        if (back.Properties.GetValueOrDefault(BootGate.RegistryFieldsKey) is { } sent)
        {
            var fields = BootGate.DecodeRegistryFields(sent);
            Assert.NotNull(fields);
            Assert.Equal(200, fields!.Value.Count);  // the count still says how many there are
            Assert.All(fields.Value.Fields, kv => Assert.Equal(new string('c', 16), kv.Value));
            if (whole.Length > max) Assert.InRange(fields.Value.Fields.Count, 1, 199);
        }
    }

    [Fact]
    public void The_field_list_names_four_then_counts()
    {
        Assert.Equal("", BootGate.FieldList([]));
        Assert.Equal(" in a.b", BootGate.FieldList(["a.b"]));
        Assert.Equal(" in a.b, c.d and e.f", BootGate.FieldList(["a.b", "c.d", "e.f"]));
        Assert.Equal(" in a.b, c.d, e.f, g.h and 2 more", BootGate.FieldList(["a.b", "c.d", "e.f", "g.h", "i.j", "k.l"]));
    }

    private static string RegistryJson(IReadOnlyDictionary<string, string>? fields)
    {
        var sync = new System.Text.Json.Nodes.JsonObject { ["values"] = new string('a', 64), ["order"] = new string('b', 64) };
        if (fields is not null)
        {
            var f = new System.Text.Json.Nodes.JsonObject();
            foreach (var (k, v) in fields) f[k] = v;
            sync["fields"] = f;
        }
        return new System.Text.Json.Nodes.JsonObject { ["bootSync"] = sync }.ToJsonString();
    }

    private void RegistryHello(ModSyncPolicy? policy, string? remote, List<Wire.ModEntry>? mods = null, Func<NetworkConfig, NetworkConfig>? config = null, bool own = true,
        IReadOnlyDictionary<string, string>? ownFields = null, string? remoteFields = null)
    {
        // Resolve the same private Host seam the real handshake reads; no boot mod is required for a data-only pack.
        global::Kiln.Host.BootFingerprint.RegistrySource = () => RegistryJson(ownFields);
        if (!own) global::Kiln.Host.BootFingerprint.RegistrySource = null;
        NetEngine.UseConfigForTests(config is null ? Policy(policy) : config(Policy(policy)));
        Up();
        var props = new Dictionary<string, string>();
        if (remote != null) props["kiln.registry.boot"] = remote;
        if (remoteFields != null) props["kiln.registry.boot.fields"] = remoteFields;
        NetEngine.OnFrame(P, Wire.EncodeHello(new Wire.Hello(Wire.Protocol, "test", 7, mods ?? [new(Altars, "1.0.0", ModSide.Both)], [], props)));
        global::Kiln.Host.BootFingerprint.RegistrySource = null;
    }

    private Wire.Reject? LastReject() => _net.Sent.Where(s => s.Peer == P && Wire.TryHeader(s.Frame, out var t) && t == Wire.Type.Reject)
        .Select(s => Wire.DecodeReject(s.Frame)).LastOrDefault();

    private Wire.Welcome? LastWelcome() => _net.Sent.Where(s => s.Peer == P && Wire.TryHeader(s.Frame, out var t) && t == Wire.Type.Welcome)
        .Select(s => Wire.DecodeWelcome(s.Frame)).LastOrDefault();

    private byte[] LastWelcomeFrame() => _net.Sent.Last(s => s.Peer == P && Wire.TryHeader(s.Frame, out var t) && t == Wire.Type.Welcome).Frame;

    private string Log() { lock (_log.Lines) return string.Join("\n", _log.Lines); }

    // ------------------------------------------------------------------------------------------------ the property

    [Fact]
    public void The_property_sends_16_hex_digits_per_mod_in_id_order_and_out_for_one_left_out()
    {
        _serverBoot = new(StringComparer.Ordinal) { ["zz-mod"] = ServerFp, [Altars] = ServerFp.Replace('1', 'a'), ["broken"] = BootGate.Out };
        var p = BootGate.Properties();
        Assert.Equal($"broken=out,{Altars}=aaaaaaaaaaaaaaaa,zz-mod=1111111111111111", p[BootGate.Key]);
        Assert.Equal(_serverBoot.ToDictionary(kv => kv.Key, kv => kv.Value == BootGate.Out ? BootGate.Out : kv.Value[..16]), BootGate.Decode(p[BootGate.Key]));
    }

    [Fact]
    public void Without_a_boot_generation_nothing_is_sent()
    {
        _serverBoot = new(StringComparer.Ordinal);
        Assert.Empty(BootGate.Properties());
        BootGate.TestSource = null;  // Kiln.Host's own view, with no published generation
        Assert.Empty(BootGate.Properties());
    }

    [Fact]
    public void Without_boot_mods_recorded_frames_remain_byte_for_byte_identical()
    {
        _serverBoot = new(StringComparer.Ordinal);
        var hello = Wire.DecodeHello(Hex(Dev28Hello));
        var welcome = Wire.DecodeWelcome(Hex(Dev28Welcome));
        foreach (var (key, value) in BootGate.Properties())
        {
            ((Dictionary<string, string>)hello.Properties)[key] = value;
            ((Dictionary<string, string>)welcome.Properties)[key] = value;
        }
        Assert.Equal(Hex(Dev28Hello), Wire.EncodeHello(hello));
        Assert.Equal(Hex(Dev28Welcome), Wire.EncodeWelcome(welcome));
    }

    [Fact]
    public void Kiln_Hosts_published_fingerprints_reach_the_handshake_through_the_seam()
    {
        BootGate.TestSource = null;  // the game's path: BootGate finds Kiln.Host's BootFingerprint.Current by reflection
        try
        {
            BootGeneration.Record(4, [new BootModReport(Altars, 4, BootModState.Committed, [], []), new BootModReport("broken", 4, BootModState.ExcludedCallback, [], [])],
                new Dictionary<string, IReadOnlyList<BootStaged>>());
            global::Kiln.Host.BootFingerprint.Publish(4, new Dictionary<string, string?> { [Altars] = ServerFp, ["broken"] = null });
            Assert.Equal($"broken=out,{Altars}={Same}", BootGate.Properties()[BootGate.Key]);
            BootGeneration.Record(5, [], new Dictionary<string, IReadOnlyList<BootStaged>>());  // not the generation they were made for
            Assert.Empty(BootGate.Properties());
        }
        finally
        {
            global::Kiln.Host.BootFingerprint.Publish(0, new Dictionary<string, string?>());
            BootGeneration.Record(0, [], new Dictionary<string, IReadOnlyList<BootStaged>>());
        }
    }

    [Fact]
    public void A_value_that_is_no_fingerprint_is_not_sent_and_not_read()
    {
        _serverBoot = new(StringComparer.Ordinal) { ["a"] = "not-hex-at-all-xx", ["Bad Id"] = ServerFp, ["b"] = "12" };
        Assert.Empty(BootGate.Properties());
        var d = BootGate.Decode($"a=ABCDEF0123456789,b=12,c=zzzzzzzzzzzzzzzz,=x,d,Bad Id=1111111111111111,a=2222222222222222, e = out ");
        Assert.Equal(new Dictionary<string, string> { ["a"] = "abcdef0123456789", ["e"] = "out" }, d);
        Assert.Empty(BootGate.Decode(null));
        Assert.Empty(BootGate.Decode(""));
    }

    [Fact]
    public void Many_boot_mods_stay_within_the_budget_and_a_dev28_decoder_reads_the_hello()
    {
        _serverBoot = Enumerable.Range(0, 300).ToDictionary(i => $"mod-{i:D3}-" + new string('x', 52), _ => ServerFp, StringComparer.Ordinal);
        var p = BootGate.Properties();
        Assert.True(p[BootGate.Key].Length <= BootGate.MaxValueBytes, p[BootGate.Key].Length.ToString());
        var sent = BootGate.Decode(p[BootGate.Key]);
        Assert.InRange(sent.Count, 20, 299);  // as many as fit; the rest are not compared
        Assert.Contains("do not fit the handshake", Log());
        var hello = Wire.EncodeHello(new Wire.Hello(Wire.Protocol, "0.2.0-dev.29", 1, [], [], p));
        var old = Dev28Wire.DecodeHello(hello);
        Assert.Equal(p[BootGate.Key], old.Properties[BootGate.Key]);
    }

    // ------------------------------------------------------------------------------------------------ peers of 0.2.0-dev.28

    [Fact]
    public void A_recorded_dev28_hello_decodes_and_carries_no_fingerprint()
    {
        var h = Wire.DecodeHello(Hex(Dev28Hello));
        Assert.Equal("0.2.0-dev.28", h.KilnVersion);
        Assert.Equal(new[] { new Wire.ModEntry(Altars, "1.0.0", ModSide.Both), new Wire.ModEntry("minimap", "2.1.0", ModSide.Client) }, h.Mods);
        Assert.Equal("kiln:content", Assert.Single(h.Channels).Name);
        Assert.Equal(2, h.Properties.Count);
        Assert.Empty(BootGate.Decode(h.Properties.GetValueOrDefault(BootGate.Key)));
    }

    [Fact]
    public void A_recorded_dev28_welcome_decodes_and_carries_no_fingerprint()
    {
        var w = Wire.DecodeWelcome(Hex(Dev28Welcome));
        Assert.Equal("refuse", w.Policy);
        Assert.Equal(new Wire.ModEntry(Altars, "1.0.0", ModSide.Both), Assert.Single(w.Mods));
        Assert.Equal("srv-0123456789ab", w.Properties["kiln.server.id"]);
        Assert.Empty(BootGate.Decode(w.Properties.GetValueOrDefault(BootGate.Key)));
    }

    [Fact]
    public void A_dev28_decoder_reads_our_hello_and_welcome_with_the_fingerprints()
    {
        _serverBoot = new(StringComparer.Ordinal) { [Altars] = ServerFp };
        var props = new Dictionary<string, string>(StringComparer.Ordinal) { ["kiln.worldtables"] = "0000000000000000" };
        foreach (var (k, v) in BootGate.Properties()) props[k] = v;
        List<Wire.ModEntry> mods = [new(Altars, "1.0.0", ModSide.Both)];
        var hello = Wire.EncodeHello(new Wire.Hello(Wire.Protocol, "0.2.0-dev.29", 9, mods, [new(0, "kiln:content", "1", false)], props));
        var oldHello = Dev28Wire.DecodeHello(hello);
        Assert.Equal(mods, oldHello.Mods);
        Assert.Equal("0.2.0-dev.29", oldHello.KilnVersion);
        Assert.Equal($"{Altars}={Same}", oldHello.Properties[BootGate.Key]);  // an unknown property to it: kept in NetPeer.Properties, unread

        var welcome = Wire.EncodeWelcome(new Wire.Welcome(Wire.Protocol, "0.2.0-dev.29", 9, "refuse", 262144, mods, [new(1, "kiln:content", "1", false)],
            ["a warning"], props));
        var oldWelcome = Dev28Wire.DecodeWelcome(welcome);
        Assert.Equal(mods, oldWelcome.Mods);
        Assert.Equal(new[] { "a warning" }, oldWelcome.Warnings);
        Assert.Equal(props.OrderBy(kv => kv.Key, StringComparer.Ordinal), oldWelcome.Properties.OrderBy(kv => kv.Key, StringComparer.Ordinal));
    }

    [Fact]
    public void A_dev28_client_without_fingerprints_joins_a_server_with_them_under_refuse()
    {
        NetEngine.UseConfigForTests(Policy(ModSyncPolicy.Refuse));
        _serverBoot = new(StringComparer.Ordinal) { [Altars] = ServerFp };
        var p = Up();
        NetEngine.OnFrame(P, Hex(Dev28Hello));
        Assert.Equal(NetPeerState.Ready, p.State);
        Assert.Empty(LastWelcome()!.Warnings);
        Assert.Equal($"{Altars}={Same}", LastWelcome()!.Properties[BootGate.Key]);  // the server still sends its own
    }

    // ------------------------------------------------------------------------------------------------ the decision

    [Fact]
    public void Under_refuse_another_boot_content_of_the_same_version_is_refused_with_the_mods_name_and_what_to_do()
    {
        NetEngine.UseConfigForTests(Policy(ModSyncPolicy.Refuse));
        _serverBoot = new(StringComparer.Ordinal) { [Altars] = ServerFp };
        var p = Up();
        Hello($"{Altars}={Other}");
        Assert.Equal(NetPeerState.Rejected, p.State);
        var reject = LastReject()!;
        Assert.Contains("More Flame Altars", reject.Reason);
        Assert.Contains("settings", reject.Reason);
        Assert.Contains("restart the game", reject.Reason);
        Assert.DoesNotContain("do not have", reject.Reason);
        var detail = Assert.Single(reject.Details);
        Assert.StartsWith($"{Altars} 1.0.0 (boot content differs", detail);
        Assert.Empty(NetRefusal.NamedMods(reject.Details));  // not a mod to install: the notice shows the reason
        var notice = NetRefusal.Notice("Ember Isles", reject.Reason, reject.Details, modpack: true);
        Assert.Contains("More Flame Altars", notice);
        Assert.DoesNotContain("modpack", notice);
        Assert.Contains($"refusing {p.Name}", Log());
        Assert.Contains("boot content differs: its settings or files differ from the server's", Log());
    }

    [Fact]
    public void Under_refuse_the_same_boot_content_joins()
    {
        NetEngine.UseConfigForTests(Policy(ModSyncPolicy.Refuse));
        _serverBoot = new(StringComparer.Ordinal) { [Altars] = ServerFp };
        var p = Up();
        Hello($"{Altars}={Same}");
        Assert.Equal(NetPeerState.Ready, p.State);
        Assert.Empty(LastWelcome()!.Warnings);
    }

    [Theory]
    [InlineData(ModSyncPolicy.Warn)]
    [InlineData(null)]  // modSync not set: a version difference only warns there, so does this
    public void Under_warn_and_the_default_it_joins_with_a_warning_that_says_what_to_do(ModSyncPolicy? policy)
    {
        NetEngine.UseConfigForTests(Policy(policy));
        _serverBoot = new(StringComparer.Ordinal) { [Altars] = ServerFp };
        var p = Up();
        Hello($"{Altars}={Other}");
        Assert.Equal(NetPeerState.Ready, p.State);
        var warning = Assert.Single(LastWelcome()!.Warnings);
        Assert.StartsWith("boot content of More Flame Altars (more-flame-altars 1.0.0) differs from the server's", warning);
        Assert.Contains("restart the game", warning);
        Assert.Contains("1 warning(s): boot content of More Flame Altars", Log());
    }

    [Fact]
    public void Under_off_nothing_is_checked()
    {
        NetEngine.UseConfigForTests(Policy(ModSyncPolicy.Off));
        _serverBoot = new(StringComparer.Ordinal) { [Altars] = ServerFp };
        var p = Up();
        Hello($"{Altars}={Other}");
        Assert.Equal(NetPeerState.Ready, p.State);
        Assert.Empty(LastWelcome()!.Warnings);
    }

    [Theory]
    [InlineData("server-none")]     // not a boot mod on the server (or a server without a boot generation)
    [InlineData("client-none")]     // an older Kiln on the client, or not a boot mod there
    [InlineData("client-other-mod")]
    [InlineData("client-out")]      // left out of the client's generation (it then has not loaded the mod: see the next test)
    [InlineData("server-out")]
    public void A_fingerprint_missing_on_either_side_is_no_mismatch(string side)
    {
        NetEngine.UseConfigForTests(Policy(ModSyncPolicy.Refuse));
        _serverBoot = side switch
        {
            "server-none" => new(StringComparer.Ordinal),
            "server-out" => new(StringComparer.Ordinal) { [Altars] = BootGate.Out },
            _ => new(StringComparer.Ordinal) { [Altars] = ServerFp },
        };
        var client = side switch
        {
            "client-none" => null,
            "client-other-mod" => $"another-mod={Other}",
            "client-out" => $"{Altars}=out",
            _ => $"{Altars}={Other}",
        };
        var p = Up();
        Hello(client);
        Assert.Equal(NetPeerState.Ready, p.State);
        Assert.Empty(LastWelcome()!.Warnings);
    }

    [Fact]
    public void Left_out_on_the_client_and_committed_here_the_mod_rules_decide_and_the_log_says_why()
    {
        NetEngine.UseConfigForTests(Policy(ModSyncPolicy.Refuse));
        _serverBoot = new(StringComparer.Ordinal) { [Altars] = ServerFp };
        var p = Up();
        Hello($"{Altars}=out", withMod: false);  // its OnBoot failed there: the mod did not load on that game
        Assert.Equal(NetPeerState.Rejected, p.State);
        Assert.StartsWith("This server requires mods you do not have: more-flame-altars 1.0.0 (missing)", LastReject()!.Reason);
        Assert.Contains("more-flame-altars is left out of the client's boot generation and committed here", Log());
    }

    [Fact]
    public void Left_out_on_the_server_and_committed_on_the_client_is_said_in_the_joined_line()
    {
        NetEngine.UseConfigForTests(Policy(ModSyncPolicy.Warn));
        ModsBackend.Current = new FakeMods();  // the server's own copy did not load
        _serverBoot = new(StringComparer.Ordinal) { [Altars] = BootGate.Out };
        var p = Up();
        Hello($"{Altars}={Other}");
        Assert.Equal(NetPeerState.Ready, p.State);
        Assert.Equal("client mod not on the server: more-flame-altars 1.0.0", Assert.Single(LastWelcome()!.Warnings));
        Assert.Contains("more-flame-altars is left out of this server's boot generation and committed on the client", Log());
    }

    [Fact]
    public void Another_version_is_the_version_rule_alone()
    {
        // versionMatch any lets 1.1.0 in: its boot content may differ for that reason, and the operator accepted other versions
        NetEngine.UseConfigForTests(Policy(ModSyncPolicy.Refuse) with { VersionMatch = ModVersionMatch.Any });
        _serverBoot = new(StringComparer.Ordinal) { [Altars] = ServerFp };
        var p = Up();
        Hello($"{Altars}={Other}", version: "1.1.0");
        Assert.Equal(NetPeerState.Ready, p.State);
        NetEngine.OnPeer(P, false);
        NetEngine.UseConfigForTests(Policy(ModSyncPolicy.Refuse));
        p = Up();
        Hello($"{Altars}={Other}", version: "1.1.0");
        Assert.Equal(NetPeerState.Rejected, p.State);
        Assert.Equal(new[] { "more-flame-altars 1.0.0 (client has 1.1.0)" }, LastReject()!.Details);
    }

    [Theory]
    [InlineData(ModSide.Server)]
    [InlineData(ModSide.Client)]
    public void A_server_only_or_client_only_mod_is_not_compared(ModSide side)
    {
        NetEngine.UseConfigForTests(Policy(ModSyncPolicy.Refuse));
        ModsBackend.Current = new FakeMods(new ModEntry(Altars, "More Flame Altars", "1.0.0", "/mods/altars", side, ModState.Loaded, null, [], 0, null));
        _serverBoot = new(StringComparer.Ordinal) { [Altars] = ServerFp };
        var p = Up();
        var props = new Dictionary<string, string> { [BootGate.Key] = $"{Altars}={Other}" };
        NetEngine.OnFrame(P, Wire.EncodeHello(new Wire.Hello(Wire.Protocol, "0.2.0-dev.29", 7, [new(Altars, "1.0.0", side)], [], props)));
        Assert.Equal(NetPeerState.Ready, p.State);
        Assert.Empty(LastWelcome()!.Warnings);
    }

    [Fact]
    public void An_optional_mod_is_not_compared_as_its_version_is_not()
    {
        NetEngine.UseConfigForTests(Policy(ModSyncPolicy.Refuse) with { OptionalMods = [Altars] });
        _serverBoot = new(StringComparer.Ordinal) { [Altars] = ServerFp };
        var p = Up();
        Hello($"{Altars}={Other}");
        Assert.Equal(NetPeerState.Ready, p.State);
    }

    [Fact]
    public void A_missing_mod_and_another_boot_content_are_both_named_in_the_reason()
    {
        NetEngine.UseConfigForTests(Policy(ModSyncPolicy.Refuse));
        ModsBackend.Current = new FakeMods(
            new ModEntry(Altars, "More Flame Altars", "1.0.0", "/mods/altars", ModSide.Both, ModState.Loaded, null, [], 0, null),
            new ModEntry("lanterns", "Lanterns", "2.0.0", "/mods/lanterns", ModSide.Both, ModState.Loaded, null, [], 1, null));
        _serverBoot = new(StringComparer.Ordinal) { [Altars] = ServerFp };
        var p = Up();
        Hello($"{Altars}={Other}");
        Assert.Equal(NetPeerState.Rejected, p.State);
        var reason = LastReject()!.Reason;
        Assert.StartsWith("This server requires mods you do not have: lanterns 2.0.0 (missing)", reason);
        Assert.Contains("The boot content of More Flame Altars on your game differs from this server's", reason);
    }

    [Fact]
    public void The_reason_names_several_mods_and_cuts_a_long_list()
    {
        Assert.Contains("of A, B and C on your game", BootGate.Reason(["A", "B", "C"]));
        Assert.Contains("their settings", BootGate.Reason(["A", "B"]));
        Assert.Contains("of A, B, C and D (and 2 more)", BootGate.Reason(["A", "B", "C", "D", "E", "F"]));
    }

    // ------------------------------------------------------------------------------------------------ personal resource patches (EMBER #11)
    // A HELLO of 0.2.0-dev.32.2 offers kiln.boot.personal=1 and kiln.boot.shared (each mod's fingerprint without its personal resource
    // patches, "+p" when it has one); a server that can selects that comparison instead of kiln.boot and says so in WELCOME.

    private const string SharedFp = "5555555555555555666666666666666677777777777777778888888888888888";
    private const string SharedSame = "5555555555555555";
    private const string PersonalText = "personal resource patches need Kiln 0.2.0-dev.32.2 or newer on both sides";

    // This process's shared fingerprint of more-flame-altars and whether its copy has a personal patch (Kiln.Host's SharedCurrent and
    // PersonalCurrent); its legacy one stays ServerFp.
    private void Shares(bool personal, string shared = SharedFp)
    {
        _serverBoot = new(StringComparer.Ordinal) { [Altars] = ServerFp };
        BootGate.TestSharedSource = () => (new Dictionary<string, string>(StringComparer.Ordinal) { [Altars] = shared },
            new Dictionary<string, bool>(StringComparer.Ordinal) { [Altars] = personal });
    }

    // A HELLO of a client with more-flame-altars 1.0.0: its legacy fingerprint, and its offer (null: not sent).
    private void OfferHello(string? legacy, string? shared, string? capability = "1")
    {
        var props = new Dictionary<string, string>(StringComparer.Ordinal);
        if (legacy != null) props[BootGate.Key] = legacy;
        if (capability != null) props[BootGate.PersonalKey] = capability;
        if (shared != null) props[BootGate.SharedKey] = shared;
        NetEngine.OnFrame(P, Wire.EncodeHello(new Wire.Hello(Wire.Protocol, "0.2.0-dev.32.2", 7, [new(Altars, "1.0.0", ModSide.Both)], [], props)));
    }

    [Theory]
    [InlineData(ModSyncPolicy.Refuse)]
    [InlineData(ModSyncPolicy.Warn)]
    [InlineData(null)]
    public void New_peers_with_the_same_shared_content_and_other_personal_patches_join_without_a_boot_warning(ModSyncPolicy? policy)
    {
        NetEngine.UseConfigForTests(Policy(policy));
        Shares(personal: true);
        var p = Up();
        OfferHello($"{Altars}={Other}", $"{Altars}={SharedSame}+p");  // the legacy fingerprints differ: only the personal patch does
        Assert.Equal(NetPeerState.Ready, p.State);
        var welcome = LastWelcome()!;
        Assert.Empty(welcome.Warnings);
        Assert.Equal(BootGate.Selected, welcome.Properties[BootGate.SharedKey]);
        Assert.Equal("selected", BootGate.Selected);
    }

    [Theory]
    [InlineData(ModSyncPolicy.Refuse)]
    [InlineData(ModSyncPolicy.Warn)]
    [InlineData(null)]
    [InlineData(ModSyncPolicy.Off)]
    public void With_the_shared_comparison_selected_a_shared_difference_follows_modSync_and_the_legacy_one_is_not_compared(ModSyncPolicy? policy)
    {
        NetEngine.UseConfigForTests(Policy(policy));
        Shares(personal: true);
        var p = Up();
        OfferHello($"{Altars}={Same}", $"{Altars}={Other}+p");  // legacy equal, shared different: the shared comparison decides
        if (policy == ModSyncPolicy.Refuse)
        {
            Assert.Equal(NetPeerState.Rejected, p.State);
            var reject = LastReject()!;
            Assert.StartsWith("The boot content of More Flame Altars on your game differs from this server's: its settings", reject.Reason);
            Assert.DoesNotContain(PersonalText, reject.Reason);
            Assert.StartsWith($"{Altars} 1.0.0 (boot content differs: its settings or files differ", Assert.Single(reject.Details));
            return;
        }
        Assert.Equal(NetPeerState.Ready, p.State);
        var welcome = LastWelcome()!;
        Assert.Equal(BootGate.Selected, welcome.Properties[BootGate.SharedKey]);
        if (policy == ModSyncPolicy.Off) Assert.Empty(welcome.Warnings);
        else Assert.StartsWith("boot content of More Flame Altars (more-flame-altars 1.0.0) differs from the server's: its settings", Assert.Single(welcome.Warnings));
    }

    [Fact]
    public void An_older_client_without_the_offer_is_compared_as_before()
    {
        NetEngine.UseConfigForTests(Policy(ModSyncPolicy.Refuse));
        _serverBoot = new(StringComparer.Ordinal) { [Altars] = ServerFp };
        var p = Up();
        Hello($"{Altars}={Other}");
        var before = LastReject()!;  // a server without the shared comparison
        NetEngine.OnPeer(P, false);
        Shares(personal: false);
        p = Up();
        Hello($"{Altars}={Other}");
        Assert.Equal(NetPeerState.Rejected, p.State);
        Assert.Equal(before.Reason, LastReject()!.Reason);
        Assert.Equal(before.Details, LastReject()!.Details);
        NetEngine.OnPeer(P, false);
        p = Up();
        Hello($"{Altars}={Same}");
        Assert.Equal(NetPeerState.Ready, p.State);
        Assert.Empty(LastWelcome()!.Warnings);
        Assert.False(LastWelcome()!.Properties.ContainsKey(BootGate.SharedKey));  // nothing selected for a client that offered nothing
    }

    [Theory]
    [InlineData(ModSyncPolicy.Refuse, "server")]
    [InlineData(ModSyncPolicy.Warn, "server")]
    [InlineData(null, "server")]
    [InlineData(ModSyncPolicy.Off, "server")]
    [InlineData(ModSyncPolicy.Refuse, "client")]
    [InlineData(ModSyncPolicy.Warn, "client")]
    public void Personal_patches_compared_with_a_peer_that_cannot_leave_them_out_are_named_under_each_policy(ModSyncPolicy? policy, string personalOn)
    {
        NetEngine.UseConfigForTests(Policy(policy));
        if (personalOn == "server")
        {
            Shares(personal: true);  // an older client: no offer
            Up();
            Hello($"{Altars}={Other}");
        }
        else
        {
            _serverBoot = new(StringComparer.Ordinal) { [Altars] = ServerFp };  // this server cannot select (no shared fingerprints)
            Up();
            OfferHello($"{Altars}={Other}", $"{Altars}={SharedSame}+p");
        }
        var p = NetEngine.ServerPeers().Single(x => x.Id == P);
        var detail = $"{Altars} 1.0.0 (boot content differs: {PersonalText})";
        if (policy == ModSyncPolicy.Refuse)
        {
            Assert.Equal(NetPeerState.Rejected, p.State);
            var reject = LastReject()!;
            Assert.Equal(detail, Assert.Single(reject.Details));
            Assert.Contains("More Flame Altars", reject.Reason);
            Assert.Contains(PersonalText, reject.Reason);
            Assert.DoesNotContain("its settings (or its files)", reject.Reason);
            Assert.Empty(NetRefusal.NamedMods(reject.Details));  // not a mod to install
            Assert.Contains(detail, Log());
            return;
        }
        Assert.Equal(NetPeerState.Ready, p.State);
        var welcome = LastWelcome()!;
        Assert.False(welcome.Properties.ContainsKey(BootGate.SharedKey));
        if (policy == ModSyncPolicy.Off) { Assert.Empty(welcome.Warnings); return; }
        var warning = Assert.Single(welcome.Warnings);
        Assert.StartsWith("boot content of More Flame Altars (more-flame-altars 1.0.0) differs from the server's: " + PersonalText, warning);
    }

    [Fact]
    public void A_handshake_handler_still_decides_a_personal_patch_incompatibility()
    {
        NetEngine.UseConfigForTests(Policy(ModSyncPolicy.Refuse));
        Shares(personal: true);
        IReadOnlyList<string>? missing = null;
        using var sub = Events.On<NetClientHandshakeEvent>(e => { missing = e.Missing; e.Refuse = false; });
        var p = Up();
        Hello($"{Altars}={Other}");
        Assert.Equal(new[] { $"{Altars} 1.0.0 (boot content differs: {PersonalText})" }, missing!);
        Assert.Equal(NetPeerState.Ready, p.State);  // the handler let it in: no new kick rule
    }

    [Fact]
    public void Equal_legacy_content_with_a_peer_that_cannot_leave_personal_patches_out_is_no_difference()
    {
        // every committed document is the same on both sides, personal ones included: nothing to name
        NetEngine.UseConfigForTests(Policy(ModSyncPolicy.Refuse));
        Shares(personal: true);
        var p = Up();
        Hello($"{Altars}={Same}");
        Assert.Equal(NetPeerState.Ready, p.State);
        Assert.Empty(LastWelcome()!.Warnings);
    }

    [Theory]
    [InlineData("1", null)]                                        // the capability without the fingerprints
    [InlineData("1", "garbage")]
    [InlineData("1", "more-flame-altars=zzzzzzzzzzzzzzzz")]
    [InlineData("1", "more-flame-altars=5555555555555555+x")]
    [InlineData("1", "another-mod=5555555555555555")]                // not the mods of its kiln.boot
    [InlineData("1", "more-flame-altars=out")]                       // out in one property and not in the other
    [InlineData("1", "more-flame-altars=5555555555555555,more-flame-altars=5555555555555555")]
    [InlineData("1", "")]
    [InlineData("2", "more-flame-altars=5555555555555555")]          // a capability this server does not know
    [InlineData(null, "more-flame-altars=5555555555555555")]         // fingerprints without the capability
    public void A_malformed_offer_is_compared_as_before_with_one_warning(string? capability, string? shared)
    {
        NetEngine.UseConfigForTests(Policy(ModSyncPolicy.Refuse));
        Shares(personal: false);
        var p = Up();
        OfferHello($"{Altars}={Other}", shared, capability);  // selected, the equal shared fingerprint would let it in
        Assert.Equal(NetPeerState.Rejected, p.State);
        Assert.StartsWith("The boot content of More Flame Altars on your game differs from this server's: its settings", LastReject()!.Reason);
        Assert.Single(Log().Split('\n'), l => l.StartsWith("[Warn]", StringComparison.Ordinal) && l.Contains("not understood", StringComparison.Ordinal));
    }

    // ---- the client's side

    private Wire.Welcome ServerWelcome(string? selected) => new(Wire.Protocol, "0.2.0-dev.32.1", 7, "warn", 262144,
        [new(Altars, "1.0.0", ModSide.Both)], [], [],
        selected is null ? new Dictionary<string, string>() : new Dictionary<string, string> { [BootGate.SharedKey] = selected });

    private int ClientWarnings(Wire.Welcome welcome)
    {
        NetEngine.OnPeer(NetNative.PeerServer, true);
        try
        {
            lock (_log.Lines) _log.Lines.Clear();
            NetEngine.OnFrame(NetNative.PeerServer, Wire.EncodeWelcome(welcome));
            Assert.Equal(NetPeerState.Ready, NetEngine.ServerLink!.State);
            lock (_log.Lines) return _log.Lines.Count(l => l.StartsWith("[Warn] net: boot content:", StringComparison.Ordinal));
        }
        finally { NetEngine.OnPeer(NetNative.PeerServer, false); }
    }

    [Fact]
    public void A_client_whose_mod_has_a_personal_patch_warns_once_when_the_server_does_not_select()
    {
        Shares(personal: true);
        Assert.Equal(1, ClientWarnings(ServerWelcome(null)));  // an older server: it counts the personal patch too
        Assert.Contains("more-flame-altars", Log());
        Assert.Contains("personal resource patches", Log());
        Assert.Equal(0, ClientWarnings(ServerWelcome(BootGate.Selected)));
        Shares(personal: false);
        Assert.Equal(0, ClientWarnings(ServerWelcome(null)));  // nothing personal here: nothing to say
    }

    [Fact]
    public void A_malformed_selection_from_the_server_is_not_selected_with_one_warning()
    {
        Shares(personal: false);
        Assert.Equal(1, ClientWarnings(ServerWelcome("yes")));
        Assert.Contains("not understood", Log());
        Shares(personal: true);
        Assert.Equal(1, ClientWarnings(ServerWelcome("yes")));  // one warning carries both the malformed selection and the personal fallback
        Assert.Contains("not understood", Log());
        Assert.Contains("it counts those of more-flame-altars", Log());
    }

    // ---- the offer

    [Fact]
    public void A_hello_offers_the_shared_fingerprints_with_the_personal_flag_and_a_welcome_does_not()
    {
        _serverBoot = new(StringComparer.Ordinal) { [Altars] = ServerFp, ["broken"] = BootGate.Out, ["zz-mod"] = ServerFp };
        BootGate.TestSharedSource = () => (
            new Dictionary<string, string>(StringComparer.Ordinal) { [Altars] = SharedFp, ["broken"] = BootGate.Out, ["zz-mod"] = ServerFp },
            new Dictionary<string, bool>(StringComparer.Ordinal) { [Altars] = true, ["broken"] = false, ["zz-mod"] = false });
        var hello = BootGate.Properties(hello: true);
        Assert.Equal("1", hello[BootGate.PersonalKey]);
        Assert.Equal($"broken=out,{Altars}={SharedSame}+p,zz-mod={Same}", hello[BootGate.SharedKey]);
        Assert.Equal($"broken=out,{Altars}={Same},zz-mod={Same}", hello[BootGate.Key]);  // kiln.boot as before
        var welcome = BootGate.Properties();
        Assert.False(welcome.ContainsKey(BootGate.PersonalKey));
        Assert.False(welcome.ContainsKey(BootGate.SharedKey));
    }

    [Fact]
    public void Without_shared_fingerprints_for_every_mod_nothing_is_offered()
    {
        // an older Kiln.Host, or one that has no shared fingerprint for a mod of kiln.boot: never a partial map
        _serverBoot = new(StringComparer.Ordinal) { [Altars] = ServerFp, ["zz-mod"] = ServerFp };
        var without = BootGate.Properties(hello: true);
        Assert.False(without.ContainsKey(BootGate.SharedKey));
        BootGate.TestSharedSource = () => (new Dictionary<string, string> { [Altars] = SharedFp }, new Dictionary<string, bool> { [Altars] = true });
        var partial = BootGate.Properties(hello: true);
        Assert.False(partial.ContainsKey(BootGate.PersonalKey));
        Assert.False(partial.ContainsKey(BootGate.SharedKey));
        Assert.Equal(without, partial);
    }

    [Fact]
    public void Legacy_joins_keep_their_frames_apart_from_the_added_properties()
    {
        // the hello: kiln.boot and every other property as before; the offer adds its two
        _serverBoot = new(StringComparer.Ordinal) { [Altars] = ServerFp };
        var before = BootGate.Properties(hello: true);
        Shares(personal: true);
        var after = BootGate.Properties(hello: true);
        Assert.Equal(before.Keys.Append(BootGate.PersonalKey).Append(BootGate.SharedKey).Order(StringComparer.Ordinal), after.Keys.Order(StringComparer.Ordinal));
        Assert.All(before, kv => Assert.Equal(kv.Value, after[kv.Key]));
        // the welcome: byte for byte the older client's, plus kiln.boot.shared when selected
        NetEngine.UseConfigForTests(Policy(ModSyncPolicy.Warn));
        Up();
        Hello($"{Altars}={Same}");
        var older = LastWelcomeFrame();
        NetEngine.OnPeer(P, false);
        Up();
        OfferHello($"{Altars}={Same}", $"{Altars}={SharedSame}+p");
        var selected = Wire.DecodeWelcome(LastWelcomeFrame());
        Assert.Equal(BootGate.Selected, selected.Properties[BootGate.SharedKey]);
        ((Dictionary<string, string>)selected.Properties).Remove(BootGate.SharedKey);
        Assert.Equal(older, Wire.EncodeWelcome(selected));
    }

    [Fact]
    public void Shared_fingerprints_that_do_not_fit_the_property_are_not_offered_at_all()
    {
        // the "+p" flags make the offer longer than kiln.boot: kiln.boot fits whole, the offer does not, so neither key goes
        // 58 ids of 17 characters: 58 x 35 - 1 = 2029 bytes in kiln.boot, 58 x 37 - 1 = 2145 in the offer (over MaxValueBytes)
        var ids = Enumerable.Range(0, 58).Select(i => $"mod-{i:D2}-" + new string('x', 10)).ToList();
        _serverBoot = ids.ToDictionary(id => id, _ => ServerFp, StringComparer.Ordinal);
        BootGate.TestSharedSource = () => (ids.ToDictionary(id => id, _ => SharedFp, StringComparer.Ordinal), ids.ToDictionary(id => id, _ => true, StringComparer.Ordinal));
        BootGate.OfferCutLogged = 0;
        var p = BootGate.Properties(hello: true);
        Assert.Equal(ids.Count, BootGate.Decode(p[BootGate.Key]).Count);
        Assert.True(BootGate.Encode(_serverBoot.ToDictionary(kv => kv.Key, kv => kv.Value[..16]), out _).Length <= BootGate.MaxValueBytes);
        Assert.False(p.ContainsKey(BootGate.PersonalKey));
        Assert.False(p.ContainsKey(BootGate.SharedKey));
        Assert.Contains("not offered", Log());
    }

    [Theory]
    [InlineData("fits")]          // fits whole: the offer goes
    [InlineData("only-without")]  // fits without the offer only: it is left out, whole
    [InlineData("too-big")]       // too big without it too: it adds nothing
    public void The_offer_never_pushes_a_hello_past_the_frame_and_goes_whole_or_not_at_all(string size)
    {
        const int max = 8000;
        var props = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [BootGate.Key] = $"{Altars}={Same}",
            [BootGate.PersonalKey] = "1",
            [BootGate.SharedKey] = $"{Altars}={SharedSame}+p",
        };
        var legacyOnly = new Dictionary<string, string>(StringComparer.Ordinal) { [BootGate.Key] = props[BootGate.Key] };
        Wire.Hello Of(int n) => new(Wire.Protocol, "0.2.0-dev.32.2", 7,
            Enumerable.Range(0, n).Select(i => new Wire.ModEntry($"some-community-mod-{i:D3}", "1.2.3", ModSide.Both)).ToList(), [], props);
        var modCount = size switch
        {
            "fits" => 5,
            "too-big" => 300,
            _ => Enumerable.Range(200, 100).First(n => Wire.EncodeHello(Of(n)).Length > max && Wire.EncodeHello(Of(n) with { Properties = legacyOnly }).Length <= max),
        };
        var hello = Of(modCount);
        var whole = Wire.EncodeHello(hello);
        var plain = Wire.EncodeHello(hello with { Properties = legacyOnly });

        var frame = NetEngine.HelloFrame(hello, max, out var leftOut);

        var back = Wire.DecodeHello(frame);
        Assert.Equal(props[BootGate.Key], back.Properties[BootGate.Key]);
        Assert.Equal(modCount, back.Mods.Count);
        Assert.Equal(size != "fits", leftOut);  // SendHello warns once per connection
        if (size == "fits")
        {
            Assert.Equal(whole, frame);
            return;
        }
        Assert.Equal(plain, frame);  // both keys left out together
        Assert.Equal(size == "too-big", plain.Length > max);
    }

    [Theory]
    [InlineData(254)]
    [InlineData(255)]
    [InlineData(256)]
    public void The_offer_respects_the_hello_property_count_limit(int legacyCount)
    {
        var legacy = Enumerable.Range(0, legacyCount - 1).ToDictionary(i => $"mod.prop-{i}", _ => "", StringComparer.Ordinal);
        legacy[BootGate.Key] = $"{Altars}={Same}";
        var props = new Dictionary<string, string>(legacy, StringComparer.Ordinal)
        {
            [BootGate.PersonalKey] = "1",
            [BootGate.SharedKey] = $"{Altars}={SharedSame}+p",
        };
        var hello = new Wire.Hello(Wire.Protocol, "0.2.0-dev.32.2", 7, [], [], props);
        var frame = NetEngine.HelloFrame(hello, 8000, out var leftOut);
        var back = Wire.DecodeHello(frame);
        Assert.Equal(legacyCount > 254, leftOut);
        Assert.Equal(legacyCount > 254 ? legacyCount : legacyCount + 2, back.Properties.Count);
        foreach (var (key, value) in legacy) Assert.Equal(value, back.Properties[key]);
        Assert.Equal(!leftOut, back.Properties.ContainsKey(BootGate.PersonalKey));
        Assert.Equal(!leftOut, back.Properties.ContainsKey(BootGate.SharedKey));
    }

    [Theory]
    [InlineData(255)]
    [InlineData(256)]
    public void Shared_selection_respects_the_welcome_property_count_limit(int legacyCount)
    {
        _net.MaxFrameBytes = 8000;
        NetEngine.UseConfigForTests(Policy(ModSyncPolicy.Warn));
        Shares(personal: true);
        var baseline = (Dictionary<string, string>)typeof(NetEngine).GetMethod("PropertyValues", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!.Invoke(null, [false])!;
        var keys = Enumerable.Range(0, legacyCount - baseline.Count).Select(i => $"review-pd.prop-{i}").ToList();
        try
        {
            foreach (var key in keys) NetEngine.SetProperty(key, () => "");
            Up();
            OfferHello($"{Altars}={Other}", $"{Altars}={SharedSame}+p");
            var welcome = LastWelcome()!;
            Assert.True(welcome.Properties.Count <= 256);
            Assert.Equal(legacyCount == 255, welcome.Properties.ContainsKey(BootGate.SharedKey));
            if (legacyCount == 256) Assert.Contains(welcome.Warnings, w => w.Contains(PersonalText, StringComparison.Ordinal));
        }
        finally
        {
            var properties = (System.Collections.IDictionary)typeof(NetEngine).GetField("Properties", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!.GetValue(null)!;
            foreach (var key in keys) properties.Remove(key);
        }
    }

    [Fact]
    public void Many_warnings_do_not_cost_the_comparison_without_personal_patches()
    {
        NetEngine.UseConfigForTests(Policy(ModSyncPolicy.Refuse));
        Shares(personal: true);
        Up();
        var props = new Dictionary<string, string> { [BootGate.Key] = $"{Altars}={Other}", [BootGate.PersonalKey] = "1", [BootGate.SharedKey] = $"{Altars}={SharedSame}+p" };
        // sixty mods of the player's own, each a warning of about 60 bytes: over the 1,200-byte frame together
        var mods = Enumerable.Range(0, 60).Select(i => new Wire.ModEntry($"players-own-mod-{i:D2}", "1.0.0", ModSide.Both)).Append(new(Altars, "1.0.0", ModSide.Both)).ToList();
        NetEngine.OnFrame(P, Wire.EncodeHello(new Wire.Hello(Wire.Protocol, "0.2.0-dev.32.2", 7, mods, [], props)));
        var welcome = LastWelcome();  // null before: compared with the personal patches counted, and refused
        Assert.NotNull(welcome);
        Assert.Equal(BootGate.Selected, welcome.Properties[BootGate.SharedKey]);
        Assert.True(LastWelcomeFrame().Length <= 1200);
        Assert.EndsWith(" more", welcome.Warnings[^1]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Shared_selection_is_not_made_when_its_confirmation_would_overflow_the_welcome_frame(bool sharedDiffers)
    {
        NetEngine.UseConfigForTests(Policy(ModSyncPolicy.Warn));
        Shares(personal: !sharedDiffers);
        var legacy = sharedDiffers ? Other : Same;
        Up();
        Hello($"{Altars}={legacy}");
        var plain = LastWelcome()!;
        NetEngine.OnPeer(P, false);
        const string key = "review-pd.padding";
        const int max = 1200;
        Dictionary<string, string> Props(int n, bool selected)
        {
            var p = new Dictionary<string, string>(plain.Properties) { [key] = new string('x', n) };
            p.Remove(HandshakeParts.Mark);  // it goes only where it fits: the confirmation is compared without it
            if (selected) p[BootGate.SharedKey] = BootGate.Selected;
            return p;
        }
        var padding = Enumerable.Range(0, max).First(n =>
            Wire.EncodeWelcome(plain with { Properties = Props(n, false) }).Length <= max &&
            Wire.EncodeWelcome(plain with { Properties = Props(n, true) }).Length > max);
        var handshakes = 0;
        using var sub = Events.On<NetClientHandshakeEvent>(_ => handshakes++);
        try
        {
            NetEngine.SetProperty(key, () => new string('x', padding));
            Up();
            OfferHello($"{Altars}={legacy}", $"{Altars}={(sharedDiffers ? Other : SharedSame + "+p")}");
            var welcome = LastWelcome()!;
            Assert.False(welcome.Properties.ContainsKey(BootGate.SharedKey));
            Assert.True(LastWelcomeFrame().Length <= max);
            Assert.Equal(sharedDiffers ? 1 : 0, welcome.Warnings.Count); // fallback preserves the legacy discrepancy, if any
            Assert.Equal(1, handshakes);
        }
        finally
        {
            var properties = (System.Collections.IDictionary)typeof(NetEngine).GetField("Properties", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!.GetValue(null)!;
            properties.Remove(key);
        }
    }

    [Fact]
    public void Kiln_Hosts_shared_fingerprints_reach_the_hello_through_the_seam()
    {
        BootGate.TestSource = null;  // the game's path: Kiln.Host's BootFingerprint.Current, SharedCurrent and PersonalCurrent by reflection
        try
        {
            BootGeneration.Record(4, [new BootModReport(Altars, 4, BootModState.Committed, [], []), new BootModReport("broken", 4, BootModState.ExcludedCallback, [], [])],
                new Dictionary<string, IReadOnlyList<BootStaged>>());
            global::Kiln.Host.BootFingerprint.Publish(4, new Dictionary<string, string?> { [Altars] = ServerFp, ["broken"] = null },
                new Dictionary<string, global::Kiln.Host.BootFingerprint.SharedFingerprint?> { [Altars] = new(SharedFp, true), ["broken"] = null });
            var hello = BootGate.Properties(hello: true);
            Assert.Equal($"broken=out,{Altars}={Same}", hello[BootGate.Key]);
            Assert.Equal("1", hello[BootGate.PersonalKey]);
            Assert.Equal($"broken=out,{Altars}={SharedSame}+p", hello[BootGate.SharedKey]);
        }
        finally
        {
            global::Kiln.Host.BootFingerprint.Publish(0, new Dictionary<string, string?>());
            BootGeneration.Record(0, [], new Dictionary<string, IReadOnlyList<BootStaged>>());
        }
    }

    // ------------------------------------------------------------------------------------------------ effect replay (J3c)

    private const string Stacks = "shroudforge:big_stacks";
    private static readonly string SameValues = "1:" + new string('a', 64) + ":" + new string('b', 64);

    // The server's start snapshot replays big_stacks (its record's digest 0123456789abcdef); the client sends its own replay part.
    private void ReplayHello(ModSyncPolicy? policy, string registry, string? clientReplay, bool sync = false)
    {
        global::Kiln.Host.BootFingerprint.RegistrySource = () =>
            "{\"bootSync\":{\"values\":\"" + new string('a', 64) + "\",\"order\":\"" + new string('b', 64) + "\"}," +
            "\"replaySync\":{\"format\":1,\"packages\":[{\"who\":\"" + Stacks + "\",\"state\":\"replayed\",\"record\":\"0123456789abcdef\"}]}}";
        NetEngine.UseConfigForTests(Policy(policy) with { ReplaySync = sync });
        NetEngine.OnPeer(P, false);
        Up();
        var props = new Dictionary<string, string> { ["kiln.registry.boot"] = registry };
        if (clientReplay != null) props[ReplayGate.Key] = clientReplay;
        NetEngine.OnFrame(P, Wire.EncodeHello(new Wire.Hello(Wire.Protocol, "test", 7, [new(Altars, "1.0.0", ModSide.Both)], [], props)));
        global::Kiln.Host.BootFingerprint.RegistrySource = null;
    }

    [Fact]
    public void A_registry_difference_names_the_package_one_side_replays()
    {
        ReplayHello(ModSyncPolicy.Refuse, OtherValues, "1:" + Stacks + "=f");
        var reason = LastReject()!.Reason;
        Assert.Contains("registry boot values differ", reason);
        Assert.Contains("this server replays the recorded effect of big_stacks (ShroudForge package)", reason);
        Assert.Contains("opt it in on your game", reason);
        Assert.Contains("Effect replay differs", Log());
    }

    [Fact]
    public void A_replay_difference_alone_is_a_warning_never_a_refusal()
    {
        ReplayHello(ModSyncPolicy.Refuse, SameValues, "1:" + Stacks + "=a");
        Assert.Null(LastReject());
        var w = Assert.Single(LastWelcome()!.Warnings, x => x.StartsWith("Effect replay differs", StringComparison.Ordinal));
        Assert.Contains("its Lua ran on your game instead", w);
        Assert.False(LastWelcome()!.Properties.ContainsKey(ReplayGate.SyncKey), "sync is off by default");
    }

    [Fact]
    public void An_older_client_without_the_replay_part_compares_nothing()
    {
        ReplayHello(ModSyncPolicy.Warn, SameValues, null);
        Assert.DoesNotContain(LastWelcome()!.Warnings, x => x.Contains("Effect replay", StringComparison.Ordinal));
        ReplayHello(ModSyncPolicy.Warn, SameValues, "1:" + Stacks + "=r:0123456789abcdef");
        Assert.DoesNotContain(LastWelcome()!.Warnings, x => x.Contains("Effect replay", StringComparison.Ordinal));
    }

    [Fact]
    public void With_replay_sync_the_welcome_asks_the_client_to_follow()
    {
        ReplayHello(ModSyncPolicy.Warn, SameValues, "1:");
        Assert.Contains(LastWelcome()!.Warnings, x => x.Contains("your game does not have that package", StringComparison.Ordinal));
        ReplayHello(ModSyncPolicy.Warn, SameValues, "1:", sync: true);
        var welcome = LastWelcome()!;
        Assert.Equal("1", welcome.Properties[ReplayGate.SyncKey]);
        Assert.Equal("1:" + Stacks + "=r:0123456789abcdef", welcome.Properties[ReplayGate.Key]);
        Assert.Contains(welcome.Warnings, x => x.Contains("This server syncs effect replay", StringComparison.Ordinal));
    }
}

/// <summary>The HELLO and WELCOME decoders of Kiln 0.2.0-dev.28 (Wire.cs at the dev.28 cut 8e0303af), frozen here, so a change of
/// today's decoder cannot hide that a frame of ours no longer decodes on a peer of that release.</summary>
internal static class Dev28Wire
{
    private static List<Wire.ModEntry> ReadMods(ref NetReader r)
    {
        var n = (int)Math.Min(r.VarUInt(), 4097UL);
        if (n > 4096) throw new NetFormatException("too many mods");
        var list = new List<Wire.ModEntry>(n);
        for (var i = 0; i < n; i++)
        {
            var id = r.String(64);
            var ver = r.String(64);
            var side = r.Byte();
            list.Add(new Wire.ModEntry(id, ver, side <= 2 ? (ModSide)side : ModSide.Server));
        }
        return list;
    }

    private static List<Wire.ChannelEntry> ReadChannels(ref NetReader r)
    {
        var n = (int)Math.Min(r.VarUInt(), 4097UL);
        if (n > 4096) throw new NetFormatException("too many channels");
        var list = new List<Wire.ChannelEntry>(n);
        for (var i = 0; i < n; i++) list.Add(new Wire.ChannelEntry(r.UInt16(), r.String(128), r.String(64), r.Bool()));
        return list;
    }

    private static Dictionary<string, string> ReadProps(ref NetReader r)
    {
        var n = (int)Math.Min(r.VarUInt(), 257UL);
        if (n > 256) throw new NetFormatException("too many properties");
        var d = new Dictionary<string, string>(n, StringComparer.Ordinal);
        for (var i = 0; i < n; i++) d[r.String(128)] = r.String(4096);
        return d;
    }

    public static Wire.Hello DecodeHello(ReadOnlySpan<byte> frame)
    {
        var r = new NetReader(frame[Wire.HeaderSize..]);
        var proto = r.UInt16();
        var ver = r.String(64);
        var nonce = r.UInt32();
        var mods = ReadMods(ref r);
        var chans = ReadChannels(ref r);
        var props = r.End ? new Dictionary<string, string>() : ReadProps(ref r);
        return new Wire.Hello(proto, ver, nonce, mods, chans, props);
    }

    public static Wire.Welcome DecodeWelcome(ReadOnlySpan<byte> frame)
    {
        var r = new NetReader(frame[Wire.HeaderSize..]);
        var proto = r.UInt16();
        var ver = r.String(64);
        var nonce = r.UInt32();
        var policy = r.String(32);
        var max = r.UInt32();
        var mods = ReadMods(ref r);
        var chans = ReadChannels(ref r);
        var nw = (int)Math.Min(r.VarUInt(), 257UL);
        var warns = new List<string>();
        for (var i = 0; i < nw && i < 256; i++) warns.Add(r.String(2048));
        var props = r.End ? new Dictionary<string, string>() : ReadProps(ref r);
        return new Wire.Welcome(proto, ver, nonce, policy, max, mods, chans, warns, props);
    }
}
