// SPDX-License-Identifier: MIT
// CameraRequests.Build: a CameraOverride as the native request, and every way one can be wrong. The limits are the
// service's (native/services/camera/state.cpp, validate; chapter 03 section 4.4).
using System.Numerics;
using Kiln;
using Xunit;

namespace CameraTests;

public sealed class RequestTests
{
    private static readonly EntityId Player = new(5);

    private static CameraBuilt Local(CameraOverride request) => CameraRequests.Build(request, CameraEndpoint.Local, EntityId.None, "test");

    private static void Bad(CameraOverride request) => Assert.Throws<ArgumentException>(() => Local(request));

    private static CameraPose At(double x, Quaternion? q = null) => new(new WorldPosition(x, 10, 0), q ?? Quaternion.Identity);

    private static CameraKey Key(double seconds, double x, float? fov = null) => new(TimeSpan.FromSeconds(seconds), At(x), fov);

    private static CameraOverride Path(params CameraKey[] keys) => new(Path: new CameraPath(keys), Duration: TimeSpan.FromSeconds(2));

    private static CameraOverride Follow(CameraProfile profile) => new(Profile: profile);

    [Fact]
    public void A_lens_alone_is_a_whole_request()
    {
        var built = Local(new CameraOverride(Lens: new CameraLens(40)));
        var r = built.Request;
        Assert.Equal((CameraNative.PartLens, 2u, 0u, CameraNative.LensConstant, 40f), (r.Parts, r.Endpoint, r.Player, r.LensSource, r.FovDegrees));
        Assert.Equal((10000u, 0u, 0u, 0u, 0), (r.DurationMs, r.BlendInMs, r.BlendOutMs, r.InputPolicy, r.Priority));   // zero duration means 10 s
        Assert.Equal((0f, 0f, 0f, 1f), (r.Profile.Qx, r.Profile.Qy, r.Profile.Qz, r.Profile.Qw));   // what no part selects is zero, with an identity rotation
        Assert.Empty(built.Keys);
        Assert.False(built.IsMode);
    }

    [Fact]
    public void A_mode_lock_stands_alone_with_the_stock_policy()
    {
        var mode = new CameraOverride(Mode: new CameraModeRequest(CameraMode.PlayerCameraBuildingFirstPerson, CameraTransitionOverride.CameraTransitionLerpSpeed),
            Duration: TimeSpan.FromSeconds(120), Priority: -1000, InputPolicy: CameraInputPolicy.StockMode);
        var r = CameraRequests.Build(mode, CameraEndpoint.ServerMode, Player, "test").Request;
        Assert.Equal((CameraNative.PartMode, 1u, 5u, 1u, 120000u, -1000, (byte)34, (byte)2), (r.Parts, r.Endpoint, r.Player, r.InputPolicy, r.DurationMs, r.Priority, r.CameraId, r.Transition));
        Bad(mode with { InputPolicy = CameraInputPolicy.VisualOnly });                       // the game's own mode changes: say so
        Bad(mode with { Lens = new CameraLens(40) });                                         // no visual part with it
        Bad(mode with { Blend = new CameraBlend(TimeSpan.FromSeconds(1), TimeSpan.Zero) });   // the game blends by the transition
        Bad(mode with { Mode = new CameraModeRequest((CameraMode)46) });
        Bad(mode with { Mode = new CameraModeRequest(CameraMode.PlayerCameraSitting, (CameraTransitionOverride)3) });
        Bad(new CameraOverride(Lens: new CameraLens(40), InputPolicy: CameraInputPolicy.StockMode));   // and the stock policy is for a mode lock only
    }

