// SPDX-License-Identifier: MIT
// Kiln.Combat in the capability registry (Kiln.Capabilities; docs/kiln/services/caps.md). Reported at the service's
// start (CombatStartup, the first service tick); combat.attributes follows the session (the game's attribute resource is
// read once a server world runs) and is refreshed on the service tick, never in a getter.
namespace Kiln;

internal static unsafe class CombatCaps
{
    /// <summary>kiln.combat's table is here (the core's row).</summary>
    public const string Service = CombatNative.Name;

    /// <summary>Kiln.Combat's own row: kiln.combat holds only the hits a handler's entity filter lets through (table v3).</summary>
    public const string HoldFilter = "combat.hold_filter";

    /// <summary>Kiln.Combat's session row: <see cref="Attributes"/> reads and writes the game's attributes (kiln.combat's
    /// attribute functions, and the game's attribute resource read once a server world runs).</summary>
    public const string Attributes = "combat.attributes";
    public const string ShroudRestore = "combat.shroud_restore";

    /// <summary>Kiln.Combat's session row (since 0.2.0-dev.32.11): <see cref="Combat.RaiseMaxHealth"/> works: kiln.combat has
    /// the max-health functions, the game's Health_Max_Adder was found in its attribute resource and a server world runs.</summary>
    public const string MaxHealth = "combat.max_health";

    /// <summary>Kiln.Combat's row (since 0.2.0-dev.33.23): the game's RevivedPlayerEvents are read
    /// (<see cref="PlayerRevivedEvent"/>, <see cref="PlayerGaveUpEvent"/>): kiln.combat's revives program is registered
    /// (the event queue of <c>combat.deaths</c> and the event's own layout from the game's reflection).</summary>
    public const string Revives = "combat.revives";

    /// <summary>Kiln.Combat's row (since 0.2.0-dev.33.42): the hits a guard takes are read (<see cref="HitBlockedEvent"/>):
    /// kiln.combat's blocks program is registered (the event queue of <c>combat.deaths</c>, the HitEvent's own layout and its
    /// WasBlocked bit from the game's reflection).</summary>
    public const string Blocks = "combat.blocks";

    /// <summary>Kiln.Combat's row (since 0.2.0-dev.33.42): the game's ParryEvents are read (<see cref="AttackParriedEvent"/>).</summary>
    public const string Parries = "combat.parries";

    /// <summary>The sigdb features kiln.combat serves.</summary>
    public static readonly string[] Features =
        ["combat.actor_states", "combat.attr_heals", "combat.deaths", "combat.falls", "combat.health", "combat.hits", "combat.regen"];

    internal static readonly ServiceCapRows Rows = new(Service, Report, everySteps: 25, refreshOnlyWithService: true);

    private static void Report()
    {
        var t = CombatNative.T;
        if (t == null) ServiceCaps.LowerFeatures(Service, Features);
        ServiceCaps.Static(HoldFilter, CombatNative.V3 != null, CapabilityReason.ServiceOlder,
            "this kiln-combat.dll has no hold filter (update Kiln): filtered handlers still get only their entities' hits, but every hit waits a step",
            Service);
        ReportEventReaders(t);
        var attributesReady = global::Kiln.Attributes.Available && WorldReady(t);
        if (t != null && CombatNative.V2 == null)
            ServiceCaps.Report(Attributes, CapabilityState.Unavailable, CapabilityReason.ServiceOlder,
                "this Kiln runtime's kiln.combat has no attribute functions (update Kiln)");
        else
            ServiceCaps.Session(Attributes, attributesReady,
                "the game's attribute resource is read once a server world runs", Service);
        if (t != null && CombatNative.V7 == null)
            ServiceCaps.Report(ShroudRestore, CapabilityState.Unavailable, CapabilityReason.ServiceOlder,
                "this Kiln runtime has no checked Shroud time restore");
        else if (attributesReady && !global::Kiln.Attributes.ShroudTimeRestoreAvailable)
            ServiceCaps.Report(ShroudRestore, CapabilityState.Unavailable, CapabilityReason.SymbolMissing,
                "checked Shroud time restore needs the timer, fog, world clock and player session readers");
        else
            ServiceCaps.Session(ShroudRestore, attributesReady,
                "the timer is resolved once a server world runs", Service);
        // max health (since 0.2.0-dev.32.11): get(0, 0) answers UNAVAILABLE while it is off (no world yet, or no modifier
        // slot on this build: then kiln.log says why) and INVALID_ARGUMENT (entity 0) while it works
        var v5 = CombatNative.V5;
        var probe = CombatNative.ErrUnavailable;
        CombatNative.MaxHealth m = default;
        if (v5 != null)
        {
            m.Size = (uint)sizeof(CombatNative.MaxHealth);
            probe = v5->MaxHealthGet(0, 0, &m);
        }
        if (t != null && v5 == null)
            ServiceCaps.Report(MaxHealth, CapabilityState.Unavailable, CapabilityReason.ServiceOlder,
                "this Kiln runtime's kiln.combat has no max-health functions (update Kiln)");
        else if (v5 != null && probe == CombatNative.ErrUnavailable && m.Refusal == 4)
            ServiceCaps.Report(MaxHealth, CapabilityState.Unavailable, CapabilityReason.SymbolMissing,
                "this game build has no max-health modifier Kiln understands, or no way to identify creatures (kiln.log: \"max health\")");
        else
            ServiceCaps.Session(MaxHealth, v5 != null && probe == CombatNative.ErrInvalidArgument,
                "the game's attribute resource is read once a server world runs", Service);
    }

