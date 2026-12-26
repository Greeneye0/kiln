# Windows content and controllers: the disk container and the wired DualSense

Two Windows client features from 0.2.0-dev.33.3 that add no new I/O call for mods:

- **`assets.disk_container`**: kiln.assets can serve mod blobs from a real file the game's Windows 11 I/O ring reads
  itself, so the game keeps its native I/O ring while mods add content. Opt-in from 0.2.0-dev.33.3, on by default
  (`"auto"`) since 0.2.0-dev.33.20.
- **`ui.pad_rumble.usb`** and **`ui.pad_touch`**: a DualSense or DualSense Edge plugged in by USB (which the game reads
  through DirectInput) rumbles with `PadRumble`, and its touchpad reaches client mods through `PadInput.Touchpad` and
  `PadInput.OnTouchpad`.
- **`ui.pad_input.dinput`** (since 1.0.0): the buttons, sticks and triggers of a wired DualSense, for Kiln's screens, the
  Keys page, `Pad:` bindings, `KeyInput` and `PadInput`.
- **`ui.pad_triggers.usb`** and **`ui.pad_triggers.game`** (since 1.0.0): a mod's effects on the adaptive triggers of a wired
  DualSense, and the effect that the game requests for them (`PadTriggers`).

Mod-facing guide with examples: [../modding/windows-content-and-controller.md](../modding/windows-content-and-controller.md).

> **Evidence.** Host tests use fake files and HID reports. The checks also include managed tests and a
> read-only study of client 27234833. The disk container became the default in 0.2.0-dev.33.20.
> The touchpad bytes of the DualSense report still need confirmation with a real controller.

