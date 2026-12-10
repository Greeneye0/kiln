# kiln-devbridge (a developer tool, never shipped)

`native/spikes/devbridge/`. A plugin that lets a script talk to a running game over a named pipe, in the line protocol of
EMF's debug bridge (protocol 1): `hello`, `state`, `wait`, `log`, `mods`, `console`, `screenshot`, `load_world` (only on a qualified game build, see below), `quit`. It is for people who build
and test Kiln and its mods. It is **not** part of any release, a player never gets it, and it is off unless two switches
are set.

It uses only what Kiln already offers: `KilnApi`, the any-thread calls of `kiln.client`, `kiln.players` and `kiln.time`,
`kiln.render`'s render textures and `kiln.ui`'s status for `screenshot`, Kiln's own files under `kiln/`. It adds no service and no ABI slot. It reads and writes no game memory and adds no hook, with
one exception: `load_world` and `state.character`, and only when the bridge is on **and** Kiln's sigdb feature
`devbridge.load_world` qualifies this game build (see "load_world" below). Not qualified, nothing is hooked or read.

## Build and place it
Not built by default, not in `bin/plugins/`, so `tools/package/stage.sh`, `tools/deploy-server.sh` and
`tools/release` never pick it up. (It lives in `native/spikes/`, not `native/plugins/`, because stage.sh fails a release
build for any folder under `native/plugins/` without a `bin/plugins/kiln-<name>.dll`.)

```sh
native/build.sh kiln-devbridge          # or: cmake --build <build> --target kiln-devbridge
# -> <build>/bin/tests/devbridge/kiln-devbridge.dll
```
Copy the DLL to `<game>/kiln/plugins/` by hand (a drop-in; Kiln loads it with the other plugins). Remove it when you are
done. Tests: `native/spikes/devbridge/tests/run.sh` (Linux, no game) and the Windows executables below.

## The two switches
Nothing at all happens (no thread, no pipe, no file) unless **both** hold:
1. `<game>/kiln/kiln.json` has `"developer_debugging": true` (read as the core reads it: the top level, then the
   `"client"` or `"server"` section of this process replaces it; comments are allowed; a value that is not true or false is
   ignored). The same key makes the core write `kiln/state/debug/<pid>.json` for `kiln debug`
   ([modding/debugging.md](modding/debugging.md)).
2. The file `<game>/kiln/control/devbridge.on` exists and is a plain file (a folder, a symlink, a junction or a dangling
   link does not switch it on).

With one of them missing, kiln.log has one line that says which (`dev bridge: off (...)`), and the capability row
`devbridge.bridge` (`kiln.caps`) is unavailable for `policy` with the same words. When it runs, the row is available and
kiln.log says `dev bridge: on, pipe ...` as a warning, so a log never hides that it was on.

## The pipe and the info file
- Pipe: `\\.\pipe\kiln-bridge-<pid>`, the game's process id.
- Info file: `<game>/kiln/state/devbridge.txt` (`KILN_PATH_STATE`), written when the bridge starts and removed at a clean
  unload and at a normal exit of the process (`std::atexit`): lines `pipe=<name>`, `pid=<pid>`, `protocol=1`. A killed game leaves it behind: a client checks that `pid`
  runs and that the pipe's server process is that pid.
- One JSON object per line, UTF-8. Request `{"id": 1, "cmd": "hello", ...}` (`id` a number or a string up to 200 bytes).
  Reply `{"id": 1, "ok": true, ...}` or `{"id": 1, "ok": false, "code": "...", "error": "plain words"}`. Codes:
  `timeout`, `busy`, `unavailable`, `bad_request`, `unknown_command`, `refused`. Pushed events are `{"event": "log", ...}`.

## Commands
`hello` lists exactly these (`screenshot` only where it can be taken, `load_world` only where a source starts it, see below); any other command (`mod_key`, `events`,
`join`) is `unknown_command`. `load_world` is a command of this bridge but only on a game build Kiln qualifies for it (see its section); elsewhere it answers `unavailable` and `hello` does not list it.

