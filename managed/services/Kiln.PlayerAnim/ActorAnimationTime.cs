// SPDX-License-Identifier: MIT
// Where in its clip a creature is (docs/kiln/modding/animations.md, "Where in its clip a creature is"; since mod API 0.2.80 (0.2.0-dev.33.37)).
// kiln.creatures reads the game's own animation instance (native: anim_time.cpp). Nothing is watched or kept, before a
// call or after it.
namespace Kiln;

/// <summary>What an <see cref="ActorAnimationTime"/> has to say: a number, or why there is none. Since mod API 0.2.80 (0.2.0-dev.33.37).</summary>
public enum ActorAnimationTimeStatus
{
    /// <summary>No call made this answer: a default value.</summary>
    Unknown = 0,
    /// <summary><see cref="ActorAnimationTime.Share"/> is where the creature is.</summary>
    Known = 1,
    /// <summary>There is no such creature here: not in the server's world (<see cref="ActorAnimations.TimeOf"/>), or not
    /// on this screen (<see cref="ActorAnimations.ScreenTimeOf"/>).</summary>
    NoCreature = 2,
    /// <summary>It has no animation graph, or the graph's data is not loaded.</summary>
    NoGraph = 3,
    /// <summary>Its graph has not run yet: it has only just spawned.</summary>
    NotRunYet = 4,
    /// <summary>What plays has no clip to be far into: an empty pose, a single still picture, a bare transition.</summary>
    NoClip = 5,
    /// <summary>Asked in the middle of the world's step, where the numbers may be half written: from a program or a wrap,
    /// or while the game was playing the creature's graph. Ask between two steps, from a tick or frame callback.</summary>
    InsideStep = 6,
    /// <summary>A check on what was read failed, and kiln.log names it once. No number is given rather than a wrong one.</summary>
    Unreadable = 7,
    /// <summary>This game build or Kiln cannot tell (<see cref="Capabilities.Why"/> with
    /// <c>"creatures.animation_time"</c>), this process draws nothing (<see cref="ActorAnimations.ScreenTimeOf"/> on a
    /// server), or the call came from a mod that had already unloaded.</summary>
    Unavailable = 8,
}

/// <summary>Where in its clip a creature is (<see cref="ActorAnimations.TimeOf"/>,
/// <see cref="ActorAnimations.ScreenTimeOf"/>). Since mod API 0.2.80 (0.2.0-dev.33.37).</summary>
public readonly record struct ActorAnimationTime
{
    /// <summary>Whether there is a number, and if not why.</summary>
    public ActorAnimationTimeStatus Status { get; init; }

    /// <summary><see cref="Status"/> is <see cref="ActorAnimationTimeStatus.Known"/>.</summary>
    public bool Known => Status == ActorAnimationTimeStatus.Known;

    /// <summary>How far into the clip, from 0 to 1; in a blend by a number, how far into the blend as a whole. A clip that
    /// does not repeat stays at its last picture, 1. A part (<see cref="AnimationClipPart"/>, a pose's From and To) reports
    /// its position in the whole clip and holds at its chosen end: 1 without a last second. 0 while not
    /// <see cref="Known"/>.</summary>
    public float Share { get; init; }

    /// <summary>The seconds it takes from start to end at speed 1; for a blend, the lengths of the two clips it mixes,
    /// mixed as the blend mixes them. Null while not <see cref="Known"/>, and for a blend whose length cannot be told.</summary>
    public float? Length { get; init; }

    /// <summary><see cref="Share"/> of <see cref="Length"/>: the seconds into the clip at speed 1. Null without a length.</summary>
    public float? Seconds => Known && Length is { } length ? Share * length : null;

    /// <summary>At its end it begins again. Of a creature's part (<see cref="ActorAnimations.DefineSequencePart"/>) it says
    /// what the state's own clip does, whatever the part's Loop.</summary>
    public bool Loops { get; init; }

    /// <summary>The creature is on the way from one state to another. The number is already the new state's, though the
    /// picture still shows part of the old one.</summary>
    public bool Fading { get; init; }

    /// <summary>The id of the state the creature's graph is asked for (<see cref="PlayerAnimStates.IdOf"/> of a state's
    /// GUID), as <see cref="ActorAnimations.GraphStateOf"/> or <see cref="ActorAnimations.ScreenGraphOf"/> give it. 0: not
    /// read.</summary>
    public uint State { get; init; }

    /// <summary>The graph's own id of the clip or blend the number is about. It changes when the creature goes over to
    /// another one, so a change says that <see cref="Share"/> is counting something new. 0 while not <see cref="Known"/>.</summary>
    public uint Node { get; init; }
}

