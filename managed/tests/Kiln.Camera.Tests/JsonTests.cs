// SPDX-License-Identifier: MIT
using System.Numerics;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using Kiln;
using Xunit;
namespace CameraTests;

public sealed class JsonTests
{
    // Reflection lets the red-first test run against the pre-JSON author surface (rather than fail to compile).
    private static object? Invoke(MethodInfo? method, object? target, params object?[] args)
    {
        Assert.NotNull(method);
        try { return method.Invoke(target, args); }
        catch (TargetInvocationException e) when (e.InnerException is not null)
        { ExceptionDispatchInfo.Capture(e.InnerException).Throw(); throw; }
    }
    private static CameraOverride Read(string json) => (CameraOverride)Invoke(typeof(CameraOverride).GetMethod("FromJson", [typeof(string)]), null, json)!;
    private static string Write(CameraOverride request) => (string)Invoke(typeof(CameraOverride).GetMethod("ToJson", Type.EmptyTypes), request)!;

    [Fact]
    public void CutSlopeRoundTripsWithItsHeight()
    {
        var request = Read("""{"cutAbove":12.6,"cutSlope":{"pointX":123456.789,"pointZ":-30,"riseX":-0.2,"riseZ":0.6}}""");
        using var doc = JsonDocument.Parse(Write(request));
        var slope = doc.RootElement.GetProperty("cutSlope");
        Assert.Equal(123456.789, slope.GetProperty("pointX").GetDouble());
        Assert.Equal(-30, slope.GetProperty("pointZ").GetDouble());
        Assert.Equal(-.2f, slope.GetProperty("riseX").GetSingle());
        Assert.Equal(.6f, slope.GetProperty("riseZ").GetSingle());
        Assert.Equal(request, Read(Write(request)));
        Assert.Throws<ArgumentException>(() => CameraRequests.Build(request, CameraEndpoint.Remote, new EntityId(1), "test"));
        Assert.Throws<ArgumentException>(() => Read("""{"cutSlope":{"pointX":0,"pointZ":0,"riseX":0,"riseZ":0}}"""));
        Assert.Throws<ArgumentException>(() => Read("""{"cutAbove":0,"cutSlope":{"pointX":0,"pointZ":0,"riseX":0}}"""));
        Assert.Throws<ArgumentException>(() => Read("""{"cutAbove":0,"cutSlope":{"pointX":0,"pointZ":0,"riseX":0,"riseZ":1e80}}"""));
    }

    [Fact]
    public void LevelViewRoundTripsLocally()
    {
        var request = Read("""{"cutAbove":12.6,"detailCentre":[-1.25,10,170],"detailRadius":120}""");
        using var doc = JsonDocument.Parse(Write(request));
        Assert.Equal(12.6f, doc.RootElement.GetProperty("cutAbove").GetSingle());
        Assert.Equal(-1.25, doc.RootElement.GetProperty("detailCentre")[0].GetDouble());
        Assert.Equal(120f, doc.RootElement.GetProperty("detailRadius").GetSingle());
        Assert.Equal(request, Read(Write(request)));
        Assert.Throws<ArgumentException>(() => CameraRequests.Build(request, CameraEndpoint.Remote, new EntityId(1), "test"));
        Assert.Throws<ArgumentException>(() => Read("""{"detailRadius":10}"""));
        Assert.Throws<ArgumentException>(() => Read("""{"detailCentre":[0,0,0],"detailRadius":0}"""));
        Assert.Throws<ArgumentException>(() => Read("""{"detailCentre":[1e20,0,0]}"""));
    }

    [Fact]
    public void ClipPlanesRoundTripOnlyOnTheClient()
    {
        var lens = new CameraOverride { NearPlane = 2, FarPlane = 100 };
        var request = lens;
        Assert.Equal(lens, Read(Write(request)));
        Assert.Throws<ArgumentException>(() => CameraRequests.Build(request, CameraEndpoint.Remote, new EntityId(1), "test"));
        Assert.Throws<ArgumentException>(() => CameraRequests.Build(lens with { NearPlane = 110 }, CameraEndpoint.Local, default, "test"));
        Assert.Throws<ArgumentException>(() => CameraRequests.Build(lens with { FarPlane = null }, CameraEndpoint.Local, default, "test"));
    }