    [Fact]
    public void Times_are_whole_milliseconds_inside_the_limits()
    {
        var lens = new CameraOverride(Lens: new CameraLens(40));
        Assert.Equal(1u, Local(lens with { Duration = TimeSpan.FromMilliseconds(1) }).Request.DurationMs);
        Assert.Equal(120000u, Local(lens with { Duration = TimeSpan.FromSeconds(120) }).Request.DurationMs);
        Bad(lens with { Duration = TimeSpan.FromMilliseconds(120001) });
        Bad(lens with { Duration = TimeSpan.FromTicks(15000) });        // 1.5 ms
        Bad(lens with { Duration = TimeSpan.FromSeconds(-1) });
        var blended = lens with { Duration = TimeSpan.FromSeconds(1), Blend = new CameraBlend(TimeSpan.FromMilliseconds(400), TimeSpan.FromMilliseconds(600)) };
        Assert.Equal((400u, 600u), (Local(blended).Request.BlendInMs, Local(blended).Request.BlendOutMs));
        Bad(blended with { Blend = new CameraBlend(TimeSpan.FromMilliseconds(401), TimeSpan.FromMilliseconds(600)) });   // longer than the duration
        Bad(blended with { Blend = new CameraBlend(TimeSpan.FromTicks(1), TimeSpan.Zero) });
        Bad(lens with { Priority = 1001 });
        Bad(lens with { Priority = -1001 });
        Bad(lens with { InputPolicy = (CameraInputPolicy)3 });
        Bad(new CameraOverride());   // no part at all
        Assert.Throws<ArgumentNullException>(() => Local(null!));
    }

    [Fact]
    public void A_lens_is_1_to_179_degrees()
    {
        // the whole degrees inside the 0.01 rad margin from 0 and 180 that the projection takes (0.2.0-dev.31.25; was 5 to 160)
        foreach (var good in new[] { 1f, 4.99f, 160.01f, 170f, 179f }) Assert.Equal(good, Local(new CameraOverride(Lens: new CameraLens(good))).Request.FovDegrees);
        foreach (var bad in new[] { 0.99f, 179.01f, float.NaN, float.PositiveInfinity, 0f, -40f, 180f }) Bad(new CameraOverride(Lens: new CameraLens(bad)));
    }

    [Fact]
    public void A_path_has_rising_keys_from_zero_inside_the_duration()
    {
        var built = Local(Path(Key(0, 1), Key(0.5, 2), Key(2, 3)));
        Assert.Equal((CameraNative.PartPath, CameraNative.LensNone), (built.Request.Parts, built.Request.LensSource));
        Assert.Equal([0u, 500u, 2000u], built.Keys.Select(k => k.AtMs));
        Assert.Equal((2.0, 10.0, 0.0, 1f, 0f), (built.Keys[1].Pose.X, built.Keys[1].Pose.Y, built.Keys[1].Pose.Z, built.Keys[1].Pose.Qw, built.Keys[1].FovDegrees));
        Assert.Single(Local(Path(Key(0, 1))).Keys);
        Bad(Path());
        Bad(Path(Key(0.1, 1)));                    // the first key is at zero
        Bad(Path(Key(0, 1), Key(0, 2)));           // strictly rising
        Bad(Path(Key(0, 1), Key(2.001, 2)));       // after the duration
        Bad(Path(Key(0, 1), new CameraKey(TimeSpan.FromTicks(5), At(2))));
        Bad(Path(Key(0, 1), null!));
        Bad(Path(Key(0, 1), new CameraKey(TimeSpan.FromSeconds(1), null!)));
        Bad(Path(Key(0, double.NaN)));
        Bad(Path(Key(0, 1_000_001)));
        Bad(Path(new CameraKey(TimeSpan.Zero, At(1, new Quaternion(0, 0, 0, 1.01f)))));   // not a unit quaternion
        Bad(Path(new CameraKey(TimeSpan.Zero, At(1, new Quaternion(0, 0, 0, 0)))));                        // the zero quaternion
        Bad(new CameraOverride(Path: new CameraPath(Enumerable.Range(0, 257).Select(i => new CameraKey(TimeSpan.FromMilliseconds(i), At(i))).ToArray())));
        Assert.Equal(256, Local(new CameraOverride(Path: new CameraPath(Enumerable.Range(0, 256).Select(i => new CameraKey(TimeSpan.FromMilliseconds(i), At(i))).ToArray()))).Keys.Length);
        // a slightly long quaternion is taken and normalized
        var long_ = Local(Path(new CameraKey(TimeSpan.Zero, At(1, new Quaternion(0, 0, 0, 1.0004f)))));
        Assert.Equal(1f, long_.Keys[0].Pose.Qw, 6);
        // keyed lenses: all or none, and no static lens besides
        var keyed = Local(Path(Key(0, 1, 50), Key(1, 2, 70)));
        Assert.Equal((CameraNative.PartPath | CameraNative.PartLens, CameraNative.LensKeys, 0f), (keyed.Request.Parts, keyed.Request.LensSource, keyed.Request.FovDegrees));
        Assert.Equal([50f, 70f], keyed.Keys.Select(k => k.FovDegrees));
        Bad(Path(Key(0, 1, 50), Key(1, 2)));
        Bad(Path(Key(0, 1), Key(1, 2, 50)));
        Assert.Equal([50f, 170f], Local(Path(Key(0, 1, 50), Key(1, 2, 170))).Keys.Select(k => k.FovDegrees));
        Bad(Path(Key(0, 1, 50), Key(1, 2, 179.5f)));
        // no distance from the player: keys 300 m up and 5 km away are taken; the world bound stays
        Assert.Equal(5000.0, Local(Path(Key(0, 300), Key(1, 300) with { Pose = new CameraPose(new WorldPosition(5000, 300, -1_000_000), Quaternion.Identity) })).Keys[1].Pose.X);
        Bad(Path(Key(0, 1, 50)) with { Lens = new CameraLens(40) });
        Assert.Equal(CameraNative.LensConstant, Local(Path(Key(0, 1)) with { Lens = new CameraLens(40) }).Request.LensSource);   // a static lens over a plain path
        Bad(Path(Key(0, 1)) with { Profile = new CameraProfile(EntityId.None, 8, Vector3.Zero) });   // a path or a profile
    }

