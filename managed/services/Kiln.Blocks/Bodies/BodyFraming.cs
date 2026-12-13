// SPDX-License-Identifier: MIT
using System.Numerics;
using System.Text.Json.Serialization;

namespace Kiln;

/// <summary>Visual extents in metres relative to the body's unscaled root, with +X right, +Y up and +Z forward.</summary>
/// <param name="Min">Minimum along each local axis.</param>
/// <param name="Max">Maximum along each local axis. At least one axis must have positive extent.</param>
public sealed record BodyVisualBounds([property: JsonRequired] Vector3 Min, [property: JsonRequired] Vector3 Max)
{
    internal bool IsValid => BodyPoints.Finite(Min) && BodyPoints.Finite(Max) && Min != Max &&
        Min.X <= Max.X && Min.Y <= Max.Y && Min.Z <= Max.Z;
}

/// <summary>Builds an orbit profile from body authoring data.</summary>
public static class BodyFraming
{
    /// <summary>Centres a <see cref="CameraRotationMode.FreeOrbit"/> profile on the bounds and fits their enclosing sphere.
    /// Distances are absolute metres. The camera follows the rendered transform when available and falls back to the last completed
    /// client step. The profile has no terrain collision.</summary>
    /// <param name="target">The entity to follow. <see cref="EntityId.None"/> follows the local player.</param>
    /// <param name="bounds">The author's visual envelope, including any animation or visual parts to keep in frame.</param>
    /// <param name="instanceScale">The target's total uniform scale relative to the authored body.</param>
    /// <param name="viewAngleDegrees">The smaller horizontal or vertical angle available in the view, in degrees.</param>
    /// <param name="padding">A multiplier of at least one applied to the scaled bounding sphere.</param>
    /// <param name="minimumDistance">An absolute minimum distance in metres.</param>
    /// <returns>A profile suitable for local or remote visual camera requests. Its fields may be overridden.</returns>
    public static CameraProfile Orbit(EntityId target, BodyVisualBounds bounds, float instanceScale,
        float viewAngleDegrees = 60, float padding = 1.15f, float minimumDistance = 1)
    {
        ArgumentNullException.ThrowIfNull(bounds);
        if (!bounds.IsValid) throw new ArgumentException("Visual bounds must be finite and ordered, with a positive extent.", nameof(bounds));
        if (!float.IsFinite(instanceScale) || instanceScale <= 0) throw new ArgumentOutOfRangeException(nameof(instanceScale));
        if (!float.IsFinite(viewAngleDegrees) || viewAngleDegrees is < 1 or > 179) throw new ArgumentOutOfRangeException(nameof(viewAngleDegrees));
        if (!float.IsFinite(padding) || padding < 1) throw new ArgumentOutOfRangeException(nameof(padding));
        if (!float.IsFinite(minimumDistance) || minimumDistance < 0) throw new ArgumentOutOfRangeException(nameof(minimumDistance));

        var min = bounds.Min;
        var max = bounds.Max;
        var halfScale = instanceScale / 2.0;
        var centre = new Vector3((float)(((double)min.X + max.X) * halfScale),
            (float)(((double)min.Y + max.Y) * halfScale), (float)(((double)min.Z + max.Z) * halfScale));
        var x = (double)max.X - min.X;
        var y = (double)max.Y - min.Y;
        var z = (double)max.Z - min.Z;
        var radius = Math.Sqrt(x * x + y * y + z * z) * halfScale;
        var distance = (float)Math.Max(minimumDistance, radius * padding / Math.Sin(viewAngleDegrees * Math.PI / 360));
        if (!BodyPoints.Finite(centre) || !float.IsFinite(distance) || distance <= 0)
            throw new ArgumentOutOfRangeException(nameof(instanceScale), "The derived orbit pivot or distance is outside the camera profile's range.");
        return new CameraProfile(target, distance, centre, RotationMode: CameraRotationMode.FreeOrbit);
    }
}
