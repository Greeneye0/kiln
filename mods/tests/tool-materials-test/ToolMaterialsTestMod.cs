// SPDX-License-Identifier: MIT
// Lab servers only: ToolMaterials.TrySnapshot (kiln.tools material_snapshot) against ground truth, run by the lab script
// tools/labbot/verify_tool_materials.py with two lab bot players. One building-tool family whose pool holds one item,
// Build_TerrainMaterial_T1_Rubble (cell 8, 16 voxels an item: the entry tools-test uses), and the command `tm`:
//   tm setup          as a bot: a base where the bot stands (the base already there, else a transient Flame Altar), two
//                     Magic chests and one ordinary chest placed in it, rubble and stone given to each; runs async, so
//                     the script polls `tm state` for the entities, the spots inside and outside the base and the baseline
//   tm chest K N      N more rubble (fewer when N < 0) in Magic chest K = 1|2, or in the ordinary chest K = 0 (async)
//   tm snap [entity]  the snapshot of the running bot (or of that entity) and the ground truth read apart from it: the
//                     player's inventories (Items.Read), the base at the player (Bases.At), the base's list
//                     (Bases.Storage), each container's count and Bases.Stock, the ordinary chest, the group bit and live
//                     BasicPlayerInfos byte (Players.Diagnostics.RawSlot)
//   tm tool brush|item  TrySnapshot with the family's brush, or with the pool item itself, as the tool (never a tool)
//   tm state | tm cleanup (async, reports any props still present after removal)
// Replies are JSON split into "tm " lines at chat boundaries (also logged as "tool-materials-test: ..."), so the script compares numbers.
// Only a live lab bot on a lab server (LabBots) may run `tm`: anyone else gets "tm refused" and nothing is placed or given.
// A lab-only mod: tools/deploy-server.sh must keep it off every server whose policy is not "any" (lab_only_mods).
// Observation only: the snapshot never pays or edits anything. Stone (Build_TerrainMaterial_T1_Stone) is not in the pool:
// it is the control that must never appear in a row.
using System.Globalization;
using System.Text.Json;
using Kiln;

namespace ToolMaterialsTest;

public sealed class ToolMaterialsTestMod : Mod
{
    private const string Id = "tool-materials-test";
    private const string PoolKey = "tm-pool", BrushKey = "tm-brush", ToolKey = "tm-tool";
    private const string Rubble = "Build_TerrainMaterial_T1_Rubble", Stone = "Build_TerrainMaterial_T1_Stone";
    private const string MagicChest = "Prop_Decoration_T1_Storage_24_Magic", PlainChest = "Prop_Decoration_T1_Storage_24";
    private static readonly BuildOptions InBases = new() { Flags = BuildFlags.InBases, Journal = false };
    private static readonly BuildOptions Altars = new() { Flags = BuildFlags.InBases | BuildFlags.AllowAltars, Journal = false };
    // What setup gives: Magic chest 1, Magic chest 2, the ordinary chest (rubble, stone).
    private static readonly (int Rubble, int Stone)[] Fill = [(20, 5), (3, 0), (999, 999)];

    private BlockHandle? _tool, _brush;
    private readonly Dictionary<string, object?> _state = new() { ["setup"] = "not run" };
    private readonly List<EntityId> _placed = new();
    private EntityId _altar = EntityId.None, _magic1 = EntityId.None, _magic2 = EntityId.None, _plain = EntityId.None;

    private void L(string m) => Context.Log.Info($"{Id}: {m}");
    private static string Json(object o) => JsonSerializer.Serialize(o);

    public override void OnLoad()
    {
        Commands.Register("tm", OnCommand, usage: "setup | chest 0|1|2 N | hold | material | away INDEX | snap [entity] | tool brush|item | state | cleanup",
            description: "tool-materials-test (lab bots only)");
        Blocks.Define(PoolKey, new ToolMaterialPoolBlock
        {
            Name = "Lab rubble",
            Entries = new[] { new ToolMaterialPoolEntry(Rubble, 8, 16) },
        });
        _brush = Blocks.Define(BrushKey, new TerrainBrushBlock { Name = "Lab brush", Radius = 1.5 });
        _tool = Blocks.Define(ToolKey, new BuildingToolBlock
        {
            Name = "Lab material tool",
            MaterialPool = PoolKey,
            Brushes = new PartRef<TerrainBrushBlock>[] { BrushKey },
            Primary = new TerrainToolAction { Mode = TerrainToolMode.Remove, RemoveMaterials = [8], TerrainOnly = true },
            Secondary = new TerrainToolAction { Mode = TerrainToolMode.Add },
        });
        L($"defined: tool {_tool} item {_tool.Id}, brush item {_brush.Id}");
    }

