// SPDX-License-Identifier: MIT
// The revive channel (19d §4.5, §5.1; package 6). A downed pet is revived from its visible recovery anchor: the cost is
// quoted first (nothing moves), the mods may refuse the attempt (PetRevivingEvent), the owner channels in simulation time
// (leaving range, the owner leaving or going down always cancel; moving and being hurt cancel when the definition says so),
// then everything is checked again, a private inert preview body is prepared (invulnerable, harmless), the exact cost is
// taken (kiln.item_costs, one request id per operation and world), and only then does the pet become Ready/Live with a new
// protected body. A cancel or refusal before the debit spends nothing; a failure after it reports its receipt and leaves
// the pet Downed (no refund is invented); an uncertain receipt ends UncertainCommit with that receipt. A revive always ends:
// one whose cost has no receipt after CostSettleSteps, or whose steps keep throwing, is answered with what is known.
namespace Kiln;

internal sealed partial class PetRoster
{
    /// <summary>The costs (the exact-cost adapter); tests replace it.</summary>
    internal IPetCosts Costs { get; set; } = new GamePetCosts();
    /// <summary>Asks the mods whether a revive may start (posts PetRevivingEvent at once; tests answer).</summary>
    internal Func<PetRevivingEvent, PetRevivingEvent> AskReviving { get; set; } = e => Events.Post(e);

    private sealed class Revival
    {
        public PetDefinition Def = null!;
        public WorldPosition StartedAt;
        public int? StartHealth;
        public double ChannelStart;
        public Task<string?>? Quote;
        public Task<CostReceipt>? Commit;
        public Guid CommitId;         // the debit's request id in kiln.item_costs
        public ulong CommitStep;
        public PetCreatureInfo? Creature;
        public bool CancelRequested;
        public string? Cut;           // the world cut the channel while its debit settled (logout, unload): why
        public readonly List<Op> Cancels = [];   // the cancels of it, each answered as it ends
        public double PreviewSince;
        public int LyingTries;        // steps the pet's decorative body could not be removed
        public bool LaidAside;        // the pet's decorative body went for the revived one: a revive that fails lays one down again
        public double LaidAsideAt;
        public double SearchAgainAt;  // after no spot: the next ground search while the parts leave
    }

    /// <summary>How long a revive's placement waits, after the decorative body went, for the parts the game made with it to
    /// leave the world (world-clock seconds).</summary>
    internal const double DecorPartsSeconds = 3;

    /// <summary>The wait between two ground searches of that wait: each is world work, never one a step.</summary>
    internal const double PlacementRetrySeconds = 0.25;

    /// <summary>Steps a revive waits for its cost's receipt. kiln.item_costs settles a cost within 250 steps of its world, one
    /// it never ran too; a receipt that is not there by then may never come (a hosting client back in its menu settles none
    /// until it hosts a world again, or Kiln.Items faulted), so the revive ends and says the cost is not known. Steps, not the
    /// world clock, which stands still without a world.</summary>
    internal const int CostSettleSteps = 600;

    private void StartRevive(Op op, PetRecord p)
    {
        if (p.Life != PetLife.Downed)
        {
            Complete(op, false, "NotDowned: only a downed pet is revived", p);
            return;
        }
        var def = PetsRuntime.Definition(p.Definition);
        if (def is null)
        {
            Complete(op, false, $"DefinitionUnknown: {p.Definition}", p);
            return;
        }
        if (!def.Revive.Allowed)
        {
            Complete(op, false, "ReviveNotAllowed: this pet's definition turns Kiln's revive off", p);
            return;
        }
        if (p.Presence != PetPresence.RecoveryAnchor || p.Anchor is not { } anchor)
        {
            Complete(op, false, "RecoveryNotSummoned: summon the recovery anchor first", p);
            return;
        }
        if (anchor.DistanceTo(op.Owner.Position) > def.Revive.RangeMeters)
        {
            Complete(op, false, $"OutOfRange: stand within {PetDefinitionRules.Num(def.Revive.RangeMeters)} m of the recovery anchor", p);
            return;
        }
        if (LiveOf(p.Owner) >= def.Caps.LivePerCharacter)
        {
            Complete(op, false, $"Capacity: {def.Caps.LivePerCharacter} live pet(s) per character for {def.Id}", p);
            return;
        }
        op.Extra = new Revival { Def = def, Quote = def.Revive.Cost is { } c ? Costs.Quote(op.Owner, c, op.Selection) : Task.FromResult<string?>(null) };
        op.Phase = 1;
        AdvanceRevive(op, p);
    }

