# Native mods (DLL mods)

A native mod is one or more DLLs that Kiln loads with `LoadLibrary`. It may know nothing about Kiln (a plain DLL mod
whose `DllMain` does the work) or be Kiln-aware (an `init` export that gets the Kiln API). Each mod folder has a
`native.json`. Contract: [launcher/contracts.md](launcher/contracts.md) 5.4 and 5.9, `schema/native.schema.json`,
`native/core/abi/kiln_native.h`. Profiles and chain.ini: [profiles.md](profiles.md). One DLL that also runs under
Ultimate ASI Loader when Kiln is not installed: [modding/native-asi.md](modding/native-asi.md).

## Where they come from
- The profile's `mods.native` entries (folders, usually in the launcher library), in profile mode.
- The drop-in folder `<game>/kiln/native/<folder>/` (a folder with `native.json`): with no profile, or when the
  profile's `dropins` includes `native`. A drop-in whose id the profile lists too is skipped. A `.disabled` file in a
  drop-in folder switches it off. Servers use `kiln/native/<id>/` (the launcher syncs it there).
- Not under play-once `no-mods` (only Kiln's own data writers load there, restore-only), not with an invalid profile.

## native.json
```jsonc
{
  // comments and trailing commas are allowed
  "format": 1,
  "id": "creative-mode",                 // required, [a-z0-9][a-z0-9._-]{0,63}
  "version": "1.3.0",                    // required, semver
  "name": "Creative Mode",
  "side": "client",                      // client (default) | server | both
  "dlls": ["creative.dll", "lib/creative-ui.dll"],   // required: relative paths, loaded in this order
  "phase": "early",                      // early (default) | boot | world | dllmain
  "init": "kiln_native_init",            // optional export of dlls[0]; null = a plain DLL mod
  "reload": false,                       // (1.0) opt-in hot reload (requires init; not allowed with phase dllmain)
  "requires": ["fps-unlock"],            // must be present and load first, else this mod fails
  "after": [], "before": [],             // ordering only, when present
  "incompatible": ["creative-legacy"],   // or {"id": "<range>"}
  "enabled": true,                       // default switch; the player's state and the profile override it
  "kiln": ">=0.2.0-dev",                 // Kiln versions it works with
  "builds": [],                          // exe sha256s it was made for; others load with the note "untested build"
  "gate": 1,                             // (0.2.0-dev.32) built for the Gate: generation 1, see below
  "hosts": ["greeneye"]                  // (1.0) optional: engines this native mod hosts instead of Kiln's plugin
}
```
Unknown keys are kept and logged as a warning.

`hosts` (since 1.0): a list of engine names (`^[a-z][a-z0-9-]{0,31}$`, unique) that this native mod hosts in place of
Kiln's own compatibility plugin. Only `"greeneye"` has an effect in 1.0; any other name is kept with one plain note and
no refusal. Example:
```json
{
  "format": 1,
  "id": "my-greeneye-host",
  "name": "My Greeneye Host",
  "version": "1.0.0",
  "side": "client",
  "dlls": ["my-greeneye-host.dll"],
  "phase": "boot",
  "init": "kiln_native_init",
  "hosts": ["greeneye"]
}
```
A `"hosts"` entry counts only when the mod will actually run on this side: enabled (profile, `<configDir>/native.json`,
default and no `.disabled` file), right side, its DLLs and those of every mod it requires present on disk, `kiln`
range satisfied, and not refused by `native.policy`, a compat `disable` rule, a missing requirement, an
incompatibility or a load-order cycle. Kiln decides
this right after discovery, before plugins' `on_ready`. If two qualifying mods declare the same engine, the first in
load order hosts and the second gets a plain note naming the first.

Plugins and native mods can query the chosen host through `KilnApi.engine_host` (appended to `KilnApi`, check
`api->size >= offsetof(KilnApi, engine_host) + sizeof(api->engine_host)`):
```c
KilnEngineHostInfo host = { sizeof(KilnEngineHostInfo), 0, { NULL, 0 }, { NULL, 0 } };
if (api->size >= offsetof(KilnApi, engine_host) + sizeof(api->engine_host) &&
    api->engine_host &&
    api->engine_host((KilnStr){ "greeneye", 8 }, &host) == KILN_OK) {
    /* host.id, host.name (strings live for the process), host.phase */
}
```
When a qualifying native mod hosts `"greeneye"`, `kiln-greeneye` steps aside before taking the process-wide Greeneye
loader claim, starts no mods, does not hot-reload, keeps `kiln_greeneye_bridge` reachable, and writes an early
`kiln/state/greeneye.json` marking each enabled mod stepped aside for the host (without overwriting it at exit). The
host mod then writes its own format-1 `kiln/state/greeneye.json`, with its own `"plugin"` id and with `"pid"` and
`"updatedUnixMs"` (Unix time in ms), so that no later start takes the file for its own. If the host mod itself fails to
load or initialize after `kiln-greeneye` stepped aside (phase `boot` or later), Greeneye mods do not run in that start:
Kiln logs `greeneye: <mod> was to host them and failed: <why>` and writes that failure into `kiln/state/greeneye.json`
(`"hostFailed": true`). A host of phase `early` that fails before `kiln-greeneye` has had its turn is no host:
`engine_host` answers `KILN_ERR_NOT_FOUND` and `kiln-greeneye` runs the mods as without it. The launcher and `kilnctl`
decide by the same rules (`schema/fixtures/native-hosts/cases.json`), skip copying Greeneye mods into
`<game>/greeneye/<id>/` while a host is active (removing Kiln's earlier copies while keeping player-written files), and
restore normal placement when the host is switched off again. Not tried in the real game yet.

`gate` (0 or 1, since 0.2.0-dev.32): the Gate's generation of the mod, which Kiln declares for its owner (kiln.gate
`declare_generation`). 1: built for the Gate: its kiln.hooks `write_owned` is the Gate's raw write (queued for the Gate's
turn off the world thread, refused for memory that is not game data) and its relative Gate writes stack on the value
beneath. 0 or absent: built before it: `write_owned` lands at once, as kiln.hooks' writes always did. Another value is
ignored with a warning. Sample: `native/samples/native-raw`.