    private ItemId ToolItem => new(_tool?.Id ?? 0);
    private static ItemId Item(string name) => Items.Lookup(name)?.Id ?? default;
    private static int Count(EntityId e, ItemId item)
    {
        if (e.IsNone) return 0; // setup has not placed its controls yet
        var inventory = Items.Read(e);
        if (inventory is not { Initialized: true } || inventory.Entity != e || inventory.Slots.Count != 8 * inventory.Inventories.Count)
            throw new InvalidOperationException($"incomplete ground truth for inventory {e}");
        return inventory.Count(item);
    }

    private static bool LiveBot(Player player) => player.InGame && LabBots.All().Any(b => b.InGame &&
        b.Entity == player.Entity && b.Connection == player.Handle && b.Account == player.AccountId);

    // A live lab bot's own command on a lab server, and nothing else (the props and items setup makes are a lab's).
    private static string? Refusal(CommandContext ctx)
    {
        if (!ctx.Source.IsPlayer) return "a lab bot types it (no player source)";
        try
        {
            if (!LabBots.Status().Available) return "not a lab server with bots";
            return Players.Find(ctx.Source.Player) is { } player && LiveBot(player) ? null : "only a live lab bot runs tm";
        }
        catch (KilnUnavailableException e)
        {
            return e.Message;
        }
    }

    private void OnCommand(CommandContext ctx)
    {
        var what = ctx.Count > 0 ? ctx.Args[0] : "state";
        if (Refusal(ctx) is { } no)
        {
            L($"refused {what}: {no}");
            ctx.Reply("tm refused: " + no);
            return;
        }
        string reply;
        try
        {
            reply = what switch
            {
                "setup" when ctx.Source.IsPlayer => Start("setup", () => Setup(ctx.Source.Player)),
                "chest" when ctx.Count >= 3 => Start("chest", () => Chest(int.Parse(ctx.Args[1], CultureInfo.InvariantCulture),
                    int.Parse(ctx.Args[2], CultureInfo.InvariantCulture))),
                "hold" => Start("hold", () => Hold(ctx.Source.Player)),
                "material" => Input(ctx.Source.Player, "buildingStockCycleAction", "terrainMaterialItemId.value", Item(Rubble).Value),
                "away" when ctx.Count == 2 => SelectBar(ctx.Source.Player, byte.Parse(ctx.Args[1], CultureInfo.InvariantCulture)),
                "snap" => Snap(ctx.Count >= 2 ? new EntityId(uint.Parse(ctx.Args[1], CultureInfo.InvariantCulture))
                    : ctx.Source.IsPlayer ? ctx.Source.Player : EntityId.None),
                "tool" when ctx.Count >= 2 && ctx.Source.IsPlayer => NotATool(ctx.Source.Player, ctx.Args[1]),
                "state" => Json(_state),
                "cleanup" => Start("cleanup", Cleanup),
                _ => Json(new { error = "tm setup | chest 0|1|2 N | hold | material | away INDEX | snap [entity] | tool brush|item | state | cleanup" }),
            };
        }
        catch (Exception e)
        {
            reply = Json(new { error = $"{e.GetType().Name}: {e.Message}" });
            L($"{what} failed: {e}");
        }
        L($"{string.Join(' ', ctx.Args)} -> {reply}");
        // CommandContext.Reply clips each line at 1024 UTF-8 bytes. JsonSerializer escapes non-ASCII by default.
        // Keep delimiters outside the payload so Chat.Lines.TrimEnd cannot drop a trailing space in a JSON string.
        foreach (var part in reply.Chunk(1000)) ctx.Reply("tm " + new string(part) + "|");
    }

