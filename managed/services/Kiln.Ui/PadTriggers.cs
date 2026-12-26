// SPDX-License-Identifier: MIT
// Adaptive triggers of a wired DualSense for client mods (1.0.0, issue 401), over kiln.ui.input's trigger_play ..
// game_trigger_read (native/core/abi/services/kiln_ui_input.h). A mod can set its own effects on L2 and R2, and can listen
// to the effect that the game requests. The two work without each other.
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Kiln;

/// <summary>One of a DualSense's two adaptive triggers. Since 1.0.0.</summary>
public enum PadTrigger
{
    /// <summary>The left trigger.</summary>
    L2 = 0,
    /// <summary>The right trigger.</summary>
    R2 = 1,
}

/// <summary>The kind of effect on an adaptive trigger. Since 1.0.0.</summary>
public enum PadTriggerEffectKind
{
    /// <summary>No effect.</summary>
    None = 0,
    /// <summary>Pushes back from the start zone on.</summary>
    Resistance = 1,
    /// <summary>Pushes back between two zones and then gives way.</summary>
    Weapon = 2,
    /// <summary>Vibrates from the start zone on.</summary>
    Vibration = 3,
}

/// <summary>An effect for <see cref="PadTriggers.Set"/>. Make one with <see cref="Resistance"/>, <see cref="Weapon"/> or
/// <see cref="Vibration"/>. The travel of a trigger has 10 zones, 0 (released) to 9 (fully pulled), and an effect has 8
/// strengths, 1 to 8. <see cref="PadTriggers.Set"/> refuses the default value. Since 1.0.0.</summary>
public readonly record struct PadTriggerEffect
{
    /// <summary>The effect chosen by the mod.</summary>
    public PadTriggerEffectKind Kind { get; private init; }
    /// <summary>First zone of the effect, 0 to 9.</summary>
    public int Start { get; private init; }
    /// <summary>Last zone of a weapon effect, or 0 for the other kinds.</summary>
    public int End { get; private init; }
    /// <summary>The strength of the effect, 1 to 8.</summary>
    public int Strength { get; private init; }
    /// <summary>Vibrations per second, or 0 for the other kinds.</summary>
    public int Hz { get; private init; }

    /// <summary>The trigger pushes back from zone <paramref name="start"/> on.</summary>
    /// <param name="start">0 to 9.</param>
    /// <param name="strength">1 to 8.</param>
    /// <exception cref="ArgumentOutOfRangeException">A value is outside its range.</exception>
    public static PadTriggerEffect Resistance(int start, int strength) => new()
    {
        Kind = PadTriggerEffectKind.Resistance,
        Start = InRange(start, 0, 9, nameof(start)),
        Strength = InRange(strength, 1, 8, nameof(strength)),
    };

    /// <summary>The trigger pushes back from zone <paramref name="start"/> to zone <paramref name="end"/>, then gives way,
    /// like the trigger of a gun.</summary>
    /// <remarks>Use zones 2 through 8 for the usual feel. Kiln warns once about other zones and still sends them.
    /// A controller may ignore them.</remarks>
    /// <param name="start">0 to 8.</param>
    /// <param name="end"><paramref name="start"/> + 1 to 9.</param>
    /// <param name="strength">1 to 8.</param>
    /// <exception cref="ArgumentOutOfRangeException">A value is outside its range.</exception>
    public static PadTriggerEffect Weapon(int start, int end, int strength) => new()
    {
        Kind = PadTriggerEffectKind.Weapon,
        Start = InRange(start, 0, 8, nameof(start)),
        End = InRange(end, start + 1, 9, nameof(end)),
        Strength = InRange(strength, 1, 8, nameof(strength)),
    };

    /// <summary>The trigger vibrates from zone <paramref name="start"/> on.</summary>
    /// <param name="start">0 to 9.</param>
    /// <param name="strength">1 to 8.</param>
    /// <param name="hz">Vibrations per second, 1 to 255.</param>
    /// <exception cref="ArgumentOutOfRangeException">A value is outside its range.</exception>
    public static PadTriggerEffect Vibration(int start, int strength, int hz) => new()
    {
        Kind = PadTriggerEffectKind.Vibration,
        Start = InRange(start, 0, 9, nameof(start)),
        Strength = InRange(strength, 1, 8, nameof(strength)),
        Hz = InRange(hz, 1, 255, nameof(hz)),
    };

    /// <summary>The effect as text, for example "resistance from zone 2, strength 5".</summary>
    public override string ToString() => Kind switch
    {
        PadTriggerEffectKind.Resistance => $"resistance from zone {Start}, strength {Strength}",
        PadTriggerEffectKind.Weapon => $"weapon from zone {Start} to {End}, strength {Strength}",
        PadTriggerEffectKind.Vibration => $"vibration from zone {Start}, strength {Strength}, {Hz} Hz",
        _ => "no effect",
    };

    private static int InRange(int value, int least, int most, string name)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(value, least, name);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(value, most, name);
        return value;
    }
}

