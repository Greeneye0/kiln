// SPDX-License-Identifier: MIT
// A wired DualSense's touchpad for client mods (0.2.0-dev.33.3, kiln#271): PadInput.Touchpad reads kiln.ui.input's
// touch_status, PadInput.OnTouchpad hands its touch_read samples (native/core/abi/services/kiln_ui_input.h,
// native/services/ui/dualsense.h) to the subscribers in order, once per game UI frame on the game's UI thread. What the
// controller's report is known to carry is what a sample has: the click and the first contact's X. Y and a second
// contact are held until confirmed on hardware.
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Kiln;

/// <summary>The first touchpad contact in a <see cref="PadTouch"/>. Only X is read. Y and a second contact are unverified and omitted. Since 0.2.0-dev.33.3.</summary>
/// <param name="Id">The contact's place in the controller's report: 0 the first (the only one Kiln reads now).</param>
/// <param name="Active">A finger is on the pad. When it lifts, its last sample has Active false and keeps its last X.</param>
/// <param name="X">Where the finger is across the pad: 0 the left edge, 1 the right edge.</param>
/// <param name="DisplayName">The contact in words ("finger 1 at 40% from the left"); never null: made from the rest when
/// empty.</param>
public sealed record TouchContact(int Id, bool Active, float X, string DisplayName)
{
    private readonly string? _displayName = DisplayName;

    /// <summary>The contact in words ("finger 1 at 40% from the left", "finger 1 lifted"); never null or empty, including
    /// when initialized or copied with an empty name: then it is made from the rest.</summary>
    public string DisplayName
    {
        get => string.IsNullOrEmpty(_displayName) ? Describe(Id, Active, X) : _displayName;
        init => _displayName = value;
    }

    internal static string Describe(int id, bool active, float x)
    {
        var finger = "finger " + (id + 1).ToString(CultureInfo.InvariantCulture);
        if (!active) return finger + " lifted";
        return $"{finger} at {Percent(x)} from the left";
    }

    private static string Percent(float v) =>
        (float.IsFinite(v) ? Math.Clamp(v, 0f, 1f) * 100f : 0f).ToString("0", CultureInfo.InvariantCulture) + "%";
}

/// <summary>One change of a controller's touchpad, for <see cref="PadInput.OnTouchpad"/>: the click pressed or released, a
/// finger put down, moved or lifted, or a release Kiln made (<see cref="Reset"/>). Since 0.2.0-dev.33.3.</summary>
/// <param name="Controller">The controller slot it came from, 0 to 3 (as <see cref="PadInput.Read"/> and
/// <see cref="PadRumble"/> number them).</param>
/// <param name="Clicked">The touchpad is pressed down (its click) after this change.</param>
/// <param name="ClickDown">The click went down in this change (it is never merged into another sample).</param>
/// <param name="Fingers">The contacts Kiln reads, each as it is after this change: one now (the first), with
/// <see cref="TouchContact.Active"/> false when no finger is on it. Never null.</param>
/// <param name="DisplayName">The change in words; never null: made from the rest when empty.</param>
public sealed record PadTouch(int Controller, bool Clicked, bool ClickDown, IReadOnlyList<TouchContact> Fingers, string DisplayName)
{
    private readonly IReadOnlyList<TouchContact> _fingers = Fingers ?? [];
    private readonly string? _displayName = DisplayName;

    /// <summary>The contacts Kiln reads, each as it is after this change: one now (the first), with
    /// <see cref="TouchContact.Active"/> false when no finger is on it. Never null (empty when initialized with null).</summary>
    public IReadOnlyList<TouchContact> Fingers
    {
        get => _fingers;
        init => _fingers = value ?? [];
    }

    /// <summary>The change in words ("controller 0 touchpad: pressed, finger 1 at 40% from the left"); never null or empty,
    /// including when initialized or copied with an empty name: then it is made from the rest.</summary>
    public string DisplayName
    {
        get => string.IsNullOrEmpty(_displayName) ? Describe(this) : _displayName;
        init => _displayName = value;
    }

    /// <summary>The click came up in this change.</summary>
    public bool ClickUp { get; init; }

    /// <summary>A release Kiln made, not the player: the game window lost the front, the world changed, or the controller
    /// was unplugged or stopped answering. <see cref="Clicked"/> is false and every finger lifted. A click held across
    /// focus or world changes, or already down when Kiln starts reading the controller (also after a replug), counts
    /// again only after it is released.</summary>
    public bool Reset { get; init; }

