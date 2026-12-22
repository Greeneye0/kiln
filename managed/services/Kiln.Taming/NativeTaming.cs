// SPDX-License-Identifier: MIT
// The game's own taming as mechanism (docs/re/taming.md): a tameable wild animal eats a bait of its favourite template and
// is petted while it eats; each petting is one step; at its required steps the game makes it a farm animal. Kiln reads it
// (NativeTaming.Read), reports it (NativeTamingProgressEvent, NativeTamedEvent, NativeBaitEatenEvent) and lets a mod drive
// it from the server (PlaceBait: the animal's own bait; PetStep: the animal's own pet sequence, the step a player's petting
// makes). Nothing of the game's is hooked or erased: the animal keeps its own offers, and the policy (who may tame what,
// what it costs) stays the mod's. Who made a step: the game keeps no owner, but its own state names the petting player while
// the step happens (the animal's accepted offer, the player's interaction host: docs/re/taming.md 9), which the watch reads
// (taming.native_observe). A mod's creature gets the native flow's events and its outcome through NativeTaming.Hook.
using System.Buffers.Binary;

namespace Kiln;

/// <summary>Where a wild animal is in the game's taming. Since 0.2.0-dev.32.</summary>
public enum NativeTamingPhase
{
    /// <summary>Not after a bait (roaming, fleeing, idle).</summary>
    Wild = 0,
    /// <summary>Walking to a bait of its favourite food (the game's state 14).</summary>
    PursuingBait = 1,
    /// <summary>Eating it (state 15): a petting now is a step.</summary>
    EatingBait = 2,
    /// <summary>Tamed: the game made it a farm animal (IsTame).</summary>
    Tamed = 3,
    /// <summary>Dead.</summary>
    Dead = 4,
}

/// <summary>One animal's taming as the game has it now. Since 0.2.0-dev.32.</summary>
/// <param name="Creature">The animal.</param>
/// <param name="Tameable">Its template allows taming (the Wildlife template's Tameable feature).</param>
/// <param name="Progress">Steps so far (the game's byte; it never goes above <paramref name="Required"/>).</param>
/// <param name="Required">Steps to the farm transformation (its template's).</param>
/// <param name="Phase">Where it is.</param>
/// <param name="Bait">The bait it is after or eating; none otherwise.</param>
/// <param name="BaitTemplate">Its favourite bait's template (what <see cref="NativeTaming.PlaceBait"/> places); empty
/// when it has none.</param>
/// <param name="SensorRangeMeters">How far it senses a bait.</param>
/// <param name="EatDuration">How long it eats one bait (a petting must start before it is done).</param>
public sealed record NativeTamingState(EntityId Creature, bool Tameable, int Progress, int Required, NativeTamingPhase Phase, EntityId Bait,
    Guid BaitTemplate, double SensorRangeMeters, TimeSpan EatDuration)
{
    // in seconds (internal)
    internal double EatSeconds => EatDuration.TotalSeconds;

    /// <summary>The game's raw state byte (wildlife::State), for logs.</summary>
    public int RawState { get; init; }

    /// <summary>Who made the step that tamed it (the last counted step before the farm transformation): the player the
    /// game's own state named for that step while Kiln watched it (<see cref="NativeTaming.ObserveCapability"/>, docs/re/taming.md
    /// 9); null while it is not tamed, when Kiln did not watch it, or when the step had no player (a raw write, a startle
    /// back and forth), or the player a mod named for that step (<see cref="NativeTaming.PetStep(EntityId, PlayerRef)"/>, which
    /// names its player also where <c>taming.native_observe</c> is off). The game itself keeps no owner: a mod that needs one
    /// decides with this. Since 0.2.0-dev.32.</summary>
    public PlayerRef? TamedBy { get; init; }

    /// <summary>Who made its latest counted step, as <see cref="TamedBy"/> reads it; null when unknown. Since 0.2.0-dev.32.</summary>
    public PlayerRef? LastStepBy { get; init; }

    /// <summary>The animal's Kiln id: a mod's creature block (<c>my-mod:fox</c>) when it is one, else its creatures registry
    /// id (<c>game:animal_wildlife_dog_05_white_ag2</c>); null when Kiln cannot tell. Since 0.2.0-dev.32.</summary>
    public string? CreatureId { get; init; }
}

/// <summary>Why the game's taming progress of an animal changed. Since 0.2.0-dev.32.</summary>
public enum NativeTamingCause
{
    /// <summary>Progress rose: a step (a petting while it ate its bait, or <see cref="NativeTaming.PetStep(EntityId)"/>). The watch
    /// sees only the progress, so a mod's raw write of it reads the same (lab 11-27).</summary>
    Step = 0,
    /// <summary>Progress fell while the animal is wild: a startle (the world setting <c>tamingStartleRepercussion</c>:
    /// some, or all), or a mod's raw write.</summary>
    Startle = 1,
    /// <summary>Progress fell on a tamed animal.</summary>
    Other = 2,
}

/// <summary>An animal's taming progress changed in the game. Posted on the server tick when Kiln's watch sees it (every
/// 5 steps while anyone listens to the native taming events; a progress that changes and changes back between two looks
/// is not seen). Not cancelable: it already happened. Since 0.2.0-dev.32.</summary>
[ServerOnly]
public sealed class NativeTamingProgressEvent : KilnEvent
{
    internal NativeTamingProgressEvent(EntityId creature, int before, int after, int required, NativeTamingCause cause)
    {
        Creature = creature;
        Before = before;
        After = after;
        Required = required;
        Cause = cause;
    }

    /// <summary>The wild animal whose taming progress changed.</summary>
    public EntityId Creature { get; }
    /// <summary>Its progress before the change, in the game's steps.</summary>
    public int Before { get; }
    /// <summary>Its progress now, in the game's steps (<see cref="Required"/> is the number that tames it).</summary>
    public int After { get; }
    /// <summary>Steps to the farm transformation.</summary>
    public int Required { get; }
    /// <summary>Why the progress changed: a step, a startle, or something else.</summary>
    public NativeTamingCause Cause { get; }

    /// <summary>A step (<see cref="NativeTamingCause.Step"/>): the player whose petting the game counted, as its own state
    /// named them (<see cref="NativeTaming.ObserveCapability"/>), or the player a mod named in
    /// <see cref="NativeTaming.PetStep(EntityId, PlayerRef)"/>; null when unknown. Since 0.2.0-dev.32.</summary>
    public PlayerRef? By { get; internal init; }

    /// <summary>The animal's Kiln id (<see cref="NativeTamingState.CreatureId"/>). Since 0.2.0-dev.32.</summary>
    public string? CreatureId { get; internal init; }

    /// <summary>For logs.</summary>
    public override string ToString() => $"{Creature}: taming {Before} -> {After} of {Required} ({Cause})";
}

/// <summary>The game tamed an animal (it became a farm animal with IsTame). Posted on the server tick when Kiln's watch
/// sees it. Not cancelable. Who made its steps: <see cref="TamedBy"/> and <see cref="StepsBy"/> (null and empty when Kiln did
/// not see them). Since 0.2.0-dev.32.</summary>
[ServerOnly]
public sealed class NativeTamedEvent : KilnEvent
{
    internal NativeTamedEvent(EntityId creature, int steps)
    {
        Creature = creature;
        Steps = steps;
    }

    /// <summary>The animal (the same entity, now a farm animal).</summary>
    public EntityId Creature { get; }
    /// <summary>The steps it took.</summary>
    public int Steps { get; }

    /// <summary>Who made the step that tamed it (<see cref="NativeTamingState.TamedBy"/>); null when unknown. Since
    /// 0.2.0-dev.32.</summary>
    public PlayerRef? TamedBy { get; internal init; }

    /// <summary>Every player Kiln saw make a counted step of it, in the order of their first step (the steps of one
    /// world session that Kiln watched). Since 0.2.0-dev.32.</summary>
    public IReadOnlyList<PlayerRef> StepsBy { get; internal init; } = [];

    /// <summary>The animal's Kiln id (<see cref="NativeTamingState.CreatureId"/>). Since 0.2.0-dev.32.</summary>
    public string? CreatureId { get; internal init; }

    /// <summary>For logs.</summary>
    public override string ToString() => $"{Creature}: tamed after {Steps} step(s)";
}

