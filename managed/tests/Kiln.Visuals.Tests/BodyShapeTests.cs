// SPDX-License-Identifier: MIT
// Body shapes (KILNX037, char-1b-body): BodyShape's rules and names, kiln:bodies frames (round trips and refusals), and
// BodyShapeSync on a server, a host and a joined client (fake network and native table).
using System.Buffers.Binary;
using Kiln;
using Xunit;

namespace VisualsTests;

[Collection("VisualsRuntime")]
public sealed class BodyShapeTests : IDisposable
{
    private sealed class FakeBodyHost : IBodyShapeHost
    {
        public bool IsServer { get; set; } = true;
        public bool IsClient { get; set; }
        public uint ClientWorldSession { get; set; }
        public int MaxMessageBytes { get; set; } = BodyShapeWire.MaxMessageBytes;
        public bool NativeOk { get; set; } = true;
        public bool PhysicsOk { get; set; } = true;
        public readonly List<(ushort Message, byte[] Body)> Broadcasts = [];
        public readonly List<(object Peer, ushort Message, byte[] Body)> Sent = [];
        public readonly List<(BodyShapeRow[] Rows, bool Replace)> NativeCalls = [];
        public readonly List<(uint Scope, BodyShapeRow[] Rows, bool Replace)> PhysicsCalls = [];
        public readonly List<string> Logs = [];

        public void Broadcast(ushort message, byte[] body) => Broadcasts.Add((message, body));
        public void Send(object peer, ushort message, byte[] body) => Sent.Add((peer, message, body));

        public bool Native(IReadOnlyList<BodyShapeRow> rows, bool replace)
        {
            NativeCalls.Add(([.. rows], replace));
            return NativeOk;
        }

        public bool NativePhysics(uint scope, IReadOnlyList<BodyShapeRow> rows, bool replace)
        {
            PhysicsCalls.Add((scope, [.. rows], replace));
            return PhysicsOk;
        }

        public void Log(LogLevel level, string text) => Logs.Add($"{level}: {text}");
    }

    private readonly FakeBodyHost _host = new();
    private static readonly EntityId P = new(10);

    public BodyShapeTests() => BodyShapeSync.Reset(_host);

    public void Dispose() => BodyShapeSync.Reset();

    // ---- BodyShape ----

