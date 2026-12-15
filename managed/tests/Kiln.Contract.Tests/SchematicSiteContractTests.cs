// SPDX-License-Identifier: MIT
using Xunit;

namespace Kiln.Contract.Tests;

public sealed class SchematicSiteContractTests : ContractTest
{
    [Fact]
    public void Snapshot_planning_is_pure_and_live_operations_require_the_server_tick()
    {
        var s = new Schematic(1, 1, 1, [Voxel.Of(129, 0)]);
        var opts = new SchematicSiteOptions();
        var grid = new VoxelGrid(.5, default, 80, 80, 16, 6);
        var plan = SchematicSitePlan.Create(s, new(1, 1, 1), opts, grid, 64, _ => Voxel.Air);
        Assert.True(plan.Ok, plan.Reason);
        Assert.Equal(SiteCellKind.Structure, Assert.Single(plan.Writes).Kind);
        AssertUnavailable("kiln.build", () => Build.PlanSite(s, default, opts));
        AssertUnavailable("kiln.build", () => Build.ApplySite(plan));
        foreach (var m in new[]
        {
            Method(typeof(Build), "PlanSite", typeof(Schematic), typeof(CellPos), typeof(SchematicSiteOptions)),
            Method(typeof(Build), "ApplySite", typeof(SchematicSitePlan)),
        })
        {
            AssertHas<TickThreadOnlyAttribute>(m);
            AssertHas<ServerOnlyAttribute>(m);
            AssertRequires(m, "kiln.build");
        }
        AssertHas<AnyThreadAttribute>(Method(typeof(SchematicSitePlan), "Create", typeof(Schematic), typeof(CellPos),
            typeof(SchematicSiteOptions), typeof(VoxelGrid), typeof(int), typeof(Func<CellPos, Voxel?>)));
        foreach (var kind in Enum.GetValues<SiteCellKind>())
            Assert.False(string.IsNullOrWhiteSpace(SiteCellKinds.DisplayName(kind)));
        Assert.False(string.IsNullOrWhiteSpace(SiteCellKinds.DisplayName((SiteCellKind)123)));
        Assert.Equal(1, Schematic.FormatVersion);
        Assert.Equal(PasteMode.Replace, new PasteOptions().Mode);
        Assert.False(new PasteOptions().ClearProps);
    }
}
