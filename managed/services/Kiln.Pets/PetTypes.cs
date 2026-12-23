// SPDX-License-Identifier: MIT
// The shapes of a pet record (19d §4.1, §4.2, §4.7, §5.3): two axes (life, presence) and a transition, the requested
// order, revisions and the save receipt; requests and results; the change every event carries.
namespace Kiln;

/// <summary>A pet's id: random, kept in its owner's record for ever, never an entity id. A pet's body is a different thing
/// (<see cref="PetSnapshot.Body"/>): it comes and goes, the id stays. Since 0.2.0-dev.32.</summary>
/// <param name="Value">The id; <see cref="Guid.Empty"/> is none.</param>
public readonly record struct PetId(Guid Value)
{
    /// <summary>No pet.</summary>
    public static PetId None => default;
    /// <summary>True for <see cref="None"/>.</summary>
    public bool IsNone => Value == Guid.Empty;
    /// <summary>The id as 32 hex digits (no dashes).</summary>
    public override string ToString() => Value.ToString("N");
}

/// <summary>Whether a pet is alive, down or gone. Since 0.2.0-dev.32.</summary>
public enum PetLife
{
    /// <summary>It can be summoned and fights.</summary>
    Ready = 0,
    /// <summary>It went down: no body, no health; revive (or release) is the way back.</summary>
    Downed = 1,
    /// <summary>Released: the record is a tombstone until a save keeps that, then it goes.</summary>
    Released = 2,
}

/// <summary>Where a pet is in the world. Since 0.2.0-dev.32.</summary>
public enum PetPresence
{
    /// <summary>Nowhere: no body, no anchor.</summary>
    Absent = 0,
    /// <summary>A body in the world (<see cref="PetSnapshot.Body"/>).</summary>
    Live = 1,
    /// <summary>A downed pet's bodyless anchor: a spot its owner sees and revives it at. No entity, no collision, never a target.</summary>
    RecoveryAnchor = 2,
    /// <summary>Its body is being removed (short; protected).</summary>
    Retiring = 3,
}

/// <summary>What is happening to a pet right now. Requests that arrive meanwhile are <c>Busy</c>. Since 0.2.0-dev.32.</summary>
public enum PetTransition
{
    /// <summary>Nothing.</summary>
    None = 0,
    /// <summary>A body is being made.</summary>
    Spawning = 1,
    /// <summary>It is going down (its body being retired).</summary>
    Downing = 2,
    /// <summary>Its body is being dismissed.</summary>
    Dismissing = 3,
    /// <summary>A revive channel runs, or its new body is being made.</summary>
    Reviving = 4,
    /// <summary>It is being released.</summary>
    Releasing = 5,
}

/// <summary>What a pet's owner asked of it. Since 0.2.0-dev.32.</summary>
public enum PetOrder
{
    /// <summary>Follow its owner (the default after every summon and revive).</summary>
    Follow = 0,
    /// <summary>Stay where it is.</summary>
    Stay = 1,
    /// <summary>Attack a target its rule allows.</summary>
    Attack = 2,
}

/// <summary>What a pet's order (<see cref="PetSnapshot.RequestedOrder"/>) is doing now: its body carries it out, or it waits,
/// and for what. The pet's state of the session, never saved. Since 0.2.0-dev.33.28.</summary>
/// <remarks>Kiln may add values later: treat one you don't know as waiting.</remarks>
/// <seealso cref="PetSnapshot.OrderState"/>
/// <seealso cref="PetOrderStateChangedEvent"/>
public enum PetOrderState
{
    /// <summary>No live body (not summoned, down, on its way out), so nothing is carried out.</summary>
    None = 0,
    /// <summary>The body is held as the order asks. It does not say how well a follow gets along (no route, an owner in the
    /// air, a pet too far without catch-up).</summary>
    CarriedOut = 1,
    /// <summary>Taken, not carried out yet: the body is changing hands (a few steps; up to about 5 s while its current action
    /// ends), or Kiln asks again for what the game refused just now.</summary>
    Starting = 2,
    /// <summary>Waits for its body: no player is near it, so the game does not run it.</summary>
    WaitingForBody = 3,
    /// <summary>Waits under a ride: a rider holds the body; the order comes after the ride.</summary>
    WaitingUnderRide = 4,
    /// <summary>Not said: in a client's <see cref="PetViewEntry"/> from a server before 0.2.0-dev.33.28. A server never says it.</summary>
    Unknown = 5,
}

