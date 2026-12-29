// SPDX-License-Identifier: MIT
// CreatureRef.Circle, FlyTo, StopCircling and Circling (since 0.2.0-dev.33.42): orders for the game's own Circling state. The order
// writes the circle the creature's AI reads, so it keeps its own movement, animations and attacks.
using System.Globalization;
using System.Runtime.InteropServices;

namespace Kiln;

/// <summary>Which of the game's two ways round a creature circles. Since 0.2.0-dev.33.42.</summary>
public enum CircleDirection : byte
{
    /// <summary>The game's <c>Left</c>.</summary>
    Left = 0,
    /// <summary>The game's <c>Right</c>.</summary>
    Right = 1,
}

/// <summary>What a circle order is doing. Since 0.2.0-dev.33.42.</summary>
public enum CirclePhase
{
    /// <summary>No order on the creature.</summary>
    None = 0,
    /// <summary>Its AI is on the ordered circle.</summary>
    Circling = 1,
    /// <summary>It fights (the order doesn't hold fire). The circle counts where its fight uses it
    /// (<see cref="CircleState.FightUsesCircle"/>).</summary>
    Fighting = 2,
    /// <summary>It can't circle now; <see cref="CircleState.Detail"/> says why.</summary>
    Waiting = 3,
}

/// <summary>A circle for a creature to fly (or walk), for <see cref="CreatureRef.Circle"/>. A property left null keeps
/// the creature's own value, which its fight may change from phase to phase. Since 0.2.0-dev.33.42.</summary>
public sealed record CircleOrder
{
    /// <summary>The place to circle. Unused when <see cref="Around"/> is set.</summary>
    public WorldPosition Center { get; init; }

    /// <summary>A living entity to circle (a player, a creature): the centre follows it. None: <see cref="Center"/>.</summary>
    public EntityId Around { get; init; }

    /// <summary>Metres from the centre, 0 or more. Null: the creature's own.</summary>
    public float? Radius { get; init; }

    /// <summary>Metres above the centre. Null: the creature's own.</summary>
    public float? Height { get; init; }

    /// <summary>Which way round. Null: the creature's own.</summary>
    public CircleDirection? Direction { get; init; }

    /// <summary>True: it leaves its fight (after the attack it is in) and starts none while the order holds. False (the
    /// default): it fights as it wants to, and a creature whose fight uses the circle attacks from around this
    /// centre.</summary>
    public bool HoldFire { get; init; }

    /// <summary>What the order does, in plain English (never null or empty).</summary>
    public string DisplayName => Around.IsNone
        ? string.Create(CultureInfo.InvariantCulture, $"Circle round ({Center.X:0.#}, {Center.Y:0.#}, {Center.Z:0.#})")
        : $"Circle round {ControlledTargetInfo.NameOf(Around).Item1}";

    /// <summary>A circle round a place.</summary>
    /// <param name="center">The place.</param>
    public static CircleOrder Of(WorldPosition center) => new() { Center = center };

    /// <summary>A circle round a living entity, which the centre follows.</summary>
    /// <param name="target">The entity.</param>
    public static CircleOrder Of(EntityId target) => new() { Around = target };
}

/// <summary>Whether <see cref="CreatureRef.Circle"/> took the order, and when not, why, in words. Since 0.2.0-dev.33.42.</summary>
/// <param name="Ok">The order is on the creature.</param>
/// <param name="Reason">Why it was refused; null when it was taken.</param>
public sealed record CircleResult(bool Ok, string? Reason) : IKilnResult
{
    /// <summary>The answer in plain English (never null or empty).</summary>
    public string DisplayName => Ok ? "Circle order taken" : $"Circle order refused: {Reason}";
}

/// <summary>A creature's circle as it is now, ordered or its own (<see cref="CreatureRef.Circling"/>). Since 0.2.0-dev.33.42.</summary>
/// <param name="Phase">What the order on it is doing.</param>
/// <param name="CirclingNow">Its AI is in the Circling state, ordered or by itself.</param>
/// <param name="Center">The circle's centre.</param>
/// <param name="Around">The entity the order follows, or none.</param>
/// <param name="Radius">Metres from the centre.</param>
/// <param name="Height">Metres above the centre.</param>
/// <param name="Direction">Which way round.</param>
/// <param name="Flying">It is in the air.</param>
/// <param name="FightUsesCircle">Its template fights from the circle.</param>
/// <param name="HoldingFire">The order holds fire.</param>
/// <param name="TargetLost">The entity it circles is gone: the last known place stays the centre.</param>
/// <param name="State">The game's AI state.</param>
/// <param name="Detail">In words why it waits, or empty.</param>
/// <param name="Mine">The order is the calling mod's. False without an order, and once another mod's order has replaced
/// it.</param>
public sealed record CircleState(CirclePhase Phase, bool CirclingNow, WorldPosition Center, EntityId Around, float Radius,
    float Height, CircleDirection Direction, bool Flying, bool FightUsesCircle, bool HoldingFire, bool TargetLost,
    EnemyState State, string Detail, bool Mine)
{
    /// <summary>The circle in plain English (never null or empty).</summary>
    public string DisplayName => string.Create(CultureInfo.InvariantCulture,
        $"{(Phase == CirclePhase.None ? (CirclingNow ? "Circling on its own" : "Not circling") : $"Circle order: {Phase}")}, {Radius:0.#} m from the centre, {Height:0.#} m up");
}

