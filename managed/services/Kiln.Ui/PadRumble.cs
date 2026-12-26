// SPDX-License-Identifier: MIT
// Controller rumble (since 0.2.0-dev.32.37, mod API 0.2.56; kiln#251): kiln.ui.input's rumble slots
// (native/core/abi/services/kiln_ui_input.h rumble_play .. game_rumble). Enshrouded on PC never sets the motors itself
// (docs/re/pad-rumble.md); Kiln drives them through the XInput library the game polls. The player's "Controller rumble"
// setting (LookSettings.Rumble) turns the game's own vibration sounds into rumble (Kiln.Audio GameRumble). Since
// 0.2.0-dev.33.3 (kiln#271) a wired DualSense, which the game reads through DirectInput, is a controller slot of its own:
// Kiln sets its motors over USB HID (native/services/ui/dualsense.h); PadRumbleState.Backend says which way a slot goes.
using System.Reflection;
using System.Runtime.CompilerServices;

namespace Kiln;

/// <summary>An effect <see cref="PadRumble.Play"/> started: pass it to <see cref="PadRumble.Stop"/>. The default (0) is no
/// effect (Play was refused, or rumble is not available here). Since 0.2.0-dev.32.37, mod API 0.2.56.</summary>
/// <param name="Value">kiln.ui.input's handle of the effect (0: none).</param>
public readonly record struct RumbleHandle(ulong Value)
{
    /// <summary>The handle names an effect that was started (it may have ended since).</summary>
    public bool IsValid => Value != 0;
}

/// <summary>A controller's motors as Kiln last set them (<see cref="PadRumble.State"/>). Since 0.2.0-dev.32.37, mod API
/// 0.2.56.</summary>
/// <param name="Controller">The logical controller slot, 0 to 3.</param>
/// <param name="Low">The low-frequency motor (the left, heavy one), 0 to 1: the strongest effect's value (0 when idle).</param>
/// <param name="High">The high-frequency motor (the right, light one), 0 to 1.</param>
/// <param name="Effects">The effects playing on this controller now (every mod's and Kiln's own).</param>
/// <param name="LastResult">The last XInput or USB write result for this controller: 0 (ERROR_SUCCESS), 1167
/// (ERROR_DEVICE_NOT_CONNECTED: no controller there), <see cref="uint.MaxValue"/> when Kiln never set it.</param>
/// <param name="Sets">How many times Kiln set this controller's motors since the game started.</param>
/// <remarks>Equality compares the six motor values (<see cref="Controller"/> through <see cref="Sets"/>), as it has since
/// 0.2.0-dev.32.37; <see cref="Backend"/> and <see cref="Reason"/> are not compared (compare them yourself). The hash is
/// the hash of the same six values. <c>Equals</c>, <c>==</c>, <c>!=</c>, <c>ToString</c> and <c>Deconstruct</c> are the ones
/// the compiler writes for a record struct (which cannot carry their own XML docs); <c>Deconstruct</c> gives the six motor
/// values in the order of the constructor.</remarks>
public readonly record struct PadRumbleState(int Controller, float Low, float High, int Effects, uint LastResult, ulong Sets)
{
    private readonly string? _reason;

    /// <summary>The slot and its current rumble backend for display. Always nonempty, including for a default state.</summary>
    public string DisplayName => $"controller {Controller} rumble: {Backend.DisplayName()}";

    /// <summary>Where this controller's rumble goes now: <see cref="PadBackend.XInput"/> (an Xbox controller, or one Steam
    /// Input presents as one), <see cref="PadBackend.DualSenseUsb"/> (a wired DualSense Kiln drives itself) or
    /// <see cref="PadBackend.None"/> (nothing there Kiln can reach; <see cref="Reason"/> says why). Since 0.2.0-dev.33.3.</summary>
    public PadBackend Backend { get; init; }

    /// <summary>What Kiln knows of this controller slot, in a sentence (never null): the controller there, or why rumble does
    /// not reach one (none connected, a DualSense over Bluetooth, Steam Input has it, ...). Since 0.2.0-dev.33.3.</summary>
    public string Reason
    {
        get => _reason ?? "";
        init => _reason = string.IsNullOrEmpty(value) ? null : value;  // "" and none are the same state
    }

    // Equal when the six motor values are (Controller through Sets), as since 0.2.0-dev.32.37: Backend and Reason are not compared.
    // These two carry no XML summary on purpose: the docs gate treats a struct as a record struct (and skips the members the
    // compiler writes for it: Equals(object), ==, !=, ToString, Deconstruct, which cannot carry docs) only while Equals(T) and
    // GetHashCode have none; the type's <remarks> says what they do.
    public bool Equals(PadRumbleState other) =>
        Controller == other.Controller && Low.Equals(other.Low) && High.Equals(other.High) && Effects == other.Effects &&
        LastResult == other.LastResult && Sets == other.Sets;

    // The hash of the six motor values (Equals(PadRumbleState)).
    public override int GetHashCode() => HashCode.Combine(Controller, Low, High, Effects, LastResult, Sets);
}

