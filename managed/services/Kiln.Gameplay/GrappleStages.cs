// SPDX-License-Identifier: MIT
using System.Collections.Concurrent;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Kiln;

// An immutable sample crosses from the tick thread to the world's program workers.
// The authoritative simulation uses the measured point, even when the target turns.
internal sealed record GrappleFrame(EntityId Player, ulong Sequence, ulong Id, uint Page,
    WorldPosition Point, Vector3 Velocity, long Time)
{
    internal WorldPosition At(double seconds)
    {
        var delta = Velocity * (float)Math.Clamp(seconds, 0, .35);
        WorldPosition p = new(Point.X + delta.X, Point.Y + delta.Y, Point.Z + delta.Z);
        return GrappleAnchors.Valid(p) ? p : Point;
    }

    internal void Encode(NetWriter w) => w.Entity(Player).UInt64(Sequence).UInt64(Id).UInt32(Page)
        .Position(Point).Single(Velocity.X).Single(Velocity.Y).Single(Velocity.Z).Int64(Time);

    internal static GrappleFrame Decode(ref NetReader r)
    {
        var f = new GrappleFrame(r.Entity(), r.UInt64(), r.UInt64(), r.UInt32(), r.Position3(),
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
        internal readonly uint Page = frame.Page;
        internal volatile GrappleFrame? Current = frame;
        internal volatile bool Offered, Taken, Held, Ended;
        internal int Draining;
        internal byte? Travel;
        internal long Received;
        internal double Latency;
        internal WorldPosition? Aim;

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
        if (_wraps.Count == 0) RideSeats.AsKiln(Install);
        _ready = _wraps.Count == 3 && _wraps.All(w => w.State == WrapState.Active);
        return _ready;
    }

    private bool Install()
    {
        try
        {
            Add("hook_shot_update").BeforeEach(Before).AfterEach(After);
            Add("hook_shot_enter_exit").BeforeEach(Enter);
            Add("player_update_hookshot_targeting").AfterEach(Offer);
            return true;
        }
        catch (Exception e) when (e is KilnUnavailableException or ArgumentException or InvalidOperationException)
        {
            Dispose();
            return false;
        }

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
        var now = Unsafe.ReadUnaligned<long>(ref Unsafe.Add(ref Unsafe.AsRef(in e.Read<byte>("PlayerInput")), layout.Clock));
        line.Aim = line.Sample(now);
        if (line.Aim is not { } point ||
            Unsafe.Add(ref Unsafe.AsRef(in e.Read<byte>("HookShot")), layout.State) != layout.Invalid) return;
        ref var bars = ref Unsafe.Add(ref Unsafe.AsRef(in e.Read<byte>("SlotSelection")), layout.Bars);
        if (Unsafe.ReadUnaligned<uint>(ref bars) != line.Page &&
            Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref bars, sizeof(uint))) != line.Page) return;
        line.Offered = layout.Offer(
            MemoryMarshal.CreateSpan(ref e.WriteUnmarked<byte>("HookShotTargeting"), layout.OfferSize),
            MemoryMarshal.CreateSpan(ref e.WriteUnmarked<byte>("SelectedTargets"), layout.SelectedSize), line.Page, point);
    }

    private void Enter(ref EntityView e)
    {
        if (!_ready || !Lines.TryGetValue(e.Entity, out var line) || !line.Offered || line.Current == null) return;
        line.Offered = false;
        var best = MemoryMarshal.CreateReadOnlySpan(ref Unsafe.AsRef(in e.Read<byte>("HookShotTargeting")), layout.OfferSize);
        var shot = MemoryMarshal.CreateSpan(ref e.WriteUnmarked<byte>("HookShot"), layout.ShotSize);
        if (layout.Take(shot, best, line.Page)) line.Taken = true;
    }

    private void Before(ref EntityView e)
    {
        if (!Lines.TryGetValue(e.Entity, out var line)) return;
        var shot = MemoryMarshal.CreateSpan(ref e.WriteUnmarked<byte>("HookShot"), layout.ShotSize);
        // Prediction can restore an earlier Update without replaying its Enter.
        if (!line.Taken && world == WorldKind.Server) return;
        var point = !_ready || line.Current == null ? null : world == WorldKind.Server ? line.Current?.Point : line.Aim ?? line.Sample(0);
        if (layout.Refresh(shot, line.Page, point)) line.Held = true;
    }

    private void After(ref EntityView e)
    {
        if (!Lines.TryGetValue(e.Entity, out var line) || !(line.Taken || line.Held)) return;
        var shot = MemoryMarshal.CreateReadOnlySpan(ref Unsafe.AsRef(in e.Read<byte>("HookShot")), layout.ShotSize);
        line.Ended = !layout.Matches(shot, line.Page) || shot[layout.State] == layout.Invalid;
        if (line.Ended) line.Taken = false;
    }
}
