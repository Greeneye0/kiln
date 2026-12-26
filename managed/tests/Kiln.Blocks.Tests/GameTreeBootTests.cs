// SPDX-License-Identifier: MIT
// GameTreeBlock (1.0, kiln#389): staging gameTree content (nodes, edits, labels) in Mod.OnBoot via Define or DefineJson
// lowers directly into the "skills" collector with relative iconFile paths resolved against the mod folder.
using System.Text.Json.Nodes;
using Xunit;

namespace Kiln.Blocks.Tests;

[Collection("boot generation")]
public sealed class GameTreeBootTests
{
    private static readonly Guid SampleNodeGuid = new("a1b2c3d4-1111-2222-3333-444455556666");

    private static BootContext Boot() => new("tree-layout", 1, BootRoles.DedicatedServer, new UnavailableGameData());

    private static string Request(IEnumerable<BootStaged> staged, string? dir = null) => new JsonObject
    {
        ["id"] = "tree-layout",
        ["clients"] = "mod",
        ["dir"] = dir,
        ["staged"] = new JsonArray(staged.Select(s => (JsonNode)new JsonObject
        {
            ["kind"] = s.Kind,
            ["key"] = s.Key,
            ["json"] = s.Json,
        }).ToArray()),
    }.ToJsonString();

    [Fact]
    public void GameTreeBlock_stages_nodes_edits_and_labels_and_lowers_to_skills_collector()
    {
        var f = Boot();
        var block = GameTreeBlock.From(
            nodes:
            [
                new GameNodeDefinition
                {
                    Guid = SampleNodeGuid,
                    Name = "custom_start",
                    Position = (1800, 2200),
                    Entry = true,
                    Cost = 2,
                    IconFile = "icons/custom.png",
                    IconInactiveFile = "icons/grey.png",
                },
            ],
            edits:
            [
                new GameNodeEdit(0x81d8b64f) { Position = (3000, 4000), Cost = 1, IconInactiveFile = "icons/other.png" },
            ],
            labels:
            [
                GameTreeLabelEdit.NewLabel("alchemy", "ALCHEMY", (1800, 2000)),
            ]);

        var staged = BootDefinitions.For(f).Define("expanded", block);
        Assert.True(staged.Ok, staged.Reason);
        Assert.Equal(new BootBlockId<GameTreeBlock>("tree-layout", "gameTree", "expanded"), staged.Reference);
        var one = Assert.Single(f.Staged);
        Assert.Equal("gameTree", one.Kind);

        // Equivalent via DefineJson with raw skills/*.json wrapper
        var h = Boot();
        var fromWrapped = BootDefinitions.For(h).DefineJson("gameTree", "expanded", $$"""
            {
              "gameTree": {
                "nodes": [ { "guid": "{{SampleNodeGuid}}", "name": "custom_start", "position": [1800, 2200], "entry": true, "cost": 2, "iconFile": "icons/custom.png", "iconInactiveFile": "icons/grey.png" } ],
                "edits": [ { "node": "0x81d8b64f", "position": [3000, 4000], "cost": 1, "iconInactiveFile": "icons/other.png" } ],
                "labels": [ { "name": "alchemy", "text": "ALCHEMY", "position": [1800, 2000] } ]
              }
            }
            """);
        Assert.True(fromWrapped.Ok, fromWrapped.Reason);

        var modDir = Path.Combine(Path.GetTempPath(), "kiln-gametree-boot-" + Guid.NewGuid().ToString("N"));
        var lowered = JsonNode.Parse(BootLowering.LowerOwner(Request(f.Staged, modDir)))!.AsObject();
        Assert.True(lowered["ok"]!.GetValue<bool>(), (string?)lowered["reason"]);
        Assert.Equal(["gameTree/expanded"], lowered["definitions"]!.AsArray().Select(x => (string)x!));
        var doc = Assert.Single(lowered["docs"]!["skills"]!.AsArray())!;
        Assert.Equal("expanded", (string?)doc["key"]);
        var payload = doc["document"]!.AsObject();
        Assert.Single(payload["nodes"]!.AsArray());
        Assert.Single(payload["edits"]!.AsArray());
        Assert.Single(payload["labels"]!.AsArray());
        var expectedIcon = Path.GetFullPath(Path.Combine(modDir, "icons/custom.png"));
        Assert.Equal(expectedIcon, (string?)payload["nodes"]![0]!["iconFile"]);
        Assert.Equal(Path.GetFullPath(Path.Combine(modDir, "icons/grey.png")), (string?)payload["nodes"]![0]!["iconInactiveFile"]);
        Assert.Equal(Path.GetFullPath(Path.Combine(modDir, "icons/other.png")), (string?)payload["edits"]![0]!["iconInactiveFile"]);
        Assert.Null(payload["edits"]![0]!["iconFile"]);
        Assert.Empty(lowered["docs"]!["content"]!.AsArray());
    }

    [Fact]
    public void Empty_gameTree_block_is_refused_at_staging()
    {
        var d = BootDefinitions.For(Boot());
        Assert.Throws<ArgumentException>(() => d.Define("empty", new GameTreeBlock()));
        Assert.Throws<ArgumentException>(() => d.DefineJson("gameTree", "empty", "{}"));
        Assert.Throws<ArgumentException>(() => d.DefineJson("gameTree", "bad", """{"nodes":"not-an-array"}"""));
    }
}