## Phases
| Phase | When | Hooks | Notes |
|---|---|---|---|
| `dllmain` | in the mod's `DllMain`, after the build decision and before the game entry point | no Kiln yet | listed in `kiln/chain.ini [profile]` (the launcher writes it); `init` not allowed; inside the loader lock: start a thread, never wait. A drop-in dllmain mod loads only when chain.ini lists it |
| `early` (default) | first in `kiln_boot`, after the log, kiln.json, the profile and the build check, before anything is hooked | `hooks_enabled` 0 | runs when the build policy allows mods |
| `boot` | after Kiln's service DLLs and plugins (`kiln_plugin_main` + `on_ready`) | as Kiln decided | may run without resolved hook definitions (then services answer NULL) |
| `world` | at the first world start: the server world on a dedicated server, the client world in a game client | on | on that world's thread (server: GameServer/tick thread; client: main thread); skipped in safe idle |

Within a phase the order follows the managed resolver's rules: `requires` (a dependency), `after`, `before`, ties by
id; a cycle fails every mod in it ("load-order cycle: a -> b -> a"), its dependents fail next. A mod may require one
of an earlier phase, not a later one. A dllmain mod whose DLL `kiln/chain.ini [late]` defers loads after everything
else in `kiln_boot`, so an `early` or `boot` mod cannot require it: that mod fails at startup with the reason
(`requires <id>, whose DLL kiln/chain.ini [late] loads after the plugins ...`). A `world` mod can. Each DLL loads with `LoadLibraryExW(LOAD_WITH_ALTERED_SEARCH_PATH)` under an
SEH guard (a fault marks the mod failed, a crash report is written, the game goes on). **Kiln never calls
FreeLibrary** on a native mod.

## Switches and policy
- Enabled precedence: a profile entry with `enabled: false` wins, then `<configDir>/native.json`
  (`{"format": 1, "mods": {"<id>": {"enabled": false}}}`, written by the launcher), then native.json `enabled`.
