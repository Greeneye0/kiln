// SPDX-License-Identifier: MIT
using System.Collections.Concurrent;
using System.Numerics;
using System.Runtime.InteropServices;

namespace Kiln;

// An immutable sample crosses from the tick thread to the world's program workers.
// The authoritative simulation uses the measured point, even when the target turns.
// Body: what the game's own rope goes to, or 0.
internal sealed record GrappleFrame(EntityId Player, ulong Sequence, ulong Id, uint Page, uint Body,
    WorldPosition Point, Vector3 Velocity, long Time)
{
    // Two 150 ms ways, the wait for a step on either side and a lost sample stay below half a second.
    internal const double Farthest = .5;
    // Metres a second. The game lets go of a moving anchor of its own above this, so its curve is made for less. Something that
    // stands and swings its head stays below, and keeps the curve, which goes over edges.
    internal const float FastFrom = 8;  // kiln-game-value: not a game value: Kiln's own limit, chosen to match the game's rule named above; nothing is read or written with it
    internal bool Fast => Velocity.LengthSquared() > FastFrom * FastFrom;
    internal WorldPosition At(double seconds) => GrappleAnchors.Ahead(Point, Velocity, Math.Clamp(seconds, 0, Farthest));

    internal void Encode(NetWriter w) => w.Entity(Player).UInt64(Sequence).UInt64(Id).UInt32(Page).UInt32(Body)
        .Position(Point).Single(Velocity.X).Single(Velocity.Y).Single(Velocity.Z).Int64(Time);

    internal static GrappleFrame Decode(ref NetReader r)
    {
        var f = new GrappleFrame(r.Entity(), r.UInt64(), r.UInt64(), r.UInt32(), r.UInt32(), r.Position3(),
            new(r.Single(), r.Single(), r.Single()), r.Int64());
        if (!f.Player.IsPlayer || !GrappleAnchors.Valid(f.Point) || !float.IsFinite(f.Velocity.LengthSquared()) ||
            f.Id != 0 && (f.Page == 0 || new EntityId(f.Page).IsPlayer))
            throw new NetFormatException("Invalid grapple point.");
        return f;
    }
}

internal sealed class GrappleStages(WorldKind world, GrappleLayout layout) : IDisposable
{
    // Only the owner of this player's slice changes the shot. Never enter a mod on a worker.
    internal sealed class Line(GrappleFrame frame, ulong session)
    {
        internal readonly ulong Session = session, Id = frame.Id;
        internal readonly uint Page = frame.Page, Body = frame.Body;
        private volatile GrappleFrame? _current = frame;
        private volatile bool _straight;
        internal GrappleFrame? Current
        {
            get => _current;
            set
            {
                if (ReferenceEquals(value, _current)) return;
                // Two in a row, because one uneven step of the server can make one frame read too fast.
                _straight = value is { Fast: true } && _current is { Fast: true } || _straight && (Taken || Held);
                _current = value;
            }
        }
        // The point is too fast for the game's curve, or was once during this pull. From the frames alone, so that the server and
        // the player's own game say the same.
        internal bool Straight => _straight;
        internal volatile bool Offered, Taken, Held, Ended;
        // Our offer lies in the game's own data, perhaps from an earlier step.
        internal volatile bool Shown;
        internal int Draining;
        internal byte? Travel;
        internal long Received, Told;
        internal WorldPosition Last = frame.Point;
        internal double Latency;
        internal WorldPosition? Aim;

        // A teleport while the point was only offered is no loss: the count is held from the throw on.
        internal void Follow(GrappleFrame frame, byte? travel)
        {
            if (!(Taken || Held)) Travel = travel;
            Current = frame;
        }

        internal bool Travelled(byte? now) => now != Travel;

        // Asked once a step after the point is gone. A retired Update gets the next run of the program to do Exit, and an offer
        // the next one to go, on a host in both worlds.
        internal bool Over(Line? prediction) =>
            !Shown && prediction is not { Shown: true } && (Ended || !(Taken || Held)) || ++Draining > 2;

        internal WorldPosition? Sample(long clock)
        {
            if (Current is not { } f) return null;
            if (Received == 0) return f.Point;
            var age = (Environment.TickCount64 - Received) / 1000d;
            if (age > 1) return null;
            var elapsed = (clock - (double)f.Time) / 1e9;
            return f.At(f.Time > 0 && elapsed is >= 0 and <= 1 ? elapsed : Latency + age);
        }
    }

    internal readonly ConcurrentDictionary<EntityId, Line> Lines = new();
    private readonly List<ProgramWrap> _wraps = [];
    private static int _installed;
    internal static bool Installed => Volatile.Read(ref _installed) != 0;
    private volatile bool _ready;

    internal bool Ready()
    {
        if (_wraps.Count == 0) Install();
        _ready = _wraps.Count == 3 && _wraps.All(w => w.State == WrapState.Active);
        return _ready;
    }