    [Fact]
    public void A_profile_is_absolute_metres_with_a_rotation_that_fits_its_mode()
    {
        var p = new CameraProfile(new EntityId(77), 8, new Vector3(0, 1, -2), 3, CameraRotationMode.FollowHeading, Quaternion.CreateFromAxisAngle(Vector3.UnitX, 0.2f));
        var r = Local(Follow(p)).Request;
        Assert.Equal((CameraNative.PartProfile, 77u, 1u, 0u, 8f, 3f), (r.Parts, r.Profile.Follow, r.Profile.RotationMode, r.Profile.Collision, r.Profile.Distance, r.Profile.OffsetWorldY));
        Assert.Equal((0f, 1f, -2f), (r.Profile.OffsetX, r.Profile.OffsetY, r.Profile.OffsetZ));
        Assert.True(p.LockRotation);
        var free = new CameraProfile(EntityId.None, 0.25f, Vector3.Zero);
        Assert.False(free.LockRotation);
        Assert.Equal(1f, Local(Follow(free)).Request.Profile.Qw);   // a null rotation is identity
        // no size caps (0.2.0-dev.31.25): any finite distance of 0 or more, any finite offsets (a top-down view of a base)
        foreach (var d in new[] { 0f, 0.24f, 200f, 200.5f, 300f, 5000f }) Assert.Equal(d, Local(Follow(free with { Distance = d })).Request.Profile.Distance);
        Bad(Follow(free with { Distance = -0.01f }));
        Bad(Follow(free with { Distance = float.NaN }));
        Bad(Follow(free with { Distance = float.PositiveInfinity }));
        Assert.Equal(80f, Local(Follow(free with { OffsetLocal = new Vector3(80, 80, 0) })).Request.Profile.OffsetY);
        Assert.Equal(150f, Local(Follow(free with { OffsetLocal = new Vector3(0, 0, 150) })).Request.Profile.OffsetZ);
        Bad(Follow(free with { OffsetLocal = new Vector3(0, float.NaN, 0) }));
        Assert.Equal(277f, Local(Follow(free with { OffsetWorldY = 277 })).Request.Profile.OffsetWorldY);
        Assert.Equal(-100.5f, Local(Follow(free with { OffsetWorldY = -100.5f })).Request.Profile.OffsetWorldY);
        Bad(Follow(free with { OffsetWorldY = float.NegativeInfinity }));
        Bad(Follow(free with { Collision = (CameraCollisionPolicy)2 }));
        Bad(Follow(free with { RotationMode = (CameraRotationMode)3 }));
        Bad(Follow(free with { Rotation = Quaternion.CreateFromAxisAngle(Vector3.UnitY, 0.5f) }));   // a free orbit keeps the game's orientation
        Bad(Follow(free with { RotationMode = CameraRotationMode.FixedWorld, Rotation = new Quaternion(1, 1, 1, 1) }));
        // a profile with a lens and a shake is one request
        var all = Local(Follow(free) with { Lens = new CameraLens(90), Shake = new CameraShake(0.1f, 2, TimeSpan.FromSeconds(1), 42) }).Request;
        Assert.Equal(CameraNative.PartProfile | CameraNative.PartLens | CameraNative.PartShake, all.Parts);
        Assert.Equal((0.1f, 2f, 1000u, 42u), (all.Shake.Amplitude, all.Shake.Frequency, all.Shake.FalloffMs, all.Shake.Seed));
    }

