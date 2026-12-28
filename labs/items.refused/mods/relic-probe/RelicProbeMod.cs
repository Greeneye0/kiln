// SPDX-License-Identifier: MIT
// Lab probe: where do items of a mod stay that a start of the server refuses? A bot runs these commands:
//   relic fill   founds a base, puts a chest, a Magic chest and a charcoal kiln there, and gives one of each of relic-pack's items to each of
//                them, to the player's bag and to their extra storage. The bag gets a second chest piece, which the player puts on. Each item
//                gets a value of this mod (InstanceData) that says where it was put        FILL { place: { item: status } }
//   relic look   what is in each place, with its level, perks and value                    LOOK { places: { place: [..] }, extra, name, worlds }
//   relic save   saves the world                                                           SAVED { revision }
// Each ends with DONE, or FAILED and why. Every start also says once, when the game goes on from loading, what the world had of the items in
// the last step before that: BEFORE { item: { state, worlds, problem, missing } }. It judges nothing.
using System.Text.Json.Nodes;
using Kiln;

namespace RelicProbe;

public sealed class RelicProbeMod : Mod
{
    private static readonly (string Name, string Id)[] Wanted = [("chest", "relic-pack:warm_chest"), ("gem", "relic-pack:dark_gem"), ("plain", "relic-pack:plain_gem")];
    private static readonly (string Place, string Template)[] Props =
        [("box", "Prop_Decoration_T1_Storage_24"), ("magic", "Prop_Decoration_T1_Storage_24_Magic"), ("station", "T1_Charcoal_Kiln_Factory")];
    private static readonly BuildOptions InBases = new() { Flags = BuildFlags.InBases };

    public sealed class Tag { public string Name { get; set; } = ""; }

    private readonly Dictionary<string, uint> _ids = [];
    private InstanceKey<Tag> _tag = null!;
    private PlayerStorage _extra = null!;
    private JsonObject? _before;
    private bool _loading = true, _busy;

    private string Placed => Path.Combine(Context.DataDirectory, "placed.json");

    private void Say(string kind, JsonObject what) => Log.Info($"{kind} {what.ToJsonString()}");

    public override void OnLoad()
    {
        _tag = InstanceData.Key<Tag>("tag");
        _extra = Items.RegisterPlayerStorage("relics", 8, StorageFilter.Any);
        Commands.Register("relic", Run, CommandPermission.Everyone, "fill|look|save", "lab: keeps relic-pack's items in several places and says what is there");
        Context.Tick.Pre += (in TickInfo _) =>
        {
            if (!_loading) return;
            if (Saves.Status?.State == "loading") _before = States();
            else if (_before is not null)
            {
                _loading = false;
                Say("BEFORE", _before);
            }
        };
    }

    // its id is the FNV-1a of its GUID, which its registry id gives: the same in every start
    private JsonObject States()
    {
        var all = new JsonObject();
        foreach (var d in NewContent.Definitions())
        {
            if (d.Kind != ContentKind.Items || d.DefinitionJson is not { } json) continue;
            var id = (string?)JsonNode.Parse(json)?["registryId"];
            if (Wanted.FirstOrDefault(w => w.Id == id).Name is not { } name) continue;
            _ids[name] = d.Id;
            all[name] = new JsonObject { ["state"] = d.State, ["worlds"] = new JsonArray([.. d.Worlds.Select(w => (JsonNode)w)]), ["problem"] = d.Problem, ["missing"] = d.IsPlaceholder };
        }
        return all;
    }

    private void Run(CommandContext c)
    {
        var player = c.Source.IsPlayer ? c.Source.Player : throw new CommandException("a player's command");
        if (_busy) throw new CommandException("the last command still runs");
        _busy = true;
        _ = Finish(async () =>
        {
            for (var n = 0; n < 600 && Items.All.Count == 0; n++) await Steps(1);
            States();
            switch (c.Args.FirstOrDefault())
            {
                case "fill": await Fill(player); break;
                case "look": await Look(player); break;
                case "save":
                    var r = await Saves.Request();
                    if (!r.Success) throw new InvalidOperationException($"not saved: {r.Error}");
                    Say("SAVED", new() { ["revision"] = r.Revision });
                    break;
                default: throw new ArgumentException("relic fill, look or save");
            }
        });
    }

    private async Task Finish(Func<Task> work)
    {
        try
        {
            await work();
            Log.Info("DONE");
        }
        catch (Exception e) { Log.Info($"FAILED {e.GetType().Name}: {e.Message.ReplaceLineEndings(" ")}"); }
        finally { _busy = false; }
    }

    private async Task Steps(int n)
    {
        for (var i = 0; i < n; i++) await Context.Scheduler.NextTick();
    }