- `kiln.json` supports `native.policy` in the top-level, server and client sections. `always` is the default
  and loads native mods. `verified-only` loads them only on a verified build; an unverified session that was allowed to
  continue (Yes to Kiln's question, policy `any`, a dedicated server) counts as `always`. `never` disables native mods,
  including profile DLLs loaded by the proxy. An idle session skips native mods and the proxy chain. A DLL deferred by `chain.ini [late]` also follows its mod's side and enable switches.
- A mod switched off after the proxy loaded its DLL (a compat rule, `<configDir>/native.json`, a profile entry) still
  runs: the loader shows it as `loaded` with a note, and a compat rule for it is reported as not applied. Activate the
  profile again in the launcher so `chain.ini` leaves the DLL out.
- Other checks: the side, `kiln` (a dev build counts as its release), missing DLLs, `requires`, `incompatible`.

## A Kiln-aware native mod
```c
#include "kiln_native.h"

__declspec(dllexport) int KILN_CALL kiln_native_init(const KilnNativeContext* ctx) {
    if (!KILN_NATIVE_CONTEXT_HAS_V1(ctx)) return KILN_NATIVE_INIT_UNSUPPORTED;
    ctx->api->log(ctx->owner, KILN_LOG_INFO, (KilnStr){"hello", 5});
    if (ctx->hooks_enabled) { /* services: ctx->api->service("kiln.players", 1), subscribe_tick, ... */ }
    return KILN_NATIVE_INIT_OK;  /* or _FAILED (state failed), _UNSUPPORTED (state unsupported, not an error) */
}
```
Use `KILN_NATIVE_CONTEXT_HAS_V1(ctx)` for the original fields. It checks the pointer, the
`KILN_NATIVE_CONTEXT_V1_SIZE` minimum (128 bytes), ABI version and API pointer. Check each
later field with `KILN_NATIVE_CONTEXT_HAS(ctx, field)`. Comparing the size against the entire
1.0 structure rejects a valid 33.x context. If a rebuilt mod returns `UNSUPPORTED` (2) on 33.x
without logging why, check that guard first. The older core cannot tell which check failed.

`init` runs once, right after `dlls[0]` loads (the other DLLs load after it), on the thread of its phase. The context
(and its strings) lives for the process:
- `api`: the same `KilnApi` as plugins get. `owner`: owner `native:<id>` of everything you register; it is revoked
  when init fails, faults or returns UNSUPPORTED.
- When returning `KILN_NATIVE_INIT_UNSUPPORTED` (2), log the reason first via
  `ctx->api->log(ctx->owner, KILN_LOG_WARN, ...)` (for instance, which build, signature or symbol check failed) whenever
  `ctx && ctx->api && ctx->api->log` is valid; Kiln records the init name, return code `2`, side and build SHA-256
  prefix in `kiln.log` and `native.json`, and reminds authors to log why.
- `module`: `dlls[0]`'s HMODULE. `id`, `version`, `directory` (the mod folder).
- `config_dir`: `<configDir>/native/<id>` and `data_dir`: `<dataDir>/<id>`, both created before init.
- `phase`, `side`, `hooks_enabled`, `play_once`.
- `api->service(KilnStr{"kiln.profile", 12}, 1)` answers in every phase, safe idle included.
- `api->service(KilnStr{"kiln.gate.functions", 19}, 1)` (`services/kiln_gate_functions.h`, typed C++ headers in
  `game_functions/<area>.g.h`) lets native mods and their `bind_foreign` sub-owners call, subscribe to and tap every
  listed game function whose `modes`, side, thread and capability allow it, across all stability tiers; `wrap` puts a
  native function with the game's own signature around an entry
  ([hooks](services/hooks.md#wrap-a-function-one-native-hook-that-calls-the-game-in-the-middle)). Stability is
  informational: **advanced** is kept through 1.x like the rest of the API; **service** sits under Kiln's own services
  (its order, arguments or entry may change in any release, and cancelling or overriding it can break the Kiln feature
  that uses it); **internal** is a scope anchor or untried function (may change or go in any release). The 1.0 promise
  covers only **advanced**. Kiln logs one info line per mod and function on first use of a `service` or `internal` entry
  and records it in `state/hooks.json`.
Sample: `native/samples/native-mod/` (phase boot). Template for tests: `native/samples/native-test/`.

**A `__try` around plain memory needs one more step with clang-cl.** `kiln_plugin` builds C++ with `/EHsc`, and
clang-cl then covers only the function calls written inside a `__try`. A `memcpy`, a pointer read or an `Interlocked`
operation gets no handler, without a warning, and its fault goes past your guard (Microsoft's compiler covers those too).
Put the work into a `__declspec(noinline)` function that lives in another source file and call that inside the `__try`; in
the same file the compiler may still move a read out in front of the guard. Or build your target with
`target_compile_options(<target> PRIVATE /EHa)` after `kiln_plugin(...)`: the later option wins, and a `__try` then covers
the memory instructions as well. With `/EHa` a `catch (...)` can also swallow access violations, in some functions and not
in others, so catch the exception types you expect instead.

**Service headers, one name per struct.** `services/kiln_world.h` and `services/kiln_abilities.h` each had a struct named
`KilnProgramInfo` (a Kiln ECS program's state; an Impact program in the ImpactRegistry), so no translation unit could
include both. Since 0.2.0-dev.29 they are `KilnWorldProgramInfo` (kiln.world's `program_info`) and
`KilnImpactProgramInfo` (kiln.abilities' `program_info`), with the same layouts. Write those names. `KilnProgramInfo`
still compiles as an alias of the struct of whichever of the two headers comes first in the file
(`KILN_PROGRAM_INFO_ALIAS` is 1 for kiln_world.h's, 2 for kiln_abilities.h's), so code that includes one header keeps
building; in a file with both, the old name means the first header's struct. `native/core/tests/test-abi-headers.sh`
compiles both orders (C and C++).

## Hot reload (`"reload": true`, since 1.0)

Set `"reload": true` in `native.json` and name an `"init"` export. Phase `dllmain` cannot opt in.
With the key absent or false, Kiln loads the original files, keeps the existing hook path and answers
`RestartRequired`. The tail of `KilnNativeContext` follows the original 128 bytes. Check
`KILN_NATIVE_CONTEXT_HAS(ctx, keep)` before using it on an older core. Reload is local to this process.
A 33.x client or server on the other side receives no new messages and keeps its own version of the mod.

### Start a reload and read the result

- Run `kiln reload <id>` (or `kiln reload` inside the project), use `Kiln.Mods.ReloadAsync(id)`, or put
  `reload <id>` or `reload-test <id> <n>` in `kiln/control/<name>.cmd`. The control folder gets a `.result.json` reply.
- Create an empty `reload` file in the mod folder. Kiln.Host's existing control poller claims the file and writes
  `hotload.status` there: one line, `ok: <answer>` or `refused (<code>): <answer>`. The codes are `declined`, `busy`,
  `world-loading`, `player-joining`, `load-failed`, `init-failed`, `not-reloadable` and `not-found`, and with
  Kiln.Host also `no-world` (no world is stepping), `debugger-attached` and `error`. Without a managed host, a native
  mod can explicitly offer `ctx->safe_point()` outside a lease at server Pre or joined client Pre. This checks for
  triggers at most once a second and can run a swap synchronously.
- The native `kiln.native.reload` v1 service offers `count`, `get`, `find` and `trigger_folder` on any thread.
  Call `reload` or `poll_triggers` at server Pre or joined client Pre. A direct request from another thread
  gets busy. Reload also refuses while another swap is running, a world is loading, a player is joining or the
  caller holds a lease. Check the answer before retrying.
- Read `kiln/state/native.json` for `reload`, `generation`, `reloads`, `attempts`, `retainedCopies`,
  `retainedImageBytes`, `lastResult` and `lastAnswer`. Generation numbers can skip after an unsuccessful attempt.

### What happens during a swap

1. Starting with generation 1, Kiln copies each DLL to `.hot/<stem>.<pid>.<generation>.dll` beside the
   original, so you can overwrite the original. Kiln loads the copies and looks up the first DLL's init export
   before disturbing the running mod. A missing file, load failure or missing init leaves it running. Keep
   `DllMain` free of registrations and other side effects. Windows can run it even on a later decline.
2. Kiln stops admitting new calls to the old generation and gives active leases a 50 ms retry budget to finish.
   If a call is still busy, Kiln restores admission and refuses before touching mod state. No gate is held
   while calling a mod or removing a hook.
3. The optional old export `kiln_mod_prepare(char* reason, size_t reason_cap)` may decline by returning nonzero
   with a UTF-8 reason. Kiln logs it, shows it to the caller and reopens the old generation. Leave the mod
   usable on decline. To proceed, stop your own workers, flush state and return zero.
4. Kiln pauses the owner's hooks, wrapped calls, patches, queued work, tick, world, log and game-function
   subscriptions, and network and player handlers. The new DLL runs init with a fresh owner. Register
   everything with that owner. Other mods on the same function keep running. A new patch group that
   reuses the old generation's bytes waits to turn on until commit. Never wait for it inside init.
5. If init fails or faults, Kiln revokes the new owner, restores the old registrations and calls the old
   optional `kiln_mod_resume(const char* reason)`. Restart your workers there. Changes to shared memory,
   files or other external state made by init cannot be undone by Kiln.
6. On success, Kiln retires the old owner and activates the replacement. The optional
   `kiln_mod_ready(const KilnNativeContext* ctx)` runs once the generation is active, including on first load.
   A fault in ready is logged after activation.

**Memory cost.** Every successfully loaded copy stays mapped until process exit, including copies loaded
before a refusal or failed start. A late call can still reach the DLL. Each such copy adds its PE
`SizeOfImage` to `retainedImageBytes` (service field `retained_image_bytes`). This measures mapped image
size. Private allocations, kept blocks and disk copies cost extra. Restart the process to release the mappings.

### Publishing a service

Register each public table in init with `ctx->api->register_service(ctx->owner, ...)`. Its address
and functions must stay valid for the process. Once any successful `service` lookup has returned
one of this owner's tables, Kiln declines reload before loading the next DLL or calling prepare.
Even the publisher's own lookup counts. A caller can keep the pointer and the API has no release
operation. Keeping the old DLL mapped cannot preserve the state its functions use. Restart to change
that publisher. The reload reply and `lastAnswer` name the service. A failed version check does not count.

If no caller has obtained a table, Kiln reserves the names for the swap. Lookup returns null for
them and for any new registrations until the swap finishes. The replacement must register every
previous name in init. On success the new tables become visible together before ready. On failure
Kiln discards the replacement's tables and restores the old ones before resume. Other owners cannot
take a reserved name. Kiln's internal service tables do not participate in reload.

### Protect mod state

Bracket every callback and any worker access to generation state with `kiln::NativeLease lease(ctx);`
or `enter(ctx->token)` and `leave()`. Pair every enter with leave on the same thread, **even when enter
returns false**. When refused, skip the mod's work and forward a detour to the next function. Old snapshots
can still call you. A thread already inside a lease can enter the same generation again while Kiln closes
admission. Nested calls share the lock up to 64 levels. Another generation or a job on another thread
cannot borrow that lease. During closure the job gets false immediately. Signal completion even on refusal
so a caller waiting for the job can continue. Never hold a lease while waiting for a swap. With reload off
the token, enter, leave and safe point are null.

`keep(key, size, &ptr, &actual)` allocates zeroed process-lifetime memory shared by UTF-8 key. Prefix keys
with your mod id. The first positive size wins. Size zero queries the block and returns `KILN_ERR_NOT_FOUND`
if absent. A different positive size returns `KILN_NATIVE_ERR_SIZE_MISMATCH` (200), a null pointer and the
original size. Synchronize concurrent access yourself.

## At exit: `on_unload` (plugins only, not native mods)
A native mod gets no call at exit. A plugin (`kiln_plugin_main`, `kiln_api.h`) may set `KilnPluginInfo.on_unload`:
Kiln calls it once when the game process exits normally with code 0, at the process's exit call: after the game saved,
closed its worlds and returned from main, before Windows ends the other threads and before any `DLL_PROCESS_DETACH`.
- On Windows, Wine and Proton, `"unloadAtExit"` in `kiln/kiln.json` defaults to `"auto"`. Both `"auto"` and `"on"` run the
  handlers after the task pool parks. `"off"` skips the entire exit link, including Kiln's own steps. The `unload:` line
  in kiln.log records the choice at startup.
- **Proven:** a dedicated server stopped with Ctrl-C, SIGINT or by the launcher (lab). The client's normal quit is
  expected to call it too, but its exit code is not yet confirmed to be 0: not run in a client.
- **Order and thread:** Kiln's own exit steps first: Kiln's own services, then the task pool parks (no task body or
  `done` runs any more, so don't wait for your own tasks), then every plugin that loaded, last loaded first
  ([services/tasks.md](services/tasks.md#exit)); each on a thread Kiln starts for it while the exiting thread waits.
- **Limits:** 3 s per handler, 10 s for all. A handler that has not returned is given up and named in kiln.log; after
  10 s the rest are not called. A fault is caught (kiln.log and a crash report) and the next handler runs.
- **Do:** write your own files atomically; stop your own threads and wait for them briefly.
- **Do not:** touch game memory or call game code, post to or wait for a world thread or the main thread, use
  LoadLibrary or FreeLibrary, restore patched game code, or end the process.
- **Not called:** a killed process, a crash (also one the game catches and ends with a non-zero code), any non-zero
  exit, safe idle, early plugins (`kiln_plugin_early`) and native mods.

## A mod that finds game functions by their bytes
A plain DLL mod that looks game code up by its first bytes once at startup (Building Tools, 4 s after it loads) misses a
function Kiln has hooked at that spot. What Kiln keeps clear for which mod, the registry that lists it
(`sigdb/foreign/`) and what such a mod can do: [engines/README.md](engines/README.md#mods-that-find-game-code-by-its-bytes).

## Status: `<game>/kiln/state/native.json`
Rewritten after the discovery and after each phase:
```json
{ "format": 1, "pid": 412, "written": "…", "policy": "always", "phase": "boot", "hooks": true,
  "mods": [ { "id": "creative-mode", "version": "1.3.0", "folder": "Z:\\…", "source": "profile", "phase": "early",
              "state": "loaded", "reason": null, "notes": [], "loadIndex": 0,
              "dlls": [ { "file": "creative.dll", "status": "loaded", "error": 0, "ms": 3.1 } ],
              "init": { "export": "kiln_native_init", "result": 0, "fault": null, "ms": 0.4 } } ] }
```
States: `pending` (its phase has not run yet), `loaded`, `failed` (reason), `disabled`, `skipped` (other side, phase
world in safe idle, a dllmain mod not in chain.ini, a drop-in the profile overrides), `policy`, `unsupported` (logs init name,
`KILN_NATIVE_INIT_UNSUPPORTED (2)`, side, exe build SHA-256 prefix, and reminds mod authors to log why via `ctx->api->log`).
`kiln.log` has one line per mod (`native mod <id> <version> loaded (boot, 1 DLL(s), kiln_native_init ok, 1.2 ms)`), and
boot.json a summary (`native: {loaded, failed, pending}`).

**Off, but its DLL is also a proxy** (0.2.0-dev.31.12). Kiln's proxy loads `kiln/chain.ini [chain]` (the `dinput8.dll` the
installer moved to `kiln/chain/`) and `dinput8-chain.ini` at its entry gate, once Kiln has decided about the game build
(a start without mods loads none of them). So a
mod that is off (in the profile, in `<configDir>/native.json`, or by default) whose DLL the player also put in as such
a proxy (the same bytes) runs all the same. Its row keeps the reason it is off and adds that its DLL loads as a chain
proxy, which line names it and how to take it out (`;` in front of the line in `kiln\chain.ini`, or the line out of
`dinput8-chain.ini`, or the file out of the game folder); `chainProxy` is that path, and `kiln.log` has a warning with
the same text. A phase dllmain mod then reads `loaded` when every one of its DLLs loads that way (loading its DLLs is
the mod); with only some of them chained it stays `disabled` and the reason says how many load. Any other phase stays
`disabled`, since Kiln does not call its `init` (its `DllMain` still ran). Host test: `native/core/tests/test-chain-copy.sh`
(`src/chain_copy.h`).

## Testing
- `mods/tests/native-test/stage.py`: 18 cases (each phase, ordering, requires, a cycle, a failing / unsupported /
  faulting init, side, switches, a missing DLL, an old `kiln` range, an untested build) as drop-ins or as a profile
  with Z:\ paths. Each Kiln-aware case logs `native-test <id>: <check> PASS|FAIL`.
