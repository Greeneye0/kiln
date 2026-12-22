// SPDX-License-Identifier: MIT
// Rule zones (Kiln Shaper K8, since 0.2.0-dev.32.16): areas of the world with switchable rules (no building, no
// terraforming, no glider, no respawn, visitors only), exemptions by permission group, and one zone deciding where zones
// overlap (the smallest, ties to the newest). Kiln enforces each rule with the mechanism that already covers it: kiln.gameplay
// protection zones for building, terraforming and taking (ZoneOverlap.SmallestWins, so the game's own building code asks
// the same table), PlayerRules.NoGlider for the glider, and the respawn teleport for respawns. The zones are kept with the
// world. Mechanism, not policy: the mod decides every zone, rule and exemption.
//
// The parts: RuleZoneCore.cs (the rules, pure and tested without a game), RuleZoneRuntime.cs (the game behind them).
// docs/kiln/services/rule-zones.md.
namespace Kiln;

/// <summary>The rules a <see cref="RuleZone"/> holds, each a switch. Since 0.2.0-dev.32.16.</summary>
[Flags]
public enum ZoneRules : uint
{
    /// <summary>No rule: the zone only decides its area (inside a bigger zone it lifts that zone's rules).</summary>
    None = 0,
    /// <summary>No building: placing blocks and props, dismantling, picking props up (the hammer's undo is a dismantle).
    /// Capability <c>gameplay.build_hooks</c>.</summary>
    NoBuilding = 0x01,
    /// <summary>No terraforming: digging, adding, flattening, overgrowth and decay. Capability
    /// <c>gameplay.terraform_hooks</c>.</summary>
    NoTerraforming = 0x02,
    /// <summary>No glider: the glider does not open inside (<see cref="PlayerRules.NoGlider"/> for the players inside).
    /// Capabilities <c>kiln.rules</c> and <c>rules.no_glider</c>.</summary>
    NoGlider = 0x04,
    /// <summary>No respawn here: a player who would respawn inside is sent to their last respawn point that no zone refused,
    /// else to <see cref="RuleZone.RespawnFallback"/> (the respawn's teleport is moved; a player revived where they fell is
    /// not respawning). Capabilities <c>kiln.combat</c> and <c>kiln.world</c>.</summary>
    NoRespawn = 0x08,
    /// <summary>Visitors only: players may interact (open doors and chests, sit, talk) but not take: no looting or picking
    /// up, no item moves into or out of containers (sorting, area deposit and upgrades too), no crafting at stations, no
    /// Flame Altar actions, no dismantling or picking props up. Capabilities <c>gameplay.intercept</c>,
    /// <c>gameplay.transfer</c>, <c>gameplay.altar_actions</c> and <c>gameplay.build_hooks</c>.</summary>
    VisitorsOnly = 0x10,
}

/// <summary>Who a rule does not apply to. The host of a hosted world is always exempt. Since 0.2.0-dev.32.16.</summary>
public sealed record RuleExemptions
{
    /// <summary>Players in any of these Kiln.Permissions groups (<c>kiln/config/permissions.json</c>: their own, their
    /// server user group's, inherited).</summary>
    public IReadOnlyCollection<string> Groups { get; init; } = [];
    /// <summary>These players, by SteamID64.</summary>
    public IReadOnlyCollection<ulong> SteamIds { get; init; } = [];
    /// <summary>Players who have this permission node (<see cref="Permissions.Has(EntityId, string)"/>); null: none.</summary>
    public string? Permission { get; init; }
    /// <summary>Players Kiln.Permissions counts as admins (an admin group, the game's admin rights).</summary>
    public bool Admins { get; init; }

    /// <summary>No exemptions (only the host).</summary>
    public static RuleExemptions None { get; } = new();
}

