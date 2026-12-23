// SPDX-License-Identifier: MIT
using System.Runtime.InteropServices;
using Xunit;

namespace Kiln.Contract.Tests;

/// <summary>Vfx.Usage (since 0.2.0-dev.33.28) by the contract: the member sits at 160 in kiln.vfx's table, an older table
/// and every refusal read as null, and the three pools come across as they were read.</summary>
public sealed unsafe class VfxUsageContractTests : FakeTableTest
{
    private static int _answer;

    [System.Runtime.InteropServices.UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    private static int Fake(VfxNative.Pools* p)
    {
        if (_answer != 0 || p->Size != sizeof(VfxNative.Pools)) return _answer;
        (p->Effects, p->EffectsMax, p->EffectsPeak) = (3, 8192, 40);
        (p->Instances, p->InstancesMax, p->InstancesPeak) = (5, 8192, 50);
        (p->Simulating, p->SimulatingMax, p->SimulatingPeak) = (7, 1024, 60);
        return 0;
    }

    [Fact]
    public void Usage_is_appended_after_the_reads()
    {
        Assert.Equal(160, (int)Marshal.OffsetOf<VfxNative.UsageTable>(nameof(VfxNative.UsageTable.GetUsage)));
        Assert.Equal(168, sizeof(VfxNative.UsageTable));
        Assert.Equal(40, sizeof(VfxNative.Pools));
    }

    [Fact]
    public void An_older_table_or_a_refusal_reads_as_nothing_and_a_snapshot_reads_as_three_pools()
    {
        var table = Alloc<VfxNative.UsageTable>();
        table->GetUsage = &Fake;
        Swap(typeof(VfxNative), "_table", Box((VfxNative.Table*)table));
        foreach (var size in new uint[] { 144, 160, 167 })
        {
            table->Read.Move.Budget.V1.Header.Size = size;
            Assert.Null(Vfx.Usage);
        }
        table->Read.Move.Budget.V1.Header.Size = 168;
        _answer = VfxNative.Unavailable;
        Assert.Null(Vfx.Usage);
        _answer = VfxNative.Ok;
        var use = Vfx.Usage!.Value;
        Assert.Equal(new VfxPoolUse(3, 8192, 40), use.Effects);
        Assert.Equal(new VfxPoolUse(5, 8192, 50), use.Instances);
        Assert.Equal(new VfxPoolUse(7, 1024, 60), use.Simulating);
        table->GetUsage = null;
        Assert.Null(Vfx.Usage);
    }
}
