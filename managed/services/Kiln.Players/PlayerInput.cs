// SPDX-License-Identifier: MIT
using System.Numerics;
using System.Runtime.InteropServices;

namespace Kiln;

/// <summary>Fields supported by the build or present on one server input sample.</summary>
[Flags]
public enum PlayerInputFields : uint
{
    /// <summary>No fields are available.</summary>
    None = 0,

    /// <summary>The player's local movement axes are available.</summary>
    Move = 1 << 0,

    /// <summary>The camera's forward direction is available.</summary>
    Look = 1 << 1,

    /// <summary>The game's Jump action state is available.</summary>
    Jump = 1 << 2,

    /// <summary>The game's Sprint action state is available.</summary>
    Sprint = 1 << 3,

    /// <summary>The game's Sneak action state is available.</summary>
    Sneak = 1 << 4,

    /// <summary>The second button's state is available (see <see cref="PlayerInputButtons.SecondaryButton"/>). Since mod API
    /// 0.2.80 (0.2.0-dev.33.37).</summary>
    SecondaryButton = 1 << 5,
}

/// <summary>Typed action bits. Look at the corresponding field of <see cref="PlayerInputSample.Fields"/> before
/// interpreting an up button or missing edge.</summary>
[Flags]
public enum PlayerInputButtons : uint
{
    /// <summary>No actions in this mask.</summary>
    None = 0,

    /// <summary>The game's Jump action.</summary>
    Jump = (uint)PlayerInputFields.Jump,

    /// <summary>The game's Sprint action.</summary>
    Sprint = (uint)PlayerInputFields.Sprint,

    /// <summary>The game's Sneak action.</summary>
    Sneak = (uint)PlayerInputFields.Sneak,

    /// <summary>The player's right mouse button (the input of the game's <c>Block</c> binding) with keyboard and mouse, or
    /// the controller's aim trigger (<c>RangedCombatArm</c>), whatever is in the hand: the server's read of
    /// <c>GameAction.SecondaryButton</c>. Since mod API 0.2.80 (0.2.0-dev.33.37).</summary>
    SecondaryButton = (uint)PlayerInputFields.SecondaryButton,
}

/// <summary>Usability of the sample at the time of the read.</summary>
public enum PlayerInputStatus : uint
{
    /// <summary>The reader or all sample fields are unavailable.</summary>
    Unavailable = 0,
    /// <summary>The session is no longer current, or it has no recent input.</summary>
    Stale = 1,
    /// <summary>One or more fields are recent. A fresh zero movement vector with Move present is neutral.</summary>
    Fresh = 2,
}

/// <summary>Where the server obtained the input.</summary>
public enum PlayerInputSource : uint
{
    /// <summary>No sample origin is known.</summary>
    None = 0,

    /// <summary>Input the game accepted for the player connection.</summary>
    Replicated = 1,

    /// <summary>Input written by the dedicated lab bot producer.</summary>
    Synthetic = 2,
}

/// <summary>Identifies one player connection in one server world. It expires on disconnect or world replacement.</summary>
public readonly record struct PlayerInputSession
{
    internal PlayerInputSession(PlayerStates.Native.InputSessionData data) => Native = data;
    internal PlayerStates.Native.InputSessionData Native { get; }
    internal uint Peer => Native.Peer;
    internal uint Connection => Native.Connection;
    /// <summary>The reusable entity ID. Use the complete session token for input reads.</summary>
    public EntityId Entity => new(Native.Entity);
}