    [Fact]
    public void Lens_json_is_the_typed_record_in_camelCase_and_integer_milliseconds()
    {
        var request = new CameraOverride(Lens: new CameraLens(40), Duration: TimeSpan.FromMilliseconds(1500), Blend: new(TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(20)));
        var json = Write(request);
        using var doc = JsonDocument.Parse(json);
        Assert.Equal(1500, doc.RootElement.GetProperty("duration").GetInt32());
        Assert.Equal(10, doc.RootElement.GetProperty("blend").GetProperty("in").GetInt32());
        Assert.Equal("VisualOnly", doc.RootElement.GetProperty("inputPolicy").GetString());
        Assert.Equal(request, Read(json));
    }
    [Fact]
    public void Path_positions_and_quaternions_are_arrays_not_empty_numerics_objects()
    {
        var json = """{"path":{"keys":[{"at":0,"pose":{"position":[1.25,2,3],"rotation":[0,0,0,1]},"fieldOfViewDegrees":40},{"at":500,"pose":{"position":[4,5,6],"rotation":[0,0,0,1]},"fieldOfViewDegrees":80}]},"duration":1000}""";
        var request = Read(json);
        Assert.Equal(new WorldPosition(1.25, 2, 3), request.Path!.Keys[0].Pose.Position);
        Assert.Equal(Quaternion.Identity, request.Path.Keys[1].Pose.Rotation);
        Assert.Equal(80, request.Path.Keys[1].FieldOfViewDegrees);
        using var doc = JsonDocument.Parse(Write(request));
        Assert.Equal(3, doc.RootElement.GetProperty("path").GetProperty("keys")[0].GetProperty("pose").GetProperty("position").GetArrayLength());
        Assert.Equal(Write(request), Write(Read(Write(request))));
    }
    [Fact]
    public void Profile_vectors_ids_optional_rotation_and_shake_round_trip()
    {
        var request = new CameraOverride(Profile: new(new EntityId(123), 12, new Vector3(1,2,3), 4, CameraRotationMode.FollowHeading, Quaternion.Identity),
            Shake: new(0.2f, 3, TimeSpan.FromMilliseconds(300), uint.MaxValue), Duration: TimeSpan.FromMilliseconds(2000));
        var json = Write(request);
        Assert.DoesNotContain("lockRotation", json);
        Assert.Equal(request, Read(json));
        Assert.Equal(request with { Profile = request.Profile! with { Rotation = null } }, Read(Write(request with { Profile = request.Profile! with { Rotation = null } })));
    }
    [Fact]
    public void A_profile_that_comes_closer_round_trips_with_its_numbers()
    {
        // 0.2.0-dev.33.28
        var closer = new CameraProfile(new EntityId(12), 8, new Vector3(0, 2, 0), Collision: CameraCollisionPolicy.Closer);
        var request = new CameraOverride(Profile: closer);
        Assert.Equal(request, Read(Write(request)));
        Assert.DoesNotContain("closer", Write(request));   // null: the defaults
        request = request with { Profile = closer with { Closer = new CameraCloser { BallMetres = 0.5f, LeastMetres = 2, In = TimeSpan.FromMilliseconds(80), Out = TimeSpan.FromMilliseconds(900) } } };
        Assert.Equal(request, Read(Write(request)));
        var part = Read("""{"profile":{"follow":12,"distance":8,"offsetLocal":[0,2,0],"collision":"Closer","closer":{"out":900}}}""").Profile!.Closer!;
        Assert.Equal(new CameraCloser { Out = TimeSpan.FromMilliseconds(900) }, part);   // what it leaves out has its default
    }

