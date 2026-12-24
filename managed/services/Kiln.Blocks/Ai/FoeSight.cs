// SPDX-License-Identifier: MIT
// From how much of its sight a foe that hasn't noticed a player or creature yet sees it (kiln.npcai's sight_set and sight_get,
// native/services/npcai/sight.h; docs/re/npc-internals.md 3.8). Server side, beside Factions, which says who fights whom.
using System.Reflection;
using System.Runtime.CompilerServices;

namespace Kiln;

/// <summary>What <see cref="FoeSight.Of"/> says about one player or creature: from how much of their sight foes that haven't noticed it yet see it.
/// Since 0.2.0-dev.33.28.</summary>
public sealed record FoeSightFactor
{
    /// <summary>What counts: every mod's factor for it, multiplied. 1: as the game has it.</summary>
    public double Factor { get; init; } = 1;

    /// <summary>Real seconds until the first of those factors runs out and <see cref="Factor"/> changes by itself; null: none does.</summary>
    public double? Seconds { get; init; }

    /// <summary>The calling mod's own factor; null: it has none set (or the call didn't come from a mod's code).</summary>
    public double? Mine { get; init; }

    /// <summary>Real seconds until the calling mod's own factor runs out; null: it doesn't, or there is none.</summary>
    public double? MineSeconds { get; init; }
}

/// <summary>
/// From how much of their sight foes see one player or creature while they haven't noticed it yet:
/// <c>FoeSight.Set(player.Entity, 0.6)</c>, and a foe that would see this player from 30 metres sees them from 18. It comes on top of what the
/// game does itself (night, water, sneaking, the world's enemy perception setting). A foe that is alarmed about it already is left as it is.
/// Only sight: foes still hear it, still notice who hits them, and still come when another foe calls for help. To keep a creature from
/// fighting it at all, whatever told it, use <see cref="Factions.RelatePair(EntityId, EntityId, Relation, double)"/>.
/// Settings belong to the calling mod and go when it unloads; two mods on one entity: their factors multiply. Tick thread. Server side (and a
/// world a client hosts); on a client that joined somebody's world <see cref="Available"/> is false and <see cref="Set"/> throws
/// NotSupportedException. Since 0.2.0-dev.33.28.
/// </summary>
public static unsafe class FoeSight
{
    /// <summary><see cref="Set"/> works now: a world runs in this process (a server's, or one a client hosts) and Kiln knows this game build's
    /// place for it. False before the world runs, on a client that joined, and off the tick thread.</summary>
    [CapabilityGuard("npcai.sight")]
    public static bool Available
    {
        get
        {
            var t = AiNative.T;
            var s = new AiNative.Sight { Size = (uint)sizeof(AiNative.Sight) };
            return AiNative.HasSight(t) && t->SightGet(0, 0, &s) == AiNative.Ok && s.Available != 0;
        }
    }

    /// <summary>
    /// Foes that haven't noticed <paramref name="seen"/> yet see it from <paramref name="factor"/> times the distance the game gives them: 0.6 from
    /// 60 %, 0 never, 1 gives this mod's setting back, above 1 from farther. How far above 1 helps depends on the foe: the game only
    /// looks among what is within a foe's own sight range or 64 metres, whichever is more.
    /// It counts from the next step, for <paramref name="seconds"/> (0 or more real seconds; above 86400 s warns once per mod; 0: until given back). Setting it again replaces
    /// this mod's factor and time. Timed or not, it also goes when <paramref name="seen"/> leaves the world (an entity that comes back is a new
    /// one: set it again), when the world stops, and when the mod unloads. A rider and the mount are two entities, and foes look at each: set both.
    /// A late call (code of the mod after it unloaded: from a thread, a timer or an await) sets nothing (since 1.0).
    /// </summary>
    /// <param name="seen">The player or creature that is looked at, not the foe that looks.</param>
    /// <param name="factor">A share of the game's distance, 0 or more.</param>
    /// <param name="seconds">How long, 0 or more (warns once per mod above 86400 s); 0: until given back.</param>
    /// <exception cref="ArgumentException"><see cref="EntityId.None"/>, a <paramref name="factor"/> that is negative or not a number, or
    /// <paramref name="seconds"/> that is negative, not finite, or past the millisecond deadline ceiling.</exception>
    /// <exception cref="KeyNotFoundException"><paramref name="seen"/> is not in the world (not raised for a factor of 1).</exception>
    /// <exception cref="NotSupportedException">No world runs in this process (a client that joined one), or Kiln doesn't know the place on this
    /// game build: <see cref="Available"/> is false.</exception>
    /// <exception cref="InvalidOperationException">Off the tick thread, or not from mod code.</exception>
    [TickThreadOnly]
    [RequiresCapability("npcai.sight")]
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static void Set(EntityId seen, double factor, double seconds = 0)
    {
        if (seen.IsNone) throw new ArgumentException("FoeSight.Set: an entity, not EntityId.None", nameof(seen));
        if (!(factor >= 0 && factor <= float.MaxValue))
            throw new ArgumentOutOfRangeException(nameof(factor), factor, "FoeSight.Set: a share of the game's distance, 0 or more (0: never seen, 1: as the game has it)");
        if (!(seconds >= 0 && seconds <= MaxSeconds))
            throw new ArgumentOutOfRangeException(nameof(seconds), seconds, "FoeSight.Set: finite seconds, 0 or more (0: until given back)");
        if (!ModContext.TryCallerOrRetired("FoeSight.Set", Assembly.GetCallingAssembly(), out var caller)) return;  // a late call: nothing, before the tick check
        Game.AssertTickThread();
        var mod = CallerMod("FoeSight.Set", caller);
        if (seconds > 86400)
        {
            bool warn;
            lock (WarnedLongSeconds) warn = WarnedLongSeconds.Add(mod);
            if (warn)
                Backend.Current.Log(0, LogLevel.Warn,
                    $"npcai: {mod}: FoeSight.Set duration {seconds} s is above 86400 s (1 day); applied as asked (still clears on entity despawn, world stop, or mod unload)");
        }
        var t = Factions.Require("FoeSight.Set");
        if (!AiNative.HasSight(t)) throw new NotSupportedException("FoeSight.Set: this kiln.npcai is older than 0.2.0-dev.33.28");
        if (ModContext.LateCall("FoeSight.Set", caller)) return;
        AiRuntime.Watch(mod);
        var rc = t->SightSet(AiNative.SightOwner(mod), seen.Value, (float)factor, (float)seconds);
        if (rc == AiNative.Unavailable)
            throw new NotSupportedException($"FoeSight.Set({seen}): no world runs in this process (a client that joined one), or Kiln doesn't know the place on this game build");
        AiNative.Check(rc, $"FoeSight.Set({seen}, {factor}, {seconds})");
    }

