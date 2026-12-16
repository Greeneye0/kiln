// SPDX-License-Identifier: MIT
using Xunit;
namespace Kiln.Blocks.Tests;

[Collection("tool-publish-diagnostics")]
public sealed class ToolPublishDiagnosticsTests : IDisposable
{
    private const string ModId = "tool-publish-diag-test";
    private readonly List<string> _problems = [];

    public void Dispose()
    {
        ToolFamilyRuntime.Forget(ModId);
        ToolFamilyRuntime.TestDefine = null;
        ToolFamilyRuntime.TestRemove = null;
        ToolFamilyRuntime.TestCapability = null;
        ToolFamilyRuntime.TestItemId = null;
    }

    private static (ModBlocks Mod, Guid Identity, BuildingToolBlock Block, BlockHandle<TerrainBrushBlock>[] Brushes, ToolActionPlan Actions)
        MakeTool(bool withAdd)
    {
        var mod = new ModBlocks(ModId, 42) { ManifestClients = "mod" };
        var identity = BlockIds.Derive(ModId, "item", "rubble-tool");
        var brushGuid = BlockIds.Derive(ModId, "item", "small");
        var brush = new BlockHandle<TerrainBrushBlock>(ModId, "small", brushGuid, $"{ModId}.small", new TerrainBrushBlock { Name = "Small", Radius = 1.5 });
        var remove = new TerrainToolAction { Mode = TerrainToolMode.Remove, RemoveMaterials = [8], TerrainOnly = true };
        var primary = withAdd ? new TerrainToolAction { Mode = TerrainToolMode.Add, TerrainOnly = true } : remove;
        var block = new BuildingToolBlock
        {
            Name = "Rubble Tool",
            Description = "Clears rubble.",
            Brushes = ["small"],
            Primary = primary,
            Secondary = remove,
        };
        var actions = new ToolActionPlan(
            BlockIds.Derive(ModId, "program", "primary"),
            BlockIds.Derive(ModId, "program", "secondary"),
            BlockIds.Derive(ModId, "sequence", "primary"),
            BlockIds.Derive(ModId, "sequence", "secondary"),
            primary.Mode,
            remove.Mode);
        return (mod, identity, block, [brush], actions);
    }

    private static Func<string, Capability> Map(params Capability[] rows)
    {
        var dict = rows.ToDictionary(r => r.Name, StringComparer.Ordinal);
        return name => dict.TryGetValue(name, out var c)
            ? c
            : new Capability(name, CapabilityState.Unavailable, CapabilityReason.Unknown, "no capability of this name is registered", "");
    }

    private static Capability Ok(string name) => new(name, CapabilityState.Available, CapabilityReason.None, "", "test");
    private static Capability Off(string name, CapabilityReason reason, string text) => new(name, CapabilityState.Unavailable, reason, text, "test");

    [Fact]
    public void Healthy_client_publish_records_handle_and_reports_no_problem()
    {
        var (mod, id, block, brushes, actions) = MakeTool(withAdd: false);
        ulong definedOwner = 0;
        ulong removedHandle = 0;
        ToolFamilyRuntime.TestDefine = (owner, _) => { definedOwner = owner; return (0, 77); };
        ToolFamilyRuntime.TestRemove = (_, handle) => removedHandle = handle;
        ToolFamilyRuntime.TestCapability = Map(
            Ok("kiln.tools"),
            Ok("build.filtered_terrain"),
            Ok("tools.build_area"),
            Ok("tools.material_picker"),
            Ok("tools.preview"),
            Ok("tools.brush_families"),
            Ok("tools.identity"));

        ToolFamilyRuntime.Publish(mod, "rubble-tool", id, null, block, brushes, [], actions, _problems.Add);

        Assert.Equal(42ul, definedOwner);
        Assert.Empty(_problems);
        ToolFamilyRuntime.Forget(ModId);
        Assert.Equal(77ul, removedHandle);
    }

    [Fact]
    public void Healthy_server_publish_ignores_wrong_side_client_presentation_rows()
    {
        var (mod, id, block, brushes, actions) = MakeTool(withAdd: false);
        ToolFamilyRuntime.TestDefine = (_, _) => (0, 88);
        ToolFamilyRuntime.TestRemove = (_, _) => { };
        ToolFamilyRuntime.TestCapability = Map(
            Ok("kiln.tools"),
            Ok("build.filtered_terrain"),
            Ok("tools.build_area"),
            Off("tools.material_picker", CapabilityReason.WrongSide, "tool presentation is client-only"),
            Off("tools.preview", CapabilityReason.WrongSide, "tool presentation is client-only"),
            Off("tools.brush_families", CapabilityReason.WrongSide, "tool presentation is client-only"),
            Off("tools.identity", CapabilityReason.WrongSide, "tool presentation is client-only"));

        ToolFamilyRuntime.Publish(mod, "rubble-tool", id, null, block, brushes, [], actions, _problems.Add);

        Assert.Empty(_problems);
    }