/// <summary>The save that holds a pet's state: what was serialized and committed. A pet's state is durable when a committed
/// save holds its <see cref="PetSnapshot.StateRevision"/> (<see cref="PetSnapshot.DurableRevision"/>); until then a crash
/// loses the change. Since 0.2.0-dev.32.</summary>
/// <seealso cref="PetRecordCommittedEvent"/>
public sealed record PetCommit
{
    /// <summary>The save session it belongs to.</summary>
    public ulong WorldEpoch { get; init; }
    /// <summary>The world file's revision (the mod data generation).</summary>
    public uint WorldRevision { get; init; }
    /// <summary>The world file's time (Unix seconds); 0 when unknown.</summary>
    public uint WorldUnix { get; init; }
    /// <summary>The pet's <see cref="PetSnapshot.StateRevision"/> in the committed bytes.</summary>
    public ulong StateRevision { get; init; }
    /// <summary>The sha256 of the committed record bundle (hex).</summary>
    public string BundleHash { get; init; } = "";
}

/// <summary>
/// A pet as it is now: an immutable copy, never updated in place. Read it again (<see cref="Pets.Get"/>, <see cref="Pets.Of(CharacterKey)"/>) or
/// take the one an answer or an event carries. Since 0.2.0-dev.32.
/// </summary>
/// <remarks>A pet has three independent facts: <see cref="Life"/> (alive, down or gone), <see cref="Presence"/> (where it is: no
/// body, a live body, a recovery anchor) and <see cref="Transition"/> (what is happening to it right now). A request made
/// while a transition runs is <c>Busy</c>. <see cref="Body"/> is an entity only while the pet is <see cref="PetPresence.Live"/> or
/// <see cref="PetPresence.Retiring"/>; never keep it across steps, ask again. Server side only: a client reads
/// <see cref="PetViewEntry"/> through <see cref="PetsClient"/>.</remarks>
/// <seealso cref="Pets.Of(CharacterKey)"/>
/// <seealso cref="PetChange"/>
public sealed record PetSnapshot
{
    /// <summary>The pet's id: stable for the life of its record, whatever bodies it has.</summary>
    public PetId Id { get; init; }
    /// <summary>The character that owns it (not the player's session: the owner need not be online).</summary>
    public CharacterKey Owner { get; init; }
    /// <summary>The id of its <see cref="PetDefinition"/> (<c>my-mod:hound</c>). A record whose definition is not defined in this
    /// session stays dormant.</summary>
    public string Definition { get; init; } = "";
    /// <summary>The name its owner reads: the same name as <see cref="DisplayName"/> (as Kiln makes a snapshot). Kept beside it;
    /// show <see cref="DisplayName"/>, which is never empty. Before 0.2.0-dev.32's final release a pet whose definition has no
    /// <see cref="PetDefinition.Name"/> was labelled with its definition id (<c>my-mod:hound</c>).</summary>
    public string Label { get; init; } = "";
    /// <summary>The name players see for the pet, never null or empty (docs/kiln/modding/display-names.md): its definition's
    /// <see cref="PetDefinition.Name"/> (<see cref="DisplayNameSource.Mod"/>), else its creature's name (a game creature's
    /// <c>CreatureTemplate.DisplayName</c>: Kiln's creature catalog, else made from the template name; a creature block's
    /// <c>Name</c>, then its game body's catalog name, then its block key in words), else one made from the definition
    /// id (<c>my-mod:hound</c> is "Hound").
    /// <see cref="DisplayNameSource"/> says which. It is <see cref="Label"/> when that has a name (an empty label, or one that
    /// is the definition id itself, gives the name made from <see cref="Definition"/>). Since 0.2.0-dev.32.</summary>
    /// <remarks>Any thread. The name is the server's (a pet's names are its mod's and Kiln's catalog's: no game text).</remarks>
    public string DisplayName => PetNames.Shown(Label, Definition);
    /// <summary>Where <see cref="DisplayName"/> comes from: <see cref="DisplayNameSource.Mod"/> (the definition's name, or a
    /// creature block's), <see cref="DisplayNameSource.Catalog"/> (Kiln's creature catalog) or
    /// <see cref="DisplayNameSource.Derived"/>. Since 0.2.0-dev.32.</summary>
    public DisplayNameSource DisplayNameSource
    {
        get => PetNames.ShownSource(Label, Definition, _displayNameSource);
        init => _displayNameSource = value;
    }
    private readonly DisplayNameSource _displayNameSource;
    /// <summary>The server world session its body belongs to (0: no body).</summary>
    public ulong WorldEpoch { get; init; }
    /// <summary>The body's generation (the broker's; 0: no body). A new body never has an old generation.</summary>
    public ulong BodyGeneration { get; init; }
    /// <summary>The body while <see cref="Presence"/> is Live or Retiring; none otherwise.</summary>
    public EntityRef Body { get; init; }
    /// <summary>Alive, down or released.</summary>
    public PetLife Life { get; init; }
    /// <summary>Where it is: no body, a live body, a recovery anchor, or a body being removed.</summary>
    public PetPresence Presence { get; init; }
    /// <summary>What is happening to it.</summary>
    public PetTransition Transition { get; init; }
    /// <summary>The owner's wish that it be out: set by Summon, cleared by Dismiss, kept across logout (the next login summons it).</summary>
    public bool WantsSummoned { get; init; }
    /// <summary>The order it was given.</summary>
    public PetOrder RequestedOrder { get; init; }
    /// <summary>The target of an attack order; none otherwise (never saved).</summary>
    public EntityRef RequestedTarget { get; init; }
    /// <summary>What <see cref="RequestedOrder"/> is doing now: carried out, or waiting and for what
    /// (<see cref="PetOrderState.None"/> without a live body). Never saved. A change of it is told as
    /// <see cref="PetOrderStateChangedEvent"/>. Since 0.2.0-dev.33.28.</summary>
    public PetOrderState OrderState { get; init; }
    /// <summary>A downed pet's decorative body while it lies at its anchor (<see cref="PetDownedOutcome.Body"/>): an inert
    /// entity, never a combat body; none otherwise (never saved).</summary>
    public EntityRef DownedBody { get; init; }
    /// <summary>The recovery anchor's spot while it is shown (and the spot kept for it while Downed and Absent).</summary>
    public WorldPosition? RecoveryAnchor { get; init; }
    /// <summary>Its level, 1 to 255 (from the definition's <see cref="PetLevelPolicy"/>).</summary>
    public int Level { get; init; }
    /// <summary>Its health (0 while down; while it has no body, its kept share of <see cref="HealthMax"/>).</summary>
    public int Health { get; init; }
    /// <summary>Its maximum health (its body's; while it has none, <see cref="OwnMaxHealth"/>, else the last body's).</summary>
    public int HealthMax { get; init; }
    /// <summary>The maximum this one pet was given (<see cref="Pets.SetMaxHealth"/>), kept in its record; null: its creature's
    /// own. Read on the server: the owner's game sees the number in <see cref="HealthMax"/> and has null here. Since
    /// 0.2.0-dev.33.28.</summary>
    public int? OwnMaxHealth { get; init; }
    /// <summary>Increases once per change of its state (not per event). Also when only <see cref="OrderState"/> changed (since
    /// 0.2.0-dev.33.28): such a change saves nothing, and a request made at the revision before it is not <c>StaleRevision</c>.</summary>
    public ulong StateRevision { get; init; }
    /// <summary>The highest <see cref="StateRevision"/> a committed save holds (a revision that only changed
    /// <see cref="OrderState"/> counts as held with the one before it).</summary>
    public ulong DurableRevision { get; init; }
    /// <summary>The save that holds <see cref="DurableRevision"/>; null before the first.</summary>
    public PetCommit? LastCommit { get; init; }
    /// <summary>The request id of the revive channel running (the one <see cref="Pets.CancelRevive"/> names); null when
    /// none.</summary>
    public Guid? ReviveRequest { get; init; }
    /// <summary>How much of the channel is done (simulation time).</summary>
    public TimeSpan ReviveElapsed { get; init; }
    /// <summary>How long the channel takes.</summary>
    public TimeSpan ReviveDuration { get; init; }
}

