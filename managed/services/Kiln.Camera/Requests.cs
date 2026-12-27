// SPDX-License-Identifier: MIT
// A CameraOverride as the native request: checked here first, so a mistake is an ArgumentException that names the
// member, not a bare "invalid argument" from the service. The rules are the service's (native/services/camera/state.cpp,
// validate): the two must agree, and Kiln.Camera.Tests holds this side to the numbers.
using System.Numerics;

namespace Kiln;

/// <summary>A checked request: the native struct and the keys it points to while it is pinned.</summary>
internal readonly struct CameraBuilt(CameraNative.Request request, CameraNative.Key[] keys)
{
    public readonly CameraNative.Request Request = request;
    public readonly CameraNative.Key[] Keys = keys;
    public uint Parts => Request.Parts;
    public bool IsMode => (Request.Parts & CameraNative.PartMode) != 0;
}

internal static class CameraRequests
{
    public const int DefaultDurationMs = 10_000;
    // Only guards that protect the game (0.2.0-dev.31.25: no arbitrary limits): finite numbers, the world bound on positions
    // (the engine's 32.32 metres and float maths; native cam_math.h says why), unit rotations, a lens the projection takes.
    private const double MaxMetres = 1_000_000;
    private const float MinLensDegrees = 1, MaxLensDegrees = 179;  // inside the 0.01 rad margin from 0 and 180 degrees

    /// <exception cref="ArgumentException">The request is not one the service takes.</exception>
    public static CameraBuilt Build(CameraOverride request, CameraEndpoint endpoint, EntityId player, string api)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException Bad(string what) => new($"{api}: {what}", nameof(request));

        var r = new CameraNative.Request { Endpoint = (uint)endpoint, Player = player.Value };
        r.Profile.Qw = 1;
        if (request.Mode is not null) r.Parts |= CameraNative.PartMode;
        if (request.Path is not null) r.Parts |= CameraNative.PartPath;
        if (request.Profile is not null) r.Parts |= CameraNative.PartProfile;
        if (request.Shake is not null) r.Parts |= CameraNative.PartShake;
        if (request.Lens is not null) r.Parts |= CameraNative.PartLens;
        if (request.NearPlane.HasValue || request.FarPlane.HasValue)
        {
            if (endpoint != CameraEndpoint.Local) throw Bad("clip planes belong to the local camera only");
            if (request.NearPlane is not { } near || request.FarPlane is not { } far ||
                !float.IsFinite(near) || !float.IsFinite(far) || near <= 0 || far <= near)
                throw Bad("clip planes need finite distances with 0 < NearPlane < FarPlane");
            r.Parts |= CameraNative.PartClip;
            r.NearPlane = near;
            r.FarPlane = far;
        }
        if (request.CutAbove.HasValue || request.CutSlope.HasValue || request.DetailCentre.HasValue || request.DetailRadius.HasValue)
        {
            if (endpoint != CameraEndpoint.Local) throw Bad("CutAbove, CutSlope, DetailCentre and DetailRadius belong to the local camera only");
            if (request.CutAbove is { } cut)
            {
                if (!float.IsFinite(cut)) throw Bad("CutAbove needs a finite world height");
                r.Parts |= CameraNative.PartCut;
                r.CutAbove = cut;
            }
            if (request.CutSlope is { } slope)
            {
                if (!request.CutAbove.HasValue || !double.IsFinite(slope.PointX) || !double.IsFinite(slope.PointZ) ||
                    !float.IsFinite(slope.RiseX) || !float.IsFinite(slope.RiseZ))
                    throw Bad("CutSlope needs CutAbove, a finite point and two finite rises");
                r.Parts |= CameraNative.PartSlope;
                (r.CutPointX, r.CutPointZ, r.CutRiseX, r.CutRiseZ) = slope;
            }
            if (request.DetailCentre is { } centre)
            {
                CheckPosition(centre, "DetailCentre", api);
                r.Parts |= CameraNative.PartDetail;
                (r.DetailX, r.DetailY, r.DetailZ) = (centre.X, centre.Y, centre.Z);
            }
            if (request.DetailRadius is { } radius)
            {
                if (!request.DetailCentre.HasValue || !float.IsFinite(radius) || radius <= 0)
                    throw Bad("DetailRadius needs a DetailCentre and a positive finite distance");
                r.Parts |= CameraNative.PartRadius;
                r.DetailRadius = radius;
            }
        }
        if (r.Parts == 0) throw Bad("the request has no camera settings");
        if (!Enum.IsDefined(request.InputPolicy)) throw Bad($"InputPolicy {request.InputPolicy} is not a policy");
        r.InputPolicy = (uint)request.InputPolicy;
        if (request.Priority is < -1000 or > 1000) throw Bad($"Priority {request.Priority} is not -1000 to 1000");
        r.Priority = request.Priority;
        r.DurationMs = request.Duration == TimeSpan.Zero ? DefaultDurationMs : Millis(request.Duration, "Duration", api);
        if (r.DurationMs is < 1 or > CameraNative.MaxDurationMs) throw Bad($"Duration {request.Duration} is not 1 ms to 120 s");
        if (request.Blend is { } blend)
        {
            r.BlendInMs = Millis(blend.In, "Blend.In", api);
            r.BlendOutMs = Millis(blend.Out, "Blend.Out", api);
            if ((ulong)r.BlendInMs + r.BlendOutMs > r.DurationMs) throw Bad("Blend.In and Blend.Out together are longer than Duration");
        }

