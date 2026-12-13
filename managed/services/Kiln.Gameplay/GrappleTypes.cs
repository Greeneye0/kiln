// SPDX-License-Identifier: MIT
// The values of GrappleTargets (33.x): a mod's say in the Grounding Hook's pull-target eligibility.
// docs/kiln/services/blast-and-grapple.md, "Grapple eligibility".
namespace Kiln;

/// <summary>A mod's answer about one Grounding Hook pull-target candidate (<see cref="GrappleTargets.Subscribe"/>).</summary>
public enum GrappleDecision
{
    /// <summary>No say: the answer before this subscriber stays (the game's own, unless an earlier subscriber spoke).</summary>
    Original = 0,

    /// <summary>The candidate may be pulled. The game's range, line of sight, prompt, pull, input and stamina rules
    /// still run: only the skill rule of the eligibility check is answered.</summary>
    Accept = 1,

    /// <summary>The candidate may not be pulled.</summary>
    Reject = 2,
}

/// <summary>The facts a subscriber needs about a candidate. A subscriber is asked only about candidates whose required
/// facts are known here and only where the authority and the player's client match its registration
/// (<see cref="GrappleTargets.Readiness"/>); otherwise the game's answer stays.</summary>
[Flags]
public enum GrappleFacts
{
    /// <summary>No fact beyond the candidate's identity and the game's own answer.</summary>
    None = 0,

    /// <summary><see cref="GrappleCandidate.Grounded"/>: the game's own fact for this check (row
    /// <see cref="GrappleTargets.GroundedCapability"/>).</summary>
    Grounded = 1,

    /// <summary><see cref="GrappleCandidate.Hostile"/>, <see cref="GrappleCandidate.Wild"/> and
    /// <see cref="GrappleCandidate.Tamed"/> (row <see cref="GrappleTargets.FactionAndTameCapability"/>). The game's check
    /// reads no faction, wildlife or tame data on the supported builds, so Kiln does not supply them yet: a subscriber
    /// that requires them is never asked.</summary>
    FactionAndTame = 2,
}

/// <summary>Display names of the grapple values.</summary>
public static class GrappleNames
{
    /// <summary>A never-empty name of <paramref name="decision"/>.</summary>
    public static string DisplayName(this GrappleDecision decision) => decision switch
    {
        GrappleDecision.Original => "Game's answer",
        GrappleDecision.Accept => "Accept",
        GrappleDecision.Reject => "Reject",
        _ => $"Decision {(int)decision}",
    };

    /// <summary>A never-empty name of <paramref name="facts"/> ("No facts" for none; a list otherwise).</summary>
    public static string DisplayName(this GrappleFacts facts)
    {
        if (facts == GrappleFacts.None) return "No facts";
        var parts = new List<string>(3);
        if ((facts & GrappleFacts.Grounded) != 0) parts.Add("Grounded");
        if ((facts & GrappleFacts.FactionAndTame) != 0) parts.Add("Faction and tame");
        var unknown = facts & ~(GrappleFacts.Grounded | GrappleFacts.FactionAndTame);
        if (unknown != 0) parts.Add($"Facts 0x{(int)unknown:x}");
        return string.Join(", ", parts);
    }
}

/// <summary>One pull-target candidate, as the game's eligibility check sees it. Immutable and complete: a subscriber
/// reads only this (it runs inside the game's targeting on a worker thread; it must not read the world).</summary>
/// <param name="Player">The player the game picks a hook target for.</param>
/// <param name="Target">The candidate's actor (the root of the anchor the game found). A server-sent entity has the
/// server's id in a client's world too, so the same actor has the same id on the authority and in the prediction.</param>
/// <param name="Original">The game's own answer (its skill rule).</param>
/// <param name="HasPullAnchor">The actor has a pull anchor (always true here: the game only finds anchors).</param>
/// <param name="Grounded">The actor is not a flying enemy (the fact the game's rule itself uses: a flying enemy needs a
/// different skill). Null where the fact is not known.</param>
/// <param name="Hostile">Not supplied yet (<see cref="GrappleFacts.FactionAndTame"/>): null.</param>
/// <param name="Wild">Not supplied yet: null.</param>
/// <param name="Tamed">Not supplied yet: null.</param>
/// <param name="DisplayName">A never-empty label for logs and lists.</param>
public sealed record GrappleCandidate(EntityId Player, EntityId Target, bool Original, bool HasPullAnchor,
    bool? Grounded, bool? Hostile, bool? Wild, bool? Tamed, string DisplayName)
{
    private readonly string _displayName = Name(DisplayName, Player, Target);

    /// <summary>A never-empty label (a derived one when null or empty was given).</summary>
    public string DisplayName
    {
        get => _displayName;
        init => _displayName = Name(value, Player, Target);
    }

    /// <summary>The facts this candidate carries (<see cref="GrappleFacts.Grounded"/> when <see cref="Grounded"/> is
    /// known, <see cref="GrappleFacts.FactionAndTame"/> when all three of those are).</summary>
    public GrappleFacts Facts =>
        (Grounded is null ? GrappleFacts.None : GrappleFacts.Grounded) |
        (Hostile is null || Wild is null || Tamed is null ? GrappleFacts.None : GrappleFacts.FactionAndTame);

    private static string Name(string? given, EntityId player, EntityId target) =>
        string.IsNullOrWhiteSpace(given) ? $"Pull target {target.Value} for player {player.Value}" : given;
}

/// <summary>Where one registration of <see cref="GrappleTargets.Subscribe"/> stands: which of its required facts this
/// process supplies, which the authority (the server) declared for the same registration, and which are matched so
/// that the subscriber is asked.</summary>
/// <param name="Local">The required facts this process supplies (<see cref="GrappleFacts.None"/> when the eligibility
/// row is off here).</param>
/// <param name="Authority">The required facts the authority declared for the same id and revision (on the authority
/// itself: <paramref name="Local"/>).</param>
/// <param name="Matched">The required facts both sides supply. The subscriber is asked only when this equals what it
/// requires and <see cref="Ready"/> is true.</param>
/// <param name="Reason">Why it stands so (never empty).</param>
/// <param name="DisplayName">A never-empty label.</param>
public sealed record GrappleReadiness(GrappleFacts Local, GrappleFacts Authority, GrappleFacts Matched, string Reason,
    string DisplayName)
{
    private readonly string _reason = string.IsNullOrWhiteSpace(Reason) ? "No reason given" : Reason;
    private readonly string _displayName = string.IsNullOrWhiteSpace(DisplayName) ? "Grapple readiness" : DisplayName;

    /// <summary>Why it stands so (never empty).</summary>
    public string Reason
    {
        get => _reason;
        init => _reason = string.IsNullOrWhiteSpace(value) ? "No reason given" : value;
    }

    /// <summary>A never-empty label.</summary>
    public string DisplayName
    {
        get => _displayName;
        init => _displayName = string.IsNullOrWhiteSpace(value) ? "Grapple readiness" : value;
    }

    /// <summary>The registration is live and matched here: its subscriber is asked (for the players whose clients match,
    /// on the authority).</summary>
    public bool Ready { get; init; }
}
