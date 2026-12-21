// SPDX-License-Identifier: MIT
// NpcControl.PoseState (since 1.0; API contract section 5, every do has a get) reads back the state input Pose writes,
// ActorInput.defaultAnimationStateId, from the world: on a kiln.world table this test serves (its Component member only,
// one creature's ActorInput), with NpcInput's offsets set as a build's reflection sets them. Pose itself is the real one.
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Xunit;

namespace Kiln.BlockTests;

public sealed unsafe class NpcPoseReadTests : IDisposable
{
    private const int InputSize = 0x1d0;  // ActorInput is larger than the fields Kiln uses (move +0x198 ... speed +0x1c4)
    private const string Mod = "pose-read";
    private static readonly EntityId Body = new(7100), Other = new(7101);
    private static readonly uint InputHash = World.ComponentHash("ActorInput");

    // ---- the world this test serves ------------------------------------------------------------------------------------

    private static byte* _input;  // Body's ActorInput; null: Body has none (gone)
    private static int _calls;    // the table's Component calls: one per read or write

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void* Component(uint entity, uint hash, uint* size)
    {
        _calls++;
        if (entity != Body.Value || hash != InputHash || _input == null) return null;
        *size = InputSize;
        return _input;
    }

    private sealed class Backend_(nint world) : IKilnBackend
    {
        public bool Tick = true;
        public nint World = world;
        public string Version => "test";
        public bool IsTickThread => Tick;
        public bool HasFeature(string name) => false;
        public nint Service(string name, uint minVersion) => name == "kiln.world" ? World : 0;
        public void Log(ulong owner, LogLevel level, string text) { }
    }

    private static readonly Type Native = typeof(World).Assembly.GetType("Kiln.WorldNative")!;
    private static void ResetWorld() => Native.GetMethod("Reset", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, null);
    private static FieldInfo Input(string name) => typeof(NpcInput).GetField(name, BindingFlags.Static | BindingFlags.NonPublic)!;

    private readonly IKilnBackend _previous = Backend.Current;
    private readonly (object? Tried, object? Move, object? State) _offsets = (Input("_tried").GetValue(null), Input("_move").GetValue(null), Input("_state").GetValue(null));
    private readonly Backend_ _backend;
    private readonly void* _world;
    private int _offset;

    public NpcPoseReadTests()
    {
        var table = Native.GetNestedType("Table")!;
        var size = Marshal.SizeOf(table);
        _world = NativeMemory.AllocZeroed((nuint)size);
        *(ServiceHeader*)_world = new ServiceHeader { Size = (uint)size, Version = 1 };
        *(nint*)((byte*)_world + Marshal.OffsetOf(table, "Component")) = (nint)(delegate* unmanaged[Cdecl]<uint, uint, uint*, void*>)&Component;
        _input = (byte*)NativeMemory.AllocZeroed(InputSize);
        _calls = 0;
        _backend = new Backend_((nint)_world);
        Backend.Current = _backend;
        ResetWorld();
        At(0);
    }

    public void Dispose()
    {
        Input("_tried").SetValue(null, _offsets.Tried);
        Input("_move").SetValue(null, _offsets.Move);
        Input("_state").SetValue(null, _offsets.State);
        Backend.Current = _previous;
        ResetWorld();
        NativeMemory.Free(_world);
        if (_input != null) NativeMemory.Free(_input);
        _input = null;
    }

    /// <summary>The build's field at <paramref name="offset"/>, as NpcInput's Resolve finds it.</summary>
    private void At(int offset)
    {
        _offset = offset;
        Input("_tried").SetValue(null, true);
        Input("_move").SetValue(null, 0x198);
        Input("_state").SetValue(null, offset);
    }

    /// <summary>What the game holds in the state input now; a write of the game's or another mod's.</summary>
    private uint Held
    {
        get => *(uint*)(_input + _offset);
        set => *(uint*)(_input + _offset) = value;
    }

    private static NpcCreature Golem => new() { Mod = Mod, Name = "golem", Variant = $"{Mod}:golem", Template = "test", Owner = default };
    private static uint Id(AnimState s) => s.Hash(Mod);

    private AnimState? Read(NpcControl npc)
    {
        var calls = _calls;
        var state = npc.PoseState;
        Assert.Equal(calls + 1, _calls);  // one world read per call
        return state;
    }

