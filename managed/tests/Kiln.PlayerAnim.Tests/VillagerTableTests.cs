// SPDX-License-Identifier: MIT
// The villager graph's members of PlayerAnimStates (villager combat's contract): the table's appended functions, and an older table
// (no villager functions) that answers Off, the zero hash and false. And any graph's graph_info and graph_enters (33.33).
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Kiln;
using Xunit;

namespace Kiln.PlayerAnimTests;

public sealed unsafe class VillagerTableTests
{
    private static int state;
    private static readonly byte[] Hash = "879f3c947c7cb635\0"u8.ToArray();
    private static byte* hashPtr;
    [StructLayout(LayoutKind.Sequential)]
    private struct Str { public byte* Ptr; public nuint Len; }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int VState() => state;
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static Str VHash() => new() { Ptr = hashPtr, Len = 16 };
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int VEnters(uint id) => id == 0x4fc657a1u ? 1 : 0;

    private static uint graphSource;
    private static readonly byte[] Mod = "othermod\0"u8.ToArray();
    private static byte* modPtr;
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int GInfo(byte* guid, PlayerAnimNative.GraphInfo* info)
    {
        if (guid[0] == 0x11) return PlayerAnimNative.NotFound;
        info->Source = graphSource;
        info->Mod = new NativeStr { Ptr = modPtr, Len = graphSource == 2 ? (nuint)8 : 0 };
        info->Hash = new NativeStr { Ptr = hashPtr, Len = 16 };
        return PlayerAnimNative.Ok;
    }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int GEnters(byte* guid, uint id, uint* enters)
    {
        *enters = guid[3] == 0x40 && id == 7 ? 1u : 0u;  // the villager graph's first group is 402df515
        return id == 9 ? 3 : PlayerAnimNative.Ok;  // 9: as for a graph whose bytes do not decode
    }

    private static void WithTable(uint size, Action check)
    {
        var field = typeof(PlayerAnimStates).GetField("_table", BindingFlags.Static | BindingFlags.NonPublic)!;
        var table = (byte*)NativeMemory.AllocZeroed(256);
        modPtr = (byte*)NativeMemory.Alloc((nuint)Mod.Length);
        Mod.CopyTo(new Span<byte>(modPtr, Mod.Length));
        hashPtr = (byte*)NativeMemory.Alloc((nuint)Hash.Length);
        Hash.CopyTo(new Span<byte>(hashPtr, Hash.Length));
        *(uint*)table = size; *(uint*)(table + 4) = 1;
        var fns = (nint*)(table + 8);
        fns[12] = (nint)(delegate* unmanaged[Cdecl]<int>)&VState;
        fns[13] = (nint)(delegate* unmanaged[Cdecl]<Str>)&VHash;
        fns[14] = (nint)(delegate* unmanaged[Cdecl]<uint, int>)&VEnters;
        fns[23] = (nint)(delegate* unmanaged[Cdecl]<byte*, PlayerAnimNative.GraphInfo*, int>)&GInfo;
        fns[24] = (nint)(delegate* unmanaged[Cdecl]<byte*, uint, uint*, int>)&GEnters;
        field.SetValue(null, Pointer.Box(table, field.FieldType));
        try { check(); }
        finally
        {
            field.SetValue(null, Pointer.Box(null, field.FieldType));
            NativeMemory.Free(table);
            NativeMemory.Free(hashPtr);
            NativeMemory.Free(modPtr);
        }
    }

    [Fact]
    public void RuntimeTargetIncludesThePlayerIncarnation()
    {
        Assert.Equal(32, sizeof(PlayerAnimNative.Target));
        var target = new PlayerAnimNative.Target(16, 1, 40, 399, 100);
        Assert.NotEqual(target, target with { PlayerSession = 101 });
    }

    [Fact]
    public void TheExtendedTablePreservesTheVillagerStateOffset()
    {
        Assert.Equal(8 + 25 * sizeof(nint), sizeof(PlayerAnimNative.Table));  // kiln_playeranim.h: the header and 25 functions
        Assert.Equal((160, 40), (sizeof(PlayerAnimNative.State), sizeof(PlayerAnimNative.GraphInfo)));
        PlayerAnimNative.Table x = default;
        Assert.Equal(8 + 12 * sizeof(nint), (int)((byte*)&x.VillagerState - (byte*)&x));
    }

    [Fact]
    public void TableSizesSayWhatIsThere()
    {
        var t = (PlayerAnimNative.Table*)NativeMemory.AllocZeroed(128);
        try
        {
            foreach (var (size, at, villager) in new[] { (88u, false, false), (104u, true, false), (128u, true, true) })
            {
                *(uint*)t = size;  // KilnServiceHeader.size
                Assert.Equal((at, villager), (PlayerAnimNative.HasAt(t), PlayerAnimNative.HasVillager(t)));
            }
        }
        finally { NativeMemory.Free(t); }
    }