    // 0.2.0-dev.33.28
    [Fact]
    public void A_profile_that_comes_closer_carries_its_numbers_and_the_others_carry_none()
    {
        var p = new CameraProfile(new EntityId(77), 8, Vector3.Zero, Collision: CameraCollisionPolicy.Closer);
        var r = Local(Follow(p)).Request;
        Assert.Equal((1u, 0.3f, 1.5f, 50u, 600u), (r.Profile.Collision, r.Closer.BallMetres, r.Closer.LeastMetres, r.Closer.InMs, r.Closer.OutMs));   // the defaults
        r = Local(Follow(p with { Closer = new CameraCloser { BallMetres = 0.5f, LeastMetres = 0, In = TimeSpan.Zero, Out = TimeSpan.FromSeconds(3) } })).Request;
        Assert.Equal((0.5f, 0f, 0u, 3000u), (r.Closer.BallMetres, r.Closer.LeastMetres, r.Closer.InMs, r.Closer.OutMs));
        r = Local(Follow(p with { Closer = new CameraCloser { BallMetres = 0, LeastMetres = 400, In = TimeSpan.FromMinutes(1) } })).Request;   // no caps: the mod's choice
        Assert.Equal((0f, 400f, 60000u, 600u), (r.Closer.BallMetres, r.Closer.LeastMetres, r.Closer.InMs, r.Closer.OutMs));
        r = Local(Follow(p with { Collision = CameraCollisionPolicy.None })).Request;
        Assert.Equal((0u, 0f, 0f, 0u, 0u), (r.Profile.Collision, r.Closer.BallMetres, r.Closer.LeastMetres, r.Closer.InMs, r.Closer.OutMs));
        r = Local(new CameraOverride(Lens: new CameraLens(40))).Request;
        Assert.Equal((0f, 0u), (r.Closer.BallMetres, r.Closer.OutMs));

        CameraOverride With(CameraCloser closer) => Follow(p with { Closer = closer });
        Bad(Follow(p with { Collision = CameraCollisionPolicy.None, Closer = new CameraCloser() }));   // numbers nothing would read
        foreach (var bad in new[] { -0.01f, float.NaN, float.PositiveInfinity })
        {
            Bad(With(new CameraCloser { BallMetres = bad }));
            Bad(With(new CameraCloser { LeastMetres = bad }));
        }
        Bad(With(new CameraCloser { In = TimeSpan.FromMilliseconds(-1) }));
        Bad(With(new CameraCloser { Out = TimeSpan.FromMilliseconds(-1) }));
        Bad(With(new CameraCloser { In = TimeSpan.FromTicks(5) }));   // whole milliseconds, as every time here
        Bad(With(new CameraCloser { Out = TimeSpan.FromTicks(5) }));
    }

