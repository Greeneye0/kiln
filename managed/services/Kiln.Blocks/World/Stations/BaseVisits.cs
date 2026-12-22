// SPDX-License-Identifier: MIT
// Base visits (since 0.2.0-dev.31.33, mod API 0.2.30; Living Legends' "tales of the raid" when a player comes home): a
// player walked into a base, or out of one. Kiln looks where each player in game stands about twice a second (the game's
// own base lookup by position: Bases.At), only while a handler of BaseEnteredEvent or BaseLeftEvent listens, and posts the
// change on the tick thread. No game hook: a vanilla player's walk counts the same.
namespace Kiln;

/// <summary>Why <see cref="BaseLeftEvent"/> came.</summary>
public enum BaseLeaveReason
{
    /// <summary>The player walked (or glided, or was moved) out of the base's zone.</summary>
    Moved = 0,
    /// <summary>The player left the world (a disconnect, a kick) while in the base. A world that stops posts nothing for
    /// the players still in it, and the next world's first look only learns where its players stand.</summary>
    PlayerLeft = 1,
    /// <summary>The base is gone or has another id now (an altar removed, bases merged or split): the player may still
    /// stand in what is now another base, which a <see cref="BaseEnteredEvent"/> right after says, or in none.</summary>
    BaseChanged = 2,
}

/// <summary>A player came into a base: the base whose zone holds their position is now <see cref="Base"/>. Server side,
/// posted on the tick thread at most twice a second per player. Observe only. Since mod API 0.2.30.</summary>
[ServerOnly]
public sealed class BaseEnteredEvent : KilnEvent
{
    static BaseEnteredEvent() => BaseVisits.Ensure();

    internal BaseEnteredEvent(EntityId player, BaseId @base, BaseId from, WorldPosition position)
    {
        Player = player;
        Base = @base;
        From = from;
        Position = position;
    }

    /// <summary>The player's entity.</summary>
    public EntityId Player { get; }
    /// <summary>The base they are in now.</summary>
    public BaseId Base { get; }
    /// <summary>The base they came straight from (two bases side by side), or <see cref="BaseId.None"/>.</summary>
    public BaseId From { get; }
    /// <summary>Where the player stood when Kiln saw it.</summary>
    public WorldPosition Position { get; }

    /// <summary>The player and the base, for a log line.</summary>
    public override string ToString() => $"player {Player} entered base {Base.Value}";
}

/// <summary>A player is no longer in a base: they walked out, left the world, or the base changed under them
/// (<see cref="Reason"/>). Server side, tick thread, at most twice a second per player. Observe only. Since mod API
/// 0.2.30.</summary>
[ServerOnly]
public sealed class BaseLeftEvent : KilnEvent
{
    static BaseLeftEvent() => BaseVisits.Ensure();

    internal BaseLeftEvent(EntityId player, BaseId @base, BaseId to, BaseLeaveReason reason)
    {
        Player = player;
        Base = @base;
        To = to;
        Reason = reason;
    }

    /// <summary>The player's entity.</summary>
    public EntityId Player { get; }
    /// <summary>The base they left.</summary>
    public BaseId Base { get; }
    /// <summary>The base they are in now (two bases side by side), or <see cref="BaseId.None"/>.</summary>
    public BaseId To { get; }
    /// <summary>Why.</summary>
    public BaseLeaveReason Reason { get; }

    /// <summary>The player, the base and why, for a log line.</summary>
    public override string ToString() => $"player {Player} left base {Base.Value} ({Reason})";
}

/// <summary>The watch behind the two events (tick thread).</summary>
internal static class BaseVisits
{
    public const long PollMs = 500;

    /// <summary>One player as the watch saw them.</summary>
    internal readonly record struct Seen(EntityId Player, BaseId Base, WorldPosition Position);

    internal abstract record Change;
    internal sealed record Entered(EntityId Player, BaseId Base, BaseId From, WorldPosition Position) : Change;
    internal sealed record Left(EntityId Player, BaseId Base, BaseId To, BaseLeaveReason Reason) : Change;

    private static readonly Dictionary<EntityId, BaseId> Last = [];
    private static IDisposable? _tick;
    private static long _next;
    private static readonly object Gate = new();

