// SPDX-License-Identifier: MIT
// Queries.ShroudAt and Queries.PlayableBounds (since 0.2.0-dev.33.28): the C# form of kiln.queries' shroud_sample and
// playable_bounds (native/core/abi/services/kiln_queries.h; docs/kiln/services/queries.md "The playable area and the
// shroud").
using System.Runtime.InteropServices;

namespace Kiln;

/// <summary>What the shroud is at a place (<see cref="Queries.ShroudAt"/>), as the game tells it apart for a player.
/// Since 0.2.0-dev.33.28.</summary>
public enum ShroudKind
{
    /// <summary>No shroud.</summary>
    None = 0,
    /// <summary>Shroud that has been cleared away (a Flame's reach): free air now.</summary>
    Cleared = 1,
    /// <summary>Shroud a player can be in for a while: their shroud timer runs.</summary>
    Shroud = 2,
    /// <summary>Deadly shroud: a level above what the world has reached, where a player dies in seconds.</summary>
    Deadly = 3,
}

/// <summary>The shroud at one point. Since 0.2.0-dev.33.28. Three answers: in the shroud, not in it, or nothing known
/// (not <see cref="Ok"/>), when <see cref="Reason"/> says why: <c>NotLoaded</c> (the game has not loaded the shroud there:
/// ask again later), <c>WorldNotReady</c>, <c>NoFog</c> (the world has no shroud data yet), <c>FrameBudget</c> (the mod's
/// strict frame-read budget is spent).</summary>
/// <param name="Ok">True when the shroud there was read.</param>
/// <param name="Reason">Why nothing is known; null when <see cref="Ok"/>.</param>
/// <param name="At">The point asked about.</param>
/// <param name="InShroud">The point is in the shroud (<see cref="ShroudKind.Shroud"/> or <see cref="ShroudKind.Deadly"/>).</param>
/// <param name="Kind">What is there.</param>
public sealed record ShroudReading(bool Ok, string? Reason, WorldPosition At, bool InShroud, ShroudKind Kind) : IKilnResult
{
    /// <summary>A player cannot live there (<see cref="ShroudKind.Deadly"/>).</summary>
    public bool Deadly => Kind == ShroudKind.Deadly;

    /// <summary>The shroud's level there, 0 to 15; -1 where there is no shroud.</summary>
    public int Level { get; init; } = -1;

    /// <summary>The level the world has reached: shroud above it is deadly.</summary>
    public int WorldLevel { get; init; }

    /// <summary>The point is on the shroud's very edge, where the game itself keeps what a creature had before:
    /// <see cref="Kind"/> is the larger side there. A mod that must not flicker keeps its own last answer.</summary>
    public bool OnEdge { get; init; }
}

/// <summary>The area players are kept inside (<see cref="Queries.PlayableBounds"/>). Since 0.2.0-dev.33.28. Not
/// <see cref="Ok"/>: <see cref="Reason"/> is <c>NotSet</c> (the game has not set it since Kiln watched) or
/// <c>WorldNotReady</c>.</summary>
/// <param name="Ok">True when the box is known.</param>
/// <param name="Reason">Why it is not; null when <see cref="Ok"/>.</param>
/// <param name="Min">The box's low corner. Outside its x and z sides the game sends a player back to their altar.</param>
/// <param name="Max">The box's high corner; its y is the top of the world for players.</param>
public sealed record PlayableBoundsReading(bool Ok, string? Reason, WorldPosition Min, WorldPosition Max) : IKilnResult
{
    /// <summary>The game's horizontal margin, as it gave it (not applied to the box).</summary>
    public double MarginHorizontal { get; init; }

    /// <summary>The game's vertical margin, as it gave it (not applied to the box).</summary>
    public double MarginVertical { get; init; }
}

// The game's sample: 18 weights ([0] no fog, [1] to [16] fog levels 0 to 15, [17] removed fog), sorted as the server
// program that gives a creature its fog type does: cleared, free, or the first level that has three quarters. Below that
// it keeps what the creature had; a point has no "before", so the largest of the three answers: cleared, free, or the
// thickest level (between free air and a level as the game's other test on the same weights: free only when the free
// weight is above every level's).
internal static class ShroudRules
{
    public const int Weights = 18, Removed = 17;
    private const float Decided = 0.75f;

    public static (ShroudKind Kind, int Level, bool OnEdge) Classify(ReadOnlySpan<float> w, uint progress)
    {
        if (w[Removed] >= Decided) return (ShroudKind.Cleared, -1, false);
        var free = w[0] - w[Removed];
        if (free >= Decided) return (ShroudKind.None, -1, false);
        var most = 1;
        for (var i = 1; i <= 16; i++)
        {
            if (w[i] >= Decided) return (Above(i, progress), i - 1, false);
            if (w[i] > w[most]) most = i;
        }
        if (w[Removed] > 0 && w[Removed] >= free && w[Removed] >= w[most]) return (ShroudKind.Cleared, -1, true);
        if (!(w[most] > 0) || w[most] < free) return (ShroudKind.None, -1, true);
        return (Above(most, progress), most - 1, true);
    }

    // weight index i is fog level i - 1; an index above the world's progress level is deadly
    private static ShroudKind Above(int i, uint progress) => i > progress ? ShroudKind.Deadly : ShroudKind.Shroud;
}

