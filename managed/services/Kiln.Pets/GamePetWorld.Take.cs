// SPDX-License-Identifier: MIT
// A creature of the world as a pet's body, and back (since 0.2.0-dev.33.28). Taking: the broker's preparation lease holds it
// (its AI and steering off), then the guard's row, the players' side and the pet's level, as a spawned body gets them.
// Letting it go: the guard's row is dropped first (refused while it is going down), then the leases end without a
// quarantine, so the game's AI has it again, on its former side.
namespace Kiln;

internal sealed partial class GamePetWorld
{
    private readonly Dictionary<uint, PetHeld> _held = [];

    public PetHeld? HoldCreature(EntityRef creature, PetId pet, out string? reason)
    {
        if (!CanMakeBodies(out var off))
        {
            reason = off;
            return null;
        }
        if (_held.TryGetValue(creature.Id.Value, out var other) && other.WorldEpoch == WorldEpoch)
        {
            reason = "Busy: the creature is being taken already";
            return null;
        }
        if (WhyKept(creature.Id) is { } kept)
        {
            reason = kept;
            return null;
        }
        if (PetControl.Prepare(creature, out reason, pet) is not { } control) return null;
        var held = new PetHeld(creature, WorldEpoch) { Tag = control };
        _held[creature.Id.Value] = held;
        return held;
    }

    // a body of a pet must be one the world would not bring back beside it, nor take away by itself
    private static string? WhyKept(EntityId e)
    {
        try
        {
            if (!World.Has(e, "DoNotSave"))
                return "CreatureSaved: the game saves this creature with the world, so it would be back after a restart beside the pet";
            var info = Spawn.Inspect(e);
            return WhoRemoves(new CreatureTies
            {
                // null: the game made it. Kiln's list is searched only for what is on it
                Tag = info is { IsTracked: true } ? Spawn.Tracked.FirstOrDefault(t => t.Serial == info.Serial)?.Tag ?? "" : null,
                LifeTime = World.Has(e, "LifeTime"),
                DespawnLink = World.TryRead<uint>(e, "DespawnLink", out var parent) && !new EntityId(parent).IsNone,
                ConditionalDespawn = World.Has(e, "ConditionalDespawn"),
                LogicSpawner = World.TryRead<ulong>(e, "SpawnedByLogicSystem", out var logic) && logic != 0,
                Parent = info is { Parent.IsNone: false } && Spawn.Exists(info.Parent),
            });
        }
        catch (Exception x) when (x is NotSupportedException or InvalidOperationException)
        {
            return $"ControlUnavailable: the creature cannot be read ({x.Message})";
        }
    }

    /// <summary>What ties a creature to something that takes it away again.</summary>
    internal readonly record struct CreatureTies
    {
        /// <summary>The tag a mod or a Kiln service spawned it with; null: the game made it.</summary>
        public string? Tag { get; init; }
        public bool LifeTime { get; init; }
        public bool DespawnLink { get; init; }
        public bool ConditionalDespawn { get; init; }
        /// <summary>One of the game's logic systems made it (a boss arena, a wave, a quest).</summary>
        public bool LogicSpawner { get; init; }
        /// <summary>It belongs to an entity that is in the world.</summary>
        public bool Parent { get; init; }
    }

    internal static string? WhoRemoves(in CreatureTies c)
    {
        // the game ends these two whoever spawned it
        if (c.LifeTime) return "CreatureLinked: the game removes this creature by itself (its life time)";
        if (c.DespawnLink) return "CreatureLinked: the game removes this creature with the one it belongs to";
        if (c.Tag is { } tag)
        {
            // Kiln's own: the creatures of a quest's step ("quest:<mod>:<quest>.<step>"; a one-off spawn action's
            // "quest:<mod>" stay), and a creature block's summons, which go with their summoner or their time
            if (tag.StartsWith("quest:", StringComparison.Ordinal) && tag.IndexOf(':', 6) > 0)
                return "CreatureLinked: a quest made this creature and removes it with its step";
            if (tag.StartsWith("blocks:", StringComparison.Ordinal) && tag.EndsWith(":summon", StringComparison.Ordinal))
                return "CreatureLinked: another creature summoned this one and it goes with its summoner";
            return null;   // a mod's own: nothing of the game's holds it
        }
        return c.ConditionalDespawn || c.LogicSpawner || c.Parent ? "CreatureLinked: the game's spawner made this creature and removes it" : null;
    }

    public PetBodyPoll PollHeld(PetHeld held, double since, out string? reason)
    {
        reason = null;
        var control = (PetControl)held.Tag!;
        try
        {
            if (held.WorldEpoch != WorldEpoch || !Spawn.Exists(held.Creature.Id))
            {
                reason = "SourceGone: the creature is not there";
                return PetBodyPoll.Failed;
            }
            var s = CreatureControl.Inspect(control.Base);
            if (s is null || s.IsTerminal)
            {
                reason = $"ControlFailed: {s?.Reason ?? "the lease expired"}";
                return PetBodyPoll.Failed;
            }
            if (s.State == ControlLeaseState.Preempted)
            {
                reason = "ControlRefused: another lease holds the creature (a rider, a flight)";
                return PetBodyPoll.Failed;
            }
            if (CreatureControl.CanDriveNow(control.Base)) return PetBodyPoll.Ready;
        }
        catch (Exception x) when (x is NotSupportedException or InvalidOperationException)
        {
            reason = $"ControlUnavailable: {x.Message}";
            return PetBodyPoll.Failed;
        }
        if (Now - since < 5) return PetBodyPoll.Pending;
        reason = "BodyNotReady: the creature was not ready within 5 s (no player near it?)";
        return PetBodyPoll.Failed;
    }

