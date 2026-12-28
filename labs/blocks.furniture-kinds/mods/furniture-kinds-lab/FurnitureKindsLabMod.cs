// SPDX-License-Identifier: MIT
// Lab probe: containers, seats and beds that look like something else (a cabinet, a vase), the game's storage upgrade on a mod's chest, and spawn
// beds in two worlds. It runs on the last release too, where it shows what was wrong.
using System.Globalization;
using System.Numerics;
using System.Reflection;
using System.Text.Json.Nodes;
using Kiln;

namespace FurnitureKindsLab;

public sealed class FurnitureKindsLabMod : Mod
{
    private const string ModId = "furniture-kinds-lab";
    private const string Cabinet = "Prop_Decoration_T1_Cabinet_Carved_Wooden_Large", Vase = "Prop_Decoration_T2_Vase_Clay_01";
    private static readonly string[] Names = ["cabinet", "seat", "bed", "stool", "cot", "plain", "small", "large", "odd", "huge"];
    private static readonly string[] Parts = ["InventorySetup", "InventorySetupOverwrite", "InteractionAttachment", "InteractionOfferRuntime", "NpcBed", "UpgradeStorage", "ToggleAnimation", "AttachToSurface"];
    private static readonly BuildOptions InBases = new() { Flags = BuildFlags.InBases };

    private bool _busy;
    private int _accepts;
    private EntityId _watch;
    private (EntityId Player, byte[] Action)? _action;

    public override void OnLoad()
    {
        Blocks.Define("cabinet", new ContainerBlock { Name = "Cabinet", Slots = 48, Visual = new VisualBlock { Like = Cabinet } });
        Blocks.Define("seat", new SeatBlock { Name = "Vase Seat", Visual = new VisualBlock { Like = Vase }, Sits = new SpotBlock { At = new Vector3(0, 0.4f, 0) } });
        Blocks.Define("bed", new BedBlock { Name = "Cabinet Bed", Visual = new VisualBlock { Like = Cabinet }, Lies = new SpotBlock { At = new Vector3(0, 0.5f, 0) }, SpawnPoint = true });
        Blocks.Define("plain", new ContainerBlock { Name = "Plain" });
        Blocks.Define("small", new ContainerBlock { Name = "Small", Slots = 8 });
        Blocks.Define("large", new ContainerBlock { Name = "Large", Slots = 48 });
        // the game's own chair and bed with the same spots, to compare
        Blocks.Define("stool", new SeatBlock { Name = "Stool", Sits = new SpotBlock { At = new Vector3(0, 0.4f, 0) } });
        Blocks.Define("cot", new BedBlock { Name = "Cot", Lies = new SpotBlock { At = new Vector3(0, 0.5f, 0) }, SpawnPoint = true });
        // no whole row of 8, and more than the game takes
        Blocks.Define("odd", new ContainerBlock { Name = "Odd", Slots = 30, DefaultLoot = new LootTableBlock { Entries = [new LootEntry { Item = "Material_T1_Twigs", CountMin = 5 }] } });
        try
        {
            Blocks.Define("huge", new ContainerBlock { Name = "Huge", Slots = 200 });
        }
        catch (Exception e)
        {
            Log.Info($"the last release refuses 200 slots: {e.Message}");
        }
        Commands.Register("fk", Run, CommandPermission.Everyone, "inspect|place|use|fill|rename|look|upgrade|remove|slept|comes|worlds|save", "lab: furniture that looks like something else");
        Context.Tick.Post += OnPost;
    }

    public override void OnUnload() => Context.Tick.Post -= OnPost;

    [Subscribe]
    private void OnInteractionResult(InteractionResultEvent e)
    {
        if (e.Accepted && _watch != EntityId.None && e.Host == _watch) _accepts++;
    }

    // The request has to be there before the next Pre. Writing it from the mod's Pre would skip the server's decision.
    private void OnPost(in TickInfo tick)
    {
        if (_action is not { } a) return;
        for (var i = 0; i < a.Action.Length; i++) World.WriteRaw(a.Player, "PlayerInput", _at + i, a.Action[i]);
    }

    private int _at;

    private void Say(string kind, JsonObject what) => Log.Info($"{kind} {what.ToJsonString()}");