    // An async step: the reply says it started; `tm state` has its result under its name once it ends.
    private string Start(string name, Func<Task<object>> run)
    {
        _state[name] = "running";
        _ = RunStep(name, run); // started on the tick thread; its awaits continue there (Kiln's scheduler)
        return Json(new { started = name });
    }

    private async Task RunStep(string name, Func<Task<object>> run)
    {
        try { _state[name] = await run(); }
        catch (Exception e) { _state[name] = new { error = $"{e.GetType().Name}: {e.Message}" }; L($"{name} failed: {e}"); }
        L($"{name}: {Json(_state[name]!)}");
    }

    private static object Pos(WorldPosition p) => new[] { p.X, p.Y, p.Z };

    private async Task<object> Setup(EntityId bot)
    {
        var rubble = Item(Rubble);
        var stone = Item(Stone);
        if (rubble == default || stone == default || _tool is null || _brush is null ||
            Content.Items.Get(_tool.GameName)?.Id != _tool.Id || Content.Items.Get(_brush.GameName)?.Id != _brush.Id)
            throw new InvalidOperationException("rubble, stone, tool or brush missing from the item catalog");
        var at = World.Position(bot) ?? throw new InvalidOperationException("the bot has no position");
        var home = Bases.At(at);
        if (home is null)
        {
            // A lab save may have no base where the bot stands: a transient Flame Altar makes one (gone at the restart).
            _altar = await Spawn.Entity("Home_Base_FlameAltar", at with { X = at.X + 4 }, 0, new SpawnOptions { Flags = SpawnFlags.Transient });
        }
        for (var i = 0; i < 30 * 60 && (home is null || home.Id.IsNone); i++)
        {
            await Context.Scheduler.NextTick();
            home = Bases.At(at);
        }
        if (home is null || home.Id.IsNone) throw new InvalidOperationException($"no identified base at {at} (altar {_altar})");
        // What the base's storage held before (the save's own Magic chests count too: they are the base's).
        var before = Bases.Storage(home.Id).Distinct().Sum(c => (long)Count(c, rubble));
        _magic1 = Place(MagicChest, at with { X = at.X + 2, Z = at.Z + 2 });
        _magic2 = Place(MagicChest, at with { X = at.X + 2, Z = at.Z - 2 });
        _plain = Place(PlainChest, at with { X = at.X - 2, Z = at.Z + 2 });
        for (var i = 0; i < 120; i++) await Context.Scheduler.NextTick();  // list A follows a placement a few steps later
        var storage = Bases.Storage(home.Id);
        if (!storage.Contains(_magic1) || !storage.Contains(_magic2) || storage.Contains(_plain))
            throw new InvalidOperationException($"list A of base {home.Id} does not hold exactly the placed Magic chests: {string.Join(",", storage)}");
        var chests = new[] { _magic1, _magic2, _plain };
        for (var k = 0; k < chests.Length; k++)
        {
            // InBases permits placement inside a base. Check the result, especially for the unlisted control.
            var template = chests[k] == _plain ? PlainChest : MagicChest;
            if (Spawn.Lookup(template) is not { } expected || Build.Prop(chests[k])?.Template != expected.Id ||
                Bases.Of(chests[k])?.Id != home.Id)
                throw new InvalidOperationException($"expected {template} {chests[k]} inside base {home.Id}");
            foreach (var (item, n) in new[] { (rubble, Fill[k].Rubble), (stone, Fill[k].Stone) })
            {
                if (n == 0) continue;
                var r = await Items.Give(chests[k], item, n);
                if (r.Status != ItemsStatus.Done || r.Done != n || Count(chests[k], item) != n)
                    throw new InvalidOperationException($"give {n} x {item} to {chests[k]}: {r.Status} {r.Done} {r.Message}");
            }
        }
        // A spot outside every base: east of the bot, far enough that no base covers it.
        WorldPosition? outside = null;
        foreach (var d in new[] { 300.0, 600.0, 1200.0 })
            if (Bases.At(at with { X = at.X + d }) is null) { outside = at with { X = at.X + d }; break; }
        return new
        {
            base_id = home.Id.ToString(), base_index = home.Index, altar = _altar.Value,
            magic1 = _magic1.Value, magic2 = _magic2.Value, plain = _plain.Value,
            inside = Pos(at), outside = outside is { } o ? Pos(o) : null,
            rubble = rubble.Value, stone = stone.Value, tool = ToolItem.Value, brush = _brush?.Id ?? 0,
            base_rubble_before = before, base_rubble_after = Bases.Storage(home.Id).Distinct().Sum(c => (long)Count(c, rubble)),
            fill = Fill.Select(f => new[] { f.Rubble, f.Stone }).ToArray(),
        };
    }