| cmd | request | reply (besides `id`, `ok`) |
|---|---|---|
| `hello` | | `emf` and `kiln` (Kiln's version; `emf` keeps EMF's field name), `bridge`, `api` (ABI version), `game_build` (`"sha256:<16 hex>"` of the exe, `"unknown"` without one), `exe_sha256`, `verified`, `hooks_enabled`, `process` (`client` or `dedicated server`), `pid`, `protocol` 1, `commands`, `events` (always `[]`), `max_clients` 8 |
| `state` | | `side`, `world{status, kind, tick, generation, time_of_day_h}`, `character{storage, slot, name}` (`{storage: "unknown"}` without a source for it, which no build has yet), `player{id, position{x,y,z}}` or `null`, `ticks{server{steps}, client{steps}}`, `log_seq`. Fields Kiln cannot answer are left out, never guessed |
| `wait` | `for`: `world`, `player` or `log`; `timeout_ms` (default 30000, up to 600000); for `log`: `match` (text), `since` (a line number; default: only lines from now on) | `{}`; for `log` also `seq`, `line`. Error `timeout` |
| `log` | `since` (line number), `max` (1-5000; 100, or 1000 with `since`), `follow` (true/false) | `lines[{seq, line}]`, `last`, `more`, `missed` (lines that fell out of the ring), `following`. With `follow`, `{"event":"log","seq":N,"line":"..."}` lines are pushed |
| `mods` | | `mods[{id, name, version, status, enabled, reason, source, engine, side}]`, `sources{"mods.json", "emf.json"}` |
| `console` | `text` (one line, up to 2000 bytes), `timeout_ms` (default 10000, up to 120000) | `status` (`ran`, `unknown`, `refused`, `needs_world`, `crashed`), `output[]`, `command_ok`, `error`, `running`, `truncated`, `log_seq`. Error `timeout` |
| `screenshot` | `overlay` (true/false, default true), `max_width` (16-16384; default: the picture's own width) | `path` (absolute, UTF-8), `width`, `height`, `hdr`, `overlay` (always `false`), `note` (when `overlay` was true or left out). Errors `busy`, `timeout`, `unavailable`, `refused`, `bad_request` |
| `load_world` | `slot` (1-10) and `character` (1-16), both needed; `expect_name`; `timeout_ms` (1000-600000, default 180000); `test_refuse` (true/false) | `slot`, `character`, `world`, `character_name`, `ms`, when the world runs. Errors `unavailable`, `refused`, `timeout`, `busy`, `bad_request`. **Only on a qualified game build** |
| `quit` | | `quitting: true`; then `WM_CLOSE` to the game's window 300 ms later. Refused on a dedicated server |

**load_world** `{"id":11,"cmd":"load_world","slot":1,"character":1,"expect_name":"<character name>"}` starts a **LOCAL** save
offline from the main menu without clicks, the way "Play, Start a Session, Start..., Offline: Start" does, and answers once
the world runs and the local player is in it:
`{"ok":true,"slot":1,"character":1,"world":"<world name>","character_name":"<character name>","ms":12109}`. The reply comes
late, like `wait`'s and `screenshot`'s; other commands are answered meanwhile.

- **Only on a game build Kiln qualifies.** The state machine and the protocol are game-independent; the part that reads the
  game's menu objects and posts its commands is on only when the bridge is on and `KilnApi::feature("qualified/devbridge.load_world")`
  holds. That is the sigdb feature in `sigdb/symbols/client.d/menu-start.json`, qualified by its own `qualification` block for
  client 27234833 (exe `598f0973...`) only, with the captured numbers pinned in it (the build's other clients are not listed, so
  the command stays off there). Not qualified: nothing is hooked, nothing is read, `load_world` answers
  `{"ok":false,"code":"unavailable","error":"load_world is off on this build"}` (after the request was checked: a bad request
  still answers `bad_request`) and `hello` does not list it. `state.character` is then `{"storage":"unknown"}`.
- What it touches when it is on: it hooks three game functions through `kiln.hooks` (the UI frame `emf/UiFrame`, which is where
  commands are posted because the UI context is valid there, the pregame state handler `emf/PregameState` and the "character
  selected?" check `emf/CharacterSelected`), reads the game's pregame, game app and save objects at the offsets sigdb captured
  from the game's own code (`menu/*` in `menu-start.json`; no offset, size or command id is written in the C++), and posts four
  commands to the menu's command queue by calling the game's own posters (`emf/PostSelectCharacter`, `emf/PostSelectWorld`,
  `emf/PostSessionArea`, `emf/PostStart`). Every read goes through a fault-guarded copy and every call of a poster through a
  structured exception handler.
- Safety points: (1) before it is on, and again before every call of a poster, the command id byte inside each poster is read out
  of the live code and must equal the id sigdb captured for it (0x11, 0x17, 0x2B, 0x2C on 27234833); one mismatch, an unreadable
  byte or a missing symbol or constant refuses the whole feature (one line in `kiln.log`, nothing left hooked). (2) The pregame
  command 0x1A marks a world slot for deletion; sigdb pins it as `menu/cmd.delete_world` and the bridge refuses to run when any
  of the four posters carries it, so it can never be posted, whatever the code says. The four ids must also differ from each
  other. (3) Local saves only: the slot ids it posts have the Local storage byte, and the guard below stops a Steam character or
  world. (4) `expect_name` makes the start refuse another character name before anything is posted. (5) With
  `test_refuse` the guard refuses even the Local pair, so a first run can prove the whole path without loading anything.
- Request: `slot` and `character` are 1-based **LOCAL** slots; the storage is always Local, a Steam slot cannot be named.
  `expect_name` (optional): the character must have that name, else nothing starts. `timeout_ms` is for the whole start, menu
  to world. `test_refuse` (true) is a dev check of the guard below: it refuses even the LOCAL pair, so the game says "No
  Character selected" and stays in the menu (the reply: `refused`).
- Codes: `bad_request` (a field missing or out of range), `unavailable` (not at the main menu because a world runs, the game
  did not take the selection, the menu was left or went back before the start, or the command is off on this build),
  `refused` (a slot that does not exist, another character name, or the guard stopped the start), `busy` (another
  `load_world` is in progress, or the client has 8 requests waiting), `timeout` (naming what it still waited for).
- How it works: a request only stores what to do; every game call happens in the game's UI frame. In one frame it posts "select
  character" and "select world" to the menu's own command queue (as its buttons do). In a later frame it checks that the game
  took both (the selected character and world, the slot to load and that it is no adventure), that it is still the main menu, in Lobby mode, with no world running, and that the command queue is empty; only
  then it posts "Offline" and "Start" together, so nothing the menu queued itself (a click) runs between the selection and
  the start. It waits for the main menu and its save lists, so a request sent while the game is still starting is fine.
- Safety: a slot counts as a save only in the record states 2, 3 and 4 (never 5, 6 or 7). The slot ids it posts have the Local
  storage byte. While a load started this way runs, and only then, a check on the game's "is a character selected?" call
  turns a Steam character or Steam world, another character slot than the requested one, a character with another name than
  `expect_name`, or anything it cannot read into the game's own error (it logs "No Character selected" and stays in the main
  menu, before any world or session starts; the reply is `refused`). Outside such a load the check does nothing, so your own
  play with any character is untouched. A request that ends after its start was posted (a timeout) leaves the check on until
  the game is back in the main menu or the world runs, at the latest 60 s after the start, because the start can still come
  out of the game's queue. The command queue is read through the build's numbers and one that cannot be read counts as not
  empty.

**state** comes from `KilnApi.session()` and from `kiln.client` (the local player), `kiln.players` (the position of the
last scan) and `kiln.time` (the clock; the client's own on a game client). `world.status` is `none` (booting, menu,
loading) or `running`; Kiln cannot tell "loading" from "menu". `world.kind` is `server` (this game hosts), `client`
(joined another machine) or `dedicated`. `tick` is the server world's steps since boot (the client world's, without one).
`wait for player` is the local player on a client, any player in game on a server.