    // the revives, blocks and parries programs are registered at kiln.combat's ready, before any world, and stay (an older
    // kiln-combat.dll's status has no such bytes: 0, which reads as off with that reason). One status read for the three.
    private static void ReportEventReaders(CombatNative.Table* t)
    {
        CombatNative.Status s = default;
        s.Size = (uint)sizeof(CombatNative.Status);
        var read = t != null && t->GetStatus != null && t->GetStatus(&s) == CombatNative.Ok;
        var (state, reason, text) = DecideRevives(t != null, read && s.Revives != 0);
        ServiceCaps.Report(Revives, state, reason, text);
        (state, reason, text) = DecideReader(t != null, read && s.Blocks != 0, "HitEvent", "blocks");
        ServiceCaps.Report(Blocks, state, reason, text);
        (state, reason, text) = DecideReader(t != null, read && s.Parries != 0, "ParryEvent", "parries");
        ServiceCaps.Report(Parries, state, reason, text);
    }

    /// <summary>The <c>combat.blocks</c> and <c>combat.parries</c> rows from kiln.combat being here and the status's bit. Pure.</summary>
    internal static (CapabilityState State, CapabilityReason Reason, string Text) DecideReader(bool service, bool on, string gameEvent, string what) =>
        !service ? (CapabilityState.Unavailable, CapabilityReason.ServiceMissing, "kiln.combat is not loaded")
        : on ? (CapabilityState.Available, CapabilityReason.None, "")
        : (CapabilityState.Unavailable, CapabilityReason.SymbolMissing,
            $"kiln.combat reads no {gameEvent} on this build (an older kiln-combat.dll, no combat.deaths queue, or no event layout in the game's reflection; see kiln.log \"{what}\")");

    /// <summary>The <c>combat.revives</c> row from kiln.combat being here and its status's revives bit. Pure.</summary>
    internal static (CapabilityState State, CapabilityReason Reason, string Text) DecideRevives(bool service, bool revives) =>
        !service ? (CapabilityState.Unavailable, CapabilityReason.ServiceMissing, "kiln.combat is not loaded")
        : revives ? (CapabilityState.Available, CapabilityReason.None, "")
        : (CapabilityState.Unavailable, CapabilityReason.SymbolMissing,
            "kiln.combat reads no RevivedPlayerEvent on this build (an older kiln-combat.dll, no combat.deaths queue, or no event layout in the game's reflection; see kiln.log \"revives\")");

    // The attribute calls also need the server world and its registry now (kiln.combat drops both when the world closes,
    // while the ids it resolved stay): its status's health bit is exactly that. Read here, not through Combat.Available:
    // touching Combat starts its listener, which the rows' refresh must not.
    private static bool WorldReady(CombatNative.Table* t)
    {
        if (t == null) return false;
        CombatNative.Status s = default;
        s.Size = (uint)sizeof(CombatNative.Status);
        return t->GetStatus != null && t->GetStatus(&s) == CombatNative.Ok && s.Health != 0;
    }

    /// <summary>The exception a member throws when <paramref name="capability"/> is off; the rows are reported first.</summary>
    public static KilnUnavailableException Off(string capability, string detail)
    {
        Rows.Ensure();
        return ServiceCaps.Unavailable(capability, detail);
    }
}

/// <summary>Started by Kiln (ServiceTick.AutoStart) at its first service tick: the capability rows are there before a
/// mod asks for them, not from Kiln.Combat's first use.</summary>
internal static class CombatStartup
{
    static CombatStartup()
    {
        CombatCaps.Rows.Ensure();
        // action speed (since 0.2.0-dev.31.30): its rows, and the kiln:speed channel, so a joined client receives the
        // server's rates even when none of its mods touched Kiln.ActionSpeed
        SpeedCaps.Rows.Ensure();
        CreatureSpeedCaps.Rows.Ensure();  // CreatureAttackSpeed (0.2.0-dev.33.3): combat.creature_speed, combat.creature_speed.client
        HostilityCaps.Rows.Ensure();  // player against player (since 0.2.0-dev.31.33): combat.pvp, combat.pvp.masks
        ShelterCaps.Rows.Ensure();    // Combat.Shelter (0.2.0-dev.32.1): combat.shelter, lowered without its table
        DamageCaps.Rows.Ensure();     // Combat.OnDamageCalculated (0.2.0-dev.32.9): combat.damage_calc, lowered without its table
        ModAttributeCaps.Rows.Ensure();  // Attributes.Define (0.2.0-dev.32.37): combat.mod_attributes, lowered without its table
        ReleaseCaps.Rows.Ensure();    // Combat.OnRelease (0.2.0-dev.32.37): combat.release, lowered without its table
        ResourcesCaps.Rows.Ensure();  // Combat.OnCost / OnRegen (0.2.0-dev.32.37): combat.cost, combat.regen_rate, lowered without its table
        try
        {
            ActionSpeedRelay.Start();
            ModAttributeRelay.Start();  // kiln:attributes (0.2.0-dev.32.37): in every hello, before any mod defines an attribute
        }
        catch (Exception e)
        {
            SpeedLog.Warn($"startup: {e.Message}");
        }
    }
}