        if (request.Mode is { } mode)
        {
            if (r.Parts != CameraNative.PartMode) throw Bad("a Mode lock stands alone: no Path, Profile, Lens or Shake with it");
            if (request.InputPolicy == CameraInputPolicy.VisualOnly) throw Bad("a Mode lock needs InputPolicy.StockMode: the game's own camera mode changes");
            if (!Enum.IsDefined(mode.Mode)) throw Bad($"Mode {(byte)mode.Mode} is not a camera mode of the game");
            if (!Enum.IsDefined(mode.Transition)) throw Bad($"Transition {mode.Transition} is not a transition");
            if (r.BlendInMs != 0 || r.BlendOutMs != 0) throw Bad("a Mode lock takes no Blend: the game blends by the transition");
            r.CameraId = (byte)mode.Mode;
            r.Transition = (byte)mode.Transition;
            return new CameraBuilt(r, []);
        }

        if (request.InputPolicy == CameraInputPolicy.StockMode) throw Bad("InputPolicy.StockMode is for a Mode lock; a visual part is VisualOnly or AimToo");
        if (request.Path is not null && request.Profile is not null) throw Bad("Path and Profile exclude each other");

        CameraNative.Key[] keys = [];
        var keyedLens = false;
        if (request.Path is { } path)
        {
            if (path.Keys is null || path.Keys.Count is < 1 or > CameraNative.MaxKeys) throw Bad($"a Path has 1 to {CameraNative.MaxKeys} keys");
            keys = new CameraNative.Key[path.Keys.Count];
            keyedLens = path.Keys[0]?.FieldOfViewDegrees is not null;
            uint previous = 0;
            for (var i = 0; i < keys.Length; i++)
            {
                var key = path.Keys[i] ?? throw Bad($"Path key {i} is null");
                var at = Millis(key.At, $"Path key {i}'s time", api);
                if (i == 0 ? at != 0 : at <= previous) throw Bad(i == 0 ? "the first Path key is at zero" : $"Path key {i} is not later than the key before it");
                if (at > r.DurationMs) throw Bad($"Path key {i} is after the Duration");
                previous = at;
                if (key.Pose is null) throw Bad($"Path key {i} has no Pose");
                if (key.FieldOfViewDegrees is not null != keyedLens) throw Bad("either every Path key has a field of view, or none has");
                keys[i] = new CameraNative.Key { AtMs = at, Pose = Pose(key.Pose, $"Path key {i}", api) };
                if (key.FieldOfViewDegrees is { } fov) keys[i].FovDegrees = Lens(fov, $"Path key {i}'s field of view", api);
            }
        }
        if (keyedLens)
        {
            if (request.Lens is not null) throw Bad("a Path whose keys carry a field of view takes no Lens besides");
            r.Parts |= CameraNative.PartLens;
            r.LensSource = CameraNative.LensKeys;
        }
        else if (request.Lens is { } lens)
        {
            r.LensSource = CameraNative.LensConstant;
            r.FovDegrees = Lens(lens.FieldOfViewDegrees, "Lens.FieldOfViewDegrees", api);
        }

