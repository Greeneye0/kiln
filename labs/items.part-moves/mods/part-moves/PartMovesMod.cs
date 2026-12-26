// Lab probe: part of a big stack moves in one call, and nothing is doubled or gone. content/stacks.json raises the stack size of six
// plain items.
//   /pm make    founds a base if the world has none, places the game's small chest, gives the bot and the chest their stacks, does
//               the moves one after another, saves the world
//   /pm look    what both hold now (after a restart too: data/chest.json says where the chest stands)
// Every outcome is a kiln.log line "part-moves: KIND {json}". A cell is [page in the read's order, index, item name, count, item
// entity]; every filled cell of an owner is listed, whatever is in it. The probe judges nothing.
using System.Globalization;
using System.Text.Json.Nodes;
using Kiln;

namespace PartMoves;

public sealed class PartMovesMod : Mod
{
    private const string Chest = "Prop_Decoration_T1_Storage_24", Sword = "Weapon_T1_1H_Sword_01";
    private const string A = "Material_T1_Wood_Logs", B = "Material_T1_Twigs", C = "Material_T1_Charcoal", D = "Material_T1_Metal_Scraps",
        W = "Material_T1_String", F = "Material_T1_Resin";
    private static readonly string[] Known = [A, B, C, D, W, F, Sword];
    private IDisposable? _cmd;
    private EntityId _bot, _chest;

    private void Say(string kind, JsonNode o) => Log.Info($"part-moves: {kind} {o.ToJsonString()}");

    public override void OnLoad()
    {
        _cmd = Commands.Register("pm", c =>
        {
            var what = c.Args.Count == 1 ? c.Args[0] : "";
            if (what is not ("make" or "look") || c.Source.Player.IsNone)
            {
                c.Reply("pm refused: /pm make or /pm look, by a player");
                return;
            }
            _bot = c.Source.Player;
            _ = Run(what);
            c.Reply($"pm {what} started");
        }, CommandPermission.Admin, usage: "make|look", description: "part-moves (the lab bot only)");
        Log.Info("part-moves: ready");
    }

    public override void OnUnload() => _cmd?.Dispose();

    private async Task Run(string what)
    {
        try
        {
            if (what == "make") await Make();
            else Look();
            Say("DONE", new JsonObject { ["what"] = what });
        }
        catch (Exception e) when (e is not OutOfMemoryException) { Say("FAILED", new JsonObject { ["what"] = what, ["error"] = $"{e.GetType().Name}: {e.Message}" }); }
    }

    private async Task Steps(int n)
    {
        for (var i = 0; i < n; i++) await Context.Scheduler.NextTick();
    }

    private string DataFile => Path.Combine(Context.DataDirectory, "chest.json");

    private async Task Make()
    {
        var at = await Base();
        var guid = (Content.Templates.Get(Chest) ?? throw new InvalidOperationException($"no template {Chest}")).Guid;
        _chest = Build.PlaceProp(guid, new WorldPosition(at.X - 2, at.Y, at.Z + 5), null, 0, new BuildOptions { Flags = BuildFlags.InBases });
        await Steps(30);
        var p = World.Position(_chest) ?? throw new InvalidOperationException("the chest was not placed");
        Directory.CreateDirectory(Context.DataDirectory);
        File.WriteAllText(DataFile, new JsonObject { ["template"] = guid.ToString(), ["at"] = new JsonArray(p.X, p.Y, p.Z) }.ToJsonString());
        Say("START", Both());

        foreach (var (item, count) in new[] { (A, 600), (B, 600), (C, 600), (D, 600), (W, 1550), (F, 100), (Sword, 1) }) await Give(_bot, item, count);
        foreach (var (item, count) in new[] { (B, 100), (D, 950) }) await Give(_chest, item, count);
        await Steps(30);
        Say("GIVEN", Both());

        // the ones asked for: 300 of 600 in one call
        await Step("empty chest slot", () => Items.Move(_bot, Cell(_bot, A).Slot, _chest, 300, toSlot: Free(_chest).Slot));
        await Step("onto 100 in the chest", () => Items.Move(_bot, Cell(_bot, B).Slot, _chest, 300, toSlot: Cell(_chest, B).Slot));
        await Step("within the backpack", () => Items.MoveWithin(_bot, Cell(_bot, C), Free(_bot, Cell(_bot, C)), 300));
        // one that does not fit: 300 onto 950 of 1000. The checked move takes the named slot or nothing, the plain one fills it up first
        await Step("does not fit, checked", () => Items.MoveChecked(_bot, Cell(_bot, D), _chest, 300, Cell(_chest, D)));
        await Step("does not fit, plain", () => Items.Move(_bot, Cell(_bot, D).Slot, _chest, 300, toSlot: Cell(_chest, D).Slot));
        // empty F's backpack slot first so the 8-slot new-character backpack has a free slot for the within-backpack split of W
        await Step("below 128", () => Items.Move(_bot, Cell(_bot, F).Slot, _chest, 40, toSlot: Free(_chest).Slot));
        await Step("the whole rest", () => Items.Move(_bot, Cell(_bot, F).Slot, _chest));
        // the same within the backpack, which holds 1000 and 550: 100 of the full stack go away first, then 300 come onto its 900
        await Step("within, below 128", () => Items.MoveWithin(_bot, Cell(_bot, W, 1000), Free(_bot, Cell(_bot, W, 1000)), 100));
        await Step("within, does not fit", () => Items.MoveWithin(_bot, Cell(_bot, W, 550), Cell(_bot, W, 900), 300));
        // and back out of the chest, where Kiln chooses the place
        await Step("back to the player", () => Items.Move(_chest, Cell(_chest, B).Slot, _bot, 300));
        // as before the change (a given weapon lands on the action bar, so ActionBar allows moving it)
        await Step("gear", () => Items.Move(_bot, Cell(_bot, Sword).Slot, _chest, options: MoveOptions.ActionBar));

        var r = await Saves.Request();
        Say("SAVED", new JsonObject { ["ok"] = r.Success, ["revision"] = r.Revision, ["error"] = r.Error });
        await Steps(60);
        Say("LOOK", Both());
    }