    private void Run(CommandContext c)
    {
        var player = c.Source.IsPlayer ? c.Source.Player : throw new CommandException("a player's command");
        var asked = string.Join(' ', c.Args).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(x => x.Split(' ', StringSplitOptions.RemoveEmptyEntries)).ToList();
        if (asked.Count == 0) throw new CommandException("fk what?");
        if (_busy) throw new CommandException("previous fk command still running");
        _busy = true;
        _ = Finish(async () =>
        {
            for (var n = 0; n < 600 && (!Content.Ready || Items.All.Count == 0); n++) await Steps(1);
            foreach (var words in asked) await Do(player, words);
        });
    }

    private async Task Finish(Func<Task> work)
    {
        try
        {
            await work();
            Log.Info("DONE");
        }
        catch (Exception e)
        {
            Log.Info($"FAILED {e.GetType().Name}: {e.Message.ReplaceLineEndings(" ")}");
        }
        finally
        {
            _busy = false;
        }
    }

    private async Task Steps(int n)
    {
        for (var i = 0; i < n; i++) await Context.Scheduler.NextTick();
    }

    private Task Do(EntityId player, string[] words) => words[0] switch
    {
        "inspect" => Inspect(),
        "place" => Place(words[1], words.Length > 2 ? words[2] : words[1]),
        "use" => Use(player, words[1]),
        "fill" => Fill(player, words[1]),
        "rename" => Rename(words[1]),
        "remove" => Remove(player, words[1]),
        "look" => Look(words[1]),
        "upgrade" => Upgrade(player, words[1]),
        "slept" => Slept(player, words[1]),
        "comes" => ComesBack(),
        "worlds" => Worlds(player),
        "save" => Save(),
        _ => throw new ArgumentException($"unknown fk command: {words[0]}"),
    };

    private static GameDataEntry Template(string block) =>
        Content.Templates.Get($"{ModId}.{block}.prop") ?? throw new InvalidOperationException($"no template of {block}");

    private static bool Has(GameDataEntry t, string component)
    {
        try { return t.GetJson(component) != null; }
        catch (KeyNotFoundException) { return false; }
    }

    private Task Inspect()
    {
        var all = new JsonObject();
        foreach (var name in Names)
        {
            var t = Content.Templates.Get($"{ModId}.{name}.prop");
            all[name] = t == null ? null : new JsonObject
            {
                ["guid"] = t.Guid.ToString(),
                ["has"] = new JsonArray(Parts.Where(p => Has(t, p)).Select(p => (JsonNode)JsonValue.Create(p)!).ToArray()),
                ["model"] = t.Get("ModelResource.model").Guid.ToString(),
            };
        }
        var look = Content.Templates.Get(Content.ItemData.Get(Cabinet)!.Get("equipment.placedEntity").Guid)!;
        Say("INSPECT", new JsonObject
        {
            ["blocks"] = all,
            ["cabinet_model"] = look.Get("ModelResource.model").Guid.ToString(),
            ["warnings"] = new JsonArray(Blocks.Warnings(ModId).Select(w => (JsonNode)JsonValue.Create(w)!).ToArray()),
        });
        return Task.CompletedTask;
    }

    // ---- where things stand: kept by name, for the next start --------------------------------------------------------

    private string PlacesFile => Path.Combine(Context.DataDirectory, "places.json");
    private JsonObject Places() => File.Exists(PlacesFile) ? JsonNode.Parse(File.ReadAllText(PlacesFile))!.AsObject() : new JsonObject();

    private async Task Place(string block, string name)
    {
        var at = await Base();
        var places = Places();
        var n = places.Count;
        var spot = new WorldPosition(at.X - 6 + n % 4 * 4, at.Y, at.Z + 5 + n / 4 * 4);
        var e = Build.PlaceProp(Template(block).Guid, spot, null, 0, InBases);
        await Steps(30);
        var p = World.Position(e);
        if (p is { } there)
        {
            places[name] = new JsonArray(there.X, there.Y, there.Z);
            Directory.CreateDirectory(Context.DataDirectory);
            File.WriteAllText(PlacesFile, places.ToJsonString());
        }
        Say("PLACED_" + name.ToUpperInvariant(), new JsonObject { ["there"] = p != null, ["entity"] = e.Value });
    }

    // whatever stands at that place now: an upgraded chest has another template
    private EntityId? Find(string name)
    {
        if (Places()[name] is not JsonArray at) return null;
        var where = new WorldPosition((double)at[0]!, (double)at[1]!, (double)at[2]!);
        foreach (var e in Queries.EntitiesInSphereWith("CurrentTransform", where, 0.6).Entities)
            if (Spawn.Inspect(e) is { Template: { } t } && Content.Templates.Get(t) is { } entry && (Has(entry, "ModelResource"))) return e;
        return null;
    }

