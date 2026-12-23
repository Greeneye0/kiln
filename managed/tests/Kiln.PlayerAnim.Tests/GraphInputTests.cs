// SPDX-License-Identifier: MIT
// ActorAnimations' graph numbers over a fake of kiln.creatures' rows: what reaches the native side, the lease's life, the
// refusal of a number nothing reads (through the registry view of the graph) and the ids.
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Kiln.TestKit;
using Xunit;
using Table = Kiln.GraphNumbersNative.Table;

namespace Kiln.PlayerAnimTests;

public sealed unsafe class GraphInputTests : IDisposable
{
    private const int NotFound = 2;
    private const uint Turn = 0x11111111u, Climb = 0x22222222u;

    private sealed record Hold(ulong Owner, uint Entity, uint Input, int Priority)
    {
        public float Value;
        public uint State;
    }

    private static readonly Dictionary<ulong, Hold> Holds = [];
    private static readonly Dictionary<(uint Entity, uint Input), float> Numbers = [];
    private static readonly List<ulong> Released = [];
    private static readonly Dictionary<(uint Entity, uint Input), (ulong Owner, float Value)> Shows = [];
    private static float _seconds;
    private static uint _waiting;
    private static ulong _next;
    private static (int Rc, string Why) _refuse;
    private static Guid _graph;
    private static bool _broken;
    private static nint _why;
    // one table for the process, as the test kit's rule for fake tables says: whoever looked it up may keep the pointer
    private static readonly Table* _table = (Table*)NativeMemory.AllocZeroed((nuint)sizeof(Table));

    private readonly KilnHarness _kiln = new();
    private readonly RegistryReadsFake _views = new();
    private readonly ModHandle _mod;
    private readonly Dictionary<string, nint> _tables;

