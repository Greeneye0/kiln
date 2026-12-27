// SPDX-License-Identifier: MIT
using System.Numerics;

namespace Kiln;

// How fast a point goes. The game moves a body by whole pieces of 1/120 s. When a step takes long, the clock counts it at once and
// the body makes up for it a step or two later, so the way and the time of one step don't belong together: on a busy server a
// body at 24 m/s read anything from 0 to 120. While the steps are alike the last one is right, also for a body that speeds up.
// After a longer or shorter one it is the mean over a tenth of a second, until the steps have been alike for that long.
internal sealed class GrappleSpeed(WorldPosition start)
{
    private const double Window = .1;
    private const int Alike = 6;                        // a tenth of a second of 60 steps a second
    private const double Same = .004;                   // seconds: the clock counts in 1/60
    private readonly (Vector3 Way, double Time)[] _steps = new (Vector3, double)[12];
    private WorldPosition _last = start;
    private int _count, _alike;

    internal Vector3 Step(WorldPosition now, double dt)
    {
        var way = GrappleAnchors.Way(_last, now);
        _last = now;
        _alike = _count > 0 && Math.Abs(dt - _steps[(_count - 1) % _steps.Length].Time) < Same ? _alike + 1 : 1;
        _steps[_count++ % _steps.Length] = (way, dt);
        var time = dt;
        if (_alike < Alike)
            for (var back = 2; back <= Math.Min(_count, _steps.Length) && time < Window - Same; ++back)
            {
                var step = _steps[(_count - back) % _steps.Length];
                (way, time) = (way + step.Way, time + step.Time);
            }
        return way / (float)time;
    }
}
