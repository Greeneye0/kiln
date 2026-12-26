// SPDX-License-Identifier: MIT
// What a body stands on: one scan of its actor flags, the server's own or on a joined client the replicated copy.
namespace Kiln;

/// <summary>What carries a body right now, by the game's own actor flags: a creature, an NPC or a player
/// (<c>Creatures.FootingOf</c>). <see cref="Unknown"/> whenever the flags don't say, never a guess. Since mod API 0.2.80 (0.2.0-dev.33.37).</summary>
public enum BodyFooting
{
    /// <summary>Kiln can't tell: no such body here, the call isn't on the world's thread, the game isn't simulating the body
    /// yet, it is dead, or it is climbing, hanging from a hook or attached to something, which is none of the other
    /// three. Also a body the game doesn't look for ground under, a villager above all: it raises no flag for one who
    /// stands.</summary>
    Unknown = 0,

    /// <summary>The ground carries it: it stands, walks, runs or slides.</summary>
    Standing = 1,

    /// <summary>Nothing carries it: it jumps, falls, glides or flies.</summary>
    InAir = 2,

    /// <summary>The water carries it: it floats at the surface or is under water. A body wading with its feet on the ground
    /// is <see cref="Standing"/>.</summary>
    Swimming = 3,
}

public static unsafe partial class PlayerStates
{
    /// <summary>The footing of one body (a player, a creature, an NPC). One read of its actor component.</summary>
    internal static BodyFooting FootingOf(EntityId body)
    {
        var t = T;
        if (t == null || body.IsNone || !OnWorldThread) return BodyFooting.Unknown;
        BuildTable();
        Native.Snapshot s = default;
        s.Size = (uint)sizeof(Native.Snapshot);
        var e = body.Value;
        return t->Scan(&e, 1, Native.WantActor | Native.WantGround, &s) != Native.Ok || s.Known == 0
            ? BodyFooting.Unknown : FootingFrom(in s);
    }

    // The order matters: a flying body over water flies, a body wading on the ground stands, and only a body the game is
    // really simulating is "in the air" for want of any other flag.
    private static BodyFooting FootingFrom(in Native.Snapshot s)
    {
        if (Flag(in s, PlayerStateId.Grounded) is not { } grounded) return BodyFooting.Unknown;  // the flags were not read
        if (Flag(in s, PlayerStateId.Dead) == true || Flag(in s, PlayerStateId.Climbing) == true
            || Flag(in s, PlayerStateId.AttachedToHook) == true || Flag(in s, PlayerStateId.Attached) == true)
            return BodyFooting.Unknown;
        if (Flag(in s, PlayerStateId.Flying) == true || Flag(in s, PlayerStateId.HangGliding) == true
            || Flag(in s, PlayerStateId.Jumping) == true || Flag(in s, PlayerStateId.Falling) == true)
            return BodyFooting.InAir;
        if (grounded) return BodyFooting.Standing;
        if (Flag(in s, PlayerStateId.FloatingOnWater) == true || Flag(in s, PlayerStateId.UnderWater) == true)
            return BodyFooting.Swimming;
        // No flag at all: it falls, if the game looks for ground under it in the first place (it doesn't under a villager).
        return Flag(in s, PlayerStateId.IsReadyForGameplay) == true && (s.Known & (1u << Native.KnownSeeksGround)) != 0
            ? BodyFooting.InAir : BodyFooting.Unknown;
    }

    private static bool? Flag(in Native.Snapshot s, PlayerStateId state) => Evaluate(in s, 0, 0, state);
}