    private void Look()
    {
        var o = JsonNode.Parse(File.ReadAllText(DataFile))!;
        var at = new WorldPosition((double)o["at"]![0]!, (double)o["at"]![1]!, (double)o["at"]![2]!);
        var there = Spawn.Find(Guid.Parse((string)o["template"]!), at, 0.5, 4).ToArray();
        if (there.Length != 1) throw new InvalidOperationException($"{there.Length} chests stand where one was placed");
        _chest = there[0];
        Say("LOOK", Both());
    }

    private async Task Give(EntityId who, string item, int count)
    {
        var r = await Items.Give(who, item, count);
        if (r.Status != ItemsStatus.Done || r.Done != count) throw new InvalidOperationException($"give {count} {item}: {r.Status} {r.Done} {r.Message}");
    }

    private async Task Step(string name, Func<Task<MoveResult>> move)
    {
        var o = new JsonObject { ["name"] = name, ["before"] = Both() };
        try
        {
            var r = await move();
            o["right_after"] = Both();
            o["status"] = r.Status.ToString();
            o["done"] = r.Done;
            o["requested"] = r.Requested;
            o["message"] = r.Message;
            o["changes"] = r.Changes.Sum(c => c.Amount);
        }
        catch (Exception e) when (e is not OutOfMemoryException) { o["error"] = $"{e.GetType().Name}: {e.Message}"; }
        await Steps(30);
        o["later"] = Both();
        Say("STEP", o);
    }

    // ---- what the two hold ----
    private static InventoryContents Read(EntityId who) =>
        Items.Read(who) is { Initialized: true } inv ? inv : throw new InvalidOperationException($"{who} has no inventory yet");

    private static InventorySlot Cell(EntityId who, string item, int count = 0)
    {
        var id = Content.Items.Get(item)!.Id;
        var found = Read(who).Slots.Where(s => !s.IsEmpty && s.Item.Value == id && (count == 0 || s.Count == count)).ToArray();
        return found.Length == 1 ? found[0] : throw new InvalidOperationException($"{found.Length} stacks of {item} {(count == 0 ? "" : $"with {count} ")}where one is meant");
    }

    // an empty ordinary cell; beside another one: on the same page, which is no action bar when a given item went there
    private static InventorySlot Free(EntityId who, InventorySlot? beside = null) =>
        Read(who).Slots.First(s => s.IsEmpty && s.Category == InventoryCategory.Generic && (beside is null || s.Slot.Inventory == beside.Slot.Inventory));

    private JsonObject Both() => new() { ["bot"] = Cells(_bot), ["chest"] = Cells(_chest) };

    private static JsonArray Cells(EntityId who)
    {
        var names = Known.Select(n => (n, Content.Items.Get(n)?.Id)).Where(x => x.Id is not null).ToDictionary(x => x.Id!.Value, x => x.n);
        var inv = Read(who);
        var pages = inv.Inventories.Select(i => i.Inventory).ToList();
        return new JsonArray(inv.Slots.Where(s => !s.Item.IsNone || s.Count != 0).Select(s => (JsonNode)new JsonArray(pages.IndexOf(s.Slot.Inventory), s.Slot.Index,
            names.GetValueOrDefault(s.Item.Value, "0x" + s.Item.Value.ToString("x8", CultureInfo.InvariantCulture)), s.Count, s.ItemEntity.Value)).ToArray());
    }

    // ---- the place ----
    private async Task<WorldPosition> Base()
    {
        if (!Build.Bases.Any(b => !b.Abandoned))
        {
            static bool IsBase(GameDataEntry t)
            {
                try { return t.GetJson("BaseIdComponent") != null; }
                catch (KeyNotFoundException) { return false; }
            }
            var altar = Content.Templates.Where(t => t.Name.Contains("Altar", StringComparison.OrdinalIgnoreCase) && IsBase(t)).OrderBy(t => t.Name, StringComparer.Ordinal).First();
            var e = Build.PlaceProp(altar.Guid, await Ground(3800, 1434), null, 0, new BuildOptions { Flags = BuildFlags.AllowAltars | BuildFlags.InBases });
            for (var n = 0; n < 600 && !Build.Bases.Any(b => b.Altar == e && !b.Abandoned); n++) await Steps(1);
            Say("BASE", new JsonObject { ["altar"] = altar.Name });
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