    private void Install()
    {
        var previous = ModContext.CurrentMod;
        ModContext.CurrentMod = null;  // Kiln's own: no mod's unload takes the stages along
        try
        {
            Add("hook_shot_update").BeforeEach(Before).AfterEach(After);
            Add("hook_shot_enter_exit").BeforeEach(Enter);
            Add("player_update_hookshot_targeting").AfterEach(Offer);
        }
        catch (Exception e) when (e is KilnUnavailableException or ArgumentException or InvalidOperationException)
        {
            Dispose();
        }
        finally { ModContext.CurrentMod = previous; }

        ProgramWrap Add(string program)
        {
            var result = Systems.Wrap(program, new WrapOptions { World = world });
            if (result is not { Ok: true, Wrap: { } wrap }) throw new InvalidOperationException(result.Reason);
            wrap.Disabled += _ => _ready = false;
            _wraps.Add(wrap);
            Interlocked.Increment(ref _installed);
            return wrap;
        }
    }

    public void Dispose()
    {
        _ready = false;
        Lines.Clear();
        foreach (var w in _wraps)
        {
            w.Dispose();
            Interlocked.Decrement(ref _installed);
        }
        _wraps.Clear();
    }

    private void Offer(ref EntityView e)
    {
        if (!_ready || !Lines.TryGetValue(e.Entity, out var line)) return;
        line.Offered = false;
        var input = e.ReadBytes("PlayerInput", layout.Clock + sizeof(long));
        line.Aim = line.Sample(MemoryMarshal.Read<long>(input[layout.Clock..]));
        var bars = e.ReadBytes("SlotSelection", layout.Bars + 2 * sizeof(uint));
        if (GrappleLayout.Id(bars, layout.Bars) != line.Page &&
            GrappleLayout.Id(bars, layout.Bars + sizeof(uint)) != line.Page) line.Aim = null;
        if (line.Aim == null && !line.Shown || e.ReadBytes("HookShot", layout.ShotSize)[layout.State] != layout.Invalid) return;
        var aiming = e.WriteBytesUnmarked("HookShotTargeting", layout.OfferSize);
        var targets = e.WriteBytesUnmarked("SelectedTargets", layout.SelectedSize);
        if (line.Aim is { } point) line.Shown = line.Offered = layout.Offer(aiming, targets, line.Page, point);
        else
        {
            layout.Withdraw(aiming, targets, line.Page);
            line.Shown = false;
        }
    }

    private void Enter(ref EntityView e)
    {
        if (!_ready || !Lines.TryGetValue(e.Entity, out var line) || !line.Offered || line.Current == null) return;
        line.Offered = false;
        var best = e.ReadBytes("HookShotTargeting", layout.OfferSize);
        var shot = e.WriteBytesUnmarked("HookShot", layout.ShotSize);
        if (layout.Take(shot, best, line.Page)) line.Taken = true;
    }

    // Straight at a point on a fast body the way comes from below or behind, and so through the body: the player hangs under it. So
    // the pull goes at a place above the point that comes down to it at the end. Only the pull: the rope, the mod's Arrived and
    // its ArrivalDistance go by the point itself.
    private const double Rise = .6;     // kiln-game-value: not a game value: Kiln's own choice. Metres up for each one still to go: about how steeply the game's own curve comes down
    private const double Highest = 4;   // metres up: more only takes longer
    private const double Level = 2;     // metres to go: from here at the point, or a small ArrivalDistance is never reached. The longest step at 24 m/s is 1.2 m.
    internal static WorldPosition Over(WorldPosition point, WorldPosition feet)
    {
        var left = feet.DistanceTo(point);
        return left <= Level ? point : GrappleAnchors.Ahead(point, new(0, (float)Math.Min(Rise * left, Highest), 0), 1);
    }

    private void Before(ref EntityView e)
    {
        if (!Lines.TryGetValue(e.Entity, out var line)) return;
        // Prediction can restore an earlier Update without replaying its Enter.
        if (!line.Taken && world == WorldKind.Server) return;
        var shot = e.WriteBytesUnmarked("HookShot", layout.ShotSize);
        if (layout.Matches(shot, line.Page))
            layout.Unshow(e.WriteBytesUnmarked("SelectedTargets", layout.SelectedSize), line.Page, line.Body);
        var point = !_ready || line.Current == null ? null : world == WorldKind.Server ? line.Current?.Point : line.Aim;
        if (point is { } there && line.Straight && layout.Curve >= 0 && layout.Feet >= 0 && e.Has("CurrentTransform"))
            point = Over(there, layout.FeetOf(e.ReadBytes("CurrentTransform", layout.FeetSize)));
        if (layout.Refresh(shot, line.Page, point, line.Straight)) line.Held = true;
    }

    private void After(ref EntityView e)
    {
        if (!Lines.TryGetValue(e.Entity, out var line) || !(line.Taken || line.Held)) return;
        var shot = e.ReadBytes("HookShot", layout.ShotSize);
        line.Ended = !layout.Matches(shot, line.Page) || shot[layout.State] == layout.Invalid;
        if (line.Ended) line.Taken = false;
        else if (_ready && line.Current is { } frame && (world == WorldKind.Server ? frame.Point : line.Aim) is { } point)
            layout.Show(e.WriteBytesUnmarked("SelectedTargets", layout.SelectedSize), line.Page, line.Body, point);
    }
}