/// <summary>Identifies an effect for <see cref="PadTriggers.Stop"/>. <see cref="PadTriggers.Set"/> returns the default value
/// when it started no effect. Since 1.0.0.</summary>
/// <param name="Value">kiln.ui.input's handle, 0 when no effect was started.</param>
public readonly record struct TriggerHandle(ulong Value)
{
    /// <summary>True: an effect was started. It can have ended since.</summary>
    public bool IsValid => Value != 0;
}

/// <summary>The state of a controller's adaptive triggers, from <see cref="PadTriggers.State"/>. Since 1.0.0.</summary>
/// <param name="Controller">The controller slot, 0 to 3.</param>
/// <param name="Available">True: a wired DualSense is in this slot, and effects reach its triggers.</param>
/// <param name="L2">True: L2 plays an effect.</param>
/// <param name="R2">True: R2 plays an effect.</param>
/// <param name="Effects">The number of effects of all mods on both triggers, including those that wait behind a newer
/// one.</param>
public readonly record struct PadTriggerState(int Controller, bool Available, bool L2, bool R2, int Effects)
{
    private readonly string? _reason;

    /// <summary>Says why effects reach the triggers or not, for example because the DualSense is connected over Bluetooth or
    /// left to Steam Input. Never null.</summary>
    public string Reason
    {
        get => _reason ?? "";
        init => _reason = string.IsNullOrEmpty(value) ? null : value;
    }

    /// <summary>The state as text, for example "controller 0 triggers: ready".</summary>
    public string DisplayName =>
        $"controller {Controller.ToString(CultureInfo.InvariantCulture)} triggers: {(Available ? "ready" : "not available")}";
}

/// <summary>An adaptive trigger effect that the game requests (<see cref="PadTriggers.OnGameEffect"/>), with the game's own
/// names. The game gives no strength, and does not say which trigger the effect is for. Since 1.0.0.</summary>
public enum GameTriggerEffect
{
    /// <summary>No effect. This is also the value while the player uses mouse and keyboard, in the pause menu, at the title,
    /// while a world loads, and without a player.</summary>
    None = 0,
    /// <summary>The player holds a bow that is not fully drawn. The game requests this as soon as the bow is in the hand, so it
    /// does not show that the player started to draw.</summary>
    BowCharging = 1,
    /// <summary>The bow is fully drawn. A quick shot skips this.</summary>
    BowChargingComplete = 2,
    /// <summary>The bow shoots. The game requests this only for a moment.</summary>
    BowFire = 3,
    /// <summary>The game's SpellCharging. The game can request this for many seconds, and
    /// <see cref="SpellChargingComplete"/> does not always follow.</summary>
    SpellCharging = 4,
    /// <summary>A spell is fully charged.</summary>
    SpellChargingComplete = 5,
    /// <summary>A spell is cast.</summary>
    SpellFire = 6,
    /// <summary>A spell is channelled.</summary>
    SpellChannelling = 7,
    /// <summary>The game's SpecialAbility_Idle. The game requests this while the player holds a melee weapon, and for a moment
    /// before and after a bow shot.</summary>
    SpecialAbilityIdle = 8,
    /// <summary>The game's SpecialAbility_Charging.</summary>
    SpecialAbilityCharging = 9,
    /// <summary>The game's SpecialAbility_Fire.</summary>
    SpecialAbilityFire = 10,
    /// <summary>The game's Fishing_Idle.</summary>
    FishingIdle = 11,
    /// <summary>The game's Fishing_Charging.</summary>
    FishingCharging = 12,
    /// <summary>The game's Fishing_Casting.</summary>
    FishingCasting = 13,
    /// <summary>The game's Fishing_FishHooked.</summary>
    FishingFishHooked = 14,
    /// <summary>The game's Fishing_ReelIn.</summary>
    FishingReelIn = 15,
}

