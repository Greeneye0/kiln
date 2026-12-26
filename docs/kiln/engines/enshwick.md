# Enshwick mods on Kiln (kiln-enshwick)

Kiln runs unmodified mods for **Enshwick** (MIT, [enshwick/enshwick](https://github.com/enshwick/enshwick)) through
`kiln/plugins/kiln-enshwick.dll`. That covers Rust, C, C++ and Zig DLL mods, Luau mods (`main.luau`) and TOML data
packs. You don't need Enshwick's `powrprof.dll`, and under Proton you don't need the `WINEDLLOVERRIDES=powrprof=n,b`
launch option.

The plugin does not re-implement Enshwick. It **hosts Enshwick's own loader**, `enshwick.dll`, built from Enshwick's
source at a pinned tag (`native/plugins/enshwick/tools/build-runtime.sh`, now `v1.0.0`, since 0.2.0-dev.33.33). The
plugin starts the loader the way Enshwick's stub does. So every API a mod calls (the 234-entry host table, Luau, packs,
settings, the join check) is Enshwick's own code, and a new Enshwick release is a rebuild, not a port.

**Enshwick 1.0.0 restarted its mod interface at ABI 1.0.** A DLL mod built for an alpha release does not load. Only the
mod's author can change that, by building it again for 1.0.0; a player installs the new version once there is one. The
other mods keep running. Enshwick's log, and with it `kiln.log`, names the file: `<file> skipped: built for ABI major 11,
and Enshwick 1.0.0 runs ABI 1.0: rebuild it for Enshwick 1.0.0 (E2001, see https://enshwick.com/errors/e2001/)`. The
Mods screen in the game says that the mod was made for an older Enshwick. Luau mods and data packs carry no ABI.

**A game with an older Enshwick of its own** in `mods/enshwick/` still runs that one (`"loader": "auto"`, below), and the
alphas find fewer of the game's places on today's build. Since 0.2.0-dev.33.33 `kiln.log` then has one warning, `this
game has its own Enshwick, 1.0.0-alpha.14 (mods\enshwick\enshwick.dll). It is older than the 1.0.0 Kiln brings ...`, with
what to do about it: update it, or delete that file (and Enshwick's `powrprof.dll`, if it is there) so that Kiln's runs.
Either way, DLL mods built for an alpha then need a newer version too. With `"loader": "game"` the line does not come.

## Install a mod

Put the mod where Enshwick puts it, `<game>/mods/<author.name>/`, or add it to a Kiln profile (`mods.enshwick`,
see [README.md](README.md)).

- **Profile entries.** Enshwick's loader reads only `<game>/mods/`. For each enabled entry, Kiln copies the library
  folder into `<game>/mods/<id>/` before the loader starts and puts a `.kiln-managed` marker in the copy. When the
  source changes, Kiln copies it again. When the profile no longer enables an entry, Kiln removes its copy. Ownership
  also requires a receipt in `kiln/data/enshwick-managed.json`, the original directory identity, and an unchanged
  snapshot of the copy. A marker alone never authorizes deletion. Legacy marker-only folders, replacements and
  copies with player-added/changed files are preserved as hand-installed folders. An enabled entry with an
  unavailable or unsafe source keeps its previous copy.
  Copies are built in exclusive folders under `<game>/.kiln-enshwick-staging/`, outside the loader's scan. A complete
  copy is renamed into place; refresh/removal first quarantine the old copy, with rollback if publication fails.
  Profile source trees reject symlinks/reparse points from the source root down; ancestors above it may be links.
- **Folders you installed by hand** always run, because Enshwick's loader runs every folder in `mods/`. If the profile
  manages Enshwick and `dropins` is off, `kiln.log` names such folders. To switch one off, move it out of `mods/`
  (Enshwick's own rule).
- **Play-once no-mods** and an invalid profile: the loader does not start.

## Which loader runs, and when

`kiln/config/kiln-enshwick.json` (in the profile's config folder when a profile is active):

| Key | Values | Default |
|---|---|---|
| `"loader"` | `"auto"`: the game's own `<game>/mods/enshwick/enshwick.dll` (what your mods were installed with) if it is there, otherwise the copy Kiln ships in `kiln/plugins/enshwick/enshwick.dll`; `"game"`; `"bundled"` | `"auto"` |
| `"start"` | `"early"`: before Kiln resolves its signatures and arms its hooks; `"ready"`: in `on_ready`, after Kiln's hooks | `"early"` |
| `"always"` | `true`: start the loader even with no Enshwick mod | `false` |

A file that exports neither `enshwick_start_v3` (Enshwick 1.0.0) nor `enshwick_start` (the alphas) is never loaded. With no Enshwick mod in `mods/` or the profile, the
loader does not start at all, so its hooks cost nothing.

## How it starts

Enshwick's `powrprof.dll` stub forwards the system DLL's exports, loads `mods/enshwick/enshwick.dll` on a thread
outside the loader lock, and calls:

```c
/* Enshwick 1.0.0: the export's name carries the contract's version */
void enshwick_start_v3(uint32_t missing_forwards,
                       uint32_t (*release)(void));  /* 1 held until now, 2 hold ran out, 0 nothing held */
/* the alpha releases */
void enshwick_start(uint32_t stub_abi /* 2 */, uint32_t missing_forwards, uint32_t (*release)(void));
```

On the dedicated server the stub holds the exe's entry point until the loader calls `release` (after its hooks are
armed), for at most 10 s.

kiln-enshwick makes the same call on the main thread inside Kiln's entry gate, before the game's entry point. By
default that happens in Kiln's early plugin phase (`kiln_plugin_early`), before Kiln's signature scan and hooks. With
`"start": "ready"` it happens in `on_ready`, after them:

1. **Step aside** when Enshwick's own stub runs in this process. That covers three cases: a `powrprof.dll` from the
   game folder carrying the stub's texts is loaded, the stub's claim `Local\enshwick-stub-<pid>` already exists, or a
   module exporting either start is loaded. In those cases Enshwick runs its mods itself and Kiln starts nothing.
   Since dev.22 Kiln still copies the profile's new entries into `mods/` (staged, one rename), so Enshwick's loader
   runs them, from the next start at the latest; it never refreshes or removes a copy the running loader may hold.
   `enshwick.json` lists each profile entry as `own-loader` or `not-loaded` (a warning in kiln.log)
   ([README.md](README.md#the-profiles-mods-while-the-own-loader-runs)). For up to a minute Kiln also reads the version
   that loader names in its log, for `loaderVersion` and the warning about an older one (above).
2. Otherwise **take the stub's claim**, so a stub that starts later (for example one chained by another tool) stays
   idle. That is the stub's own rule for two copies.
3. Sync the profile into `mods/` (above). When `<game>/mods` is a link or a file or cannot be opened, Kiln starts no
   Enshwick: with an Enshwick mod installed, kiln.log has an error that names the folder and the reason, without one
   only an information line.
4. Load the loader with the stub's search flags and call the start it exports on a new thread. On the
   server the main thread waits for `release`, for at most 10 s, as the stub's hold does. On the client the main thread does not wait for `release`, because the loader arms its hooks once the game window
   shows. In the early phase it waits, for at most 5 s, until the loader has logged a fresh `entries found` line.
   Lines left from a previous run do not release this wait. The wait is best effort: after a timeout, Kiln proceeds
   and the loader's scan can still race Kiln's hooks.

Enshwick's log stays `<game>/logs/enshwick_<date and time>.log`. For a minute after the start, Kiln copies its key lines into
`kiln/logs/kiln.log` as `[enshwick:log] ...`. What a mod itself writes is in neither: Enshwick gives each mod its own file,
`<game>/logs/<mod id>_<date and time>.log`. `kiln/state/enshwick.json` holds the plugin's status, the loader path and
version (`loaderVersion`: of the loader Kiln ships from its tag file, of the game's own from its log), the `release`
answer and one line per mod folder (form, origin, action).

The version of the loader Kiln ships is the first line of `kiln/plugins/enshwick/enshwick.tag` (the tag, then the
commit, written by `build-runtime.sh`). Before 0.2.0-dev.32.18 this file was `enshwick-version.txt`. A G-Portal
server's FTP refused that one file, most likely because of its name, so it was renamed. Kiln still reads the old name
when there is no `enshwick.tag` (an older bundle or a hand upload). Kiln's updaters (the launcher, also for rented
servers, and Kiln Admin) remove the old file, as they do any file a new version no longer has. A server unzipped by hand
keeps it, which does no harm. Without either file the loader still runs; only its version is missing from the log.

A `powrprof.dll` of another tool (SET, Shared XP, Creative Mode's server build, Ember) keeps running. Kiln never takes
or moves that name. If the Enshwick stub is there but did not load (Proton without the override), Kiln logs that and
runs Enshwick itself.

## Settings, worlds and servers

All of these work exactly as under Enshwick, because they are Enshwick's code:

- per-world settings `<save>-mod-settings/<id>/settings.toml`, written from each mod's defaults at world load;
- the Mods screen's Settings button and `enshwick config <mod> <key> <value>` on the server console;
- `require_enshwick`, `recipes.toml`;
- the join check: a server records `<save>-mod-data/enshwick/mods.lock` with each DLL's SHA-256, and a player with a
  different version of a join-check mod does not join;
- `enshwick.toml` in the game folder (log levels, release check).

## Hooks next to Kiln

Enshwick finds game code by byte patterns in the live code. Kiln matches its patterns against the exe file's code and
hooks the live address ([../sigport.md](../sigport.md#which-bytes-the-core-matches-the-exe-file-not-the-live-code)).
Each arms its own inline hooks: Enshwick a 5-byte `jmp` to a relay, Kiln safetyhook detours. Each decoder moves a
prologue that already begins with the other's jump into its trampoline, so on a function both hook, both chains run,
in the order they were armed. Matching was the weak spot: a pattern that covers a prologue the other side has already
hooked no longer matches the live code. Kiln has matched on the file since 2026-11-07, so it is now only Enshwick's
weak spot up to alpha.13. Measured on a lab server with alpha.13 (Steam build 26430253):

| Start | Enshwick entries found | Kiln symbols / features |
|---|---|---|
| Enshwick alone (its own stub, Kiln off) | 580 of 580 | - |
| Kiln first (`"start": "ready"`) | 528 of 580: content off; chat, daytime, events, game events, saves, textures partly or wholly off | 432 / 139, all |
| Enshwick first (`"start": "early"`, the default; also Enshwick's own stub next to Kiln), Kiln before 2026-11-07 (live scan) | 580 of 580 | 426 / 133: off are `chat.send`, `chat.receive`, `gameplay.discard`, `gameplay.intercept`, `quests.client_input`, `time.sync_probe` |
| Enshwick first, Kiln matching on the exe file | 580 of 580 (28 hook targets armed) | 432 / all. kiln.log names the 11 symbols whose live code Enshwick changed (`sigdb: symbol ... live bytes differ ... (jmp to enshwick.dll+...)`) |

The default, `"early"`, keeps both whole: Enshwick finds all its entries, and Kiln resolves every symbol from the
file. Kiln's hooks on the functions Enshwick hooked (chat lines, inventory transfers and discards, knowledge input,
the server-info send, the resource service) chain behind Enshwick's. In the lab, Kiln's settings and assets hooks ran on
functions Enshwick had hooked first, and Enshwick's content feature served its data pack through the same resource
functions. The same holds when Enshwick's own stub runs
next to Kiln. `"start": "ready"` (Kiln first) still costs Enshwick the entries listed above, because Enshwick scans
the live code.

**Since alpha.14** two things changed. Both are read from Enshwick's source (`crates/internal/loader/src/shipped.rs`,
`patch.rs`, `start/game.rs`), and the table above still shows alpha.13.

- Enshwick searches the exe file's code, relocated to where the game runs, as Kiln does. Another program's hooks no
  longer hide its entries. The `528 of 580` row should no longer apply. If the file does not read as the code in
  memory, Enshwick falls back to the live code and logs `the executable on disk does not read as the code in memory`.
- Enshwick writes no hook over a function whose bytes differ from the file. Up to alpha.13 it chained behind such a
  hook. Now it turns off what needs that hook (`its hook on ... could not be armed: taken by <dll>`). Its log, its
  Mods screen and the chat line a joining player reads name the DLL the jump leads into. So on every function Kiln
  hooked first, Enshwick's part is off, and that line can name a Kiln DLL.

Kiln is first with `"start": "ready"`. It is also first on the client with either setting, because Enshwick arms its
client hooks only when the game window shows, after Kiln's. On the server with `"start": "early"` Enshwick arms first,
as before, and Kiln's hooks chain behind it. The check runs once, when Enshwick arms. Watch Enshwick's log for
`taken by` after moving to a new release.

**With 1.0.0** (lab server, `"start": "early"`, Steam build 27410843): Enshwick finds all 609 entries, arms 21 hook
targets and logs no `taken by`. Kiln names six functions Enshwick hooked first (the three resource lookups, the chat
log, gameplay event delivery and the server-info send) and chains over them.

| Other overlap | What happens |
|---|---|
| An Enshwick **code patch** (`patch_code`, bytes compared before writing) on bytes Kiln already hooked | Enshwick skips the patch and turns the owning mod (or the loader feature) off, with the address in its log. Watch for `code patch of ... skipped`. |
| Enshwick's code watch | It compares the game's code to the file on disk. Kiln's hooks show up as `another program changed game code ... before Enshwick started`. That is a report, not an error. |
| Server console | Enshwick reads the server's stdin. Kiln doesn't (Kiln's console is `kilnctl`), so they don't collide. |
| Server browser | Enshwick appends `[mods: N]` to the Steam server name and sets the `enshwick*` rules. Kiln advertises its modpack in handshake properties. They don't collide. |
| Main menu "Mods" button, Enshwick's own UI and net channel | Enshwick's own; Kiln's UI and network services don't use the same widgets or message ids. |
| **Pacing sites** (event loop wait, server loop wait, task workers; `kiln.pacing`) | Kiln puts a hook in a site when its first handler registers (the first server step) or, for worker caps, at boot from `kiln-pacing.json`. With the default `"start": "early"` Enshwick's hook is already there and Kiln's goes over it: both run (lab: with Enshwick's optimizer mod sleeping through the short waits the loop made about 500 waits a second instead of 150,000, its own log kept counting `exact waits 140/s`, and a Kiln mod's handlers saw every wait and changed the server wait). A site Kiln hooked **first** (`"start": "ready"` with a worker cap in `kiln-pacing.json`) is a site Enshwick no longer finds: its pacing feature reports those places missing and its mods get "not found". Nothing crashes. |
| Gameplay rules on one system (both change building cost, loot, rates) | Both apply. Kiln's conflict registry (universal-loader 3.6) is planned to name such pairs. |
| **Resource lookups** (`assets.resourceByKey`, `resourceData`, `resourceKeyOf`) | Both hook them, and each numbers the resources it adds or replaces: Kiln from `0x70000000`, Enshwick with the top bit set. Since 0.2.0-dev.33.33 Kiln answers only for numbers it gave out (and for resources a Kiln mod overrides) and passes every other one on. Before that it answered "not available" for all of Enshwick's: a server with Enshwick mods that change game data could crash while loading the world, stand still in the load, or have no recipes. |

## What Enshwick 1.0.0 changes for Kiln

Read from the source between `v1.0.0-alpha.14` and `v1.0.0` (2026-12-21):

- The loader's start is `enshwick_start_v3` and takes no stub number (since alpha.15). kiln-enshwick calls it, and
  still calls `enshwick_start` for an alpha in the game's own `mods/enshwick/`.
- The mod interface restarts at ABI 1.0. DLL mods built for alphas are refused until their authors build them again. The
  host table has 234 entries (alpha.14: 199): 59 names are new and 24 are gone.
- It finds all 609 of the game's places on the server build of 2026-12-24 (Steam build 27410843). alpha.14 finds 524
  and leaves 56 out, with the features that need them.
- Its log file is `logs/enshwick_<date and time>.log`.
- It needs Rust 1.100.1 to build. `build-runtime.sh` uses the compiler the tag's own `rust-toolchain.toml` names.

## What labs showed (since 0.2.0-dev.33.33)

Dedicated lab servers (Steam build 27410843, Wine 9.0) with example mods from Enshwick's source in `mods/`:

| Mods | Seen |
|---|---|
| data packs `you.material-stacks`, `you.recipe-cost-and-time`, `you.storage-slots` | the server starts and stays up. Through `kiln.content`: the five materials stack to 999, three recipes take half the time and less material. Enshwick logs the new slot counts of five storage boxes. |
| Luau mods `you.welcome`, `you.trail`, `you.shrine` | the server starts and stays up. Kiln counts one more quest and skill node (trail) and one more item and recipe (shrine). When a lab bot joins, `you.welcome` records the visit in its world store. |
| all six together | as above |
| all six and two DLL mods: Enshwick's `hello-c`, built for 1.0.0 and for alpha.14 | the server starts and stays up. Enshwick initialises the one built for 1.0.0 (it only writes a line to its own log). It skips the one built for alpha.14, and `kiln.log` has the line with the reason (E2001). |

A lab bot is not a game client. No lab has seen a player with a game client, so not what the mods show a player
either, and no lab has run a DLL mod that changes the game.

## Coverage

The rows below were written for alpha.14 (199 host-table entries, ABI 11.19), and the entry names in them are
alpha.14's; 1.0.0 renamed or replaced 24 of them and has 234 (see above). Every item is **hosted**: the call goes to
Enshwick's own loader inside Kiln, so coverage is complete by construction.

The "Kiln C#" column names Kiln's own API for the same capability, for Kiln mod authors. **Tested** means:

- **host**: the plugin's Wine host test starts the real loader under Kiln;
- **lab**: an Enshwick mod ran on a dedicated lab server under Kiln;
- **client**: needs the manual client test.

The lab marks are from alpha.13 and earlier; what 1.0.0 was seen doing is under "What labs showed". Nothing alpha.14 or
1.0.0 added (commands, `add_experience`, Luau `define_point`, `read_only`, `resource_served` and the rest) has a lab
mark of its own under Kiln yet.

| Enshwick area (host-table entries) | Kiln implementation | Kiln C# equivalent | Status / tested |
|---|---|---|---|
| Loading: DLL mods (`enshwick_mod_abi/_query/_init/_ready`), resolve, duplicates, `mods.toml` | hosted (kiln-enshwick) | Kiln mod loader (`kiln.mod.json`, dependencies) | hosted; host + lab (2 DLL mods from enshwick/mods) |
| Luau mods (`main.luau`, sandbox, 37 namespaces) | hosted | C# mods | hosted; lab |
| Data packs (`pack.toml`, items, recipes, workshops, loot, rewards, sounds, texts) | hosted | `Kiln.Blocks` (typed blocks, JSON) | hosted; lab |
| Settings (`config_schema`, `config_check`, `settings`): per-world `settings.toml` | hosted | `Config.RegisterWorld<T>()` / `Mod.WorldConfig<T>()` (per-world config) | hosted; lab (files written), client (Settings button) |
| Join check (`join_missing`, `hosting`, `mods.lock`) | hosted | `Kiln.Network` mod-set check | hosted; lab (`mods.lock`, server advertising), client (refusal) |
| Hooks and raw access (`hook`, `hook_at`, `patch_code`, `code_range`, `symbol`, `find_call`, `field_offset`, `constant`, `caller_frame`, `fault`) | hosted, chained with Kiln's hooks (see above) | `Kiln.Hooks` | hosted; lab |
| ECS and types (`component`, `component_write`, `system`, `types`, `type_size`, `type_hash`, `resource_read`, `resource_keys`, `rebuild_resource`, `serve_resource`; alpha.14: `read_only`, `resource_served`) | hosted | `Reflected.Component`, `GameTypes`, `ReflectedResources.Get/All/FindByField`, `Assets` | hosted; lab |
| Events and ticks (`subscribe*`, `define_event`, `send_event`, `emit`, `event_types`, `set_tick_every`, `loop_wait`, `task_workers`) | hosted | `Events`, `ModContext.Tick`, `Scheduler` | hosted; lab |
| Services and calls between mods (`publish`, `service`, `serve_call`, `call`) | hosted | `Mods.Send`, `Kiln.Network` ModCalls | hosted; host (no game needed) |
| Extension points (`define_point`, `attach_point`, `run_point`; alpha.14: Luau `points.define_point`, `[[point]]` in `pack.toml`) | hosted | **`Kiln.Points`** (new, ported from Enshwick's model) | hosted; C# unit-tested |
| World, players, entities (`world_*`, `player`, `players`, `entities`, `entity_template`, `spawn`, `destroy`, `teleport`, `server_world`, `server_wait`) | hosted | `Kiln.World`, `Kiln.Players`, `Kiln.Spawn` | hosted; lab |
| Entity and item data (`entity_data_open`, `item_data_*`) | hosted | `EntityData` (`Kiln.Saves`) for placed objects and creatures; `InstanceData` (`Kiln.Saves`, dev.26) for one item's data across moves, saves and restarts, `Persist.World` or `Session` (`Persist.Carried` not available) | hosted; Kiln's `InstanceData`: world holders on a test server, a player's inventory not run with a real player |
| Saves and state (`save_world`, `save_info`, `hold_saves`, `data_dir`, `set_saved`) | hosted | `WorldData`, `PlayerData`, `ModContext.DataDirectory` | hosted; lab |
| Items, inventory, transactions (`item_*`, `inventory_*`, `transaction_*`, `summon_*`, `local_held`) | hosted | `Kiln.Items` | hosted; client |
| Content (`declare_content`, `declare_change`, `use_content`, `content_*`, `rename_*`, `add_text`, `texts`, `icons_ready`, `workshop_recipes`, `recipe_*`, `crafting_prop`) | hosted | `Kiln.Content`, `Kiln.Blocks` | hosted; client |
| Loot and rewards | hosted | `Kiln.Content` loot, `Kiln.Quests` rewards | hosted; client |
| Stats, buffs, affixes, damage (`stat_*`, `buff*`, `apply_buff`, `remove_buff`, `affix_*`, `damage_filter`, `stats_changed`) | hosted | `Attributes`, `Kiln.Combat`, `Kiln.Abilities`; affixes: no Kiln C# API | hosted; client |
| Progress, knowledge, skills, experience, comfort (`knowledge*`, `grant/revoke_knowledge`, `skill_override`, `experience_filter`, `comfort_filter`, `quests`; alpha.14: `content` `Load::add_experience`, `vanilla::experience_values()`) | hosted | `Kiln.Skills`, `Kiln.Players` (`Progression.AddExperience`), `Kiln.Quests` (`QuestAction.Experience`); an experience value of a mod's own: `Kiln.ModValues` (kind Experience, [../services/mod-values.md](../services/mod-values.md); native `kiln.mod-values`) | hosted; client |
| Rates and game settings (`rate`, `set_rate`, `game_settings`, `set_game_settings`, `keep/forget_game_settings`) | hosted | `Kiln.Rules`, `Kiln.Settings` | hosted; lab |
| Vetoes and filters (`craft_filter`, `build_filter`, `build_rights`, `interaction_filter`, `building_zone_check_filter`, `chat_filter`) | hosted | cancelable `Events`, `Kiln.Rules` | hosted; client |
| Altars, bases, survivors (`altar*`, `base_*`, `raise_base_limit`, `request_base_limits`, `survivor_*`) | hosted | `Kiln.Build` (partial), `Villagers` (`Kiln.Creatures`), `WorldProgress.Survivors` (read), `Survivors` (recruit and assign, since 0.2.0-dev.31) and `BaseRulesBlock` (base limits, since 0.2.0-dev.31) | hosted; client |
| Daytime, weather (`time_of_day`, `set_time_of_day`, `time_speed*`, `weather_at`, `weather_fronts`, `set_weather`) | hosted | `Kiln.Time` | hosted; lab |
| Terrain, voxels (`terrain_*`, `voxel_read`) | hosted | `Kiln.Build`, `Kiln.Blocks` | hosted; client |
| Map, fog, markers (`map_*`, `fog_*`, `ui_markers`) | hosted | `Kiln.Ui` map markers | hosted; client |
| UI (`ui_frame`, `ui_widget`, `ui_dialog`, `ui_hud`, `ui_extension`, `notify`) | hosted | `Kiln.Ui` | hosted; client |
| Controls, input (`control`, `actions`, `run_action*`; alpha.14: `actions_changed`) | hosted | `Kiln.Client` input | hosted; client |
| Chat and console (`chat`, `chat_mute_*`, `run_console`, `account_*`; alpha.14: `commands`, `run_command`, `command_list`, used by `Actions::commands(name, alias)` and the `commands` module) | hosted | `Kiln.Chat` (`Commands.Register`: chat commands with permissions and `/help`), `kilnctl` commands | hosted; lab |
| Net between a mod's server and client (`net_channel`, `net_send`, `net_ready`) | hosted | `Kiln.Network` | hosted; client |
| Sound (`sound`) | hosted | `Kiln.Audio` | hosted; client |
| Pacing (`pacing`, `set_change`, `change_data`) | hosted | **`Pacing`** (`OnLoopWait`, `OnServerWait`; worker caps by `kiln-pacing.json`, not by a mod: [lifecycle.md](../modding/lifecycle.md#pacing-pacing)); `set_change`, `change_data`: none | hosted; lab (Enshwick's optimizer mod next to a Kiln mod's handlers); Kiln's own: lab |
| Status lines (`status`), mods list (`mods`, `mod_dir`, `host_version`, `game_version`, `language`, `feature`) | hosted | `Mods.All`, `StatusLines.Add/Set/All` (`Kiln.Ui`) | hosted; host |
| Logging (`log`, `log_level`) | hosted; key lines mirrored into kiln.log | `ModContext.Log` | hosted; host + lab |

Counts: 33 areas, 33 hosted. Every host-table entry is served by Enshwick's own code. On Kiln's side,
`Kiln.Points`, per-world config, reflected resources and `StatusLines` have Kiln C# APIs.
Per-item data has a Kiln C# API since dev.26, `InstanceData` ([inventory.md](../modding/inventory.md#data-on-one-item-instancedata)):
data that travels with a character (`Persist.Carried`), and two identical items swapped where Kiln did not see (they
trade their data), are its limits. Affixes have a Kiln API since dev.27 ([affixes.md](../modding/affixes.md)); what
remains there is its other kinds, its UI and the game checks. Survivor recruit and assign (`Survivors`, [survivors.md](../services/survivors.md), since 0.2.0-dev.31) and base-limit
increases (`BaseRulesBlock`, [build.md](../services/build.md#base-rules-and-base-limits-since-020-dev31), since 0.2.0-dev.31)
have Kiln APIs. Gear
`EntityData` is limited to its item entity in the current world session; use `InstanceData` for items. `Pacing` has native loop/server-wait hooks and startup worker caps on supported server builds. Its lab changed
server waits from 40 to 80 to 10 ms, then restored 40 ms; disposal left no callbacks. Both Enshwick hook orders
ran in the lab. Client wait sites have static matches only; check `Pacing.Sites` and the client checklist.
See [lifecycle.md](../modding/lifecycle.md).
The hosted evidence in this table tests Enshwick; it does not verify the C# equivalents or client rendering.

## Known differences

- Enshwick 1.0.0 logs `unofficial build` (E1011) and marks it on its Mods screen when Kiln starts it. It looks for its
  own `powrprof.dll` and `mods/enshwick/enshwick.dll` in the game's folder, each with its release signature beside it,
  and Kiln puts neither there; the loader Kiln ships is also built from source and unsigned. Mods run the same.
- With Kiln's bundled loader, `mods.lock` records `loader_sha256 = ""`. The loader hashes only
  `mods/enshwick/enshwick.dll`, and the field only feeds the lock's change list, not the join check. With
  `"loader": "game"` (or the game's copy present) it is filled as usual.
- `<game>/mods/enshwick/` is still created by the loader for its own files (`mods.toml`).

## Updating to a new Enshwick release

To move to a new release:

1. Set `TAG` and `COMMIT` in `native/plugins/enshwick/tools/build-runtime.sh` (the full commit id, resolved two ways
   that agree) and `kUpstream` in `src/plugin.cpp`, then rebuild.
2. Check that the start contract hasn't changed: the exported start in `crates/runtime/start/src/lib.rs`. Its name
   carries the contract's version (`enshwick_start_v3`), so a new contract means a new name, which goes into
   `kStartExport` in `src/logic.h`.
3. Run the host tests (with `ENSHWICK_REAL` set) and lab starts with data packs and Luau mods, not only an empty
   server: the resource handles the two share only matter once a mod changes game data.

Enshwick finds its game entries per build by patterns. It needs no file per game build, so a game update doesn't
need a Kiln change for Enshwick.

## Tests

- `c++ -std=c++20 -o logic_test native/plugins/enshwick/tests/logic_test.cpp && ./logic_test`: the decisions (folder
  names, step aside, loader choice, the loader's tag file, profile sync plan, markers, log mirroring), release/timeout
  races and the actual source-tree scanner/copier (links, failed copies, content changes).
- The same build produces `bin/enshwick-tests/enshwick-contract-test.exe`: run under Wine/Windows to check ABI
  canaries, initialization faults, receipts, marker spoofing, player additions, rollback, refresh and removal.
- `KILN_OUT=<out> native/build.sh kiln-enshwick compathost`, then `KILN_OUT=<out> python3
  native/plugins/enshwick/tests/run.py`: 22 Wine scenarios with a stand-in loader (both starts). Set `ENSHWICK_REAL=<enshwick.dll>`
  to add one that starts the real loader.
- Lab: deploy Kiln with `tools/deploy-server.sh` (it ships `kiln/plugins/enshwick/` when the runtime was built), put
  a data pack or Luau mod into `<server>/mods/`, start, and read `kiln/logs/kiln.log` and `logs/enshwick_*.log`.