    private void AdvanceRevive(Op op, PetRecord p)
    {
        var rv = (Revival)op.Extra!;
        switch (op.Phase)
        {
            case 1:   // the first quote: nothing has moved
                if (rv.Quote is { IsCompleted: false }) return;
                if (Quoted(rv.Quote!) is { } refused)
                {
                    Complete(op, false, refused, p);
                    return;
                }
                rv.StartHealth = _world.OwnerHealth(op.Owner);   // before the mods are asked: a fault here never asks them twice
                PetRevivingEvent asked;
                try { asked = AskReviving(new PetRevivingEvent(p.Owner, p.View(_epoch), op.OperationId, rv.Def.Revive.Cost)); }
                catch (Exception e)
                {
                    PetsRuntime.Log(LogLevel.Warn, $"Kiln.Pets: a PetRevivingEvent handler threw: {e.Message}");
                    asked = new PetRevivingEvent(p.Owner, p.View(_epoch), op.OperationId, rv.Def.Revive.Cost);
                }
                if (asked.Canceled)
                {
                    Complete(op, false, $"RefusedByMod: {(asked.CanceledBy is { } by ? $"mod {by}" : "a mod")} refused it (nothing was taken)", p);
                    return;
                }
                rv.StartedAt = op.Owner.Position;
                rv.ChannelStart = _world.Now;
                Mutate(p, op.OperationId, PetChangeCause.Request, s =>
                {
                    s.Transition = PetTransition.Reviving;
                    s.ReviveOperation = op.OperationId;
                    s.ReviveElapsed = 0;
                    s.ReviveDuration = rv.Def.Revive.ChannelSeconds;
                }, c => new PetReviveStartedEvent(c));
                op.Phase = 2;
                return;
            case 2:   // the channel
                if (ChannelBroken(op, p, rv) is { } broken)
                {
                    EndChannel(op, p, broken, PetChangeCause.Channel);
                    return;
                }
                p.ReviveElapsed = Math.Min(_world.Now - rv.ChannelStart, rv.Def.Revive.ChannelSeconds);
                if (_world.Now - rv.ChannelStart < rv.Def.Revive.ChannelSeconds) return;
                // completed: everything again, then the second quote
                if (Recheck(op, p, rv) is { } why)
                {
                    EndChannel(op, p, why, PetChangeCause.Channel);
                    return;
                }
                rv.Quote = rv.Def.Revive.Cost is { } c ? Costs.Quote(op.Owner, c, op.Selection) : Task.FromResult<string?>(null);
                op.Phase = 3;
                goto case 3;
            case 3:
                if (rv.CancelRequested)
                {
                    EndChannel(op, p, "CanceledNoCost: the revive was canceled (nothing was taken)", PetChangeCause.Request);
                    return;
                }
                if (rv.Quote is { IsCompleted: false }) return;
                if (Quoted(rv.Quote!) is { } costGone)
                {
                    EndChannel(op, p, costGone, PetChangeCause.Channel);
                    return;
                }
                // a decorative body lying at the anchor gets up as the revived one: it goes first, and the placement waits a
                // moment for the world to let it go with the parts the game made with it (lab: a wolf's hookshot and weak-spot
                // entities stood within the keep-away of every spot near the anchor, so leaving the decor's own entity out
                // was not enough: NoSafeGround)
                if (p.Decor is { } lying)
                {
                    if (!TryRetire(lying, PetChangeCause.Channel))
                    {
                        if (++rv.LyingTries < RetireRetries) return;   // tried again next step (also one the world lost: its guard row goes)
                        EndChannel(op, p, "RetireFailed: the body lying at the anchor could not be removed (nothing was taken)", PetChangeCause.Channel);
                        return;
                    }
                    Mutate(p, Guid.Empty, PetChangeCause.Channel, s => s.Decor = null, bump: false);
                    rv.LaidAside = true;
                    rv.LaidAsideAt = _world.Now;
                }
                if (_world.Now < rv.SearchAgainAt) return;
                if (!Look(op.Search ??= new(), p.Anchor!.Value, 0, 2, rv.Def, rv.Creature, op.Owner.Entity.Id, out var spot, out var notLooked)) return;   // next step
                if (spot is null)
                {
                    if (notLooked is null && rv.LaidAside && _world.Now - rv.LaidAsideAt < DecorPartsSeconds)
                    {
                        rv.SearchAgainAt = _world.Now + PlacementRetrySeconds;   // its parts may still be there: searched again
                        return;
                    }
                    EndChannel(op, p, notLooked ?? "NoSafeGround: no safe ground at the recovery anchor", PetChangeCause.Channel);
                    return;
                }
                var level = rv.Def.Level.Mode == PetLevelMode.OwnerAtSummon ? op.Owner.Level : rv.Def.Level.Mode == PetLevelMode.Fixed ? rv.Def.Level.Level : p.Level;
                if (level <= 0)
                {
                    EndChannel(op, p, "LevelUnavailable: the owner's level cannot be read", PetChangeCause.Channel);
                    return;
                }
                p.Snapshot = rv.Def;
                var body = _world.CreateBody(new PetBodyRequest
                {
                    Pet = p.Id, Owner = p.Owner, OwnerSession = op.Owner.Session, Definition = rv.Def, Creature = rv.Creature!, Position = spot.Value,
                    Level = Math.Clamp(level, 1, PetDefinitionRules.MaxLevel), HealthFraction = rv.Def.Revive.HealthFraction, Preview = true,
                    MaxHealth = p.OwnMaxHealth,
                }, out var spawnRefused);
                if (body is null)
                {
                    p.Snapshot = null;
                    EndChannel(op, p, spawnRefused ?? "SpawnRefused", PetChangeCause.Channel);
                    return;
                }
                op.Body = body;
                op.Level = level;
                rv.PreviewSince = _world.Now;
                op.Phase = 4;
                goto case 4;
            case 4:   // the inert preview gets ready (it can neither deal nor take a hit meanwhile)
                if (rv.CancelRequested)
                {
                    DropPreview(op, p);
                    EndChannel(op, p, "CanceledNoCost: the revive was canceled (nothing was taken)", PetChangeCause.Request);
                    return;
                }
                var poll = _world.Poll(op.Body!, rv.PreviewSince, out var notReady);
                if (poll == PetBodyPoll.Pending) return;
                if (poll == PetBodyPoll.Failed)
                {
                    DropPreview(op, p);
                    EndChannel(op, p, notReady ?? "BodyNotReady", PetChangeCause.Channel);
                    return;
                }
                if (rv.Def.Revive.Cost is { } cost) Debit(op, rv, cost);
                op.Phase = 5;
                goto case 5;
            case 5:   // the exact debit, then activation
                if (!CostSettled(rv)) return;
                if (rv.Commit is not null)
                {
                    var receipt = Paid(op, rv);
                    if (receipt.Uncertain)
                    {
                        // neither paid nor free: reported as it is, never as "nothing was taken", and the pet stays downed
                        DropPreview(op, p);
                        EndChannel(op, p, Unknown,
                            rv.Cut is null && rv.CancelRequested ? PetChangeCause.Request : PetChangeCause.Channel);
                        return;
                    }
                    if (!receipt.Committed && !rv.CancelRequested)
                    {
                        DropPreview(op, p);
                        EndChannel(op, p, "CostUnavailable: the cost could not be taken at completion (nothing was taken)", PetChangeCause.Channel);
                        return;
                    }
                }
                if (rv.CancelRequested)
                {
                    DropPreview(op, p);
                    var ended = rv.Cut is { } cut ? $"the revive was cut ({cut})" : "the revive was canceled";
                    EndChannel(op, p, op.Costs.Count > 0 ? $"CanceledCostCommitted: {ended} after its cost was taken" : $"CanceledNoCost: {ended} (nothing was taken)",
                        rv.Cut is null ? PetChangeCause.Request : PetChangeCause.Channel);
                    return;
                }
                if (_world.Read(op.Body!) is not { Exists: true } read || read.Lethal || !_world.Activate(op.Body!, out var lost))
                {
                    DropPreview(op, p);
                    EndChannel(op, p, op.Costs.Count > 0 ? PaidForNothing : "BodyNotReady", PetChangeCause.Channel);
                    return;
                }
                var doing = OrderStateOf(p, op.Body!);
                var events = new List<Func<PetChange, PetChangeEvent>> { c => new PetRevivedEvent(c) };
                if (p.Order != PetOrder.Follow || !p.Target.IsNone) events.Add(c => new PetCommandChangedEvent(c));
                Mutate(p, op.OperationId, PetChangeCause.Request, s =>
                {
                    s.Life = PetLife.Ready;
                    s.Body = op.Body;
                    s.Presence = PetPresence.Live;
                    s.Transition = PetTransition.None;
                    s.ReviveOperation = null;
                    s.ReviveElapsed = s.ReviveDuration = 0;
                    s.WantsSummoned = true;
                    s.Order = PetOrder.Follow;
                    s.Target = EntityRef.None;
                    s.OrderState = doing;
                    s.Level = op.Level;
                    if (read.HealthMax > 0)
                    {
                        s.Health = read.Health;
                        s.HealthMax = read.HealthMax;
                        s.LastHealthMax = read.HealthMax;
                        s.HealthFraction = Math.Clamp((double)read.Health / read.HealthMax, 0, 1);
                    }
                    s.LastSafe = read.Position;
                }, events.ToArray());
                BodyActivated?.Invoke(p);
                Complete(op, true, null, p);
                return;
        }
    }

