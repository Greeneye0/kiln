// SPDX-License-Identifier: MIT
// Kiln.Rules in the capability registry (Kiln.Capabilities; docs/kiln/services/caps.md). Reported at the service's
// start (RulesStartup, the first service tick, on both sides). kiln.rules has only the core's row; its sigdb features
// are lowered when the table is missing. Nothing in Kiln.Rules throws for a missing table (a rule set is kept and
// applied where the hooks are), so it has no row of its own.
namespace Kiln;

internal static unsafe class RulesCaps
{
    /// <summary>kiln.rules' table is here (the core's row).</summary>
    public const string Service = RulesNative.Service;

    /// <summary>The sigdb features kiln.rules serves.</summary>
    public static readonly string[] Features =
    [
        "rules.consume", "rules.consume_buff", "rules.costs", "rules.craft", "rules.cursor", "rules.dig", "rules.flight",
        "rules.fly", "rules.glide", "rules.glide_steer", "rules.glide_stick", "rules.glide_view", "rules.noclip",
        "rules.shroud", "rules.storage", "rules.zone",
        "rules.player_compass", "rules.player_nameplate", "rules.player_near", "rules.player_near_extra",
        "rules.no_glider", "rules.fall_speed",  // since 0.2.0-dev.32.12
        "rules.active_altar_placement", "rules.active_altar_removal",
        "rules.tool_radius", "rules.mine_any",  // since 0.2.0-dev.32.16
        "rules.landing",  // since 0.2.0-dev.32.17
        "rules.air_jumps", "rules.updrafts", "rules.landing_roll", "rules.glide_turn", "rules.glide_dive",  // since 1.0
    ];

    internal static readonly ServiceCapRows Rows = new(Service, Report);

    // Teleport and combat health readiness follow the hosted world, not their fixed sigdb rows: no capability change
    // event announces every live status change. Refresh only this composed row, about once a second.
    private static readonly ServiceCapRows ProtectedTeleportRows =
        new(Service, () => ReportProtectedTeleport(RulesNative.Hooks), everySteps: 25, refreshOnlyWithService: true);

    private static void Report()
    {
        if (RulesNative.T == null) ServiceCaps.LowerFeatures(Service, Features);
        ReportSkillCost();
        AirRuntime.Report(OnDedicatedServer());
        // rule zones and altar classes (since 0.2.0-dev.32.16): their rows from their inputs; their runtime reports again
        // about once a second
        RuleZoneRuntime.Report();
        AltarClassRuntime.Report();
        var hooks = RulesNative.Hooks;
        ReportAltarHook(hooks, RulesNative.HookActiveAltarPlacement, "rules.active_altar_placement");
        ReportAltarHook(hooks, RulesNative.HookActiveAltarRemoval, "rules.active_altar_removal");
        if (RulesNative.T != null)
            foreach (var id in ToolTuningOff(hooks))
                ServiceCaps.LowerOff(id, CapabilityReason.Faulted,
                    "kiln.rules did not install the hook: this build's impact layout or kiln.types' names did not read as expected (the status detail says which)");
        var (viewState, viewReason, viewDetail) = ViewRangesRow(hooks, RulesNative.T != null, OnDedicatedServer());
        ServiceCaps.Report("rules.view_ranges", viewState, viewReason, viewDetail);
        ProtectedTeleportRows.Ensure();
    }

    /// <summary>The row rules.view_ranges. The view-range hooks are the local viewer's HUD, so a dedicated server never has
    /// them (view_ranges.cpp installs nothing there): wrong-side, not a symbol this game build lacks (since
    /// 0.2.0-dev.32.18). A server's rules still reach its players' Kiln clients.</summary>
    internal static (CapabilityState State, CapabilityReason Reason, string Detail) ViewRangesRow(uint hooks, bool table, bool dedicatedServer)
    {
        if (dedicatedServer)
            return (CapabilityState.Unavailable, CapabilityReason.WrongSide,
                "player view distances are a game client's display hooks; a dedicated server sends the rules to its players' Kiln clients");
        if (ViewRangesAvailable(hooks)) return (CapabilityState.Available, CapabilityReason.None, ViewRangesDetail(hooks));
        return (CapabilityState.Unavailable, table ? CapabilityReason.SymbolMissing : CapabilityReason.ServiceOlder, ViewRangesDetail(hooks));
    }

    // Only a kiln.client that says so makes this a dedicated server: without kiln.client the side is not known, and the
    // row keeps what the hooks say.
    private static bool OnDedicatedServer()
    {
        try { return Client.Available && Client.IsDedicatedServer; }
        catch (Exception e) when (e is FileNotFoundException or TypeLoadException or InvalidOperationException) { return false; }
    }

    // ProtectedTeleport (since 0.2.0-dev.32.17): kiln.rules' landing read and its NoGlider and FallSpeed hooks, Kiln.Combat's
    // falls (NoFallDamage), the game's teleport and the grounded state. Whatever is missing is named.
    private static void ReportProtectedTeleport(uint hooks)
    {
        var missing = ProtectedTeleportMissing(RulesNative.L != null, hooks, SafeTeleport(), SafeFalls(), SafeStates());
        if (missing is null) ServiceCaps.Report(ProtectedTeleport.Capability, CapabilityState.Available);
        else
            ServiceCaps.Report(ProtectedTeleport.Capability, CapabilityState.Unavailable,
                RulesNative.L == null ? CapabilityReason.ServiceOlder : CapabilityReason.SymbolMissing, missing);
    }