/// <summary>Where a controller's rumble (and touchpad) goes (<see cref="PadRumbleState.Backend"/>). Since 0.2.0-dev.33.3.</summary>
public enum PadBackend
{
    /// <summary>Nothing Kiln can reach is there.</summary>
    None = 0,
    /// <summary>XInput: an Xbox controller, or any controller Steam Input presents as one.</summary>
    XInput = 1,
    /// <summary>A Sony DualSense or DualSense Edge on USB, which Kiln drives over HID (the game reads it through DirectInput).</summary>
    DualSenseUsb = 2,
}

/// <summary><see cref="PadBackend"/>'s names for players. Since 0.2.0-dev.33.3.</summary>
public static class PadBackends
{
    /// <summary>The backend's name for a player ("XInput", "wired DualSense", "none"); never null.</summary>
    public static string DisplayName(this PadBackend backend) => backend switch
    {
        PadBackend.XInput => "XInput",
        PadBackend.DualSenseUsb => "wired DualSense",
        PadBackend.None => "none",
        _ => "unknown",
    };
}

/// <summary>
/// The game controllers' rumble motors: a mod plays effects (both motors at a strength, for a time, optionally fading
/// out). Enshrouded on PC never rumbles a controller itself; Kiln sets the motors through XInput, so an Xbox controller,
/// or any controller Steam Input presents to the game as one (a DualSense with Steam Input on), rumbles. Since
/// 0.2.0-dev.33.3 a DualSense or DualSense Edge plugged in by USB (which the game reads through DirectInput) rumbles too: Kiln
/// gives it a free controller slot (one no XInput controller has) and sets its motors itself. A DualSense over Bluetooth
/// and other PlayStation controllers without Steam Input have no motors Kiln reaches (<see cref="PadRumbleState.Reason"/>
/// says so).
/// <list type="bullet">
/// <item>Effects on one controller mix: each motor runs at the strongest effect's value; when the last effect ends, the
/// motors stop.</item>
/// <item>Effects belong to the mod that played them: <see cref="StopAll"/> ends the calling mod's, and they all end when the
/// mod unloads.</item>
/// <item>Kiln requests a stop while the game window is in the background, when it closes or when Kiln shuts down.
/// Effects keep their time and resume on focus if still live. Crash cleanup is best effort. A busy or disconnected
/// controller may miss the stop.</item>
/// <item>Kiln normally queues writes on the thread pool. If Windows cannot create the work item, the caller performs
/// the write and may wait for the device. <see cref="State"/> shows what was written last.</item>
/// <item>The player's "Controller rumble" setting (Settings, Kiln; off by default, as in the game on PC) is Kiln's own
/// mapping of the game's vibration sounds (<c>Audio.OnGamepadVibration</c> in Kiln.Audio); it does not gate a mod's
/// effects. <see cref="GameRumble"/> reads it.</item>
/// </list>
/// Game client only; on a dedicated server every call does nothing. Since 0.2.0-dev.32.37, mod API 0.2.56.
/// </summary>
/// <example><code>
/// // a short thump on the controller the player is using
/// PadRumble.Play(PadRumble.ActiveController, low: 0.8f, high: 0.3f, TimeSpan.FromMilliseconds(250), fade: true);
/// // a hum until stopped
/// var hum = PadRumble.Play(0, 0.2f, 0f, TimeSpan.Zero);
/// PadRumble.Stop(hum);
/// </code></example>
[ClientOnly]
[AnyThread]
public static unsafe class PadRumble
{
    /// <summary>The capability row of the wired DualSense backend: available while a DualSense or DualSense Edge on USB has
    /// a controller slot Kiln sets the motors of (<see cref="PadBackend.DualSenseUsb"/>). Since 0.2.0-dev.33.3.</summary>
    public const string UsbCapability = "ui.pad_rumble.usb";

