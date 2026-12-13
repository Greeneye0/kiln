# Kiln Doctor (the launcher's Doctor page)

0.2.0-dev.33. Kiln Doctor checks a game for the problems past support cases had and offers the fix for each. It is
mechanism only: it detects, explains and offers. Nothing changes without the player's yes, and nothing it does needs
administrator rights or lowers a protection (no antivirus, Windows security, SmartScreen or UAC setting is read or
written).

- Logic: `crates/kiln-manage/src/doctor/` (`mod.rs`: checks, repairs, undo, history; `depot.rs`: Steam's depot
  manifests). Tests on temp-dir fixtures: `doctor/tests.rs`.
- Launcher: `launcher/src-tauri/src/commands/doctor.rs` (`doctor_scan`, `doctor_repair`, `doctor_undo`), the page
  `launcher/src/pages/DoctorPage.tsx` (`/doctor`, header word "Doctor" after Logs), MCP tools in
  `launcher/src-tauri/src/mcp/` (mcp.md).
- Where the cases come from: the catalog of past reports and cases (dev33 `out/launcher-doctor/CATALOG.md`, private).

## What it checks

`doctor_scan(gameId)` reads only. Each finding has a stable `id`, a `check`, a `level` (problem, warning, info), English
`title` and `text`, `args` for the page's own words, and its `fix`.

| Finding id | What it means | Fix (`fix.kind`) |
|---|---|---|
| `game-data-not-steam` | The client's `enshrouded.kfc` / `enshrouded.kfc_resources` are not the files Steam installed (size, and SHA-1 for the small header file, against the depot manifest of the installed build in Steam's `depotcache`), and the clean copy (`.kfc.bak` / `.kfc_resources.bak`) is missing or not Steam's either. Without a readable manifest it falls back to ShroudForge's own record of its last start when that says its clean copy cannot be used. ShroudForge and EML mods cannot load | `doctor`, action `steam-verify`: opens `steam://validate/<app>`. Kiln changes no file. The record is `waiting` until a later check finds Steam's files; no Undo |
| `outside-loader-<engine>` | Another loader's own loader (EML, ShroudForge, GreenEye, Flame, Shroudtopia, SET, Enshwick, the DLL mod loader) is next to the game under a proxy name or in chain.ini's `[chain]`, while the profile has that kind's mods: Kiln's adapter steps aside and those mods do not load through Kiln. On Windows always; under Proton/Wine only when the plugin's state says it stood aside at the last start. Never Kiln's own `dinput8.dll` slot (that is `kiln-files`) and never a modified EML loader with code of its own (Holster Toggle's `dbghelp.dll`) | `doctor`, action `set-aside-loader`: moves the file into `kiln/doctor/backups/<record>/files/` and switches its `[chain]` lines off. Undo |
| `chain-missing` | `kiln/chain.ini`'s `[chain]` or `[late]` lines name a DLL that is gone (relative paths under `kiln/`; absolute paths only on Windows). `[profile]` is rewritten at activation and left alone | `doctor`, action `chain-off`: a `; ` in front of each such line. Refused for a chain.ini that is not plain UTF-8 text. Undo |
| `kiln-files` | Kiln's files against its receipt: another DLL at `dinput8.dll`, files missing (often an antivirus), files changed | `runtime-repair` (Runtime's Repair: `runtime_install` of the installed version) or `switch-from-shroudforge` (ShroudForge's loader took `dinput8.dll`: Runtime's own dialog). Blocked when the install state's `repairBlocked` says so |
| `unlisted-mods` | Mods in the game folder the profile does not load (`found_scan`'s `off`) | `page` `/`: Play's list adds each one |
| `kiln-update-needed` | Mods of the profile need a newer Kiln than the game has | `runtime-update` to `upgradeAvailable`, else `advice` (update the launcher) |
| `steam-prefers-system32` | Windows: the running steam.exe has "prefer System32 images" (kiln#241) | `advice`: exit Steam, start it again, Play |

A fix that needs the game closed is `blocked` while the game runs or Steam updates or checks its files.

## Repairs

`doctor_repair(gameId, findingId, token)` runs only Kiln Doctor's own repairs (`fix.kind == "doctor"`), and only the
plan the player saw: `token` is the fingerprint of the previewed fix (its files' names, sizes and hashes, its lines).
If anything changed since, it refuses (`conflict`) and the page checks again. Every repair:

- refuses while the game runs (`game_running`) or Steam updates it (`steam_updating`);
- holds the game's lock (`kiln/state/cook.lock`), as cooks, installs and starts do;
- checks each file's SHA-256 against the preview before it moves it, and puts back what it moved when a later step fails;
- is recorded in `kiln/doctor/history.json` (`{format: 1, records}`, newest first, at most 50): id
  (`<UTC stamp>-<action>`, also the backup folder's name), action, finding, when, who asked (`launcher` or `mcp`),
  state (`done`, `waiting`, `failed`, `undone`), a sentence, the changes, the moved files (`from`, `backup`, size,
  sha256), chain.ini's text before and after, when it was undone and the error of a failed one.

The launcher's own repairs are not run by `doctor_repair` (it refuses them): the page runs Runtime's Repair and update
through their own flow (`shell/runtimeChange.ts`), and opens a page for a page fix.

## Undo

`doctor_undo(gameId, recordId)` puts back what a `done` repair changed, all or nothing:

- a moved file only where its name is free again and its backup still has the recorded bytes;
- chain.ini only while it is still exactly the text the repair wrote.

Otherwise it refuses (`conflict`) and changes nothing. The emptied backup folder goes; the record says `undone`.

## The page

`/doctor` lists the findings worst first, each with a state word, plain words and its button: Fix (a confirm that
lists what changes, whether Undo is possible, and that the game must stay closed; a spinner while it runs; then a new
check), Open Runtime or Open Play, or numbered steps. "Check again" looks once more; while a Steam check waits, the page
looks every 15 seconds. Repairs lists the history with Undo where it can. The page's words are in `doctor.*` (en; the
other locales carry the English words until they are translated).

## MCP

`doctor_scan` (read), `doctor_repair` and `doctor_undo` (destructive: `confirm: true` and the player's Yes in the
launcher's popup, which lists each change; the repair runs the token of what the popup showed, never one the assistant
sends). See mcp.md.

## Support report

The report carries `game/kiln/doctor/history.json` (Settings group, "doctor") and an Info finding `doctor-repairs`
naming the newest repairs (when, who, action, state). support-report.md.

## Later (not in v1)

From the catalog's later list: the overlay start guard, the Proton DLL override, a mod-crash bisect, Crucible pack
repair, linking RestoreDataOffer (Logs > Engines) here, servers (SteamCMD validate), and the administrator-only
Windows settings (KnownDLLs, IFEO, AppCompat): those stay notes for the player, never repairs Kiln runs.
