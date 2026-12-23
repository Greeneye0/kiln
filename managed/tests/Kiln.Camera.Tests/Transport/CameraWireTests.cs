// SPDX-License-Identifier: MIT
// The wire of channel kiln.camera v1 (chapter 03 §4.6): fixed ids, the layout's sizes (the reference model's numbers),
// round trips of every message, and the limits checked before allocation on decode.
using System.Buffers.Binary;
using Kiln.CameraTransport;
using Xunit;

namespace Kiln.CameraTests.Transport;

public sealed class CameraWireTests
{
    private static readonly WireBinding B = new(0xABCDEF, 0x5E4E, 9, 0xC11E47, 3, 42, 77);
    private static readonly WireHeader H = new(B, 5, 1000, 3, 17, 2);

    [Fact]
    public void Message_ids_are_the_chapter_s_and_never_move()
    {
        Assert.Equal([0, 1, 2, 3, 4, 5, 6, 7, 8, 9], Enum.GetValues<CameraMessage>().Select(m => (int)m));
        Assert.Equal(
            ["Hello", "Welcome", "Apply", "Update", "End", "Ack", "Ended", "Heartbeat", "Status", "Kick"],
            Enum.GetValues<CameraMessage>().Select(m => m.ToString()));
        Assert.Equal((27, 13), (CameraReasons.BodyTooLarge, CameraEndReasons.CancelledBeforeApply));
    }

    [Fact]
    public void A_256_key_request_round_trips_under_16384_bytes()
    {
        var r = Requests.Path();
        var apply = CameraWire.Mutation(CameraMessage.Apply, H, 0, r, CameraWireAbi.MaxBody)!;
        // the reference model's arithmetic: header 84, fixed blob 22, count 2, 256 keys of 48, shake 16 (keyed lens: no static f32)
        Assert.Equal(84 + 22 + 16 + 2 + 256 * 48, apply.Length);
        Assert.True(apply.Length < CameraWireAbi.MaxBody);
        Assert.True(CameraWire.TryMutation(CameraMessage.Apply, apply, CameraWireAbi.MaxBody, CameraWireAbi.MaxKeys, out var m));
        Assert.Equal(H, m!.Header);
        Assert.True(r.SameAs(m.Request));
        var update = CameraWire.Mutation(CameraMessage.Update, H, CameraWireAbi.TimingRestart, r, CameraWireAbi.MaxBody)!;
        Assert.Equal(apply.Length + 1, update.Length);
        Assert.True(CameraWire.TryMutation(CameraMessage.Update, update, CameraWireAbi.MaxBody, CameraWireAbi.MaxKeys, out var u));
        Assert.Equal(CameraWireAbi.TimingRestart, u!.Timing);
        Assert.True(r.SameAs(u.Request));
    }

    [Fact]
    public void The_layout_has_the_reference_model_s_sizes()
    {
        var oneKey = CameraWire.Mutation(CameraMessage.Apply, H, 0, Requests.Path(1, 1000), CameraWireAbi.MaxBody)!;
        var twoKeys = CameraWire.Mutation(CameraMessage.Apply, H, 0, Requests.Path(2, 1000), CameraWireAbi.MaxBody)!;
        Assert.Equal(CameraWireAbi.KeyBytes, twoKeys.Length - oneKey.Length);
        Assert.Equal(84, CameraWire.Mutation(CameraMessage.End, H, 0, null, CameraWireAbi.MaxBody)!.Length);
        Assert.Equal(84 + 22 + 4, CameraWire.Mutation(CameraMessage.Apply, H, 0, Requests.Lens(), CameraWireAbi.MaxBody)!.Length);
        Assert.Equal(84 + 22 + 42 + 16, CameraWire.Mutation(CameraMessage.Apply, H, 0, Requests.Profile(), CameraWireAbi.MaxBody)!.Length);
        // a key: at_ms u32, then three little-endian doubles, then the floats
        var key = oneKey.AsSpan(84 + 22 + 16 + 2);
        Assert.Equal(0u, BinaryPrimitives.ReadUInt32LittleEndian(key));
        Assert.Equal(1000.5, BinaryPrimitives.ReadDoubleLittleEndian(key[4..]));
        Assert.Equal(1e6, BinaryPrimitives.ReadDoubleLittleEndian(key[20..]));
        Assert.Equal(40f, BinaryPrimitives.ReadSingleLittleEndian(key[44..]));
        // the common header: token first, revision last
        Assert.Equal(0xABCDEFul, BinaryPrimitives.ReadUInt64LittleEndian(oneKey));
        Assert.Equal(2ul, BinaryPrimitives.ReadUInt64LittleEndian(oneKey.AsSpan(76)));
    }

