// SPDX-License-Identifier: MIT
// Kiln.Gate's actions framework (lane G10) over fakes of kiln.gate and kiln.gate.actions: GateArgs' JSON, GateActions.Of/Act
// (an ACTION write with its arguments), the catalog parsed from kiln.gate.actions' JSON, receipts and records, and the
// kiln_gate_actions.h table layout.
using System.Runtime.CompilerServices;
using Kiln;
using Xunit;

// Gate's backends are static: the test classes of this assembly run one after another
[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace Kiln.GateTests;

internal sealed class FakeActions : IGateActionsBackend
{
    public string Catalog = "[]";
    public readonly Dictionary<ulong, string> Receipts = [];
    public string Records = "{\"actions\":[],\"recent\":[]}";

    public int CatalogJson(out string json)
    {
        json = Catalog;
        return 0;
    }

    public int ReceiptJson(ulong ticket, out string json)
    {
        if (Receipts.TryGetValue(ticket, out var r))
        {
            json = r;
            return 0;
        }
        json = "";
        return 3;  // KILN_ERR_NOT_FOUND
    }

    public int RecordsJson(out string json)
    {
        json = Records;
        return 0;
    }
}

public sealed class GateActionsTests : IDisposable
{
    private readonly FakeGate _gate = new();
    private readonly FakeActions _actions = new();

    // what kiln.gate.actions' catalog_json gives (gate_actions_test.cpp checks the native side writes this form)
    private const string Catalog = """
        [{"action":"creatureState.damage","ref":"creatureState[<entity>].damage","field":41,"key":"entity","side":"server",
          "world":"server","pending":false,"receipt":{"health":"int"},"arguments":{
            "amount":{"type":"number","required":true,"min":0,"max":1000000,"doc":"health points"},
            "kind":{"type":"enum","required":false,"values":["fire","frost"]}},"doc":"Damages the creature."},
         {"action":"worldState.spawn","ref":"worldState[<world>].spawn","field":77,"key":"world","side":"server","world":"server",
          "pending":true,"receipt":{"entity":"key"},"state":"unproven","reason":"gate:unproven: no lab proof of spawn",
          "arguments":{"template":{"type":"id","required":true},"at":{"type":"vec3","required":false}},"doc":"Spawns."}]
        """;

    public GateActionsTests()
    {
        Gate.SetBackend(_gate);
        Gate.TestOwner = 0x777;
        GateActions.SetBackend(_actions);
        _actions.Catalog = Catalog;
    }

    public void Dispose()
    {
        Gate.SetBackend(null);
        Gate.TestOwner = null;
        GateActions.SetBackend(null);
    }

    [Fact]
    public void ArgsAreOneJsonObject()
    {
        var a = new GateArgs().Set("amount", 25.5).Set("count", 3).Set("silent", true).Set("why", "a \"quoted\" line")
            .Set("target", GateKey.Of(new EntityRef(new EntityId(4711), 3))).Set("at", 1, 2.5, -3).SetJson("extra", "{\"x\":[1,2]}")
            .Set("skip", (string?)null);
        Assert.Equal("{\"amount\":25.5,\"count\":3,\"silent\":true,\"why\":\"a \\u0022quoted\\u0022 line\",\"target\":\"e:4711.3\"," +
                     "\"at\":[1,2.5,-3],\"extra\":{\"x\":[1,2]}}", a.ToString());
        Assert.Equal("{\"amount\":2}", new GateArgs().Set("amount", 1).Set("amount", 2).ToString());  // a name once: the last wins
        Assert.Throws<ArgumentException>(() => new GateArgs().Set("amount", double.NaN));
        Assert.Throws<ArgumentException>(() => new GateArgs().SetJson("x", "{nope"));
        Assert.Equal("{}", new GateArgs().ToString());
    }

    [Fact]
    public void ActQueuesAnActionWriteWithItsArguments()
    {
        var key = GateKey.Of(new EntityRef(new EntityId(4711), 3));
        var t = GateActions.Act("creatureState", key, "damage", new GateArgs().Set("amount", 25));
        Assert.True(t.Ok);
        var w = _gate.Writes[^1];
        Assert.Equal(GateNative.Action, w.Kind);
        Assert.Equal("creatureState[e:4711.3].damage", w.Ref);
        Assert.Equal("{\"amount\":25}", w.Json);
        Assert.Equal(0x777ul, _gate.LastOwner);
        Assert.Equal("worldState[world].spawn", GateActions.Of("worldState", GateKey.World, "spawn").Ref);
        Assert.Equal("{}", GateActions.Of("worldState", GateKey.World, "spawn").Arguments);
        Assert.Throws<ArgumentException>(() => GateActions.Of("creatureState", key, "a.b"));
        Assert.Throws<ArgumentException>(() => GateActions.Of("", key, "damage"));
    }

    [Fact]
    public void TheCatalogIsReadFromKilnGateActions()
    {
        var all = GateActions.Catalog();
        Assert.Equal(2, all.Count);
        var d = GateActions.Find("creatureState.damage")!;
        Assert.Equal("creatureState", d.Registry);
        Assert.Equal("damage", d.Action);
        Assert.Equal(GateKeyKind.Entity, d.Key);
        Assert.False(d.Pending);
        Assert.Equal("{\"health\":\"int\"}", d.Receipt);
        Assert.Equal(2, d.Arguments.Count);
        Assert.Equal(new[] { "amount", "kind" }, d.Arguments.Select(a => a.Name));
        Assert.Equal(GateArgType.Number, d.Arguments[0].Type);
        Assert.True(d.Arguments[0].Required);
        Assert.Equal(0, d.Arguments[0].Min);
        Assert.Equal(1000000, d.Arguments[0].Max);
        Assert.Equal("health points", d.Arguments[0].Doc);
        Assert.Equal(GateArgType.Enum, d.Arguments[1].Type);
        Assert.Equal(new[] { "fire", "frost" }, d.Arguments[1].Values);
        Assert.Equal("creatureState[e:5].damage", d.RefOf(GateKey.Of(new EntityId(5))));
        var s = GateActions.Find("worldState.spawn")!;
        Assert.True(s.Pending);
        // review of G10: the catalog says which actions this build refuses, and why (a catalog without the state: proven)
        Assert.True(d.Proven);
        Assert.Null(d.Reason);
        Assert.Equal(("unproven", false, "gate:unproven: no lab proof of spawn"), (s.State, s.Proven, s.Reason));
        Assert.Equal(GateKeyKind.World, s.Key);
        Assert.Equal(GateArgType.Vec3, s.Arguments.Single(a => a.Name == "at").Type);
        Assert.Null(GateActions.Find("creatureState.nothing"));
        _actions.Catalog = "not json";
        Assert.Empty(GateActions.Catalog());
        GateActions.SetBackend(null);
        // a Kiln without kiln.gate.actions: an empty catalog, no receipt, empty records (Services finds no table in a test)
        Assert.Empty(GateActions.Catalog());
        Assert.Equal("{\"actions\":[],\"recent\":[]}", GateActions.Records());
    }

    [Fact]
    public async Task ReceiptsAndRecords()
    {
        var t = GateActions.Act("worldState", GateKey.World, "spawn", new GateArgs().Set("template", "game:wolf"));
        Assert.Null(GateActions.Receipt(t));  // not run yet
        _gate.Results[t.Ticket] = new GateResult(GateOutcome.Applied, t.Ticket, 9, default, default, "");
        _actions.Receipts[t.Ticket] = "{\"entity\":\"e:9120.1\"}";
        Assert.Equal("{\"entity\":\"e:9120.1\"}", GateActions.Receipt(t));
        var r = await t.ResultWithReceipt();
        Assert.True(r.Ok);
        Assert.Null(r.Reason);
        Assert.Equal("e:9120.1", r.Get("entity"));
        Assert.Null(r.Get("missing"));
        // a range refusal has no receipt, and says why
        var bad = GateActions.Act("creatureState", GateKey.Of(new EntityId(1)), "damage", new GateArgs().Set("amount", -1));
        _gate.Results[bad.Ticket] = new GateResult(GateOutcome.Refused, bad.Ticket, 9, default, default, "gate:range: damage: \"amount\" is number in [0, 1000000]");
        var rb = await bad.ResultWithReceipt();
        Assert.False(rb.Ok);
        Assert.StartsWith("gate:range:", rb.Reason);
        Assert.Null(rb.Receipt);
        _actions.Records = "{\"actions\":[{\"action\":\"worldState.spawn\",\"who\":\"m\",\"calls\":1}],\"recent\":[]}";
        Assert.Contains("\"worldState.spawn\"", GateActions.Records());
    }

    [Fact]
    public async Task RefusedMarkerDeliveryKeepsTheStoredReceiptForItsTicket()
    {
        var player = GateKey.Of(new EntityRef(new EntityId(100), 1729382274090139675));
        var send = PlayerMarkers.SendMarker(player, "camp", System.Numerics.Vector3.Zero, "Camp", surfaces: 2);
        var t = Gate.Act(send);
        Assert.True(t.Ok);
        Assert.Equal(0x777ul, _gate.LastOwner);
        Assert.Equal("playerMarkers[e:100.1729382274090139675].send", Assert.Single(_gate.Writes).Ref);
        var waiting = t.ResultWithReceipt();
        GateNotices.Deliver(new GateResult(GateOutcome.Pending, t.Ticket, 7, default, default, ""));
        Assert.False(waiting.IsCompleted);
        Assert.Null(GateActions.Receipt(t));
        var other = Gate.Act(send);
        _actions.Receipts[other.Ticket] = """{"delivery":"accepted"}""";
        GateNotices.Deliver(new GateResult(GateOutcome.Applied, other.Ticket, 8, default, default, ""));
        Assert.False(waiting.IsCompleted);

        const string receipt = """{"committed":true,"affected":1,"queued":0,"refused":1,"delivery":"notReady"}""";
        const string reason = "gate:refused: stored, not delivered (unsend or clear removes it)";
        _actions.Receipts[t.Ticket] = receipt;
        GateNotices.Deliver(new GateResult(GateOutcome.Refused, t.Ticket, 9, default, default, reason));
        var r = await waiting;
        Assert.False(r.Ok);
        Assert.Equal(GateOutcome.Refused, r.Result.Outcome);
        Assert.Equal(t.Ticket, r.Result.Ticket);
        Assert.Equal(reason, r.Reason);
        Assert.Equal(receipt, r.Receipt);
        Assert.Equal("true", r.Get("committed"));
        Assert.Equal("notReady", r.Get("delivery"));
        Assert.Equal(receipt, GateActions.Receipt(t));

        Gate.TestOwner = 0;
        _actions.Receipts[0] = receipt;  // no ticket must never look up a receipt
        var immediate = await Gate.Act(send).ResultWithReceipt();
        Assert.False(immediate.Ok);
        Assert.StartsWith("gate:revoked:", immediate.Reason);
        Assert.Null(immediate.Receipt);
    }

    [Fact]
    public void FrameStateFieldsAndTeleport()
    {
        Assert.Equal("frame[e:12].transform.scale.x", FrameState.Transform.Scale.X.RefOf(GateKey.Of(new EntityId(12))));
        Assert.Equal(GateSpace.Frame, FrameState.Transform.Position.Y.Space);
        Assert.Equal("frame[world].programSlots", FrameState.ProgramSlots.RefOf(FrameState.World));
        // the binder's descriptor (gate_frame.h): "ai.target" of the frame kind, an entity id field
        Assert.Equal("frame[e:12].ai.target", FrameState.Ai.Target.RefOf(GateKey.Of(new EntityId(12))));
        Assert.Equal(GateSpace.Frame, FrameState.Ai.Target.Space);
        Assert.IsType<GateField<EntityId>>(FrameState.Ai.Target);
        var t = FrameState.Teleport(GateKey.Of(new EntityId(7)), new System.Numerics.Vector3(1, 2.5f, 3), faceYaw: 90);
        Assert.Equal("frame[e:7].teleport", t.Ref);
        Assert.Equal("{\"to\":[1,2.5,3],\"findGround\":true,\"yaw\":90}", t.Arguments);
        Assert.Equal("{\"spawnPoint\":\"e:9\"}", FrameState.TeleportToSpawnPoint(GateKey.Of(new EntityId(7)), new EntityId(9)).Arguments);
    }

    [Fact]
    public void KeyOnlyBuildersKeepTheirCallShapesAndWireNames()
    {
        // An overload can leave direct calls and typed delegates intact while breaking var f = LocalAudio.Voiceover.
        var voiceover = LocalAudio.Voiceover;
        var narrate = LocalAudio.Narrate;
        var set = LocalMarkers.Set;
        var input = LocalPlayer.Input;
        var send = PlayerMarkers.Send;
        var provider = LocalUi.Provider;
        var gemForge = LocalUi.GemForge;

        var world = GateKey.World;
        var player = GateKey.Of(new EntityId(7));
        Check("localAudio[world].voiceover", world, LocalAudio.Voiceover(key: world), voiceover, LocalAudio.Voiceover);
        Check("localAudio[world].narrate", world, LocalAudio.Narrate(key: world), narrate, LocalAudio.Narrate);
        Check("localMarkers[world].set", world, LocalMarkers.Set(key: world), set, LocalMarkers.Set);
        Check("localPlayer[world].input", world, LocalPlayer.Input(key: world), input, LocalPlayer.Input);
        Check("playerMarkers[e:7].send", player, PlayerMarkers.Send(key: player), send, PlayerMarkers.Send);
        Check("localUi[world].provider", world, LocalUi.Provider(key: world), provider, LocalUi.Provider);
        Check("localUi[world].gemForge", world, LocalUi.GemForge(key: world), gemForge, LocalUi.GemForge);

        static void Check(string path, GateKey key, GateAction direct, Func<GateKey, GateAction> inferred, Func<GateKey, GateAction> typed)
        {
            Assert.Equal(new GateAction(path, "{}"), direct);
            Assert.Equal(direct, inferred(key));
            Assert.Equal(direct, typed(key));
        }
    }

    [Fact]
    public void TypedMediaBuildersCarryTheArgumentsBesideTheKeyOnlyOnes()
    {
        // v1-gate-media: the arguments go through builders of other names (csBuilder), so the key-only builders above keep
        // their one signature and their {}. Required parameters first, then the optional ones in the schema's order; an
        // optional one left null is left out of the request, while zero, false and "" are values.
        var world = GateKey.World;
        var player = GateKey.Of(new EntityId(7));
        const string line = "00112233-4455-6677-8899-aabbccddeeff";
        Assert.Equal(new GateAction("localAudio[world].voiceover", $$"""{"line":"{{line}}"}"""), LocalAudio.PlayVoiceover(world, line));
        Assert.Equal(new GateAction("localAudio[world].voiceover", $$"""{"line":"{{line}}","speaker":77,"at":[1,2.5,3]}"""),
            LocalAudio.PlayVoiceover(world, line, speaker: 77, at: new System.Numerics.Vector3(1, 2.5f, 3)));
        Assert.Equal(new GateAction("localAudio[world].voiceover", $$"""{"line":"{{line}}","speaker":0,"at":[0,0,0]}"""),
            LocalAudio.PlayVoiceover(world, line, speaker: 0, at: System.Numerics.Vector3.Zero));
        Assert.Equal(new GateAction("localAudio[world].narrate", $$"""{"line":"{{line}}","descriptionLoca":9}"""),
            LocalAudio.NarrateVoiceover(world, line, descriptionLoca: 9));
        Assert.Equal(new GateAction("localMarkers[world].set", """{"key":"camp","position":[1,2,3],"text":"Camp"}"""),
            LocalMarkers.SetMarker(world, "camp", new System.Numerics.Vector3(1, 2, 3), "Camp"));
        Assert.Equal(new GateAction("localMarkers[world].set",
                """{"key":"boss","position":[1,2,3],"text":"Boss","icon":"type:0000002a","surfaces":6,"priority":-7,"textStyle":"bossName","bar":0.25}"""),
            LocalMarkers.SetMarker(world, "boss", new System.Numerics.Vector3(1, 2, 3), "Boss", icon: "type:0000002a", surfaces: 6, priority: -7,
                textStyle: "bossName", bar: 0.25));
        Assert.Equal(new GateAction("playerMarkers[e:7].send",
                """{"key":"camp","position":[1,2,3],"text":"","surfaces":2,"showIcon":false,"showDistance":true,"bar":0,"shape":"none"}"""),
            PlayerMarkers.SendMarker(player, "camp", new System.Numerics.Vector3(1, 2, 3), "", surfaces: 2, showIcon: false, showDistance: true, bar: 0,
                shape: "none"));

        // each is a method group of its own: the key-only one still infers, the typed one binds to its own delegate
        var voiceover = LocalAudio.Voiceover;
        Func<GateKey, string, long?, System.Numerics.Vector3?, GateAction> play = LocalAudio.PlayVoiceover;
        Func<GateKey, string, long?, long?, GateAction> narrate = LocalAudio.NarrateVoiceover;
        Assert.Equal(new GateAction("localAudio[world].voiceover", "{}"), voiceover(world));
        Assert.Equal(LocalAudio.PlayVoiceover(world, line), play(world, line, null, null));
        Assert.Equal(LocalAudio.NarrateVoiceover(world, line), narrate(world, line, null, null));
        Assert.Throws<ArgumentException>(() => LocalMarkers.SetMarker(world, "k", new System.Numerics.Vector3(float.NaN, 0, 0), "x"));
    }

    [Fact]
    public unsafe void TheTableLayoutIsKilnGateActionsH()
    {
        // kiln_gate_actions.h: KilnGateActionsApi is 40 bytes, members at 8, 16, 24, 32
        Assert.Equal(40, sizeof(GateActionsNative.Api));
        GateActionsNative.Api a = default;
        var b = (byte*)&a;
        Assert.Equal(8, (byte*)&a.CatalogJson - b);
        Assert.Equal(16, (byte*)&a.Find - b);
        Assert.Equal(24, (byte*)&a.ReceiptJson - b);
        Assert.Equal(32, (byte*)&a.RecordsJson - b);
        Assert.Equal("kiln.gate.actions", GateActionsNative.Name);
        Assert.Equal(1u, GateActionsNative.Version);
    }
}