    [Fact]
    public void Unqualified_build_reports_qualification_reason_instead_of_generic_refusal()
    {
        var (mod, id, block, brushes, actions) = MakeTool(withAdd: false);
        ToolFamilyRuntime.TestDefine = (_, _) => (3, 0);
        ToolFamilyRuntime.TestCapability = Map(
            Ok("kiln.tools"),
            Off("build.filtered_terrain", CapabilityReason.Policy, "this game build is not qualified for build.filtered_terrain"),
            Ok("tools.build_area"));

        ToolFamilyRuntime.Publish(mod, "rubble-tool", id, null, block, brushes, [], actions, _problems.Add);

        var msg = Assert.Single(_problems);
        Assert.Contains("not qualified", msg, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("build.filtered_terrain", msg, StringComparison.Ordinal);
        Assert.Contains("error 3", msg, StringComparison.Ordinal);
    }

    [Fact]
    public void Hooks_disabled_by_policy_reports_build_policy()
    {
        var (mod, id, block, brushes, actions) = MakeTool(withAdd: false);
        ToolFamilyRuntime.TestDefine = (_, _) => (3, 0);
        ToolFamilyRuntime.TestCapability = Map(
            Ok("kiln.tools"),
            Off("build.filtered_terrain", CapabilityReason.Policy, "terrain removal requires a verified executable with game hooks enabled"),
            Ok("tools.build_area"));

        ToolFamilyRuntime.Publish(mod, "rubble-tool", id, null, block, brushes, [], actions, _problems.Add);

        var msg = Assert.Single(_problems);
        Assert.Contains("disabled by build policy", msg, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("verified executable", msg, StringComparison.Ordinal);
    }

    [Fact]
    public void Foreign_hook_conflict_names_conflicting_module()
    {
        var (mod, id, block, brushes, actions) = MakeTool(withAdd: false);
        ToolFamilyRuntime.TestDefine = (_, _) => (3, 0);
        ToolFamilyRuntime.TestCapability = Map(
            Ok("kiln.tools"),
            Off("build.filtered_terrain", CapabilityReason.Conflict, "symbol tools/TerrainCarveKernel: changed by other.dll (hooked or patched by someone else)"),
            Ok("tools.build_area"));

        ToolFamilyRuntime.Publish(mod, "rubble-tool", id, null, block, brushes, [], actions, _problems.Add);

        var msg = Assert.Single(_problems);
        Assert.Contains("another mod conflicts", msg, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("other.dll", msg, StringComparison.Ordinal);
    }

    [Fact]
    public void Refused_or_faulted_hook_reports_refused_route()
    {
        var (mod, id, block, brushes, actions) = MakeTool(withAdd: false);
        ToolFamilyRuntime.TestDefine = (_, _) => (3, 0);
        ToolFamilyRuntime.TestCapability = Map(
            Ok("kiln.tools"),
            Off("build.filtered_terrain", CapabilityReason.Faulted, "could not install all terrain removal hooks"),
            Ok("tools.build_area"));

        ToolFamilyRuntime.Publish(mod, "rubble-tool", id, null, block, brushes, [], actions, _problems.Add);

        var msg = Assert.Single(_problems);
        Assert.Contains("refused or faulted", msg, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("build.filtered_terrain", msg, StringComparison.Ordinal);
    }

    [Fact]
    public void Missing_symbols_on_add_tool_report_symbol_and_layout_failure()
    {
        var (mod, id, block, brushes, actions) = MakeTool(withAdd: true);
        var entries = new ToolMaterialPoolEntry[] { new("Build_TerrainMaterial_T1_Rubble", 8, 16) };
        ToolFamilyRuntime.TestItemId = _ => 1257792166u;
        ToolFamilyRuntime.TestDefine = (_, _) => (3, 0);
        ToolFamilyRuntime.TestCapability = Map(
            Ok("kiln.tools"),
            Ok("build.filtered_terrain"),
            Off("build.paid_terrain", CapabilityReason.SymbolMissing, "terrain payment code cannot be qualified"),
            Ok("tools.material_lookup"),
            Ok("tools.history"),
            Ok("tools.build_area"));

        ToolFamilyRuntime.Publish(mod, "stone-tool", id, BlockIds.Derive(ModId, "toolmaterialpool", "rubble"), block, brushes, entries, actions, _problems.Add);

        var msg = Assert.Single(_problems);
        Assert.Contains("symbols or code layouts did not qualify", msg, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("build.paid_terrain", msg, StringComparison.Ordinal);
    }

    [Fact]
    public void Missing_tools_service_reports_service_unavailable()
    {
        var (mod, id, block, brushes, actions) = MakeTool(withAdd: false);
        ToolFamilyRuntime.TestDefine = (_, _) => (3, 0);
        ToolFamilyRuntime.TestCapability = Map(
            Off("kiln.tools", CapabilityReason.ServiceMissing, "kiln-tools.dll is not loaded"));

        ToolFamilyRuntime.Publish(mod, "rubble-tool", id, null, block, brushes, [], actions, _problems.Add);

        var msg = Assert.Single(_problems);
        Assert.Contains("service is unavailable", msg, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("kiln.tools", msg, StringComparison.Ordinal);
    }

    [Fact]
    public void Tools_service_disabled_by_policy_or_faulted_reports_service_reason()
    {
        var (mod, id, block, brushes, actions) = MakeTool(withAdd: false);
        ToolFamilyRuntime.TestDefine = (_, _) => (3, 0);
        ToolFamilyRuntime.TestCapability = Map(
            Off("kiln.tools", CapabilityReason.Policy, "disabled by kiln.json"));

        ToolFamilyRuntime.Publish(mod, "rubble-tool", id, null, block, brushes, [], actions, _problems.Add);

        var policyMsg = Assert.Single(_problems);
        Assert.Contains("disabled by policy", policyMsg, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("kiln.tools", policyMsg, StringComparison.Ordinal);

        _problems.Clear();
        ToolFamilyRuntime.TestCapability = Map(
            Off("kiln.tools", CapabilityReason.Faulted, "service init failed"));

        ToolFamilyRuntime.Publish(mod, "rubble-tool", id, null, block, brushes, [], actions, _problems.Add);

        var faultedMsg = Assert.Single(_problems);
        Assert.Contains("refused or faulted", faultedMsg, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("kiln.tools", faultedMsg, StringComparison.Ordinal);
    }

    [Fact]
    public void Invalid_argument_and_revoked_owner_report_distinct_errors()
    {
        var (mod, id, block, brushes, actions) = MakeTool(withAdd: false);
        ToolFamilyRuntime.TestDefine = (_, _) => (1, 0);
        ToolFamilyRuntime.Publish(mod, "rubble-tool", id, null, block, brushes, [], actions, _problems.Add);
        Assert.Contains("invalid argument", Assert.Single(_problems), StringComparison.OrdinalIgnoreCase);

        _problems.Clear();
        ToolFamilyRuntime.TestDefine = (_, _) => (6, 0);
        ToolFamilyRuntime.Publish(mod, "rubble-tool", id, null, block, brushes, [], actions, _problems.Add);
        Assert.Contains("no longer active", Assert.Single(_problems), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Client_presentation_unavailable_after_actions_bind_warns_about_vanilla_overgrowth()
    {
        var (mod, id, block, brushes, actions) = MakeTool(withAdd: false);
        ulong removedHandle = 0;
        ToolFamilyRuntime.TestDefine = (_, _) => (0, 99);
        ToolFamilyRuntime.TestRemove = (_, h) => removedHandle = h;
        ToolFamilyRuntime.TestCapability = Map(
            Ok("kiln.tools"),
            Ok("build.filtered_terrain"),
            Ok("tools.build_area"),
            Off("tools.material_picker", CapabilityReason.Policy, "this game build is not qualified for tools.presentation"),
            Off("tools.preview", CapabilityReason.Policy, "this game build is not qualified for tools.presentation"),
            Off("tools.brush_families", CapabilityReason.Policy, "this game build is not qualified for tools.presentation"),
            Off("tools.identity", CapabilityReason.Policy, "this game build is not qualified for tools.presentation"));

        ToolFamilyRuntime.Publish(mod, "rubble-tool", id, null, block, brushes, [], actions, _problems.Add);

        var msg = Assert.Single(_problems);
        Assert.Contains("tool actions were bound", msg, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("not qualified for client tool presentation", msg, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("vanilla Overgrowth", msg, StringComparison.Ordinal);
        // Handle was still registered and cleans up on Forget.
        ToolFamilyRuntime.Forget(ModId);
        Assert.Equal(99ul, removedHandle);
    }
}
