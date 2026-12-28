// SPDX-License-Identifier: MIT
// Lab probe: are items that a data pack adds through the `items` registry in a server's world before its save is read, and do copies of
// them in a chest come back? (The game loads its own items in the world's first steps, seconds before the save.)
// task.txt in this mod's data folder says what a start does:
//   place  founds a base, puts a chest there with some logs, and then does what `give` does
//   give   puts one of each of wardrobe-pack's items into the chest, and one of the item each is like
//   look   gives nothing
// Every start looks at the chest, saves, and looks again. Lines: ENTERED {json} (the first step at which each item is in the world or
// refused), GIVE {json}, LOOK {json}, then DONE. It judges nothing.
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Kiln;

namespace WardrobeProbe;

public sealed class WardrobeProbeMod : Mod
{
    private const string Box = "Prop_Decoration_T1_Storage_24", Logs = "Material_T1_Wood_Logs";
    private static readonly (string Name, string RegistryId, string Like)[] Wanted =
        [("chest", "wardrobe-pack:plain_chest", "Armor_T4_Ranger_Adventurer_Chest_Loot"), ("gem", "wardrobe-pack:poison_gem", "T1_Gem_GemOfBleeding")];
    private static readonly BuildOptions InBases = new() { Flags = BuildFlags.InBases };

    private bool _waits = true;

    private void Say(string s) => Log.Info($"wardrobe-probe: {s}");

    private string PlacedFile => Path.Combine(Context.DataDirectory, "placed.json");

    public override void OnLoad()
    {
        Context.Tick.Pre += (in TickInfo t) =>
        {
            if (!_waits) return;
            var save = Saves.Status?.State;
            if (save == "loading" && Wanted.Any(w => Def(w.RegistryId)?.State == "pending")) return;
            _waits = false;
            Say("ENTERED " + new JsonObject { ["step"] = t.Step, ["save"] = save, ["items"] = States() }.ToJsonString());
        };
        _ = Run();
    }

    private static ContentDefinition? Def(string registryId) =>
        NewContent.Definitions().FirstOrDefault(d => d.Kind == ContentKind.Items && d.DefinitionJson is { } json && (string?)JsonNode.Parse(json)?["registryId"] == registryId);

    private static JsonObject States()
    {
        var all = new JsonObject();
        foreach (var (name, id, _) in Wanted)
            all[name] = Def(id) is { } d ? new JsonObject { ["state"] = d.State, ["worlds"] = new JsonArray([.. d.Worlds.Select(w => (JsonNode)w)]), ["problem"] = d.Problem } : null;
        return all;
    }

    private async Task Steps(int n)
    {
        for (var i = 0; i < n; i++) await Context.Scheduler.NextTick();
    }

    private async Task Run()
    {
        try
        {
            var task = File.ReadAllText(Path.Combine(Context.DataDirectory, "task.txt")).Trim();
            Say($"TASK {task}");
            while (!(Spawn.WorldRunning && Build.Available && Build.Grid is not null && Items.All.Count > 0)) await Context.Scheduler.NextTick();
            await Steps(120);
            if (task == "place") await Place();
            if (task is "place" or "give") await Give();
            await Steps(120);
            Look("first");
            var r = await Saves.Request();
            Say($"SAVED {JsonSerializer.Serialize(new { r.Success, r.Revision, r.Error })}");
            await Steps(60);
            Look("after the save");
            Say("DONE");
        }
        catch (Exception e) { Log.Error($"wardrobe-probe: FAILED {e}"); }
    }

    private async Task Place()
    {
        var at = await Base();
        var guid = (Content.Templates.Get(Box) ?? throw new InvalidOperationException($"no template {Box}")).Guid;
        var e = Build.PlaceProp(guid, new WorldPosition(at.X - 2, at.Y, at.Z + 5), null, 0, InBases);
        await Steps(30);
        var p = World.Position(e) ?? throw new InvalidOperationException("the chest was not placed");
        Directory.CreateDirectory(Context.DataDirectory);
        File.WriteAllText(PlacedFile, new JsonObject { ["template"] = guid.ToString(), ["at"] = new JsonArray(p.X, p.Y, p.Z) }.ToJsonString());
        var r = await Items.Give(e, Logs, 23);
        if (r.Status != ItemsStatus.Done || r.Done != 23) throw new InvalidOperationException($"give 23 logs: {r.Status} {r.Message}");
    }

    private async Task Give()
    {
        foreach (var (name, id, like) in Wanted)
        {
            var own = Def(id)?.Id ?? 0;
            var ours = own == 0 ? null : await Items.Give(Chest(), new ItemId(own), 1);
            var likes = await Items.Give(Chest(), like, 1);
            Say("GIVE " + new JsonObject { ["item"] = name, ["own"] = ours?.Status.ToString(), ["why"] = ours?.Message, ["like"] = likes.Status.ToString() }.ToJsonString());
        }
    }

    private EntityId Chest()
    {
        var where = JsonNode.Parse(File.ReadAllText(PlacedFile))!;
        var at = new WorldPosition((double)where["at"]![0]!, (double)where["at"]![1]!, (double)where["at"]![2]!);
        return Spawn.Find(Guid.Parse((string)where["template"]!), at, 0.5, 4) is [var e, ..] ? e : EntityId.None;
    }

    // What the chest holds: the pack's items and those they are like by this probe's names, others by the game's, and what kind of gear each is.
    private void Look(string when)
    {
        var names = Wanted.SelectMany(w => new[] { (Id: Def(w.RegistryId)?.Id ?? 0, w.Name), (Id: Items.Lookup(w.Like)?.Id.Value ?? 0, Name: $"like the {w.Name}") })
            .Where(x => x.Id != 0).ToDictionary(x => x.Id, x => x.Name);
        var chest = Chest();
        var read = chest.IsNone ? null : Items.Read(chest);
        var slots = new JsonArray();
        foreach (var s in read?.Slots ?? [])
        {
            if (s.IsEmpty) continue;
            var g = s.Ref.IsNone ? null : Items.GearOf(s.Ref);
            slots.Add(new JsonObject
            {
                ["item"] = names.GetValueOrDefault(s.Item.Value) ?? Items.Get(s.Item)?.Name ?? $"0x{s.Item.Value:x8}", ["count"] = s.Count,
                ["shown"] = Items.DisplayName(s.Item), ["gear"] = g is null ? null : $"level {g.Level} of {g.TypeLevelMin} to {g.TypeLevelMax}, {g.Enhancements} perks",
            });
        }
        Say("LOOK " + new JsonObject
        {
            ["when"] = when, ["world"] = Saves.WorldId, ["revision"] = Saves.Status?.Revision, ["chest"] = read?.Initialized, ["slots"] = slots, ["items"] = States(),
        }.ToJsonString());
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
        throw new InvalidOperationException($"no ground at {x.ToString(CultureInfo.InvariantCulture)}, {z.ToString(CultureInfo.InvariantCulture)}");
    }
}
