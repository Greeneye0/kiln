// SPDX-License-Identifier: MIT
// ProtectedTeleport (since 0.2.0-dev.32.17, GitHub #183): a teleport that waits for the destination's ground to load in
// the server's world and in the player's own game, with landing protection scoped to that one trip. The pieces it rests
// on: kiln.rules' landing read (kiln_rules.h landing(), feature rules.landing), the NoGlider and FallSpeed rules
// (falls.cpp), NoFallDamage (Kiln.Combat's falls), the game's teleport (Kiln.World Teleport) and the grounded state
// (Kiln.Players). The trip itself: ProtectedTrips.cs. Docs: docs/kiln/services/rules.md "Protected teleport".
namespace Kiln;

/// <summary>Options for <see cref="ProtectedTeleport.To"/>. Since 0.2.0-dev.32.17.</summary>
public sealed record ProtectedTeleportOptions
{
    /// <summary>The defaults: the ground search on, a replication checkpoint, 2 s of settling, 30 s to land, and back to
    /// the start when the destination does not load.</summary>
    public static readonly ProtectedTeleportOptions Default = new();

    /// <summary>The game's ground search at the destination (<see cref="TeleportOptions.FindGround"/>). Default true.</summary>
    public bool FindGround { get; init; } = true;

    /// <summary>Face this heading (degrees about +Y) on arrival; null keeps the current orientation.</summary>
    public double? YawDegrees { get; init; }

    /// <summary>Set a replication checkpoint, as the game's fast travel does (<see cref="TeleportOptions.Checkpoint"/>).
    /// Default true.</summary>
    public bool Checkpoint { get; init; } = true;

    /// <summary>How long the player keeps NoFallDamage and NoGlider after landing, 0 to
    /// <see cref="ProtectedTeleport.MaxSettle"/>. Default 2 s.</summary>
    public TimeSpan Settle { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>How long the destination may take to load and the player to land, from the move,
    /// <see cref="ProtectedTeleport.MinTimeout"/> to <see cref="ProtectedTeleport.MaxTimeout"/>. Default 30 s.</summary>
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>What happens when <see cref="Timeout"/> runs out. Default
    /// <see cref="ProtectedTeleportRecovery.ReturnToStart"/>.</summary>
    public ProtectedTeleportRecovery Recovery { get; init; } = ProtectedTeleportRecovery.ReturnToStart;
}

/// <summary>What a protected teleport does when the destination does not load in time. Since 0.2.0-dev.32.17.</summary>
public enum ProtectedTeleportRecovery
{
    /// <summary>Move the player back to where the trip started, protected again, and wait for that ground the same way
    /// (once; <see cref="ProtectedTeleportOutcome.Recovered"/>).</summary>
    ReturnToStart = 0,

    /// <summary>End the trip where the player is (<see cref="ProtectedTeleportOutcome.TimedOut"/>): the protection ends
    /// with it, and what happens next is the game's.</summary>
    None = 1,
}

/// <summary>Where a protected teleport is. Since 0.2.0-dev.32.17.</summary>
public enum ProtectedTripPhase
{
    /// <summary>The protection is applied; waiting until the server's hooks and the player's game confirm it.</summary>
    Protecting = 0,

    /// <summary>The game's teleport runs.</summary>
    Moving = 1,

    /// <summary>Moved; waiting until the ground round the player is loaded in the server's world and in the player's
    /// game (the player does not fall meanwhile).</summary>
    Streaming = 2,

    /// <summary>The ground is loaded: the player falls as in the game again (no fall damage, no glider) until grounded.</summary>
    Landing = 3,

    /// <summary>Grounded: the protection's last part stays for <see cref="ProtectedTeleportOptions.Settle"/>.</summary>
    Settling = 4,

    /// <summary>Over: <see cref="ProtectedTrip.Completion"/> has the result. The protection is gone.</summary>
    Ended = 5,
}

/// <summary>How a protected teleport ended. Since 0.2.0-dev.32.17.</summary>
public enum ProtectedTeleportOutcome
{
    /// <summary>The player arrived, the ground loaded on both sides, the player stood on it and settled.</summary>
    Landed = 0,

