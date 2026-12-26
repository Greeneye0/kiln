# Controller rumble on PC (kiln#251)

Client Steam build 27234833 (`enshrouded.exe` sha256 `598f0973…`, TimeDateStamp `0x6B181721`). RVAs are client RVAs
(image base `0x140000000`). Reported by zetsubou-io in kiln#251; checked here with llvm-objdump over the exe, the
game's reflection (`tools/kfc/kfc.py types`) and a survey of the client's sound containers (`tools/kfc`).

Evidence tags as in [audio.md](audio.md): **[refl]** reflection, **[data]** game files with counts, **[dis]**
disassembly, **[report]** zetsubou-io's findings in kiln#251 (not re-run here), **[hyp]** not verified.

## Short answers
- **The game's vibration is sound-driven.** A `SoundContainerResource` with `gamepadVibration` on also plays its sound
  (or the clip of its `extraRumble` entry) on a "gamepad vibration" output, at `gamepadVibrationIntensity`, for a pad
  that takes audio as haptics. **[refl] [dis]**
- **The PC build never creates that output.** The caller of `SoundSystem::create` (`0x107C0F0`) writes
  `mov word [rsp+0x69], 0` at `0x911A1B`: the option bytes for the gamepad speaker (+0x29) and the gamepad vibration
  (+0x2A) are 0, so the outputs' ids at `SoundSystem+0x3AC98` (speaker) and `+0x3AC9C` (vibration) stay 0. **[dis]**
- **Turning it on is not enough** (zetsubou-io's run): with +0x2A set the output exists and fills (the WASAPI back end
  never opens the pad's endpoint, nothing drains it; after 8 sounds `[sound] Failed to add new instance into bus ''`).
  Kiln does not turn it on. **[report]**
- **XInput's setter is in the exe but never called.** `0xFDEF60` (one device: two floats into `XINPUT_VIBRATION` at
  +0x38, then a flush) and `0xFDEF90` (find the device by id) end in `0xFDEFF0`, which calls `XInputSetState` (log
  `[rumble] XInputSetState returned result value 0x%08x.`); nothing calls the two setters. **[report] [dis]**
- **What Kiln does:** it observes the moment the game decides to send a sound to the vibration output (on PC too: the
  decision comes before the test of the output's id) and reports it (kiln.audio `subscribe_vibration`,
  `Audio.OnGamepadVibration`, with the local player's position from the client world's last step as the listener); it
  drives the motors itself through `XInputSetState` of the XInput library the game polls (kiln.ui.input `rumble_play`,
  `PadRumble`); and the player's "Controller rumble" setting (off by default) maps the first onto the second. No game
  byte is written.

## Where the game decides (SoundPlay `0x109BE60`) **[dis]**
`SoundPlay(SoundSystem* sys /*rcx*/, Request* request /*rdx -> rdi*/, ...)` starts one queued sound request on the
main thread (`SoundStart` queues it). With `rsi` the `SoundContainerResource` and `r13` the chosen entry:

| Where | What |
|---|---|
| `0x109C38C..0x109C3AE` | `[rbp+0x70]` = vibration wanted: the container's `gamepadVibration` (+0x48) and the request's flag bit 0x8 (`[rdi+0x19]`; a play for the local pad **[hyp]**) |
| `0x109C3AE..0x109C409` | the main output (skipped with `muteOnMain`, +0x40) |
| `0x109C412..0x109C4F9` | the speaker output: `gamepadSpeaker` (+0x41), id `[sys+0x3AC98]`, volume `gamepadSpeakerVolume` (+0x44) |
| `0x109C4FD` | `cmp [rbp+0x70], r14b; je` past the vibration block |
| **`0x109C507`** | `lea r12, [r15+0x3AC9C]`: **Kiln's tap** (`audio/SoundPlayVibration`), past the decision, before the id test |
| `0x109C50E` | `cmp [r12], r14d; je`: the output does not exist (PC): skip |
| `0x109C518` | `test al, 2; jne`: the request's flag 0x2 (`[rbp+0x60]` = `[rdi+0x19]`): no pad output |
| `0x109C541..0x109C56B` | the clip: the entry's sound GUID `[r13+4]`; when `extraRumble` (+0x68, `BlobOptional`: `i32` offset from the field) is set, the clip at `+0x68 + offset` instead; volume `gamepadVibrationIntensity` (+0x4C), pitch 1.0 |
| `0x109C58B` | the start on the vibration output (`0x1097A30(sys, flags, output id, &clip, &params)`); its failure logs `Failed to start gamepad vibration sound for '%s'` (`0x1E0E630`) |