public static unsafe partial class ActorAnimations
{
    private static ActorAnimationTime NoAnimationTime => new() { Status = ActorAnimationTimeStatus.Unavailable };

    /// <summary>Where in its clip a creature is, from 0 to 1, as its graph played it in the last server step: the number
    /// the game's own graphs ask about with their "relevant animation time" nodes. From the graph's root it goes through a
    /// layer's base, containers, kept poses, choices and state machines (the state each one is in) to the first clip or
    /// number blend, and answers for that one. Asking starts nothing: no hook, nothing followed or kept; a call only reads
    /// the creature's own animation, from the graph's root down. For something drawn on a player's screen use <see cref="ScreenTimeOf"/>: the
    /// server and each player's game play their graphs on their own clocks.</summary>
    /// <remarks>A graph that is not being played (a creature at rest far from everyone) keeps its number, as its picture
    /// stands still. In a state a creature's graph has just entered the number reads 0 for one step. Inside a program on the
    /// tick thread the answer is <see cref="ActorAnimationTimeStatus.InsideStep"/>. A late call (code of a mod that already
    /// unloaded) answers <see cref="ActorAnimationTimeStatus.Unavailable"/>. Since mod API 0.2.80 (0.2.0-dev.33.37).</remarks>
    /// <param name="actor">The creature (or player: the time of the lowest layer of their graph, as a rule the legs).</param>
    [ServerOnly]
    [TickThreadOnly]
    public static ActorAnimationTime TimeOf(EntityId actor)
    {
        if (!ModContext.TryCaller("ActorAnimations.TimeOf", out _)) return NoAnimationTime;
        Game.AssertTickThread();
        var table = GraphNumbersNative.GetTimes();
        return table == null || table->TimeGet == null ? NoAnimationTime
            : ReadAnimationTime(table->TimeGet, actor, "ActorAnimations.TimeOf must run on the tick thread; use Scheduler.Post.");
    }

    /// <summary>Where in its clip a creature is, from 0 to 1, as this screen's graph played it in the last step of the
    /// player's own world: <see cref="TimeOf"/> for what this player sees, to draw by. Call it on the client's main thread,
    /// from a frame callback or a client event. Each player's screen has its own answer, and none of them is the server's to
    /// the picture. Asking starts nothing.</summary>
    /// <remarks>Fading, a graph at rest and a late call: as <see cref="TimeOf"/>. A server draws nothing and answers
    /// <see cref="ActorAnimationTimeStatus.Unavailable"/>. Since mod API 0.2.80 (0.2.0-dev.33.37).</remarks>
    /// <param name="actor">The creature, by the id this client knows it by.</param>
    /// <exception cref="InvalidOperationException">Called on a thread other than the client's main thread.</exception>
    [ClientOnly]
    [ClientMainThread]
    public static ActorAnimationTime ScreenTimeOf(EntityId actor)
    {
        if (!ModContext.TryCaller("ActorAnimations.ScreenTimeOf", out _)) return NoAnimationTime;
        var table = GraphNumbersNative.GetTimes();
        return table == null || table->ScreenTimeGet == null ? NoAnimationTime
            : ReadAnimationTime(table->ScreenTimeGet, actor, "ActorAnimations.ScreenTimeOf must run on the client's main thread.");
    }

    private static ActorAnimationTime ReadAnimationTime(delegate* unmanaged[Cdecl]<uint, GraphNumbersNative.ClipTime*, int> read,
        EntityId actor, string wrongThread)
    {
        if (actor.IsNone) return new() { Status = ActorAnimationTimeStatus.NoCreature };
        GraphNumbersNative.ClipTime t = new() { Size = (uint)sizeof(GraphNumbersNative.ClipTime) };
        int rc = read(actor.Value, &t);
        if (rc == GraphNumbersNative.WrongThread) throw new InvalidOperationException(wrongThread);
        if (rc != 0 || t.Status > (uint)ActorAnimationTimeStatus.Unavailable) return NoAnimationTime;
        return new ActorAnimationTime
        {
            Status = (ActorAnimationTimeStatus)t.Status,
            Share = t.Share,
            Length = (t.Flags & GraphNumbersNative.ClipHasLength) != 0 ? t.Length : null,
            Loops = (t.Flags & GraphNumbersNative.ClipLoops) != 0,
            Fading = (t.Flags & GraphNumbersNative.ClipFading) != 0,
            State = t.State,
            Node = t.Node,
        };
    }
}