/// <summary>What becomes of an animal the game tamed, as a mod's <see cref="NativeTamingHook"/> decides. Since
/// 0.2.0-dev.32.</summary>
public enum NativeTamedOutcome
{
    /// <summary>The game's farm animal stays as the game made it (the default).</summary>
    Keep = 0,
    /// <summary>The mod made something of its own of it (a pet record, a creature of its own): Kiln removes the farm
    /// animal's body.</summary>
    Remove = 1,
}

/// <summary>A mod's hook on the game's own taming of its creatures (<see cref="NativeTaming.Hook"/>): called on the tick
/// thread after the matching event was posted. Each callback is optional, and a hook that throws counts as the default.
/// Since 0.2.0-dev.32.</summary>
public sealed record NativeTamingHook
{
    /// <summary>A step was counted (or progress fell): the event, with who made it.</summary>
    public Action<NativeTamingProgressEvent>? Progress { get; init; }
    /// <summary>The animal finished a bait.</summary>
    public Action<NativeBaitEatenEvent>? BaitEaten { get; init; }
    /// <summary>The game tamed it: what becomes of the farm animal. Null: <see cref="NativeTamedOutcome.Keep"/>.</summary>
    public Func<NativeTamedEvent, NativeTamedOutcome>? Tamed { get; init; }
}

/// <summary>An animal finished a bait. The game marked the meal done (eaten to the end, or a step took it): a bait picked up or
/// removed mid-meal gives none, unless Kiln cannot read that mark on this build (then any bait gone counts). Not cancelable. Since 0.2.0-dev.32.</summary>
[ServerOnly]
public sealed class NativeBaitEatenEvent : KilnEvent
{
    internal NativeBaitEatenEvent(EntityId creature, EntityId bait, bool counted)
    {
        Creature = creature;
        Bait = bait;
        Counted = counted;
    }

    /// <summary>The animal.</summary>
    public EntityId Creature { get; }
    /// <summary>The bait it ate (gone now).</summary>
    public EntityId Bait { get; }
    /// <summary>True when the bait went with a step (a petting); false when it was eaten without one.</summary>
    public bool Counted { get; }

    /// <summary>For logs.</summary>
    public override string ToString() => $"{Creature}: bait {Bait} eaten ({(Counted ? "a step" : "no step")})";
}

/// <summary>The result of <see cref="NativeTaming.PetStep(EntityId)"/>. Since 0.2.0-dev.32.</summary>
/// <param name="Ok">The animal's pet sequence started while it eats its bait; the game counts the step 3.75 s in on this build
/// (lab-proven), unless the bait goes first or the animal is startled: <see cref="NativeTamingProgressEvent"/> is the step
/// itself.</param>
/// <param name="Reason">Why not, in words for a log: its first word is <see cref="Refusal"/>.</param>
public sealed record NativeStepResult(bool Ok, string? Reason) : IKilnResult
{
    /// <summary>Why not, as a value (<see cref="TamingRefusal.NotWild"/>, <see cref="TamingRefusal.NotEating"/>, ...):
    /// <see cref="TamingRefusal.None"/> when <see cref="Ok"/>.</summary>
    public TamingRefusal Refusal => RefusalWords.Of(Ok, Reason, TamingRefusal.None, TamingRefusal.Other);
}

/// <summary>
/// The game's own taming as mechanism: a wild animal eats a bait of its favourite food and is petted while it eats; each
/// petting is one step, and at its required steps the game makes it a farm animal. Kiln reads that state
/// (<see cref="Read"/>), reports it as events (<see cref="NativeTamingProgressEvent"/>, <see cref="NativeTamedEvent"/>,
/// <see cref="NativeBaitEatenEvent"/>) and lets a server mod play the animal's own pet sequence (<see cref="PetStep(EntityId, PlayerRef)"/>).
/// Nothing of the game's is hooked or replaced: the animal keeps its own offers, and who may tame what and what it costs stay
/// the mod's. Server only, tick thread. Capability <c>taming.native</c> (sigdb: the game's four taming programs and their
/// components' layouts on this build). Since 0.2.0-dev.32.
/// </summary>
/// <remarks>To make the game's taming a step of a Kiln taming, give a <see cref="TamingDefinition"/> a <see cref="NativeStep"/>:
/// Kiln then waits for the game's own count to rise (<c>NativePending</c> until it does) and takes no cost of its own for that
/// step. Use <see cref="Read"/> directly to build a HUD or a quest on the game's progress.</remarks>
/// <example><code>
/// if (NativeTaming.Available &amp;&amp; NativeTaming.Read(animal) is { Tameable: true } state)   // animal: an EntityId
///     Log.Info($"{state.Phase}: {state.Progress}/{state.Required} step(s)");
/// Events.On&lt;NativeTamedEvent&gt;(e =&gt; Log.Info($"the game tamed {e.Creature} after {e.Steps} step(s)"));
/// </code></example>
/// <seealso cref="NativeStep"/>
/// <seealso cref="Taming"/>
/// <seealso href="https://github.com/frostdev-ops/kiln/blob/main/docs/kiln/modding/taming.md">Taming: the modder's guide</seealso>
[ServerOnly]
public static class NativeTaming
{
    /// <summary>The capability of reading and driving the game's taming: <c>"taming.native"</c>. It is a sigdb feature, so it
    /// is off on a game build whose taming layouts Kiln does not know, and when <c>Kiln.Creatures</c> is unavailable.</summary>
    public const string Capability = "taming.native";

    /// <summary>The capability of <see cref="PlaceBait"/>: a bait Kiln places that the game senses. On while a server world
    /// runs here (a dedicated server, or a world this game hosts) and native taming works; waiting in the main menu or a joined game.</summary>
    public const string BaitCapability = "taming.native_bait";

    /// <summary>The capability of who made a step (<see cref="NativeTamingProgressEvent.By"/>,
    /// <see cref="NativeTamingState.TamedBy"/>): the game's own state names the petting player while the step happens
    /// (sigdb feature <c>taming.native_flow</c>; lab-proven with a bot player on this build, docs/re/taming.md 9).</summary>
    public const string ObserveCapability = "taming.native_observe";

    internal const string NoServerWorld = "no server world runs here: a bait is placed in a server world (a dedicated server, "
        + "or a world this game hosts), never from a joined game or the main menu";

    /// <summary>True when the game's taming can be read and driven here (the capability <see cref="Capability"/> is on). Any thread.</summary>
    public static bool Available => NativeTamingRuntime.Available() && NativeTamingRuntime.DynamicLayout().Why is null;

    /// <summary>The animal's taming now; null when it is no wild animal (no DynamicWildlife: a farm animal that never was
    /// wild, any other entity) or does not exist.</summary>
    /// <param name="creature">The animal's entity id.</param>
    /// <returns>Its state as the game has it now, or null.</returns>
    /// <exception cref="InvalidOperationException">Not on the tick thread.</exception>
    /// <exception cref="KilnUnavailableException">The capability <c>taming.native</c> is off.</exception>
    [TickThreadOnly]
    [RequiresCapability("taming.native")]
    public static NativeTamingState? Read(EntityId creature)
    {
        Services.RequireTickThread("NativeTaming.Read");
        NativeTamingRuntime.Require("NativeTaming.Read");
        return NativeTamingRuntime.Read(creature);
    }