/// <summary>kiln.creatures' circle rows (since 0.2.0-dev.33.42), appended at offset 592.</summary>
internal static unsafe class CircleNative
{
    public const uint HasRadius = 1u, HasHeight = 2u, HasDirection = 4u, HoldFire = 8u;
    public const uint IsOrdered = 1u, IsCircling = 2u, IsFlying = 4u, FightUses = 8u, Holding = 16u, Lost = 32u;

    /// <summary>KilnCreatureCircleOrder (56 bytes).</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct Order
    {
        public uint Size;
        public uint Flags;
        public uint Around;
        public uint Reserved;
        public double X, Y, Z;
        public float Radius;
        public float Height;
        public uint Direction;
        public uint Reserved2;
    }

    /// <summary>KilnCreatureCircleState (160 bytes).</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct State
    {
        public uint Size;
        public uint Flags;
        public uint Phase;
        public uint Direction;
        public ulong Owner;
        public uint Around;
        public float Radius;
        public double X, Y, Z;
        public float Height;
        public uint AiState;
        public fixed byte Detail[96];
    }

    [StructLayout(LayoutKind.Explicit, Size = 616)]
    internal struct Table
    {
        [FieldOffset(0)] public ServiceHeader Header;
        [FieldOffset(592)] public delegate* unmanaged[Cdecl]<ulong, uint, Order*, NativeStr*, int> Set;
        [FieldOffset(600)] public delegate* unmanaged[Cdecl]<ulong, uint, int> Stop;
        [FieldOffset(608)] public delegate* unmanaged[Cdecl]<uint, State*, int> Get;
    }

    internal static Table* T
    {
        get
        {
            var t = (Table*)CreaturesNative.T;
            return t != null && t->Header.Size >= (uint)sizeof(Table) && t->Set != null && t->Stop != null && t->Get != null ? t : null;
        }
    }

    internal static Table* Require(string api)
    {
        Creatures.RequireTick(api);
        var t = T;
        if (t == null) throw new KilnUnavailableException("kiln.creatures", $"{api}: this kiln.creatures has no circle orders (needs 1.0)");
        return t;
    }
}

