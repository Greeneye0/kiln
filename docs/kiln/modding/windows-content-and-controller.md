# Wired DualSense buttons, rumble, touchpad and adaptive triggers; mod content on Windows 11

Since Kiln 0.2.0-dev.33.3 a **DualSense or DualSense Edge plugged in by USB** rumbles with `PadRumble` and its touchpad
reaches client mods. Before, only XInput controllers rumbled: an Xbox controller, or a DualSense with Steam Input on.
Kiln drives the wired DualSense itself and never touches one on Bluetooth. Since 1.0.0 the buttons, sticks and triggers of
a wired DualSense reach mods as well, and a mod can set effects on its adaptive triggers. Reference and rules:
[../services/windows-content-and-controller.md](../services/windows-content-and-controller.md).

> **Touchpad: not checked with a real controller yet.** Host tests with fake controller reports and C# tests cover it.
> Rumble and the trigger effects were tried in the game with a DualSense on Windows, also through the C# API. The buttons were tried in the game on Windows. Tell us what you see.

## Buttons, sticks and triggers

There is nothing to add for a DualSense: what your mod does for an Xbox controller works with it too. That goes for `Pad:`
key bindings, `KeyInput.Listen` with `KeyListenFlags.Pad`, and `PadInput.Read`.

```csharp
KeyBindings.Register("whistle", "Pad:LB+Y", Whistle);   // L1 + Triangle on a DualSense

var pad = PadInput.Read(0);
if (pad.Connected && pad.IsDown(PadButtons.A))          // Cross
    Climb(pad.LeftStick);
```

| DualSense | In Kiln |
|---|---|
| Cross, Circle, Square, Triangle | `A`, `B`, `X`, `Y` |
| L1, R1, L2, R2 | `LB`, `RB`, `LT`, `RT` |
| L3, R3 | `Pad:LS`, `Pad:RS`; `PadButtons.LeftStick`, `PadButtons.RightStick` |
| Create, Options | `Back`, `Start` |

- **Which number.** An Xbox controller comes first. The DualSense has the lowest free number, so it is controller 0 when
  it is the only one. It moves when an Xbox controller takes its number.
- **What is left out.** The PS button and the touchpad click are not `Pad:` buttons. For the click use
  `PadInput.OnTouchpad`, below. A DualSense Edge, a DualShock 4 and a DualSense over Bluetooth need Steam Input for their
  buttons.
- **Is it there?** `Capabilities.Is("ui.pad_input.dinput")` says whether Kiln can read it on this game build.

## Touchpad and rumble, with cleanup

```csharp
using Kiln;

public sealed class TouchpadPing : Mod
{
    private IDisposable? _touch;

    public override void OnLoad()
    {
        var pad = PadInput.Touchpad(0);
        Log.Info(pad.Available ? "touchpad ready" : $"no touchpad yet: {pad.Reason}");

        try
        {
            _touch = PadInput.OnTouchpad(t =>
            {
                if (t.ClickDown)
                    PadRumble.Play(t.Controller, 0.2f, 0.6f, TimeSpan.FromMilliseconds(120));
                if (t.Fingers is [{ Active: true } finger, ..])
                    Log.Info($"controller {t.Controller}: finger at {finger.X:P0} from the left");
            });
        }
        catch (KilnUnavailableException e)
        {
            Log.Info($"Touchpad events unavailable this start ({e.Message})");
        }
    }

    public override void OnUnload() => _touch?.Dispose();
}
```

- **The handler.** It runs on the game's UI thread, once per change and in order. A press and a release between two
  frames are two calls (`ClickDown`, then `ClickUp`).
- **What a sample carries.** `t.Fingers` holds the first contact. Its `X` runs from 0 (left edge) to 1 (right edge). Y
  and a second finger are unverified and omitted from the API.
