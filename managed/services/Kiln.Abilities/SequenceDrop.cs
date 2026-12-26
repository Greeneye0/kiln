// SPDX-License-Identifier: MIT
// Post-step sequence drop detection and synchronous checked sequence play (since 1.0):
// - SequencePlayNative wraps kiln.abilities' appended sequence_play_ex / sequence_outcomes / sequence_last_play (table size 424).
// - SequenceDropWatch drains native drop notifications on Tick ONLY after at least one PlaySequence/TryPlaySequence call
//   occurred (zero overhead when unused), posting SequenceDroppedEvent.
// - Abilities.LastSequencePlay(actor) gives synchronous readback ("every do has a get").
using System.Runtime.InteropServices;

namespace Kiln;

/// <summary>Where a sequence started through <see cref="Abilities.PlaySequence(EntityId, Guid, SequenceOptions)"/> or
/// <see cref="Abilities.TryPlaySequence"/> stands. Since 1.0.</summary>
public enum SequencePlayStatus
{
    /// <summary>Triggered; waiting for the actor's next simulation step.</summary>
    Pending = 0,
    /// <summary>Confirmed running on the actor (<c>Actor.sequenceRuntimeId</c> matched).</summary>
    Started = 1,
    /// <summary>No start was observed before the trigger disappeared, changed or timed out.</summary>
    Dropped = 2,
}

/// <summary>What happened to the latest sequence played on an actor through
/// <see cref="Abilities.PlaySequence(EntityId, Guid, SequenceOptions)"/> or <see cref="Abilities.TryPlaySequence"/>
/// (<see cref="Abilities.LastSequencePlay"/>). Since 1.0.</summary>
/// <param name="Actor">The actor the sequence was played on.</param>
/// <param name="Sequence">The sequence GUID passed to the call (empty when unknown).</param>
/// <param name="SequenceId">FNV-1a of the ActorSequenceResource GUID.</param>
/// <param name="TriggerTime">The trigger's ECS time in nanoseconds.</param>
/// <param name="Status">Whether the sequence is still pending, started, or was dropped by the game.</param>
/// <param name="Reason">Why the game dropped the sequence (empty unless <see cref="SequencePlayStatus.Dropped"/>).</param>
/// <param name="StepsWaited">Simulation steps waited until the outcome was decided.</param>
/// <param name="Step">Server step when the outcome was recorded.</param>
public sealed record SequencePlayRecord(EntityId Actor, Guid Sequence, uint SequenceId, long TriggerTime,
    SequencePlayStatus Status, string Reason, int StepsWaited, ulong Step)
{
    /// <summary>The sequence's readable name, or its GUID/id; never null or empty.</summary>
    public string DisplayName => Sequence != Guid.Empty
        ? SequenceCost.NameOf(Sequence)
        : $"0x{SequenceId:x8}";
}

/// <summary>A sequence triggered through <see cref="Abilities.PlaySequence(EntityId, Guid, SequenceOptions)"/> or
/// <see cref="Abilities.TryPlaySequence"/> was dropped by the game one or a few simulation steps later
/// (<c>ActorInput.triggerContext</c> cleared or replaced, the actor left, or 6 steps elapsed without
/// <c>Actor.sequenceRuntimeId</c> starting it). The timeout does not cancel a pending trigger or refund a cost.
/// The server keeps the latest 256 drops between ticks. Observe only. Since 1.0.</summary>
[ServerOnly]
public sealed class SequenceDroppedEvent : KilnEvent, IEntityEvent
{
    private string? _displayName;

    internal SequenceDroppedEvent(EntityId actor, Guid sequence, uint sequenceId, long triggerTime, string reason,
        int stepsWaited, ulong step)
    {
        Actor = actor;
        Sequence = sequence;
        SequenceId = sequenceId;
        TriggerTime = triggerTime;
        Reason = reason;
        StepsWaited = stepsWaited;
        Step = step;
    }

    /// <summary>The actor whose sequence was dropped.</summary>
    public EntityId Actor { get; }