    /// <summary>Places the animal's own favourite bait (its template's, as the player's bait item places it) at
    /// <paramref name="at"/>, or <paramref name="distance"/> metres in front of it. No item is taken: the cost of a bait is
    /// the mod's (<see cref="ItemCosts"/>). The bait is transient. Any player may pick it up.</summary>
    /// <param name="creature">The animal whose favourite bait is placed.</param>
    /// <param name="at">An exact position within the animal's sensor range. When omitted, Kiln finds the ground ahead: where
    /// the ray finds no voxel data there yet (<c>NotLoaded</c>, or the step's ray budget is spent), it is cast again once a
    /// step for up to a second, from where the animal is then, before the task answers none (since 1.0).</param>
    /// <param name="distance">Metres ahead, finite and nonnegative. Ignored when a position is supplied.</param>
    /// <returns>The placed entity once the live animal selects it. Selection does not guarantee pursuit or eating.
    /// Returns none if placement fails, the bait goes away, or the animal does not choose it within the observation
    /// window. Kiln logs the reason and removes only its own unclaimed pending spawn. A pickup or another animal
    /// taking the bait never costs a player an item. A selected bait stays in the game even on mod unload. A late call (code
    /// of the mod after it unloaded: from a thread, a timer or an await) places nothing and returns none (since 1.0); code Kiln
    /// runs for the mod as it unloads gets the exceptions below, then places nothing the same way (since 1.0).</returns>
    /// <exception cref="ArgumentException">The creature is no tameable wild animal with a bait.</exception>
    /// <exception cref="ArgumentOutOfRangeException">A coordinate or the distance in use is invalid.</exception>
    /// <exception cref="InvalidOperationException">Not on the tick thread.</exception>
    /// <exception cref="KilnUnavailableException">The capability <c>taming.native</c> is off.</exception>
    /// <exception cref="KilnUnavailableException">The capability <c>taming.native_bait</c> is off or waiting: no server world
    /// runs on this thread (a joined game, the main menu), or what a placement needs is off on this build or still waits.</exception>
    /// <remarks>Experimental (KILNX002). The game's bait sensor takes the nearest entity
    /// of the animal's favourite bait template in its sensor range, in view beyond a short distance and in line of sight, while
    /// it is not eating or after another bait (docs/re/taming.md 11); a thrown bait and one Kiln spawns are the same template
    /// there. Kiln counts it only when the game names it. On wherever a server world runs: a dedicated server, or a world this
    /// game hosts. Shown in a server lab (dedicated, build 27410843, a wild dog, a bot player): chosen, eaten, a petting step,
    /// a pickup, none left after a restart. Shown in a real game that hosts its world, with wild dogs: chosen, eaten, a petting
    /// step on it; one dog that had made a step then ignored five baits, cause unknown. Not tried live yet: other animals,
    /// several players, many baits.</remarks>
    [System.Diagnostics.CodeAnalysis.Experimental("KILNX002", UrlFormat = "https://github.com/frostdev-ops/kiln/blob/main/docs/kiln/modding/analyzers.md#kilnx002")]
    [TickThreadOnly]
    [RequiresCapability("taming.native")]
    [RequiresCapability("taming.native_bait")]
    public static Task<EntityId> PlaceBait(EntityId creature, WorldPosition? at = null, double distance = 2.5)
    {
        // a late call (code of the mod after it unloaded: its thread, a timer, an await) places nothing: none, before the tick
        // check, so it never throws there. The retired instance's own call (Kiln running its code as it unloads) makes the
        // checks below (0.2.0-dev.33.23's, as they read in 1.0), each throwing as there, then places nothing, logged once
        // (R6, For R6 B20, C21, rule (b): 33.23 spawned the bait)
        if (!ModContext.TryCallerOrRetired("NativeTaming.PlaceBait", out var mod)) return Task.FromResult(EntityId.None);
        Services.RequireTickThread("NativeTaming.PlaceBait");
        NativeTamingRuntime.Require("NativeTaming.PlaceBait");
        var owner = NativeBaitRuntime.Owner();
        if (!NativeTamingRuntime.BaitOn())
            throw NativeBaitRuntime.Refusal();
        if (NativeTamingRuntime.Read(creature, placement: true) is not { Tameable: true, BaitTemplate: var bait } state || bait == Guid.Empty)
            throw new ArgumentException($"{creature} is no tameable wild animal with a bait", nameof(creature));
        if (state.Phase is NativeTamingPhase.Tamed or NativeTamingPhase.Dead)
            throw new ArgumentException($"{creature} is no wild animal that takes a bait ({state.Phase})", nameof(creature));
        if (at is { } spot)
        {
            if (!double.IsFinite(spot.X) || !double.IsFinite(spot.Y) || !double.IsFinite(spot.Z))
                throw new ArgumentOutOfRangeException(nameof(at));
        }
        else if (distance < 0 || !double.IsFinite(distance)) throw new ArgumentOutOfRangeException(nameof(distance));
        if (ModContext.LateCall("NativeTaming.PlaceBait", mod)) return Task.FromResult(EntityId.None);  // the retired instance
        return NativeBaitRuntime.Place(owner, state, at, distance);
    }

    /// <summary>One step of the game's taming, made by the server: the animal plays its own synced pet sequence, the one a
    /// player's petting starts, so the game counts the step itself (its TameWildlifeEvent, 3.75 s in, consumes the bait and
    /// adds one). Nothing is written: it only plays the game's own sequence. Refused, nothing played, unless the animal is
    /// eating its bait now and below its required steps. A step costs a bait like the game's own; the step's cost to a player
    /// is the mod's.</summary>
    /// <param name="creature">The animal that is eating its bait.</param>
    /// <returns>Ok when the animal's pet sequence started; else a reason (a word first): <c>NotWild</c>, <c>NotTameable</c>,
    /// <c>Tamed</c>, <c>Complete</c> (it has its steps; the game tames it at its next step), <c>NotEating</c> (a step counts only
    /// while it eats its bait), <c>OtherPetSequence</c> (its pet interaction is not the game's standard one) or
    /// <c>SequenceRefused</c>. <see cref="NativeTamingProgressEvent"/> is the step itself.</returns>
    /// <exception cref="InvalidOperationException">Not on the tick thread.</exception>
    /// <exception cref="KilnUnavailableException">The capability <c>taming.native</c> is off.</exception>
    /// <remarks>Lab-proven on the server (dev.32 round 2, docs/re/taming.md 9.4: with a bot player, a dog eating the bait
    /// the bot threw counted the step 3.75 s later, the bait went, and the last step made it a farm animal). Experimental
    /// (KILNX002) still: what a player's game shows of it (the dog's pet animation) is not seen in a real client.</remarks>
    [System.Diagnostics.CodeAnalysis.Experimental("KILNX002", UrlFormat = "https://github.com/frostdev-ops/kiln/blob/main/docs/kiln/modding/analyzers.md#kilnx002")]
    [TickThreadOnly]
    [RequiresCapability("taming.native")]
    public static NativeStepResult PetStep(EntityId creature)
    {
        Services.RequireTickThread("NativeTaming.PetStep");
        NativeTamingRuntime.Require("NativeTaming.PetStep");
        var s = NativeTamingRuntime.Read(creature);
        if (s is null) return new NativeStepResult(false, "NotWild: no wild animal");
        if (!s.Tameable) return new NativeStepResult(false, "NotTameable: its template does not allow taming");
        if (s.Phase == NativeTamingPhase.Tamed) return new NativeStepResult(false, "Tamed: it is a farm animal already");
        if (s.Progress >= s.Required) return new NativeStepResult(false, "Complete: it has its steps; the game tames it in its next step");
        if (s.Phase != NativeTamingPhase.EatingBait) return new NativeStepResult(false, "NotEating: a step counts only while it eats its bait");
        if (!NativeTamingRuntime.HasStandardPetSequence(creature))
            return new NativeStepResult(false, "OtherPetSequence: its pet interaction is not the game's standard one Kiln knows");
        return NativeTamingRuntime.World.PlaySequence(creature, NativeTamingRuntime.AnimalPetSequence)
            ? new NativeStepResult(true, null)
            : new NativeStepResult(false, "SequenceRefused: the game did not start the pet sequence");
    }

    /// <summary><see cref="PetStep(EntityId)"/> made on behalf of <paramref name="by"/>: the step the game counts from it is
    /// <paramref name="by"/>'s (<see cref="NativeTamingProgressEvent.By"/>, and <see cref="NativeTamingState.TamedBy"/> when
    /// it tames), as a player's own petting is theirs. <paramref name="by"/> is a player in game now (the same person, by
    /// Steam id or character, the step names as they are now); one who is not (who left, or never joined) is refused
    /// (<c>OwnerOffline</c>) and nothing is played: a step is never credited to a player who is not there. Since
    /// 0.2.0-dev.32.</summary>
    /// <exception cref="ArgumentException"><paramref name="by"/> is none.</exception>
    /// <exception cref="InvalidOperationException">Not on the tick thread.</exception>
    /// <exception cref="KilnUnavailableException">The capability <c>taming.native</c> is off.</exception>
    /// <remarks>A normal API (owner 11-27): the server side is lab-proven (docs/re/taming.md 9.4). What a player's game draws
    /// of the step (the animal's pet animation) is still unseen in a real client, which is why
    /// <see cref="PetStep(EntityId)"/>, with nobody named, stays experimental (KILNX002).</remarks>
    [TickThreadOnly]
    [RequiresCapability("taming.native")]
    public static NativeStepResult PetStep(EntityId creature, PlayerRef by)
    {
        if (by.IsNone) throw new ArgumentException("no player to make the step for", nameof(by));
        Services.RequireTickThread("NativeTaming.PetStep");
        NativeTamingRuntime.Require("NativeTaming.PetStep");
        if (NativeTamingRuntime.InGame(by) is not { } who)
            return new NativeStepResult(false, $"OwnerOffline: {by} is not in game; a step is made only for a player who is there");
#pragma warning disable KILNX002
        var r = PetStep(creature);
#pragma warning restore KILNX002
        if (r.Ok) NativeTamingRuntime.Petted(creature, who);
        return r;
    }

