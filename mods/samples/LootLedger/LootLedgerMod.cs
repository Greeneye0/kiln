// SPDX-License-Identifier: MIT
// Loot ledger: ItemsReceivedEvent and MoveOptions.AsPickup (0.2.0-dev.32.11, docs/kiln/services/items.md).
//   - every item that enters a player's inventories (a pickup, a chest, crafting, a reward, another mod's Give or Move) goes
//     into that player's ledger, with where it came from; /ledger shows the last ten;
//   - /grab takes the first stack of the nearest container within 6 m like a pickup: the game's own pickup notice ("+N",
//     its PickupEvent with the container as the source), where the server has it; a plain move otherwise.
// A ledger goes when its player leaves: their entity id is their slot, so it is not shown to whoever comes next.
using Kiln;

namespace LootLedger;

public sealed class LootLedgerMod : Mod
{
    private const int Kept = 10;     // lines per player
    private const double Reach = 6;  // metres, for /grab

    private readonly Dictionary<EntityId, Queue<string>> _ledger = [];  // tick thread only

    public override void OnLoad()
    {
        if (!Items.ReceivedEventsAvailable)
            Log.Warn($"loot-ledger: items received are off here ({Capabilities.Why("items.received")}); /ledger stays empty");
        Events.On<ItemsReceivedEvent>(OnReceived);
        // a player's entity id is their slot, and the next player in it gets the same id: a ledger goes with its player
        Events.On<PlayerLeftEvent>(e => _ledger.Remove(e.Player.Entity));
    }

    private void OnReceived(ItemsReceivedEvent e)
    {
        var from = e.Kind switch
        {
            ReceivedKind.Inventory => $"from {(Items.ContainerNamesAvailable ? Items.ContainerName(e.Source) : null) ?? e.Source.ToString()}",
            ReceivedKind.World => "picked up",
            ReceivedKind.Created => "made",
            _ => "arrived",
        };
        var gear = e.Level is { } level ? $" (level {level}{(e.Rarity is { } r ? $", {r}" : "")})" : "";
        var by = e.Mod is { } mod ? $" by {mod}" : "";
        var line = $"{e.Count} x {e.DisplayName}{gear} {from}{by}";
        if (!_ledger.TryGetValue(e.Player, out var lines)) _ledger[e.Player] = lines = new Queue<string>();
        lines.Enqueue(line);
        while (lines.Count > Kept) lines.Dequeue();
    }

    public override void OnUnload() => _ledger.Clear();

    [Command("ledger", Description = "the last items that entered your inventory, and where they came from")]
    private string Ledger(CommandContext c)
    {
        if (!c.Source.IsPlayer) throw new CommandException("only a player has a ledger");
        return _ledger.TryGetValue(c.Source.Player, out var lines) && lines.Count > 0
            ? string.Join("\n", lines.Reverse())
            : "nothing yet";
    }

    [Command("grab", Description = "take the first stack of the nearest container within 6 m, like a pickup")]
    private string Grab(CommandContext c)
    {
        if (!c.Source.IsPlayer) throw new CommandException("only a player can grab");
        if (!Items.Available || !World.Available || !Chat.Available)
            throw new CommandException("grabbing needs kiln.items, kiln.world and kiln.chat, which are not all available on this server");
        if (!Items.MovesAvailable) throw new CommandException("moves are not available on this server");
        var player = c.Source.Player;
        var at = World.Position(player) ?? throw new CommandException("you are not in the world yet");
        EntityId? nearest = null;
        var best = double.MaxValue;
        foreach (var container in Items.FindInventories(InventoryKinds.Containers | InventoryKinds.NonEmpty))
        {
            if (World.Position(container) is not { } p) continue;
            var d = p.DistanceTo(at);
            if (d <= Reach && d < best) (nearest, best) = (container, d);
        }
        if (nearest is not { } chest) return $"no container with something in it within {Reach:0} m";
        var slot = Items.Read(chest)?.Slots.FirstOrDefault(s => !s.IsEmpty);
        if (slot is null) return "that container is empty";
        var options = Items.PickupMovesAvailable ? MoveOptions.AsPickup : MoveOptions.None;
        _ = GrabAsync(player, chest, slot, options);
        return $"taking {slot.Count} x {slot.DisplayName}{(options == MoveOptions.None ? " (a plain move: no pickup notice on this server)" : "")}";
    }

    private async Task GrabAsync(EntityId player, EntityId chest, InventorySlot slot, MoveOptions options)
    {
        var r = await Items.Move(chest, slot.Slot, player, 0, options);
        if (!r.Succeeded && Chat.Available) Chat.Tell(player, $"could not take it: {r.Status} {r.Message}");
    }
}
