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
    public void Inactive_picture_is_independent_on_nodes_edits_and_pool_assignments()
    {
        WithFake(() =>
        {
            var active = Guid.NewGuid();
            var grey = Guid.NewGuid();
            var node = new GameNodeDefinition
            {
                Guid = Guid.NewGuid(), Name = "ember", Entry = true, Position = (7000, 4300),
                Icon = active, IconInactive = grey, Pool = "utility",
            };
            GameTree.Define(node);
            var row = JsonNode.Parse(Sent[^1])!["nodes"]![0]!;
            Assert.Equal(active.ToString(), (string?)row["icon"]);
            Assert.Equal(grey.ToString(), (string?)row["iconInactive"]);
            Assert.Equal("utility", (string?)row["pool"]);
            GameTree.Edit(0x81d8b64f, e => e.IconInactive = grey);
            Assert.Equal(grey.ToString(), (string?)LastEdit()["iconInactive"]);
            Assert.False(LastEdit().ContainsKey("icon"));
            GameTree.Edit(0x81d8b64f, e => e.IconFile = "icons/old.png");
            Assert.False(LastEdit().ContainsKey("iconInactiveFile"));
            Assert.False(LastEdit().ContainsKey("iconInactive"));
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
    public void A_root_definition_writes_its_type_and_no_cost_unless_given()
    {
        // kiln#355: a mod's own root, as skills.json has it: {"guid", "name", "type": "Root", "position"}
        var root = new GameNodeDefinition
        {
            Guid = new Guid("35500000-0000-4000-8000-000000000001"), Name = "sb_root", Type = "Root", Position = (9000, 4000), Like = "0x10",
        }.ToJson();
        Assert.Equal("Root", (string?)root["type"]);
        Assert.Null(root["cost"]);  // the default 1 is not a root's cost: kiln.skills gives it 0
        Assert.Null(root["entry"]);
        Assert.Equal([9000f, 4000f], root["position"]!.AsArray().Select(x => (float)x!));
        Assert.Equal(0, (int)new GameNodeDefinition { Guid = Guid.NewGuid(), Name = "r0", Type = "Root", Position = (1, 2), Cost = 0 }.ToJson()["cost"]!);
        // a cost given is sent as given: kiln.skills refuses it with the reason, as it does the same skills.json
        Assert.Equal(2, (int)new GameNodeDefinition { Guid = Guid.NewGuid(), Name = "r2", Type = "Root", Position = (1, 2), Cost = 2 }.ToJson()["cost"]!);
        // the section's first node hangs on the root by name; every other type keeps the default cost
        var first = new GameNodeDefinition { Guid = Guid.NewGuid(), Name = "sb_first", From = ["sb_root"] }.ToJson();
        Assert.Equal((1, "sb_root"), ((int)first["cost"]!, (string?)first["from"]![0]));
        Assert.Equal(1, (int)new GameNodeDefinition { Guid = Guid.NewGuid(), Name = "p", Type = "PassiveSkill", From = ["0x1"] }.ToJson()["cost"]!);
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

    private static int _fakeBridgesActive;
    private static int _lastRemoteBridgeSet = -99;
    private static int _remoteBridgeCalls;
    private static uint[] _fakeDisconnected = [];
    private static readonly Dictionary<uint, Dictionary<uint, int>> FakeShadowTable = new();
    private static readonly List<(uint World, uint Entity, Dictionary<uint, int> Levels)> ShadowSets = new();

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeShadowGet(uint world, uint entity, SkillsNative.ShadowEntry* outEntries, uint cap, uint* outCount)
    {
        if (outCount == null) return 1;
        if (!FakeShadowTable.TryGetValue(entity, out var map))
        {
            *outCount = 0;
            return SkillsNative.Ok;
        }
        uint i = 0;
        foreach (var (node, level) in map)
        {
            if (outEntries != null && i < cap) outEntries[i] = new SkillsNative.ShadowEntry { Node = node, Level = (byte)level };
            ++i;
        }
        *outCount = i;
        return outEntries != null && i > cap ? SkillsNative.BufferTooSmall : SkillsNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeShadowSet(uint world, uint entity, SkillsNative.ShadowEntry* entries, uint count)
    {
        var map = new Dictionary<uint, int>();
        for (uint i = 0; i < count && entries != null; ++i) map[entries[i].Node] = entries[i].Level;
        ShadowSets.Add((world, entity, map));
        return SkillsNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeDisconnectedNative(uint entity, uint* outIds, uint cap, uint* outCount)
    {
        if (outCount == null) return 1;
        *outCount = (uint)_fakeDisconnected.Length;
        for (var i = 0; i < _fakeDisconnected.Length && i < cap && outIds != null; ++i) outIds[i] = _fakeDisconnected[i];
        return outIds != null && _fakeDisconnected.Length > cap ? SkillsNative.BufferTooSmall : SkillsNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeBridgeState(int setRemote, int* outActive)
    {
        if (setRemote >= 0)
        {
            _lastRemoteBridgeSet = setRemote;
            _remoteBridgeCalls++;
        }
        if (outActive != null) *outActive = _fakeBridgesActive;
        return SkillsNative.Ok;
    }

    private static ulong _newestStrip;

    // records after+1.._newestStrip, oldest first, as many as fit
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeStrips(ulong after, SkillsNative.Strip* o, uint cap, uint* n)
    {
        var left = after >= _newestStrip ? 0 : (uint)(_newestStrip - after);
        *n = left;
        for (uint i = 0; i < left && i < cap; ++i)
        {
            o[i] = default;
            o[i].Seq = after + 1 + i;
            o[i].Entity = 5;
            o[i].Count = 1;
            o[i].Ids[0] = (uint)(after + 1 + i);
            o[i].Levels[0] = 2 << 5;
        }
        return left > cap ? SkillsNative.BufferTooSmall : SkillsNative.Ok;
    }

    private static void WithFakeEx(Action body)
    {
        var table = (SkillsNative.TableEx*)NativeMemory.AllocZeroed((nuint)sizeof(SkillsNative.TableEx));
        table->Base.Size = (uint)sizeof(SkillsNative.TableEx);
        table->Base.TableVersion = SkillsNative.Version;
        table->Base.GetStatus = &FakeStatus;
        table->Base.Resource = &FakeResource;
        table->Base.ShadowGet = &FakeShadowGet;
        table->Base.ShadowSet = &FakeShadowSet;
        table->DisconnectedNative = &FakeDisconnectedNative;
        table->BridgeState = &FakeBridgeState;
        table->Base.Strips = &FakeStrips;
        FakeShadowTable.Clear();
        ShadowSets.Clear();
        _remoteBridgeCalls = 0;
        try
        {
            SkillsNative.UseForTests(&table->Base);
            body();
        }
        finally
        {
            GameShadow.ForgetClientSide();
            GameShadow.ForgetServerSide();
            FakeShadowTable.Clear();
            SkillsNative.UseForTests(null);
            NativeMemory.Free(table);
        }
    }

    [Fact]
    public void Every_login_guard_record_is_read_however_many_players_joined() => WithFakeEx(() =>
    {
        _newestStrip = 0;
        GameTree.TakeStrips();
        _newestStrip = 70;  // three whole trees and more, between two reads
        var all = GameTree.TakeStrips();
        Assert.Equal(70, all.Count);
        Assert.Equal(Enumerable.Range(1, 70).Select(i => ((uint)i, 2)), all.Select(e => e.Nodes.Single()));
        Assert.Empty(GameTree.TakeStrips());
        // a level given back is not a node the tree does not know
        Assert.Equal($"1 node(s) or level(s) of the skill tree of entity {new EntityId(5)} given back", all[0].ToString());
    });

    [Fact]
    public void Bridge_state_and_disconnected_native_work_when_native_exposes_table_ex() => WithFakeEx(() =>
    {
        _builds = 0;
        _layoutReport = """{"layout": "0123456789abcdef", "nodes": 250, "vanillaClients": ""}""";
        _fakeBridgesActive = 1;
        _lastRemoteBridgeSet = -99;
        Assert.True(SkillsNative.BridgesActive());
        Assert.Equal("1", GameTreeGate.Properties()[GameTreeGate.KeyBridges]);

        _fakeBridgesActive = 0;
        Assert.False(SkillsNative.BridgesActive());
        Assert.Equal("0", GameTreeGate.Properties()[GameTreeGate.KeyBridges]);

        SkillsNative.SetRemoteBridges(true);
        Assert.Equal(1, _lastRemoteBridgeSet);
        SkillsNative.SetRemoteBridges(false);
        Assert.Equal(0, _lastRemoteBridgeSet);
        SkillsNative.SetRemoteBridges(null);
        Assert.Equal(2, _lastRemoteBridgeSet);

        _fakeDisconnected = [0x11111111u, 0x22222222u];
        Assert.Equal([0x11111111u, 0x22222222u], SkillsNative.DisconnectedNative(new EntityId(7)));
    });

    [Fact]
    public void Remote_client_bridge_sync_survives_world_reload_and_entity_change() => WithFakeEx(() =>
    {
        var bridgesOnProps = new Dictionary<string, string> { [GameTreeGate.KeyBridges] = "1" };
        var p1 = new EntityId(100);
        var p2 = new EntityId(200);

        // 1. Joined a 33.9+ Kiln server with bridges on -> pushes 1; native client_world_stopping() clearing the native
        //    override is immediately repaired on the next client tick (not suppressed by a stale managed cache).
        GameShadow.ClientTickCore(true, false, p1, true, true, bridgesOnProps);
        Assert.Equal(1, _lastRemoteBridgeSet);
        _lastRemoteBridgeSet = -1;  // simulates shadow::client_world_stopping()
        GameShadow.ClientTickCore(true, false, p1, true, true, bridgesOnProps);
        Assert.Equal(1, _lastRemoteBridgeSet);

        // 2. Apply initial shadow levels for entity 100, then server TreeConnected faults mid-session (Revision 2).
        GameShadow.AcceptMessage(new GameShadowMessage(new Dictionary<string, int> { ["0x00006001"] = 1 }, 1));
        GameShadow.ClientTickCore(true, false, p1, true, true, bridgesOnProps);
        Assert.Single(ShadowSets);
        Assert.Equal((2u, 100u), (ShadowSets[0].World, ShadowSets[0].Entity));
        Assert.Equal(1, ShadowSets[0].Levels[0x6001u]);
        Assert.Equal(1, _lastRemoteBridgeSet);

        // 3. Entity changes (100 -> 200) while a new message (with Revision 2 = bridges off) is queued:
        //    entity 100 is cleared, entity 200 STILL receives its levels, and Revision 2 stays active (not wiped!).
        ShadowSets.Clear();
        GameShadow.AcceptMessage(new GameShadowMessage(new Dictionary<string, int> { ["0x00006002"] = 2 }, 2));
        GameShadow.ClientTickCore(true, false, p2, true, true, bridgesOnProps);
        Assert.Equal(0, _lastRemoteBridgeSet);
        Assert.Equal(2, ShadowSets.Count);
        Assert.Equal((2u, 100u), (ShadowSets[0].World, ShadowSets[0].Entity));
        Assert.Empty(ShadowSets[0].Levels);
        Assert.Equal((2u, 200u), (ShadowSets[1].World, ShadowSets[1].Entity));
        Assert.Equal(2, ShadowSets[1].Levels[0x6002u]);

        // 4. Legacy server (Revision 0, no KeyBridges) clears any prior Revision override and defaults to one-way (0).
        GameShadow.AcceptMessage(new GameShadowMessage(new Dictionary<string, int>(), 1));
        GameShadow.ClientTickCore(true, false, p2, true, true, new Dictionary<string, string>());
        Assert.Equal(1, _lastRemoteBridgeSet);
        GameShadow.AcceptMessage(new GameShadowMessage(new Dictionary<string, int>(), 0));
        GameShadow.ClientTickCore(true, false, p2, true, true, new Dictionary<string, string>());
        Assert.Equal(0, _lastRemoteBridgeSet);

        // 5. Vanilla server (!serverHasKiln) forces one-way (0).
        GameShadow.ClientTickCore(true, false, p2, true, false, null);
        Assert.Equal(0, _lastRemoteBridgeSet);

        // 6. Transition to solo hosting clears the override once (2), and idle host ticks make zero extra calls.
        GameShadow.ClientTickCore(true, true, p2, false, false, null);
        Assert.Equal(2, _lastRemoteBridgeSet);
        var callsAfterClear = _remoteBridgeCalls;
        GameShadow.ClientTickCore(true, true, p2, false, false, null);
        Assert.Equal(callsAfterClear, _remoteBridgeCalls);
    });

    [Fact]
    public void Mid_session_shadow_off_fault_pushes_bridge_off_to_loaded_and_mid_join_peers_then_cleans_up_on_stop() => WithFakeEx(() =>
    {
        var p1 = new EntityId(10);
        var p2 = new EntityId(20);
        FakeShadowTable[10u] = new Dictionary<uint, int> { [0x6001u] = 1 };
        var sent = new List<(uint Entity, Dictionary<uint, int> Levels)>();
        var peerQueries = 0;
        IEnumerable<(EntityId, uint)> Peers((EntityId, uint)[] list)
        {
            peerQueries++;
            return list;
        }

        // 1. Shadow never armed (_lastBridgesActive == null): TickShadowOffCore does zero work and never enumerates peers.
        GameShadow.TickShadowOffCore(true, false, () => Peers([(p1, 100u)]), (e, lv) => { sent.Add((e.Value, lv)); return true; });
        Assert.Equal(0, peerQueries);
        Assert.Empty(sent);

        // 2. Core shadow hook faults mid-session after bridges were active (p1 was already sent under peer 100; p2 finished
        //    handshake before the fault and enters InGame afterward without ever being in Loaded): BOTH receive the update.
        GameShadow.SetServerBridgesForTests(true, p1, 100u);
        GameShadow.TickShadowOffCore(true, false, () => Peers([(p1, 100u), (p2, 200u)]), (e, lv) =>
        {
            sent.Add((e.Value, lv));
            return e != p2;  // simulate transient send failure for p2 on the first tick
        });
        Assert.Equal(2, sent.Count);
        Assert.Equal(10u, sent[0].Entity);
        Assert.Equal(1, sent[0].Levels[0x6001u]);
        Assert.Equal(20u, sent[1].Entity);
        Assert.Empty(sent[1].Levels);

        // 3. Next tick: p1 is deduplicated (already sent for peer 100); p2 retries and succeeds; third tick sends nothing.
        sent.Clear();
        GameShadow.TickShadowOffCore(true, false, () => Peers([(p1, 100u), (p2, 200u)]), (e, lv) => { sent.Add((e.Value, lv)); return true; });
        Assert.Single(sent);
        Assert.Equal(20u, sent[0].Entity);
        sent.Clear();
        GameShadow.TickShadowOffCore(true, false, () => Peers([(p1, 100u), (p2, 200u)]), (e, lv) => { sent.Add((e.Value, lv)); return true; });
        Assert.Empty(sent);

        // 4. Reconnect with a new peer id on the same entity still gets the bridge-off update.
        GameShadow.TickShadowOffCore(true, false, () => Peers([(p2, 201u)]), (e, lv) => { sent.Add((e.Value, lv)); return true; });
        Assert.Single(sent);
        Assert.Equal(20u, sent[0].Entity);

        // 5. Host stops while ShadowOn() == 0: ForgetServerSide() clears _lastBridgesActive and SentTo so idle ticks stop.
        sent.Clear();
        peerQueries = 0;
        GameShadow.TickShadowOffCore(false, false, () => Peers([(p1, 100u)]), (e, lv) => { sent.Add((e.Value, lv)); return true; });
        GameShadow.TickShadowOffCore(true, false, () => Peers([(p1, 100u)]), (e, lv) => { sent.Add((e.Value, lv)); return true; });
        Assert.Equal(0, peerQueries);
        Assert.Empty(sent);
    });

    [Fact]
    public void Older_native_table_without_table_ex_safely_returns_defaults() => WithFake(() =>
    {
        Assert.Null(SkillsNative.BridgesActive());
        Assert.Empty(SkillsNative.DisconnectedNative(new EntityId(7)));
        SkillsNative.SetRemoteBridges(true);  // no-op on smaller table
        _builds = 0;
        _layoutReport = """{"layout": "0123456789abcdef", "nodes": 244, "vanillaClients": ""}""";
        Assert.False(GameTreeGate.Properties().ContainsKey(GameTreeGate.KeyBridges));
    });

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

    // 1.0: a late call (code of a mod that already unloaded: its own thread, a timer or an await that resumed after it)
    // defines and edits nothing, neither under the gone mod's owner nor as Kiln's own: each node's or edit's report says so
    [Fact]
    public void A_late_call_of_an_unloaded_mod_defines_and_edits_nothing()
    {
        WithFake(() =>
        {
            var old = HostAccess.CreateContext(new ModInfo("late-tree", "Late", "1", Path.GetTempPath()), 4345, Path.GetTempPath());
            var answers = new System.Collections.Concurrent.ConcurrentQueue<string>();
            Func<int> sent = () => { lock (Sent) return Sent.Count; };
            var node = new GameNodeDefinition { Guid = Guid.Parse("6f2a0d11-3c4b-4e5f-8a9b-0c1d2e3f4a5b"), Name = "late_node" };
            Kiln.TestKit.LateCalls.LateCall(old, () =>
            {
                var r = GameTree.Define(node);
                answers.Enqueue($"define {r.Count} {r[0].Name} {r[0].State} {r[0].Error}");
            }, sent);
            Kiln.TestKit.LateCalls.LateCall(old, () => answers.Enqueue($"json {GameTree.DefineJson("{\"nodes\":[]}").Count}"), sent);
            Kiln.TestKit.LateCalls.LateCall(old, () =>
            {
                var e = GameTree.Edit(0x81d8b64f, n => n.Cost = 2);
                answers.Enqueue($"edit {e.Node:x8} {e.State} {e.Error}");
            }, sent);
            Kiln.TestKit.LateCalls.LateCall(old, () =>
            {
                var h = GameTree.Hide(0x81d8b64f);
                answers.Enqueue($"hide {h.Count} {h[0].State} {h[0].Hidden}");
            }, sent);
            Assert.Equal(12, answers.Count);
            Assert.Equal(3, answers.Count(a => a.StartsWith("define 1 late_node error ", StringComparison.Ordinal) && a.EndsWith("has unloaded", StringComparison.Ordinal)));
            Assert.Equal(3, answers.Count(a => a == "json 0"));
            Assert.Equal(3, answers.Count(a => a.StartsWith("edit 81d8b64f error ", StringComparison.Ordinal) && a.EndsWith("has unloaded", StringComparison.Ordinal)));
            Assert.Equal(3, answers.Count(a => a == "hide 1 error True"));
            Assert.Equal(0, sent());
        });
    }
}
