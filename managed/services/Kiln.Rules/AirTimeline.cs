// SPDX-License-Identifier: MIT
namespace Kiln;

// Owner and Named are what the player's side may know about the order. A withdrawal carries neither.
internal readonly record struct AirChange(ulong Id, long At, AirColumn? Column, string Owner = "", bool Named = false);
internal readonly record struct AirSample(long Clock, uint Ticks, ulong Id, double Speed, long Units)
{
    internal const double Scale = 4294967296d; // metres to the game's signed 32.32 position
    internal double Lift => Units / Scale;
}

// Each edit closes the previous interval, including a previously scheduled version that has not
// started yet. Never resolve an old input against the latest order. Only the tick thread edits.
internal sealed class AirTimeline
{
    private readonly record struct Version(AirChange Change, long End, bool Withdrawn = false);
    private readonly List<Version> _versions = [];
    internal bool Empty => _versions.Count == 0;
    internal bool ExtendsPast(long clock)
    {
        foreach (var v in _versions)
            if (v.End > clock) return true;
        return false;
    }
    internal static long Near(uint clock, long reference) => reference + unchecked((int)(clock - (uint)reference));
    internal static long After(long clock, double seconds)
    {
        var ticks = Math.Ceiling(seconds * 60);
        return ticks >= long.MaxValue - clock ? long.MaxValue : clock + (long)ticks;
    }

    internal void Put(AirChange change)
    {
        for (var i = _versions.Count - 1; i >= 0; i--)
        {
            var v = _versions[i];
            if (v.Change.Id != change.Id) continue;
            if (v.Change.At >= change.At) _versions.RemoveAt(i);
            else _versions[i] = v with { End = Math.Min(v.End, change.At), Withdrawn = change.Column == null };
        }
        if (change.Column is { } c) _versions.Add(new(change, After(change.At, c.Duration)));
    }

    internal void Trim(long before) => _versions.RemoveAll(v => v.End <= before);

    /// <summary>What is still to come or running at <paramref name="now"/>, in the order it starts.</summary>
    internal AirCurrentInfo[] Announced(long now, EntityId player)
    {
        var rows = new List<AirCurrentInfo>();
        foreach (var v in _versions)
            if (v.End > now)
                rows.Add(new(v.Change.Id, v.Change.Owner, v.Change.Column!, v.Change.At, v.End, v.Withdrawn,
                    v.Change.Named ? [player] : null));
        return [.. rows.OrderBy(r => r.StartClock).ThenBy(r => r.Id)];
    }

    // A dedicated server can group up to three clocks. Sample each clock so a boundary
    // inside that group contributes only its share. Floor/ceiling only limit our own part.
    internal AirSample At(long clock, uint ticks, WorldPosition p, long from = long.MinValue, Span<AirSample> steps = default)
    {
        long units = 0;
        double speed = 0;
        ulong id = 0;
        for (var i = (int)ticks - 1; i >= 0; i--)
        {
            var at = clock - i;
            if (!steps.IsEmpty) steps[(int)ticks - 1 - i] = new(at, 1, 0, 0, 0);
            if (at < from) continue;
            var y = p.Y + units / AirSample.Scale;
            double best = 0, limit = 0;
            ulong winner = 0;
            foreach (var v in _versions)
            {
                if (at < v.Change.At || at >= v.End) continue;
                var c = v.Change.Column!;
                if (y < c.Foot.Y || y > c.Ceiling || (c.Speed > 0 ? y == c.Ceiling : y == c.Foot.Y)) continue;
                var x = Math.Abs(p.X - c.Foot.X);
                var z = Math.Abs(p.Z - c.Foot.Z);
                var edge = c.HalfDepth is { } depth ? Math.Min(c.Radius - x, depth - z)
                    : c.Radius - double.Hypot(x, z);
                if (edge <= 0) continue;
                var factor = c.SoftEdge > 0 ? Math.Min(1, edge / c.SoftEdge) : 1;
                var rise = c.SoftTop > 0 ? Math.Min(1, (c.Ceiling - y) / c.SoftTop) : 1;
                if (c.SoftBottom > 0) rise = Math.Min(rise, (y - c.Foot.Y) / c.SoftBottom);
                var ramp = c.RampIn > 0 ? Math.Min(1, (at - v.Change.At) / 60d / c.RampIn) : 1;
                if (c.RampOut > 0) ramp = Math.Min(ramp, (After(v.Change.At, c.Duration) - at) / 60d / c.RampOut);
                var value = c.Speed * factor * rise * ramp;
                if (Math.Abs(value) < Math.Abs(best) || (Math.Abs(value) == Math.Abs(best) && v.Change.Id >= winner)) continue;
                best = value;
                winner = v.Change.Id;
                limit = value > 0 ? c.Ceiling - y : y - c.Foot.Y;
            }
            if (winner == 0) continue;
            var dy = Math.CopySign(Math.Min(Math.Abs(best) / 60, limit), best) * AirSample.Scale;
            if (Math.Abs(dy) >= long.MaxValue) continue; // not representable in this transform
            var total = (Int128)units + (long)dy;
            if (total > long.MaxValue || total < long.MinValue) continue;
            if (!steps.IsEmpty) steps[(int)ticks - 1 - i] = new(at, 1, winner, best, (long)dy);
            units = (long)total;
            id = winner;
            speed = best;
        }
        return new(clock, ticks, id, speed, units);
    }
}