    [Fact]
    public void Every_message_round_trips()
    {
        var hello = new HelloMessage(1, 0xC11E47, 3, 1001, CameraWireAbi.RemoteParts, 256, 16384);
        Assert.True(CameraWire.TryHello(CameraWire.Hello(hello), out var h2));
        Assert.Equal(hello, h2);
        var welcome = new WelcomeMessage(0xC11E47, 3, 0x5E4E, 9, 42, 77, 0xABCDEF, CameraWireAbi.CapLocalFov, 9000, 128);
        Assert.True(CameraWire.TryWelcome(CameraWire.Welcome(welcome), out var w2));
        Assert.Equal(welcome, w2);
        var ack = new AckMessage(H, false, CameraReasons.NoCameraFrame, CameraWireAbi.CommitNone, CameraWireAbi.FlagMayHaveApplied, 9, 10, 20, "no frame ä");
        Assert.True(CameraWire.TryAck(CameraWire.Ack(ack), out var a2));
        Assert.Equal(ack, a2);
        var ended = new EndedMessage(H, CameraEndReasons.Expired, CameraReasons.None, 77);
        Assert.True(CameraWire.TryEnded(CameraWire.Ended(ended), out var e2));
        Assert.Equal(ended, e2);
        var hb = new HeartbeatMessage(B, 4, 17, 1000, 2);
        Assert.True(CameraWire.TryHeartbeat(CameraWire.Heartbeat(hb), out var hb2));
        Assert.Equal(hb, hb2);
        var st = new StatusMessage(B, 4, 0, 0, 0, 0);
        Assert.True(CameraWire.TryStatus(CameraWire.Status(st), out var st2));
        Assert.Equal(st, st2);
        var profile = CameraWire.Mutation(CameraMessage.Apply, H, 0, Requests.Profile(), CameraWireAbi.MaxBody)!;
        Assert.True(CameraWire.TryMutation(CameraMessage.Apply, profile, CameraWireAbi.MaxBody, 256, out var p2));
        Assert.True(Requests.Profile().SameAs(p2!.Request));
        var closer = CameraWire.Mutation(CameraMessage.Update, H, CameraWireAbi.TimingPreserve, Requests.Closer(), CameraWireAbi.MaxBody)!;
        Assert.True(CameraWire.TryMutation(CameraMessage.Update, closer, CameraWireAbi.MaxBody, 256, out var c2));
        Assert.True(Requests.Closer().SameAs(c2!.Request));
        Assert.Equal((0.25f, 1.75f, 40u, 700u), (c2.Request!.BallMetres, c2.Request.LeastMetres, c2.Request.CloserInMs, c2.Request.CloserOutMs));
        var motion = CameraWire.Mutation(CameraMessage.Update, H, CameraWireAbi.TimingPreserve, Requests.Motion(), CameraWireAbi.MaxBody)!;
        Assert.True(CameraWire.TryMutation(CameraMessage.Update, motion, CameraWireAbi.MaxBody, 256, out var v2));
        Assert.True(Requests.Motion().SameAs(v2!.Request) && !Requests.Profile().SameAs(v2.Request));
        Assert.Equal((new WireSpeedRow(45, 2.5f, 14), 650u, 0.12f, 4f, 800u), (v2.Request!.SpeedRows[2], v2.Request.SpeedEaseMs, v2.Request.LeadSeconds, v2.Request.LeadMostMetres, v2.Request.LeadEaseMs));
        var tilt = CameraWire.Mutation(CameraMessage.Update, H, CameraWireAbi.TimingPreserve, Requests.Tilt(), CameraWireAbi.MaxBody)!;
        Assert.True(CameraWire.TryMutation(CameraMessage.Update, tilt, CameraWireAbi.MaxBody, 256, out var t2));
        Assert.True(Requests.Tilt().SameAs(t2!.Request) && !Requests.Motion().SameAs(t2.Request));
        Assert.Equal((new WireSpeedRow(45, 2.5f, 14, 0.03f), 0.045f, 5f, 350u, 9f), (t2.Request!.SpeedRows[2], t2.Request.TiltPerRate, t2.Request.TiltMost, t2.Request.TiltEaseMs, t2.Request.TrembleHz));
        var kick = new KickMessage(B, 5, 1000, 3, Requests.Beat);
        Assert.True(CameraWire.TryKick(CameraWire.Kick(kick), out var k2));
        Assert.Equal(kick, k2);
        var mode = new CameraWireRequest { Parts = CameraWireAbi.PartMode, InputPolicy = CameraWireAbi.StockMode, DurationMs = 5000, CameraId = 34, Transition = 2 };
        Assert.True(CameraWire.TryMutation(CameraMessage.Apply, CameraWire.Mutation(CameraMessage.Apply, H, 0, mode, CameraWireAbi.MaxBody), CameraWireAbi.MaxBody, 256, out var m2));
        Assert.Equal(mode, m2!.Request! with { Keys = mode.Keys });
        Assert.True(CameraWire.TryMutation(CameraMessage.End, CameraWire.Mutation(CameraMessage.End, H, 0, null, CameraWireAbi.MaxBody), CameraWireAbi.MaxBody, 256, out var end));
        Assert.Null(end!.Request);
    }

