// SPDX-License-Identifier: MIT
// Lab probe for rigid-model ContainerBlock animation stripping, bot open/store/take, and old->new save persistence.
using System.Globalization;
using System.Numerics;
using System.Text.Json.Nodes;
using Kiln;

namespace RigidChestLab;

public sealed class RigidChestLabMod : Mod
{
    private const string ModId = "rigid-chest-lab";
    private const string CabinetLook = "Prop_Decoration_T1_Cabinet_Carved_Wooden_Large";
    private const string CabinetItem = $"{ModId}.carved-cabinet";
    private const string CabinetTemplate = $"{ModId}.carved-cabinet.prop";
    private const string PlainTemplate = $"{ModId}.plain-chest.prop";

    private static readonly string[] AnimComponents =
    [
        "AnimationGraphComponent2",
        "AnimationGraphResourceComponent2",
        "AnimationGraphSlotComponent",
        "ClientAnimationGraphInput",
        "ClientAnimationGraphInputLerp",
        "NetworkAnimationGraphInput",
        "ServerAnimationGraphComponent2",
        "ServerAnimationGraphInput",
        "ServerAnimationGraphSlotComponent",
        "ToggleAnimation",
    ];

    private static readonly BuildOptions InBases = new() { Flags = BuildFlags.InBases };

    private bool _busy;
    private int _accepts;
    private EntityId _watchChest;

    public override void OnLoad()
    {
        Blocks.Define("carved-cabinet", new ContainerBlock
        {
            Name = "Carved Cabinet",
            Slots = 48,
            CraftingStock = true,
            AreaDeposit = true,
            Visual = new VisualBlock { Model = "item:" + CabinetLook },
            Lid = new LidBlock { Moves = false },
        });
        Blocks.Define("plain-chest", new ContainerBlock
        {
            Name = "Plain Chest",
            Slots = 24,
        });
        Commands.Register("rc", Run, CommandPermission.Everyone, "inspect|place|open|store|take|look|save", "lab: rigid container persistence probe");
    }

    [Subscribe]
    private void OnInteractionResult(InteractionResultEvent e)
    {
        if (e.Accepted && _watchChest != EntityId.None && e.Host == _watchChest)
            _accepts++;
    }

    private string ChestFile => Path.Combine(Context.DataDirectory, "cabinet.json");

    private void Say(string kind, JsonObject what) => Log.Info($"{kind} {what.ToJsonString()}");

