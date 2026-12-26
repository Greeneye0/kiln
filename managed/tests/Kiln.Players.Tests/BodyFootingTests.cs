// SPDX-License-Identifier: MIT
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Xunit;

namespace Kiln.PlayerTests;

// Creatures.FootingOf's read (PlayerStates.FootingOf): the body's actor flags, one scan, through a fake kiln.playerstate
// whose flag names are the game's (keen::actor::StateFlag).
[Collection("gear visibility")]
public sealed unsafe class BodyFootingTests : IDisposable
{
    private static readonly (string Name, int Bit)[] Flags =
    [
        ("Grounded", 0), ("Jumping", 1), ("Dead", 7), ("Falling", 32), ("Climbing", 34), ("Attached", 36),
        ("HangGliding", 37), ("AttachedToHook", 38), ("Flying", 39), ("FloatingOnWater", 43), ("UnderWater", 44),
        ("IsReadyForGameplay", 50),
    ];
    private static readonly Dictionary<uint, ulong> Bodies = [];
    private static uint _wanted;
    private static int _scans;
    private static bool _seeksGround;

    private readonly IKilnBackend _backend = Backend.Current;
    private readonly FakeBackend _fake = new();
    private readonly PlayerStates.Native.Table* _table;

    public BodyFootingTests()
    {
        Bodies.Clear();
        _scans = 0;
        _seeksGround = true;
        _table = (PlayerStates.Native.Table*)NativeMemory.AllocZeroed((nuint)sizeof(PlayerStates.Native.Table));
        _table->Header = new ServiceHeader { Size = (uint)sizeof(PlayerStates.Native.Table), Version = 1 };
        _table->GetStatus = &PlayerStateTestTable.GetStatus;
        _table->GetSourceInfo = &Source;
        _table->EnumEntry = &Entry;
        _table->Scan = &Scan;
        _fake.Tables["kiln.playerstate"] = (nint)_table;
        Backend.Current = _fake;
        Forget();
    }

    public void Dispose()
    {
        Backend.Current = _backend;
        Forget();
        NativeMemory.Free(_table);
    }

    // The table, and the state names built from it: both are kept across calls.
    private static void Forget()
    {
        PlayerStateTestTable.ResetCaches();
        foreach (var name in new[] { "_all", "_byId", "_rawOf", "_idOf", "_kinds" })
            typeof(PlayerStates).GetField(name, BindingFlags.NonPublic | BindingFlags.Static)!.SetValue(null, null);
    }

    private static ulong Set(params string[] names)
    {
        ulong v = 0;
        foreach (var n in names) v |= 1UL << Flags.Single(f => f.Name == n).Bit;
        return v;
    }

    private static BodyFooting Of(ulong flags)
    {
        Bodies[7] = flags;
        return PlayerStates.FootingOf(new EntityId(7));
    }

    [Fact]
    public void The_ground_carries_a_grounded_body_also_one_that_wades()
    {
        Assert.Equal(BodyFooting.Standing, Of(Set("Grounded", "IsReadyForGameplay")));
        Assert.Equal(BodyFooting.Standing, Of(Set("Grounded")));  // the flag itself is the proof
        Assert.Equal(BodyFooting.Standing, Of(Set("Grounded", "FloatingOnWater", "IsReadyForGameplay")));
        Assert.Equal(3, _scans);  // one read for each answer
        Assert.Equal(65u, _wanted);  // the actor (WantActor), and whether the game looks for its ground (WantGround)
    }

    [Theory]
    [InlineData("Jumping")]
    [InlineData("Falling")]
    [InlineData("HangGliding")]
    [InlineData("Flying")]
    public void A_jump_a_fall_a_glide_and_flight_are_in_the_air(string flag)
    {
        Assert.Equal(BodyFooting.InAir, Of(Set(flag)));
        Assert.Equal(BodyFooting.InAir, Of(Set(flag, "IsReadyForGameplay")));
    }

    [Fact]
    public void A_flying_body_over_water_is_in_the_air()
    {
        Assert.Equal(BodyFooting.InAir, Of(Set("Flying", "FloatingOnWater", "UnderWater", "IsReadyForGameplay")));
    }

