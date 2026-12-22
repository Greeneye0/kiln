// SPDX-License-Identifier: MIT
// A pet's leases on its body from kiln.creature_control (19d §4.3, §5.2, §5.3), under Kiln.Pets' own service owner. Pets
// is the broker's client, never a second owner of the body's AI or SteeringAgent: a new body is prepared under a PetStay
// lease (its AI held off, its current action finished, the body ready) and is the pet's only once the same owner's
// atomic replacement to the final base role (PetFollow, or EngineGuard for that movement mode) is Active. Orders move the
// base lease (Follow <-> Stay) or add a PetCombat lease above it; a rider's Ridden lease (another owner) preempts them and
// the broker resumes the base lease after the ride; a lease of ours that ends without our asking is lost control.
// A body nobody is near is not ready for gameplay, and the broker fails a base lease it cannot grant in 5 s. So an order
// that needs a lease change waits while the body is not ready: nothing moves, the lease it has goes on holding the body,
// and the newest order is carried out once the body is ready. A base lease that fails that way all the same (the body
// slept just after the order, or a ride ended with nobody near) is asked again at once, and is no loss.
namespace Kiln;

internal sealed class PetControl
{
    internal const string Service = "kiln.pets";
    /// <summary>How often an order that waits for its body looks at it again (seconds of the pets' clock).</summary>
    internal const double LookSeconds = 1;
    // kiln.creature_control's reason for an entry that gave up on a body with no player near it (lease.cpp)
    private const string NotReady = "BodyNotReady: the body is not ready for gameplay";

    private readonly HashSet<ulong> _ours = [];   // leases this pet ended itself (released or replaced): their end is no loss
    private ControlLeaseSnapshot? _lastBase, _lastCombat;
    private PetOrder _order = PetOrder.Follow;   // the newest order asked
    private ControlRole _follow;                 // the base role a Follow takes
    private PetOrder? _wanted;                   // ... while its lease change waits for a ready body
    private bool _waiting;                       // an order waits (logged once), until it is carried out
    private double _lookAt;

    private PetControl(EntityRef body, ControlRequestResult first)
    {
        Body = body;
        Base = first.Lease;
        BaseRole = ControlRole.PetStay;
        Key = first.Initial!.Body;
    }

    public EntityRef Body { get; }
    /// <summary>The pet, for the log.</summary>
    public PetId Pet { get; init; }
    public ControlBodyKey Key { get; }
    /// <summary>The base lease: PetStay, PetFollow or EngineGuard.</summary>
    public ControlLeaseId Base { get; private set; }
    public ControlRole BaseRole { get; private set; }
    /// <summary>The PetCombat lease while the pet attacks; none otherwise.</summary>
    public ControlLeaseId Combat { get; private set; }
    /// <summary>The final base role was granted: the body is the pet's.</summary>
    public bool Prepared { get; private set; }