    /// <summary>The destination did not load in time: the player was brought back to the start and landed there
    /// (<see cref="ProtectedTeleportRecovery.ReturnToStart"/>).</summary>
    Recovered = 1,

    /// <summary>Not started, nothing moved: see <see cref="ProtectedTeleportResult.Reason"/> (the player has a trip
    /// already, their game cannot confirm the protection, a rule set or the server's rules.json denies part of it, the
    /// protection was not confirmed within <see cref="ProtectedTeleport.ConfirmTimeout"/>).</summary>
    Refused = 2,

    /// <summary>The game's teleport failed (see <see cref="ProtectedTeleportResult.Reason"/>).</summary>
    NotMoved = 3,

    /// <summary>The ground did not load or the player did not land in time, and no recovery was asked for or it did not
    /// land either.</summary>
    TimedOut = 4,

    /// <summary>The player died during the trip.</summary>
    Died = 5,

    /// <summary>The player left (or their character went).</summary>
    PlayerLeft = 6,

    /// <summary>Something else ended it: another teleport moved the player, or the protection was taken away (its rule
    /// set ended, or another rule set denies part of it now).</summary>
    Interrupted = 7,

    /// <summary><see cref="ProtectedTrip.Cancel"/>.</summary>
    Canceled = 8,

    /// <summary>The server world stopped.</summary>
    WorldStopped = 9,
}

/// <summary>The end of a protected teleport (<see cref="ProtectedTrip.Completion"/>). Since 0.2.0-dev.32.17.</summary>
/// <param name="Outcome">How it ended.</param>
/// <param name="Player">The player.</param>
/// <param name="Position">Where the player is at the end (0 when unknown).</param>
/// <param name="Target">The position asked for.</param>
/// <param name="Reason">Why it did not land; "" when <see cref="Ok"/>. Never null.</param>
/// <param name="Elapsed">From the call to the end.</param>
/// <param name="ClientConfirmed">The player's own game confirmed the protection and the ground (false for a character
/// with no game, such as a lab's).</param>
public sealed record ProtectedTeleportResult(ProtectedTeleportOutcome Outcome, EntityId Player, WorldPosition Position,
    WorldPosition Target, string Reason, TimeSpan Elapsed, bool ClientConfirmed) : IKilnResult
{
    /// <summary>True when the player landed at the destination (<see cref="ProtectedTeleportOutcome.Landed"/>).</summary>
    public bool Ok => Outcome == ProtectedTeleportOutcome.Landed;

    // IKilnResult's reason is null when the player landed; this record's own Reason keeps its text.
    string? IKilnResult.Reason => Ok ? null : Reason;

    /// <summary>A name for logs and UI: the outcome, the player and where. Never null.</summary>
    public string DisplayName => Ok
        ? $"protected teleport of {Player}: landed at {Position}"
        : $"protected teleport of {Player}: {Outcome} ({Reason})";

    /// <summary>The same as <see cref="DisplayName"/>.</summary>
    public override string ToString() => DisplayName;
}

/// <summary>One protected teleport (<see cref="ProtectedTeleport.To"/>): its phase, and its result when it ends. The
/// protection (a rule set of the calling mod for this player only: <c>FallSpeed</c> 0, <c>NoGlider</c>,
/// <c>NoFallDamage</c>) lives exactly as long as the trip. Since 0.2.0-dev.32.17.</summary>
public sealed class ProtectedTrip
{
    private readonly TaskCompletionSource<ProtectedTeleportResult> _done = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private volatile ProtectedTripPhase _phase;
    private volatile bool _recovering;

    internal ProtectedTrip(uint id, EntityId player, WorldPosition start, WorldPosition target, string owner)
    {
        Id = id;
        Player = player;
        Start = start;
        Target = target;
        Owner = owner;
    }