        if (request.Profile is { } profile)
        {
            if (!Enum.IsDefined(profile.RotationMode)) throw Bad($"Profile.RotationMode {profile.RotationMode} is not a rotation mode");
            if (!Enum.IsDefined(profile.Collision)) throw Bad($"Profile.Collision {profile.Collision} is not a collision policy (None or Closer)");
            if (profile.Collision == CameraCollisionPolicy.Closer) r.Closer = Closer(profile.Closer ?? new CameraCloser(), api);
            else if (profile.Closer is not null) throw Bad("Profile.Closer needs Profile.Collision Closer");
            r.Motion = Motion(profile, api);
            r.Tilt = Tilt(profile, api);
            if (!float.IsFinite(profile.Distance) || profile.Distance < 0f) throw Bad($"Profile.Distance {profile.Distance} is not a finite distance of 0 metres or more");
            var o = profile.OffsetLocal;
            if (!float.IsFinite(o.X) || !float.IsFinite(o.Y) || !float.IsFinite(o.Z)) throw Bad("Profile.OffsetLocal is not a finite vector");
            if (!float.IsFinite(profile.OffsetWorldY)) throw Bad($"Profile.OffsetWorldY {profile.OffsetWorldY} is not a finite number of metres");
            var q = Unit(profile.Rotation ?? Quaternion.Identity, "Profile.Rotation", api);
            if (profile.RotationMode == CameraRotationMode.FreeOrbit && (MathF.Abs(q.X) > 1e-5f || MathF.Abs(q.Y) > 1e-5f || MathF.Abs(q.Z) > 1e-5f))
                throw Bad("Profile.Rotation stays identity with RotationMode.FreeOrbit: the view keeps the game's own orbit");
            r.Profile = new CameraNative.Profile
            {
                Follow = profile.Follow.Value, RotationMode = (uint)profile.RotationMode, Collision = (uint)profile.Collision, Distance = profile.Distance,
                OffsetX = o.X, OffsetY = o.Y, OffsetZ = o.Z, OffsetWorldY = profile.OffsetWorldY, Qx = q.X, Qy = q.Y, Qz = q.Z, Qw = q.W,
            };
        }
        if (request.Shake is { } shake)
        {
            if (!float.IsFinite(shake.AmplitudeMetres) || shake.AmplitudeMetres < 0f) throw Bad($"Shake.AmplitudeMetres {shake.AmplitudeMetres} is not a finite 0 or more");
            if (!float.IsFinite(shake.FrequencyHz) || shake.FrequencyHz < 0f) throw Bad($"Shake.FrequencyHz {shake.FrequencyHz} is not a finite 0 or more");
            var falloff = Millis(shake.Falloff, "Shake.Falloff", api);
            if (falloff > r.DurationMs) throw Bad("Shake.Falloff is longer than Duration");
            r.Shake = new CameraNative.Shake { Amplitude = shake.AmplitudeMetres, Frequency = shake.FrequencyHz, FalloffMs = falloff, Seed = shake.Seed };
        }
        return new CameraBuilt(r, keys);
    }

    /// <summary>The inverse of <see cref="Build"/>: a request as kiln.camera keeps it (lease_info, since 1.0) as the public
    /// record. Whole milliseconds; a zero blend is null; a keyed lens stays on the keys (no <see cref="CameraOverride.Lens"/>);
    /// an identity profile rotation and a closer with the default numbers are null (the record's own defaults), as are a tilt and a lead that
    /// do nothing. <paramref name="keys"/> are the path's keys.</summary>
    public static CameraOverride ToOverride(in CameraNative.Request r, ReadOnlySpan<CameraNative.Key> keys)
    {
        var duration = TimeSpan.FromMilliseconds(r.DurationMs);
        var policy = (CameraInputPolicy)r.InputPolicy;
        if ((r.Parts & CameraNative.PartMode) != 0)
            return new CameraOverride(Mode: new CameraModeRequest((CameraMode)r.CameraId, (CameraTransitionOverride)r.Transition), Duration: duration,
                Priority: r.Priority, InputPolicy: policy);

        var lens = (r.Parts & CameraNative.PartLens) != 0;
        var keyedLens = lens && r.LensSource == CameraNative.LensKeys;
        CameraPath? path = null;
        if ((r.Parts & CameraNative.PartPath) != 0)
        {
            var list = new CameraKey[keys.Length];
            for (var i = 0; i < keys.Length; i++)
            {
                var k = keys[i];
                list[i] = new CameraKey(TimeSpan.FromMilliseconds(k.AtMs),
                    new CameraPose(new WorldPosition(k.Pose.X, k.Pose.Y, k.Pose.Z), new Quaternion(k.Pose.Qx, k.Pose.Qy, k.Pose.Qz, k.Pose.Qw)),
                    keyedLens ? k.FovDegrees : null);
            }
            path = new CameraPath(list);
        }
        CameraProfile? profile = null;
        if ((r.Parts & CameraNative.PartProfile) != 0)
        {
            var p = r.Profile;
            var q = new Quaternion(p.Qx, p.Qy, p.Qz, p.Qw);
            profile = new CameraProfile(new EntityId(p.Follow), p.Distance, new Vector3(p.OffsetX, p.OffsetY, p.OffsetZ), p.OffsetWorldY,
                (CameraRotationMode)p.RotationMode, q == Quaternion.Identity ? null : q, (CameraCollisionPolicy)p.Collision)
            {
                Closer = p.Collision == (uint)CameraCollisionPolicy.Closer ? CloserOf(r.Closer) : null,
                Tilt = r.Tilt.MostDegrees == 0f ? null : new CameraTilt
                {
                    DegreesPerTurnRate = r.Tilt.DegreesPerTurnRate, MostDegrees = r.Tilt.MostDegrees, Ease = TimeSpan.FromMilliseconds(r.Tilt.EaseMs),
                },
            };
            profile = Moving(profile, r.Motion);
        }
        var shake = (r.Parts & CameraNative.PartShake) != 0
            ? new CameraShake(r.Shake.Amplitude, r.Shake.Frequency, TimeSpan.FromMilliseconds(r.Shake.FalloffMs), r.Shake.Seed)
            : null;
        var blend = r.BlendInMs == 0 && r.BlendOutMs == 0 ? null : new CameraBlend(TimeSpan.FromMilliseconds(r.BlendInMs), TimeSpan.FromMilliseconds(r.BlendOutMs));
        return new CameraOverride(Profile: profile, Path: path, Lens: lens && !keyedLens ? new CameraLens(r.FovDegrees) : null, Shake: shake,
            Duration: duration, Priority: r.Priority, Blend: blend, InputPolicy: policy)
        {
            CutAbove = (r.Parts & CameraNative.PartCut) != 0 ? r.CutAbove : null,
            CutSlope = (r.Parts & CameraNative.PartSlope) != 0 ? new CameraCutSlope(r.CutPointX, r.CutPointZ, r.CutRiseX, r.CutRiseZ) : null,
            DetailCentre = (r.Parts & CameraNative.PartDetail) != 0 ? new WorldPosition(r.DetailX, r.DetailY, r.DetailZ) : null,
            DetailRadius = (r.Parts & CameraNative.PartRadius) != 0 ? r.DetailRadius : null,
            NearPlane = (r.Parts & CameraNative.PartClip) != 0 ? r.NearPlane : null,
            FarPlane = (r.Parts & CameraNative.PartClip) != 0 ? r.FarPlane : null,
        };
    }

    // The inverse of Motion: what has no part in the request (no rows, nothing that trembles, no lead) reads as the record's default.
    private static CameraProfile Moving(CameraProfile profile, in CameraNative.Motion m)
    {
        if (m.LeadSeconds != 0f && m.LeadMostMetres != 0f)
            profile = profile with { Lead = new CameraLead { Seconds = m.LeadSeconds, MostMetres = m.LeadMostMetres, Ease = TimeSpan.FromMilliseconds(m.LeadEaseMs) } };
        if (m.SpeedRowCount == 0) return profile;
        var rows = new CameraSpeedRow[Math.Min(m.SpeedRowCount, CameraNative.MaxSpeedRows)];
        var trembles = false;
        for (var i = 0; i < rows.Length; i++)
        {
            var row = m.Rows[i];
            rows[i] = new CameraSpeedRow(row.Speed, row.Metres, row.Degrees) { TrembleMetres = row.TrembleMetres };
            trembles |= row.TrembleMetres != 0f;
        }
        profile = profile with { BySpeed = rows, SpeedEase = TimeSpan.FromMilliseconds(m.SpeedEaseMs) };
        return trembles ? profile with { TrembleHz = m.TrembleHz } : profile;
    }

    private static CameraCloser? CloserOf(in CameraNative.Closer c)
    {
        var closer = new CameraCloser
        {
            BallMetres = c.BallMetres, LeastMetres = c.LeastMetres,
            In = TimeSpan.FromMilliseconds(c.InMs), Out = TimeSpan.FromMilliseconds(c.OutMs),
        };
        return closer == new CameraCloser() ? null : closer;
    }

    private static CameraNative.Closer Closer(CameraCloser closer, string api)
    {
        float Metres(float value, string what) => float.IsFinite(value) && value >= 0f ? value
            : throw new ArgumentException($"{api}: Profile.Closer.{what} {value} is not a finite 0 metres or more", "request");
        return new CameraNative.Closer
        {
            BallMetres = Metres(closer.BallMetres, "BallMetres"), LeastMetres = Metres(closer.LeastMetres, "LeastMetres"),
            InMs = Millis(closer.In, "Profile.Closer.In", api), OutMs = Millis(closer.Out, "Profile.Closer.Out", api),
        };
    }

    private static CameraNative.Motion Motion(CameraProfile profile, string api)
    {
        ArgumentException Bad(string what) => new($"{api}: {what}", "request");
        var m = new CameraNative.Motion();
        var speedEase = Millis(profile.SpeedEase, "Profile.SpeedEase", api);
        if (!float.IsFinite(profile.TrembleHz) || profile.TrembleHz < 0f) throw Bad($"Profile.TrembleHz {profile.TrembleHz} is not a finite 0 or more");
        if (profile.BySpeed is { Count: > 0 } rows)
        {
            if (rows.Count > CameraNative.MaxSpeedRows) throw Bad($"Profile.BySpeed has at most {CameraNative.MaxSpeedRows} rows");
            m.SpeedRowCount = (uint)rows.Count;
            m.SpeedEaseMs = speedEase;
            for (var i = 0; i < rows.Count; i++)
            {
                var row = rows[i] ?? throw Bad($"Profile.BySpeed row {i} is null");
                if (!float.IsFinite(row.MetresPerSecond) || row.MetresPerSecond < 0f) throw Bad($"Profile.BySpeed row {i}: MetresPerSecond {row.MetresPerSecond} is not a finite 0 or more");
                if (i > 0 && row.MetresPerSecond <= rows[i - 1].MetresPerSecond) throw Bad($"Profile.BySpeed row {i} is not faster than the row before it");
                if (!float.IsFinite(row.AddMetres) || !float.IsFinite(row.AddDegrees)) throw Bad($"Profile.BySpeed row {i} has a number that is not finite");
                if (!float.IsFinite(row.TrembleMetres) || row.TrembleMetres < 0f) throw Bad($"Profile.BySpeed row {i}: TrembleMetres {row.TrembleMetres} is not a finite 0 metres or more");
                m.Rows[i] = new CameraNative.SpeedRow { Speed = row.MetresPerSecond, Metres = row.AddMetres, Degrees = row.AddDegrees, TrembleMetres = row.TrembleMetres };
                if (row.TrembleMetres != 0f) m.TrembleHz = profile.TrembleHz;
            }
        }
        if (profile.Lead is { } lead)
        {
            if (!float.IsFinite(lead.Seconds)) throw Bad($"Profile.Lead.Seconds {lead.Seconds} is not finite");
            if (!float.IsFinite(lead.MostMetres) || lead.MostMetres < 0f) throw Bad($"Profile.Lead.MostMetres {lead.MostMetres} is not a finite 0 metres or more");
            var ease = Millis(lead.Ease, "Profile.Lead.Ease", api);
            if (lead.Seconds != 0f && lead.MostMetres != 0f) (m.LeadSeconds, m.LeadMostMetres, m.LeadEaseMs) = (lead.Seconds, lead.MostMetres, ease);
        }
        return m;
    }

    private static CameraNative.Tilt Tilt(CameraProfile profile, string api)
    {
        if (profile.Tilt is not { } tilt) return default;
        ArgumentException Bad(string what) => new($"{api}: {what}", "request");
        if (!float.IsFinite(tilt.DegreesPerTurnRate)) throw Bad($"Profile.Tilt.DegreesPerTurnRate {tilt.DegreesPerTurnRate} is not finite");
        if (!float.IsFinite(tilt.MostDegrees) || tilt.MostDegrees < 0f) throw Bad($"Profile.Tilt.MostDegrees {tilt.MostDegrees} is not a finite 0 degrees or more");
        var ease = Millis(tilt.Ease, "Profile.Tilt.Ease", api);
        return tilt.DegreesPerTurnRate == 0f || tilt.MostDegrees == 0f ? default
            : new CameraNative.Tilt { DegreesPerTurnRate = tilt.DegreesPerTurnRate, MostDegrees = tilt.MostDegrees, EaseMs = ease };
    }

    /// <summary>A checked push of the view (native/services/camera/kick.h, valid_kick).</summary>
    /// <exception cref="ArgumentException">It is not one the service takes.</exception>
    public static CameraNative.KickPush Kick(Vector3 metres, TimeSpan rises, TimeSpan falls, string api)
    {
        foreach (var v in (ReadOnlySpan<float>)[metres.X, metres.Y, metres.Z])
            if (!float.IsFinite(v) || Math.Abs(v) > MaxMetres) throw new ArgumentException($"{api}: {metres} is not a finite push within 1,000,000 metres", nameof(metres));
        var kick = new CameraNative.KickPush
        {
            Size = (uint)System.Runtime.CompilerServices.Unsafe.SizeOf<CameraNative.KickPush>(), X = metres.X, Y = metres.Y, Z = metres.Z,
            RiseMs = Millis(rises, "rises", api, nameof(rises)), FallMs = Millis(falls, "falls", api, nameof(falls)),
        };
        if ((ulong)kick.RiseMs + kick.FallMs is < 1 or > CameraNative.MaxDurationMs)
            throw new ArgumentException($"{api}: rises {rises} and falls {falls} together are not 1 ms to 120 s", nameof(falls));
        return kick;
    }

    // A time in whole milliseconds, 0 to uint.MaxValue.
    private static uint Millis(TimeSpan t, string what, string api, string parameter = "request")
    {
        if (t < TimeSpan.Zero || t.Ticks % TimeSpan.TicksPerMillisecond != 0 || t.Ticks / TimeSpan.TicksPerMillisecond > uint.MaxValue)
            throw new ArgumentException($"{api}: {what} {t} is not a time of whole milliseconds, zero or more", parameter);
        return (uint)(t.Ticks / TimeSpan.TicksPerMillisecond);
    }

    private static float Lens(float degrees, string what, string api)
    {
        if (!float.IsFinite(degrees) || degrees < MinLensDegrees || degrees > MaxLensDegrees)
            throw new ArgumentException($"{api}: {what} {degrees} is not {MinLensDegrees} to {MaxLensDegrees} degrees", "request");
        return degrees;
    }

    private static Quaternion Unit(Quaternion q, string what, string api)
    {
        var n2 = (double)q.X * q.X + (double)q.Y * q.Y + (double)q.Z * q.Z + (double)q.W * q.W;
        if (!double.IsFinite(n2) || !(n2 > 0) || Math.Abs(n2 - 1.0) > 0.001) throw new ArgumentException($"{api}: {what} {q} is not a unit quaternion", "request");
        var n = Math.Sqrt(n2);
        return new Quaternion((float)(q.X / n), (float)(q.Y / n), (float)(q.Z / n), (float)(q.W / n));
    }

    private static void CheckPosition(WorldPosition p, string what, string api)
    {
        if (!double.IsFinite(p.X) || !double.IsFinite(p.Y) || !double.IsFinite(p.Z) || Math.Abs(p.X) > MaxMetres || Math.Abs(p.Y) > MaxMetres || Math.Abs(p.Z) > MaxMetres)
            throw new ArgumentException($"{api}: {what}'s position {p} is not a finite point within 1,000,000 metres", "request");
    }

    private static CameraNative.Pose Pose(CameraPose pose, string what, string api)
    {
        var p = pose.Position;
        CheckPosition(p, what, api);
        var q = Unit(pose.Rotation, $"{what}'s rotation", api);
        return new CameraNative.Pose { X = p.X, Y = p.Y, Z = p.Z, Qx = q.X, Qy = q.Y, Qz = q.Z, Qw = q.W };
    }
}
