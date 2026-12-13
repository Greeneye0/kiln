// SPDX-License-Identifier: MIT
// The villager graph's members of PlayerAnimStates (villager combat's contract): the table's appended functions, and an older table
// (no villager functions) that answers Off, the zero hash and false.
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

    private static void WithTable(uint size, Action check)
    {
        var field = typeof(PlayerAnimStates).GetField("_table", BindingFlags.Static | BindingFlags.NonPublic)!;
        var table = (byte*)NativeMemory.AllocZeroed(128);
        hashPtr = (byte*)NativeMemory.Alloc((nuint)Hash.Length);
        Hash.CopyTo(new Span<byte>(hashPtr, Hash.Length));
        *(uint*)table = size; *(uint*)(table + 4) = 1;
        var fns = (nint*)(table + 8);
        fns[12] = (nint)(delegate* unmanaged[Cdecl]<int>)&VState;
        fns[13] = (nint)(delegate* unmanaged[Cdecl]<Str>)&VHash;
        fns[14] = (nint)(delegate* unmanaged[Cdecl]<uint, int>)&VEnters;
        field.SetValue(null, Pointer.Box(table, field.FieldType));
        try { check(); }
        finally
        {
            field.SetValue(null, Pointer.Box(null, field.FieldType));
            NativeMemory.Free(table);
            NativeMemory.Free(hashPtr);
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
        Assert.Equal(8 + 20 * sizeof(nint), sizeof(PlayerAnimNative.Table));  // kiln_playeranim.h: the header and 20 functions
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
