// SPDX-License-Identifier: MIT
// Lab test: what the game keeps of a storage box that stands for a cabinet in a save (the item of a cabinet as its
// UsedItem, other slots than the box has by itself). task.json in this mod's data folder says what a start does:
//   { "start": 1, "place": true, "slots": true }   slots: the boxes have the cabinets' slots while this start runs
// Every start looks, saves and looks again, and writes look-<start>.json as its last deed. It judges nothing: drive.py does.
using System.Text.Json;
using System.Text.Json.Nodes;
using Kiln;

namespace FurnitureBoxesTest;

public sealed class FurnitureBoxesTestMod : Mod
{
    private const string Cabinet = "Prop_Decoration_T1_Cabinet_Carved_Wooden_Large";
    // name, the game's box, the slots a cabinet would have (0: the box as it is, placed by its own item)
    private static readonly (string Name, Guid Box, int Slots)[] Boxes =
    [
        ("8 in 16", Guid.Parse("669facd1-dc9a-41ab-8fa5-6b9f98c6a382"), 8),
        ("plain 24", Guid.Parse("65baa890-022a-454b-9cb7-b92cb8c06cd4"), 0),
        ("48 in 56", Guid.Parse("fae7a62e-bc70-4d64-b55a-8d222c152f3a"), 48),
        ("120 in 72", Guid.Parse("bc834cbd-58f1-494a-97fb-0dc0248eb738"), 120),
    ];
    private static readonly BuildOptions InBases = new() { Flags = BuildFlags.InBases };

    public override void OnLoad()
    {
        var task = JsonNode.Parse(File.ReadAllText(Path.Combine(Context.DataDirectory, "task.json")))!;
        if ((bool)task["slots"]!)
            Content.OnReady(_ =>
            {
                foreach (var (_, box, slots) in Boxes)
                {
                    if (slots == 0) continue;
                    var t = Content.Templates.Get(box)!;
                    t.Set("InventorySetup.genericSlotCount", slots);
                    t.Set("InventorySetup.availableSlotCount", slots);
                    try { t.Set("InventorySetupOverwrite.genericSlotCount", slots); }
                    catch (KeyNotFoundException) { }  // this box has none
                }
            });
        _ = Run((int)task["start"]!, (bool)task["place"]!);
    }

    private async Task Steps(int n)
    {
        for (var i = 0; i < n; i++) await Context.Scheduler.NextTick();
    }

    private async Task Run(int start, bool place)
    {
        var told = new JsonObject { ["start"] = start };
        try
        {
            var file = Path.Combine(Context.DataDirectory, "placed.json");
            while (!(Spawn.WorldRunning && Build.Available && Build.Grid is not null && Content.Ready && Items.All.Count > 0)) await Steps(1);
            await Steps(120);
            if (place) await Place(file);
            var placed = JsonNode.Parse(File.ReadAllText(file))!.AsObject();
            told["first"] = Look(placed);
            await Steps(60);
            var r = await Saves.Request();
            told["saved"] = r.Success ? r.Revision : throw new InvalidOperationException($"not saved: {r.Error}");
            await Steps(60);
            told["later"] = Look(placed);
        }
        catch (Exception e) { told["error"] = e.ToString(); }
        var path = Path.Combine(Context.DataDirectory, $"look-{start}.json");
        File.WriteAllText(path + ".new", told.ToJsonString());
        File.Move(path + ".new", path, true);
        Log.Info($"furniture-boxes-test: DONE {start}");
    }

    private async Task Place(string file)
    {
        var at = await Base();
        var cabinet = Content.ItemData.Get(Cabinet)?.Id ?? throw new InvalidOperationException($"no item {Cabinet}");
        var items = Items.All.Where(i => !i.IsBlueprint).OrderBy(i => i.Id.Value * 2654435761u).ToList();
        var placed = new JsonObject();
        var x = at.X - 5;
        foreach (var (name, box, slots) in Boxes)
        {
            var e = Build.PlaceProp(box, new WorldPosition(x, at.Y, at.Z + 5), null, slots == 0 ? 0 : cabinet, InBases);
            x += 3;
            await Steps(30);
            var p = World.Position(e) ?? throw new InvalidOperationException($"{name} was not placed");
            // a stack of another item in every slot, gear among them
            var room = Items.Read(e)!.Slots.Count;
            for (var i = 0; i < items.Count && Items.Read(e)!.UsedSlots < room; i++)
                await Items.Give(e, items[i].Id, Math.Min(items[i].MaxStack, 1 + i % 7), options: GiveOptions.NoMerge);
            placed[name] = new JsonObject { ["box"] = box.ToString(), ["at"] = new JsonArray(p.X, p.Y, p.Z) };
        }
        File.WriteAllText(file, placed.ToJsonString());
    }

    private static JsonObject Look(JsonObject placed)
    {
        var all = new JsonObject();
        foreach (var (name, where) in placed)
        {
            var at = where!["at"]!;
            var here = new WorldPosition((double)at[0]!, (double)at[1]!, (double)at[2]!);
            var there = new JsonArray();
            foreach (var e in Spawn.Find(Guid.Parse((string)where["box"]!), here, 0.5, 8))
            {
                var held = Items.Read(e)!;
                var stacks = new JsonArray();
                for (var i = 0; i < held.Slots.Count; i++)
                    if (held.Slots[i] is { IsEmpty: false } s)
                        stacks.Add(new JsonArray(i, s.Item.Value, s.Count, s.Level, s.Rarity?.ToString(), s.ItemState, s.IsGear));
                there.Add(new JsonObject
                {
                    ["entity"] = e.Value, ["slots"] = held.Slots.Count, ["generic"] = held.GenericSlots,
                    ["used_item"] = World.TryRead<uint>(e, "UsedItem", out var item) ? item : null, ["stacks"] = stacks,
                });
            }
            all[name] = there;
        }
        return all;
    }

    private async Task<WorldPosition> Base()
    {
        static bool IsBase(GameDataEntry t)
        {
            try { return t.GetJson("BaseIdComponent") != null; }
            catch (KeyNotFoundException) { return false; }
        }
        if (!Build.Bases.Any(b => !b.Abandoned))
        {
            var altar = Content.Templates.Where(t => t.Name.Contains("Altar", StringComparison.OrdinalIgnoreCase) && IsBase(t)).OrderBy(t => t.Name, StringComparer.Ordinal).First();
            var e = Build.PlaceProp(altar.Guid, await Ground(3800, 1434), null, 0, new BuildOptions { Flags = BuildFlags.AllowAltars | BuildFlags.InBases });
            for (var n = 0; n < 600 && !Build.Bases.Any(b => b.Altar == e && !b.Abandoned); n++) await Steps(1);
        }
        var home = Build.Bases.First(b => !b.Abandoned);
        for (var n = 0; n < 600 && World.Position(home.Altar) is null; n++) await Steps(1);
        return World.Position(home.Altar) ?? throw new InvalidOperationException("the base's altar has no position");
    }

    private static async Task<WorldPosition> Ground(double x, double z)
    {
        var box = Build.BoxBetween(new WorldPosition(x, 700, z), new WorldPosition(x, 1100, z));
        var cells = await Build.ReadAsync(box);
        for (var y = box.SizeY - 1; y >= 0; y--)
            if (cells[box.Index(0, y, 0)] is { Fill: > 0, Material: > 0 and < 128 } c)
                return new WorldPosition(x, Build.CornerOf(new CellPos(box.X, box.Y + y, box.Z)).Y + c.Fill / 255.0 * 0.5 + 0.05, z);
        throw new InvalidOperationException($"no ground at {x}, {z}");
    }
}
