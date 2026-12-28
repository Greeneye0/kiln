// SPDX-License-Identifier: MIT
using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;
using Xunit;

namespace Kiln.Contract.Tests;

/// <summary>A server with added buffs and a joining Kiln client (Roger de R'lyeh's report, Kiln 0.2.0-dev.29.18, #mod-dev
/// 2026-11-20): a mod with two StatusBlocks (side server, clients kiln), hot-loaded with a player in, refused that player
/// with "kiln.abilities did not register the programs (4)"; after the mod was removed, the placeholders of its buffs kept
/// the server's added-buff check on, and every join was held at it and refused after 25 s with "Waiting for this game's
/// content and added-buff capacity check", from a cold start too.
/// <para>One process plays both roles over a loopback, as HeldHelloTests do: the client role is a game that joins and is
/// held at its Gameplay Ready, so its client world never steps and kiln.content's registries are not loaded there
/// (kiln.content becomes ready in the client world's steps only); the server role has kiln.gamedata's buff room with
/// two records reserved for the removed mod's placeholders. The server's content state is sent as ContentSync sends it.</para></summary>
public sealed unsafe class ContentJoinTests : FakeTableTest
{
    private const uint Peer = 0x81;
    private const string HeldAnswer = "kiln.content.held-answer";  // the handshake property: part of the wire contract
    private const string Resend = "kiln.content.resend";            // a server's WELCOME: it takes message 2 (since 0.2.0-dev.32.1)
    private static readonly Guid Rage = Guid.Parse("3f0d6c2e-5b7a-5c1e-9d42-0a1b2c3d4e5f"), Hunt = Guid.Parse("8e2a4b6c-1d3f-5a7b-8c9d-0e1f2a3b4c5d");

    private readonly Gate _gate = new();
    private readonly Loop _loop = new();
    private readonly bool _modsLoaded = Lifecycle.ModsLoaded;
    private static byte _ready;        // kiln.content's registries on this "game"
    private static uint _capacity = 4096, _reserved = 2;
    private static string? _registryExport;
    private static ulong _registryGeneration;
    private static JsonObject _clientRegistry = new();
    private static string _definitions = "[]";  // the clones the client role's own mods defined (kiln.gamedata's listing)
    private static int _applies;       // the client role's applies of a server state (kiln.content's ApplyJson)

    private sealed class Gate : NetAdmission.IGate
    {
        public uint Mode = uint.MaxValue;
        public uint KilnTemplates;  // the templates only Kiln has, as kiln.net counts them
        public readonly List<uint> Released = new();
        public int Set(uint mode)
        {
            Mode = mode;
            return NetNative.Ok;
        }
        public int Release(uint peer)
        {
            Released.Add(peer);
            return NetNative.Ok;
        }
        public NetNative.GateInfo Read() => new() { Caps = NetNative.GateCanHold | NetNative.GateCanWithhold | NetAdmission.GateCanHoldAll, Mode = Mode, KilnTemplates = KilnTemplates };
        public int Kick(uint peer, uint reason) => NetNative.Ok;
    }

    private sealed class Loop : INetTransport
    {
        public readonly ConcurrentQueue<(uint From, byte[] Frame)> Inbox = new();
        public readonly ConcurrentQueue<(uint To, byte[] Frame)> Sent = new();
        public ushort? LoseOnce;

        public int Send(uint peer, byte[] frame)
        {
            Sent.Enqueue((peer, frame));
            if (peer == NetNative.PeerServer && LoseOnce is { } lost && Wire.TryHeader(frame, out var type) && type == Wire.Type.Data)
            {
                var r = new NetReader(frame.AsSpan(Wire.HeaderSize));
                if (r.UInt16() == ContentChannel.ServerId && r.UInt16() == lost)
                {
                    LoseOnce = null;
                    return NetNative.Ok;
                }
            }
            if (peer == NetNative.PeerServer) Inbox.Enqueue((Peer, frame));           // client role -> server role
            else if (peer == Peer) Inbox.Enqueue((NetNative.PeerServer, frame));      // server role -> client role
            return NetNative.Ok;
        }

        public NetNative.Status Status() => new() { Roles = NetNative.RoleServer | NetNative.RoleClient, MaxFrame = 1200 };
        public NetNative.PeerInfo? Info(uint peer) =>
            new NetNative.PeerInfo { Peer = peer, Flags = peer == Peer ? NetNative.PeerProved | NetNative.PeerHeld : 0 };
        public int Kick(uint peer, uint reason) => NetNative.Ok;

        /// <summary>Set: the client role's frames arrive outside any Kiln tick, as in a game held at the join (kiln.net
        /// delivers them from the game's ClientReceive on its main thread; no Kiln tick runs while a world is there that does
        /// not step). The server role's frames stay on its tick thread.</summary>
        public OfflineBackend? OffTickClient;

        public void Pump()
        {
            for (var i = 0; i < 64 && !Inbox.IsEmpty; i++)
                while (Inbox.TryDequeue(out var f))
                {
                    if (OffTickClient is { } b) b.TickThread = f.From != NetNative.PeerServer;
                    try
                    {
                        NetEngine.OnFrame(f.From, f.Frame);
                    }
                    finally
                    {
                        if (OffTickClient is { } b2) b2.TickThread = true;
                    }
                }
        }
    }

