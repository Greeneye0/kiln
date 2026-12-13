# Kiln Doctor

In 0.2.0-dev.33, open **Doctor** after **Logs** in the launcher. Select **Check again** for a fresh scan.
Doctor shows the most serious findings first and lists anything it could not check. A scan reads the selected
installation without changing it. It does not start Steam or the game.

**Fix** opens a confirmation showing the game folder, the proposed changes and whether Undo will be available.
Cancel leaves the game alone. After a repair the page checks again. Runtime and Play links open the existing
controls on those pages. Advice gives steps for the player. Doctor needs no administrator privileges and changes
no system protection settings.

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

## Integration

- `crates/kiln-manage/src/doctor/` contains the checks, Steam reader, transaction code and fixture tests.
- The launcher uses `commands/doctor.rs` and `DoctorPage.tsx`. The `doctor.*` page keys currently use English
  in every locale. MCP confirmations have localized strings.
- [MCP](mcp.md) exposes the read-only scan and two destructive tools. Each write needs `confirm: true` and
  the player's Yes. A popup that cannot display a complete name or list refuses the request.
- The [support report](support-report.md) includes a redacted summary of known repairs. It omits the private
  snapshots, filenames, free text and errors from the history attachment.
