# Shrouded Engine Tweaks mods on Kiln (kiln-set)

Kiln runs Lua mods written for **Shrouded Engine Tweaks** (SET 0.2.0, MIT, github.com/Cacaida/Shrouded-Engine-Tweaks)
through the plugin `kiln/plugins/kiln-set.dll`, subject to the restrictions below. Kiln includes SET-specific settings
and tools, but does not reproduce every upstream overlay detail. You do not need SET's own `powrprof.dll`.
Unlike SET, mods also run on a **dedicated server**.

## Install a mod
1. Install Kiln as usual (`tools/deploy-server.sh` copies `kiln-set.dll` to `kiln/plugins/` and `kiln-types.dll` to
   `kiln/services/`).
2. Put the mod where SET puts it: `<game>/shrouded_engine_tweaks/mods/<name>/init.lua` (and its other files).
3. Start the server or the game. `kiln/logs/kiln.log` shows each mod as SET does, under `[set]`:
   `[set] Mod Loaded: myheal`, `[set] Mods: 2 loaded, 0 failed` (SET 0.2.0's wording; 0.1.1 wrote `Mod loaded:`). Everything a mod prints goes there too.

kiln-set steps aside when SET's own DLL is in the loaded-module inventory (the game process's own loader list, as
ntdll's `LdrEnumerateLoadedModules` walks it), decided by SET's markers and never by the file name: a non-system
`powrprof.dll` that carries SET's name or its folder name (`Shrouded Engine Tweaks`, `shrouded_engine_tweaks`, ASCII or
UTF-16, any case), or a renamed module carrying SET's name (found in SET 0.1.1's release DLL, assumed for 0.2.0's,
which has not been checked; `native/plugins/compat/set_marker.h`). Another tool's `powrprof.dll` (a proxy loader that
only forwards the system DLL's exports, Shared XP, Ember) is not SET, and kiln-set runs next to it (up to 0.2.0-dev.25 any
non-system `powrprof.dll` switched kiln-set off: GitHub issue 23). A non-system `powrprof.dll` that cannot be read
counts as a failed look (below). Nothing below the Windows folder is inspected (System32, its DriverStore with the
graphics driver's DLLs, WinSxS): those files are Windows' and the drivers', and SET ships in the game folder. The check
runs before initialization and before Lua tick/menu work; a module loaded later stops the runtime and releases its Lua
owners. That later check runs on kiln-set's own thread, never on the game's UI frame or server step: it reads each newly
loaded module whole once (on a hard disk, seconds for the DLLs a game loads at its first frames), and the frame or step
after it finished applies it. Kiln uses `dinput8.dll`, so installation does not replace SET's file.

The launcher recognises SET's loader in an archive or folder and leaves it out of the Library, while importing the Lua
mod folders. An older launcher could import `powrprof.dll` as a native mod (the cause confirmed by support report r1110).
When that entry is already in a saved profile, applying it now disables **only the game-side native entry** and shows a
profile note. Its Library files and saved selection are unchanged. Remove that native entry from the profile and import
the actual SET mod folders instead. A deliberate installation of SET's own loader next to the game is still respected:
kiln-set steps aside rather than running a second copy of its mods.

The inventory is read in the game's own memory, under ntdll's own locking, not from a Toolhelp module snapshot. Under
Wine/Proton a snapshot of the own process is read through a handle to its own pid, one wineserver request per entry,
and fails every time once the process cannot be read that way (a process DACL without `PROCESS_VM_READ`, or wineserver
unable to read the process). A client under Proton showed such a failure: every snapshot by kiln-set and kiln.types
failed for 42 s from the loading screen on, after the startup look had worked. The kernel log of that machine has one
line per failed read at those times, `ptrace attach of "...enshrouded.exe" was attempted by ".../wineserver"`: the
kernel's ptrace restriction (Yama, `ptrace_scope` 1) refused wineserver, which reads another process with
`process_vm_readv` or ptrace, both under that check. What ended wineserver's permission after startup is not known. A module inventory that cannot be read is not SET. A look that fails names the
call and its error code, in `kiln.log` and in `state/set.json`'s reason. kiln-set and kiln.types then keep running and
look again one second later. They step aside only when SET is actually seen, or when **five** looks
in a row fail (about four seconds): two SET runtimes in one process corrupt the game's state, so "cannot tell" for that
long counts as a possible SET. One clean look resets the count. At startup the five looks happen at once, 20 ms apart.
Stepping aside while the game runs undoes the mods' resource changes: at once on a world's thread, otherwise (stepping
aside in the main menu) at the next step of a world you host. kiln-set's mods then stay off until the game restarts.
Each check also logs, when it changes, whether the process can be read through a handle to its own pid
(`kiln-set: diagnostic: ...`): what a Toolhelp snapshot would need, not part of the decision.
The types service uses the same detector for its runner hook, avoiding competing system controls. If SET loads
after Kiln installed that hook, the adapter restores all switches and remains passive until process exit. If it went
passive only because five looks failed, it keeps looking every 5 s and turns the runner back on at the first clean look
(switch and hook requests made before that must be made again); SET seen meanwhile keeps it passive
until exit.

## When mods run
| | Dedicated server | Game, main menu | Game, a world you host |
|---|---|---|---|
| Mods load | the first world step | when the UI runs | (already loaded) |
| `Tick.add`, `onUpdate` | every server step | every UI frame | every server step |
| `Observe` handlers | after each step | - | after each step |
| `Draw.add`, `ImGui.*` | never (no overlay) | every overlay frame | every overlay frame |
| `Keys.*` | never | when the game window has focus | same |

## Console
SET's console runs Lua typed into its overlay. On Kiln you can also put lines in `<game>/kiln/control/set/<any>.lua`.
Kiln checks for commands in the background about twice a second. It takes closed files in name order and removes
each file before queuing its lines. The next tick runs them and sends the output to `kiln.log`. Expressions print
their value. If you write a file in stages, give it a temporary extension and rename it to `.lua` when it is ready.
```sh
echo 'Ecs.fields("Health")' > <server>/kiln/control/set/x.lua
```

## SET settings and tools
On a client, select a SET mod in Kiln's Mods menu and choose **SET settings and tools**, or use the **SET tools**
entry in the game's main/pause menu. The tools have their own native page; they do not depend on ShroudForge's menu.
The **SET tools** entry is there only while a SET mod is installed: a folder of `shrouded_engine_tweaks/mods` with an
`init.lua` (since 0.2.0-dev.33.2; before, every client start added it). A mod added while the game runs puts it in the
menus when a load finds it (`reload()`, for example from `kiln/control/set/*.lua`), else at the next start. Removing
every SET mod takes it out when a load finds none (the tools' **Reload mods**, `reload()`), else at the next start; a SET
window that is open stays until it is closed.
Escape or the window's close button releases their input capture. No real-client drawing/input check has been run.

- **Mod Settings**: one section per `Settings.define` mod; bool, number, int, choice and text controls. Numeric input
  preserves doubles and large integers instead of rounding them through float32. Edits update the settings store at
  once and run `onChange(key, value)` at the mod's next tick, once per changed key with its latest value. Initial load
  and the mod's own writes do not call it. Stale copies from before a reload cannot edit the replacement page.
- **Compatibility**: every `Features()` id, its compatible/available flags and exact reason.
- **Entities**: component-filtered list (up to 200 entries) and explicit entity-id selection; bounded component/field
  snapshots produced on the tick thread. Scalar edits are type/range/enum checked, rejected if the selection/world or
  displayed value changed, and never follow an id after it disappeared at a tick. Dynamic data stays read-only.
  The nearest 200 matches are shown when a player position is available (entity-id order otherwise), from at most
  65,536 candidates. Scalar **Watch** pins (up to 64) survive selection changes and stay gone after their entity
  disappears; **Unwatch** removes them. Explicit selection can reselect an id. An inspector fault disables only the
  inspector until restart, not Lua mods. Copies refresh every 500 ms, limited
  to 512 fields, nesting depth 6 and 32 elements per fixed array. The renderer holds no game pointers.
- **Hooks**: actual SET observer queues/counters and rule activity, hits, faults, refusals and conflicts; capture timing
  toggle and recent diagnostics. These are SET's private rows, not just Kiln's generic hook list.
- **Bindings**: actual SET mod hotkeys/inputs, press-to-bind/unbind and removal of dead bindings, saved in `bindings.ini`.
- **Console**: Lua queued to the next tick, with a bounded SET output history; no Lua runs on the render thread.
- **Bug Report**: an explicit local `kiln/control/set-report.txt` containing compatibility, mod and hook/overlay status,
  plus current/previous Kiln logs (the last 1 MiB of each, from a line start, so a long session keeps its end).
  Explicit **Copy to Clipboard** / **Copy last session's logs** buttons copy Unicode logs on Windows/Wine (bytes that
  are not UTF-8 become U+FFFD), with a local-file fallback if the clipboard is unavailable. The
  `USERPROFILE` and `HOME` paths are redacted case-insensitively, and so is the user name in a path that starts
  with a home root: `home`, `Users` or `media` as the first part of an absolute path, the second (`/var/home`,
  `/run/media`: a Steam library on a second drive) or, after `\\server\share`, the third (`\\wsl$\Ubuntu\home`).
  Either separator, doubled as in JSON, any case; Wine's `Z:\home\<name>` among them. Only the name is replaced, not
  the rest of the line, and a mod folder called `home` or `users` is left alone. Other personal text in mod names or
  log lines is not redacted; review before sharing.
  Nothing is uploaded or opens a report website.
  **Debug logs** adds tool lifecycle diagnostics to `kiln.log`, not the Lua console; it defaults on and is saved in `kiln/control/set-ui.ini`,
  not upstream's `settings.ini`.
- **Last Session**: on the next client start, a notice opens when the game wrote a crash report
  (`crash_dumps/*/enshrouded.info`) while the previous SET session ran: after `kiln/control/set-session.txt` was
  written as that session's SET started, and no later than a minute after its `kiln.prev.log` ends. A start that runs
  no SET (play once without mods, an invalid profile, SET's own runtime, no SET mod installed) clears the marker, and
  opens no notice: a SET mod that loads later in that session marks it again. The marker alone opens
  nothing: Kiln's core does not run a plugin's unload at a normal game exit, so the marker is not cleared then. The
  match is by times only: the notice does not say what caused the crash. The notice shows the report's
  reason and does not blame a mod. It only draws: mouse, keyboard and controller stay the game's, and SET mods' keys
  keep working. Escape hides it (that one press does not reach the game); a controller's B does not, so with a
  controller open SET tools from the game's menu and close them. Its copy, report and **Dismiss** buttons are in SET
  tools opened from the game's menu. No report or clipboard write
  happens until chosen.

## What works
Every function in SET 0.2.0's api-reference has a Kiln implementation, except those marked missing. The full table, with the
matching Kiln C# API and how each was tested, is in
[docs/re/shrouded-engine-tweaks.md](../re/shrouded-engine-tweaks.md#api-coverage).
- **Ecs, Types, Systems, Events, Hooks, Res, Tick, lifecycle, require/io/json**: SET's own Lua code, on Kiln's
  services (kiln.types, kiln.world, kiln.assets, kiln.hooks).
- **Admin**: on Kiln's typed services: `setTime` (kiln.time), `teleport` (kiln.world), `spawn` (kiln.spawn), `give`
  (kiln.items; by GUID, debug name or English item name), `setLevel` (kiln.progression),
  `setFlameLevel` (kiln.knowledge), `settings` / `changeSettings` (kiln.settings; no range for a SET mod, below). They
  act on the host player in a hosted game and on the first player on a dedicated server.

### Admin.changeSettings: no limits for a SET mod
Since Kiln 0.2.0-dev.32 a SET mod's `Admin.changeSettings` has no range. Kiln and EMF
mods have none either ([kiln.settings](services/settings.md#no-limits-for-mods-since-020-dev32)).
- **Refused at once** (the Lua call raises, nothing of the call is queued), only what kiln.settings could not store:
  - a factor that is not a finite number, or beyond a float32 (`enemyDamageFactor = 0/0`, `math.huge`, `1e39`);
  - a whole number or a duration with a fraction, or past the game's 64-bit count (`dayTimeDuration = 2^63`);
  - a switch given as anything but `true` or `false`;
  - an option that is not in the list, by name or by value;
  - a setting Kiln does not know on this game build.

  A whole number may be given as a float (`dayTimeDuration = 30 * 60 * 1e9`).
- **Refused when the change runs:** a whole number that does not fit its field (`flameLevelFogRemoval` is a byte, so
  300). Only kiln.settings knows the field's width, and kiln.log names the reason after
  `admin command adminChangeGameSettingsAction was not run by the game:`.
- **Kept past a restart:** the change runs under the mod's own owner, `kiln-set/<folder>`. A value outside the game's
  own range is therefore kept for that mod, the way a Kiln mod's is. At the next start kiln-set submits the widened
  bound, before the registry's stage, as the registry mod `kiln-set.<folder>`. It does so for each SET mod that is
  still installed (a folder with an `init.lua`). The value itself is kept where any setting is: in the hosted world's
  save, or in `enshrouded_server.json` once something calls `Save()`.
- **The console keeps the game's range.** Code typed into SET tools' Console, or run from `kiln/control/set/*.lua`, is
  an operator's change, as is the game's admin menu or the launcher's live settings. Outside Min..Max it is refused
  (`enemyDamageFactor is 0.25 to 2.5 from the console (the game's own range; a SET mod's value has no limit)`).
- **Texts**: `Res.text` resolves shipped item/template names. Other English localisation tags need the locally
  generated client text catalog (`Texts` in `Kiln.Content`); a server without that catalog returns nil. The first
  such lookup reads the catalog (about 0.1 s for the client's 16,740 texts, once); that time does not count against
  the calling callback's 50 ms, so the rest of the callback still runs.
- **Tools**: `Kiln.DevTools` supplies Bindings, Resources, Hooks, Game Log, Status and Console windows, as well as
  Systems and Types. They are Kiln windows, with view-model tests; their drawing and input still need a client.
  Those generic Bindings/Hooks windows list Kiln's registries; the SET tools above expose SET's own bindings,
  capture diagnostics and rule rows.
- **Missing**: `GameOptions.*` (raises "game options not found yet"), `Admin.send` (raises an unavailable error), and
  ImGui Debug. SET's `settings.ini` editor is not reproduced by the Status window.

## New in SET 0.2.0
- **`Hooks.rule`, `Hooks.param`, `Hooks.list`**: rules are data. kiln-set applies them inside the hooked call, on the
  game's thread, without Lua. On a mod's own pattern (`builds = {...}` required) a rule changes number arguments.
  On a catalog target it may also change the listed fields, block the call or change the result.
  - Arguments: written back into the registers or the caller's stack slots by the kiln.hooks entry hook.
  - Fields: written with a plain guarded copy. A field marked "on the stack" is only changed when it is on the
    calling thread's stack. A read or write that fails turns that rule off until restart; the call stays unchanged.
  - `block`: the entry hook returns to the game's caller (the documented kiln.hooks early return). Any value other
    than nil blocks, `block = false` too (as in SET): leave the key out for a rule that doesn't block.
  - `"player"` in a condition is the first entity with `PlayerInput` in the server world, as in SET (your player in a
    game you host). On a dedicated server that is one of the connected players, not a chosen one; outside a world it
    never matches.
  - `after`: needs code after the original. Kiln has a typed kiln.hooks raw link for `combat_xp`, the only catalog
    target that allows it. It is installed with the first such rule and stays.
- **Catalog targets `combat_xp` and `hit`**: SET's signatures and field declarations, checked at startup (build,
  unique pattern, anchors). Since 0.2.0-dev.32.16 the patterns and anchors are sigdb names (`set/CombatXp`, `set/Hit`
  and their anchors, see [Catalog targets in sigdb](#catalog-targets-in-sigdb)). Which builds is build record data since 0.2.0-dev.32.15 (see [Game builds](#game-builds)):
  the record of a build a target was checked on qualifies `set.combat_xp` / `set.hit`. SET lists client builds
  1792148057, 1792507660 and 1793791052; Kiln has a build record (and an exe) of the last one only, client 26430625,
  which qualifies both. Kiln additionally enables
  `combat_xp` on the dedicated-server builds 1793791038 (server 26430253, RVA `0x937270`), 1796113531 (server
  27054986, RVA `0x948570`) and 1796228137 (server hotfix 27094742, RVA `0x948b00`, 27054986's code moved): on each the
  pattern resolves uniquely and the anchors match; on the first two the headless lab exercised
  field writes, blocking and the typed return/after link on the actual game function (see [Lab tests](#lab-tests)), on
  1796228137 the static check found 27054986's body and call site but for moved addresses (setxplab not rerun there).
  `hit` also resolves uniquely across all current client and server builds (since 0.2.0-dev.33.36: on builds 27054636+
  and 27054986+ the 0xf8-byte `HitEvent` fill unrolled with `movups`, shifting `set/Hit.health_copy` (`mov [rbx+0xbc],esi`)
  by `+0x30` from `+0x94f` to `+0x97f`, while the single caller `impact_hit_conclusion` still passes the pending hit in
  its own stack frame at all three call sites and `healthChange` is still read once at `+0x3e7` before being written to
  the target's health and copied into `HitEvent` at `+0x97f`). Kiln qualifies `set.hit` statically on client 27410447
  and server 27410843 alongside client 26430625 (live hit-rule behavior on those newer builds has not been
  observed in a game yet). On other builds the target stays off:
  `Hooks.rule` returns nil with a yellow line, as on SET.
  `kiln.log` has a `[set] Catalog:` line per target. Return/after rules remain enabled for `combat_xp`, including the
  upstream client builds; actual player XP awards and client-side after behavior still need a real-client observation.
- **`Features()`**: SET's ids with Kiln's state.

  | Id | On Kiln |
  |---|---|
  | `game_build` | compatible where the build record qualifies `set.game_build`: client 26430625 (1793791052, one of SET's three) and the server builds 1793791038 and 1796113531 (Kiln's lab) and 1796228137 (static check and a smoke lab). Since 0.2.0-dev.32.15 not on SET's two October client builds (1792148057, 1792507660): Kiln has no record of them |
  | `resources` | kiln.assets is there. The game's data is checked on a world's thread (the first step of a world you host, or the first `Features()` there); until then, as in the main menu, it counts as available and SET tools show "not checked yet". `Res` itself needs a world's thread |
  | `english_names` | always (item and template names; other tags need the client text catalog) |
  | `game_options`, `field_of_view` | never: "Not available on Kiln" |
  | `systems` | kiln.types can switch systems (only two may be switched off, see below) |
  | `events`, `admin`, `admin_give`, `admin_settings` | the Kiln service is there; available in a world you host |
  | `overlay` | kiln.ui on a client; "Dedicated server: No overlay" on a server |
  | `combat_xp`, `hit` | the catalog check, with its reason |
  | `hooks` (Kiln only) | kiln.hooks is running |
  | `admin_send` (Kiln only) | never: use the Admin helpers |
  | `mod_settings_page` (Kiln only) | available with the client overlay; unavailable on a dedicated server |
- **`Settings.define{...}`**: values are typed, clamped, and saved to the mod's `settings.json` within a second, and
  at once on a reload. Kiln's core does not run a plugin's unload when the game exits, so nothing extra is saved then
  and `onShutdown` does not run at game exit: a change made in the last second before quitting can be lost. Unknown
  keys in the file are kept. A wrong type falls back to the default with a yellow line. A broken file becomes
  `settings.json.bad` (`settings.json.bad.2` and so on, up to `.bad.100`, while earlier ones are still there). Past
  that, or if the rename fails, the broken file stays where it is and the next save replaces it; the yellow line says
  so. Edit in the SET tools page, or edit the file by hand while the game is closed.
- **`settings.json` belongs to `Settings.define`**: `io.open("settings.json", "w")` returns nil and a message. Reading
  works.
- **Key names**: Space, Enter, Tab, arrows, numpad, and punctuation by its US name (`Semicolon`, `Equals`, ...).
  `bindings.ini` saves names; files with `0xNN` codes still load.
- **Changes go back when a mod stops**: resource edits (`Res`) made by a mod are undone when it fails while loading,
  on `reload()`, and when kiln-set steps aside. Resources can only be written on a world's thread: when mods stop
  elsewhere (a reload from the main menu, stepping aside there), the log keeps their records and the originals go back
  at the next step of a world you host, before any mod runs in it. A reloaded mod that writes the same value first
  keeps the game's original, so relative edits (`x = x * 2`) don't compound. A value the console or the game changed
  since is left alone. The console's own edits are not undone. `Systems.enable` was already undone per mod (kiln.types
  owners).
- **`load()`**: a function built with `load()` belongs to the mod that registers it (Kiln did this before 0.2.0).
- **Log lines** use SET 0.2.0's wording (`Mod Loaded:`, `Mod Failed:`, `Mod Skipped:`, `Hook '...' removed`).


## Game builds
Which game builds kiln-set was checked on is build record data (since 0.2.0-dev.32.15; before, SET 0.2.0's
`kTestedBuilds` link stamps in `src/game.h` and a link-stamp list per catalog target in `src/contracts.cpp`). The
record of the running exe (`sigdb/builds/<side>/<sha256>.json`, its `qualified` entries,
[sigport.md "Qualified on this build"](sigport.md#qualified-on-this-build)) says:

| Entry | Turns on | Records today |
|---|---|---|
| `set.game_build` | `Features().game_build` compatible | client 26430625 (static: SET 0.2.0 lists its stamp), servers 26430253 and 27054986 (lab), 27094742 (static, smoke lab), 27235125 and 27410843 (static), client 27410447 (static: `combat_xp_static.py` against 26430625 and server 27410843) |
| `set.combat_xp` | the catalog target `combat_xp` (its pattern and anchors are still checked) | the same seven |
| `set.hit` | the catalog target `hit` | client 26430625, client 27410447 (static), server 27410843 (static) |

kiln-set asks the core once at start (`KilnApi.feature("qualified/set.<name>")`); a target the record does not qualify
is off with `Untested build`, as before. `GetGameBuild()` still reports the exe's link stamp. A new build is record
entries after the static check and the lab (below), no code change: `python3 tools/sigport/build_record.py qualify
server <sha256> set.combat_xp --level lab --evidence "..."`. SET's two October client builds (link stamps 1792148057
and 1792507660) have no exe or record in Kiln, so since 0.2.0-dev.32.15 all three are off there.

### Catalog targets in sigdb
Since 0.2.0-dev.32.16 `src/contracts.cpp` compiles in no pattern and no anchor bytes. SET's two functions and their
anchors are sigdb names in `sigdb/symbols/server.d/set.json` (shared with the client), SET's bytes unchanged, so sigport
carries them across game updates like Kiln's own names:

| Entry | Function | Anchors (offset: name) |
|---|---|---|
| `combat_xp` | `set/CombatXp` | +0x14 `set/CombatXp.is_set`, +0x1a `set/CombatXp.level`, +0xec `set/CombatXp.ret` |
| `hit` | `set/Hit` | +0x3e7 `set/Hit.health_read`, +0x861 `set/Hit.event_post`, +0x94f or +0x97f `set/Hit.health_copy` |

Each anchor is scoped to its function's first bytes. kiln-set asks the core for each name (`KilnApi.symbol`): the
function must resolve, each anchor must resolve to exactly the function + its verified offset (`+0x94f` on
26430625/26430253 or `+0x97f` on 27054636+/27054986+ for `set/Hit.health_copy`), and the anchor's bytes in memory
must still be the file's. A name that does not resolve turns off only its entry: "Pattern: sigdb has no set/Hit on this
game build" or "Anchor 3 differs" in `Features()` and kiln.log (before, "Pattern: pattern not found in the game's code"
or "Pattern: pattern is ambiguous: N matches").
No sigdb feature lists these names, so they turn nothing else off. `tests/set_catalog_sigdb_test.py --exe ...` checks
that every build finds `combat_xp` and `hit` with all three anchors (across all eleven exes Kiln has) and that
losing any one name changes no feature.
## Remaining overlay differences
The SET tools implement the 0.2 settings/change callbacks, compatibility, inspector, reporting and rule diagnostics
listed above, including nearest-first sorting, scalar watches, a last-session notice and explicit clipboard copying.
The inspector requires a component filter, caps candidate scans at 65,536 and flattens bounded fields instead of using
upstream's expandable component tree (it does not show the list's HP/faction/component-count columns). The report
notice does not attribute callstack frames to SET; no fallback Windows message box or report-site launch is provided.
Full console filter/history UX remains different. The older SET `settings.ini` graphics/key editor and ImGui
Debug/style tools also remain absent; older unavailable Lua APIs are listed under **What works**. These differences
are not presented as complete upstream overlay parity.

## Differences from SET
- Only `stamina_depletion_sprint` and `fall_damage_infliction` can be disabled; critical and unknown systems are
  refused. Disable requests are per mod and released on initialization failure, reload and shutdown. Another mod's
  active request keeps the system disabled. See [kiln.types](services/types.md#systems).
- Lua execution has instruction/deadline limits, including protected calls and coroutines. A callback that errors
  is removed while other mods continue. This bounds Lua execution; it is not preemption of arbitrary native code.
- `require`, `io.open` and `io.lines` use the mod's folder and reject traversal, devices, links/reparse points and
  paths outside it. `load` accepts source text in that mod's environment. Process execution, native library loading,
  `debug` and shared mutable standard libraries are unavailable. Console files are trusted server-owner input.
- Reflection checks the actual component buffer extent. Fixed arrays are checked per element; game-owned string
  and dynamic-container writes are refused. Event posting additionally validates the registered event's complete
  inline payload. NaN and infinity are refused for numeric game fields.
- `Res` lookups and resource views require the tick thread. Kiln resource buffers can move on the next tick;
  views re-resolve their key and validate the current length on every access. Read/copy values in Tick for Draw.
- Writes to components skip the game's dirty-marking, as in SET; on a server Kiln is authoritative, so writes there
  reach players when the game next sends the field.
- `Hooks.observe` and `Hooks.rule` use kiln.hooks' entry hooks. Targets Kiln itself hooks (the world step, the
  program runner) are refused. A pattern that registered once keeps its target after reload.
- Catalog anchors are compared with live memory, not only with the exe file: sigdb finds them in the file, and their
  live bytes must still be the file's (kiln.hooks `code_state`). A patch at an anchor makes the target fail its check
  ("Anchor n differs"); it is then off, not wrong.
- A hook that runs after kiln-set's in the kiln.hooks chain sees the arguments after the rules, and a blocked call
  does not reach it. SET's own observers see blocked calls; so do kiln-set's.
- A rule's field write never lifts page protection. SET's does not either. Rule condition/change/after lists,
  entity-id lists and build lists must be contiguous arrays; malformed entries are errors, not silently dropped
  conditions. Numeric operands and live parameters must be finite.
- `GetGameBuild()` is the exe's link time stamp, as in SET (server 26430253: 1793791038, server 27054986:
  1796113531, server 27094742: 1796228137). `GetVersion()` is "0.2.0".
- The launcher inventories the Library-owned files in each placed copy separately from runtime/player files.
  Added files and changed SET `settings.json` survive reapply and updates. On disable/removal they are retained under
  `kiln/kept-mod-files/set/<id>/` and restored when that mod is placed again; activation returns a `keptFiles` result
  and the launcher shows a **Mod settings kept** note when files are retained or restored (once per sentence and game; Notes above the mod list has it again). Server sync reports the
  same result through its progress messages. Conflicting earlier retained data is parked as `.kept-N`, not deleted.
  If a new version ships a non-settings file under a previously generated file's name, the shipped file wins in the
  active copy and the generated file is kept aside. A copy whose originally Library-owned code/data changed or went
  missing is left as it is: activation goes on with the other mods and returns that copy in `retained`
  (`{path, reason, mayRun}`), and the launcher warns it may still run. In the folders an own loader or a Kiln plugin
  reads, the only mutable shipped-file exceptions are SET's root `settings.json`, EML's root `config.txt` and
  `config.ini`, and ShroudForge's existing structured `enabled`/`settings` values. In a `<game>/mods/<folder>` copy
  that a DLL reads (an EML mod with a native part, a native mod's settings folder, an XHL companion) every `.txt`,
  `.ini`, `.cfg`, `.json`, `.toml`, `.yaml` or `.yml` file at any depth is a setting, and any other file the DLL adds
  that is not code (a log, a cache) is the player's too. While such a mod is off, its changed settings wait in
  `kiln/state/placed-settings/<kind>/<id>/` and its other files in `kiln/kept-mod-files/<kind>/<id>/`; both come back
  when it is placed again. A settings file over 16 MiB, or one whose name Windows would change, leaves the copy as it
  is (retained). `mod.json`, Lua code (`src/`), DLLs and `native-plugin.ini` are never settings exceptions, and a DLL
  or Lua file added to a copy counts as changed code.
- Bindings are saved in `shrouded_engine_tweaks/bindings.ini` as in SET. Use the SET tools' Bindings tab for SET's
  private Lua bindings; the Kiln.DevTools Bindings view lists Kiln `KeyBindings`.
- `ImGui.BeginChild(id, w, h, border, flags)` uses SET's argument order; the current `kiln.ui` service always draws
  a child border. Window/child nesting is checked and unwound between callbacks, including callbacks that omit End.

## Offline regression tests
`KILN_OUT=<out> bash native/plugins/set/tests/test-lua.sh` builds the real Lua adapter against a
small host shim and tests sandbox escapes, script limits, isolation, reflection and reload without launching the
game. `bash native/plugins/set/test-review.sh` tests the real hook capture adapter with ASan/UBSan, the plugin's
startup/late-load coexistence checks (a failed module inventory included), mocked ImGui nesting/recovery, and SET
0.2.0's rules: the rule engine, the catalog checks, and rules through the real hook adapter on a fake kiln.hooks
(`tests/rules_review_test.cpp`); `KILN_SET_POWRPROF=<a SET powrprof.dll>` also checks the branding scan on a real
file. `tests/set020_cases.inl` runs `Features()`, key names, `Settings.define`,
`Hooks.rule` and the write log through the Lua bridge, including malformed-array and nonfinite-value rejection.
`tests/admin_settings_cases.inl` runs `Admin.changeSettings` on a fake kiln.settings: no range for a SET mod, the mod's own
owner, every storage refusal, a write-time refusal with kiln.settings' reason, and the console's range.
`tests/settings_layers_cases.inl` hands the SET mods' widened bounds to a fake kiln.registry at start: installed mods only,
the owner `settings:kiln-set.<folder>`, a refused batch, a stage that already ran, no registry, an unreadable store.
`tests/overlay_cases.inl` drives the production SET tools through a mocked drawing table: all five setting types,
large-int/double precision, next-tick/coalesced callbacks, reload revisions, exact feature reasons, sandboxed/redacted
reports, current/previous log payloads, crash notice/dismissal/clean markers, console queuing and remap/Escape/capture
lifecycle, the 2,000-line/4,096-byte console history and the 256-byte mod name. `tests/inspector_cases.inl` exercises
nearest selection across 5,000 matches, scalar watch snapshots and gone ids, each documented bound (65,536 candidates
and the note, 512 fields, depth 6, 32 array elements, 64 pins, 32 queued edits, 256-byte values, the 500 ms refresh)
with a case that fails without it, exact compare-before-write, range/NaN refusal, selection changes during reads, world/session
changes and thread guards. Managed `SetToolsTests` checks the private service table and UTF-8 mod-folder bridge.
`bash native/plugins/set/test-wine.sh` checks the real Windows loader-notification/fingerprint coexistence path
headlessly, and the production stack check and guarded copy behind rule field writes (`tests/wine_rules_test.cpp`,
built with the plugin's `/EHa`: this thread's stack only, read-only/no-access/guard/reserved pages refused without a
crash, protection never lifted). These checks do not verify client rendering.

## Lab tests
### Listing a server build for `combat_xp`
A game build's record qualifies `set.combat_xp` only after both checks below pass on it, and the builds already
qualified still pass them. The tools are in `native/plugins/set/tests/lab/`:

1. **Static**: `python3 -I native/plugins/set/tests/lab/combat_xp_static.py <old server exe> <new server exe> [<client exe>]`
   reads the entry's sigdb names and anchor offsets from `contracts.cpp`, their patterns from `sigdb/symbols/server.d/set.json`,
   and checks each exe without running it: one match in `.text`, the
   anchors, a leaf body (no call, no jump out, no memory write), one direct caller and no function pointer taken. It
   compares the bodies with each rip-relative constant replaced by the bytes it loads and branch targets written
   relative to the entry, and the call sites the same way. Its last line is the verdict.
2. **Lab**: a lab-only native plugin calls the game's own function while a Lua mod registers kiln-set's real rules on
   the catalog target, so field writes, blocking, argument changes and the return-change (after) link run on the actual
   function through the actual kiln.hooks entry hook and raw link. `native/build.sh kiln-set-labprobe` builds
   `kiln-set-labprobe.dll` (`xp_probe.cpp`) into `$KILN_OUT/cmake/bin/tests/set-lab/`, outside `bin/plugins`, so
   `tools/deploy-server.sh` never ships it. With Kiln deployed into a stopped lab, `tests/lab/stage.sh <lab dir> <dll>
   [--settest]` puts the plugin into `kiln/plugins/`, its marker `kiln/control/set-labprobe.lab` (without it the plugin
   does nothing) and the Lua mod `setxplab` into `shrouded_engine_tweaks/mods/` (`--settest` adds the conformance mod
   below). It refuses a plugin whose pattern differs from the catalog's (`set/CombatXp` in `set.json`). Start the lab, wait for `setxplab done:` in
   `kiln/logs/kiln.log`, stop it, then `python3 -I native/plugins/set/tests/lab/check.py <kiln.log> --build <stamp>
   --rva <entry>` gives the verdict. Never stage it into a player's install or the live server.
   On a build that is not listed yet, `combat_xp` is off, so the lab runs the kiln-set that lists it (the candidate).

The plugin calls the function on the server's tick thread with buffers of its own, three times per round: **R** a
resource context (player level 10, victim level 20, xpMod 1, one player: the function computes 350 XP), **Z** a zeroed
context (the no-resource path: the original returns 0 without reading anything else) and **H** R with the victim on
the heap (the catalog's `level` field is "on the stack" only, so a field rule must leave it alone). Each result is the
return value and the victim's level after the call. The rounds, in order:

| Round (setxplab's rule) | R | Z | H |
|---|---|---|---|
| No rules | 350 / 20 | 0 / 20 | 350 / 20 |
| `after = {{add = "$bonus"}}`, bonus 17 | 367 / 20 | 17 / 20 | 367 / 20 |
| `Hooks.param` bonus 31 | 381 / 20 | 31 / 20 | 381 / 20 |
| `set = {{arg = 2, field = "level", add = 5}}` | 475 / 25 | 0 / 25 | 350 / 20 |
| `set = {{arg = 3, mul = 2}}` (xpMod) | 700 / 20 | 0 / 20 | 700 / 20 |
| `block = 41` | 41 / 20 | 41 / 20 | 41 / 20 |
| `when = {{arg = 2, field = "level", ge = 21}}`, `block = 7` | 350 / 20 | 0 / 20 | 350 / 20 |
| All rules removed (the raw link stays, passive) | 350 / 20 | 0 / 20 | 350 / 20 |

setxplab also checks `GetVersion()`, `GetGameBuild()`, `Features()` (`game_build`, `combat_xp` available, `hit` not
available on a server), `Settings.define` clamping and the read-only `settings.json`, and that kiln.hooks' code state
of the entry is the exe's own bytes before the first rule and Kiln's detour from then on. This proves the server
adapter's call, field, block and return mechanics on the actual function, **not** XP awarded to a player.

**Results (2026-12-01, Kiln built from one tree, every DLL stamped alike, policy verified-only, the lab base save, one
boot each, both exit code 0).** Static: the verdict holds on server 26430253 (link stamp 1793791038, RVA `0x937270`),
server 27054986 (1796113531, `0x948570`) and client 26430625 (1793791052, `0xe90130`). The bodies differ only in the
three rip displacements of their constants, which load the same 1.0, 0.5 and 0.5 on all three; each has one direct
caller, whose call site differs only in callees that moved. Lab: **29 PASS, 0 FAIL on both servers**, every round as
in the table above, the entry the exe's bytes before the first rule and kiln.hooks' detour from then on, kiln-set's
`[set] Catalog: combat_xp checked out` and `hit off (Untested build)` on both. `settest` ran alongside: 39 PASS, 0 FAIL
on 26430253; 37 PASS, 2 FAIL on 27054986, both failures its own `Hooks.observe` sample, whose pattern it lists for
1793791038 only. The lab ran the kiln-set that lists 1796113531 (the candidate); the one before it kept `combat_xp`
off there ("Untested build") and reported `game_build` as not tested.

**Server hotfix 27094742 (2026-12-03, link stamp 1796228137, `0x948b00`).** Static: the verdict holds, the body and its
one call site are 27054986's at moved addresses. setxplab was not rerun there; the gu-27094742 smoke lab (every Kiln DLL
from one tree and stamp, the SteamCMD copy of the server) logged `[set] Catalog: combat_xp checked out` and
`hit off (Untested build)`.

### Earlier lab
The disposable headless `d24-set` lab, on server build 1793791038 with the merged current-main sources, reported
**12 PASS, 0 FAIL** on both its first boot and restart. A small lab-only native companion (not kept; the plugin above
replaces it) called the uniquely resolved
`combat_xp` leaf with a zeroed, no-resource context (the original returns zero without gameplay effects). A Lua mod
registered the actual rules through kiln-set and checked these results through the real kiln.hooks mid/raw chain:

| Check | Observed return / victim level |
|---|---|
| Original, then after-add 17 | 17 / 20 |
| Live parameter changed to 31 | 31 / 20 |
| Stack-only level field add 5 | 0 / 25 |
| Block with 41 | 41 / 20 |
| All rules removed, retained raw link passive | 0 / 20 |

The same probe verified `GetVersion()`, `Features()`, the server build, XP availability, `hit` staying client-only,
typed settings clamping, and protected `settings.json`. Restart loaded the saved settings and incremented `runs`
from 1 to 2, with the clamped value still 10. This proves the server adapter's call/field/return mechanics, **not**
XP awarded to a player or real damage. The subsequent SET tools implementation is tested with the production Lua
bridge, mocked drawing table and tick-side world fixtures, not this server lab. No real client was launched. Client
return/after behavior, actual overlay rendering/input and gameplay/network observations remain unverified.

`mods/tests/set-test/mods/` also holds SET's `myheal` example from its modding guide (unchanged) and `settest`, which
checks the wider API on a server and prints PASS/FAIL lines. Its final assembled dev.20 run reported **39 PASS,
0 FAIL** in `dev20-final-set`, including localisation, hooks, event posting/observation and flame-level changes with
restoration. `settest` has since gained three SET 0.2.0 checks and expects `GetVersion() == "0.2.0"`; the current
headless run above tested those APIs with its own focused probe, not the entire historical conformance mod.
The event check posts the registered `DebugEnemyProjectileEvent` stream and observes its payload on the next step.
The earlier WP15 result (37 PASS, 2 FAIL) used an absent `TestEvent1` stream and predates the integrated
event-layout/cache fixes; it is superseded by the assembled-source run. Flame progress tests separately reported
61 PASS and 59 PASS after restart; they checked the stored and replicated level and restoration, not client fog
or placement limits. Copy both conformance folders to `<lab>/shrouded_engine_tweaks/mods/`.
