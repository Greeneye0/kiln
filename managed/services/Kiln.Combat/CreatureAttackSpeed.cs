// SPDX-License-Identifier: MIT
// Kiln.CreatureAttackSpeed (Kiln 0.2.0-dev.33.3) controls a creature's arsenal attacks.
// The state and native table are CreatureAttackSpeedState.cs and CreatureAttackSpeedNative.cs.
// See docs/kiln/services/creature-attack-speed.md.
namespace Kiln;

/// <summary>Scales a creature's arsenal attack sequences. Each mod's multiplier contributes to a product
/// limited to 1e-6 through 1e6. A value of 1.0 is the game's timing, 2.0 twice as fast and 0.5 half as fast.</summary>
/// <remarks>
/// <para>Since Kiln 0.2.0-dev.33.3. Kiln provides the mechanism; which multipliers to use (a slow, a frenzy, a boss phase)
/// is the mod's choice, and nothing changes in a game until a mod sets a value.</para>
/// <para>The server or host scales the sequence clock and the actor's graph delta during a matching attack.
/// Other sequences, hit reactions and death triggers retain their normal timing. Blended movement can advance
/// with the swing. The server decides hits. Kiln's extra melee contact sampling covers players only, so a very fast
/// creature swing can pass a target between the game's own contact samples.</para>
/// <para>Hosts can present a matching live attack. Joined clients, including every player on a dedicated server, see
/// the swing at game timing because the replica tracker cannot verify which body produced a create. Their visible swing
/// can run ahead of or behind the hit.</para>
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

    /// <summary>Whether the host supports local playback of a matching live attack
    /// (<c>combat.creature_speed.client</c>). False on dedicated servers and joined clients.</summary>
    [AnyThread]
    public static bool PresentationAvailable => CreatureAttackSpeedState.PresentationAvailable;

    /// <summary>Why <see cref="Available"/> or <see cref="PresentationAvailable"/> is false, or null when both parts this
    /// process can have work.</summary>
    [AnyThread]
    public static string? Reason => CreatureAttackSpeedState.IsJoinedClient()
        ? CreatureAttackSpeedState.JoinedReason : CreatureAttackSpeedState.Reason();

    /// <summary>Sets this mod's multiplier for the creature's attacks; it replaces this mod's earlier value for the same
    /// creature. Every mod's values for the creature multiply. Server or host only, tick thread.</summary>
    /// <param name="creature">The creature (not a player). A ref whose spawn is gone (<see cref="EntityRef.IsAlive"/>
    /// false), or an id Kiln cannot follow (no body in kiln.world's lifetime ledger), is ignored.</param>
    /// <param name="multiplier">Finite and above 0: 1.0 the game's timing, 2.0 twice as fast, 0.5 half as fast.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="multiplier"/> is 0 or less, NaN or infinite.</exception>
    /// <exception cref="ArgumentException"><paramref name="creature"/> is <see cref="EntityRef.None"/> or a player.</exception>
    /// <exception cref="InvalidOperationException">Called on a joined client, off the server world's tick thread, or while the
    /// calling mod unloads.</exception>
    /// <exception cref="KilnUnavailableException">The capability is off, the ledger is busy, the table of 1024 bodies
    /// is full or the native update was refused. See <see cref="Reason"/> for availability.</exception>
    [TickThreadOnly]
    [ServerOnly]
    [RequiresCapability(CreatureAttackSpeedState.Capability)]
    public static void Set(EntityRef creature, double multiplier) => CreatureAttackSpeedState.Set(creature, multiplier);

    /// <summary>Removes this mod's multiplier for the creature (the other mods' stay). Nothing to clear is fine, also on a
    /// joined client or after server stop. Server or host, tick thread while the world is running.</summary>
    /// <exception cref="InvalidOperationException">The caller has authority but is outside the server tick thread.</exception>
    [TickThreadOnly]
    [ServerOnly]
    public static void Clear(EntityRef creature) => CreatureAttackSpeedState.Clear(creature);

    /// <summary>The creature's effective multiplier now: every mod's value for its current body multiplied (1.0 when there
    /// is none, for a player or a gone body, and on a joined client).</summary>
    [AnyThread]
    public static double Get(EntityRef creature) => CreatureAttackSpeedState.IsJoinedClient() ? 1.0 : CreatureAttackSpeedState.Get(creature);
}