| Layer | Where |
|---|---|
| Disk container | `native/services/assets/container_disk.h` (portable rules), `container_disk_win.cpp` (the file), `store.cpp` (publication), `assets.cpp` (admission), `hooks.cpp` (the game's open), `ioring_gate.h` (the setting) |
| DualSense | `native/services/ui/dualsense.h` (reports, slots, touch feed, manager; portable), `dualsense.cpp` (Windows HID transport, table glue), `rumble.cpp` (routing), `input.cpp` (device changes, the active slot) |
| DualSense input | `native/services/ui/dinput_pad.h` (mapping, what the game may see, a reader's memory; portable), `dinput_pad.cpp` (the hook), `input.cpp` (the slots, shared with XInput), `sigdb/symbols/client.d/client-dinput-pad.json` |
| Adaptive triggers | `native/services/ui/trigger_mix.h` (a mod's effects and which one plays; portable), `dualsense.h` and `rumble.cpp` (the report), `game_triggers.h` (the game's requests; portable), `game_triggers.cpp` (the tap), `sigdb/symbols/client.d/client-adaptive-triggers.json` |
| C table | `native/core/abi/services/kiln_ui_input.h`: `touch_status`, `touch_read`, `KilnUiRumbleState.backend/slot`, `trigger_play` to `game_trigger_read` (appended) |
| Managed | `Kiln.Ui`: `PadBackend`, `PadRumbleState.Backend/Reason`, `PadInput.Touchpad`, `PadInput.OnTouchpad`, `TouchContact`, `PadTouch`, `TouchpadStatus`, `PadTriggers` |
| TestKit | `KilnHarness.Input.PlugDualSense`, `SetDualSense`, `Touch`, `UnplugDualSense`, `SetGameTrigger` |
| Tests | `native/services/assets/tests/` (`test_container_disk`, `test_store`, `test_ioring_gate`), `native/services/ui/tests/dualsense_test.sh`, `Kiln.Ui.Tests` (`PadTouch*`, `PadRumble*`, `PadTriggers*`), `Kiln.TestKit.Tests` (`PadTouchKit*`, `PadTriggersKit*`), `Kiln.Contract.Tests` (`AssetsDisk*`) |

## The disk container (`assets.disk_container`)

### Contract and side

Nothing new to call. `Assets.AddBlob`, `Assets.OverrideBlob`, assets.json and native `blob_add` keep their contract and
their capability (`assets.content`). With the disk container on, kiln.assets writes each blob into a separate range of one
file. The game reads those ranges through its I/O ring. A mod that wants to know can ask `Capabilities.Is("assets.disk_container")`.

The disk container requires a Windows 11 game client with a working I/O ring, including when you host a world.
A dedicated server, Windows 10, Wine/Proton or `--disable-ioring` uses the memory queue for every setting below.

### The setting (operators)

Set `"assets": {"ioRing": ...}` in kiln.json. A valid `KILN_IORING` environment value takes precedence.
The table assumes a working ring and successful file setup.

| Value | The game's I/O ring | Mod blobs |
|---|---|---|
| `"auto"` (default) | kept | from Kiln's file since 0.2.0-dev.33.20 |
| `"disk"` (since 0.2.0-dev.33.3) | kept | from Kiln's file |
| `"off"`, `"0"`, `"false"` | always hidden (Kiln before 0.2.0-dev.32.37) | from memory |
| `"on"`, `"1"`, `"true"` | never hidden | files Kiln serves for mods may not load |

Since 0.2.0-dev.33.20 `"auto"` requests the same file as `"disk"`. Kiln leaves your settings file unchanged.
If Kiln cannot prepare that file, it uses the [earlier automatic rules](assets.md#the-games-io-ring-020-dev3237).
It switches to memory when a mod needs files or is new or updated. Otherwise the game keeps the ring without
Kiln's file. Check the `I/O ring decision` line in kiln.log for the reason. To force memory, use `"off"` and
restart. Stretched or repeated terrain textures have also been seen with the ring on. Their cause remains open.

### Publication, refusal and ownership

- **Write before the game sees it.** Each blob goes into its own extent: a 16 KiB-aligned range that is never reused. The
  bytes are padded with zeros, written, read back and compared. Only then does the game's content map list the blob.
- **Refusal.** A failed or short write, a failed read-back or a mismatch is logged with the reason. The blob is then
  refused (`KILN_ERR_UNAVAILABLE`, which reaches C# as `KilnUnavailableException` naming `assets.content`) and is never
  listed. Kiln never reuses that offset. Registrations made before queue creation still depend on queue admission.
- **The only copy (33.35).** With the content file in use, Kiln keeps no copy of a blob in memory once it has written it
  and read it back. `blob_read` and a sound's hash check read the bytes back from the file, so a `blob_read` of a blob
  Kiln serves is a read of the drive. A read the drive refuses is an error to that caller (`KILN_ERR_INTERNAL`), with a
  line in kiln.log.
- **Admission.** Kiln needs working content hooks and the game's `CloseHandle` import to track the lifetime of the
  queue. If either is missing or the file cannot be prepared, the earlier automatic rules apply.
  The disk capability stays pending until the game accepts its queue with one unbuffered overlapped reader opened
  on the queue creation thread. A single global map can serve only one queue. A second content queue, ambiguous
  readers, a missing open, queue failure or reader close disables disk publication for the rest of the process.
  The capability gives the reason. Existing reads retain their bytes and subsequent queues get only the game archives.
  Once the game has chosen the ring, switching to memory requires a restart with `"off"`.
- **Lifetime.**
  - There is one file per game process: `kiln/data/assets/kiln-content-<pid>-<stamp>.dat`. Parallel starts never share one.
  - The file stays open for writing for the process's life and never shrinks. Nothing in it is rewritten, so a read in
    flight for a blob that was replaced or removed still reads the bytes that were there.
  - A mod's unload removes its registrations from the content map. Their bytes stay in the file until the process ends.
  - Disk use grows with every registration, including replacements and partial writes. Kiln cannot reclaim
    extents while the game may still read them. A full disk refuses writes.
  - The next client start attempts cleanup even if the player has switched back to `"off"`. An open writer denies
    delete sharing, so a parallel game keeps its file. Kiln chooses the paths under its data folder.
- **The game's open.** The ring opens the file with read sharing only. Kiln's hook adds write sharing for Kiln's own file
  alone, so Kiln can keep appending blobs registered after `OnLoad`. Kiln answers none of the ring's reads.

### Evidence

Read statically in client 27234833:

- The ring's open is `CreateFileW(GENERIC_READ, FILE_SHARE_READ, OPEN_EXISTING, NO_BUFFERING | OVERLAPPED)` at
  `0xf64d5b`.
- `GetFileSizeEx` at `0xf64d7f` is only a success check; the size is never read again. A file that grows after the open is
  expected to work without a generation switch. Reading newly appended ranges still needs a real-client check.
- The ring then sets bypass I/O (`0xf64df8`) and creates the ring (`0xf64f5c`).

A Windows 11 check needs to show the game opening the file and reading content added after the open.
Proton uses the memory queue.

## The wired DualSense (`ui.pad_rumble.usb`, `ui.pad_touch`)

### Contract and side

- **Client only.** It needs a game client with its window: never a dedicated server, and Kiln never reads controllers
  there. A hosted world is a client, so its host's DualSense works.
- **One USB controller type.** Kiln serves a DualSense (054C:0CE6) or DualSense Edge (054C:0DF2) on USB with 64-byte
  input and 48-byte output reports. A matching USB parent is required before a descriptor query. Kiln checks
  the gamepad usage, IDs and both lengths again on the shared handle. It opens the controller without exclusivity, so it stays the game's DirectInput
  controller.
- **What Kiln writes.** Only the output report 0x02: flags 0x03 and 0x04 and the two motor bytes, the trigger bytes while Kiln
  has an effect or a release for them (below), every other byte zero. When both motors are 0, the motor flags are 0 too: the
  motors stop, and the controller can play haptic audio again (since 1.0.0). A controller whose motors and triggers Kiln never
  used gets nothing, also not at the game's exit or after a crash (since 1.0.0).
- **What Kiln reads.** Only input report 0x01.
- **Never opened or written:**
  - a DualSense over Bluetooth (report 0x31 would switch the controller's mode);
  - other Sony controllers;
  - every other device.

### Backend readiness

- **Start.** The backend starts at the first rumble, trigger or touch call (`PadRumble.Play`, `PadRumble.State`,
  `PadTriggers.Set`, `PadTriggers.State`, `PadInput.Touchpad`, `PadInput.OnTouchpad`), or once the game reads a DualSense (since 1.0.0). It needs the game window
  to be up; until then it is asked again at the next call.
- **Unavailable.** If Windows' HID libraries cannot be loaded, all three rows (`ui.pad_rumble.usb`, `ui.pad_triggers.usb`,
  `ui.pad_touch`) are UNAVAILABLE with the reason, and XInput
  rumble works as before. Under Wine/Proton they are UNAVAILABLE (service-missing) from the start: Kiln loads no
  HID library, starts no scan and opens no controller, so Linux players keep the game's own controller handling.
- **Scanning.** Once started, Kiln looks for controllers every second and at each device change. It opens a controller
  after a successful query only, and a controller that failed is retried after 5 s. A device listing that fails is not
  an unplug: Kiln keeps the last good listing until one succeeds.
- **The rows.** They are PENDING until a wired DualSense opens and starts its reader, then AVAILABLE ("a wired DualSense at controller
  N"). When all four slots belong to XInput and a wired pad is waiting, the reason says there is no free slot.
  Other reasons cover missing devices, Bluetooth, Steam Input, unsupported Sony controllers and failed opens.

### Controller slots

Kiln numbers controllers 0 to 3, as XInput and `PadInput.Read` do.

- **XInput first.** A slot with an XInput controller is XInput's. While a wired DualSense is listed or still open, the
  scan also asks the loaded XInput libraries which slots are connected, even before the first game poll or when the
  input hook is off. A newly discovered slot receives its current effects after Kiln stops any displaced USB output.
  Without a wired DualSense the scan asks nothing, so the game's own polls alone choose the active controller.
- **Placement.** Each wired DualSense takes the lowest slot no XInput controller has, in device-path order, and keeps it.
  Bluetooth and unsupported controllers only appear in slots left over after placement.
- **Moves.** If an XInput controller arrives at its slot, the DualSense moves to another free slot. Its motors are set to
  0 on the move, and the slot's effects follow the new owner.
- **Steam Input.** With Steam's overlay loaded and an XInput controller connected, Kiln leaves every wired
  DualSense to Steam to avoid driving one pad twice. Its slot is Occupied. This rule also applies if the XInput
  controller is a separate Xbox pad. Kiln cannot tell whether Steam actually mapped the DualSense.
  Steam can present the pad at another slot before any poll reports it. While the overlay is loaded and a wired route
  is open, rumble starting at a slot no scan has placed waits for the scan that silences USB output; stops never wait.
- **What `PadRumble.State(c)` says.** `Backend` is `DualSenseUsb`, `XInput` or `None`, and `Reason` says why in a
  sentence. Equality (`==`, `Equals`, `GetHashCode`) still compares the six motor values only, as since 0.2.0-dev.32.37.

### The active slot

`PadRumble.ActiveController` (-1, `KILN_UI_PAD_ACTIVE`) is chosen in this order:

1. the controller the player moved last, XInput or wired DualSense;
2. else XInput's active controller;
3. else the first XInput controller;
4. else the first wired DualSense.

A change to the controls counts while a stick is off centre, a trigger reaches 30/255, or a button, d-pad direction
or touchpad click is held. Repeated identical reports and a finger resting on the pad do not count.

### Rumble and its cancellation

A served slot sends the mixed strengths in one USB report. When an effect ends, a mod calls `PadRumble.Stop`
or `StopAll`, or the mod unloads, the strongest remaining effects still apply. If none remain, Kiln sends zero.

The controller stops its motors by itself about five seconds after a report. While an effect runs, Kiln sends the same
report again once a second, so a long effect plays to its end.

Losing window focus mutes the motors until focus returns. Kiln also requests zero when the window closes,
when a controller changes slots or disconnects, and before cancelling the readers at shutdown. A physically
unplugged controller may already be unreachable. Crash cleanup is best effort and skips a busy output lock.

No report is ever sent to a controller Kiln does not serve.

### Adaptive triggers (`ui.pad_triggers.usb`, since 1.0.0)

- **The effects.** `PadTriggers.Set` takes resistance (mode 0x21), weapon (0x25) or vibration (0x26), in the 10 zones and 8
  steps of the controller. A weapon effect takes two ordered zones. Kiln warns once and still sends it if either zone
  lies outside 2 through 8. A vibration takes 1 to 255 Hz.
- **The newest wins.** For each trigger the newest effect that has not ended plays. Two effects are never mixed.
- **One report.** Motors and triggers go out in the same report. The bit of a trigger is set only while it has an effect or its
  release is due, so a rumble leaves the triggers alone, and a trigger effect leaves the motors running.
- **Released.** A world change ends the old world's effects, including those waiting for a controller.
  Kiln sends mode 0x05 (off) when the last effect on a trigger ends, on focus loss, when the window closes, when
  the slot moves or is left to Steam or XInput, at the exit and, as one try, at a crash. A release that fails is sent
  again by the scans until it arrives, also when the controller comes back at another slot.
- **An effect that fails.** Kiln schedules a retry within a second, even if only a held trigger effect remains.
  `State` shows the last confirmed mixer output. `TryGet` reads a live request even if the controller is missing.
- **XInput.** XInput has no adaptive triggers. A trigger effect makes no `XInputSetState` call.

### The trigger effect that the game requests (`ui.pad_triggers.game`, since 1.0.0)

In each step of the client world the game requests one of 16 effects for the local player, from a function that does nothing
on PC. Kiln reads the effect and the player's setting just before that call (the tap `ui.adaptiveTriggers.picked`,
`sigdb/symbols/client.d/client-adaptive-triggers.json`). It plays none of them.

- **Only while somebody listens.** The tap goes in with the first `PadTriggers.OnGameEffect` and comes out one frame after the
  last listener went.
- **The end.** The effect becomes 0 at a world change, after two steps without a request, or after 250 ms without a step.
- **Mouse and keyboard.** The game requests an effect only while the player's last input came from a controller. Otherwise the effect is 0.
- **When it is off.** On a game build where the place is not found, only this feature is off. Setting effects still works.

### The touchpad

- **Coordinates.** `X` runs from 0 at the pad's left edge to 1 at its right edge, from the report's 12-bit value
  (0..1919). Samples carry the first contact only. Y and a second finger are unverified on hardware
  and omitted from the API. `TouchpadStatus.Contacts` is 1 when available.
- **Samples.** One sample per change of the click, the contact or its X.
  - Click edges are never merged, so a press and a release between two frames are two calls.
  - A move that nobody has read yet merges into the move before it.
  - Kiln keeps the last 256; a reader that falls behind gets `Gap` on the next sample.
- **Releases Kiln makes.** Kiln publishes a release (`PadTouch.Reset`) when:
  - the game window loses the front (nothing is published while it is in the back);
  - the world changes;
  - the controller is unplugged;
  - a read fails.

  At focus loss and client world changes, unread presses are discarded before the next UI tick.
  A click held on the same controller through either change, or pressed while the window was in the back, stays
  up until the player releases it. Whenever Kiln starts reading a controller (the first open, a retry after a failed
  read, the end of a Steam takeover or of all four slots being taken, a replug), it waits for an up report before
  counting a press, so a click already down never counts as new.
- **Delivery.** `PadInput.OnTouchpad` hands samples over on the game's UI thread, once per UI frame, in order. Changes
  from before the subscription are not handed over. The subscription ends when it is disposed or when its mod unloads.
  `PadInput.Touchpad(c)` never throws for a missing backend: `Available` is false and `Reason` says why.
- **Refusal.** `PadInput.OnTouchpad` throws `KilnUnavailableException` (`ui.pad_touch`) if the input table or UI tick
  is missing or refused, or if Kiln cannot read the initial touch history. A subscription can start before the first
  client window opens, when the history is empty. It can also wait for a controller to be connected.

### The C table (`kiln_ui_input.h`, appended)

- **`trigger_play(owner, const KilnUiTrigger*, handle*)`**, **`trigger_stop(handle)`**, **`trigger_stop_owner(owner)`** and
  **`trigger_state(controller, KilnUiTriggerState*)`** (since 1.0.0) set and read the effects on the adaptive triggers.
- **`trigger_get(handle, KilnUiTrigger*)`** (since 1.0.0) reads a live request with its resolved controller slot.
- **`game_trigger_listen(owner, handle*)`**, **`game_trigger_unlisten(handle)`** and **`game_trigger_read(after, out, item_size,
  cap, written)`** (since 1.0.0) give the changes of the effect that the game requests. The last change is the last known state.
- **`touch_status(controller, KilnUiTouchStatus*)`** gives the slot's backend, its `KILN_UI_PAD_SLOT_*`, the contacts per
  sample (1, or 0 when not served) and the samples published so far.
- **`touch_read(after, out, item_size, cap, written)`** copies the samples after `after`, oldest first. `seq` rises
  across controllers and is never 0. Samples carry the `KILN_UI_TOUCH_RESET` and `KILN_UI_TOUCH_GAP` flags.
- **`KilnUiRumbleState`** gains `backend` and `slot` (40 bytes). A caller that passes the 32-byte record
  (`KILN_UI_RUMBLE_STATE_V1_SIZE`) is still served.

Readers check `header.size` against each slot they call.

## A wired DualSense's input (`ui.pad_input.dinput`)

The game reads a DualSense through DirectInput, so Kiln's XInput hooks never see it. Kiln hooks the one place where the
game reads its DirectInput pads, right after `GetDeviceState`, and hands the state to the code behind the XInput hooks.

- **What it serves.** A DualSense (054C:0CE6) by USB. The DualShock 4, the DualSense Edge and Bluetooth are left as they
  are.
- **Buttons.** Cross, Circle, Square, Triangle are A, B, X, Y. L1, R1, L2, R2, L3, R3 are LB, RB, LT, RT, LS, RS. Create
  is Back and Options is Start. The sticks and triggers have XInput's ranges, and Kiln's screens use XInput's dead zones.
- **What the game gets.** Its own state, unchanged, unless Kiln has the input or a mod kept a button.
- **Slots.** The slot of the rules above, whether or not the motors could be opened. Where Kiln runs no scan (Wine and
  Proton, or no HID library), it is the lowest slot without an XInput controller. An XInput controller that comes to the
  slot takes it at its first good poll. A failed XInput poll leaves the DualSense's slot alone.
- **Wine and Proton.** Not tried. In Wine's source DirectInput answers the two questions Kiln asks the pad (its ids and
  its path), so its buttons should arrive there. The path does not name Bluetooth there, so a DualSense over Bluetooth may
  count as well.
- **Steam Input.** While the DualSense is left to Steam, Kiln counts none of its presses. The game still reads an idle pad
  while Kiln has the input.
- **Letting go.** When the pad is lost or its slot changes, everything it held is released there. A button that is down
  all that time counts again only once it was let go. A button the game did not see go down stays hidden from it until
  then.
- **Another window in front.** From the game's code, it reads no controller at all then, XInput or DirectInput. What was
  held stays held for Kiln until the player comes back. The first DirectInput read then fails, which is such a loss.
- **A busy mod.** A mod's handler for a press runs while Kiln holds that controller's slot. Another thread that polls the
  same controller meanwhile waits 5 ms at most. Then the game reads what was decided at the last poll, and a button that
  went down since waits for the next one. This holds for XInput controllers too.
- **When it is off.** On a game build where the place is not found, only this feature is off, and kiln.log says so. If the
  place is there but the hook fails, `ui.pad_input.dinput` is UNAVAILABLE (faulted) with the reason.

### Evidence

The input's rules have host tests (`dinput_pad_test`) and tests against fake DirectInput and XInput pads in the window
input harness (`pad-dinput`; `pad-locks` for two threads at one controller). `pad_input_sigdb_test.py` checks the place in a client exe. With
0.2.0-dev.33.30 and this change, a DualSense was used in the game on Windows (client 27410447): Kiln's menu, the Keys
page, a `Pad:` binding, unplugged with a button held, two DualSenses, and an Xbox controller that came and went with
Steam's overlay loaded. Wine and Proton were not tried with a controller.

The report layout follows the public DualSense documentation. The host tests feed fake descriptors and reports:

- device kinds: USB, Edge, Bluetooth, DualShock 4, Xbox, short and unknown devices;
- slot changes: hotplug, slot moves with zeroing, two pads, a refused open, failed I/O and retry, Steam;
- touch and lifetime: focus and world resets, shutdown and crash zeroing;
- triggers: the bytes of each effect, which effect plays, a rumble and a trigger effect together, each release and a release
  that fails.

The game's requests have host tests (`game_triggers_test`), the whole path with a stand-in core in the window input harness
(`game-triggers`), and `game_triggers_sigdb_test.py`, which checks the place in a client exe. The place, the effects and the times
of the requests were seen in the running game (client 27410447) with a debugger, and then with Kiln.

**Seen with a DualSense on USB in the game** (Windows, client 27410447, the native part of this change on 0.2.0-dev.33.33): the
three trigger effects on L2 and on R2, a rumble of 8 seconds, a rumble together with a trigger effect, the release while
another window is in front and when the game closes, an effect that comes back after an unplug, and the effects that the game
requests for a bow and a staff. On 0.2.0-dev.33.35 a C# mod used `PadTriggers` and
`PadRumble` for the three trigger effects, a rumble together with a resistance, and a resistance on R2 that follows the bow. Its
effects ended when it was reloaded. For that test, a few helper calls in `PadTriggers` for mods that are unloading were replaced,
because 0.2.0-dev.33.35 does not have them.

TSan covers the manager, and the Windows build compiles.

**Still to be seen with a real controller on Windows:**

- haptic audio still playing after a mod's rumble;
- the click and X following a finger, edge to edge;
- the Steam Input rule with Steam's overlay.