    // 0.2.0-dev.33.28: collision Closer. A Kiln before it refuses a whole request whose collision it does not know, and
    // reads a profile of 42 bytes.
    [Fact]
    public void A_client_without_the_bit_gets_the_bytes_of_a_profile_without_collision()
    {
        const ulong older = CameraWireAbi.RemoteParts & ~CameraWireAbi.CapLocalCloser;
        byte[] Bytes(CameraWireRequest r) => CameraWire.Mutation(CameraMessage.Apply, H, 0, r, CameraWireAbi.MaxBody)!;
        Assert.Equal(Bytes(Requests.Profile()), Bytes(CameraWire.For(Requests.Closer(), older)));
        Assert.Equal(Bytes(Requests.Closer()), Bytes(CameraWire.For(Requests.Closer(), CameraWireAbi.RemoteParts)));
        Assert.Equal(CameraWireAbi.CloserBytes, Bytes(Requests.Closer()).Length - Bytes(Requests.Profile()).Length);
        foreach (var r in new[] { Requests.Lens(), Requests.Path(3, 2000), Requests.Profile() }) Assert.Same(r, CameraWire.For(r, older));   // what an older Kiln reads anyway
        Assert.False(CameraWire.TryMutation(CameraMessage.Apply, Bytes(Requests.Closer())[..^1], CameraWireAbi.MaxBody, 256, out _));          // cut short
        // and what it makes of its target's movement: a part bit of its own, last in the blob
        const ulong before = older & ~CameraWireAbi.CapLocalMotion;
        Assert.Equal(Bytes(Requests.Profile()), Bytes(CameraWire.For(Requests.Motion(), before)));
        Assert.Equal(Bytes(Requests.Motion()), Bytes(CameraWire.For(Requests.Motion(), older)));
        Assert.Equal(CameraWireAbi.MotionBytes + 3 * CameraWireAbi.SpeedRowBytes, Bytes(Requests.Motion()).Length - Bytes(Requests.Profile()).Length);
        Assert.False(CameraWire.TryMutation(CameraMessage.Apply, Bytes(Requests.Motion())[..^1], CameraWireAbi.MaxBody, 256, out _));
        var lying = Bytes(Requests.Motion() with { SpeedRows = [] });
        Assert.True(CameraWire.TryMutation(CameraMessage.Apply, lying, CameraWireAbi.MaxBody, 256, out _));   // a lead alone
        lying[^CameraWireAbi.MotionBytes] = 1;                                                                 // a row it does not hold
        Assert.False(CameraWire.TryMutation(CameraMessage.Apply, lying, CameraWireAbi.MaxBody, 256, out _));
        Assert.Equal(CameraReasons.Bounds, CameraWire.Validate(Requests.Motion() with { SpeedRows = [.. Enumerable.Range(0, 17).Select(i => new WireSpeedRow(i, 0, 0))] }));
    }

