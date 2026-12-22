// SPDX-License-Identifier: MIT
// Altar classes (Kiln Shaper K9, since 0.2.0-dev.32.16): a Flame Altar marked by a mod, kept with the altar (kiln.saves'
// entity data, the altar matched by its template and place after a restart). What a class can do here:
//   - NoTeleport: players not exempt cannot fast travel to it (the game's teleport is refused on the server, so every
//     player's game obeys it, with or without Kiln).
//   - Uncounted (rules.altar_classes.uncounted): kiln.rules.base_count takes the altar back off the game's own count in
//     every server step, within the room the game's 16 base structures leave above the altar limit.
//   - Hidden (rules.altar_classes.hidden): NetEntityHolds keeps the altar out of every player's game but the host's and
//     the exempt players'.
// The parts: AltarClassCore.cs (the rules, the game behind them), AltarClassParts.cs (Uncounted, Hidden, the sweep that
// drops a class with its altar). docs/kiln/services/rule-zones.md "Altar classes".
namespace Kiln;

/// <summary>What a mod marks a Flame Altar with. Since 0.2.0-dev.32.16.</summary>
public sealed record AltarClass
{
    /// <summary>The class's name, as events and lists show it (empty: "altar" and the altar's entity).</summary>
    public string Name { get; init; } = "";
    /// <summary>Players who are not exempt cannot fast travel to the altar (the teleport is refused; a respawn there stands).</summary>
    public bool NoTeleport { get; init; }
    /// <summary>The altar does not count toward the base limit, as far as the game's base structures allow: at most
    /// (16 - the altar limit at the world's Flame level) altars are left out, and <see cref="AltarClasses.Set"/> refuses
    /// one more with the reason. Capability <c>rules.altar_classes.uncounted</c> (since 0.2.0-dev.32.16).</summary>
    public bool Uncounted { get; init; }
    /// <summary>Other players' games are not sent the altar nor its child entities (its map marker comes with the altar):
    /// only the host's and those of the players <see cref="Exempt"/> names. A game that has the altar already keeps it
    /// until the altar leaves its range or the player joins again (<see cref="NetEntityHolds"/>). Capability
    /// <c>rules.altar_classes.hidden</c> (since 0.2.0-dev.32.16).</summary>
    public bool Hidden { get; init; }
    /// <summary>Who the class does not apply to (the host always).</summary>
    public RuleExemptions Exempt { get; init; } = RuleExemptions.None;
}

/// <summary>What an <see cref="AltarClasses"/> call did. Since 0.2.0-dev.32.16.</summary>
public enum AltarClassStatus
{
    /// <summary>Done.</summary>
    Ok = 0,
    /// <summary>The altar has no class.</summary>
    NotFound = 1,
    /// <summary>The entity is no Flame Altar of <see cref="Build.Bases"/> now; nothing changed.</summary>
    NotAnAltar = 2,
    /// <summary>A part of the class cannot work here (the reason names its capability), or Uncounted has no room under the
    /// game's base structures now; nothing changed.</summary>
    PartUnavailable = 3,
    /// <summary>The calling mod has unloaded: the call came from its code that outlived the unload (its own thread, a timer,
    /// an await that resumed later); nothing changed. A call during the mod's <c>OnUnload</c> still acts, and so does what Kiln
    /// itself still runs of the mod as it takes it down (the rest of a canceled Kiln task), unless a reload of the mod already
    /// runs. Since 1.0.</summary>
    ModUnloaded = 4,
}

/// <summary>The result of an <see cref="AltarClasses"/> call. Since 0.2.0-dev.32.16.</summary>
public sealed record AltarClassResult : IKilnResult
{
    internal AltarClassResult(EntityId altar, AltarClassStatus status, string? reason)
    {
        Altar = altar;
        Status = status;
        Reason = status == AltarClassStatus.Ok ? null : reason ?? status.ToString();
    }

    /// <summary>The altar.</summary>
    public EntityId Altar { get; }
    /// <summary>What happened.</summary>
    public AltarClassStatus Status { get; }
    /// <summary>True when <see cref="Status"/> is <see cref="AltarClassStatus.Ok"/>.</summary>
    public bool Ok => Status == AltarClassStatus.Ok;
    /// <summary>Why not, in words; null when <see cref="Ok"/>.</summary>
    public string? Reason { get; }
}

/// <summary>A Flame Altar's class as it stands. Since 0.2.0-dev.32.16.</summary>
public sealed record AltarClassInfo
{
    internal AltarClassInfo() { }

    /// <summary>The altar.</summary>
    public EntityId Altar { get; internal init; }
    /// <summary>The id of the mod that set the class.</summary>
    public string Owner { get; internal init; } = "";
    /// <summary>Its name for players: <see cref="AltarClass.Name"/>, else "altar" and the entity. Never empty.</summary>
    public string DisplayName { get; internal init; } = "";
    /// <summary>The class as set.</summary>
    public AltarClass Class { get; internal init; } = new();
    /// <summary>True while it applies: its mod is loaded.</summary>
    public bool Active { get; internal init; }
    /// <summary>True when the class is kept with the altar for a restart (kiln.saves knows the altar by its template and
    /// place); false: for this session only.</summary>
    public bool Kept { get; internal init; }
}

