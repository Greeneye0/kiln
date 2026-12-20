// SPDX-License-Identifier: MIT
// Players.IsDowned and Players.Revive (since 0.2.0-dev.33.23; requested by sailia for More Spells' Resurrection).
//
// A downed player is one the game marked Dead (keen::actor::StateFlag.Dead, PlayerStateId.Dead): the death program set it
// when the player's Health reached 0, and it clears it when Health is 1 or more again. While Dead, a friend can hold
// Interact on the player to revive them, or the player can respawn at a flame altar or bed ("give up").
//
// The game's revive (server; docs/re/combat.md "Revive"): the reviver's interaction starts the impact program
// bde68244-f183-4001-a4d5-4831b3f66e57 under the reviver. It waits the reviver's revive time, then, if the target is still
// Dead, sets the target's Health to HealthMax x the reviver's Revive Healing through the attribute system (setAttribute),
// copies the reviver's shroud time, body heat and oxygen onto it and sends RevivedPlayerEvent(target, reviver). It runs in
// the game's impact_simulation program on the server's simulation step; the death program then clears the Dead state.
// Players.Revive runs Kiln's program with that outcome (managed/services/Kiln.Abilities/Revive/programs/revive_player.kimp)
// through Kiln.Abilities, which connects itself here when it loads (Kiln.Players cannot reference it).
namespace Kiln;

/// <summary>Outcome of <see cref="Players.Revive"/>. Since 0.2.0-dev.33.23.</summary>
public sealed record PlayerReviveResult : IKilnResult
{
    internal PlayerReviveResult(EntityId player, bool ok, string? reason, int health = -1, int healthMax = -1)
    {
        Player = player;
        Ok = ok;
        Reason = ok ? null : reason ?? "not revived";
        Health = health;
        HealthMax = healthMax;
    }

    /// <summary>The player that was to be revived.</summary>
    public EntityId Player { get; }

    /// <summary>True when the game's revive outcome ran on the player: its Health was set and RevivedPlayerEvent sent.</summary>
    public bool Ok { get; }

    /// <summary>Why the player was not revived; null when <see cref="Ok"/>.</summary>
    public string? Reason { get; }

    /// <summary>The player's health when the result was read (-1 when it could not be read).</summary>
    public int Health { get; }

    /// <summary>The player's maximum health when the result was read (-1 when it could not be read).</summary>
    public int HealthMax { get; }

    /// <summary>In words, never null or empty: "Revived" or "Not revived".</summary>
    public string DisplayName => Ok ? "Revived" : "Not revived";

    /// <summary>A one-line description.</summary>
    public override string ToString() =>
        Ok ? $"{DisplayName} {Player}" + (Health >= 0 ? $" ({Health}/{HealthMax} health)" : "") : $"{DisplayName} {Player}: {Reason}";
}

public static partial class Players
{
    /// <summary>The row of <see cref="Revive"/>: Kiln's revive program can run (reported by Kiln.Abilities).</summary>
    public const string ReviveCapability = "players.revive";

    /// <summary>The runner of <see cref="Revive"/>, connected by Kiln.Abilities when it loads (Revive/PlayerRevives.cs
    /// there): player, share of maximum health, reviver (or none).</summary>
    internal static volatile Func<EntityId, float, EntityId, Task<PlayerReviveResult>>? ReviveRunner;

    /// <summary>The downed check behind <see cref="IsDowned"/> (tests replace it): null when it cannot be read.</summary>
    internal static Func<EntityId, bool?> DownedCheck = static p => PlayerStates.Check(p, PlayerStateId.Dead);

    internal const string NotDownedText = "the player is not downed (the game does not mark them Dead)";
    internal const string NotPlayerText = "not a player in the game";

    /// <summary>True when the player is downed now: the game marked them Dead (<see cref="PlayerStateId.Dead"/>) and they
    /// wait for a friend's revive, a heal (any heal stands a downed player up) or their own respawn. False for anyone else,
    /// and when it cannot be read. Since 0.2.0-dev.33.23.</summary>
    /// <remarks>A player's death in a world of one ends the same way: the player is downed until they respawn. Events:
    /// <c>PlayerDownedEvent</c>, <c>PlayerRevivedEvent</c> and <c>PlayerGaveUpEvent</c> (Kiln.Combat).</remarks>
    public static bool IsDowned(EntityId player) => !player.IsNone && IsPlayer(player) && DownedCheck(player) == true;