    // Matches kiln.npcai's uint64 millisecond deadline ceiling (~31,700 years).
    internal const double MaxSeconds = 1e12;
    private static readonly HashSet<string> WarnedLongSeconds = new(StringComparer.Ordinal);

    internal static void Retire(string mod)
    {
        lock (WarnedLongSeconds) WarnedLongSeconds.Remove(mod);
    }

    /// <summary>Gives back what the calling mod set for <paramref name="seen"/>, from the next step; other mods' factors stay. Nothing set, an
    /// entity that is gone, or a place where <see cref="Set"/> doesn't work: nothing to give back, and no exception. A late call (code of the mod after
    /// it unloaded) gives back nothing: the unload gave back what the mod set (since 1.0).</summary>
    /// <exception cref="InvalidOperationException">Off the tick thread, or not from mod code.</exception>
    [TickThreadOnly]
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static void Reset(EntityId seen)
    {
        if (!ModContext.TryCallerOrRetired("FoeSight.Reset", Assembly.GetCallingAssembly(), out var caller)) return;  // a late call: nothing, before the tick check
        Game.AssertTickThread();
        var mod = CallerMod("FoeSight.Reset", caller);
        var t = AiNative.T;
        if (seen.IsNone || !AiNative.HasSight(t) || ModContext.LateCall("FoeSight.Reset", caller)) return;
        AiNative.Check(t->SightSet(AiNative.SightOwner(mod), seen.Value, 1, 0), $"FoeSight.Reset({seen})");
    }

    /// <summary>What counts for <paramref name="seen"/> now, a setting made in this step included. For an entity nobody set, one that is gone, or
    /// where <see cref="Set"/> doesn't work: factor 1 and no times. It is the mods' part only, not the distance a foe sees it from: the game
    /// works that out for each foe.</summary>
    /// <exception cref="InvalidOperationException">Off the tick thread.</exception>
    [TickThreadOnly]
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static FoeSightFactor Of(EntityId seen)
    {
        Game.AssertTickThread();
        var t = AiNative.T;
        if (seen.IsNone || !AiNative.HasSight(t)) return new FoeSightFactor();
        // a gone mod's code still reads what counts, but nothing under its id: a reload of the mod owns that now
        var mod = ModContext.TryCaller("FoeSight.Of", Assembly.GetCallingAssembly(), out var caller, kind: LateCallKind.StillReads) ? caller?.Info.Id : null;
        var s = new AiNative.Sight { Size = (uint)sizeof(AiNative.Sight) };
        AiNative.Check(t->SightGet(mod == null ? 0 : AiNative.SightOwner(mod), seen.Value, &s), $"FoeSight.Of({seen})");
        return new FoeSightFactor
        {
            Factor = s.Factor,
            Seconds = s.Seconds < 0 ? null : s.Seconds,
            Mine = s.OwnFactor == 1 ? null : s.OwnFactor,
            MineSeconds = s.OwnSeconds < 0 ? null : s.OwnSeconds,
        };
    }

    private static string CallerMod(string api, ModContext? caller) =>
        caller?.Info.Id ?? throw new InvalidOperationException($"{api}: call it from mod code (the setting belongs to a mod)");
}
