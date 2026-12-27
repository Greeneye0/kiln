// SPDX-License-Identifier: MIT
using System.Text.Json.Nodes;
using Xunit;

namespace Kiln.PlayerTests;

public sealed class GameTreeSnapshotTests
{
    private const string SampleSnapshotJson = """
        {
          "nodes": [
            {"index":0,"id":"0x00000010","type":"Root","class":"Neutral","cost":0,"maxLevel":0,"levelIndex":-1,"x":2000,"y":2000,"nameTag":"0x00000001","descTag":"0x00000002","isRoot":true,"in":[],"out":["0x00000020"]},
            {"index":1,"id":"0x00000020","type":"Attribute","class":"Mage","cost":1,"maxLevel":3,"levelIndex":0,"x":2150,"y":2000,"nameTag":"0x00000003","descTag":"0x00000004","isRoot":false,"in":["0x00000010"],"out":[]}
          ],
          "links": [
            {"id":"0x00000100","from":"0x00000010","to":"0x00000020","bidirectional":true}
          ],
          "roots": ["0x00000010"]
        }
        """;

    [Fact]
    public void Snapshot_reads_each_picture_and_accepts_an_older_report()
    {
        var doc = JsonNode.Parse(SampleSnapshotJson)!;
        var node = doc["nodes"]![1]!;
        var active = Guid.NewGuid();
        var grey = Guid.NewGuid();
        node["icon"] = active.ToString();
        node["iconInactive"] = grey.ToString();
        var tree = GameTreeSnapshot.Parse(doc.ToJsonString());
        Assert.Equal(active, tree.Nodes[1].Icon);
        Assert.Equal(grey, tree.Nodes[1].IconInactive);
        Assert.Null(tree.Nodes[0].Icon);
        Assert.Null(tree.Nodes[0].IconInactive);
    }

    [Fact]
    public void Parse_reads_nodes_links_roots_and_positions()
    {
        var snap = GameTreeSnapshot.Parse(SampleSnapshotJson);
        Assert.Equal(2, snap.Nodes.Count);
        Assert.Single(snap.Links);
        Assert.Equal([0x10u], snap.Roots);

        var root = snap.FindNode(0x10);
        Assert.NotNull(root);
        Assert.True(root.IsRoot);
        Assert.Equal("Root", root.Type);
        Assert.Equal((2000f, 2000f), root.Position);
        Assert.Equal([0x20u], root.Outgoing);
        Assert.False(string.IsNullOrWhiteSpace(root.DisplayName));

        var attr = snap.FindNode(0x20);
        Assert.NotNull(attr);
        Assert.False(attr.IsRoot);
        Assert.Equal("Mage", attr.Class);
        Assert.Equal(3, attr.MaxLevel);
        Assert.Equal(0, attr.LevelIndex);
        Assert.Equal([0x10u], attr.Incoming);
    }

    [Fact]
    public void GameTreeLayout_reads_base_and_submits_non_cached_position_and_label_edits()
    {
        var captured = new List<JsonObject>();
        var ctx = new GameTreeContext(
            "layout-mod",
            ModSide.Server,
            owner: 42,
            directory: "/tmp/layout-mod",
            baseTreeReader: () => SampleSnapshotJson,
            defineWriter: json =>
            {
                var doc = JsonNode.Parse(json)!.AsObject();
                captured.Add(doc);
                if (doc["edits"] is JsonArray ea)
                {
                    var repEdits = new JsonArray();
                    foreach (var e in ea.OfType<JsonObject>())
                        repEdits.Add(new JsonObject { ["node"] = e["node"]?.GetValue<string>(), ["state"] = "defined" });
                    return new JsonObject { ["ok"] = true, ["edits"] = repEdits }.ToJsonString();
                }
                if (doc["labels"] is JsonArray la)
                {
                    var repLabels = new JsonArray();
                    foreach (var _ in la) repLabels.Add(new JsonObject { ["state"] = "defined" });
                    return new JsonObject { ["ok"] = true, ["labels"] = repLabels }.ToJsonString();
                }
                return """{"ok":true}""";
            });

        var layout = GameTree.For(ctx);
        Assert.Equal(2, layout.Base.Nodes.Count);

        var posRes = layout.SetPosition(0x20, 2400f, 2100f);
        Assert.Equal(0x20u, posRes.Node);
        Assert.Equal("defined", posRes.State);

        var moveRes = layout.Move(0x20, 50f, -25f);
        Assert.Equal("defined", moveRes.State);

        var lblCount = layout.SetLabels(GameTreeLabelEdit.NewLabel("arcane", "ARCANE", (2400f, 1900f)));
        Assert.Equal(1, lblCount);

        Assert.Equal(2, layout.AppliedEdits.Count);
        Assert.Single(layout.AppliedLabels);
        Assert.Equal(3, captured.Count);
        foreach (var doc in captured)
        {
            Assert.Equal("layout-mod", doc["mod"]?.GetValue<string>());
            Assert.False(doc["cache"]!.GetValue<bool>());
        }

        ctx.Close();
        Assert.Throws<InvalidOperationException>(() => layout.SetPosition(0x20, 100f, 100f));
        Assert.Throws<InvalidOperationException>(() => GameTree.For(ctx));
    }
}