    /// <summary>Takes the preparation lease (PetStay) on a new body. Tick thread; the caller checked creature_control.</summary>
    public static PetControl? Prepare(EntityRef body, out string? reason, PetId pet = default)
    {
        ControlRequestResult r;
        try { r = CreatureControl.AcquireAs(Service, null, body, ControlRole.PetStay); }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or NotSupportedException)
        {
            reason = $"ControlRefused: {e.Message}";
            return null;
        }
        if (!r.Ok || r.Initial is null)
        {
            reason = $"ControlRefused: {r.Reason}";
            return null;
        }
        reason = null;
        return new PetControl(body, r) { Pet = pet };
    }

    /// <summary>The base role a Follow order takes for a definition.</summary>
    public static ControlRole FollowRole(PetDefinition d) => d.Movement.Mode == PetMovementMode.EngineGuard ? ControlRole.EngineGuard : ControlRole.PetFollow;

    /// <summary>The preparation: Pending until the PetStay lease is Active, then the replacement to <paramref name="final"/>
    /// is asked once, then Pending until that lease is Active (Ready). A lease that ends meanwhile fails it.</summary>
    public PetBodyPoll PollPreparation(ControlRole final, out string? reason)
    {
        reason = null;
        if (Prepared) return PetBodyPoll.Ready;
        var s = CreatureControl.Inspect(Base);
        if (s is null)
        {
            reason = "ControlLost: the preparation lease expired";
            return PetBodyPoll.Failed;
        }
        if (s.IsTerminal)
        {
            reason = $"ControlFailed: {s.Reason}";
            return PetBodyPoll.Failed;
        }
        if (!CreatureControl.CanDriveNow(Base)) return PetBodyPoll.Pending;
        if (BaseRole != final)
        {
            if (!Replace(final, out reason)) return PetBodyPoll.Failed;
            return PetBodyPoll.Pending;
        }
        // the body is the pet's now; its base lease is reported by the next Changes() as first seen (PetControlChangedEvent
        // with Before null), not recorded here unreported
        Prepared = true;
        _follow = final;
        return PetBodyPoll.Ready;
    }

    private bool Replace(ControlRole role, out string? reason)
    {
        var old = Base;
        ControlRequestResult r;
        try { r = CreatureControl.AcquireAs(Service, null, Body, role); }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or NotSupportedException)
        {
            reason = $"ControlRefused: {e.Message}";
            return false;
        }
        if (!r.Ok)
        {
            reason = $"ControlRefused: {r.Reason}";
            return false;
        }
        // the same owner's next base role replaced the old one atomically (Released, Replaced): its end is ours
        _ours.Add(old.Value);
        Base = r.Lease;
        BaseRole = role;
        reason = null;
        return true;
    }

    /// <summary>An order's lease: Follow and Stay move the base lease (a PetCombat lease is released), Attack adds a
    /// PetCombat lease above it. Admission only; during a ride the new lease waits Preempted. While the body is not ready
    /// for gameplay an order that needs a lease change waits here instead (true: it is taken), see <see cref="Lost"/>.</summary>
    public bool SetOrder(PetOrder order, ControlRole follow, out string? reason)
    {
        reason = null;
        _follow = follow;
        if (Prepared && NeedsLease(order) && !GamePetWorld.BodyReady(Body.Id))
        {
            _wanted = _order = order;
            Waits();
            return true;
        }
        if (!Apply(order, out reason)) return false;   // refused: the order before stays, also one that waits
        _order = order;
        _wanted = null;
        return true;
    }

    // the order changes a lease, and the broker grants a base lease only on a ready body (releasing combat resumes one)
    private bool NeedsLease(PetOrder order)
    {
        if (order == PetOrder.Attack) return Combat.Value == 0 || CreatureControl.Inspect(Combat) is not { IsTerminal: false };
        return Combat.Value != 0 || BaseFor(order) != BaseRole || CreatureControl.Inspect(Base) is not { IsTerminal: false };
    }

    private ControlRole BaseFor(PetOrder order) => order == PetOrder.Stay ? ControlRole.PetStay : _follow;

    private bool Apply(PetOrder order, out string? reason)
    {
        reason = null;
        if (order == PetOrder.Attack)
        {
            if (Combat.Value != 0 && CreatureControl.Inspect(Combat) is { IsTerminal: false }) return true;
            ControlRequestResult r;
            try { r = CreatureControl.AcquireAs(Service, null, Body, ControlRole.PetCombat); }
            catch (Exception e) when (e is ArgumentException or InvalidOperationException or NotSupportedException)
            {
                reason = $"ControlRefused: {e.Message}";
                return false;
            }
            if (!r.Ok)
            {
                reason = $"ControlRefused: {r.Reason}";
                return false;
            }
            Combat = r.Lease;
            return true;
        }
        EndCombat();
        var want = BaseFor(order);
        if (want == BaseRole && CreatureControl.Inspect(Base) is { IsTerminal: false }) return true;
        return Replace(want, out reason);
    }

    private void Waits()
    {
        _lookAt = GamePetWorld.Clock + LookSeconds;
        if (_waiting) return;
        _waiting = true;
        PetsRuntime.Log(LogLevel.Info, $"Kiln.Pets: pet {Pet}: its {_order} order waits, its body is not ready (no player near it)");
    }

    // a waiting order, once the body is ready: its lease is asked (or, asked again already, is through)
    private void CarryOut()
    {
        if (!_waiting) return;
        if (_wanted is { } order)
        {
            if (GamePetWorld.Clock < _lookAt) return;
            _lookAt = GamePetWorld.Clock + LookSeconds;
            if (NeedsLease(order) && !GamePetWorld.BodyReady(Body.Id)) return;
            if (!Apply(order, out _)) return;   // refused for now (a full queue): the next look asks again
            _wanted = null;
        }
        else if (CreatureControl.Inspect(Base) is not { State: ControlLeaseState.Active or ControlLeaseState.Preempted }) return;
        _waiting = false;
        PetsRuntime.Log(LogLevel.Info, $"Kiln.Pets: pet {Pet}: its body is ready, the {_order} order is carried out");
    }

    public void EndCombat()
    {
        if (Combat.Value == 0) return;
        _ours.Add(Combat.Value);
        CreatureControl.ReleaseNow(Combat);
        Combat = default;
    }

    /// <summary>The follower's authority, checked right before each write (never cached).</summary>
    public bool CanDrive => Prepared && CreatureControl.CanDriveNow(Base);

    /// <summary>The PetCombat lease is the body's Active winner (the game's AI fights).</summary>
    public bool Fighting => Combat.Value != 0 && CreatureControl.CanDriveNow(Combat);

    /// <summary>The role that holds the body now (Ridden during a ride; Quarantine once quarantined).</summary>
    public ControlRole Effective => CreatureControl.Inspect(Base)?.EffectiveRole ?? ControlRole.None;

    /// <summary>The leases' look of each step. A lease of ours that ended without our asking (the broker failed it, the
    /// world or the body ended) is lost control: why; else null, and an order that waited is carried out once it can be.
    /// A base lease that failed only because nobody was near the body is asked again at once (the broker's restore of
    /// the body takes some steps: it is never handed back to the game's AI meanwhile) and is no loss.</summary>
    public string? Lost()
    {
        foreach (var lease in new[] { Base, Combat })
        {
            if (lease.Value == 0 || _ours.Contains(lease.Value)) continue;
            var s = CreatureControl.Inspect(lease);
            if (s is null) return "ControlLost: the lease expired";
            if (!s.IsTerminal) continue;
            if (Prepared && lease == Base && s.Result == ControlResultCode.TimedOut && s.Reason.StartsWith(NotReady, StringComparison.Ordinal) &&
                Replace(BaseRole, out _))
            {
                Waits();
                continue;
            }
            return $"ControlFailed: {s.Result}: {s.Reason}";
        }
        CarryOut();
        return null;
    }

    /// <summary>The leases' changes since the last call (PetControlChangedEvent).</summary>
    public IEnumerable<(ControlLeaseSnapshot? Before, ControlLeaseSnapshot After)> Changes()
    {
        var b = Base.Value != 0 ? CreatureControl.Inspect(Base) : null;
        if (b is not null && !Same(_lastBase, b))
        {
            yield return (_lastBase, b);
            _lastBase = b;
        }
        var c = Combat.Value != 0 ? CreatureControl.Inspect(Combat) : null;
        if (c is not null && !Same(_lastCombat, c))
        {
            yield return (_lastCombat, c);
            _lastCombat = c;
        }
    }

    private static bool Same(ControlLeaseSnapshot? a, ControlLeaseSnapshot b) =>
        a is not null && a.Lease == b.Lease && a.State == b.State && a.Result == b.Result && a.EffectiveRole == b.EffectiveRole &&
        a.WinningLease == b.WinningLease && a.TransitionSequence == b.TransitionSequence;

    /// <summary>Latches the body's quarantine: every lease loses authority at once (also a rider's), its root is denied, and
    /// the broker retires its rows once the body is gone. Our leases end there: their end is ours.</summary>
    public bool Quarantine(uint cause)
    {
        _ours.Add(Base.Value);
        if (Combat.Value != 0) _ours.Add(Combat.Value);
        return CreatureControl.QuarantineBody(Key, cause);
    }

    /// <summary>Releases every lease of the pet (a staging body that never became the pet).</summary>
    public void Release()
    {
        EndCombat();
        if (Base.Value == 0) return;
        _ours.Add(Base.Value);
        CreatureControl.ReleaseNow(Base);
    }

    /// <summary>The broker's quarantine cause for a pet's reason to retire its body (19d §4.3): 1-4 a semantic down, 5-9 a
    /// voluntary teardown.</summary>
    public static uint CauseOf(PetChangeCause cause, bool release = false) => cause switch
    {
        PetChangeCause.NativeLethal => 1,
        PetChangeCause.ProtectionLost => 2,
        PetChangeCause.Control => 3,
        PetChangeCause.BodyLost => 4,
        PetChangeCause.Logout or PetChangeCause.Unload => 7,
        PetChangeCause.WorldEnd => 9,
        _ => release ? 6u : 5u,
    };
}
