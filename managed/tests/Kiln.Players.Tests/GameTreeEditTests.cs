// SPDX-License-Identifier: MIT
// kiln#236: GameTree.Edit / Hide / Edits and the new GameNodeDefinition fields, against a fake kiln.skills table (what the mod's call
// sends to kiln.skills and how its report reads back); the bake's record of edits; TalentEffect.GameNode's Level component.
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;
using Xunit;

namespace Kiln.PlayerTests;

[Collection("kiln.skills fake")]
public sealed unsafe class GameTreeEditTests
{
    private static readonly List<string> Sent = new();
    private static string _definitions = "[]";

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeDefine(ulong owner, SkillsNative.NativeText text, byte* buf, nuint cap, nuint* len)
    {
        var json = Encoding.UTF8.GetString(text.Ptr, (int)text.Len);
        lock (Sent) Sent.Add(json);
        var edits = (JsonNode.Parse(json)?["edits"] as JsonArray ?? []).OfType<JsonObject>();
        // as kiln.skills answers: a game node it knows is "defined"; 0xdeadbeef is not a game node
        var report = new JsonObject
        {
            ["ok"] = true,
            ["nodes"] = new JsonArray(),
            ["edits"] = new JsonArray(edits.Select(e => (JsonNode)((string?)e["node"] == "0xdeadbeef"
                ? new JsonObject { ["node"] = e["node"]?.DeepClone(), ["state"] = "error", ["error"] = "node 0xdeadbeef is not a node of the game's skill tree" }
                : new JsonObject { ["node"] = e["node"]?.DeepClone(), ["state"] = "defined" })).ToArray()),
        };
        return Fill(report.ToJsonString(), buf, cap, len);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeDefinitions(byte* buf, nuint cap, nuint* len) => Fill(_definitions, buf, cap, len);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint FakeUndefine(ulong owner) => 0;

    // review: kiln.skills' resource report for GameTreeGate (only "which" 3 is asked), and a status whose counts a test sets
    private static string _layoutReport = "{}";
    private static uint _builds;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeResource(uint which, void* buffer, nuint cap, nuint* len, byte* report, nuint rcap)
    {
        *len = 0;
        if (which != 3) return SkillsNative.NotFound;
        nuint ignored;
        return Fill(_layoutReport, report, rcap, &ignored);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeStatus(SkillsNative.Status* s)
    {
        s->Builds = _builds;
        return SkillsNative.Ok;
    }

    private static int Fill(string text, byte* buf, nuint cap, nuint* len)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        *len = (nuint)bytes.Length;
        if ((nuint)bytes.Length >= cap) return SkillsNative.BufferTooSmall;
        Marshal.Copy(bytes, 0, (IntPtr)buf, bytes.Length);
        buf[bytes.Length] = 0;
        return SkillsNative.Ok;
    }

    private static int _fakeBridgesActive = 1;
    private static int _fakeRemoteBridgesVal = -99;
    private static int _fakeRemoteBridgesCalls;
    private static uint[]? _fakeDisconnected = [];

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeBridgeState(int set, int val, int* outActive)
    {
        if (set != 0)
        {
            _fakeRemoteBridgesVal = val;
            _fakeRemoteBridgesCalls++;
            return SkillsNative.Ok;
        }
        if (outActive != null) *outActive = _fakeBridgesActive;
        return SkillsNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeDisconnectedNative(uint entity, uint* outIds, uint capacity, uint* outCount)
    {
        if (_fakeDisconnected is null) return SkillsNative.NotFound;
        *outCount = (uint)_fakeDisconnected.Length;
        if (outIds != null)
            for (var i = 0; i < _fakeDisconnected.Length && i < (int)capacity; ++i)
                outIds[i] = _fakeDisconnected[i];
        return _fakeDisconnected.Length > (int)capacity ? SkillsNative.BufferTooSmall : SkillsNative.Ok;
    }

    private static void WithFakeEx(Action body)
    {
        var table = (SkillsNative.TableEx*)NativeMemory.AllocZeroed((nuint)sizeof(SkillsNative.TableEx));
        table->Base.Size = (uint)sizeof(SkillsNative.TableEx);
        table->Base.TableVersion = 1;
        table->Base.Define = &FakeDefine;
        table->Base.Definitions = &FakeDefinitions;
        table->Base.UndefineOwner = &FakeUndefine;
        table->Base.Resource = &FakeResource;
        table->Base.GetStatus = &FakeStatus;
        table->DisconnectedNative = &FakeDisconnectedNative;
        table->BridgeState = &FakeBridgeState;
        _fakeRemoteBridgesVal = -99;
        _fakeRemoteBridgesCalls = 0;
        lock (Sent) Sent.Clear();
        try
        {
            SkillsNative.UseForTests(&table->Base);
            body();
        }
        finally
        {
            SkillsNative.UseForTests(null);
            NativeMemory.Free(table);
        }
    }

    private static void WithFake(Action body)
    {
        var table = (SkillsNative.Table*)NativeMemory.AllocZeroed((nuint)sizeof(SkillsNative.Table));
        table->Size = (uint)sizeof(SkillsNative.Table);
        table->TableVersion = 1;
        table->Define = &FakeDefine;
        table->Definitions = &FakeDefinitions;
        table->UndefineOwner = &FakeUndefine;
        table->Resource = &FakeResource;
        table->GetStatus = &FakeStatus;
        lock (Sent) Sent.Clear();
        try
        {
            SkillsNative.UseForTests(table);
            body();
        }
        finally
        {
            SkillsNative.UseForTests(null);
            NativeMemory.Free(table);
        }
    }

    private static JsonObject LastEdit()
    {
        lock (Sent) return (JsonObject)JsonNode.Parse(Sent[^1])!["edits"]![0]!;
    }

    [Fact]
    public void The_issues_call_sends_one_edit_of_the_game_node()
    {
        WithFake(() =>
        {
            var info = GameTree.Edit(0x81d8b64f, n => { n.Position = (3047, 4256); n.Links = [0xd9c5f716]; n.MaxLevel = 3; n.Cost = 2; });
            Assert.Equal(("defined", 0x81d8b64fu), (info.State, info.Node));
            Assert.False(string.IsNullOrEmpty(info.DisplayName));
            var e = LastEdit();
            Assert.Equal("0x81d8b64f", (string?)e["node"]);
            Assert.Equal([3047f, 4256f], e["position"]!.AsArray().Select(x => (float)x!));
            Assert.Equal(["0xd9c5f716"], e["links"]!.AsArray().Select(x => (string?)x));
            Assert.Equal((3, 2), ((int)e["maxLevel"]!, (int)e["cost"]!));
            Assert.Equal(5, e.Count);  // nothing else: every other part of the node stays the game's
        });
    }

    [Fact]
    public void Link_colour_can_be_replaced_or_cleared_and_unknown_nodes_keep_the_refusal()
    {
        WithFake(() =>
        {
            var color = new Color(12, 34, 56);
            var result = GameTree.Edit(0x81d8b64f, e => e.LinkColor = color);
            Assert.Equal("defined", result.State);
            Assert.Equal("#0c2238", (string?)LastEdit()["linkColor"]);
            GameTree.Edit(0x81d8b64f, e => e.LinkColor = null);
            Assert.False(LastEdit().ContainsKey("linkColor"));
            var bad = GameTree.Edit(0xdeadbeef, e => e.LinkColor = color);
            Assert.Equal("error", bad.State);
            Assert.Contains("not a node", bad.Error);
        });
    }

    [Fact]
    public void Link_colour_is_preserved_when_baking_nodes_and_edits()
    {
        GameTree.Baking = true;
        try
        {
            GameTree.ForgetBaked("");
            var guid = Guid.NewGuid();
            GameTree.Define(new GameNodeDefinition
            {
                Guid = guid, Name = "link_bake", Entry = true, Position = (7000, 4300),
                LinkColor = new Color(0x80, 0x72, 0xff, 0x40),
            });
            GameTree.Edit(new GameNodeEdit(0x81d8b64f) { LinkColor = new Color(0x10, 0x20, 0x30) });
            Assert.Equal("#8072ff40", (string?)Assert.Single(GameTree.BakedOf("").Nodes)["linkColor"]);
            Assert.Equal("#102030", (string?)Assert.Single(GameTree.BakedEditsOf(""))["linkColor"]);
            GameTree.Edit(new GameNodeEdit(0x81d8b64f) { LinkColor = null });
            Assert.False(Assert.Single(GameTree.BakedEditsOf("")).ContainsKey("linkColor"));
        }
        finally
        {
            GameTree.ForgetBaked("");
            GameTree.Baking = false;
        }
    }

    [Fact]
    public void Hide_and_a_refused_edit_read_back_with_their_reason()
    {
        WithFake(() =>
        {
            var r = GameTree.Hide(0xbb3cba58, 0xdeadbeef);
            Assert.Equal(2, r.Count);
            Assert.Equal("defined", r[0].State);
            Assert.True((bool)JsonNode.Parse(Sent[^1])!["edits"]![0]!["hidden"]!);
            Assert.Equal("error", r[1].State);
            Assert.Contains("not a node of the game's skill tree", r[1].Error);
            Assert.Throws<ArgumentException>(() => GameTree.Edit(new GameNodeEdit()));  // no node
        });
    }

    [Fact]
    public void Every_field_goes_to_kiln_skills_as_skills_json_has_it()
    {
        WithFake(() =>
        {
            var strength = new Guid("64810163-59a0-4b55-82b9-5bb6290b22d7");
            var icon = Guid.NewGuid();
            GameTree.Edit(new GameNodeEdit(0xcfa5985b)
            {
                Move = (10, -5), Type = "Attribute", Class = "Mage", Like = "0xa598792e", Program = icon,
                Configs = new Dictionary<uint, double> { [0x0a0c87e7] = 2 }, Scales = new Dictionary<uint, double> { [0x12221574] = 0.1 },
                References = new Dictionary<uint, Guid> { [0x36f0ee47] = strength },
                Texts = new Dictionary<string, (string, string, string?)> { ["en"] = ("Edge", "+2 Strength.", null) },
                Icon = icon, IconFile = "icons/edge.png", UnlocksAbility = Guid.Empty,
                AddLinks = [0x52125458u, "spellblade.edge"], RemoveLinks = [0x51bd8bfe], Hidden = false,
            }.SetAttribute(strength, 3));
            var e = LastEdit();
            Assert.Equal([10f, -5f], e["move"]!.AsArray().Select(x => (float)x!));
            Assert.Equal(("Attribute", "Mage", "0xa598792e"), ((string?)e["type"], (string?)e["class"], (string?)e["like"]));
            Assert.Equal(2.0, (double)e["configs"]!["0x0a0c87e7"]!);
            Assert.Equal(0.1, (double)e["scales"]!["0x12221574"]!);
            Assert.Equal(strength.ToString(), (string?)e["refs"]!["0x36f0ee47"]);
            Assert.Equal((strength.ToString(), 3.0), ((string?)e["attribute"], (double)e["amount"]!));
            Assert.Equal("+2 Strength.", (string?)e["texts"]!["en"]!["description"]);
            Assert.True(e.ContainsKey("unlocksAbility") && e["unlocksAbility"] is null, "Guid.Empty: unlocks none");
            Assert.Equal(["0x52125458", "spellblade.edge"], e["addLinks"]!.AsArray().Select(x => (string?)x));
            Assert.Equal(["0x51bd8bfe"], e["removeLinks"]!.AsArray().Select(x => (string?)x));
            Assert.False((bool)e["hidden"]!);
            Assert.Null(e["links"]);  // not replaced
        });
    }

    [Fact]
    public void Edits_and_Definitions_read_their_own_entries()
    {
        WithFake(() =>
        {
            _definitions = """
                [{"guid":"3e2f6a1b-7c48-4d95-a1e3-5b9c0d7e8f21","id":"0x12345678","name":"sb_start","owner":"spellblade","source":"code","state":"in-tree","index":300,"entry":true},
                 {"edit":"0xbb3cba58","owner":"spellblade","source":"code","state":"in-tree","hidden":true},
                 {"edit":"0x81d8b64f","owner":"other","source":"code","state":"in-tree","notes":["cost: replaced by spellblade's edit"]}]
                """;
            var edits = GameTree.Edits;
            Assert.Equal(2, edits.Count);
            Assert.True(edits[0].Hidden);
            Assert.Equal("cost: replaced by spellblade's edit", Assert.Single(edits[1].Notes));
            var node = Assert.Single(GameTree.Definitions);
            Assert.Equal(("sb_start", 300), (node.Name, node.Index));
            _definitions = "[]";
        });
    }

    [Fact]
    public void A_definition_writes_its_section_start_attribute_and_references()
    {
        var str = new Guid("64810163-59a0-4b55-82b9-5bb6290b22d7");
        var d = new GameNodeDefinition
        {
            Guid = new Guid("0b9f6f5e-2d4f-4a43-9a43-6d3f2f8e1a01"), Name = "sb_start", Entry = true, Position = (7000, 4300),
            Attribute = str, Amount = 2, References = new Dictionary<uint, Guid> { [0x43c916cd] = str },
        }.ToJson();
        Assert.True((bool)d["entry"]!);
        Assert.Equal((str.ToString(), 2.0), ((string?)d["attribute"], (double)d["amount"]!));
        Assert.Equal(str.ToString(), (string?)d["refs"]!["0x43c916cd"]);
        Assert.Null(new GameNodeDefinition { Guid = Guid.NewGuid(), Name = "x", From = ["0x1"] }.ToJson()["entry"]);
    }

    [Fact]
    public void A_node_reference_converts_from_an_id_a_text_and_a_guid()
    {
        GameNodeRef a = 0xd9c5f716u, b = "spellblade.edge", c = new Guid("3e2f6a1b-7c48-4d95-a1e3-5b9c0d7e8f21");
        Assert.Equal(("0xd9c5f716", 0xd9c5f716u), (a.Value, a.Id!.Value));
        Assert.Null(b.Id);
        Assert.Equal(GameNodeDefinition.Fnv(new Guid("3e2f6a1b-7c48-4d95-a1e3-5b9c0d7e8f21").ToByteArray()), c.Id);
        Assert.False(string.IsNullOrEmpty(a.DisplayName));
        Assert.False(string.IsNullOrEmpty(b.DisplayName));
        Assert.False(string.IsNullOrEmpty(default(GameNodeRef).DisplayName));
    }

    [Fact]
    public void While_baking_an_edit_is_recorded_for_the_mods_file()
    {
        GameTree.Baking = true;
        try
        {
            GameTree.ForgetBaked("edit-bake");
            var r = GameTree.Edit(new GameNodeEdit(0x81d8b64f) { Cost = 2 }, new GameNodeEdit(0xbb3cba58) { Hidden = true });
            Assert.All(r, x => Assert.Equal("defined", x.State));
            // the mod id comes from the calling mod; without one the bake files it under ""
            var edits = GameTree.BakedEditsOf("");
            Assert.Equal(["0x81d8b64f", "0xbb3cba58"], edits.Select(e => (string?)e["node"]));
            GameTree.Edit(new GameNodeEdit(0x81d8b64f) { Cost = 3 });  // a later edit of the same node replaces it
            Assert.Equal(3, (int)GameTree.BakedEditsOf("").First()["cost"]!);
        }
        finally
        {
            GameTree.ForgetBaked("");
            GameTree.Baking = false;
        }
    }

    [Fact]
    public void The_handshake_sends_the_trees_layout_and_the_server_names_a_difference() => WithFake(() =>
    {
        _builds = 0;  // no build yet: every read asks kiln.skills
        _layoutReport = """{"layout": "0123456789abcdef", "nodes": 244, "vanillaClients": "index 12 is node 0x81d8b64f"}""";
        var props = GameTreeGate.Properties();
        Assert.Equal("0123456789abcdef", props[GameTreeGate.KeyLayout]);
        Assert.Equal("244", props[GameTreeGate.KeyNodes]);
        Assert.Null(GameTreeGate.Difference(new Dictionary<string, string> { [GameTreeGate.KeyLayout] = "0123456789abcdef" }));
        Assert.Null(GameTreeGate.Difference(new Dictionary<string, string>()));  // an older Kiln: can't tell
        var d = GameTreeGate.Difference(new Dictionary<string, string> { [GameTreeGate.KeyLayout] = "fedcba9876543210", [GameTreeGate.KeyNodes] = "243" });
        Assert.NotNull(d);
        Assert.Contains("the server's has 244 nodes, yours 243", d);
        Assert.Contains("Join with the same mods", d);
        _layoutReport = "{}";  // kiln.skills can't say (no tree yet): nothing to send, nothing to refuse
        Assert.Empty(GameTreeGate.Properties());
        Assert.Null(GameTreeGate.Difference(new Dictionary<string, string> { [GameTreeGate.KeyLayout] = "fedcba9876543210" }));
    });

    [Fact]
    public void A_code_edit_that_differs_from_the_baked_one_is_left_out()
    {
        var dir = Path.Combine(Path.GetTempPath(), "kiln236-bake-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(dir, "skills"));
        try
        {
            var baked = new JsonObject
            {
                ["format"] = 1,
                ["comment"] = GameTree.BakedComment,
                ["gameTree"] = new JsonObject { ["nodes"] = new JsonArray(), ["edits"] = new JsonArray(new JsonObject { ["node"] = "0x81d8b64f", ["cost"] = 2 }) },
            };
            File.WriteAllText(Path.Combine(dir, "skills", GameTree.BakedFileName("bake236")), baked.ToJsonString());
            Assert.Equal(2, (int)GameTree.BakedEditsFile(dir, "bake236")[0x81d8b64f]["cost"]!);
            WithFake(() =>
            {
                var kept = new List<GameNodeEditInfo>();
                var doc = new JsonObject { ["mod"] = "bake236", ["edits"] = new JsonArray(new JsonObject { ["node"] = "0x81d8b64f", ["cost"] = 5 }) };
                var rest = GameTree.UnbakedEditsForTests(doc, dir, kept);
                Assert.Empty(rest["edits"]!.AsArray());  // not sent: kiln.skills would refuse it, and a dedicated server leaves it out
                var info = Assert.Single(kept);
                Assert.Equal("error", info.State);
                Assert.Contains("the baked one stays", info.Error);
            });
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void A_game_node_effect_of_a_node_with_levels_carries_its_level()
    {
        var plain = Skills.GameNodeComponents(0xcfa5985b, 0, 1);
        Assert.Equal(SpawnComponent.HashOf("SkillIdComponent"), Assert.Single(plain).Hash);
        var leveled = Skills.GameNodeComponents(0xa598792e, 3, 2);
        Assert.Equal(2, leveled.Length);
        Assert.Equal(SpawnComponent.HashOf("Level"), leveled[1].Hash);
        Assert.Equal(2u, BitConverter.ToUInt32(leveled[1].Data, 8));
        Assert.Equal(99u, BitConverter.ToUInt32(leveled[1].Data, 12));
        Assert.Equal(3u, BitConverter.ToUInt32(Skills.GameNodeComponents(0xa598792e, 3, 7)[1].Data, 8));  // at most the node's last
    }

    [Fact]
    public void TableEx_size_gating_handshake_bridge_property_and_disconnected_native()
    {
        // 1. Legacy 136-byte Table: TEx is null, BridgesActive/DisconnectedNative return null, Properties omits KeyBridges.
        WithFake(() =>
        {
            _builds = 0;
            _layoutReport = """{"layout": "0123456789abcdef", "nodes": 244, "vanillaClients": ""}""";
            Assert.Null(SkillsNative.BridgesActive());
            Assert.Null(SkillsNative.DisconnectedNative(new EntityId(7)));
            var props = GameTreeGate.Properties();
            Assert.False(props.ContainsKey(GameTreeGate.KeyBridges));
        });

        // 2. Full 256-byte TableEx: emits kiln.skilltree.bridges ("1"/"0"), Difference ignores it, SetRemoteBridges/DisconnectedNative work.
        WithFakeEx(() =>
        {
            Assert.Equal(256, sizeof(SkillsNative.TableEx));
            _builds = 0;
            _layoutReport = """{"layout": "0123456789abcdef", "nodes": 244, "vanillaClients": ""}""";
            _fakeBridgesActive = 1;
            Assert.True(SkillsNative.BridgesActive());
            var p1 = GameTreeGate.Properties();
            Assert.Equal("1", p1[GameTreeGate.KeyBridges]);
            Assert.Null(GameTreeGate.Difference(new Dictionary<string, string> { [GameTreeGate.KeyLayout] = "0123456789abcdef", [GameTreeGate.KeyBridges] = "0" }));

            _fakeBridgesActive = 0;
            Assert.False(SkillsNative.BridgesActive());
            Assert.Equal("0", GameTreeGate.Properties()[GameTreeGate.KeyBridges]);

            SkillsNative.SetRemoteBridges(true);
            Assert.Equal((1, 1), (_fakeRemoteBridgesVal, _fakeRemoteBridgesCalls));
            SkillsNative.SetRemoteBridges(false);
            Assert.Equal((0, 2), (_fakeRemoteBridgesVal, _fakeRemoteBridgesCalls));
            SkillsNative.SetRemoteBridges(null);
            Assert.Equal((-1, 3), (_fakeRemoteBridgesVal, _fakeRemoteBridgesCalls));

            _fakeDisconnected = [];
            Assert.Empty(SkillsNative.DisconnectedNative(new EntityId(7))!);
            _fakeDisconnected = [0x40u, 0x50u];
            Assert.Equal([0x40u, 0x50u], SkillsNative.DisconnectedNative(new EntityId(7))!);
            _fakeDisconnected = null;  // uninitialized / not found
            Assert.Null(SkillsNative.DisconnectedNative(new EntityId(7)));
        });
    }

    [Fact]
    public void Client_shadow_sync_handles_bridge_handshake_revisions_entity_switch_and_world_reload()
    {
        var applied = new List<(uint Entity, Dictionary<uint, int> Levels)>();
        var pushed = new List<bool?>();
        void SetLevels(EntityId e, IReadOnlyDictionary<uint, int> lv) => applied.Add((e.Value, new Dictionary<uint, int>(lv)));
        void PushBridges(bool? b) => pushed.Add(b);

        try
        {
            // Start clean
            GameShadow.ForgetClientSideCore(SetLevels, PushBridges);
            applied.Clear();
            pushed.Clear();

            // 1. Handshake helper parsing: "1" -> true, "0" -> false, absent/null -> null.
            Assert.True(GameShadow.HandshakeBridges(new Dictionary<string, string> { [GameTreeGate.KeyBridges] = "1" }));
            Assert.False(GameShadow.HandshakeBridges(new Dictionary<string, string> { [GameTreeGate.KeyBridges] = "0" }));
            Assert.Null(GameShadow.HandshakeBridges(new Dictionary<string, string>()));
            Assert.Null(GameShadow.HandshakeBridges(null));

            // 2. Remote client joins server advertising bridges "1": pushes true even before first GameShadowMessage.
            GameShadow.ClientTickCore(true, false, new EntityId(10), serverHasKiln: true, handshakeBridges: true, SetLevels, PushBridges);
            Assert.Equal([true], pushed);

            // Blocker #2: repeated remote client ticks keep pushing active true/false (so native client_world_stopping()
            // clearing g_remote_bridges = -1 without Network.Disconnected cannot leave stale state).
            GameShadow.ClientTickCore(true, false, new EntityId(10), serverHasKiln: true, handshakeBridges: true, SetLevels, PushBridges);
            Assert.Equal([true, true], pushed);

            // 3. Server sends Revision 2 (bridges active) -> applied to entity 10, pushes true.
            GameShadow.OnMessageCore(new GameShadowMessage(new Dictionary<string, int> { ["0x9001"] = 2 }, 2));
            GameShadow.ClientTickCore(true, false, new EntityId(10), serverHasKiln: true, handshakeBridges: true, SetLevels, PushBridges);
            Assert.Single(applied);
            Assert.Equal(10u, applied[0].Entity);
            Assert.Equal(2, applied[0].Levels[0x9001u]);
            Assert.True(pushed[^1]);

            // 4. Blocker #1: server sends mid-session fault (Revision 1 = bridges off) + levels for new entity 20 right
            // as local player switches from 10 -> 20 without disconnect. Must clear old entity 10 ONLY, preserving
            // queued _pending and _remoteBridgesMsg (false overrides handshake true)!
            applied.Clear();
            pushed.Clear();
            GameShadow.OnMessageCore(new GameShadowMessage(new Dictionary<string, int> { ["0x9002"] = 1 }, 1));
            GameShadow.ClientTickCore(true, false, new EntityId(20), serverHasKiln: true, handshakeBridges: true, SetLevels, PushBridges);
            Assert.Equal(2, applied.Count);
            Assert.Equal(10u, applied[0].Entity);
            Assert.Empty(applied[0].Levels);  // cleared old entity
            Assert.Equal(20u, applied[1].Entity);
            Assert.Equal(1, applied[1].Levels[0x9002u]);  // queued message NOT dropped!
            Assert.Equal([false], pushed);  // Revision 1 overrode handshakeBridges == true!

            // 5. Legacy 33.x server (Revision 0) clears _remoteBridgesMsg and falls back to handshake (false when absent).
            pushed.Clear();
            GameShadow.OnMessageCore(new GameShadowMessage(new Dictionary<string, int> { ["0x9003"] = 1 }, 0));
            GameShadow.ClientTickCore(true, false, new EntityId(20), serverHasKiln: true, handshakeBridges: null, SetLevels, PushBridges);
            Assert.Equal([false], pushed);

            // 6. Transition to hosting clears client player and resets override to null ONCE (no repeated null spam).
            applied.Clear();
            pushed.Clear();
            GameShadow.ClientTickCore(true, isHosting: true, new EntityId(20), serverHasKiln: false, handshakeBridges: null, SetLevels, PushBridges);
            Assert.Single(applied);
            Assert.Equal(20u, applied[0].Entity);
            Assert.Empty(applied[0].Levels);
            Assert.Equal([null], pushed);
            GameShadow.ClientTickCore(true, isHosting: true, new EntityId(20), serverHasKiln: false, handshakeBridges: null, SetLevels, PushBridges);
            Assert.Single(pushed);  // idle/host null clear not repeated
        }
        finally
        {
            GameShadow.ForgetClientSideCore(SetLevels, PushBridges);
        }
    }
}