/// <summary>A rule zone: an area and the rules that hold in it. Since 0.2.0-dev.32.16.</summary>
/// <remarks>The area is a <see cref="Shape"/> (<see cref="Center"/> and <see cref="Radius"/> for a sphere or a cylinder,
/// <see cref="Min"/> and <see cref="Max"/> for a box, Min.Y/Max.Y for a cylinder's height), or the build area of a Flame
/// Altar (<see cref="Altar"/>): the zone then follows that area as it grows, and is held while the altar is gone.</remarks>
public sealed record RuleZone
{
    /// <summary>The zone's name, as players and events see it (empty: the zone's key).</summary>
    public string Name { get; init; } = "";
    /// <summary>The rules that hold inside.</summary>
    public ZoneRules Rules { get; init; }
    /// <summary>The shape (default a box). Ignored when <see cref="Altar"/> is set.</summary>
    public ZoneShape Shape { get; init; } = ZoneShape.Box;
    /// <summary>The centre of a sphere or a cylinder.</summary>
    public WorldPosition Center { get; init; }
    /// <summary>The radius of a sphere or a cylinder, in metres (default 16).</summary>
    public double Radius { get; init; } = 16;
    /// <summary>The lowest corner of a box (the bottom of a cylinder).</summary>
    public WorldPosition Min { get; init; }
    /// <summary>The highest corner of a box (the top of a cylinder).</summary>
    public WorldPosition Max { get; init; }
    /// <summary>A Flame Altar (as <see cref="Build.Bases"/> lists it): the zone is its build area, followed as it changes.
    /// <see cref="EntityId.None"/>: the shape above.</summary>
    public EntityId Altar { get; init; }
    /// <summary>Who the rules do not apply to (the host always).</summary>
    public RuleExemptions Exempt { get; init; } = RuleExemptions.None;
    /// <summary><see cref="ZoneRules.VisitorsOnly"/>: which hosts its interaction and item-move refusals cover (default
    /// all; <see cref="InteractionKinds.Container"/> alone keeps chests shut and leaves stations open).</summary>
    public InteractionKinds VisitorKinds { get; init; } = InteractionKinds.All;
    /// <summary><see cref="ZoneRules.NoRespawn"/>: where a player goes who has no earlier allowed respawn point; null: the
    /// respawn stays where the game put it (the refusal event says so).</summary>
    public WorldPosition? RespawnFallback { get; init; }
    /// <summary>Kept with the world (default): there again after a restart. False: until the server stops.</summary>
    public bool Persistent { get; init; } = true;
}

/// <summary>What a <see cref="RuleZones"/> call did. Since 0.2.0-dev.32.16.</summary>
public enum RuleZoneStatus
{
    /// <summary>Done.</summary>
    Ok = 0,
    /// <summary>The calling mod has no zone with that key.</summary>
    NotFound = 1,
    /// <summary>A rule cannot be enforced on this game build or side (the reason names the capability); nothing changed.</summary>
    RuleUnavailable = 2,
    /// <summary><see cref="RuleZone.Altar"/> is no Flame Altar of <see cref="Build.Bases"/> now; nothing changed.</summary>
    NoAltar = 3,
    /// <summary>The world holds 1,024 rule zones already; nothing changed.</summary>
    TooMany = 4,
    /// <summary>The calling mod has unloaded: the call came from its code that outlived the unload (its own thread, a timer,
    /// an await that resumed later); nothing changed. A call during the mod's <c>OnUnload</c> still acts, and so does what Kiln
    /// itself still runs of the mod as it takes it down (the rest of a canceled Kiln task), unless a reload of the mod already
    /// runs. Since 1.0.</summary>
    ModUnloaded = 5,
}

/// <summary>The result of a <see cref="RuleZones"/> call. Since 0.2.0-dev.32.16.</summary>
public sealed record RuleZoneResult : IKilnResult
{
    internal RuleZoneResult(string key, RuleZoneStatus status, string? reason)
    {
        Key = key;
        Status = status;
        Reason = status == RuleZoneStatus.Ok ? null : reason ?? status.ToString();
    }

    /// <summary>The zone's key.</summary>
    public string Key { get; }
    /// <summary>What happened.</summary>
    public RuleZoneStatus Status { get; }
    /// <summary>True when <see cref="Status"/> is <see cref="RuleZoneStatus.Ok"/>.</summary>
    public bool Ok => Status == RuleZoneStatus.Ok;
    /// <summary>Why not, in words; null when <see cref="Ok"/>.</summary>
    public string? Reason { get; }
}

/// <summary>A rule zone as it stands. Since 0.2.0-dev.32.16.</summary>
public sealed record RuleZoneInfo
{
    internal RuleZoneInfo() { }

