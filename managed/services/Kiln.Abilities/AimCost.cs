// SPDX-License-Identifier: MIT
// What kiln.AimPoint's cache costs in a real world, said once a world in kiln.log. The host's "handlers by time" gives the
// whole step only, and no test shows how it splits: the rays are the game's, and a look at who is there walks the game's whole
// entity map. After its steps are counted nothing is timed any more.
using System.Diagnostics;

namespace Kiln;

/// <summary>The time of a world's first refreshes: the rays, the looks at who has a Faction, the reads near a view. Tick thread.</summary>
internal sealed class AimCost
{
    /// <summary>How many refreshes are timed, about a minute's.</summary>
    internal const int Steps = 3000;

    private int _steps = Steps, _rays, _looks, _seen;
    private long _all, _ray, _look, _near;
    private AimQueries? _timedSource, _timedWrapped;

    /// <summary>The world's line is written (or no world was started): nothing to time.</summary>
    internal bool Told => _steps >= Steps;

    /// <summary>Another world: count from its first step.</summary>
    internal void Start()
    {
        _steps = _rays = _looks = _seen = 0;
        _all = _ray = _look = _near = 0;
    }

    /// <summary><paramref name="queries"/>, each call timed. Cached per source instance; kept lambda-free on the fast path
    /// so Roslyn does not hoist a closure display class into every step.</summary>
    internal AimQueries Timed(AimQueries queries) =>
        ReferenceEquals(_timedSource, queries) && _timedWrapped is not null ? _timedWrapped : WrapTimed(queries);

    private AimQueries WrapTimed(AimQueries queries)
    {
        _timedSource = queries;
        _timedWrapped = new AimQueries(
            (start, end) =>
            {
                var t = Stopwatch.GetTimestamp();
                try { return queries.Raycast(start, end); }
                finally { Ray(t); }
            },
            from =>
            {
                var t = Stopwatch.GetTimestamp();
                try { return queries.Below(from); }
                finally { Ray(t); }
            },
            (who, start, direction, length) =>
            {
                var looks = AimScan.Cache.Looks;
                var t = Stopwatch.GetTimestamp();
                var met = queries.FirstBody(who, start, direction, length);
                t = Stopwatch.GetTimestamp() - t;
                if (AimScan.Cache.Looks == looks)
                {
                    _near += t;
                    return met;
                }
                _look += t;
                _looks++;
                _seen = AimScan.Cache.Seen;
                return met;
            });
        return _timedWrapped;
    }

    private void Ray(long began)
    {
        _ray += Stopwatch.GetTimestamp() - began;
        _rays++;
    }

    /// <summary>A refresh ended after <paramref name="ticks"/> (Stopwatch); the last one timed writes the line.</summary>
    internal void Step(long ticks)
    {
        _all += ticks;
        if (++_steps < Steps) return;
        static double Ms(long t, int over) => over == 0 ? 0 : t * 1000.0 / Stopwatch.Frequency / over;
        Backend.Current.Log(0, LogLevel.Info, string.Create(System.Globalization.CultureInfo.InvariantCulture,
            $"kiln.abilities: aim points: the first {Steps} steps here took {Ms(_all, Steps):0.000} ms each: rays {Ms(_ray, Steps):0.000} ms ({_rays / (double)Steps:0.0} a step), who is near {Ms(_near, Steps):0.000} ms; {_looks} looks at who is there took {Ms(_look, _looks):0.000} ms each (last: {_seen} creatures and players)"));
    }
}