    public void FreeCreature(PetHeld held)
    {
        _held.Remove(held.Creature.Id.Value);
        if (held.WorldEpoch == WorldEpoch) ((PetControl)held.Tag!).Release();
    }

    public PetBody? TakeBody(PetHeld held, PetBodyRequest request, out string? reason)
    {
        var control = (PetControl)held.Tag!;
        var e = held.Creature.Id;
        if (PetsRuntime.DefiningMod(request.Definition.Id) is not { } definer)
        {
            FreeCreature(held);
            reason = $"BodyRefused: no loaded mod defines {request.Definition.Id}";
            return null;
        }
        _held.Remove(e.Value);
        var tag = new BodyTag { HealthFraction = request.HealthFraction, Request = request, Control = control };
        var body = new PetBody(held.Creature, WorldEpoch, ++_generations) { Taken = true, Tag = tag };
        // the guard's row first: a refusal leaves the creature as it was
        if (!NativeBind(body, request, control.Key, out reason))
        {
            control.Release();
            return null;
        }
        try
        {
            PetsRuntime.As(definer, () =>
            {
                var c = Creatures.Of(e);
                tag.FormerFaction = c.Faction;
                int? level = null;   // wildlife has no level
                try { level = c.Level; }
                catch (NotSupportedException) { }
                var resize = !request.AsItIs && Math.Abs(request.Definition.Level.Scale - 1) > 1e-6;
                var scale = resize ? c.Scale : (float?)null;
                // a creature spawned as that block has its changes already; one the definition also takes stays as it is
                if (!request.AsItIs && request.Creature.Variant is { } variant && !string.Equals(CreatureVariants.Of(e)?.Id, variant, StringComparison.OrdinalIgnoreCase))
                {
                    CreatureVariants.Apply(e, variant);
                    scale ??= c.Scale;
                }
                c.Faction = Faction.PlayerAlly;
                if (level is not null)
                {
                    c.Level = request.Level;
                    tag.FormerLevel = level;
                }
                tag.FormerScale = scale;   // before the change: a throw on the way gives it back too
                if (resize) c.Scale = (float)request.Definition.Level.Scale;
            });
        }
        catch (Exception x)   // whatever it was: the creature is not left half a pet
        {
            TurnLoose(body, out _);
            reason = $"BodyRefused: it could not be made a pet's body ({x.Message})";
            return null;
        }
        CreatureVariants.ForgetDespawn(e);   // the mod that spawned it may unload: the pet stays
        _live[body.Generation] = body;
        PetsRuntime.BodyMade(e);
        return body;
    }

    public bool TurnLoose(PetBody body, out string? reason)
    {
        var tag = Tag(body);
        var e = body.Entity.Id;
        try
        {
            if (body.WorldEpoch != WorldEpoch || !Spawn.Exists(e))
            {
                reason = "BodyGone: the pet's body is gone";
                return false;
            }
            if (tag.Control is { } held && held.Effective == ControlRole.Ridden)
            {
                reason = "ControlRefused: somebody rides it";
                return false;
            }
        }
        catch (Exception x) when (x is NotSupportedException or InvalidOperationException)
        {
            reason = $"ControlUnavailable: {x.Message}";
            return false;
        }
        // the guard's row first (it keeps one that is going down): nothing else changes while it stays
        if (!NativeLoose(body, out reason)) return false;
        if (tag.BrainStarted)
        {
            tag.BrainStarted = false;
            try { PetsRuntime.Brains?.Stop(e); }
            catch (Exception x) when (x is InvalidOperationException or ArgumentException or NotSupportedException)
            {
                PetsRuntime.Log(LogLevel.Warn, $"Kiln.Pets: body {body}: its brain did not stop cleanly: {x.Message}");
            }
        }
        tag.Control?.Release();
        tag.Control = null;
        HoldMax(body, 0, out _);   // the pet's own number stays with the pet
        try
        {
            PetsRuntime.As(PetsRuntime.DefiningMod(tag.Request.Definition.Id), () =>
            {
                var c = Creatures.Of(e);
                if (tag.FormerFaction is { } side) c.Faction = side;
                if (tag.FormerLevel is { } level) c.Level = level;
                if (tag.FormerScale is { } scale) c.Scale = scale;
            });
        }
        catch (Exception x) when (x is NotSupportedException or InvalidOperationException or ArgumentException or KeyNotFoundException)
        {
            PetsRuntime.Log(LogLevel.Warn, $"Kiln.Pets: body {body}: what it was before could not be given back: {x.Message}");
        }
        _live.Remove(body.Generation);
        PetsRuntime.BodyGone(e);
        return true;
    }
}