    // 0.2.0-dev.33.28
    [Fact]
    public void A_profile_that_goes_by_its_targets_movement_carries_its_rows_and_its_lead()
    {
        var p = new CameraProfile(new EntityId(77), 8, Vector3.Zero);
        CameraNative.Motion Of(CameraProfile profile) => Local(Follow(profile)).Request.Motion;
        // not set: as before, all of it zero, whatever SpeedEase says
        foreach (var none in new[] { p, p with { BySpeed = [] }, p with { SpeedEase = TimeSpan.FromSeconds(2) }, p with { Lead = new CameraLead { Seconds = 0 } }, p with { Lead = new CameraLead { MostMetres = 0 } } })
        {
            var m = Of(none);
            Assert.Equal((0u, 0u, 0f, 0f, 0u), (m.SpeedRowCount, m.SpeedEaseMs, m.LeadSeconds, m.LeadMostMetres, m.LeadEaseMs));
        }
        var rows = new CameraSpeedRow[] { new(0, -1), new(20), new(45, 2.5f, 14) };
        var by = Of(p with { BySpeed = rows });
        Assert.Equal((3u, 600u, 0f), (by.SpeedRowCount, by.SpeedEaseMs, by.LeadSeconds));
        Assert.Equal(rows, Enumerable.Range(0, 3).Select(i => new CameraSpeedRow(by.Rows[i].Speed, by.Rows[i].Metres, by.Rows[i].Degrees)));
        Assert.Equal((0f, 0u), (by.Rows[3].Speed, by.SpeedEaseMs - 600));
        var lead = Of(p with { Lead = new CameraLead(), SpeedEase = TimeSpan.Zero, BySpeed = rows[..1] });
        Assert.Equal((1u, 0u, 0.12f, 4f, 800u), (lead.SpeedRowCount, lead.SpeedEaseMs, lead.LeadSeconds, lead.LeadMostMetres, lead.LeadEaseMs));
        // any finite number is the mod's choice: a lead behind the target, a huge row, 16 rows
        Assert.Equal(-2f, Of(p with { Lead = new CameraLead { Seconds = -2, MostMetres = 1e9f } }).LeadSeconds);
        Assert.Equal(16u, Of(p with { BySpeed = [.. Enumerable.Range(0, 16).Select(i => new CameraSpeedRow(i, -1e6f, 720))] }).SpeedRowCount);

        Bad(Follow(p with { BySpeed = [.. Enumerable.Range(0, 17).Select(i => new CameraSpeedRow(i))] }));
        Bad(Follow(p with { BySpeed = [new(-1)] }));
        Bad(Follow(p with { BySpeed = [new(5), new(5)] }));
        Bad(Follow(p with { BySpeed = [new(5), new(4)] }));
        Bad(Follow(p with { BySpeed = [new(5), null!] }));
        Bad(Follow(p with { BySpeed = rows, SpeedEase = TimeSpan.FromMilliseconds(-1) }));
        Bad(Follow(p with { BySpeed = rows, SpeedEase = TimeSpan.FromTicks(5) }));
        Bad(Follow(p with { SpeedEase = TimeSpan.FromMilliseconds(-1) }));   // also while nothing uses it
        Bad(Follow(p with { Lead = new CameraLead { MostMetres = -1 } }));
        Bad(Follow(p with { Lead = new CameraLead { Ease = TimeSpan.FromTicks(5) } }));
        foreach (var bad in new[] { float.NaN, float.PositiveInfinity })
        {
            Bad(Follow(p with { BySpeed = [new(bad)] }));
            Bad(Follow(p with { BySpeed = [new(1, bad)] }));
            Bad(Follow(p with { BySpeed = [new(1, 0, bad)] }));
            Bad(Follow(p with { Lead = new CameraLead { Seconds = bad } }));
            Bad(Follow(p with { Lead = new CameraLead { MostMetres = bad } }));
        }
    }

