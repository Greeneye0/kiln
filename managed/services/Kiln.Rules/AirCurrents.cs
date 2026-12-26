// SPDX-License-Identifier: MIT
namespace Kiln;

/// <summary>A vertical current in world metres. Round unless <see cref="HalfDepth"/> is set. Since 1.0.</summary>
/// <param name="Foot">Centre at ground level.</param>
/// <param name="Ceiling">Top Y in world metres, above Foot.Y.</param>
/// <param name="Radius">Radius in metres, or half the width along X for a box.</param>
/// <param name="Speed">Metres per second of air, negative for a downdraft.</param>
/// <param name="Duration">Seconds from start to end, including the ramps.</param>
public sealed record AirColumn(WorldPosition Foot, double Ceiling, double Radius, double Speed, double Duration)
{
    /// <summary>Half the length along Z for a box. Null for a circle.</summary>
    public double? HalfDepth { get; init; }
    /// <summary>Metres inside the side wall over which the speed rises linearly from zero.</summary>
    public double SoftEdge { get; init; }
    /// <summary>Seconds from zero to full speed.</summary>
    public double RampIn { get; init; }
    /// <summary>Seconds from full speed to zero.</summary>
    public double RampOut { get; init; }
    /// <summary>Seconds to wait after the network lead before starting. The previous version ends when the new one starts.</summary>
    public double Delay { get; init; }

    internal bool Valid => double.IsFinite(Foot.X) && double.IsFinite(Foot.Y) && double.IsFinite(Foot.Z) &&
        double.IsFinite(Ceiling) && Ceiling > Foot.Y && double.IsFinite(Radius) && Radius > 0 &&
        (HalfDepth is not { } depth || double.IsFinite(depth) && depth > 0) && double.IsFinite(Speed) &&
        double.IsFinite(Duration) && Duration > 0 && double.IsFinite(SoftEdge) && SoftEdge >= 0 &&
        double.IsFinite(RampIn) && RampIn >= 0 && double.IsFinite(RampOut) && RampOut >= 0 &&
        double.IsFinite(Delay) && Delay >= 0;

    internal void Check()
    {
        if (!Valid) throw new ArgumentException("Use finite values, a ceiling above the foot, positive dimensions and duration, and nonnegative edge, ramps and delay.");
        if ((Math.Abs(Speed) > 24 || Ceiling - Foot.Y > 60 || Radius > 5 || HalfDepth > 6 ||
            Duration > 10 || SoftEdge > 2 || RampIn > 1 || RampOut > 1 || Delay > 1) &&
            Interlocked.Exchange(ref AirRuntime.Warned, 1) == 0)
            RulesRuntime.Log(LogLevel.Warn, "An air current is larger, faster or longer than the ones Kiln was tested with. It still runs. The air currents guide has the numbers. This line comes once per world.");
    }
}

/// <summary>Whether a player's game can follow the server's air currents. Since 1.0.</summary>
public enum AirSupport
{
    /// <summary>Waiting for the player's game or for its movement stage to start.</summary>
    Pending,
    /// <summary>No matching Kiln, channel or movement stage.</summary>
    Unavailable,
    /// <summary>The game supports currents and has confirmed any required movement stage.</summary>
    Ready,
}

/// <summary>A current the server scheduled. The clock counts 60ths of a second, extended through wrap. Since 1.0.</summary>
public sealed class AirCurrentInfo
{
    internal AirCurrentInfo(ulong id, string owner, AirColumn column, long start, IReadOnlyList<EntityId>? players)
        => (Id, Owner, Column, StartClock, Players) = (id, owner, column, start, players);
    /// <summary>Stable through updates and unique in this process.</summary>
    public ulong Id { get; }
    /// <summary>The mod that created the current.</summary>
    public string Owner { get; }
    /// <summary>The latest order.</summary>
    public AirColumn Column { get; }
    /// <summary>First input clock of that order.</summary>
    public long StartClock { get; }
    /// <summary>First clock after its duration.</summary>
    public long EndClock => AirTimeline.After(StartClock, Column.Duration);
    /// <summary>The original players, limited to those connections. Null for everyone.</summary>
    public IReadOnlyList<EntityId>? Players { get; }
}