    private async Task Rename(string name)
    {
        var chest = Find(name) ?? throw new InvalidOperationException($"{name} not found");
        Say("RENAME", new JsonObject { ["set"] = await Items.SetContainerName(chest, "Supplies") });
    }

    private async Task Remove(EntityId player, string name)
    {
        var chest = Find(name) ?? throw new InvalidOperationException($"{name} not found");
        var options = new BuildOptions { Flags = BuildFlags.InBases, KeepFilledContainers = true };
        var full = Build.TryRemoveProp(chest, options);
        var moved = 0;
        if (full.Refusal == PropRemoveRefusal.HoldsItems)
            foreach (var slot in Items.Read(chest)!.Slots.Where(s => !s.IsEmpty))
            {
                if ((await Items.Move(chest, slot.Slot, player, slot.Count)).Succeeded) moved++;
                await Steps(10);
            }
        var removed = moved == 2 && Build.TryRemoveProp(chest, options).Ok;
        await Steps(15);
        Say("REMOVE", new JsonObject { ["kept"] = full.FilledSlots, ["moved"] = moved, ["gone"] = removed && !World.Exists(chest) });
    }

    private async Task Look(string name)
    {
        await Steps(15);
        var e = Find(name);
        var read = e is { } x ? Items.Read(x) : null;
        var template = e is { } y && Spawn.Inspect(y) is { Template: { } t } ? Content.Templates.Get(t)?.Name : null;
        var items = new JsonObject();
        var names = Items.All.GroupBy(i => i.Id.Value).ToDictionary(g => g.Key, g => g.First().Name);
        if (read != null)
            for (var i = 0; i < read.Slots.Count; i++)
                if (!read.Slots[i].IsEmpty) items[i.ToString(CultureInfo.InvariantCulture)] = $"{names.GetValueOrDefault(read.Slots[i].Item.Value, "?")} x{read.Slots[i].Count}";
        // A chest owns its pages. Entity IDs may change when the world loads.
        var owners = read is { Inventories.Count: > 0 } && e is { } chest && read.Inventories.All(i =>
            i.Inventory == chest || (World.TryRead<uint>(i.Inventory, "OwnerRelationship", out var owner) && owner == chest.Value));
        Say("LOOK_" + name.ToUpperInvariant(), new JsonObject
        {
            ["owners"] = owners, ["title"] = read != null && e is { } named ? Items.ContainerName(named) : null,
            ["found"] = e != null, ["entity"] = e?.Value, ["template"] = template, ["initialized"] = read?.Initialized,
            ["generic"] = read?.GenericSlots, ["available"] = read?.AvailableSlots, ["slots"] = read?.Slots.Count, ["pages"] = read?.Inventories.Count, ["own_page"] = read?.Inventories.Any(i => i.Inventory == e), ["items"] = items, ["used"] = items.Count,
        });
    }

    // ---- using them --------------------------------------------------------------------------------------------------

    private static uint OfferOf(EntityId target) =>
        Reflected.Component(target, "InteractionOfferRuntime") is { } offer && offer.Get<bool>("isOffered") ? offer.Get<uint>("offerId") : 0u;

    private async Task Use(EntityId player, string name)
    {
        var e = Find(name) ?? throw new InvalidOperationException($"{name} not found");
        var at = World.Position(e)!.Value;
        var bot = LabBots.All().FirstOrDefault(b => b.InGame && b.Entity == player) ?? throw new InvalidOperationException("no bot calls");
        var stand = new WorldPosition(at.X, at.Y, at.Z + 1.2);
        await Teleport.To(player, stand, new TeleportOptions { FindGround = false });
        await Steps(10);
        var feet = World.Position(player) ?? stand;
        var eye = new WorldPosition(feet.X, feet.Y + 1.7, feet.Z);
        double dx = at.X - eye.X, dy = at.Y + 0.5 - eye.Y, dz = at.Z - eye.Z;
        LabBots.SetCamera(bot.Id, eye, Quaternion.CreateFromYawPitchRoll((float)Math.Atan2(dx, dz), (float)Math.Atan2(-dy, Math.Sqrt(dx * dx + dz * dz)), 0), 0);
        uint offer = 0;
        for (var i = 0; i < 120 && offer == 0; i++)
        {
            offer = OfferOf(e);
            await Steps(1);
        }
        _watch = e;
        var before = _accepts;
        WorldPosition? held = null;
        if (offer != 0)
        {
            var from = World.Position(player) ?? stand;
            Gameplay.Inject.Interact(player, e, offer);
            // The first jump is the game's: onto the spot. A bot plays no sitting state, so it slides off afterwards, off the game's own chair too.
            for (var i = 0; i < 60; i++)
            {
                await Steps(1);
                if (held == null && World.Position(player) is { } now && Math.Abs(now.X - from.X) + Math.Abs(now.Z - from.Z) > 0.5) held = now;
            }
        }
        Say("USE_" + name.ToUpperInvariant(), new JsonObject
        {
            ["offered"] = offer != 0, ["accepted"] = _accepts > before,
            // where the game puts the player, from the thing's own place
            ["put"] = held is { } h ? new JsonArray(Math.Round(h.X - at.X, 1), Math.Round(h.Y - at.Y, 1), Math.Round(h.Z - at.Z, 1)) : null,
        });
        _watch = EntityId.None;
        await Teleport.To(player, new WorldPosition(at.X, at.Y, at.Z + 2), new TeleportOptions { FindGround = false });
        await Steps(20);
    }