    private const string Unknown = "UncertainCommit: whether the cost was taken is not known (the receipt says what was read); the pet stays downed";
    private const string PaidForNothing = "ReviveFailedCostCommitted: the new body failed after the cost was taken (the receipt says what was taken)";

    /// <summary>Submits the exact debit. One that threw on the way may have been submitted: its receipt is uncertain
    /// (<see cref="Paid"/>), and it is never submitted again.</summary>
    private void Debit(Op op, Revival rv, PetCostDefinition cost)
    {
        rv.CommitId = GamePetCosts.RequestFor(op.OperationId, _epoch);
        rv.CommitStep = _steps;
        try { rv.Commit = Costs.Commit(op.Owner, cost, op.Selection, rv.CommitId); }
        catch (Exception e)
        {
            PetsRuntime.Log(LogLevel.Error, $"Kiln.Pets: the cost of a revive of pet {op.Pet} threw as it was submitted: {e}");
            rv.Commit = Task.FromException<CostReceipt>(e);
        }
    }

    /// <summary>Whether the revive waits for no receipt: no debit was submitted, it settled, or it was waited for long enough.</summary>
    private bool CostSettled(Revival rv) => rv.Commit is not { IsCompleted: false } || _steps - rv.CommitStep >= CostSettleSteps;