    // Tilt and tremble: one more part, behind the motion, with a bit of its own.
    [Fact]
    public void A_client_without_the_tilt_bit_gets_the_bytes_of_a_profile_without_it()
    {
        const ulong older = CameraWireAbi.RemoteParts & ~CameraWireAbi.CapLocalTilt;
        byte[] Bytes(CameraWireRequest r) => CameraWire.Mutation(CameraMessage.Apply, H, 0, r, CameraWireAbi.MaxBody)!;
        bool Decodes(byte[] body) => CameraWire.TryMutation(CameraMessage.Apply, body, CameraWireAbi.MaxBody, 256, out _);
        var tilt = Requests.Tilt();
        Assert.Equal(Bytes(Requests.Motion()), Bytes(CameraWire.For(Requests.Tilt(), older)));
        Assert.Equal(Bytes(Requests.Profile()), Bytes(CameraWire.For(Requests.Tilt(), older & ~CameraWireAbi.CapLocalMotion)));
        Assert.Same(tilt, CameraWire.For(tilt, CameraWireAbi.RemoteParts));
        // without the rows it keeps its tilt, and has no tremble left
        var alone = CameraWire.For(tilt, CameraWireAbi.RemoteParts & ~CameraWireAbi.CapLocalMotion);
        Assert.Equal((CameraReasons.None, 0.045f, 0f, 0), (CameraWire.Validate(alone), alone.TiltPerRate, alone.TrembleHz, alone.SpeedRows.Length));
        Assert.Equal(CameraWireAbi.TiltBytes, Bytes(alone).Length - Bytes(Requests.Profile()).Length);
        // a tremble alone goes with the rows, or not at all
        var trembles = tilt with { TiltPerRate = 0, TiltMost = 0, TiltEaseMs = 0 };
        Assert.True(Decodes(Bytes(trembles)));
        Assert.Equal(Bytes(Requests.Profile()), Bytes(CameraWire.For(trembles, CameraWireAbi.RemoteParts & ~CameraWireAbi.CapLocalMotion)));
        Assert.Equal(CameraWireAbi.TiltBytes + 3 * CameraWireAbi.TrembleBytes, Bytes(tilt).Length - Bytes(Requests.Motion()).Length);
        Assert.False(Decodes(Bytes(tilt)[..^1]));
        // the count: none, or one for each row
        var lying = Bytes(tilt);
        var countAt = lying.Length - 3 * CameraWireAbi.TrembleBytes - 1;
        Assert.Equal(3, lying[countAt]);
        foreach (var count in new byte[] { 0, 1, 2, 4, 255 })
        {
            lying[countAt] = count;
            Assert.False(Decodes(lying), $"{count} trembles for 3 rows");
        }
        lying[countAt] = 3;
        Assert.True(Decodes(lying));
        lying.AsSpan(countAt + 1).Clear();       // three that say nothing are written as none
        Assert.False(Decodes(lying));
        var rowless = Bytes(alone);
        rowless[^1] = 1;                         // a tremble for a row it does not have
        Assert.False(Decodes([.. rowless, 0, 0, 0, 63]));
    }

    [Fact]
    public void A_push_past_its_limits_or_without_a_lease_decodes_to_nothing()
    {
        static bool Decodes(KickMessage m) => CameraWire.TryKick(CameraWire.Kick(m), out _);
        var good = new KickMessage(B, 5, 1000, 3, Requests.Beat);
        Assert.Equal(CameraWireAbi.BindingBytes + 44, CameraWire.Kick(good).Length);
        Assert.True(Decodes(good));
        Assert.True(Decodes(good with { Kick = new(-1_000_000, 0, 0, 0, 1) }));
        Assert.True(Decodes(good with { Kick = new(0, 0, 0, 60000, 60000) }));
        Assert.False(Decodes(good with { OwnerToken = 0 }));
        Assert.False(Decodes(good with { Lease = 0 }));
        Assert.False(Decodes(good with { Sequence = 0 }));
        foreach (var bad in new WireKick[] { new(float.NaN, 0, 0, 1, 1), new(0, float.PositiveInfinity, 0, 1, 1), new(0, 0, 1_000_001, 1, 1), new(0, 1, 0, 0, 0), new(0, 1, 0, 60000, 60001), new(0, 1, 0, uint.MaxValue, 2) })
        {
            Assert.False(CameraWire.Valid(bad), bad.ToString());
            Assert.False(Decodes(good with { Kick = bad }), bad.ToString());
        }
    }

    // The bridge's two conversions: what native hands to the server's binding is what the player's client applies.
    [Fact]
    public unsafe void A_request_comes_through_the_native_shape_unchanged()
    {
        foreach (var r in new[] { Requests.Lens(), Requests.Path(3, 2000), Requests.Profile(), Requests.Closer(), Requests.Motion(), Requests.Motion() with { SpeedRows = [], SpeedEaseMs = 0 }, Requests.Tilt(),
                     Requests.Profile() with { Parts = Requests.Profile().Parts | CameraWireAbi.PartTilt, TiltPerRate = -0.1f, TiltMost = 3 }, Requests.Tilt() with { TiltPerRate = 0, TiltMost = 0, TiltEaseMs = 0 } })
        {
            var keys = new CameraNative.Key[Math.Max(1, r.Keys.Length)];
            var q = CameraNativeWire.ToNative(r, keys);
            Assert.Equal(0u, q.Parts & (CameraWireAbi.PartMotion | CameraWireAbi.PartTilt));   // native has no such parts
            fixed (CameraNative.Key* k = keys)
            {
                q.Keys = r.Keys.Length == 0 ? null : k;
                Assert.True(r.SameAs(CameraNativeWire.FromNative(&q)), $"parts {r.Parts}");
            }
        }
    }

