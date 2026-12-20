// SPDX-License-Identifier: MIT
// Lab only. /cl commands, typed by a lab bot (tools/labbot: bot.command("cl ...")), for tools/labbot/verify_carried_rejoin.py
// (kiln.items' carried pairs over a saved rejoin; docs/re/labbot.md "Saved rejoins", docs/re/player-storage.md "Carried
// pairs"). Every command acts on the inventory of the lab bot that typed it, and only of a live lab bot on a lab server:
//   cl snap LABEL            the bot's inventory slot by slot as it is now (Items.Read): every slot with its id, inventory,
//                            index and category; a filled one also its item id and name, count, item entity, link, worn
//                            state, instance ref and move mark; the setup's generic and available counts
//   cl equip SLOT WHERE TOKEN  Items.Equip of the item in SLOT (hex id from snap) to EquipmentSlot WHERE
//   cl move SLOT TO TOKEN      Items.Move of the stack in SLOT to the bot's own slot TO (hex)
//   cl take SLOT TOKEN         Items.TakeSlot: the stack in SLOT is removed
//   cl save TOKEN              Saves.Request: a world save (the captures of every player in game)
// The answer comes at once ("cl ... started"); the outcome of equip, move, take and save is a kiln.log line
// carried-lab: {"event": ..., "token": TOKEN, "ok": ..., ...} when it ended. Synthetic data of a lab bot only: no names
// beyond the item's, no character id, no bytes.
using System.Text.Json.Nodes;
using Kiln;

namespace CarriedLabTest;

public sealed class CarriedLabTestMod : Mod
{
    private IDisposable? _cmd;

    public override void OnLoad()
    {
        _cmd = Commands.Register("cl", Run, CommandPermission.Admin, usage: "snap LABEL | equip SLOT WHERE TOKEN | move SLOT TO TOKEN | take SLOT TOKEN | save TOKEN",
            description: "carried-lab-test (lab bots only)");
        Log.Info("carried-lab-test: /cl ready (lab bots only)");
    }

    public override void OnUnload() => _cmd?.Dispose();

    private void Run(CommandContext c)
    {
        var a = c.Args;
        if (Refusal(c.Source.Player) is { } no)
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
                    c.Reply($"cl snap {a[1]}: {Snap(bot, a[1])} slots logged");
                    return;
                case "equip" when a.Count == 4:
                    var where = Enum.Parse<EquipmentSlot>(a[2], ignoreCase: true);
                    Later(a[3], "equip", async o =>
                    {
                        var r = await Items.Equip(bot, Slot(a[1]), where);
                        o["ok"] = r.Ok;
                        o["message"] = r.Message;
                        o["to"] = r.To.Value.ToString("x");
                        o["item"] = r.Item.Value;
                    });
                    break;
                case "move" when a.Count == 4:
                    Later(a[3], "move", async o =>
                    {
                        var r = await Items.Move(bot, Slot(a[1]), bot, toSlot: Slot(a[2]));
                        o["ok"] = r.Succeeded;
                        o["message"] = r.Message;
                        o["done"] = r.Done;
                    });
                    break;
                case "take" when a.Count == 3:
                    var from = Slot(a[1]);
                    var slot = Items.Read(bot)?.Slots.FirstOrDefault(s => s.Slot == from && !s.IsEmpty)
                               ?? throw new ArgumentException($"slot {a[1]} holds nothing");
                    Later(a[2], "take", async o =>
                    {
                        var r = await Items.TakeSlot(bot, slot);
                        o["ok"] = r.Succeeded;
                        o["message"] = r.Message;
                        o["done"] = r.Done;
                        o["item"] = slot.Item.Value;
                    });
                    break;
                case "save" when a.Count == 2:
                    Later(a[1], "save", async o =>
                    {
                        var r = await Saves.Request();
                        o["ok"] = r.Ok;
                        o["revision"] = r.Revision;
                        o["error"] = r.Error;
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
    private static string? Refusal(EntityId source)
    {
        if (source.IsNone) return "a lab bot types it (no player source)";
        try
        {
            if (!LabBots.Status().Available) return "not a lab server with bots";
            return LabBots.All().Any(b => b.InGame && b.Entity == source) ? null : "lab bots only";
        }
        catch (KilnUnavailableException e)
        {
            return e.Message;
        }
    }

    private static SlotId Slot(string hex) => new(Convert.ToUInt64(hex, 16));

    private int Snap(EntityId bot, string label)
    {
        var inv = Items.Read(bot) ?? throw new InvalidOperationException("the bot has no inventory");
        var slots = new JsonArray();
        foreach (var s in inv.Slots)
        {
            var o = new JsonObject
            {
                ["slot"] = s.Slot.Value.ToString("x"), ["inv"] = s.Slot.Inventory.Value, ["index"] = s.Slot.Index,
                ["category"] = s.Category.ToString(), ["empty"] = s.IsEmpty,
            };
            if (!s.IsEmpty)
            {
                o["item"] = s.Item.Value;
                o["name"] = Items.Lookup(s.Item.Value.ToString())?.Name ?? "";
                o["count"] = s.Count;
                o["entity"] = s.ItemEntity.Value;
                o["link"] = s.Link;
                o["equipped"] = s.IsEquipped;
                o["gear"] = s.IsGear;
                o["ref"] = s.Ref.IsNone ? null : new JsonObject { ["entity"] = s.Ref.Entity.Id.Value, ["serial"] = s.Ref.Entity.Serial };
                o["moveMark"] = s.MoveMark.ToString("x");
            }
            slots.Add(o);
        }
        var inventories = new JsonArray(inv.Inventories.Select(i => (JsonNode)new JsonObject { ["inv"] = i.Inventory.Value, ["category"] = i.Category.ToString() }).ToArray());
        Emit(new JsonObject
        {
            ["event"] = "snap", ["label"] = label, ["entity"] = bot.Value, ["generic"] = inv.GenericSlots, ["available"] = inv.AvailableSlots,
            ["inventories"] = inventories, ["slots"] = slots,
        });
        return slots.Count;
    }

    // runs an item or save call that ends in a later step, then logs its outcome under the driver's token
    private void Later(string token, string what, Func<JsonObject, Task> run)
    {
        _ = Go();

        async Task Go()
        {
            var o = new JsonObject { ["event"] = what, ["token"] = token };
            try
            {
                await run(o);
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                o["ok"] = false;
                o["message"] = $"{e.GetType().Name}: {e.Message}";
            }
            Emit(o);
        }
    }

    private void Emit(JsonObject o) => Log.Info("carried-lab: " + o.ToJsonString());
}
