// SPDX-License-Identifier: MIT
// A mod's declared ECS program on a kiln.world that lays it out by each world's type order (on 33.x the Kiln-internal
// KILN_INTERNAL_WORLD_CAP_WORLD_SLOTS_33X, 1u << 8): the fake answers program_slot from the layout of the world that runs
// now, -1 outside a world, and bumps game_world_session at every start and stop, as the native service does. A
// declaration whose names are not in the engine's type order (DynamicAggro is type #7, CurrentTransform #129) reads and
// writes its own components in two worlds whose type indices differ; on a kiln.world without the capability nothing
// changes. The native side's own tests: native/services/world/tests/programs_test.cpp and client_world_test.cpp
// (KILN_INTERNAL_PROGRAM_WORLD_SLOTS_33X).
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Xunit;

namespace Kiln.Api.Tests;

public sealed unsafe class EcsProgramsWorldSlotsTests : KilnTest
{
    private const uint Programs = 7, WorldSlots = 1u << 8;

    // What kiln.world reserved at boot for key "aggro" (program_reservation): two reads and two writes.
    private const string Aggro = "tpl=\ntplOptional=\nread=CurrentTransform,DynamicAggro\nreadOptional=\nwrite=AggroTarget,Health\n" +
        "writeOptional=\nsingletonsRead=\nsingletonsWrite=\notherTpl=\notherRead=\notherWrite=\nwith=\nwithout=\nanyOf=\neventsIn=\n" +
        "eventsOut=\nflags=00000000\ninterval=1\n";

    // Two worlds' layouts of that declaration. World A by its type order (DynamicAggro #7 before CurrentTransform #129,
    // Health #3 before AggroTarget #40): not the names' order. World B (CurrentTransform #5, DynamicAggro #200,
    // AggroTarget #2, Health #90): the names' order, which is also the only layout a kiln.world without the capability has.
    private static readonly Dictionary<(int, string), int> WorldA = new()
    {
        [(1, "DynamicAggro")] = 1, [(1, "CurrentTransform")] = 2, [(2, "Health")] = 3, [(2, "AggroTarget")] = 4,
    };
    private static readonly Dictionary<(int, string), int> WorldB = new()
    {
        [(1, "CurrentTransform")] = 1, [(1, "DynamicAggro")] = 2, [(2, "AggroTarget")] = 3, [(2, "Health")] = 4,
    };

    private readonly SlotWorld _native;
    private readonly FakeTypes _types;
    private readonly FakeBudget _budget;

    public EcsProgramsWorldSlotsTests()
    {
        ClientEvents.ResetForTests();
        _native = new SlotWorld(Backend);
        _types = new FakeTypes(Backend, ["CurrentTransform", "DynamicAggro", "AggroTarget", "Health"]);
        _budget = new FakeBudget(Backend, Aggro);
        Capabilities.Report(EcsPrograms.ClientWorldCapability, CapabilityState.Available);
    }

    public override void Dispose()
    {
        try { base.Dispose(); } finally { _native.Dispose(); _types.Dispose(); _budget.Dispose(); ClientEvents.ResetForTests(); }
    }

    // What one call saw: the two reads, and whether each access answered.
    private sealed record Call(int Transform, int Aggro, bool Read, bool Wrote);

    // The program: read CurrentTransform and DynamicAggro, write AggroTarget = transform + 1 and Health = aggro + 1.
    private EcsPrograms.Binding Bind(WorldKind world, List<Call> calls, ModContext? mod = null)
    {
        var r = As(mod ?? NewMod("aggro-mod"), () => EcsPrograms.TryBind("aggro", c =>
        {
            var read = c.TryRead("CurrentTransform", out int transform) & c.TryRead("DynamicAggro", out int aggro);
            var wrote = read && c.TryWrite("AggroTarget", transform + 1) & c.TryWrite("Health", aggro + 1);
            lock (calls) calls.Add(new Call(transform, aggro, read, wrote));
        }, world));
        Assert.True(r.Ok, r.Reason);
        return (EcsPrograms.Binding)r.Handle!;
    }

