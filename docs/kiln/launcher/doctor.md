# Kiln Doctor

In 0.2.0-dev.33, open **Doctor** after **Logs** in the launcher. Select **Check again** for a fresh scan.
Doctor shows the most serious findings first and lists anything it could not check. A scan reads the selected
installation without changing it. It does not start Steam or the game.

**Fix** opens a confirmation showing the game folder, the proposed changes and whether Undo will be available.
Cancel leaves the game alone. After a repair the page checks again. Runtime and Play links open the existing
controls on those pages. Advice gives steps for the player. Game repairs need no administrator privileges. Only
[Windows settings](#windows-settings-administrator) asks for them, through Windows' own prompt, and lowers a
protection only when the player chooses that item on its own.

## Checks and controls

| Finding | What Doctor checks | What the player can do |
|---|---|---|
| `game-data-not-steam` | The Steam client's data files and clean backups, as described below | Ask Steam to verify the game |
| `outside-loader-<engine>` | A recognized loader on disk or in Kiln's chain list, with enabled mods of that kind in the active profile | Set aside the listed files or switch off the listed lines |
| `chain-missing` | Kiln's chain list refers to missing DLLs | Comment out the affected lines |
| `kiln-files` | Kiln's install receipt shows missing or changed files, or a different loader occupies `dinput8.dll` | Open Runtime for Repair or Switch from ShroudForge |
| `unlisted-mods` | Mods in the game folder that the profile does not load | Open Play to review and add them |
| `kiln-update-needed` | Profile mods need a newer Kiln | Open Runtime to review the update, or follow the launcher update instructions |
| `steam-prefers-system32` | Steam on Windows runs with “prefer System32 images” enabled | Exit Steam, restart it and try Play again |

### Steam file check

`steam-verify` is for the client in its recorded Steam library. Doctor checks `appmanifest_1203620.acf` and
looks for its installed depots in the configured Steam roots and the library's cache folders. The depot and
manifest IDs must match. Encrypted, unreadable or conflicting records cannot confirm a match. Doctor uses the
local manifest as a comparison and does not verify a Steam signature.

Doctor compares the size and SHA-1 of `enshrouded.kfc` and the size of `enshrouded.kfc_resources`.
A same-size change to the large resources file can go undetected. A matching live pair **or** a matching pair
of `.bak` files is sufficient. This accommodates hosted mods that change the live files. If the list is
unavailable, Doctor can still offer verification after a relevant ShroudForge startup failure with an incomplete
backup. Otherwise it reports the check as skipped. It skips data checks while the game or a Steam update is active
and excludes dedicated servers.

After confirmation, Kiln records a request and uses Play's desktop opener for `steam://validate/1203620`.
Steam may replace changed files. Kiln cannot undo that. An opener error is recorded as failed. A successful
handoff only means the request was sent. While a request is waiting, the page checks every 15 seconds.
An idle scan with a positive file match displays **Done**. Read-only scans leave the stored request and the
support report at `waiting`, so a later scan without evidence can display **Waiting for Steam** again.

### Loader and chain repairs

`set-aside-loader` checks the bytes of recognized proxy DLLs and relative `[chain]` targets. It excludes
Kiln's `dinput8.dll` slot, `steam_api64.dll`, namesakes and recognized modified loaders such as Holster Toggle.
On Proton or Wine, the corresponding plugin must also have reported stepping aside at the last start.
Review which mods only that loader runs before confirming. Doctor moves root proxies into the backup folder.
Chained DLLs stay where they are. Doctor comments out their matching entries in `kiln/chain.ini`.

`chain-off` comments out missing entries before the first section and in `[chain]` and `[late]`.
Relative names resolve under `kiln/` with Windows case handling. Drive-absolute names are checked on Windows.
Ambiguous relative names, network paths and uncertain reads do not establish absence. Both repairs leave
`[profile]` and the separate `dinput8-chain.ini` alone. Chain edits require UTF-8, preserve the BOM and line
endings, and refuse edits that could activate an overflow entry or exceed the proxy's size limit.

## Consent, backups and Undo

`doctor_scan(gameId)` returns findings, skipped checks and recent repairs. `doctor_repair(gameId, findingId, token)`
accepts only Doctor's three actions. The preview fingerprint includes the installation, relevant file evidence,
chain content for line edits, and any affected mod list. Doctor rechecks the plan under `kiln/state/cook.lock`.
Both repair and `doctor_undo(gameId, recordId)` require the game closed, an idle Steam record for a Steam install
and a usable history. If the plan changes, check again before confirming.

`kiln/doctor/history.json` has `format: 1` and up to 50 records, newest first. Each records the request time,
action, finding, caller, state and changes. Moved files include their relative paths, sizes and SHA-256 hashes.
An error or Undo time can also be present. Unreadable or unsupported history blocks writes.

Before a local edit, Doctor creates a unique `kiln/doctor/backups/<record id>/`. Its private `record.json` holds
the original record, chain snapshots when needed and the hashes of chained loaders. The record ID binds that
snapshot to the game. Moved DLLs go under `files/`. Doctor never reuses a backup folder or deletes it when
history rolls over. Older backups remain available for manual recovery.

Undo requires a matching record and backup, unchanged loader bytes, free destination names and the exact edited
chain file when relevant. A missing target must still be absent. Undo moves backed-up DLLs back, restores the
original text and retains the backup record. Moves never replace an existing file. On an error Doctor attempts
to reverse completed operations and identifies the backup folder if recovery is incomplete. The lock coordinates
Kiln operations. A crash or an unrelated writer can still require manual recovery.

## Before each Play

`doctor_quick(gameId)` runs before every start that goes through `launchWithPreflight`: Play, Play once, the Deck's
Home and a modpack's Launch. It runs after the unverified-build question and before the start is prepared. It reads
only. It hashes no file and uses no network.

- `game-data-not-steam` by size only. The page's full check also compares the SHA-1 of `enshrouded.kfc`.
- `outside-loader-<engine>` on Windows. Under Proton or Wine it depends on the last start, so only the page shows it.
- `chain-missing`.
- `kiln-files` by presence and by `dinput8.dll` still being Kiln's. A changed file is the full check's.

Only a mismatch with Steam's file list now counts. A missing list, a missing or different Steam record, a Steam
update, and an earlier start's ShroudForge failure show nothing before Play; they are logged as skipped. Findings
carry no plan token: **Fix** (focused) drops the start and opens `/doctor?fix=<finding>`, where the page checks again
and opens that finding's normal confirmation. **Play anyway** starts. **Cancel** starts nothing. The Deck offers Play
anyway and Cancel.

The check never blocks a start. Each step runs inside a panic guard. The check stops after 1.5 s
(`quick::BUDGET`) and skips the remaining steps; the launcher waits at most 2.5 s. An error, a timeout, a missing
dialog host or notes only: the start goes on. Every run writes one line to `launcher.log`, for example
`doctor: quick check before Play in client-steam: chain-missing (6 ms)`. Measured on a full-sized fixture (48 GiB
resources file, 40 Kiln files, 25 mods): about 6 ms median in a debug build.

## Restore the game's data

The recovery for archive files another loader left in the game folder (see [engines](../engines.md), "Restore the
game's data") is on the Doctor page since 0.2.0-dev.33. It was on Logs, Engines, which now shows a pointer with
**Open Kiln Doctor** when the last start reported unproven data. It runs only when the player selects **Check the
game's data**: never in `doctor_scan` or before Play. The plan, the Steam confirmation, the move into
`kiln/eml/displaced/` and **Undo move** are unchanged (`eml_data_plan`, `eml_data_apply`, `eml_data_undo`,
`eml_data_latest`).

## Servers on this PC

`doctor_servers()` checks each dedicated server this launcher runs on this PC whose files SteamCMD keeps (runners
`kilnctl` and `windows`, with a folder). It compares the files' sizes with SteamCMD's depot manifest of app 2278520:
the server folder's `steamapps` and `depotcache`, SteamCMD's own folder, then the Steam roots. The depot and manifest
IDs must match. `enshrouded_server.kfc` and its resources file may carry mods when their `.bak` copies have Steam's
sizes. States: `ok`, `differs` (at most 20 files listed, with the count) and `unknown` (no usable manifest). A missing
`enshrouded_server.exe` or an unfinished SteamCMD run (`StateFlags` not 4) counts as `differs` without a manifest.
A server process running from the folder, whoever started it, shows as running (`adopt::identify`, fails closed).

`doctor_server_repair(serverId, token)` is a task. It runs `app_update 2278520 validate`, the same SteamCMD run as the
server's **Update game** (`steamcmd::update`), for the one server the confirmation names with its folder.

- It takes `<launcher data>/doctor/servers/<id>.lock`, then the server folder's `kiln/state/cook.lock` when Kiln is
  installed there (a start with Kiln and Kiln's installer hold it). Under both it requires the server stopped, a
  readable history and the previewed plan (`token`). It checks the server is stopped again right before SteamCMD runs.
  The page offers the server's own **Stop** first, with its own confirmation.
- Backup policy: SteamCMD changes only files Steam lists. The `kiln` folder, worlds, settings and logs are not among
  them. Kiln's own files next to the server program (its install receipt, outside `kiln/`) are copied first to
  `<launcher data>/doctor/servers/<id>/<record id>/files/`, each copy checked by SHA-256, in a folder that is never
  reused. A failed copy stops the repair before SteamCMD runs. The confirmation lists these files or says that nothing
  needs a copy. The data files are not copied: when they carry mods, SteamCMD may put Steam's back, the `.bak` copies
  stay and the next start with mods writes them again.
- There is no Undo. Like **Update game**, the repair does not install Kiln. When Kiln's files are missing or replaced
  afterwards, the result names them and the page opens the server, where **Install Kiln** is.
- The record is **Done** only when the check afterwards matches Steam's list. When Kiln cannot compare, it is
  **Waiting** until a later check matches. Otherwise it is **Failed** with the reason. Errors are kept to one line of
  at most 400 characters.

Records go to `<launcher data>/doctor/servers/<id>.json` (the history format, up to 50), never into the server
folder. An unreadable history blocks the repair. The page runs the repair as a server flow, so its progress also
shows in the server's activity. Rented and remote servers are not checked.

## Windows settings (administrator)

Windows only (catalog #23). `doctor_admin_scan(gameId)` reads HKLM in the 64-bit view without elevation. A fix or an
Undo writes a plan file (`<launcher data>/doctor/admin/plan-<request>.json`, removed afterwards) and starts the
launcher's own exe as `--kiln-doctor-elevated <plan>` through `ShellExecuteExW` with `runas`, which shows Windows'
administrator prompt. That mode runs first in `main.rs`. It reads the plan (at most 16 KiB; unknown fields are
refused), checks it against the fixed allowlist below and against the registry as it is now (each value the preview
showed, by hash), writes the undo record, makes the change and reads it back. Exit codes: 0 done, 2 changed since the
check, 3 not allowed, 4 failed (what it wrote is put back). No at the prompt is `declined`: nothing changed, shown
as a note, not an error.

| Action | Registry (HKLM) | What the fix does | Lowers a protection? | Undo |
|---|---|---|---|---|
| `ifeo-debugger` | `SOFTWARE\Microsoft\Windows NT\CurrentVersion\Image File Execution Options\enshrouded.exe` `Debugger` (and `UseFilter` subkeys whose `FilterFullPath` is this game's exe) | Removes the value | No | Writes the old value back |
| `ifeo-verifier` | Same keys: `VerifierDlls`, `GlobalFlag` bit 0x100 | Removes `VerifierDlls`; clears bit 0x100 (the value goes when nothing is left) | No | Old values back |
| `appcompat-layer` | `SOFTWARE\Microsoft\Windows NT\CurrentVersion\AppCompatFlags\Layers`, the value named by this game's exe path | Removes compatibility modes and RUNASADMIN; display flags stay | No | Old string back |
| `knowndlls-dinput8` | `SYSTEM\CurrentControlSet\Control\Session Manager\KnownDLLs`, a value whose data is `dinput8.dll` | Removes it (Windows' default; takes effect after a restart) | **Yes**, for every program | The value back |
| `mitigation-prefer-system32` | IFEO `enshrouded.exe` `MitigationOptions` (QWORD or binary) with "Prefer System32 images" always on | Clears those two bits; other mitigations stay | **Yes**, for `enshrouded.exe` only | Old data back |

Nothing else is written: no other key, no antivirus or Defender setting. Undo records live in
`HKLM\SOFTWARE\Kiln\Doctor\Undo\<request>` (value `record`: each changed value before and after). Undo is another
elevated run. It refuses when a value changed since the fix and removes the record when done.

IFEO and compatibility-layer fixes use the normal confirmation. The two that lower a protection have their own
confirmation: what is lowered, for which programs, why, and a box the player ticks. They are never offered together
with other fixes. **Keep the protection** is remembered in `<launcher data>/doctor/choices.json`; the finding then
shows quietly with **Show the fix again**. These follow the owner's rule that security trade-offs are the player's
choice. The Windows settings are not exposed over MCP. The helper is the launcher exe in the player's own folder, so
the prompt names a program the player installed, with the same trust as the launcher.

## Integration

- `crates/kiln-manage/src/doctor/` contains the checks, Steam reader, transaction code and fixture tests.
- `doctor/quick.rs`, `doctor/server.rs` and `doctor/admin.rs` (with `admin/win.rs`, the registry behind a trait and
  the elevated helper) hold the 0.2.0-dev.33 additions, each with fixture tests; no test writes the real registry.
- The launcher uses `commands/doctor.rs`, `doctor_quick.rs`, `doctor_server.rs`, `doctor_admin.rs`, `DoctorPage.tsx`
  and `pages/doctor/` (the restore, server and Windows sections). The quick check's dialog is in
  `SfiWarningDialog.tsx`. The `doctor.*` page keys currently use English in every locale. MCP confirmations have
  localized strings.
- [MCP](mcp.md) exposes the read-only scan and two destructive tools. Each write needs `confirm: true` and
  the player's Yes. A popup that cannot display a complete name or list refuses the request.
- The [support report](support-report.md) includes a redacted summary of known repairs. It omits the private
  snapshots, filenames, free text and errors from the history attachment.

## Later

From the catalog's later list: the overlay start guard, the Proton DLL override, a mod-crash bisect and Crucible pack
repair. Not covered yet: per-user (HKCU) compatibility layers, the system-wide exploit protection setting, and
servers on rented or remote hosts.