    [Theory]
    [InlineData(0f)]
    [InlineData(-1f)]
    [InlineData(float.NaN)]
    [InlineData(float.PositiveInfinity)]
    public void Every_factor_is_finite_and_above_zero(float bad)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new BodyShape { Height = bad });
        Assert.Throws<ArgumentOutOfRangeException>(() => new BodyShape { Width = bad });
        Assert.Throws<ArgumentOutOfRangeException>(() => new BodyShape { Labels = bad });
        Assert.Throws<ArgumentOutOfRangeException>(() => new BodyShape { Colliders = bad });
        Assert.Throws<ArgumentOutOfRangeException>(() => new BodyShape { Step = bad });
        Assert.Throws<ArgumentOutOfRangeException>(() => new BodyShape { Camera = bad });
        Assert.Throws<ArgumentOutOfRangeException>(() => BodyShape.Uniform(bad));
        Assert.Throws<ArgumentOutOfRangeException>(() => BodyShape.Normal with { Height = bad });
    }

    [Fact]
    public void No_kiln_side_range_and_null_follows_the_height()
    {
        var tiny = new BodyShape { Height = 0.01f, Width = 50f };   // a mod picks its own range
        Assert.Equal(0.01f, tiny.Height);
        Assert.Equal(50f, tiny.WidthFactor);
        Assert.Equal(0.01f, tiny.LabelFactor);
        var tall = BodyShape.Uniform(1.2f);
        Assert.Null(tall.Width);
        Assert.Equal(1.2f, tall.WidthFactor);
        Assert.Equal(1.2f, tall.LabelFactor);
        Assert.Equal(0.7f, (tall with { Labels = 0.7f }).LabelFactor);
    }

    [Fact]
    public void Normal_and_names()
    {
        Assert.True(BodyShape.Normal.IsNormal);
        Assert.True(new BodyShape { Height = 1f, Width = 1f, Labels = 1f, Colliders = 1f, Step = 1f, Camera = 1f }.IsNormal);
        Assert.False(new BodyShape { Camera = 1.1f }.IsNormal);
        Assert.Equal("Normal size", BodyShape.Normal.DisplayName);
        Assert.Equal("Height 1.2, width 1.1", new BodyShape { Height = 1.2f, Width = 1.1f }.DisplayName);
        Assert.Equal("Height 1, step 0.5, camera 2", new BodyShape { Step = 0.5f, Camera = 2f }.ToString());
        Assert.Equal(BodyShape.Uniform(1.5f), new BodyShape { Height = 1.5f });   // a record: equal by value
    }

    [Fact]
    public void A_look_carries_its_shape_outside_the_games_bytes()
    {
        var look = new CharacterLook { NewProportions = true, Shape = BodyShape.Uniform(1.3f) };
        Assert.Contains("Height 1.3", look.DisplayName);
        Assert.DoesNotContain("size", new CharacterLook { NewProportions = true }.DisplayName);
        Assert.True(CharacterLook.Decode(look.Encode()).Shape.IsNormal);          // never in the game's bytes
        var b = new byte[CharacterLook.ComponentSize];
        look.EncodeComponent(b);
        Assert.True(CharacterLook.DecodeComponent(b).Shape.IsNormal);
        Assert.True((look with { Shape = null! }).Shape.IsNormal);                // null reads as normal
    }

    // ---- kiln:bodies frames ----

    private static readonly BodyShapeRow[] Rows =
    [
        new(10, new BodyShape { Height = 1.2f }),
        new(2000, new BodyShape { Height = 0.8f, Width = 1.1f, Labels = 0.5f, Colliders = 2f, Step = 0.25f, Camera = 3f }),
    ];

    [Fact]
    public void Snapshot_set_and_clear_round_trip()
    {
        var snap = Assert.Single(BodyShapeWire.EncodeSnapshot(Rows, BodyShapeWire.MaxMessageBytes));
        Assert.Equal(BodyShapeWire.HeaderBytes + 2 * BodyShapeWire.RowBytes, snap.Length);
        Assert.True(BodyShapeWire.TryDecodeRows(snap, snapshot: true, out var reset, out var rows));
        Assert.True(reset);
        Assert.Equal(Rows, rows);

        var set = Assert.Single(BodyShapeWire.EncodeSet(Rows, BodyShapeWire.MaxMessageBytes));
        Assert.True(BodyShapeWire.TryDecodeRows(set, snapshot: false, out reset, out rows));
        Assert.False(reset);
        Assert.Equal(Rows, rows);

        var clear = Assert.Single(BodyShapeWire.EncodeClear([10u, 2000u], BodyShapeWire.MaxMessageBytes));
        Assert.True(BodyShapeWire.TryDecodeClear(clear, out var gone));
        Assert.Equal(new uint[] { 10, 2000 }, gone);

        // an empty snapshot is one empty reset frame
        var empty = Assert.Single(BodyShapeWire.EncodeSnapshot([], BodyShapeWire.MaxMessageBytes));
        Assert.True(BodyShapeWire.TryDecodeRows(empty, snapshot: true, out reset, out rows));
        Assert.True(reset);
        Assert.Empty(rows);
    }

    [Fact]
    public void A_small_limit_splits_a_snapshot_and_only_the_first_frame_resets()
    {
        var many = Enumerable.Range(1, 10).Select(i => new BodyShapeRow((uint)i, BodyShape.Uniform(1f + i / 10f))).ToArray();
        var frames = BodyShapeWire.EncodeSnapshot(many, BodyShapeWire.HeaderBytes + 3 * BodyShapeWire.RowBytes);
        Assert.Equal(4, frames.Count);
        var all = new List<BodyShapeRow>();
        for (var i = 0; i < frames.Count; i++)
        {
            Assert.True(BodyShapeWire.TryDecodeRows(frames[i], snapshot: true, out var reset, out var rows));
            Assert.Equal(i == 0, reset);
            all.AddRange(rows);
        }
        Assert.Equal(many, all);
    }

    public static TheoryData<string, byte[]> BadRows()
    {
        var good = BodyShapeWire.EncodeSet(Rows, BodyShapeWire.MaxMessageBytes)[0];
        byte[] With(Action<byte[]> edit)
        {
            var b = (byte[])good.Clone();
            edit(b);
            return b;
        }
        void F(byte[] b, int at, float v) => BinaryPrimitives.WriteSingleLittleEndian(b.AsSpan(at), v);
        return new()
        {
            { "format", With(b => b[0] = 2) },
            { "reset on a set", With(b => b[1] = BodyShapeWire.FlagReset) },
            { "unknown flags", With(b => b[1] = 4) },
            { "count 0", With(b => BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(2), 0)) },
            { "count past the end", With(b => BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(2), 3)) },
            { "truncated", good[..^1] },
            { "trailing bytes", [.. good, 1, 0, 0, 0] },
            { "entity 0", With(b => BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(4), 0)) },
            { "height 0", With(b => F(b, 8, 0f)) },
            { "height NaN", With(b => F(b, 8, float.NaN)) },
            { "width negative", With(b => F(b, 12, -1f)) },
            { "labels infinite", With(b => F(b, 16, float.PositiveInfinity)) },
            { "camera 0", With(b => F(b, 4 + BodyShapeWire.RowBytes + 24, 0f)) },
            { "short", [1, 0] },
        };
    }

    [Theory]
    [MemberData(nameof(BadRows))]
    public void Bad_row_frames_are_refused_whole(string what, byte[] body)
    {
        Assert.False(BodyShapeWire.TryDecodeRows(body, snapshot: false, out _, out var rows), what);
        Assert.Empty(rows);
    }

    [Fact]
    public void Bad_clear_frames_are_refused()
    {
        var good = BodyShapeWire.EncodeClear([5u, 6u], 64)[0];
        Assert.False(BodyShapeWire.TryDecodeClear(good[..^1], out _));
        var zero = (byte[])good.Clone();
        BinaryPrimitives.WriteUInt32LittleEndian(zero.AsSpan(8), 0);
        Assert.False(BodyShapeWire.TryDecodeClear(zero, out _));
        var none = (byte[])good.Clone();
        BinaryPrimitives.WriteUInt16LittleEndian(none.AsSpan(2), 0);
        Assert.False(BodyShapeWire.TryDecodeClear(none.AsSpan(0, 4), out _));
        var flags = (byte[])good.Clone();
        flags[1] = 1;
        Assert.False(BodyShapeWire.TryDecodeClear(flags, out _));
    }

    // ---- BodyShapeSync ----

    [Fact]
    public void A_server_sends_changes_and_a_snapshot_to_a_new_client()
    {
        var tall = BodyShape.Uniform(1.2f);
        BodyShapeSync.Set(P, tall);
        var (msg, body) = Assert.Single(_host.Broadcasts);
        Assert.Equal(BodyShapeWire.MsgSet, msg);
        Assert.True(BodyShapeWire.TryDecodeRows(body, false, out _, out var rows));
        Assert.Equal(new BodyShapeRow(P.Value, tall), Assert.Single(rows));
        Assert.Empty(_host.NativeCalls);                         // a dedicated server draws nothing
        Assert.Equal(tall, BodyShapeSync.Held[P.Value]);

        BodyShapeSync.Set(P, BodyShape.Uniform(1.2f));           // the same shape: nothing sent
        Assert.Single(_host.Broadcasts);

        BodyShapeSync.Set(new EntityId(11), new BodyShape { Width = 2f });
        var peer = new object();
        BodyShapeSync.SendSnapshot(peer);
        var (to, smsg, sbody) = Assert.Single(_host.Sent);
        Assert.Same(peer, to);
        Assert.Equal(BodyShapeWire.MsgSnapshot, smsg);
        Assert.True(BodyShapeWire.TryDecodeRows(sbody, true, out var reset, out var snap));
        Assert.True(reset);
        Assert.Equal(new[] { P.Value, 11u }, snap.Select(r => r.Entity));

        BodyShapeSync.Set(P, null);                              // back to normal: a clear
        Assert.Equal(BodyShapeWire.MsgClear, _host.Broadcasts[^1].Message);
        Assert.True(BodyShapeWire.TryDecodeClear(_host.Broadcasts[^1].Body, out var gone));
        Assert.Equal(new[] { P.Value }, gone);
        BodyShapeSync.Set(P, BodyShape.Normal);                  // already normal: nothing
        Assert.Equal(3, _host.Broadcasts.Count);

        BodyShapeSync.ClearAll();                                // a new server world
        Assert.Empty(BodyShapeSync.Held);
        Assert.True(BodyShapeWire.TryDecodeClear(_host.Broadcasts[^1].Body, out gone));
        Assert.Equal(new uint[] { 11 }, gone);
        BodyShapeSync.SendSnapshot(peer);
        Assert.True(BodyShapeWire.TryDecodeRows(_host.Sent[^1].Body, true, out reset, out snap));
        Assert.True(reset);
        Assert.Empty(snap);
    }

    [Fact]
    public void A_host_draws_its_own_world_from_the_same_table()
    {
        _host.IsClient = true;                                   // a host: server and client world
        BodyShapeSync.Set(P, BodyShape.Uniform(0.6f));
        var (rows, replace) = Assert.Single(_host.NativeCalls);
        Assert.False(replace);
        Assert.Equal(new BodyShapeRow(P.Value, BodyShape.Uniform(0.6f)), Assert.Single(rows));
        Assert.Single(_host.Broadcasts);                         // the joined clients still get it
        BodyShapeSync.Set(P, null);
        Assert.True(_host.NativeCalls[^1].Rows.Single().Shape.IsNormal);
        BodyShapeSync.Set(P, BodyShape.Uniform(0.6f));
        BodyShapeSync.ClearAll();
        Assert.True(_host.NativeCalls[^1].Replace);
        Assert.Empty(_host.NativeCalls[^1].Rows);
        // a host takes no frames (its table is its own)
        Assert.False(BodyShapeSync.OnFrame(true, BodyShapeWire.MsgSet, BodyShapeWire.EncodeSet(Rows, 4096)[0]));
    }

    [Fact]
    public void Retiring_a_former_host_after_a_remote_snapshot_preserves_the_joined_world()
    {
        _host.IsClient = true;
        BodyShapeSync.Set(P, BodyShape.Uniform(0.6f));
        _host.IsServer = false;
        _host.ClientWorldSession = 2;
        Assert.True(BodyShapeSync.OnFrame(true, BodyShapeWire.MsgSnapshot, BodyShapeWire.EncodeSnapshot(Rows, 4096)[0]));
        BodyShapeSync.ClearAll();
        Assert.Empty(BodyShapeSync.Held);
        Assert.Equal(Rows, _host.NativeCalls[^1].Rows);
        Assert.Equal(Rows, _host.PhysicsCalls[^1].Rows);
        Assert.Single(_host.Broadcasts);
    }

    [Fact]
    public void A_new_world_snapshot_before_the_client_tick_replaces_the_old_session()
    {
        _host.IsServer = false;
        _host.IsClient = true;
        _host.ClientWorldSession = 5;
        Assert.True(BodyShapeSync.OnFrame(true, BodyShapeWire.MsgSnapshot, BodyShapeWire.EncodeSnapshot(Rows, 4096)[0]));
        _host.ClientWorldSession = 6;
        var row = new BodyShapeRow(10, new BodyShape { Height = 0.8f, Width = 1.048f });
        Assert.True(BodyShapeSync.OnFrame(true, BodyShapeWire.MsgSnapshot, BodyShapeWire.EncodeSnapshot([row], 4096)[0]));
        BodyShapeSync.ClientTick();
        Assert.Equal(row.Shape, Assert.Single(BodyShapeSync.ClientShapes).Value);
        Assert.Equal(row, Assert.Single(_host.PhysicsCalls[^1].Rows));
        Assert.Equal(row, Assert.Single(_host.NativeCalls[^1].Rows));
    }

    [Fact]
    public void A_joined_client_applies_frames_and_drops_them_with_its_world()
    {
        _host.IsServer = false;
        _host.IsClient = true;
        _host.ClientWorldSession = 5;
        var snapshot = BodyShapeWire.EncodeSnapshot(Rows, 4096)[0];
        Assert.False(BodyShapeSync.OnFrame(false, BodyShapeWire.MsgSnapshot, snapshot));   // strictly from the server
        Assert.True(BodyShapeSync.OnFrame(true, BodyShapeWire.MsgSnapshot, snapshot));
        Assert.Equal(2, BodyShapeSync.ClientShapes.Count);
        Assert.True(_host.NativeCalls[^1].Replace);
        Assert.Equal(Rows, _host.NativeCalls[^1].Rows);

        Assert.True(BodyShapeSync.OnFrame(true, BodyShapeWire.MsgClear, BodyShapeWire.EncodeClear([10u], 64)[0]));
        Assert.False(BodyShapeSync.ClientShapes.ContainsKey(10));
        Assert.True(_host.NativeCalls[^1].Rows.Single().Shape.IsNormal);
        var set = BodyShapeWire.EncodeSet([new(12, BodyShape.Uniform(2f))], 64)[0];
        Assert.True(BodyShapeSync.OnFrame(true, BodyShapeWire.MsgSet, set));
        Assert.Equal(2f, BodyShapeSync.ClientShapes[12].Height);
        Assert.False(_host.NativeCalls[^1].Replace);

        // bad frames change nothing
        var calls = _host.NativeCalls.Count;
        Assert.False(BodyShapeSync.OnFrame(true, BodyShapeWire.MsgSet, set[..^4]));
        Assert.False(BodyShapeSync.OnFrame(true, 99, set));
        Assert.Equal(calls, _host.NativeCalls.Count);
        Assert.Equal(2, BodyShapeSync.ClientShapes.Count);

        BodyShapeSync.ClientTick();                              // the same world: kept
        Assert.Equal(2, BodyShapeSync.ClientShapes.Count);
        _host.ClientWorldSession = 6;                            // another world: dropped
        BodyShapeSync.ClientTick();
        Assert.Empty(BodyShapeSync.ClientShapes);
        Assert.True(_host.NativeCalls[^1].Replace);
        Assert.Empty(_host.NativeCalls[^1].Rows);

        Assert.True(BodyShapeSync.OnFrame(true, BodyShapeWire.MsgSet, set));
        BodyShapeSync.Disconnected();
        Assert.Empty(BodyShapeSync.ClientShapes);
        Assert.True(_host.NativeCalls[^1].Replace);
    }

    [Fact]
    public void A_snapshot_before_the_client_world_belongs_to_the_world_it_enters()
    {
        _host.IsServer = false;
        _host.IsClient = true;
        _host.ClientWorldSession = 0;                            // the channel is ready while the world still loads
        Assert.True(BodyShapeSync.OnFrame(true, BodyShapeWire.MsgSnapshot, BodyShapeWire.EncodeSnapshot(Rows, 4096)[0]));
        BodyShapeSync.ClientTick();                              // still loading: kept
        Assert.Equal(2, BodyShapeSync.ClientShapes.Count);
        _host.ClientWorldSession = 7;                            // in game: the snapshot is this world's
        BodyShapeSync.ClientTick();
        BodyShapeSync.ClientTick();
        Assert.Equal(2, BodyShapeSync.ClientShapes.Count);
        var calls = _host.NativeCalls.Count;
        _host.ClientWorldSession = 8;                            // another world without a disconnect: dropped
        BodyShapeSync.ClientTick();
        Assert.Empty(BodyShapeSync.ClientShapes);
        Assert.Equal(calls + 1, _host.NativeCalls.Count);
        Assert.True(_host.NativeCalls[^1].Replace);
        Assert.Empty(_host.NativeCalls[^1].Rows);
    }

    [Fact]
    public void An_older_native_core_is_said_a_few_times_and_nothing_breaks()
    {
        _host.IsClient = true;
        _host.NativeOk = false;
        for (var i = 1; i <= 6; i++) BodyShapeSync.Set(new EntityId((uint)i), BodyShape.Uniform(1.5f));
        Assert.Equal(6, _host.Broadcasts.Count);
        Assert.Equal(3, _host.Logs.Count(l => l.Contains("not drawn here", StringComparison.Ordinal)));
    }

    [Fact]
    public void The_native_row_is_the_drawn_factors()
    {
        var r = VisualsNative.BodyRow.Of(new BodyShapeRow(7, new BodyShape { Height = 1.5f, Colliders = 2f }));
        Assert.Equal((7u, 1.5f, 1.5f, 1.5f), (r.Entity, r.Height, r.Width, r.Labels));
        r = VisualsNative.BodyRow.Of(new BodyShapeRow(7, new BodyShape { Height = 1.5f, Width = 0.5f, Labels = 1f }));
        Assert.Equal((1.5f, 0.5f, 1f), (r.Height, r.Width, r.Labels));
        unsafe
        {
            Assert.Equal(16, sizeof(VisualsNative.BodyRow));
            Assert.Equal(136, sizeof(VisualsNative.TableBodies));
        }
    }

    [Fact]
    public void The_native_physics_row_and_table_match_the_c_abi()
    {
        var r = BodyPhysicsNative.PhysicsRow.Of(new BodyShapeRow(7, new BodyShape { Height = 1.5f }));
        Assert.Equal((7u, 1.5f, 1.5f, 1.5f), (r.Entity, r.Colliders, r.Step, r.Camera));
        r = BodyPhysicsNative.PhysicsRow.Of(new BodyShapeRow(9, new BodyShape { Height = 1.5f, Colliders = 2f, Step = 0.75f, Camera = 1.1f }));
        Assert.Equal((9u, 2f, 0.75f, 1.1f), (r.Entity, r.Colliders, r.Step, r.Camera));
        // the game's size and a drawn-only size send exactly 1, which native erases (body_physics_test: unit_is_the_game_path)
        r = BodyPhysicsNative.PhysicsRow.Of(new BodyShapeRow(5, BodyShape.Normal));
        Assert.Equal((5u, 1f, 1f, 1f), (r.Entity, r.Colliders, r.Step, r.Camera));
        r = BodyPhysicsNative.PhysicsRow.Of(new BodyShapeRow(6, new BodyShape { Height = 2f, Colliders = 1f, Step = 1f, Camera = 1f }));
        Assert.Equal((6u, 1f, 1f, 1f), (r.Entity, r.Colliders, r.Step, r.Camera));
        unsafe
        {
            Assert.Equal(16, sizeof(BodyPhysicsNative.PhysicsRow));
            Assert.Equal(24, sizeof(BodyPhysicsNative.Table));
        }
    }

    [Fact]
    public void Joined_client_pushes_client_scope_physics_and_clears_on_world_change_or_disconnect()
    {
        _host.IsServer = false;
        _host.IsClient = true;
        _host.ClientWorldSession = 3;
        var shape = new BodyShape { Height = 1.4f, Colliders = 1.2f, Step = 1.8f, Camera = 1.5f };
        var snap = BodyShapeWire.EncodeSnapshot([new(10, shape)], 4096)[0];
        Assert.True(BodyShapeSync.OnFrame(true, BodyShapeWire.MsgSnapshot, snap));
        Assert.Single(_host.PhysicsCalls);
        Assert.Equal(BodyPhysicsNative.ScopeClient, _host.PhysicsCalls[0].Scope);
        Assert.True(_host.PhysicsCalls[0].Replace);
        Assert.Equal(shape, _host.PhysicsCalls[0].Rows.Single().Shape);

        // World change clears client physics scope
        _host.ClientWorldSession = 4;
        BodyShapeSync.ClientTick();
        Assert.Equal(2, _host.PhysicsCalls.Count);
        Assert.Equal(BodyPhysicsNative.ScopeClient, _host.PhysicsCalls[^1].Scope);
        Assert.True(_host.PhysicsCalls[^1].Replace);
        Assert.Empty(_host.PhysicsCalls[^1].Rows);

        // Set then Disconnect clears client physics scope and never touches server scope
        var set = BodyShapeWire.EncodeSet([new(11, shape)], 4096)[0];
        Assert.True(BodyShapeSync.OnFrame(true, BodyShapeWire.MsgSet, set));
        BodyShapeSync.Disconnected();
        Assert.Equal(BodyPhysicsNative.ScopeClient, _host.PhysicsCalls[^1].Scope);
        Assert.True(_host.PhysicsCalls[^1].Replace);
        Assert.Empty(_host.PhysicsCalls[^1].Rows);
        Assert.All(_host.PhysicsCalls, c => Assert.Equal(BodyPhysicsNative.ScopeClient, c.Scope));
    }

    [Fact]
    public void Server_physics_uses_server_scope_and_missing_native_table_degrades_cleanly()
    {
        _host.IsServer = true;
        _host.IsClient = false;
        var shape = new BodyShape { Height = 1.6f, Colliders = 2f, Step = 1.5f };
        BodyShapeSync.Set(P, shape);
        Assert.Empty(_host.PhysicsCalls);  // dedicated server Set only broadcasts; AppearanceRuntime calls SetServerPhysics
        BodyShapeSync.SetServerPhysics(P, shape);
        Assert.Single(_host.PhysicsCalls);
        Assert.Equal(BodyPhysicsNative.ScopeServer, _host.PhysicsCalls[0].Scope);
        Assert.False(_host.PhysicsCalls[0].Replace);
        Assert.Equal(shape, _host.PhysicsCalls[0].Rows.Single().Shape);

        BodyShapeSync.SetServerPhysics(P, null);
        Assert.Equal(BodyPhysicsNative.ScopeServer, _host.PhysicsCalls[^1].Scope);
        Assert.True(_host.PhysicsCalls[^1].Rows.Single().Shape.IsNormal);

        BodyShapeSync.ClearServerPhysics();
        Assert.Equal(BodyPhysicsNative.ScopeServer, _host.PhysicsCalls[^1].Scope);
        Assert.True(_host.PhysicsCalls[^1].Replace);
        Assert.Empty(_host.PhysicsCalls[^1].Rows);

        // Missing native physics table logs at most 3 times and never breaks broadcasting
        _host.PhysicsOk = false;
        for (var i = 1; i <= 5; i++) BodyShapeSync.SetServerPhysics(new EntityId((uint)i), shape);
        Assert.Equal(3, _host.Logs.Count(l => l.Contains("body physics/camera", StringComparison.Ordinal)));
    }

    [Fact]
    public void The_first_server_shape_starts_the_inventory_figure_without_an_editor_mod()
    {
        _host.IsServer = false;
        _host.IsClient = true;
        _host.ClientWorldSession = 1;
        var editor = new CharacterEditorTests.FakeEditorHost { LocalPlayer = P, ClientWorldSession = 1 };
        CharacterEditorRuntime.ResetForTests(editor);
        try
        {
            const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic;
            var tick = typeof(BodyShapeSync).GetMethod("OnClientTick", flags)!.CreateDelegate<TickHandler>();
            var started = typeof(CharacterEditorRuntime).GetField("_started", flags)!;
            tick(default);
            Assert.False((bool)started.GetValue(null)!);
            var tall = BodyShape.Uniform(1.2f);
            var frame = BodyShapeWire.EncodeSet([new(P.Value, tall)], 4096)[0];
            Assert.True(BodyShapeSync.OnFrame(true, BodyShapeWire.MsgSet, frame));
            Assert.False((bool)started.GetValue(null)!);
            tick(default);
            Assert.True((bool)started.GetValue(null)!);
            editor.OwnShape = BodyShapeSync.ClientShapeOf(P)!;
            CharacterEditorRuntime.OnUiFrame(HudScreen.Backpack);
            Assert.Equal(tall.Height, Assert.Single(editor.PreviewShapes).Height);
        }
        finally { CharacterEditorRuntime.ResetForTests(null); }
    }
}
