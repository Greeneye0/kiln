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
    /// <summary>Metres below the ceiling over which the speed falls linearly to zero, up or down. A glider then
    /// settles where the air is as strong as its own sink. Zero keeps the full speed up to the ceiling.</summary>
    public double SoftTop { get; init; }
    /// <summary>Metres above the foot over which the speed rises linearly from zero, up or down. Zero gives the
    /// full speed from the ground on. Where both ends reach, the weaker one counts.</summary>
    public double SoftBottom { get; init; }
    /// <summary>Seconds from zero to full speed.</summary>
    public double RampIn { get; init; }
    /// <summary>Seconds from full speed to zero.</summary>
    public double RampOut { get; init; }
    /// <summary>Seconds from the call to the start. Anything shorter than <see cref="AirCurrents.Notice"/>,
    /// zero included, starts after the notice. The previous version ends when the new one starts.</summary>
    public double Delay { get; init; }

    internal bool Valid => double.IsFinite(Foot.X) && double.IsFinite(Foot.Y) && double.IsFinite(Foot.Z) &&
        double.IsFinite(Ceiling) && Ceiling > Foot.Y && double.IsFinite(Radius) && Radius > 0 &&
        (HalfDepth is not { } depth || double.IsFinite(depth) && depth > 0) && double.IsFinite(Speed) &&
        double.IsFinite(Duration) && Duration > 0 && double.IsFinite(SoftEdge) && SoftEdge >= 0 &&
        double.IsFinite(SoftTop) && SoftTop >= 0 && double.IsFinite(SoftBottom) && SoftBottom >= 0 &&
        double.IsFinite(RampIn) && RampIn >= 0 && double.IsFinite(RampOut) && RampOut >= 0 &&
        double.IsFinite(Delay) && Delay >= 0;

    internal void Check()
    {
        if (!Valid) throw new ArgumentException("Use finite values, a ceiling above the foot, positive dimensions and duration, and nonnegative edges, ramps and delay.");
        if ((Math.Abs(Speed) > 24 || Ceiling - Foot.Y > 60 || Radius > 15 || HalfDepth > 15 ||
            Duration > 60 || SoftEdge > 10 || SoftTop > 10 || SoftBottom > 10 || RampIn > 3 || RampOut > 3 || Delay > 10) &&
            Interlocked.Exchange(ref AirRuntime.Warned, 1) == 0)
            RulesRuntime.Log(LogLevel.Warn, "An air current is larger, faster or longer than the ones Kiln was tested with. It still runs. The air currents guide has the numbers. This line comes once per world.");
    }
}

/// <summary>Whether a player's game can follow the server's air currents. Since mod API 0.2.80 (0.2.0-dev.33.37).</summary>
public enum AirSupport
{
    /// <summary>Waiting for the player's game or for its movement stage to start.</summary>
    Pending,
    /// <summary>No matching Kiln, channel or movement stage.</summary>
    Unavailable,
    /// <summary>The game supports currents and has confirmed any required movement stage.</summary>
    Ready,
}

/// <summary>A current the server scheduled. Clocks count 60ths of a second on the scale of
/// <see cref="AirCurrents.Clock"/>. Since mod API 0.2.80 (0.2.0-dev.33.37).</summary>
public sealed class AirCurrentInfo
{
    internal AirCurrentInfo(ulong id, string owner, AirColumn column, long start, IReadOnlyList<EntityId>? players)
        : this(id, owner, column, start, AirTimeline.After(start, column.Duration), false, players) { }
    internal AirCurrentInfo(ulong id, string owner, AirColumn column, long start, long end, bool withdrawn,
        IReadOnlyList<EntityId>? players) =>
        (Id, Owner, Column, StartClock, EndClock, Withdrawn, Players) = (id, owner, column, start, end, withdrawn, players);
    /// <summary>Stable through updates and unique in this process.</summary>
    public ulong Id { get; }
    /// <summary>The mod that created the current.</summary>
    public string Owner { get; }
    /// <summary>Its shape, strength and times.</summary>
    public AirColumn Column { get; }
    /// <summary>The first clock it blows.</summary>
    public long StartClock { get; }
    /// <summary>The first clock it no longer blows: after its duration, or sooner when it was withdrawn or a later
    /// version takes over. At or before <see cref="StartClock"/> means it was withdrawn and never blows.</summary>
    public long EndClock { get; }
    /// <summary>The current was called off, so <see cref="EndClock"/> can come before the end of its duration.</summary>
    public bool Withdrawn { get; }
    /// <summary>The original players, limited to those connections. Null for everyone. In
    /// <see cref="AirCurrents.AnnouncedTo"/> only that player, since the other names stay on the server.</summary>
    public IReadOnlyList<EntityId>? Players { get; }
}