    /// <summary>Changes before this one were dropped: Kiln keeps 256 and this mod's handlers fell that far behind (a long
    /// frame). Treat the state after this change as the truth.</summary>
    public bool Gap { get; init; }

    /// <summary>Its place among every controller's touchpad changes: rising, never 0.</summary>
    public ulong Sequence { get; init; }

    /// <summary>When the controller's report was read, in milliseconds since Windows started (GetTickCount64): for how fast
    /// a finger moves.</summary>
    public ulong TimeMs { get; init; }

    private static string Describe(PadTouch t)
    {
        var click = t.Reset ? "released by Kiln"
            : t.ClickDown ? "pressed"
            : t.ClickUp ? "click released"
            : t.Clicked ? "held down"
            : "not pressed";
        var fingers = t.Fingers.Count == 0 ? "no finger" : string.Join(", ", t.Fingers.Select(f => f?.DisplayName ?? "?"));
        return $"controller {t.Controller.ToString(CultureInfo.InvariantCulture)} touchpad: {click}, {fingers}";
    }
}

/// <summary>A controller slot's touchpad, from <see cref="PadInput.Touchpad"/>. Since 0.2.0-dev.33.3.</summary>
/// <param name="Available">Touch samples come from this controller slot now: a wired DualSense (or DualSense Edge) Kiln
/// drives is there.</param>
/// <param name="Reason">Why, in a sentence: the controller there, or why its touchpad does not reach mods (none connected, a
/// DualSense over Bluetooth, Steam Input has it, an Xbox controller, an older Kiln, not a game client). Never null.</param>
/// <param name="DisplayName">The slot's touchpad in words ("controller 0 touchpad: ready"); never null: made from the rest
/// when empty.</param>
public sealed record TouchpadStatus(bool Available, string Reason, string DisplayName)
{
    private readonly string? _reason = Reason;
    private readonly string? _displayName = DisplayName;

    /// <summary>Why the touchpad is or is not available, in a sentence; never null (empty when initialized with null).</summary>
    public string Reason
    {
        get => _reason ?? "";
        init => _reason = value;
    }

    /// <summary>The slot's touchpad in words ("controller 0 touchpad: ready"); never null or empty, including when initialized
    /// or copied with an empty name.</summary>
    public string DisplayName
    {
        get => string.IsNullOrEmpty(_displayName)
            ? $"controller {Controller.ToString(CultureInfo.InvariantCulture)} touchpad: {(Available ? "ready" : "not available")}"
            : _displayName;
        init => _displayName = value;
    }

    /// <summary>The controller slot, 0 to 3.</summary>
    public int Controller { get; init; }

    /// <summary>What is at the slot: <see cref="PadBackend.DualSenseUsb"/> when samples come, <see cref="PadBackend.XInput"/>
    /// for an XInput controller (it has no touchpad Kiln reads), else <see cref="PadBackend.None"/>.</summary>
    public PadBackend Backend { get; init; }

    /// <summary>How many contacts each sample fills: 1 now (the first; a second is not confirmed on a real controller yet),
    /// 0 when not <see cref="Available"/>.</summary>
    public int Contacts { get; init; }

    /// <summary>How many touch samples this slot published since the game started.</summary>
    public ulong Samples { get; init; }
}

public static unsafe partial class PadInput
{
    /// <summary>The capability row of the touchpad (<see cref="Touchpad"/>, <see cref="OnTouchpad"/>): available while a
    /// wired DualSense Kiln drives is connected. Since 0.2.0-dev.33.3.</summary>
    public const string TouchpadCapability = "ui.pad_touch";