    // ---- kiln.content: loaded, its registries not (yet) ----
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeStatus(ContentNative.Status* s)
    {
        s->Ready = _ready;
        s->Generation = _registryGeneration;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeExport(uint kinds, byte* buf, nuint cap, nuint* len)
    {
        if (_registryExport is null) { *len = 0; return 3; }
        var bytes = Encoding.UTF8.GetBytes(_registryExport);
        *len = (nuint)bytes.Length;
        if (cap <= *len) return ContentNative.BufferTooSmall;
        bytes.CopyTo(new Span<byte>(buf, (int)cap)); buf[bytes.Length] = 0;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeFind(uint kind, NativeStr key, ContentNative.Entry* entry) => ContentNative.NotFound;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeRegistryApply(ulong owner, NativeStr document, NativeStr source, byte* report, nuint cap, nuint* len)
    {
        // As kiln.content's apply: the document's values go on top of the owner's layer, and only RevertOwner takes the layer
        // away. So a removal shows on the client only when ContentSync reverts the previous server state first.
        _applies++;
        var doc = JsonNode.Parse(document.ToString())!.AsObject();
        foreach (var section in new[] { "items", "recipes" })
        {
            if (doc[section] is not JsonObject entries) continue;
            if (_clientRegistry[section] is not JsonObject into) _clientRegistry[section] = into = new JsonObject();
            foreach (var (id, body) in entries)
            {
                if (into[id] is not JsonObject entry) into[id] = entry = new JsonObject();
                foreach (var (field, value) in body!.AsObject()) entry[field] = value?.DeepClone();
            }
        }
        var bytes = Encoding.UTF8.GetBytes("{\"applied\":2,\"errors\":[]}");
        *len = (nuint)bytes.Length;
        bytes.CopyTo(new Span<byte>(report, (int)cap)); report[bytes.Length] = 0;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint FakeRevert(ulong owner) { _clientRegistry = new(); return 0; }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint FakeUndefine(ulong owner) => 0;  // definitions only: the owner's value layer stays (RevertOwner's)

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeLabel(ulong owner, NativeStr label) => 0;

    // ---- kiln.gamedata: the buff room, with the records the placeholders hold ----
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeBudget(KilnCapacityInfo* o)
    {
        var size = o->Size;
        *o = default;
        o->Size = size;
        o->Readiness = 1;
        o->Flags = KilnCapacityInfo.FlagProcess | KilnCapacityInfo.FlagExpanded | KilnCapacityInfo.FlagReady;
        o->WorldKind = KilnCapacityInfo.NoWorldKind;
        o->Capacity = _capacity;
        o->Reserved = _reserved;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeDefinitions(byte* buf, nuint cap, nuint* len)
    {
        var bytes = Encoding.UTF8.GetBytes(_definitions);
        *len = (nuint)bytes.Length;
        if (cap <= *len) return ContentNative.BufferTooSmall;
        bytes.CopyTo(new Span<byte>(buf, (int)cap));
        buf[bytes.Length] = 0;
        return 0;
    }

    public ContentJoinTests()
    {
        _ready = 0;
        _registryExport = null; _registryGeneration = 1; _clientRegistry = new(); _applies = 0;
        _capacity = 4096;
        _reserved = 2;
        _definitions = "[]";
        NetNative.TestTransport = _loop;
        NetEngine.TestServerRole = true;
        NetAdmission.TestGate = _gate;
        Lifecycle.ModsLoaded = true;

        var content = Alloc<ContentNative.Table>();
        content->Header = new ServiceHeader { Size = (uint)sizeof(ContentNative.Table), Version = 4 };
        content->GetStatus = &FakeStatus;
        content->ExportChanges = &FakeExport;
        content->ApplyJson = &FakeRegistryApply;
        content->Find = &FakeFind;
        content->RevertOwner = &FakeRevert;
        content->UndefineOwner = &FakeUndefine;
        content->LabelOwner = &FakeLabel;
        Swap(typeof(Content), "_table", Box(content));

        var gd = Alloc<GameDataNative.BuffTable>();
        gd->V1.Header = new ServiceHeader { Size = (uint)sizeof(GameDataNative.BuffTable), Version = GameDataNative.Version };
        gd->V1.Definitions = &FakeDefinitions;
        gd->BuffBudget = &FakeBudget;
        Serve(GameDataNative.Service, (GameDataNative.Table*)gd, typeof(Content), "_gd");
        Swap(typeof(Content), "_gdTried", false);

        ContentSync.Start();  // once per process: the kiln:content channel and its handlers
        OfferTextFixture.ForgetServed();  // no offer prompt from an earlier test rides this test's joins
        NetAdmission.ResetForTests();  // after Start: one kiln.content decider, registered below
        Swap(typeof(ContentSync), "_owner", 77UL);
        Swap(typeof(ContentSync), "_appliedState", 0u);
        ForgetLostState();  // an earlier test's leave may have kept one
        Swap(typeof(ContentSync), "_contentAdmission", null);
        Holds().Clear();
        typeof(ContentSync).GetMethod("EnsureContentAdmission", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, null);
    }

    public override void Dispose()
    {
        NetEngine.OnPeer(NetNative.PeerServer, false);  // the client role leaves: ContentSync forgets the state it got
        NetEngine.OnPeer(Peer, false);
        ForgetLostState();  // and what that leave kept for a next connection
        if (_registryExport is not null)
        {
            typeof(ContentSync).GetMethod("ResetServer", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, ["registry test ended"]);
            _registryExport = null;
        }
        Holds().Clear();
        NetAdmission.ResetForTests();
        NetAdmission.TestGate = null;
        NetEngine.UseConfigForTests(new NetworkConfig());
        NetEngine.DefinitionsClock = NetEngine.SteadyNow;
        NetNative.TestTransport = null;
        NetEngine.TestServerRole = null;
        Lifecycle.ModsLoaded = _modsLoaded;
        HostAccess.Current = null;  // Kiln's own property, as ContentSync.Start sets it
        Network.SetHandshakeProperty(HeldAnswer, static () => "1");
        Network.SetHandshakeProperty(Resend, static () => "1");
        Network.SetHandshakeProperty(OwnBuffs, static () => "1");
        base.Dispose();
    }

    /// <summary>The state a dropped connection lost (ContentSync._lostState, KR-36MA) is this test's alone.</summary>
    private static void ForgetLostState()
    {
        typeof(ContentSync).GetField("_lostState", BindingFlags.Static | BindingFlags.NonPublic)!.SetValue(null, null);
    }

    private static System.Collections.IDictionary Holds() =>
        (System.Collections.IDictionary)typeof(ContentSync).GetField("ContentHolds", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;

    private string? RejectTo(uint peer) => _loop.Sent.Where(s => s.To == peer && Wire.TryHeader(s.Frame, out var t) && t == Wire.Type.Reject)
        .Select(s => Wire.DecodeReject(s.Frame).Reason).LastOrDefault();

    private static NetChannel ContentChannel => Network.Channels.Single(c => c.Name == ContentSync.ChannelName);

    /// <summary>The client connects and is held at its Gameplay Ready; its HELLO goes out from the game's UI frame (the 29.1
    /// fix) and the server answers Welcome. Returns the server's record of it.</summary>
    private NetPeer Join()
    {
        NetEngine.OnPeer(Peer, true);
        var p = NetEngine.ServerPeers().Single(x => x.Id == Peer);
        NetEngine.RefreshInfo(p);
        Assert.NotNull(p.HeldSince);
        NetEngine.OnPeer(NetNative.PeerServer, true);
        NetEngine.ServerLink!.NextHelloAt = DateTime.UtcNow.AddSeconds(-1);
        for (var frame = 0; frame < 3; frame++)
        {
            NetEngine.ClientUiFrame();
            _loop.Pump();
        }
        Assert.Equal(NetPeerState.Ready, p.State);
        Assert.Equal(NetPeerState.Ready, NetEngine.ServerLink!.State);
        return p;
    }

    /// <summary>The client role's own events off the tick thread (a held game: <see cref="Loop.OffTickClient"/>).</summary>
    private void OffTick(Action a)
    {
        Backend.TickThread = false;
        try
        {
            a();
        }
        finally
        {
            Backend.TickThread = true;
        }
    }

    /// <summary><see cref="Join"/> as a held game does it: every client-role event off the tick thread.</summary>
    private NetPeer JoinHeldGame()
    {
        _loop.OffTickClient = Backend;
        NetEngine.OnPeer(Peer, true);
        var p = NetEngine.ServerPeers().Single(x => x.Id == Peer);
        NetEngine.RefreshInfo(p);
        Assert.NotNull(p.HeldSince);
        OffTick(() => NetEngine.OnPeer(NetNative.PeerServer, true));
        NetEngine.ServerLink!.NextHelloAt = DateTime.UtcNow.AddSeconds(-1);
        for (var frame = 0; frame < 3; frame++)
        {
            OffTick(NetEngine.ClientUiFrame);
            _loop.Pump();
        }
        Assert.Equal(NetPeerState.Ready, p.State);
        Assert.Equal(NetPeerState.Ready, NetEngine.ServerLink!.State);
        return p;
    }

    /// <summary>The game leaves before its world ran (refused, or its join ended while loading): both roles see the
    /// connection end; the client role's off the tick thread, so its leave waits for a Kiln tick.</summary>
    private void LeaveBeforeTheWorldRan()
    {
        OffTick(() => NetEngine.OnPeer(NetNative.PeerServer, false));
        NetEngine.OnPeer(Peer, false);
    }

    /// <summary>What the client role sent the server on kiln:content (its acks), in order.</summary>
    private List<ContentSync.AckMsg> Acks()
    {
        var list = new List<ContentSync.AckMsg>();
        foreach (var (to, frame) in _loop.Sent)
        {
            if (to != NetNative.PeerServer || !Wire.TryHeader(frame, out var t) || t != Wire.Type.Data) continue;
            var r = new NetReader(frame.AsSpan(Wire.HeaderSize));
            if (r.UInt16() != ContentChannel.ServerId || r.UInt16() != 1) continue;
            list.Add(ContentSync.AckMsg.Decode(ref r));
        }
        return list;
    }

    private static void SetStatic(string field, object value) =>
        typeof(ContentSync).GetField(field, BindingFlags.Static | BindingFlags.NonPublic)!.SetValue(null, value);

    /// <summary>The server's content state with the placeholders of the removed mod's two buffs, sent as ContentSync sends it.</summary>
    private uint SendPlaceholderState(NetPeer p, Action<JsonObject>? more = null, Action? beforeItArrives = null)
    {
        var doc = new JsonObject
        {
            ["format"] = 1,
            ["@fields"] = 0,
            ["buffs"] = new JsonObject
            {
                ["add"] = new JsonArray(
                    new JsonObject { ["guid"] = Rage.ToString(), ["name"] = "essai.essai-rage", ["placeholder"] = new JsonObject { ["mod"] = "essai" } },
                    new JsonObject { ["guid"] = Hunt.ToString(), ["name"] = "essai.essai-traque", ["placeholder"] = new JsonObject { ["mod"] = "essai" } }),
            },
        };
        more?.Invoke(doc);
        // The loop shares a fake registry between the two roles. Only the server is ready during its export.
        Assert.Same(p, NetEngine.ServerPeers().Single(x => x.Id == Peer));
        _registryExport = doc.ToJsonString();
        var clientReady = _ready;
        _ready = 1;
        try
        {
            typeof(ContentSync).GetMethod("ServerTick", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, [25UL]);
        }
        finally { _ready = clientReady; }
        var id = ContentSync.Serving!.Value.StateId;
        beforeItArrives?.Invoke();
        _loop.Pump();
        return id;
    }

    [Fact]
    public void Registry_layers_resync_without_rejoining()
    {
        _reserved = 0; _ready = 1;
        var peer = Join();
        void Drive(string document)
        {
            // The native half proves this document is the effective registry/store export, not registry IR.
            _registryExport = document; ++_registryGeneration;
            typeof(ContentSync).GetMethod("ServerTick", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, [25UL]);
            _loop.Pump();
            typeof(ContentSync).GetMethod("ClientTick", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, null);
            _loop.Pump();
            Assert.Equal(NetPeerState.Ready, peer.State);
            Assert.Equal(ContentSyncState.Applied, ContentSync.Status.State);
            Assert.Contains(Acks(), a => a.StateId == ContentSync.Status.StateId && a.Result == 0);
        }
        string State(int value) => $"{{\"format\":1,\"@fields\":2,\"items\":{{\"0x00000111\":{{\"maxStackSize\":{value}}}}}," +
            $"\"recipes\":{{\"0x00000333\":{{\"craftingDuration\":{value / 10}}}}}}}";
        Drive(State(90)); // server's WorldLoad pass, before this join
        Assert.Equal(90, _clientRegistry["items"]!["0x00000111"]!["maxStackSize"]!.GetValue<int>());
        var first = ContentSync.Status.StateId;
        Drive(State(120)); // later HotReload pass: no new join
        Assert.NotEqual(first, ContentSync.Status.StateId);
        Assert.Equal(120, _clientRegistry["items"]!["0x00000111"]!["maxStackSize"]!.GetValue<int>());
        Assert.Equal(12, _clientRegistry["recipes"]!["0x00000333"]!["craftingDuration"]!.GetValue<int>());
        Drive("{\"format\":1,\"@fields\":0}"); // both registry layers removed
        Assert.Null(_clientRegistry["items"]);
        Assert.Null(_clientRegistry["recipes"]);
    }

    private static readonly List<(string Source, string Document)> _documents = [];

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeDocumentApply(ulong owner, NativeStr document, NativeStr source, byte* report, nuint cap, nuint* len)
    {
        _documents.Add((source.ToString(), document.ToString()));
        var text = Encoding.UTF8.GetBytes("{\"applied\":1,\"errors\":[],\"warnings\":[]}");
        text.CopyTo(new Span<byte>(report, (int)cap));
        *len = (nuint)text.Length;
        return 0;
    }

    /// <summary>What the server sent and what matchServer puts back are two documents: kiln.content lays the first over this game's own
    /// registry edits and the second under them (content.h kSyncSeq, kSyncPutBack), so a put-back named as a server value would take a
    /// client-only mod's edit away, and a server value named as a put-back would be multiplied again by the client's copy of the mod.</summary>
    [Fact]
    public void What_only_this_game_changed_is_put_back_in_a_document_of_its_own()
    {
        Content.T->ApplyJson = &FakeDocumentApply;
        _reserved = 0; _ready = 1;
        Join();
        _documents.Clear();
        _registryExport = "{\"format\":1,\"@fields\":1,\"items\":{\"0x00000111\":{\"@name\":\"Logs\",\"maxStackSize\":20}}}";
        typeof(ContentSync).GetMethod("ServerTick", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, [25UL]);
        // on its way; this game has the same mod (its own value of the field differs) and one that changes another field here alone
        _registryExport = "{\"format\":1,\"@fields\":2,\"items\":{\"0x00000111\":{\"@name\":\"Logs\",\"maxStackSize\":40,\"rarity\":3}}}";
        typeof(ContentSync).GetMethod("ClientTick", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, null);
        _loop.Pump();
        Assert.Equal(["server sync: put back", "server sync"], _documents.Select(d => d.Source));
        var putBack = JsonNode.Parse(_documents[0].Document)!["items"]!["0x00000111"]!.AsObject();
        Assert.Equal(1, putBack["rarity"]!["mul"]!.GetValue<int>());
        Assert.False(putBack.ContainsKey("maxStackSize"));
        var sent = JsonNode.Parse(_documents[1].Document)!["items"]!["0x00000111"]!.AsObject();
        Assert.Equal(20, sent["maxStackSize"]!.GetValue<int>());
        Assert.False(sent.ContainsKey("rarity"));
        Assert.Equal(ContentSyncState.Applied, ContentSync.Status.State);
        Assert.Equal((2, 1), (ContentSync.Status.Applied, ContentSync.Status.Reset));
    }

    /// <summary>1.0: a field that goes back to the game's whatever the server sent (a door whose animation differs from the server's,
    /// ContentSync.OnServerState) goes with the server's values, over this game's own edits, and is no put-back of matchServer.</summary>
    [Fact]
    public void A_field_the_server_may_not_decide_goes_back_with_the_servers_values()
    {
        Content.T->ApplyJson = &FakeDocumentApply;
        _reserved = 0; _ready = 1;
        var door = Guid.Parse("0a0b0c0d-0102-0304-0506-0708090a0b0c");
        ContentSync.OnServerState(() => [("templates", door, "a-mod.door.prop", "model")]);
        try
        {
            Join();
            _documents.Clear();
            _registryExport = $"{{\"format\":1,\"@fields\":1,\"templates\":{{\"{door}\":{{\"@name\":\"a-mod.door.prop\",\"model\":7}}}}}}";
            typeof(ContentSync).GetMethod("ServerTick", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, [25UL]);
            _registryExport = $"{{\"format\":1,\"@fields\":2,\"templates\":{{\"{door}\":{{\"@name\":\"a-mod.door.prop\",\"model\":9,\"hp\":3}}}}}}";
            typeof(ContentSync).GetMethod("ClientTick", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, null);
            _loop.Pump();
        }
        finally { ContentSync.OnServerState(() => []); }
        Assert.Equal(["server sync: put back", "server sync"], _documents.Select(d => d.Source));
        var putBack = JsonNode.Parse(_documents[0].Document)!["templates"]![door.ToString()]!.AsObject();
        Assert.True(putBack.ContainsKey("hp"));
        Assert.False(putBack.ContainsKey("model"));
        var sent = JsonNode.Parse(_documents[1].Document)!["templates"]![door.ToString()]!.AsObject();
        Assert.Equal(1, sent["model"]!["mul"]!.GetValue<int>());
    }

    private static JsonObject _clientStage = new();

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeStageApply(ulong owner, NativeStr document, NativeStr source, byte* report, nuint cap, nuint* len)
    {
        var errors = new List<string>();
        void ApplyFields(JsonObject fields, string prefix = "")
        {
            foreach (var (key, value) in fields)
            {
                if (key.StartsWith('@')) continue;
                var path = prefix + key;
                if (value is JsonObject nested) { ApplyFields(nested, path + "."); continue; }
                // This client has only the base game's tables: neither the mod's id nor its added GUID can resolve here.
                if (path is "DefaultInventory.defaultInventory" or "TransformToLoot.defaultInventory" &&
                    value?.ToJsonString() != _clientStage[path]?.ToJsonString()) errors.Add("no drop table on this client: " + path);
                else _clientStage[path] = value?.DeepClone();
            }
        }
        var templates = JsonNode.Parse(document.ToString())?["templates"] as JsonObject;
        if (templates?["add"] is JsonArray adds)
            foreach (var clone in adds) ApplyFields(clone!["fields"]!.AsObject());
        if (templates is not null)
            foreach (var (id, fields) in templates) if (id != "add") ApplyFields(fields!.AsObject());
        var bytes = Encoding.UTF8.GetBytes(new JsonObject { ["applied"] = 1,
            ["errors"] = new JsonArray(errors.Select(e => (JsonNode?)JsonValue.Create(e)).ToArray()) }.ToJsonString());
        *len = (nuint)bytes.Length;
        bytes.CopyTo(new Span<byte>(report, (int)cap)); report[bytes.Length] = 0;
        return 0;
    }

    [Fact]
    public void Creature_visual_definition_reaches_a_joined_client_and_a_late_joiner_from_the_same_export()
    {
        var (_, low, _) = Compiler.Lower(new ModBlocks("demo", 1) { ManifestClients = "mod" }, "pack",
            new CreatureVisualBlock
            {
                Model = "bag", Point = "Chest", Scale = 0.7f, Offset = new(0, 0.25f, -0.125f),
                Rotation = new(0, 1, 0, 0),
            });
        Content.T->ApplyJson = &FakeStageApply;
        _reserved = 0; _ready = 1;
        var first = Join();
        _registryExport = new JsonObject
        {
            ["format"] = 1, ["@fields"] = 10,
            ["templates"] = new JsonObject { ["add"] = low.Json["templates"]!.DeepClone() },
        }.ToJsonString();
        void Receive(NetPeer peer, ulong step)
        {
            _clientStage = new();
            var before = Acks().Count();
            typeof(ContentSync).GetMethod("ServerTick", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, [step]);
            _loop.Pump();
            typeof(ContentSync).GetMethod("ClientTick", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, null);
            _loop.Pump();
            Assert.Equal(NetPeerState.Ready, peer.State);
            Assert.Equal(ContentSyncState.Applied, ContentSync.Status.State);
            Assert.Contains(Acks().Skip(before), a => a.StateId == ContentSync.Status.StateId && a.Result == 0);
            Assert.Equal(BlockIds.Derive("demo", "model", "bag").ToString(), _clientStage["ModelResource.model"]!.ToString());
            Assert.Equal("Chest", _clientStage["SlotAttachment.attachmentSlot"]!.ToString());
            Assert.Equal(0.25f, _clientStage["SlotAttachment.offset.localOffset.y"]!.GetValue<float>());
            Assert.Equal(1f, _clientStage["SlotAttachment.offset.orientationOffset.y"]!.GetValue<float>());
            Assert.Equal(0.7f, _clientStage["ScaleComponent.uniformScale"]!.GetValue<float>());
        }
        Receive(first, 25);
        var state = ContentSync.Serving!.Value.StateId;
        NetEngine.OnPeer(NetNative.PeerServer, false);
        NetEngine.OnPeer(Peer, false);
        Receive(Join(), 50);
        Assert.Equal(state, ContentSync.Status.StateId);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("definition")]
    [InlineData("override")]
    public void A_client_without_the_crop_mod_applies_the_synced_clone_and_keeps_its_game_tables(string? unfiltered)
    {
        // gdundo_test.cpp checks the real native definition + effective export against this same wire fixture.
        const string gameTable = "9d99804b-6349-440c-a457-1a9f79ca31a3";
        _clientStage = new JsonObject { ["DefaultInventory.defaultInventory"] = gameTable,
            ["TransformToLoot.defaultInventory"] = gameTable };
        Content.T->ApplyJson = &FakeStageApply;
        _reserved = 0; _ready = 1;
        var peer = Join();
        var wire = JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "drops_sync.json")))!.AsObject();
        if (unfiltered == "definition") wire["templates"]!["add"]![0]!["fields"]!["DefaultInventory.defaultInventory"] = "nightcrops:lily_seedling";
        if (unfiltered == "override") wire["templates"]!["22222222-0000-4000-8000-000000000198"]!["TransformToLoot.defaultInventory"] =
            "3c1f0a77-5e2d-5b8a-8c44-0e9d1a2b3c4d";
        _registryExport = wire.ToJsonString();
        typeof(ContentSync).GetMethod("ServerTick", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, [25UL]);
        _loop.Pump();
        typeof(ContentSync).GetMethod("ClientTick", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, null);
        _loop.Pump();
        Assert.Equal(unfiltered is null ? ContentSyncState.Applied : ContentSyncState.Failed, ContentSync.Status.State);
        if (unfiltered is null) Assert.Equal(NetPeerState.Ready, peer.State);
        Assert.Equal(gameTable, _clientStage["DefaultInventory.defaultInventory"]!.GetValue<string>());
        Assert.Equal(gameTable, _clientStage["TransformToLoot.defaultInventory"]!.GetValue<string>());
        Assert.True(_clientStage["DefaultInventory.keepOnRandomLoot"]!.GetValue<bool>());
        Assert.True(_clientStage["TransformToLoot.keepDefaultInventory"]!.GetValue<bool>());
    }

    [Fact]
    public void A_held_client_whose_world_does_not_run_yet_answers_the_content_check_and_is_let_in()
    {
        var p = Join();
        Assert.Equal(NetAdmission.GateHoldAll, _gate.Mode);
        Assert.False(NetAdmission.MayRelease(p, out var holder));
        Assert.Equal("kiln.content", holder);

        SendPlaceholderState(p);
        NetAdmission.Step(DateTime.UtcNow);

        // its answer reached the server while it was held: no wait for its deadline, no refusal
        Assert.Contains(Peer, _gate.Released);
        Assert.Null(RejectTo(Peer));
        Assert.Empty(Holds());
        NetAdmission.Step(DateTime.UtcNow.AddSeconds(30));
        Assert.Null(RejectTo(Peer));
        Assert.Equal(ContentSyncState.Waiting, ContentSync.Status.State);  // applied once its world runs
    }

    [Fact]
    public void A_held_client_whose_buff_room_is_known_and_too_small_is_refused_at_the_join_with_the_numbers()
    {
        _capacity = 3;  // a game that joined before in this process: its room is reserved, and too small
        _reserved = 2;
        var p = Join();
        SendPlaceholderState(p);
        NetAdmission.Step(DateTime.UtcNow);

        Assert.DoesNotContain(Peer, _gate.Released);
        Assert.Contains("2 added buffs", RejectTo(Peer));
        Assert.Contains("room for 3", RejectTo(Peer));
    }

    [Fact]
    public void A_client_held_without_any_answer_is_refused_at_the_deadline_with_what_did_not_happen()
    {
        var p = Join();
        Assert.False(NetAdmission.MayRelease(p, out _));
        NetAdmission.Step(DateTime.UtcNow.AddSeconds(26));  // the state never reached it

        Assert.DoesNotContain(Peer, _gate.Released);
        Assert.Contains("did not answer", RejectTo(Peer));
        Assert.DoesNotContain(NetAdmission.Active, e => e.Kind == AdmissionKind.PeerHold);
    }

    [Fact]
    public void An_older_client_that_answers_only_once_its_world_runs_is_not_held_and_a_later_failure_refuses_it()
    {
        HostAccess.Current = null;
        Network.SetHandshakeProperty(HeldAnswer, static () => "0");  // its HELLO does not say it answers while held
        HostAccess.Current = Mod;
        var p = Join();
        Assert.True(NetAdmission.MayRelease(p, out _));
        NetAdmission.Step(DateTime.UtcNow);
        Assert.Contains(Peer, _gate.Released);

        // in the world, its game applies the state and fails: the server refuses it with its reason
        var id = SendPlaceholderState(p);
        // no WELCOME property, no early answer: it waits for its registries as before (not Backend.Lines: other tests' threads log into it)
        Assert.Equal("waiting for this game's registries", ContentSync.Status.Detail);
        ContentChannel.SendToServer(new ContentSync.AckMsg(id, 1, 0, 0, 1, 0, "client: definition essai.essai-rage: refused"));
        _loop.Pump();
        Assert.Equal("client: definition essai.essai-rage: refused", RejectTo(Peer));
    }

    [Fact]
    public void A_held_game_answers_from_outside_any_kiln_tick_and_is_let_in()
    {
        var p = JoinHeldGame();
        SendPlaceholderState(p);
        NetAdmission.Step(DateTime.UtcNow);

        Assert.Contains(Peer, _gate.Released);
        Assert.Null(RejectTo(Peer));
        Assert.Equal(ContentSync.AckDeferred, Assert.Single(Acks()).Result);
    }

    [Fact]
    public void A_game_held_again_after_a_join_that_ended_before_its_world_ran_answers_the_same_state_again()
    {
        // review of dev29/statusblock-join: the first join was answered (deferred) and let in, then ended before its
        // world ran (a refusal by another holder, a disconnect while loading). The leave that forgets that answer waits
        // for a Kiln tick, which this game does not get before it is held again at its next join.
        var p = JoinHeldGame();
        var id = SendPlaceholderState(p);
        NetAdmission.Step(DateTime.UtcNow);
        Assert.Equal(1, _gate.Released.Count(x => x == Peer));
        LeaveBeforeTheWorldRan();

        p = JoinHeldGame();
        Assert.Equal(id, SendPlaceholderState(p));  // the server's content did not change: the same state
        NetAdmission.Step(DateTime.UtcNow);

        Assert.Equal(2, _gate.Released.Count(x => x == Peer));
        Assert.Null(RejectTo(Peer));
        Assert.Equal(2, Acks().Count(a => a.StateId == id && a.Result == ContentSync.AckDeferred));
    }

    [Fact]
    public void A_game_that_rejoins_after_it_applied_the_state_answers_it_again_while_its_leave_waits_for_a_step()
    {
        // review of dev29/statusblock-join: the player played (its world applied the state), left, and joins the same
        // server again with the same content. Until the leave runs at a Kiln tick, the applied state is the last
        // connection's: it must not stand for an answer to this one.
        var p = JoinHeldGame();
        var id = SendPlaceholderState(p);
        NetAdmission.Step(DateTime.UtcNow);
        SetStatic("_appliedState", id);  // its world ran and applied it
        LeaveBeforeTheWorldRan();

        p = JoinHeldGame();
        SendPlaceholderState(p);
        NetAdmission.Step(DateTime.UtcNow);

        Assert.Equal(2, _gate.Released.Count(x => x == Peer));
        Assert.Null(RejectTo(Peer));
    }

    /// <summary>The client role's link to the server drops and comes back while the server keeps the connection (kiln.net's
    /// client took the server for gone while the game's thread was held), and the client's HELLO goes out again.</summary>
    private void ClientLinkDropsAndComesBack(NetPeer serverSide)
    {
        OffTick(() => NetEngine.OnPeer(NetNative.PeerServer, false));
        OffTick(() => NetEngine.OnPeer(NetNative.PeerServer, true));
        NetEngine.ServerLink!.NextHelloAt = DateTime.UtcNow.AddSeconds(-1);
        for (var frame = 0; frame < 3; frame++)
        {
            OffTick(NetEngine.ClientUiFrame);
            _loop.Pump();
        }
        Assert.Same(serverSide, NetEngine.ServerPeers().Single(x => x.Id == Peer));  // the server never saw it leave
        Assert.Equal(NetPeerState.Ready, serverSide.State);
        Assert.Equal(NetPeerState.Ready, NetEngine.ServerLink!.State);
    }

    /// <summary>The server's tick (its registries ready) and the client's (its world runs now), with the frames between them.</summary>
    private void BothRolesStep()
    {
        var clientReady = _ready;
        _ready = 1;
        try
        {
            typeof(ContentSync).GetMethod("ServerTick", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, [25UL]);
            _loop.Pump();
            typeof(ContentSync).GetMethod("ClientTick", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, null);
            _loop.Pump();
        }
        finally { _ready = clientReady; }
    }

    [Fact]
    public void A_client_link_that_dropped_while_its_world_was_held_asks_for_the_state_again_and_applies_it()
    {
        // KR-36MA (Kiln 0.2.0-dev.33.4): right after the join, the game's own first world steps held its thread for 4 s;
        // kiln.net's client took the server for gone and connected again 70 ms later, on the same game connection. The
        // server's peer stayed (a Ready peer's second HELLO is a re-announce) and had taken the deferred answer as the
        // answer, so it never sent the state again; the client had dropped it with the link, never applied it, and the
        // item remap sent that player every mod item as an empty slot.
        var p = JoinHeldGame();
        var id = SendPlaceholderState(p);
        NetAdmission.Step(DateTime.UtcNow);
        Assert.Equal(ContentSync.AckDeferred, Assert.Single(Acks()).Result);
        Assert.Null(ContentSync.AckedStateOf(p));

        ClientLinkDropsAndComesBack(p);
        Assert.Equal(1, ResendRequests());  // the new connection asked for the lost state's parts, once
        _loop.OffTickClient = null;  // its world runs now: the client role is on its tick
        for (var step = 0; step < 3 && ContentSync.AckedStateOf(p) is null; step++) BothRolesStep();

        Assert.Contains(Acks(), a => a.StateId == id && a.Result == 0);
        Assert.Equal(id, ContentSync.AckedStateOf(p));  // the server counts it as having the content: no remap for it
        Assert.Equal(ContentSyncState.Applied, ContentSync.Status.State);
        Assert.Null(RejectTo(Peer));
    }

    [Theory]
    [InlineData("sendContent", true)]
    [InlineData("sendContent", false)]
    [InlineData("acceptContent", true)]
    [InlineData("acceptContent", false)]
    public void A_link_that_dropped_while_the_game_loaded_still_tells_the_server_its_own_buffs(string off, bool has) => WithSwitchOff(off, () =>
    {
        _definitions = Own(buffs: has ? [Rage, Hunt] : [Rage]);
        var p = JoinHeldGame();
        SendModState(p);
        NetAdmission.Step(DateTime.UtcNow);
        Assert.Equal(ContentSync.AckDeferred, Assert.Single(Acks()).Result);  // the server took it as an answer: it sends nothing again by itself
        ClientLinkDropsAndComesBack(p);
        _loop.OffTickClient = null;
        for (var step = 0; step < 3 && Told().Count == 0; step++) BothRolesStep();
        Assert.Single(Told());
        if (has) Assert.Null(RejectTo(Peer));
        else Assert.Contains("lacks 1 of the server's added buffs", RejectTo(Peer));
    });

    [Fact]
    public void A_client_link_that_comes_back_after_the_state_was_applied_asks_for_nothing()
    {
        _reserved = 0; _ready = 1;
        var p = Join();
        var id = SendPlaceholderState(p);
        BothRolesStep();
        Assert.Equal(id, ContentSync.AckedStateOf(p));
        var sent = _loop.Sent.Count(s => s.To == NetNative.PeerServer);

        _ready = 0;
        ClientLinkDropsAndComesBack(p);
        BothRolesStep();

        Assert.True(_loop.Sent.Count(s => s.To == NetNative.PeerServer) > sent);  // its HELLO went again
        Assert.Equal(0, ResendRequests());  // and no request for parts: it had applied the state
        Assert.Equal(id, ContentSync.AckedStateOf(p));
    }

    /// <summary>The KR-36MA join up to the lost state's request: a held game answers the state with a deferral, its link drops
    /// and comes back while the server keeps the connection, and its world runs from then on.</summary>
    private (NetPeer Peer, uint State) HeldJoinWhoseLinkCameBack()
    {
        var p = JoinHeldGame();
        var id = SendPlaceholderState(p);
        NetAdmission.Step(DateTime.UtcNow);
        Assert.Equal(ContentSync.AckDeferred, Assert.Single(Acks()).Result);
        ClientLinkDropsAndComesBack(p);
        _loop.OffTickClient = null;  // its world runs now: the client role is on its tick
        return (p, id);
    }

    [Fact]
    public void A_lost_state_that_comes_once_more_after_it_was_applied_is_not_applied_again()
    {
        // review of the KR-36MA fix: the state the client asked for again comes a second time after it applied it (a server
        // that answers twice, its retry, or the first send arriving late): applied once, its answer repeated, nothing else
        var (p, id) = HeldJoinWhoseLinkCameBack();
        for (var step = 0; step < 3 && ContentSync.AckedStateOf(p) is null; step++) BothRolesStep();
        Assert.Equal(id, ContentSync.AckedStateOf(p));
        var applies = _applies;
        Assert.True(applies > 0);
        var answers = Acks().Count(a => a.StateId == id && a.Result == 0);

        var parts = (ushort)ContentSync.Serving!.Value.Parts;
        ContentChannel.SendToServer(new ContentSync.ResendMsg(id, parts, Enumerable.Range(0, parts).Select(i => (ushort)i).ToList()));
        _loop.Pump();
        for (var step = 0; step < 3; step++) BothRolesStep();

        Assert.Equal(applies, _applies);  // not applied again
        Assert.Equal(answers + 1, Acks().Count(a => a.StateId == id && a.Result == 0));  // the same answer, once more
        Assert.Equal(id, ContentSync.AckedStateOf(p));
        Assert.Equal(ContentSyncState.Applied, ContentSync.Status.State);
        Assert.Null(RejectTo(Peer));
    }

    [Fact]
    public void A_server_that_ignores_the_lost_state_request_is_asked_once_and_the_client_waits_as_before()
    {
        // a server that does not answer the request (it takes no more for this state here; one serving another state ignores it
        // the same way): one request, no repeats at the client's later steps nor at its link's next drop
        var p = JoinHeldGame();
        SendPlaceholderState(p);
        NetAdmission.Step(DateTime.UtcNow);
        var deliveries = (System.Collections.IDictionary)typeof(ContentSync).GetField("Deliveries", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
        ((ContentSync.Delivery)deliveries[Peer]!).Requests = ContentSync.MaxResendRequests + 1;

        ClientLinkDropsAndComesBack(p);
        _loop.OffTickClient = null;
        for (var step = 0; step < 5; step++) BothRolesStep();
        ClientLinkDropsAndComesBack(p);
        for (var step = 0; step < 5; step++) BothRolesStep();

        Assert.Equal(1, ResendRequests());
        Assert.Null(ContentSync.AckedStateOf(p));  // as before the fix: the server still counts the deferral as the answer
        Assert.DoesNotContain(Acks(), a => a.Result == 0);
    }

    [Fact]
    public void A_server_before_resends_gets_no_request_after_a_link_came_back()
    {
        // a server before 0.2.0-dev.32.1 has no handler for message 2 and its WELCOME lacks kiln.content.resend: the client asks
        // it nothing and keeps nothing to ask a later connection
        HostAccess.Current = null;
        Network.SetHandshakeProperty(Resend, static () => "0");
        HostAccess.Current = Mod;
        var p = JoinHeldGame();
        SendPlaceholderState(p);
        NetAdmission.Step(DateTime.UtcNow);

        ClientLinkDropsAndComesBack(p);
        ClientLinkDropsAndComesBack(p);

        Assert.Equal(0, ResendRequests());
        Assert.Null(typeof(ContentSync).GetField("_lostState", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null));
        Assert.Null(ContentSync.AckedStateOf(p));
    }

    /// <summary>The client role's requests for parts (kiln:content message 2) so far.</summary>
    private int ResendRequests() => _loop.Sent.Count(s =>
    {
        if (s.To != NetNative.PeerServer || !Wire.TryHeader(s.Frame, out var t) || t != Wire.Type.Data) return false;
        var r = new NetReader(s.Frame.AsSpan(Wire.HeaderSize));
        return r.UInt16() == ContentChannel.ServerId && r.UInt16() == 2;
    });

    [Fact]
    public void A_held_game_without_kiln_content_says_so_at_once_instead_of_timing_out()
    {
        // review of dev29/statusblock-join: ClientTick answers this without registries, but no Kiln tick runs in a held
        // game: the player waited 25 s for "did not answer in time ... update Kiln", the hold's own text
        Swap(typeof(ContentSync), "_owner", 0UL);
        var p = JoinHeldGame();
        SendPlaceholderState(p);
        NetAdmission.Step(DateTime.UtcNow);

        Assert.DoesNotContain(Peer, _gate.Released);
        Assert.Contains("kiln.content", RejectTo(Peer));
    }

    // ---- content sync switched off (sendContent, acceptContent) and added buffs ----

    private const string OwnBuffs = "kiln.content.own-buffs";  // the handshake property: part of the wire contract

    /// <summary>What this game's kiln.gamedata lists for its own mods' buffs.</summary>
    private static string Own(string state = "registered", string owner = "essai", params Guid[] buffs) =>
        new JsonArray(buffs.Select(g => (JsonNode)new JsonObject
        {
            ["section"] = "buffs", ["guid"] = g.ToString(), ["name"] = "essai." + g.ToString("N")[..4], ["base"] = "x",
            ["owner"] = owner, ["mod"] = "essai", ["state"] = state,
        }).ToArray()).ToJsonString();

    /// <summary>The server's state with two buffs of a mod it has loaded (no placeholders).</summary>
    private uint SendModState(NetPeer p, string filler = "", Action? beforeItArrives = null) => SendPlaceholderState(p, doc =>
    {
        foreach (var add in doc["buffs"]!["add"]!.AsArray()) add!.AsObject().Remove("placeholder");
        if (filler.Length > 0) doc["@filler"] = filler;
    }, beforeItArrives);

    /// <summary>The held game was let in: its world runs, its registries load, Kiln's ticks run.</summary>
    private void WorldRuns()
    {
        _loop.OffTickClient = null;
        _ready = 1;
        typeof(ContentSync).GetMethod("ClientTick", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, null);
        _loop.Pump();
    }

    private static void WithSwitchOff(string which, Action a)
    {
        var s = SyncSettings.Current;
        var (send, accept, max) = (s.SendContent, s.AcceptContent, s.MaxContentKiB);
        try
        {
            if (which == "sendContent") s.SendContent = false;
            if (which == "acceptContent") s.AcceptContent = false;
            a();
        }
        finally { (s.SendContent, s.AcceptContent, s.MaxContentKiB) = (send, accept, max); }
    }

    [Theory]
    [InlineData("sendContent")]
    [InlineData("acceptContent")]
    public void A_game_with_the_servers_added_buffs_from_its_own_mods_joins_with_the_content_sync_switched_off(string off) => WithSwitchOff(off, () =>
    {
        _definitions = Own(buffs: [Rage, Hunt]);
        var p = JoinHeldGame();
        SendModState(p);
        NetAdmission.Step(DateTime.UtcNow);
        Assert.Null(RejectTo(Peer));
        Assert.Contains(Peer, _gate.Released);

        WorldRuns();
        Assert.Null(RejectTo(Peer));
        Assert.Equal(NetPeerState.Ready, p.State);
        Assert.Equal(0, _applies);  // the switch still holds: nothing of the server's was applied
    });

    /// <summary>What the client role told the server about its own mods' buffs (message 6), in order.</summary>
    private List<ContentSync.OwnBuffsMsg> Told()
    {
        var list = new List<ContentSync.OwnBuffsMsg>();
        foreach (var (to, frame) in _loop.Sent)
        {
            if (to != NetNative.PeerServer || !Wire.TryHeader(frame, out var t) || t != Wire.Type.Data) continue;
            var r = new NetReader(frame.AsSpan(Wire.HeaderSize));
            if (r.UInt16() != ContentChannel.ServerId || r.UInt16() != 6) continue;
            list.Add(ContentSync.OwnBuffsMsg.Decode(ref r));
        }
        return list;
    }

    private const string ServerSwitch = "This server does not send its mods' content (sendContent is off in the server's kiln/config/sync.json)",
        OwnSwitch = "Your game does not take a server's content (acceptContent is off in your kiln/config/sync.json)";

    [Theory]
    [InlineData("sendContent", ServerSwitch, "ask its owner to turn sendContent on.")]
    [InlineData("acceptContent", OwnSwitch, "turn acceptContent on.")]
    public void A_game_that_lacks_one_of_the_servers_added_buffs_is_refused_with_the_switch_and_what_to_do(string off, string says, string todo) => WithSwitchOff(off, () =>
    {
        _definitions = Own(buffs: [Rage]);
        var p = JoinHeldGame();
        SendModState(p);
        WorldRuns();
        var why = RejectTo(Peer);
        Assert.StartsWith(says, why);
        Assert.Contains("lacks 1 of the server's added buffs (essai.essai-traque)", why);
        Assert.EndsWith(todo, why);
    });

    [Theory]
    [InlineData("sendContent")]
    [InlineData("acceptContent")]
    public void Buffs_an_earlier_server_left_and_placeholders_are_not_this_games_own(string off) => WithSwitchOff(off, () =>
    {
        var left = JsonNode.Parse(Own(owner: "server sync", buffs: [Rage]))!.AsArray();
        var stand = JsonNode.Parse(Own(buffs: [Hunt]))!.AsArray()[0]!.DeepClone();
        stand["placeholder"] = true;
        left.Add(stand);
        _definitions = left.ToJsonString();
        var p = JoinHeldGame();
        SendModState(p);
        WorldRuns();
        Assert.Contains("lacks 2 of the server's added buffs", RejectTo(Peer));
    });

    [Theory]
    [InlineData("sendContent")]
    [InlineData("acceptContent")]
    public void More_buffs_of_its_own_refuse_nobody(string off) => WithSwitchOff(off, () =>
    {
        _definitions = Own(buffs: [Guid.NewGuid(), Hunt, Rage, Guid.NewGuid()]);
        var p = JoinHeldGame();
        SendModState(p);
        WorldRuns();
        Assert.Null(RejectTo(Peer));
        Assert.Equal(4, Assert.Single(Told()).Buffs.Count);
    });

    [Theory]
    [InlineData("sendContent", "1")]
    [InlineData("acceptContent", "1")]
    [InlineData("sendContent", "0")]
    [InlineData("acceptContent", "0")]
    public void Placeholders_of_a_removed_mods_buffs_refuse_nobody_with_the_sync_switched_off(string off, string tells) => WithSwitchOff(off, () =>
    {
        HostAccess.Current = null;
        Network.SetHandshakeProperty(OwnBuffs, () => tells);  // "0": a game (or a server) before the message
        HostAccess.Current = Mod;
        var p = JoinHeldGame();
        SendPlaceholderState(p);
        NetAdmission.Step(DateTime.UtcNow);
        Assert.Contains(Peer, _gate.Released);
        WorldRuns();
        Assert.Null(RejectTo(Peer));
    });

    [Theory]
    [InlineData("sendContent", ServerSwitch, "sendContent on")]
    [InlineData("acceptContent", OwnSwitch, "acceptContent on")]
    public void Without_the_property_the_answer_goes_at_once_as_before_and_the_refusal_names_the_switch(string off, string says, string todo) => WithSwitchOff(off, () =>
    {
        // Both roles share one process, so this is both mixed pairings: the client role answers as to an older server (at once, no
        // message 6, a refusal every server reads), and the server role gets exactly what an older game sends.
        HostAccess.Current = null;
        Network.SetHandshakeProperty(OwnBuffs, static () => "0");
        HostAccess.Current = Mod;
        _definitions = Own(buffs: [Rage, Hunt]);
        var p = JoinHeldGame();
        var id = SendModState(p);
        var ack = Assert.Single(Acks());
        Assert.Equal((id, (byte)3), (ack.StateId, ack.Result));
        Assert.Contains(off + " is off", ack.Detail);
        Assert.Contains("turn " + (off == "sendContent" ? "sendContent on" : "it on"), ack.Detail);  // what an older server shows the player
        Assert.Empty(Told());
        Assert.StartsWith(says, RejectTo(Peer));
        Assert.Contains("update Kiln on your game, or", RejectTo(Peer));
        Assert.Contains(todo, RejectTo(Peer));
    });

    [Fact]
    public void An_older_games_own_words_for_its_switch_are_understood()
    {
        const string old = "client: this game does not take a server's content (acceptContent is off in its kiln/config/sync.json)";  // 0.2.0-dev.33.42
        var p = Join();
        var id = SendModState(p);
        ContentChannel.SendToServer(new ContentSync.AckMsg(id, 3, 0, 0, 0, 0, old));
        _loop.Pump();
        Assert.StartsWith(OwnSwitch, RejectTo(Peer));
    }

    [Theory]
    [InlineData("sendContent")]
    [InlineData("acceptContent")]
    public void A_ready_registry_cannot_make_a_held_game_wait_for_a_tick(string off) => WithSwitchOff(off, () =>
    {
        _ready = 1;  // still visible at the next handshake, but Gameplay Ready is held and no tick can run
        _definitions = Own(buffs: [Rage, Hunt]);
        var p = JoinHeldGame();
        SendModState(p);
        NetAdmission.Step(DateTime.UtcNow);
        Assert.Contains(Peer, _gate.Released);
        Assert.Equal(ContentSync.AckDeferred, Assert.Single(Acks()).Result);
        WorldRuns();
        Assert.Equal(2, Assert.Single(Told()).Buffs.Count);
        Assert.Null(RejectTo(Peer));
    });

    [Theory]
    [InlineData("sendContent")]
    [InlineData("acceptContent")]
    public void A_new_state_does_not_restart_the_wait_for_the_same_registering_buffs(string off) => WithSwitchOff(off, () =>
    {
        var now = DateTime.UtcNow;
        Swap(typeof(ContentSync), "Clock", (Func<DateTime>)(() => now));
        _definitions = Own("waiting", buffs: [Rage, Hunt]);
        var p = JoinHeldGame();
        var first = SendModState(p);
        WorldRuns();
        Assert.Empty(Told());
        now += ContentSync.OwnBuffsWait;
        _registryGeneration++;
        var next = SendModState(p, "change");
        Assert.NotEqual(first, next);
        WorldRuns();
        Assert.Equal(next, Assert.Single(Told()).StateId);
        Assert.Contains("lacks 2", RejectTo(Peer));
    });

    [Theory]
    [InlineData("sendContent", 6)]
    [InlineData("acceptContent", 6)]
    [InlineData("sendContent", 1)]
    [InlineData("acceptContent", 1)]
    public void Losing_either_frame_of_a_deferred_answer_gets_a_retry(string off, int lost) => WithSwitchOff(off, () =>
    {
        var now = DateTime.UtcNow;
        Swap(typeof(ContentSync), "Clock", (Func<DateTime>)(() => now));
        _definitions = Own(buffs: [Hunt, Rage]);
        var p = JoinHeldGame();
        SendModState(p);
        NetAdmission.Step(now);
        _loop.LoseOnce = (ushort)lost;
        WorldRuns();
        Assert.Null(_loop.LoseOnce);
        Assert.Null(RejectTo(Peer));
        now += ContentSync.AnswerWaitHeld;
        BothRolesStep();
        Assert.True(Logged("plays without the server's content"));
        Assert.Equal(2, Told().Count);
        Assert.Null(RejectTo(Peer));
        now = now.AddMinutes(3);
        BothRolesStep();
        Assert.Equal(2, Told().Count);
        Assert.Null(RejectTo(Peer));
    });

    [Fact]
    public void A_new_server_gets_no_buff_list_or_answer_until_it_sends_its_own_state() => WithSwitchOff("sendContent", () =>
    {
        _definitions = Own(buffs: [Rage, Hunt]);
        SendModState(JoinHeldGame());
        LeaveBeforeTheWorldRan();
        var next = JoinHeldGame();
        WorldRuns();
        Assert.Empty(Told());
        Assert.Equal(ContentSync.AckDeferred, Assert.Single(Acks()).Result);
        SendModState(next);
        WorldRuns();
        Assert.Single(Told());
        Assert.Null(RejectTo(Peer));
    });

    [Fact]
    public void A_deferred_buff_check_does_not_wait_forever_for_a_world_that_never_loads() => WithSwitchOff("sendContent", () =>
    {
        var now = DateTime.UtcNow;
        Swap(typeof(ContentSync), "Clock", (Func<DateTime>)(() => now));
        var p = JoinHeldGame();
        SendModState(p);
        NetAdmission.Step(now);
        Assert.Contains(Peer, _gate.Released);
        for (var i = 0; i < 12; i++)
        {
            now += ContentSync.AnswerWaitHeld;
            SendModState(p);
        }
        Assert.Contains("added-buff check in time", RejectTo(Peer));
    });

    [Fact]
    public void A_buff_list_cannot_excuse_a_later_room_refusal()
    {
        var p = Join();
        var id = SendModState(p);
        ContentChannel.SendToServer(new ContentSync.OwnBuffsMsg(id, 1, [Rage, Hunt]));
        ContentChannel.SendToServer(new ContentSync.AckMsg(id, 3, 0, 0, 1, 0, "No room for these buffs."));
        _loop.Pump();
        Assert.Equal("No room for these buffs.", RejectTo(Peer));
    }

    [Theory]
    [InlineData(3, 0, 0)]
    [InlineData(1, 1, 15)]
    [InlineData(1, 0, 0)]
    [InlineData(1, 0, 4)]
    [InlineData(1, 0, 1, 42)]
    public void Own_buff_lists_require_a_known_reason_and_exact_length(int why, int count, int bytes, int value = 0)
    {
        var w = new NetWriter().UInt32(1).Byte((byte)why).VarUInt((ulong)count);
        if (count == 0 && (bytes != 0 || why != 1)) w.UInt32(1);
        for (var i = 0; i < bytes; i++) w.Byte((byte)value);
        Assert.Throws<NetFormatException>(() =>
        {
            var r = new NetReader(w.WrittenSpan);
            ContentSync.OwnBuffsMsg.Decode(ref r);
        });
    }

    [Fact]
    public void A_full_buff_room_and_transport_padding_fit_the_wire()
    {
        var w = new NetWriter();
        new ContentSync.OwnBuffsMsg(1, 0, Enumerable.Repeat(Rage, 4096).ToArray()).Encode(w);
        Assert.Equal(65547, w.Length);
        w.Byte(0).Byte(0).Byte(0);
        var r = new NetReader(w.WrittenSpan);
        Assert.Equal(4096, ContentSync.OwnBuffsMsg.Decode(ref r).Buffs.Count);
    }

    [Fact]
    public void An_unrelated_refusal_with_the_old_prefix_keeps_its_reason()
    {
        const string reason = "client: this game does not take a server's content because its buff room is full";
        var p = Join();
        var id = SendPlaceholderState(p);
        ContentChannel.SendToServer(new ContentSync.AckMsg(id, 3, 0, 0, 0, 0, reason));
        _loop.Pump();
        Assert.Equal(reason, RejectTo(Peer));
    }

    [Fact]
    public void Both_switches_off_names_both_settings() => WithSwitchOff("sendContent", () =>
    {
        SyncSettings.Current.AcceptContent = false;
        SendModState(JoinHeldGame());
        WorldRuns();
        Assert.Contains("sendContent", RejectTo(Peer));
        Assert.Contains("acceptContent", RejectTo(Peer));
    });

    [Fact]
    public void A_document_that_does_not_fit_in_the_part_count_cannot_be_fixed_with_maxContentKiB()
    {
        var e = new ContentSync.Export
        {
            StateId = 1, RawId = 2, Generation = 1, Changed = 0, Fields = 0, Parts = [],
            SendContent = true, NotSynced = "too big compressed", RawLength = 6000000, MaxKiB = 8192,
            Buffs = [new ContentSync.AddedBuff(Rage, "rage", false)],
        };
        var reason = ContentSync.NotTakenRefusal(e, new ContentSync.OwnBuffsMsg(1, 0, []), out _);
        Assert.Contains("parts", reason);
        Assert.DoesNotContain("raise maxContentKiB", reason);
    }

    [Theory]
    [InlineData("sendContent")]
    [InlineData("acceptContent")]
    public void Kept_buffs_refused_buffs_and_item_stand_ins_do_not_supply_active_buffs(string off) => WithSwitchOff(off, () =>
    {
        var defs = JsonNode.Parse(Own(buffs: [Rage, Hunt]))!.AsArray();
        defs[0]!["placeholder"] = true;
        defs[0]!["willSave"] = true;
        defs[1]!["state"] = "error";
        defs[1]!["error"] = "unknown base buff";
        var item = defs[0]!.DeepClone();
        item["section"] = "items";
        defs.Add(item);
        _definitions = defs.ToJsonString();
        SendModState(JoinHeldGame());
        WorldRuns();
        Assert.Empty(Assert.Single(Told()).Buffs);
        Assert.Contains("lacks 2", RejectTo(Peer));
    });

    [Fact]
    public void A_refused_definition_marked_orphaned_is_not_a_registered_buff() => WithSwitchOff("sendContent", () =>
    {
        var failed = JsonNode.Parse(Own("orphaned", buffs: [Rage, Hunt]))!.AsArray();
        foreach (var d in failed) d!["error"] = "unknown base buff";
        _definitions = failed.ToJsonString();
        SendModState(JoinHeldGame());
        WorldRuns();
        Assert.Empty(Assert.Single(Told()).Buffs);
        Assert.Contains("lacks 2", RejectTo(Peer));
    });

    [Fact]
    public void An_unreadable_registration_list_gives_a_final_answer() => WithSwitchOff("acceptContent", () =>
    {
        _definitions = "[";
        SendModState(JoinHeldGame());
        WorldRuns();
        Assert.Contains("could not read", RejectTo(Peer));
    });

    [Fact]
    public void A_list_over_the_channel_limit_explains_which_limit_to_raise() => WithSwitchOff("sendContent", () =>
    {
        _definitions = Own(buffs: Enumerable.Range(0, 70).Select(_ => Guid.NewGuid()).ToArray());
        var limit = typeof(NetChannel).GetField("<MaxMessageBytes>k__BackingField", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var previous = ContentChannel.MaxMessageBytes;
        try
        {
            limit.SetValue(ContentChannel, 1024);
            SendModState(JoinHeldGame());
            WorldRuns();
            Assert.Contains("maxMessageBytes", RejectTo(Peer));
        }
        finally { limit.SetValue(ContentChannel, previous); }
    });

    [Fact]
    public void A_buff_still_on_its_way_in_is_waited_for_a_bounded_time() => WithSwitchOff("sendContent", () =>
    {
        var now = DateTime.UtcNow;
        Swap(typeof(ContentSync), "Clock", (Func<DateTime>)(() => now));
        _definitions = Own("waiting", buffs: [Rage, Hunt]);
        var p = JoinHeldGame();
        SendModState(p);
        WorldRuns();
        Assert.Empty(Told());
        Assert.Null(RejectTo(Peer));
        _definitions = Own(buffs: [Rage, Hunt]);
        now = now.AddSeconds(1);
        WorldRuns();
        Assert.Equal(2, Assert.Single(Told()).Buffs.Count);
        Assert.Null(RejectTo(Peer));
    });

    [Fact]
    public void A_buff_that_never_registers_does_not_hold_the_answer_back() => WithSwitchOff("sendContent", () =>
    {
        var now = DateTime.UtcNow;
        Swap(typeof(ContentSync), "Clock", (Func<DateTime>)(() => now));
        _definitions = Own("waiting", buffs: [Rage, Hunt]);
        var p = JoinHeldGame();
        SendModState(p);
        WorldRuns();
        now += ContentSync.OwnBuffsWait;
        WorldRuns();
        Assert.Empty(Assert.Single(Told()).Buffs);
        Assert.StartsWith(ServerSwitch, RejectTo(Peer));
    });

    [Fact]
    public void The_answer_goes_once_and_again_only_for_other_buffs() => WithSwitchOff("sendContent", () =>
    {
        _definitions = Own(buffs: [Rage, Hunt]);
        var p = JoinHeldGame();
        SendModState(p);
        WorldRuns();
        WorldRuns();
        _registryGeneration++;  // this game's packs were applied again: the same buffs
        WorldRuns();
        Assert.Single(Told());
        Assert.Equal([ContentSync.AckDeferred, (byte)3], Acks().Select(a => a.Result));
        _registryGeneration++;
        _definitions = Own(buffs: [Rage, Hunt, Guid.NewGuid()]);
        WorldRuns();
        Assert.Equal(3, Told()[^1].Buffs.Count);
        Assert.Null(RejectTo(Peer));
    });

    [Theory]
    [InlineData(true, true, null)]
    [InlineData(true, false, "This server's content is too big to send (maxContentKiB in the server's kiln/config/sync.json)")]
    [InlineData(false, true, null)]
    [InlineData(false, false, "This server's content is over your game's limit (maxContentKiB in your kiln/config/sync.json)")]
    public void A_size_limit_refuses_only_a_game_that_lacks_the_buffs_too(bool serversLimit, bool has, string? says) => WithSwitchOff("", () =>
    {
        _definitions = Own(buffs: has ? [Rage, Hunt] : []);
        var p = JoinHeldGame();
        if (serversLimit) SyncSettings.Current.MaxContentKiB = 16;
        SendModState(p, new string('x', 20 * 1024), () => SyncSettings.Current.MaxContentKiB = 16);
        WorldRuns();
        Assert.Equal(0, _applies);
        Assert.Single(Told());
        if (says is null) Assert.Null(RejectTo(Peer));
        else Assert.StartsWith(says, RejectTo(Peer));
    });

    [Fact]
    public void A_player_who_has_the_servers_buffs_from_the_sync_stays_when_the_server_switches_it_off() => WithSwitchOff("", () =>
    {
        _ready = 1;
        var p = Join();
        _definitions = Own(owner: "server sync", buffs: [Rage, Hunt]);  // what applying the state registers in this game
        SendModState(p);
        BothRolesStep();
        Assert.Equal(ContentSyncState.Applied, ContentSync.Status.State);
        SyncSettings.Current.SendContent = false;
        BothRolesStep();
        Assert.Equal(2, Assert.Single(Told()).Buffs.Count);
        Assert.Null(RejectTo(Peer));
        Assert.Equal(NetPeerState.Ready, p.State);
    });

    [Fact]
    public void A_failed_apply_is_still_refused_with_its_own_reason_after_the_buffs_were_told()
    {
        _definitions = Own(buffs: [Rage, Hunt]);
        var p = Join();
        var id = SendModState(p);
        ContentChannel.SendToServer(new ContentSync.OwnBuffsMsg(id, 1, [Rage, Hunt]));
        ContentChannel.SendToServer(new ContentSync.AckMsg(id, 1, 0, 0, 1, 0, "client: definition essai.essai-rage: refused"));
        _loop.Pump();
        Assert.Equal("client: definition essai.essai-rage: refused", RejectTo(Peer));
    }

    [Fact]
    public void The_own_buffs_message_reads_back_and_a_count_over_the_room_is_refused()
    {
        var w = new NetWriter();
        new ContentSync.OwnBuffsMsg(7, 1, [Rage, Hunt]).Encode(w);
        var r = new NetReader(w.WrittenSpan);
        var back = ContentSync.OwnBuffsMsg.Decode(ref r);
        Assert.Equal((7u, (byte)1), (back.StateId, back.Why));
        Assert.Equal([Rage, Hunt], back.Buffs);
        var over = new NetWriter();
        over.UInt32(7).Byte(1).VarUInt(ContentSync.OwnBuffsMsg.MaxBuffs + 1);
        Assert.Throws<NetFormatException>(() =>
        {
            var o = new NetReader(over.WrittenSpan);
            ContentSync.OwnBuffsMsg.Decode(ref o);
        });
    }

    [Fact]
    public void An_older_clients_program_refresh_error_on_a_joined_game_does_not_refuse_it()
    {
        // review of dev29/statusblock-join: a Kiln client before 0.2.0-dev.30 still reports kiln.abilities'
        // WRONG_THREAD for a state with programs (a StatusBlock's) although it applied it whole. The fixed server is not
        // to refuse it for that (at the join, or at a hot load with the player in).
        HostAccess.Current = null;
        Network.SetHandshakeProperty(HeldAnswer, static () => "0");
        HostAccess.Current = Mod;
        var p = Join();
        NetAdmission.Step(DateTime.UtcNow);
        var id = SendPlaceholderState(p);
        ContentChannel.SendToServer(new ContentSync.AckMsg(id, 1, 2, 0, 1, 3, "kiln.abilities did not register the programs (4)"));
        _loop.Pump();
        Assert.Null(RejectTo(Peer));

        // any other error besides it is a failure, as before
        ContentChannel.SendToServer(new ContentSync.AckMsg(id, 1, 2, 0, 2, 3, "kiln.abilities did not register the programs (4); definition essai.essai-rage: refused"));
        _loop.Pump();
        Assert.Equal("kiln.abilities did not register the programs (4); definition essai.essai-rage: refused", RejectTo(Peer));
    }

    // The first part of a two-part move, as exported by gd_export.
    private const string Combo = "8ed80490-d28b-4118-935a-dedd55d2dd4a";
    private static string ComboError(int i) => $"sequences Move#1: events: no ApplyImpulseEvent #{i} (0 of that type)";
    private static void ChangeCombo(JsonObject doc)
    {
        var values = new JsonObject { ["@name"] = "Move", ["@parts"] = 2 };
        for (var i = 0; i < 10; i++) values[$"events[ApplyImpulseEvent#{i}].time"] = i;
        doc["sequences"] = new JsonObject { [Combo] = values };
        doc["@fields"] = 10;
    }

    [Theory]
    [InlineData("1", false)]
    [InlineData("0", false)]
    [InlineData("0", true)]
    public void A_game_can_ack_the_exact_part_with_or_without_the_old_program_message(string heldAnswer, bool programs)
    {
        HostAccess.Current = null;
        Network.SetHandshakeProperty(HeldAnswer, () => heldAnswer);
        HostAccess.Current = Mod;
        var p = Join();
        NetAdmission.Step(DateTime.UtcNow);
        var id = SendPlaceholderState(p, ChangeCombo);
        var state = (ContentSync.Export)typeof(ContentSync).GetField("_export", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
        var raw = ContentSync.Decompress(state.Parts.SelectMany(b => b).ToArray(), state.RawLength);
        Assert.Equal(id, ContentSync.Fnv(raw));
        var doc = JsonNode.Parse(raw)!.AsObject();
        Assert.Empty(doc["sequences"]![Combo]!["@where"]!["length"]!.AsArray());
        Assert.Equal(9, (int)doc["sequences"]![Combo + "#0"]!["events[ApplyImpulseEvent#9].time"]!);
        Assert.Equal(2, doc["buffs"]!["add"]!.AsArray().Count);
        Assert.Equal(0, ContentSync.AddResets(doc, JsonNode.Parse(_registryExport!)!.AsObject()));
        ContentChannel.SendToServer(ContentSync.MakeApplyAck(id, ContentNative.Ok, 10, 0,
            programs ? [ContentSync.OlderClientProgramRefresh] : [], 3));
        _loop.Pump();
        Assert.Null(RejectTo(Peer));
        Assert.Equal(id, ContentSync.AckedStateOf(p));
    }

    [Theory]
    [InlineData("1", false)]
    [InlineData("0", false)]
    [InlineData("0", true)]
    public void A_full_report_can_hide_a_failed_write_even_with_the_right_count_and_four_examples(string heldAnswer, bool programs)
    {
        HostAccess.Current = null;
        Network.SetHandshakeProperty(HeldAnswer, () => heldAnswer);
        HostAccess.Current = Mod;
        var p = Join();
        NetAdmission.Step(DateTime.UtcNow);
        var id = SendPlaceholderState(p, ChangeCombo);
        // apply_result_json takes eight from this apply, before MakeApplyAck takes four. A final store_flush failure
        // follows the sequence errors, and even the number of fields applied was counted before that write.
        var failures = Enumerable.Range(0, 10).Select(ComboError).Append("writing: buff field could not be written").Take(8).ToList();
        if (programs) failures.Insert(0, ContentSync.OlderClientProgramRefresh);
        var answer = ContentSync.MakeApplyAck(id, ContentNative.Ok, 40, 0, failures, 3);
        ContentChannel.SendToServer(answer);
        _loop.Pump();
        Assert.Equal(answer.Detail, RejectTo(Peer));
        Assert.Null(ContentSync.AckedStateOf(p));
    }

    [Fact]
    public void An_older_game_that_reports_another_error_among_a_sequences_known_ones_is_refused()
    {
        var p = Join();
        NetAdmission.Step(DateTime.UtcNow);
        var id = SendPlaceholderState(p, ChangeCombo);
        var shown = $"{ComboError(0)}; items 0x00000111: no field \"x\"; {ComboError(1)}; {ComboError(2)}";
        ContentChannel.SendToServer(new ContentSync.AckMsg(id, 1, 40, 0, 8, 3, shown));
        _loop.Pump();
        Assert.Equal(shown, RejectTo(Peer));
    }

    [Fact]
    public void The_placeholders_of_a_removed_mods_buffs_keep_the_servers_added_buff_check_on()
    {
        _reserved = 0;
        Assert.False(ContentSync.RequiresBuffAdmission());
        _reserved = 2;  // the removed mod's placeholders
        Assert.True(ContentSync.RequiresBuffAdmission());
    }

    // ---- kiln#438: entities of templates only Kiln has, and a client that is still loading ----

    private DateTime _now = DateTime.UtcNow;  // what the wait for a content answer is measured with

    /// <summary>A server with one template only Kiln has, and a client whose entities of it wait for its content answer. Its
    /// world does not run yet, so it can only defer.</summary>
    private NetPeer JoinWithKilnTemplate()
    {
        _gate.KilnTemplates = 1;
        NetEngine.DefinitionsClock = () => _now;
        var p = Join();
        Assert.False(p.Cleared);
        Assert.NotNull(p.DefinitionsSince);
        return p;
    }

    /// <summary><paramref name="seconds"/> later, Kiln.Network's check of its peers.</summary>
    private void Later(double seconds)
    {
        _now = _now.AddSeconds(seconds);
        typeof(NetEngine).GetMethod("ServerTick", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, [new TickInfo()]);
    }

    /// <summary>The client's final answer to a state: 0 applied, 1 failed, 3 refused.</summary>
    private void FinalAnswer(uint state, byte result)
    {
        ContentChannel.SendToServer(new ContentSync.AckMsg(state, result, result == 0 ? 1u : 0, 0, result == 0 ? 0u : 1, 3, result == 0 ? "" : "client: no"));
        _loop.Pump();
    }

    private bool Logged(string text)
    {
        lock (Backend.Lines) return Backend.Lines.Any(l => l.Contains(text, StringComparison.Ordinal));
    }

    [Fact]
    public void A_deferred_client_is_still_held_after_the_short_wait_and_its_final_answer_releases_it()
    {
        var p = JoinWithKilnTemplate();
        var id = SendPlaceholderState(p);
        Assert.Equal(ContentSync.AckDeferred, Assert.Single(Acks()).Result);

        Later(6);  // past definitionsWaitSeconds: before kiln#438 the entities went out here
        Assert.False(p.Cleared);
        Assert.NotNull(p.DefinitionsSince);

        FinalAnswer(id, 0);
        Assert.True(p.Cleared);
        Assert.Null(p.DefinitionsSince);
        Assert.Null(p.DefinitionsDeferred);
        Assert.True(Logged("(0x81): has the server's definitions after 6000 ms (it was still loading at first)"));

        // a template added afterwards: the short wait again, nothing left of the deferral
        _gate.KilnTemplates = 2;
        Later(0);
        Assert.NotNull(p.DefinitionsSince);
        Assert.Null(p.DefinitionsDeferred);
        Later(5);
        Assert.Null(p.DefinitionsSince);
        Assert.Equal(2u, p.ClearedTemplates);
    }

    [Theory]
    [InlineData((byte)1)]  // failed
    [InlineData((byte)3)]  // refused
    public void A_deferred_client_whose_game_then_fails_or_refuses_and_stays_waits_no_longer(byte result)
    {
        _reserved = 0;  // no added buffs: the server refuses nobody for them
        var p = JoinWithKilnTemplate();
        var id = SendPlaceholderState(p);
        Later(6);
        Assert.False(p.Cleared);

        FinalAnswer(id, result);
        Later(0);  // the next check: its 5 s are over
        Assert.True(p.Cleared);
        Assert.Null(p.DefinitionsSince);
        Assert.Null(p.DefinitionsDeferred);
        Assert.Equal(NetPeerState.Ready, p.State);
        Assert.Null(RejectTo(Peer));
    }

    [Theory]
    [InlineData((byte)1, true)]
    [InlineData((byte)3, true)]
    [InlineData((byte)1, false)]
    [InlineData((byte)3, false)]  // a game that takes no server content says so while it still loads: its own mods' values are not in yet
    public void A_failed_or_refused_state_never_ends_the_short_wait_early(byte result, bool deferredFirst)
    {
        _reserved = 0;
        if (!deferredFirst)
        {
            HostAccess.Current = null;
            Network.SetHandshakeProperty(HeldAnswer, static () => "0");
            HostAccess.Current = Mod;
        }
        var p = JoinWithKilnTemplate();
        var id = SendPlaceholderState(p);
        Assert.Equal(deferredFirst, p.DefinitionsDeferred != null);
        Later(1);
        FinalAnswer(id, result);
        Later(3.9);
        Assert.False(p.Cleared);  // as before kiln#438
        Later(0.1);
        Assert.True(p.Cleared);
        Assert.Null(RejectTo(Peer));
    }

    [Fact]
    public void The_wait_is_measured_with_a_clock_that_only_runs_forward()
    {
        Assert.Equal((Func<DateTime>)NetEngine.SteadyNow, NetEngine.DefinitionsClock);
        var a = NetEngine.SteadyNow();
        Thread.Sleep(20);
        Assert.InRange((NetEngine.SteadyNow() - a).TotalMilliseconds, 15, 10_000);
    }

    [Fact]
    public void A_client_whose_state_is_never_answered_is_released_after_definitionsWaitSeconds_as_before()
    {
        var p = JoinWithKilnTemplate();  // no state reaches it: no answer
        Later(4.9);
        Assert.False(p.Cleared);
        Later(0.1);
        Assert.True(p.Cleared);
        Assert.True(Logged("(0x81): no content ack in 5 s: sending its Kiln-only entities anyway"));
    }

    [Fact]
    public void An_older_client_that_never_defers_is_released_after_definitionsWaitSeconds_as_before()
    {
        HostAccess.Current = null;
        Network.SetHandshakeProperty(HeldAnswer, static () => "0");
        HostAccess.Current = Mod;
        var p = JoinWithKilnTemplate();
        SendPlaceholderState(p);
        Assert.Empty(Acks());
        Later(5);
        Assert.True(p.Cleared);
        Assert.True(Logged("(0x81): no content ack in 5 s"));
    }

    [Fact]
    public void A_client_that_defers_and_never_confirms_is_released_after_the_long_wait_with_a_warning_that_says_so()
    {
        var p = JoinWithKilnTemplate();
        SendPlaceholderState(p);
        Later(119);
        Assert.False(p.Cleared);
        Later(1);
        Assert.True(p.Cleared);
        Assert.Null(p.DefinitionsDeferred);
        Assert.True(Logged("(0x81): its game said it was still loading and never confirmed the server's content in the 120 s since"));
    }

    [Fact]
    public void A_newer_state_deferred_while_the_game_still_loads_neither_ends_the_long_wait_early_nor_starts_it_again()
    {
        var p = JoinWithKilnTemplate();
        var first = SendPlaceholderState(p);
        Later(60);

        _registryExport = "{\"format\":1,\"@fields\":1,\"items\":{\"0x00000111\":{\"maxStackSize\":90}}}";
        ++_registryGeneration;
        _ready = 1;  // for the server's export only
        typeof(ContentSync).GetMethod("ServerTick", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, [25UL]);
        _ready = 0;
        _loop.Pump();
        var second = ContentSync.Serving!.Value.StateId;
        Assert.NotEqual(first, second);
        Assert.Equal([first, second], Acks().Where(a => a.Result == ContentSync.AckDeferred).Select(a => a.StateId));

        Later(6);
        Assert.False(p.Cleared);
        Later(53);  // 119 s after the first deferral
        Assert.False(p.Cleared);
        Later(1);
        Assert.True(p.Cleared);
    }

    [Fact]
    public void A_deferral_that_comes_after_the_short_wait_ran_out_starts_no_new_wait()
    {
        var p = JoinWithKilnTemplate();
        Later(5);
        Assert.True(p.Cleared);
        SendPlaceholderState(p);
        Assert.Equal(ContentSync.AckDeferred, Assert.Single(Acks()).Result);
        Assert.Null(p.DefinitionsSince);
        Assert.Null(p.DefinitionsDeferred);
    }

    [Fact]
    public void A_rejoin_starts_with_the_short_wait_again()
    {
        var p = JoinWithKilnTemplate();
        SendPlaceholderState(p);
        Assert.NotNull(p.DefinitionsDeferred);
        NetEngine.OnPeer(NetNative.PeerServer, false);
        NetEngine.OnPeer(Peer, false);

        var again = JoinWithKilnTemplate();
        Assert.NotSame(p, again);
        Assert.Null(again.DefinitionsDeferred);
        Later(5);  // nothing answered on this connection
        Assert.True(again.Cleared);
    }
}
