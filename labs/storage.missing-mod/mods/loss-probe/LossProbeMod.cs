// Lab probe: does a mod's placed chest, with its items, survive a start without that mod?
// task.txt in this mod's data folder says what a start does:
//   place      founds a base if the world has none, places loss-chest's box and beside it the game's small chest, fills both, saves, looks
//   look       looks at both places, asks for a save, looks again
//   look-only  looks twice within seconds and saves nothing (the scenario ends the server before the first autosave, 30 s)
// Every look is one log line "loss-probe: LOOK {json}", the last line is "loss-probe: DONE". It judges nothing.
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Kiln;

namespace LossProbe;

public sealed class LossProbeMod : Mod
{
    private const string ModChest = "loss-chest.box.prop", GameChest = "Prop_Decoration_T1_Storage_24";
    private const string Twigs = "Material_T1_Twigs", Charcoal = "Material_T1_Charcoal", Logs = "Material_T1_Wood_Logs", Scraps = "Material_T1_Metal_Scraps";
    private static readonly string[] Known = [Twigs, Charcoal, Logs, Scraps];
    private static readonly (string Chest, string Template, (string Item, int Count)[] Fill)[] Plan =
        [("mod", ModChest, [(Twigs, 17), (Charcoal, 5)]), ("game", GameChest, [(Logs, 23), (Scraps, 3)])];
    private static readonly BuildOptions InBases = new() { Flags = BuildFlags.InBases };

    private void Say(string s) => Log.Info($"loss-probe: {s}");

    public override void OnLoad() => _ = Run();

    private async Task Steps(int n)
    {
        for (var i = 0; i < n; i++) await Context.Scheduler.NextTick();
    }

    private async Task Run()
    {
        try
        {
            var task = File.ReadAllText(Path.Combine(Context.DataDirectory, "task.txt")).Trim();
            var file = Path.Combine(Context.DataDirectory, "placed.json");
            Say($"TASK {task}");
            while (!(Spawn.WorldRunning && Build.Available && Build.Grid is not null)) await Context.Scheduler.NextTick();
            await Steps(120);
            if (task == "place") await Place(file);
            var placed = JsonNode.Parse(File.ReadAllText(file))!.AsObject();
            Look("first", placed);
            await Steps(task == "look-only" ? 180 : 420);
            Look("later", placed);
            if (task != "look-only")
            {
                var r = await Saves.Request();
                Say($"SAVED {JsonSerializer.Serialize(new { r.Success, r.Revision, r.Error })}");
                await Steps(60);
                Look("after the save", placed);
            }
            Say("DONE");
        }
        catch (Exception e) { Log.Error($"loss-probe: FAILED {e}"); }
    }

    private async Task Place(string file)
    {
        var at = await Base();
        var placed = new JsonObject();
        var x = at.X - 2;
        foreach (var (chest, template, fill) in Plan)
        {
            var guid = (Content.Templates.Get(template) ?? throw new InvalidOperationException($"no template {template}")).Guid;
            var e = Build.PlaceProp(guid, new WorldPosition(x, at.Y, at.Z + 5), null, 0, InBases);
            x += 3;
            await Steps(30);
            var p = World.Position(e) ?? throw new InvalidOperationException($"{template} was not placed");
            foreach (var (item, count) in fill)
            {
                var r = await Items.Give(e, item, count);
                if (r.Status != ItemsStatus.Done || r.Done != count) throw new InvalidOperationException($"give {count} {item} to the {chest} chest: {r.Status} {r.Done} {r.Message}");
            }
            placed[chest] = new JsonObject { ["template"] = guid.ToString(), ["name"] = template, ["at"] = new JsonArray(p.X, p.Y, p.Z) };
            Say($"PLACED {chest} {e} {template} {guid} at {p.X.ToString(CultureInfo.InvariantCulture)}, {p.Y.ToString(CultureInfo.InvariantCulture)}, {p.Z.ToString(CultureInfo.InvariantCulture)}");
        }
        Directory.CreateDirectory(Context.DataDirectory);
        File.WriteAllText(file, placed.ToJsonString());
    }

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
            Say($"founded a base with {altar.Name}: {e}");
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

    private static WorldPosition At(JsonNode where) => new((double)where["at"]![0]!, (double)where["at"]![1]!, (double)where["at"]![2]!);

    // What an entity is and holds, in the game's own terms: item names where this probe knows them, else the item's number.
    private static JsonObject Describe(EntityId e)
    {
        var names = Known.Select(n => (n, Content.Items.Get(n)?.Id)).Where(x => x.Id is not null).ToDictionary(x => x.Id!.Value, x => x.n);
        var info = Spawn.Inspect(e);
        var items = new JsonObject();
        var read = Items.Read(e);
        foreach (var s in read?.Slots ?? [])
        {
            if (s.IsEmpty) continue;
            var name = names.GetValueOrDefault(s.Item.Value, $"0x{s.Item.Value:x8}");
            items[name] = ((int?)items[name] ?? 0) + s.Count;
        }
        return new JsonObject { ["entity"] = e.Value, ["template"] = info?.Template?.ToString(), ["name"] = info?.TemplateName, ["inventory"] = read?.Initialized, ["items"] = items };
    }

    private void Look(string when, JsonObject placed)
    {
        var chests = new JsonObject();
        foreach (var (chest, where) in placed)
        {
            var guid = Guid.Parse((string)where!["template"]!);
            var there = new JsonArray();
            string? error = null;
            try { foreach (var e in Spawn.Find(guid, At(where), 0.5, 4)) there.Add(Describe(e)); }
            catch (Exception e) { error = $"{e.GetType().Name}: {e.Message}"; }  // a template this game does not know may be refused: "near" still tells
            chests[chest] = new JsonObject { ["known"] = Content.Templates.Any(t => t.Guid == guid), ["there"] = there, ["error"] = error };
        }
        // Anything with an inventory near either place, whatever its template is called now: a chest whose template is unknown would show here.
        var near = new JsonArray();
        foreach (var e in placed.SelectMany(p => Nearby.Within(Items.FindInventories(InventoryKinds.All), At(p.Value!), 1.0)).Distinct()) near.Add(Describe(e));
        Say("LOOK " + new JsonObject
        {
            ["when"] = when, ["world"] = Saves.WorldId, ["revision"] = Saves.Status?.Revision, ["entities"] = World.EntityCount,
            ["bases"] = Build.Bases.Count(b => !b.Abandoned), ["chests"] = chests, ["near"] = near,
        }.ToJsonString());
    }
}