- **Kiln's releases.** When the game window loses the front, the world changes or the controller is unplugged, Kiln sends
  a release with `t.Reset` set. A held click stays released across focus and world changes
  until the player lets go. The same goes for a click already down when Kiln starts reading the controller, including
  after a replug.
- **Cleanup.** Dispose the subscription in `OnUnload`. Kiln also ends it when the mod unloads.
- **No backend.** `PadInput.Touchpad(c)` never throws for one: `Available` is false and `Reason` says why (none
  connected, Bluetooth, Steam Input has it, an Xbox controller, Wine/Proton).
- **Subscription unavailable.** On a dedicated server or older Kiln, or if the UI tick or first history read fails,
  `OnTouchpad` throws `KilnUnavailableException` for `ui.pad_touch`. On a supported client you can subscribe before plugging in.

## Which controller rumbles

`PadRumble.Play(PadRumble.ActiveController, ...)` rumbles the controller the player used last, XInput or wired DualSense.
`PadRumble.State(c)` says where a slot's rumble goes and why:

```csharp
var s = PadRumble.State(1);
Log.Info($"{s.Backend.DisplayName()}: {s.Reason}");   // "wired DualSense: a wired DualSense (USB): Kiln sets its motors"
```

Effects stop when they end, on `PadRumble.Stop` or `StopAll`, when your mod unloads, while the game window is in the back,
and when the controller is unplugged.

## Adaptive triggers

Since 1.0.0 a mod can set what L2 and R2 do under the player's finger. A pull has 10 zones, from 0 (released) to 9 (fully
pulled), and a force has 8 steps.

```csharp
// R2 pushes back from zone 2 on, until you stop it
TriggerHandle held = PadTriggers.Set(PadRumble.ActiveController, PadTrigger.R2,
    PadTriggerEffect.Resistance(start: 2, strength: 5), TimeSpan.Zero);
if (PadTriggers.TryGet(held, out var slot, out var side, out var effect, out var duration))
    Log.Info($"Controller {slot}, {side} requested {effect} for {duration} (zero means held)");
PadTriggers.Stop(held);

// L2 vibrates for a quarter of a second
PadTriggers.Set(0, PadTrigger.L2, PadTriggerEffect.Vibration(start: 0, strength: 4, hz: 25), TimeSpan.FromMilliseconds(250));
```

- **The three effects.** `Resistance` pushes back from a zone on. `Weapon` pushes back between two zones and then gives way,
  like the trigger of a gun. `Vibration` vibrates from a zone on.
- **Weapon zones.** Choose two different zones in order from 0 to 9. The usual range is 2 through 8.
  Kiln warns once and sends zones outside that range too. How a controller responds there is untested.
- **More than one effect.** The newest effect on a trigger plays. When it ends, the one before it comes back if it has not
  ended. So when you replace an effect, set the new one first and then stop the old one. In the other order the trigger goes
  loose for a moment, which the player feels. An effect without an end that you do not stop stays below the new one.
- **Cleanup.** Effects end when your mod unloads or the client world starts or stops. Kiln releases the triggers
  while the game is in the background or Steam takes the controller. A live effect resumes when control returns.
- **No controller.** An effect waits while no wired DualSense is there, and plays when one comes. So a valid handle does not mean
  that there is a controller.
- **Is it there?** `PadTriggers.State(c)` says whether effects reach the triggers of controller `c`, and why not.
- **Read back a request.** `TryGet` gives the chosen slot and trigger, the effect and its original duration while the
  request is live, even if it is waiting. Duration rounds up to whole milliseconds, up to 4,294,967,295 ms.
- **Multiplayer.** Only the local client needs Kiln 1.0.0. A 33.x server has nothing to send or install. A client on
  33.x keeps its usual controller behavior when it joins a 1.0 server.

Enshrouded requests a trigger effect for its player in each step of the world, but does not play it on PC.
`PadTriggers.OnGameEffect` tells you each change. This mod puts a resistance on R2 while the player holds a bow:

