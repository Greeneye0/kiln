// SPDX-License-Identifier: MIT
// Kiln.World's sigdb features in the capability registry (docs/kiln/services/caps.md): lowered when kiln.world is not
// loaded, so Capabilities.Why names the missing service and not a feature that resolved for nobody. Reported at
// Kiln.World's first use (World's static constructor), as world.tracked_writes is (WorldCapabilities).
namespace Kiln;

internal static unsafe class WorldRows
{
    /// <summary>kiln.world's table is here (the core's row).</summary>
    public const string Service = WorldNative.Name;

    /// <summary>The sigdb features kiln.world serves.</summary>
    public static readonly string[] Features =
    [
        "world.component_bits", "world.dead_check", "world.entities", "world.find", "world.names", "world.names.events",
        "world.names.singletons", "world.programs", "world.queue", "world.read_other", "world.teleport", "world.write",
        "world.keep_area.cells", "world.keep_area.creatures", "world.keep_area.relevance", "world.relevance_range",
        "world.travel_rules", "world.travel_rules.glide", "world.travel_casts", "world.teleport_wait", "world.resend",
    ];

    internal static readonly ServiceCapRows Rows = new(Service, Report);

    // kiln.world's wrappers remember a miss (the entity table, the tracked writes'): forgotten when the refresh finds it
    static WorldRows()
    {
        ServiceCaps.WhenFound(Service, WorldNative.LookAgain);
        ServiceCaps.WhenFound(Service, WorldWrites.LookAgain);
        ServiceCaps.WhenFound(Service, RelevanceNative.Forget);
        ServiceCaps.WhenFound(Service, TravelNative.Forget);
    }

    private static void Report()
    {
        if (WorldNative.T == null) ServiceCaps.LowerFeatures(Service, Features);
        // world.program_budget: kiln-world.dll reports it with kiln.world.budget; without the table nobody would
        if (ProgramBudgetNative.T == null)
            ServiceCaps.Static(ProgramBudgetNative.Capability, false, WorldNative.T == null ? CapabilityReason.ServiceMissing : CapabilityReason.ServiceOlder,
                WorldNative.T == null ? "kiln.world is not loaded" : "this kiln.world has no kiln.world.budget (update Kiln)", Service);
        // world.keep_area (since 0.2.0-dev.32.14): kiln-world.dll reports it with kiln.world.area; without that table nobody would
        if (AreaNative.T == null)
            ServiceCaps.Static(AreaNative.Capability, false, WorldNative.T == null ? CapabilityReason.ServiceMissing : CapabilityReason.ServiceOlder,
                WorldNative.T == null ? "kiln.world is not loaded" : "this kiln.world has no kiln.world.area (update Kiln)", Service);
        // world.relevance_range (since 0.2.0-dev.33.37): kiln-world.dll reports it with kiln.world.relevance; when kiln.world is missing
        // LowerFeatures above lowered it with "needs kiln.world", and when an older kiln.world lacks kiln.world.relevance nobody else would
        if (WorldNative.T != null && RelevanceNative.T == null)
            ServiceCaps.Static(RelevanceNative.Capability, false, CapabilityReason.ServiceOlder,
                "this kiln.world has no kiln.world.relevance (update Kiln)", Service);
        // world.travel_rules (since 1.0): kiln-world.dll reports it with kiln.world.travel; when an older kiln.world lacks
        // that table nobody would (a missing kiln.world is LowerFeatures above)
        if (WorldNative.T != null && TravelNative.T == null)
            foreach (var row in new[] { TravelNative.Capability, TravelNative.GlideCapability, TravelNative.CastCapability, "world.teleport_wait" })
                ServiceCaps.Static(row, false, CapabilityReason.ServiceOlder, "this kiln.world has no kiln.world.travel (update Kiln)", Service);
        // world.resend (since 1.0): the last two calls of kiln.world.area; an older table ends before them
        if (WorldNative.T != null && !AreaNative.HasSend(AreaNative.T))
            ServiceCaps.Static("world.resend", false, CapabilityReason.ServiceOlder, "this kiln.world cannot send a player their area again (update Kiln)", Service);
        // events.component_net (since 0.2.0-dev.29): kiln-decisions.dll reports it with kiln.component_changes; without
        // that table (the DLL is not installed, an older one, no game) nobody would, and ComponentChanges.Watch names it
        if (ComponentChanges.Table() == null)
            ServiceCaps.Static(ComponentChanges.Capability, false, CapabilityReason.ServiceMissing,
                "kiln.component_changes is not loaded (kiln-decisions.dll of 0.2.0-dev.29 or later)", ComponentChangesNative.Service);
        // world.tracked_writes: WorldCapabilities reports it once and follows the session; under a new registry binding
        // (a test kit's next harness) it reports again from the table that is there now
        WorldCapabilities.Reset();
        WorldCapabilities.Is(World.TrackedWritesCapability);
    }
}

/// <summary>Started by Kiln (ServiceTick.AutoStart) at its first service tick (0.2.0-dev.28): <c>world.tracked_writes</c>,
/// <c>world.transform_scale</c> and kiln.world's sigdb features have their rows before a mod first uses Kiln.World, so
/// <c>Capabilities.Is</c> answers from the start (as World's static constructor does at the first use otherwise).</summary>
internal static class WorldStartup
{
    static WorldStartup()
    {
        TransformScale.Start();
        WorldRows.Rows.Ensure();
        // EntityRef's serial for the entities the identity sources leave at stamp 0: kiln.world's incarnations (1.0)
        IdentitySources.Incarnations = WorldIncarnationStamps.Instance;
        ServiceTick.Add("kiln.world program budget", static (in TickInfo t) => ProgramBudgetWatch.Tick(t.Step));
    }
}