/// <summary>How many more Flame Altars may be marked <see cref="AltarClass.Uncounted"/> now, and why not
/// (<see cref="AltarClasses.Room"/>). The game keeps 16 base structures, so at most 16 - the altar limit at the world's
/// Flame level altars are left out of its count. Since 0.2.0-dev.32.16.</summary>
public sealed record AltarRoom
{
    internal AltarRoom() { }

    /// <summary>True when Uncounted works here and its room could be read now; false: <see cref="Reason"/> says why.</summary>
    public bool Available { get; internal init; }
    /// <summary>How many more altars may be marked Uncounted now: <see cref="Total"/> - <see cref="Used"/>, never below 0;
    /// 0 when not <see cref="Available"/>. <see cref="AltarClasses.Set"/> refuses an Uncounted class past it.</summary>
    public int Room { get; internal init; }
    /// <summary>How many altars may be left out at the altar limit now: <see cref="Hard"/> - <see cref="Limit"/>, never below
    /// 0 (a higher Flame level leaves less).</summary>
    public int Total { get; internal init; }
    /// <summary>The altars marked Uncounted whose mod is loaded: each takes one place of <see cref="Total"/>. It can be above
    /// <see cref="Total"/> after the Flame level rose: the ones past it count again.</summary>
    public int Used { get; internal init; }
    /// <summary>The altars Kiln took off the game's count in its last server step (0 before the first). It can be below
    /// <see cref="Used"/>: an altar the game does not count (abandoned), the ones past <see cref="Total"/>, or a class
    /// set since that step.</summary>
    public int LeftOut { get; internal init; }
    /// <summary>The game's altar limit at the world's Flame level; -1 when it cannot be read.</summary>
    public int Limit { get; internal init; } = -1;
    /// <summary>The game's base structures, the hard cap on altars (16 on every build so far); -1 when unknown.</summary>
    public int Hard { get; internal init; } = -1;
    /// <summary>Why no more altar may be marked Uncounted now, in plain words (Uncounted is off here, the limit cannot be
    /// read, or the room is used up); null when <see cref="Room"/> is above 0.</summary>
    public string? Reason { get; internal init; }

    internal static AltarRoom Unavailable(string reason) => new() { Reason = reason };
}

/// <summary>A player was refused a fast travel to an altar whose class has <see cref="AltarClass.NoTeleport"/> (the
/// teleport was canceled; the player stays where they are). Tick thread. Since 0.2.0-dev.32.16.</summary>
[ServerOnly]
public sealed class AltarTeleportRefusedEvent : KilnEvent
{
    internal AltarTeleportRefusedEvent() { }

    /// <summary>The player.</summary>
    public EntityId Player { get; internal init; }
    /// <summary>The altar and its class.</summary>
    public AltarClassInfo Altar { get; internal init; } = new();
    /// <summary>Where the player was.</summary>
    public WorldPosition From { get; internal init; }
}

/// <summary>
/// Altar classes: a mod marks a Flame Altar (admin hubs, event areas) so that players cannot fast travel to it, kept with
/// the altar across restarts. Server side, tick thread. Since 0.2.0-dev.32.16.
/// </summary>
/// <remarks>
/// <para>The teleport gate refuses the game's own teleport on the server (<see cref="TeleportEvent"/> canceled when it
/// travels to the altar), so it holds for every player, with Kiln or without. A dead player's respawn there stands.</para>
/// <para><see cref="AltarClass.Uncounted"/> takes the altar back off the game's own altar count in every server step
/// (<see cref="UncountedAvailable"/>); the count every player's build cursor reads is the server's, so it holds for
/// players with Kiln or without. The game keeps 16 base structures, so at most 16 - the altar limit at the world's Flame
/// level altars are left out (a higher Flame level leaves less room: the ones past it count again); <see cref="Room"/>
/// says how many more may be marked now.
/// <see cref="AltarClass.Hidden"/> holds the altar back from other players' games (<see cref="HiddenAvailable"/>,
/// <see cref="NetEntityHolds"/>).</para>
/// <para>A class goes with its altar: once the altar is destroyed (entity ids are reused) the class is dropped within
/// about two seconds.</para>
/// <para>One class per altar: a mod's <see cref="Set"/> replaces another's. The first call on the tick thread starts
/// kiln.saves (classes are found again after a restart once it runs).</para>
/// </remarks>
/// <example><code>
/// if (AltarClasses.Available)
/// {
///     var r = AltarClasses.Set(altar, new AltarClass { Name = "Event hub", NoTeleport = true, Exempt = new RuleExemptions { Admins = true } });
///     if (!r.Ok) Log.Warn(r.Reason!);
/// }
/// </code></example>
[ServerOnly]
public static class AltarClasses
{
    /// <summary>The capability: classes are kept and their teleport gate holds.</summary>
    public const string Capability = "rules.altar_classes";
    /// <summary>The capability of <see cref="AltarClass.Uncounted"/>.</summary>
    public const string UncountedCapability = "rules.altar_classes.uncounted";
    /// <summary>The capability of <see cref="AltarClass.Hidden"/>.</summary>
    public const string HiddenCapability = "rules.altar_classes.hidden";