    [Fact]
    public void A_profile_that_leans_and_trembles_carries_both_and_nothing_while_neither_is_asked_for()
    {
        var p = new CameraProfile(new EntityId(77), 8, Vector3.Zero);
        CameraNative.Request Of(CameraProfile profile) => Local(Follow(profile)).Request;
        // not set, or a tilt of nothing: as before, all of it zero, whatever TrembleHz says
        foreach (var none in new[] { p, p with { TrembleHz = 20 }, p with { BySpeed = [new(3)], TrembleHz = 20 }, p with { Tilt = new CameraTilt { DegreesPerTurnRate = 0 } }, p with { Tilt = new CameraTilt { MostDegrees = 0 } } })
        {
            var r = Of(none);
            Assert.Equal((0f, 0f, 0u, 0f), (r.Tilt.DegreesPerTurnRate, r.Tilt.MostDegrees, r.Tilt.EaseMs, r.Motion.TrembleHz));
        }
        var tilt = Of(p with { Tilt = new CameraTilt() }).Tilt;
        Assert.Equal((4f, 5f, 350u), (tilt.DegreesPerTurnRate * 90, tilt.MostDegrees, tilt.EaseMs));   // the defaults: 4 degrees at 90 a second
        // any finite number is the mod's choice: outwards, upside down, at once
        tilt = Of(p with { Tilt = new CameraTilt { DegreesPerTurnRate = -2, MostDegrees = 180, Ease = TimeSpan.Zero } }).Tilt;
        Assert.Equal((-2f, 180f, 0u), (tilt.DegreesPerTurnRate, tilt.MostDegrees, tilt.EaseMs));
        var motion = Of(p with { BySpeed = [new(0), new(40), new(55) { TrembleMetres = 0.03f }] }).Motion;
        Assert.Equal((3u, 0f, 0.03f, 9f), (motion.SpeedRowCount, motion.Rows[1].TrembleMetres, motion.Rows[2].TrembleMetres, motion.TrembleHz));
        Assert.Equal(0f, Of(p with { BySpeed = [new(0) { TrembleMetres = 1 }], TrembleHz = 0 }).Motion.TrembleHz);   // a still offset, as with a shake

        foreach (var bad in new[] { -1f, float.NaN, float.PositiveInfinity })
        {
            Bad(Follow(p with { Tilt = new CameraTilt { MostDegrees = bad } }));
            Bad(Follow(p with { BySpeed = [new(1) { TrembleMetres = bad }] }));
            Bad(Follow(p with { TrembleHz = bad }));
        }
        Bad(Follow(p with { Tilt = new CameraTilt { DegreesPerTurnRate = float.NaN } }));
        Bad(Follow(p with { Tilt = new CameraTilt { Ease = TimeSpan.FromMilliseconds(-1) } }));
        Bad(Follow(p with { Tilt = new CameraTilt { Ease = TimeSpan.FromTicks(5) } }));
    }

    [Fact]
    public void A_push_is_finite_metres_and_1_ms_to_120_s_long()
    {
        static CameraNative.KickPush Of(Vector3 metres, double rises, double falls) =>
            CameraRequests.Kick(metres, TimeSpan.FromMilliseconds(rises), TimeSpan.FromMilliseconds(falls), "test");
        var k = Of(new Vector3(0.1f, -0.2f, 0.3f), 80, 220);
        Assert.Equal((24u, 0.1f, -0.2f, 0.3f, 80u, 220u), (k.Size, k.X, k.Y, k.Z, k.RiseMs, k.FallMs));
        Assert.Equal((0u, 1u), (Of(Vector3.UnitX, 0, 1).RiseMs, Of(Vector3.UnitX, 0, 1).FallMs));
        Assert.Equal((120000u, 0u), (Of(Vector3.Zero, 120000, 0).RiseMs, Of(Vector3.Zero, 120000, 0).FallMs));
        void No(string parameter, Action call) => Assert.Equal(parameter, Assert.Throws<ArgumentException>(call).ParamName);
        foreach (var bad in new[] { float.NaN, float.NegativeInfinity, 1_000_001f })
        {
            No("metres", () => Of(new Vector3(bad, 0, 0), 1, 1));
            No("metres", () => Of(new Vector3(0, bad, 0), 1, 1));
            No("metres", () => Of(new Vector3(0, 0, bad), 1, 1));
        }
        No("falls", () => Of(Vector3.UnitY, 0, 0));
        No("falls", () => Of(Vector3.UnitY, 60000, 60001));
        No("rises", () => Of(Vector3.UnitY, -1, 10));
        No("falls", () => Of(Vector3.UnitY, 10, -1));
        No("rises", () => CameraRequests.Kick(Vector3.UnitY, TimeSpan.FromTicks(5), TimeSpan.FromSeconds(1), "test"));
    }