    public GraphInputTests()
    {
        Holds.Clear();
        Numbers.Clear();
        Released.Clear();
        Shows.Clear();
        _seconds = -1;
        _waiting = 0;
        (_next, _refuse, _graph) = (0, (0, ""), new Guid("6f0c2a1e-9b77-4d30-8e51-2d6a0c7b1f44"));
        _broken = false;
        RegistryReads.Override = _views;
        _mod = _kiln.Load<ProbeMod>(new ModManifest("graph-mod"));
        _kiln.Boot();
        Assert.Equal(536, sizeof(Table));
        Assert.Equal(24, sizeof(GraphNumbersNative.Screen));
        _table->Header.Size = (uint)sizeof(Table);
        _table->Header.Version = GraphNumbersNative.Version;
        _table->Hold = &NativeHold;
        _table->Set = &NativeSet;
        _table->Release = &NativeRelease;
        _table->HoldState = &NativeHoldState;
        _table->Get = &NativeGet;
        _table->State = &NativeState;
        _table->GraphOf = &NativeGraphOf;
        _table->Show = &NativeShow;
        _table->Hide = &NativeHide;
        _table->ScreenGet = &NativeScreenGet;
        var backend = typeof(KilnHarness).Assembly.GetType("Kiln.TestKit.KitBackend")!;
        _tables = (Dictionary<string, nint>)backend.GetField("_tables", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(backend.GetProperty("Instance")!.GetValue(null))!;
        _tables[GraphNumbersNative.Service] = (nint)_table;
    }

    public void Dispose()
    {
        _kiln.Dispose();
        _tables.Remove(GraphNumbersNative.Service);
        RegistryReads.Override = null;
    }

    private void Graph(params uint[] floats) =>
        _views.Named("animationGraphResource20", $"guid:{_graph:D}", "game:graph")
              .Value("animationGraphResource20", "game:graph", "floatParameters.parameterIds",
                  new JsonArray(floats.Select(i => (JsonNode?)JsonValue.Create(i)).ToArray()));

    private AnimationRequest HoldIt(uint input, float value, int priority = 0) =>
        _kiln.As(_mod, () => ActorAnimations.HoldGraphInput(new EntityId(2048), input, value, priority));

    [Fact]
    public void A_held_number_reaches_the_native_side_and_its_lease_follows_it()
    {
        var held = HoldIt(Turn, 0.5f, 3);
        Assert.True(held.Ok, held.Reason);
        var (id, native) = Assert.Single(Holds);
        Assert.Equal((2048u, Turn, 3, 0.5f), (native.Entity, native.Input, native.Priority, native.Value));
        Assert.NotEqual(0ul, native.Owner);
        Assert.Equal(AnimationPlaybackStatus.Waiting, _kiln.As(_mod, () => held.Lease!.Status));

        native.State = GraphNumbersNative.Applied;
        _kiln.Step();
        Assert.Equal(AnimationPlaybackStatus.Playing, _kiln.As(_mod, () => held.Lease!.Status));
        Assert.Null(_kiln.As(_mod, () => held.Lease!.Reason));
        native.State = 2;  // no place this step
        _kiln.Step();
        Assert.Equal(AnimationPlaybackStatus.Waiting, _kiln.As(_mod, () => held.Lease!.Status));
        Assert.StartsWith("no place free", _kiln.As(_mod, () => held.Lease!.Reason));
        native.State = 3;  // another hold's turn
        _kiln.Step();
        Assert.Equal("another hold of this number wins", _kiln.As(_mod, () => held.Lease!.Reason));
        native.State = GraphNumbersNative.Applied;
        _kiln.Step();
        Assert.Null(_kiln.As(_mod, () => held.Lease!.Reason));

        Assert.True(_kiln.As(_mod, () => ActorAnimations.SetGraphInput(held.Lease!, -1f)));
        Assert.Equal(-1f, native.Value);
        Assert.False(_kiln.As(_mod, () => ActorAnimations.SetGraphInput(held.Lease!, float.NaN)));
        Assert.Equal(-1f, native.Value);
        // a graph number's lease is not a locomotion request
        Assert.False(_kiln.As(_mod, () => ActorAnimations.SetLocomotionStates(held.Lease!, 1, 2)));

        Assert.True(_kiln.As(_mod, () => ActorAnimations.Release(held.Lease!)));
        Assert.Equal([id], Released);
        Assert.Equal(AnimationPlaybackStatus.Released, _kiln.As(_mod, () => held.Lease!.Status));
        Assert.False(_kiln.As(_mod, () => ActorAnimations.Release(held.Lease!)));
        Assert.False(_kiln.As(_mod, () => ActorAnimations.SetGraphInput(held.Lease!, 1f)));
    }

    [Fact]
    public void Numbers_and_the_state_read_back()
    {
        Assert.Null(_kiln.As(_mod, () => ActorAnimations.GraphInputOf(new EntityId(2048), Turn)));
        Numbers[(2048, Turn)] = 0f;
        Assert.Equal(0f, _kiln.As(_mod, () => ActorAnimations.GraphInputOf(new EntityId(2048), Turn)));
        Assert.Equal(0x1490BED7u, _kiln.As(_mod, () => ActorAnimations.GraphStateOf(new EntityId(2048))));
        Assert.Null(_kiln.As(_mod, () => ActorAnimations.GraphStateOf(new EntityId(9))));
    }

    [Fact]
    public void A_refusal_says_why_and_holds_nothing()
    {
        _refuse = (5, "no place free: every place of this creature's graph is taken");
        var full = HoldIt(Turn, 1f);
        Assert.False(full.Ok);
        Assert.Equal(_refuse.Why, full.Reason);
        _refuse = (NotFound, "");
        Assert.Equal("the number was refused (2)", HoldIt(Turn, 1f).Reason);
        _refuse = (0, "");
        Assert.Equal("0 is no number's id", HoldIt(0, 1f).Reason);
        Assert.Equal("the value must be a finite number", HoldIt(Turn, float.PositiveInfinity).Reason);
        _tables.Remove(GraphNumbersNative.Service);
        Assert.Equal("graph numbers are not available here", HoldIt(Turn, 1f).Reason);
        Assert.Empty(Holds);
    }

    [Fact]
    public void A_number_nothing_reads_is_refused_when_Kiln_can_tell()
    {
        Assert.True(HoldIt(Climb, 1f).Ok);  // no view of the graph: not refused
        Graph(Turn);
        Assert.True(HoldIt(Turn, 1f).Ok);
        var unknown = HoldIt(Climb, 1f);
        Assert.False(unknown.Ok);
        Assert.Equal("this creature's graph reads no number with that id", unknown.Reason);
        Numbers[(2048, Climb)] = 0.25f;  // the game gives it that number, so something reads it
        Assert.True(HoldIt(Climb, 1f).Ok);
        Assert.Equal(3, Holds.Count);
    }

    [Fact]
    public void A_creature_that_is_gone_and_a_mod_that_unloads_end_their_numbers()
    {
        var gone = HoldIt(Turn, 1f);
        var kept = HoldIt(Climb, 1f);
        Holds.Remove(1);  // the native side dropped it with its creature
        _kiln.Step();
        Assert.Equal(AnimationPlaybackStatus.Unavailable, _kiln.As(_mod, () => gone.Lease!.Status));
        Assert.Equal("the creature or its world is gone", _kiln.As(_mod, () => gone.Lease!.Reason));
        Assert.False(_kiln.As(_mod, () => ActorAnimations.SetGraphInput(gone.Lease!, 2f)));
        Assert.Equal(AnimationPlaybackStatus.Waiting, _kiln.As(_mod, () => kept.Lease!.Status));

        _kiln.Unload(_mod, checkCollected: false);
        Assert.Contains(2ul, Released);
        Assert.Empty(Holds);
    }

    [Fact]
    public void A_stage_that_stopped_ends_the_numbers_and_says_so()
    {
        var held = HoldIt(Turn, 1f);
        _broken = true;
        _kiln.Step();
        Assert.Equal(AnimationPlaybackStatus.Unavailable, _kiln.As(_mod, () => held.Lease!.Status));
        Assert.StartsWith("graph numbers stopped working", _kiln.As(_mod, () => held.Lease!.Reason));
        Assert.Equal([1ul], Released);  // nothing is left behind on the native side
    }

    [Fact]
    public void A_number_shown_on_this_screen_reads_back_as_the_mods_until_it_is_hidden()
    {
        var actor = new EntityId(2048);
        Numbers[(2048, Turn)] = 0.25f;  // what the server gave
        var before = _kiln.As(_mod, () => ActorAnimations.ScreenGraphOf(actor, Turn));
        Assert.Equal(new ActorScreenGraph { State = 0x1490BED7u, Value = 0.25f }, before);

        Assert.True(_kiln.As(_mod, () => ActorAnimations.ShowGraphInput(actor, Turn, -1f)));
        var (key, shown) = Assert.Single(Shows);
        Assert.Equal((2048u, Turn, -1f), (key.Entity, key.Input, shown.Value));
        Assert.NotEqual(0ul, shown.Owner);
        _seconds = 1.5f;
        Assert.Equal(new ActorScreenGraph { State = 0x1490BED7u, Seconds = 1.5, Value = -1f, ShownByMod = true },
            _kiln.As(_mod, () => ActorAnimations.ScreenGraphOf(actor, Turn)));
        // no number asked about, one nothing gives the graph, and a creature this screen does not play
        Assert.Null(_kiln.As(_mod, () => ActorAnimations.ScreenGraphOf(actor))!.Value.Value);
        Assert.Null(_kiln.As(_mod, () => ActorAnimations.ScreenGraphOf(actor, Climb))!.Value.Value);
        Assert.Null(_kiln.As(_mod, () => ActorAnimations.ScreenGraphOf(new EntityId(9))));

        Assert.True(_kiln.As(_mod, () => ActorAnimations.HideGraphInput(actor, Turn)));
        Assert.False(_kiln.As(_mod, () => ActorAnimations.HideGraphInput(actor, Turn)));
        Assert.False(_kiln.As(_mod, () => ActorAnimations.ScreenGraphOf(actor, Turn))!.Value.ShownByMod);
        Assert.True(_kiln.As(_mod, () => ActorAnimations.ShowGraphInput(actor, Turn, 1f)));
        Assert.True(_kiln.As(_mod, () => ActorAnimations.HideGraphInput(actor)));
        Assert.Empty(Shows);
    }

    [Fact]
    public void A_creature_not_watched_yet_is_told_from_one_that_is_not_there()
    {
        _waiting = 1;
        Assert.Equal(new ActorScreenGraph { Waiting = true }, _kiln.As(_mod, () => ActorAnimations.ScreenGraphOf(new EntityId(2048), Turn)));
        Assert.Null(_kiln.As(_mod, () => ActorAnimations.ScreenGraphOf(new EntityId(9), Turn)));
        _waiting = 0;
        Assert.False(_kiln.As(_mod, () => ActorAnimations.ScreenGraphOf(new EntityId(2048), Turn))!.Value.Waiting);
    }

    [Fact]
    public void What_cannot_be_shown_is_false_and_needs_a_mod()
    {
        var actor = new EntityId(2048);
        Assert.False(_kiln.As(_mod, () => ActorAnimations.ShowGraphInput(actor, 0, 1f)));
        Assert.False(_kiln.As(_mod, () => ActorAnimations.ShowGraphInput(actor, Turn, float.NaN)));
        Assert.Empty(Shows);
        Assert.Throws<InvalidOperationException>(() => ActorAnimations.ShowGraphInput(actor, Turn, 1f));  // no mod is calling
        _tables.Remove(GraphNumbersNative.Service);
        Assert.False(_kiln.As(_mod, () => ActorAnimations.ShowGraphInput(actor, Turn, 1f)));
        Assert.False(_kiln.As(_mod, () => ActorAnimations.HideGraphInput(actor)));
        Assert.Null(_kiln.As(_mod, () => ActorAnimations.ScreenGraphOf(actor)));
    }

    [Fact]
    public void Ids_are_the_graph_files_names()
    {
        Assert.Equal(0x399D81A5u, ActorAnimations.GraphInputId("leanYaw"));
        Assert.Equal(0x28BB2FF6u, ActorAnimations.GraphInputId("moveDirection"));
        Assert.Equal(0x251EA4F4u, ActorAnimations.GraphInputId("groundSpeed"));
        // animcook's derive for <mod>:input:<name>, then FNV-1a of the GUID's bytes (computed with tools/kfc)
        Assert.Equal(0xDFA8E4B5u, _kiln.As(_mod, () => ActorAnimations.GraphInputId("turn")));
        Assert.Equal(0xDFA8E4B5u, ActorAnimations.GraphInputId("graph-mod:turn"));
        Assert.Equal(0xC1CC6256u, _kiln.As(_mod, () => ActorAnimations.GraphInputId("other-mod:climb")));
        Assert.Equal(0x1A2B3C4Du, ActorAnimations.GraphInputId("0x1A2B3C4D"));
        Assert.Throws<ArgumentException>(() => ActorAnimations.GraphInputId(""));
        Assert.Throws<ArgumentException>(() => ActorAnimations.GraphInputId("0x0"));
        Assert.Throws<ArgumentException>(() => ActorAnimations.GraphInputId("0xZZ"));
        Assert.Throws<ArgumentException>(() => ActorAnimations.GraphInputId(":turn"));
        Assert.Throws<ArgumentException>(() => ActorAnimations.GraphInputId("graph-mod:"));
        Assert.Throws<InvalidOperationException>(() => ActorAnimations.GraphInputId("turn"));  // no mod is calling
    }

    private static NativeStr Why(string text)
    {
        if (_why != 0) Marshal.FreeHGlobal(_why);
        var bytes = System.Text.Encoding.UTF8.GetBytes(text);
        _why = Marshal.AllocHGlobal(bytes.Length + 1);
        Marshal.Copy(bytes, 0, _why, bytes.Length);
        return new NativeStr { Ptr = (byte*)_why, Len = (nuint)bytes.Length };
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int NativeHold(ulong owner, uint entity, uint input, float value, int priority, ulong* hold, NativeStr* why)
    {
        *hold = 0;
        *why = Why(_refuse.Why);
        if (_refuse.Rc != 0) return _refuse.Rc;
        Holds[++_next] = new Hold(owner, entity, input, priority) { Value = value };
        *hold = _next;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int NativeSet(ulong owner, ulong hold, float value)
    {
        if (!Holds.TryGetValue(hold, out var h) || h.Owner != owner) return NotFound;
        h.Value = value;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int NativeRelease(ulong owner, ulong hold)
    {
        if (!Holds.TryGetValue(hold, out var h) || h.Owner != owner) return NotFound;
        Holds.Remove(hold);
        Released.Add(hold);
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int NativeHoldState(ulong owner, ulong hold, uint* state)
    {
        *state = 0;
        if (!Holds.TryGetValue(hold, out var h) || h.Owner != owner) return NotFound;
        *state = h.State;
        return _broken ? GraphNumbersNative.Unavailable : 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int NativeGet(uint entity, uint input, float* value)
    {
        *value = 0;
        if (!Numbers.TryGetValue((entity, input), out var v)) return NotFound;
        *value = v;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int NativeState(uint entity, uint* state)
    {
        *state = entity == 2048 ? 0x1490BED7u : 0;
        return entity == 2048 ? 0 : NotFound;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int NativeGraphOf(uint entity, Guid* graph)
    {
        *graph = _graph;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int NativeShow(ulong owner, uint entity, uint input, float value, NativeStr* why)
    {
        *why = default;
        Shows[(entity, input)] = (owner, value);
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int NativeHide(ulong owner, uint entity, uint input)
    {
        var mine = Shows.Where(s => s.Key.Entity == entity && (input == 0 || s.Key.Input == input) && s.Value.Owner == owner)
            .Select(s => s.Key).ToArray();
        foreach (var key in mine) Shows.Remove(key);
        return mine.Length > 0 ? 0 : NotFound;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int NativeScreenGet(uint entity, uint input, GraphNumbersNative.Screen* screen)
    {
        if (screen->Size < (uint)sizeof(GraphNumbersNative.Screen)) return 1;
        if (entity != 2048) return NotFound;
        screen->Waiting = _waiting;
        screen->State = _waiting != 0 ? 0 : 0x1490BED7u;
        screen->Seconds = _waiting != 0 ? -1 : _seconds;
        screen->Value = 0;
        screen->Source = GraphNumbersNative.NumberNone;
        if (_waiting != 0) return 0;
        if (input == 0) return 0;
        if (Shows.TryGetValue((entity, input), out var show))
            (screen->Value, screen->Source) = (show.Value, GraphNumbersNative.NumberShown);
        else if (Numbers.TryGetValue((entity, input), out var v))
            (screen->Value, screen->Source) = (v, 1);
        return 0;
    }
}