    /// <summary>The debit's receipt, kept once in the request's costs unless nothing was taken. A debit without a receipt (it
    /// faulted, or was waited for long enough) is uncertain: nothing says it took nothing. The receipt made for it holds the
    /// debit's request id, so the mod finds a later <see cref="ItemCostSettledEvent"/> of it.</summary>
    private static CostReceipt Paid(Op op, Revival rv)
    {
        var commit = rv.Commit!;
        var receipt = commit.IsCompletedSuccessfully
            ? commit.Result
            : new CostReceipt(rv.Def.Revive.Cost!.Item, rv.Def.Revive.Cost.Count, 0, false)
            {
                RequestId = rv.CommitId, Selection = op.Selection, Uncertain = true,
                Reason = commit.IsCompleted ? $"the cost ended without a receipt ({commit.Exception?.GetBaseException().Message ?? "canceled"})"
                    : $"the cost had no receipt after {CostSettleSteps} steps",
            };
        if (receipt.State != CostState.Refused && op.Costs.Count == 0) op.Costs.Add(receipt);
        return receipt;
    }

    /// <summary>A revive whose steps kept throwing: the body it made goes, the pet stays downed, and the answer says what was
    /// taken.</summary>
    private void FailRevive(Op op, PetRecord p, Revival rv, string why)
    {
        DropPreview(op, p);
        if (rv.Commit is not null) Paid(op, rv);
        EndChannel(op, p, op.Costs.Count == 0 ? $"{why} (nothing was taken)" : op.Costs[0].Uncertain ? Unknown : PaidForNothing, PetChangeCause.Channel);
    }