    /// <summary>Hooks the game's own taming of <paramref name="creature"/> (a mod's creature block, <c>my-mod:fox</c>, or a
    /// creatures registry id, <c>game:animal_wildlife_dog_05_white_ag2</c>; a trailing <c>*</c> matches a prefix): Kiln
    /// calls <paramref name="hook"/> when the game counts a step of such an animal, when it finishes a bait and when the game
    /// tames it, after the event (<see cref="NativeTamingProgressEvent"/>, <see cref="NativeBaitEatenEvent"/>,
    /// <see cref="NativeTamedEvent"/>), and the hook decides what becomes of the tamed animal
    /// (<see cref="NativeTamedOutcome"/>; default: the game's farm animal stays). One hook per id: the most specific one
    /// applies (an exact id before the longest prefix). The hook goes with the returned handle or the mod's unload. A late call
    /// (code of the mod after it unloaded: from a thread, a timer or an await) hooks nothing and returns a handle that does
    /// nothing (since 1.0); code Kiln runs for the mod as it unloads gets the exceptions below, then hooks nothing the same
    /// way (since 1.0). A mod's
    /// creature runs the game's taming when its body is a tameable wild animal's (its template's Wildlife, the creatures
    /// registry's <c>tameable</c>); an enemy's body has no such program.</summary>
    /// <exception cref="ArgumentException">Not a creature id (<c>mod:name</c>, lower case), or no hook.</exception>
    /// <exception cref="InvalidOperationException">Not on the tick thread, or another mod hooks this id.</exception>
    [TickThreadOnly]
    public static IDisposable Hook(string creature, NativeTamingHook hook)
    {
        ArgumentNullException.ThrowIfNull(hook);
        ArgumentException.ThrowIfNullOrWhiteSpace(creature);
        // a late call (code of the mod after it unloaded: its thread, a timer, an await) hooks nothing and keeps nothing of the
        // mod: a handle that does nothing, before the tick check, so it never throws there. The retired instance's own call
        // (Kiln running its code as it unloads) makes 0.2.0-dev.33.23's checks (the tick, the id, an id hooked already), each
        // throwing as there, then hooks nothing, logged once (R6, For R6 B20, C21, rule (b): 33.23 hooked it for good)
        if (!ModContext.TryCallerOrRetired("NativeTaming.Hook", out var mod)) return NativeTamingRuntime.NoHook;
        Services.RequireTickThread("NativeTaming.Hook");
        if (creature != creature.ToLowerInvariant() || !creature.Contains(':') || creature.IndexOf('*') is var star && star >= 0 && star != creature.Length - 1)
            throw new ArgumentException($"\"{creature}\" is not a creature id (my-mod:fox, game:animal_wildlife_dog_*; lower case)", nameof(creature));
        if (mod is { Alive: false }) NativeTamingRuntime.CheckUnhooked(creature);
        if (ModContext.LateCall("NativeTaming.Hook", mod)) return NativeTamingRuntime.NoHook;
        return NativeTamingRuntime.AddHook(creature, hook, mod);
    }
}

/// <summary>What NativeTaming asks of the game (tests replace it).</summary>
internal interface INativeTamingWorld
{
    byte[]? ReadBytes(EntityId e, string component);
    /// <summary>A field of a template component as the entity reads it ("Wildlife.tamingSetup.necessaryTamingSteps"), as
    /// text; null when it has none. The game keeps Wildlife in the template only: no entity has a Wildlife component.</summary>
    string? TemplateField(EntityId e, string path);
    /// <summary>The entity's template (the setup cache's key); null when not known.</summary>
    Guid? TemplateOf(EntityId e);
    bool Has(EntityId e, string component);
    bool Exists(EntityId e);
    IReadOnlyList<EntityId> Find(string component);
    WorldPosition? Position(EntityId e);
    float? Yaw(EntityId e);
    /// <summary>The first ground surface below <paramref name="from"/> within <paramref name="maxDown"/> metres (Kiln.Queries'
    /// GroundBelow); null with <paramref name="why"/> when there is none or the query is off.</summary>
    WorldPosition? GroundBelow(WorldPosition from, double maxDown, out string? why);
    bool BaitReady(Guid template, out string? why);
    BaitIdentity Identity(EntityId entity);
    /// <summary>The watch's serial of the entity: <see cref="Identity"/>, or default where it cannot be read, with no exception
    /// for that (the watch reads it for every listed animal at every look).</summary>
    BaitIdentity Serial(EntityId entity)
    {
        try { return Identity(entity); }
        catch (Exception x) when (x is InvalidOperationException or NotSupportedException or ArgumentException) { return default; }
    }
    EntityRef SpawnBait(Guid template, WorldPosition at, out string? why);
    void PublishBait(EntityRef bait, Guid template, WorldPosition at);
    bool BaitAlive(EntityRef bait);
    bool DestroyBait(EntityRef bait);
    bool PlaySequence(EntityId e, Guid sequence);
    /// <summary>Seconds of the game's world clock (Kiln.Taming's own: the attribution window).</summary>
    double Now { get; }
    /// <summary>The players in game: their entity and who they are.</summary>
    IReadOnlyList<(EntityId Entity, PlayerRef Player)> PlayersInGame();
    /// <summary>The entity's Kiln creature id (a creature block's variant, else its creatures registry id); null when unknown.</summary>
    string? CreatureIdOf(EntityId e);
    bool Destroy(EntityId e);
}

internal sealed class GameNativeTamingWorld : INativeTamingWorld
{
    public byte[]? ReadBytes(EntityId e, string component) => Kiln.World.ReadBytes(e, component);

    public string? TemplateField(EntityId e, string path)
    {
        try { return Creatures.Available ? Creatures.Of(e).Ai.Get(path) : null; }
        catch (Exception x) when (x is ArgumentException or NotSupportedException or InvalidOperationException) { return null; }
    }

    public Guid? TemplateOf(EntityId e) => Spawn.Inspect(e)?.Template;
    public bool Has(EntityId e, string component) => Kiln.World.Has(e, component);
    public bool Exists(EntityId e) => Kiln.World.Exists(e);
    public IReadOnlyList<EntityId> Find(string component) => Kiln.World.Find(component);
    public WorldPosition? Position(EntityId e) => Kiln.World.Position(e);
    public float? Yaw(EntityId e) => Kiln.World.Transform(e) is { } t ? (float)t.YawDegrees : null;
    public WorldPosition? GroundBelow(WorldPosition from, double maxDown, out string? why)
    {
        try
        {
            var r = Queries.GroundBelow(from, maxDown);
            why = r is { Ok: true, Hit: not null } ? null : r.Reason ?? $"no ground within {maxDown:0.#} m below";
            return r is { Ok: true, Hit: { } h } ? h.Position : null;
        }
        catch (Exception x) when (x is KilnUnavailableException or InvalidOperationException or ArgumentException or NotSupportedException)
        {
            why = x.Message;
            return null;
        }
    }

    private ulong _reader;
    private long _readerBinding;

    // Without the lifetime ledger the engine field can be a parent id. It cannot distinguish reuse.
    private static bool CanIdentify => Capabilities.Is("world.entity_incarnation") && Capabilities.Is(WorldConcurrent.Capability);

    public bool BaitReady(Guid template, out string? why)
    {
        why = GameSystems.InHookCallback ? "called in a GameSystems.Hook callback, mid-step: post it with Scheduler.Post" : NativeBaitRuntime.NotReady();
        // the session's needs as they are now (NativeBaitRuntime.Needs: kiln.spawn's world, the entity serials, the identity
        // reads), the first one off named, never one sentence for all: the row can still say on in a world's first steps
        if (why is not null) return false;
        if (!Reader()) return false;
        why = $"no FoodBait component on favourite template {template}";
        if (!Content.GameDataAvailable || Content.Templates.Get(template) is not { } entry || entry.Guid != template ||
            entry.GetJson("FoodBait") is not System.Text.Json.Nodes.JsonObject marker || marker["absent"] is not null) return false;
        why = null;
        return true;
    }