    /// <summary>The sequence GUID passed to the play call (empty if unknown).</summary>
    public Guid Sequence { get; }

    /// <summary>FNV-1a of the ActorSequenceResource GUID.</summary>
    public uint SequenceId { get; }

    /// <summary>The trigger's ECS time in nanoseconds.</summary>
    public long TriggerTime { get; }

    /// <summary>Why the game dropped the sequence.</summary>
    public string Reason { get; }

    /// <summary>Simulation steps waited before the drop was observed.</summary>
    public int StepsWaited { get; }

    /// <summary>Server step in which the drop was observed.</summary>
    public ulong Step { get; }

    /// <summary>The sequence's readable name, or its GUID/id; never null or empty.</summary>
    public string DisplayName => _displayName ??= Sequence != Guid.Empty
        ? SequenceCost.NameOf(Sequence)
        : $"0x{SequenceId:x8}";

    /// <summary>Whether this event is about <paramref name="entity"/>.</summary>
    public bool Involves(EntityId entity) => !entity.IsNone && entity == Actor;
}

public static unsafe partial class Abilities
{
    /// <summary>The latest tracked outcome (<see cref="SequencePlayStatus.Pending"/>, <see cref="SequencePlayStatus.Started"/>,
    /// or <see cref="SequencePlayStatus.Dropped"/> with a reason) for a sequence triggered on <paramref name="actor"/>
    /// through <see cref="PlaySequence(EntityId, Guid, SequenceOptions)"/> or <see cref="TryPlaySequence"/>, or null when
    /// none was tracked in this world. Older native tables, missing layouts and calls inside native handlers do not
    /// track plays. Server tick thread. Since 1.0.</summary>
    [TickThreadOnly]
    public static SequencePlayRecord? LastSequencePlay(EntityId actor)
    {
        Game.AssertTickThread();
        if (actor.IsNone) return null;
        var t = SequencePlayNative.TableOf(AbilitiesNative.T);
        return t == null ? null : ReadLastSequencePlay(t, actor);
    }

    internal static SequencePlayRecord? ReadLastSequencePlay(SequencePlayNative.Table* t, EntityId actor)
    {
        if (t == null || t->SequenceLastPlay == null || actor.IsNone) return null;
        SequencePlayNative.Outcome raw = default;
        raw.Size = (uint)sizeof(SequencePlayNative.Outcome);
        if (t->SequenceLastPlay(actor.Value, &raw) != AbilitiesNative.Ok || raw.OutcomeKind == SequencePlayNative.OutcomeNone)
            return null;
        var status = raw.OutcomeKind switch
        {
            SequencePlayNative.OutcomeStarted => SequencePlayStatus.Started,
            SequencePlayNative.OutcomeDropped => SequencePlayStatus.Dropped,
            _ => SequencePlayStatus.Pending,
        };
        var reason = status == SequencePlayStatus.Dropped ? SequencePlayNative.DropText(raw.DropReason) : string.Empty;
        return new SequencePlayRecord(actor, raw.Guid, raw.Sequence, raw.TriggerTime, status, reason, (int)raw.Steps, raw.Step);
    }

    internal static SequencePlayResult PlayExOutcome(int rc, uint status) => rc switch
    {
        AbilitiesNative.WrongThread => SequencePlayResult.ServerOnly,
        AbilitiesNative.NotFound => SequencePlayResult.NotPlayed,
        AbilitiesNative.Ok => status switch
        {
            AbilitiesNative.UseStarted => SequencePlayResult.Started,
            AbilitiesNative.UseNotAPlayer => SequencePlayResult.NotPlayed,
            AbilitiesNative.UseDead => SequencePlayResult.Dead,
            AbilitiesNative.UseBusy => SequencePlayResult.Busy,
            SequencePlayNative.UseRequirementsNotMet => SequencePlayResult.RequirementsNotMet,
            _ => SequencePlayResult.NotPlayed,
        },
        _ => SequencePlayResult.NotPlayed,
    };
}