public readonly unsafe partial struct CreatureRef
{
    /// <summary>Orders the creature to circle a place or a living entity: the game's own circling, which the Young Dragon
    /// and other flyers have in their AI. It keeps its AI, its animations and, unless
    /// <see cref="CircleOrder.HoldFire"/>, its attacks, so players with and without Kiln see it. A flyer on the ground takes
    /// off first. The newest circle wins. The previous mod can check
    /// <see cref="CircleState.Mine"/>. A circle also replaces this mod's move. Another mod's move blocks it. The order is the calling mod's: it ends with <see cref="StopCircling"/>,
    /// <see cref="Reset"/>, the mod's unload, the creature's death, or when its area unloads; it is not saved. A creature
    /// with no enemy AI, a dead one, one whose AI is off and one another driver holds are refused with the reason. Server
    /// world, tick thread. Since 0.2.0-dev.33.42.</summary>
    /// <param name="order">The circle.</param>
    /// <returns>Whether the order was taken, and why not.</returns>
    /// <exception cref="KeyNotFoundException">The creature, or the one to circle, is gone.</exception>
    /// <exception cref="ArgumentException">A centre or a number that is not one, a negative radius, or the creature itself
    /// as the one to circle.</exception>
    /// <exception cref="KilnUnavailableException">kiln.creatures is missing or older than 0.2.0-dev.33.42.</exception>
    /// <exception cref="InvalidOperationException">Not on the tick thread, or not from mod code.</exception>
    [ServerOnly]
    [TickThreadOnly]
    [RequiresCapability("kiln.creatures")]
    public CircleResult Circle(CircleOrder order)
    {
        ArgumentNullException.ThrowIfNull(order);
        if (Creatures.IsLate(_owner, "CreatureRef.Circle", () => Creatures.RequireTick("CreatureRef.Circle")))
            return new CircleResult(false, "the mod has unloaded");  // a late call: nothing
        var t = CircleNative.Require("CreatureRef.Circle");
        var o = Creatures.RequireOwner(_owner, "CreatureRef.Circle");
        if (MovingGame.Moves.Changing(Entity)) return new CircleResult(false, "its waypoint is changing");
        var move = MovingGame.Moves.Of(Entity);
        if (move is not null && move.Owner != o) return new CircleResult(false, "another mod is moving it");
        var n = new CircleNative.Order
        {
            Size = (uint)sizeof(CircleNative.Order),
            Around = order.Around.Value,
            X = order.Center.X,
            Y = order.Center.Y,
            Z = order.Center.Z,
            Flags = (order.Radius is null ? 0u : CircleNative.HasRadius) | (order.Height is null ? 0u : CircleNative.HasHeight)
                    | (order.Direction is null ? 0u : CircleNative.HasDirection) | (order.HoldFire ? CircleNative.HoldFire : 0u),
            Radius = order.Radius ?? 0f,
            Height = order.Height ?? 0f,
            Direction = (uint)(order.Direction ?? CircleDirection.Left),
        };
        NativeStr reason = default;
        var rc = t->Set(o.Native, Entity.Value, &n, &reason);
        var why = reason.ToString();
        if (rc == CreaturesNative.Unavailable) return new CircleResult(false, why.Length > 0 ? why : "it cannot circle");
        Creatures.Check(rc, why.Length > 0 ? $"entity {Entity}: circle: {why}" : $"entity {Entity}: circle");
        if (move is not null) MovingGame.Moves.Cancel(move);
        Creatures.Changed(Entity, "Circle");
        return new CircleResult(true, null);
    }

    /// <summary>Flies the creature to a place and keeps it there: a circle of half a metre, level with the place, without
    /// attacks unless <paramref name="holdFire"/> is false. <see cref="StopCircling"/> gives it back its own ways. The
    /// same rules as <see cref="Circle"/>. Since 0.2.0-dev.33.42.</summary>
    /// <param name="place">Where to hover.</param>
    /// <param name="holdFire">True (the default): it leaves its fight and starts none.</param>
    /// <returns>Whether the order was taken, and why not.</returns>
    /// <exception cref="KeyNotFoundException">The creature is gone.</exception>
    /// <exception cref="ArgumentException">The place is not one (a number that is not finite).</exception>
    /// <exception cref="KilnUnavailableException">kiln.creatures is missing or older than 0.2.0-dev.33.42.</exception>
    /// <exception cref="InvalidOperationException">Not on the tick thread, or not from mod code.</exception>
    [ServerOnly]
    [TickThreadOnly]
    [RequiresCapability("kiln.creatures")]
    public CircleResult FlyTo(WorldPosition place, bool holdFire = true) =>
        Circle(new CircleOrder { Center = place, Radius = 0.5f, Height = 0f, HoldFire = holdFire });

    /// <summary>Ends this mod's circle order: the creature's own circle and switches come back and its AI goes on as it
    /// likes. Server world, tick thread. Since 0.2.0-dev.33.42.</summary>
    /// <returns>True when this mod had an order on it.</returns>
    /// <exception cref="KilnUnavailableException">kiln.creatures is missing or older than 0.2.0-dev.33.42.</exception>
    [ServerOnly]
    [TickThreadOnly]
    [RequiresCapability("kiln.creatures")]
    public bool StopCircling()
    {
        if (Creatures.IsLate(_owner, "CreatureRef.StopCircling", () => Creatures.RequireTick("CreatureRef.StopCircling"))) return false;
        var t = CircleNative.Require("CreatureRef.StopCircling");
        var o = Creatures.RequireOwner(_owner, "CreatureRef.StopCircling");
        var rc = t->Stop(o.Native, Entity.Value);
        if (rc == CreaturesNative.NotFound) return false;
        Creatures.Check(rc, $"entity {Entity}: circle");
        Creatures.Changed(Entity, "Circle");
        return true;
    }

    /// <summary>The creature's circle now, ordered or its own, or null when it is gone or has no enemy AI. Server world,
    /// tick thread. Since 0.2.0-dev.33.42.</summary>
    /// <exception cref="KilnUnavailableException">kiln.creatures is missing or older than 0.2.0-dev.33.42.</exception>
    [ServerOnly]
    [TickThreadOnly]
    [RequiresCapability("kiln.creatures")]
    public CircleState? Circling
    {
        get
        {
            var t = CircleNative.Require("CreatureRef.Circling");
            var s = new CircleNative.State { Size = (uint)sizeof(CircleNative.State) };
            var rc = t->Get(Entity.Value, &s);
            if (rc == CreaturesNative.NotFound || rc == CreaturesNative.Unavailable) return null;
            Creatures.Check(rc, $"entity {Entity}: circle");
            var detail = Marshal.PtrToStringUTF8((nint)s.Detail) ?? "";
            return new CircleState((CirclePhase)s.Phase, (s.Flags & CircleNative.IsCircling) != 0, new WorldPosition(s.X, s.Y, s.Z),
                new EntityId(s.Around), s.Radius, s.Height, (CircleDirection)s.Direction, (s.Flags & CircleNative.IsFlying) != 0,
                (s.Flags & CircleNative.FightUses) != 0, (s.Flags & CircleNative.Holding) != 0, (s.Flags & CircleNative.Lost) != 0,
                (EnemyState)s.AiState, detail, s.Owner != 0 && s.Owner == _owner.Native);
        }
    }
}