    // ---- what it answers -------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(0)]     // today's build: the field is first (World.TryRead)
    [InlineData(0x10)]  // a build where it is not (World.ReadBytes)
    public void PoseState_names_the_held_id_by_the_state_Pose_set_the_engines_name_or_its_id(int offset)
    {
        At(offset);
        var npc = new NpcControl(Body, Golem);
        Assert.Equal("0x00000000", Read(npc)!.Name);  // nothing written yet: the game's id, 0 included

        npc.Pose("slam");
        Assert.Equal(Id("slam"), Held);
        var slam = Read(npc)!;
        Assert.Equal("slam", slam.Name);  // the mod's own state, by the name it was posed with
        Assert.Equal(new AnimState("slam"), slam);

        npc.Pose(AnimState.Walk);
        Assert.Equal(0x1A8DBBBBu, Held);
        Assert.Equal(AnimState.Walk, Read(npc));
        Assert.Equal("Walk", Read(npc)!.ToString());

        var guid = new Guid("6f1c1f43-2a0b-4c55-9a1e-0f3b5e2d7c10");
        npc.Pose(AnimState.Game(guid));
        Assert.Equal(AnimState.Game(guid), Read(npc));  // the game's graph state, by the GUID it was posed with

        // another writer: the field's value wins over the record
        Held = 0x28689701;  // the engine's Run
        Assert.Equal(AnimState.Run, Read(npc));
        Assert.Equal("Run", Read(npc)!.ToString());
        Held = 0xDEADBEEF;
        Assert.Equal("0xdeadbeef", Read(npc)!.Name);
        // the record maps only the last state posed: an earlier one of the mod's own reads by its id
        Held = Id("slam");
        Assert.Equal($"0x{Id("slam"):x8}", Read(npc)!.Name);
        // a state posed by its id reads as it was posed, even the engine's id; held by another writer, by the engine's name
        npc.Pose(new AnimState("0x1490bed7"));
        Assert.Equal("0x1490bed7", Read(npc)!.Name);
        npc.Pose(AnimState.Walk);
        Held = 0x1490BED7;
        Assert.Equal(AnimState.Idle, Read(npc));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(0x10)]
    public void Pose_of_what_PoseState_read_writes_the_same_id_back_for_each_kind(int offset)
    {
        At(offset);
        var npc = new NpcControl(Body, Golem);
        void RoundTrip(uint id, string kind)
        {
            var read = Read(npc)!;
            Held = 0x12345678;  // anything else in between
            npc.Pose(read);
            Assert.True(id == Held, $"{kind}: {read} wrote 0x{Held:x8}, not 0x{id:x8}");
            Assert.Equal(read, Read(npc));
        }

        npc.Pose("slam");                                       // the recorded state, a name of the mod's
        RoundTrip(Id("slam"), "recorded name");
        npc.Pose(AnimState.Game(new Guid("6f1c1f43-2a0b-4c55-9a1e-0f3b5e2d7c10")));  // the recorded state, a GUID
        RoundTrip(Id(AnimState.Game(new Guid("6f1c1f43-2a0b-4c55-9a1e-0f3b5e2d7c10"))), "recorded GUID");
        foreach (var (name, hash, _) in AnimState.Engine)       // every engine state, written by someone else
        {
            Held = hash;
            RoundTrip(hash, $"engine {name}");
        }
        foreach (var id in new uint[] { 0, 1, 0xDEADBEEF, uint.MaxValue, Id("kick") })  // game ids, and a state of the mod's never posed
        {
            Held = id;
            Assert.StartsWith("0x", Read(npc)!.Name, StringComparison.Ordinal);
            RoundTrip(id, $"game id 0x{id:x8}");
        }
    }

    // ---- no lease, and the record only follows a write that landed ----------------------------------------------------------

    [Fact]
    public void The_read_needs_no_control_and_answers_after_a_Pose_that_did_nothing()
    {
        // a villager's brain that no longer drives him: Pose writes nothing, the read still answers what the game holds
        var npc = new NpcControl(Body, Golem) { VillagerCurrent = () => false };
        Held = 0x1A8DBBBB;
        npc.Pose("slam");
        Assert.Equal(0x1A8DBBBBu, Held);
        Assert.Equal(AnimState.Walk, npc.PoseState);
        // nothing was kept: the mod's state, held by another writer, reads by its id
        Held = Id("slam");
        Assert.Equal($"0x{Id("slam"):x8}", npc.PoseState!.Name);
    }

    [Fact]
    public void Pose_keeps_its_state_only_when_the_write_landed()
    {
        var npc = new NpcControl(Body, Golem);
        // the body has no input now: the write does not land, nothing is kept, the read is null
        var input = _input;
        _input = null;
        npc.Pose("slam");
        Assert.Null(npc.PoseState);
        _input = input;
        Held = Id("slam");
        Assert.Equal($"0x{Id("slam"):x8}", npc.PoseState!.Name);
        // this build's field is not known: no write, nothing kept, and no read
        Input("_state").SetValue(null, -1);
        npc.Pose("slam");
        Assert.Null(npc.PoseState);
        At(0);
        Assert.Equal($"0x{Id("slam"):x8}", npc.PoseState!.Name);
        // a write that lands is kept
        npc.Pose("slam");
        Assert.Equal("slam", npc.PoseState!.Name);
    }

    // ---- when it can't be read, and the thread -----------------------------------------------------------------------------

    [Fact]
    public void PoseState_is_null_when_the_input_cannot_be_read_and_needs_the_tick_thread()
    {
        var npc = new NpcControl(Body, Golem);
        npc.Pose(AnimState.Walk);
        Assert.Equal(AnimState.Walk, npc.PoseState);
        Assert.Null(new NpcControl(Other, Golem).PoseState);  // no such entity, or no input on it
        var input = _input;
        _input = null;                                       // the creature is gone
        Assert.Null(npc.PoseState);
        _input = input;
        // no kiln.world: null, no throw
        _backend.World = 0;
        ResetWorld();
        Assert.Null(npc.PoseState);
        _backend.World = (nint)_world;
        ResetWorld();
        Assert.Equal(AnimState.Walk, npc.PoseState);
        // the do's thread: the tick thread
        _backend.Tick = false;
        Assert.Throws<InvalidOperationException>(() => npc.PoseState);
        _backend.Tick = true;
    }
}