    [Fact]
    public void An_oversized_request_is_not_encoded_and_an_oversized_body_is_not_decoded()
    {
        Assert.Null(CameraWire.Mutation(CameraMessage.Apply, H, 0, Requests.Path(), 4000));
        var apply = CameraWire.Mutation(CameraMessage.Apply, H, 0, Requests.Path(), CameraWireAbi.MaxBody)!;
        Assert.False(CameraWire.TryMutation(CameraMessage.Apply, apply, 4000, 256, out _));   // the negotiated body maximum
        Assert.False(CameraWire.TryMutation(CameraMessage.Apply, new byte[CameraWireAbi.MaxBody + 1], int.MaxValue, 256, out _));  // 16384 in any case
        Assert.False(CameraWire.TryMutation(CameraMessage.Apply, apply, CameraWireAbi.MaxBody, 128, out _));  // more keys than negotiated
    }

    [Fact]
    public void A_key_count_is_checked_against_the_limit_and_the_bytes_before_the_array_is_made()
    {
        var oneKey = CameraWire.Mutation(CameraMessage.Apply, H, 0, Requests.Path(1, 1000), CameraWireAbi.MaxBody)!;
        var countAt = 84 + 22 + 16;
        var lying = (byte[])oneKey.Clone();
        BinaryPrimitives.WriteUInt16LittleEndian(lying.AsSpan(countAt), 60000);   // claims 60000 keys in a body holding one
        Assert.False(CameraWire.TryMutation(CameraMessage.Apply, lying, CameraWireAbi.MaxBody, 256, out _));
        BinaryPrimitives.WriteUInt16LittleEndian(lying.AsSpan(countAt), 257);
        Assert.False(CameraWire.TryMutation(CameraMessage.Apply, lying, CameraWireAbi.MaxBody, 256, out _));
        BinaryPrimitives.WriteUInt16LittleEndian(lying.AsSpan(countAt), 0);
        Assert.False(CameraWire.TryMutation(CameraMessage.Apply, lying, CameraWireAbi.MaxBody, 256, out _));
        Assert.False(CameraWire.TryMutation(CameraMessage.Apply, oneKey[..^1], CameraWireAbi.MaxBody, 256, out _));         // truncated
        Assert.False(CameraWire.TryMutation(CameraMessage.Apply, [.. oneKey, 0], CameraWireAbi.MaxBody, 256, out _));       // trailing byte
        Assert.Equal(CameraReasons.Bounds, CameraWire.Validate(Requests.Path(257, 120000)));
    }

    public static TheoryData<string> Corruptions() => ["parts 128", "tilt without profile", "tilt NaN", "tilt most -1", "tremble NaN", "tremble -1", "tremble hz -1", "tremble hz NaN", "tremble without its part", "motion without profile", "speed NaN", "speed -1", "speeds not rising", "row infinite", "lead NaN", "most -1", "parts 0", "policy 3", "lens source 3", "rotation 3", "collision 2", "ball NaN", "ball -0.1", "least infinite", "least -1", "fov NaN",
        "camera id 46", "transition 3", "timing 2", "path and profile", "mode and lens", "keyed fov without keys", "first key not at 0",
        "keys out of order", "key after duration", "infinite position", "quaternion not unit", "duration 0", "duration 120001",
        "blends past duration", "priority 1001", "distance -0.2", "shake amplitude -0.1", "shake frequency -1", "falloff past duration",
        "lens 0.5 degrees", "lens 179.5 degrees", "key past the world bound"];