    /// <summary>The controller the player last moved (a stick off centre, a button, a trigger).
    /// Falls back to XInput's active or first connected slot, then the first wired DualSense, then slot 0.
    /// This is kiln.ui.input's <c>KILN_UI_PAD_ACTIVE</c>.</summary>
    public const int ActiveController = -1;

    /// <summary>True where effects reach the motors: a game client whose Kiln has kiln.ui.input's rumble (0.2.0-dev.32.37)
    /// and an XInput library is loaded, or (0.2.0-dev.33.3) a wired DualSense is open. Check State for a specific slot. Any thread.</summary>
    public static bool Available
    {
        get
        {
            if (!UiNative.InputHasRumble) return false;
            UiNative.RumbleState s = default;
            s.Size = (uint)sizeof(UiNative.RumbleState);
            return UiNative.Input->RumbleStateFn(0, &s) == UiNative.Ok;
        }
    }

    /// <summary>
    /// Starts an effect on <paramref name="controller"/>: the low-frequency motor at <paramref name="low"/> and the
    /// high-frequency one at <paramref name="high"/> (0 to 1, clamped) for <paramref name="duration"/>, falling linearly to 0
    /// over it when <paramref name="fade"/> is set. Any thread.
    /// </summary>
    /// <param name="controller">0 to 3, or <see cref="ActiveController"/>.</param>
    /// <param name="low">The low-frequency (left, heavy) motor, 0 to 1.</param>
    /// <param name="high">The high-frequency (right, light) motor, 0 to 1.</param>
    /// <param name="duration">How long, in whole milliseconds (a part of one counts as one); <see cref="TimeSpan.Zero"/>:
    /// until <see cref="Stop"/> (not with <paramref name="fade"/>).</param>
    /// <param name="fade">Both motors fall linearly from the strengths given to 0 over <paramref name="duration"/>.</param>
    /// <returns>The effect, or the default handle where rumble is not available or Kiln refused it (the mod is unloading). A
    /// late call (your mod has unloaded: its own thread, a timer or an await that resumes after the unload) plays nothing and gets the
    /// default handle (since 1.0).</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="controller"/> is not 0 to 3 or
    /// <see cref="ActiveController"/>; <paramref name="duration"/> is negative; a strength is not a number.</exception>
    /// <exception cref="ArgumentException"><paramref name="fade"/> with a zero <paramref name="duration"/>.</exception>
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static RumbleHandle Play(int controller, float low, float high, TimeSpan duration, bool fade = false)
    {
        if (controller != ActiveController)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(controller);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(controller, PadInput.Controllers - 1);
        }
        if (float.IsNaN(low)) throw new ArgumentOutOfRangeException(nameof(low), low, "not a number");
        if (float.IsNaN(high)) throw new ArgumentOutOfRangeException(nameof(high), high, "not a number");
        ArgumentOutOfRangeException.ThrowIfLessThan(duration, TimeSpan.Zero);
        var ms = Milliseconds(duration);
        if (fade && ms == 0) throw new ArgumentException("a fading effect needs a duration", nameof(duration));
        if (!UiNative.InputHasRumble) return default;
        var r = new UiNative.Rumble
        {
            Size = (uint)sizeof(UiNative.Rumble),
            Controller = controller == ActiveController ? UiNative.PadActive : (uint)controller,
            Low = low,
            High = high,
            DurationMs = ms,
            Flags = fade ? UiNative.RumbleFade : 0,
        };
        var handle = 0UL;
        var calling = Assembly.GetCallingAssembly();
        if (!UiModCalls.TryThreadsMod("PadRumble.Play", out var mod)) return default;  // a late call plays nothing, not even as Kiln's own
        mod ??= ModAttribution.Calling("PadRumble.Play", calling);
        if (UiModCalls.Late("PadRumble.Play", mod)) return default;
        if (mod is not null && !Watch(mod)) return default;
        var rc = UiNative.Input->RumblePlay(UiModCalls.OwnerId(mod), &r, &handle);
        if (rc != UiNative.Ok) return default;
        if (mod is { Unloading: true } or { Alive: false })
        {
            // The retirement callback may have run before this worker entered the native mixer.
            UiNative.Input->RumbleStop(handle);
            return default;
        }
        return new RumbleHandle(handle);
    }

    /// <summary>Ends <paramref name="effect"/> at once: its controller's motors follow its other effects, or stop. False when
    /// it is not playing (it ended, was stopped, its mod unloaded) or rumble is not available. Any thread.</summary>
    public static bool Stop(RumbleHandle effect)
    {
        if (!effect.IsValid || !UiNative.InputHasRumble) return false;
        return UiNative.Input->RumbleStop(effect.Value) == UiNative.Ok;
    }

    /// <summary>Ends every effect the calling mod plays; how many. A late call (your mod has unloaded: its own thread, a timer or an await that resumes after the unload)
    /// ends nothing, not even Kiln's own effects, and answers 0 (since 1.0). Any thread.</summary>
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static int StopAll()
    {
        if (!UiNative.InputHasRumble) return 0;
        var calling = Assembly.GetCallingAssembly();
        if (!ModContext.TryCaller("PadRumble.StopAll", out var mod)) return 0;
        mod ??= ModAttribution.Calling("PadRumble.StopAll", calling);
        if (ModContext.LateCall("PadRumble.StopAll", mod)) return 0;
        return (int)UiNative.Input->RumbleStopOwner(UiModCalls.OwnerId(mod));
    }

    /// <summary>Controller <paramref name="controller"/>'s motors as Kiln last set them, where its rumble goes
    /// (<see cref="PadRumbleState.Backend"/>) and why (<see cref="PadRumbleState.Reason"/>); zeros,
    /// <see cref="uint.MaxValue"/> as the last result and <see cref="PadBackend.None"/> where rumble is not available. Any
    /// thread.</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="controller"/> is not 0 to 3.</exception>
    public static PadRumbleState State(int controller)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(controller);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(controller, PadInput.Controllers - 1);
        if (!UiNative.InputHasRumble) return Unavailable(controller, NoRumbleHere);
        UiNative.RumbleState s = default;
        s.Size = (uint)sizeof(UiNative.RumbleState);
        var rc = UiNative.Input->RumbleStateFn((uint)controller, &s);
        if (rc != UiNative.Ok && rc != UiNative.Unavailable) return Unavailable(controller, NoRumbleHere);
        // UNAVAILABLE still fills it. A Kiln before 0.2.0-dev.33.3 has XInput only and leaves Backend and Slot 0.
        PadBackend backend;
        string reason;
        if (UiNative.Input->Header.Size < UiNative.InputTouchSize)
        {
            backend = rc == UiNative.Ok ? PadBackend.XInput : PadBackend.None;
            reason = rc == UiNative.Ok ? "XInput (this Kiln has no wired DualSense backend)" : NoRumbleHere;
        }
        else
        {
            backend = s.Backend switch
            {
                UiNative.PadBackendXInput => PadBackend.XInput,
                UiNative.PadBackendDualSenseUsb => PadBackend.DualSenseUsb,
                _ => PadBackend.None,
            };
            reason = rc == UiNative.Ok || s.Slot != UiNative.PadSlotAbsent ? SlotReason(backend, s.Slot) : NoRumbleHere;
        }
        return new PadRumbleState(controller, s.Low, s.High, (int)s.Effects, s.LastResult, s.Sets) { Backend = backend, Reason = reason };
    }

    private const string NoRumbleHere =
        "rumble is not available here (a game client whose Kiln has controller rumble, with XInput or a wired DualSense)";

    private static PadRumbleState Unavailable(int controller, string reason) =>
        new(controller, 0, 0, 0, uint.MaxValue, 0) { Backend = PadBackend.None, Reason = reason };

    /// <summary>A controller slot in a sentence (kiln_ui_input.h KILN_UI_PAD_SLOT_*), for rumble and the touchpad.</summary>
    internal static string SlotReason(PadBackend backend, uint slot) => (backend, slot) switch
    {
        (PadBackend.DualSenseUsb, _) => "a wired DualSense (USB): Kiln sets its motors",
        (PadBackend.XInput, UiNative.PadSlotReady) => "an XInput controller (an Xbox controller, or one Steam Input presents as one)",
        (_, UiNative.PadSlotOccupied) => "Steam overlay and an XInput controller detected. Kiln leaves this DualSense to Steam",
        (_, UiNative.PadSlotUnsupported) => "a Sony controller Kiln does not drive (a DualSense or DualSense Edge on USB is)",
        (_, UiNative.PadSlotBluetooth) =>
            "a DualSense over Bluetooth: Kiln reaches a DualSense on USB only and never switches the controller's mode",
        (_, UiNative.PadSlotDisconnected) => "its wired DualSense was unplugged or stopped answering",
        _ => "no controller here",
    };

    /// <summary>The player's "Controller rumble" setting (Settings, Kiln): Kiln turns the game's own vibration sounds into
    /// rumble. Off by default (Enshrouded has rumble off on PC); false where rumble is not available. Read only: it is the
    /// player's choice. Any thread.</summary>
    public static bool GameRumble => UiNative.InputHasRumble && UiNative.Input->GameRumble(null) != 0;

    /// <summary>The setting's strength (0 to 2; 1: as the game's sounds ask), 0 where rumble is not available.</summary>
    internal static float GameRumbleStrength
    {
        get
        {
            if (!UiNative.InputHasRumble) return 0;
            var strength = 0f;
            return UiNative.Input->GameRumble(&strength) != 0 ? strength : 0;
        }
    }

    /// <summary>A duration in whole milliseconds for kiln.ui.input: a part of one counts as one (a positive duration never
    /// becomes 0, "until stopped"), at most uint.MaxValue.</summary>
    internal static uint Milliseconds(TimeSpan duration)
    {
        if (duration <= TimeSpan.Zero) return 0;
        var ms = Math.Ceiling(duration.TotalMilliseconds);
        return ms >= uint.MaxValue ? uint.MaxValue : (uint)ms;
    }

    private static readonly HashSet<ModContext> Watched = new(ReferenceEqualityComparer.Instance);

    /// <summary>Makes the rumble and trigger effects of this mod end when it unloads, whatever thread started them. False: the
    /// mod is already unloading.</summary>
    internal static bool Watch(ModContext mod)
    {
        if (mod.Unloading || !mod.Alive) return false;
        lock (Watched)
        {
            // a mod that is gone gets no subscription (it would never run): its caller plays nothing
            if (!Watched.Contains(mod))
            {
                if (!mod.TryOnRetiring(() =>
                    {
                        if (UiNative.InputHasRumble) UiNative.Input->RumbleStopOwner(mod.Owner);
                        if (UiNative.InputHasTriggers) UiNative.Input->TriggerStopOwner(mod.Owner);
                        lock (Watched) Watched.Remove(mod);
                    }))
                    return false;
                Watched.Add(mod);
            }
            if (mod.Alive && !mod.Unloading) return true;
            if (!mod.Alive) Watched.Remove(mod);  // retirement may have already taken its callback snapshot
            return false;
        }
    }

    /// <summary>Tests: forget the mods watched.</summary>
    internal static void ResetForTests()
    {
        lock (Watched) Watched.Clear();
    }
}
