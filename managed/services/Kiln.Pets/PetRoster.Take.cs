// SPDX-License-Identifier: MIT
// A creature of the world becomes a pet's body as it stands (Pets.SummonInto, Pets.Adopt with KeepBody; since
// 0.2.0-dev.33.28): no second body and no moment without one. The creature is held first (the broker's preparation lease,
// its AI still), then taken (the guard's row, the players' side) and made live as a summoned body is. Until it is live a
// failure lets it go as it was; it is never destroyed by a request that did not give a pet its body.
namespace Kiln;

internal sealed partial class PetRoster
{
    // an adoption in the creature's own body: the record is made only once the body is live, so a refusal changes nothing
    private sealed class Taking
    {
        public required Op Op;
        public required PetRecord Pending;
        public required PetDefinition Definition;
        public required PetCreatureInfo Creature;
    }

    private readonly List<Taking> _taking = [];

    /// <summary>Why <paramref name="target"/> cannot be a body or a pet of <paramref name="def"/> (null: it can).
    /// <paramref name="body"/> is what it is: the definition's <paramref name="creature"/> or one it also takes.</summary>
    private string? SourceProblem(EntityRef target, PetDefinition def, PetCreatureInfo creature, out PetSourceReading source, out PetCreatureInfo body)
    {
        source = default;
        body = creature;
        if (_world.ReadSource(target) is not { } src) return "SourceGone: the creature is not there";
        source = src;
        if (src.IsPlayer) return "NotACreature: a player is never a pet";
        if (src.IsPet) return "AlreadyAPet: the creature is a pet's body";
        if (!src.Alive) return "SourceDead: the creature is dead";
        if (WhichCreature(src, def, creature) is not { } which)
            return def.AlsoTakes.Count == 0
                ? $"CreatureMismatch: the creature is not {def.Creature} (the definition's creature)"
                : $"CreatureMismatch: the creature is none of {def.Creature}, {string.Join(", ", def.AlsoTakes)} (the definition's creature and those it also takes)";
        body = which;
        return ReferenceEquals(which, creature) ? null : PetsRuntime.BodyProblem(def, which);
    }

    // a creature spawned as a block is that block, also where two blocks share a template; a plain game creature the
    // definition names beside its own block on the same template is that game creature; else the definition's own creature by
    // its template, as it always was, then a game creature the definition also takes (a block is known by its variant)
    private static PetCreatureInfo? WhichCreature(PetSourceReading src, PetDefinition def, PetCreatureInfo own)
    {
        var also = def.AlsoTakes.Select(id => PetCreatures.Resolve(id, out _)).OfType<PetCreatureInfo>().Where(c => c.Template == src.Template).ToList();
        bool Spawned(PetCreatureInfo c) => c.Variant is { } v && string.Equals(v, src.Variant, StringComparison.OrdinalIgnoreCase);
        var plain = also.FirstOrDefault(c => c.Variant is null);
        if (own.Template == src.Template)
            return Spawned(own) ? own : also.FirstOrDefault(Spawned) ?? (own.Variant is not null && src.Variant is null ? plain : null) ?? own;
        return also.FirstOrDefault(Spawned) ?? plain;
    }

    private static double ShareOf(PetSourceReading src, double otherwise) =>
        src.HealthMax > 0 ? Math.Clamp((double)src.Health / src.HealthMax, 0.01, 1) : otherwise;

    private void SummonInto(Op op, PetRecord p)
    {
        if (p.Life == PetLife.Downed)
        {
            Complete(op, false, "Downed: a downed pet gets a body by its revive, never a new one", p);
            return;
        }
        if (p.Body is not null)
        {
            Complete(op, false, "AlreadyOut: the pet has a body; dismiss it (or set it free) first", p);
            return;
        }
        if (BodyFor(op, p) is not var (def, creature)) return;
        if (SourceProblem(op.Target, def, creature, out var src, out _) is { } unfit)
        {
            Complete(op, false, unfit, p);
            return;
        }
        if (LevelOf(def, creature, p, op.Owner) is not (> 0 and var level))
        {
            Complete(op, false, "LevelUnavailable: the owner's level cannot be read", p);
            return;
        }
        if (_world.HoldCreature(op.Target, p.Id, out var refused) is not { } held)
        {
            Complete(op, false, refused ?? "ControlRefused", p);
            return;
        }
        op.Held = held;
        op.Level = level;
        op.Share = op.KeepHealth ? ShareOf(src, p.HealthFraction) : Math.Max(p.HealthFraction, 1e-9);
        op.Since = _world.Now;
        op.Phase = 3;
        p.Snapshot = def;
        Mutate(p, op.OperationId, PetChangeCause.Request, s => s.Transition = PetTransition.Spawning, c => new PetTransitionChangedEvent(c));
        TakeForSummon(op, p);
    }

