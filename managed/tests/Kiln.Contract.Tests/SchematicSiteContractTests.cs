// SPDX-License-Identifier: MIT
using System.Numerics;
using System.Reflection;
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
        Assert.Throws<ArgumentNullException>(() => SchematicSitePlan.Create(null!, default, opts, grid, 64, _ => Voxel.Air));
        Assert.Throws<ArgumentNullException>(() => SchematicSitePlan.Create(s, default, null!, grid, 64, _ => Voxel.Air));
        Assert.Throws<ArgumentNullException>(() => SchematicSitePlan.Create(s, default, opts, null!, 64, _ => Voxel.Air));
        Assert.Throws<ArgumentNullException>(() => SchematicSitePlan.Create(s, default, opts, grid, 64, null!));
        foreach (var kind in Enum.GetValues<SiteCellKind>())
            Assert.False(string.IsNullOrWhiteSpace(SiteCellKinds.DisplayName(kind)));
        Assert.False(string.IsNullOrWhiteSpace(SiteCellKinds.DisplayName((SiteCellKind)123)));
        Assert.False(string.IsNullOrWhiteSpace(opts.DisplayName));
        Assert.False(string.IsNullOrWhiteSpace(default(SiteCell).DisplayName));
        Assert.False(string.IsNullOrWhiteSpace(new SiteColumn(default, default, 0, Voxel.Of(1)).DisplayName));
        Assert.False(string.IsNullOrWhiteSpace(new SiteColumn(default, default, 1, null).DisplayName));
        Assert.False(string.IsNullOrWhiteSpace(new SiteProp(Guid.NewGuid(), 0, default, Quaternion.Identity, new(default, new(1, 1, 1))).DisplayName));
        Assert.False(string.IsNullOrWhiteSpace(new SiteConflict("Code", "").DisplayName));
        Assert.False(string.IsNullOrWhiteSpace(new SiteConflict("Code", null!).DisplayName));
        Assert.False(string.IsNullOrWhiteSpace(new SchematicSiteResult(null!, null!, 0, null, null!).DisplayName));
        Assert.False(string.IsNullOrWhiteSpace(new SchematicSiteResult([], [], 0, new("Code", "why"), []).DisplayName));
        Assert.False(string.IsNullOrWhiteSpace(plan.DisplayName));
        var blocked = SchematicSitePlan.Create(s, new(-1, 0, 0), opts, grid, 64, _ => Voxel.Air);
        Assert.False(blocked.Ok);
        Assert.False(string.IsNullOrWhiteSpace(blocked.DisplayName));
        Assert.Equal(1, Schematic.FormatVersion);
        Assert.Equal(PasteMode.Replace, new PasteOptions().Mode);
        Assert.False(new PasteOptions().ClearProps);
    }

    [Fact]
    public void Legacy_and_site_call_shapes_remain_unambiguous_single_overloads()
    {
        var s = new Schematic(1, 1, 1, [Voxel.Of(129, 0)]);
        // Natural delegate types remain unambiguous for old and new method groups.
        var pasteInferred = s.Paste;
        var pasteAtInferred = s.PasteAt;
        var planSiteInferred = Build.PlanSite;
        var applySiteInferred = Build.ApplySite;
        var createPlanInferred = SchematicSitePlan.Create;
        Func<WorldPosition, PasteOptions?, Task<PasteResult>> paste = s.Paste;
        Func<CellPos, PasteOptions?, Task<PasteResult>> pasteAt = s.PasteAt;
        Func<string, Schematic, WorldPosition, PasteOptions?, Task<PlaceOnceResult>> placeOnce = Build.PlaceOnce;
        Func<Schematic, CellPos, SchematicSiteOptions, SchematicSitePlan> planSite = Build.PlanSite;
        Func<SchematicSitePlan, SchematicSiteResult> applySite = Build.ApplySite;
        Func<Schematic, CellPos, SchematicSiteOptions, VoxelGrid, int, Func<CellPos, Voxel?>, SchematicSitePlan> createPlan = SchematicSitePlan.Create;
        Assert.NotNull(pasteInferred);
        Assert.NotNull(pasteAtInferred);
        Assert.NotNull(planSiteInferred);
        Assert.NotNull(applySiteInferred);
        Assert.NotNull(createPlanInferred);
        Assert.NotNull(paste);
        Assert.NotNull(pasteAt);
        Assert.NotNull(placeOnce);
        Assert.NotNull(planSite);
        Assert.NotNull(applySite);
        Assert.NotNull(createPlan);
        Assert.Single(typeof(Build).GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly).Where(m => m.Name == nameof(Build.PlanSite)));
        Assert.Single(typeof(Build).GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly).Where(m => m.Name == nameof(Build.ApplySite)));
        Assert.Single(typeof(Schematic).GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly).Where(m => m.Name == nameof(Schematic.Paste)));
        Assert.Single(typeof(Schematic).GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly).Where(m => m.Name == nameof(Schematic.PasteAt)));
    }
}