    private void Run(CommandContext c)
    {
        var player = c.Source.IsPlayer ? c.Source.Player : throw new CommandException("a player's command");
        var asked = string.Join(' ', c.Args)
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(x => x.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            .ToList();
        if (asked.Count == 0) throw new CommandException("rc what?");
        if (_busy) throw new CommandException("previous rc command still running");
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
        "place" => Place(),
        "open" => Open(player),
        "store" => Store(player, words[1], int.Parse(words[2], CultureInfo.InvariantCulture)),
        "take" => Take(player, words[1], int.Parse(words[2], CultureInfo.InvariantCulture)),
        "look" => Look(),
        "save" => Save(),
        _ => throw new ArgumentException($"unknown rc command: {words[0]}"),
    };

    private static bool HasComp(GameDataEntry t, string comp)
    {
        try { return t.GetJson(comp) != null; }
        catch (KeyNotFoundException) { return false; }
    }

    private Task Inspect()
    {
        var tmpl = Content.Templates.Get(CabinetTemplate) ?? throw new InvalidOperationException($"missing template {CabinetTemplate}");
        var item = Content.ItemData.Get(CabinetItem) ?? throw new InvalidOperationException($"missing item {CabinetItem}");
        var donor = Content.ItemData.Get(CabinetLook) ?? throw new InvalidOperationException($"missing donor item {CabinetLook}");
        var plain = Content.Templates.Get(PlainTemplate) ?? throw new InvalidOperationException($"missing template {PlainTemplate}");

        var donorIconModel = donor.Get("iconModel").Guid;
        var modelGuid = tmpl.Get("ModelResource.model").Guid;
        var cursorModel = item.Get("equipment.cursorModel").Guid;
        var cursorSkinned = item.Get("equipment.cursorSkinnedModel").Guid;

        var presentAnim = new JsonArray(AnimComponents.Where(c => HasComp(tmpl, c)).Select(c => (JsonNode)JsonValue.Create(c)!).ToArray());
        var plainAnim = new JsonArray(AnimComponents.Where(c => HasComp(plain, c)).Select(c => (JsonNode)JsonValue.Create(c)!).ToArray());
        var warnings = new JsonArray(Blocks.Warnings(ModId).Select(w => (JsonNode)JsonValue.Create(w)!).ToArray());

        Say("INSPECT", new JsonObject
        {
            ["item_guid"] = item.Guid.ToString(),
            ["template_guid"] = tmpl.Guid.ToString(),
            ["donor_icon_model"] = donorIconModel.ToString(),
            ["model_guid"] = modelGuid.ToString(),
            ["cursor_model"] = cursorModel.ToString(),
            ["cursor_skinned_model"] = cursorSkinned.ToString(),
            ["model_matches_cabinet"] = modelGuid != Guid.Empty && modelGuid == donorIconModel,
            ["cursor_matches_cabinet"] = cursorModel != Guid.Empty && cursorModel == donorIconModel,
            ["anim_components"] = presentAnim,
            ["plain_anim_components"] = plainAnim,
            ["has_inventory_setup"] = HasComp(tmpl, "InventorySetup"),
            ["has_crafting_stock"] = HasComp(tmpl, "InventoryCraftingStock"),
            ["has_upgrade_storage"] = HasComp(tmpl, "UpgradeStorage"),
            ["slots"] = (int)tmpl.Get("InventorySetupOverwrite.genericSlotCount").Integer,
            ["warnings"] = warnings,
        });
        return Task.CompletedTask;
    }

    private async Task Place()
    {
        var at = await Base();
        var guid = (Content.Templates.Get(CabinetTemplate) ?? throw new InvalidOperationException($"no template {CabinetTemplate}")).Guid;
        var e = Build.PlaceProp(guid, new WorldPosition(at.X + 1, at.Y, at.Z + 5), null, 0, InBases);
        await Steps(30);
        var p = World.Position(e) ?? throw new InvalidOperationException("cabinet was not placed");
        Directory.CreateDirectory(Context.DataDirectory);
        File.WriteAllText(ChestFile, new JsonObject { ["at"] = new JsonArray(p.X, p.Y, p.Z) }.ToJsonString());
        Say("PLACED", new JsonObject
        {
            ["entity"] = e.Value,
            ["template"] = guid.ToString(),
            ["at"] = new JsonArray(p.X, p.Y, p.Z),
        });
    }

    private EntityId? FindCabinet()
    {
        if (!File.Exists(ChestFile)) return null;
        var at = JsonNode.Parse(File.ReadAllText(ChestFile))!["at"]!;
        var guid = Content.Templates.Get(CabinetTemplate)!.Guid;
        var found = Spawn.Find(guid, new WorldPosition((double)at[0]!, (double)at[1]!, (double)at[2]!), 0.5, 4).ToList();
        return found.Count == 1 ? found[0] : null;
    }

    private static uint CurrentOfferId(EntityId target) =>
        Reflected.Component(target, "InteractionOfferRuntime") is { } offer && offer.Get<bool>("isOffered")
            ? offer.Get<uint>("offerId")
            : 0u;

    private async Task Open(EntityId player)
    {
        var chest = FindCabinet() ?? throw new InvalidOperationException("cabinet not found");
        var pPos = World.Position(chest) ?? throw new InvalidOperationException("cabinet has no position");
        var botInfo = LabBots.All().FirstOrDefault(b => b.InGame && b.Entity == player)
            ?? throw new InvalidOperationException("calling bot not found in LabBots.All()");

        var stand = new WorldPosition(pPos.X, pPos.Y, pPos.Z + 1.0);
        await Teleport.To(player, stand, new TeleportOptions { FindGround = false });
        await Steps(10);
        var feet = World.Position(player) ?? stand;
        var eye = new WorldPosition(feet.X, feet.Y + 1.7, feet.Z);
        double dx = pPos.X - eye.X, dy = (pPos.Y + 0.5) - eye.Y, dz = pPos.Z - eye.Z;
        var yaw = Math.Atan2(dx, dz);
        var pitch = Math.Atan2(-dy, Math.Sqrt(dx * dx + dz * dz));
        LabBots.SetCamera(botInfo.Id, eye, Quaternion.CreateFromYawPitchRoll((float)yaw, (float)pitch, 0), 0);

        uint offerId = 0;
        for (var i = 0; i < 120; i++)
        {
            offerId = CurrentOfferId(chest);
            if (offerId != 0) break;
            await Steps(1);
        }
        if (offerId == 0) throw new InvalidOperationException("cabinet interaction offer never became active");

        _watchChest = chest;
        var before = _accepts;
        Gameplay.Inject.Interact(player, chest, offerId);
        for (var i = 0; i < 30 && _accepts == before; i++) await Steps(1);
        var accepted = _accepts > before;
        Say("OPEN", new JsonObject
        {
            ["entity"] = chest.Value,
            ["offer_id"] = offerId,
            ["accepted"] = accepted,
            ["items"] = Count(Items.Read(chest)),
        });
    }

    private async Task Store(EntityId player, string itemName, int count)
    {
        var chest = FindCabinet() ?? throw new InvalidOperationException("cabinet not found");
        var given = await Items.Give(player, itemName, count);
        if (given.Status != ItemsStatus.Done || given.Done != count)
            throw new InvalidOperationException($"give {count} {itemName} to bot: {given.Status} {given.Done} {given.Message}");
        await Steps(10);

        var id = Items.All.First(i => i.Name == itemName).Id;
        var inv = Items.Read(player) ?? throw new InvalidOperationException("bot inventory unreadable");
        var slot = inv.Slots.FirstOrDefault(s => !s.IsEmpty && s.Item == id && s.Count >= count)
            ?? throw new InvalidOperationException($"bot slot with {count} {itemName} not found");
        var moved = await Items.Move(player, slot.Slot, chest, count);
        if (!moved.Succeeded || moved.Done != count)
            throw new InvalidOperationException($"move {count} {itemName} to cabinet: {moved}");
        await Steps(15);

        Say("STORE", new JsonObject
        {
            ["item"] = itemName,
            ["count"] = count,
            ["moved"] = moved.Done,
            ["chest_items"] = Count(Items.Read(chest)),
        });
    }

    private async Task Take(EntityId player, string itemName, int count)
    {
        var chest = FindCabinet() ?? throw new InvalidOperationException("cabinet not found");
        var id = Items.All.First(i => i.Name == itemName).Id;
        var inv = Items.Read(chest) ?? throw new InvalidOperationException("cabinet inventory unreadable");
        var slot = inv.Slots.FirstOrDefault(s => !s.IsEmpty && s.Item == id && s.Count >= count)
            ?? throw new InvalidOperationException($"cabinet slot with {count} {itemName} not found");
        var moved = await Items.Move(chest, slot.Slot, player, count);
        if (!moved.Succeeded || moved.Done != count)
            throw new InvalidOperationException($"take {count} {itemName} from cabinet: {moved}");
        await Steps(15);

        Say("TAKE", new JsonObject
        {
            ["item"] = itemName,
            ["count"] = count,
            ["moved"] = moved.Done,
            ["chest_items"] = Count(Items.Read(chest)),
        });
    }

    private async Task Look()
    {
        await Steps(15);
        var chest = FindCabinet();
        var read = chest is { } e ? Items.Read(e) : null;
        var info = chest is { } e2 ? Spawn.Inspect(e2) : null;
        Say("LOOK", new JsonObject
        {
            ["found"] = chest is not null,
            ["entity"] = chest?.Value,
            ["template"] = info?.Template?.ToString(),
            ["initialized"] = read?.Initialized,
            ["slot_count"] = read?.Slots.Count,
            ["items"] = Count(read),
            ["world"] = Saves.WorldId,
            ["revision"] = Saves.Status?.Revision,
        });
    }

    private async Task Save()
    {
        var r = await Saves.Request();
        if (!r.Success) throw new InvalidOperationException($"save revision {r.Revision}: {r.Error}");
        Say("SAVED", new JsonObject
        {
            ["success"] = r.Success,
            ["world"] = Saves.WorldId,
            ["revision"] = r.Revision,
        });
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

    private static JsonObject? Count(InventoryContents? at)
    {
        if (at is null) return null;
        var names = Items.All.GroupBy(i => i.Id.Value).ToDictionary(g => g.Key, g => g.First().Name);
        var found = new JsonObject();
        foreach (var s in at.Slots.Where(s => s.Count > 0))
        {
            var name = names.GetValueOrDefault(s.Item.Value, $"0x{s.Item.Value:x8}");
            found[name] = ((int?)found[name] ?? 0) + s.Count;
        }
        return found;
    }
}
