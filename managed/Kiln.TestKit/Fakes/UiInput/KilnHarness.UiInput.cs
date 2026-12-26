// SPDX-License-Identifier: MIT
using System.Numerics;

namespace Kiln.TestKit;

public sealed partial class KilnHarness
{
    private HarnessInput? _input;

    /// <summary>The fake kiln.ui.input of this harness: the player's presses and releases for listeners that own them
    /// (KeyInput.Listen with KeyListenFlags.Own), what reached the game, and the controllers PadInput reads. Since
    /// 0.2.0-dev.31.13, mod API 0.2.22.</summary>
    public HarnessInput Input => _input ??= new HarnessInput(this);
}

/// <summary>
/// The player's input for owning key listeners (<see cref="KilnHarness.Input"/>): KeyInput's and PadInput's own code runs on
/// the kit's kiln.ui.input, whose ownership rules are the native ones. Since 0.2.0-dev.31.13 (mod API 0.2.22).
/// </summary>
/// <remarks>
/// <para><b>Modelled.</b> <see cref="Down(uint, int, KeyMods, Vector2?)"/> is a new press: the listeners with <c>KeyListenFlags.Own</c> whose flags take
/// its kind (a key; <c>Mouse</c> the middle and side buttons 0x04..0x06; <c>Pointer</c> the left and right buttons 0x01,
/// 0x02; <c>Pad</c> a controller's 0x200..0x211) are offered it in the order they were made, and the first that keeps it owns
/// it. <see cref="Repeat"/> (a key's auto-repeat) and <see cref="Up"/> of an owned press reach its owner only and stay kept
/// from the game, unless <see cref="Leak"/> said the game saw the press go down; a new press of an owned code ends that
/// ownership (Lost). <see cref="FocusLost"/> ends the ownership of keys and mouse buttons (Focus), not a controller's; <see cref="WorldChange"/> ends the ones made
/// before it (World) and their releases reach nobody, as after the listener's Disown or Dispose. <see cref="Game"/> is what
/// reached the game, <see cref="Others"/> what Kiln's other key handlers (listeners without Own, key bindings, the pointer's
/// subscribers) were given; they take nothing here. <see cref="SetPad"/> and <see cref="Unplug"/> are what the game's last
/// poll of a controller read, for <c>PadInput.Read</c>; <see cref="SetDualSense"/> is the same for a wired DualSense (since
/// 1.0.0). <see cref="PlugDualSense"/>, <see cref="Touch"/> and
/// <see cref="UnplugDualSense"/> play a wired DualSense's touchpad for <c>PadInput.Touchpad</c> and <c>PadInput.OnTouchpad</c>
/// (since 0.2.0-dev.33.3). Each change delivers one <c>PadTouch</c> immediately. A press held through
/// <see cref="FocusLost"/> or <see cref="WorldChange"/> stays up until released. Unplugging releases the old
/// controller and the next connection starts fresh. <see cref="SetGameTrigger"/> sets the adaptive trigger
/// effect that the game requests (since 1.0.0).</para>
/// <para><b>Not modelled.</b> The game window, raw input records, the MK_ bits of mouse messages (<see cref="HiddenFromGame"/>
/// says whether a button is hidden as held), XInput itself, Kiln's menu key and Escape (which come before the owners in the
/// game), the answers of listeners without Own and of bindings, the cursor (<c>at</c> is the position the press reports),
/// and the threads: every call runs the listeners on the caller's thread. For the touchpad: the DualSense's HID reports and
/// its slot placement (a test names the slot), its rumble (the kit has no motors: <c>PadRumble.Available</c> is false), the
/// trigger effects a mod sets (<c>PadTriggers.Set</c> gives the default handle), the
/// merging of moves no one read yet and the quiet while the game window is in the back (a touch after
/// <see cref="FocusLost"/> is published).</para>
/// </remarks>
public sealed class HarnessInput
{
    private readonly KilnHarness _harness;

    internal HarnessInput(KilnHarness harness) => _harness = harness;

    private UiInputFakeState State => KitFakes.State<UiInputFakeState>(_harness);

    /// <summary>A new press of <paramref name="code"/> (a key's virtual key, 0x01/0x02 the left/right button, 0x04..0x06 the
    /// middle and side buttons, a "Pad:" chord's code on <paramref name="controller"/>) with <paramref name="mods"/> held;
    /// <paramref name="at"/>: the cursor for the left and right buttons. True when an owning listener took it: nothing else
    /// got it, nor the game.</summary>
    public bool Down(uint code, int controller = 0, KeyMods mods = KeyMods.None, Vector2? at = null)
    {
        Check(controller);
        return UiInputFake.Press(_harness, code, controller, mods, at);
    }