/// <summary>Only managed plays arm the tick listener. Disarm before posting so a handler can immediately play again.</summary>
internal static unsafe class SequenceDropWatch
{
    private static bool _armed;

    public static void Arm()
    {
        if (_armed) return;
        AbilitiesDispatch.Ensure();
        AbilitiesDispatch.Tick += OnTick;
        _armed = true;
    }

    internal static void Disarm()
    {
        if (_armed) AbilitiesDispatch.Tick -= OnTick;
        _armed = false;
    }

    private static void OnTick(ulong _) => Drain(SequencePlayNative.TableOf(AbilitiesNative.T));

    internal static void Drain(SequencePlayNative.Table* t)
    {
        if (!_armed) return;
        if (t == null || t->SequenceOutcomes == null) { Disarm(); return; }
        const int capacity = 256; // native ring, including replacements from the same step
        var buf = stackalloc SequencePlayNative.Outcome[capacity];
        for (var i = 0; i < capacity; i++) buf[i].Size = (uint)sizeof(SequencePlayNative.Outcome);
        uint count = 0, pending = 0;
        if (t->SequenceOutcomes(buf, capacity, &count, &pending) != AbilitiesNative.Ok) return;
        if (pending == 0) Disarm();
        if (count > capacity || count == 0 || !Events.HasSubscribers<SequenceDroppedEvent>()) return;
        for (var i = 0; i < count; i++)
        {
            ref var o = ref buf[i];
            if (o.OutcomeKind != SequencePlayNative.OutcomeDropped) continue;
            Events.Post(new SequenceDroppedEvent(new EntityId(o.Entity), o.Guid, o.Sequence, o.TriggerTime,
                SequencePlayNative.DropText(o.DropReason), (int)o.Steps, o.Step));
        }
    }
}

/// <summary>kiln.abilities' appended sequence_play_ex / sequence_outcomes / sequence_last_play (since 1.0, after sequence_play_used).</summary>
internal static unsafe class SequencePlayNative
{
    [StructLayout(LayoutKind.Sequential)]
    public struct Table
    {
        public SequenceUseNative.Table Use;
        public delegate* unmanaged[Cdecl]<PlayRequest*, int> SequencePlayEx;
        public delegate* unmanaged[Cdecl]<Outcome*, uint, uint*, uint*, int> SequenceOutcomes;
        public delegate* unmanaged[Cdecl]<uint, Outcome*, int> SequenceLastPlay;
    }

    /// <summary>KilnSequencePlay (48 bytes).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct PlayRequest
    {
        public uint Size;
        public uint Entity;
        public uint Sequence;
        public uint Trigger;
        public uint Status;
        public uint Reserved;
        public long TriggerTime;
        public ulong MissingStates;
        public ulong ForbiddenStates;
    }

    /// <summary>KilnSequenceOutcome (56 bytes).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct Outcome
    {
        public uint Size;
        public uint Entity;
        public uint Sequence;
        public uint OutcomeKind;
        public uint DropReason;
        public uint Steps;
        public long TriggerTime;
        public ulong Step;
        public Guid Guid;
    }

    public const uint UseRequirementsNotMet = 11;

    public const uint OutcomeNone = 0, OutcomePending = 1, OutcomeStarted = 2, OutcomeDropped = 3;
    public const uint DropNone = 0, DropCleared = 1, DropReplaced = 2, DropTimedOut = 3, DropEntityGone = 4;

    public static string DropText(uint reason) => reason switch
    {
        DropCleared => "the game cleared the trigger without starting the sequence (actor state, lock, or interrupt rules)",
        DropReplaced => "another trigger replaced this sequence before the actor started it",
        DropTimedOut => "the actor did not start the sequence within 6 simulation steps",
        DropEntityGone => "the actor disappeared or lost its Actor component before the sequence started",
        _ => "the game dropped the sequence before it started",
    };

    public static Table* TableOf(AbilitiesNative.Table* t)
    {
        if (t == null) return null;
        return t->Header.Size >= sizeof(Table) && ((Table*)t)->SequenceLastPlay != null ? (Table*)t : null;
    }
}