    // Service ticks and retirement have no active calling mod to own WorldConcurrent.Open: Kiln.Taming's own reader, one per
    // capability binding (PlaceBait's checks and the watch's serials).
    private bool Reader()
    {
        var binding = Capabilities.CurrentBinding.Epoch;
        if (_reader != 0 && _readerBinding == binding) return true;
        _reader = Backend.Current.OwnerCreate("kiln.taming.bait");
        if (_reader == 0) return false;
        _readerBinding = binding;
        return true;
    }

    // Untracked spawns can share a SpawnTime in one step. Reopen on the server and compare the native
    // generation and session as well, including across a public callback or a retry after an unload.
    // The watch's serial of an animal is this identity too (NativeTamingRuntime.SerialOf).
    public BaitIdentity Identity(EntityId entity)
    {
        if (!CanIdentify || !Reader())
            throw new InvalidOperationException("server entity lifetime unavailable");
        var read = WorldConcurrent.OpenForService(_reader, entity);
        if (read.Status == ReadStatus.Absent) return default;
        if (!read.IsOk || read.Value.IsNone || read.Value.Id != entity || read.Value.Session == 0)
            throw new InvalidOperationException($"cannot identify {entity} ({read.Status})");
        return new(entity, read.Value.Session, read.Value.Generation);
    }

    // Identity's read without its throw: where the row is off or the read fails, an exception for every listed animal at every
    // look would allocate and unwind there
    public BaitIdentity Serial(EntityId entity)
    {
        if (!CanIdentify || !Reader()) return default;
        var read = WorldConcurrent.OpenForService(_reader, entity);
        return read.IsOk && !read.Value.IsNone && read.Value.Id == entity && read.Value.Session != 0
            ? new(entity, read.Value.Session, read.Value.Generation) : default;
    }

    public EntityRef SpawnBait(Guid template, WorldPosition at, out string? why)
    {
        // DoNotSave and NoTrack. Stamp before the normal spawn notification can run another mod.
        var r = Spawn.TrySpawnOwnedTransient(template, at);
        why = r.Ok ? null : r.Reason ?? "the engine refused the spawn";
        return r.Ok ? r.Entity : EntityRef.None;
    }

    public void PublishBait(EntityRef bait, Guid template, WorldPosition at) => Spawn.PublishOwnedSpawn(bait, template, at);
    public bool BaitAlive(EntityRef bait) => bait.HasSerial && bait.IsAlive;
    public bool DestroyBait(EntityRef bait) => Spawn.DestroyIfAlive(bait);

    public bool PlaySequence(EntityId e, Guid sequence) => Abilities.PlaySequence(e, sequence, abortCurrent: false);
    public double Now => GameTamingWorld.Clock;

    public IReadOnlyList<(EntityId Entity, PlayerRef Player)> PlayersInGame()
    {
        try
        {
            var list = new List<(EntityId, PlayerRef)>();
            foreach (var p in Players.All)
                if (p.InGame && !p.Entity.IsNone) list.Add((p.Entity, PlayerRef.Of(p.Entity)));
            return list;
        }
        catch (Exception e) when (e is NotSupportedException or KilnUnavailableException) { return []; }
    }

    public string? CreatureIdOf(EntityId e)
    {
        try
        {
            // a mod's creature block: its creatures are its kiln.creatures variant, named <mod>:<name>
            if (CreatureVariants.Of(e)?.Id is { } v && v.Contains(':')) return v.ToLowerInvariant();
            if (Spawn.Inspect(e)?.Template is not { } t || !Creatures.Available) return null;
            var tpl = Creatures.Template(t);
            return TamingCreatureIds.IdOf(t, tpl?.Name, Creatures.Templates.Select(x => (x.Id, x.Name)));
        }
        catch (Exception x) when (x is NotSupportedException or InvalidOperationException or ArgumentException or KilnUnavailableException) { return null; }
    }

    public bool Destroy(EntityId e) => Spawn.Destroy(e);
}

/// <summary>The layouts, the reads and the watch behind NativeTaming.</summary>
internal static class NativeTamingRuntime
{
    // DynamicWildlife's size and the fields this reader uses come from the running build's reflection once.
    // Live bytes must match that size. The taming setup is the Wildlife template's (no entity has a Wildlife
    // component: lab 11-27), read by its reflection paths through kiln.creatures and kept per template.
    private static readonly ReflectedShape DynamicShape = new("keen::ecs::DynamicWildlife",
        ("state", sizeof(byte)), ("foodBaitEntityId.id", sizeof(uint)), ("tamingProgress", sizeof(byte)));
    internal static Func<ReflectedShape.Layout> DynamicLayout = DynamicShape.Get;
    internal static int DynamicSize => Need(DynamicLayout(), NativeTaming.Capability).Size;
    internal static int State => Need(DynamicLayout(), NativeTaming.Capability).Offsets[0];
    internal static int Bait => Need(DynamicLayout(), NativeTaming.Capability).Offsets[1];
    internal static int Progress => Need(DynamicLayout(), NativeTaming.Capability).Offsets[2];

    private static ReflectedShape.Layout Need(ReflectedShape.Layout layout, string capability) =>
        layout.Why is { } why ? throw new KilnUnavailableException(capability, why) : layout;
    internal const byte StateDead = 12, StatePursue = 14, StateEat = 15;
    /// <summary>The player's pet interaction every tameable animal of this build has (Interaction_Pet_Wildlife_Taming).</summary>
    internal static readonly Guid PlayerPetSequence = Guid.Parse("2e70d813-b80a-41e5-a6a2-b3ba526ebe8e");
    /// <summary>The animal's side of it (Enemy_Wildlife_Pet_Taming), whose TameWildlifeEvent the game counts.</summary>
    internal static readonly Guid AnimalPetSequence = Guid.Parse("09ad9f39-f2b6-4051-8618-f444961bf6c1");

    internal static INativeTamingWorld World = new GameNativeTamingWorld();
    internal static Func<bool> Available = () => Capabilities.Is(NativeTaming.Capability);
    // PlaceBait's switch: taming.native_bait, and a server world on this thread now (NativeBaitRuntime.On)
    internal static Func<bool> BaitOn = NativeBaitRuntime.On;
    internal static Action<KilnEvent> Sink = ev => Events.Post(ev);

    internal static void Require(string api)
    {
        if (!Available()) throw new KilnUnavailableException(NativeTaming.Capability, $"{api}: {Capabilities.Why(NativeTaming.Capability)}");
        _ = Need(DynamicLayout(), NativeTaming.Capability);
    }

    /// <summary>A Wildlife template's taming setup (its steps are read again at every read: the creatures registry's
    /// tamingSteps is live).</summary>
    internal sealed record Setup(bool Tameable, int Steps, Guid Bait, double SensorMeters, double EatSeconds, Guid PetSequence);

    internal const string StepsPath = "Wildlife.tamingSetup.necessaryTamingSteps";

    private static readonly Dictionary<Guid, Setup> Setups = new();

    /// <summary>The animal's taming setup (its template's, read once per template); null when it has none.</summary>
    internal static Setup? SetupOf(EntityId e)
    {
        var tpl = World.TemplateOf(e);
        if (tpl is { } t && Setups.TryGetValue(t, out var known)) return known;
        var setup = CurrentSetup(e);
        if (tpl is { } key && setup is not null) Setups[key] = setup;
        return setup;
    }

    // Ai.Get returns the entity's private override ahead of the shared template. Never populate or
    // consult the per-template watch cache for a placement decision.
    private static Setup? CurrentSetup(EntityId e)
    {
        var features = World.TemplateField(e, "Wildlife.enabledFeatures");
        if (features is null) return null;
        return new Setup(
            features.Split('|', StringSplitOptions.TrimEntries).Contains("Tameable"),
            (int)(Number(World.TemplateField(e, StepsPath)) ?? 0),
            GuidIn(World.TemplateField(e, "Wildlife.tamingSetup.favoriteFood")),
            Number(World.TemplateField(e, "Wildlife.tamingSetup.foodBaitSensorRange")) ?? 0,
            Number(World.TemplateField(e, "Wildlife.tamingSetup.foodBaitEatMaxDuration")) ?? 0,
            GuidIn(World.TemplateField(e, "Wildlife.tamingPetInteractionSequence")));
    }