    [Theory]
    [InlineData("FloatingOnWater")]
    [InlineData("UnderWater")]
    public void The_water_carries_a_body_that_floats_or_dives(string flag)
    {
        Assert.Equal(BodyFooting.Swimming, Of(Set(flag, "IsReadyForGameplay")));
    }

    [Fact]
    public void A_simulated_body_with_no_other_flag_falls_and_one_the_game_has_not_readied_is_unknown()
    {
        Assert.Equal(BodyFooting.InAir, Of(Set("IsReadyForGameplay")));
        Assert.Equal(BodyFooting.Unknown, Of(0));
    }

    // A villager who stands has no Grounded flag, and neither has a body without a mover: no flag says nothing about them.
    [Fact]
    public void A_body_the_game_looks_for_no_ground_under_is_unknown_not_in_the_air()
    {
        _seeksGround = false;
        Assert.Equal(BodyFooting.Unknown, Of(Set("IsReadyForGameplay")));
        Assert.Equal(BodyFooting.Standing, Of(Set("Grounded", "IsReadyForGameplay")));  // where the flag is, it counts
        Assert.Equal(BodyFooting.InAir, Of(Set("Jumping", "IsReadyForGameplay")));
        Assert.Equal(BodyFooting.Swimming, Of(Set("FloatingOnWater", "IsReadyForGameplay")));
    }

    [Theory]
    [InlineData("Dead")]
    [InlineData("Climbing")]
    [InlineData("AttachedToHook")]
    [InlineData("Attached")]
    public void Dead_climbing_and_hanging_bodies_are_none_of_the_three(string flag)
    {
        Assert.Equal(BodyFooting.Unknown, Of(Set(flag, "Grounded", "IsReadyForGameplay")));
    }

    [Fact]
    public void No_body_no_service_and_another_thread_are_unknown()
    {
        Assert.Equal(BodyFooting.Unknown, PlayerStates.FootingOf(new EntityId(99)));
        Assert.Equal(BodyFooting.Unknown, PlayerStates.FootingOf(EntityId.None));

        Bodies[7] = Set("Grounded");
        _fake.TickThread = false;
        Assert.Equal(BodyFooting.Unknown, PlayerStates.FootingOf(new EntityId(7)));
        _fake.TickThread = true;

        _fake.Tables.Clear();
        Forget();
        Assert.Equal(BodyFooting.Unknown, PlayerStates.FootingOf(new EntityId(7)));
    }

    private sealed class FakeBackend : IKilnBackend
    {
        public bool TickThread { get; set; } = true;
        public Dictionary<string, nint> Tables { get; } = new(StringComparer.Ordinal);
        public string Version => "test";
        public bool IsTickThread => TickThread;
        public bool OnServerWorldThread => TickThread;
        public bool HasFeature(string name) => false;
        public void Log(ulong owner, LogLevel level, string text) { }
        public nint Service(string name, uint minVersion) => Tables.TryGetValue(name, out var p) ? p : 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Source(uint source, PlayerStates.Native.SourceInfo* info)
    {
        if (source != (uint)PlayerStateSource.Actor) { info->Resolved = 0; return PlayerStates.Native.Ok; }
        info->Id = source;
        info->Kind = 1;  // flags
        info->Count = (uint)Flags.Length;
        info->Resolved = 1;
        return PlayerStates.Native.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Entry(uint source, uint index, ulong* value, byte* name, uint capacity, uint* length)
    {
        var (text, bit) = Flags[index];
        *value = (ulong)bit;
        var bytes = Encoding.UTF8.GetBytes(text);
        bytes.CopyTo(new Span<byte>(name, (int)capacity));
        *length = (uint)bytes.Length;
        return PlayerStates.Native.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Scan(uint* entities, uint count, uint want, PlayerStates.Native.Snapshot* snapshots)
    {
        _scans++;
        _wanted = want;
        var s = snapshots;
        s->Entity = entities[0];
        if (!Bodies.TryGetValue(entities[0], out var flags)) { s->Known = 0; return PlayerStates.Native.Ok; }
        s->Known = 1u << (int)PlayerStateSource.Actor | (_seeksGround ? 1u << PlayerStates.Native.KnownSeeksGround : 0);
        s->Values[(int)PlayerStateSource.Actor] = flags;
        return PlayerStates.Native.Ok;
    }
}