    [Theory]
    [MemberData(nameof(Corruptions))]
    public void A_wrong_enum_part_or_number_decodes_to_nothing(string what)
    {
        CameraWireRequest r = what switch
        {
            "parts 128" => Requests.Lens() with { Parts = CameraWireAbi.PartLens | 128 },
            "tilt without profile" => Requests.Lens() with { Parts = CameraWireAbi.PartLens | CameraWireAbi.PartTilt },
            "tilt NaN" => Requests.Tilt() with { TiltPerRate = float.NaN },
            "tilt most -1" => Requests.Tilt() with { TiltMost = -1 },
            "tremble NaN" => Requests.Tilt() with { SpeedRows = [new(2, 0, 0, float.NaN)] },
            "tremble -1" => Requests.Tilt() with { SpeedRows = [new(2, 0, 0, -1)] },
            "tremble hz -1" => Requests.Tilt() with { TrembleHz = -1 },
            "tremble hz NaN" => Requests.Tilt() with { TrembleHz = float.NaN },
            "tremble without its part" => Requests.Motion() with { SpeedRows = [new(2, 0, 0, 1)] },
            "motion without profile" => Requests.Lens() with { Parts = CameraWireAbi.PartLens | CameraWireAbi.PartMotion },
            "speed NaN" => Requests.Motion() with { SpeedRows = [new(float.NaN, 0, 0)] },
            "speed -1" => Requests.Motion() with { SpeedRows = [new(-1, 0, 0)] },
            "speeds not rising" => Requests.Motion() with { SpeedRows = [new(2, 0, 0), new(2, 1, 0)] },
            "row infinite" => Requests.Motion() with { SpeedRows = [new(2, float.PositiveInfinity, 0)] },
            "lead NaN" => Requests.Motion() with { LeadSeconds = float.NaN },
            "most -1" => Requests.Motion() with { LeadMostMetres = -1 },
            "parts 0" => Requests.Lens() with { Parts = 0, LensSource = 0 },
            "policy 3" => Requests.Lens() with { InputPolicy = 3 },
            "lens source 3" => Requests.Lens() with { LensSource = 3 },
            "rotation 3" => Requests.Profile() with { RotationMode = 3 },
            "collision 2" => Requests.Profile() with { Collision = 2 },
            "ball NaN" => Requests.Closer() with { BallMetres = float.NaN },
            "ball -0.1" => Requests.Closer() with { BallMetres = -0.1f },
            "least infinite" => Requests.Closer() with { LeastMetres = float.PositiveInfinity },
            "least -1" => Requests.Closer() with { LeastMetres = -1 },
            "fov NaN" => Requests.Lens(float.NaN),
            "camera id 46" => new CameraWireRequest { Parts = CameraWireAbi.PartMode, DurationMs = 1000, CameraId = 46 },
            "transition 3" => new CameraWireRequest { Parts = CameraWireAbi.PartMode, DurationMs = 1000, Transition = 3 },
            "timing 2" => Requests.Lens(),
            "path and profile" => Requests.Profile() with { Parts = CameraWireAbi.PartProfile | CameraWireAbi.PartPath, Keys = Requests.Path(1, 1000).Keys },
            "mode and lens" => Requests.Lens() with { Parts = CameraWireAbi.PartLens | CameraWireAbi.PartMode },
            "keyed fov without keys" => Requests.Path(2, 1000) with { LensSource = CameraWireAbi.LensConstant, FovDegrees = 50 },
            "first key not at 0" => Requests.Path(2, 1000) with { Keys = [Requests.Path(2, 1000).Keys[0] with { AtMs = 1 }, Requests.Path(2, 1000).Keys[1]] },
            "keys out of order" => Requests.Path(3, 2000) with { Keys = [.. Requests.Path(3, 2000).Keys.Select((k, i) => i == 2 ? k with { AtMs = 400 } : k)] },
            "key after duration" => Requests.Path(3, 700) with { BlendInMs = 0, BlendOutMs = 0 },
            "infinite position" => Requests.Path(1, 1000) with { Keys = [Requests.Path(1, 1000).Keys[0] with { X = double.PositiveInfinity }] },
            "quaternion not unit" => Requests.Path(1, 1000) with { Keys = [Requests.Path(1, 1000).Keys[0] with { Qw = 0.9f }] },
            "duration 0" => Requests.Lens(durationMs: 0),
            "duration 120001" => Requests.Lens(durationMs: 120001),
            "blends past duration" => Requests.Lens(durationMs: 1000) with { BlendInMs = 600, BlendOutMs = 500 },
            "priority 1001" => Requests.Lens() with { Priority = 1001 },
            "distance -0.2" => Requests.Profile() with { Distance = -0.2f },
            "shake amplitude -0.1" => Requests.Profile() with { Amplitude = -0.1f },
            "shake frequency -1" => Requests.Profile() with { Frequency = -1 },
            "falloff past duration" => Requests.Profile() with { FalloffMs = 9000 },
            "lens 0.5 degrees" => Requests.Lens(0.5f),
            "lens 179.5 degrees" => Requests.Lens(179.5f),
            "key past the world bound" => Requests.Path(1, 1000) with { Keys = [Requests.Path(1, 1000).Keys[0] with { Y = -1_000_000.5 }] },
            _ => throw new ArgumentException(what),
        };
        if (what != "timing 2") Assert.NotEqual(CameraReasons.None, CameraWire.Validate(r));
        var kind = what == "timing 2" ? CameraMessage.Update : CameraMessage.Apply;
        if (what == "tremble without its part") return;   // its bytes hold no tremble: a plain motion
        // encoded past the validation, the receiver must refuse it
        var body = Raw(kind, r, what == "timing 2" ? (byte)2 : (byte)0);
        Assert.False(CameraWire.TryMutation(kind, body, CameraWireAbi.MaxBody, 256, out _));
        Assert.False(CameraWire.TryHeaderOnly(body[..83], CameraWireAbi.MaxBody, out _));
    }