    internal static double? Number(string? text) =>
        double.TryParse(text?.Trim(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var d) ? d : null;

    internal static Guid GuidIn(string? text) => Guid.TryParse(text?.Trim(), out var g) ? g : Guid.Empty;

    internal static NativeTamingState? Read(EntityId creature, bool placement = false) => Read(creature, placement, null);

    // serial: the animal's serial the watch read for this look (SerialOf); null: read it here when the watch has a serial
    // of the id to check
    private static NativeTamingState? Read(EntityId creature, bool placement, BaitIdentity? serial)
    {
        if (creature.IsNone) return null;
        SameWorld();
        var d = World.ReadBytes(creature, "DynamicWildlife");
        if (d is null || d.Length != DynamicSize) return null;   // another build's layout (shorter or longer): refused, never misread
        if ((placement ? CurrentSetup(creature) : SetupOf(creature)) is not { } setup) return null;
        // the steps as the template has them now (a registry edit of creatures.tamingSteps reaches every animal at once);
        // the rest of the setup is the cached first read
        var steps = placement ? setup.Steps : (int)(Number(World.TemplateField(creature, StepsPath)) ?? setup.Steps);
        var tame = World.Has(creature, "IsTame");
        var state = d[State];
        var phase = tame ? NativeTamingPhase.Tamed : state switch
        {
            StateDead => NativeTamingPhase.Dead,
            StatePursue => NativeTamingPhase.PursuingBait,
            StateEat => NativeTamingPhase.EatingBait,
            _ => NativeTamingPhase.Wild,
        };
        var bait = BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(Bait));
        var seen = Watching(creature, serial);
        return new NativeTamingState(creature, setup.Tameable, d[Progress], steps, phase, new EntityId(bait), setup.Bait, setup.SensorMeters, Seconds.Of(setup.EatSeconds))
        {
            RawState = state,
            LastStepBy = seen?.LastBy,
            TamedBy = tame ? seen?.TamedBy : null,
            CreatureId = placement ? null : seen?.CreatureId ?? World.CreatureIdOf(creature),
        };
    }

    internal static bool HasStandardPetSequence(EntityId creature) => SetupOf(creature)?.PetSequence == PlayerPetSequence;

    // ---- the watch: every 5 steps while anyone listens; the wild animals list again every 50 ----
    private sealed class Seen
    {
        public int Progress, Required;
        public bool Tame, Eating;
        public EntityId Bait;
        public string? CreatureId;
        // who is petting it now (the game's own state, or a mod's PetStep for a player), and when Kiln saw it
        public PlayerRef? Petter;
        public double PetterAt = double.NegativeInfinity;
        public long AcceptTime;
        public bool AcceptKnown;   // AcceptTime is a baseline Kiln read (an acceptance before it is no petting of now)
        public PlayerRef? LastBy, TamedBy;
        public readonly List<PlayerRef> StepsBy = new();
        // which animal under the id this is: its serial (SerialOf) when the watch first read one; default while it has none
        public BaitIdentity Serial;
    }

    // ---- which animal an id is: its serial ----
    // The game reuses an entity id once its entity is gone. The watch keeps what it saw of an id between two looks (5 steps;
    // the wild animals are listed again every 50) and through a time nobody listens, so a new animal under a gone one's id
    // must never be read against the gone one (its progress, bait, petter, tame: a false step or tame, a hook's Remove of the
    // wrong animal, a stale TamedBy). The serial is kiln.world's incarnation of the id with its world session
    // (world.entity_incarnation, the identity PlaceBait checks: GameNativeTamingWorld.Identity): another serial under the same
    // id is another animal. A serial Kiln cannot read (the row off, no reader, the ledger busy, an id born before the ledger
    // or one it forgot: generation 0) checks nothing, and the watch reads as before 1.0; it never drops an event for that.

    /// <summary>The animal's serial now; default when it cannot be read, or when Kiln's read itself faults.</summary>
    internal static BaitIdentity SerialOf(EntityId e)
    {
        try
        {
            var id = World.Serial(e);
            return id.Id == e && Known(id) ? id : default;
        }
        catch (Exception x) when (x is InvalidOperationException or NotSupportedException or ArgumentException) { return default; }
    }

    private static bool Known(BaitIdentity id) => id.Generation != 0 && id.Session != 0;

    // two serials that name two animals: both read, and not the same
    private static bool Other(BaitIdentity was, BaitIdentity now) => Known(was) && Known(now) && was != now;

    // what the watch saw of this very animal: null when it saw nothing of the id, or what it saw was another animal's (the
    // id's serial changed since). now: the serial of this look, null to read it (only when there is a serial to check)
    private static Seen? Watching(EntityId e, BaitIdentity? now = null)
    {
        if (!Watched.TryGetValue(e, out var seen)) return null;
        if (!Known(seen.Serial)) return seen;
        return Other(seen.Serial, now ?? SerialOf(e)) ? null : seen;
    }

    /// <summary>A step counts for the petter Kiln saw within this many seconds before it (the game counts a petting 3.75 s
    /// after it starts, while the animal eats).</summary>
    internal const double AttributionSeconds = 10;

    // the layouts the observation reads (sigdb taming.native_flow, this build's reflection: docs/re/taming.md 9)
    private static readonly ReflectedShape ActorShape = new("keen::ecs::Actor",
        ("currentAction.triggerContext.interactionHostId.value", sizeof(ulong)),
        ("currentAction.triggerContext.interactionHostId.type", sizeof(byte)));
    private static readonly ReflectedShape OfferShape = new("keen::ecs::InteractionOfferRuntime",
        ("lastAcceptTime.value", sizeof(long)), ("lastAcceptData.guestId.id", sizeof(uint)));
    internal static Func<ReflectedShape.Layout> ActorLayout = ActorShape.Get;
    internal static Func<ReflectedShape.Layout> OfferLayout = OfferShape.Get;
    internal static int ActorSize => Need(ActorLayout(), NativeTaming.ObserveCapability).Size;
    internal static int ActorHost => Need(ActorLayout(), NativeTaming.ObserveCapability).Offsets[0];
    internal static int ActorHostType => Need(ActorLayout(), NativeTaming.ObserveCapability).Offsets[1];
    internal static int OfferSize => Need(OfferLayout(), NativeTaming.ObserveCapability).Size;
    internal static int OfferAcceptTime => Need(OfferLayout(), NativeTaming.ObserveCapability).Offsets[0];
    internal static int OfferGuest => Need(OfferLayout(), NativeTaming.ObserveCapability).Offsets[1];

    private static readonly Dictionary<EntityId, Seen> Watched = new();
    private static readonly List<HookEntry> Hooks = new();
    private static readonly Dictionary<EntityId, (PlayerRef By, double At, BaitIdentity Serial)> Pending = new();
    private static IReadOnlyList<EntityId> _wild = [];
    private static ulong _listed;
    private static ulong _world;   // the server world the watch's state is of (NativeBaitRuntime.Epoch, Lifecycle.ServerSession)

    // The watch's state is one server world's. A host that leaves its world and hosts again (another world or the same one)
    // starts it anew in this process, where entity ids start over: an animal of the new world is never read against the old
    // one of its id (its progress, its bait, its petter, its tame, the taming setups the world's mods gave).
    private static void SameWorld()
    {
        var world = NativeBaitRuntime.Epoch();
        if (world == _world) return;
        _world = world;
        Watched.Clear();
        Pending.Clear();
        Setups.Clear();
        _wild = [];
        _listed = 0;
    }
    internal static Func<bool> Observing = () => Capabilities.Is(NativeTaming.ObserveCapability);
    internal static Func<bool> Listening = () =>
        Hooks.Count > 0 || Events.HasSubscribers<NativeTamingProgressEvent>() || Events.HasSubscribers<NativeTamedEvent>() || Events.HasSubscribers<NativeBaitEatenEvent>();
    internal static Action<string> Log = m => Backend.Current.Log(0, LogLevel.Warn, m);

    // ---- hooks of mods' creatures ----
    private sealed class HookEntry(string creature, NativeTamingHook hook, ModContext? mod)
    {
        public readonly string Creature = creature;
        public readonly NativeTamingHook Hook = hook;
        public readonly ModContext? Mod = mod;
    }