    [Fact]
    public void A_shake_is_any_finite_strength_and_fades_inside_the_duration()
    {
        CameraOverride Shake(float a, float f, double falloff = 0) => new(Shake: new CameraShake(a, f, TimeSpan.FromSeconds(falloff)), Duration: TimeSpan.FromSeconds(2));
        Assert.Equal(CameraNative.PartShake, Local(Shake(0.5f, 30, 2)).Request.Parts);
        Assert.Equal(0f, Local(Shake(0, 0.1f)).Request.Shake.Amplitude);
        // no caps on strength or speed (0.2.0-dev.31.25; were 0.5 m and 0.1 to 30 Hz)
        Assert.Equal((2f, 45f), (Local(Shake(2, 45)).Request.Shake.Amplitude, Local(Shake(2, 45)).Request.Shake.Frequency));
        Assert.Equal(0.09f, Local(Shake(0.1f, 0.09f)).Request.Shake.Frequency);
        Assert.Equal(0f, Local(Shake(0.1f, 0)).Request.Shake.Frequency);
        Bad(Shake(-0.1f, 1));
        Bad(Shake(0.1f, -1));
        Bad(Shake(0.1f, float.PositiveInfinity));
        Bad(Shake(0.1f, 1, 2.001));   // longer than the duration
        Bad(Shake(float.NaN, 1));
    }

    // ToOverride (Camera.InfoOf): what kiln.camera keeps of a built request, back as a CameraOverride
    private static CameraOverride Back(CameraBuilt built) => CameraRequests.ToOverride(built.Request, built.Keys);

    [Fact]
    public void A_stored_request_reads_back_as_the_override_that_made_it()
    {
        var lens = new CameraOverride(Lens: new CameraLens(40), Shake: new CameraShake(0.25f, 6, TimeSpan.FromMilliseconds(300), 9), Duration: TimeSpan.FromSeconds(3),
            Priority: 7, Blend: new CameraBlend(TimeSpan.FromMilliseconds(250), TimeSpan.FromMilliseconds(500)), InputPolicy: CameraInputPolicy.AimToo);
        Assert.Equal(lens, Back(Local(lens)));
        // a zero duration is kept as the 10 s it means, a zero blend as none
        Assert.Equal(new CameraOverride(Lens: new CameraLens(40), Duration: TimeSpan.FromSeconds(10)),
            Back(Local(new CameraOverride(Lens: new CameraLens(40), Blend: new CameraBlend(TimeSpan.Zero, TimeSpan.Zero)))));

        var mode = new CameraOverride(Mode: new CameraModeRequest(CameraMode.PlayerCameraSitting, CameraTransitionOverride.BlinkLerpSpeed), Duration: TimeSpan.FromSeconds(5),
            Priority: -3, InputPolicy: CameraInputPolicy.StockMode);
        Assert.Equal(mode, Back(CameraRequests.Build(mode, CameraEndpoint.ServerMode, Player, "test")));

        var follow = Follow(new CameraProfile(new EntityId(77), 4, new Vector3(0, 1.5f, -0.5f), 0.25f, CameraRotationMode.FollowHeading,
            Quaternion.CreateFromYawPitchRoll(0.5f, 0, 0)));
        var back = Back(Local(follow with { Duration = TimeSpan.FromSeconds(1) }));
        Assert.Equal(follow.Profile! with { Rotation = null }, back.Profile! with { Rotation = null });
        Assert.True(Quaternion.Dot(follow.Profile!.Rotation!.Value, back.Profile!.Rotation!.Value) > 0.99999f);
        // an identity rotation reads as none, as the profile's own default
        Assert.Null(Back(Local(Follow(new CameraProfile(new EntityId(77), 4, Vector3.Zero)))).Profile!.Rotation);
    }

    [Fact]
    public void A_path_reads_back_with_its_keys_and_a_keyed_lens_on_them()
    {
        var plain = Path(Key(0, 1), Key(1, 2), Key(2, 3));
        var back = Back(Local(plain));
        Assert.Equal(plain.Path!.Keys, back.Path!.Keys);
        Assert.Null(back.Lens);
        Assert.Equal(plain with { Path = null }, back with { Path = null });

        var built = Local(Path(Key(0, 1, 50), Key(2, 3, 70)));   // keys with their own field of view: a keyed lens
        Assert.Equal(CameraNative.LensKeys, built.Request.LensSource);
        var read = Back(built);
        Assert.Equal([50f, 70f], read.Path!.Keys.Select(k => k.FieldOfViewDegrees!.Value));
        Assert.Null(read.Lens);
        Assert.Empty(CameraRequests.ToOverride(built.Request, []).Path!.Keys);   // no key buffer: the path is there, its keys are not
    }
}
