// SPDX-License-Identifier: MIT
// What the kit's players are seen in: the test puts a piece on or opens a wing, Kiln.Visuals' own watch (SeenGearWatch) reads it.
namespace Kiln.TestKit;

public sealed partial class HarnessVisuals
{
    /// <summary>The player is seen in <paramref name="item"/> from now on, as <see cref="Kiln.Visuals.Seen"/> and
    /// <see cref="SeenGearChangedEvent"/> tell it at the next steps. Armour is drawn on the body; a shield and a held weapon
    /// get an entity of their own. Since 1.0.</summary>
    /// <param name="player">The player.</param>
    /// <param name="slot"><see cref="VisualSlot.Head"/> to <see cref="VisualSlot.MainHand"/>; a wing is
    /// <see cref="OpenWing"/>.</param>
    /// <param name="item">The piece; it needn't be in the player's inventory.</param>
    /// <returns>The entity that is drawn: the player's for armour.</returns>
    /// <exception cref="ArgumentException">Another slot, no item, or a player who isn't in game yet.</exception>
    public EntityId Wear(EntityId player, VisualSlot slot, ItemId item)
    {
        if ((int)slot is < 0 or >= SeenFacts.Places) throw new ArgumentException($"{slot} is not a slot to wear a piece in", nameof(slot));
        return Put(player, slot, item, slot is VisualSlot.Shield or VisualSlot.MainHand);
    }

    /// <summary>The slot is empty from now on; a weapon's or shield's entity goes. Since 1.0.</summary>
    /// <param name="player">The player.</param>
    /// <param name="slot">The slot.</param>
    public void TakeOff(EntityId player, VisualSlot slot)
    {
        (ItemId Item, EntityId Entity) was;
        lock (State.Gate)
            if (!State.Worn.Remove((player, slot), out was)) return;
        if (!was.Entity.IsNone) _harness.Entities.Destroy(was.Entity);
    }

    /// <summary>The player's glider is open from now on: a wing of its own hangs over them until <see cref="CloseWing"/>. The
    /// game's delay of 0.15 seconds is not modelled, and the player's state does not change. Since 1.0.</summary>
    /// <param name="player">The player.</param>
    /// <param name="glider">The glider item.</param>
    /// <returns>The wing's entity, where the player stands.</returns>
    /// <exception cref="ArgumentException">No item, or a player who isn't in game yet.</exception>
    public EntityId OpenWing(EntityId player, ItemId glider) => Put(player, VisualSlot.Glider, glider, true);

    /// <summary>The wing is gone, with its entity. Since 1.0.</summary>
    /// <param name="player">The player.</param>
    public void CloseWing(EntityId player) => TakeOff(player, VisualSlot.Glider);

    /// <summary>With false nothing of the player can be read, as when they are too far away for a client:
    /// <see cref="SeenGearState.Unknown"/>. Since 1.0.</summary>
    /// <param name="player">The player.</param>
    /// <param name="readable">Whether the player can be read.</param>
    public void SetReadable(EntityId player, bool readable)
    {
        lock (State.Gate)
            if (readable) State.Unseen.Remove(player);
            else State.Unseen.Add(player);
    }

    private EntityId Put(EntityId player, VisualSlot slot, ItemId item, bool own)
    {
        var here = _harness.Players.All.Where(p => p.Entity == player).ToArray();
        if (player.IsNone || (here.Length > 0 && !here.Any(static p => p.InGame)))
            throw new ArgumentException("the player isn't in game: a fake player is from the step after Join on", nameof(player));
        if (item.IsNone) throw new ArgumentException("no item: use TakeOff or CloseWing", nameof(item));
        TakeOff(player, slot);
        var at = here.FirstOrDefault(static p => p.InGame)?.Position;
        var entity = !own ? default : at is { } place ? _harness.Entities.Create(place) : _harness.Entities.Create();
        lock (State.Gate) State.Worn[(player, slot)] = (item, entity);
        return own ? entity : player;
    }
}

internal sealed class KitSeenGearHost(KilnHarness harness) : ISeenGearHost
{
    private VisualsFakeState State => KitFakes.State<VisualsFakeState>(harness);

    public ulong Session => 1;

    public void Players(List<EntityId> into)
    {
        foreach (var player in harness.Players.All)
            if (player.InGame) into.Add(player.Entity);
    }

    public bool Read(EntityId player, bool gear, bool wing, SeenFacts into)
    {
        if (!harness.Players.All.Any(p => p.InGame && p.Entity == player)) return false;
        lock (State.Gate)
        {
            if (State.Unseen.Contains(player)) return false;
            for (var place = 0; place < SeenFacts.Places; place++)
            {
                var (item, entity) = State.Worn.GetValueOrDefault((player, (VisualSlot)place));
                into.Rows[place] = new(item.Value, entity, null);
                if (place < into.Worn.Length) into.Worn[place] = item.Value;
            }
            into.WingKnown = true;
            if (State.Worn.TryGetValue((player, VisualSlot.Glider), out var open)) into.Wing = new(open.Item.Value, open.Entity, null);
        }
        return true;
    }

    public VisualOverride? Effective(EntityId player, VisualSlot slot) => Kiln.Visuals.Effective(player, slot);
}
