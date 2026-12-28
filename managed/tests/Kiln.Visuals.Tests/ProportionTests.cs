// SPDX-License-Identifier: MIT
// Proportions of a character's body (KILNX037, 0.2.0-dev.33.34): BoneSize and BodyProportions (names, equality by value,
// which BodyShape's == depends on), the rows they and BodyShape.Width resolve to, the saved look, server profiles,
// kiln:body-proportions frames and ProportionSync on a server, a host and a joined client (fake network and native sink).
using System.Buffers.Binary;
using System.Text.Json;
using Kiln;
using Xunit;

namespace VisualsTests;

[Collection("VisualsRuntime")]
public sealed class ProportionTests : IDisposable
{
    private sealed class FakeSink : IProportionSink
    {
        public readonly List<(uint Entity, BoneSizeRow[] Rows)> Calls = [];
        public readonly Dictionary<uint, BoneSizeRow[]> Drawn = new();

        public void Proportions(uint entity, IReadOnlyList<BoneSizeRow> rows)
        {
            Calls.Add((entity, [.. rows]));
            if (rows.Count == 0) Drawn.Remove(entity);
            else Drawn[entity] = [.. rows];
        }
    }

    private sealed class FakeHost : IProportionHost
    {
        public bool IsServer { get; set; } = true;
        public bool IsClient { get; set; }
        public uint ClientWorldSession { get; set; }
        public int MaxMessageBytes { get; set; } = ProportionWire.MaxMessageBytes;
        public IProportionSink? Sink { get; set; }
        public readonly List<(ushort Message, byte[] Body)> Broadcasts = [];
        public readonly List<(object Peer, ushort Message, byte[] Body)> Sent = [];
        public readonly List<string> Logs = [];

        public void Broadcast(ushort message, byte[] body) => Broadcasts.Add((message, body));
        public void Send(object peer, ushort message, byte[] body) => Sent.Add((peer, message, body));
        public void Log(LogLevel level, string text) => Logs.Add($"{level}: {text}");
    }

    private readonly FakeHost _host = new();
    private readonly FakeSink _sink = new();
    private static readonly EntityId P = new(10), Q = new(11);

    public ProportionTests() => ProportionSync.Reset(_host);

    public void Dispose() => ProportionSync.Reset();

    private static BodyShape Dwarf() => BodyShape.Uniform(0.8f) with
    {
        Proportions = new()
        {
            Legs = new(Length: 0.75f, Thickness: 1.3f), Arms = new(0.9f, 1.3f), Torso = new(0.95f, 1.25f), Head = new(1.15f, 1.15f),
        },
    };

    private static BodyShape Legs(float length) => new() { Proportions = new() { Legs = new(length) } };

    private static BoneSizeRow Row(IReadOnlyList<BoneSizeRow> rows, int joint) => Assert.Single(rows, r => r.Joint == joint);

    // ---- the types ----