    /// <summary>The key its mod gave it.</summary>
    public string Key { get; internal init; } = "";
    /// <summary>The id of the mod that set it.</summary>
    public string Owner { get; internal init; } = "";
    /// <summary>Its name for players: <see cref="RuleZone.Name"/>, else the key. Never empty.</summary>
    public string DisplayName { get; internal init; } = "";
    /// <summary>The zone as set.</summary>
    public RuleZone Zone { get; internal init; } = new();
    /// <summary>True while it decides its area: its mod is loaded and its area is known (an altar's zone needs the altar).</summary>
    public bool Active { get; internal init; }
    /// <summary>The rules enforced now (a rule waits while its mechanism is being installed, or is off on this build).</summary>
    public ZoneRules Enforced { get; internal init; }
    /// <summary>Why it is not active, or which rules wait and why; empty when every rule holds.</summary>
    public string Reason { get; internal init; } = "";
    /// <summary>The area now (an altar's build area as it is now): its box, or the box around its sphere or cylinder.</summary>
    public WorldPosition Min { get; internal init; }
    /// <summary>The highest corner of <see cref="Min"/>'s box.</summary>
    public WorldPosition Max { get; internal init; }
    /// <summary>Its volume in cubic metres: what "the smallest wins" compares.</summary>
    public double Volume { get; internal init; }
    /// <summary>Its place in the order zones were made (a larger number is newer: it wins a tie of the same size).</summary>
    public long Order { get; internal init; }
}

/// <summary>A rule zone stopped a player (Kiln's post, after the game refused it or Kiln moved the respawn): show "a rule
/// stopped you". Tick thread. Since 0.2.0-dev.32.16.</summary>
/// <remarks>Building, terraforming and taking come from kiln.gameplay's refusals (<see cref="BuildEvent"/> with
/// <see cref="BuildOutcome.DeniedByZone"/>, a canceled <see cref="InteractEvent"/>, <see cref="LootEvent"/>,
/// <see cref="CraftEvent"/>, <see cref="ContainerTransferEvent"/>, <see cref="ContainerActionEvent"/> or
/// <see cref="AltarActionEvent"/> naming the zone, still canceled after every handler); a respawn from Kiln moving it. The
/// glider gives none: the game asks each step whether it may open, with no attempt to report
/// (<see cref="PlayerRuleZoneChangedEvent"/> says when a player enters a zone without gliders).</remarks>
[ServerOnly]
public sealed class RuleZoneRefusedEvent : KilnEvent
{
    internal RuleZoneRefusedEvent() { }

    /// <summary>The player.</summary>
    public EntityId Player { get; internal init; }
    /// <summary>The zone that decided there.</summary>
    public RuleZoneInfo Zone { get; internal init; } = new();
    /// <summary>The rule that stopped it: <see cref="ZoneRules.NoBuilding"/>, <see cref="ZoneRules.NoTerraforming"/>,
    /// <see cref="ZoneRules.VisitorsOnly"/> or <see cref="ZoneRules.NoRespawn"/>.</summary>
    public ZoneRules Rule { get; internal init; }
    /// <summary>The action kiln.gameplay refused (<see cref="GameplayActions.None"/> for a respawn).</summary>
    public GameplayActions Action { get; internal init; }
    /// <summary>Where (the build, the host, the respawn point); null when not known.</summary>
    public WorldPosition? Position { get; internal init; }
    /// <summary><see cref="ZoneRules.NoRespawn"/>: where Kiln sent the player instead; null when it had nowhere to send
    /// them (no earlier allowed respawn point, no <see cref="RuleZone.RespawnFallback"/>) and the respawn stood.</summary>
    public WorldPosition? MovedTo { get; internal init; }
}

/// <summary>The rule zone that decides where a player stands changed (they walked in or out, or a zone changed around them).
/// Checked four times a second. Tick thread. Since 0.2.0-dev.32.16.</summary>
[ServerOnly]
public sealed class PlayerRuleZoneChangedEvent : KilnEvent
{
    internal PlayerRuleZoneChangedEvent() { }

    /// <summary>The player.</summary>
    public EntityId Player { get; internal init; }
    /// <summary>The zone before; null: none.</summary>
    public RuleZoneInfo? From { get; internal init; }
    /// <summary>The zone now; null: none.</summary>
    public RuleZoneInfo? To { get; internal init; }
    /// <summary>The rules of <see cref="To"/> that apply to this player (<see cref="ZoneRules.None"/> when exempt or none).</summary>
    public ZoneRules Rules { get; internal init; }
}