    internal static void Ensure()
    {
        lock (Gate)
        {
            if (_tick is not null) return;
            var outer = ModContext.CurrentMod;
            ModContext.CurrentMod = null;  // Kiln's own tick, not a mod's
            try
            {
                using var noModFlow = ModAttribution.WithoutModFlow();  // Kiln's own, never a mod's
                _tick = ServiceTick.Add("kiln base visits", static (in TickInfo _) => Pump());
            }
            finally { ModContext.CurrentMod = outer; }
        }
    }

    private static bool Listening => Events.HasSubscribers<BaseEnteredEvent>() || Events.HasSubscribers<BaseLeftEvent>();

    private static void Pump()
    {
        if (!Listening)
        {
            // a later handler starts from a fresh look (its first look posts nothing)
            Last.Clear();
            _first = true;
            return;
        }
        var now = Environment.TickCount64;
        if (now < _next) return;
        _next = now + PollMs;
        if (!Bases.Available || !Lifecycle.IsServerRunning) return;
        // another server world: its entity ids name other players, and its first look only learns
        var session = Lifecycle.ServerSession;
        if (session != _session)
        {
            _session = session;
            Last.Clear();
            _first = true;
        }
        var seen = new List<Seen>();
        var unseen = new List<EntityId>();
        try
        {
            foreach (var p in Players.All)
            {
                var at = Players.PositionOf(p.Entity) ?? p.Position;
                if (at is not { } pos)
                {
                    unseen.Add(p.Entity);  // in game without a position this look (loading, a fast travel): no change
                    continue;
                }
                seen.Add(new Seen(p.Entity, Bases.At(pos)?.Id ?? BaseId.None, pos));
            }
        }
        catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException)
        {
            return;
        }
        foreach (var c in Diff(Last, seen, first: _first, exists: static id => Bases.Get(id) is not null, unseen: unseen))
        {
            switch (c)
            {
                case Left l:
                    Events.Post(new BaseLeftEvent(l.Player, l.Base, l.To, l.Reason));
                    break;
                case Entered e:
                    Events.Post(new BaseEnteredEvent(e.Player, e.Base, e.From, e.Position));
                    break;
            }
        }
        _first = false;
    }

    private static bool _first = true;
    private static long _session = long.MinValue;

    /// <summary>The changes from what the watch knew (<paramref name="last"/>: player -> base, updated in place) to this
    /// look. A player seen for the first time in a base (a join): entered. A player no longer in game who was in a base:
    /// left (PlayerLeft); one in game without a position this look (<paramref name="unseen"/>) changes nothing. A base the
    /// player left that no longer exists (<paramref name="exists"/> says no): BaseChanged, whether they stand in another
    /// or in none; else Moved. The first look (<paramref name="first"/>) only learns. Pure apart from
    /// <paramref name="last"/>; for the tests.</summary>
    internal static List<Change> Diff(Dictionary<EntityId, BaseId> last, IReadOnlyList<Seen> now, bool first, Func<BaseId, bool>? exists = null,
        IReadOnlyCollection<EntityId>? unseen = null)
    {
        var changes = new List<Change>();
        var present = new HashSet<EntityId>(unseen ?? []);
        foreach (var s in now)
        {
            present.Add(s.Player);
            var known = last.TryGetValue(s.Player, out var had);
            last[s.Player] = s.Base;
            if (first || (known && had == s.Base)) continue;
            if (known && !had.IsNone)
            {
                var gone = exists is not null && !exists(had);
                changes.Add(new Left(s.Player, had, s.Base, gone ? BaseLeaveReason.BaseChanged : BaseLeaveReason.Moved));
            }
            if (!s.Base.IsNone) changes.Add(new Entered(s.Player, s.Base, known ? had : BaseId.None, s.Position));
        }
        foreach (var (player, b) in last.ToList())
        {
            if (present.Contains(player)) continue;
            last.Remove(player);
            if (!first && !b.IsNone) changes.Add(new Left(player, b, BaseId.None, BaseLeaveReason.PlayerLeft));
        }
        return changes;
    }
}