    /// <summary>The trip's number, unique in the process (never 0). The player's game hears it with its rules.</summary>
    public uint Id { get; }

    /// <summary>The player it moves.</summary>
    public EntityId Player { get; }

    /// <summary>Where the player was when it started (where <see cref="ProtectedTeleportRecovery.ReturnToStart"/> brings them).</summary>
    public WorldPosition Start { get; }

    /// <summary>The position asked for.</summary>
    public WorldPosition Target { get; }

    /// <summary>Id of the mod that started it ("kiln" outside mod code); its rule set carries the same owner. "" for a late
    /// call with no mod on its thread (<see cref="ProtectedTeleport.To"/>).</summary>
    public string Owner { get; }

    /// <summary>Where it is now. Any thread.</summary>
    [AnyThread]
    public ProtectedTripPhase Phase => _phase;

    /// <summary>True while it brings the player back to the start (the destination did not load in time). Any thread.</summary>
    [AnyThread]
    public bool Recovering => _recovering;

    /// <summary>Completes once, on the tick thread, when the trip ends. Canceled (a canceled task, no result) when the mod
    /// that started it unloads.</summary>
    public Task<ProtectedTeleportResult> Completion => _done.Task;

    /// <summary>A name for logs and UI: the trip, the player, the target and the phase. Never null.</summary>
    public string DisplayName => $"protected teleport {Id} of {Player} to {Target} ({(Recovering ? "recovering, " : "")}{Phase})";

    /// <summary>Ends the trip now: the protection goes at once, the player stays where they are, and the result is
    /// <see cref="ProtectedTeleportOutcome.Canceled"/>. False when it had already ended. In
    /// <see cref="ProtectedTripPhase.Moving"/> the game's teleport has been asked for already and still moves the player,
    /// then unprotected.</summary>
    [TickThreadOnly]
    public bool Cancel()
    {
        Game.AssertTickThread();
        return ProtectedTrips.End(this, ProtectedTeleportOutcome.Canceled, "canceled by its mod");
    }

    /// <summary>The same as <see cref="DisplayName"/>.</summary>
    public override string ToString() => DisplayName;

    internal void Move(ProtectedTripPhase phase, bool recovering)
    {
        _phase = phase;
        _recovering = recovering;
    }

    internal bool Finish(ProtectedTeleportResult r)
    {
        _phase = ProtectedTripPhase.Ended;
        return _done.TrySetResult(r);
    }

    internal bool Abandon()
    {
        _phase = ProtectedTripPhase.Ended;
        return _done.TrySetCanceled();
    }
}

/// <summary>
/// A streaming-aware teleport with scoped landing protection (since 0.2.0-dev.32.17). The player is protected first
/// (<c>FallSpeed</c> 0, <c>NoGlider</c>, <c>NoFallDamage</c>, as one rule set of the calling mod for that player only),
/// and the trip waits until the server's hooks and the player's own game confirm it. Then the game's teleport moves the
/// player, and the trip waits until the ground round the player is loaded, read from the game itself
/// (<c>MovementCollider.isWorldColliderReady</c>, the flag the game's collision step waits on) in the server's world and
/// in the player's game, steps in a row. Then the player falls as in the game again (still no fall damage and no glider)
/// until grounded, settles for <see cref="ProtectedTeleportOptions.Settle"/>, and the protection ends.
/// </summary>
/// <remarks>The protection is never a general invulnerability: it ends with the trip, whichever way it ends (landed,
/// a timeout, death, the player leaving, another teleport, <see cref="ProtectedTrip.Cancel"/>, the mod unloading, the
/// world stopping), and its rule set expires by itself after <see cref="MaxDuration"/> at the latest. Other mods' rule
/// sets are left alone: the rules combine as always (an explicit <c>NoGlider = false</c> elsewhere, or a server whose
/// rules.json denies <c>NoFallDamage</c>, refuses the trip with the reason). Where something cannot be proven (a game
/// that cannot report its ground, a build without the read), the trip refuses with a reason; it never waits blindly.
/// Server only; a dedicated server or a game hosting the world.</remarks>
[ServerOnly]
public static class ProtectedTeleport
{
    /// <summary>The capability row: on when kiln.rules' landing read, the NoGlider and FallSpeed hooks, Kiln.Combat's
    /// falls, the game's teleport and the grounded state all work on this build.</summary>
    public const string Capability = "rules.protected_teleport";

