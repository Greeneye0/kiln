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
    /// 1), set through the game's attribute system; with a standing player as <paramref name="reviver"/> the player also
    /// takes the reviver's shroud time, body heat and oxygen, as the game's revive does. The game then clears the downed state, and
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
    /// <param name="reviver">Who revives (a player, a creature); <see cref="EntityId.None"/> for nobody. Named in the game's
    /// revive event and <c>PlayerRevivedEvent</c> when it is in the world. Its shroud time, body heat and oxygen are copied
    /// only from a standing player (in the game and not downed), as the game copies them from the player holding revive.</param>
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

    // ---- who is reviving whom (the "get" of a friend's revive) ----
    //
    // A player holding revive on a friend is in the game's revive state Reviving (NetworkPlayerAttributes.revivieData,
    // PlayerStateId.ReviveReviving), and the friend is their interaction target: SelectedTargets.targets[Interaction]
    // .targetEntityId, the entry the game's revive program reads with getLockedTarget(Interaction) when the hold ends
    // (docs/re/combat.md "Revive"). The layout is the game's reflection (kiln.types), resolved once.

    /// <summary>The reviving check behind <see cref="ReviveTargetOf"/> (tests replace it): null when it cannot be read.</summary>
    internal static Func<EntityId, bool?> RevivingCheck = static p => PlayerStates.Check(p, PlayerStateId.ReviveReviving);

    /// <summary>The entity's interaction target, from its SelectedTargets component (tests replace it): none when it has
    /// none or it cannot be read.</summary>
    internal static Func<EntityId, EntityId> InteractionTarget = static e =>
    {
        if (InteractionTargetLayout() is not { } at) return EntityId.None;
        try
        {
            return EntityAt(World.ReadBytes(e, SelectedTargetsComponent), at);
        }
        catch (Exception x) when (x is InvalidOperationException or NotSupportedException or KilnUnavailableException)
        {
            return EntityId.None;
        }
    };

    internal const string SelectedTargetsComponent = "SelectedTargets";

    private static int? _interactionTargetAt;
    private static volatile bool _interactionTargetKnown;

    /// <summary>Where the interaction target's entity id sits in the SelectedTargets component on this build, from the
    /// game's reflection: <c>keen::ecs::SelectedTargets.targets</c> (a static array of <c>TargetInfo</c>), the entry
    /// <c>keen::ecs::TargetType.Interaction</c>, its <c>targetEntityId</c>. Null when the reflection is not there or does not
    /// fit; kept for the process once kiln.types answered (its table is never replaced).</summary>
    internal static int? InteractionTargetLayout()
    {
        if (_interactionTargetKnown) return _interactionTargetAt;
        if (!GameTypes.Available) return null;
        int? at = null;
        if (GameTypes.Find("keen::ecs::SelectedTargets")?.Field("targets") is { } targets
            && targets.Type.Kind == GameTypeKind.StaticArray && targets.Type.Inner is { } info
            && info.Field("targetEntityId") is { } id
            && GameTypes.Find("keen::ecs::TargetType") is { } kinds)
        {
            foreach (var (name, value) in kinds.EnumValues)
            {
                if (name != "Interaction") continue;
                at = InteractionTargetOffset(targets.Offset, targets.Type.Size, info.Size, id.Offset, id.Type.Size, value);
                break;
            }
        }
        _interactionTargetAt = at;
        _interactionTargetKnown = true;
        return at;
    }

    /// <summary>The offset of entry <paramref name="interaction"/>'s entity id in the component, from the reflected layout:
    /// the array's offset and size, an entry's size, the id's offset in the entry and its size. Null when the layout does
    /// not fit (not whole entries, no such entry, an id that is not 32 bits or not inside its entry). Pure.</summary>
    internal static int? InteractionTargetOffset(int targetsOffset, int targetsSize, int elementSize, int entityOffset, int entitySize,
        long interaction)
    {
        if (targetsOffset < 0 || elementSize <= 0 || targetsSize <= 0 || targetsSize % elementSize != 0) return null;
        if (entitySize != 4 || entityOffset < 0 || entityOffset + entitySize > elementSize) return null;
        if (interaction < 0 || interaction >= targetsSize / elementSize) return null;
        return targetsOffset + (int)interaction * elementSize + entityOffset;
    }

    /// <summary>The 32-bit entity id at <paramref name="offset"/> in a component copy; none when either is missing or the
    /// copy is too short. Pure.</summary>
    internal static EntityId EntityAt(byte[]? bytes, int? offset) =>
        bytes is null || offset is not { } at || at < 0 || at > bytes.Length - 4
            ? EntityId.None
            : new EntityId(BitConverter.ToUInt32(bytes, at));

    /// <summary><see cref="ReviveTargetOf"/> over its seams (tests): a player in the game in the revive state Reviving whose
    /// interaction target is another player who is downed.</summary>
    internal static EntityId ReviveTargetFrom(EntityId reviver, Func<EntityId, bool> isPlayer, Func<EntityId, bool?> reviving,
        Func<EntityId, EntityId> interactionTarget, Func<EntityId, bool> isDowned)
    {
        if (reviver.IsNone || !isPlayer(reviver) || reviving(reviver) is not true) return EntityId.None;
        var target = interactionTarget(reviver);
        return target.IsNone || target == reviver || !isDowned(target) ? EntityId.None : target;
    }

    /// <summary>The downed player <paramref name="reviver"/> is holding revive on now (since 0.2.0-dev.33.23):
    /// <see cref="EntityId.None"/> when they are reviving nobody, are not a player in the game, or it cannot be read. The
    /// game's own revive state (Reviving) and the reviver's interaction target, read from the game's reflection; the
    /// "get" of a friend's revive, whose end is <c>PlayerRevivedEvent</c> (kind <c>Friend</c>). The hold runs for the
    /// reviver's revive time; <see cref="Revive"/> has no hold and is never seen here.</summary>
    /// <example><code>
    /// // who is being revived by whom right now
    /// foreach (var p in Players.All)
    ///     if (Players.ReviveTargetOf(p.Entity) is { IsNone: false } downed)
    ///         Log.Info($"{p.Name} is reviving {Players.Find(downed)?.Name}");
    /// </code></example>
    /// <param name="reviver">The player who may be reviving.</param>
    /// <exception cref="InvalidOperationException">Not on the tick thread.</exception>
    [ServerOnly]
    [TickThreadOnly]
    public static EntityId ReviveTargetOf(EntityId reviver)
    {
        if (reviver.IsNone) return EntityId.None;
        Services.RequireTickThread("Players.ReviveTargetOf");
        return ReviveTargetFrom(reviver, IsPlayer, RevivingCheck, InteractionTarget, IsDowned);
    }
}
