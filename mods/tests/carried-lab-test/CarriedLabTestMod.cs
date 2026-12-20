// SPDX-License-Identifier: MIT
// Lab only. /cl commands, typed by a lab bot (tools/labbot: bot.command("cl ...")), for tools/labbot/verify_carried_rejoin.py
// (kiln.items' carried pairs over a saved rejoin; docs/re/labbot.md "Saved rejoins", docs/re/player-storage.md "Carried
// pairs"). Every command acts on the inventory of the lab bot that typed it, and only of a live lab bot on a lab server:
//   cl snap LABEL            the bot's inventory slot by slot as it is now (Items.Read): every slot with its id, inventory,
//                            index, link and category; a filled one also its item id, count, item entity, worn
//                            state and instance ref. SelectedCell reads the actual worn and reference selections.
//   cl equip SLOT WHERE TOKEN  Items.Equip of the item in SLOT (hex id from snap) to EquipmentSlot WHERE
//   cl move SLOT TO TOKEN      Items.MoveWithin from the stamped before-move read to an empty cell of this bot
//   cl take SLOT TOKEN         Items.TakeChecked on the stamped gear in the preceding j2-live read
//   cl save TOKEN              Saves.Request: a world save (the captures of every player in game)
// The answer comes at once ("cl ... started"); the outcome of equip, move, take and save is a kiln.log line
// carried-lab: {"event": ..., "token": TOKEN, "ok": ..., ...} when it ended. Synthetic data of a lab bot only: no names
// of players, no character id, no bytes.
using System.Text.Json.Nodes;
using Kiln;

namespace CarriedLabTest;

public sealed class CarriedLabTestMod : Mod
{
    private IDisposable? _cmd;
    private (int Visit, string Label, InventoryContents Inventory)? _source;

    public override void OnLoad()
    {
        _cmd = Commands.Register("cl", Run, CommandPermission.Admin, usage: "snap LABEL | equip SLOT WHERE TOKEN | move SLOT TO TOKEN | take SLOT TOKEN | save TOKEN",
            description: "carried-lab-test (lab bots only)");
        Log.Info("carried-lab-test: /cl ready (lab bots only)");
    }

    public override void OnUnload()
    {
        _source = null;
        _cmd?.Dispose();
    }

    private void Run(CommandContext c)
    {
        var a = c.Args;
        if (Refusal(c.Source.Player, out var visit) is { } no)
        {
            c.Reply("cl refused: " + no);
            return;
        }
        var bot = c.Source.Player;
        try
        {
            switch (a.Count > 0 ? a[0] : "")
            {
                case "snap" when a.Count == 2:
                    c.Reply($"cl snap {a[1]}: {Snap(bot, visit, a[1])} slots logged");
                    return;
                case "equip" when a.Count == 4:
                    var where = Enum.Parse<EquipmentSlot>(a[2], ignoreCase: true);
                    Later(visit, a[3], "equip", async o =>
                    {
                        var r = await Items.Equip(bot, Slot(a[1]), where);
                        o["ok"] = r.Ok;
                        o["status"] = r.Status.ToString();
                        o["to"] = r.To.Value.ToString("x");
                        o["item"] = r.Item.Value;
                    });
                    break;
                case "move" when a.Count == 4:
                    var move = _source;
                    _source = null;
                    if (move is not { Label: "before-move" } prior || prior.Visit != visit || prior.Inventory.Entity != bot)
                        throw new InvalidOperationException("move needs this visit's before-move snapshot");
                    var fromCell = Slot(a[1]);
                    var toCell = Slot(a[2]);
                    var expected = prior.Inventory.Slots.FirstOrDefault(s => s.Slot == fromCell && !s.IsEmpty && !s.Ref.IsNone)
                                   ?? throw new ArgumentException("no stamped item at that slot in before-move");
                    var emptyCell = prior.Inventory.Slots.FirstOrDefault(s => s.Slot == toCell && s.IsEmpty)
                                    ?? throw new ArgumentException("no empty destination in before-move");
                    Later(visit, a[3], "move", async o =>
                    {
                        var r = await Items.MoveWithin(bot, expected, emptyCell, 1, MoveOptions.ActionBar);
                        o["slot"] = expected.Slot.Value.ToString("x");
                        o["to"] = emptyCell.Slot.Value.ToString("x");
                        o["item"] = expected.Item.Value;
                        o["entity"] = expected.ItemEntity.Value;
                        o["serial"] = expected.Ref.Entity.Serial;
                        o["ok"] = r.Succeeded;
                        o["status"] = r.Status.ToString();
                        o["done"] = r.Done;
                    });
                    break;
                case "take" when a.Count == 3:
                    var from = Slot(a[1]);
                    var source = _source;
                    _source = null;
                    if (source is not { Label: "j2-live" } read || read.Visit != visit || read.Inventory.Entity != bot)
                        throw new InvalidOperationException("take needs this visit's j2-live snapshot");
                    var slot = read.Inventory.Slots.FirstOrDefault(s => s.Slot == from && !s.IsEmpty && !s.Ref.IsNone)
                               ?? throw new ArgumentException("no stamped item at that slot in j2-live");
                    Later(visit, a[2], "take", async o =>
                    {
                        var r = await Items.TakeChecked(bot, slot);
                        o["slot"] = slot.Slot.Value.ToString("x");
                        o["entity"] = slot.ItemEntity.Value;
                        o["serial"] = slot.Ref.Entity.Serial;
                        o["ok"] = r.Succeeded;
                        o["status"] = r.Status.ToString();
                        o["done"] = r.Done;
                        o["item"] = slot.Item.Value;
                    });
                    break;
                case "save" when a.Count == 2:
                    Later(visit, a[1], "save", async o =>
                    {
                        var r = await Saves.Request();
                        o["ok"] = r.Ok;
                        o["revision"] = r.Revision;
                    });
                    break;
                default:
                    c.Reply("cl snap LABEL | equip SLOT WHERE TOKEN | move SLOT TO TOKEN | take SLOT TOKEN | save TOKEN");
                    return;
            }
            c.Reply($"cl {a[0]} {a[^1]} started");
        }
        catch (Exception e) when (e is ArgumentException or FormatException or InvalidOperationException or KilnUnavailableException)
        {
            c.Reply($"cl {(a.Count > 0 ? a[0] : "")} failed: {e.Message}");
        }
    }