The request's position is at `[rdi+0x60]` (x, y) and `[rdi+0x70]` (z), 32.32 fixed metres, the same that goes into the
main output's play parameters (`0x109C352`, `0x109C366`). The tap reads `rsi`, `r13`, `rdi` and `al`, all set on every
path into `0x109C4FD`.

**What the site does not give** (review of kiln#251, 12-11): **[dis]**
- **The container's GUID.** The request holds no GUID: SoundPlay takes the container from a 32-bit resource handle at
  `[rdi+0x30]`, resolved through the sound system's resource manager (`sys+0x118`, `0x10A8C60`) at `0x109BE96..0x109BF32`;
  `rsi` is the loaded `SoundContainerResource`'s data, which does not carry its GUID either. Recovering it means reading
  the manager's handle table (not captured) or keeping a pointer-to-GUID map over kiln.assets' loaded containers (7,019
  of them, reloaded as the game streams): not cheap enough for the tap. The event names the clip (`sound`, its
  `SoundResource` GUID) instead.
- **The emitter entity.** The request carries a position and flags, no entity id (sounds attached to an actor follow it
  through `SoundSetPosition`). A mod that needs the source matches `Position` against the entities near it.

**Which thread [dis] [hyp].** SoundPlay has two callers: `0x141097410` (a start called from 17 places in gameplay and
UI code, e.g. `0x140862533`, `0x14125B2F2`) and `0x14109C9F0` (from `0x141096EEA`, the sound system's queue). Both are
expected on the game's main thread; not yet seen in a live run, so kiln.audio counts calls on another thread
(status_json `vibration.offMain`) and nothing in Kiln depends on the thread: the managed handlers, kiln.ui.input's rumble
calls and the listener position are safe on any thread.

What Kiln captures per build (sigdb `client.d/audio.json`, feature `audio.vibration`): `audio/SoundPlay` (prologue),
`audio/SoundPlayVibration` (the site, scoped to SoundPlay), constants `audio/vib.channel` (0x3AC9C), `vib.skip` (2),
`vib.entry_sound` (4), `vib.extra` (0x68), `vib.intensity` (0x4C) from the site's pattern, and `vib.position` (0x60),
`vib.position_z` (0x70) from the main output's parameter copy. The container's `hasPosition`, `minDistance`,
`maxDistance` and the clip's `duration` and `debugName` come from kiln.types by name. The tap is the gameFunctions
entry `audio.soundPlay`, tap `vibration` (observe). On Hotfix 9 client 27410447, `SoundPlay` (`0x109BF30`) and
`SoundPlayVibration` (`0x109C5D7`) keep the same instructions, register contract (`rsi`, `r13`, `rdi`, `al`), and
constants (`audio.vibration` on). **[dis]**

## The containers (client 27234833) **[data]**
| | Count |
|---|---|
| `SoundContainerResource` | 7,019 |
| with `gamepadVibration` | 412 |
| with `gamepadSpeaker` | 432 |
| with an `extraRumble` clip | 3 (2 distinct clips: 1.8 s and 6.5 s, both streamed) |
| `gamepadVibrationIntensity` of the 412 | 1.0 in 248; 2.04 in 31; 1.8 in 11; up to 10 (4) |

Most containers use their own clip for haptics. The three extra-rumble entries share two clips, so a clip GUID
cannot identify which container asked. Kiln assigns a nonzero token to each resident container while the hook
is active. It sends the token through the existing reserved word in the native event.

In #271 two containers repeated at roughly 800 and 160 requests per second, with intensities 4.503 and 0.92
**[report]**. Refreshing the motor effect at those rates prevents the fade from finishing. Kiln now plays one
pulse per burst and requires 300 ms of quiet by default before that container can start another. See the
[player settings and mapping](../kiln/services/audio.md#the-players-controller-rumble-setting).

## XInput and Steam Input **[dis] [hyp]**
- The game loads XInput at run time (`xinput1_4`, else `1_3`, else `9_1_0`) and polls `XInputGetStateEx` (ordinal 100)
  (`0x140fd47c9..0x140fd483f`, docs/kiln/ui.md). Kiln calls `XInputSetState` of the library the game's polls go through
  (input.cpp records it), at its export's entry: a hook there (Steam Input's overlay, which maps its virtual pads, or
  another loader's) gets Kiln's call as it gets the game's polls. Kiln never hooks `XInputSetState`.
- PlayStation pads without Steam Input are read through DirectInput (`0xFDF690`, product GUIDs `05c4054c-…`,
  `0ce6054c-…`). The game sends no DirectInput force feedback. Kiln's separate USB backend can drive a wired
  DualSense or DualSense Edge directly since 0.2.0-dev.33.3.
- A pad through Steam Input rumbles only when Steam presents it to the game as an Xbox (XInput) controller; zetsubou-io's
  Steam log showed `mapping uses xinput : false` for the game's layout. **[hyp]** not checked on a DualSense here.
- **Steam Input virtual pads and a DualSense through Steam [hyp].** With Steam Input on for the game, Steam's overlay
  (gameoverlayrenderer64.dll) hooks the XInput exports in the game's process and answers for its virtual Xbox pads; its
  hook at `XInputSetState`'s entry gets Kiln's call as it gets the game's polls (Kiln calls the export's entry, never past
  a hook: the Wine harness's `pad-rumble` suite checks a hook there sees every call), and Steam passes the rumble to the
  real controller (a DualSense: its rumble emulation; a Steam Controller: its haptics). Whether a given layout
  forwards rumble is Steam's: Kiln cannot tell. With the overlay's drawing off Kiln makes no XInput hook, so it does not
  know which library the game polls: it calls the first of xinput1_4, 1_3, 9_1_0 that is loaded (the game's own order),
  and `PadRumble.ActiveController` is controller 0.
- **How to tell (a player report).** `PadRumble.State(c).LastResult` (kiln.ui.input `rumble_state`) is XInput's answer
  to Kiln's last write: 0 means an XInput pad took it at that index (if nothing is felt, Steam's layout or the driver
  dropped it); 1167 (`ERROR_DEVICE_NOT_CONNECTED`) means no XInput pad there (a pad the game reads through DirectInput,
  or Steam not presenting one).

## When the motors stop
Every effect on a controller ended (its duration, `Stop`, its mod's `StopAll`, the mod unloading: the core's owner
revoke); the game window not the foreground application (`WM_ACTIVATEAPP` 0: 0 while away, the effects' own clocks keep
running, the motors follow them again with the game in front); the game window destroyed (`WM_NCDESTROY`: at once, on
that thread); Kiln's exit (`on_unload`, waits for the writes); a crash with a motor running (an unhandled exception:
a filter installed with the first motor or trigger effect tries to stop the motors and release the triggers Kiln used from
a thread of its own, waiting at most 250 ms, then hands the crash to the filter before it). Not covered: a process
ended from outside (TerminateProcess, a kill, `__fastfail`); what the controller then does is its driver's or Steam's.
A controller unplugged and plugged in again gets what its effects ask for at once (it starts at 0). The writes never run
on the caller's thread (the game's sound call, window procedure or pad poll): a thread-pool pass sends them, one pass at
a time, in order.

## Settings the game keeps **[report]**
`gamepad.rumbleIntensity` (user_settings.json, default 1.0) and the reflected names `gamepadVibration` /
`gamepadVibrationIntensity` of the settings. Kiln does not read them: on PC nothing applies them, and the player's
strength is Kiln's own setting.