    private EntityId Place(string template, WorldPosition at)
    {
        var e = Build.PlaceProp(template, at, null, 0, InBases);
        if (e.IsNone) throw new InvalidOperationException($"PlaceProp {template} at {at} placed nothing");
        _placed.Add(e);
        return e;
    }

    private async Task<object> Chest(int which, int n)
    {
        var chest = which switch { 1 => _magic1, 2 => _magic2, 0 => _plain, _ => EntityId.None };
        if (chest.IsNone) throw new InvalidOperationException("run tm setup first (or a chest 0|1|2)");
        var rubble = Item(Rubble);
        var r = n >= 0 ? await Items.Give(chest, rubble, n) : await Items.Take(chest, rubble, -n);
        return new { chest = chest.Value, delta = n, status = r.Status.ToString(), done = r.Done, now = Count(chest, rubble) };
    }

    // Drive the same versioned inputs as the action-holds lab. Observe the game's results separately in Snap.
    private static ReflectedValue Selection(EntityId bot) => Reflected.Component(bot, "SlotSelection")
        ?? throw new InvalidOperationException("missing SlotSelection");

    private static string Input(EntityId bot, string action, string field, uint value)
    {
        var input = Reflected.Component(bot, "PlayerInput") ?? throw new InvalidOperationException("missing PlayerInput");
        var path = $"fromClient.{action}.";
        var version = path + "versionData.version";
        var next = unchecked(input.Get<uint>(version) + 1);
        input[path + field] = value;
        input[version] = next;
        return Json(new { action, value, version = next });
    }

    private static string SelectBar(EntityId bot, int index)
    {
        if (index is < 0 or >= 16) throw new ArgumentOutOfRangeException(nameof(index));
        return Input(bot, "actionbarSelectionAction", "selectedIndex.index", (uint)index);
    }

    private async Task<object> Hold(EntityId bot)
    {
        var login = Players.Find(bot) ?? throw new InvalidOperationException("missing bot");
        var previous = PlayerStates.EquipmentOf(bot)?.HotbarIndex ?? -1;
        var away = previous is >= 0 and < 16 ? previous : 0;
        var slots = Items.Read(bot)?.Slots ?? throw new InvalidOperationException("missing bot inventory");
        var brush = new ItemId(_brush?.Id ?? 0);
        if (brush.IsNone) throw new InvalidOperationException("no family brush");
        for (var bar = 0; bar < 2; bar++)
        {
            var page = new EntityId(Selection(bot).Get<uint>($"actionbarEntityIds[{bar}].id"));
            var free = slots.FirstOrDefault(s => s.Slot.Inventory == page && s.IsEmpty && 8 * bar + s.Slot.Index != away);
            if (free is null || page.IsNone) continue;
            var index = 8 * bar + free.Slot.Index;
            var result = await Items.Give(bot, brush, 1, slot: free.Slot);
            if (Players.Find(bot) is not { } live || !LiveBot(live) || live.Handle != login.Handle ||
                live.AccountId != login.AccountId || live.JoinedStep != login.JoinedStep)
                throw new InvalidOperationException("bot login changed during give");
            if (result.Status != ItemsStatus.Done || result.Done != 1 ||
                Items.Read(bot)?.Slots.Any(s => s.Slot == free.Slot && s.Item == brush && s.Count == 1) != true)
                throw new InvalidOperationException($"brush did not reach the requested slot ({result.Status})");
            SelectBar(bot, index);
            return new { index, away, brush = brush.Value };
        }
        throw new InvalidOperationException("no free alternate hotbar slot for the brush");
    }

