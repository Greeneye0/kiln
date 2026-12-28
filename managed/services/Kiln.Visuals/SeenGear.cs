// SPDX-License-Identifier: MIT
// What a player is seen in, slot by slot: the item, the entity that is drawn and where an effect on it goes
// (Visuals.Seen, SeenGearChangedEvent). The reading is in SeenGearWatch.cs.
namespace Kiln;

/// <summary>What <see cref="Visuals.Seen"/> found in a slot. Since 1.0.</summary>
public enum SeenGearState
{
    /// <summary>It can't be read now: the player isn't in the world (any more), is too far away for this client, or this game
    /// version doesn't have what Kiln reads. Not the same as <see cref="Empty"/>.</summary>
    Unknown = 0,

    /// <summary>Nothing is seen there: the slot is empty, the piece is hidden, the wing is closed, the player is invisible.</summary>
    Empty = 1,

    /// <summary>A model on the player's own body, without an entity of its own: <see cref="SeenGear.Entity"/> is the player.
    /// Armour and a cloak are.</summary>
    OnBody = 2,

    /// <summary>An entity of its own, <see cref="SeenGear.Entity"/>: a weapon, a shield, the open wing of a glider, and the few
    /// headpieces that are a rigid model.</summary>
    OwnEntity = 3,
}

/// <summary>Names of <see cref="SeenGearState"/>. Since 1.0.</summary>
public static class SeenGearStateNames
{
    /// <summary>The state in English, never null or empty: "Can't be read now", "Nothing", "On the body", "Its own
    /// entity".</summary>
    public static string DisplayName(this SeenGearState state) => state switch
    {
        SeenGearState.Unknown => "Can't be read now",
        SeenGearState.Empty => "Nothing",
        SeenGearState.OnBody => "On the body",
        SeenGearState.OwnEntity => "Its own entity",
        _ => $"State {(int)state}",
    };
}

/// <summary>What a player is seen in, in one slot (<see cref="Visuals.Seen"/>). Since 1.0.</summary>
/// <param name="Slot">The slot asked for.</param>
/// <param name="State">What was found.</param>
/// <param name="Item">The item that is shown: a mod's look before the vanity piece before the armour. None when nothing is
/// shown, and for a wing whose item Kiln can't tell.</param>
/// <param name="Entity">The entity that is drawn: the wing, the weapon or the shield itself, else the player. None when nothing
/// is shown.</param>
/// <param name="AttachTo">The entity to play an effect on (<see cref="Vfx.PlayOn"/>), right on a server and on a client: the wing
/// itself, the player for everything else. A weapon or shield has no place of its own that a server could read, so an effect
/// goes on the part of the player's body it hangs on. None when nothing is shown.</param>
/// <param name="AttachSlot">The slot of <paramref name="AttachTo"/> for that effect. A weapon's or shield's is where it is now:
/// the hand, the arm, or its place on the back. An armour piece's is the part of the body it covers, the right one of
/// two.</param>
public readonly record struct SeenGear(
    VisualSlot Slot, SeenGearState State, ItemId Item, EntityId Entity, EntityId AttachTo, Slot AttachSlot)
{
    /// <summary>Something is seen there: <see cref="SeenGearState.OnBody"/> or <see cref="SeenGearState.OwnEntity"/>.</summary>
    public bool IsShown => State is SeenGearState.OnBody or SeenGearState.OwnEntity;

    /// <summary>Whether the piece seen there is the one called <paramref name="nameOrId"/>, on a server, a host and a joined client
    /// alike. A cosmetic piece that covers the armour is what is seen; for the armour under it ask
    /// <c>player.Equipment</c>.</summary>
    /// <remarks>Any thread. The name is looked up once and again when the item list changes, then only ids are compared. A name no
    /// item has is one warning in the log.</remarks>
    /// <param name="nameOrId">An id, the internal name, a mod's own item as that mod names it, or the name players see; capitals
    /// don't matter (<see cref="Items.IdsOf"/>). Several items can share the name players see: each of them counts.</param>
    /// <returns>True when it is; false when it is another one, when nothing is seen there, and for a wing whose item Kiln can't
    /// tell.</returns>
    /// <example><code>
    /// if (Visuals.Seen(player, VisualSlot.Head).Is("my-mod:frost_crown")) Vfx.PlayOn(frost, player, Slot.Head);
    /// </code></example>
    public bool Is(string nameOrId) => IsShown && Item.Is(nameOrId);

    /// <summary>The name players see for the piece, never null or empty: in the player's language on a game client, English on a
    /// dedicated server. "Nothing" when nothing is seen there, "Unnamed" for a wing whose item Kiln can't tell.</summary>
    /// <remarks>Any thread; never waits.</remarks>
    public string DisplayName => !IsShown ? DisplayNames.NoItem
        : Item.IsNone ? DisplayNames.Unnamed
        : Items.DisplayName(Item) is { Length: > 0 } known ? known : DisplayNames.Derived(Items.NameOf(Item), $"item_{Item.Value:x8}");

    /// <summary>The piece's internal name (<see cref="Items.NameOf"/>): what <see cref="Is"/> takes and never changes with the
    /// language. "" when nothing is seen there or Kiln knows none.</summary>
    /// <remarks>Any thread; never waits.</remarks>
    public string Name => IsShown ? Items.NameOf(Item) : "";

    /// <summary>The slot, the piece's names and id, the state and where it is, for a log line.</summary>
    public override string ToString() => IsShown
        ? $"{Slot}: {DisplayName} ({(Name is { Length: > 0 } name ? name + ", " : "")}{Item}; {State} {Entity}, on {AttachTo} {AttachSlot})"
        : $"{Slot}: {State}";
}

