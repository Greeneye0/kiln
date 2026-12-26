// SPDX-License-Identifier: MIT
// Sample: cancelable decisions (docs/kiln/services/decisions.md). The game is about to let you die, give you an item
// you walked over, or equip a ring: a handler refuses it, and every decision ends in one DecisionCompletedEvent.
//
//   /survive          you cannot die: a lethal loss leaves you at 1 health (again to turn it off)
//   /nopickup <item>  walk-over pickups of that item (name or id) are refused for you (again to turn it off)
//   /noring           equipping a ring is refused for you (again to turn it off)
//   /watchme          your health, stamina and inventory are watched: each change is logged with who made it
//                     (Kiln's writers by name, otherwise Unknown; again to turn it off)
//
// Each player's choice applies to that player only: the handlers filter on the players who asked, so nothing is held
// for anyone else. /survive and /nopickup require events.death and events.pickup respectively. A player's choices go when
// they leave: their entity id is their slot, and the next player in it gets the same id.
using Kiln;

namespace DecisionsSample;

public sealed class DecisionsSampleMod : Mod
{
    private readonly HashSet<EntityId> _survive = [];
    private readonly Dictionary<EntityId, ItemId> _noPickup = [];
    private readonly HashSet<EntityId> _noRing = [];
    private readonly List<IDisposable> _subs = [];

    public override void OnLoad()
    {
        // every decision's end: what the handlers asked for, and what came of it
        _subs.Add(Events.On<DecisionCompletedEvent>(e =>
            Log.Info($"decision {e.Result.Id.Request}: {e.Result.Status} (subject {e.Result.Subject}){(e.Result.Reason is { } r ? ": " + r : "")}")));
        _subs.Add(Events.On<PlayerLeftEvent>(e => Forget(e.Player.Entity)));
    }

    // what a player asked for goes with them: the next player in their slot has their entity id
    private void Forget(EntityId p)
    {
        if (_survive.Remove(p)) Dying();
        if (_noPickup.Remove(p)) Picking();
        if (_noRing.Remove(p)) Equipping();
        if (_watches.Remove(p, out var had))
        {
            had.Handler.Dispose();
            had.Watch.Dispose();
        }
    }

    public override void OnUnload()
    {
        foreach (var s in _subs) s.Dispose();
        foreach (var (watch, handler) in _watches.Values)
        {
            handler.Dispose();
            watch.Dispose();
        }
    }

    // A handler that filters on the players in `who`: subscribed again when the set changes, so the service holds the
    // actions of exactly those players (an unfiltered handler would hold every one in the world).
    private IDisposable? _dying, _picking, _equipping;

    [Command("survive", Description = "toggle: a lethal loss leaves you at 1 health instead of killing you")]
    private void Survive(CommandContext c)
    {
        var p = Me(c);
        if (!Capabilities.Is("events.death")) throw new CommandException($"refusing a death is off here: {Capabilities.Why("events.death")}");
        var on = _survive.Add(p) || !_survive.Remove(p);
        Dying();
        c.Reply(on ? "you cannot die now: a lethal loss leaves you at 1 health" : "you can die again");
    }

    private void Dying()
    {
        _dying?.Dispose();
        _dying = _survive.Count == 0 ? null : Events.On<EntityDyingEvent>(e =>
        {
            e.SurvivalHealth = 1;
            e.Cancel();
        }, EventFilter.ForEntities(_survive));
    }

    [Command("nopickup", Description = "toggle: walking over this item does not pick it up for you")]
    private void NoPickup(CommandContext c, string item)
    {
        var p = Me(c);
        if (!Capabilities.Is("events.pickup")) throw new CommandException($"refusing a pickup is off here: {Capabilities.Why("events.pickup")}");
        var info = Items.Lookup(item) ?? throw new CommandException($"no item {item}");
        bool on;
        if (_noPickup.TryGetValue(p, out var had) && had == info.Id)
        {
            _noPickup.Remove(p);
            on = false;
            // what was refused for this player is asked again at the next attempt
            _ = Decisions.ReevaluatePickup(EntityId.None, p);  // Ok = false (NoActiveExposure) when nothing was refused: fine
        }
        else
        {
            _noPickup[p] = info.Id;
            on = true;
        }
        Picking();
        c.Reply(on ? $"walking over {info.Label} does not pick it up for you" : $"you pick up {info.Label} again");
    }

    private void Picking()
    {
        _picking?.Dispose();
        _picking = _noPickup.Count == 0 ? null : Events.On<ItemPickingUpEvent>(e =>
        {
            if (_noPickup.TryGetValue(e.Receiver, out var refused) && e.Item == refused) e.Cancel();
        }, EventFilter.ForEntities(_noPickup.Keys));
    }

    [Command("noring", Description = "toggle: you cannot put on a ring")]
    private void NoRing(CommandContext c)
    {
        var p = Me(c);
        if (!Capabilities.Is("events.equip")) throw new CommandException($"refusing an equip is off here: {Capabilities.Why("events.equip")}");
        var on = _noRing.Add(p) || !_noRing.Remove(p);
        Equipping();
        c.Reply(on ? "you cannot put on a ring now" : "you can put on rings again");
    }

    private void Equipping()
    {
        _equipping?.Dispose();
        _equipping = _noRing.Count == 0 ? null : Events.On<PlayerEquippingEvent>(e =>
        {
            if (e.Change is SingleEquipmentChange { Operation: EquipmentChangeKind.Equip, Slot: EquipmentSlot.Ring0 or EquipmentSlot.Ring1 }) e.Cancel();
        }, EventFilter.ForEntities(_noRing));
    }

    // Named component watches (since 0.2.0-dev.29): a watch names what is followed; the handler only filters.
    private readonly Dictionary<EntityId, (ComponentWatch Watch, IDisposable Handler)> _watches = [];

    [Command("watchme", Description = "toggle: log every change of your health, stamina and inventory, and who made it")]
    private void WatchMe(CommandContext c)
    {
        var p = Me(c);
        if (_watches.Remove(p, out var had))
        {
            had.Handler.Dispose();
            had.Watch.Dispose();
            c.Reply("your components are not watched any more");
            return;
        }
        if (!Capabilities.Is(ComponentChanges.Capability)) throw new CommandException($"watches are off here: {Capabilities.Why(ComponentChanges.Capability)}");
        var r = ComponentChanges.Watch(new(ComponentWatchScope.Entities, [p],
            ObservedComponents.Health | ObservedComponents.Stamina | ObservedComponents.Inventory, ComponentWatchExpansion.PlayerInventoryAndItems));
        if (!r.Ok) throw new CommandException($"the watch was refused: {r.Reason}");
        var handler = Events.On<ComponentValueChangedEvent>(e =>
            Log.Info($"{e.Component} of {e.Entity} (yours: {p}) changed at step {e.Step}: {e.Origin}{(e.SourceMod is { } m ? " by " + m : "")}"),
            EventFilter.ForEntity(p));  // a filter on the root also sees its linked inventory pages
        _watches[p] = (r.Watch!, handler);
        c.Reply($"watching {r.Pairs} of your components; changes go to the server log");
    }

    private static EntityId Me(CommandContext c) =>
        c.Source.Player.IsNone ? throw new CommandException("only a player in the world can do this") : c.Source.Player;
}