/// <summary>A change of the game's requested trigger effect or of the player's setting, for
/// <see cref="PadTriggers.OnGameEffect"/>. Since 1.0.0.</summary>
/// <param name="Effect">The effect that the game requests from now on.</param>
/// <param name="Enabled">False: the player turned adaptive triggers off in the game's settings. Kiln still plays the effects
/// that a mod sets, so the mod must respect this setting itself.</param>
public sealed record GameTriggerChange(GameTriggerEffect Effect, bool Enabled)
{
    /// <summary>True: changes before this one were lost, because more than 64 came since the last call.</summary>
    public bool Gap { get; init; }

    /// <summary>The number of this change. It rises with each change and is never 0.</summary>
    public ulong Sequence { get; init; }

    /// <summary>When Kiln saw the change, in milliseconds since Windows started (GetTickCount64).</summary>
    public ulong TimeMs { get; init; }

    /// <summary>The change as text, for example "game trigger effect: BowFire".</summary>
    public string DisplayName => $"game trigger effect: {Effect}{(Enabled ? "" : " (off in the settings)")}";
}

/// <summary>
/// Sets effects on the adaptive triggers of a DualSense or DualSense Edge that is connected by USB, and reports the effect that
/// the game requests. Enshrouded requests effects for bows, spells and fishing, but does not play them on PC. Kiln does not
/// play them either: a mod can do that.
/// <list type="bullet">
/// <item>A trigger plays its newest effect. When that effect ends, the newest of the remaining effects plays again. To replace
/// an effect, set the new one first and then stop the old one. In the other order the trigger goes loose for a moment.</item>
/// <item>Effects end when the mod unloads or a client world starts or stops. <see cref="StopAll"/> ends them earlier.</item>
/// <item>Kiln releases the triggers while the game window is in the background, when it closes, when Kiln shuts down, and while
/// the controller is left to Steam. The time of an effect continues meanwhile. An effect that has not ended then plays
/// again.</item>
/// <item>Rumble (<see cref="PadRumble"/>) and trigger effects play at the same time.</item>
/// </list>
/// Game client only; on a dedicated server <see cref="Set"/> does nothing. Since 1.0.0.
/// </summary>
/// <example><code>
/// // resistance on R2 while the player holds a bow
/// IDisposable? game;
/// TriggerHandle bow;
/// public void OnLoad() => game = PadTriggers.OnGameEffect(c =&gt;
/// {
///     var old = bow;
///     bow = c is { Enabled: true, Effect: GameTriggerEffect.BowCharging or GameTriggerEffect.BowChargingComplete }
///         ? PadTriggers.Set(PadRumble.ActiveController, PadTrigger.R2, PadTriggerEffect.Resistance(start: 2, strength: 4), TimeSpan.Zero)
///         : default;
///     PadTriggers.Stop(old);  // after Set: the trigger does not go loose in between
/// });
/// public void OnUnload() => game?.Dispose();
/// </code></example>
[ClientOnly]
[AnyThread]
public static unsafe class PadTriggers
{
    /// <summary>The capability of <see cref="Set"/>: available while a wired DualSense is connected that Kiln can use.</summary>
    public const string UsbCapability = "ui.pad_triggers.usb";

    /// <summary>The capability of <see cref="OnGameEffect"/>: available when Kiln can read the requested effect in this game
    /// build. It needs no DualSense.</summary>
    public const string GameCapability = "ui.pad_triggers.game";

    internal const string NoTriggerTable = "this Kiln has no adaptive triggers (1.0.0 and later have them)";
    private const string NoBackend =
        "no wired DualSense backend here: a game client with its window and Windows' HID library drives one";