    /// <summary>A new press of <paramref name="chord"/>'s key with its modifiers (a "Pad:" chord on <paramref name="controller"/>).</summary>
    public bool Down(KeyChord chord, int controller = 0) => Down(chord.VirtualKey, controller, chord.Mods);

    /// <summary>The auto-repeat of a held key. True when it was kept from the game (an owned press's).</summary>
    public bool Repeat(uint code, KeyMods mods = KeyMods.None) => UiInputFake.Later(_harness, code, 0, true, mods, null);

    /// <summary>The release of <paramref name="code"/> (on <paramref name="controller"/>). True when it was kept from the game
    /// (the release of a press the game never saw: an owner's, or nobody's after a world change, a disown or an unload).</summary>
    public bool Up(uint code, int controller = 0, Vector2? at = null)
    {
        Check(controller);
        return UiInputFake.Later(_harness, code, controller, false, KeyMods.None, at);
    }

    /// <summary>The game window lost the focus: every owner of a key or mouse button hears the end of its presses
    /// (KeyOwnEnd.Focus); their releases, when they come back, reach the game. A controller's owned presses stay owned
    /// (XInput does not follow the focus): their releases are their owners'.</summary>
    public void FocusLost()
    {
        UiInputFake.FocusLost(_harness);
        TouchResetAll();
    }

    /// <summary>The client world started or stopped: the owners of presses made before hear KeyOwnEnd.World; those presses'
    /// releases reach nobody, still not the game. A trigger request ends and the player's setting stays the same.</summary>
    public void WorldChange()
    {
        UiInputFake.WorldChange(_harness);
        TouchResetAll();
    }

    /// <summary>Ends input shares (<c>GameInput.Share</c>) as the game would for <paramref name="why"/>: the focus, the
    /// world and death end every share; a screen change ends the mouse and controller shares; Escape ends the newest mouse
    /// share; Menu / Start held ends the newest controller share. <see cref="FocusLost"/> and <see cref="WorldChange"/> do
    /// the first two on their own. Since 1.0.</summary>
    /// <remarks>The kit's shares say who holds what (<c>GameInput.Shares</c>) and tell the ends; what the game would read
    /// under one is not modelled.</remarks>
    /// <exception cref="ArgumentException">A reason the game never ends a share with (None, Closed, Unloaded,
    /// Failed).</exception>
    public void EndShares(GameInputShareEnd why)
    {
        if (why is < GameInputShareEnd.FocusLost or > GameInputShareEnd.MenuHeld)
            throw new ArgumentException("a share does not end that way from the game's side", nameof(why));
        UiInputFake.EndShares(_harness, (uint)why);
    }

    /// <summary>The game saw the owned press of <paramref name="code"/> go down after all (in the game: Alt+F4, or a mouse
    /// record Kiln could not edit): its release reaches the game too (logged in <see cref="Game"/> as the down now).</summary>
    public void Leak(uint code, int controller = 0)
    {
        Check(controller);
        UiInputFake.Leak(_harness, code, controller);
    }

    /// <summary>The game is not told <paramref name="code"/> is held although it is: an owned (or nobody's) press it never
    /// saw go down. In the game a mouse button's MK_ bit leaves its mouse messages then.</summary>
    public bool HiddenFromGame(uint code, int controller = 0)
    {
        Check(controller);
        return UiInputFake.Hidden(_harness, code, controller);
    }

    /// <summary>What reached the game, in order: "down 2", "repeat 41", "up 20d@1" (hex codes, "@" a controller other than 0).</summary>
    public IReadOnlyList<string> Game
    {
        get { lock (State.Lock) return [.. State.Game]; }
    }

    /// <summary>What Kiln's other key handlers were given (listeners without KeyListenFlags.Own, key bindings, pointer
    /// subscribers), in <see cref="Game"/>'s format.</summary>
    public IReadOnlyList<string> Others
    {
        get { lock (State.Lock) return [.. State.Others]; }
    }

    /// <summary>Empties <see cref="Game"/> and <see cref="Others"/>.</summary>
    public void ClearLogs()
    {
        lock (State.Lock)
        {
            State.Game.Clear();
            State.Others.Clear();
        }
    }

