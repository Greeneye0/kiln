// SPDX-License-Identifier: MIT
// Kiln.CreatureAttackSpeed (Kiln 0.2.0-dev.33): a creature's attacks at a rate of their own, apart from its locomotion and
// every other action. The state, the native table and the kiln:speed relay are CreatureAttackSpeedState.cs,
// CreatureAttackSpeedNative.cs and CreatureAttackSpeedRelay.cs. docs/kiln/services/creature-attack-speed.md.
namespace Kiln;

/// <summary>Scales a creature's attacks (the attack sequences of the arsenal its AI reads) independently of its
/// locomotion and every other action. Each mod's multiplier is its own; across mods they multiply. 1.0 is the game's
/// timing, 2.0 twice as fast, 0.5 half as fast.</summary>
/// <remarks>
/// <para>Since Kiln 0.2.0-dev.33. Kiln provides the mechanism; which multipliers to use (a slow, a frenzy, a boss phase)
/// is the mod's choice, and nothing changes in a game until a mod sets a value.</para>
/// <para>What is scaled: on the authority (a dedicated server, or the host of a local game), the sequence clock and the
/// animation graph delta of a creature's current sequence while it is one of its arsenal's attacks (wind-up, hit events,
/// recovery and their combo follow-ups; an attack a mod added through Kiln's arsenals too). Hit reactions, stuns, deaths,
/// emotes, any other sequence and its locomotion keep the game's timing. Hits come from the authority's clock.</para>
/// <para>Who sees it: a joined game client with Kiln plays a creature's swing at the server's rate (Kiln relays the
/// attacks the server plays at a rate); a vanilla client or an older Kiln plays it at the game's timing while the
/// server's hits land on the server's time. <see cref="PresentationAvailable"/> says whether this game client can.</para>
/// <para>Lifetime: a value belongs to the creature's body when it was set. It goes when the body goes (the id may come back
/// for another creature), when the mod unloads, and when the server world stops or another one starts.</para>
/// <para>Players are not creatures here: their attacks are <see cref="ActionSpeed"/>'s, and neither reads the other.</para>
/// </remarks>
/// <example><code>
/// // a "chill" debuff: the creature attacks at 60 % speed while it lasts
/// void Chill(EntityRef creature)
/// {
///     if (!Capabilities.Is("combat.creature_speed")) { Log.Warn($"creature attack speed: {CreatureAttackSpeed.Reason}"); return; }
///     CreatureAttackSpeed.Set(creature, 0.6);
/// }
///
/// void ChillEnds(EntityRef creature) => CreatureAttackSpeed.Clear(creature);
/// </code></example>
public static class CreatureAttackSpeed
{
    /// <summary>A readable name for this feature (logs, menus).</summary>
    public static string DisplayName => "Creature attack speed";

    /// <summary>Creature attacks can be scaled in this process now: the authority's part is there (capability
    /// <c>combat.creature_speed</c>). False on a joined client, which has no authority (see
    /// <see cref="PresentationAvailable"/>), and with the reason in <see cref="Reason"/> otherwise.</summary>
    [AnyThread]
    public static bool Available => CreatureAttackSpeedState.Available && !CreatureAttackSpeedState.IsJoinedClient();

    /// <summary>This game client plays a creature's attack at the rate the server (or this host) set (capability
    /// <c>combat.creature_speed.client</c>). False on a dedicated server, which shows nothing.</summary>
    [AnyThread]
    public static bool PresentationAvailable => CreatureAttackSpeedState.PresentationAvailable;

    /// <summary>Why <see cref="Available"/> or <see cref="PresentationAvailable"/> is false, or null when both parts this
    /// process can have work.</summary>
    [AnyThread]
    public static string? Reason =>
        CreatureAttackSpeedState.IsJoinedClient()
            ? "a joined client: the server sets creature attack speeds" + (CreatureAttackSpeedState.Reason() is { } r ? $"; {r}" : "")
            : CreatureAttackSpeedState.Reason();

    /// <summary>Sets this mod's multiplier for the creature's attacks; it replaces this mod's earlier value for the same
    /// creature. Every mod's values for the creature multiply. Server or host only, tick thread.</summary>
    /// <param name="creature">The creature (not a player). A ref whose spawn is gone (<see cref="EntityRef.IsAlive"/>
    /// false), or an id Kiln cannot follow (no body in kiln.world's lifetime ledger), is ignored.</param>
    /// <param name="multiplier">Finite and above 0: 1.0 the game's timing, 2.0 twice as fast, 0.5 half as fast.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="multiplier"/> is 0 or less, NaN or infinite.</exception>
    /// <exception cref="ArgumentException"><paramref name="creature"/> is <see cref="EntityRef.None"/> or a player.</exception>
    /// <exception cref="InvalidOperationException">Called on a joined client, or not on the tick thread.</exception>
    /// <exception cref="KilnUnavailableException">Creature attack speed is off here (<c>combat.creature_speed</c>; no server
    /// world runs now, or a part is missing: <see cref="Reason"/>).</exception>
    [TickThreadOnly]
    [ServerOnly]
    [RequiresCapability(CreatureAttackSpeedState.Capability)]
    public static void Set(EntityRef creature, double multiplier) => CreatureAttackSpeedState.Set(creature, multiplier);

    /// <summary>Removes this mod's multiplier for the creature (the other mods' stay). Nothing to clear is fine, also on a
    /// joined client (where a mod never has one). Server or host, tick thread.</summary>
    /// <exception cref="InvalidOperationException">Not on the tick thread.</exception>
    [TickThreadOnly]
    [ServerOnly]
    public static void Clear(EntityRef creature) => CreatureAttackSpeedState.Clear(creature);

    /// <summary>The creature's effective multiplier now: every mod's value for its current body multiplied (1.0 when there
    /// is none, for a player or a gone body, and on a joined client).</summary>
    [AnyThread]
    public static double Get(EntityRef creature) => CreatureAttackSpeedState.IsJoinedClient() ? 1.0 : CreatureAttackSpeedState.Get(creature);
}