    // 0.2.0-dev.31.25: no distance or size caps beyond the world bound (both ends check the same numbers)
    [Fact]
    public void Far_big_and_strong_values_travel_and_decode()
    {
        var top = Requests.Profile() with
        {
            Distance = 300, OffsetX = 0, OffsetY = 0, OffsetZ = 150, OffsetWorldY = 277, Amplitude = 2, Frequency = 45,
            Parts = CameraWireAbi.PartProfile | CameraWireAbi.PartShake | CameraWireAbi.PartLens, LensSource = CameraWireAbi.LensConstant, FovDegrees = 170,
        };
        var far = Requests.Path(2, 1000) with { Keys = [.. Requests.Path(2, 1000).Keys.Select((k, i) => k with { X = 5000 * i, Y = 300, Z = -1_000_000, Fov = i == 0 ? 1 : 179 })] };
        foreach (var r in new[] { top, far, Requests.Lens(1), Requests.Lens(179), Requests.Profile() with { Distance = 0, Frequency = 0, Amplitude = 0 } })
        {
            Assert.Equal(CameraReasons.None, CameraWire.Validate(r));
            Assert.True(CameraWire.TryMutation(CameraMessage.Apply, Raw(CameraMessage.Apply, r, 0), CameraWireAbi.MaxBody, 256, out var m));
            Assert.Equal((r.Distance, r.OffsetWorldY, r.Amplitude, r.FovDegrees), (m!.Request!.Distance, m.Request.OffsetWorldY, m.Request.Amplitude, m.Request.FovDegrees));
        }
    }

    // CameraWire.Mutation encodes whatever it is given (validation is Submit's and the receiver's): the test's sender
    private static byte[] Raw(CameraMessage kind, CameraWireRequest r, byte timing) => CameraWire.Mutation(kind, H, timing, r, CameraWireAbi.MaxBody)!;

    [Fact]
    public void Bad_framing_of_the_small_messages_is_refused()
    {
        var ack = CameraWire.Ack(new AckMessage(H, true, 0, 2, 0, 1, 2, 3, ""));
        Assert.False(CameraWire.TryAck([.. ack, 1], out _));                                       // trailing
        var badOk = (byte[])ack.Clone();
        badOk[84] = 2;
        Assert.False(CameraWire.TryAck(badOk, out _));                                               // ok is 0 or 1
        var badUtf8 = CameraWire.Ack(new AckMessage(H, true, 0, 2, 0, 1, 2, 3, "ab"));
        badUtf8[^1] = 0xFF;
        Assert.False(CameraWire.TryAck(badUtf8, out _));                                             // not UTF-8
        var hello = CameraWire.Hello(new HelloMessage(2, 1, 1, 1, 0, 256, 16384));
        Assert.False(CameraWire.TryHello(hello, out _));                                             // protocol 2
        Assert.False(CameraWire.TryHeartbeat(CameraWire.Heartbeat(new HeartbeatMessage(B, 1, 1, 5, 0)), out _));  // lease without revision
        Assert.False(CameraWire.TryEnded(CameraWire.Ended(new EndedMessage(H, 14, 0, 0)), out _));   // end reason past 13
        Assert.False(CameraWire.TryWelcome(CameraWire.Welcome(new WelcomeMessage(1, 1, 1, 1, 1, 1, 1, 1ul << 6, 100, 1)), out _));  // remote bit is not a part
    }

