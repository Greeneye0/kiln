// SPDX-License-Identifier: MIT
namespace Kiln;

/// <summary>Allowed live areas. Combining both still excludes deadly, unknown and inconsistent fog states.</summary>
[Flags]
public enum ShroudTimeAreas : uint
{
    /// <summary>No area permits a grant.</summary>
    None = 0,
    /// <summary>Ordinary dangerous Shroud.</summary>
    Dangerous = 1,
    /// <summary>Clear air or the game's temporary clear state.</summary>
    Outside = 2
}

/// <summary>Only Applied confirms an increase. Indeterminate may have changed the timer.</summary>
public enum ShroudTimeOutcome : uint
{
    /// <summary>The server could not obtain the services or readings needed for this request.</summary>
    Unavailable = 0,
    /// <summary>The server read back a positive increase within the requested amount.</summary>
    Applied = 1,
    /// <summary>The requested number of seconds was zero or negative.</summary>
    InvalidAmount = 2,
    /// <summary>The call was outside the server Post phase.</summary>
    WrongPhase = 3,
    /// <summary>The supplied player session is no longer current.</summary>
    SessionChanged = 4,
    /// <summary>The player was dead or still spawning.</summary>
    Dead = 5,
    /// <summary>The area reading was unavailable or inconsistent, or the player was underwater.</summary>
    UnknownFog = 6,
    /// <summary>The player was in deadly Shroud.</summary>
    DeathFog = 7,
    /// <summary>The area flags were invalid or excluded the current area.</summary>
    AreaDenied = 8,
    /// <summary>The timer had already run out.</summary>
    Expired = 9,
    /// <summary>The current timer or its modifiers failed validation.</summary>
    InvalidRange = 10,
    /// <summary>The timer was already at or above its limit.</summary>
    Full = 11,
    /// <summary>A write was attempted and its effect is uncertain. Do not retry or award the same pickup again.</summary>
    Indeterminate = 12
}

/// <summary>A synchronous server result, in whole seconds. The readings are zero if unavailable.
/// On Indeterminate, After is zero if readback failed. Only AppliedSeconds is a confirmed gain.</summary>
/// <param name="Outcome">Whether the server confirmed a gain, refused the request or could not verify a write.</param>
/// <param name="Before">Seconds remaining when the server first read the timer, or zero if unavailable.</param>
/// <param name="After">Seconds remaining on readback. A refusal keeps the initial reading. A failed readback gives zero.</param>
/// <param name="Maximum">The time limit in seconds at the initial reading, or zero if unavailable.</param>
/// <param name="AppliedSeconds">The confirmed increase in seconds. Zero for any outcome other than <see cref="ShroudTimeOutcome.Applied"/>.</param>
public readonly record struct ShroudTimeGain(ShroudTimeOutcome Outcome, int Before, int After, int Maximum, int AppliedSeconds);

public static unsafe partial class Attributes
{
    /// <summary>True when checked restore is supported in this server world. For the regular pair use
    /// <c>Ids(GameAttribute.ShroudTime)</c>, which does not require the session or fog readers.
    /// Does not check the phase of the tick or any particular player.</summary>
    [AnyThread]
    public static bool ShroudTimeRestoreAvailable
    {
        get
        {
            var t = CombatNative.V7;
            return t != null && t->ShroudTimeAvailable() != 0;
        }
    }

    /// <summary>In server Post, restore at most the missing whole seconds to this live player session. Capture the
    /// token with <see cref="PlayerStates.InputSessionOf"/> when selecting the collector. Expiry and death win.
    /// No work is queued. Consume a pickup only on a positive AppliedSeconds. Quarantine an Indeterminate attempt.</summary>
    /// <exception cref="InvalidOperationException">Called off the tick thread.</exception>
    /// <seealso cref="Attributes.Get(EntityId, GameAttribute)"/>
    [TickThreadOnly]
    [RequiresCapability(CombatCaps.ShroudRestore)]
    public static ShroudTimeGain RestoreShroudTime(PlayerInputSession collector, int seconds,
        ShroudTimeAreas areas = ShroudTimeAreas.Dangerous)
    {
        Services.RequireTickThread("Attributes.RestoreShroudTime");
        if (seconds <= 0) return new(ShroudTimeOutcome.InvalidAmount, 0, 0, 0, 0);
        if (areas == 0 || (areas & ~(ShroudTimeAreas.Dangerous | ShroudTimeAreas.Outside)) != 0)
            return new(ShroudTimeOutcome.AreaDenied, 0, 0, 0, 0);
        var t = CombatNative.V7;
        if (t == null || t->ShroudTimeAvailable() == 0) return default;
        var session = collector.Native;
        CombatNative.ShroudGain gain = default;
        var rc = t->RestoreShroudTimeBy(Services.CallerOwner, &session, seconds, (uint)areas, &gain);
        if (CombatNative.RefusedBeforeWrite(rc)) return default;
        if (rc != CombatNative.Ok || gain.Size != sizeof(CombatNative.ShroudGain) || gain.Outcome > ShroudTimeOutcome.Indeterminate ||
            (gain.Outcome == ShroudTimeOutcome.Applied
                ? gain.Before <= 0 || gain.After > gain.Maximum || gain.AppliedSeconds <= 0 ||
                  gain.AppliedSeconds > seconds || (long)gain.After - gain.Before != gain.AppliedSeconds
                : gain.AppliedSeconds != 0))
            return new(ShroudTimeOutcome.Indeterminate, 0, 0, 0, 0);
        if (gain.Outcome == ShroudTimeOutcome.Applied)
            Combat.Changed(collector.Entity, "Attribute.ShroudTime", gain.Before, gain.After);
        return new(gain.Outcome, gain.Before, gain.After, gain.Maximum, gain.AppliedSeconds);
    }
}