public static unsafe partial class Queries
{
    /// <summary>Whether <paramref name="at"/> is in the shroud, and whether a player can live there, by the game's own
    /// shroud sample of the server world. Since 0.2.0-dev.33.28. For a handful of questions when a place is chosen, not
    /// for every step of every creature: each one counts against the mod's frame reads.</summary>
    /// <exception cref="ArgumentException">A coordinate is not finite or is out of the world's range.</exception>
    /// <exception cref="KilnUnavailableException"><c>queries.shroud</c> is off.</exception>
    /// <exception cref="InvalidOperationException">Not on the tick thread, or inside a world program's update, a wrap stage
    /// or a game system hook.</exception>
    [ServerOnly, TickThreadOnly, RequiresCapability("queries.shroud")]
    public static ShroudReading ShroudAt(WorldPosition at)
    {
        const string api = "Queries.ShroudAt";
        Services.RequireTickThread(api);
        Finite(at, api, nameof(at));
        QueriesCaps.Require(QueriesCaps.Shroud);
        var t = QueriesNative.Ground;
        if (t == null) throw QueriesCaps.Off(QueriesCaps.Shroud);
        var request = new QueriesNative.ShroudRequest { Size = (uint)sizeof(QueriesNative.ShroudRequest), At = new(at) };
        var result = new QueriesNative.ShroudResult { Size = (uint)sizeof(QueriesNative.ShroudResult) };
        var sample = (delegate* unmanaged[Cdecl]<ulong, QueriesNative.ShroudRequest*, QueriesNative.ShroudResult*, int>)t->ShroudSampleSlot;
        switch (sample(Services.CallerOwner, &request, &result))
        {
            case QueriesNative.Ok: break;
            case QueriesNative.InvalidArgument: throw new ArgumentException($"{api}: kiln.queries refused {at}", nameof(at));
            case QueriesNative.WrongThread: throw WrongThread(api, result.Reason);
            case QueriesNative.Unavailable: throw QueriesCaps.Off(QueriesCaps.Shroud);
            case var rc: throw new InvalidOperationException($"{api}: kiln.queries failed ({rc})");
        }
        if (result.Ok == 0) return new ShroudReading(false, Reason(result.Reason), at, false, ShroudKind.None);
        if (result.Loaded == 0) return new ShroudReading(false, "NotLoaded", at, false, ShroudKind.None);
        var (kind, level, edge) = ShroudRules.Classify(new ReadOnlySpan<float>(result.Weights, ShroudRules.Weights), result.Progress);
        return new ShroudReading(true, null, at, kind is ShroudKind.Shroud or ShroudKind.Deadly, kind)
        {
            Level = level, WorldLevel = (int)Math.Min(result.Progress, int.MaxValue), OnEdge = edge,
        };
    }

    /// <summary>The box the game keeps players inside, as it last set it in the server world. Since 0.2.0-dev.33.28.</summary>
    /// <exception cref="KilnUnavailableException"><c>queries.playable_bounds</c> is off.</exception>
    [ServerOnly, AnyThread, RequiresCapability("queries.playable_bounds")]
    public static PlayableBoundsReading PlayableBounds()
    {
        const string api = "Queries.PlayableBounds";
        QueriesCaps.Require(QueriesCaps.PlayableBounds);
        var t = QueriesNative.Ground;
        if (t == null) throw QueriesCaps.Off(QueriesCaps.PlayableBounds);
        var result = new QueriesNative.PlayableBoundsResult { Size = (uint)sizeof(QueriesNative.PlayableBoundsResult) };
        var read = (delegate* unmanaged[Cdecl]<QueriesNative.PlayableBoundsResult*, int>)t->PlayableBoundsSlot;
        switch (read(&result))
        {
            case QueriesNative.Ok: break;
            case QueriesNative.Unavailable: throw QueriesCaps.Off(QueriesCaps.PlayableBounds);
            case var rc: throw new InvalidOperationException($"{api}: kiln.queries failed ({rc})");
        }
        if (result.Ok == 0) return new PlayableBoundsReading(false, Reason(result.Reason), default, default);
        return new PlayableBoundsReading(true, null, result.Min.Position, result.Max.Position)
        {
            MarginHorizontal = result.MarginHorizontal, MarginVertical = result.MarginVertical,
        };
    }
}

internal static unsafe partial class QueriesNative
{
    [StructLayout(LayoutKind.Sequential)]
    public struct ShroudRequest  // 32 bytes
    {
        public uint Size, Reserved;
        public Vec3 At;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct ShroudResult  // 104 bytes
    {
        public uint Size, Ok;
        public NativeStr Reason;
        public uint Loaded, Progress;
        public fixed float Weights[18];
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct PlayableBoundsResult  // 88 bytes
    {
        public uint Size, Ok;
        public NativeStr Reason;
        public uint Sets, Reserved;
        public Vec3 Min, Max;
        public float MarginHorizontal, MarginVertical;
    }

    /// <summary>The table with playable_bounds and shroud_sample (160 and 168) when the service has them, else null.</summary>
    public static PlacementTail* Ground
    {
        get
        {
            var t = T;
            if (t == null || t->Header.Size < 176) return null;
            var tail = (PlacementTail*)t;
            return tail->PlayableBoundsSlot != 0 && tail->ShroudSampleSlot != 0 ? tail : null;
        }
    }
}