    /// <summary>Controller slot <paramref name="controller"/>'s touchpad: whether touch samples come from it and why
    /// (<see cref="TouchpadStatus.Reason"/>). A wired DualSense or DualSense Edge in a slot no XInput controller has is
    /// read; one over Bluetooth, one Steam Input presents as an XInput controller (Steam keeps its touchpad) and other
    /// controllers are not. Never throws for a missing backend: <see cref="TouchpadStatus.Available"/> is false. The first
    /// call starts Kiln's look for wired DualSense controllers. Any thread. Since 0.2.0-dev.33.3.</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="controller"/> is not 0 to 3.</exception>
    public static TouchpadStatus Touchpad(int controller = 0)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(controller);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(controller, Controllers - 1);
        if (!UiNative.InputHasTouch) return NoTouchpad(controller, PadTouchPump.NoTouchTable);
        UiNative.TouchStatus s = default;
        s.Size = (uint)sizeof(UiNative.TouchStatus);
        var rc = UiNative.Input->TouchStatusFn((uint)controller, &s);
        if (rc == UiNative.Unavailable) return NoTouchpad(controller, PadTouchPump.NoBackend);
        if (rc != UiNative.Ok) return NoTouchpad(controller, $"kiln.ui.input refused the touchpad state ({rc})");
        var backend = s.Backend switch
        {
            UiNative.PadBackendXInput => PadBackend.XInput,
            UiNative.PadBackendDualSenseUsb => PadBackend.DualSenseUsb,
            _ => PadBackend.None,
        };
        var ready = backend == PadBackend.DualSenseUsb && s.Slot == UiNative.PadSlotReady;
        return new TouchpadStatus(ready, PadTouchPump.SlotReason(backend, s.Slot), "")
        {
            Controller = controller,
            Backend = backend,
            Contacts = ready && s.Contacts > 0 ? 1 : 0,
            Samples = s.Samples,
        };
    }

    /// <summary>
    /// Calls <paramref name="handler"/> with each change of every controller's touchpad (<see cref="PadTouch.Controller"/>
    /// says which), in order, on the game's UI thread once per frame: the click pressed or released (never merged, so a
    /// press and release between two frames are two calls), a finger put down, moved or lifted, and Kiln's own release
    /// (<see cref="PadTouch.Reset"/>) when the game window loses the front, the world changes or the controller is
    /// unplugged. No new player input comes while the game is in the background. Earlier changes are not replayed.
    /// Dispose the result to stop; it stops by itself when the calling mod unloads. A subscription can wait for a wired
    /// controller to be connected. Any thread. Since 0.2.0-dev.33.3.
    /// </summary>
    /// <exception cref="ArgumentNullException"><paramref name="handler"/> is null.</exception>
    /// <exception cref="KilnUnavailableException">The touchpad table, initial history read or client UI tick is unavailable
    /// (including on a dedicated server or older Kiln). See <see cref="TouchpadCapability"/>.</exception>
    /// <exception cref="InvalidOperationException">The calling mod is unloading.</exception>
    /// <remarks>A late call (your mod has unloaded: its own thread, a timer or an await that resumes after the unload) subscribes nothing and
    /// returns a handle that does nothing. Since 1.0.</remarks>
    /// <example><code>
    /// IDisposable? touch;
    /// public void OnLoad() => touch = PadInput.OnTouchpad(t =&gt;
    /// {
    ///     if (t.ClickDown) OpenMap();
    ///     if (t.Fingers is [{ Active: true } f, ..]) Scrub(f.X);
    /// });
    /// public void OnUnload() => touch?.Dispose();
    /// </code></example>
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static IDisposable OnTouchpad(Action<PadTouch> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        var caller = System.Reflection.Assembly.GetCallingAssembly();
        // a late call subscribes nothing, not even as Kiln's own: no mod on the thread under a gone mod's flow, or the code of
        // a boot author after its OnBoot (a retired mod's own call keeps the "the mod is unloading" refusal)
        if (!UiModCalls.TryThreadsMod("PadInput.OnTouchpad", out var mod)) return UiModCalls.Nothing();
        if (!UiNative.InputHasTouch) throw new KilnUnavailableException(TouchpadCapability, PadTouchPump.NoTouchTable);
        mod ??= ModContext.OwnerOfAssembly(caller) ?? ModContext.OwnerOf(handler) ?? ModAttribution.Calling("PadInput.OnTouchpad", caller);
        if (UiModCalls.Late("PadInput.OnTouchpad", mod)) return UiModCalls.Nothing();
        return PadTouchPump.Add(handler, mod);
    }

    private static TouchpadStatus NoTouchpad(int controller, string reason) =>
        new(false, reason, "") { Controller = controller, Backend = PadBackend.None };
}

/// <summary>Reads kiln.ui.input's touch samples on the game's UI tick and hands them to <see cref="PadInput.OnTouchpad"/>'s
/// subscribers. Reads nothing (and so starts no DualSense look) while no one subscribes.</summary>
internal static unsafe class PadTouchPump
{
    internal const string NoTouchTable =
        "this Kiln has no controller touchpad (0.2.0-dev.33.3 and later read a wired DualSense's)";
    internal const string NoBackend =
        "no wired DualSense backend here: a game client with its window and Windows' HID library reads one";

    private const int Batch = 64;