/// <summary>
/// Rule zones: areas with switchable rules (no building, no terraforming, no glider, no respawn, visitors only), exemptions
/// by permission group, and one zone deciding where zones overlap: the smallest, and of two the same size the newest.
/// Server side (a dedicated server, or a game that hosts), tick thread. Since 0.2.0-dev.32.16.
/// </summary>
/// <remarks>
/// <para>Each rule is enforced by the mechanism that covers it: building, terraforming and taking by a kiln.gameplay
/// protection zone (<see cref="ZoneOverlap.SmallestWins"/>: the game's own building code asks it, and every player's game
/// obeys the server's refusal), the glider by <see cref="PlayerRules.NoGlider"/> for the players inside, a respawn by moving
/// the respawn's teleport. Players need no mod. A rule zone inside a bigger one decides its own area, even with no rule
/// (it lifts the bigger zone's rules there); plain <see cref="Gameplay.Protect"/> zones still deny wherever they hold.</para>
/// <para>A zone belongs to the mod that set it (its key is the mod's own) and holds while that mod is loaded; it is kept with
/// the world unless <see cref="RuleZone.Persistent"/> is false. The first call starts the service and takes up the saved
/// zones, so a mod that sets zones asks <see cref="Available"/> in <c>OnLoad</c>.</para>
/// </remarks>
/// <example><code>
/// if (!RuleZones.Available) return;
/// var r = RuleZones.Set("spawn-hub", new RuleZone
/// {
///     Name = "Town square", Shape = ZoneShape.Cylinder, Center = new(3800, 835, 1430), Radius = 40, Min = new(0, 800, 0), Max = new(0, 900, 0),
///     Rules = ZoneRules.NoBuilding | ZoneRules.NoTerraforming | ZoneRules.NoGlider | ZoneRules.VisitorsOnly,
///     Exempt = new RuleExemptions { Groups = ["admin", "builders"] },
/// });
/// if (!r.Ok) Log.Warn(r.Reason!);
/// </code></example>
[ServerOnly]
public static class RuleZones
{
    /// <summary>The capability: zones are kept and decide their areas (kiln.gameplay's overlap-resolving zones are here).</summary>
    public const string Capability = "rules.zones";

    /// <summary>True when rule zones work here (<see cref="Capability"/>). The first call on the tick thread starts the
    /// service and takes up the world's saved zones.</summary>
    public static bool Available => RuleZoneRuntime.Available() && Capabilities.Is(Capability);

    /// <summary>The rules a zone can hold here: those none of whose capability rows is off (a rule whose mechanism is still
    /// being installed counts: it holds once it is in). <see cref="ZoneRules.None"/> while <see cref="Available"/> is false.
    /// <see cref="Set"/> refuses a zone with any other rule (<see cref="RuleZoneStatus.RuleUnavailable"/>, the reason naming
    /// the row).</summary>
    public static ZoneRules AvailableRules => Available ? RuleZoneParts.Available(Capabilities.Get) : ZoneRules.None;

    /// <summary>Sets the calling mod's zone <paramref name="key"/>, replacing the zone it had under that key (a replaced zone
    /// keeps its place in the order).</summary>
    /// <param name="key">The mod's own name for the zone: 1 to 100 characters.</param>
    /// <param name="zone">The area, the rules and who is exempt.</param>
    /// <returns>Ok; <see cref="RuleZoneStatus.RuleUnavailable"/> (a rule's mechanism is off here: the reason names it),
    /// <see cref="RuleZoneStatus.NoAltar"/>, <see cref="RuleZoneStatus.TooMany"/>. A rule whose mechanism is being installed
    /// (the building hooks wait for a safe moment) is set and holds once it is in (<see cref="RuleZoneInfo.Enforced"/>).
    /// <see cref="RuleZoneStatus.ModUnloaded"/> when the calling mod has unloaded (code of it that outlived the unload; logged once):
    /// answered at once, before the checks below, and nothing changed. A mod's clean-up that Kiln still runs as it takes the mod
    /// down changes the zone.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="zone"/> is null.</exception>
    /// <exception cref="ArgumentException">The key, the shape or another value is out of range (the message names it).</exception>
    /// <exception cref="KilnUnavailableException"><see cref="Capability"/> is off here.</exception>
    /// <exception cref="InvalidOperationException">Not on the tick thread.</exception>
    [TickThreadOnly]
    [RequiresCapability("rules.zones")]
    public static RuleZoneResult Set(string key, RuleZone zone)
    {
        ArgumentNullException.ThrowIfNull(zone);
        if (!RuleZoneRuntime.TryCaller("RuleZones.Set", out var mod)) return RuleZoneRuntime.ModUnloaded(key);
        var core = RuleZoneRuntime.Require("RuleZones.Set");
        if (RuleZoneRuntime.MayChange("RuleZones.Set", mod)) return core.Set(RuleZoneRuntime.IdOf(mod), key, zone);
        core.Check(key, zone);
        return RuleZoneRuntime.ModUnloaded(key);
    }