    /// <summary>Ends a running request with its world; false while a revive's debit is still in flight. kiln.item_costs
    /// settles a cost whose world ended too (taken, not known, or never run), so the answer waits for that receipt and holds
    /// it: a cost that was taken is never left out. It waits <see cref="CostSettleSteps"/> at most: then the cost is not
    /// known.</summary>
    private bool EndWithWorld(Op op, PetRecord p)
    {
        var rv = op.Extra as Revival;
        if (rv is not null && !CostSettled(rv)) return false;
        if (rv?.Commit is not null) Paid(op, rv);
        var cost = op.Costs.Count == 0 ? "" : op.Costs[0].Uncertain ? " (whether the revive's cost was taken is not known)" : " after its cost was taken";
        Complete(op, false, WorldEnded + cost, p);
        if (rv is not null) AnswerCancels(op, rv, p, false, WorldEnded + cost);
        return true;
    }

    private void AnswerCancels(Op op, Revival rv, PetRecord p, bool ok, string? reason)
    {
        foreach (var cancel in rv.Cancels)
        {
            cancel.Costs.AddRange(op.Costs);
            Complete(cancel, ok, reason, p);
        }
        rv.Cancels.Clear();
    }

    private static string? Quoted(Task<string?> quote) =>
        quote.IsCompletedSuccessfully ? quote.Result : $"CostUnavailable: {quote.Exception?.GetBaseException().Message ?? "the quote failed"}";

    private string? ChannelBroken(Op op, PetRecord p, Revival rv)
    {
        if (rv.CancelRequested) return "CanceledNoCost: the revive was canceled (nothing was taken)";
        var owner = _world.OnlineOwner(p.Owner);
        if (owner is not { } o || o.Session != op.Owner.Session) return "CanceledNoCost: the owner left";
        if (p.Presence != PetPresence.RecoveryAnchor || p.Anchor is not { } anchor) return "CanceledNoCost: the recovery anchor went";
        if (anchor.DistanceTo(o.Position) > rv.Def.Revive.RangeMeters) return "CanceledNoCost: the owner left the revive range";
        if (rv.Def.Revive.CancelOnMovement && o.Position.DistanceTo(rv.StartedAt) > rv.Def.Revive.MaxOwnerDisplacement) return "CanceledNoCost: the owner moved";
        var hp = _world.OwnerHealth(o);
        if (hp is <= 0) return "CanceledNoCost: the owner went down";
        if (rv.Def.Revive.CancelOnObservedOwnerDamage && hp is { } now && rv.StartHealth is { } then && now < then) return "CanceledNoCost: the owner was hurt";
        return null;
    }

