// SPDX-License-Identifier: MIT
// Lab test: furniture of the game that holds items (blocks/furniture.json and two more here) or can be sat on. It writes pieces.json, how every such piece
// stands, whenever that changed, and uses.txt, a line for each accepted use. ../drive.py leaves this mod out of some starts.
using System.Text.Json.Nodes;
using Kiln;

namespace FurnitureRulesTest;

public sealed class FurnitureRulesTestMod : Mod
{
    private readonly List<BlockHandle<GameFurnitureBlock>> _blocks = [];
    private string _last = "";

    public override void OnLoad()
    {
        _blocks.Add(Blocks.Define("shelves", new GameFurnitureBlock { Pieces = ["Prop_Decoration_T1_Shelf_Carved_Wooden"], Holds = new FurnitureStorage { Slots = 8 } }));
        _blocks.Add(Blocks.Define("cupboards", new GameFurnitureBlock
        {
            Pieces = ["Prop_Decoration_T2_Cupboard_Large_*"], Holds = new FurnitureStorage { Slots = 120, WindowTitle = "Everything", CraftingStock = true },
        }));
        Context.Tick.Post += OnPost;
    }

    public override void OnUnload() => Context.Tick.Post -= OnPost;

    private void OnPost(in TickInfo tick)
    {
        if (_blocks.Count == 2)
        {
            // the data file's blocks are there after OnLoad
            foreach (var name in new[] { "cabinets", "tubs" })
                if (Blocks.Find(name) is BlockHandle<GameFurnitureBlock> b)
                {
                    _blocks.Add(b);
                    GameFurniture.OnUse(b, use => File.AppendAllText(Path.Combine(Context.DataDirectory, "uses.txt"), $"{use.Entity.Value} {use.Block}\n"));
                }
        }
        if (tick.Step % 15 != 0 || !Spawn.WorldRunning) return;
        var all = new JsonArray();
        foreach (var p in _blocks.SelectMany(GameFurniture.Placed).OrderBy(p => p.Entity.Value))
            all.Add(new JsonObject { ["entity"] = p.Entity.Value, ["block"] = p.Block, ["item"] = p.Item.Value, ["status"] = p.Status.ToString(), ["why"] = p.Why, ["name"] = p.DisplayName });
        var now = all.ToJsonString();
        if (now == _last) return;
        _last = now;
        var path = Path.Combine(Context.DataDirectory, "pieces.json");
        File.WriteAllText(path + ".new", now);
        File.Move(path + ".new", path, true);
    }
}