/// <summary>A request that changes a pet, in the one request shape of Kiln.Pets and Kiln.Taming (<c>TamingRequest</c>): its
/// request id makes a retry the same request (its first answer is given back for 10 minutes), and an expected revision
/// refuses a request made on a stale view. Since 0.2.0-dev.32.</summary>
/// <remarks>Make a new request for every intended action (<see cref="New"/>). To retry after a lost answer, send the same request
/// again: nothing runs twice. Never reuse a request id for another action: that is <c>RequestConflict</c>.</remarks>
/// <example><code>
/// PetRequest request = PetRequest.New();                   // a fresh request id
/// PetRequest guarded = PetRequest.New(snapshot.StateRevision);  // refused (StaleRevision) if the pet changed since this PetSnapshot
/// </code></example>
/// <seealso cref="Pets.Summon"/>
/// <param name="RequestId">Unique per request; the same id with another request is <c>RequestConflict</c>. The answer
/// (<see cref="PetResult.RequestId"/>) and the change it makes (<see cref="PetChange.RequestId"/>) carry it.</param>
/// <param name="ExpectedStateRevision">0: any; otherwise the pet's <see cref="PetSnapshot.StateRevision"/> the request was
/// made on (<c>StaleRevision</c> when it moved on).</param>
public sealed record PetRequest(Guid RequestId, ulong ExpectedStateRevision = 0)
{
    /// <summary>A new request with a fresh request id.</summary>
    /// <param name="expectedStateRevision">0 to accept any state; otherwise the <see cref="PetSnapshot.StateRevision"/> the caller
    /// saw (the request is <c>StaleRevision</c> when the pet moved on).</param>
    /// <returns>A request with a new request id.</returns>
    public static PetRequest New(ulong expectedStateRevision = 0) => new(Guid.NewGuid(), expectedStateRevision);
}