    /// <summary>
    /// Starts an effect on a trigger. It plays instead of the older effects on that trigger until it ends. If no wired DualSense
    /// is in that controller slot, the effect waits until one connects (see <see cref="State"/>). Any thread.
    /// </summary>
    /// <param name="controller">0 to 3, or <see cref="PadRumble.ActiveController"/>.</param>
    /// <param name="trigger">L2 or R2.</param>
    /// <param name="effect">What the trigger does.</param>
    /// <param name="duration">How long the effect lasts, rounded up to whole milliseconds up to <see cref="uint.MaxValue"/>.
    /// Use <see cref="TimeSpan.Zero"/> to hold it until stopped, mod unload or world change.</param>
    /// <returns>The handle of the effect. The default handle when no effect was started: Kiln can't use a DualSense here (not a
    /// game client with its window, Wine/Proton, an older Kiln), or the mod is unloading or has unloaded.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="controller"/> is not 0 to 3 or
    /// <see cref="PadRumble.ActiveController"/>; <paramref name="trigger"/> is not L2 or R2; <paramref name="duration"/> is
    /// negative.</exception>
    /// <exception cref="ArgumentException"><paramref name="effect"/> is the default value.</exception>
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static TriggerHandle Set(int controller, PadTrigger trigger, PadTriggerEffect effect, TimeSpan duration)
    {
        if (controller != PadRumble.ActiveController)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(controller);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(controller, PadInput.Controllers - 1);
        }
        if (trigger is not (PadTrigger.L2 or PadTrigger.R2)) throw new ArgumentOutOfRangeException(nameof(trigger), trigger, "not L2 or R2");
        if (effect.Kind == 0) throw new ArgumentException("the default value is no effect: make one with PadTriggerEffect.Resistance, Weapon or Vibration", nameof(effect));
        ArgumentOutOfRangeException.ThrowIfLessThan(duration, TimeSpan.Zero);
        if (!UiNative.InputHasTriggers) return default;
        var t = new UiNative.Trigger
        {
            Size = (uint)sizeof(UiNative.Trigger),
            Controller = controller == PadRumble.ActiveController ? UiNative.PadActive : (uint)controller,
            Which = (uint)trigger,
            Effect = (uint)effect.Kind,
            Start = (uint)effect.Start,
            End = (uint)effect.End,
            Strength = (uint)effect.Strength,
            Hz = (uint)effect.Hz,
            DurationMs = PadRumble.Milliseconds(duration),
        };
        var calling = Assembly.GetCallingAssembly();
        // The mod of this thread has unloaded: do not start an effect in Kiln's name.
        if (!UiModCalls.TryThreadsMod("PadTriggers.Set", out var mod)) return default;
        mod ??= ModAttribution.Calling("PadTriggers.Set", calling);
        if (UiModCalls.Late("PadTriggers.Set", mod)) return default;
        if (mod is not null && !PadRumble.Watch(mod)) return default;
        var handle = 0UL;
        if (UiNative.Input->TriggerPlay(UiModCalls.OwnerId(mod), &t, &handle) != UiNative.Ok) return default;
        if (mod is { Unloading: true } or { Alive: false })
        {
            // The mod started to unload during this call. Its cleanup may have missed the new effect, so stop the effect here.
            UiNative.Input->TriggerStop(handle);
            return default;
        }
        return new TriggerHandle(handle);
    }

    /// <summary>Reads back a live effect, even while another effect plays or the controller is unplugged. Returns the
    /// resolved controller slot and the original duration in whole milliseconds. Returns false after the effect ends or
    /// when this Kiln cannot read it. Any thread. Since 1.0.0.</summary>
    public static bool TryGet(TriggerHandle handle, out int controller, out PadTrigger trigger, out PadTriggerEffect effect, out TimeSpan duration)
    {
        controller = default;
        trigger = default;
        effect = default;
        duration = default;
        if (!handle.IsValid) return false;
        var input = UiNative.Input;
        if (input == null || input->Header.Size < UiNative.InputTriggerGetSize || input->TriggerGet == null) return false;
        var t = new UiNative.Trigger { Size = (uint)sizeof(UiNative.Trigger) };
        if (input->TriggerGet(handle.Value, &t) != UiNative.Ok) return false;
        effect = t.Effect switch
        {
            UiNative.TriggerResistance => PadTriggerEffect.Resistance((int)t.Start, (int)t.Strength),
            UiNative.TriggerWeapon => PadTriggerEffect.Weapon((int)t.Start, (int)t.End, (int)t.Strength),
            UiNative.TriggerVibration => PadTriggerEffect.Vibration((int)t.Start, (int)t.Strength, (int)t.Hz),
            _ => default,
        };
        if (effect.Kind == PadTriggerEffectKind.None) return false;
        controller = (int)t.Controller;
        trigger = (PadTrigger)t.Which;
        duration = TimeSpan.FromMilliseconds(t.DurationMs);
        return true;
    }

    /// <summary>Ends an effect. The trigger then plays the newest of its remaining effects, or is released. Returns false when
    /// the effect had already ended. Any thread.</summary>
    public static bool Stop(TriggerHandle effect)
    {
        if (!effect.IsValid || !UiNative.InputHasTriggers) return false;
        return UiNative.Input->TriggerStop(effect.Value) == UiNative.Ok;
    }

    /// <summary>Ends all trigger effects of the calling mod, and returns their number. Returns 0 if the mod has already
    /// unloaded. Any thread.</summary>
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static int StopAll()
    {
        if (!UiNative.InputHasTriggers) return 0;
        var calling = Assembly.GetCallingAssembly();
        if (!ModContext.TryCaller("PadTriggers.StopAll", out var mod)) return 0;
        mod ??= ModAttribution.Calling("PadTriggers.StopAll", calling);
        if (ModContext.LateCall("PadTriggers.StopAll", mod)) return 0;
        return (int)UiNative.Input->TriggerStopOwner(UiModCalls.OwnerId(mod));
    }

    /// <summary>Says whether effects reach the triggers of a controller slot, why (<see cref="PadTriggerState.Reason"/>), and
    /// which trigger plays one. A missing controller is a normal result, not an error. The first call makes Kiln start to look
    /// for wired DualSense controllers, so it can say that none is connected. Any thread.</summary>
    /// <param name="controller">0 to 3.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="controller"/> is not 0 to 3.</exception>
    public static PadTriggerState State(int controller = 0)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(controller);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(controller, PadInput.Controllers - 1);
        if (!UiNative.InputHasTriggers) return new(controller, false, false, false, 0) { Reason = NoTriggerTable };
        UiNative.TriggerState s = default;
        s.Size = (uint)sizeof(UiNative.TriggerState);
        var rc = UiNative.Input->TriggerStateFn((uint)controller, &s);
        if (rc != UiNative.Ok)
            return new(controller, false, false, false, 0)
            {
                Reason = rc == UiNative.Unavailable ? NoBackend : $"kiln.ui.input refused the trigger state ({rc})",
            };
        var ready = s.Backend == UiNative.PadBackendDualSenseUsb && s.Slot == UiNative.PadSlotReady;
        return new(controller, ready, (s.Playing & (1u << (int)PadTrigger.L2)) != 0, (s.Playing & (1u << (int)PadTrigger.R2)) != 0, (int)s.Effects)
        {
            Reason = ready ? "a wired DualSense (USB): Kiln sets its triggers"
                : s.Slot == UiNative.PadSlotOccupied ? "an XInput controller, or Steam has the DualSense: Kiln reaches no adaptive triggers"
                : PadRumble.SlotReason(PadBackend.None, s.Slot),
        };
    }

    /// <summary>
    /// Calls <paramref name="handler"/> for each change of the effect that the game requests, and of the player's setting for
    /// adaptive triggers. The calls come in order, on the game's UI thread, and start with the last known state. Dispose the
    /// result to stop. It also stops when the calling mod unloads. Any thread.
    /// </summary>
    /// <remarks>
    /// <para>The game requests an effect only while the player's last input came from a controller. With mouse and keyboard the
    /// effect is always <see cref="GameTriggerEffect.None"/>.</para>
    /// <para>The first call comes when the game has made its first request, so not at the title. If no mod listened for a while,
    /// the first call can have the player's setting from an earlier moment and no effect. The current values follow with the next
    /// request.</para>
    /// <para>A change can arrive one frame late. In the pause menu the end of an effect arrives about a quarter of a second
    /// late.</para>
    /// <para>If the mod has already unloaded, nothing is subscribed and the result does nothing.</para>
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="handler"/> is null.</exception>
    /// <exception cref="KilnUnavailableException">Kiln can't read the requested effect: in this game build
    /// (<see cref="GameCapability"/>), on a dedicated server, or in an older Kiln.</exception>
    /// <exception cref="InvalidOperationException">The calling mod is unloading.</exception>
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static IDisposable OnGameEffect(Action<GameTriggerChange> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        var caller = Assembly.GetCallingAssembly();
        if (!UiModCalls.TryThreadsMod("PadTriggers.OnGameEffect", out var mod)) return UiModCalls.Nothing();
        if (!UiNative.InputHasTriggers) throw new KilnUnavailableException(GameCapability, NoTriggerTable);
        mod ??= ModContext.OwnerOfAssembly(caller) ?? ModContext.OwnerOf(handler) ?? ModAttribution.Calling("PadTriggers.OnGameEffect", caller);
        if (UiModCalls.Late("PadTriggers.OnGameEffect", mod)) return UiModCalls.Nothing();
        return GameTriggerPump.Add(handler, mod);
    }
}