/// <summary>What a player is seen in changed, in one slot: a piece put on or off, a vanity piece, a look a mod set, a weapon
/// drawn or put away, a wing opened or closed, a cloak. Also when a player joins, comes near or is there when the first mod starts to
/// listen (<see cref="Before"/> is <see cref="SeenGearState.Unknown"/>), and when they leave or go too far away
/// (<see cref="Now"/> is). An empty slot of such a player says nothing. Server: every player; client: the own player and the
/// others this client has near. Raised on the tick thread at most 4 steps after the change. Not cancelable. Costs nothing
/// while no mod listens. Since 1.0.</summary>
/// <remarks>A mod that starts to listen when another one already does gets no event for what is there: ask
/// <see cref="Visuals.Seen"/> once.</remarks>
/// <seealso cref="Visuals.Seen"/>
public sealed class SeenGearChangedEvent : KilnEvent, IEntityEvent
{
    static SeenGearChangedEvent() => SeenGearWatch.Start();

    internal SeenGearChangedEvent(EntityId player, SeenGear before, SeenGear now)
    {
        Player = player;
        Before = before;
        Now = now;
    }

    /// <summary>For event filters (<see cref="EventFilter"/>): the player.</summary>
    public bool Involves(EntityId entity) => !entity.IsNone && entity == Player;

    /// <summary>The player.</summary>
    public EntityId Player { get; }

    /// <summary>The slot that changed.</summary>
    public VisualSlot Slot => Now.Slot;

    /// <summary>What was seen there before.</summary>
    public SeenGear Before { get; }

    /// <summary>What is seen there now.</summary>
    public SeenGear Now { get; }

    /// <summary>The player and both sides, for a log line.</summary>
    public override string ToString() => $"{Player} {Before} -> {Now}";
}

public static partial class Visuals
{
    /// <summary>What a player is seen in, in <paramref name="slot"/>, read now: the item (a mod's look before the vanity piece
    /// before the armour), the entity that is drawn, and where to play an effect on it. <see cref="SeenGearState.Unknown"/>
    /// (can't be read now) and <see cref="SeenGearState.Empty"/> (nothing is there) are two different answers.</summary>
    /// <remarks>Server: any player. Client: the own player and the others this client has near; the own one with a try-on
    /// (<see cref="SetLocalPreview(VisualOverride)"/>). The wing of a glider is there from about 0.15 seconds into a glide and is
    /// an entity of its own with slots of its own: <c>Pelvis</c>, <c>HandL</c> and <c>HandR</c> (half a metre out to each side),
    /// <c>FootL</c> and <c>FootR</c>; every other slot is its root. Since 1.0.</remarks>
    /// <param name="player">The player's entity.</param>
    /// <param name="slot"><see cref="VisualSlot.Head"/> to <see cref="VisualSlot.Glider"/>, and <see cref="VisualSlot.Cloak"/>. A body slot (skin, hair, a body part)
    /// answers <see cref="SeenGearState.Unknown"/>: it isn't gear.</param>
    /// <exception cref="ArgumentException"><paramref name="slot"/> is not a valid <see cref="VisualSlot"/>.</exception>
    /// <exception cref="InvalidOperationException">Not on the tick thread.</exception>
    /// <example><code>
    /// if (Visuals.Seen(player, VisualSlot.Glider) is { IsShown: true } wing)
    ///     Vfx.PlayOn(glow, wing.AttachTo, Slot.HandL);
    /// </code></example>
    /// <seealso cref="SeenGearChangedEvent"/>
    /// <seealso cref="Effective"/>
    [TickThreadOnly]
    public static SeenGear Seen(EntityId player, VisualSlot slot)
    {
        if (!Enum.IsDefined(slot)) throw new ArgumentException($"Visuals.Seen: slot {(int)slot} is not a valid VisualSlot", nameof(slot));
        Services.RequireTickThread("Visuals.Seen");
        return SeenGearWatch.Read(player, slot);
    }
}