    private sealed class Sub(Action<PadTouch> fn, ModContext? mod) : IDisposable
    {
        public readonly Action<PadTouch> Fn = fn;
        public readonly ModContext? Mod = mod;
        public ulong Since;
        private int _done, _inside;
        public string? UnloadWait() => Volatile.Read(ref _inside) == 0 ? null : "touchpad handler";

        public bool Deliver(PadTouch touch)
        {
            // A hosted server can start unloading its mod on another thread. Enter before checking
            // the unload flag so the host either sees the callback or prevents it from starting.
            Interlocked.Exchange(ref _inside, 1);
            try
            {
                if (Done || Mod is { Unloading: true } or { Alive: false }) return false;
                UiModCalls.Invoke(Mod, Fn, touch, "touchpad handler");
                return true;
            }
            finally
            {
                Volatile.Write(ref _inside, 0);
                if (Done && Mod is not null) Mod.UnloadStarting -= UnloadWait;
            }
        }

        public bool Done => Volatile.Read(ref _done) != 0;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _done, 1) != 0) return;
            if (Mod is not null)
            {
                Mod.Retiring -= Dispose;
                if (Volatile.Read(ref _inside) == 0) Mod.UnloadStarting -= UnloadWait;
            }
            lock (Lock) _subs = Array.FindAll(_subs, s => !ReferenceEquals(s, this));
        }
    }

    private static readonly object Lock = new();
    private static int _pumping;
    private static Sub[] _subs = [];
    private static ulong _after;  // the last sample read
    private static ulong _tick;   // the UI tick subscription (Kiln's own; kept for the process)

    internal static int Subscribers
    {
        get { lock (Lock) return _subs.Length; }
    }

    internal static IDisposable Add(Action<PadTouch> handler, ModContext? mod)
    {
        UiModCalls.RequireAlive(mod);
        if (mod is { Unloading: true }) throw new InvalidOperationException("the mod is unloading");
        EnsureTick();
        var sub = new Sub(handler, mod);
        var late = false;
        lock (Lock)
        {
            sub.Since = Newest();  // changes already published are not this subscriber's (and the first read starts the look)
            if (mod is not null)
            {
                mod.UnloadStarting += sub.UnloadWait;
                // a mod that went meanwhile gets no subscription (it would never run): the subscriber backs out
                if (!mod.TryOnRetiring(sub.Dispose) || mod.Unloading || !mod.Alive)
                {
                    sub.Dispose();
                    // a boot author whose OnBoot ended after OnTouchpad's late check (still alive, not unloading): the late
                    // answer that check gives, never a throw (before 1.0 it subscribed); one unloading or gone keeps the refusal
                    if (mod is not { Alive: true, Unloading: false }) throw new InvalidOperationException("the mod is unloading");
                    late = true;
                }
            }
            if (!late) _subs = [.. _subs, sub];
        }
        if (!late) return sub;
        ModContext.LateCall("PadInput.OnTouchpad", mod);  // logs that it did nothing (once for the mod and member)
        return UiModCalls.Nothing();
    }

    private static void EnsureTick()
    {
        lock (Lock)
        {
            if (_tick != 0) return;
            ulong handle = 0;
            if (!UiNative.HasGameUi || UiNative.T->SubscribeUiTick == null ||
                UiNative.T->SubscribeUiTick(0, &OnTick, null, &handle) != UiNative.Ok || handle == 0)
                throw new KilnUnavailableException(PadInput.TouchpadCapability, "the client UI tick is unavailable");
            _tick = handle;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnTick(UiNative.Screen* screen, void* user)
    {
        try { Pump(); }
        catch { }  // never into the game's frame
    }

    /// <summary>The newest sample's number, or zero with no samples. Reads a bounded snapshot under Lock.</summary>
    private static ulong Newest()
    {
        if (!UiNative.InputHasTouch) throw new KilnUnavailableException(PadInput.TouchpadCapability, NoTouchTable);
        ulong newest = 0;
        var buf = stackalloc UiNative.TouchSample[Batch];
        for (var rounds = 0; rounds < 64; ++rounds)
        {
            uint n = 0;
            var rc = UiNative.Input->TouchRead(newest, buf, (uint)sizeof(UiNative.TouchSample), Batch, &n);
            if (rc != UiNative.Ok)
                throw new KilnUnavailableException(PadInput.TouchpadCapability,
                    rc == UiNative.Unavailable ? NoBackend : $"kiln.ui.input refused the initial touch history ({rc})");
            var got = Math.Min(n, (uint)Batch);
            for (var i = 0; i < got; ++i)
                if (buf[i].Seq > newest) newest = buf[i].Seq;
            if (got < Batch) break;
        }
        return newest;
    }

    /// <summary>Reads the samples after the last one read and hands each to the subscribers; how many samples were handed
    /// over. The game's UI tick calls it; tests call it for a frame.</summary>
    internal static int Pump()
    {
        Sub[] subs;
        lock (Lock) subs = _subs;
        if (subs.Length == 0 || !UiNative.InputHasTouch) return 0;
        if (Interlocked.Exchange(ref _pumping, 1) != 0) return 0;  // nested ticks must not pass pending samples
        try
        {
            var handed = 0;
            var buf = stackalloc UiNative.TouchSample[Batch];
            for (var rounds = 0; rounds < 64; ++rounds)
            {
                uint n = 0;
                if (UiNative.Input->TouchRead(_after, buf, (uint)sizeof(UiNative.TouchSample), Batch, &n) != UiNative.Ok) break;
                var got = Math.Min(n, (uint)Batch);
                var moved = false;
                for (var i = 0; i < got; ++i)
                {
                    var s = buf[i];
                    if (s.Seq <= _after) continue;  // never twice, never backwards
                    _after = s.Seq;
                    moved = true;
                    if (Of(s) is not { } touch) continue;
                    lock (Lock) subs = _subs;
                    var taken = false;
                    foreach (var sub in subs)
                    {
                        if (s.Seq > sub.Since && sub.Deliver(touch)) taken = true;
                    }
                    if (taken) ++handed;
                }
                // A handler can trigger a world reset while we deliver even a short batch.
                // Nested pumps defer to this one, so drain through the release in sequence.
                if (!moved) break;
            }
            return handed;
        }
        finally { Volatile.Write(ref _pumping, 0); }
    }

    /// <summary>A native sample as a <see cref="PadTouch"/>; null for one kiln.ui.input should never give (wrong size, no
    /// such controller).</summary>
    internal static PadTouch? Of(in UiNative.TouchSample s)
    {
        if (s.Size < sizeof(UiNative.TouchSample) || s.Controller >= PadInput.Controllers || s.Seq == 0) return null;
        var c = s.Contact0;
        IReadOnlyList<TouchContact> fingers = s.Contacts == 0 ? [] :
            Array.AsReadOnly(new[] { new TouchContact(0, c.Active != 0, float.IsFinite(c.X) ? Math.Clamp(c.X, 0f, 1f) : 0f, "") });
        return new PadTouch((int)s.Controller, s.Clicked != 0, s.ClickDown != 0, fingers, "")
        {
            ClickUp = s.ClickUp != 0,
            Reset = (s.Flags & UiNative.TouchReset) != 0,
            Gap = (s.Flags & UiNative.TouchGap) != 0,
            Sequence = s.Seq,
            TimeMs = s.TimeMs,
        };
    }

    /// <summary>A controller slot's touchpad in a sentence (kiln_ui_input.h KILN_UI_PAD_SLOT_*).</summary>
    internal static string SlotReason(PadBackend backend, uint slot) => (backend, slot) switch
    {
        (PadBackend.DualSenseUsb, UiNative.PadSlotReady) =>
            "a wired DualSense (USB): its touchpad click and first finger's X come to mods (Y and a second finger are not read)",
        (PadBackend.XInput, _) => "an XInput controller: XInput has no touchpad (with Steam Input on, Steam keeps the DualSense's)",
        (_, UiNative.PadSlotOccupied) => "Steam overlay and an XInput controller detected. Kiln leaves this DualSense to Steam",
        (_, UiNative.PadSlotUnsupported) => "a Sony controller Kiln does not read (a DualSense or DualSense Edge on USB is)",
        (_, UiNative.PadSlotBluetooth) =>
            "a DualSense over Bluetooth: Kiln reads a DualSense on USB only and never switches the controller's mode",
        (_, UiNative.PadSlotDisconnected) => "its wired DualSense was unplugged or stopped answering",
        _ => "no controller here",
    };

    /// <summary>Tests: no subscribers, nothing read, no tick.</summary>
    internal static void ResetForTests(bool manualTick = false)
    {
        lock (Lock)
        {
            foreach (var s in _subs) s.Dispose();
            _subs = [];
            _after = 0;
            _tick = manualTick ? ulong.MaxValue : 0;  // TestKit pumps on the caller thread
        }
    }
}