    /// <summary>Removes the calling mod's zone <paramref name="key"/> (from the world's data too).</summary>
    /// <returns>Ok, or <see cref="RuleZoneStatus.NotFound"/>. <see cref="RuleZoneStatus.ModUnloaded"/> when the calling mod has
    /// unloaded (code of it that outlived the unload; logged once): answered at once, and the zone stays. A mod's clean-up that
    /// Kiln still runs as it takes the mod down removes the zone.</returns>
    /// <exception cref="KilnUnavailableException"><see cref="Capability"/> is off here.</exception>
    /// <exception cref="InvalidOperationException">Not on the tick thread.</exception>
    [TickThreadOnly]
    [RequiresCapability("rules.zones")]
    public static RuleZoneResult Remove(string key)
    {
        if (!RuleZoneRuntime.TryCaller("RuleZones.Remove", out var mod)) return RuleZoneRuntime.ModUnloaded(key);
        var core = RuleZoneRuntime.Require("RuleZones.Remove");
        if (RuleZoneRuntime.MayChange("RuleZones.Remove", mod)) return core.Remove(RuleZoneRuntime.IdOf(mod), key);
        core.Check(key, null);
        return RuleZoneRuntime.ModUnloaded(key);
    }

    /// <summary>The calling mod's zone <paramref name="key"/>; null when it has none.</summary>
    /// <remarks>A late call (code of a mod that already unloaded: its thread, a timer, an await that resumed after the unload;
    /// logged once) reads nothing and answers null, never Kiln's own zone. The service does not start for it.</remarks>
    /// <exception cref="KilnUnavailableException"><see cref="Capability"/> is off here.</exception>
    /// <exception cref="InvalidOperationException">Not on the tick thread.</exception>
    [TickThreadOnly]
    [RequiresCapability("rules.zones")]
    public static RuleZoneInfo? Get(string key) =>
        RuleZoneRuntime.TryCaller("RuleZones.Get", out var mod)
            ? RuleZoneRuntime.Require("RuleZones.Get").Get(RuleZoneRuntime.IdOf(mod), key)
            : null;

    /// <summary>Every mod's zones, in the order they were made.</summary>
    /// <exception cref="KilnUnavailableException"><see cref="Capability"/> is off here.</exception>
    /// <exception cref="InvalidOperationException">Not on the tick thread.</exception>
    [TickThreadOnly]
    [RequiresCapability("rules.zones")]
    public static IReadOnlyList<RuleZoneInfo> All => RuleZoneRuntime.Require("RuleZones.All").All();

    /// <summary>The zone that decides at <paramref name="position"/> (the smallest active zone there, ties to the newest);
    /// null: none.</summary>
    /// <exception cref="KilnUnavailableException"><see cref="Capability"/> is off here.</exception>
    /// <exception cref="InvalidOperationException">Not on the tick thread.</exception>
    [TickThreadOnly]
    [RequiresCapability("rules.zones")]
    public static RuleZoneInfo? At(WorldPosition position) => RuleZoneRuntime.Require("RuleZones.At").At(position);

    /// <summary>The rules that apply to <paramref name="player"/> at <paramref name="position"/>: the deciding zone's rules,
    /// <see cref="ZoneRules.None"/> when the player is exempt from it or no zone decides there.</summary>
    /// <exception cref="KilnUnavailableException"><see cref="Capability"/> is off here.</exception>
    /// <exception cref="InvalidOperationException">Not on the tick thread.</exception>
    [TickThreadOnly]
    [RequiresCapability("rules.zones")]
    public static ZoneRules RulesFor(EntityId player, WorldPosition position) =>
        RuleZoneRuntime.Require("RuleZones.RulesFor").RulesFor(player, position);

    /// <summary>Where <paramref name="player"/> last respawned with no zone refusing it (a <see cref="ZoneRules.NoRespawn"/>
    /// zone sends them there); null when not known. Kept with the world.</summary>
    /// <exception cref="KilnUnavailableException"><see cref="Capability"/> is off here.</exception>
    /// <exception cref="InvalidOperationException">Not on the tick thread.</exception>
    [TickThreadOnly]
    [RequiresCapability("rules.zones")]
    public static WorldPosition? LastAllowedRespawn(EntityId player) =>
        RuleZoneRuntime.Require("RuleZones.LastAllowedRespawn").LastAllowedRespawn(player);
}