    private string Snap(EntityId actor)
    {
        if (actor.IsNone) return Json(new { error = "no actor" });
        var rubble = Item(Rubble);
        var stone = Item(Stone);
        var player = Players.Find(actor);
        if (player is { InGame: true } && !LiveBot(player))
            throw new InvalidOperationException("only a lab bot may be observed");
        var ok = ToolMaterials.TrySnapshot(actor, ToolItem, out var snap);
        if (player is not { InGame: true })
            return Json(new { actor = actor.Value, ok, rows = snap?.Entries.Count, left = true });
        var cap = Capabilities.Get("tools.material_snapshot");
        // Ground truth from this login. Missing permission evidence is not a denied permission.
        if (!player.PermissionsKnown || Players.Diagnostics.RawSlot(player.Slot) is not { } raw ||
            raw.State != 3 || raw.Entity != actor.Value || raw.Handle != player.Handle || raw.AccountId != player.AccountId ||
            raw.InfoEntity != actor.Value || raw.InfoHandle != player.Handle)
            throw new InvalidOperationException("no matching live player and access record");
        var equipment = PlayerStates.EquipmentOf(actor) ?? throw new InvalidOperationException("no equipment observation");
        var terrain = Selection(actor).Get<uint>("materialSelection.terrainMaterialItemId.value");
        var access = new
        {
            group_bit = player.Can(PlayerPermissions.AccessInventories),
            live_bit = (raw.InfoAdminByte & 0x02) != 0,
            slot = player.Slot, in_game = player.InGame, joined = player.JoinedStep,
        };
        var pos = World.Position(actor) ?? throw new InvalidOperationException("no position for the observed bot");
        var home = Bases.At(pos);
        var storage = home is null ? Array.Empty<EntityId>() : Bases.Storage(home.Id).Distinct().ToArray();
        if (storage.Any(c => c.IsNone || c.IsPlayer)) throw new InvalidOperationException("invalid storage list");
        return Json(new
        {
            actor = actor.Value, tool = ToolItem.Value, ok,
            session = snap?.Session, revision = snap?.Revision,
            selected_item = snap?.SelectedItem?.Value, selected_material = snap?.SelectedMaterial,
            rows = snap?.Entries.Select(r => new { item = r.Item.Value, cell = r.TerrainMaterial, rate = r.VoxelsPerItem, backpack = r.Backpack, chests = r.MagicChests }).ToArray(),
            cap = new { state = cap.State.ToString(), reason = cap.Reason.ToString(), text = cap.ReasonText },
            truth = new
            {
                held = equipment.Held.Id, hotbar = equipment.HotbarIndex, terrain,
                backpack_rubble = Count(actor, rubble), backpack_stone = Count(actor, stone), access,
                position = Pos(pos), base_id = home?.Id.ToString(), storage_count = storage.Length,
                placed_in_stock = new[] { storage.Contains(_magic1), storage.Contains(_magic2), storage.Contains(_plain) },
                stock_rubble = home is null ? 0 : Bases.Stock(home.Id, rubble),
                storage_rubble = storage.Sum(c => (long)Count(c, rubble)), storage_stone = storage.Sum(c => (long)Count(c, stone)),
                plain_rubble = Count(_plain, rubble), magic1_rubble = Count(_magic1, rubble), magic2_rubble = Count(_magic2, rubble),
            },
        });
    }

    private string NotATool(EntityId actor, string which)
    {
        var item = which == "brush" ? new ItemId(_brush?.Id ?? 0) : Item(Rubble);
        var ok = ToolMaterials.TrySnapshot(actor, item, out var snap);
        return Json(new { tool = item.Value, ok, rows = snap?.Entries.Count });
    }

    private async Task<object> Cleanup()
    {
        var targets = _placed.Append(_altar).Where(e => !e.IsNone).ToArray();
        var removed = 0;
        foreach (var e in targets)
            try { if (World.Exists(e) && Build.RemoveProp(e, Altars)) removed++; } catch (Exception x) { L($"remove {e}: {x.Message}"); }
        for (var i = 0; i < 120 && targets.Any(World.Exists); i++) await Context.Scheduler.NextTick();
        var remaining = targets.Where(World.Exists).Select(e => e.Value).ToArray();
        _placed.Clear();
        _altar = _magic1 = _magic2 = _plain = EntityId.None;
        _state["setup"] = "cleaned up";
        return new { expected = targets.Length, removed, remaining };
    }
}
