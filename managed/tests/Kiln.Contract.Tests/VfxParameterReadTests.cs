// SPDX-License-Identifier: MIT
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Kiln.TestKit;
using Xunit;

namespace Kiln.Contract.Tests;

/// <summary>Vfx.TryGet and Vfx.ParametersOf (since 0.2.0-dev.33.28), the gets of a play's parameters and Vfx.Set: kiln.vfx's get_param and
/// get_block rows (appended after move, each used only when the header covers it) on a client, and the relay's record of the last
/// value sent under each name on a server, with its bounds, its clock and an unloading mod. kiln.vfx is a fake that answers from a
/// table of values; the copy of each effect's block it keeps (the start, the sets, a new instance's re-send) is
/// native/services/vfx/tests/test_core.cpp's.</summary>
public sealed unsafe class VfxParameterReadTests : FakeTableTest
{
    private static readonly Dictionary<(uint H, uint Hash, uint Type), byte[]> Values = [];
    private static readonly Dictionary<uint, uint[]> Blocks = [];
    private static readonly List<(uint H, uint Hash, uint Type, nuint Size)> Reads = [];
    private static int _blockCalls, _stateCalls;
    private static uint _nextHandle, _liveFrom;

    private static readonly VfxId Fx = VfxId.Of("3f0d2a1e-5b6c-4d7e-8f90-a1b2c3d4e5f6");
    private static readonly WorldPosition Here = new(10, 20, 30);
    private const uint Local = 5;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeStatus(VfxNative.Status* s)
    {
        s->Flags = 0;  // no play: nothing here should ask kiln.vfx anything but the reads
        return VfxNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakePlayStatus(VfxNative.Status* s)
    {
        s->Flags = VfxNative.HasGuard | VfxNative.HasPlay;
        return VfxNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint FakePlay(ulong owner, VfxNative.Play* p) => ++_nextHandle;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint FakeState(uint h)
    {
        _stateCalls++;
        return h >= _liveFrom ? 2u : 3u;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeGetParam(uint h, uint hash, uint type, void* o, nuint size)
    {
        Reads.Add((h, hash, type, size));
        if (o == null || size == 0 || size > 16) return VfxNative.InvalidArgument;
        if (!Values.TryGetValue((h, hash, type), out var b) || (nuint)b.Length != size) return VfxNative.NotFound;
        b.CopyTo(new Span<byte>(o, b.Length));
        return VfxNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeGetBlock(uint h, uint* o)
    {
        _blockCalls++;
        if (!Blocks.TryGetValue(h, out var w)) return VfxNative.NotFound;
        w.CopyTo(new Span<uint>(o, VfxLayout.Words));
        return VfxNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeSetParam(uint h, uint hash, uint type, void* data, nuint size) =>
        hash == VfxParam.Fnv1a("age") && type == VfxLayouts.TypeFloat ? VfxNative.InvalidArgument : VfxNative.Ok;  // as kiln.vfx on a running effect

    [Fact]
    public void Setting_age_on_a_running_effect_says_to_give_it_at_the_start()
    {
        Reader()->Move.Budget.V1.SetParam = &FakeSetParam;
        var h = new VfxHandle(Local);
        Vfx.Set(h, "brightness", 2f);
        Assert.DoesNotContain(Backend.Lines, l => l.Contains("give it at the start"));
        Vfx.Set(h, "age", 3f);
        Vfx.Set(h, "age", 4f);
        var said = Backend.Lines.Where(l => l.Contains("give it at the start")).ToList();
        Assert.Single(said);  // once per mod
        Assert.Contains("writer", said[0]);
        Assert.Contains("\"age\"", said[0]);
    }

    public VfxParameterReadTests()
    {
        Values.Clear();
        Blocks.Clear();
        Reads.Clear();
        _blockCalls = 0;
        Swap(typeof(VfxRelay), nameof(VfxRelay.NowOverride), 1000.0);
        VfxRelay.ForgetRecords();  // since 1.0 a stopped effect's record stays (Vfx.Info reads it stopped): each test starts with none
        // no kiln.client: a dedicated server, unless a test serves kiln.vfx as a game client's
        var client = typeof(Client).GetField("_table", BindingFlags.Static | BindingFlags.NonPublic)!;
        Swap(typeof(Client), "_table", Pointer.Box(null, client.FieldType));
    }

    /// <summary>kiln.vfx as a fake whose header is <paramref name="size"/> bytes (160: with both reads).</summary>
    private VfxNative.ReadTable* Reader(uint size = 160)
    {
        var t = Alloc<VfxNative.ReadTable>();
        t->Move.Budget.V1.Header = new ServiceHeader { Size = size, Version = 1 };
        t->Move.Budget.V1.GetStatus = &FakeStatus;
        t->GetParam = &FakeGetParam;
        t->GetBlock = &FakeGetBlock;
        Swap(typeof(VfxNative), "_table", Box((VfxNative.Table*)t));
        return t;
    }

    private void NoVfx()
    {
        Swap(typeof(VfxNative), "_table", Box<VfxNative.Table>(null));
        Swap(typeof(VfxNative), "_looked", 1);
    }

    private static void Value(uint h, string name, uint type, params byte[] data) => Values[(h, VfxParam.Fnv1a(name), type)] = data;

    private static byte[] Floats(params float[] f) => f.SelectMany(x => BitConverter.GetBytes(x)).ToArray();

    [Fact]
    public void The_reads_are_appended_after_move()
    {
        Assert.Equal(144, (int)Marshal.OffsetOf<VfxNative.ReadTable>(nameof(VfxNative.ReadTable.GetParam)));
        Assert.Equal(152, (int)Marshal.OffsetOf<VfxNative.ReadTable>(nameof(VfxNative.ReadTable.GetBlock)));
        Assert.Equal(160, sizeof(VfxNative.ReadTable));
        Assert.Equal(144, sizeof(VfxNative.MoveTable));  // what a kiln.vfx of 0.2.0-dev.32.12 to 33.x covers: no reads
    }

    [Fact]
    public void The_header_must_cover_each_read()
    {
        var t = Reader(144);  // an older kiln.vfx: its table ends after move
        Value(Local, "Duration", VfxLayouts.TypeFloat, Floats(2));
        Blocks[Local] = new uint[16];
        Assert.True(VfxNative.GetParamFn == null);
        Assert.True(VfxNative.GetBlockFn == null);
        Assert.False(Vfx.TryGet(new VfxHandle(Local), "Duration", out float _));
        Assert.Null(Vfx.ParametersOf(new VfxHandle(Local)));
        Assert.Empty(Reads);  // a pointer past an older table's end is never called
        Assert.Equal(0, _blockCalls);
        foreach (var size in new uint[] { 151, 152, 159 })
        {
            t->Move.Budget.V1.Header.Size = size;
            Assert.Equal(size >= 152, VfxNative.GetParamFn != null);
            Assert.True(VfxNative.GetBlockFn == null);
        }
        t->Move.Budget.V1.Header.Size = 160;
        Assert.True(VfxNative.GetParamFn == t->GetParam);
        Assert.True(VfxNative.GetBlockFn == t->GetBlock);
        Assert.True(Vfx.TryGet(new VfxHandle(Local), "Duration", out float d));
        Assert.Equal(2f, d);
        Assert.NotNull(Vfx.ParametersOf(new VfxHandle(Local)));
        t->GetParam = null;
        t->GetBlock = null;
        Assert.False(Vfx.TryGet(new VfxHandle(Local), "Duration", out float _));
        Assert.Null(Vfx.ParametersOf(new VfxHandle(Local)));
    }

    [Fact]
    public void A_client_reads_each_type_in_its_own_terms()
    {
        Reader();
        var h = new VfxHandle(Local);
        Value(Local, "Duration", VfxLayouts.TypeFloat, Floats(2.5f));
        Value(Local, "Offset", VfxLayouts.TypeFloat3, Floats(1, -2, 3.5f));
        Value(Local, "Tint", VfxLayouts.TypeColor, 255, 0, 128, 64);
        Value(Local, "Count", VfxLayouts.TypeUInt, BitConverter.GetBytes(7));
        Value(Local, "Enabled", VfxLayouts.TypeBool, BitConverter.GetBytes(1));
        Value(Local, "Size", VfxLayouts.TypeFloat2, Floats(4, 5));
        Value(Local, "Range", VfxLayouts.TypeFloat4, Floats(1, 2, 3, 4));
        Value(Local, "Spin", VfxLayouts.TypeQuaternion, Floats(0, 0, 0.6f, 0.8f));

        Assert.True(Vfx.TryGet(h, "Duration", out float f));
        Assert.Equal(2.5f, f);
        Assert.True(Vfx.TryGet(h, "Offset", out Vector3 v3));
        Assert.Equal(new Vector3(1, -2, 3.5f), v3);
        Assert.True(Vfx.TryGet(h, "Tint", out Color c));
        Assert.Equal(new Color(255, 0, 128, 64), c);
        Assert.True(Vfx.TryGet(h, "Count", out int n));
        Assert.Equal(7, n);
        Assert.True(Vfx.TryGet(h, "Enabled", out bool on));
        Assert.True(on);
        Assert.True(Vfx.TryGet(h, "Size", out Vector2 v2));
        Assert.Equal(new Vector2(4, 5), v2);
        Assert.True(Vfx.TryGet(h, "Range", out Vector4 v4));
        Assert.Equal(new Vector4(1, 2, 3, 4), v4);
        Assert.True(Vfx.TryGet(h, "Spin", out Quaternion q));
        Assert.Equal(new Quaternion(0, 0, 0.6f, 0.8f), q);
        // each asks kiln.vfx with the type and size its Set writes
        Assert.Equal(
            new[]
            {
                (VfxLayouts.TypeFloat, 4), (VfxLayouts.TypeFloat3, 12), (VfxLayouts.TypeColor, 4), (VfxLayouts.TypeUInt, 4), (VfxLayouts.TypeBool, 4),
                (VfxLayouts.TypeFloat2, 8), (VfxLayouts.TypeFloat4, 16), (VfxLayouts.TypeQuaternion, 16),
            },
            Reads.Select(r => (r.Type, (int)r.Size)).ToArray());
        Assert.All(Reads, r => Assert.Equal(Local, r.H));
        // the name or its "#1a2b3c4d" hash, as VfxParams takes them
        Assert.True(Vfx.TryGet(h, $"#{VfxParam.Fnv1a("Duration"):x8}", out float byHash));
        Assert.Equal(2.5f, byHash);
        Value(Local, "Enabled", VfxLayouts.TypeBool, BitConverter.GetBytes(0));
        Assert.True(Vfx.TryGet(h, "Enabled", out on));
        Assert.False(on);
    }

    [Fact]
    public void An_int_reads_the_unsigned_parameter_and_else_a_signed_one()
    {
        Reader();
        var h = new VfxHandle(Local);
        Value(Local, "Seed", VfxLayouts.TypeInt, BitConverter.GetBytes(-3));
        Assert.True(Vfx.TryGet(h, "Seed", out int seed));
        Assert.Equal(-3, seed);
        Assert.Equal(new[] { VfxLayouts.TypeUInt, VfxLayouts.TypeInt }, Reads.Select(r => r.Type).ToArray());
        Reads.Clear();
        Assert.False(Vfx.TryGet(h, "Missing", out int none));
        Assert.Equal(0, none);
        Assert.Equal(2, Reads.Count);
    }

    [Fact]
    public void A_name_or_type_the_effect_lacks_reads_false_with_the_default_value()
    {
        Reader();
        var h = new VfxHandle(Local);
        Value(Local, "Offset", VfxLayouts.TypeFloat3, Floats(1, 2, 3));
        Assert.False(Vfx.TryGet(h, "Offset", out float f));  // another type under that name
        Assert.Equal(0f, f);
        Assert.False(Vfx.TryGet(h, "offset", out Vector3 v));  // names are exact
        Assert.Equal(default, v);
        Assert.False(Vfx.TryGet(new VfxHandle(Local + 1), "Offset", out v));  // an unknown or ended effect
        Assert.False(Vfx.TryGet(h, "Offset", out Color c));
        Assert.Equal(default, c);
        Assert.False(Vfx.TryGet(h, "Offset", out bool b));
        Assert.False(b);
    }

    [Fact]
    public void ParametersOf_gives_a_copy_of_kiln_vfx_block_or_null()
    {
        Reader();
        var block = Enumerable.Range(1, 16).Select(i => (uint)(i * 0x01010101)).ToArray();
        Blocks[Local] = block;
        var a = Vfx.ParametersOf(new VfxHandle(Local));
        Assert.Equal(block, a);
        a![0] = 99;
        var b = Vfx.ParametersOf(new VfxHandle(Local));
        Assert.NotSame(a, b);  // a new array each call
        Assert.Equal(block, b);
        Assert.Null(Vfx.ParametersOf(new VfxHandle(Local + 1)));  // pending, ended, stopped or unknown: kiln.vfx says so
        var calls = _blockCalls;
        Assert.Null(Vfx.ParametersOf(VfxHandle.None));
        Assert.Null(Vfx.ParametersOf(new VfxHandle(VfxCore.RemoteBit | Local)));  // a server's handle: no instance anywhere here
        Assert.Equal(calls, _blockCalls);  // neither reaches kiln.vfx
    }

    [Fact]
    public void Without_kiln_vfx_the_reads_are_false_and_null_and_never_throw()
    {
        NoVfx();
        var h = new VfxHandle(Local);
        Assert.False(Vfx.TryGet(h, "Duration", out float _));
        Assert.False(Vfx.TryGet(h, "Duration", out Vector3 _));
        Assert.False(Vfx.TryGet(h, "Duration", out Color _));
        Assert.False(Vfx.TryGet(h, "Duration", out int _));
        Assert.False(Vfx.TryGet(h, "Duration", out bool _));
        Assert.False(Vfx.TryGet(h, "Duration", out Vector2 _));
        Assert.False(Vfx.TryGet(h, "Duration", out Vector4 _));
        Assert.False(Vfx.TryGet(h, "Duration", out Quaternion _));
        Assert.Null(Vfx.ParametersOf(h));
        Assert.False(Vfx.TryGet(VfxHandle.None, "Duration", out float _));
        // only a null name throws, wherever it is asked
        Assert.Throws<ArgumentNullException>(() => Vfx.TryGet(h, null!, out float _));
        Assert.Throws<ArgumentNullException>(() => Vfx.TryGet(VfxHandle.None, null!, out Vector3 _));
        Reader();
        Assert.Throws<ArgumentNullException>(() => Vfx.TryGet(h, null!, out int _));
        Assert.Empty(Reads);
    }

    [Fact]
    public void A_client_read_works_from_any_thread()
    {
        Reader();
        Value(Local, "Duration", VfxLayouts.TypeFloat, Floats(3));
        Blocks[Local] = new uint[16];
        var (ok, d, block) = Task.Run(() => (Vfx.TryGet(new VfxHandle(Local), "Duration", out float x), x, Vfx.ParametersOf(new VfxHandle(Local)))).Result;
        Assert.True(ok);
        Assert.Equal(3f, d);
        Assert.NotNull(block);
    }

    [Fact]
    public void A_late_call_of_an_unloaded_mod_reads_false_and_never_reaches_kiln_vfx()
    {
        Reader();
        Value(Local, "Duration", VfxLayouts.TypeFloat, Floats(2));
        Blocks[Local] = new uint[16];
        Assert.True(Vfx.TryGet(new VfxHandle(Local), "Duration", out float _));
        Mod.Retire();
        Reads.Clear();
        var calls = _blockCalls;
        Assert.False(Vfx.TryGet(new VfxHandle(Local), "Duration", out float d));
        Assert.Equal(0f, d);
        Assert.False(Vfx.TryGet(new VfxHandle(Local), "Duration", out int _));
        Assert.Null(Vfx.ParametersOf(new VfxHandle(Local)));
        Assert.Empty(Reads);
        Assert.Equal(calls, _blockCalls);
    }

    // ---- a server: the relay's record ----

    [Fact]
    public void A_server_reads_the_last_value_it_sent_under_each_name()
    {
        NoVfx();
        var p = new VfxParams().Set("Duration", 2f).Set("Tint", new Color(1, 2, 3, 4)).Set("Count", 6).Set("Duration", 2.5f);
        var h = Vfx.PlayAt(Fx, Here, parameters: p, lifetime: Vfx.UntilStopped);
        Assert.True(h.IsRemote);
        Assert.True(Vfx.TryGet(h, "Duration", out float d));
        Assert.Equal(2.5f, d);  // the last under that name
        Assert.True(Vfx.TryGet(h, "Tint", out Color c));
        Assert.Equal(new Color(1, 2, 3, 4), c);
        Assert.True(Vfx.TryGet(h, "Count", out int n));  // a whole number goes as the game's unsigned type
        Assert.Equal(6, n);
        Assert.False(Vfx.TryGet(h, "Duration", out Vector3 _));  // another type under that name
        Assert.False(Vfx.TryGet(h, "Radius", out float _));      // never sent: the server has no VFX and knows no defaults
        Vfx.Set(h, "Duration", 5f);
        Assert.True(Vfx.TryGet(h, "Duration", out d));
        Assert.Equal(5f, d);
        Vfx.Set(h, "Duration", new Vector3(1, 2, 3));  // the last value per name, whatever its type
        Assert.False(Vfx.TryGet(h, "Duration", out float _));
        Assert.True(Vfx.TryGet(h, "Duration", out Vector3 v));
        Assert.Equal(new Vector3(1, 2, 3), v);
        Vfx.Set(h, "Radius", 7f);  // the server can't check a name against the VFX: it reads what it sent
        Assert.True(Vfx.TryGet(h, "Radius", out float r));
        Assert.Equal(7f, r);
        Assert.Null(Vfx.ParametersOf(h));  // the server has no instance
        VfxRelay.NowOverride = 1_000_000;  // an effect whose end the server can't know reads until it is stopped
        Assert.True(Vfx.TryGet(h, "Radius", out float _));
        Vfx.Stop(h);
        Assert.False(Vfx.TryGet(h, "Radius", out float _));
        Vfx.Set(h, "Radius", 8f);  // after the stop: nothing kept
        Assert.False(Vfx.TryGet(h, "Radius", out float _));
        Assert.False(Vfx.TryGet(new VfxHandle(VfxCore.RemoteBit | 0x7fff_fff0), "Radius", out float _));  // never relayed
    }

    [Fact]
    public void A_server_reads_a_timed_effect_for_its_lifetime_and_a_one_shot_for_60_seconds()
    {
        NoVfx();
        var p = new VfxParams().Set("Duration", 2f);
        var timed = Vfx.PlayAt(Fx, Here, parameters: p, lifetime: TimeSpan.FromSeconds(3));
        var oneShot = Vfx.PlayFor(new EntityId(0x91), Fx, Here, p);
        VfxRelay.NowOverride = 1002.9;
        Assert.True(Vfx.TryGet(timed, "Duration", out float _));
        VfxRelay.NowOverride = 1003;
        Assert.False(Vfx.TryGet(timed, "Duration", out float _));
        Vfx.Set(timed, "Duration", 4f);  // after its end: not kept
        Assert.False(Vfx.TryGet(timed, "Duration", out float _));
        Assert.True(Vfx.TryGet(oneShot, "Duration", out float _));
        VfxRelay.NowOverride = 1000 + VfxRelay.OneShotSeconds - 0.1;
        Assert.True(Vfx.TryGet(oneShot, "Duration", out float _));
        VfxRelay.NowOverride = 1000 + VfxRelay.OneShotSeconds;
        Assert.False(Vfx.TryGet(oneShot, "Duration", out float _));
        Vfx.Stop(timed);
        Vfx.Stop(oneShot);
    }

    [Fact]
    public void A_server_keeps_at_least_the_newest_effects_it_cannot_see_end()
    {
        NoVfx();
        Assert.Equal(16384, VfxRelay.KeepNewest);
        var p = new VfxParams().Set("Duration", 1f);
        var handles = new List<VfxHandle>();
        for (var i = 0; i <= 2 * VfxRelay.KeepNewest; i++) handles.Add(Vfx.PlayAt(Fx, Here, parameters: p, lifetime: Vfx.UntilStopped));
        Assert.False(Vfx.TryGet(handles[0], "Duration", out float _));  // past twice the bound the oldest went
        Assert.True(Vfx.TryGet(handles[^1], "Duration", out float _));
        Assert.True(Vfx.TryGet(handles[^VfxRelay.KeepNewest], "Duration", out float _));  // the newest 16,384 are kept
        Assert.True(VfxRelay.Recorded <= 2 * VfxRelay.KeepNewest);
        foreach (var h in handles) Vfx.Stop(h);
        Assert.False(Vfx.TryGet(handles[^1], "Duration", out float _));
    }

    [Fact]
    public void A_client_relay_does_not_walk_every_live_handle_for_each_message_past_1024()
    {
        var t = Alloc<VfxNative.Table>();
        t->Header = new ServiceHeader { Size = (uint)sizeof(VfxNative.Table), Version = 1 };
        t->GetStatus = &FakePlayStatus;
        t->Play = &FakePlay;
        t->State = &FakeState;
        Swap(typeof(VfxNative), "_table", Box(t));
        _nextHandle = 0;
        _stateCalls = 0;
        _liveFrom = 1;
        var received = (Dictionary<uint, VfxHandle>)typeof(VfxRelay).GetField("Received", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
        var pruneField = typeof(VfxRelay).GetField("_pruneReceived", BindingFlags.Static | BindingFlags.NonPublic);
        var onPlay = typeof(VfxRelay).GetMethod("OnPlay", BindingFlags.Static | BindingFlags.NonPublic)!;
        received.Clear();
        pruneField?.SetValue(null, 1024);
        try
        {
            for (var i = 0; i < 1200; i++)
            {
                var msg = new VfxRelay.PlayMsg(VfxRelay.KindAt, Fx.Guid, Here, Quaternion.Identity, 1f, EntityId.None, 0,
                    default, default, Quaternion.Identity, -1, VfxCore.RemoteBit | (uint)(i + 1), []);
                onPlay.Invoke(null, [msg, default(NetContext)]);
            }
            Assert.Equal(1200, received.Count);
            // Prune ran once past 1,024 (1,025 live checks), then raised its threshold instead of walking every handle per message.
            Assert.Equal(1025, _stateCalls);

            // Once those handles end and more messages push past the raised threshold, Prune drops the ended ones.
            _liveFrom = 2052;
            for (var i = 1200; i < 2052; i++)
            {
                var msg = new VfxRelay.PlayMsg(VfxRelay.KindAt, Fx.Guid, Here, Quaternion.Identity, 1f, EntityId.None, 0,
                    default, default, Quaternion.Identity, -1, VfxCore.RemoteBit | (uint)(i + 1), []);
                onPlay.Invoke(null, [msg, default(NetContext)]);
            }
            Assert.Equal(1, received.Count);
        }
        finally
        {
            received.Clear();
            pruneField?.SetValue(null, 1024);
        }
    }

    [Fact]
    public void A_server_forgets_what_ran_out_before_it_forgets_a_loop()
    {
        NoVfx();
        var p = new VfxParams().Set("Duration", 1f);
        var before = VfxRelay.Recorded;
        var shots = Enumerable.Range(0, 10).Select(_ => Vfx.PlayAt(Fx, Here, parameters: p, lifetime: TimeSpan.FromSeconds(1))).ToList();
        Assert.Equal(before + 10, VfxRelay.Recorded);
        VfxRelay.NowOverride = 2000;  // the timed ones ran out
        var loops = new List<VfxHandle>();
        int last;
        do
        {
            last = VfxRelay.Recorded;
            loops.Add(Vfx.PlayAt(Fx, Here, parameters: p, lifetime: Vfx.UntilStopped));
        } while (VfxRelay.Recorded > last);  // until the play past twice the bound prunes
        Assert.True(loops.Count > VfxRelay.KeepNewest);
        VfxRelay.NowOverride = 1000;  // back before their end: a record the prune had kept would read again
        Assert.All(shots, s => Assert.False(Vfx.TryGet(s, "Duration", out float _)));  // what ran out went
        Assert.False(Vfx.TryGet(loops[0], "Duration", out float _));                     // then the oldest loops
        Assert.True(Vfx.TryGet(loops[^1], "Duration", out float _));
        Assert.True(Vfx.TryGet(loops[^VfxRelay.KeepNewest], "Duration", out float _));
        foreach (var h in shots.Concat(loops)) Vfx.Stop(h);
    }

    [Fact]
    public void A_server_bounds_effects_with_a_long_lifetime_too()
    {
        NoVfx();
        var p = new VfxParams().Set("Duration", 1f);
        var hour = TimeSpan.FromHours(1);
        var handles = new List<VfxHandle>();
        for (var i = 0; i <= 2 * VfxRelay.KeepNewest; i++) handles.Add(Vfx.PlayAt(Fx, Here, parameters: p, lifetime: hour));
        // none ran out: the prune still keeps only the newest, so the record never grows past twice the bound and the next
        // plays do not scan it again
        Assert.True(VfxRelay.Recorded <= VfxRelay.KeepNewest);
        Assert.False(Vfx.TryGet(handles[0], "Duration", out float _));
        Assert.True(Vfx.TryGet(handles[^1], "Duration", out float _));
        Assert.True(Vfx.TryGet(handles[^VfxRelay.KeepNewest], "Duration", out float _));
        for (var i = 0; i < VfxRelay.KeepNewest; i++) handles.Add(Vfx.PlayAt(Fx, Here, parameters: p, lifetime: hour));
        Assert.True(VfxRelay.Recorded <= 2 * VfxRelay.KeepNewest);
        foreach (var h in handles) Vfx.Stop(h);
    }

    [Fact]
    public void A_server_keeps_the_32_names_set_last_of_one_effect()
    {
        NoVfx();
        var h = Vfx.PlayAt(Fx, Here, lifetime: Vfx.UntilStopped);
        for (var i = 0; i <= VfxRelay.KeepNames; i++) Vfx.Set(h, $"p{i}", (float)i);
        Assert.False(Vfx.TryGet(h, "p0", out float _));  // the 33rd name pushed out the one set longest ago
        Assert.True(Vfx.TryGet(h, "p1", out float one));
        Assert.Equal(1f, one);
        Assert.True(Vfx.TryGet(h, $"p{VfxRelay.KeepNames}", out float _));
        Vfx.Set(h, "p1", 11f);  // set again: now the newest
        Vfx.Set(h, "p99", 99f);
        Assert.True(Vfx.TryGet(h, "p1", out one));
        Assert.Equal(11f, one);
        Assert.False(Vfx.TryGet(h, "p2", out float _));
        Vfx.Stop(h);
    }

    [Fact]
    public void A_mod_that_unloads_on_a_dedicated_server_ends_its_records_and_its_late_calls_read_false()
    {
        NoVfx();
        var other = HostAccess.CreateContext(new ModInfo("reader", "Reader", "1.0.0", "."), 78, ".");
        var p = new VfxParams().Set("Duration", 2f);
        var loop = Vfx.PlayAt(Fx, Here, parameters: p, lifetime: Vfx.UntilStopped);
        var shot = Vfx.PlayAt(Fx, Here, parameters: p);
        HostAccess.Current = other;
        var kept = Vfx.PlayAt(Fx, Here, parameters: p, lifetime: Vfx.UntilStopped);
        HostAccess.Current = Mod;
        Mod.Retire();  // a dedicated server: only the relay watched the mod
        Assert.False(Vfx.TryGet(loop, "Duration", out float _));  // its late calls: false, no throw
        Assert.Null(Vfx.ParametersOf(loop));
        HostAccess.Current = other;
        Assert.False(Vfx.TryGet(loop, "Duration", out float _));  // gone for every reader: its loop and its one-shot, at once
        Assert.False(Vfx.TryGet(shot, "Duration", out float _));
        Assert.Equal(VfxState.Stopped, Vfx.State(loop));  // since 1.0 the record stays, ended (Vfx.Info), and lets go of the mod
        Assert.Equal(VfxState.Stopped, Vfx.State(shot));
        Assert.True(Vfx.TryGet(kept, "Duration", out float d));  // another mod's stays
        Assert.Equal(2f, d);
        Vfx.Stop(kept);
        HostAccess.Current = Mod;
    }

    [Fact]
    public void A_relayed_play_watches_a_live_mod_once_and_never_subscribes_on_a_mod_that_is_gone()
    {
        NoVfx();
        var p = new VfxParams().Set("Duration", 2f);
        var before = Mod.RetiringHandlers;
        var one = Vfx.PlayAt(Fx, Here, parameters: p, lifetime: Vfx.UntilStopped);
        var two = Vfx.PlayAt(Fx, Here, parameters: p, lifetime: Vfx.UntilStopped);
        Assert.Equal(before + 1, Mod.RetiringHandlers);  // a live mod: watched once, its loops stop when it unloads
        Mod.Retire();
        Assert.Equal(0, Mod.RetiringHandlers);
        // a late call (the mod's leftover timer) on a dedicated server: no cleanup is stored on the retired mod (it would never run),
        // and (fresh look) it relays nothing: no unload is left to stop its loop on the clients, and Loops would keep the gone mod
        var (recorded, loops) = (VfxRelay.Recorded, LoopCount());
        var late = Vfx.PlayAt(Fx, Here, parameters: p, lifetime: Vfx.UntilStopped);
        Assert.True(late.IsNone);
        Assert.Equal(0, Mod.RetiringHandlers);
        Assert.Equal((recorded, loops), (VfxRelay.Recorded, LoopCount()));
        foreach (var h in new[] { one, two }) Vfx.Stop(h);
    }

    private static int LoopCount() =>
        ((System.Collections.ICollection)typeof(VfxRelay).GetField("Loops", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!).Count;

    // Fresh look (v1-fresh-look-5b): each of the three relayed plays, as each shape of a late call (the dead mod on the tick, on a
    // worker, or only its flow on a worker): nothing relayed, recorded or watched.
    [Fact]
    public void A_late_relayed_play_of_an_unloaded_mod_relays_nothing_in_any_shape()
    {
        NoVfx();
        foreach (var play in new Func<VfxHandle>[]
                 {
                     () => Vfx.PlayAt(Fx, Here, lifetime: Vfx.UntilStopped), () => Vfx.PlayFor(new EntityId(7), Fx, Here, lifetime: Vfx.UntilStopped),
                 })
            LateCalls.LateCall(Mod, () => Assert.True(play().IsNone), () => (VfxRelay.Recorded, LoopCount(), VfxRelay.Sent));
    }

    // Fresh look: Stop, Set and Move throw off the tick thread before anything changes, as Kiln.Audio's Stop and the screen
    // relay's. Before, a Stop forgot the loop first, so the mod's unload no longer stopped it on the clients that still play it.
    [Fact]
    public void A_relayed_stop_that_throws_off_the_tick_thread_leaves_the_loop_to_the_unloads_stop()
    {
        NoVfx();
        Swap(typeof(VfxRelay), "_channel", VfxRelay.Register(new NetChannel(VfxRelay.ChannelName, VfxRelay.ChannelVersion, false, null, 65536)));
        var h = Vfx.PlayAt(Fx, Here, lifetime: Vfx.UntilStopped);
        Backend.TickThread = false;
        try
        {
            Assert.Throws<InvalidOperationException>(() => Vfx.Stop(h));
            Assert.Throws<InvalidOperationException>(() => Vfx.Move(h, Here, null));
        }
        finally
        {
            Backend.TickThread = true;
        }
        Mod.Retire();
        Assert.Equal(1, VfxRelay.QueuedStops);  // the clients still play it: the unload stops it
        VfxRelay.Flush();
        Assert.Equal(0, VfxRelay.QueuedStops);
    }

    // Fresh look: a server that stops unloads its mods in its last step, and no tick sends the paced stops after it: on the tick
    // thread they go out in the unload's call (as Kiln.Audio's).
    [Fact]
    public void When_the_server_stops_an_unloading_mods_loop_stops_go_out_at_once()
    {
        NoVfx();
        Swap(typeof(VfxRelay), "_channel", VfxRelay.Register(new NetChannel(VfxRelay.ChannelName, VfxRelay.ChannelVersion, false, null, 65536)));
        for (var i = 0; i < VfxRelay.StopsPerTick + 10; i++) Vfx.PlayAt(Fx, Here, lifetime: Vfx.UntilStopped);
        Swap(typeof(Lifecycle), "_phase", (int)ServerPhase.Stopping);
        Mod.Retire();
        Assert.Equal(0, VfxRelay.QueuedStops);
    }

    // Review (v1-vfx-review): an unloading mod's stops are Kiln's own burst, as Kiln.Audio's. They go out from the next server tick, at
    // most StopsPerTick a tick (kiln.net's queue of refused frames holds 8192 for every client together), and the unload's cleanup
    // never throws, also off the tick thread (before, each stop needed the tick thread there and threw, and the loops played on).
    [Fact]
    public void An_unloading_mod_stops_its_relayed_loops_a_bounded_number_a_tick_also_off_the_tick_thread()
    {
        NoVfx();
        Swap(typeof(VfxRelay), "_channel", VfxRelay.Register(new NetChannel(VfxRelay.ChannelName, VfxRelay.ChannelVersion, false, null, 65536)));
        var p = new VfxParams().Set("Duration", 2f);
        var loops = Enumerable.Range(0, VfxRelay.StopsPerTick + 10).Select(_ => Vfx.PlayAt(Fx, Here, parameters: p, lifetime: Vfx.UntilStopped)).ToList();
        var shot = Vfx.PlayAt(Fx, Here, parameters: p);  // ends by itself: its record goes, no stop
        Backend.TickThread = false;
        try
        {
            Mod.Retire();  // Kiln's cleanup off the tick thread: no throw, and nothing goes out in the unload's own call
        }
        finally
        {
            Backend.TickThread = true;
        }
        Assert.All(loops, h => Assert.False(Vfx.TryGet(h, "Duration", out float _)));
        Assert.False(Vfx.TryGet(shot, "Duration", out float _));
        Assert.Equal(loops.Count, VfxRelay.QueuedStops);  // one stop for each loop, none for the one-shot
        VfxRelay.Flush();
        Assert.Equal(10, VfxRelay.QueuedStops);  // StopsPerTick in one tick
        VfxRelay.Flush();
        Assert.Equal(0, VfxRelay.QueuedStops);
    }

    [Fact]
    public void A_relayed_set_or_stop_that_throws_off_the_tick_thread_changes_nothing_the_reads_see()
    {
        NoVfx();
        var h = Vfx.PlayAt(Fx, Here, parameters: new VfxParams().Set("Duration", 2f), lifetime: Vfx.UntilStopped);
        // the relay open (no peers here) and a call from off the tick thread: it throws, and sends nothing
        Swap(typeof(VfxRelay), "_channel", new NetChannel(VfxRelay.ChannelName, VfxRelay.ChannelVersion, false, null, 0));
        Backend.TickThread = false;
        try
        {
            Assert.Throws<InvalidOperationException>(() => Vfx.Set(h, "Duration", 9f));
            Assert.True(Vfx.TryGet(h, "Duration", out float d));
            Assert.Equal(2f, d);  // still the last value sent: the clients still play it with 2
            Assert.Throws<InvalidOperationException>(() => Vfx.Stop(h));
            Assert.True(Vfx.TryGet(h, "Duration", out d));  // no client was told to stop: the server still holds it, to stop again
            Assert.Equal(2f, d);
            // a read is any thread
            Assert.True(Task.Run(() => Vfx.TryGet(h, "Duration", out float _)).Result);
        }
        finally
        {
            Backend.TickThread = true;
        }
        Swap(typeof(VfxRelay), "_channel", null);
        Vfx.Set(h, "Duration", 9f);
        Assert.True(Vfx.TryGet(h, "Duration", out float now));
        Assert.Equal(9f, now);
        Vfx.Stop(h);
        Assert.False(Vfx.TryGet(h, "Duration", out float _));
    }

    [Fact]
    public void The_reads_are_any_thread_and_the_block_is_client_only()
    {
        var gets = typeof(Vfx).GetMethods(BindingFlags.Public | BindingFlags.Static).Where(m => m.Name == nameof(Vfx.TryGet)).ToList();
        Assert.Equal(8, gets.Count);
        Assert.Equal(
            new[] { typeof(bool), typeof(Color), typeof(float), typeof(int), typeof(Quaternion), typeof(Vector2), typeof(Vector3), typeof(Vector4) }
                .Select(t => t.Name).Order(),
            gets.Select(m => m.GetParameters()[2].ParameterType.GetElementType()!.Name).Order());
        foreach (var m in gets)
        {
            Assert.Equal(typeof(bool), m.ReturnType);
            Assert.NotNull(m.GetCustomAttribute<AnyThreadAttribute>());
            Assert.Null(m.GetCustomAttribute<ClientOnlyAttribute>());  // a server reads what it sent
        }
        var block = typeof(Vfx).GetMethod(nameof(Vfx.ParametersOf))!;
        Assert.Equal(typeof(uint[]), block.ReturnType);
        Assert.NotNull(block.GetCustomAttribute<AnyThreadAttribute>());
        Assert.NotNull(block.GetCustomAttribute<ClientOnlyAttribute>());
    }
}
