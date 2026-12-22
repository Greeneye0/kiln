// SPDX-License-Identifier: MIT
using System.Numerics;
using Kiln;

namespace Paperwing;

// The flying itself, like a paper plane: a dive gains speed, a climb costs it, and the air takes a little all the time.
// Kiln moves the creature at the velocity this answers, with no smoothing or limits of its own.
internal static class Glide
{
    internal const float Slowest = 6, Fastest = 40;

    // The take-off at a run keeps the ground speed and adds a climb.
    internal static Vector3 Launch(Vector3 ground, Vector3 look)
    {
        var level = new Vector3(ground.X, 0, ground.Z);
        if (level.Length() < Slowest)
        {
            var flat = new Vector3(look.X, 0, look.Z);
            level = (flat.LengthSquared() > 0.01f ? Vector3.Normalize(flat) : Vector3.UnitZ) * Slowest;
        }
        return level with { Y = 4 };
    }

    // Fly where the rider looks. Without a look, keep the way.
    internal static Vector3 Next(Vector3 way, Vector3 look, float seconds)
    {
        var aim = look.LengthSquared() > 0.01f ? Vector3.Normalize(look)
            : way.LengthSquared() > 0.01f ? Vector3.Normalize(way) : Vector3.UnitZ;
        var speed = Math.Clamp(way.Length() - (aim.Y * 9.8f + 0.4f) * seconds, Slowest, Fastest);
        return aim * speed;
    }

    // Which of the graph's states shows this way of flying.
    internal static string Look(Vector3 way) =>
        way.Length() < 8 ? "Hover" : way.Y > 0.15f * way.Length() ? "Flap" : "Glide";

    // Run a fast arrival off; set a slow one down on the spot.
    internal static LandingStyle LandingFor(float levelSpeed) => levelSpeed > 4 ? LandingStyle.Running : LandingStyle.Settle;
}