    /// <summary>The game's next poll of <paramref name="controller"/> reads these: <paramref name="held"/> buttons, the sticks
    /// (-1..1, after the dead zone) and the triggers (0..1), as PadInput.Read returns them. Replaces any wired
    /// DualSense at the slot and releases its touchpad.</summary>
    public void SetPad(int controller, PadButtons held, Vector2 leftStick = default, Vector2 rightStick = default, float leftTrigger = 0,
        float rightTrigger = 0)
    {
        Check(controller);
        bool release;
        lock (State.Lock)
        {
            var touch = State.Touch[controller];
            release = touch.DualSense && UiInputFake.TouchReset(State, controller);
            State.Touch[controller] = new UiInputFakeState.Touchpad { Published = touch.Published };
            Polled(ref State.Pads[controller], held, leftStick, rightStick, leftTrigger, rightTrigger);
        }
        UiInputFake.RefreshTouch(_harness);
        if (release) PadTouchPump.Pump();
    }

    /// <summary>The game's next poll of <paramref name="controller"/> fails (unplugged): PadInput.Read says not connected.</summary>
    public void Unplug(int controller)
    {
        Check(controller);
        lock (State.Lock) Gone(ref State.Pads[controller]);
    }

    /// <summary>A wired DualSense (USB) in controller slot <paramref name="controller"/>: <c>PadInput.Touchpad</c> says it is
    /// available and <see cref="Touch"/> plays its touchpad. Since 1.0.0 <c>PadInput.Read</c> says it is connected, with
    /// nothing held, and <see cref="SetDualSense"/> sets its buttons, sticks and triggers. Since 0.2.0-dev.33.3.</summary>
    /// <exception cref="InvalidOperationException">An XInput controller (<see cref="SetPad"/>) has that slot: Kiln gives a
    /// DualSense a slot no XInput controller has.</exception>
    public void PlugDualSense(int controller = 0)
    {
        Check(controller);
        lock (State.Lock)
        {
            var t = State.Touch[controller];
            if (t.DualSense) return;
            if (State.Pads[controller].Connected != 0)
                throw new InvalidOperationException($"an XInput controller has slot {controller} (SetPad): a DualSense takes a free one");
            var published = t.Published;
            State.Touch[controller] = new UiInputFakeState.Touchpad { DualSense = true, Published = published };
            Polled(ref State.Pads[controller], PadButtons.None, default, default, 0, 0);
        }
        UiInputFake.RefreshTouch(_harness);
    }

    /// <summary>The game's next read of the wired DualSense at <paramref name="controller"/>: <paramref name="held"/> buttons
    /// (Cross, Circle, Square and Triangle are A, B, X and Y; Create is Back, Options is Start), the sticks (-1..1, after the
    /// dead zone) and the triggers (0..1), as <c>PadInput.Read</c> returns them. Its touchpad stays as it is
    /// (<see cref="Touch"/>). Like <see cref="SetPad"/> it plays no press: <see cref="Down(uint, int, KeyMods, Vector2?)"/>
    /// does, for any controller. Since 1.0.0.</summary>
    /// <exception cref="InvalidOperationException">No DualSense is plugged in there (<see cref="PlugDualSense"/>).</exception>
    public void SetDualSense(int controller, PadButtons held, Vector2 leftStick = default, Vector2 rightStick = default,
        float leftTrigger = 0, float rightTrigger = 0)
    {
        Check(controller);
        lock (State.Lock)
        {
            if (!State.Touch[controller].DualSense)
                throw new InvalidOperationException($"no wired DualSense at controller {controller}: PlugDualSense first");
            Polled(ref State.Pads[controller], held, leftStick, rightStick, leftTrigger, rightTrigger);
        }
    }

    /// <summary>The wired DualSense at <paramref name="controller"/> is unplugged: Kiln releases a held click or finger
    /// (<c>PadTouch.Reset</c>, handed over at once), the slot says so and <c>PadInput.Read</c> says not connected. Nothing when
    /// none is there. Since 0.2.0-dev.33.3.</summary>
    public void UnplugDualSense(int controller = 0)
    {
        Check(controller);
        lock (State.Lock)
        {
            var t = State.Touch[controller];
            if (!t.DualSense) return;
            UiInputFake.TouchReset(State, controller);
            State.Touch[controller] = new UiInputFakeState.Touchpad { Unplugged = true, Published = t.Published };
            Gone(ref State.Pads[controller]);
        }
        UiInputFake.RefreshTouch(_harness);
        PadTouchPump.Pump();
    }