    private static int Entries(EcsPrograms.Binding b) =>
        ((Array)typeof(EcsPrograms.Binding).GetField("_entries", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .GetValue(b)!).Length;

    [Theory]
    [InlineData(WorldKind.Server)]
    [InlineData(WorldKind.Client)]
    [InlineData(WorldKind.Prediction)]
    public void A_declaration_out_of_type_order_reads_and_writes_its_own_components_in_two_worlds(WorldKind world)
    {
        _native.Caps = Programs | WorldSlots;
        var calls = new List<Call>();
        var binding = Bind(world, calls);
        for (var round = 0; round < 3; ++round)
        {
            // world A first: the old cache would keep its slots, which in world B are the other components
            _native.Start(world, WorldA, transform: 100 + round, aggro: 7);
            _native.Run("aggro");
            Assert.Equal(new Call(100 + round, 7, true, true), calls[^1]);
            Assert.Equal((101 + round, 8), (_native.Value("AggroTarget"), _native.Value("Health")));
            _native.Stop(world);
            _native.Start(world, WorldB, transform: 200 + round, aggro: 9);
            _native.Run("aggro");
            _native.Run("aggro");  // the second call of a world asks nothing
            Assert.Equal(new Call(200 + round, 9, true, true), calls[^1]);
            Assert.Equal((201 + round, 10), (_native.Value("AggroTarget"), _native.Value("Health")));
            _native.Stop(world);
        }
        Assert.Equal(6 * 4, _native.SlotAsks.Count);  // each name once per world, never in a world's later calls
        Assert.Equal(4, Entries(binding));             // a new world's entries replace the last world's: no growth
        Assert.False(binding.Failed);
        binding.Dispose();
    }

    [Theory]
    [InlineData(Programs | WorldSlots, WorldKind.Server)]
    [InlineData(Programs, WorldKind.Server)]
    [InlineData(Programs | WorldSlots, WorldKind.Client)]
    [InlineData(Programs, WorldKind.Client)]
    [InlineData(Programs | WorldSlots, WorldKind.Prediction)]
    [InlineData(Programs, WorldKind.Prediction)]
    public void A_declaration_already_in_type_order_uses_the_same_slots_with_and_without_the_capability(uint caps, WorldKind world)
    {
        _native.Caps = caps;
        var calls = new List<Call>();
        var binding = Bind(world, calls);
        for (var round = 0; round < 2; ++round)
        {
            _native.Start(world, WorldB, transform: 30 + round, aggro: 4);
            _native.Run("aggro");
            Assert.Equal(new Call(30 + round, 4, true, true), calls[^1]);
            Assert.Equal((31 + round, 5), (_native.Value("AggroTarget"), _native.Value("Health")));
            _native.Stop(world);
        }
        // the slots asked answer the names' order (slot 1..4) either way; only how often they are asked differs
        Assert.All(_native.SlotAsks, a => Assert.Equal(WorldB[(a.Kind, a.Name)], a.Answer));
        Assert.Equal(caps == Programs ? 4 : 8, _native.SlotAsks.Count);
        binding.Dispose();
    }

    [Fact]
    public void On_a_kiln_world_without_the_capability_slots_are_asked_once_and_no_world_session_is_read()
    {
        _native.Caps = Programs;  // an older kiln.world: one layout, in the names' order, for good
        var calls = new List<Call>();
        var binding = Bind(WorldKind.Client, calls);
        _native.Start(WorldKind.Client, WorldB, transform: 1, aggro: 2);
        _native.Run("aggro");
        _native.Stop(WorldKind.Client);
        _native.Start(WorldKind.Client, WorldB, transform: 3, aggro: 4);
        _native.Run("aggro");
        Assert.Equal([new Call(1, 2, true, true), new Call(3, 4, true, true)], calls);
        Assert.Equal(4, _native.SlotAsks.Count);
        Assert.Equal(0, _native.SessionReads);
        binding.Dispose();
    }

    [Fact]
    public void A_call_while_the_program_has_no_layout_reads_nothing_and_its_binding_stays()
    {
        _native.Caps = Programs | WorldSlots;
        var undeclared = new List<bool>();
        var calls = new List<Call>();
        var mod = NewMod("aggro-mod");
        EcsProgramCallback callback = c =>
        {
            var read = c.TryRead("CurrentTransform", out int transform) & c.TryRead("DynamicAggro", out int aggro);
            var wrote = c.TryWrite("AggroTarget", transform + 1) | c.TryReadWritable("Health", out int _);
            calls.Add(new Call(transform, aggro, read, wrote));
            try { c.TryRead("Mana", out int _); undeclared.Add(false); }
            catch (ArgumentException) { undeclared.Add(true); }  // never declared: still the caller's mistake
        };
        var r = As(mod, () => EcsPrograms.TryBind("aggro", callback, WorldKind.Server));
        var binding = (EcsPrograms.Binding)r.Handle!;
        _native.Start(WorldKind.Server, WorldA, transform: 100, aggro: 7);
        _native.Layout = null;
        _native.Run("aggro", WorldA);  // a call while the program has no layout (its world stopped): every name answers -1
        Assert.Equal(new Call(0, 0, false, false), calls[^1]);
        Assert.False(binding.Failed);
        _native.Run("aggro", WorldA);  // and again: said once per binding, never silent
        _native.Layout = WorldA;  // registered in the same session (before its start): the -1 was not kept
        _native.Run("aggro");
        Assert.Equal(new Call(100, 7, true, true), calls[^1]);
        Assert.Equal([true, true, true], undeclared);
        Assert.False(binding.Failed);
        const string NoLayoutLine = "ECS program 'aggro' (Server world): a call ran while kiln.world had no layout";
        lock (Backend.Lines)
            Assert.Single(Backend.Lines, l => l.Contains(NoLayoutLine, StringComparison.Ordinal));
        binding.Dispose();
        // bound again (as after the mod reloads): the new binding says it once more, and only once
        var again = (EcsPrograms.Binding)As(mod, () => EcsPrograms.TryBind("aggro", callback, WorldKind.Server)).Handle!;
        _native.Layout = null;
        _native.Run("aggro", WorldA);
        _native.Run("aggro", WorldA);
        lock (Backend.Lines)
            Assert.Equal(2, Backend.Lines.Count(l => l.Contains(NoLayoutLine, StringComparison.Ordinal)));
        Assert.False(again.Failed);
        again.Dispose();
    }

    // A call that began in world A still runs when world B is laid out (kiln.world keeps this from happening: the server
    // registers between steps, and a client world's stop stops a slice before its next entity and waits for the calls).
    // The call keeps world A's slots for the names it already has and reads and writes nothing for the others: never
    // world B's slot on world A's iterator, where it is another component's.
    [Fact]
    public void A_call_that_began_in_one_world_never_takes_the_next_worlds_slot()
    {
        _native.Caps = Programs | WorldSlots;
        var seen = new List<(bool Transform, int TransformValue, bool Aggro, int AggroValue, bool Wrote)>();
        Action? meanwhile = null;
        var r = As(NewMod("aggro-mod"), () => EcsPrograms.TryBind("aggro", c =>
        {
            var transform = c.TryRead("CurrentTransform", out int t);
            var next = meanwhile;
            meanwhile = null;
            next?.Invoke();
            var aggro = c.TryRead("DynamicAggro", out int a);
            var wrote = c.TryWrite("Health", 1234);
            seen.Add((transform, t, aggro, a, wrote));
        }, WorldKind.Server));
        Assert.True(r.Ok, r.Reason);
        var binding = (EcsPrograms.Binding)r.Handle!;
        _native.Start(WorldKind.Server, WorldA, transform: 100, aggro: 7);
        meanwhile = () =>
        {
            _native.Stop(WorldKind.Server);
            _native.Start(WorldKind.Server, WorldB, transform: 200, aggro: 9);
        };
        _native.Run("aggro", WorldA);  // world A's iterator from start to end
        // world A's CurrentTransform (asked before B); nothing for DynamicAggro and Health, whose world B slots (2 and 4) are
        // world A's CurrentTransform and AggroTarget
        Assert.Equal((true, 100, false, 0, false), seen[^1]);
        Assert.Equal((200, 9, 0, 0), (_native.Value("CurrentTransform"), _native.Value("DynamicAggro"), _native.Value("AggroTarget"),
            _native.Value("Health")));
        Assert.False(binding.Failed);
        _native.Run("aggro");  // world B's own call: its slots
        Assert.Equal((true, 200, true, 9, true), seen[^1]);
        Assert.Equal((0, 1234), (_native.Value("AggroTarget"), _native.Value("Health")));
        binding.Dispose();
    }

    // kiln.world lays a mod's declaration out by each world's type order only for a binding whose owner Kiln.Host made
    // (kiln.internal.owners managed_host); a native plugin's binding keeps name order and the raw-layout guard, as in
    // 33.23 (programs.cpp native_name_order). So Kiln.Api binds with the mod's own owner, every time, also when
    // bound again after a reload. A slot is one world's, so it asks one only inside a call, whose world it reads:
    // binding, world changes, disposal and binding again ask nothing outside a call.
    [Theory]
    [InlineData(WorldKind.Server)]
    [InlineData(WorldKind.Client)]
    [InlineData(WorldKind.Prediction)]
    public void Kiln_Api_binds_with_the_mods_owner_and_asks_program_slot_only_inside_a_call(WorldKind world)
    {
        _native.Caps = Programs | WorldSlots;
        var calls = new List<Call>();
        var mod = NewMod("aggro-mod");
        var binding = Bind(world, calls, mod);
        Assert.Equal([mod.Owner], _native.BindOwners);  // the mod's owner, which Kiln.Host made
        Assert.Empty(_native.SlotAsks);  // binding asks nothing
        _native.Start(world, WorldA, transform: 1, aggro: 2);
        _native.Run("aggro");
        _native.Stop(world);
        _native.Start(world, WorldB, transform: 3, aggro: 4);
        _native.Run("aggro");
        _native.Stop(world);
        binding.Dispose();
        var reloaded = NewMod("aggro-mod");  // a reload: the mod's new owner
        binding = Bind(world, calls, reloaded);  // bound again: with the new owner, and nothing asked either
        Assert.Equal([mod.Owner, reloaded.Owner], _native.BindOwners);
        _native.Start(world, WorldA, transform: 5, aggro: 6);
        _native.Run("aggro");
        _native.Stop(world);
        binding.Dispose();
        Assert.Equal([new Call(1, 2, true, true), new Call(3, 4, true, true), new Call(5, 6, true, true)], calls);
        Assert.Equal(3 * 4, _native.SlotAsks.Count);
        Assert.Equal(0, _native.OutsideAsks);
    }

    [Fact]
    public void A_slot_answered_while_its_world_stops_is_not_used_or_kept()
    {
        _native.Caps = Programs | WorldSlots;
        var calls = new List<Call>();
        var binding = Bind(WorldKind.Server, calls);
        _native.Start(WorldKind.Server, WorldA, transform: 100, aggro: 7);
        _native.AfterAsk = () => _native.Stop(WorldKind.Server);  // the world stops between the ask and the answer
        _native.Run("aggro");
        Assert.Equal(new Call(0, 0, false, false), calls[^1]);
        _native.Start(WorldKind.Server, WorldB, transform: 200, aggro: 9);
        _native.Run("aggro");
        Assert.Equal(new Call(200, 9, true, true), calls[^1]);
        Assert.Equal((201, 10), (_native.Value("AggroTarget"), _native.Value("Health")));
        Assert.Equal(1, _native.SlotAsks.Count(a => a.Name == "CurrentTransform" && a.Answer == 2));  // world A's: asked, not kept
        Assert.False(binding.Failed);
        binding.Dispose();
    }

    // ---- kiln.world.budget v1 with program_reservation: the boot reservation's text for every (mod, key) ----
    private sealed class FakeBudget : IDisposable
    {
        private static FakeBudget? Current;
        private readonly FakeServiceRegistration _service;
        private readonly byte* _table;
        private readonly byte[] _snapshot;

        internal FakeBudget(FakeBackend backend, string snapshot)
        {
            Current = this;
            _snapshot = System.Text.Encoding.UTF8.GetBytes(snapshot);
            _table = (byte*)NativeMemory.AllocZeroed(24);
            *(ServiceHeader*)_table = new ServiceHeader { Size = 24, Version = 1 };
            *(delegate* unmanaged[Cdecl]<NativeStr, NativeStr, byte*, uint, uint*, int>*)(_table + 16) = &Reservation;
            _service = new(backend.Tables, "kiln.world.budget", (nint)_table);
        }

        public void Dispose()
        {
            _service.Dispose();
            if (ReferenceEquals(Current, this)) Current = null;
            NativeMemory.Free(_table);
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static int Reservation(NativeStr mod, NativeStr key, byte* text, uint capacity, uint* size)
        {
            var s = Current!._snapshot;
            *size = (uint)s.Length;
            if (text == null) return 0;
            if (capacity < s.Length) return 5;
            for (var i = 0; i < s.Length; i++) text[i] = s[i];
            return 0;
        }
    }

    // ---- kiln.types: 4-byte components by short name, so TryRead/TryWrite know their size ----
    private sealed class FakeTypes : IDisposable
    {
        private static FakeTypes? Current;
        private readonly FakeServiceRegistration _service;
        private readonly TypesNative.Table* _table;
        private readonly byte* _handles;
        private readonly string[] _names;
        private readonly nint[] _utf8;

        internal FakeTypes(FakeBackend backend, string[] names)
        {
            Current = this;
            _names = names;
            _handles = (byte*)NativeMemory.AllocZeroed((nuint)names.Length);
            _utf8 = names.Select(n => Marshal.StringToHGlobalAnsi(n)).ToArray();
            _table = (TypesNative.Table*)NativeMemory.AllocZeroed((nuint)sizeof(TypesNative.Table));
            _table->Header = new ServiceHeader { Size = (uint)sizeof(TypesNative.Table), Version = TypesNative.Version };
            _table->TypeCount = &Count;
            _table->TypeByName = &ByName;
            _table->TypeInfo = &Info;
            _service = new(backend.Tables, TypesNative.Name, (nint)_table);
        }

        public void Dispose()
        {
            _service.Dispose();
            if (ReferenceEquals(Current, this)) Current = null;
            // GameTypes keeps types by handle for the process: these handles are freed, so their entries go too
            var cache = (Dictionary<nint, GameType>)typeof(GameTypes).GetField("Cache",
                System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!.GetValue(null)!;
            lock (cache) for (var i = 0; i < _names.Length; i++) cache.Remove((nint)(_handles + i));
            foreach (var p in _utf8) Marshal.FreeHGlobal(p);
            NativeMemory.Free(_handles);
            NativeMemory.Free(_table);
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static uint Count() => (uint)Current!._names.Length;

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static void* ByName(NativeStr name)
        {
            var i = Array.IndexOf(Current!._names, name.ToString());
            return i < 0 ? null : Current._handles + i;
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static int Info(void* handle, TypesNative.TypeInfo* info)
        {
            var self = Current!;
            var i = (int)((byte*)handle - self._handles);
            if (i < 0 || i >= self._names.Length) return 2;
            var name = new NativeStr { Ptr = (byte*)self._utf8[i], Len = (nuint)self._names[i].Length };
            info->Index = (uint)i;
            info->Name = name;
            info->QualifiedName = name;
            info->TypeSize = 4;
            info->Alignment = 4;
            info->Kind = (byte)GameTypeKind.Struct;
            info->Hash = (uint)i + 1;
            return 0;
        }
    }

    // ---- the fake kiln.world (528 bytes): per-world layouts, world sessions, server and client-world binds ----
    private sealed class SlotWorld : IDisposable
    {
        private static SlotWorld? Current;
        private readonly FakeServiceRegistration _service;
        internal readonly EcsClientTable* Table;
        private readonly int* _values;  // one int per component name below: the running world's entity
        private static readonly string[] Names = ["CurrentTransform", "DynamicAggro", "AggroTarget", "Health"];
        internal uint Caps = Programs | WorldSlots;
        internal readonly ulong[] Sessions = [2, 0, 2];  // by world kind; the prediction kind has no world events
        internal Dictionary<(int, string), int>? Layout;  // the running world's slots; null outside a world (all -1)
        internal readonly List<(int Kind, string Name, int Answer)> SlotAsks = [];
        internal int SessionReads;
        internal Action? AfterAsk;
        // program_slot asked while no call of the program runs: a slot is one world's, so Kiln.Api asks only inside a call
        internal bool InCall;
        internal int OutsideAsks;
        internal readonly List<ulong> BindOwners = [];  // the owner of every bind (kiln.world asks the core who made it)
        private readonly Dictionary<string, (nint Callback, nint User)> _bound = [];
        private readonly Dictionary<ulong, string> _handles = [];
        private ulong _next;

        internal SlotWorld(FakeBackend backend)
        {
            Current = this;
            Table = (EcsClientTable*)NativeMemory.AllocZeroed((nuint)sizeof(EcsClientTable));
            _values = (int*)NativeMemory.AllocZeroed((nuint)(Names.Length * sizeof(int)));
            Table->V2.Prefix.Header = new ServiceHeader { Size = (uint)sizeof(EcsClientTable), Version = 4 };
            Table->V2.Prefix.ProgramSlot = (void*)(delegate* unmanaged[Cdecl]<ulong, int, NativeStr, int>)&Slot;
            Table->V2.Prefix.MarkWritten = (void*)(delegate* unmanaged[Cdecl]<void*, ulong*, void>)&Mark;
            Table->V2.Bind = &BindServer;
            Table->V2.Unregister = &Unbind;
            Table->V2.Capabilities = &CapsOf;
            Table->GameWorldSession = &WorldSession;
            Table->ProgramWorldState = &WorldState;
            Table->BindProgramWorld = &BindWorld;
            Table->UnbindProgramWorld = &Unbind;
            _service = new(backend.Tables, "kiln.world", (nint)Table);
        }

        // a world kind's session as kiln.world bumps it: the prediction storage starts and stops with the client world
        private static int Kind(WorldKind world) => world == WorldKind.Server ? 0 : 2;

        internal void Start(WorldKind world, Dictionary<(int, string), int> layout, int transform, int aggro)
        {
            Sessions[Kind(world)]++;
            Layout = layout;
            _values[0] = transform;
            _values[1] = aggro;
            _values[2] = _values[3] = 0;
        }

        internal void Stop(WorldKind world)
        {
            Sessions[Kind(world)]++;
            Layout = null;
        }

        internal int Value(string name) => _values[Array.IndexOf(Names, name)];

        // One call: the iterator holds each component of the entity at its slot in the layout the call's world has.
        internal void Run(string key, Dictionary<(int, string), int>? iteratorLayout = null)
        {
            var b = _bound[key];
            ulong* iterator = stackalloc ulong[8];
            for (var i = 0; i < 8; ++i) iterator[i] = 0;
            iterator[0] = 11;
            if ((iteratorLayout ?? Layout) is { } layout)
                foreach (var ((_, name), slot) in layout) iterator[slot] = (ulong)(_values + Array.IndexOf(Names, name));
            InCall = true;
            try { ((delegate* unmanaged[Cdecl]<void*, ulong*, uint, void*, void>)b.Callback)((void*)1234, iterator, 11, (void*)b.User); }
            finally { InCall = false; }
        }

        public void Dispose()
        {
            _service.Dispose();
            if (ReferenceEquals(Current, this)) Current = null;
            NativeMemory.Free(_values);
            NativeMemory.Free(Table);
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static void Mark(void* ctx, ulong* record) { }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static uint CapsOf() => Current!.Caps;

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static ulong WorldSession(uint kind)
        {
            var self = Current!;
            Interlocked.Increment(ref self.SessionReads);
            return kind < 3 ? self.Sessions[kind] : 0;
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static int Slot(ulong handle, int kind, NativeStr name)
        {
            var self = Current!;
            var n = name.ToString();
            var answer = handle == 1 && self.Layout is { } layout && layout.TryGetValue((kind, n), out var s) ? s : -1;
            lock (self.SlotAsks) self.SlotAsks.Add((kind, n, answer));
            if (!self.InCall) Interlocked.Increment(ref self.OutsideAsks);
            var after = self.AfterAsk;
            self.AfterAsk = null;
            after?.Invoke();
            return answer;
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static int BindServer(ulong owner, NativeStr mod, NativeStr key,
            delegate* unmanaged[Cdecl]<void*, ulong*, uint, void*, void> each, void* user, ulong* handle)
        {
            var self = Current!;
            var k = key.ToString();
            if (k != "aggro") return 2;
            if (self._bound.ContainsKey(k)) return 1;
            self.BindOwners.Add(owner);
            self._bound[k] = ((nint)each, (nint)user);
            *handle = 1;  // the program's slot + 1: what program_slot takes
            self._handles[*handle] = k;
            return 0;
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static int BindWorld(ulong owner, NativeStr mod, NativeStr key, uint kind,
            delegate* unmanaged[Cdecl]<void*, ulong*, uint, void*, void> each, void* update, void* user, ulong* handle)
        {
            var self = Current!;
            *handle = 0;
            var k = key.ToString();
            if (k != "aggro" || kind is not (1 or 2)) return 2;
            if (self._bound.ContainsKey(k)) return 1;
            self.BindOwners.Add(owner);
            self._bound[k] = ((nint)each, (nint)user);
            *handle = (++self._next << 12) | ((ulong)kind << 8) | 1;  // program_slot takes the low byte
            self._handles[*handle] = k;
            return 0;
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static int Unbind(ulong handle)
        {
            var self = Current!;
            if (!self._handles.Remove(handle, out var k)) return 2;
            self._bound.Remove(k);
            return 0;
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static int WorldState(ulong handle, uint kind, int* state, NativeStr* reason)
        {
            *state = 1;  // ACTIVE
            *reason = default;
            return 0;
        }
    }
}