    private sealed class HookHandle(HookEntry entry) : IDisposable
    {
        public void Dispose()
        {
            lock (Hooks) Hooks.Remove(entry);
        }
    }

    /// <summary>A late call's answer (<see cref="NativeTaming.Hook"/>): hooks nothing, and disposing it does nothing.</summary>
    internal static readonly IDisposable NoHook = new NoHookHandle();

    private sealed class NoHookHandle : IDisposable
    {
        public void Dispose() { }
    }

    /// <summary><see cref="AddHook"/>'s throw for an id hooked already, hooking nothing: for the retired instance's own
    /// <see cref="NativeTaming.Hook"/>, which then hooks nothing (R6, rule (b)).</summary>
    internal static void CheckUnhooked(string creature)
    {
        lock (Hooks)
            if (Hooks.FirstOrDefault(h => h.Creature == creature) is { } held)
                throw new InvalidOperationException($"NativeTaming.Hook: {creature} is hooked already (by {held.Mod?.Info.Id ?? "kiln"}); one hook per creature id");
    }

    internal static IDisposable AddHook(string creature, NativeTamingHook hook, ModContext? mod)
    {
        var entry = new HookEntry(creature, hook, mod);
        var handle = new HookHandle(entry);
        void Add()
        {
            lock (Hooks)
            {
                if (Hooks.FirstOrDefault(h => h.Creature == creature) is { } held)
                    throw new InvalidOperationException($"NativeTaming.Hook: {creature} is hooked already (by {held.Mod?.Info.Id ?? "kiln"}); one hook per creature id");
                // another mod's hook that matches some of the same creatures: the more specific one gets them, so the other
                // mod no longer hears of those (one hook per creature); said here, naming both
                foreach (var other in Hooks.Where(h => h.Mod != mod && Overlap(h.Creature, creature)))
                    Log($"Kiln.Taming: NativeTaming.Hook {creature} ({ModInvoke.Name(mod)}) and {other.Creature} ({ModInvoke.Name(other.Mod)}) " +
                        "match some of the same creatures: the more specific id gets their taming, the other hook no longer does");
                Hooks.Add(entry);
            }
        }
        if (mod is null) Add();  // Kiln's own: until its handle is disposed
        // the mod's unload takes it away; refused (nothing hooked, nothing of the mod kept) when the mod went meanwhile
        else if (!mod.TryRegister(Add, handle.Dispose, handle.Dispose)) return NoHook;
        return handle;
    }

    // whether two hook ids (an exact id, or a prefix with a trailing *) match a creature id in common
    private static bool Overlap(string a, string b)
    {
        bool Prefix(string x) => x.EndsWith('*');
        string Stem(string x) => x[..^1];
        if (!Prefix(a) && !Prefix(b)) return a == b;
        if (Prefix(a) && Prefix(b)) return Stem(a).StartsWith(Stem(b), StringComparison.Ordinal) || Stem(b).StartsWith(Stem(a), StringComparison.Ordinal);
        var (p, id) = Prefix(a) ? (a, b) : (b, a);
        return id.StartsWith(Stem(p), StringComparison.Ordinal);
    }

    /// <summary>The hook of a Kiln creature id: an exact id first, else the longest prefix (a trailing *).</summary>
    internal static NativeTamingHook? HookOf(string? creature) => EntryOf(creature)?.Hook;

    private static HookEntry? EntryOf(string? creature)
    {
        if (creature is null) return null;
        lock (Hooks)
        {
            if (Hooks.FirstOrDefault(h => h.Creature == creature) is { } exact) return exact;
            return Hooks.Where(h => h.Creature.EndsWith('*') && creature.StartsWith(h.Creature[..^1], StringComparison.Ordinal))
                .OrderByDescending(h => h.Creature.Length).FirstOrDefault();
        }
    }

    // a hook is the mod's code: it runs as that mod (its CurrentMod and scheduler, as every handler Kiln calls: ModInvoke),
    // never while it unloads; one that throws counts as the default, said in Kiln's log and the mod's
    private static void Call(string? creature, string what, Action<NativeTamingHook> call)
    {
        if (EntryOf(creature) is not { } h) return;
        ModInvoke.Run(h.Mod, () =>
        {
            try { call(h.Hook); }
            catch (Exception e)
            {
                Log($"Kiln.Taming: the native taming hook of {creature} ({ModInvoke.Name(h.Mod)}) threw in {what} (the default applies): {e.Message}");
                h.Mod?.Log.Warn($"the native taming hook of {creature} threw in {what} (the default applies): {e.Message}");
            }
        }, $"the native taming hook of {creature} ({what})");
    }

    // a hook's Remove: kiln.spawn may refuse (spawn.destroy off) or throw; the look goes on either way, and the tame it
    // posted stays posted once (a throw here once left the tame unnoted, so the next look posted it again)
    private static void Remove(EntityId e, string? creature)
    {
        string? why;
        try { why = World.Destroy(e) ? null : "it was gone"; }
        catch (Exception x) when (x is NotSupportedException or InvalidOperationException or ArgumentException) { why = x.Message; }
        if (why is not null) Log($"Kiln.Taming: the hook of {creature} asked to remove the tamed {e}; kiln.spawn did not remove it: {why}");
    }

    /// <summary>A mod's PetStep for a player: the step the game counts from it is theirs (this animal's: its serial).</summary>
    internal static void Petted(EntityId creature, PlayerRef by) => Pending[creature] = (by, World.Now, SerialOf(creature));

    /// <summary>The player in game now who is <paramref name="who"/> (the same ref, or the same person by Steam id or
    /// character, with the entity of now); null when they are not in game.</summary>
    internal static PlayerRef? InGame(PlayerRef who)
    {
        foreach (var (_, p) in World.PlayersInGame())
            if (!p.IsNone && (p == who || p.IsSamePerson(who))) return p;
        return null;
    }

    internal static void Reset()
    {
        NativeBaitRuntime.Reset();
        World = new GameNativeTamingWorld();
        DynamicLayout = DynamicShape.Get;
        ActorLayout = ActorShape.Get;
        OfferLayout = OfferShape.Get;
        MealLayout = MealShape.Get;
        Available = () => Capabilities.Is(NativeTaming.Capability);
        BaitOn = NativeBaitRuntime.On;
        Observing = () => Capabilities.Is(NativeTaming.ObserveCapability);
        Sink = ev => Events.Post(ev);
        Log = m => Backend.Current.Log(0, LogLevel.Warn, m);
        Listening = () => Hooks.Count > 0 || Events.HasSubscribers<NativeTamingProgressEvent>() || Events.HasSubscribers<NativeTamedEvent>() || Events.HasSubscribers<NativeBaitEatenEvent>();
        Watched.Clear();
        Pending.Clear();
        Setups.Clear();
        lock (Hooks) Hooks.Clear();
        _wild = [];
        _listed = 0;
        _world = 0;
        _mealUnreadSaid = false;
    }

    // who pets which animal now, by the players' own state: the interaction host of the sequence a player plays (the game's
    // SyncedSequenceEvent names that player as the one who triggered the animal's pet sequence: docs/re/taming.md 9)
    private static Dictionary<EntityId, PlayerRef> Hosts()
    {
        var map = new Dictionary<EntityId, PlayerRef>();
        foreach (var (e, p) in World.PlayersInGame())
        {
            if (World.ReadBytes(e, "Actor") is not { } a || a.Length != ActorSize || a[ActorHostType] != 0) continue;
            var host = BinaryPrimitives.ReadUInt64LittleEndian(a.AsSpan(ActorHost));
            if (host is > 0 and <= uint.MaxValue) map[new EntityId((uint)host)] = p;
        }
        return map;
    }

    // a mod's PetStep for a player names them: no read of the game's state is needed for that (taming.native_observe may
    // be off on a build whose flow did not resolve, and the step is still theirs); a PetStep of another animal that had the
    // id names nobody here
    private static void Named(EntityId e, Seen was)
    {
        if (Pending.Remove(e, out var p) && World.Now - p.At <= AttributionSeconds && !Other(p.Serial, was.Serial))
        {
            was.Petter = p.By;
            was.PetterAt = p.At;
        }
    }