    /// <summary>The touchpad of the wired DualSense at <paramref name="controller"/> now: pressed down
    /// (<paramref name="clicked"/>) or not, and a finger at <paramref name="x"/> (0 the left edge .. 1 the right edge) or
    /// none (null: lifted). A change is one <c>PadTouch</c> to <c>PadInput.OnTouchpad</c>'s handlers, run now on this thread;
    /// true when it was a change. A press held through Kiln's release counts once it is released. With the
    /// <c>ui.pad_touch</c> row switched off (<c>Capabilities.Override</c>) nothing is read: false. Since 0.2.0-dev.33.3.</summary>
    /// <exception cref="InvalidOperationException">No DualSense is plugged in there (<see cref="PlugDualSense"/>).</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="x"/> is not 0 to 1.</exception>
    public bool Touch(int controller, bool clicked, float? x = null)
    {
        Check(controller);
        if (x is { } v && !(v >= 0 && v <= 1)) throw new ArgumentOutOfRangeException(nameof(x), x, "a finger is 0 (left) to 1 (right)");
        bool changed;
        lock (State.Lock)
        {
            if (FakeTables.Off(UiInputFake.TouchRow)) return false;  // no DualSense backend: nothing is read from it
            if (!State.Touch[controller].DualSense)
                throw new InvalidOperationException($"no wired DualSense at controller {controller}: PlugDualSense first");
            changed = UiInputFake.TouchReport(State, controller, clicked, x);
        }
        if (changed) PadTouchPump.Pump();
        return changed;
    }

    /// <summary>Sets the adaptive trigger effect that the game requests, and calls the <c>PadTriggers.OnGameEffect</c> handlers
    /// at once on the caller's thread. A new subscriber gets its first call here, even if the effect is the same.
    /// <c>Step</c> does not call the handlers. A harness starts without an effect and with the setting on. No controller is
    /// needed. Since 1.0.0.</summary>
    /// <param name="effect">The effect that the game requests from now on.</param>
    /// <param name="enabled">The player's setting for adaptive triggers.</param>
    public void SetGameTrigger(GameTriggerEffect effect, bool enabled = true)
    {
        UiInputFake.SetGameTrigger(State, (uint)effect, enabled ? 1u : 0u);
        GameTriggerPump.Pump();
    }

    private void TouchResetAll()
    {
        var any = false;
        lock (State.Lock)
            for (var c = 0; c < State.Touch.Length; ++c)
                if (State.Touch[c].DualSense) any |= UiInputFake.TouchReset(State, c);
        if (any) PadTouchPump.Pump();
    }

    // a good poll of the game's: what it read
    private static void Polled(ref UiNative.PadState p, PadButtons held, Vector2 leftStick, Vector2 rightStick, float leftTrigger,
        float rightTrigger)
    {
        var polls = p.Polls;
        var packet = p.Packet;
        p = default;
        p.Connected = 1;
        p.Buttons = (uint)held;
        p.LeftX = leftStick.X;
        p.LeftY = leftStick.Y;
        p.RightX = rightStick.X;
        p.RightY = rightStick.Y;
        p.LeftTrigger = leftTrigger;
        p.RightTrigger = rightTrigger;
        p.RawLeftX = Raw(leftStick.X);
        p.RawLeftY = Raw(leftStick.Y);
        p.RawRightX = Raw(rightStick.X);
        p.RawRightY = Raw(rightStick.Y);
        p.RawLeftTrigger = (byte)Math.Clamp(MathF.Round(leftTrigger * 255), 0, 255);
        p.RawRightTrigger = (byte)Math.Clamp(MathF.Round(rightTrigger * 255), 0, 255);
        p.Packet = packet + 1;
        p.Polls = polls + 1;
        p.PollMs = (ulong)Environment.TickCount64;
    }

    // a failed one
    private static void Gone(ref UiNative.PadState p)
    {
        var polls = p.Polls;
        p = default;
        p.Polls = polls + 1;
        p.PollMs = (ulong)Environment.TickCount64;
    }

    private static short Raw(float v) => (short)Math.Clamp(MathF.Round(v * 32767), -32768, 32767);

    private static void Check(int controller)
    {
        if (controller is < 0 or > 3) throw new ArgumentOutOfRangeException(nameof(controller), controller, "a controller is 0 to 3");
    }
}
