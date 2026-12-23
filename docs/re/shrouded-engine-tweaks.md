# Shrouded Engine Tweaks (SET) 0.2.0: inventory, techniques, and gaps against Kiln

SET (Nexus mod 303, by Cacaida, MIT, github.com/Cacaida/Shrouded-Engine-Tweaks) is a client-only Lua 5.4 mod framework
for Enshrouded with a Dear ImGui overlay. It ships as one `powrprof.dll` (the game imports `POWRPROF.dll`), with
MinHook, Lua 5.4.9 and ImGui inside. Sources for this note: the 0.1.1 release's docs (`README.txt`, `installation.md`,
`usage.md`, `modding-guide.md`, `api-reference.md`), SET's public `docs/architecture.md`, `docs/reflection-format.md`
and `runtime/game.{h,cpp}` (helpers in the Lua adapter are adapted with MIT notices), and offline checks of SET's techniques against the current game
binaries (server Steam build 26430253, client 26430625; both svn 1287369).

**0.2.0 (2026-11-09).** One commit over 0.1.1, 39 files. Read from the tag's sources: `runtime/rules.{h,cpp}` (the
rule engine), `contracts.{h,cpp}` (the catalog), `hooks.cpp` and `hooks_x64.asm` (rules in the entry stub, blocked
calls, return changes), `modsettings.{h,cpp}`, `writelog.{h,cpp}`, `lua_api.cpp`, `main.cpp`, `hooks_test.cpp`, and
the rewritten `docs/api-reference.md` and `docs/modding-guide.md`. New for mod authors: `Hooks.rule` / `Hooks.param`
/ `Hooks.list`, the catalog targets `combat_xp` and `hit`, `Features()`, `Settings.define`, more key names. Changed
behaviour: `settings.json` belongs to `Settings.define`; `Res`, `GameOptions` and `Systems.enable` changes are
undone when the mod stops; a function built with `load()` belongs to the mod that registers it; reworded log lines;
`bindings.ini` saves key names. New for players: the Entities window, the Mod Settings page, the Compatibility
window, a bug report dialog, `debugLog`. The release zip (`shrouded_engine_tweaks_0.2.0.zip`), its layout
(`powrprof.dll` plus `shrouded_engine_tweaks\`) and the mod layout are unchanged, except that a mod's
`settings.json` now appears in its folder. The sections below describe 0.1.1 unless they say 0.2.0. The current
headless server probe (`native/plugins/set/tests/lab`) checked 0.2.0 settings/features and the actual `combat_xp`
entry, field, block and after chain on servers 26430253 and 27054986 (29 PASS on each; the first probe, on 26430253
only, 12 PASS on each of two boots); no real client or player XP/damage observation was run. See
[current lab evidence](../kiln/set.md#lab-tests).

The safety review of commit `4116d90` fetched upstream `master` through GitHub and compared `runtime/game.cpp`
(blob `b7db32c4592e4d12bb08bb5a6bdcd88b9312ab63`), `lua_api.cpp`
(`dd63f09d7a205922684b1bf773b90ea2c269a6f0`), `hooks.cpp`, `main.cpp`, `lua_imgui.cpp`, and the architecture and
reflection-format docs. Upstream is the semantic reference, not a security guarantee: Kiln now adds stricter
file-handle containment, script budgets, component-size checks, event payload validation and system restrictions.
The lab observations below describe the original implementation. The review fixes are verified offline; they have
not been rerun in a live server or client. Current contracts are in [kiln.types](../kiln/services/types.md) and
[kiln-set](../kiln/set.md).

## API coverage
SET function → Kiln C# equivalent → kiln-set implementation → status. "lab" = checked on a dedicated-server lab
(svn 1287369, `mods/tests/set-test` and `mods/tests/types-test` PASS lines); "built" = compiles and is wired, not run;
"client" = needs the real game (manual checklist). The older WP15 SET probe reported 37 PASS and 2 FAIL because its
`TestEvent1` stream was absent; that branch predated the event-layout/cache fixes in WP20/21. The assembled dev.20
run superseded it with 39 PASS, 0 FAIL, including event posting/observation. The focused current-main SET 0.2.0 probe
is described in the linked lab evidence; it did not rerun the entire historical conformance mod.

| SET | Kiln C# | kiln-set | Status |
|---|---|---|---|
| `Ecs.get(id, name)`, field reads | `Reflected.Component(e, name)[path]` | SET code on kiln.world `component` | lab (124 Health entities) |
| checked writes (range, enum by name) | `ReflectedValue` setter, `GameValueCodec` | SET code (`store`/`fill`) | lab (write 20→19→20; 2^40 refused) |
| `Ecs.each(n1..n8)` | `Reflected.All(name)` | kiln.world `find` + per-entity check | lab |
| `Ecs.player()` | `Players` (Kiln.Players) | first entity with `PlayerInput` | lab (nil without players) |
| `Ecs.fields`, `Ecs.types` | `GameTypes.Find(..).AllFields`, `GameTypes.Search`, `/type`, `/types` | kiln.types | lab |
| `Types.fields`, `Types.enum` | `GameType.AllFields`, `GameType.EnumValues` | kiln.types | lab |
| `Types.new`, `Types.copy` | `GameType.Defaults`, `ReflectedValue.Bytes` | SET code, defaults from kiln.types | built |
| `Observe(event, fn)` | `GameEvents.Each(type, fn)` | kiln.types `event_each` | lab |
| `Events.post` | `GameEvents.Post(type, fields)` | kiln.types `event_post` (hash checked) | lab (posted 42, observed 42) |
| `Hooks.observe`, `Hooks.remove` | `Hooks.Mid` (Kiln.Hooks) | kiln.hooks mid hook at entry, bounded queues | lab (74 captures, 0 dropped); remove built |
| `Hooks.rule` on a pattern (0.2.0): number arguments | `Hooks.Mid` with register writes | SET's rule engine in the entry hook; registers and the caller's stack slots | host tests (fake kiln.hooks); not run in a game |
| `Hooks.rule` on a catalog target (0.2.0): fields, `block` | `Hooks.Mid` early return | guarded field copies; the documented mid-hook early return | host tests + actual server `combat_xp` leaf probe; real damage/client pending |
| `Hooks.rule` `after` (0.2.0) | a raw detour | a typed kiln.hooks raw link for `combat_xp` | server leaf: original 0 → 17, live param → 31, remove → 0; player XP/client pending |
| `Hooks.param`, `Hooks.list` (0.2.0) | - | SET code, atomics | host tests; live param also checked on the actual server leaf |
| Catalog `combat_xp`, `hit` (0.2.0) | Kiln.Combat, Kiln.Progression (their own hooks) | SET's entries; anchors checked on live memory | both uniquely scanned on server 1793791038; XP enabled there and on 1796113531 (server 27054986) after the static check and the lab probe, hit stays client-only |
| `Features()` (0.2.0) | service presence | SET's ids from Kiln's services, three Kiln ids | host tests + current headless server probe |
| `Settings.define` (0.2.0) | mod config (`Config<T>`) | SET code; sandboxed file and native SET tools page | host tests exercise real widgets → typed store → next-tick onChange, deduplication and reload revisions; clamp/save/restart lab; client drawing unchecked |
| Undo of `Res` changes when a mod stops (0.2.0) | `ReflectedResource.Restore`, overrides | write log keyed by resource and offset | host tests |
| Key names, `bindings.ini` names (0.2.0) | `KeyBindings` | SET's table | host tests; keys need a client |
| `Systems.list/enable/enabled` | `GameSystems.All/Search/SetEnabled`, `/systems`, `/system` | kiln.types runner detour; disabling restricted to two leaf systems, owner scoped | original lab; restrictions host tested |
| `Systems.profile/stats` | `GameSystems.Profile/Stats`, `/systems top` | kiln.types | lab (236 systems timed) |
| `Res.get/find/each/types` | `ReflectedResources.Get/All/FindByField`, `Assets.ListResources`, catalogs | kiln.assets `resource_list/resource_data` + reflection | lab (get, find); each/types built |
| `Res` edits | `ReflectedResource.Set/Restore`, claims, written in place since 1.0 | in-place write, page protection lifted for the bytes | built |
| `Res.text`, English names | `Texts.Get/GetPlain` (`Kiln.Content`), item/template catalogs | item/template English names; arbitrary tags need a locally generated client text catalog | catalog absent: unavailable/nil; no server-only arbitrary-text source |
| `GameOptions.machine/user/dump` | none | missing ("game options not found yet") | missing (client only) |
| `Tick.add`, `onUpdate` | `Context.Tick.Pre/Post` | Kiln Pre tick (server), UI tick (menu) | lab |
| `registerForEvent` onInit / onWorldEnter | `Mod.OnLoad`, world events | SET code, Kiln ticks | lab |
| onWorldLeave / onShutdown | world events, `OnUnload` | `KILN_WORLD_STOPPING`; onShutdown from kiln-set's `on_unload`, which kiln-core never calls (`kiln_api.h`) | onWorldLeave built; onShutdown does not run at game exit |
| onOverlayOpen/Close, `Overlay.isOpen` | `Ui` | kiln.ui frame (`menu_open`) | client |
| `reload()` | `kiln/control reload <id>` | SET code | built |
| `Keys.on/hotkey/input` | `KeyBindings.Register` | SET code (key polling, bindings.ini) | client |
| `Draw.add`, `ImGui.*` (21 functions, constants) | `Ui.Window`, `UiDraw` | kiln.ui widget table (`lua_imgui.cpp`) | client |
| `Admin.setTime` | `Time` (Kiln.Time) | kiln.time | lab (19.7 h → 12.5 h) |
| `Admin.settings`, `changeSettings` | `Settings` (Kiln.Settings) | kiln.settings; since 0.2.0-dev.32 no range for a SET mod (its own owner `kiln-set/<folder>`, its widened bound kept as its layer `kiln-set.<folder>`), only what a setting cannot store is refused; the console keeps the game's range ([set.md](../kiln/set.md#adminchangesettings-no-limits-for-a-set-mod)) | lab before dev.32 (1 → 0.75 → 1; 99999 refused, then a range refusal); dev.32: host tests |
| `Admin.teleport` | `Teleport` (Kiln.World) | kiln.world `teleport` | built (needs a player) |
| `Admin.spawn` | `Spawn` (Kiln.Spawn) | kiln.spawn | lab: refuses cleanly without a player |
| `Admin.give` | `Items.Give` (Kiln.Items) | kiln.items, by GUID, debug name or English item name | adapter host tests; needs a player for the give |
| `Admin.setLevel` | `PlayerProgression.SetLevel` | kiln.progression, queued | host tests; needs a player |
| `Admin.setFlameLevel` | `WorldProgress.SetFlameLevel`, `LimitsAt`, status | kiln.knowledge authoritative write | worldstatus lab: 61 PASS, restart 59 PASS; client fog/placement unchecked |
| `Admin.send` | typed services for individual commands | missing (unavailable error) | deferred |
| `GetMod`, `GetVersion`, `GetGameBuild`, `require`, `io`, `json`, `print`, sandbox | .NET | adapted SET code; mod-local file handles, isolated libraries and instruction/deadline limits | original lab; hardening host tested |
| Console window | SET tools Console and separate Kiln.DevTools Console | SET tools queues Lua; `kiln/control/set/*.lua` also works | queue/output host tests; file path lab; client drawing/input unchecked |
| Systems window | **Kiln: Systems** window | Kiln's window | client |
| Types browser | **Kiln: Types** window | - | client |
| Bindings, Resources, Hooks, Game Log, Status windows | Kiln.DevTools plus SET tools Bindings/Hooks | SET tools expose actual Lua bindings and observer/rule diagnostics; generic windows retain Kiln registries | host/view-model tests; client drawing/input unchecked |
| Settings editor, ImGui Debug | Kiln config UI covers its own settings; no SET settings.ini editor or ImGui Debug | not implemented | remaining difference |
| Mod Settings, Entities, Compatibility, bug report (0.2.0) | SET-specific native tools, linked from Mods and game main/pause menu | settings/onChange; feature reasons; nearest-first tick-copy inspector, 64 scalar watches and checked edits; explicit redacted current/previous log save/copy, last-session notice + debugLog | production Lua/UI/world host tests; client/clipboard unchecked; bounded flattened inspector, no fallback message box or automatic report-site launch |

## 1. What SET is
- **Loader:** `powrprof.dll` proxy (forwards all 126 exports of the system DLL). At load it runs every `.dll` in
  `shrouded_engine_tweaks/plugins/` in name order, so other mods that also ship as `powrprof.dll` keep working.
- **Overlay:** a Vulkan layer inside the same DLL, enabled for this process only (environment variables + a manifest
  in `shrouded_engine_tweaks/layer/`, rewritten at each start). Opens on a key the player picks at first start.
- **Lua:** one Lua state for all mods; each mod has its own globals (`_ENV`), the shared API is read-only. Tick
  callbacks run on the server world's tick in a hosted world (on the main thread per frame in the menu), Draw callbacks
  on the render thread. One mutex serializes Lua; the render thread only try-locks and redraws the last frame.
- **Scope:** client only, and only in a world the player hosts (single player counts). In a world someone else hosts,
  mods run at "main-menu level". There is no dedicated-server support.

## 2. Feature inventory

### Overlay windows
| Window | What it does |
|---|---|
| Console | Lua REPL run at the next tick; expressions print their value; history kept in `console_history.txt`; 2000-line output with green/yellow/red levels, Ctrl+F filter (`a,b`, `-a`), Clear, Auto-Scroll |
| Bindings | every `Keys.hotkey`/`Keys.input` a mod registered, per mod; bind by press with Ctrl/Shift/Alt; exact-modifier matching; `bindings.ini`; "Remove dead bindings" |
| Resources | all 91,812 resources of 146 types; per-type list, word filter, "Group by" any enum field (`category`, `family`), field tree with in-place edit (numbers/bools/enums), Copy GUID, Go on references, English text for text refs |
| Systems | all 861 systems; untick = the game stops running it (every world, until re-ticked); word filter; Off Only; Turn All On; `exe+RVA`; Profile (CPU ms per second per system, calls/s, server/client/both), Log Top 30 |
| Hooks | `Hooks.observe` targets: address, calls/s, per-subscriber active/handled/overflow/discards/queue high-water/lock contention, optional capture timing, last 32 faults |
| Game Log | follows `enshrouded.log` live, warnings yellow, errors red, state-machine noise filtered, 5000 lines, Ctrl+F |
| Settings | `settings.ini` editor (overlay key, fps cap, antialiasing off, async compute, console window, history); **Dump Game Options**; **Status** (what was found at startup, green/yellow/red, runtime hook refusals) |
| ImGui Debug | style editor (save/load/default style), Metrics, ID Stack Tool |
| Reload Mods | asks, then restarts every mod from `init.lua` in a fresh Lua state |
| Mod Settings (0.2.0) | one page per mod from `Settings.define`: checkbox, slider, number, choice and text; edits reach `onChange` at the next tick |
| Entities (0.2.0) | inspector: entities of the hosted world, their components and fields (`inspect.cpp`) |
| Compatibility (0.2.0) | every `Features()` id with compatible / available and the reason |
| Bug report (0.2.0) | collects `set.log`, the status rows and the system for a report (`report.cpp`, `docs/reporting.md`) |

Other UX: first-start **overlay key picker** (refuses keys that type text or close menus, and F10; ignores keys held
with Ctrl/Alt/Shift so another app's hotkey cannot become the overlay key; the game gets no input until a key is
picked; 5-s corner hint at every start); `(!)` in the toolbar at the worst status; frame-rate cap; antialiasing "off".

### Lua API
| Area | Functions |
|---|---|
| Ecs | `Ecs.player()`, `Ecs.get(id, "Component")` (short or full name; view re-resolves on every access), `Ecs.each(n1..n8)`, `Ecs.fields(type)`, `Ecs.types(search)`; checked writes (range, enum by name or number, whole structs from tables); wrapper structs (`{value}`, `{id}`, `{index}`) read as plain values |
| Events | `Observe("EventType", fn)` (all events of the type, after each server tick, read-only), `Events.post("EventType", {fields})` (game's own queue, checked) |
| Native hooks | `Hooks.observe{name, pattern, args, queue, fn}` (entry observation only, ≤ 8 Win64 args, typed captures incl. reflected structs ≤ 1 KiB, bounded queues, delivery next tick), `Hooks.remove(id)`; 0.2.0: `Hooks.rule{name, target or pattern+builds+args, params, when, set, block, after}` (≤ 8 conditions, changes and params, 64 ids, 15 rules per function), `Hooks.param(id, name, value)`, `Hooks.list(id, ids)` |
| Settings, Features (0.2.0) | `Settings.define{{key, type, default, label, min, max, values}, onChange = fn}` (bool, number, int, choice, text; `mods\<mod>\settings.json`), `Features()` (`{id = {compatible, available, reason, label}}`) |
| Res | `Res.get(guid [, type])`, `Res.each(type)`, `Res.find(type, name)` (debugName, name or English name), `Res.text(guid)`, `Res.types(search)`; checked in-place edits (numbers, bools, enums, references as GUID strings) |
| GameOptions | `GameOptions.machine()`, `GameOptions.user()` (live client options; changes apply like the menu, not saved), `GameOptions.dump([prefix])` (with defaults) |
| Systems | `Systems.list([search])`, `enable(name, on)`, `enabled(name)`, `profile(on)`, `stats()` |
| Types | `Types.fields(name)`, `Types.enum(name)`, `Types.new(name [, values])` (from the game's default value), `Types.copy(view)` |
| Tick/lifecycle | `Tick.add(fn(dt))`, `registerForEvent(onInit, onUpdate, onDraw, onOverlayOpen, onOverlayClose, onWorldEnter, onWorldLeave, onShutdown)`, `reload()` |
| Keys | `Keys.on(key, fn)`, `Keys.hotkey(id, label, fn)`, `Keys.input(id, label, fn(down))` (aliases `registerHotkey`, `registerInput`) |
| Draw/ImGui | `Draw.add(fn)`, `Overlay.isOpen()`, `ImGui.Begin/End/BeginChild/EndChild/CollapsingHeader/SetNextWindowPos/Size/Text/TextColored/Separator/SameLine/Spacing/Button/Checkbox/SliderFloat/SliderInt/InputFloat/InputInt/InputText/IsItemHovered/SetTooltip`, `ImGuiCond`, `ImGuiWindowFlags` |
| Admin | `Admin.setTime(h)`, `teleport(x,y,z[,exact])`, `setLevel(n)`, `setFlameLevel(n)`, `spawn(template[,count[,level]])`, `give(item[,count[,level[,rarity]]])`, `settings()`, `changeSettings{...}`, `send(command, fields)` (hosted-world reflected input/actions, **not remote RPC**; see dev.28 correction below) |
| Mods/files | `GetMod(name)`, `GetVersion()`, `GetGameBuild()`, `require(name)` (mod folder, cycle-checked), `io.open`/`io.lines` (own folder only), `json.encode/decode`, `print`; sandbox: no `debug`, `os.execute`, `loadfile`, bytecode refused; `mod.json` `{requires, builds}` |

## 3. How SET finds game internals (and whether it holds on the current builds)
Checked offline with scratch scripts over the current exes (read-only).

| Internal | SET's technique | Server 26430253 | Client 26430625 |
|---|---|---|---|
| **Type registry** | A static table of `TypeMetadata*` in `.rdata`, found without code patterns: the descriptors of `"BlobString"` and `"uint32"` sit next to each other at the table start; the qword pointing at the start begins `{TypeMetadata** types, u64 count}`. Descriptor 0x90 B: name, impact name, qualified name (ptr+len at 0x00/0x10/0x20), base/inner type 0x38, size 0x40, align 0x44, field count 0x48, kind 0x4C, flags 0x4D, FNV-1a hash 0x50, fields 0x58 (stride 0x30: name, type 0x10, offset 0x18), enum values 0x60 (stride 0x28: name, value 0x10), variants 0x68, default value bytes 0x70, attributes 0x80 | 11,184 types | 12,658 types |
| ECS component / event lists | `{"ecs.component", list, 687}` and `{"ecs.event", list}` beside the table header | 687 / 132 | 687 / 132 |
| **System list** | `.rdata` descriptors `{char* name, u64 len, fn}`: name in `.rdata`, NUL after it, lower_snake_case, fn in `.text` | 652 systems | 861 systems |
| **System runner** | one function runs every program slice `(world, job, index, slot)`; the update is `*(*(job+0x10)+0x28)`; that fn identifies the system. Pattern `48 89 5C 24 08 48 89 74 24 10 48 89 7C 24 18 4C 89 64 24 20 55 41 56 41 57 48 8D AC 24 70 F8 FF FF 48 81 EC 90` | 1 match | 1 match |
| World tick | `40 55 53 56 41 55 48 8D AC 24 F8 FF` (Kiln's `SimStep`, already hooked by the core) | 1 match | 1 match |
| Components | entity map `world+0x148`, component map `*world+0x88`, archetype `rec+0x18`, offsets/strides at `arch+0x84`/`+0xa84` | Kiln's kiln.world already does this through `GetComponent` | same |
| Events | the event map and streams from a function that loads both: `4C 8B FB 0F 86 ?? ?? ?? ?? 48 8B 45 40 4C 8D B7 {map:d32} 49 8D BD {streams-0x28:d32}`; streams stride 0x48, 0x800-byte pages; posting appends `{u32 hash, u16 0, u8 size, u8 0}` + payload to poster 0 after checking the hash is known | 1 match | 1 match |
| Admin commands | detours the `admin_player` system (pattern `48 89 4C 24 08 55 41 54 48 8D AC 24 18 E9 FF FF B8 E8 17 00 00`) and writes queued commands into the host's command component right before it runs, bumping the version counter; `inventory_actions` the same way for give | 1 match | 1 match |
| Resources | KFC4 index read from disk; the resident resource block at fixed `0x20000000000`; writes lift page protection for their own bytes only, then restore it | kiln.assets uses the game's own resource service slots | same |
| Game options | app pointer `+0x128` → options; machine `+0x9c0`; 16 user slots found from the slot getter (slot stride moves between builds: 0x308 → 0x310) | n/a (client) | options-update pattern: 1 match |
| English names | the localization table, located through the KFC content map; text ids = FNV-1a of the 16 GUID bytes | | |

Everything except the two table scans uses code patterns that match exactly once. SET matches them against the exe
**file on disk with relocations applied**, so another mod's detour cannot hide a target (falls back to live `.text`).

## 4. Gap table: SET against Kiln
Current implementation state. The API table above distinguishes historical lab observations, host tests and client
checks. A wired API or a tested view-model does not prove a window rendered or accepted input.

| SET feature | Kiln equivalent | State |
|---|---|---|
| Component access, type/field/enum/default enumeration | `Reflected.Component/All`, `GameTypes`, `GameType.Defaults`, checked `ReflectedValue` setter | implemented; host tests and historical server checks |
| Resources and field edits | `ReflectedResources.Get/All/FindByField`, `Assets.Reflect`, `ReflectedResource.Set/Restore`, `Overrides` | implemented; since 1.0 written in place as SET does, under or over the data rules and with the original kept; C# unit tests and native host tests |
| Item/template English names | item/template catalogs, `Items.Lookup` | implemented in kiln-set |
| Arbitrary English loca tags | `Texts.Get/GetPlain`, SET `Res.text` | partial: needs the locally generated client catalog; absent catalog is unavailable |
| Systems and profiling | `GameSystems.All/SetEnabled/Profile/Stats` | implemented; only two leaf systems may be disabled; owner cleanup |
| Events by type name | `GameEvents.Each/Post` | implemented; stream availability still matters; the assembled dev.20 probe superseded WP15's 2 stream failures |
| Hooks, tick and lifecycle | `Kiln.Hooks`, `Context.Tick`, world events | implemented |
| Rules (0.2.0): arguments, fields, block, after; catalog; params and lists | `Kiln.Hooks` mid and raw links | host tests + actual server XP leaf probe; XP additionally enabled on 1793791038 and 1796113531, hit client-only; real-player behavior pending |
| `Features()`, `Settings.define`, undo of `Res` changes (0.2.0) | services, mod config, overrides | host tests; features/settings also checked across headless lab restart |
| Mod Settings, Entities, Compatibility windows, bug report (0.2.0) | native SET tools | implemented with documented inspector/reporting bounds; real client unchecked |
| Keys and draw | `KeyBindings`, `Ui.Window`, `UiDraw` | implemented; client checks pending |
| Bindings, Resources, Hooks, Game Log, Status, Console, Systems, Types windows | `Kiln.DevTools` plus SET tools | implemented; SET tools add the private Lua-binding/capture/rule registry and Lua console; host/view-model tests, client checks pending |
| SET Settings editor, ImGui Debug | no matching window | missing; Kiln's Status window does not edit SET's settings.ini |
| GameOptions machine/user/dump | no client-options API (`Kiln.Settings` is world settings) | deferred: client object/slot offsets and behaviour need a client |
| Admin time, teleport, spawn, give, level, settings | typed Time, World, Spawn, Items, PlayerProgression and Settings APIs | wired; player operations need a joined player |
| Mother Flame level | `WorldProgress.SetFlameLevel/LimitsAt`, kiln-set `Admin.setFlameLevel` | server write/restart lab checked; client fog/placement unchecked |
| Admin.send | typed services cover individual commands | missing hosted input/action-counter adapter, not a missing generic network-message API; current-build before-consumer validation remains open |
| Console files and reload | `kiln/control/set/*.lua`, `kilnctl`, mod reload | implemented |
| SET Lua mods and proxy coexistence | kiln-set, proxy chain, runtime detector | implemented subject to sandbox/system restrictions; dedicated-server support added by Kiln |

## 5. What SET does better, and what Kiln adopts
1. **Reflection from the static table.** SET enumerates every type (names, sizes, fields, base classes, enums,
   *default values*) from `.rdata` with two string anchors and no code pattern. It survives code moves and works
   before any game function ran. Kiln's readers call `TypeByHash` with a name they already know. Adopted: the new
   `kiln.types` service scans the same table (with its own sanity checks) and exposes it to every service and mod.
2. **System list from `.rdata` names** and one runner detour for enable/disable and profiling. Adopted in
   `kiln.types`; the idle path has two atomic checks. Unlike upstream, disabling is restricted to
   `stamina_depletion_sprint` and `fall_damage_infliction`, with owner-scoped unload cleanup.
3. **Checked writes:** every write is checked against the reflected type (range, enum names, fixed-size structs
   only), for components, resources, options, events and admin commands alike. Adopted for Kiln's reflected access.
4. **Clean-code scanning:** patterns are matched against the on-disk `.text` with relocations applied, so another
   mod's detour cannot hide a target. Kiln's sigdb now scans the exe file too, so Enshwick hooks no longer hide those matches.
5. **Overlay key picker:** refuses typing keys and F10, ignores modifier-held keys, blocks game input until picked.
   Kiln defaults to Insert with remap in the Keys tab; the modifier-held rule is worth copying into Kiln's remap (S).
6. **Plugins chain-load:** same idea as Kiln's `chain.ini`; SET's is zero-config (a folder). Kiln and SET use
   different proxy names (`dinput8.dll` vs `powrprof.dll`), so they never displace each other.
7. **Status rows** with green/yellow/red per capability and `[W]`/`[E]` tags in the log: Kiln has the data in
   `state/*.json`; a status page in the Kiln menu would be the equivalent (S).

### "Stability Fixes" (0.1.1): game pitfalls they reveal
- Posting an event with an **unknown type hash crashes the game's distributor**: check the hash against the world's
  event map first.
- Resource pages are **read-only after load**: lift protection for exactly the written bytes and restore it.
- Program updates must **iterate the whole slice** (Kiln already knows: "Not all entities were updated" is fatal).
- An unreadable pointer in a hook capture: disable the target, keep calling the original (never fault in a detour).
- Lua and the render thread must not block each other: the render thread only try-locks.
- Options user-slot stride moved between builds (0x308 → 0x310): never hard-code it; derive it from the getter.

## 6. Running SET's Lua mods in Kiln
Recommendation taken: build it (the loader's goal is to run every engine's mods). The cheapest faithful route was to
reuse SET's own Lua layer (MIT, notice kept) and give it a Kiln game layer. Safety hardening intentionally changes
unsafe script and system-control behavior; compatibility is subject to the restrictions in the service docs.
Risks: SET's ImGui windows and keys are untested in the game; `GameOptions` and `Admin.send` remain unavailable.
Arbitrary English localisation tags require a locally generated client text catalog, and SET's Settings editor and
ImGui Debug window are not reproduced. Built as the plugin `kiln-set` (`native/plugins/set/`, docs/kiln/set.md): a Lua 5.4 runtime with SET's API on
Kiln's services and `kiln.types`. Mods load from `<game>/shrouded_engine_tweaks/mods/<name>/init.lua`. When SET's
own runtime is detected, kiln-set steps aside; detection also conservatively refuses non-system power proxies and
checks modules loaded after startup. The API coverage table and what
remains are in docs/kiln/set.md.


## Dev.28 source-level semantics correction (server 26430253 / client 26430625 baseline)

Baseline exes S `f0d824be…`, C `5d9ef2f1…`; source: dossier chapter 13a / tooling REPORT. **[source]**, not new
binary or runtime evidence: upstream SET source/API at `b4d4b4f272253883104463e224fc6802163729b9` describes
Admin.send as a bounded reflected PlayerInput **action/counter** mechanism before `admin_player` or
`inventory_actions`. It is hosted-world-only, coalesces next-tick requests (last wins except merged settings), owns
versionData and rejects user-supplied versionData. It is **not** arbitrary remote RPC or generic session-message
serialization. The hosted before-consumer seam, authority and side effects still need current-build validation in
Kiln; typed service helpers do not establish raw send parity.

GameOptions changes are temporary/unsaved and restored when a mod stops; persistence is not a missing parity
requirement. Reflected type names and older root/slot leads above do not prove current live roots, lifetime, apply
behavior or safe thread. ImGui Debug means metrics/debug/style **windows**, not Status or the Debug logs checkbox.
These source corrections claim **no new game RVA, layout, prototype or signature**. Tooling chapter 12's debugger,
publishing and update designs have no new engine facts to import here.