    private string? Recheck(Op op, PetRecord p, Revival rv)
    {
        if (p.Life != PetLife.Downed) return "CanceledNoCost: the pet is no longer downed";
        if (PetsRuntime.Definition(p.Definition) is not { } def || PetsRuntime.CanonicalJson(def) != PetsRuntime.CanonicalJson(rv.Def))
            return "CanceledNoCost: the pet's definition changed";
        if (LiveOf(p.Owner) >= rv.Def.Caps.LivePerCharacter) return "Capacity: no live slot for the revived pet";
        if (!_world.CanMakeBodies(out var off)) return off;
        var creature = PetCreatures.Resolve(rv.Def.Creature, out var why);
        if (creature is null) return why;
        if ((creature.Problem ?? MovementProblem(rv.Def, creature)) is { } problem) return problem;
        rv.Creature = creature;
        return null;
    }

    private void DropPreview(Op op, PetRecord p)
    {
        if (op.Body is { } b) RetireLeft(b, PetChangeCause.Request, lost: false);
        op.Body = null;
        p.Snapshot = null;
    }

    private void EndChannel(Op op, PetRecord p, string reason, PetChangeCause cause)
    {
        if (p.ReviveOperation is not null || p.Transition == PetTransition.Reviving)
            Mutate(p, op.OperationId, cause, s =>
            {
                s.Transition = PetTransition.None;
                s.ReviveOperation = null;
                s.ReviveElapsed = s.ReviveDuration = 0;
            }, c => new PetReviveCanceledEvent(c));
        Complete(op, false, reason, p);
        AnswerCancels(op, (Revival)op.Extra!, p, true, null);
        // the decorative body went for the revived one, and there is none: the pet lies as its mod chose again
        if (op.Extra is Revival { LaidAside: true } laid && p.Life == PetLife.Downed && p.Presence == PetPresence.RecoveryAnchor && p.Decor is null &&
            p.Anchor is { } at)
        {
            laid.LaidAside = false;
            if (MakeDecor(p, at) is { } again) Mutate(p, Guid.Empty, cause, s => s.Decor = again, bump: false);
        }
    }

    /// <summary>A channel is cut by the world, not a request (the owner left, the pet went down meanwhile). A debit that was
    /// submitted answers first, in flight or settled since the last step: its receipt goes into the answer
    /// (CanceledCostCommitted), never lost behind a CanceledNoCost.</summary>
    private void CancelChannel(PetRecord p, PetChangeCause cause)
    {
        if (p.Running is { Kind: Kind.Revive } op && !op.Source.Task.IsCompleted)
        {
            DropPreview(op, p);
            if (op.Extra is Revival { Commit: not null } settling)
            {
                // the preview is gone now; the answer is phase 5's, with the exact receipt (AdvanceRevive)
                settling.CancelRequested = true;
                settling.Cut ??= cause.ToString();
                return;
            }
            EndChannel(op, p, $"CanceledNoCost: the revive was cut ({cause})", cause);
            return;
        }
        if (p.ReviveOperation is null) return;
        p.ReviveOperation = null;
        p.ReviveElapsed = p.ReviveDuration = 0;
    }

    /// <summary>CancelRevive: the named channel ends; a later channel is never ended by a delayed cancel; a revive that
    /// completed is not undone (AlreadyCompleted).</summary>
    private void CancelRevive(Op op, PetRecord p)
    {
        if (p.Running is { Kind: Kind.Revive } running && running.OperationId == op.CancelTarget && !running.Source.Task.IsCompleted)
        {
            var rv = (Revival)running.Extra!;
            rv.CancelRequested = true;
            rv.Cancels.Add(op);
            if (running.Phase <= 2)
            {
                DropPreview(running, p);
                EndChannel(running, p, "CanceledNoCost: the revive was canceled (nothing was taken)", PetChangeCause.Request);
            }
            // later phases end at the next step, after a pending debit settled (its receipt goes to both answers)
            return;
        }
        if (_retained.TryGetValue((op.OwnerKey, op.CancelTarget), out var earlier) && earlier.Kind == Kind.Revive && earlier.Source.Task.IsCompleted)
        {
            Complete(op, false, earlier.Source.Task.Result.Ok ? "AlreadyCompleted: the revive completed" : "AlreadyEnded: the revive had ended", p);
            return;
        }
        Complete(op, false, "NoChannel: no such revive runs", p);
    }
}
