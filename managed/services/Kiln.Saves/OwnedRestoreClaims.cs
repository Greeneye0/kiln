// SPDX-License-Identifier: MIT
namespace Kiln;

internal readonly record struct OwnedRestoreKey(CharacterKey Owner, Guid Id);

/// <summary>Live authority for a desired record. Every field comes from the current server and save session.</summary>
internal readonly record struct OwnedRestoreDemand(ulong ServerSession, int SaveSession, long Binding,
    ulong RecordRevision, ulong Definition, EntityRef OwnerVisit);

// Reference identity is the attempt token. A second attempt of the same record revision has its own token.
internal sealed class OwnedRestoreClaim(OwnedRestoreKey key, OwnedRestoreDemand demand)
{
    internal OwnedRestoreKey Key { get; } = key;
    internal OwnedRestoreDemand Demand { get; } = demand;
}

internal enum OwnedRestoreBodyEvidence
{
    Unknown,
    Gone,
    SpawnedByClaim,
    Pet,
}

internal enum OwnedRestorePublication
{
    Unknown,
    Refused,
    Ready,
}

internal interface IOwnedRestoreWorld
{
    /// <summary>Nonzero during one native server world. A different value means the previous world's entities are gone.</summary>
    ulong ServerSession { get; }

    /// <summary>The current record, online owner's generation and compatible definition. Returns null when absent,
    /// dismissed, unavailable or loaded from uncertain save data.</summary>
    OwnedRestoreDemand? Current(OwnedRestoreKey key);

    /// <summary>The selected body definition uses a transient-only creation path verified on this game build.</summary>
    bool CanSpawnTransient(OwnedRestoreClaim claim);

    /// <summary>A current placement result from the qualified placement source that <see cref="OwnedPlacementPolicy"/>
    /// admits: full clearance, or registered-collider clearance (owner-approved for nonplayer owned restore only).</summary>
    bool HasFullPlacement(OwnedRestoreClaim claim);

    /// <summary>Resolve this exact body and the originating attempt. An unreadable or foreign body is unknown.
    /// A pet-owned generation has pet authority, including staging and downed bodies.</summary>
    OwnedRestoreBodyEvidence Observe(OwnedRestoreClaim claim, EntityRef body);

    /// <summary>Checks publication eligibility without exposing the body to callers.</summary>
    OwnedRestorePublication Publication(OwnedRestoreClaim claim, EntityRef body);

    /// <summary>Retires this attempt's stamped body after rechecking its authority, and returns true once it is gone.</summary>
    bool TryRetire(OwnedRestoreClaim claim, EntityRef body);
}

/// <summary>Tick-thread restore claims and live bindings. An engine adapter consumes an admitted claim on the same tick,
/// reports the stamped result on the tick, and reconciles active keys. There is no default engine adapter.</summary>
internal sealed class OwnedRestoreClaims(IOwnedRestoreWorld world)
{
    private sealed class Slot(OwnedRestoreClaim claim)
    {
        internal readonly OwnedRestoreClaim Claim = claim;
        internal EntityRef Body;
        internal bool Reported, Published, Visible, Retiring;
    }

    private readonly Dictionary<OwnedRestoreKey, Slot> _slots = [];

    internal OwnedRestoreClaim? Begin(OwnedRestoreKey key)
    {
        Reconcile(key);
        if (key.Id == Guid.Empty || key.Owner.Id == Guid.Empty || _slots.ContainsKey(key) ||
            world.Current(key) is not { } demand || !Valid(demand)) return null;

        var claim = new OwnedRestoreClaim(key, demand);
        _slots.Add(key, new Slot(claim));
        var admitted = false;
        try
        {
            admitted = world.CanSpawnTransient(claim) && world.HasFullPlacement(claim) &&
                IsCurrent(claim) && CurrentSlot(claim) is not null;
            return admitted ? claim : null;
        }
        finally
        {
            if (!admitted && CurrentSlot(claim) is not null) _slots.Remove(key);
        }
    }

    /// <summary>Completes an attempt for which the engine proved that creation never produced a body.</summary>
    internal void NoBody(OwnedRestoreClaim claim)
    {
        if (CurrentSlot(claim) is { Reported: false }) _slots.Remove(claim.Key);
    }

    /// <summary>Records a returned generation before making it visible. A refused publication leaves the exact body
    /// pending retirement. Only a verified existing body from this claim can be recovered.</summary>
    internal bool Complete(OwnedRestoreClaim claim, EntityRef body)
    {
        if (CurrentSlot(claim) is not { } slot || claim.Demand.ServerSession != world.ServerSession) return false;
        if (slot.Reported) return !body.IsNone && Live(claim.Key) == body;
        slot.Reported = true;
        slot.Body = body;

        if (Stamped(body) && IsCurrent(claim) &&
            world.Observe(claim, body) == OwnedRestoreBodyEvidence.SpawnedByClaim &&
            world.Publication(claim, body) == OwnedRestorePublication.Ready && IsCurrent(claim))
        {
            slot.Visible = slot.Published = true;
            return true;
        }

        Reconcile(claim.Key);
        return false;
    }

    internal EntityRef Live(OwnedRestoreKey key)
    {
        Reconcile(key);
        return world.ServerSession != 0 && _slots.TryGetValue(key, out var slot) && slot.Visible &&
            slot.Claim.Demand.ServerSession == world.ServerSession ? slot.Body : EntityRef.None;
    }

    internal bool Holds(OwnedRestoreKey key) => _slots.ContainsKey(key);

    internal void Reconcile(OwnedRestoreKey key)
    {
        if (!_slots.TryGetValue(key, out var slot)) return;
        var claim = slot.Claim;
        var server = world.ServerSession;
        if (server == 0) return;
        if (claim.Demand.ServerSession != server)
        {
            _slots.Remove(key);
            return;
        }
        if (slot.Retiring || !slot.Reported || slot.Body.IsNone || slot.Body.Id.IsPlayer) return;
        var evidence = world.Observe(claim, slot.Body);
        if (evidence == OwnedRestoreBodyEvidence.Gone)
        {
            _slots.Remove(key);
            return;
        }
        slot.Visible = false;
        if (evidence != OwnedRestoreBodyEvidence.SpawnedByClaim || claim.Demand.ServerSession != world.ServerSession) return;

        if (slot.Published && IsCurrent(claim))
        {
            var publication = world.Publication(claim, slot.Body);
            if (publication != OwnedRestorePublication.Refused && IsCurrent(claim))
            {
                slot.Visible = publication == OwnedRestorePublication.Ready;
                return;
            }
        }
        slot.Retiring = true;
        try
        {
            if (world.TryRetire(claim, slot.Body) && CurrentSlot(claim) is not null) _slots.Remove(key);
        }
        finally { slot.Retiring = false; }
    }

    private Slot? CurrentSlot(OwnedRestoreClaim claim) =>
        _slots.TryGetValue(claim.Key, out var slot) && ReferenceEquals(slot.Claim, claim) ? slot : null;

    private bool IsCurrent(OwnedRestoreClaim claim) =>
        Valid(claim.Demand) && world.Current(claim.Key) == claim.Demand;

    private bool Valid(OwnedRestoreDemand demand) =>
        demand.ServerSession != 0 && demand.ServerSession == world.ServerSession && demand.SaveSession != 0 &&
        demand.Binding != 0 && demand.RecordRevision != 0 && demand.Definition != 0 &&
        demand.OwnerVisit.HasSerial && demand.OwnerVisit.Id.IsPlayer;

    private static bool Stamped(EntityRef body) => !body.IsNone && body.HasSerial && !body.Id.IsPlayer;
}