    // one stack in the first page and one in the last slot: the first slots alone would hide what happens to the others
    private async Task Fill(EntityId player, string name)
    {
        var chest = Find(name) ?? throw new InvalidOperationException($"{name} not found");
        var read = Items.Read(chest) ?? throw new InvalidOperationException($"{name} has no inventory");
        var first = await Put(player, chest, "Material_T1_Wood_Logs", 19, read.Slots[0].Slot);
        var last = await Put(player, chest, "Material_T1_Metal_Scraps", 7, read.Slots[^1].Slot);
        Say("FILL_" + name.ToUpperInvariant(), new JsonObject { ["first"] = first, ["last"] = last });
    }

    private async Task<string> Put(EntityId player, EntityId chest, string item, int count, SlotId to)
    {
        var given = await Items.Give(player, item, count);
        if (given.Status != ItemsStatus.Done) return $"give: {given.Status} {given.Message}";
        await Steps(10);
        var id = Items.All.First(i => i.Name == item).Id;
        var from = Items.Read(player)!.Slots.First(s => !s.IsEmpty && s.Item == id && s.Count >= count);
        var moved = await Items.Move(player, from.Slot, chest, count, MoveOptions.None, to);
        await Steps(10);
        return moved.Succeeded ? "done" : moved.ToString();
    }

    // ---- the game's storage upgrade -----------------------------------------------------------------------------------

    // The action a player's game sends from the upgrade button, with the T1 box's target and recipe: the clone of the box has the same.
    private async Task Upgrade(EntityId player, string name)
    {
        var chest = Find(name) ?? throw new InvalidOperationException($"{name} not found");
        var box = Content.Templates.Get(Content.ItemData.Get("Prop_Storage_24_T1_Box")!.Get("equipment.placedEntity").Guid)!;
        var target = box.Get("UpgradeStorage.increaseSizeConfig.upgradedEntityTemplate").Guid;
        var recipe = box.Get("UpgradeStorage.increaseSizeConfig.recipeReference").Guid;
        var recipeId = Content.Recipes.Get(recipe.ToString())?.Id ?? throw new InvalidOperationException($"no recipe {recipe}");
        var client = GameTypes.Find("PlayerInput")!.Field("fromClient") ?? throw new InvalidOperationException("no PlayerInput.fromClient");
        var action = client.Type.Field("upgradeStorageAction") ?? throw new InvalidOperationException("no upgradeStorageAction");
        var consumed = GameTypes.Find("ServerConsumedPlayerInput")!.Field("consumedUpgradeStorageAction") ?? throw new InvalidOperationException("no consumedUpgradeStorageAction");
        _at = (int)(client.Offset + action.Offset);
        var was = BitConverter.ToUInt32(World.ReadBytes(player, "ServerConsumedPlayerInput")!, (int)consumed.Offset);
        var bytes = World.ReadBytes(player, "PlayerInput")!.AsSpan(_at, 0x3c).ToArray();
        BitConverter.TryWriteBytes(bytes.AsSpan(0), chest.Value);
        target.TryWriteBytes(bytes.AsSpan(4));
        BitConverter.TryWriteBytes(bytes.AsSpan(0x14), recipeId);
        BitConverter.TryWriteBytes(bytes.AsSpan(0x38), was + 1);
        using var free = Rules.Apply(player, new PlayerRules { BuildCost = 0 });
        await Teleport.To(player, World.Position(chest)!.Value with { Z = World.Position(chest)!.Value.Z + 1.2 }, new TeleportOptions { FindGround = false });
        await Steps(20);
        var canceled = false;
        using var watch = Events.On<ContainerActionEvent>(e =>
        {
            if (e.Container == chest && e.Action == ContainerActionKind.Upgrade && e.Player == player) canceled = e.Canceled;
        }, EventPriority.Monitor, receiveCanceled: true);
        _action = (player, bytes);
        uint now = was;
        for (var i = 0; i < 30 && now == was; i++)
        {
            await Steps(1);
            now = BitConverter.ToUInt32(World.ReadBytes(player, "ServerConsumedPlayerInput")!, (int)consumed.Offset);
        }
        await Steps(3);
        _action = null;
        await Steps(20);
        Say("UPGRADE_" + name.ToUpperInvariant(), new JsonObject { ["canceled"] = canceled, ["taken"] = now == was + 1, ["old_gone"] = !World.Exists(chest), ["target"] = Content.Templates.Get(target)?.Name });
    }