    /// <summary>Revives a downed player: the game's own revive outcome, as when a friend has finished holding revive, with
    /// no hold (since 0.2.0-dev.33.23). The player's Health becomes <paramref name="healthShare"/> of their maximum (at least
    /// 1), set through the game's attribute system; with a <paramref name="reviver"/> the player also takes the reviver's
    /// shroud time, body heat and oxygen, as the game's revive does. The game then clears the downed state, and
    /// <c>PlayerRevivedEvent</c> (kind <c>KilnRevive</c>) follows. The result comes about two steps later. It runs on the
    /// server, so it works for every player in the world, the host of a hosted world included. Any heal also stands a
    /// downed player up where they lay (<c>Combat.Heal</c>); Revive is the game's full revive on top: the share of the
    /// maximum, the reviver's copies and the game's revive event.</summary>
    /// <example><code>
    /// // a resurrection spell: half health, credited to the caster
    /// if (Players.IsDowned(target))
    /// {
    ///     var r = await Players.Revive(target, 0.5f, caster);
    ///     if (!r.Ok) Log.Info($"no revive: {r.Reason}");
    /// }
    /// </code></example>
    /// <param name="player">The downed player.</param>
    /// <param name="healthShare">The share of the player's maximum health they get back: above 0, at most 1 (0.5 = half).
    /// The game's own revive uses the reviver's Revive Healing attribute here.</param>
    /// <param name="reviver">Who revives (a player, a creature); <see cref="EntityId.None"/> for nobody. Named in the events.</param>
    /// <returns>Ok, or not revived with the reason: the player is not downed (a respawn, a heal or another revive came
    /// first), not a player in the game, or the program could not run.</returns>
    /// <exception cref="ArgumentException"><paramref name="player"/> is none.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="healthShare"/> is not above 0 and at most 1.</exception>
    /// <exception cref="KilnUnavailableException"><c>players.revive</c> is off.</exception>
    /// <exception cref="InvalidOperationException">Not on the tick thread.</exception>
    [ServerOnly]
    [TickThreadOnly]
    [RequiresCapability(ReviveCapability)]
    public static Task<PlayerReviveResult> Revive(EntityId player, float healthShare, EntityId reviver = default)
    {
        Services.RequireTickThread("Players.Revive");
        CheckReviveArguments(player, healthShare);
        ServiceCaps.Require(ReviveCapability);
        return StartRevive(player, healthShare, reviver, ReviveRunner, IsPlayer, DownedCheck);
    }

    /// <summary>The argument rules of <see cref="Revive"/>. Pure.</summary>
    internal static void CheckReviveArguments(EntityId player, float healthShare)
    {
        if (player.IsNone) throw new ArgumentException("no player", nameof(player));
        if (!float.IsFinite(healthShare) || healthShare <= 0f || healthShare > 1f)
            throw new ArgumentOutOfRangeException(nameof(healthShare), healthShare,
                "the share of the player's maximum health: above 0 and at most 1");
    }

    /// <summary><see cref="Revive"/> past its checks, over its seams (tests): a player in the game who is downed goes to the
    /// runner; anything else is a result that says why.</summary>
    internal static Task<PlayerReviveResult> StartRevive(EntityId player, float healthShare, EntityId reviver,
        Func<EntityId, float, EntityId, Task<PlayerReviveResult>>? runner, Func<EntityId, bool> isPlayer, Func<EntityId, bool?> downed)
    {
        if (runner is null)
            return Task.FromResult(new PlayerReviveResult(player, false, "Kiln.Abilities is not loaded: nothing runs the revive"));
        if (!isPlayer(player)) return Task.FromResult(new PlayerReviveResult(player, false, NotPlayerText));
        if (downed(player) is not true) return Task.FromResult(new PlayerReviveResult(player, false, NotDownedText));
        return runner(player, healthShare, reviver == player ? EntityId.None : reviver);
    }
}