**log** follows `kiln/logs/kiln.log` (Kiln's own lines, mods' lines and the game's) with the plugin's worker: every
100 ms it reads what was added, into a ring of the last 5000 lines with numbers 1, 2, 3 ... for this process. A last line
that is not finished waits for its newline; a line over 16 KiB is cut and says so; bytes that are not UTF-8 go out as
U+FFFD. The core renames `kiln.log` to `kiln.prev.log` and starts a new file at every start: when the file is replaced
or gets shorter, the new one is read from its start and the numbers go on. A log over 4 MiB at the time the bridge
starts is read from its last 4 MiB. (`KilnApi.subscribe_log` would give only the game's lines.)

**mods** reads `kiln/state/mods.json` (managed mods: `status` is its `state`) and `kiln/state/emf.json` (kiln-emf's mods).
A file that is missing, half written, not JSON or over 4 MiB adds nothing and is named in `sources`.

**console** is the console folder ([commands.md](commands.md#console-folder-and-kilnctl-cmd)): the plugin writes
`kiln/control/console/devbridge-<pid>-<n>.cmd` (through a temporary file and a rename), Kiln.Chat reads and deletes it on
its service tick and writes `devbridge-<pid>-<n>.result.json`, the plugin reads it, deletes it and answers. Lines run as the
console, and as the host's character in a hosted game once it is in the world. A line that starts with `//` (a comment for
the folder) or `#` (a directive) is refused with `bad_request`. Statuses, as far as the result file lets the plugin tell:

| status | when |
|---|---|
| `ran` | the command ran; `command_ok` says whether it ended without an error (`error` then says why not), `running: true` when an async handler had not finished |
| `unknown` | no such command (`found: false`) |
| `refused` | denied, canceled by an event handler, or the arguments did not parse |
| `crashed` | the folder caught an exception from the command |
| `needs_world` | no world steps: there is none (answered at once, no file is written) or the folder was not read within `timeout_ms` (a paused game does not step; the file is taken back, so it cannot run later) |

A line Kiln took but did not answer in time is a `timeout` error; its result file is deleted when it appears (for 10
minutes). Files `devbridge-*` left by an earlier run are removed at start. Eight console lines per client may wait.

**screenshot** is EMF's command with EMF's field names (`overlay`, `max_width`; `path`, `width`, `height`, `hdr`), taken from
`kiln.render`'s render textures ([render-textures.md](services/render-textures.md)): the plugin makes a texture of the game's
picture size (kiln.ui's swapchain extent), asks for one capture with read-back, reads the 8-bit sRGB RGBA pixels back, and
writes a PNG itself. Everything `kiln.render` is called from is the plugin's own screenshot thread (its texture calls and
`kiln.ui`'s status are any-thread calls); no game thread waits for a capture, the PNG or the disk.
- Where the file goes: `<game>/kiln/state/devbridge-screens/shot-<UTC yyyymmdd>-<hhmmss>-<n>.png` (`n` counts from 1 in this
  process and moves on when a name is taken; nothing is overwritten). The plugin keeps the newest 50 files of that exact name form
  there and deletes older ones (and its own leftover `.tmp` files); a folder, a link or any other name in that folder is not
  counted and not touched. `path` in the reply is the absolute path. The command takes no `path` (`bad_request`, as in EMF).
- `overlay`: Kiln's capture never includes Kiln's overlay (windows, HUD lines, render-event drawings), so every picture is
  what EMF calls `overlay: false`. With `overlay: true` (EMF's default) the plugin does not refuse: it takes the same picture
  and says so with `"overlay": false` and a `"note"` in the reply. With `overlay: false` there is no note. The reply field
  `overlay` is an addition to EMF's reply and says whether Kiln's overlay is in the picture.
- `max_width`: when the capture is wider, the plugin's thread scales it down with a box filter (every output pixel is the
  rounded mean of the source pixels it covers: exact block means where the sizes divide), keeps the aspect ratio (the height
  rounds to the nearest pixel) and never scales up. Without it, the picture is the capture's size.
- At most 4096 pixels a side (`kiln.render`'s limit): a game picture larger than that is captured at 4096 on its long side, scaled
  by the GPU's blit, with the aspect kept. The pixels are 8-bit sRGB (alpha 255): `kiln.render` maps an HDR picture to SDR,
  and `hdr` is `true` when the game's swapchain was HDR10 or scRGB at the time, so the 8-bit picture is such a mapping. `hdr`
  is read from `kiln.ui`'s status; `kiln.render` itself does not say.
- One at a time, whoever asks: a second request while one runs answers `busy`. Time budget (EMF's): the capture must be in
  within 5 s (`timeout`, with kiln.render's own state in the words), the picture's work and the file's write within 25 s more;
  the service answers `timeout` after 30 s at the latest. A timeout never leaves a file (the PNG is written to a `.tmp` and
  renamed; one that finished too late is taken away again).
- Only on a game client with `kiln.render` v6 (its texture calls, each slot checked against the table's `header.size`) and
  `kiln.ui`'s status. Elsewhere (a dedicated server, no kiln-ui, an older kiln.render) `hello` does not list `screenshot` and the
  command answers `unavailable` with the reason, after the request's arguments were checked.
- Failures give a plain `error` and no file: kiln.render's refusals and texture reasons in words and with its numbers
  (the overlay does not draw with Vulkan, the swapchain cannot be copied from, the format cannot be blitted, memory budget ...),
  no picture yet (no swapchain), a size of 0, a size over 4096 or not the one asked for, a short read, pixels flagged ready but
  not readable, and a client world that stopped or started during the capture (the world's generation is compared before the
  capture and after the read, and kiln.render ends the texture). A texture is made per picture and always released.
- What `kiln.render` does not do and so this command does not: Kiln's overlay in the picture; a picture without the game's HUD; a
  second camera. While no client world runs (the main menu) the capture is whatever the game presents, if the overlay draws.
- **Seen in the game on an 8-bit SDR picture only.** The native Windows client, game build 1317040, took a picture through
  the read-back (`READBACK` and `texture_read`). HDR, a picture that is not 16:9, a picture of more than 4096 pixels a side and
  Wine or Proton are not yet checked in the game. The host and Windows tests drive the command against a fake `kiln.render`.

## Limits (EMF's, unchanged)
A request line up to 64 KiB, a reply or event line up to 1 MiB, 8 clients, 8 requests waiting per client, 5 bad lines in a
row (a line over the limit counts) or a line left unfinished for 30 s end the connection. A client that does not read is
dropped from events at 2 MiB waiting and disconnected at 8 MiB. 5000 log lines in the ring.

## Security (the same code as EMF's pipe server)
- The pipe's security descriptor `D:P(D;;GA;;;NU)(A;;GA;;;<your SID>)(A;;GA;;;SY)S:(ML;;NWNR;;;<your integrity level>)`:
  network logons denied, only this Windows user and SYSTEM allowed, nothing inherited, and a mandatory label that keeps a
  lower-integrity process of the same user out.
- `PIPE_REJECT_REMOTE_CLIENTS`; the first instance is created with `FILE_FLAG_FIRST_PIPE_INSTANCE`, so the bridge does not
  start if another process holds the name, and when the last instance is gone the next one is again a first instance (if
  another process took the name meanwhile, the bridge stops instead of joining it).
- Each connecting client's process token is checked again: the same user, an integrity level at least the game's.
- The thread catches C++ exceptions and hardware faults: a fault stops the bridge, never the game.
- Fail closed, Kiln's additions to the ported code: if Kiln cannot name a folder the bridge needs (`kiln`, `kiln/control`,
  `kiln/logs`), or names a relative path, the bridge stays off and kiln.log says so; it never falls back to the game's current
  directory. If this process's integrity level cannot be read, the pipe is not created (it would have no mandatory label) and
  a connecting client is refused. kiln.json, the state files, `kiln.log`, the console result files and the files the plugin
  writes (`devbridge.txt`, the console `.cmd` files and the screenshots, with their `.tmp`) are opened without following links and
  refused when what is open is a folder or a reparse point; the console folder itself must not be a link; the start-up sweep
  skips folders and links named like stale files. The screens folder (`kiln/state/devbridge-screens`) is made only where
  nothing is, refused when it (or `kiln/state`) is a link or not a folder (`refused`), and held open while a picture is written
  and old ones are deleted, so it cannot be swapped for a link meanwhile; retention deletes only plain files in the exact name form.
- It is a developer tool: it can run console commands and ask the game to close. Do not leave the marker file in a
  folder you give to anyone.

## What differs from EMF's bridge
- No `mod_key`, `events`, `join`; `events` in `hello` is empty. `load_world` has no join and no `local_only` setting, and runs only on a qualified build.
- `screenshot` has no Kiln overlay in the picture (always `overlay: false`, with a note when it was asked for), is 8-bit sRGB
  (an HDR game picture is mapped to SDR), is at most 4096 pixels a side, needs a game client with kiln.render v6 and kiln.ui,
  and the files go to `kiln/state/devbridge-screens` (newest 50 kept), not to `emf\screens`.
- `state` has no health, HUD, hooks or overlay; `character` is the selected character (`storage`, `slot`, `name`) on a qualified build and `{"storage":"unknown"}` elsewhere; `world.status` has no `loading`.
- `console` has no `settle_ms` (a request that sends it is not refused, it is ignored) and answers only while a world steps.
- `game_build` is a string (`sha256:<16 hex>`), not EMF's build number; `emf` carries Kiln's version.
- The log is `kiln.log` with the plugin's own numbers, not EMF's ring.
- The pipe is `kiln-bridge-<pid>` and the info file `kiln/state/devbridge.txt`.

## Using EMF's `tools/bridge/emf_bridge.py`
The client looks for `<game>\emf\bridge.txt` and the pipe `emf-bridge-<pid>`, so its own discovery (`Bridge()`,
`--game`, `--pid`) does not find this bridge, and it needs no change to talk to it: its `Bridge.from_file` takes a pipe
opened elsewhere and skips the discovery and the server check, so check the server yourself:

```python
import ctypes, msvcrt, emf_bridge as eb
from ctypes import wintypes
info = dict(l.split("=", 1) for l in open(r"<game>\kiln\state\devbridge.txt").read().splitlines() if "=" in l)
f = eb._open_pipe(info["pipe"], 10)
server = wintypes.ULONG(0)
ok = eb._k32.GetNamedPipeServerProcessId(wintypes.HANDLE(msvcrt.get_osfhandle(f.fileno())), ctypes.byref(server))
assert ok and server.value == int(info["pid"]), "not served by the game"
b = eb.Bridge.from_file(f, info["pipe"])
print(b.hello(), b.state(), b.console("time"), b.log(since=0))
```
`hello`, `state`, `console`, `mods`, `log`, `wait`, `screenshot` and `quit` work as in EMF's client (`b.wait(...)`,
`b.follow_log()`, ...). The client's shot is `r = b.screenshot(overlay=False, max_width=1280)` (the CLI's `shot --no-overlay
--max-width 1280` does the discovery EMF's way and so does not find this bridge); `r["path"]` is the PNG, `r["width"]` and
`r["height"]` its size. `b.screenshot()` (overlay true) works too and adds `r["note"]`. Its `key` and `events` get
`unknown_command`, and `b.load_world(...)` gets `unavailable` on a build that is not qualified. A client change to find `kiln-bridge-<pid>` (a
`--bridge kiln` switch that reads `devbridge.txt`) would be a small patch in the EMF repo; none is made here.

## Tests
- `native/spikes/devbridge/tests/run.sh`: Linux host tests (g++, ASan and UBSan; doctest): JSON reader and writer, protocol
  framing and limits, log ring and the `kiln.log` tailer (rotation, partial last line, long lines, bad UTF-8), the console
  file contract, the switch decision, state and mods shaping, the PNG writer against an independent reader (signature, chunk
  CRCs, stored-deflate block lengths and Adler-32, the pixels back, sizes across the 65535-byte block limit), the screenshot
  sizes, box filter, file names and retention, `load_world`'s state machine against a fake game (every post only in the UI
  frame, the guard and its lingering, refusals before anything is posted, record states, a non-empty queue, timeouts before
  and after the start, unreadable memory, and a second layout with every number moved), and the service against fake sources
  (including the `screenshot` and `load_world` request rules and the busy rule), and the wiring of `load_world` to the game: sigdb
  constants into the layout (a missing, zero or out-of-range constant refuses it), the poster ids (none zero, none equal to
  another or to the delete command) and the poster check against a fake piece of code (a changed byte, an unreadable one, a site
  outside the poster).
- `tools/sigport/tests/test_devbridge_load_world.py`: the C++ asks for exactly the constants the sigdb file declares and the
  qualification pins (27234833 only), no command id or offset is written in the C++, the four posters carry their id byte; with
  `KILN_LOADWORLD_CLIENT_EXE` set to that exe, every number is what its code says, the posters are unique at their addresses
  (a loose id is not), and the delete poster is not one of them.
- `devbridge-pipe-test.exe` (`--target devbridge-pipe-test`, Windows): the pipe server with a stub service: hello, one
  owner per pipe name, over-long lines and five bad lines, 8 clients, the security descriptor as text and as read back from the
  live pipe, a low-integrity process kept out, no pipe without an integrity level and no client when ours cannot be read (a
  test seam, `set_own_integrity_for_tests`, replaces the lookup; the plugin never sets it).
- `devbridge-plugin-test.exe` (`--target devbridge-plugin-test`, Windows, next to `kiln-devbridge.dll`): the DLL loaded
  against a fake `KilnApi` (and a fake `kiln.render` and `kiln.ui` for `screenshot`) in a scratch game folder: both switches, the info file, every command through the pipe, the console
  folder (played by the test), a rotated `kiln.log`, the unload, folders Kiln cannot name (the current directory is not
  touched), the marker, `kiln.json`, `kiln.log`, the info file and the console folder as folders and links (junctions;
  a reparse-point file; symlinks only where the account may create them, else the case says it was skipped), the sweep, and the
  info file taken away at a normal exit (a child process of the test), and `screenshot` end to end: the PNG on disk decodes to the
  fake's pixels, `overlay` true and false, `max_width`, a picture over 4096, HDR, busy (two clients), every failure the
  read-back can report (refused capture, failed texture, size 0, over the limit, wrong size, short read, ended by a world
  change, a world change during the read, pixels not readable, no swapchain, textures off, a 5 s timeout), unload during a
  capture, no `screenshot` in `hello` without kiln.render, kiln.ui, a v6 table or on the server side, a junction, a dangling
  junction, a file or a linked `kiln/state` in place of the screens folder, and retention (50 kept, folders, links and other
  names left alone). `DEVBRIDGE_HOLD_MS=<ms>` keeps it up for a client.

Run in the game once (client 1317040, a build of `main`): `hello`, `state`, `mods`, `log` and `console` in the main menu and in a hosted world, and `quit`; and `screenshot` in a world (the first real use of kiln.render's read-back; it ran on the 8-bit SDR client, see above).