    // ---- beds in two worlds ---------------------------------------------------------------------------------------------

    private static MethodInfo Hidden(string name, params Type[] takes) =>
        typeof(Blocks).Assembly.GetType("Kiln.InteractRuntime")!.GetMethod(name, BindingFlags.Static | BindingFlags.NonPublic, takes) ?? throw new MissingMethodException(name);

    private static bool Comes(string key) => Hidden("SpawnOf", typeof(string)).Invoke(null, [key]) != null;

    private static string KeyOf(EntityId player) => (string?)Hidden("PlayerKey", typeof(EntityId)).Invoke(null, [player]) ?? "bot:1";

    private Task Slept(EntityId player, string name)
    {
        // Kiln's own way from the game's accepted use is in USE; here the bed is set for a key the lab can ask for again
        Hidden("SleptIn", typeof(EntityId), typeof(EntityId), typeof(string)).Invoke(null, [player, Find(name)!.Value, "lab:1"]);
        Say("SLEPT", new JsonObject { ["key"] = KeyOf(player), ["lab"] = Comes("lab:1"), ["player"] = Comes(KeyOf(player)) });
        return Task.CompletedTask;
    }

    private Task ComesBack()
    {
        Say("COMES", new JsonObject { ["lab"] = Comes("lab:1"), ["world"] = Saves.WorldId });
        return Task.CompletedTask;
    }

    // The next world, as a hosted game would open it: the beds of the first stand here too (the lab has one world's things), so a second bed is used.
    private async Task Worlds(EntityId player)
    {
        var one = Saves.WorldId;
        var revision = Saves.Status?.Revision ?? 1;
        var second = Find("other")!.Value;
        var first = World.Position(Find("bed")!.Value)!.Value;
        static WorldPosition? SpawnAt(string key) => (WorldPosition?)Hidden("SpawnOf", typeof(string)).Invoke(null, [key]);
        static bool At(WorldPosition? at, WorldPosition p) => at is { } v && Math.Abs(v.X - p.X) < 0.05 && Math.Abs(v.Z - p.Z) < 0.05;
        var before = At(SpawnAt("lab:1"), first);
        Saves.LabCloseWorld();
        Saves.LabWorldLoaded("22222222-2222-4333-8444-555555555555", 1);
        await Steps(60);
        var two = Saves.WorldId;
        var fresh = SpawnAt("lab:1") == null;
        Hidden("SleptIn", typeof(EntityId), typeof(EntityId), typeof(string)).Invoke(null, [player, second, "lab:1"]);
        var there = At(SpawnAt("lab:1"), World.Position(second)!.Value);
        Saves.LabCloseWorld();
        Saves.LabWorldLoaded(one, revision);
        await Steps(60);
        Say("WORLDS", new JsonObject { ["one"] = one, ["two"] = two, ["back"] = Saves.WorldId, ["before"] = before, ["fresh"] = fresh, ["there"] = there, ["again"] = At(SpawnAt("lab:1"), first) });
    }

    private async Task Save()
    {
        var r = await Saves.Request();
        if (!r.Success) throw new InvalidOperationException($"save revision {r.Revision}: {r.Error}");
        Say("SAVED", new JsonObject { ["success"] = r.Success, ["world"] = Saves.WorldId, ["revision"] = r.Revision });
    }

    private async Task<WorldPosition> Base()
    {
        if (!Build.Bases.Any(b => !b.Abandoned))
        {
            var altar = Content.Templates.Where(t => t.Name.Contains("Altar", StringComparison.OrdinalIgnoreCase) && Has(t, "BaseIdComponent")).OrderBy(t => t.Name, StringComparer.Ordinal).First();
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