/// <summary>Calls the handlers of <see cref="PadTriggers.OnGameEffect"/> on the game's UI tick. Each subscriber has its own
/// native listener, so that Kiln removes its hook from the game after the last one.</summary>
internal static unsafe class GameTriggerPump
{
    private const int Batch = 64;  // kiln.ui.input keeps no more changes than this

    private sealed class Sub(Action<GameTriggerChange> fn, ModContext? mod, ulong listener) : IDisposable
    {
        public ulong After;  // the number of the last change that this subscriber received
        private int _done, _inside;

        private bool Done => Volatile.Read(ref _done) != 0;

        public string? UnloadWait() => Volatile.Read(ref _inside) == 0 ? null : "game trigger handler";

        public void Deliver(GameTriggerChange change)
        {
            // The mod can start to unload on another thread. Set _inside before the check: then either the unload waits for
            // this handler (UnloadWait), or the check sees the unload and the handler does not run.
            Interlocked.Exchange(ref _inside, 1);
            try
            {
                if (Done || mod is { Unloading: true } or { Gone: true }) return;
                UiModCalls.Invoke(mod, fn, change, "game trigger handler");
            }
            finally
            {
                Volatile.Write(ref _inside, 0);
                if (Done && mod is not null) mod.UnloadStarting -= UnloadWait;
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _done, 1) != 0) return;
            if (mod is not null)
            {
                mod.Retiring -= Dispose;
                if (Volatile.Read(ref _inside) == 0) mod.UnloadStarting -= UnloadWait;
            }
            ulong tick = 0;
            lock (Lock)
            {
                _subs = Array.FindAll(_subs, s => !ReferenceEquals(s, this));
                if (_subs.Length == 0 && _tick != ulong.MaxValue)
                {
                    tick = _tick;
                    _tick = 0;
                }
            }
            if (tick != 0) UiNative.T->Unsubscribe(tick);
            if (UiNative.InputHasTriggers) UiNative.Input->GameTriggerUnlisten(listener);
        }
    }

    private static readonly object Lock = new();
    private static int _pumping;
    private static int _errorLogged;
    private static Sub[] _subs = [];
    private static ulong _tick;  // shared while the list is nonempty, ulong.MaxValue for a manually pumped test

    internal static int Subscribers
    {
        get { lock (Lock) return _subs.Length; }
    }

    internal static IDisposable Add(Action<GameTriggerChange> handler, ModContext? mod)
    {
        UiModCalls.RequireAlive(mod);
        if (mod is { Unloading: true }) throw new InvalidOperationException("the mod is unloading");
        ulong listener = 0;
        var rc = UiNative.Input->GameTriggerListen(UiModCalls.OwnerId(mod), &listener);
        if (rc != UiNative.Ok)
        {
            if (mod is { Unloading: true } or { Alive: false }) throw new InvalidOperationException("the mod is unloading");
            throw new KilnUnavailableException(PadTriggers.GameCapability,
                rc == UiNative.Unavailable ? "Kiln can't read the game's trigger effect in this game build"
                    : $"kiln.ui.input refused to listen ({rc})");
        }
        var sub = new Sub(handler, mod, listener);
        try
        {
            sub.After = BeforeNewest();
            if (mod is not null) mod.UnloadStarting += sub.UnloadWait;
            // The last Dispose cannot take the tick away between registration and publishing this subscriber.
            lock (Lock)
            {
                EnsureTick();
                _subs = [.. _subs, sub];
            }
        }
        catch
        {
            sub.Dispose();
            throw;
        }
        if (mod is null || (mod.TryOnRetiring(sub.Dispose) && mod is { Alive: true, Unloading: false })) return sub;

        sub.Dispose();
        if (mod is not { Alive: true, Unloading: false }) throw new InvalidOperationException("the mod is unloading");
        // The mod runs only its OnBoot, and that ended during this call. Log it as a call that came too late.
        ModContext.LateCall("PadTriggers.OnGameEffect", mod);
        return UiModCalls.Nothing();
    }

    private static void EnsureTick()  // under Lock
    {
        if (_tick != 0) return;
        ulong handle = 0;
        if (!UiNative.HasGameUi || UiNative.T->SubscribeUiTick == null || UiNative.T->Unsubscribe == null ||
            UiNative.T->SubscribeUiTick(0, &OnTick, null, &handle) != UiNative.Ok || handle == 0)
            throw new KilnUnavailableException(PadTriggers.GameCapability, "the client UI tick is unavailable");
        _tick = handle;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnTick(UiNative.Screen* screen, void* user)
    {
        try { Pump(); }
        catch (Exception e)
        {
            // An exception must not reach the game's native code. Errors of handlers are already logged.
            if (Interlocked.Exchange(ref _errorLogged, 1) == 0)
                UiEngine.Log(LogLevel.Error, $"PadTriggers.OnGameEffect: reading the changes failed (logged once): {e}");
        }
    }

    /// <summary>Copies the changes after number <paramref name="after"/>, oldest first, into a buffer of <see cref="Batch"/>
    /// records. Returns the number of copied changes, which kiln.ui.input guarantees to be at most <see cref="Batch"/>.</summary>
    private static int Read(ulong after, UiNative.GameTrigger* buf)
    {
        uint n = 0;
        var rc = UiNative.Input->GameTriggerRead(after, buf, (uint)sizeof(UiNative.GameTrigger), Batch, &n);
        if (rc != UiNative.Ok || n > Batch)
            throw new KilnUnavailableException(PadTriggers.GameCapability, $"kiln.ui.input could not read trigger changes ({rc})");
        return (int)n;
    }

    /// <summary>The number before the newest change. A subscriber that starts there receives the newest change first.</summary>
    private static ulong BeforeNewest()
    {
        var buf = stackalloc UiNative.GameTrigger[Batch];
        var n = Read(0, buf);
        return n == 0 ? 0 : buf[n - 1].Seq - 1;
    }

    /// <summary>Gives every subscriber the changes that it has not received yet. The game's UI tick calls this once a frame, and
    /// the test kit calls it after each change.</summary>
    internal static void Pump()
    {
        Sub[] subs;
        lock (Lock) subs = _subs;
        if (subs.Length == 0 || !UiNative.InputHasTriggers) return;
        // A handler can cause a tick. Ignore that one: the outer call delivers the rest, in order.
        if (Interlocked.Exchange(ref _pumping, 1) != 0) return;
        try
        {
            var buf = stackalloc UiNative.GameTrigger[Batch];
            foreach (var sub in subs)
            {
                var n = Read(sub.After, buf);
                for (var i = 0; i < n; ++i)
                {
                    sub.After = buf[i].Seq;
                    sub.Deliver(ToChange(buf[i]));
                }
            }
        }
        finally { Volatile.Write(ref _pumping, 0); }
    }

    private static GameTriggerChange ToChange(in UiNative.GameTrigger t) => new((GameTriggerEffect)t.Effect, t.Setting != 0)
    {
        Gap = (t.Flags & UiNative.GameTriggerGap) != 0,
        Sequence = t.Seq,
        TimeMs = t.TimeMs,
    };

    /// <summary>For tests: removes all subscribers and the tick. <paramref name="manualTick"/>: the test calls
    /// <see cref="Pump"/> itself, and no tick is subscribed.</summary>
    internal static void ResetForTests(bool manualTick = false)
    {
        Sub[] subs;
        lock (Lock) subs = _subs;
        foreach (var s in subs) s.Dispose();
        lock (Lock) _tick = manualTick ? ulong.MaxValue : 0;
    }
}