    // phase 3: the held creature, until the broker has it
    private void TakeForSummon(Op op, PetRecord p)
    {
        var held = op.Held!;
        var poll = _world.PollHeld(held, op.Since, out var why);
        if (poll == PetBodyPoll.Pending) return;
        var def = p.Snapshot!;
        var creature = PetCreatures.Resolve(def.Creature, out var unknown);
        var real = creature;
        if (poll == PetBodyPoll.Ready)
        {
            var unfit = unknown;
            if (creature is not null) unfit = SourceProblem(held.Creature, def, creature, out _, out real!);
            if (unfit is not null) (poll, why) = (PetBodyPoll.Failed, unfit);
        }
        if (poll == PetBodyPoll.Failed)
        {
            EndStaging(op, p, why ?? "BodyNotReady", PetChangeCause.Request);
            return;
        }
        var body = Take(held, RequestFor(op, p, def, creature!, real!, op.Level, op.Share), real!, out var refused);
        op.Held = null;   // it is the body now, or was let go (a throw keeps it: the end of the request lets it go)
        if (body is null)
        {
            EndStaging(op, p, refused ?? "BodyRefused", PetChangeCause.Request);
            return;
        }
        op.Body = body;
        op.Since = _world.Now;
        op.Phase = 1;
        AdvanceSummon(op, p);
    }

    // the pet's level stays the pet's; a body that cannot have it gets its creature's highest
    private static PetBodyRequest RequestFor(Op op, PetRecord p, PetDefinition def, PetCreatureInfo own, PetCreatureInfo real, int level, double share) => new()
    {
        Pet = p.Id, Owner = p.Owner, OwnerSession = op.Owner.Session, Definition = def, Creature = real, AsItIs = !ReferenceEquals(real, own),
        Position = op.Owner.Position, Level = real.LevelMax > 0 ? Math.Min(level, real.LevelMax) : level, HealthFraction = share, MaxHealth = p.OwnMaxHealth,
    };

    private PetBody? Take(PetHeld held, PetBodyRequest request, PetCreatureInfo real, out string? reason)
    {
        var body = _world.TakeBody(held, request, out reason);
        if (body is not null) body.Creature = real;
        return body;
    }

    // ---- set free: the other way round ----

    // the pet's body lives on as a creature and the record is released, in one step: there is no moment with two or none
    private void SetFree(Op op, PetRecord p)
    {
        if (p.Life == PetLife.Downed)
        {
            Complete(op, false, "Downed: a downed pet has no body to set free (release it)", p);
            return;
        }
        if (p.Body is not { } body)
        {
            Complete(op, false, "NotSummoned: the pet has no body to set free (summon it first, or release it)", p);
            return;
        }
        if (DownedNow(p, out var downed))
        {
            BeginDown(p, downed);
            Complete(op, false, "BodyDowned: the pet went down; it is not set free", p);
            return;
        }
        ReadInto(p);
        if (!_world.TurnLoose(body, out var why))
        {
            Complete(op, false, why ?? "ControlRefused: the body could not be let go", p);
            return;
        }
        CancelChannel(p, PetChangeCause.Request);
        Mutate(p, op.OperationId, PetChangeCause.Request, s =>
        {
            s.Body = null;
            s.Life = PetLife.Released;
            s.Presence = PetPresence.Absent;
            s.Transition = PetTransition.None;
            s.WantsSummoned = false;
            s.Target = EntityRef.None;
            s.Snapshot = null;
            DropSession(s);
        }, c => new PetReleasedEvent(c) { FreedBody = body.Entity });
        Complete(op, true, null, p);
    }

    // ---- adopt, keeping the creature's body ----

    private void AdoptInBody(Op op, PetDefinition def, PetCreatureInfo creature, PetOwner owner, PetSourceReading src, PetAdoptOptions options)
    {
        if (!_world.CanMakeBodies(out var off))
        {
            Complete(op, false, off, null);
            return;
        }
        if (NewRecord(op, def, owner) is not { } pending) return;
        if (LevelOf(def, creature, pending, owner) is not (> 0 and var level))
        {
            Complete(op, false, "LevelUnavailable: the owner's level cannot be read", null);
            return;
        }
        pending.Level = level;
        if (options.KeepHealth && src.HealthMax > 0) (pending.HealthFraction, pending.LastHealthMax) = (ShareOf(src, 1), src.HealthMax);
        if (Full(def, op.OwnerKey) is { } full)
        {
            Complete(op, false, full, null);
            return;
        }
        if (_world.HoldCreature(op.Target, pending.Id, out var refused) is not { } held)
        {
            Complete(op, false, refused ?? "ControlRefused", null);
            return;
        }
        op.Owner = owner;
        op.Held = held;
        op.Level = pending.Level;
        op.Share = pending.HealthFraction;
        op.Since = _world.Now;
        op.Phase = 3;
        _taking.Add(new Taking { Op = op, Pending = pending, Definition = def, Creature = creature });
        AdvanceTaking();
    }