    /// <summary>What ProtectedTeleport lacks here, in words; null when nothing.</summary>
    internal static string? ProtectedTeleportMissing(bool table, uint hooks, bool teleport, bool falls, bool states)
    {
        var parts = new List<string>();
        if (!table) parts.Add("kiln.rules has no landing read (older than 0.2.0-dev.32.17)");
        else if ((hooks & RulesNative.HookLanding) == 0) parts.Add("the landing read is off on this build (rules.landing; kiln.rules' status says why)");
        if ((hooks & RulesNative.HookNoGlider) == 0) parts.Add("the NoGlider hook is off (rules.no_glider)");
        if ((hooks & RulesNative.HookFallSpeed) == 0) parts.Add("the fall-speed hook is off (rules.fall_speed)");
        if (!falls) parts.Add("Kiln.Combat does not see falls (combat.falls: NoFallDamage would do nothing)");
        if (!teleport) parts.Add("the game's teleport is off (world.teleport)");
        if (!states) parts.Add("the grounded state cannot be read (kiln.playerstate)");
        return parts.Count == 0 ? null : "protected teleport: " + string.Join("; ", parts);
    }

    private static bool SafeTeleport()
    {
        try { return Teleport.Available; }
        catch (Exception e) when (e is FileNotFoundException or TypeLoadException or InvalidOperationException) { return false; }
    }

    private static bool SafeFalls()
    {
        // Available reads Status too: use one native snapshot for both prerequisites.
        try { return Combat.Status is { Health: true, Falls: true }; }
        catch (Exception e) when (e is FileNotFoundException or TypeLoadException or InvalidOperationException) { return false; }
    }

    private static bool SafeStates()
    {
        try { return PlayerStates.Available; }
        catch (Exception e) when (e is FileNotFoundException or TypeLoadException or InvalidOperationException) { return false; }
    }

    private static void ReportAltarHook(uint hooks, uint bit, string id)
    {
        if (RulesNative.T != null && (hooks & bit) == 0)
            ServiceCaps.LowerOff(id, CapabilityReason.Faulted,
                "the native rules hook or its item layout is unavailable");
    }

    /// <summary>The tool tuning rows whose hook is not installed (since 0.2.0-dev.32.16): sigdb may resolve them while the
    /// install refuses (another impact layout, a kiln.types name missing, rules.dig off for mine-any).</summary>
    internal static string[] ToolTuningOff(uint hooks)
    {
        var off = new List<string>(2);
        if ((hooks & RulesNative.HookToolRadius) == 0) off.Add(Rules.ToolRadiusCapability);
        if ((hooks & RulesNative.HookMineAny) == 0) off.Add(Rules.MineAnyMaterialCapability);
        return off.ToArray();
    }

    internal static bool ViewRangesAvailable(uint hooks) =>
        (hooks & (RulesNative.HookPlayerCompass | RulesNative.HookPlayerNameplate)) != 0;

    internal static string ViewRangesDetail(uint hooks)
    {
        string State(uint bit) => (hooks & bit) != 0 ? "on" : "OFF";
        return $"player view distances: compass {State(RulesNative.HookPlayerCompass)}, nameplate {State(RulesNative.HookPlayerNameplate)}, " +
               $"near primary {State(RulesNative.HookPlayerNear)}, near additional {State(RulesNative.HookPlayerNearExtra)}";
    }

    // PlayerRules.SkillCost (mod API 0.2.30): kiln.skills' cost members and its shadow hooks (PointsSpent among them).
    // Level 2 is a game client with the skill screen's hook too.
    private static void ReportSkillCost()
    {
        var t = RulesSkillCost.T;
        var level = t == null ? 0u : t->ShadowOn();
        if (t == null)
        {
            ServiceCaps.Report(RulesSkillCost.Capability, CapabilityState.Unavailable, CapabilityReason.ServiceOlder,
                "kiln.skills has no skill cost members (older than 0.2.0-dev.31.33, or not loaded)");
            ServiceCaps.Report(RulesSkillCost.ClientCapability, CapabilityState.Unavailable, CapabilityReason.ServiceOlder,
                "kiln.skills has no skill cost members (older than 0.2.0-dev.31.33, or not loaded)");
            return;
        }
        if (level == 0)
        {
            ServiceCaps.Report(RulesSkillCost.Capability, CapabilityState.Unavailable, CapabilityReason.SymbolMissing,
                "kiln.skills' PointsSpent, Reachable and NodeSet hooks are off on this build (feature skills.shadow)");
            ServiceCaps.Report(RulesSkillCost.ClientCapability, CapabilityState.Unavailable, CapabilityReason.SymbolMissing,
                "kiln.skills' hooks are off on this build (feature skills.shadow)");
            return;
        }
        ServiceCaps.Report(RulesSkillCost.Capability, CapabilityState.Available);
        if (level >= 2) ServiceCaps.Report(RulesSkillCost.ClientCapability, CapabilityState.Available);
        else
            ServiceCaps.Report(RulesSkillCost.ClientCapability, CapabilityState.Unavailable, CapabilityReason.NeedsKilnClient,
                "a player's own game counts the factor only with Kiln 0.2.0-dev.31.33 or later and its skill screen hook; a game without Kiln may show \"not enough points\"");
    }
}