// A single connection. Server and prediction on a host share the schedule, never the last reading.
// Only clocks seen on BOTH sides count, and a replay cannot count the same step twice.
internal sealed class AirPilot(ulong session, long from = 0, long mismatches = 0)
{
    internal readonly ulong Session = session;
    internal readonly long From = from;
    internal readonly AirTimeline Plan = new();
    internal bool Confirmed { get; private set; }
    internal long Mismatches { get; private set; } = mismatches;
    internal AirSample Last, Predicted;
    private const int Window = 256;
    private readonly AirSample[] _server = new AirSample[Window], _client = new AirSample[Window];
    private readonly Queue<AirSample> _samples = new();
    internal bool Urgent
    {
        get
        {
            if (_samples.Count >= AirWire.Batch / 2) return true;
            foreach (var s in _samples)
                if (s.Id != 0) return true;
            return false;
        }
    }

    internal bool Confirm(ulong token) => token == Session && (Confirmed = true);

    internal AirSample Move(bool prediction, long clock, uint ticks, WorldPosition p, bool open, bool report = false)
    {
        Span<AirSample> parts = stackalloc AirSample[3];
        var s = Confirmed && open ? Plan.At(clock, ticks, p, From, parts) : new AirSample(clock, ticks, 0, 0, 0);
        if (prediction) Predicted = s;
        else Last = s;
        for (var i = 0; Confirmed && i < ticks; ++i)
        {
            var part = open ? parts[i] : new AirSample(clock - ticks + 1 + i, 1, 0, 0, 0);
            if (!Compare(prediction, part) || !prediction || !report) continue;
            if (_samples.Count >= Window) _samples.Dequeue();
            _samples.Enqueue(part);
        }
        return s;
    }

    internal bool Compare(bool prediction, AirSample sample)
    {
        var own = prediction ? _client : _server;
        var row = (int)(sample.Clock & (Window - 1));
        if (own[row].Ticks != 0 && own[row].Clock >= sample.Clock) return false;
        own[row] = sample;
        var other = (prediction ? _server : _client)[row];
        if (other.Clock == sample.Clock && other.Ticks == sample.Ticks &&
            (other.Units != sample.Units || other.Id != sample.Id)) Mismatches++;
        return true;
    }

    internal AirSample? Matching()
    {
        if (Last.Ticks == 0) return null;
        long units = 0;
        for (var i = 0; i < Last.Ticks; ++i)
        {
            var clock = Last.Clock - i;
            var s = _client[clock & (Window - 1)];
            if (s.Ticks == 0 || s.Clock != clock) return null;
            units += s.Units;
        }
        return Last with { Units = units };
    }

    internal AirSample[] TakeSamples()
    {
        var samples = new AirSample[Math.Min(AirWire.Batch, _samples.Count)];
        for (var i = 0; i < samples.Length; i++) samples[i] = _samples.Dequeue();
        return samples;
    }
}