    [Theory]
    [InlineData(0f)]
    [InlineData(-1f)]
    [InlineData(float.NaN)]
    [InlineData(float.PositiveInfinity)]
    public void A_bones_factors_are_finite_and_above_zero(float bad)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new BoneSize(bad));
        Assert.Throws<ArgumentOutOfRangeException>(() => new BoneSize(1f, bad));
        Assert.Throws<ArgumentOutOfRangeException>(() => new BoneSize() with { Length = bad });
        Assert.Throws<ArgumentOutOfRangeException>(() => new BoneSize() with { Thickness = bad });
    }

    [Fact]
    public void A_size_left_at_its_default_is_the_games_not_zero()
    {
        var size = new BoneSize();
        Assert.Equal((1f, 1f), (size.Length, size.Thickness));
        Assert.Equal((0.75f, 1f), (new BoneSize(0.75f).Length, new BoneSize(0.75f).Thickness));
        Assert.Equal("length 0.75, thickness 1.3", new BoneSize(0.75f, 1.3f).ToString());
    }

    // The trap: BodyShape is compared with == to see whether anything changed, and a dictionary compares by reference.
    [Fact]
    public void Shapes_with_equal_bones_are_equal_whatever_the_dictionary()
    {
        static BodyShape Shape(params (string Name, BoneSize Size)[] bones) =>
            new() { Proportions = new() { Legs = new(0.5f), Bones = bones.ToDictionary(b => b.Name, b => b.Size) } };
        var a = Shape(("j40", new(1.2f)), ("Head", new(1f, 1.5f)));
        var b = Shape(("Head", new(1f, 1.5f)), ("j40", new(1.2f)));
        Assert.True(a == b);
        Assert.Equal(a.GetHashCode(), b.GetHashCode());
        Assert.Equal(a.Proportions!.GetHashCode(), b.Proportions!.GetHashCode());
        Assert.False(a != b);
        Assert.NotEqual(a, Shape(("j40", new(1.3f)), ("Head", new(1f, 1.5f))));
        Assert.NotEqual(a, Shape(("j41", new(1.2f)), ("Head", new(1f, 1.5f))));
        Assert.NotEqual(a, Shape(("j40", new(1.2f))));
        Assert.NotEqual(a, a with { Proportions = a.Proportions with { Legs = null } });
        // a look compares its shape the same way
        var look = new CharacterLook { NewProportions = true, Shape = a };
        Assert.Equal(look, look with { Shape = b });
        Assert.Equal(look.GetHashCode(), (look with { Shape = b }).GetHashCode());
    }

    [Fact]
    public void The_bones_are_copied_and_their_names_checked()
    {
        var source = new Dictionary<string, BoneSize> { ["j40"] = new(1.2f) };
        var proportions = new BodyProportions { Bones = source };
        source["j41"] = new(2f);
        source["j40"] = new(3f);
        Assert.Equal(1.2f, Assert.Single(proportions.Bones).Value.Length);
        Assert.Empty(new BodyProportions().Bones);
        Assert.Empty(new BodyProportions { Bones = null! }.Bones);

        foreach (var name in new[] { "Tail", "legs", "j102", "j017", "j17_Hand", "mod:set/bone", "" })
            Assert.Throws<ArgumentException>(() => new BodyProportions { Bones = new Dictionary<string, BoneSize> { [name] = new() } });
        Assert.Throws<ArgumentException>(() => new BodyProportions { Bones = new Dictionary<string, BoneSize> { ["j40"] = null! } });
        var twice = Assert.Throws<ArgumentException>(() => new BodyProportions
        {
            Bones = new Dictionary<string, BoneSize> { ["j17"] = new(1.1f), ["j17_Head"] = new(1.2f) },
        });
        Assert.Contains("same bone", twice.Message);
    }

    [Fact]
    public void Proportions_are_part_of_the_shape_and_of_its_name()
    {
        Assert.Null(new BodyShape { Proportions = new() }.Proportions);             // names nothing: none
        Assert.True(new BodyShape { Proportions = new() } == BodyShape.Normal);
        var unit = new BodyShape { Proportions = new() { Legs = new() } };          // the game's size is still "given"
        Assert.NotNull(unit.Proportions);
        Assert.True(unit.IsNormal);
        Assert.True(unit.Proportions!.IsNormal);
        Assert.Equal("Normal size", unit.DisplayName);
        var legs = Legs(0.75f);
        Assert.False(legs.IsNormal);
        Assert.False(legs.Proportions!.IsNormal);
        Assert.Equal("Height 1, legs (length 0.75, thickness 1)", legs.DisplayName);
        Assert.Equal("Height 1.2, width 1.1, head (length 2, thickness 2), j40 (length 1, thickness 0.5)", new BodyShape
        {
            Height = 1.2f, Width = 1.1f,
            Proportions = new() { Head = new(2f, 2f), Bones = new Dictionary<string, BoneSize> { ["j40"] = new(1f, 0.5f) } },
        }.DisplayName);
        Assert.Equal("The game's proportions", new BodyProportions().ToString());
    }

    // ---- the rows ----

    [Fact]
    public void Parts_resolve_to_their_joints()
    {
        var rows = BodyProportions.Rows(Dwarf());
        Assert.Equal((0.75f, 1.3f), (Row(rows, 2).Length, Row(rows, 2).Thickness));
        Assert.Equal((0.75f, 1.3f), (Row(rows, 8).Length, Row(rows, 8).Thickness));
        Assert.Equal((0.9f, 1.3f), (Row(rows, 40).Length, Row(rows, 73).Thickness));
        Assert.Equal((1.15f, 1.15f), (Row(rows, 17).Length, Row(rows, 38).Thickness));
        foreach (var spine in new[] { 10, 15, 98, 99, 39, 69 }) Assert.Equal(1.25f, Row(rows, spine).Thickness);   // torso
        Assert.DoesNotContain(rows, r => r.Joint is 0 or 1 or 5 or 9 or 16 or 44 or 100 or 101);   // nothing given there
        Assert.Equal(rows.OrderBy(r => r.Joint), rows);
    }

    [Fact]
    public void A_name_wins_over_its_part_a_narrower_group_over_a_wider_one_and_one_bone_over_all()
    {
        var rows = BodyProportions.Rows(new BodyShape
        {
            Proportions = new()
            {
                Legs = new(2f), Feet = new(3f),
                Bones = new Dictionary<string, BoneSize>
                {
                    ["j3"] = new(7f), ["LegL"] = new(5f), ["Body"] = new(1f, 4f), ["Feet"] = new(6f), ["FootL"] = new(8f),
                    ["j1_Pelvis"] = new(9f), ["Hips"] = new(10f),
                },
            },
        });
        Assert.Equal((5f, 1f), (Row(rows, 2).Length, Row(rows, 2).Thickness));    // LegL over Body and Legs
        Assert.Equal(7f, Row(rows, 3).Length);                                    // the bone over LegL
        Assert.Equal(8f, Row(rows, 5).Length);                                    // FootL over Feet (both over the part)
        Assert.Equal(6f, Row(rows, 9).Length);
        Assert.Equal(9f, Row(rows, 1).Length);                                    // a bone over a group of one
        Assert.Equal((1f, 4f), (Row(rows, 6).Length, Row(rows, 6).Thickness));    // Body over the part Legs
        Assert.Equal(4f, Row(rows, 50).Thickness);
        Assert.DoesNotContain(rows, r => r.Joint is 0 or 100 or 101);
        var root = BodyProportions.Rows(new BodyShape { Proportions = new() { Bones = new Dictionary<string, BoneSize> { ["j0"] = new(2f) } } });
        Assert.Equal(new BoneSizeRow(0, 2f, 1f), Assert.Single(root));            // only when it is named
    }

    [Fact]
    public void Width_against_the_height_is_the_thickness_of_every_bone_without_a_size()
    {
        Assert.Empty(BodyProportions.Rows(BodyShape.Normal));
        Assert.Empty(BodyProportions.Rows(BodyShape.Uniform(1.7f)));              // the height alone: kiln:bodies draws it
        Assert.Empty(BodyProportions.Rows(new BodyShape { Height = 1.7f, Width = 1.7f }));

        var wide = BodyProportions.Rows(new BodyShape { Height = 0.8f, Width = 1.2f });
        Assert.Equal(99, wide.Length);                                            // joints 1 to 99
        Assert.All(wide, r => Assert.Equal((1f, 1.2f / 0.8f), (r.Length, r.Thickness)));
        Assert.DoesNotContain(wide, r => r.Joint is 0 or 100 or 101);

        var some = BodyProportions.Rows(new BodyShape { Width = 2f, Proportions = new() { Legs = new(0.5f), Head = new() } });
        Assert.Equal((0.5f, 1f), (Row(some, 2).Length, Row(some, 2).Thickness));  // a size replaces the width there
        Assert.DoesNotContain(some, r => r.Joint == 17);                          // the game's size, given
        Assert.Equal(2f, Row(some, 40).Thickness);

        // a ratio no float holds: the game's thickness
        Assert.Empty(BodyProportions.Rows(new BodyShape { Height = 1e-40f, Width = 1e38f }));
    }

    // ---- the saved look ----

    private static readonly JsonSerializerOptions Saved = new() { IncludeFields = true, WriteIndented = false };   // Kiln.Saves'

    private const string Before =
        "{\"Body\":null,\"Preset\":0,\"Voice\":0,\"Hair\":0,\"Beard\":0,\"HairColor\":0,\"BeardColor\":0,\"Skin\":0,\"EyeBrows\":0," +
        "\"Eyes\":0,\"Shape\":{\"Height\":1.2,\"Width\":1.1,\"Labels\":null,\"Colliders\":null,\"Step\":null,\"Camera\":null}}";

    [Fact]
    public void A_shape_without_proportions_saves_as_before_and_an_old_save_reads()
    {
        var shape = new BodyShape { Height = 1.2f, Width = 1.1f };
        var overlay = new LookOverlayValue { Shape = LookShapeValue.From(shape) };
        Assert.Equal(Before, JsonSerializer.Serialize(overlay, Saved));
        Assert.Equal(Before, JsonSerializer.Serialize(overlay.Copy(), Saved));
        var read = JsonSerializer.Deserialize<LookOverlayValue>(Before, Saved)!;
        Assert.Equal(shape, read.ShapeOf());
        Assert.Null(read.ShapeOf().Proportions);
    }

    [Fact]
    public void Proportions_save_and_read_back()
    {
        var shape = Dwarf() with
        {
            Proportions = Dwarf().Proportions! with { Bones = new Dictionary<string, BoneSize> { ["j40"] = new(1.5f, 0.5f) } },
        };
        var json = JsonSerializer.Serialize(new LookOverlayValue { Shape = LookShapeValue.From(shape) }, Saved);
        Assert.Contains("\"Legs\":{\"Length\":0.75,\"Thickness\":1.3}", json);
        Assert.DoesNotContain("Neck", json);                                       // a part not given isn't written
        var read = JsonSerializer.Deserialize<LookOverlayValue>(json, Saved)!;
        Assert.Equal(shape, read.ShapeOf());
        Assert.Equal(shape, read.Copy().ShapeOf());
        Assert.True(read.SameAs(read.Copy()));
        var other = read.Copy();
        other.Shape!.Proportions = LookProportionsValue.From(new BodyProportions { Legs = new(0.5f) });
        Assert.False(read.SameAs(other));
        Assert.Equal(shape, read.ShapeOf());                                       // the copy's change is its own

        // proportions alone are something to save
        Assert.False(new LookOverlayValue { Shape = LookShapeValue.From(Legs(0.5f)) }.IsEmpty);
        Assert.Null(LookShapeValue.From(new BodyShape { Proportions = new() { Legs = new() } }));
    }

    [Fact]
    public void An_edited_or_newer_save_keeps_what_it_can()
    {
        const string json = "{\"Height\":1,\"Proportions\":{\"Legs\":{\"Length\":-2,\"Thickness\":1.5},\"Wings\":{}," +
                            "\"Bones\":{\"Tentacle\":{\"Length\":2},\"j40\":{\"Length\":0},\"j17\":{\"Length\":2},\"j17_Head\":{\"Length\":3}}}}";
        var read = JsonSerializer.Deserialize<LookShapeValue>(json, Saved)!;
        var p = read.ToShape().Proportions!;
        Assert.Equal(new BoneSize(1f, 1.5f), p.Legs);
        Assert.Equal(new[] { "j17", "j40" }, p.Bones.Keys.Order(StringComparer.Ordinal));
        Assert.Equal(2f, p.Bones["j17"].Length);
        Assert.Equal(1f, p.Bones["j40"].Length);
        Assert.Contains("Tentacle", JsonSerializer.Serialize(read.Copy(), Saved));   // a copy keeps what it can't read
    }

    // ---- server character profiles ----

    [Fact]
    public void A_profiles_proportions_are_checked_and_captured()
    {
        var factors = new ShapeFactors(0.8f, Proportions: new ProportionFactors(Legs: new(0.75f, 1.3f),
            Bones: new() { ["j40"] = new(1.2f) }));
        var shape = ProfileLooks.ShapeOf(factors);
        Assert.Equal(new BoneSize(0.75f, 1.3f), shape.Proportions!.Legs);
        Assert.Equal(1.2f, shape.Proportions.Bones["j40"].Length);
        new ProfileLooks().ValidateShape(factors);
        Assert.Throws<InvalidDataException>(() => new ProfileLooks().ValidateShape(
            new ShapeFactors(Proportions: new ProportionFactors(Bones: new() { ["Wings"] = new() }))));
        Assert.Throws<InvalidDataException>(() => new ProfileLooks().ValidateShape(
            new ShapeFactors(Proportions: new ProportionFactors(Bones: new() { ["j40"] = null! }))));
        Assert.Contains(0.75f, factors.All());
        Assert.False(new ShapeFactors(Proportions: new ProportionFactors(Head: new(2f))).IsNormal);
        Assert.Contains(factors.All().Concat(new ShapeFactors(Proportions: new ProportionFactors(Bones: new() { ["j1"] = null! })).All()),
            float.IsNaN);                                                             // refused by the factor check

        var key = new CharacterKey(7, Guid.Parse("11111111-2222-3333-4444-555555555555"));
        var overlay = new LookOverlayValue { Shape = LookShapeValue.From(shape) };
        AppearanceRuntime.Reset(new OverlayOnlyHost(overlay));
        try
        {
            var captured = new ProfileLooks().CaptureShape(key)!;
            Assert.Equal(shape, ProfileLooks.ShapeOf(captured));
        }
        finally
        {
            AppearanceRuntime.Reset();
        }
    }

    private sealed class OverlayOnlyHost(LookOverlayValue overlay) : IAppearanceHost
    {
        public IReadOnlyList<EntityId> Players => [];
        public bool Exists(EntityId entity) => false;
        public byte[]? ReadSetup(EntityId entity) => null;
        public Task<bool>? WriteSetup(EntityId entity, byte[] setup) => null;
        public CharacterKey KeyOf(EntityId entity) => default;
        public (CharacterKey Key, ulong Visit) IdentityOf(EntityId entity) => default;
        public LookOverlayValue? LoadOverlay(CharacterKey character) => overlay.Copy();
        public void SaveOverlay(CharacterKey character, LookOverlayValue? value) { }
        public void Draw(EntityId entity, VisualSlot slot, VisualOverride? entry) { }
        public void DrawShape(EntityId entity, BodyShape? shape) { }
        public void ClearShapes() { }
        public void ApplyPhysics(EntityId entity, BodyShape? shape) { }
        public void ClearPhysics() { }
        public void Log(LogLevel level, string text) { }
    }

    // ---- kiln:body-proportions frames ----

    private static readonly ProportionEntry[] Entries =
    [
        new(10, [new(2, 0.75f, 1.3f), new(40, 0.9f, 1.3f)]),
        new(2000, [new(17, 1.15f, 1.15f)]),
    ];

    private static void Same(IReadOnlyList<ProportionEntry> expected, IReadOnlyList<ProportionEntry> actual)
    {
        Assert.Equal(expected.Select(e => e.Entity), actual.Select(e => e.Entity));
        for (var i = 0; i < expected.Count; i++) Assert.Equal(expected[i].Rows, actual[i].Rows);
    }

    [Fact]
    public void Snapshot_and_set_round_trip()
    {
        var snap = Assert.Single(ProportionWire.EncodeSnapshot(Entries, ProportionWire.MaxMessageBytes));
        Assert.Equal(4 + 8 + 2 * 12 + 8 + 12, snap.Length);
        Assert.True(ProportionWire.TryDecode(snap, snapshot: true, out var reset, out var entries));
        Assert.True(reset);
        Same(Entries, entries);
        var set = Assert.Single(ProportionWire.EncodeSet(Entries, ProportionWire.MaxMessageBytes));
        Assert.True(ProportionWire.TryDecode(set, snapshot: false, out reset, out entries));
        Assert.False(reset);
        Same(Entries, entries);
        var empty = Assert.Single(ProportionWire.EncodeSnapshot([], ProportionWire.MaxMessageBytes));
        Assert.True(ProportionWire.TryDecode(empty, snapshot: true, out reset, out entries));
        Assert.True(reset);
        Assert.Empty(entries);
    }

    [Fact]
    public void A_small_limit_splits_between_characters_and_only_the_first_frame_resets()
    {
        var rows = BodyProportions.Rows(new BodyShape { Width = 2f });
        var many = Enumerable.Range(1, 5).Select(i => new ProportionEntry((uint)i, rows)).ToArray();
        var one = 8 + rows.Length * 12;
        var frames = ProportionWire.EncodeSnapshot(many, 4 + 2 * one);
        Assert.Equal(3, frames.Count);
        var all = new List<ProportionEntry>();
        for (var i = 0; i < frames.Count; i++)
        {
            Assert.True(ProportionWire.TryDecode(frames[i], snapshot: true, out var reset, out var entries));
            Assert.Equal(i == 0, reset);
            all.AddRange(entries);
        }
        Same(many, all);
        Assert.Equal(5, ProportionWire.EncodeSet(many, 16).Count);   // a frame always holds one whole character
    }

    public static TheoryData<string, byte[]> BadFrames()
    {
        var good = ProportionWire.EncodeSet(Entries, ProportionWire.MaxMessageBytes)[0];
        byte[] With(Action<byte[]> edit)
        {
            var b = (byte[])good.Clone();
            edit(b);
            return b;
        }
        void F(byte[] b, int at, float v) => BinaryPrimitives.WriteSingleLittleEndian(b.AsSpan(at), v);
        void U(byte[] b, int at, ushort v) => BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(at), v);
        return new()
        {
            { "format", With(b => b[0] = 2) },
            { "reset on a set", With(b => b[1] = ProportionWire.FlagReset) },
            { "count 0", With(b => U(b, 2, 0)) },
            { "count past the end", With(b => U(b, 2, 3)) },
            { "count far past the end", With(b => U(b, 2, ushort.MaxValue)) },
            { "truncated", good[..^1] },
            { "trailing bytes", [.. good, 1, 0, 0, 0] },
            { "entity 0", With(b => BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(4), 0)) },
            { "no rows", With(b => U(b, 8, 0)) },
            { "rows past the end", With(b => U(b, 8, 100)) },
            { "entry's spare", With(b => U(b, 10, 1)) },
            { "joint 102", With(b => U(b, 12, 102)) },
            { "joints not ascending", With(b => U(b, 24, 2)) },
            { "row's spare", With(b => U(b, 14, 1)) },
            { "length 0", With(b => F(b, 16, 0f)) },
            { "thickness NaN", With(b => F(b, 20, float.NaN)) },
            { "thickness of the last row", With(b => F(b, b.Length - 4, -1f)) },
            { "short", [1, 0] },
        };
    }

    [Theory]
    [MemberData(nameof(BadFrames))]
    public void Bad_frames_are_refused_whole(string what, byte[] body)
    {
        Assert.False(ProportionWire.TryDecode(body, snapshot: false, out _, out var entries), what);
        Assert.Empty(entries);
    }

    // ---- ProportionSync ----

    private static ProportionEntry[] Decode(byte[] body, bool snapshot = false)
    {
        Assert.True(ProportionWire.TryDecode(body, snapshot, out _, out var entries));
        return entries;
    }

    [Fact]
    public void A_server_sends_changes_and_a_snapshot_to_a_new_client()
    {
        ProportionSync.Set(P, BodyShape.Uniform(1.2f));                          // no bone sized: nothing
        Assert.Empty(_host.Broadcasts);
        ProportionSync.Set(P, Dwarf());
        var (msg, body) = Assert.Single(_host.Broadcasts);
        Assert.Equal(ProportionWire.MsgSet, msg);
        var entry = Assert.Single(Decode(body));
        Assert.Equal(P.Value, entry.Entity);
        Assert.Equal(BodyProportions.Rows(Dwarf()), entry.Rows);
        ProportionSync.Set(P, Dwarf());                                          // the same rows again: nothing
        ProportionSync.Set(P, Dwarf() with { Camera = 2f });                     // not a bone's size
        Assert.Single(_host.Broadcasts);

        ProportionSync.Set(Q, new BodyShape { Width = 2f });
        var peer = new object();
        ProportionSync.SendSnapshot(peer);
        var (to, smsg, sbody) = Assert.Single(_host.Sent);
        Assert.Same(peer, to);
        Assert.Equal(ProportionWire.MsgSnapshot, smsg);
        Assert.Equal(new[] { P.Value, Q.Value }, Decode(sbody, snapshot: true).Select(e => e.Entity));

        ProportionSync.Set(P, BodyShape.Uniform(0.8f));                          // the game's proportions again: a clear
        Assert.Equal(ProportionWire.MsgClear, _host.Broadcasts[^1].Message);
        Assert.True(BodyShapeWire.TryDecodeClear(_host.Broadcasts[^1].Body, out var gone));
        Assert.Equal(new[] { P.Value }, gone);
        ProportionSync.Set(P, null);
        Assert.Equal(3, _host.Broadcasts.Count);

        ProportionSync.ClearAll();                                              // a new server world
        Assert.Empty(ProportionSync.Held);
        Assert.True(BodyShapeWire.TryDecodeClear(_host.Broadcasts[^1].Body, out gone));
        Assert.Equal(new[] { Q.Value }, gone);
        ProportionSync.SendSnapshot(peer);                                      // nobody shaped: a new client is sent nothing
        Assert.Single(_host.Sent);
    }

    [Fact]
    public void A_size_that_moves_nothing_is_said_once()
    {
        var bones = new Dictionary<string, BoneSize>
        {
            ["j35"] = new(2f), ["FootL"] = new(1f, 2f), ["j0"] = new(1f, 2f), ["Hands"] = new(1.1f), ["j44"] = new(1.1f),
        };
        var shape = new BodyShape { Proportions = new() { Feet = new(1.3f, 1.2f), Head = new(1.2f, 1.2f), Bones = bones } };
        ProportionSync.Set(P, shape);
        ProportionSync.Set(Q, shape);
        Assert.Equal(3, _host.Logs.Count);
        Assert.Contains(_host.Logs, l => l.Contains("size of Feet ") && l.Contains("length moves nothing"));
        Assert.Contains(_host.Logs, l => l.Contains("size of j35 ") && l.Contains("length moves nothing"));
        Assert.Contains(_host.Logs, l => l.Contains("size of j0 ") && l.Contains("draws nothing"));
        ProportionSync.Reset(_host);
        _host.Logs.Clear();
        ProportionSync.Set(P, Dwarf());
        Assert.Empty(_host.Logs);
    }

    [Fact]
    public void A_host_hands_its_own_rows_to_native_also_when_native_comes_late()
    {
        _host.IsClient = true;                                                  // a host: server and client world
        ProportionSync.Set(P, Legs(0.5f));                                      // no sink yet
        _host.Sink = _sink;
        ProportionSync.ClientTick();
        var call = Assert.Single(_sink.Calls);
        Assert.Equal(P.Value, call.Entity);
        Assert.Equal(BodyProportions.Rows(Legs(0.5f)), call.Rows);
        ProportionSync.ClientTick();
        Assert.Single(_sink.Calls);                                             // once

        ProportionSync.Set(Q, new BodyShape { Width = 2f });
        Assert.Equal(99, _sink.Drawn[Q.Value].Length);
        ProportionSync.Set(Q, null);
        Assert.Empty(_sink.Calls[^1].Rows);                                     // every bone the game's again
        Assert.False(_sink.Drawn.ContainsKey(Q.Value));
        ProportionSync.ClearAll();
        Assert.Empty(_sink.Drawn);
        Assert.Empty(_sink.Calls[^1].Rows);
        Assert.False(ProportionSync.OnFrame(true, ProportionWire.MsgSet, ProportionWire.EncodeSet(Entries, 4096)[0]));
    }

    [Fact]
    public void A_dedicated_server_draws_nothing()
    {
        _host.Sink = _sink;
        ProportionSync.Set(P, Legs(0.5f));
        ProportionSync.ClientTick();
        ProportionSync.ClearAll();
        Assert.Empty(_sink.Calls);
    }

    private void Join()
    {
        _host.IsServer = false;
        _host.IsClient = true;
        _host.ClientWorldSession = 5;
        _host.Sink = _sink;
    }

    [Fact]
    public void A_joined_client_applies_frames_and_drops_them_with_its_world()
    {
        Join();
        var snapshot = ProportionWire.EncodeSnapshot(Entries, 4096)[0];
        Assert.False(ProportionSync.OnFrame(false, ProportionWire.MsgSnapshot, snapshot));   // strictly from the server
        Assert.True(ProportionSync.OnFrame(true, ProportionWire.MsgSnapshot, snapshot));
        Assert.Equal(new uint[] { 10, 2000 }, _sink.Drawn.Keys.Order());
        Assert.Equal(Entries[0].Rows, _sink.Drawn[10]);

        var clear = BodyShapeWire.EncodeClear([10u], 64)[0];
        Assert.True(ProportionSync.OnFrame(true, ProportionWire.MsgClear, clear));
        Assert.False(_sink.Drawn.ContainsKey(10));
        var set = ProportionWire.EncodeSet([new(12, [new(1, 2f, 2f)])], 4096)[0];
        Assert.True(ProportionSync.OnFrame(true, ProportionWire.MsgSet, set));
        Assert.Equal(2f, _sink.Drawn[12][0].Length);

        var calls = _sink.Calls.Count;                                          // bad frames change nothing
        Assert.False(ProportionSync.OnFrame(true, ProportionWire.MsgSet, set[..^4]));
        Assert.False(ProportionSync.OnFrame(true, 99, set));
        Assert.False(ProportionSync.OnFrame(true, ProportionWire.MsgClear, clear[..^1]));
        Assert.Equal(calls, _sink.Calls.Count);
        Assert.Equal(2, ProportionSync.ClientRows.Count);

        // a new snapshot: the table becomes exactly its characters
        Assert.True(ProportionSync.OnFrame(true, ProportionWire.MsgSnapshot, ProportionWire.EncodeSnapshot([Entries[1]], 4096)[0]));
        Assert.Equal(new uint[] { 2000 }, _sink.Drawn.Keys);
        Assert.Equal(new uint[] { 2000 }, ProportionSync.ClientRows.Keys);

        ProportionSync.ClientTick();                                            // the same world: kept
        Assert.Single(_sink.Drawn);
        _host.ClientWorldSession = 6;                                           // another world: dropped
        ProportionSync.ClientTick();
        Assert.Empty(_sink.Drawn);
        Assert.Empty(ProportionSync.ClientRows);

        Assert.True(ProportionSync.OnFrame(true, ProportionWire.MsgSet, set));
        ProportionSync.Disconnected();
        Assert.Empty(_sink.Drawn);
        Assert.Empty(ProportionSync.ClientRows);
    }

    [Fact]
    public void A_snapshot_before_the_client_world_belongs_to_the_world_it_enters()
    {
        Join();
        _host.ClientWorldSession = 0;                                           // the channel is ready while the world loads
        _host.Sink = null;
        Assert.True(ProportionSync.OnFrame(true, ProportionWire.MsgSnapshot, ProportionWire.EncodeSnapshot(Entries, 4096)[0]));
        ProportionSync.ClientTick();
        _host.ClientWorldSession = 7;
        ProportionSync.ClientTick();
        _host.Sink = _sink;                                                     // native came after the frames
        ProportionSync.ClientTick();
        Assert.Equal(new uint[] { 10, 2000 }, _sink.Drawn.Keys.Order());
        _host.ClientWorldSession = 8;                                           // another world without a disconnect
        ProportionSync.ClientTick();
        Assert.Empty(_sink.Drawn);
    }

    [Fact]
    public void Retiring_a_former_host_after_a_remote_snapshot_keeps_the_joined_world()
    {
        _host.IsClient = true;
        _host.Sink = _sink;
        ProportionSync.Set(P, Legs(0.5f));
        _host.IsServer = false;
        _host.ClientWorldSession = 2;
        Assert.True(ProportionSync.OnFrame(true, ProportionWire.MsgSnapshot, ProportionWire.EncodeSnapshot(Entries, 4096)[0]));
        ProportionSync.ClearAll();
        Assert.Empty(ProportionSync.Held);
        Assert.Equal(new uint[] { 10, 2000 }, _sink.Drawn.Keys.Order());
        Assert.Equal(Entries[0].Rows, _sink.Drawn[10]);
        Assert.Single(_host.Broadcasts);
    }

    [Fact]
    public void Dropping_a_former_servers_rows_keeps_a_hosts_own()
    {
        Join();
        Assert.True(ProportionSync.OnFrame(true, ProportionWire.MsgSnapshot, ProportionWire.EncodeSnapshot(Entries, 4096)[0]));
        _host.IsServer = true;                                                  // the same game hosts now, no disconnect seen
        ProportionSync.Set(P, Legs(0.5f));                                      // its own character, under an id the server used
        _host.ClientWorldSession = 9;
        ProportionSync.ClientTick();
        Assert.Equal(new[] { P.Value }, _sink.Drawn.Keys);
        Assert.Equal(BodyProportions.Rows(Legs(0.5f)), _sink.Drawn[P.Value]);
    }

    // ---- with the body's other factors ----

    [Fact]
    public void Kiln_bodies_stays_as_it_was_and_carries_no_proportions()
    {
        var bodies = new BodyShapeHost();
        BodyShapeSync.Reset(bodies);
        try
        {
            BodyShapeSync.Set(P, Legs(0.5f));                                   // no factor differs: nothing on kiln:bodies
            Assert.Empty(bodies.Broadcasts);
            BodyShapeSync.Set(P, Legs(0.5f) with { Height = 1.2f });
            Assert.True(BodyShapeWire.TryDecodeRows(Assert.Single(bodies.Broadcasts).Body, false, out _, out var rows));
            Assert.Equal(BodyShape.Uniform(1.2f), Assert.Single(rows).Shape);
            BodyShapeSync.Set(P, Legs(0.7f) with { Height = 1.2f });            // only a bone changed
            Assert.Single(bodies.Broadcasts);
        }
        finally
        {
            BodyShapeSync.Reset();
        }
    }

    private sealed class BodyShapeHost : IBodyShapeHost
    {
        public readonly List<(ushort Message, byte[] Body)> Broadcasts = [];
        public bool IsServer => true;
        public bool IsClient => false;
        public uint ClientWorldSession => 0;
        public int MaxMessageBytes => BodyShapeWire.MaxMessageBytes;
        public void Broadcast(ushort message, byte[] body) => Broadcasts.Add((message, body));
        public void Send(object peer, ushort message, byte[] body) { }
        public bool Native(IReadOnlyList<BodyShapeRow> rows, bool replace) => true;
        public bool NativePhysics(uint scope, IReadOnlyList<BodyShapeRow> rows, bool replace) => true;
        public void Log(LogLevel level, string text) { }
    }
}