    [Fact]
    public void A_profile_that_goes_by_its_targets_movement_round_trips()
    {
        // 0.2.0-dev.33.28
        var plain = new CameraProfile(new EntityId(12), 8, new Vector3(0, 2, 0));
        var text = Write(new CameraOverride(Profile: plain));
        Assert.DoesNotContain("peed", text);   // not set: as before
        Assert.DoesNotContain("lead", text);
        var air = plain with
        {
            BySpeed = [new(0, -1), new(20), new(45, 2.5f, 14)], SpeedEase = TimeSpan.FromMilliseconds(750),
            Lead = new CameraLead { Seconds = 0.2f, MostMetres = 3, Ease = TimeSpan.FromSeconds(1) },
        };
        var back = Read(Write(new CameraOverride(Profile: air))).Profile!;
        Assert.Equal(air.BySpeed, back.BySpeed!);
        Assert.Equal(air with { BySpeed = null }, back with { BySpeed = null });
        back = Read("""{"profile":{"follow":12,"distance":8,"offsetLocal":[0,2,0],"bySpeed":[{"metresPerSecond":3}],"lead":{}}}""").Profile!;
        Assert.Equal([new CameraSpeedRow(3)], back.BySpeed!);   // what it leaves out has its default
        Assert.Equal((TimeSpan.FromMilliseconds(600), new CameraLead()), (back.SpeedEase, back.Lead));
    }
    [Fact]
    public void A_profile_that_leans_and_trembles_round_trips()
    {
        // 0.2.0-dev.33.28
        var plain = new CameraProfile(new EntityId(12), 8, new Vector3(0, 2, 0)) { BySpeed = [new(3)] };
        var text = Write(new CameraOverride(Profile: plain));
        Assert.DoesNotContain("tilt", text);   // not set: as before
        Assert.DoesNotContain("remble", text);
        var air = plain with
        {
            BySpeed = [new(40), new(55, 1, 2) { TrembleMetres = 0.03f }], TrembleHz = 11,
            Tilt = new CameraTilt { DegreesPerTurnRate = 0.05f, MostDegrees = 6, Ease = TimeSpan.FromMilliseconds(500) },
        };
        var back = Read(Write(new CameraOverride(Profile: air))).Profile!;
        Assert.Equal(air.BySpeed, back.BySpeed!);
        Assert.Equal(air with { BySpeed = null }, back with { BySpeed = null });
        back = Read("""{"profile":{"follow":12,"distance":8,"offsetLocal":[0,2,0],"tilt":{}}}""").Profile!;
        Assert.Equal((new CameraTilt(), 9f), (back.Tilt, back.TrembleHz));   // what it leaves out has its default
        Assert.Null(Read("""{"profile":{"follow":12,"distance":8,"offsetLocal":[0,2,0],"tilt":null}}""").Profile!.Tilt);
    }
    [Fact]
    public void A_top_down_base_view_from_300_m_reads_from_json()
    {
        // 0.2.0-dev.31.25: no distance or size caps beyond the world bound
        var json = """{"profile":{"follow":0,"distance":300,"offsetLocal":[0,0,150],"offsetWorldY":277,"rotationMode":"FixedWorld","rotation":[0.70710677,0,0,0.70710677]},"lens":{"fieldOfViewDegrees":170},"shake":{"amplitudeMetres":2,"frequencyHz":45,"falloff":0}}""";
        var request = Read(json);
        Assert.Equal((300f, 150f, 277f, 170f, 2f, 45f), (request.Profile!.Distance, request.Profile.OffsetLocal.Z, request.Profile.OffsetWorldY, request.Lens!.FieldOfViewDegrees,
            request.Shake!.AmplitudeMetres, request.Shake.FrequencyHz));
        Assert.Equal(request, Read(Write(request)));
    }
    [Fact]
    public void Mode_names_are_exact_and_no_world_or_capability_is_needed()
    {
        var request = new CameraOverride(Mode: new(CameraMode.PlayerCameraBuildingFirstPerson, CameraTransitionOverride.CameraTransitionLerpSpeed), InputPolicy: CameraInputPolicy.StockMode);
        Assert.Equal(request, Read(Write(request)));
        Assert.Contains("PlayerCameraBuildingFirstPerson", Write(request));
        Assert.Equal(TimeSpan.Zero, Read("""{"lens":{"fieldOfViewDegrees":40}}""").Duration); // same default as the authored record: ten seconds at dispatch
    }
    [Fact]
    public void JsonElement_can_be_read_from_a_larger_authoring_document()
    {
        using var doc = JsonDocument.Parse("""{"camera":{"lens":{"fieldOfViewDegrees":40}}}""");
        var method = typeof(CameraOverride).GetMethod("FromJson", [typeof(JsonElement)]);
        var value = (CameraOverride)Invoke(method, null, doc.RootElement.GetProperty("camera"))!;
        Assert.Equal(new CameraLens(40), value.Lens);
    }
    [Theory]
    [InlineData("{}")]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("{not json}")]
    [InlineData("""{"lens":{"fieldOfViewDegrees":40},"typo":true}""")]
    [InlineData("""{"lens":{"fieldOfViewDegrees":40},"Lens":{"fieldOfViewDegrees":80}}""")]
    [InlineData("""{"lens":{"fieldOfViewDegrees":40,"fieldOfViewDegrees":80}}""")]
    [InlineData("""{"lens":{"fieldOfViewDegrees":40},"duration":1.5}""")]
    [InlineData("""{"lens":{"fieldOfViewDegrees":40},"duration":"00:00:01"}""")]
    [InlineData("""{"lens":{"fieldOfViewDegrees":40},"inputPolicy":"visualonly"}""")]
    [InlineData("""{"lens":{"fieldOfViewDegrees":40},"inputPolicy":0}""")]
    [InlineData("""{"lens":{"fieldOfViewDegrees":40},"inputPolicy":"0"}""")]
    [InlineData("""{"lens":{}}""")]
    [InlineData("""{"lens":{"fieldOfViewDegrees":180}}""")]
    [InlineData("""{"profile":{"follow":1,"distance":-1,"offsetLocal":[0,0,0]}}""")]
    [InlineData("""{"shake":{"amplitudeMetres":-0.5,"frequencyHz":2,"falloff":0}}""")]
    [InlineData("""{"mode":{"mode":"PlayerCameraBuildingFirstPerson"},"inputPolicy":"VisualOnly"}""")]
    [InlineData("""{"profile":{"follow":1,"distance":10,"offsetLocal":[0,0,0],"lockRotation":true}}""")]
    [InlineData("""{"profile":{"follow":1,"distance":10,"offsetLocal":[0,0]}}""")]
    [InlineData("""{"profile":{"follow":1,"distance":10,"offsetLocal":[0,0,0],"rotation":[0,0,0,0]}}""")]
    [InlineData("""{"profile":{"follow":-1,"distance":10,"offsetLocal":[0,0,0]}}""")]
    [InlineData("""{"profile":{"follow":1,"distance":10,"offsetLocal":[0,0,0],"collision":"Stock"}}""")]
    [InlineData("""{"profile":{"follow":1,"distance":10,"offsetLocal":[0,0,0],"closer":{}}}""")]
    [InlineData("""{"profile":{"follow":1,"distance":10,"offsetLocal":[0,0,0],"bySpeed":{}}}""")]
    [InlineData("""{"profile":{"follow":1,"distance":10,"offsetLocal":[0,0,0],"bySpeed":[{}]}}""")]
    [InlineData("""{"profile":{"follow":1,"distance":10,"offsetLocal":[0,0,0],"bySpeed":[{"metresPerSecond":2},{"metresPerSecond":1}]}}""")]
    [InlineData("""{"profile":{"follow":1,"distance":10,"offsetLocal":[0,0,0],"bySpeed":[{"metresPerSecond":2,"metres":1}]}}""")]
    [InlineData("""{"profile":{"follow":1,"distance":10,"offsetLocal":[0,0,0],"speedEase":null}}""")]
    [InlineData("""{"profile":{"follow":1,"distance":10,"offsetLocal":[0,0,0],"speedEase":0.5}}""")]
    [InlineData("""{"profile":{"follow":1,"distance":10,"offsetLocal":[0,0,0],"lead":{"most":4}}}""")]
    [InlineData("""{"profile":{"follow":1,"distance":10,"offsetLocal":[0,0,0],"lead":{"mostMetres":-4}}}""")]
    [InlineData("""{"profile":{"follow":1,"distance":10,"offsetLocal":[0,0,0],"tilt":{"most":4}}}""")]
    [InlineData("""{"profile":{"follow":1,"distance":10,"offsetLocal":[0,0,0],"tilt":{"mostDegrees":-4}}}""")]
    [InlineData("""{"profile":{"follow":1,"distance":10,"offsetLocal":[0,0,0],"tilt":[1,2]}}""")]
    [InlineData("""{"profile":{"follow":1,"distance":10,"offsetLocal":[0,0,0],"trembleHz":-1}}""")]
    [InlineData("""{"profile":{"follow":1,"distance":10,"offsetLocal":[0,0,0],"trembleHz":null}}""")]
    [InlineData("""{"profile":{"follow":1,"distance":10,"offsetLocal":[0,0,0],"bySpeed":[{"metresPerSecond":2,"trembleMetres":-0.1}]}}""")]
    [InlineData("""{"profile":{"follow":1,"distance":10,"offsetLocal":[0,0,0],"collision":"Closer","closer":{"ball":1}}}""")]
    [InlineData("""{"profile":{"follow":1,"distance":10,"offsetLocal":[0,0,0],"collision":"Closer","closer":{"ballMetres":-1}}}""")]
    [InlineData("""{"path":{"keys":[{"at":0,"pose":{"position":[0,0,0],"rotation":[0,0,0,1]}},{"at":1,"pose":{"position":[0,0,0],"rotation":[0,0,0,1]},"fieldOfViewDegrees":40}]}}""")]
    public void Invalid_json_is_an_argument_error_before_any_native_access(string json) => Assert.Throws<ArgumentException>(() => Read(json));
    // tools/ApiScan (gen-apis.sh) compiles Kiln.Camera's sources without source generators: a JsonSerializerContext
    // would have no generated half there (CS0534), and the analyzer table could not be regenerated.
    [Fact]
    public void The_codec_needs_no_source_generator()
    {
        var generated = typeof(CameraOverride).Assembly.GetTypes().Where(t => t.IsSubclassOf(typeof(System.Text.Json.Serialization.JsonSerializerContext)));
        Assert.Empty(generated);
    }

    [Fact]
    public void Null_where_the_record_allows_it_is_absent_and_elsewhere_refused()
    {
        Assert.Equal(new CameraOverride(Lens: new CameraLens(40)), Read("""{"lens":{"fieldOfViewDegrees":40},"shake":null,"blend":null}"""));
        Assert.Throws<ArgumentException>(() => Read("""{"lens":{"fieldOfViewDegrees":40},"duration":null}"""));
        Assert.Throws<ArgumentException>(() => Read("""{"lens":{"fieldOfViewDegrees":null}}"""));
        var profile = Read("""{"profile":{"follow":0,"distance":8,"offsetLocal":[0,1,0],"rotation":null}}""");
        Assert.Null(profile.Profile!.Rotation);
        Assert.Throws<ArgumentException>(() => Read("""{"profile":{"follow":0,"distance":8,"offsetLocal":[0,1,0],"collision":null}}"""));
    }

    [Fact]
    public void Writing_does_not_round_fractional_milliseconds_or_invalid_values()
    {
        Assert.Throws<ArgumentException>(() => Write(new(Lens: new(40), Duration: TimeSpan.FromTicks(15000))));
        Assert.Throws<ArgumentException>(() => Write(new(Lens: new(float.NaN))));
    }
}