/// <summary>An immutable server input snapshot. Fields say which values are known. Stale and unavailable samples carry zero controls.</summary>
/// <param name="Status">Whether the input is fresh, stale, or unavailable.</param>
/// <param name="Source">The origin of the most recent sample of this session, when known.</param>
/// <param name="Fields">Which values in the current sample are known.</param>
/// <param name="SampleStep">The step at which the server observed the last sample, or zero if it has seen none.</param>
/// <param name="ReadStep">The server step of the read, or zero without a usable server input reader.</param>
/// <param name="Move">Local right (X) and forward (Y), clamped to unit length.</param>
/// <param name="Look">The camera's unit forward vector in world space.</param>
/// <param name="Held">Current held actions. A button must be observed up after a join or interruption before it can become held.</param>
/// <param name="Pressed">Up-to-down edges for the current sample. Deduplicate by SampleStep across Pre and Post reads.</param>
/// <param name="Released">Down-to-up edges for the current sample. An interruption clears held actions without emitting releases.</param>
public readonly record struct PlayerInputSample(
    PlayerInputStatus Status, PlayerInputSource Source, PlayerInputFields Fields, ulong SampleStep, ulong ReadStep,
    Vector2 Move, Vector3 Look, PlayerInputButtons Held, PlayerInputButtons Pressed, PlayerInputButtons Released)
{
    /// <summary>Server steps elapsed since the sample was observed, or null if it has not been observed.</summary>
    public ulong? AgeSteps => SampleStep != 0 && ReadStep >= SampleStep ? ReadStep - SampleStep : null;
}

public static unsafe partial class PlayerStates
{
    // Original kiln.playerstate v1 prefix through ClientActionCancel (136 B on 64-bit).
    // Later slots (ClientActionHold..ReadInput, gear visibility) are size-checked individually via Native.Has.
    [StructLayout(LayoutKind.Sequential)]
    private struct BaseTable
    {
        public ServiceHeader Header;
        public nint GetStatus, GetSourceInfo, EnumEntry, Scan, GetEquipment, EquipmentSlotName, GetBuffs, SlotItem,
            GetItemInfo, SequenceName, CancelAction, LabUseItem, LocalPlayer, ClientActionInfo, ClientActionBytes,
            ClientActionCancel;
    }

    /// <summary>The fields the server input reader can obtain on this build. Check each sample's Fields for its usable values.</summary>
    [AnyThread]
    public static PlayerInputFields InputFields
    {
        get
        {
            var t = T;
            return Native.Has(t, &t->InputFields) && t->InputFields != null
                ? (PlayerInputFields)t->InputFields()
                : PlayerInputFields.None;
        }
    }

    /// <summary>Captures the current server connection for an entity. Null if no in-game connection exists or the input
    /// reader is unavailable. Capture once when accepting a driver and retain the returned token for later reads.</summary>
    /// <exception cref="InvalidOperationException">Called off the world's thread.</exception>
    [ServerOnly, TickThreadOnly]
    public static PlayerInputSession? InputSessionOf(EntityId player)
    {
        Game.AssertTickThread();
        var t = T;
        if (!Native.Has(t, &t->InputSession) || t->InputSession == null || player.IsNone) return null;
        Native.InputSessionData session = default;
        var rc = t->InputSession(player.Value, &session);
        return rc == Native.Ok ? new PlayerInputSession(session) : null;
    }

    /// <summary>Reads the latest server input for this connection. Pre sees the previously completed step's sample;
    /// Post sees the current step's sample if input arrived. Every reader sees the same edges, without consuming them.</summary>
    /// <exception cref="InvalidOperationException">Called off the world's thread.</exception>
    [ServerOnly, TickThreadOnly]
    public static PlayerInputSample InputOf(PlayerInputSession session)
    {
        Game.AssertTickThread();
        var t = T;
        if (!Native.Has(t, &t->ReadInput) || t->ReadInput == null) return default;
        var identity = session.Native;
        Native.InputSampleData sample = new() { Size = (uint)sizeof(Native.InputSampleData) };
        if (t->ReadInput(&identity, &sample) != Native.Ok) return default;
        return new((PlayerInputStatus)sample.Status, (PlayerInputSource)sample.Source, (PlayerInputFields)sample.Fields,
            sample.SampleStep, sample.ReadStep, new(sample.MoveX, sample.MoveY), new(sample.LookX, sample.LookY, sample.LookZ),
            (PlayerInputButtons)sample.Held, (PlayerInputButtons)sample.Pressed, (PlayerInputButtons)sample.Released);
    }
}