```csharp
using Kiln;

public sealed class BowTrigger : Mod
{
    private IDisposable? _game;
    private TriggerHandle _held;

    public override void OnLoad()
    {
        try
        {
            _game = PadTriggers.OnGameEffect(c =>
            {
                var old = _held;
                _held = c is { Enabled: true, Effect: GameTriggerEffect.BowCharging or GameTriggerEffect.BowChargingComplete }
                    ? PadTriggers.Set(PadRumble.ActiveController, PadTrigger.R2, PadTriggerEffect.Resistance(2, 5), TimeSpan.Zero)
                    : default;
                PadTriggers.Stop(old);  // after Set: the trigger does not go loose in between
            });
        }
        catch (KilnUnavailableException e)
        {
            Log.Info($"The game's trigger effects can't be read this start ({e.Message})");
        }
    }

    public override void OnUnload() => _game?.Dispose();
}
```

- **The first call** gives the last state that Kiln knows. After that there is one call for each change, on the game's
  UI thread. At the title there is no first call before the first request of the game. Kiln watches only while a mod listens, so
  the first call can be an old `None`; the right effect follows at the game's next step.
- **The game gives a name only.** It does not say how strong an effect is, or which trigger it is for. Your mod decides that.
- **The player's setting.** `Enabled` is false when adaptive triggers are off in the game's settings. Kiln still plays what
  you set, so leave your effect out when the player does not want any.
- **Timing.** A change can come one frame late. A world change clears the old request. Pausing takes about a quarter
  of a second to report `None`.
- **Only with a controller in use.** While the player's last input came from mouse and keyboard, the game requests no effect and you
  get `None`. Seen with a DualSense; an Xbox controller was not tried. You can also use the changes for something else, for
  example a sound.

## Testing with the TestKit

```csharp
using var kiln = new KilnHarness();
kiln.Step();
kiln.Input.PlugDualSense(0);
var got = new List<PadTouch>();
using var sub = kiln.Run(() => PadInput.OnTouchpad(got.Add));
kiln.Input.Touch(0, clicked: false, x: 0.25f);   // a finger down
kiln.Input.Touch(0, clicked: true, x: 0.25f);    // pressed: got[^1].ClickDown
kiln.Input.FocusLost();                          // Kiln's release: got[^1].Reset
```

Buttons, sticks and triggers (`SetDualSense` is since 1.0.0):

```csharp
kiln.Input.PlugDualSense(0);
kiln.Input.SetDualSense(0, PadButtons.A, leftStick: new Vector2(0, 1));   // Cross held, the left stick up
Assert.True(kiln.Run(() => PadInput.Read(0)).IsDown(PadButtons.A));
kiln.Input.Down(KeyChord.Parse("Pad:A").VirtualKey);                      // the press, for listeners and bindings
```

The trigger effect that the game requests (since 1.0.0). The kit has no triggers, so `PadTriggers.Set` gives the default
handle there:

```csharp
var effects = new List<GameTriggerChange>();
using var game = kiln.Run(() => PadTriggers.OnGameEffect(effects.Add));
kiln.Input.SetGameTrigger(GameTriggerEffect.BowFire);   // effects[^1].Effect
```

## Mod content on Windows 11

Keep using `Assets.AddBlob`, `Assets.OverrideBlob` and assets.json. Since 0.2.0-dev.33.20 the Windows 11
default `"assets": {"ioRing": "auto"}` requests the same file as `"disk"`. Kiln writes each blob to its own
range and reads it back before listing it. If setup fails, Kiln uses memory when it expects mod files.
If the game later refuses the queue or fails to open the file, restart with `"ioRing": "off"` to force memory.
Once the file is in use, a failed write refuses that registration with `KilnUnavailableException`.
Registrations before queue creation still depend on the game opening the file. `Capabilities.Is("assets.disk_container")` says whether this
start uses the file.
