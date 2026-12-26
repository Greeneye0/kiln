// SPDX-License-Identifier: MIT
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Kiln.TestKit;
using Xunit;

namespace Kiln.Contract.Tests;

public sealed unsafe class VfxCullingTests : FakeTableTest
{
    private static int _writes;
    private static readonly VfxId Effect = VfxId.Of("826ea0d6-2181-4fea-8aba-3491cd40c39d");

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Get(ulong owner, Guid* id, VfxNative.CullingInfo* info)
    {
        if (*id != Effect.Guid || info->Size != 44 || owner != 31) return -1;
        info->Game = new(2, 4);
        info->Shown = new(6, 7);
        info->Held = 1;
        info->Wanted = new(8, 9);
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Set(ulong owner, Guid* id, float min, float max)
    {
        ++_writes;
        return owner == 31 && *id == Effect.Guid && min == 8 && max == 9 ? 0 : -1;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Clear(ulong owner, Guid* id) => owner == 31 && *id == Effect.Guid ? 0 : -1;

    [Fact]
    public void DrawDistanceUsesTheCallingOwnerAndChecksTheTableTail()
    {
        Assert.Equal(192, sizeof(VfxNative.CullingTable));
        Assert.Equal(168, (int)Marshal.OffsetOf<VfxNative.CullingTable>(nameof(VfxNative.CullingTable.ReadDistance)));
        Assert.Equal(44, sizeof(VfxNative.CullingInfo));
        var table = Alloc<VfxNative.CullingTable>();
        table->ReadDistance = &Get;
        table->SetDistance = &Set;
        table->ClearDistance = &Clear;
        Swap(typeof(VfxNative), "_table", Box((VfxNative.Table*)table));
        var previous = HostAccess.Current;
        var mod = HostAccess.CreateContext(new ModInfo("test.fx", "Test", "1.0.0", "/mods/test.fx"), 31, ".");
        HostAccess.Current = mod;
        try
        {
            _writes = 0;
            table->Usage.Read.Move.Budget.V1.Header.Size = 168;
            Assert.Null(Vfx.DrawDistance(Effect));
            Assert.False(Vfx.SetDrawDistance(Effect, 8, 9));
            Assert.False(Vfx.ClearDrawDistance(Effect));
            table->Usage.Read.Move.Budget.V1.Header.Size = 192;
            Assert.False(Vfx.SetDrawDistance(Effect, float.NaN, 9));
            Assert.False(Vfx.SetDrawDistance(Effect, 11, 9));
            Assert.True(Vfx.SetDrawDistance(Effect, 8, 9));
            var info = Vfx.DrawDistance(Effect)!.Value;
            Assert.Equal(new VfxDistance(2, 4), info.Game);
            Assert.Equal(new VfxDistance(6, 7), info.Shown);
            Assert.Equal(new VfxDistance(8, 9), info.Wanted);
            Assert.Null(info.OwnHold);
            Assert.True(Vfx.ClearDrawDistance(Effect));
            mod.Retire();
            Assert.False(Vfx.SetDrawDistance(Effect, 8, 9));
            Assert.Equal(1, _writes);
        }
        finally { HostAccess.Current = previous; mod.Retire(); }
    }
}