    private void AdvanceTaking()
    {
        for (var i = _taking.Count - 1; i >= 0; i--)
        {
            var t = _taking[i];
            try { AdvanceTake(t); }
            catch (Exception e)
            {
                PetsRuntime.Log(LogLevel.Error, $"Kiln.Pets: taking creature {t.Op.Target.Id} for a pet threw: {e}");
                EndTaking(t, $"Failed: Kiln.Pets could not run the request ({e.GetType().Name}: {e.Message})");
            }
        }
    }

    private void AdvanceTake(Taking t)
    {
        var op = t.Op;
        if (_world.OnlineOwner(op.OwnerKey) is not { } owner || owner.Session != op.Owner.Session)
        {
            EndTaking(t, "OwnerLeft: the owner left the world");
            return;
        }
        if (PetsRuntime.Definition(t.Definition.Id) is null)
        {
            EndTaking(t, "DefinitionUnloaded: the mod that defined the pet unloaded");
            return;
        }
        if (op.Body is null)
        {
            var poll = _world.PollHeld(op.Held!, op.Since, out var why);
            if (poll == PetBodyPoll.Pending) return;
            var real = t.Creature;
            if (poll == PetBodyPoll.Ready && SourceProblem(op.Target, t.Definition, t.Creature, out _, out real) is { } unfit) (poll, why) = (PetBodyPoll.Failed, unfit);
            if (poll == PetBodyPoll.Failed)
            {
                EndTaking(t, why ?? "BodyNotReady");
                return;
            }
            op.Body = Take(op.Held!, RequestFor(op, t.Pending, t.Definition, t.Creature, real, op.Level, op.Share), real, out var refused);
            op.Held = null;
            if (op.Body is null)
            {
                EndTaking(t, refused ?? "BodyRefused");
                return;
            }
            op.Since = _world.Now;
        }
        var ready = _world.Poll(op.Body, op.Since, out var failed);
        if (ready == PetBodyPoll.Pending) return;
        if (ready == PetBodyPoll.Ready && !_world.Activate(op.Body, out failed)) ready = PetBodyPoll.Failed;
        if (ready == PetBodyPoll.Failed)
        {
            EndTaking(t, failed ?? "BodyNotReady");
            return;
        }
        // the body is live: the record is made now (and what a character may keep looked at again: others came meanwhile)
        if (NewRecord(op, t.Definition, owner) is not { } p)
        {
            EndTaking(t, null);   // NewRecord answered
            return;
        }
        (p.Id, p.Level, p.HealthFraction, p.LastHealthMax) = (t.Pending.Id, t.Pending.Level, t.Pending.HealthFraction, t.Pending.LastHealthMax);
        _taking.Remove(t);
        var before = p.View(_epoch);
        AddRecord(p);
        Mutate(p, op.OperationId, PetChangeCause.Request, _ => { }, before, c => new PetGrantedEvent(c));
        p.Snapshot = t.Definition;
        GoLive(op, p, op.Body);
    }

    // the request ends without a pet: the creature is let go as it was
    private void EndTaking(Taking t, string? reason)
    {
        _taking.Remove(t);
        LetCreatureGo(t.Op);
        Complete(t.Op, false, reason, null);
    }

    private void LetCreatureGo(Op op)
    {
        if (op.Held is { } held)
        {
            op.Held = null;
            try { _world.FreeCreature(held); }
            catch (Exception e) { Threw(0, $"letting creature {held.Creature.Id} go", e); }
        }
        if (op.Body is { Taken: true } body)
        {
            op.Body = null;
            RetireLeft(body, PetChangeCause.Request, lost: false);
        }
    }

    // a taken creature that never became a pet's body is turned loose again, not destroyed; false: it has to be retired
    private bool Loosed(PetBody body)
    {
        if (!body.Taken) return false;
        try { return _world.TurnLoose(body, out _); }
        catch (Exception e)
        {
            Threw(body.Generation, $"letting body {body} go", e);
            return false;
        }
    }
}