    /// <summary>True when altar classes work here (<see cref="Capability"/>).</summary>
    public static bool Available => AltarClassRuntime.Available() && Capabilities.Is(Capability);

    /// <summary>True when <see cref="AltarClass.Uncounted"/> works here (<see cref="UncountedCapability"/>).</summary>
    public static bool UncountedAvailable => AltarClassRuntime.Available() && Capabilities.Is(UncountedCapability);

    /// <summary>True when <see cref="AltarClass.Hidden"/> works here (<see cref="HiddenCapability"/>).</summary>
    public static bool HiddenAvailable => AltarClassRuntime.Available() && Capabilities.Is(HiddenCapability);

    /// <summary>How many more altars may be marked <see cref="AltarClass.Uncounted"/> now (for a "3 more altars can be left
    /// out" line), with the altar limit, the game's base structures and the reason when none may. Never throws: where
    /// Uncounted is off (<see cref="UncountedAvailable"/>), off the tick thread or on a joined game the result is not
    /// <see cref="AltarRoom.Available"/> and says why. Since 0.2.0-dev.32.16.</summary>
    [TickThreadOnly]
    public static AltarRoom Room() => AltarClassRuntime.Room();

    /// <summary>Marks <paramref name="altar"/> with <paramref name="value"/> (replacing its class, whoever set it).</summary>
    /// <returns>Ok; <see cref="AltarClassStatus.NotAnAltar"/>; <see cref="AltarClassStatus.PartUnavailable"/> (the reason
    /// names the capability, or says that Uncounted has no room). <see cref="AltarClassStatus.ModUnloaded"/> when the calling mod
    /// has unloaded (code of it that outlived the unload; logged once): answered at once, before the checks below, and
    /// nothing changed. A mod's clean-up that Kiln still runs as it takes the mod down changes the class.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="value"/> is null.</exception>
    /// <exception cref="ArgumentException">A value is out of range (the message names it).</exception>
    /// <exception cref="KilnUnavailableException"><see cref="Capability"/> is off here.</exception>
    /// <exception cref="InvalidOperationException">Not on the tick thread.</exception>
    [TickThreadOnly]
    [RequiresCapability("rules.altar_classes")]
    public static AltarClassResult Set(EntityId altar, AltarClass value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (!RuleZoneRuntime.TryCaller("AltarClasses.Set", out var mod)) return AltarClassRuntime.ModUnloaded(altar);
        var core = AltarClassRuntime.Require("AltarClasses.Set");
        if (!RuleZoneRuntime.MayChange("AltarClasses.Set", mod))
        {
            AltarClassCore.Check(value);
            return AltarClassRuntime.ModUnloaded(altar);
        }
        var r = core.Set(RuleZoneRuntime.IdOf(mod), altar, value);
        if (r.Ok && (value.Hidden || value.Uncounted)) AltarClassParts.Now();  // held before the next players' push
        return r;
    }

    /// <summary>Removes <paramref name="altar"/>'s class (from the altar's kept data too).</summary>
    /// <returns>Ok, or <see cref="AltarClassStatus.NotFound"/>. <see cref="AltarClassStatus.ModUnloaded"/> when the calling mod
    /// has unloaded (code of it that outlived the unload; logged once): answered at once, and the class stays. A mod's clean-up
    /// that Kiln still runs as it takes the mod down removes the class.</returns>
    /// <exception cref="KilnUnavailableException"><see cref="Capability"/> is off here.</exception>
    /// <exception cref="InvalidOperationException">Not on the tick thread.</exception>
    [TickThreadOnly]
    [RequiresCapability("rules.altar_classes")]
    public static AltarClassResult Remove(EntityId altar)
    {
        if (!RuleZoneRuntime.TryCaller("AltarClasses.Remove", out var mod)) return AltarClassRuntime.ModUnloaded(altar);
        var core = AltarClassRuntime.Require("AltarClasses.Remove");
        return RuleZoneRuntime.MayChange("AltarClasses.Remove", mod) ? core.Remove(altar) : AltarClassRuntime.ModUnloaded(altar);
    }

    /// <summary><paramref name="altar"/>'s class; null when it has none.</summary>
    /// <exception cref="KilnUnavailableException"><see cref="Capability"/> is off here.</exception>
    /// <exception cref="InvalidOperationException">Not on the tick thread.</exception>
    [TickThreadOnly]
    [RequiresCapability("rules.altar_classes")]
    public static AltarClassInfo? Get(EntityId altar) => AltarClassRuntime.Require("AltarClasses.Get").Get(altar);

    /// <summary>Every altar with a class.</summary>
    /// <exception cref="KilnUnavailableException"><see cref="Capability"/> is off here.</exception>
    /// <exception cref="InvalidOperationException">Not on the tick thread.</exception>
    [TickThreadOnly]
    [RequiresCapability("rules.altar_classes")]
    public static IReadOnlyList<AltarClassInfo> All => AltarClassRuntime.Require("AltarClasses.All").All();
}