    // the time of the animal's latest accepted offer; null when it has no offer this build can read
    private static long? AcceptTimeOf(EntityId e) =>
        World.ReadBytes(e, "InteractionOfferRuntime") is { } o && o.Length == OfferSize ? BinaryPrimitives.ReadInt64LittleEndian(o.AsSpan(OfferAcceptTime)) : null;

    // the animal's petter as its own state names them: the guest whose acceptance of its offer is new, or a player whose
    // interaction host it is
    private static void Observe(EntityId e, Seen was, bool eating, ref Dictionary<EntityId, PlayerRef>? hosts)
    {
        var now = World.Now;
        if (World.ReadBytes(e, "InteractionOfferRuntime") is { } o && o.Length == OfferSize)
        {
            var at = BinaryPrimitives.ReadInt64LittleEndian(o.AsSpan(OfferAcceptTime));
            var guest = new EntityId(BinaryPrimitives.ReadUInt32LittleEndian(o.AsSpan(OfferGuest)));
            // the pet offer exists only while the animal eats (docs/re/taming.md 9.2): the acceptance Kiln finds when the
            // eating starts, or the first time it looks, is an earlier one (a petting minutes ago), never a petting of now
            if (!was.AcceptKnown || eating && !was.Eating)
            {
                was.AcceptTime = at;
                was.AcceptKnown = true;
            }
            else if (at != was.AcceptTime)
            {
                was.AcceptTime = at;
                if (!guest.IsNone && World.PlayersInGame().FirstOrDefault(x => x.Entity == guest) is { Player: { IsNone: false } who })
                {
                    was.Petter = who;
                    was.PetterAt = now;
                }
            }
        }
        hosts ??= Hosts();
        if (hosts.TryGetValue(e, out var petting))
        {
            was.Petter = petting;
            was.PetterAt = now;
        }
    }

    // ---- a finished meal: the game's own mark ----
    // DynamicWildlife.hasFullyAtenFoodBait (docs/re/taming.md 3 and 9.2): the game sets it when the eat timer runs out or a step
    // takes the bait, clears it when a meal starts, and leaves it clear when the bait goes away first (a pickup, a removal). Its
    // own shape, apart from DynamicShape: a build whose kiln.types cannot read it keeps taming.native, and there the watch takes
    // any bait gone mid-meal for eaten, as before (said once in kiln.log).
    private static readonly ReflectedShape MealShape = new("keen::ecs::DynamicWildlife", ("hasFullyAtenFoodBait", sizeof(byte)));
    internal static Func<ReflectedShape.Layout> MealLayout = MealShape.Get;
    private static bool _mealUnreadSaid;

    // whether the animal's meal ended the game's way (eaten to the end, or a step took the bait); null where this build's mark
    // cannot be read. The watch asks it only after a look found that its bait went (once a meal), never at every look.
    private static bool? AteItAll(EntityId e)
    {
        var meal = MealLayout();
        if (meal.Why is not null || meal.Offsets.Length != 1 || meal.Size != DynamicSize)
        {
            if (!_mealUnreadSaid)
            {
                _mealUnreadSaid = true;
                Log("Kiln.Taming: the game's mark of a finished meal (DynamicWildlife.hasFullyAtenFoodBait) cannot be read on this build ("
                    + (meal.Why ?? $"a {meal.Size}-byte shape, not the animal's {DynamicSize}") + "): NativeBaitEatenEvent also comes for a "
                    + "bait picked up or removed mid-meal here");
            }
            return null;
        }
        return World.ReadBytes(e, "DynamicWildlife") is { } d && d.Length == meal.Size ? d[meal.Offsets[0]] != 0 : null;
    }

    /// <summary>One look (the service tick calls it every step; it works every 5th), on the server world's thread only: a game
    /// client also runs the service tick in its main menu and in a joined game, where kiln.world answers WRONG_THREAD.</summary>
    internal static void Tick(ulong step)
    {
        NativeBaitRuntime.Tick(step);   // Kiln's placed baits, whether anyone listens to the events or not
        if (step % 5 != 0 || !Backend.Current.OnServerWorldThread || !Available() || !Listening() || DynamicLayout().Why is not null) return;
        SameWorld();
        if (_listed == 0 || step >= _listed + 50)
        {
            _wild = World.Find("DynamicWildlife");
            _listed = step;
        }
        var observe = Observing() && ActorLayout().Why is null && OfferLayout().Why is null;
        Dictionary<EntityId, PlayerRef>? hosts = null;
        var alive = new HashSet<EntityId>();
        foreach (var e in _wild)
        {
            var serial = SerialOf(e);
            if (Read(e, false, serial) is not { Tameable: true } s) continue;
            alive.Add(e);
            var eating = s.Phase == NativeTamingPhase.EatingBait;
            var tame = s.Phase == NativeTamingPhase.Tamed;
            // first sight, or another animal under the id now (its serial changed): seen afresh from here, no event made of
            // the old one's state, no TamedBy or LastStepBy of its
            if (!Watched.TryGetValue(e, out var was) || Other(was.Serial, serial))
            {
                var first = new Seen { Progress = s.Progress, Required = s.Required, Tame = tame, Eating = eating, Bait = s.Bait, CreatureId = s.CreatureId, Serial = serial };
                if (observe && AcceptTimeOf(e) is { } at)
                {
                    first.AcceptTime = at;      // a baseline: what was accepted before Kiln watched it is no petting of now
                    first.AcceptKnown = true;
                }
                Watched[e] = first;
                continue;
            }
            was.CreatureId ??= s.CreatureId;   // kiln.creatures could not name it at first sight: read again until it can
            if (!Known(was.Serial)) was.Serial = serial;   // no serial read before: this one is the animal's from now on
            Named(e, was);
            if (observe && (eating || was.Eating || s.Progress != was.Progress)) Observe(e, was, eating, ref hosts);
            if (s.Progress != was.Progress)
            {
                var rose = s.Progress > was.Progress;
                PlayerRef? by = null;
                if (rose && was.Petter is { } petter && World.Now - was.PetterAt <= AttributionSeconds)
                {
                    by = petter;
                    was.Petter = null;  // the next step needs a petting of its own
                    if (!was.StepsBy.Any(x => x.IsSamePerson(by.Value) || x == by.Value)) was.StepsBy.Add(by.Value);
                }
                if (rose) was.LastBy = by;
                var ev = new NativeTamingProgressEvent(e, was.Progress, s.Progress, s.Required,
                    rose ? NativeTamingCause.Step : tame ? NativeTamingCause.Other : NativeTamingCause.Startle)
                { By = by, CreatureId = was.CreatureId };
                Sink(ev);
                Call(was.CreatureId, "Progress", h => h.Progress?.Invoke(ev));
            }
            // a bait that was being eaten is gone, and the meal ended the game's way: a step took it (the progress rose with it:
            // counted) or the game marked the meal done (AteItAll). A bait picked up or removed mid-meal is none; where the mark
            // cannot be read, any bait gone counts, as before
            if (was.Eating && !was.Bait.IsNone && s.Bait != was.Bait && !World.Exists(was.Bait) && (s.Progress > was.Progress || AteItAll(e) != false))
            {
                var ate = new NativeBaitEatenEvent(e, was.Bait, s.Progress > was.Progress);
                Sink(ate);
                Call(was.CreatureId, "BaitEaten", h => h.BaitEaten?.Invoke(ate));
            }
            if (tame && !was.Tame)
            {
                was.TamedBy = was.LastBy;
                var done = new NativeTamedEvent(e, s.Required) { TamedBy = was.TamedBy, StepsBy = was.StepsBy.ToArray(), CreatureId = was.CreatureId };
                Sink(done);
                var outcome = NativeTamedOutcome.Keep;
                Call(was.CreatureId, "Tamed", h => outcome = h.Tamed?.Invoke(done) ?? NativeTamedOutcome.Keep);
                if (outcome == NativeTamedOutcome.Remove) Remove(e, was.CreatureId);
            }
            was.Progress = s.Progress;
            was.Required = s.Required;
            was.Tame = tame;
            was.Eating = eating;
            was.Bait = s.Bait;
        }
        foreach (var gone in Watched.Keys.Where(k => !alive.Contains(k)).ToList()) Watched.Remove(gone);
        foreach (var stale in Pending.Where(kv => World.Now - kv.Value.At > AttributionSeconds).Select(kv => kv.Key).ToList()) Pending.Remove(stale);
    }
}