/// <summary>The answer to a request: the outcome and the pet after it. A refusal is a result, not an exception; check
/// <see cref="Ok"/> first. Since 0.2.0-dev.32.</summary>
/// <seealso cref="PetRequest"/>
/// <param name="Ok">True when the request did what it asked (or found it done: an idempotent repeat).</param>
/// <param name="Reason">Why not, in words for a log: its first word is <see cref="Refusal"/> (<c>Busy</c>,
/// <c>StaleRevision</c>, <c>RequestConflict</c>, <c>NotOwner</c>, <c>AlreadyReleased</c>, <c>Capacity</c>,
/// <c>NoSafeGround</c>, <c>BodyNotReady</c>, <c>TargetProtected</c>, <c>RecoveryNotSummoned</c>,
/// <c>ReviveFailedCostCommitted</c>, ...). Decide by <see cref="Refusal"/>, never by the text.</param>
/// <param name="Pet">The pet after it (also after a refusal, when Kiln knows it).</param>
/// <param name="RequestId">The request's id (<see cref="PetRequest.RequestId"/>).</param>
/// <param name="Costs">The receipts (Kiln.Items' <see cref="CostReceipt"/>) of costs that were taken or may have been
/// (committed or uncertain), also on a refusal that came after a cost was taken.</param>
public sealed record PetResult(bool Ok, string? Reason, PetSnapshot? Pet, Guid RequestId, IReadOnlyList<CostReceipt> Costs) : IKilnResult
{
    /// <summary>Why not, as a value: <see cref="PetRefusal.None"/> when <see cref="Ok"/>, else the first word of
    /// <see cref="Reason"/> (<see cref="PetRefusal.Other"/> for a word this Kiln has no member for).</summary>
    public PetRefusal Refusal => RefusalWords.Of(Ok, Reason, PetRefusal.None, PetRefusal.Other);
}

/// <summary>Why a pet changed. Since 0.2.0-dev.32.</summary>
public enum PetChangeCause
{
    /// <summary>A request (Summon, Dismiss, Command, Revive, Release, Grant).</summary>
    Request = 0,
    /// <summary>Its body was lost (destroyed, unloaded, dead by a path the guard does not cover).</summary>
    BodyLost = 1,
    /// <summary>A lethal hit, fall or health loss, caught by the native guard.</summary>
    NativeLethal = 2,
    /// <summary>Kiln could no longer protect it (a capability went away): its body was retired.</summary>
    ProtectionLost = 3,
    /// <summary>Its owner left the world.</summary>
    Logout = 4,
    /// <summary>The world ended or Kiln shut down.</summary>
    WorldEnd = 5,
    /// <summary>Its owner came back.</summary>
    Login = 6,
    /// <summary>Its body's stats changed (health, maximum).</summary>
    Stats = 7,
    /// <summary>The control broker ended or moved its lease.</summary>
    Control = 8,
    /// <summary>A revive channel's own course (completed, canceled by movement, range or damage).</summary>
    Channel = 9,
    /// <summary>The mod that defined the pet unloaded: its body was retired (the record and the owner's wish are kept).</summary>
    Unload = 10,
}

/// <summary>One change of a pet: before and after, the request behind it and when it happened. Every
/// <see cref="PetChangeEvent"/> carries one. Since 0.2.0-dev.32.</summary>
public sealed record PetChange
{
    /// <summary>A GUID that is new for every change: it names this change in logs and in anything the mod keeps about it.</summary>
    public Guid EventId { get; init; }
    /// <summary>The id of the request behind it (<see cref="PetRequest.RequestId"/>); empty when no request caused it.</summary>
    public Guid RequestId { get; init; }
    /// <summary>The server step it was observed at (a later delivery keeps it).</summary>
    public ulong ObservedStep { get; init; }
    /// <summary>The pet before.</summary>
    public PetSnapshot Before { get; init; } = new();
    /// <summary>The pet after.</summary>
    public PetSnapshot After { get; init; } = new();
    /// <summary>Why the pet changed: a request, a lost body, a lethal hit, a logout, a revive channel's own course, ...</summary>
    public PetChangeCause Cause { get; init; }
}