    private async Task Fill(EntityId player)
    {
        var at = await Base();
        var placed = new JsonObject();
        var x = -4;
        foreach (var (place, template) in Props)
        {
            var guid = (Content.Templates.Get(template) ?? throw new InvalidOperationException($"no template {template}")).Guid;
            var e = Build.PlaceProp(guid, new WorldPosition(at.X + x, at.Y, at.Z + 5), null, 0, InBases);
            x += 4;
            await Steps(30);
            var p = World.Position(e) ?? throw new InvalidOperationException($"{template} was not placed");
            placed[place] = new JsonObject { ["template"] = guid.ToString(), ["at"] = new JsonArray(p.X, p.Y, p.Z) };
        }
        Directory.CreateDirectory(Context.DataDirectory);
        File.WriteAllText(Placed, placed.ToJsonString());
        for (var n = 0; n < 10 && !_extra.IsReady(player); n++)
        {
            await Saves.Request();  // a new character's storage takes items from its first save on
            for (var s = 0; s < 60 && !_extra.IsReady(player); s++) await Steps(1);
        }
        // One player's look-alikes lose their values at any join (Kiln.Saves cannot tell which was which): so each gem has a level of its
        // own, and the chest piece, whose level is fixed, is on a player once: worn
        var fill = new JsonObject();
        var level = 10;
        foreach (var (place, holder) in Holders(player))
        {
            var got = new JsonObject();
            foreach (var (name, _) in Wanted)
                if (name != "chest") got[name] = await Give(place, name, holder, new Gear(level++));
                else if (place is not ("bag" or "extra")) got[name] = await Give(place, name, holder);
            if (place == "bag") got["worn"] = await Wear(player);
            fill[place] = got;
        }
        Say("FILL", fill);
    }

    private async Task<string> Give(string place, string name, EntityId holder, Gear? gear = null)
    {
        if (holder.IsNone) return "no such place";
        var r = await Items.Give(holder, new ItemId(_ids[name]), 1, gear);
        if (r.Status != ItemsStatus.Done) return $"{r.Status} {r.Message}";
        var item = r.Changes.FirstOrDefault(c => !c.Ref.IsNone).Ref;
        if (item.IsNone) return "Done, not an item of its own";
        item.Set(_tag, new Tag { Name = $"{name} in {place}" });
        return "Done";
    }

    private async Task<string> Wear(EntityId player)
    {
        await Give("worn", "chest", player);
        await Steps(5);
        var slot = Items.Read(player)!.Slots.Last(s => s.Item.Value == _ids["chest"] && s.Category == InventoryCategory.Generic);
        var r = await Items.Equip(player, slot.Slot, EquipmentSlot.ArmourUpperBody);
        return r.Ok ? "Done" : $"{r.Status} {r.Reason}";
    }

    private IEnumerable<(string Place, EntityId Holder)> Holders(EntityId player)
    {
        foreach (var (place, w) in JsonNode.Parse(File.ReadAllText(Placed))!.AsObject())
        {
            var at = new WorldPosition((double)w!["at"]![0]!, (double)w["at"]![1]!, (double)w["at"]![2]!);
            yield return (place, Spawn.Find(Guid.Parse((string)w["template"]!), at, 0.5, 4) is [var e, ..] ? e : EntityId.None);
        }
        yield return ("extra", _extra.EntityOf(player));
        yield return ("bag", player);
    }

    private async Task Look(EntityId player)
    {
        for (var n = 0; n < 900 && !_extra.IsReady(player); n++) await Steps(1);
        await Steps(30);
        var places = new JsonObject();
        foreach (var (place, holder) in Holders(player))
        {
            var slots = new JsonArray();
            foreach (var s in (holder.IsNone ? null : Items.Read(holder))?.Slots ?? [])
            {
                if (s.IsEmpty || _ids.FirstOrDefault(i => i.Value == s.Item.Value).Key is not { } name) continue;
                var g = s.Ref.IsNone ? null : Items.GearOf(s.Ref);
                slots.Add(new JsonObject
                {
                    ["item"] = name, ["count"] = s.Count, ["in"] = s.Category.ToString(), ["shown"] = Items.DisplayName(s.Item),
                    ["gear"] = g is null ? null : $"level {g.Level} of {g.TypeLevelMin} to {g.TypeLevelMax}, {g.Unlocked} of {g.Enhancements} perks",
                    ["value"] = !s.Ref.IsNone && s.Ref.TryGet(_tag, out var t) ? t.Name : null,
                });
            }
            places[place] = slots;
        }
        Say("LOOK", new() { ["places"] = places, ["extra"] = _extra.IsReady(player), ["revision"] = Saves.Status?.Revision, ["items"] = States() });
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