/// <summary>The last movement step and the checks for this connection. Since 1.0.</summary>
public sealed class AirReading
{
    internal AirReading(AirSupport support, AirSample sample, long mismatches, AirSample? predicted)
        => (Support, Clock, CurrentId, Speed, Lift, Disagreements, PredictedLift) =
            (support, sample.Clock, sample.Id, sample.Speed, sample.Lift, mismatches, predicted?.Lift);
    /// <summary>Whether this player's game applies currents.</summary>
    public AirSupport Support { get; }
    /// <summary>The step's input clock (60 Hz). Zero before a reading.</summary>
    public long Clock { get; }
    /// <summary>The strongest current at this step, or zero outside the air or with the wing closed.</summary>
    public ulong CurrentId { get; }
    /// <summary>Signed speed of this current after the edge and ramps, in metres per second.</summary>
    public double Speed { get; }
    /// <summary>Signed metres added before the game's collision check, limited at the ground or ceiling.</summary>
    public double Lift { get; }
    /// <summary>The first prediction of that step's lift in metres, when a matching report has arrived.</summary>
    public double? PredictedLift { get; }
    /// <summary>Matching input steps with different contributions, counted once per step since joining.</summary>
    public long Disagreements { get; }
}

/// <summary>Control of a scheduled current. Disposal, expiry, world close and mod unload end it. Since 1.0.</summary>
public sealed class AirCurrent : IDisposable
{
    internal AirCurrent(AirCurrentInfo info) => Info = info;
    internal Action? Detach;
    internal bool Ended;
    /// <summary>The most recent order, including its start and end clocks.</summary>
    public AirCurrentInfo Info { get; internal set; }
    /// <summary>True while scheduled, including before the start.</summary>
    public bool Active => !Volatile.Read(ref Ended);
    /// <summary>Replace the column on the same connections, with a new start and duration. False after it ends.</summary>
    [TickThreadOnly]
    public bool Update(AirColumn column)
    {
        ArgumentNullException.ThrowIfNull(column);
        if (!Active || !ModContext.TryCallerOrRetired("AirCurrent.Update", out _)) return false;
        Game.AssertTickThread();
        column.Check();
        return AirRuntime.Change(this, column);
    }

    /// <summary>Withdraw the order. Both sides stop at the same announced step after the network lead.</summary>
    public void Dispose() => AirRuntime.End(this);
}

/// <summary>World currents for open gliders. Since 1.0. No order or velocity is saved.</summary>
public static class AirCurrents
{
    /// <summary>Availability of the local movement stage and its clock.</summary>
    public const string Capability = "rules.air_currents";

    /// <summary>Schedule on the server. Omit players for everyone, including later arrivals. A named player means
    /// this connection only. The strongest absolute speed wins, with the oldest current winning ties.</summary>
    [ServerOnly, TickThreadOnly, RequiresCapability(Capability)]
    public static AirCurrent Create(AirColumn column, IEnumerable<EntityId>? players = null)
    {
        ArgumentNullException.ThrowIfNull(column);
        if (!ModContext.TryCallerOrRetired("AirCurrents.Create", out var mod) || mod is { Alive: false })
            return new(new(0, mod?.Info.Id ?? "", column, 0, null)) { Ended = true };
        Game.AssertTickThread();
        column.Check();
        return AirRuntime.Create(column, players?.Distinct().ToArray(), mod);
    }

    /// <summary>All live orders, including those announced for a future step.</summary>
    [ServerOnly, TickThreadOnly]
    public static IReadOnlyList<AirCurrentInfo> All => AirRuntime.List(null);
    /// <summary>The calling mod's live orders.</summary>
    [ServerOnly, TickThreadOnly]
    public static IReadOnlyList<AirCurrentInfo> Own => ModContext.TryCallerOrRetired("AirCurrents.Own", out var mod)
        ? AirRuntime.List(mod?.Info.Id ?? "kiln") : [];

    /// <summary>Read a player's support, current and contribution. On a joined client, only its own prediction is known.</summary>
    [TickThreadOnly]
    public static AirReading For(EntityId player)
    {
        Game.AssertTickThread();
        return AirRuntime.Read(player);
    }
}