    [Fact]
    public void VillagerMembersReadTheTable()
    {
        state = 3;
        WithTable(128, () =>
        {
            Assert.Equal(PlayerAnimGraphState.Merged, PlayerAnimStates.VillagerGraph);
            Assert.Equal("879f3c947c7cb635", PlayerAnimStates.VillagerGraphHash);
            Assert.True(PlayerAnimStates.VillagerEnters(0x4fc657a1u));
            Assert.False(PlayerAnimStates.VillagerEnters(0x12345678u));
        });
        state = 2;
        WithTable(128, () => Assert.Equal(PlayerAnimGraphState.Untouched, PlayerAnimStates.VillagerGraph));
    }

    [Fact]
    public void AGraphSaysWhoseItIsAndWhatItEnters()
    {
        var villager = new Guid("402df515-5965-4b01-a17b-17d482a91af4");
        var other = new Guid("0d8e1b7a-1111-2222-3333-444455556666");
        WithTable(208, () =>
        {
            graphSource = 1;
            var kiln = PlayerAnimStates.AnimationGraph(villager)!;
            Assert.Equal((villager, AnimationGraphSource.Kiln, "", "879f3c947c7cb635"), (kiln.Graph, kiln.Source, kiln.Mod, kiln.Hash));
            Assert.Equal("Kiln's merged villager graph", kiln.DisplayName);
            Assert.True(kiln.Enters(7));
            Assert.False(kiln.Enters(8));
            Assert.False(kiln.Enters(9));
            Assert.Equal((true, false, null), (PlayerAnimStates.GraphEntersOrUnknown(villager, 7), PlayerAnimStates.GraphEntersOrUnknown(villager, 8),
                PlayerAnimStates.GraphEntersOrUnknown(villager, 9)));
            Assert.Equal("Kiln's merge into othermod's villager graph", (kiln with { Mod = "othermod" }).DisplayName);
            graphSource = 2;
            var mods = PlayerAnimStates.AnimationGraph(other)!;
            Assert.Equal((AnimationGraphSource.Mod, "othermod"), (mods.Source, mods.Mod));
            Assert.Equal($"othermod's animation graph {other:D}", mods.DisplayName);
            Assert.False(mods.Enters(7));
            graphSource = 0;
            Assert.Equal("the game's player graph", PlayerAnimStates.AnimationGraph(new Guid("21319e83-5087-4fff-8795-22997843649e"))!.DisplayName);
            Assert.Null(PlayerAnimStates.AnimationGraph(new Guid("11111111-2222-3333-4444-555555555555")));
        });
        WithTable(200, () =>  // a table without them
        {
            Assert.Null(PlayerAnimStates.AnimationGraph(villager));
            Assert.False(new AnimationGraphInfo(villager, AnimationGraphSource.Game, "", PlayerAnimStates.NoHash).Enters(7));
        });
    }

    [Fact]
    public void AStateAskedForVillagersSaysSo()
    {
        using var state = System.Text.Json.JsonDocument.Parse(PlayerAnimStates.BootDefinitionJson("m", 3, new PlayerAnimState("a", "c", "Parry_FullBody") { Villagers = true }));
        Assert.True(state.RootElement.GetProperty("playerState").GetProperty("villagers").GetBoolean());
        using var plain = System.Text.Json.JsonDocument.Parse(PlayerAnimStates.BootDefinitionJson("m", 3, new PlayerAnimState("a", "c", "Parry_FullBody")));
        Assert.False(plain.RootElement.GetProperty("playerState").TryGetProperty("villagers", out _));
        using var pose = System.Text.Json.JsonDocument.Parse(PlayerAnimStates.PoseJson("m", 3, new PlayerAnimPose("p") { Clip = "c", Villagers = true }));
        Assert.True(pose.RootElement.GetProperty("pose").GetProperty("villagers").GetBoolean());
    }

    [Fact]
    public void AnOlderTableHasNoVillagerGraph()
    {
        state = 3;
        WithTable(104, () =>  // dev.26's table: game_state_ids_at is its last function
        {
            Assert.Equal(PlayerAnimGraphState.Off, PlayerAnimStates.VillagerGraph);
            Assert.Equal(PlayerAnimStates.NoHash, PlayerAnimStates.VillagerGraphHash);
            Assert.False(PlayerAnimStates.VillagerEnters(0x4fc657a1u));
        });
    }
}