/// <summary>The last movement step and the checks for this connection. Since mod API 0.2.80 (0.2.0-dev.33.37).</summary>
public sealed class AirReading
{
    internal AirReading(AirSupport support, AirSample sample, long mismatches, AirSample? predicted)
        => (Support, Clock, Ticks, CurrentId, Speed, Lift, Disagreements, PredictedLift) =
            (support, sample.Clock, (int)sample.Ticks, sample.Id, sample.Speed, sample.Lift, mismatches, predicted?.Lift);
    /// <summary>Whether this player's game applies currents.</summary>
    public AirSupport Support { get; }
    /// <summary>The step's last input clock (60 Hz). Zero without a reading.</summary>
    public long Clock { get; }
    /// <summary>How long the step was, in 60ths of a second: one to three. Zero without a reading, which is before
    /// the first step and while the wing is closed.</summary>
    public int Ticks { get; }
    /// <summary>The strongest current at the step's last clock with air, or zero outside the air.</summary>
    public ulong CurrentId { get; }
    /// <summary>Signed speed of that current at that one clock, in metres per second, after the edges and ramps and
    /// before the limit at the ground or ceiling. Clocks of the step without air don't lower it. How fast the air
    /// really moved the glider is <see cref="LiftRate"/>.</summary>
    public double Speed { get; }
    /// <summary>Signed metres added over the whole step, all <see cref="Ticks"/> of it, before the game's collision
    /// check and limited at the ground or ceiling.</summary>
    public double Lift { get; }
    /// <summary><see cref="Lift"/> as metres per second over the step, so Lift * 60 / Ticks. Zero without a reading.
    /// Compare this one with a glider's sink: it climbs while the rate is higher.</summary>
    public double LiftRate => Ticks == 0 ? 0 : Lift * 60 / Ticks;
    /// <summary>The first prediction of that same step's lift in metres, when a matching report has arrived.</summary>
    public double? PredictedLift { get; }
    /// <summary>Matching input steps with different contributions, counted once per step since joining.</summary>
    public long Disagreements { get; }
}

/// <summary>Control of a scheduled current. Disposal, expiry, world close and mod unload end it. Since mod API 0.2.80 (0.2.0-dev.33.37).</summary>
public sealed class AirCurrent : IDisposable
{
    internal AirCurrent(AirCurrentInfo info) => Info = info;
    internal Action? Detach;
    internal bool Ended;
    /// <summary>The most recent order. After <see cref="Dispose"/> its EndClock is the clock both sides stop at.</summary>
    public AirCurrentInfo Info { get; internal set; }
    /// <summary>True while scheduled, including before the start.</summary>
    public bool Active => !Volatile.Read(ref Ended);
    /// <summary>Replace the column on the same connections, with a new start and duration. What blows now goes on
    /// until <see cref="AirCurrents.Notice"/> or the new Delay has passed. False after it ends.</summary>
    [TickThreadOnly]
    public bool Update(AirColumn column)
    {
        ArgumentNullException.ThrowIfNull(column);
        if (!Active || !ModContext.TryCallerOrRetired("AirCurrent.Update", out _)) return false;
        Game.AssertTickThread();
        column.Check();
        return AirRuntime.Change(this, column);
    }

    /// <summary>Withdraw the order. Air that hasn't started never does, and the server lifts nobody. Air that blows
    /// goes on for <see cref="AirCurrents.Notice"/> so that both sides stop at the same clock. Any thread.</summary>
    public void Dispose() => AirRuntime.End(this);
}

/// <summary>World currents for open gliders. No order or velocity is saved. Since mod API 0.2.80 (0.2.0-dev.33.37).</summary>
public static class AirCurrents
{
    /// <summary>Availability of the local movement stage and its clock.</summary>
    public const string Capability = "rules.air_currents";

    /// <summary>Seconds between a call and the moment it counts, which every player's game needs to hear of it in time.
    /// A new current, an update and the end of air that blows all wait at least this long.</summary>
    public static double Notice => AirRuntime.Lead / 60d;

    /// <summary>The clock now, in 60ths of a second, on the scale of <see cref="AirCurrentInfo.StartClock"/> and
    /// <see cref="AirCurrentInfo.EndClock"/>. On a server it is the server's, on a joined game the one its own glider
    /// is at, a little ahead of the server by the way there. Zero without a server world, and on a joined game while
    /// nothing is announced. Any thread. Off the tick thread it can be a step old.</summary>
    public static long Clock => AirRuntime.Clock();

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

    /// <summary>What a player's game was told and hasn't ended yet, first start first, for drawing it where it blows.
    /// A joined game knows only its own <see cref="Client.LocalPlayer"/>. A server or host can ask for anybody. A current
    /// meant for other players is never in it. During an update both versions are listed, with the same Id, the first
    /// ending where the next starts. Withdrawn air stays until its EndClock when it blows and is gone at once when it
    /// hasn't started. Empty for a game that can't follow currents. Any thread.</summary>
    public static IReadOnlyList<AirCurrentInfo> AnnouncedTo(EntityId player) => AirRuntime.Announced(player);

    /// <summary>All live orders, including those announced for a future step. Withdrawn ones are left out at once.</summary>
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
