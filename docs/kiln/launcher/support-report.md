# Support reports

When mods don't load, one file answers the questions a maintainer would otherwise ask over several posts: which Kiln,
which OS and Proton, which game build, what is in the game folder, what the profile loads and what the last start did.

- **Kiln Launcher:** Logs, "Support report" (above the tabs; also with no game found yet, and on a server's Logs page).
  "Save report..." first shows "What's in this report" (below), then asks where to save `kiln-report-<date>.zip`;
  "Copy summary" copies a few lines for a forum post.
- **kilnctl** (servers, manual installs): `kilnctl report [NAME] [--dir D] [--out FILE] [--print] [--contents]
  [--exclude PATH|other-mods ...]`. `NAME` is an instance; `--dir` a server or client folder; neither: the client
  Steam knows. `--print` writes `summary.txt` to the terminal instead of the zip; `--contents` prints what the report
  holds (each file by group, its size and what was replaced in it, as "What's in this report"); `--exclude` leaves
  out another mod's file by its path in the zip (`game/BuildingTools.log`, repeatable) or `other-mods` for all of them,
  and refuses Kiln's own files with why.

Both only read. Nothing is written to the game folder, Steam's files are only read, the game may be running.

Code: `crates/kiln-manage/src/report.rs` (`build`, `redact`, `write_zip`, `contents`), the Tauri commands `report_save`,
`report_preview` and `report_summary` (`launcher/src-tauri/src/commands/logs.rs`),
`launcher/src/components/SupportReport.tsx` and `ReportContents.tsx`, `runner/kilnctl/src/report.rs`.

## What's in this report

(dev.29.22) A player declined to send a report because it held "a little too much personal information". Before a
report is saved or sent the launcher now shows what it holds, built exactly as it will be written (`report_preview`,
`report::contents`; nothing is written):

- the files, grouped as **Kiln's logs** (summary.txt, report.json, Kiln's logs, the crash report, the launcher's logs,
  the game's own log),
  **other mods' logs** (every file `report::excludable` says is another mod's or tool's: Building Tools, ShroudLink,
  Auto Loot Plus, XHL-Core, Greeneye, OptiScaler's log and settings, each mod's own logs from its data folder, and any
  file `report::file_kind` does not know),
  **settings** (Kiln's state files, the profile, chain.ini, kiln.json, the receipt) and **folder listings**;
- each with one plain line on what it holds (`file_kind`'s name, the launcher's `reportContents.about.<name>`), its
  size, and how often each replacement stands in it ("Replaced: your home folder (169 times), player names (3
  times)"; summary.txt's own "Left out" section, which names every token once, is not counted);
- **View summary.txt**, and the "Never in a report" list (`report::NEVER_COLLECTED`, the items of summary.txt's "Left out");
- a **Leave out** box on each other mod's log, and one for all of them. Kiln's own files, the settings and the listings
  have none: support needs them to see what went wrong (the group says so). Redaction cleans every file the same
  way, but it cannot know everything another mod writes, which is why those are the ones a player may leave out.

`ReportInput::exclude` takes zip paths or `other-mods`; names of files that cannot be left out are ignored. A file
left out is still read and redacted (for the preview, `Report::left_out`) but is never in the zip and takes none of the
7.5 MiB budget; summary.txt lists it under "Left out by the player (other mods' own files)" and report.json as
`leftOut`.

- **Save report...** opens "What's in this report" as a dialog: Save (then the file dialog), Cancel (nothing written).
- **Send to Kiln support**: the check step says what the zip holds ("1 file left out. Replaced: ...") and "What's in
  this report" opens the same view inline; a change prepares the report again (`community_report_prepare` with
  `exclude`), and Send waits for it, so it always sends the report as the boxes are.
- **Steam Deck**: the check step's "What's in this report" row opens the list with the pad: each file a row, A leaves
  another mod's log out or puts it back, "View summary.txt" opens it in a scrollable dialog.

## What is in the zip

| Path | What |
|---|---|
| `summary.txt` | readable in a post: findings, then the system, the game, Kiln in the game, the profile, the last start, sections that could not be read, the file list, what was left out |
| `report.json` | the findings and the unreadable sections as JSON (`{format, written, tool, findings: [{id, level, text}], errors}`) |
| `game/kiln/logs/kiln.log` | the last 1 MiB |
| `game/kiln/logs/kiln.prev.log` | (0.2.0-dev.33.42) Kiln's log of the session before, when there is one: Kiln renames `kiln.log` to it at every start, so after a crash and a new start the crash's own log is here. The last 512 KiB in whole lines (`report::KILN_PREV_LOG_MAX`), redacted as Kiln's other logs; a link in its place is not followed. One line of summary.txt says which Kiln, from when to when and whether it stopped normally; no finding comes from it. Kiln's own: not one the player leaves out (`reportContents.about.kiln-prev-log`) |
| `game/kiln/doctor/history.json` | From 0.2.0-dev.33, Settings (`reportContents.about.doctor`) includes a redacted `{format: 1, records}` summary of known actions, finding IDs, callers, stored states and times. No paths, snapshots or free text from history are copied. `doctor-repairs` names the newest five. The launcher also supplies `doctor-offers` and `game-data-not-steam` when applicable. Read-only rechecks leave a Steam request stored as `waiting`. These optional findings and the attachment keep `report.json` at format 1. See [Doctor](doctor.md). |
| `game/enshrouded.log`, `game/logs/enshrouded_server.log` | (0.2.0-dev.32.24, bugs-1206 K1; full log since support-report-gaps) the game's own log, the client's in the game folder and a dedicated server's in its `logs/` folder, when present: included whole from line 1 to EOF up to 2 MiB (`report::GAME_LOG_MAX`), preserving startup headers, `'Receive building zones'` and the end of the run. Only a runaway log larger than 2 MiB is capped, keeping its first 512 KiB (`report::GAME_LOG_CAP_HEAD`) and last 1.5 MiB (`report::GAME_LOG_CAP_TAIL`) with a middle omission line between them. Redacted, the file stays within 2 MiB (`report::ENTRY_MAX`): when redaction lengthens it past that, it keeps its first lines within 512 KiB, the omission line and as many of its last lines as fit. Where less than that is left of the report's budget, it is cut the same way within what is left (its first lines within a quarter of it, the line `... (middle lines left out: the report's size limit; its first and last lines kept)`, its last lines), never losing its first lines, and summary.txt names it. Read once through pinned directories and a no-follow handle (hard links are refused too), after Kiln's logs, the crash report and Kiln's small files (see the budget below). Redacted as every file; the players the game's own join and leave lines name (in both the head and the 4 MiB tail scan) are replaced in every file (see Privacy). Kiln's group (`reportContents.about.game-log`): not one the player leaves out. Only the current file: a rotated copy of an earlier start's log is not read. A distilled graphics-only summary of the client's startup lines is also kept in `game/enshrouded-startup-graphics.txt` (next row) |
| `game/enshrouded-startup-graphics.txt` | (support-report-gfx, after 0.2.0-dev.32.25) a distilled summary of the graphics lines from the start of the client's `enshrouded.log`: the Vulkan devices the game found with their vendor ids (`[graphics] - vendor id     : 0x00001002`), the device it selected and its decisions about DLSS, XeSS and the other upscalers (`[graphics] Skipping DLSS on non-Nvidia GPU`, `[render] DLSS is not supported on this GPU!!`) (seen on a Steam Deck whose OptiScaler GPU spoof did not reach the game). Not a file of the game folder: Kiln builds it from the log's first 256 KiB (`report::GAME_LOG_HEAD_MAX`, read through the same pinned handle as the log itself, from the file's start even when the log is larger than the 4 MiB scan window), keeping only lines tagged `[graphics]`, `[render]` or `[vulkan]` (with or without the level and time group in front), the first 80 of them (`STARTUP_GRAPHICS_LINES`) within 16 KiB (`STARTUP_GRAPHICS_MAX`), then up to 20 more that name DLSS, XeSS, FSR or NGX (`STARTUP_GRAPHICS_UPSCALER_EXTRA`), so a verdict printed after the device's lines is not lost. The game's lists of Vulkan layers, instance and device extensions, the bullets of the device's features, each memory type and every device memory created or freed are left out (they run to hundreds of lines and say nothing of what the GPU is or what the game decided). A line is kept whole or left out: one longer than 1000 characters is left out, never cut. The first line says what it is and how many lines were left out. Only the client's log (a server draws nothing); no file when the first 256 KiB hold no such line. Redacted as every file (a path in a graphics line becomes `<home>/...`); Kiln's group (`reportContents.about.game-graphics`): not one the player leaves out. It goes in just before the game's log (since support-report-gaps; after it before), so a game log that takes the rest of the budget never cuts it |
| `game/kiln/logs/proxy.log`, `game/kiln/logs/eml.log`, `game/shroudlink_client.log` | the last 192 KiB of each, when present (a link in its place is not followed: the report says "a link, not followed"); the shroudlink addon's own log gets the same redaction as Kiln's logs and nothing more (see below) |
| `game/kiln/logs/tick-stats.jsonl` | the last 1 MiB (whole lines), when present: Kiln's step times per world and minute, rewritten at every game start (since dev.29); since dev.29.19 also each world's impact memory (`impact`; kiln.log warns at 50/75/90 % and names the programs that fill it: [../services/abilities.md](../services/abilities.md#impact-memory-watch)) |
| `game/XHL-Native-Plugin-Host.log`, `game/kiln/chain/<id>/XHL-Native-Plugin-Host.log` | (dev.29.18) XHL-Core's own log, when present, next to the DLL it runs as: the game's `dinput8.dll` (its author's instructions) or Kiln's copy of it for a Native mod of the profile (`kiln/chain/<id>/xhl-core.dll`, at most 4 such folders, each a Kiln mod id): which plugin folders it loaded, skipped or refused. The last 192 KiB of each, redacted as Kiln's logs; a link in the file's or the folder's place is not followed |
| `game/kiln/logs/greeneye-loader.log`, `game/greeneye/loader.log`, `game/greeneye/loader.second-copy.log` | kiln-greeneye's log and Greeneye Loader's own, the last 64 KiB of each, when present |
| `greeneye-mods/<id>/game/*.log`, `.../game/*.status`, `greeneye-mods/<id>/library/...` | each Greeneye mod's own log and status files, one zip folder per mod folder (`game`: its folder in `greeneye/`, `library`: a Library entry; one id may have both) (top level of its folder, at most 4 per mod and 12 mods, the last 64 KiB of each): a Greeneye mod writes what it found and patched only there (The Worst Map Mod: `unlock_map_markers.log`, `UnlockMapMarkers.status`). The folders are those `kiln/state/greeneye.json` names and those in `greeneye/`, read only inside `<game>/greeneye/` or the launcher's `library/greeneye/` (resolved, no links); any other folder is left out with a note (`greeneye-log-skipped`). Compared resolved, so a different spelling of the same folder is the same. Its settings (`.ini`) and data are not read |
| `game/OptiScaler.ini`, `game/OptiScaler.log` | (dev.29.18) only with OptiScaler in the game folder (`engines::optiscaler_in`): its settings as they are, redacted, at most 1 MiB, and the last 192 KiB of its own log when it writes one (`[Log] LogToFile=true`), each under its name on disk |
| `game/kiln/crash-reports/<newest>` | the last 64 KiB of the newest crash report |
| `game/BuildingTools.log`, `game/BuildingTools.prev.log`, `game/shroudlink.log`, `game/auto-loot-plus.log` | (dev.29.19) other mods' own logs in the game folder, when present: Building Tools' (this start and the one before), ShroudLink's core, Auto Loot Plus' native part. The last 192 KiB of each, redacted as Kiln's logs, added after Kiln's own logs and the crash report; a link in the file's place is not followed. Their settings (`BuildingTools.ini`) are not read |
| `game/AdvancedTerrainEdit/AdvancedTerrainEdit.log`, `game/AdvancedTerrainEdit/AdvancedTerrainEdit_crash.log` | (0.2.0-dev.32.18) Advanced Terrain Edit's own logs, when present, in its folder next to the game's exe (where ATE writes them wherever its DLL runs from, Kiln's Library too): whether its own Windows input hooks were on and saw the game in front (`Selection: mouse hook on`, `Blueprint: key hook saw Q down (game in front 1, ...)`), which Kiln cannot see ([../../re/input-ownership.md](../../re/input-ownership.md#mods-that-hook-the-mouse-themselves-advanced-terrain-edits-q--wheel-020-dev3218)). The last 192 KiB of each, redacted as Kiln's logs, read only when `AdvancedTerrainEdit` is a real folder (not a link or a junction) and the file not a link; its settings and blueprints are not read. Another mod's files: the player may leave them out |
| `game/shroudforge/logs/shroudforge-client.log` | Bounded, filtered startup evidence from ShroudForge's client log at its fixed in-root path `<game>/shroudforge/logs/shroudforge-client.log` only (client only; configured out-of-root `paths.logs` are never read). Read through pinned, non-following parent directories and file handle (symlinks, junctions, hard links, and ambiguous Proton case collisions are refused cleanly), scanning at most the last 192 KiB (`report::SF_CLIENT_LOG_SCAN_MAX`). Complete lines only; lines over 1000 characters, chat/messaging lines, credential/auth/JWT/URL-userinfo/webhook/private-key lines, and player/account chatter are always dropped before startup-relevance filtering; at most the newest contiguous 160 startup lines within 32 KiB after redaction (`SF_STARTUP_MAX_LINES`, `SF_STARTUP_MAX_BYTES`) are kept via `report::redact`. Excludable under **other mods' logs** (`FileGroup::Mods`, `shroudforge-log`): leaving it out omits both the zip file and the `ShroudForge log:` summary line. |
| `mod-data/<id>/*.log`, `mod-data/<id>/*.log.old` | (0.2.0-dev.32.3) each enabled Kiln or native mod's own logs in its data folder (`Context.DataDirectory`: `<data root>/<id>/`, the data root being the profile's `dataDir` when it has its own data folder, else `kiln/data`; Kiln Auto Loot's `kiln-auto-loot.log` is one such file). Mod logs are found also when the game folder's path is in the `\\?\` form (0.2.0-dev.32.9). Only `*.log` files directly in that folder, newest first, then a rotated `*.log.old` while there is room; at most 2 files of 12 mods, the last 128 KiB of a `.log` and 64 KiB of a `.log.old`, 1 MiB for all of them together, counted in bytes read (`report::mod_data_logs`). Each file is read once, through one handle opened without following a link, and never more than its tail's size even while it grows. Never a subfolder (`worlds/`, a mod's own data), never any other file in it (saved data, settings), never `worlds/`, `characters/`, `kiln-admin/`, `kiln-network/`, `kiln-players/`, `kilnwarden/`, `kiln-webadmin/` or Kiln's own `kiln.*` folders (tokens, server keys, bans, web panel accounts), compared as Windows opens names (case ignored, trailing dots and spaces dropped: the id `kiln-admin.` is refused), never a disabled mod's folder; neither the folder nor a file is followed through a link or a junction ("a link, not followed"), a file with more than one name (a hard link) is not read, and the folder must lie directly inside the data root once resolved, under the mod's own id. The data root itself must be one Kiln makes (`kiln/data`, Copy mode's `kiln/profiles/<pid>/data`, the launcher's `<data>/profiles/<pid>/data`; a path with `..` or a network path is never opened): another `dataDir` is named in the report's errors ("none of Kiln's data folders") and none of its logs is read. Redacted as every file, and the players these logs name in Kiln's line shapes are replaced in every file. Positions (game coordinates) in these lines stay. Other mods' files: the player may leave them out (`reportContents.about.mod-data-log`) |
| `game/kiln/state/*.json`, `game/kiln/state/overlay-start.guard` | every state file (boot, mods, native, last-server, hooks, each engine's), at most 1 MiB each, in name order; `boot.json`, `mods.json`, `native.json`, `progress.json`, and `registry.json` when it is at most 256 KiB on disk, go in first, before the game's log, with the files of the next row (since support-report-gaps); (KR-8AF9) the overlay crash guard's one-line record ([../ui.md](../ui.md#overlay-startup-crash-guard)) |
| `game/kiln/profile.json`, `kiln/chain.ini`, `kiln/kiln.json`, `kiln/.install.json`, `dinput8-chain.ini` | as they are, redacted, before the game's log (since support-report-gaps; after the state files before); a link in a file's place, and a state file that is a link, is not followed ("a link, not followed") |
| `launcher/launcher.log` | the last 192 KiB of `<data>/logs/launcher.log` |
| `launcher/game-start.log` | (dev.29.17) a game that starts directly: the last 192 KiB of `<data>/logs/game-start-<installId>.log`, the umu-run, Proton or Wine output of its last direct start ([custom-game-folders.md](custom-game-folders.md)) |
| `listings/game-folder.txt` | the game folder's top level: type, size, modified, name |
| `listings/kiln-folder.txt` | `kiln/`, two levels deep |
| `listings/mod-folders.txt` | each engine's mods folder (`kiln/mods`, `kiln/native`, `kiln/plugins`, `emf/mods`, `kiln/eml/mods`, `mods`, `greeneye`, `shrouded_engine_tweaks/mods`, ShroudForge's, `shroudlink_mods`, `ember/mods`), two levels deep |
| `listings/shroudforge-folder.txt` | (0.2.0-dev.33.15, KR-GDZD/KR-9ADC) only when the game folder has a `shroudforge/` folder (found as Windows finds it, whatever the case of its name): its top level only, type, size, modified, name, at most 200 lines (`report::SF_FOLDER_LIST_MAX`). A standalone ShroudForge's files left there beside Kiln's own (`shroudforge-runtime.dll`, `shroudforge-updater.exe`, `version.json`, `config/`, `backups/`, `logs/`...) change what ShroudForge does after a game update, and support had to guess at them. Never a file's contents and never a level below (`config/` and `backups/` are one line each); a link in the folder's place is one line ("a link, not followed") and a link inside it is listed as a link, never followed. Names relative to the game folder, redacted as every file. A listing (`reportContents.about.listing`): not one the player leaves out |

All files together are cut at 7.5 MiB before compression (`report::TOTAL_MAX`, 6 MiB before support-report-gaps; the
zip is usually well under 1 MiB). They take it in this order: `launcher/game-start.log` and OptiScaler's files; Kiln's
own logs (kiln.log, proxy, eml, tick-stats, shroudlink_client, XHL-Core's); the newest crash report; Kiln's small files
(the state files `boot.json`, `mods.json`, `native.json`, `progress.json` and a `registry.json` of at most 256 KiB,
then `profile.json`, `chain.ini`, `kiln.json`, `.install.json`, `dinput8-chain.ini`) and the listings; the
startup graphics summary and the game's logs; `launcher/launcher.log`; `kiln.prev.log`; other mods' logs in the game folder; the other
state files in name order, the launch plans and EML's ownership records; Greeneye's logs; the mods' data-folder logs.
The order is the same for the same folder (the preview Save shows is the zip it writes). A game log that meets the end
of the budget loses its middle, not its first lines (the game-log row); any other file added after the budget ran out is
cut or empty, and named in summary.txt's unread sections. No one file is over 2 MiB once redacted (`report::ENTRY_MAX`,
the relay's limit for one file in the zip: it refuses the whole report otherwise; redaction can lengthen a text,
`<player>` for a short name and three bytes for a byte that is not UTF-8). A listing stops at 2000 lines. A file that
is cut says so in its first line.

The budget keeps under every limit of the relay (kilnbot `relay/zipcheck.mjs`, `docs/relay-api.md`): 8 MiB of entries
in all, uncompressed, summary.txt and report.json among them; 8 MiB for the zip as sent; 2 MiB an entry; 300 entries;
512 KiB for report.json. summary.txt stops at 192 KiB (`report::SUMMARY_MAX`, its first whole lines and a line that
says so) and report.json at 64 KiB (`report::REPORT_JSON_MAX`: its unread files, then its findings, halved until it
fits; summary.txt has them all), so all entries together are at most 7.75 MiB, and the 256 KiB left under 8 MiB holds
the zip's own bytes even when nothing compresses (headers and central directory of at most 250 entries, about 120 KB
with long names; deflate's stored blocks, 5 bytes in 64 KiB). A report holds at most 250 files
(`report::FILES_MAX`, summary.txt and report.json among them): one more is left out and named in summary.txt (Kiln.Host
writes a `kiln/state/mod-files-<pid>.json` at each game start and deletes the ones earlier starts left, so only a running
game's file stays; under Proton or Wine it deletes only those over a day old, since a game in another Wine prefix is not
visible to it). The largest of 130 real reports: summary.txt 17 KB, report.json 3 KB, a ratio of 12.6 (the relay refuses
over 50).

The launcher log records profile activation and Steam handoff with the resolved game id, host game folder,
profile file and Proton prefix. Deactivation also records its command or internal caller, the previous profile id
and the result (success or an error code). These diagnostics contain no mod settings or environment values;
the report redacts their paths in the same way as the other launcher log lines.

### summary.txt

- **System:** OS (Windows edition, version and build from the registry; on Linux `/etc/os-release` and the kernel), a
  Steam Deck (the launcher's own detection; kilnctl: DMI `Jupiter`/`Galileo`, SteamOS, `SteamDeck=1`). The Linux
  launcher adds how it draws its window (`Launcher:`) and (dev.29.18) WebKit's sandbox in this start and the probe of
  bwrap (`WebKit sandbox:`).
- **Game:** the folder (redacted), client or server, platform, Steam build, the Proton prefix, the compat tool from
  Steam's `config.vdf`, the Proton build that ran the prefix last (0.2.0-dev.33.1: its `config_info` names the build's
  files, whose `version` file names it, e.g. `proton-11.0-3`) and the prefix format from the prefix's `version` file
  (`11.0-100`, Proton's `CURRENT_PREFIX_VERSION`, not the release; before 0.2.0-dev.33.1 the report showed it as the version),
  Steam's launch options with whether the dinput8 override is needed and what the last start under Proton did with
  Kiln's `dinput8.dll` (not for a direct start), running or not,
  the exe's sha256 and whether `kiln/sigdb/builds/<side>/<sha256>.json` says Kiln verified this build. (dev.29.17)
  "Custom folder: yes" for a folder no Steam library knows, and "Start:" through Steam, or directly with the umu-run,
  Proton or Wine (and umu's Proton), whether it was automatic or the player's, and its `WINEDLLOVERRIDES`. A direct
  start reads nothing of Steam's: no compat tool (the prefix's Proton `version` instead), no launch options, and a
  start that did not load Kiln points at `launcher/game-start.log`, not at Steam's launch options.
- **Windows compatibility settings:** (0.2.0-dev.33.17) on Windows only: the Compatibility-tab values
  (`AppCompatFlags\Layers`, HKCU "this account" and HKLM "all users", read only, `compat_layers`) whose program lies in
  the game folder or is the Kiln launcher, one line each with the value's text (`~ HIGHDPIAWARE RUNASADMIN`), marked
  `<- runs it as administrator` when it has `RUNASADMIN`; "none for the game folder's programs or the launcher", or
  "could not be read" (HKCU only: an HKLM key closed to an account without administrator rights leaves out the all-users
  values without a word). Paths are redacted with the rest of summary.txt. Other programs' values are never listed.
  Nothing writes the registry.
- **Kiln in the game:** the install receipt, each DLL under a proxy name next to the game and what it is
  (`engines::scan_proxies`), the graphics tool next to the game (`Graphics tool:`, OptiScaler), (support-report-gfx) the
  upscaler files in the game folder, `kiln/chain.ini`. The upscaler files are named by `report::upscaler_files`: `nvapi64.dll`,
  `fakenvapi.dll`, `fakenvapi.ini`, `nvngx.dll`, `_nvngx.dll` (the game's own `nvngx_dlss.dll` is not one), the backups other
  tools make of the DLLs they replace, `*.dll.b` (Decky Framegen's `fgmod.sh`) and `*.orig.dll`, and (0.2.0-dev.33.1) every name
  Kiln's graphics tools step aside for there: the FidelityFX and XeSS DLLs of `game::UPSCALER_FILES` (the game's own
  `libxess.dll` included: its size tells the copy Kiln knows, 77,795,704 bytes, from another), `sl.interposer.dll`,
  `EnshroudedVKFG.ini` and `dlsstweaks.ini`; in any case, directly in the game folder. Each is one line, `<type> <size in bytes> <modified, UTC> <name>` as in `listings/game-folder.txt`, the first 40 by
  name and "... and N more"; "Upscaler files: none found" when there are none. Names, sizes and times only: never a file's
  content, and none of them is a file in the zip (a link is listed, not followed; a folder of such a name is not). The names go
  through the same redaction as the rest of summary.txt. Why: the game offers DLSS only when its Vulkan GPU reports NVIDIA's
  vendor id, so another tool's leftover `nvapi64.dll.b` or `nvngx.dll` is what a graphics support thread asks about first.
  (0.2.0-dev.33.15, KR-GDZD/KR-9ADC) ShroudForge's folder: the first 16 lines of `listings/shroudforge-folder.txt`
  (`report::SF_FOLDER_SUMMARY_MAX`, then "... and N more lines"), or "ShroudForge's folder: none" when the game folder has no
  `shroudforge/`, so a standalone ShroudForge's `shroudforge-runtime.dll` or `shroudforge-updater.exe` left beside Kiln's
  own shows at once.
- **Profile:** `kiln/profile.json`: name, generation, drop-ins, each mod (kind, id, version, on/off).
- **The last start:** `proxy.log` (when `kiln/logs/proxy.log` starts with `Kiln proxy ...`: version, pid, local time, and proxy stage such as `entry gate installed`), `boot.json` (Kiln, side, hooks, policy, profile mode, safe idle, chain, plugins, errors),
  the overlay crash guard's record in words (`Overlay guard:` phase, the overlay's start stage it last reached, earlier closes:
  "trying, stage device seen" with the game not running is a start that ended after the game made its Vulkan device),
  `mods.json` (flagged stale with its mod list omitted when `bootId` differs from `boot.json`, when `.NET` failed at the last start, on PID mismatch, or when written before the last boot began) and `native.json` (each mod's state and reason), each engine plugin's state file (its state word and
  each mod's state and reason, read as on Logs > Engines), the last boot in kiln.log (`logs::boot_state`), one `kiln.prev.log:` line about the session before (Kiln's version, its first and last time, the file's time, "stopped normally" or "no line about a normal stop"), a concise `ShroudForge log:` summary line when `game/shroudforge/logs/shroudforge-client.log` has startup lines and is not excluded (marked older when it predates the last start by over 120 s), the newest
  crash report.

The overlay guard summary reads formats 1–5, using each format's stage numbers. An empty, incomplete, malformed,
unknown-version or oversized record (more than 512 bytes) says "a record this launcher does not read" on that one
line; a missing or unreadable file adds no line. The raw file is collected as Kiln state with the same redaction and
1 MiB cap as the other state files, even when the summary cannot read its format.

### Findings

Each is one plain sentence. `problem` explains why mods don't load, `warning` may, `note` is context.

| id | When |
|---|---|
| `not-installed` | no install receipt and no `dinput8.dll` (problem); Kiln's `dinput8.dll` without a receipt (note) |
| `proxy-not-kiln` | `dinput8.dll` is another engine's or an unknown DLL, with or without Kiln's receipt |
| `files-missing` | files of the receipt are gone (names them; the usual cause is an antivirus quarantine) |
| `files-changed` | files of the receipt have another sha256 (`install::modified_files`) |
| `install-blocked` | (dev.29.18, inbox 92) a problem: an install, update, Repair or rollback of Kiln in this game folder failed because Windows refused one of Kiln's DLLs or exes (access denied, os error 5, or a sharing violation, os error 32: an antivirus or another program; Windows Security's virus errors 225 and 226; `blocked::last_in_log`), as launcher.log says, and no install worked since: no later install, rollback or uninstall is done in the log, and the receipt is older than that failure or missing. A later refusal (the game was running) leaves it standing. Names the task, the time and the file. A launcher since 0.2.0-dev.29.18 writes the error's `{"blocked": ...}` detail into that line; an older launcher's line is read by its words (the path in the game folder and the os error) |
| `not-loaded` | the game runs and neither `boot.json` nor a current `proxy.log` is from this start (`launch::boot_is_current`); or the last launcher start (`<data>/installs/<id>.launch.json`) is newer than both `boot.json` and `proxy.log`; or the game has a log but Kiln wrote neither `proxy.log` nor `boot.json`. Under Proton without the dinput8 override the sentence names the launch option (`game::launch_options_info`) |
| `proxy-starting` | a note (`info`): the game is running now, `kiln/logs/proxy.log` proves Kiln's proxy (`dinput8.dll`) loaded in this start, and either Kiln's core has started or less than 60 s have elapsed since start without a fresh `kiln.log`/`boot.json` yet; avoids diagnosing a healthy slow startup as a hang or missing proxy |
| `proxy-boot-incomplete` | current `kiln/logs/proxy.log` proves Kiln's proxy (`dinput8.dll`) ran in the last or running start (running `>= 60 s` without fresh `kiln.log`/`boot.json` is a `warning`; entry gate failure or an ended start without matching `boot.json` is a `problem`), preventing false missing-proxy, antivirus, or missing-install blame. Names where progress ended (e.g. `entry gate installed`, failed entry gate, or later core start via matching `kiln.log`/`progress.json`), distinguishes older `kiln.log`/`boot.json`, lists other PE-confirmed loaders in the game folder without attributing causation from DLL presence alone, and states which logs and Doctor checks to inspect |
| `proton-override` | Kiln is in a Proton game, nothing says it failed, Steam's launch options have no dinput8 override, and it is needed: the last start under Proton did not load Kiln (the text names that start), or no start tells and the Proton build is not one known to load it (0.2.0-dev.33.1: a start that loaded Kiln without it raises nothing) |
| `unknown-build` | no build record for the exe's sha256 (a warning: "This game version is not verified by Kiln yet (build <8 hex digits>). Saves may not be safe and things may not work right."; the launcher on Play and in Settings says it without the hash, which is in its hover) or one that is not verified (the same warning) |
| `safe-idle` | boot.json's `safeIdle` |
| `own-loader` | an engine plugin's state file says it stood aside (`phase: aside`, `mode: self-hosted`, `steppedAside`) |
| `loader-in-folder` | another engine's own loader under a proxy name the game loads (EML's `dbghelp.dll`, SET's `powrprof.dll` ...): a warning on Windows (it always runs), a note under Wine/Proton (only with an override). Left out when that engine's plugin already said it stood aside |
| `mod-cook` | The last cook failed for an enabled mod on the current game build and mod version. The warning names up to five mod IDs. The tool output stays in the usual redacted state file. |
| `unlisted-mods` | mod folders in the game folder that the active profile does not load (drop-ins off for Kiln's kinds and EML; a `mods.<engine>` list for the compat-hosted engines; ShroudForge and SET always read their folders) and that the profile does not list itself |
| `sf-profile-missing` | ShroudForge found no exact game profile at the last start. The report names up to five skipped mods and the Kiln version that ran. This is a problem unless a different Kiln version is installed or Kiln was installed again since that start. In those cases a warning recommends restarting the game or server before testing again. |
| `sf-startup-failed` | ShroudForge's own record of its startup pass (`shroudforge/state.json` `assets`) says `failed` and is the last start's (`sf_startup::failure`: written in Kiln's last start by ShroudForge hosted or found there, not left by an earlier one): its words (redacted whole, then put on one line and cut), the switched-on mods that need the pass, and for the fault ShroudForge builds without the fix have under Wine and Proton (`os error 5`) what to change. (0.2.0-dev.33.15, KR-GDZD/KR-9ADC) When ShroudForge could not set its old clean copy of the game data aside ("ShroudForge Updater is unavailable, so the old asset backups were kept", or the Updater or Kiln's ShroudForge failed to move the pair: `sf_startup::KEPT_BACKUP_WORDS`), the way out names the files to move out of the game folder (`<stem>.kfc.bak`, `<stem>.kfc_resources.bak`, and `<stem>.kfc.baseline.json` and `<stem>.kfc.bak.integrity` when they are there; the server's own for a server), then a start from Kiln: no Steam file check, which leaves those files where they are. Steam's file check stays the way out when ShroudForge refused the game's own data files (its refusal ends with "Verify the game files in Steam"), after the move when both happened. The record's line is in summary.txt under "The last start" |
| `sf-mod-bundled-newer` | a note (`info` in JSON): a ShroudForge mod in `<game>/mods` has an older semantic version than the same exact, case-sensitive manifest id in `<game>/kiln/plugins/shroudforge/mods`, regardless of folder names. Text: `{mod_id} {installed_version} is older than the {bundled_version} Kiln brings.` Equal or newer versions and mods with no bundled copy are not findings. Missing or unreadable ShroudForge manifests are listed under "Not readable" instead; no mod files or switches are changed |
| `missing-content` | (0.2.0-dev.33.23) a world was loaded without things from mods it was saved with: which, by mod, and the folder of Kiln's copy of the world in the game folder. Without a copy it is a problem; why stays in `kiln.log` |
| `creature-room-low` | (0.2.0-dev.33.28) less than a tenth of the free creature templates or action sequences was left: how many, and which mods use the most. Also in a server's report |
| `effect-textures-full` | (0.2.0-dev.33.28) at the last start an effect's texture found no room in the game's effect texture pool: which, and the mods with the most. Some effects stay invisible. A warning. |
| `effect-data-full` | (0.2.0-dev.33.28) at the last start an effect found no room in the game's store for effect data: the first one left out, and the mods with the most. Some effects stay invisible. A warning |
| `program-room-full` | (0.2.0-dev.33.40) at the last start the game's list of effect programs was full and Kiln could not make it longer: how many programs of mods were left out, whose, and the mods with the most. Spells and buffs that need them do nothing in that world |
| `mod-failed` | `failed` in mods.json, native.json, boot.json's plugins, a chain entry `failed`/`missing`, or a mod in an engine's state file whose state says fail/error/refused; with the reasons |
| `hosted-mods` | a note: Kiln mods `skipped` in mods.json with `side 'server': loads while this client hosts a world`: they start with the player's own world (single-player or co-op), so `skipped` in the menu is expected (docs/kiln/client.md, "Mods and sides") |
| `hosted-off` | a warning: the same with kiln.json `"mods": {"hosted": false}`: they never start in this game |
| `clr-failed` | a problem: Kiln's `.NET` host (`Kiln.Host`) failed to start at the last start (`kiln.log` `[kiln]` `clr:` / `[hostfxr]` errors or `boot.json` `clr.started == false` with `clr.error`), so no C# mods or Kiln menus loaded (`mods.json` is flagged stale alongside it) |
| `world-writes-off` | a problem: kiln.log's last start says Kiln's own world write program (`kiln_world_writes`) was not made or not registered, so `World.Write` was off (`logs::boot_state`, `world_writes_off`); with kiln.log's words, and to update Kiln and the mods if the slots were full too |
| `world-programs-full` | a warning: world programs were refused at the last start because kiln.world's 64 slots were full ([ECS programs](../modding/ecs-programs.md)); names up to eight of them, a mod's declaration as `<mod id>/<key>` |
| `crash` | there is a crash report (the newest is in the zip) |
| `ioring-kiln-content` | (0.2.0-dev.31.29, KR-KZRX) a problem: the game's own `enshrouded.log` (its last 4 MiB, read for these lines; since 0.2.0-dev.32.24 the game log is in the zip too) shows the Windows 11 I/O ring ("Using IoRing for async io", "Using IO Ring API", "Enabled bypass io for file" or the ring's completion error) and has the fatal "error loading streamed texture mip tail" or the ring's end of file ("PopIoRingCompletion returned with error ... 0x80070026"), and kiln.log's last boot served content blobs ("content map rebuilt: ... + N Kiln entries", N > 0; with no boot in kiln.log, the ring on Kiln's `kiln-content.dat`). If the last start used Kiln's disk container, the report suggests trying `"assets": {"ioRing": "off"}` to load mods from memory. The error alone cannot identify the file that failed. For the old empty file problem, the report names the mods and the game's `--disable-ioring` launch option. Kiln 0.2.0-dev.31.29 added a fallback and 0.2.0-dev.33.20 uses a real file by default on Windows 11. With no boot in an untruncated kiln.log (or no kiln.log) and an installed version of 0.2.0-dev.31.29 or newer in `kiln/.install.json`, the sentence instead says Kiln did not start in this game session, so the game read Kiln's content as empty; it gives no old-version or update advice. If the report's last 1 MiB of kiln.log has lost the boot line, or the file cannot be read, this newer-version finding is left out: an incomplete log does not show whether Kiln started. The wording for 0.2.0-dev.31.28 and older stays the same. Windows 10, Proton and a start off the ring are never this finding |
| `allocator-fatal-startup-mods` | (0.2.0-dev.32.24, bugs-1206 K3) a warning: the game's own log (`enshrouded.log`, or a server's `logs/enshrouded_server.log`; its last 4 MiB) has the fatal "No allocator set in BaseDynamicArray", which the game hits while it sets up its game data (template infos), and ShroudForge's record of its last startup pass (`shroudforge/state.json` `assets`, `sf_startup::applied`) says `applied` with startup mods in `mods` (EML packs and ShroudForge mods that need the pass) for that side (`target`). The sentence names those mods with their versions and the pass's time, says the game failed while setting up game data they changed, and gives the test: switch them off, start once, turn them back on one at a time. The record is not tied to Kiln's last start (a start without ShroudForge, "Play once: without mods", runs on the same game data), but it requires a known side and a valid completion time no more than 2 minutes in the future. It is not used when the game's data files (`enshrouded.kfc`, `.kfc_resources`, or the server's) were written more than 120 seconds after the pass, including fractional seconds (a Steam update, file check or reinstall), or when the log predates that pass by more than 120 seconds. Unreadable timestamps cannot establish that relationship. With no such pass, no finding: summary.txt's "The last start" has a `Game log:` line that the log ends with the fatal. Not read in Kiln's interpreter mode, as `sf-startup-failed`. Not a proof of cause: the packs-off start decides |
| `server-usergroups-capital-keys` | (0.2.0-dev.32.2) a warning: a server's `enshrouded_server.json` has user group rights under the capitalised keys Kiln up to 0.2.0-dev.32.1 wrote (`CanKickBan`..), which the game does not read; the sentence gives the rights and how many groups have them alone (moved at the next start or save of the groups) or beside the game's own keys (the game uses those: check the groups on the Server settings page). Counts and rights only, never a group's name or password |
| `auto-loot-double` | (0.2.0-dev.32.3) a warning: Kiln Auto Loot (`kiln-auto-loot`) is on in the profile and another auto loot mod runs beside it: Auto Loot Plus (`auto-loot-plus`) or XHL Auto Loot (`xhl-auto-loot`) on in the profile (any kind: native, EML, XHL, Kiln), its own folder in the game's `mods/` that a loader runs (`AutoLootPlus`, `auto-loot-plus` or `XHL-Auto-Loot` holding a `mod.json` or `native-plugin.ini`, or a `mod.json` with that id; Auto Loot Plus Lite's settings folder alone runs nothing; only when the profile does not list the mod, else its switch decides), or `auto-loot-plus.log` in the game folder written at the last start (not before the start time on `kiln/logs/proxy.log`'s first line, its UTC offset taken from the file's own time; without that line, the file's last write less two minutes). Auto Loot Plus Lite is the native `auto-loot-plus` too. Text: both smash and loot the same things (XHL Auto Loot alone: both pick up the same things); turn one of them off. The shipped compat rules `auto-loot-plus-beside-kiln-auto-loot`, `auto-loot-plus-eml-beside-kiln-auto-loot`, `xhl-auto-loot-beside-kiln-auto-loot`, `xhl-auto-loot-eml-beside-kiln-auto-loot` and `xhl-auto-loot-xhl-beside-kiln-auto-loot` warn the same at activation and on the profile's Native page |
| `compat-run-as-admin` | (0.2.0-dev.33.17) a warning: a Windows compatibility setting above runs a program in the game folder (or the launcher) as administrator (`RUNASADMIN`). Names the programs (each once), says that a game running without administrator rights can't start a program set that way (Windows error 740), which stopped ShroudForge's Modloader and World Editor windows and its keyboard helper (`shroudforge\shroudforge.exe`) before 0.2.0-dev.33.17 (Kiln now starts them anyway), and for each value what to untick: "Run this program as an administrator" on the Compatibility tab, and for an all-users value under "Change settings for all users". It does not say how the game ran |
| `profile-invalid` | `kiln/profile.json` does not parse, or the last start found it invalid |
| `newer-mods` | Kiln mods of the profile built against a newer Kiln (`game::newer_mods`, the Play page's "Update Kiln") |
| `mod-built-for-older-game` | (0.2.0-dev.32.17) a warning: enabled mods of the active profile whose explicit native build list or Flame keys (without recipes) name only older builds (`mod_age::in_profile`). Names ids, versions and the metadata, followed by the current build id and exe build date, and "it may not work until its author updates it". No date-only guesses, no finding for unknown or incompletely read metadata. Known-issue entries match it by finding id. Never a declaration of a crash cause. |
| `optiscaler` | (dev.29.18) a note: OptiScaler is in the game folder (`game::graphics_tools`), with the file and what Kiln's overlay does next to it with its OptiScaler.ini (the Play page's words): steps aside with OptiScaler's own menu on or frame generation set, draws with `OverlayMenu=false`; (0.2.0-dev.31.25) drawn anyway, at the player's risk, while the game's kiln.json has `ui.overlay` "on" ("Draw Kiln's overlay anyway", `game::overlay_anyway`). summary.txt says the same in a "Graphics tool:" line under the proxies |
| `embervale-toolkit` | a note: the Embervale Toolkit is in the game folder, or probably is, with the file, the sign for "probably", and the names of up to eight files it switched off (`*.disabled-by-embervale` directly in the game folder, names only); Doctor's words ([engines.md](../engines.md#the-embervale-toolkit)). A `game-data-not-steam` note from Doctor names it too |
| `optiscaler-twice` | (support-report-gfx, after 0.2.0-dev.32.25) a warning: OptiScaler is installed more than once in the game folder: two or more files directly in it are OptiScaler by their contents (`engines::optiscalers_in`, the rule `optiscaler_in` uses, which stops at the first): under its proxy names (`dxgi.dll`, `winmm.dll`, `version.dll`, `dbghelp.dll`, `d3d12.dll`, `wininet.dll`, `winhttp.dll`) or as `OptiScaler*.dll` / `OptiScaler*.asi`. The sentence names each file (file names only, in name order), says more than one copy can run at the same time and they work against each other, and to keep one and remove the others. Seen once: OptiScaler was in both `dxgi.dll` and `version.dll` and both loaded, while the `optiscaler` note named only `dxgi.dll`. The `optiscaler` note stays, once. Another DLL under one of those names, or `OptiScaler.ini` alone, is none. A warning is in the short summary ("Copy summary") and in report.json for the public post |
| `optiscaler-dbghelp-wine` | The report found OptiScaler as `dbghelp.dll` and the last Wine or Proton start failed to load Kiln.Host with `0x8007013d`. If Wine loaded that file it may lack a function .NET needs. Update Kiln and check the `clr` lines in `kiln.log`. |
| `foreign-dbghelp` | A `dbghelp.dll` in the game folder other than Kiln's or OptiScaler's, with version details when available. The same Wine or Proton load error (`0x8007013d`) makes this a possible cause. Otherwise it is a note. Known loaders already have their own findings. |
| `optiscaler-menu-key` | a warning: `kiln.json` has `ui.overlay` `"on"` while OptiScaler's menu is active (`OverlayMenu != false`), OptiScaler's `[Menu] ShortcutKey` still defaults to `Insert`, and Kiln's `kiln.menu` keybind in `<config>/keybinds.json` is still `Insert`; advises rebinding one key (e.g. `ShortcutKey=0x24` in `OptiScaler.ini` or Kiln > Keys) or turning off one overlay |
| `no-game` | the report was made without a game (note) |
| `webkit-sandbox` | (dev.29.18, from the Linux launcher: `ReportInput.findings`, `sandbox::finding`) the start's probe found that the bwrap WebKit runs cannot start (its line) or is missing: a problem when this start runs WebKit's sandbox (the launcher's page cannot open; turn it off in the launcher's message or with `--no-webkit-sandbox`), a note when it does not (a default start: then it is not why a window stays empty); the AppImage's own missing bwrap (it has none on any system) only when the start runs the sandbox. With the AppArmor value when it restricts user namespaces. summary.txt's system has a `WebKit sandbox:` line in every Linux launcher report ([app.md](app.md), "WebKit's sandbox (Linux)") |
| `launcher-files-missing` | (dev.29.18, inbox 92, from the Windows launcher: `ReportInput.findings`, `own_files::finding`) a warning: the launcher was installed by its setup (NSIS) and its own `uninstall.exe`, or its exe while it ran, is gone from its folder at this start: an antivirus may have quarantined it. Names the files; launcher.log has a `launcher:` line, and the window says it once |
| `server-kiln-silent` | (0.2.0-dev.32.17, from the launcher: `ReportInput.findings`, `server::run::kiln_silent_finding`) a problem for each local server whose status has `kilnSilent`: Kiln is in its folder, but the running server wrote no `kiln/logs/proxy.log` in this start ([servers.md](servers.md)). Names the server, its pid, the installed Kiln and the last `proxy.log`'s time, and why when Windows tells it: the server process or the launcher has Windows' "prefer system images" rule (open the launcher again from the Start menu), else Repair on the server page. On Windows, summary.txt also has a `Prefer system images:` line for the launcher itself |
| `boot-content` | Kiln stopped the last start before the game's main menu, so no save was loaded (a problem), or started and left out some mod content (a warning): which mod, why, and both mods when two of them change the same value of the game |
| `voxel-store-capped`, `voxel-store-over-vanilla` | Kiln could not make the game's building memory any larger (a warning), or a world has grown past the game's own building memory (a note) |
| `fog-store-full` | a warning: the store where the game keeps cleared Shroud was almost full or full, so a cleared area can stay covered until the world is loaded again |
| `ual-startup-failed` | a warning: the last start stopped before the main menu while Ultimate ASI Loader was in the game folder. It names the `.asi` plugins it saw |
| `emf-lua-host` | a separate EMF Lua host is switched on next to the one Kiln brings: which of the two runs. See [Doctor](doctor.md) |
| `overlay-off` | a problem: Kiln saw the game's picture at the last start but never its graphics device, so it could not draw in the game. The mods themselves are not affected |
| `native-loader` | a native mod of the profile is another engine's own loader: a warning, and a problem when Kiln's plugin for that engine stood aside at the last start because of it. It says to remove the mod from the profile and the Library |
| `off-but-runs` | a warning: a mod ran at the last start although the profile has it off: its DLL also loads as a chain proxy, or it lies in a folder of the player's own that Kiln never writes into |
| `outside-mods` | a warning: a mod that changes the game directly, in places Kiln and its mods use too, is on in the profile or lies in the game folder. Nothing is switched off or moved |
| `library-unsupported`, `library-issue` | a warning: mods' [community libraries](../modding/community-libraries.md) were not available at the last start, or reported a problem |
| `library-optional-issue` | a note: an optional community library integration was not available at the last start |
| `runtime-in-library` | a warning: the Library holds Kiln or .NET runtime DLLs imported as mods |
| `eml-under-shroudforge` | Kiln handed the EML packs to ShroudForge at a start: a note, or a warning when some of them did not run because ShroudForge has them switched off or does not have them |
| `engine-state-old` | a note: an engine's state file is from an earlier start, so it says nothing about the last one |
| `sf-startup-skipped` | a warning: ShroudForge's startup pass failed in one mod, so it ran again without that mod. The others loaded |
| `shroudlink-client-addon` | a note: the profile turns Shroudlink mods on without Shroudlink's client addon, so the game has no MODS tab of Shroudlink's |
| `proton-chained-override` | a warning under Valve's Proton: Ultimate ASI Loader is chained as `xinput9_1_0.dll` and nothing sets that DLL to native, so Wine loads its own and the `.asi` plugins do not start |

The bundled-version check uses the shared manifest reader and semantic-version helper. Prereleases compare below
releases, numeric prerelease parts compare numerically, and build metadata does not affect precedence. Although the
version helper accepts a `v`/`V` prefix and fills missing minor or patch parts with zero, ShroudForge's manifest reader
requires three numeric parts without a prefix and accepts at most one prerelease or build suffix. Those refused forms,
non-semver versions, and numeric parts beyond the helper's signed 32-bit bound produce no version finding.

Only the two fixed folders above are checked, not a configured mods path elsewhere. Folder lookup follows Windows'
case-insensitive spelling under Proton too; manifest ids remain case-sensitive. Directory links, junctions and
manifest links are not followed. Identification uses manifests and Lua entry-point names, never INI or DLL contents;
a native-only package with no explicit ShroudForge manifest metadata is ambiguous and is left out.

## Privacy

Every text goes through one function, `report::redact`. (0.2.0-dev.32.36) The one exception is the launcher's MCP
server's `diagnose` ([mcp.md](mcp.md)), which builds its copy with `Redactor::off` for the player's own AI assistant on
this PC: that `Report` is marked `unredacted`, `write_zip` and `zip_bytes` refuse it and `public_json` gives nothing, so
it is never saved, uploaded or posted. Save report, Copy summary and Send to Kiln support always build with the
redaction below (`launcher/src-tauri/tests/mcp.rs` and `report_tests.rs` hold both sides).

- the home folder becomes `<home>`, in Linux form (`/home/me`), Wine form (`Z:\home\me`), Windows form
  (`C:\Users\Me`), with `/` or `\` (also doubled inside JSON), case ignored;
- the machine name becomes `<host>` (not when it is the distribution's name, as on a Deck named `steamdeck`);
- the user name, the home folder's last component and the Steam account names (`AccountName` in each Steam root's
  `config/loginusers.vdf`, `AutoLoginUser` in `registry.vdf` under `~/.steam`, Flatpak's or Snap's `.steam`) become
  `<user>`, also inside other words (`me-pc`, Wine's `C:\users\me`); a name of 3 characters or fewer only as a whole
  word, a common word (`user`, `steam`, `kiln` ...) only inside the home folder; Steam display names (`PersonaName` in
  `loginusers.vdf` and in each `userdata/<id>/config/localconfig.vdf`) become `<steam-name>` (whole words: no letter or
  digit next to it, so `Name_world` loses it too). The Steam roots are those Kiln finds games in: native
  (`~/.local/share/Steam`, `~/.steam/steam`, `~/.steam/root`, `~/.steam/debian-installation`), Flatpak
  (`~/.var/app/com.valvesoftware.Steam/.local/share/Steam`, `.../data/Steam`), Snap, a Steam Deck's, and on Windows the
  registry's (`Redactor::add_steam_accounts`);
- other players: the names Kiln's and ShroudLink's own log lines give the players of a session (Kiln's players
  service `players: joined slot 1 entity 7 'Name' (steam ...)`, Kiln.Network `net: Name (0x81) joined with Kiln`, `peer
  Name ...`, `kick`/`kicking`/`banned`/`refusing Name`, `... sent to Name`, Kiln.Saves `Name has no character id`,
  ShroudLink's `client <id> is Name` and `is player 2 (Name)`, and since 0.2.0-dev.32.24 the game's own `[server] Player
  'Name' logged in`, `[server] Remove Entity for Player 'Name'` and `[server] Remove Player 'Name'`) become `<player>` in
  those lines (`report::player_names`), and names read from kiln.log, shroudlink.log and the game's own log (the whole
  log up to 4 MiB, plus the first 512 KiB head when a runaway log exceeds 2 MiB) before anything is written are also
  replaced as whole words in every other line and file, including short
  names, punctuation and common words (`Redactor::add_players_from`: a mod's own `welcome back, Name`). At most 256
  names of at most 64 characters are kept across the report; exceeding either limit withholds text instead of
  publishing names outside that dictionary. Names only `kiln.prev.log` gives are replaced in that file alone, so the
  session before never changes a finding or another file. The game's logs are read once, through pinned directories and a no-follow
  file handle (hard links are refused too), so a growing or replaced log cannot introduce names after collection.
  Partial lines at either edge of the bounded window are omitted. The log's start (the first 256 KiB of the client's log, for `game/enshrouded-startup-graphics.txt`) is read through the same handle in the same pass and only its `[graphics]`, `[render]` and `[vulkan]` lines are kept, whole, through the same redaction. The player whose Steam name is in `loginusers.vdf`
  stays `<steam-name>`;
- SteamID64s, `userdata/<n>` and `[U:1:<n>]` become `<steamid>`, a game server's SteamID64 too (a dedicated server's
  log names its own, `Server SteamId: 9029...`, a client's log the server it joined, and Steam's Web API answers a game
  server's address for its id); IPv4 addresses other than `127.x` and `0.x`
  (a version such as `Kiln.Host 0.2.0.0`) become `<ip>`; IPv6 addresses other than `::1` and `::` become
  `<ip>`, MAC addresses `<mac>`, mail addresses `<email>`;
- in every text (logs, INI files such as `OptiScaler.ini`, `chain.ini`), the value after a word that names a
  secret (`token`, `password`, `passwd`, `passphrase`, `secret`, `apikey`/`api_key`/`api-key`, `cookie`, `credential`)
  and `=` or `:` becomes `<redacted>` (`password=hunter2`, `ApiKey = abc`, `?token=abc&`, `token: abc`), and so does the
  argument of such a command-line flag (`-password hunter2`, `--apikey x`).

JSON files also go through `report::redact_json`: string and number values of fields named like a secret or an address
(`token`, `password`, `secret`, `apiKey`, `cookie`, `credential`, `private`, `auth`, `key`, `ip`, `host`, `endpoint`,
`nonce`, `*address`, `*url`, `*steamId`; also `api-key` and the names of people, `*userName`, `*accountName`,
`*personaName`, `*playerName`, `*characterName`, `*email`, `_` and `-` ignored) become `<redacted>`. A JSON file that does not parse or was cut loses the
values of such fields line by line.

Never read into the report: saves and world data (`kiln/data/worlds/`, `kiln/data/characters/`), mods' saved data and
settings in `kiln/data/` (enabled Kiln and native mods' own log files, `*.log` and `*.log.old` directly in
`kiln/data/<mod>/` or the profile's own data folder, yes; their saved data, worlds and settings no), every file of
Kiln's own folders and the web panels' folders there (`kiln-admin/`, `kiln-network/`, `kiln-players/`, `kilnwarden/`,
`kiln-webadmin/`: server keys, tokens, bans, sign-in files), `kiln/config/` and the profile's config folder (mod
settings, `network.json`), the contents of any mod (only names, sizes and times in the
listings, and ShroudForge manifest ids and versions in the bundled-version finding; manifests themselves are not
included), Steam's files other than `config.vdf`'s compat tool, the launch options and `loginusers.vdf` (for the
names to replace). `summary.txt` ends with this list.

What redaction cannot catch: a character or server name the player chose that appears in a log line other than the
ones above (`kiln/state/last-server.json` keeps the server's name on purpose), a player's name of 1 or 2 characters
outside the lines that name players, and 8.3 short names that cut the user name (`FROSTL~1`). `game/shroudlink_client.log` is written by the third-party shroudlink
client addon, not by Kiln (as `game/BuildingTools*.log`, `game/shroudlink.log`, `game/auto-loot-plus.log`, `game/AdvancedTerrainEdit/*.log` and every
`mod-data/<id>/` log are written by those mods): its text gets only the redaction above, so whatever else the addon logs stays as it is
(server DNS or UNC host names, other players' names in lines other than ShroudLink's `client <id> is Name` ones,
secrets under names other than those above).

## When things are broken

The report never fails on the game's state. No Kiln, no game folder, a corrupt profile, an unreadable file, a huge log,
the game running: each section that cannot be read is listed under "Not readable" with why, and the rest is written.
Only writing the zip itself can fail (`report_save` rejects with the I/O error).