    // a live lab bot's own command on a lab server, and nothing else
    private static string? Refusal(EntityId source, out int visit)
    {
        visit = 0;
        if (source.IsNone) return "a lab bot types it (no player source)";
        try
        {
            if (!LabBots.Status().Available) return "not a lab server with bots";
            if (ServerCharacters.Enabled) return "server-held characters are enabled";
            var live = LabBots.All().Where(b => !b.Ended).ToArray();
            if (live.Length != 1 || !live[0].InGame || live[0].Entity != source || live[0].Name != "CL Alder")
                return "the single carried lab bot must be in game";
            var b = live[0];
            var players = Players.All.ToArray();
            if (players.Length != 1 || players[0].Entity != source || players[0].AccountId != b.Account ||
                CharacterData.KeyOf(source) != new CharacterKey(b.Account, b.CharacterId))
                return "player or character mismatch";
            visit = b.Id;
            return null;
        }
        catch (KilnUnavailableException e)
        {
            return e.Message;
        }
    }

    private static SlotId Slot(string hex) => new(Convert.ToUInt64(hex, 16));

    private int Snap(EntityId bot, int visit, string label)
    {
        _source = null;
        var inv = Items.Read(bot) ?? throw new InvalidOperationException("the bot has no inventory");
        if (!inv.Initialized || inv.Entity != bot) throw new InvalidOperationException("inventory not ready");
        var selected = new JsonObject();
        foreach (var where in Enum.GetValues<EquipmentSlot>())
        {
            var cell = Items.SelectedCell(bot, where);
            if (!cell.IsNone) selected[where.ToString()] = cell.Value.ToString("x");
        }
        var slots = new JsonArray();
        foreach (var s in inv.Slots)
        {
            var o = new JsonObject
            {
                ["slot"] = s.Slot.Value.ToString("x"), ["inv"] = s.Slot.Inventory.Value, ["index"] = s.Slot.Index,
                ["link"] = s.Link, ["category"] = s.Category.ToString(), ["empty"] = s.IsEmpty,
            };
            if (!s.IsEmpty)
            {
                o["item"] = s.Item.Value;
                o["count"] = s.Count;
                o["entity"] = s.ItemEntity.Value;
                o["equipped"] = s.IsEquipped;
                o["gear"] = s.IsGear;
                o["ref"] = s.Ref.IsNone ? null : new JsonObject { ["entity"] = s.Ref.Entity.Id.Value, ["serial"] = s.Ref.Entity.Serial };
            }
            slots.Add(o);
        }
        var inventories = new JsonArray(inv.Inventories.Select(i => (JsonNode)new JsonObject { ["inv"] = i.Inventory.Value, ["category"] = i.Category.ToString() }).ToArray());
        Emit(new JsonObject
        {
            ["event"] = "snap", ["label"] = label, ["bot"] = visit, ["selected"] = selected, ["entity"] = bot.Value, ["generic"] = inv.GenericSlots, ["available"] = inv.AvailableSlots,
            ["inventories"] = inventories, ["slots"] = slots,
        });
        if (label is "before-move" or "j2-live") _source = (visit, label, inv);
        return slots.Count;
    }

    // runs an item or save call that ends in a later step, then logs its outcome under the driver's token
    private void Later(int visit, string token, string what, Func<JsonObject, Task> run)
    {
        _ = Go();

        async Task Go()
        {
            var o = new JsonObject { ["event"] = what, ["token"] = token, ["bot"] = visit };
            try
            {
                await run(o);
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                o["ok"] = false;
                o["status"] = e.GetType().Name;
            }
            Emit(o);
        }
    }

    private void Emit(JsonObject o) => Log.Info("carried-lab: " + o.ToJsonString());
}
