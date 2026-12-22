// SPDX-License-Identifier: MIT
// Buffs gained and ended (since 0.2.0-dev.32.37): Kiln compares the buff slots of the entities it watches once a step
// (BuffWatch), on the tick thread in Pre, only while someone subscribes or an immunity needs it.
namespace Kiln;

/// <summary>An entity got a buff or debuff it did not have at the previous step: any source (an enemy's attack, a food,
/// a potion, the game's own programs, <see cref="Abilities.ApplyBuff"/>). Posted on the tick thread in Pre, the step after
/// the game put it in the entity's buff slots, only while the event has subscribers. Watched: every player in game, and
/// the entities a mod asked for with <see cref="Abilities.WatchBuffs"/> or gave an immunity
/// (<see cref="Abilities.GrantImmunity"/>). A buff the entity already had when Kiln started watching it (a player's saved
/// buffs at the join, the buffs of a world that was running before the first subscriber) is no gain; a renewal,
/// replacement or level change of a buff it keeps (the game's refresh and replace) is none either; one buff swapped for
/// another in a step is an end and a gain. An immune entity's buff that came past the game's applyBuff (a food, a timed
/// follow-up) is gained, then ends (Removed) when Kiln takes it off. Server (a dedicated server, or the world a game
/// hosts): a joined client has no buff slots and never posts it. Observe only (it already happened;
/// <see cref="Abilities.GrantImmunity"/> keeps a buff off).
/// Since 0.2.0-dev.32.37.</summary>
[ServerOnly]
public sealed class BuffGainedEvent : KilnEvent
{
    static BuffGainedEvent() => Abilities.BuffWatcher.Hook();

    internal BuffGainedEvent(EntityId target, BuffId buff, BuffSlots slot, TimeSpan? remaining, int level, EntityId buffEntity)
    {
        Target = target;
        Buff = buff;
        Slot = slot;
        Remaining = remaining;
        Level = level;
        BuffEntity = buffEntity;
    }

    /// <summary>The entity that got the buff (a player, a creature, an NPC).</summary>
    public EntityId Target { get; }

    /// <summary>The buff (<see cref="BuffId.DisplayName"/> is its name: "Hemotoxin").</summary>
    public BuffId Buff { get; }

    /// <summary>Where it sits: one of <see cref="BuffSlots.Food"/>, <see cref="BuffSlots.Buff"/>,
    /// <see cref="BuffSlots.Debuff"/>, <see cref="BuffSlots.Rested"/>, <see cref="BuffSlots.TerrainDebuff"/>.</summary>
    public BuffSlots Slot { get; }

    /// <summary>Its time left when Kiln saw it. Often null: the game fills it in one to three steps after the buff is in its
    /// slot (read it then with <see cref="Abilities.BuffsOf"/>).</summary>
    public TimeSpan? Remaining { get; }

    /// <summary>Its level; 0 when the game has not filled it in yet, as with <see cref="Remaining"/>.</summary>
    public int Level { get; }

    /// <summary>The game's buff entity (its program runs there); none when the slot named none.</summary>
    public EntityId BuffEntity { get; }

    /// <summary>"Hemotoxin (0x5ac4f364) gained by 12".</summary>
    public override string ToString() => $"{Buff.DisplayName} ({Buff}) gained by {Target}";
}

/// <summary>Why a buff ended (<see cref="BuffEndedEvent.Reason"/>). Since 0.2.0-dev.32.37.</summary>
public enum BuffEndReason
{
    /// <summary>Its time ran out.</summary>
    Expired = 0,
    /// <summary>It was taken off before its end: a cure or cleanse (an antidote, a cleansing tonic), a death, the game's
    /// own programs, another buff that took its slot, or a mod's <see cref="Abilities.RemoveBuff(EntityId, uint)"/> /
    /// <see cref="Abilities.RemoveBuffs"/> (then <see cref="BuffEndedEvent.Mod"/> names the mod) or an immunity.</summary>
    Removed = 1,
    /// <summary>The entity left the world (a player who disconnected, a creature that despawned) while it had the buff.</summary>
    TargetGone = 2,
}

/// <summary>A buff or debuff an entity had at the previous step is gone: it ran out (<see cref="BuffEndReason.Expired"/>),
/// was taken off (<see cref="BuffEndReason.Removed"/>: cured, cleansed, removed by a mod) or its entity left
/// (<see cref="BuffEndReason.TargetGone"/>). Posted on the tick thread in Pre, the step after the game cleared the slot,
/// only while the event has subscribers; the entities watched are <see cref="BuffGainedEvent"/>'s. Unlike
/// <see cref="BuffRemovedEvent"/> (Kiln's own removals only) it covers every way a buff ends. A world that stops posts
/// none (the next world's players start over). Server. Observe only.
/// Since 0.2.0-dev.32.37.</summary>
[ServerOnly]
public sealed class BuffEndedEvent : KilnEvent
{
    static BuffEndedEvent() => Abilities.BuffWatcher.Hook();

    internal BuffEndedEvent(EntityId target, BuffId buff, BuffSlots slot, BuffEndReason reason, string? mod)
    {
        Target = target;
        Buff = buff;
        Slot = slot;
        Reason = reason;
        Mod = mod;
    }

    /// <summary>The entity the buff was on.</summary>
    public EntityId Target { get; }

    /// <summary>The buff.</summary>
    public BuffId Buff { get; }

    /// <summary>Where it sat (one flag of <see cref="BuffSlots"/>).</summary>
    public BuffSlots Slot { get; }

    /// <summary>Why it ended. Expired is told from Removed by the buff's end: a buff gone at its end (within 0.1 s) ran
    /// out, one gone earlier was taken off.</summary>
    public BuffEndReason Reason { get; }

    /// <summary>The id of the mod whose <see cref="Abilities.RemoveBuff(EntityId, uint)"/> took it off; null for every
    /// other end (the game's, an immunity's, Kiln's outside any mod).</summary>
    public string? Mod { get; }

    /// <summary>"Hemotoxin (0x5ac4f364) ended on 12: Removed".</summary>
    public override string ToString() => $"{Buff.DisplayName} ({Buff}) ended on {Target}: {Reason}";
}