    /// <summary>How long the server's hooks and the player's game have to confirm the protection before anything moves
    /// (10 s).</summary>
    public static readonly TimeSpan ConfirmTimeout = TimeSpan.FromSeconds(10);

    /// <summary>The shortest <see cref="ProtectedTeleportOptions.Timeout"/> (5 s).</summary>
    public static readonly TimeSpan MinTimeout = TimeSpan.FromSeconds(5);

    /// <summary>The longest <see cref="ProtectedTeleportOptions.Timeout"/> (2 minutes).</summary>
    public static readonly TimeSpan MaxTimeout = TimeSpan.FromMinutes(2);

    /// <summary>The longest <see cref="ProtectedTeleportOptions.Settle"/> (10 s).</summary>
    public static readonly TimeSpan MaxSettle = TimeSpan.FromSeconds(10);

    /// <summary>The longest a trip's protection can live, whatever happens: its rule set expires by itself after this.</summary>
    public static readonly TimeSpan MaxDuration = TimeSpan.FromMinutes(5);

    /// <summary>True when protected teleports work here (the capability row is on). Any thread.</summary>
    [AnyThread]
    public static bool Available => Capabilities.Is(Capability);

    /// <summary>Starts a protected teleport of <paramref name="player"/> to <paramref name="target"/> (metres). A trip that
    /// cannot start ends at once with <see cref="ProtectedTeleportOutcome.Refused"/> and the reason; nothing moves then. A
    /// late call (code of a mod that already unloaded: its own thread, a timer or an await that resumed after it; a boot-time
    /// author's code after its OnBoot) starts nothing: its trip has ended, Refused, "the mod has unloaded" (since 1.0). Code
    /// Kiln runs for the mod as it unloads gets the checks (the tick thread, the target and options, <see cref="Available"/>)
    /// and their throws, then starts nothing the same way (since 1.0).</summary>
    /// <exception cref="ArgumentException">The target is not in the world, or an option is out of its range.</exception>
    /// <exception cref="KilnUnavailableException">Not available on this build or side (<see cref="Available"/>).</exception>
    [TickThreadOnly]
    public static ProtectedTrip To(EntityId player, WorldPosition target, ProtectedTeleportOptions? options = null)
    {
        // a late call starts nothing, before the tick check. The retired instance's own call (Kiln running its code as it
        // unloads) makes 0.2.0-dev.33.23's checks, each throwing as there, then starts nothing, logged once (R6, For R6 B18,
        // C20, rule (b): 33.23 started a trip, its protection a rule set nothing removed)
        if (!ModContext.TryCallerOrRetired("ProtectedTeleport.To", out var mod)) return ProtectedTrips.Late(player, target, mod);
        Game.AssertTickThread();
        var o = options ?? ProtectedTeleportOptions.Default;
        var problem = ProtectedTrips.Problem(target, o);
        if (problem is not null) throw new ArgumentException($"ProtectedTeleport.To: {problem}", problem.StartsWith("target") ? nameof(target) : nameof(options));
        if (!Available) throw ServiceCaps.Unavailable(Capability);
        if (ModContext.LateCall("ProtectedTeleport.To", mod)) return ProtectedTrips.Late(player, target, mod);
        return ProtectedTrips.Start(player, target, o, mod);
    }

    /// <summary>The player's trip that has not ended, or null. Any thread.</summary>
    [AnyThread]
    public static ProtectedTrip? Of(EntityId player) => ProtectedTrips.Of(player);
}
