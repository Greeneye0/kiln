# sigport: carrying the symbol database across game updates

When Enshrouded updates, functions move, structs grow, and register allocation changes. A pattern in
`sigdb/symbols/*.json` that no longer matches turns a feature off, and the default policy asks on an unverified client build. Dedicated servers warn and continue. `sigport port` finds every pattern site of the old exe in the new exe, re-derives
the typed holes, regenerates patterns, and writes a candidate build record. `kilnctl update` runs it automatically,
boots a lab copy with the self tests, and marks the build verified only when everything is green.

Code: `tools/sigport/` (Python 3 + capstone, MIT). Tests: `python3 -m unittest discover -s tools/sigport/tests`.
Other mods' own byte scans (what a native mod looks game code up by at startup, and the Kiln symbols on those bytes):
`sigdb/foreign/*.json`, checked by `tests/test_foreign_scans.py` on the pinned executables
([engines/README.md](engines/README.md#mods-that-find-game-code-by-its-bytes)).
Benchmarks: `tools/sigport/bench.py`. Results: `sigdb/evidence/sigport-bench-2026-11-04.json`.

## Quick use
```sh
# port the repo's server sigdb from an exe it resolves on to a new exe (never edits sigdb/)
python3 tools/sigport/port.py --old OLD.exe --new NEW.exe                 # -> .out/sigport/server-<old8>-<new8>/
python3 tools/sigport/port.py --old enshrouded_server.exe --new enshrouded.exe --side server   # server -> client

# the same through kilnctl, plus the lab gate; --mark writes the verified record when everything is green
kilnctl port <instance> [--old OLD.exe] [--new NEW.exe] [--defs TREE/server.json] [--mark]
kilnctl gate <instance> --baseline           # once, on a verified build: the test results and capabilities the gate compares with
kilnctl update <instance>                    # steamcmd; on a new unverified build: port -> gate -> mark
kilnctl update <instance> --dry-run [--new-exe NEW.exe] [--old OLD.exe]   # rehearsal: no stop/steamcmd, no record
```

With every new client also add its sounds to the list the sound cook knows them by, and commit the file. A game sound that a later
update removes is then left out of a mod's cue, and no longer fails its cook (skipping this once is safe):
```sh
python3 tools/soundcook/soundcook.py --game <client folder> game-sounds      # -> tools/soundcook/types/game-sounds.bin
```

## Output of a port
`<out>/` holds:
| File | What |
|---|---|
| `report.txt`, `report.json` | per symbol: old/new RVA, method, confidence, each strategy's old and new pattern with notes; per constant: old/new value, delta, captures (votes), corroboration, confidence; summary (complete?, definitions unchanged?, features lost, moved-constant families) |
| `symbols.patch` | unified diff of the definition files (`a/sigdb/symbols/...`), only for strategies at or above `--min-confidence` (0.8). Empty when the definitions work as they are |
| `tree/` | the complete patched definition tree (`server.json`, `server.d/`, `client.json`, `client.d/`), input of a gate or of the next port |
| `builds/<side>/<sha256>.json` | candidate build record, `"verified": false`, with a `sigport` section (source sha, report, low-confidence and lost names) |

Exit status: 0 complete (every symbol and constant that resolved on the old exe is ported at >= `--min-confidence`,
and every [must-port name](#must-port-names) the definitions declare too), 1 incomplete, 2 bad input. `--record-to sigdb/builds` also writes the candidate record there when that sha has none.
The live sigdb is never changed: a human reviews and applies `symbols.patch`.

Edits keep the files' hand formatting: values are replaced in place (`defs.py` locates JSON value spans). For the client
(`client.json` + `client.d` overlays of `server.d`), a changed symbol that comes from a shared `server.d` file goes into
the `client.d/<x>.json` overlay (created with `"extends"` if needed), so a client port never edits server definitions.

## Which bytes the core matches: the exe file, not the live code

sigport and `sigdb_check.py` read the exe file. Since 2026-11-07 the core's resolver (`native/core/src/sigdb.cpp`)
does too, so the patterns sigport writes match the same bytes in the game:

- `init_image` maps the exe once, copy-on-write, for the life of the process. It hashes the build's sha256 over that
  view, so the file is still read only once.
- sigdb parses the view's `.text` (`native/core/src/pe_text.h`) and applies the base relocations that touch `.text` to
  its private copy, with the delta between the preferred `ImageBase` (0x140000000) and the live base. Under Wine the
  server loads at 0x6FFFFC670000. Neither the server nor the client has a fixup in `.text` today, but if one is
  added, the copy still equals the live code.
- Every pattern scans that copy. A hit at file offset `o` becomes the live address `base + text_rva + (o - text_raw)`.
  A rel32 hole's target is computed from that live address. d8/d16/d32/s32 holes are instruction bytes, which are the
  same in both copies once relocated. Scopes work the other way round: a scope symbol's live address is translated
  into the copy.
- The uniqueness rule (exactly one hit), constant votes, fixed values, features, build records and the
  verified-build policy are unchanged. They run on the same results.
- **Strategies must agree** (since 0.2.0-dev.32.15; `sigdb_check.py` has had the rule offline). A symbol resolves to
  the first strategy that matches once, but when it has more than one, every strategy that matches exactly once must
  name that same address, or the symbol is unresolved: `strategies disagree: <name> is <rva>, <name>.find[<j>] gives
  <rva>` (in kiln.log, `sigdb-report.json` and the feature's capability row), and only the features that need it turn
  off. Two strategies that each match once but name different places mean at least one of them finds the wrong code,
  and Kiln cannot tell which, so it uses neither. Judged once everything is resolved; scoped
  strategies count, probes and one-strategy symbols are not judged, mod fragments follow the same rule. Kiln's build
  overrides for a mod's symbol ([hooks.md](hooks.md#mod-shipped-symbols-coremods-that-survive-game-updates)) are a
  fallback: a symbol is judged against the strategies of the kind in use (the mod's own, or Kiln's overrides when
  none of the mod's matched), never one kind against the other, so the mod's unique answer still wins. On every
  build with a record today (clients 26430625, 27054636, 27063612, 27093864; servers 26430253, 27054986, 27094742)
  no symbol disagrees.
- **Fallback.** sigdb scans the live `.text` as before, and logs a warning, when the file can't be mapped or parsed,
  its `.text` isn't the loaded one (build timestamp, image size, RVA or size differ), or more than 1% of its bytes
  differ from the live code. Hooks (a jump out of the image, a redirected call) never decide it. Bytes that differ in
  another way are another mod's in-place patches when the file's sha256 is a verified build record: the file is then
  the game as shipped, and it is scanned. Without a verified record the file itself may be the changed one, and the
  live code is scanned. From 2026-11-07 to 0.2.0-dev.27 any difference that was no known hook form sent the whole
  scan to the live code, where that start's hooks hid functions. A client with The Worst Map Mod (four map marker
  patches made before Kiln's scan) and other loaders' hooks lost 20 symbols and 22 features that way (a player's
  report of 14 Nov 2026).
- **Speed.** Unscoped strategies (each one a scan of all of `.text`) run up front on up to 8 threads. The copy can't
  change under them, even while another engine is still writing its hooks into the live code.

What it buys: an engine that hooks first (Enshwick, EMF, ShroudForge, SET, a shroudlink core) writes a `jmp` over
the prologue of the functions it hooks. A pattern that covers such a prologue no longer matches the live code, but it
still matches the file. See [engines/README.md](engines/README.md#when-another-engine-hooks-first).

**Diagnostics.** After resolving, sigdb compares each resolved symbol's matched bytes, and the first 5 bytes at its
address, with the live code. Where they differ, someone hooked or patched that function before Kiln looked. sigdb
follows the live `jmp` (relays and trampolines too) to the module it ends in:

```
[kiln] sigdb: scanning the exe file's code (.text 0xbd3bcc bytes, 0 base relocations applied); live code differs in 147 bytes, 28 runs (hooks or patches made before this check) (0.8 ms)
[kiln] sigdb: symbol chat/ChatLogAdd matched on the file's code; its live bytes differ at rva 0x9151f0 (jmp to 0x5590240): hooked or patched by someone else
[kiln] sigdb: symbol gameplay/InventoryTransfer matched on the file's code; its live bytes differ at rva 0x19e860 (jmp to enshwick.dll+0x11ea80): hooked or patched by someone else
[kiln] sigdb: 432/432 symbols, 529/529 constants resolved in 90.3 ms
[kiln] sigdb: 11 symbols resolved on the file's code whose live bytes differ (hooked first by someone else; Kiln's hooks chain behind theirs)
```

(A lab server with Enshwick started first. A bare address means the jmp ends in a relay stub outside any module.
"bytes changed in place" means a patch, not a jmp. With no other engine, the 14 differing bytes are the proxy's entry
gate, which touches no symbol.)

Differences that are no hook get a line of their own, with the first eight places:

```
[kiln] sigdb: 4 places (4 bytes) of the live code are patched in place by another mod, not hooked: rva 0x31629d, 0x3168c9, 0xd33058, 0xd331ee. The scan reads the file's code, so they hide nothing from Kiln
```

**Boot time** (lab server, interleaved runs of the same lab with only kiln-core.dll swapped): sigdb 653–677 ms on
the live scan before, 90–93 ms after. Most of the gain comes from the parallel unscoped scans; the file check
costs 0.8 ms. Kiln's boot (`starting` to `boot complete`) went from 1241–1444 ms to 607–713 ms. Hashing is
unchanged (60–71 ms), now from the mapped view.

`sigdb-report.json` carries the same information:

- a top-level `"code"` object: `source` (`disk` or `live`), `note`, `base_relocations_applied`, `live_differs_bytes`,
  `live_differs_runs`, `live_patched_in_place` (places that are no hook) with `live_patched_in_place_at` (the first
  eight RVAs) and `live_differs_symbols`;
- per symbol, `"live": {"differs_at": "<rva>", "by": "jmp to <module>+0x..."}`;
- since 0.2.0-dev.32.37, `"definitions"`: what the core's load did with the `<side>.d` files: `side`, `parts_list`
  (whether `<side>.parts.json` was read), `loaded` (files), `ignored` (not listed and older than the list: an older
  install's), `added` (not listed but newer than the list: loaded), `missing` (listed, not there) and `left_out` (a file
  that defines a name another file defines, with the name and the file that kept it).

**One name, one file.** A release's `.d` folder comes with `<side>.parts.json` (`{"format": 1, "side": ..., "files":
[...]}`), written by `tools/sigport/sides.py parts <dir>/<side>.d` or `sides.py compose`; stage.sh, deploy-server.sh
and client.sh write it. A file that defines a symbol, constant, struct, sig, site or feature that the side file or
another `.d` file defines is left out whole at load (docs/kiln/dedicated-servers.md "Old Kiln files in kiln/sigdb"), so
a name given by two files of the repository would switch a whole file off on every install: `sides.py merged` reports
it as a FAIL, and `native/core/tests/test-sigdisk.sh` loads the deployed folders and fails on any file left out.

Mod fragments (`kiln.hooks` `LoadSymbols`) resolve the same way at runtime. Kiln's own hooks are armed by then, so a
fragment report also lists the functions Kiln hooked (`by: jmp to kiln-core.dll+...`). The hooks API's `Scan` and
`ScanHole` (`h_scan`, `h_scan_hole`) also match on the file's code and return live addresses.

Tests: `native/core/tests/test-sigdisk.sh [--server <exe>] [--client <exe>]` covers parsing, relocations (a test PE
loaded at another base, including a fixup that straddles the end of `.text`), translation and rel32 captures. With
the exes, it also hooks every resolved function in a copy and shows that a live scan loses them while the file scan
keeps them all. With `--client` the core's own choice between file and live code runs on the client exe, hooked and
patched in place, with and without a verified build record.

## Must-port names
Some names Kiln can lose only at a cost players see: without them a service falls back to something worse rather than
switching a feature off. `tools/sigport/must_port.json` lists them, each with a level. A `fail` name (the default)
that is dropped or does not resolve stops the re-port and check flow instead of carrying on. A `warn` name only gets
a clear warning line (`warning: must-port ... (warning only)`): the check passes and the port stays complete, so the
build can still be verified. The first three are kiln.build's save-region callers: `build/RetSaveRegionsWorldSave`
(fail: without it every caller gets Kiln's save boxes, [build.md](services/build.md#limits)), and
`build/RetSaveRegionsBaseZones` and `build/RetSaveRegionsBaseQuery` (warn: without them kiln.build warns at every
start, and the world save alone still gets the boxes; since 0.2.0-dev.30.9). `build/WaterSaveRecord` (warn: the
world save's water save of one record; without it the water inside Kiln's save boxes is lost at every restart, their
terrain kept, and base water keeps the game's own save, `fixBaseWaterSave` in
[build.md](services/build.md#water-since-020-dev3217); since 0.2.0-dev.32.17).
`build/VoxelSaveRecord` also warns. Without it the game keeps unchanged terrain throughout
[enlarged altar zones](services/build.md#saving-enlarged-altar-zones). The `build.voxel_save`
gate also needs `build/world.material_guids` and `build/world.material_map`. The addressless
`@build/VoxelSaveRecord.materials` probe requires each offset to agree between resource setup
and its save or load wrapper. Recheck the column height and control bit count in
`build.block_provenance` when porting the reader. See [terrain compaction](../re/build.md#16-compacting-the-terrain-saved-for-enlarged-altar-zones-3238).
`build.voxel_store_dynamic` (feature, both sides, `warn`) resolves the 8 symbols and scoped field
captures behind dynamic uncapped Solid `VoxelStore` expansion (since 0.2.0-dev.33.10). Without it
Kiln falls back cleanly to vanilla's fixed 38 MiB arena and 32,768-chunk map, so oversized worlds
can drop blocks or smear client textures ([dynamic VoxelStore expansion](../re/build.md#18-dynamic-uncapped-solid-voxelstore-expansion-and-client-mip-smearing-3310)).
`build.fog_job_overflow` (feature, both sides, `warn`) resolves the fog job queue's push, update and teardown and its
layout (since 0.2.0-dev.33.12). Without it kiln.build warns at start and the game's 16-slot fog job queue drops the
Shroud removal jobs past the 16th, so with more than 16 Flame Altar bases the Shroud stays over some of them
([the fog job queue](../re/build.md#19-the-fog-voxelworlds-16-slot-job-queue-and-the-shroud-over-flame-altar-bases-past-the-16th-3312)).

| Where | What fails (a `fail` name) | A `warn` name |
|---|---|---|
| `port.py` | a listed name the input definitions declare that does not resolve on the new exe, or only below `--min-confidence` (also when the old exe did not resolve it): the port is incomplete (exit 1, so `kilnctl update` does not mark the build). `report.json` has `summary.must_port` (`checked`, `not_declared`, `failed`, `warned`), `report.txt` a `must-port` line, the candidate record `sigport.must_port`, and stderr each failure, also with `--quiet`. A listed name the input definitions do not declare (an older Kiln's) is only listed under `not_declared` | under `warned`, a `warning: must-port` line in `report.txt` and on stderr (also with `--quiet`), the candidate record's `sigport.must_port_warn`; the port stays complete. kilnctl prints it and puts it in `NEXT.txt`, and can still mark the build |
| `build_record.py check` | sigdb no longer declares a listed name of the side, or the side's newest build record does not resolve it (its level is `unresolved`, or it is not in the record): a `must-port` line with the reason and exit 1. A refresh that drops the name from sigdb and the record together still fails here | a `warning: must-port` line under the side's `ok` line, exit 0 |
| `must_port.py check [server] [client]` | the same check for the listed names alone | the same |
| `sigdb_check.py` | a listed name the definitions declare that the exe does not resolve gets a `FAIL  must-port` line (the check fails, exit 1, as for any unresolved name; a listed feature that is off fails it too). A mod's own fragment declares none of Kiln's names and is not affected | a `WARN  must-port` line; nothing more fails (an unresolved symbol still fails `sigdb_check.py`, as every unresolved name does) |

Each line names the name and what Kiln falls back to without it. Add a name with an entry at the end of `names`:

```json
{ "name": "build/RetSaveRegionsWorldSave", "section": "symbols", "sides": ["server", "client"], "level": "fail",
  "why": "kiln.build: ... what Kiln falls back to without it" }
```

`section` is `symbols` (the default), `constants` or `features`; `sides` defaults to both; `level` is `fail` (the
default) or `warn`. `load()` refuses an entry without `why`, with an unknown section, side or level, or listed twice
(exit 2 in each tool). Tests:
`tools/sigport/tests/test_must_port.py` (a fixture sigdb with a listed name dropped, one that does not resolve, ports
that lose one, warn-level names in each tool, and the repository's own records).

## Functions reached by one call

A mod wraps one call of the game by its name (gameFunctions `calls`,
[Wrap one call of a function](services/hooks.md#wrap-one-call-of-a-function)). A function that only one call reaches
got no such name, because a hook or a wrapper on the whole function does the same. `tools/sigport/one_call.json` lists
those functions for each side. A game update can add a second caller, so both tools of an update count them on the new
exe: `sigdb_check.py` prints `ok  one-call <id>` or `FAIL  one-call <id>` (exit 1), and `port.py` puts each failure in
`report.txt` and on stderr without marking the port incomplete. For a red line, name the old call and take the function
off the list. Tests: `tools/sigport/tests/test_one_call.py`.

## Holds
Since 0.2.0-dev.32.6 a build record (`sigdb/builds/<side>/<sha256>.json`) may say what Kiln keeps **off** on that exe
although its names resolve: a half-ported write, a write that depends on a layout nobody re-measured, a read that picks
a write path. The core enforces it; no per-feature code guard is needed.

```json
"holds": [
  {"feature": "tools.build_area", "reason": "the game changed how terraforming tools apply; Kiln has not re-checked it"},
  {"capability": "ai.target", "reason": "the game changed enemy aggro; mods cannot set targets until Kiln re-checks it"}
]
```

- Each entry names exactly one of `feature` (a sigdb feature of that side, `sig/<symbol>` included) or `capability` (a
  kiln.caps row that is no sigdb feature: a service's own row, a managed row), and a `reason` players read. Sorted by
  name, each name once, right after `note`. Absent or empty: nothing held.
- The core reads it at boot under every policy (verified-only and `any`, verified record or not) and never lifts it
  (`kiln.json "preview"` does not). A hold only turns things off:
  - a feature hold: `sigdb::feature()` and `KilnApi.feature()` say off whatever the names resolved to, the feature is
    in the unavailable list, and `sigdb-report.json` keeps the resolve under `features` and the hold under `held`
    (so `build_record.py collect` still compares what resolved);
  - both kinds join the gate's held rows (native/core/src/gates.h): the kiln.caps row is `unavailable`, reason
    `policy`, text `game test pending: <reason> (held on this game build)`, over whatever a service reports;
    `kiln_caps_held()` and `Capability.IsHeld` are true, so a service that follows the gate contract (check it before
    installing a slice's hooks) keeps its hooks out. A capability hold switches off only what reads the row: a service
    that decides from its own checks alone needs that one check added;
  - kiln.log: one `hold: <kind> <name> is off on this game build: <reason>` line per hold, and those features are left
    out of the `feature ... unavailable on this build` lines.
- Where the list is not as written the core takes the safe side and warns (a line naming the entry's index): an entry
  without a reason holds with a default one, a bare string is a feature, an entry with both keys holds both. A feature
  name the definitions do not have is ignored with a warning; a capability hold that names a sigdb feature holds the
  feature. An unreadable record, or one for another exe or side, holds nothing (a warning).
- **Older cores** (0.2.0-dev.32.5 and before) read only `verified` and `note`: they accept a record with `holds` and
  apply none of them. Records ship in the same runtime as the core; only a newer sigdb copied by hand into an older
  install meets that. **Older `build_record.py`** rebuilds a record on `--refresh` and drops the key: refresh a record
  that has holds with this version only.

```sh
python3 tools/sigport/build_record.py server <exe> --refresh --hold feature:tools.build_area="why" \
    --hold capability:ai.target="why"          # a bare NAME=REASON is a feature; repeat --hold
python3 tools/sigport/build_record.py server <exe> --refresh --unhold capability:ai.target
python3 tools/sigport/build_record.py check                 # validates the holds of every record
```

### Session holds (since 0.2.0-dev.32.15)
The core holds a feature for the rest of a session when kiln.hooks refuses an entry detour on a symbol it needs because
the symbol is not where a function starts by the exe's exception table ([services/hooks.md](services/hooks.md#entry-detours-land-where-a-function-starts-since-020-dev3215)):
the features of the refused link's own definitions that list a symbol at that address, and `sig/<symbol>`. Kiln's
definitions when the link is Kiln's own (the core or one of Kiln's services), the fragments the mod loaded when it is
a mod's; a mod's link never holds Kiln's features. A session hold reads like a record hold (`sigdb::feature()`, `KilnApi.feature()` and
`Capabilities.Is` say off, the row is `unavailable` for `policy` with `game test pending: <reason> (held on this game
build)`, `Capability.IsHeld` is true), with one kiln.log line `hold: feature <name> is off for this session:
<reason>`. It never turns anything on, the record's holds stay as they are, and it lasts until the process ends (a
mod fragment that is loaded again starts without them, and the next refused hook holds them again). On the builds above no entry detour Kiln makes is refused.

`--hold` and `--unhold` work on `--refresh` (`--hold` also on a new record); a refresh keeps the holds as they are and
warns about one that no longer fits; a plain write over a record with holds is refused. `check` refuses, on every record
of a side (the core applies the holds of whichever record matches the running exe): a list that is not one, an entry
with neither or both keys, an unknown key, no reason, a name held twice, a feature that is no feature of the side, a
capability that is no capability name, is a sigdb feature of the side (hold it as `feature:`), or is named nowhere in
Kiln's code outside tests (`"<name>"`) or docs (`` `<name>` ``), which is how a misspelt row is caught.

## Measured-build qualification
Since 0.2.0-dev.32.6 a feature whose code Kiln qualifies build by build (matching signatures alone are not enough: a
security check, a write whose rules were read off one exe) names those builds in its definition, with the values its
constants were measured at on each:

```json
"qualification": {"side": "server", "level": "static", "builds": [
  {"exe_sha256": "<hex>", "steam_build": 27054986, "constants": {"ui/entity_check.player": 3992, "...": 0}}]}
```

The core's `sigdb::qualified(feature)` is true only on one of those exes and only when each of that entry's constants
resolved to exactly its value (decimal; another build's value refuses); a missing or malformed qualification qualifies
nothing (never a load error). A service outside kiln-core asks `KilnApi.feature("qualified/<feature>")`: the feature on,
not held and qualified (an older core knows no such name and answers off). A new game build is one more entry, measured
and checked by the feature's own `*_sigdb_test.py` against that exe; nothing is compiled in. The older one-build form
(`"exe_sha256"` without values) still qualifies its exe.

## Qualified on this build

During a game update, run `python3 -I tools/sigport/build_record.py check`. For each side it compares the
newest verified build with **all** earlier verified builds. It reports the last build to qualify each missing
name, even if several updates have passed. A newer unverified port cannot hide a gap on the build players use.
The combined check prints these warnings too. Some services deliberately stay off until their behavior has been
measured again. Check the evidence for each omission before using `qualify`. A symbol match alone cannot supply it.

Since 0.2.0-dev.32.15 a build record may say what Kiln **qualified** on that exe beyond its names resolving: a layout
read off it, frame descriptions checked in a lab, a pairing with a peer build. It is the other half of the holds: a hold
keeps something off where it resolves; a qualification is the per-build "yes" a service needs before it turns something
on. Before, seven services kept their own list of exe hashes or link stamps in code; they are now these entries, so a
new game build needs record entries for them and no code change:

| Name | Service | What the entry says | Before 0.2.0-dev.32.15 |
|---|---|---|---|
| `build.filtered_terrain` | kiln.tools terrain carve | the carve kernel, dispatch and building removal were read on this exe | `terrain_carve.cpp` exact_build |
| `tools.presentation` | kiln.tools presentation hooks | the hooked functions (a server: the material lookup only) were read on this exe | `presentation.cpp` hash compares |
| `items.tool_wear_debit` | kiln.toolwear | the debit's producer frames hold on this exe | `wear.h` kApproved |
| `npcspeech.close` | kiln.npcspeech | the close path was measured on this exe | `npcspeech.cpp` kCloseMeasuredClient |
| `markers.map_pair` | kiln.markers | with `"<client exe sha256>/<catalog sha256>"` values: the client builds and icon catalog this exe pairs with for the native map (a client: itself) | `markers/catalog.cpp` kPairs |
| `set.game_build`, `set.combat_xp`, `set.hit` | kiln-set | Features().game_build, and the catalog targets checked on this exe | `set/src/game.h` kTestedBuilds, `contracts.cpp` link stamps |
| `dllmod.binding` | kiln-dllmod | with the binding's name (`"26430625"`): which compiled binding holds on this exe | `dllmod/src/package.h` exe SHA |

A sigdb feature whose definition is qualified on the dedicated server builds and used by the client unchanged (a hosted
world's code) takes each client build's qualification from that build's record instead: `items.gear.perks`
(`server.d/perk-slots.json`, since 0.2.0-dev.33.4 on every client record; without it a hosted world refuses
`Items.SetPerk`). A new client record needs that entry, after `native/services/items/tests/perk_slots_sigdb_test.py`
passes on the exe and its row is added there; `tools/sigport/tests/test_hosted_perks.py` fails without it.

```json
"qualified": {
  "items.tool_wear_debit": {"level": "lab", "date": "2026-12-01", "evidence": "lab dev32-gurp-wear: toolwear-test 12 PASS 0 FAIL"},
  "markers.map_pair": {"level": "static", "date": "2026-12-03", "evidence": "...",
                       "with": ["9dc2f50d…/a9d93909…", "20f1d447…/a9d93909…"]}
}
```

- An object keyed by name (`[A-Za-z0-9._-]`, at most 96 bytes, never a `/`), each entry `level` (`static`, `lab` or
  `seen`, as for names: `sigdb/builds/README.md`), `date`, a one-line `evidence`, and optionally `with`: the values it
  holds with (1 to 256 bytes of `A-Z a-z 0-9 . _ - : /`). Sorted by name, right after `holds` (or `note`). Absent: none.
- The core reads it at boot under every policy, verified record or not (like the holds; a service that also needs a
  verified build asks for that itself), and answers through `KilnApi.feature`:
  - `"qualified/<name>"`: for a sigdb feature, on, not held, and qualified here (this record, or its definition's
    measured-build qualification above; where the definition lists this exe, the values it measured still have to
    hold, whatever the record says); for a name that is no feature (a service's own), the record lists it;
  - `"qualified/<name>/<value>"`: the same, and `<value>` is exactly one of the entry's `with` values (a definition's
    qualification has none).
  The record never turns anything on by itself: the service still checks its own symbols, bytes and policy, and a hold
  still wins. `sigdb-report.json` lists the entries under `qualified`; kiln.log has one `build record: qualified on
  this game build: ...` line.
- Fail closed, the safe side as for holds: an entry with a bad name, level or `with`, or a name given twice, qualifies
  nothing (a kiln.log warning naming it; the others still count); a `qualified` that is not an object or is given
  twice, or a record that is unreadable or for another exe or side, qualifies nothing (a warning). No record: nothing
  qualified, so on a game build Kiln has not seen every one of these services stays off with its reason ("this build's
  record does not qualify ...").
- **Older cores** (0.2.0-dev.32.15 and before) do not read the key and answer `qualified/<name>` off for a name that is
  no feature; their services still carry their own lists. A record and its core ship together.

```sh
python3 tools/sigport/build_record.py qualify server <sha256> items.tool_wear_debit --level lab --date 2026-12-03 \
    --evidence "lab dev32-gu2709-wear: toolwear-test 12 PASS 0 FAIL"
python3 tools/sigport/build_record.py qualify client <sha256> markers.map_pair --with <client sha256>/<catalog sha256> \
    --level static --evidence "..."            # repeat --with; an entry is replaced whole, so repeat the values it kept
python3 tools/sigport/build_record.py qualify server <sha256> --drop set.combat_xp
python3 tools/sigport/build_record.py check   # validates every record's "qualified"
```

`qualify` works on an existing record (no exe needed: the record names it), refuses a name no Kiln code asks for (no
`"qualified/<name>"` literal outside tests: a typo), and keeps everything else of the record as it is; `--refresh`
keeps the entries. `check` refuses what the core would ignore. Where each service's entry comes from (which test or
lab) is in its own doc; `native/core/tests/caps_test.cpp` pins what the repository's records qualify (the move kept
every recorded exe's on/off state: the 0.2.0-dev.32.15 release notes).

## Shipping a port without a release: build packs

Since 0.2.0-dev.32.15, a port's data for a new exe can reach players before the next Kiln release, as a build pack.
That data is the record, the definitions changes (as an overlay over the release's definitions), the regmap record and
the engine profile. `tools/packs/buildpack.py build --base <release>` makes the pack from the ported tree, and the
release session publishes it with `tools/packs/publish.sh`. The launcher and kilnctl install it; the core uses it only
while the release has no verified record of the exe. `tools/packs/replay.py` proves that the release's data plus the
pack resolves exactly like the ported tree. See [build-packs.md](build-packs.md).

## How it works
### 1. Function features (`exeinfo.py`, cached per exe sha in `~/.cache/kiln/sigport/`)
Functions from `.pdata` with chained unwind entries folded into their primary function, plus leaf functions found as
direct call targets outside every `.pdata` range (code reached only by a tail jump or a pointer becomes a pseudo
function on demand). Per function: size, instruction count, a normalised body hash (rip-relative displacements and
external branch targets masked, everything else kept), the mnemonic sequence (3-grams), call targets in order,
imported calls (IAT), referenced strings, `.rdata` values, immediates, struct displacements, conditional branches,
returns, internal branch targets. The server exe (30k functions, 2.9M instructions) takes 5 s, the client 7 s.

### 2. Function matching (`matcher.py`)
Each tier feeds the next:
1. identical: reciprocal-unique normalised bodies of >= 32 bytes. The idea comes from ShroudForge's profile rebase
   (ShroudForge, `modules/game-profile-discovery/rebase_profile_contract.cpp`, MIT): a body that is unique in both images, with
   only relocations masked, is the same procedure. 16,456 of 30,394 functions between 1273043 and 1285601.
2. callsite: an identical body calls in the same order, so its callees correspond position by position. This binds
   small and ambiguous callees (ShroudForge's "matching parent callsites bind otherwise ambiguous small callees").
   Rip-relative data references bind globals the same way. Conflicting votes cancel. +7,309.
3. anchors: a string, `.rdata` value, import, large immediate or mapped global that exactly one function references
   on each side votes for that pair. Accepted when the pair is the reciprocal best and similar enough.
4. propagation: unmatched callees and callers of matched pairs, scored, reciprocal best, repeated until stable.
5. neighbourhood: MSVC keeps object files in link order, so an unmatched function sits between the images of its
   matched neighbours. Candidates in that window are scored.

Similarity is a weighted mix of mnemonic 3-gram Jaccard (0.35), size ratio (0.10), agreement of already-mapped callees
(0.20), strings (0.15), immediates (0.10), imports and `.rdata` values (0.05 each). Result: 28,722 of 30,394 functions
matched old→new, and every function behind a sigdb symbol is matched correctly in both benchmarks (113/113, 116/116).

### 3. Site location, per strategy (pattern)
Every strategy (`find[i]`) of every symbol is ported separately, scope dependencies first:
- exact: the old pattern matches once in the new search range (the scope from the ported scope symbol), inside the
  image of the old site's function. Confidence 0.99 (0.95 when the old function has no match).
- mapped: the old site's function is matched. The two functions' instruction streams are aligned (difflib on
  instructions with numbers masked; equal-length replaced runs map position by position, scored 0.9 when only
  registers differ; a mnemonic-only pass for the rest). The pattern start is mapped. Hand-written patterns often start
  after an instruction's REX prefix, so the prefix length is adjusted. When the whole-function alignment misses the
  site (instruction scheduling differs, as on the client), a shape search finds the pattern's own instruction run
  (registers and numbers masked) in the new function, nearest to where the aligned neighbours put it.
- relaxed: the old pattern with every displacement and immediate wildcarded, searched inside the matched function or
  the neighbourhood window.
Confidence of a mapped site = function-pair confidence (identical 1.0, callsite 0.98, else 0.55 + 0.45 × similarity)
× alignment quality of the pattern's instructions. A rel32 capture whose target equals the matcher's image of the old
target is an independent second witness and halves the remaining doubt.

### 4. Holes
For exact and relaxed sites the holes sit at the same offsets. For mapped sites each hole is located as an operand of
an old instruction (displacement, immediate, part of an immediate as in `movabs` split into two `d32`, or a branch
target), the counterpart instruction is taken from the alignment, and the same operand is read. Capstone 5 reports
`disp_size` 2 under a `0x66` prefix, so the displacement size is computed from the layout. A field that outgrew its
encoding (disp8 → disp32) changes the hole kind (`d8` → `d32`, noted). A rel32 target is cross-checked against the
function match.

### 5. Patterns
Kept unchanged when the old pattern still matches once in the right place with the same hole kinds. Otherwise
regenerated at the new site: instruction bytes, rip-relative displacements and branch displacements wildcarded,
typed holes at their new operand positions. The pattern grows by instructions until it is unique, then trailing bytes
are trimmed (binary search; uniqueness is monotone). It keeps at least 12 literal bytes for whole-image patterns
(prologues recur) and 6 for scoped ones. By default the pattern is generalised: old and new instructions are walked in
lockstep, differing bytes become `??` (a whole displacement/immediate field when any of its bytes differ), and the
pattern must be unique on both exes. So the patched sigdb still resolves on the old build, like the hand-ported
one. `--no-generalize` cuts patterns from the new exe only. A scope grows (to the next 64/256 bytes) only when the
pattern cannot fit.

### 6. Constants
Layout constants come out of a resolve of the patched definitions on the new exe (the same resolver as
`sigdb_check.py`). Each one is reported with its votes: captures by distinct strategies, and corroboration. For
corroboration, other matched functions that use the old value as the same kind of operand are read through the
instruction alignment. Corroboration can only raise confidence for values below 0x10000, which recur in unrelated
structs. For distinctive values, a majority against lowers it. A fixed constant (`"value"`) that captures contradict is
updated in the patch when every capture agrees. A fixed constant nothing captures is carried over unverified and listed
(`unverified_fixed`); the gate's tests are what check it. The report groups moved constants by delta. For
1273043 → 1285601 this reproduces the documented shift without being told: +0x1c00 for 15 world-struct fields (the
program table grew), +0x8 for 6 program-context slice fields. It also found a third family, -0x700000 for the pending
event buffer (`gameplay/storage.pending` 0xeb9ef0 → 0x7b9ef0, 12 corroborating sites).

## Descriptors of typed hooks (`sig` blocks)
A symbol can carry a descriptor of its function for kiln.hooks' typed links ([hooks.md](services/hooks.md)): either
`"sig"` inside the symbol's entry, or under a file's top-level `"sigs"` section (for a symbol another file defines,
or a name that only a `rel32` hole captures). Structs they name are declared once under `"structs"`.

```json
"structs": { "OptS32": { "size": 8, "align": 4, "fields": [ { "name": "value", "type": "s32", "offset": 0 },
                                                             { "name": "has", "type": "u8", "offset": 4 } ] } },
"sigs": {
  "time/SetTimeScale": {
    "conv": "win64", "ret": "void",
    "args": [ { "name": "daytime", "type": "keen::Daytime*" }, { "name": "scale", "type": "f32" },
              { "name": "ecsNow", "type": "s64" } ],
    "abi": { "reads": ["rcx", "xmm1", "r8"], "stack": [], "ret": "callee" },
    "invoke": "tick"
  },
  "items/GetItemVolume": { "sret": "OptS32", "args": [ { "name": "item", "type": "keen::ItemInfo*" } ],
                           "abi": { "reads": ["rcx", "rdx"], "stack": [], "ret": "rax" }, "invoke": "any" }
}
```

- `args` lists the declared parameters only. Types: `s8` to `u64`, `f32`, `f64`, `bool`, `ptr`, `T*` (any pointer),
  or a struct declared under `structs` (by value: 1, 2, 4 or 8 bytes travel in the register, any other size by
  reference). A struct returned through a hidden buffer is `"sret": "<Struct>"`, never an argument. At most 20
  positions (the hidden buffer included). Varargs functions cannot be described.
- `abi` is the function's fingerprint when the descriptor was written: the argument registers it reads before it
  writes them (in position order), `passes` (registers it hands on untouched; only needed for a function that just
  jumps on, like `world/ReadOther`), the stack argument slots it reads (offsets from the entry `rsp`, `"0x28"` is the
  fifth position) and what was written last before its returns. At load the core computes the fingerprint again from
  the exe file's bytes and compares: other `reads` or `stack`, a declared position the code neither reads nor passes,
  or a read the descriptor does not declare turn the feature `sig/<symbol>` off (the symbol itself still resolves)
  and refuse every typed hook of it; kiln.log names the argument. `ret` is recorded for review and not compared.
- `invoke`: `none` (hook only), `tick` (may be called on the tick thread) or `any`.
- `"abi": "trust"` (a mod's own fragment only): accept a function whose code cannot be followed (it jumps through a
  register before it uses an argument). A mismatch is never trusted.

`sigdb_check.py --fptool <kiln-fptool>` checks every descriptor against an exe with the core's own pass
(`tools/sigport/fptool/build.sh` builds the tool for the host and prints its path; the exe is read as a file):

```
  ok  sig time/SetTimeScale: match: 3 arguments (rcx, xmm1, r8), the function reads [rcx, xmm1, r8]  [passes ...; ret callee; 18 insns]
```

Without `--fptool` it only says whether each described symbol resolves. To write a new descriptor, leave `abi` out,
run the check, and copy `reads`, `stack` and `ret` from the line it prints.

### Descriptors across a port
A descriptor of the core's (`Kiln.Sigs`) that a release has shipped is not edited when the function changed its shape:
it stays, and the new shape gets a new symbol name ([contract, "Typed game
functions"](modding/contract.md#6-typed-game-functions-kilnsigs)). `port.py`'s "sig needs review" line is where that
shows.

`port.py` carries every descriptor as it is (it edits patterns only, so a `sig` in a symbol's entry and a file's
`"sigs"` and `"structs"` sections reach the patched tree unchanged) and checks each one on the new build: it takes the
described function's fingerprint on both exes with `tools/sigport/abifp.py` (the core's pass in Python, on capstone)
and judges the descriptor against the new code as the core will at load. A function whose fingerprint changed, or a
descriptor the core would refuse there, is listed in `report.txt` and in `report.json` (`summary.sig_review`), and
kilnctl copies the lines into `NEXT.txt`:

```
sigs      10 descriptor(s) checked on the new code; 1 need review
          sig needs review: time/SetTimeScale: was [rcx, xmm1, r8], is [rcx, xmm1, r8, stack+0x28] (mismatch: the function
          reads [rcx, xmm1, r8, stack+0x28], the descriptor's fingerprint says [rcx, xmm1, r8] (the function changed: review the descriptor))
```

A review does not make the port incomplete: the symbol resolves. When the core refuses the descriptor on the new build
(a mismatch, as above), that function's typed hooks and calls stay off (the core turns `sig/<symbol>` off) until a
human fixes the descriptor (its `args` and `abi`; `sigdb_check.py --fptool` prints the new `abi`). A review of changed
code whose descriptor still fits turns nothing off: review it before relying on the function's typed hooks. `report.json` has each descriptor's fingerprints and verdict under
`"sigs"`.

`abifp.py <exe> <rva>...` prints fingerprints the way `kiln-fptool` does. The two passes are kept equal by a shared
vector file, `tools/sigport/tests/fingerprint-vectors.json` (written by `make_vectors.py` from the core's own answers):
snippets of our own assembly for every rule of the pass and for every instruction capstone and Zydis were found to
read differently (the twin follows Zydis: `vzeroupper` keeps the xmm arguments; `test` only reads, its memory
operand too; a store's memory destination is not read; `cdq`/`cqo` read rax and write rdx; string instructions move
rsi/rdi by family, rcx with a rep prefix; and a few more, listed in `abifp.py`), descriptor cases with the core's
verdict and text, and the ten described functions of server f0d824be and client 5d9ef2f1 by RVA (never their bytes).
`native/core/tests/test-hooks-fingerprint.sh` checks the file against the core's pass; `python3 -m unittest discover
-s tools/sigport/tests` checks it against the twin (with `SIGPORT_SERVER`/`SIGPORT_CLIENT` naming the exes, also the
exe rows, and with `KILN_FPTOOL` the core's pass on them). Measured when the twin was written (2026-11-14): every
function entry of both exes' exception tables, 26,200 on the server and 39,406 on the client, gives the same
fingerprint in both passes.

## Site contracts of mid links (since 0.2.0-dev.32.15)
A symbol a mid link uses can carry a site contract ([services/hooks.md](services/hooks.md#mid-link-site-contracts-since-020-dev3215)):
`"site"` inside the symbol's entry, or under a file's top-level `"sites"` section (Kiln's own are in
`server.d/sites-<service>.json`, which the client composes like any shared file, and `client.d/sites-<service>-client.json`
for client-only symbols; a name with two blocks is an error).

```json
"sites": {
  "locks/client.LockRowCount": {
    "reads": { "r14": ["lea r14, [r15+?]"], "r8": ["add r8d, dword [r10+rdx*8+?]"] },
    "writes": { "r8": ["use: mov dword [rbp+?], r8d"] },
    "wildcards": { "r14": "41 0F B7 ?? leaves the movzx's ModRM open (ecx or ebx by build); r14 is pinned by the literal 45 8B 9E earlier in the match" }
  }
}
```

- **Operands**: `rax` to `r15` (the 64-bit name; a write to `r14d` counts for `r14`), `xmm0` to `xmm15`, `flags`, and stack or
  object slots `[reg+0x10]`, `[rbp-0x18]`, `[rsp+{constant}]`. A slot named by a constant takes the constant's
  resolved value; a `d8` hole captures a displacement unsigned, so `{name:s8}` (or `:s32`) reads it signed
  (`[rbp+{ui/held.slot:s8}]` for `rbp-0x20`). A slot whose constant does not resolve is left out of the check and
  noted.
- **`reads`**: operand -> the accepted texts of the last instruction before the site that sets it (`entry` when the
  walk from the function's exception-table entry finds none; the walk starts at the first of the parts that run on into
  the site's and skips definitions in code that leaves before the site:
  [services/hooks.md](services/hooks.md#mid-link-site-contracts-since-020-dev3215)). **`writes`**: operand -> the accepted texts of the first instruction
  behind the site that uses (`use: ...`) or overwrites (`kill: ...`) it. A text is Zydis' Intel form as the core prints
  it; `?` stands for one number. Several texts: any may match (builds differ). An operand with no accepted text yet is
  "Unknown" and holds; run the check and copy the texts it prints.
- **`pins`**: operands the contract does not measure but the pattern must keep pinned (the pins rule below).
- **`wildcards`**: operand -> why a `??` over it is safe (the pins rule accepts the finding and prints the reason). The
  core reads and ignores it.
- `comment` as anywhere else.

The **pins rule** ("never wildcard pins"): inside a strategy's single match, an instruction that uses an operand the
block names (reads, writes, pins) must not have `??` over that operand's encoding: a register's prefix, REX, opcode,
ModRM or SIB bytes, or a slot's displacement bytes. A typed hole is a capture, not a wildcard (the service gets the
value and checks what it relies on, and the captures of one constant must agree); a multi-byte `nop`'s operands are
padding. A finding is fixed in the pattern (a literal byte or a typed hole) or accepted under `wildcards` with its
proof. `sigdb_check.py` prints one line per finding:

```
FAIL  pin locks/client.LockRowCount.find[0] has a wildcard over r14 in `movzx ecx, word ptr [r14 + 0xdc]` (rva 0xbf73be, pattern bytes 71)
  ok  pin locks/client.LockRowCount.find[0] has a wildcard over r14 in `movzx ecx, word ptr [r14 + 0xdc]` (rva 0xbf73be, pattern bytes 71) (accepted: <why>)
```

`sigdb_check.py` lists every contract. With `--fptool <kiln-fptool>` it compares each with the code by the core's own
pass (`ok  site <name>: match: r14 (read), r8 (read), r8 (written): as measured`, or `FAIL  site <name>: mismatch: ...`
with the operand, the code's text and the accepted ones); without it, only whether the symbol resolves. The pins rule
runs either way. `kiln-fptool <exe> <request.json>` answers `{"sites": {"<name>": {"rva": ..., "site": {...},
"constants": {...}}}}` with each site's texts and verdict, which is how a contract is written for a new site.

`port.py` carries contracts as they are (it edits patterns only). It does not yet compare them on the new build: run
`sigdb_check.py --fptool` on the new exe before a record is made, and update the accepted texts (or fix the definition)
for every site that fails; the core holds the features of a failing contract until then.
## Identical-code qualifications (`qualify.py`, since 0.2.0-dev.32.16)

An exact signature match is not permission to carry a build qualification. The optional port stage
`port.py ... --prove-identical --old-record OLD_RECORD --test-table STATIC_TEST.py` writes proposals under
`OUT/proof/`. It can also replay an existing port without running the matcher again:

```sh
python3 -I tools/sigport/qualify.py --report PORT/report.json --defs PORT/tree/client.json \
  --cache PORT_CACHE --old-record OLD_RECORD --steam-build NEW_BUILD \
  --test native/core/tests/map_control_sigdb_test.py --writer both -o PROOF
```

The cache directory is read-only here. Cached hashes propose function pairs; they never establish identity. Cache
loads use the study's restricted unpickler (`loadpkl.py`), including the ordinary sigport exe reader: only plain
containers and arrays load, and a cache it refuses (another class, a malformed file, not a field map) stops the tool
with exit 2, never an exit 1 that reads as an incomplete port. Function bounds
come freshly from the PE exception table and bounded leaf control-flow graphs reached by direct calls, never from
cached extents. Gaps, incomplete decodes, overlapping leaves and ambiguous mappings are not identical.

For each guarded feature the stage checks every declared symbol, every probe strategy, enclosing bodies of constant
captures, qualification constant pins, required features and the reachable direct-call closure. Every non-relocation
byte must agree, including register bits, immediates, stack/struct displacements, prefixes and instruction/chunk
boundaries. Only RIP displacement fields, consistently mapped relative branch operands, and bounded compiler-switch
address fields/table entries may move. Import transfers must name the same import. Relocation mappings must be
one-to-one across the whole dependency closure; changed switch bounds, byte maps or targets are not relocations.
There is no skeleton mode. Unproven code/data addresses, unresolved dependencies and changed values stay held with
specific reasons; a source build must already qualify the feature. A supplied source record's feature holds (including
required features) and holds of the qualification itself block carry: identical code cannot reapprove a held contract.
Malformed source holds are refused. A code proof records `static`, never a new lab run.

Outputs are proposals, not a verified record and not modifications of live definitions:

- `qualifications.record.json`: the final build-record format's `qualified` entries (`level`, `date`, `evidence`) and
  explicit feature `holds`. The writer creates an **unverified output-only candidate** at
  `builds/<side>/<new-sha>.json` with `build_record.py` and invokes its `qualify` command for each proven entry.
  `qualification-writer.json` records those command arguments. A refused record-only qualification is absent, so it
  remains off; its reason is in the proof, not a fictitious sigdb feature hold. Explicit holds from the port's
  partial plan survive unchanged; a code qualification never silently clears them. No repository record is edited.
  A legacy core-only guard without a `"qualified/NAME"` literal uses the legacy adapter instead: the stage never
  bypasses `build_record.py qualify`'s name validation. `--writer record` holds such a guard with an adapter reason.
- `qualifications.legacy.json` and `qualifications.patch`: new entries for the existing per-feature qualification
  lists. A client patch targets only client definitions/overlays, never shared server files. `--writer record|legacy|both`
  chooses the adapter; the proof is independent of the destination format. The seven former C++ qualification lists
  now use build-record entries, not generated C++ edits.
- `test-tables.json` and `test-tables.py`: per-build test rows, read as literal data without importing or executing
  the tests. `test_tables.json` supplies explicit schemas; `--table-bindings FILE` adds/replaces those bindings.
  `steam-build` tables take their values from the supplied build metadata. `sites` tables bind `(label, pins)` to
  named resolved symbols (for example the test's `SITES` list): every old pin must agree with that name, and its
  enclosing function/offset must be byte-identical apart from checked relocations. These **test-row** proofs have
  explicit `build-identity` or `symbol-pins` scope; they do not qualify a feature whose wider dependency closure is
  held. Other literal-only rows require the whole feature proof. An in-image integer is never guessed to be a
  pointer: untyped addresses, unsupported expressions and instruction-operand text stay held for a new measurement.
  Nor is the old build's number copied under the new key: without a `steam-build` binding the row stays held.
  Run the original static suite after applying a proposed row.
- `qual-proof.json` and `qual-proof.txt`: individual decisions, byte-proof evidence and refusal reasons.

`qualification_guards.json` names dependencies for record-only guards. It contains no game values. A marker catalog
peer relation, SET contract scan or DLLmod binding/layout approval is not established by identical sigdb code; these
remain unqualified until their own evidence is supplied. Client presentation also needs its non-sigdb frame contracts.
This is intentionally narrower than the old advisory study: the study masked all external branch targets, treated
unbounded switch-table tails loosely, and used cached normalized hashes. Historical hand ports also used measurements,
contract-specific reasoning and labs. Neither a study percentage nor a hand approval is substituted for this stage's proof.

## Benchmarks (`bench.py`)
| Run | Symbols P / R | Constants P / R |
|---|---|---|
| blind replay 1273043 → 1285601 (derived 1273043-only sigdb; truth: today's verified sigdb on 1285601) | 1.0 / 1.0 (125) | 1.0 / 1.0 (314) |
| same, exact pattern hits disabled (matcher only) | 1.0 / 1.0 | 1.0 / 1.0 |
| server 1285601 → client 26404966 (truth: client.json + hand overlays) | 1.0 / 1.0 (124) | 0.997 / 0.997 (312) |
| server 1273043 → client (build and side at once) | 1.0 / 0.976 | 0.997 / 0.997 |
| EMF 0.3.3's 41 server signatures (8 break on 1285601) | 1.0 / 1.0, all 8 broken ones found | - |

- The derived 1273043 sigdb (`sigdb/evidence/sigport-1273043-derived.json`) was made by porting today's sigdb
  backwards with `--regenerate-all --no-generalize`, so every pattern was cut from 1273043 bytes. It was then checked by
  hand: 122/122 agree with today's (generalised) sigdb resolved on 1273043, and 44/44 agree with EMF's documented
  `server_1273043` RVAs. It also finds the 3 Dismantle targets that today's sigdb misses on 1273043; those were
  checked by hand.
- The client misses: `net/after_sync.gs_register` is a fixed value that differs on the client (13 vs 15) and that no
  pattern captures (FP; making it a typed hole would make it portable). `time/weather.mode` is in a function the
  client re-implemented; the tool found the right value but at confidence 0.69, so it is left for a human.
- The 4 EMF signatures that needed hand ports (SpawnWrapper, IterNext, CurrentEntityId, AllocPendingHit) are ported
  automatically to the hand-ported RVAs, with patterns that resolve on both builds.
- A port takes 10-15 s for the server and ~25 s server → client.

## Watching Steam for new builds (`tools/steam-watch`)
A port can only start when the new exe is on disk. `tools/steam-watch/steam_watch.py` (Python 3, standard library only)
asks Steam every 2.5 minutes, through a systemd `--user` timer, for the public branch build ids of the dedicated server
(app 2278520) and the game client (app 1203620). It logs in anonymously (Kiln has no Steam account) with a private
HOME, `sfi/out/steamhome`, and never reads or writes the owner's Steam folders. Paths here are relative to
`/mnt/Dongus/kiln-wave` (`--root`).

- **New build:** one tab-separated line goes to the append-only `inbox/game-builds.log`, and KilnBot posts in #claude
  with no pings. A line holds the time, the event, the side, the build and a text. Events: `new-build`, `fetched`,
  `fetch-held`, `fetch-failed`, `watch-failing` and `watch-ok`. Sessions can watch the file with `tail -F`.
- **New server build:** the watcher downloads it anonymously into `sfi/out/steam/server-<build>`, through
  `server-<build>.partial`. It copies `enshrouded_server.exe` and `steam_api64.dll` read-only into
  `sfi/out/binaries/server-<build>`, with a `SOURCE.txt` that holds the sha256 of each. Nothing runs them. It
  downloads only when there is room for Steam's full install size plus a 5 GiB reserve. Partial files are reused by
  Steam but never credited as free space: they may be stale or preallocated. The binaries copy separately checks its
  destination's free space and preserves the same reserve. Otherwise it says why once (`fetch-held`) and tries again
  on the next poll. An existing install is accepted only when its manifest marks it fully installed; copied files are
  synced and published together, never merged into a nonempty incomplete binaries directory. Move such an incomplete
  directory aside to let the copy retry. After 3 failed tries it reports `fetch-failed`. Then
  `steam_watch.py poll --retry-fetch` starts again.
- **New client build:** alert only. Steam gives the client only to an owner, so its exe comes from the owner's PC copy.
- **Fail closed:** output that cannot be read changes nothing. After 3 unreadable polls in a row the watcher reports it
  once (`watch-failing`), and again when it can read the build ids (`watch-ok`). On the first poll a build that already
  has a `sfi/out/binaries/<side>-<build>` folder is taken as known, without an alert.
- **State:** the watcher keeps its files in `sfi/out/steam-watch/`. `state.json` is written atomically and synced.
  An alert is journaled before its inbox append; after a crash the pending line is checked before appending again.
  Discord retries reuse a nonce with `enforce_nonce`; Discord's short deduplication window reduces duplicates after
  a lost acknowledgement but cannot guarantee exactly-once delivery after a long outage. Failed posts are retried for
  about an hour. `watch.log` rotates at 512 KB (one old copy). The folder also keeps the last 5
  `fetch-server-*.log` files, the last poll's `last-appinfo.txt` and a `lock`. Any other steamcmd run with this HOME
  should hold the lock (`flock sfi/out/steam-watch/lock steamcmd ...`). The KilnBot token is read when the watcher
  runs, from `~/.config/kilnbot/kilnbot.env` (`KILNBOT_TOKEN`), and is never logged.

```sh
python3 tools/steam-watch/steam_watch.py poll --dry-run            # ask Steam, print what it would do; writes nothing
python3 tools/steam-watch/steam_watch.py poll --fixture F --root /tmp/x   # recorded app info; no download, posts to a file
python3 tools/steam-watch/steam_watch.py status
python3 tools/steam-watch/steam_watch.py install                   # copies the script and the units; does not enable
systemctl --user daemon-reload && systemctl --user enable --now kiln-steam-watch.timer
python3 -m unittest discover -s tools/steam-watch                  # offline: recorded app info, fake steamcmd and poster
```
The timer runs while the user's systemd instance runs, that is while the owner is logged in, unless lingering is on
(`loginctl enable-linger`). The next poll is scheduled 150 seconds after the previous one finishes, including a long
download; two normal polls never run at once. Dry runs use a temporary private Steam HOME, do not change the running
watcher's cache, and ignore `--save-raw`. They never write persistent watcher files, the inbox, or Discord. Fixture
polls require a scratch state/inbox and never download or post to Discord.

## kilnctl integration
### Exe cache
A port needs the old exe after SteamCMD has replaced it. kilnctl keeps a copy of the exes with a verified record in
`~/.local/state/kiln/exe-cache/<sha256>.exe` (reflinked when the filesystem can, never executed). The copy is made
by `update` (before SteamCMD), `port` and `gate`. On Linux, kilnctl writes a `<sha256>.kilnctl-server` receipt for
each new server copy. After the command it keeps the three newest such copies and each instance's current build.
Only unchanged copies with a matching receipt count. Client exes, older copies without receipts, hand-kept files,
links and pairs with a `.kfc` stay. Cleanup skips a busy cache or an unreadable instance or exe.
The port's old exe defaults to the newest cached exe with a verified
record (deployed `kiln/sigdb/builds/server/` or the source tree's `sigdb/builds/server/`).

### `kilnctl update <name>`
Only a previously running server restarts, and `--no-start` skips that step. A backup failure triggers the
same restart. After a SteamCMD failure the [installation check](kilnctl.md#updates-and-kiln) must show the
old files unchanged. If the check fails or the updated exe cannot be read, run the update again before starting.

stop → backup → cache the exe (if verified) → steamcmd → `sigdb_check` → if Kiln is deployed and the new sha has no
verified record: **port → gate → mark → registry proof** → summary → start. Marking requires all three:
1. the port is complete, **or** it has a contained partial-port plan (since 0.2.0-dev.32.16): every unproven
   symbol/constant and its scope/capture consumers are covered by explicit feature holds with readable reasons.
   Required features and typed-link rows are held too. A must-port failure, written-tree mismatch, or unproven name
   without a declared consumer still refuses marking,
2. the deployed definitions work as they are (`symbols.patch` is empty). Otherwise the instance would run definitions
   the gate did not test,
3. the gate is green (its capability sweep included: every row that went off is explained by the record).

Build-specific alternatives are ordinary `find` strategies, not a new runtime schema. `port.py` now accounts for
an existing unique match on the new build even when that alternative has no site on the old build; the old alternative
is preserved rather than regenerated over the hand port. A probe is an AND group, so every strategy in it is scored:
one with no old site that matches the new build once counts as an existing match, and one with an old site is still
judged by the function matcher (an exact match outside the function its old site maps to stays a low-confidence hold),
so a new-build-only strategy neither creates a zero-confidence hold nor hides one. This is a static match, not an
identical-code proof.

Then kilnctl writes `kiln/sigdb/builds/server/<sha>.json` with `"verified": true` into the instance (never replacing a
verified record), preserving every proposed hold exactly, a copy for the repository into the port's folder, and the
gate result (with its capability table) as the new baseline. A partial result is **verified with holds**, not complete:
only the covered features stay off; their reasons are in the record and capability report. The candidate record's SHA
and side must match the report. Without
all three, nothing is marked and `NEXT.txt` in the port's folder says what a human has to do (apply the patch and
redeploy, review the low-confidence names, look at the gate's regressions). On an unverified build the default
`ask` policy warns and continues with mods. Only `verified-only` keeps Kiln idle on that build.
`--no-port` keeps the old report-only behaviour, `--no-gate` ports without booting (nothing is marked), and
`--no-mark` leaves marking to a human. `--dry-run` does no stop, backup, SteamCMD or start, ports and gates as if
`--new-exe` (default: the instance's exe) had just been installed, and never writes a record.

### The registry proof (`kilnctl regproof`)
After the build record, with a green gate (the gate's lab run is its evidence), `update` and `port` run the registry
proof (registry P2) on the new exe, unless the instance already has a verified regmap record of it: the regmap record of the
build (`regmap/<side>/<exe sha256>.json`, [regmap/README.md](../../regmap/README.md)) that decides which Kiln registry
fields apply on it. kilnctl reads the exe as data with the Kiln tree's tools (the reflection, the build's entries,
`regmap_check.py --record` in a scratch copy) and finds the lab's outputs by content in the gate copy's and the instance's
`kiln/data/content/registry/` and `content/registry/proof/`: the round-trip suites (`registry-roundtrip`), the values
export (`registry-values`) and kiln.content's own id table. Steps: reflection member and enum diff (old vs new exe),
formula checks, the round trip (live fields in a live generation, boot fields in a boot generation), the values diff with
each base's origin, the alias check. The old build is the newest cached exe with a verified regmap record (not this
section's sigport baseline); its record carries the id history. Lab files of another mapping (`regmapDigest`) are set
aside, and a tree whose regmap/common differs from the instance's deployed one blocks.

Since **0.2.0-dev.32.15**, `regproof --carry-from <previous record>` compares exact root and member-path layouts
before the lab. With `--tree`, `--side`, `--old-exe`, `--new-exe` and an outside-tree `--out` (or reflection dumps and a
candidate `--record`), it produces a read-only provisional record: a previously proven row with matching hashes carries,
while a different or incomplete layout stays Unproven with a reason. **All layout-dependent writes remain held for the
lab.** The record is explicitly `provenBy: carry`, never a lab claim; its proof text names the source record and hashes.
No instance is marked. See [regmap's exact-layout carry](../../regmap/README.md#exact-layout-carry-since-020-dev3215).

Combine `--carry-from` with the ordinary `--evidence` lab inputs, or with `--mirror` plus that client's old exe/dump,
to record the same carry evidence in a complete lab/mirror proof. Fresh successful samples still decide writes and a
failed sample stays refused. Knowledge query resources now enter the reflection closure automatically, so matching
knowledge-kind / skill-point family layouts no longer need a hand `--accept` for a missing closure.

The complete lab record is `verified` only when every step ran with its inputs. A row is `ok` when every step proved it, `unproven`
(with its reason in the record's `reasons`, kept off) when only lab evidence is missing, `changed` when the build changed
what it maps or a lab step disproved it. It is marked into the instance's `kiln/regmap/server/` only when the build record was
marked, and keeps a verified record unless `kilnctl regproof <name> --mark --replace` (the old one stays as
`.json.bak`); a copy for the repository goes to the proof's
folder (`~/.local/state/kiln/regproof/<name>/<sha12>-<time>/`, with `report.txt`, `NEXT.txt`, the step reports and the
values changelog). A verified proof keeps the new build's id table and values export in `$KILN_REGMAP_IDS` (default
`~/.local/state/kiln/regmap-ids/`, never overwritten) for the next update, and the id table goes into the instance's
data folder; a dry run keeps nothing. Without a verified record every registry field stays refused on the new build.

`kilnctl regproof <name>` runs the same proof on its own; without an instance, `--tree` with `--new-exe`/`--old-exe` (or
`--new-refl`/`--old-refl`, `--record`, `--ids` as files) and `--evidence` (files or folders) does, for example for the
client side (`--side client`, a copy of the client exe and the client's data folder). `--first-build` waives the previous
build (refused where the side already has proven builds), `--accept <registry.field>` takes a reviewed reflection
change, `--mark` writes into the instance and `--replace` replaces a verified record there. A client record is not proven
by a client lab: `--side client --mirror <server record> --server-exe <server exe>` mirrors the server proof onto the client
exe (a row is ok only where the server proved it and the client's layout of it is the server's; regmap/README.md).

The lab half is the gate's default test `registry-proof-test` with kiln.content's proof producer: the gate writes
`kiln/data/content/registry/proof/request.json` into its copy, and only then do they write the live and boot round-trip
suites and the values export there (regmap/README.md "The producer"); a gate run without that test leaves the record
unverified. The gate deploys a reflection-checked regmap candidate only into the disposable copy, so the live guard can
sample a build that has no proven record yet. Missing state, ids, or live samples is no evidence (`unproven`), not a
self-test failure. Producer diagnostics never block the sigport build mark; the separate registry proof still refuses
each row without passing evidence. No candidate is written into the source instance.

Proving a new registry's rows for the first time (producer probes, the lab run, the client mirror):
[adding-a-registry.md](adding-a-registry.md).

### The lab gate (`kilnctl gate`)
A sibling instance `<name>-gate`: `<dir>.gate` gets the instance's game files (reflinked), its deployed `kiln/` folder
and its save (copied), policy `any`, the candidate record, the candidate definitions when the port changed patterns,
and the test mods (`mods/tests/<id>`, built with `dotnet` into `~/.local/state/kiln/gate-tests/`). `<dir>.gate.pfx` is
reflinked from the instance's prefix once. Its query port is the instance's + 1 (`--gate-port`). The user-group
passwords are replaced with random ones. The instance's own mods and native plugins are left out unless
`--gate-instance-mods` is given: Kiln.Admin, for example, may serve a bridge folder outside the server folder. The
copy boots through kilnctl's normal start (preflight included). kilnctl waits for each test's summary line in
`kiln/logs/kiln.log`, then stops the copy with a save. If the copy misses `--gate-boot-timeout` (300 seconds
by default), kilnctl asks the runner it started to stop and reports whether it stopped. The copy's folders
must be separate from the instance's server folder and Wine prefix. The candidate regmap check runs in
isolated Python and has a separate 30-minute limit.

Default tests: world, players, chat, items, settings, gameplay, hooks, combat, spawn, content, registry-proof (`--tests a,b`). The
verdict is green when Kiln hooked SimStep, every self-test printed a summary, and no self-test fails more, or other checks, than
in the baseline. Registry-proof is an evidence producer rather than a self-test: its failures or absent summary are
reported but do not decide this verdict (the registry proof judges its evidence per row). FAIL lines are compared with digits masked. Some tests fail on a verified build too (the lab world:
combat 1, items 2, spawn 1), so record a baseline once on a verified build: `kilnctl gate <name> --baseline`. Without a
baseline every self-test FAIL counts. Results: `~/.local/state/kiln/gate/<name>/`.

**The capability sweep.** Test counts do not show a feature that switched itself off: on 12-01 (server 27054986)
the gate was green while the level guard, item options and sockets, and ai.target were off. So after each run the gate
also compares the copy's `kiln/state/capabilities.json` ([caps.md](services/caps.md)) with the baseline's.
- **Where the tables are kept.** The copy starts without the instance's table and writes its own. The gate keeps it as
  `<sha12>-<time>.capabilities.json` next to the result. Whenever a run becomes the baseline (`--baseline`, or a mark
  by `update`/`port`), its table is copied to `baseline.capabilities.json` beside `baseline.json`, which names it
  (`capabilities_file`). The gate compares only with that table: one `baseline.json` does not name (left by an older
  baseline, or with `baseline.json` gone) or that another exe wrote is not used. `--baseline` refuses a run whose copy
  did not stop cleanly: the core writes the table a last time on its exit path, so a killed copy's table may be from
  before the world stopped, and every later gate would show the rows the world's stop turns pending as lowered.
- **What counts.** A row counts as a change when, compared with the baseline, it is:
  - `off`: available or pending before, unavailable now;
  - `lowered`: available before, pending now;
  - `reason`: available on both builds, but its reason code or text changed or is gone. Digits and `0x` hex are
    masked first, so a build name, a count or an offset in the text is not a change;
  - `missing`: the row is gone from the new table.

  Two cases are listed as info only: a row that was already off on the baseline and is now gone, and a row that only the
  new build has and that is not available.
- **What explains a change.** A change is explained when the new build's record (the copy's
  `kiln/sigdb/builds/server/<sha>.json`, the candidate record in a port) says why. That is either a `holds` entry
  (`{"feature": NAME, "reason": ...}` for a sigdb feature, `{"capability": NAME, "reason": ...}` for a capability row;
  exactly one of the two) or a feature set to `false` in `features`. The entry must name one of:
  - the row itself. Only that name: the core holds exact names, so a hold of `items.gear` does not explain
    `items.gear.armor` (both sigdb features);
  - a name the row's new reason says it needs (`needs gems.craft: ...`, the form kiln.caps' helpers write; a chain
    `needs A: needs B: ...` needs each). A reason that only names it (`a server sends markers (markers.send)`) does
    not count.

  A hold also counts when the row's reason carries the core's held text for it, `game test pending: <its reason> (held
  on this game build)`: a dependent that passes the held row's text on. A missing row is explained by its name only.
  The record counts only when the core would apply it on this exe: its `sha256` is the exe and its `side`, if given,
  is `server`; otherwise it explains nothing and the report says why. The gate reads the record no looser than the
  core: a name outside kiln.caps' name rule (the core ignores it) explains nothing, a hold without a reason has the
  core's default one, and the shapes the core takes only with a warning (a bare name, an entry with both keys) explain
  nothing, as does an entry with neither, so the gate stays red until the record is written right.
- **The verdict.** Any unexplained change, row or kiln.log `OFF` (below), turns the gate RED, and the reason lists each
  one (rows with their kind). Explained
  changes appear as info. The gate is also red when a baseline table exists but the copy wrote none, or wrote one for
  another exe. If there is no baseline table (no baseline, or one recorded before this check), or `baseline.json` names
  one that is gone, unreadable or another exe's, the report says so and nothing is compared (rows and kiln.log alike);
  that alone does not turn the gate red. Record the baseline again on a verified build.
- **The report.** `capabilities` in `<sha12>-<time>.json` is the comparison as JSON: per change its `name`, `kind`, old
  and new state, `reason`, `reasonText`, `source` and `explainedBy` (null when unexplained). The `off`, `lowered` and
  `missing` changes are the build's off list for the notes, and a hold's reason is the player-facing text.
  `<sha12>-<time>.capabilities.txt` has the same comparison as text, unexplained rows first, and the gate prints it.
- **kiln.log OFF lines.** The gate also compares the `OFF`s in kiln.log lines from Kiln and its services (not mods).
  On 12-01 this is where the level guard and kiln.items' options showed: their capability rows still said available.
  One line can hold several (kiln.content's resolve line, kiln.rules' hooks line), so each clause of a line (split at
  `,` and `;` outside brackets) that says `OFF` is judged on its own. An `OFF` the baseline printed too (same source
  tag, same words before it, digits masked) is not listed, also when the service has since started naming its
  feature. A new one turns the gate RED unless the record explains it, matched as for rows by the name in brackets
  right after it (`level guard OFF (content.level_guard)`, `OFF (items.pide_options)`): a hold of one name on a line
  does not pass another `OFF` beside it. An `OFF` without such a name (`placement OFF (collider OFF, reported OFF)`)
  is explained only by a clause that says it needs a held name, so in practice the service has to be fixed or name
  its feature. JSON: `capabilities.logOff`, each `line`
  (the whole line), `part` (its tag and clause) and `explainedBy`. This check stays until every row is decided by the
  same check that gates its code.

Verified in a lab: baseline on 1285601;
`update --dry-run --old <1273043 exe>` (port 122/122 + 314/314, no definition change, gate GREEN in 1:42, "ready to
mark, dry run"); `port --mark` wrote the record, and a plain start under `verified-only` then logged
`build c5c9fe50…: verified` and `tick: SimStep hooked`; a port from the derived 1273043-only sigdb changed 9
strategies, the gate booted the candidate definitions (197/197 symbols, 319/319 constants, GREEN), and kilnctl left it
for a human (NEXT.txt + symbols.patch).

## Game values come from the build

The tools readers migrated in 0.2.0-dev.32.16 keep separate scoped probes for the ammo catalog's access,
hash map and held-item pointer (`@ui/AmmoCatalogAccess`, `@ui/AmmoCatalogMap`, `@ui/AmmoHeldInfo`). Each is an
input only of its own reader: `ui.ammo.catalog` (access/map) or `ui.ammo.context` (held pointer). A lost probe
holds exactly that reader feature, never the shared list/pick qualification or terrain picker. ItemInfo and
ItemCategory are absent from these builds' reflection exports, so the selector's own category/subtype
subtractions supply their routing values too. `catalog_sigdb_test.py` proves the old values and unchanged
feature states on all seven supported images, and removes each probe in turn to check refusal scope.
InventorySetup size/field checks and the held observer's named actionbar index use `kiln.types` instead.
None of this changes hook installation, original-byte qualification or mid-link site contracts.

A port only carries what sigdb and kiln.types know. A number written into Kiln's code does not move with the game: after
the 12-01 update, `kDynamicAggroSize = 0xb20` (the game's DynamicAggro became 0xaf0 bytes), the exact-SHA build lists of
the entity check and the terrain hooks, SET's tested link stamps, ItemInfo offsets and PlayerInputType/CursorFlag
numbers all broke, several of them silently. The rule since then (owner, 12-01): **every game value comes from the
running build**.

| The value | Where it comes from |
|---|---|
| A struct field's offset, a struct's size | kiln.types by name. Native: `kiln::game_enum::field(t, "keen::ItemInfo", "itemLevelRange", &offset, &size)` and `type_size(t, "keen::ecs::RuntimePickupItem")` (`native/core/abi/kiln_game_enum.hpp`, from `on_ready` on). Managed: `GameTypes.Find("keen::ItemInfo")?.Field("flags")`. A field the reflection does not describe: a sigdb constant (next row) |
| An offset or size only the code knows (a frame slot, a field the reflection lacks) | A sigdb constant, captured per build from the instruction that uses it: a typed hole in the symbol's pattern (`0F B6 53 {tools/cost.cell:d8}`), declared under `constants` and listed by its feature; read with `api->constant(text("tools/cost.cell"), &v)`. sigport ports it ("6. Constants" above) |
| An enum number or a flag bit | kiln.types by name: `kiln::game_enum::value(t, "keen::ecs::PlayerInputType", "Sprint")` (-1: not on this build), `bit(t, "keen::ecs::CursorFlag", "NoPermissionItem")` |
| "Only on the builds we measured" (an exact-SHA or link-stamp list) | The build record: the feature's level, or a hold with its reason (`sigdb/builds/README.md`). A list in the code has to be edited for every game update, and says nothing to the capability table |
| A byte check on game code (a prologue, an instruction the hook relies on) | The symbol's sigdb pattern. The pattern is what sigport ports; bytes compared in the code are not ported. When a rel32 hole elsewhere also captures the symbol, the capture alone resolves it: put the checked bytes in a probe scoped to the symbol's start (`@dyes/TintPayEntry`, `@stations/AddToBaseStock.entry`) and list it in the features that rely on them |
| How far the checked code reaches (a range kiln.hooks' code-state check covers, a function's reach) | An end symbol: a pattern scoped to the start symbol whose `offset` is where the checked code ends (`items/PideSpawnEnd`, `stations/RebuildBaseStockReach`). The code checks `[start, end)`; a lost end turns off only the features that list it |

Since **0.2.0-dev.32.16** the core's own UI services take their layouts from sigdb as well. `ui.gemforge.sources`
reads every view and selection offset (`ui/view.*`, `ui/gemforge.selected`, `ui/gemforge.selectedView` and
`ui/gemforge.selectedViewLast`, the last captured in the hooked resolve's own pattern, so losing it holds that row
alone) and compares the live code at its hook sites with the exe file's bytes instead of byte strings in the code; the
inventory slot reads take the slot result's size from `ui/slot.resultBytes`.
`tools/sigport/tests/test_gemforge.py` (`KILN_GEMFORGE_EXE=<copy>`) checks the values on each client and that a lost
resolve holds only `ui.gemforge.sources`.
The centre banner (`ui.hud.banner`) writes its entry at the offsets the game's own drawer reads (`ui/center.new`,
`main`, `second`, `sound`, captured by the probes `@ui/CenterDraw*`; `tools/sigport/tests/test_xp_line.py`). The
entity screens take each HUD screen and the client view's fields by name from kiln.types (`keen::HudScreenType`,
`ClientInteractionOffer.isOffered`, `InteractionLock.requiredItem`/`requiredPermission`,
`ClientInteractionLock.itemUsed`), and the server's check (`ui.entity_check`) captures the lock flags, the spark code
and the event walk's layout (`ui/EntityCheckSpark`, `ui/EntityCheckEventWalk`); its track stride, which only an
addressing mode's scale holds, is a fixed value pinned by `ui/EntityCheckTracks`' pattern.

When a value cannot come from the build yet, check it against the build's own answer where it is used, and turn off
only what needs it, with a reason (`offset == 0x28` right after `api->constant(...)` refuses a build whose cell moved).

Since 0.2.0-dev.32.15, the first items-service literal batch uses `@items/InventoryTxInit.accessors` to capture the
transaction's attribute registry, owner, selection and empty-state locations, and
`@items/InventoryRemoveItems.emptied` for the removal record's emptied-slot byte. The service shares the existing
`items/op.*` captures with its transaction readers and station-fill ledgers. `items.transaction` lists the accessor
probe and captures; a missing or disagreeing one holds it. The op-record captures are not in `items.transaction` (some
come from `items.received`'s probes): the service checks them itself and, when one is missing or outside the record,
refuses only the op-list readers with a reason, so a lost op capture never takes moves, transfers or payments down.
The service also rejects fields outside the captured transaction/record size.
`native/services/items/tests/transaction_layout_sigdb_test.py --exe <static-copy> ...` checks historical value parity
and both kinds of lost anchor without running the exes. Hook-installation literals are not
part of this batch and must retain their existing qualification until migrated separately.

Since **0.2.0-dev.32.15**, `server.d/pr-s5-repl-layout.json` captures replication reader layouts (shared with the
client). The `@repl/literals.*` probes are dependencies of the exact features that read them, and of no other; a
probe's missing or ambiguous anchor holds those features even if another old binding still resolves. The state-map
probes are anchored in items' hash-map readers, so they are inputs of `repl.filter` and `repl.loopback` only, never
`repl.observe`: without them kiln.repl refuses `peer_entities` alone. The watch template pointer reuses
`spawn/record.template`, which is no feature input either (send watches and captures refuse alone). The runtime
rejects invalid captured displacements and state-index regions outside its scratch. When porting, run
`native/services/repl/tests/layout_sigdb_test.py --exe <copy>` for each supported executable; it checks
historical-value parity and that each lost anchor holds exactly its readers, without installed-game defaults.
The second items batch captures station payment/fill fields from InventoryTxInit, player-source fields from
BaseStockForPlayer and its permissions accessor, the cost-stack count from InventoryPay, and recipe-result argument
fields from RecipeApply's requirements checker. These are independent service-local layout checks, except the recipe
requirements, which belong only to `items.recipe`, and the player-record fields, which the four link features that check
a link's player (`crafting.sources`, `items.lock_sources`, `crafting.respec_sources`, `crafting.build_sources`) list.
Do not add their dependencies to `items.transaction`, `stations.read` or the shared `stations.fill` primitive: those
also serve unrelated readers. Every capture has a reader, and every layout query follows that reader's own feature
check. The negative tests in
`native/services/items/tests/station_layout_sigdb_test.py` require the exact feature set held by each lost probe;
`station_layout_runtime_test.sh` checks reader-local refusals, independent groups and that disabled features query no
layout constants. The all-build value and existing-feature parity proof is separate from these negative cases.

Since 0.2.0-dev.32.15 kiln.knowledge's quest builders (`native/services/quests/questbuild.cpp`) read every layout they
write by name: five tables (constants, sizes, fields with the width Kiln reads, base classes, enum values) resolved
through kiln.types once all services are loaded, plus `quests/blob.count`, the `BlobArray` count's offset captured
from the game's `StaticWorldFind` / `StaticPlayerFind` (`@quests/StaticFind.blob`, two strategies). The capture is
no feature's input: a row that does not resolve turns off only the parts that use it, with the row named, and
`quests.knowledge` stays on. Without the capture that is every part with a `BlobArray` or `BlobString` (knowledge,
journal, NPC roster, template, dialogue line, knowledge query; kiln.knowledge's object lists), not the dialogue events
(flat records). The Mother Flame's two captures (`@players/AttrFind.result`, `@players/AttrInfo.slot`)
are inputs of `quests.flame` alone, the feature of their only reader (flame.cpp). `native/services/quests/tests/
quest_layout_types_test.py --exe <static-copy> ...` parses the same tables, resolves each row on each exe as
`kiln_game_enum.hpp` does, checks every build gives one value equal to the host tests' fixture
(`tests/quest_layout_fixture.h`) and the replaced literal, and that each lost capture holds exactly its features
(the blob capture none, a flame capture `quests.flame` and nothing else).
Since 0.2.0-dev.32.16, kiln.combat's first literal batch follows both routes by who reads the value. The HitCandidate's
entity fields are read by the hit hooks, which install at boot before kiln.types is available. So sigdb captures them
(`@combat/HitConclusion.entities`, the five `combat/hit.*` entity constants), and they are inputs of `combat.hits` only.
The transforms a damage request writes, Kiln's WorldTransform view and the HitEventFlags bits are read by kiln.types at
`on_ready` (`native/services/combat/reflected_hit.h`); a missing name turns off only damage requests, transform reads or
that bit. `native/services/combat/tests/hit_fields_sigdb_test.py --exe <static-copy> ...` checks the values and that a
lost probe holds exactly `combat.hits`; `tests/reflected_test.cpp` checks the reflected part over a fake kiln.types.
Skill-screen records (since 0.2.0-dev.32.16) illustrate narrow dependencies: the existing map captures feed the reader
and writer, while `skills/ui.rec_low` is needed only by the shadow-node screen writer. It is checked there, after the
screen hook's own feature check; it is not an input of `skills.shadow` or the read-only client view. A missing write
capture leaves the other skill features unchanged. The static regression removes each record/map probe and checks the
exact feature-state differences; the host fixture removes each writer capture before a write.
Since **0.2.0-dev.32.16**, the scrolling pause menu (`ui.menu_scroll`, `client.d/ui.json`) takes the layout of the
blocks it fills from the game's own list scroll view: `@ui/InfoScroller.scrollbar` captures the frame slots where the
recipe-info list builds its scroll parameters and scrollbar (`ui/list.*`; each field is its store's slot minus its
block's slot), `@ui/ScrollParamsInit.end` and the bar copy's last store give the two blocks' sizes, and
`@ui/UiVStack.frame` and `@ui/ScrollLayoutBegin.frame` give a frame builder's node, the builder's size and the scroll
layout's size. These probes and constants are inputs of `ui.menu_scroll` alone. `menu_scroll.h` refuses a field outside
its block, a block larger than Kiln's storage or split config halves; those checks run after the feature resolved, so
a capture sigdb lost keeps sigdb's reason. When porting, run `native/services/ui/tests/menu_scroll_sigdb_test.py --exe
<copy>` for each client: it checks that every derived value equals what 0.2.0-dev.32.13 compiled in, and that losing any
one probe holds `ui.menu_scroll` and no other feature.
In the same release the character preview's stock factory call and target description (`preview/factory.*`,
`preview/target.*` in `@preview/ClientCreate.factory`, `@preview/ClientCreate.result` and `@preview/StockTarget.contract`,
inputs of `ui.character_preview_backend` and listed in each measured build of its qualification) and the main-menu
footer's text object (`ui/footer.text_next` in `@ui/MainMenuFooter.next_line`, an input of `ui.menu_footer`) are laid out
from frame-slot captures the same way. The footer's window call is the named symbol `ui/MainMenuFooterWindowCall`
(ui/MainMenuFooter's pattern with an `offset` at its last E8); it is optional and no feature's input, as Kiln keeps the
game's window call without it. `native/services/ui/tests/ui_layouts_sigdb_test.py --exe <copy>` checks those values and
lost probes per client.

### The lint (`tools/gate/game_values.py`, check stage `values`)
`tools/check.sh` scans the code that binds game memory for literals that look like game values: the native core services,
services and plugins (ShroudLink's Rust too), the managed services and Kiln.Game, and since 0.2.0-dev.32.18 the mods in
the repo (`mods/`: Kiln.Admin and the bundled samples); tests (`mods/tests` too), cook tools, the C ABI headers and
generated files are out of scope. It flags displacements (`p + 0x104`, `info[0x104]`, `rd32(d + 8)`,
`rd<uint32_t>(info, 0x674)`, `.add(0xa0)`), layout constants and game-struct size checks (`kDynamicAggroSize = 0xb20`,
`static_assert(sizeof(WorldTransform) == 56)`), enum numbers next to a game enum's name (the names come from the
reflection dumps in `sigdb/types/`; an enum body or a constant list over several lines counts by its first line and the
comment above it, and a block of constants with no blank line between them by the comments above all of them),
SHA-256s, link stamps and Steam build ids in code, and byte patterns: four or more byte literals in a row, or a pattern
string like `"48 8B ?? 05"`. Since 0.2.0-dev.32.18 it also flags HUD screen and UI state numbers wherever they are
compared, by the name compared and whatever the comments say (`Data.HudScreen == 4`, `hud != 22`, `screen.Hud is 1 or 4`,
the `case 4:` labels of a `switch (s.hud_screen)`, the arms of a `screen.Hud switch { .. }`; 0, no screen, is not one;
literal `HudScreen==4`), and decimal numbers (`0.01f`, `3f`, `1.5`, or a whole number given to a float declaration) in a
statement about the game's data: its own comment or the comment right above it (in a run of declarations, the nearest
one above) says "the game" or names a `keen::`/`ecs::` type, or its code names one or a game enum. Ordinary math (0,
0.5, 1, 2, 10, 100, 1000, angles, 255, tolerances of 0.001 and below, pi, powers of two from 256) and constants named as
limits are not flagged. Kind `float`, literal `name=value` for a constant (`kCreep=0.15f`), else the number. Kiln.Admin's
creature_stats compiled in the game's 0.01 per level and 3 points per level in 0.2.0-dev.32.17; the stage saw neither
(mods/ was not scanned, and decimal numbers were not checked). Comments and message strings are not scanned. Any hex constant counts as a layout value
unless its name says it is a limit, version or magic number, or it has 8 or more digits (a hash): Kiln's own flags read
better as `1u << n`, which counts only under a game enum's name. `python3 -I tools/gate/game_values.py --list` shows every hit and its standing; `--json <file>` writes them.

A new value **fails the stage** (owner, 12-01). For an emergency hotfix, `KILN_GAME_VALUES_WARN=1 tools/check.sh` (or
`game_values.py --warn`) prints the findings and passes; the next patch sources or exempts them.

### Exempting a value
Only when it is not a game value, or a reviewed one that stays. Two ways, both reviewed like code:
- **In the code**, a trailing `// kiln-game-value: <source or reason>`, or a comment line of its own right above the
  statement. It covers that one statement: a declaration or call over several lines up to its `;` (so a whole byte
  array), an enum up to its closing brace, one row of a table, and of `if (...) {` only that line, not the block:
  ```cpp
  if (offset != 0x28) return false;  // kiln-game-value: sigdb tools/cost.cell (the build's capture, checked here)
  // kiln-game-value: not a game value: the rel32 jmp Kiln writes into its own trampoline
  constexpr uint8_t kJmp[] = {0xe9, 0x00, 0x00, 0x00, 0x00};
  ```
  The text starts with `sigdb <name>`, `kiln.types <Type.field or Enum.Name>`, `record <field>` (checked against that
  source), `not a game value: <why>`, or `kept: <why and who reviewed it>`.
- **In `tools/gate/game_values.tsv`**, one row per file, kind and literal: `path<TAB>kind<TAB>literal<TAB>count<TAB>reason`,
  the literal as `--list` prints it, the count how many times it may appear in that file (one more fails). The reason
  starts with `pending <proposed source>`, `not a game value: ...` or `kept: ...`. `path<TAB>*<TAB>*<TAB>*<TAB>not a
  game value: ...` exempts a whole file (an embedded image). The file was seeded with the 12-01 inventory, so the stage
  passed on the 0.2.0-dev.32.7 head; its `pending` rows are the values still to move, each with its proposed source and
  its item in the inventory (`GV-NNNN`).
  When a value moves, delete its row or lower its count: a row found fewer times than its count is listed as stale (the
  stage shows it without failing), and its spare count would let a new use of the same literal in that file pass. Rows
  are keyed by file, not line, so moving code inside a file changes nothing; renaming a file means renaming its rows.

## Limits
- Static evidence only. The gate's tests are the runtime check, and they cover what they cover.
- A fixed constant nothing captures cannot be ported. Prefer typed holes over `"value"`.
- A function the game rewrote (the client's WeatherUpdate) comes out at low confidence: by design it goes to a
  human.
- The gate tests data from the new game install. With `--dry-run --new-exe`, the copy has the instance's game data
  next to another exe.


## Porting mod signatures

Authors can submit a fragment in a [Kiln issue](https://github.com/frostdev-ops/kiln/issues/new). Include the runtime mod ID, its shipped `sigdb/client.json` or `sigdb/server.json`, the Steam build
that resolved it, and what each entry or mid-hook site does. A mid-hook submission should identify the selected
instruction, registers and typed operand holes that the callback needs. Use the exact shipped fragment and
establish its behavior before approving a candidate.

Run the mod porter with local copies of the two game executables. It also accepts repeatable
`--fragment MOD-ID PATH` arguments for author submissions. It reads any override for the older executable
from `sigdb/mods/` by default. Use `--previous-mods DIR` to point it at a different copy of that tree and
`--core-defs PATH` for scoped patterns that need a different set of core definitions.

```sh
python3 tools/sigport/mod_port.py --side client --old OLD --new NEW --mods-root ~/Work/kiln-mods --out OUT
```

Review `mod-port-report.json` and reject any candidate whose site or operand contract is uncertain.
For typed hooks the report includes the old and new ABI fingerprints and flags descriptors that need review.
A ported address can still have a descriptor that the runtime refuses for typed hooks.
Exit status 1 means some symbols need review and the output file contains only the candidates that passed.
Put the reviewed `mods/<side>/<exe-sha256>.json` under the repository's `sigdb/` tree. Staging includes the
file in the `sigdb-client` or `sigdb-server` component. A data-only game-build update can install the same
file under the deployed `kiln/sigdb/` tree. To create a standalone ZIP from a commit containing a reviewed
override, set `side` and `sha` to that side and executable SHA-256.

```sh
git archive --format=zip --prefix=kiln/ -o "sigdb-$side-$sha.zip" HEAD "sigdb/mods/$side/$sha.json"
```

Extract the archive into the game directory. A runtime with mod port support reads it on its next launch.

The format 1 document contains `side`, `exe_sha256` and a `mods` object. Each mod ID maps to its qualified
symbol names, with a list of `find` strategies as the value of each name. Each release strategy must be unique
across executable `.text` and may contain a site `offset` and namespace-qualified typed operands.
A target named only by a mod's `rel32` hole can also receive its own port. The tool builds a unique instruction
pattern at the resolved target in the old executable and ports it with the other entries. A fallback must preserve
the operands of a shipped strategy, including their signed, unsigned or address meaning. Each extra operand must
already be declared by the installed mod. A restored scope can make the mod's original pattern win.