    // kiln.net's game transport pads every frame with zeros to a multiple of 4 bytes and Kiln.Network's Data header is 8
    // bytes, so a joined peer's body arrives with up to 3 zero bytes after its end (CameraWire.EndsAt). Every message decodes
    // with that padding to the same message, and with nothing else after its end.
    [Fact]
    public void Every_message_decodes_with_the_transport_s_zero_padding_and_nothing_else()
    {
        var ack = new AckMessage(H, false, CameraReasons.NoCameraFrame, CameraWireAbi.CommitNone, 0, 9, 10, 20, "no frame");
        var bodies = new (string Name, byte[] Body, Func<byte[], object?> Decode)[]
        {
            ("Hello", CameraWire.Hello(new HelloMessage(1, 0xC11E47, 3, 1001, CameraWireAbi.RemoteParts, 256, 16384)),
                b => CameraWire.TryHello(b, out var m) ? m : null),
            ("Welcome", CameraWire.Welcome(new WelcomeMessage(0xC11E47, 3, 0x5E4E, 9, 42, 77, 0xABCDEF, CameraWireAbi.CapLocalFov, 9000, 128)),
                b => CameraWire.TryWelcome(b, out var m) ? m : null),
            ("Apply", CameraWire.Mutation(CameraMessage.Apply, H, 0, Requests.Lens(), CameraWireAbi.MaxBody)!,
                b => CameraWire.TryMutation(CameraMessage.Apply, b, CameraWireAbi.MaxBody, 256, out var m) ? m!.Request : null),
            ("Update", CameraWire.Mutation(CameraMessage.Update, H, CameraWireAbi.TimingRestart, Requests.Path(3, 2000), CameraWireAbi.MaxBody)!,
                b => CameraWire.TryMutation(CameraMessage.Update, b, CameraWireAbi.MaxBody, 256, out var m) ? m!.Request : null),
            ("End", CameraWire.Mutation(CameraMessage.End, H, 0, null, CameraWireAbi.MaxBody)!,
                b => CameraWire.TryMutation(CameraMessage.End, b, CameraWireAbi.MaxBody, 256, out var m) ? m!.Header : null),
            ("Ack", CameraWire.Ack(ack), b => CameraWire.TryAck(b, out var m) ? m : null),
            ("Ack, 256-byte diagnostic", CameraWire.Ack(ack with { Diagnostic = new string('a', 255) + "b" }), b => CameraWire.TryAck(b, out var m) ? m : null),
            ("Ended", CameraWire.Ended(new EndedMessage(H, CameraEndReasons.Expired, CameraReasons.None, 77)), b => CameraWire.TryEnded(b, out var m) ? m : null),
            ("Heartbeat", CameraWire.Heartbeat(new HeartbeatMessage(B, 4, 17, 1000, 2)), b => CameraWire.TryHeartbeat(b, out var m) ? m : null),
            ("Status", CameraWire.Status(new StatusMessage(B, 4, 0, 0, 0, 0)), b => CameraWire.TryStatus(b, out var m) ? m : null),
            ("Kick", CameraWire.Kick(new KickMessage(B, 5, 1000, 3, Requests.Beat)), b => CameraWire.TryKick(b, out var m) ? m : null),
        };
        Assert.Contains(bodies, x => x.Body.Length % 4 != 0);   // Welcome 58, Apply 110, Ack 122, Ended 95 ...
        foreach (var (name, body, decode) in bodies)
        {
            var exact = decode(body);
            Assert.NotNull(exact);
            var pad = (4 - body.Length % 4) % 4;
            byte[] padded = [.. body, .. new byte[pad]];
            var got = decode(padded);
            Assert.True(got is CameraWireRequest r ? r.SameAs((CameraWireRequest)exact!) : Equals(got, exact), $"{name}: with {pad} bytes of padding");
            if (pad > 0)
            {
                var nonzero = (byte[])padded.Clone();
                nonzero[^1] = 1;
                Assert.Null(decode(nonzero));                                              // a nonzero byte in it
            }
            Assert.Null(decode([.. padded, 0, 0, 0, 0]));                                  // more than the padding
            if (body.Length % 4 != 3) Assert.Null(decode([.. body, 0]));                   // a zero byte that leaves it unaligned
        }
    }

    [Fact]
    public void A_diagnostic_is_cut_to_256_bytes_at_a_character_boundary()
    {
        var text = new string('a', 255) + "äöü";
        var cut = CameraWire.Diagnostic(text);
        Assert.Equal(255, cut.Length);   // 'ä' would straddle byte 256: left out whole
        Assert.True(CameraWire.TryAck(CameraWire.Ack(new AckMessage(H, false, 1, 0, 0, 0, 0, 0, text)), out var a));
        Assert.Equal(new string('a', 255), a.Diagnostic);
    }
}
