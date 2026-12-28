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
| `game-data-not-steam` | The Steam client's data files and clean backups, as described below | Restore a verified file after an update, or ask Steam to verify the game |
| `outside-loader-<engine>` | A recognized loader on disk or in Kiln's chain list, with enabled mods of that kind in the active profile | Set aside the listed files or switch off the listed lines |
| `chain-missing` | Kiln's chain list refers to missing DLLs | Comment out the affected lines |
| `embervale-toolkit` | The Embervale Toolkit's DLL is in the game folder, or probably is: an unknown `winmm.dll` or `powrprof.dll` next to `embervale_mods/` or a `.disabled-by-embervale` file ([engines.md](../engines.md#the-embervale-toolkit)). A note: no badge, not in the check before Play | Nothing to do. Nobody has tested it together with Kiln; its own program installs and removes it |
| `greeneye-support` | Enabled Greeneye mods in the active profile need support that is off or cannot be verified | Review the named mods. Retry in Mods or check the matching installation in Runtime. A general repair preserves a deliberate opt-out. |
| `kiln-files` | Kiln's install receipt shows missing or changed files, or a different loader occupies `dinput8.dll` (when paired with another native proxy such as `xinput1_4.dll`, explains that repair restores Kiln's loader without establishing editor chaining compatibility) | Open Runtime for Repair or Switch from ShroudForge |
| `mixed-components` | Unified component inventory (`kiln_manage::mixed_inventory`): detects mixed replacement `dinput8.dll` + paired proxy layouts, post-repair unverified chained coexistence, dual-case proxy slot collisions, missing companion DLLs, and unrelated binaries occupying proxy/loader filenames | Review the listed files and owners; repair Kiln for loader health, remove conflicting editor files (keeping Kiln's files and player blueprints), or switch to a separate Kiln/EMF download without a replacement `dinput8.dll` |
| `mod-cook` | The last attempt to prepare assets for an enabled mod failed on this game build and mod version. A full scan checks this. | In **Mods**, open the mod’s menu and select **Cook again**. Play also retries. Until then, models, animations or sounds may be missing or out of date. |
| `incomplete-emf-mods` | A full scan finds EMF mod folders missing required files. The quick check skips this folder scan. | Add the complete download in Library. Doctor leaves the original files in place. |
| `startup-loader-ual` | A full client scan sees an early pre-device startup stop while a PE-identified Ultimate ASI Loader DLL is present (skipped in quick checks, healthy starts, and post-device failures such as later Vulkan device loss) | Temporarily move the listed DLL aside to test one start (noting this also stops its `.asi` plugins, so it does not isolate loader vs plugin). Doctor never removes it automatically. |
| `unlisted-mods` | Mods in the game folder that the profile does not load | Open Play to review and add them |
| `kiln-update-needed` | Profile mods need a newer Kiln | Open Runtime to review the update, or follow the launcher update instructions |
| `steam-prefers-system32` | Steam on Windows runs with “prefer System32 images” enabled | Exit Steam, restart it and try Play again |
| `missing-content` | (0.2.0-dev.33.23) The last start loaded a world without things from mods it was saved with (`kiln.log`, "missing gamedata:"): which placeable things and which items, by mod, and the folder of the copy Kiln made of the world, or why there is none (then a problem, else a warning) | Advice: don't play on in that world, install or repair the mod, restore the copy on the Saves page or the server's Backups page, then start again |
| `creature-room-low` | (0.2.0-dev.33.28) At the last start less than a tenth of the free creature templates or action sequences was left (`kiln.log`, "creature room: almost full:"): how many are left and which mods use the most. A warning | Advice: `/kiln.templates` shows every mod's share; update Kiln and the mods; send a support report. Never to remove a mod |
| `effect-textures-full` | (0.2.0-dev.33.28) At the last start an effect's texture found no room in the game's effect texture pool, or no texture slot (`kiln.log`, "effect textures: no room"): which texture, and the mods with the most. A warning | Advice: restart the game; update the mods; send a support report. Never to remove a mod: a world loaded without it loses its items |
| `effect-data-full` | (0.2.0-dev.33.28) At the last start an effect found no room in the game's store for effect data (`kiln.log`, "effect data: no room for"): the first effect left out, and the mods with the most. A warning | Advice: restart the game; update Kiln and the mods; send a support report. Never to remove a mod |
| `program-room-full` | (0.2.0-dev.33.40) At the last start the game's list of effect programs was full and Kiln could not make it longer (`kiln.log`, "the game's list of effect programs is full"): how many programs of mods were left out, whose they are and which mods have the most. Spells and buffs that need them do nothing in that world. A warning. Not yet seen in a real game | Advice: `"expandedRoom": true` in `kiln/config/content.json`; update Kiln and the mods; send a support report. Never to remove a mod |
| `model-room-full` | (0.2.0-dev.33.35) At the last start the game had no room for a model (`kiln.log`, "model memory: no room for"): the first one left out, its mod where Kiln knows it, and how many. The game keeps the models it has loaded in one block of graphics memory (400 to 600 MB, by the card's memory). A warning. Not yet seen in a real game | Advice: restart the game; fewer different mounts, creatures and building pieces at once; update the mods; send a support report. Never to remove a mod |
| `compat-layers` | Per-user (`HKCU\...\AppCompatFlags\Layers`) breaking compatibility layers (`RUNASADMIN`, `RUNASHIGHEST`, `ELEVATECREATEPROCESS`, older Windows modes) on the game's exes, `shroudforge\shroudforge.exe`, `kiln-launcher.exe` or the running launcher's own exe | Clear those layers for this account (display settings stay; a value left with only markers such as `~` goes); Undo puts the exact original values back |
| `compat-layers-all-users` | All-users (`HKLM\...\AppCompatFlags\Layers`) breaking compatibility layers: exactly the values the `appcompat-layer` fix in **Windows settings** changes (the launcher only as `kiln-launcher.exe`) | Advice, never changed here: **Fix** under **Windows settings** (one administrator prompt, with Undo), or untick by hand under “Change settings for all users” |
| `outside-mods` | A mod that changes the game directly, in places Kiln and its mods use too, is on in the profile or lies in the game folder. A warning | Advice: ask the mod's author for a Kiln version. Nothing is switched off or moved |
| `emf-lua-host` | A separate EMF Lua host (the `lua` mod) is switched on next to the one Kiln brings: says which of the two Kiln runs. A warning, or a note when the separate one is used and has no known problem | Remove the separate copy from the profile on Play or move it out of `emf/mods`, or keep it with `emf.luaHost` in `kiln/kiln.json` |
| `community-libraries` | Enabled mods need [community libraries](../modding/community-libraries.md) that this installation cannot give them. A warning | Follow the steps shown, then scan again |
| `community-libraries-fixture` | The mod uses a test version of the library API. A warning | Get a build for the installed API. Editing its manifest cannot rebuild it |
| `community-libraries-dedicated` | The mod uses game function observations that need a dedicated server. A warning | Keep the mod and its consumers in the dedicated server profile only |
| `runtime-in-library` | The Library holds Kiln or .NET runtime DLLs imported as mods. A warning | Advice: close the game, take them out of any profile, then use **Settings > Mods & profiles > Library > Clean up** |
| `voxel-store-capped` | At the last start Kiln could not make the game's building memory any larger. A warning | Advice: check free RAM and `voxelStoreMaxMiB` in `kiln/config/build.json` |
| `voxel-store-over-vanilla` | A world has grown past the game's own building memory. A note: players without Kiln cannot join it by default | Back up the saves before opening that world without Kiln |

Both compatibility checks read the registry's 64-bit view, where Windows' Compatibility tab writes. Values a 32-bit
program wrote under `WOW6432Node` are not read. The "run as an administrator" words are used only when every flag is
`RUNASADMIN` or `RUNASHIGHEST`; `ELEVATECREATEPROCESS` (which only elevates what a program starts) gets the general
compatibility words.

When the selected `kiln-greeneye.dll` is missing, `kiln-files` names affected mods. The quick check looks
for the file and the full scan also checks its hash. If it disappears again, check whether antivirus quarantined it.

### Steam file check

`steam-verify` is for the client in its recorded Steam library. Doctor checks `appmanifest_1203620.acf` and
looks for its installed depots in the configured Steam roots and the library's cache folders. The depot and
manifest IDs must match. Encrypted, unreadable or conflicting records cannot confirm a match. Doctor uses the
local manifest as a comparison and does not verify a Steam signature.

Doctor normally compares the size and SHA-1 of `enshrouded.kfc` and the size of `enshrouded.kfc_resources`.
A matching live pair **or** a matching pair of `.bak` files accommodates mods that change the live files.
If the live header matches Steam but either backup file is stale, the full check also verifies the live
resources against their Steam SHA-1 when available. Same-size changes outside that check can go undetected.
Without the file list, Doctor can still suggest Steam verification after EML reports a failed Steam check
while making its backup (from the latest boot) or a relevant ShroudForge startup failure leaves an incomplete
or outdated backup. Otherwise
it lists the check as skipped. Doctor skips data checks while the game or a Steam update is active and
excludes dedicated servers.

When the live files differ from Steam without a complete clean backup pair, Doctor first preserves `#306` mixed-pair
recovery (`repair-eml` and `steam-verify` for Steam-updated headers, stale backups, missing files, or ShroudForge/Kiln
ownership). Only when none of those apply and **both** current-start evidence (`kiln/state/eml.json` matching the
latest start PID, or `kiln.log` fallback in full scans) **and** PE inspection on disk positively identify a standalone
EML loader (`dbghelp.dll` or a chained EML loader, never by filename alone) does Doctor emit a non-looping `Warning`
with `Advice` naming the active writer and affected mods instead of repeating Steam verification. Doctor never edits
or moves third-party loaders automatically.

In full Doctor scans (`doctor_scan`), when a stale `.bak` backup file (`enshrouded.kfc.bak` or
`enshrouded.kfc_resources.bak` differing from Steam's current build) coexists with a PE-confirmed separate
data-writing loader (standalone ShroudForge or EML in the game folder or active `[chain]`/`[profile]`/`dinput8-chain.ini`
entries, active on the current platform; never `[late]`-only entries, filename-only lookalikes, or unrelated loaders like
SET's `powrprof.dll`), Doctor explains why repeated Steam Verify runs can loop: Steam Verify replaces the live files
while leaving the stale `.bak` files and separate loader behind, so starting again can reapply the old backup pair.
While live files differ, Doctor keeps the `steam-verify` action (`Problem`), names the confirmed loaders, stale backup
files, and affected profile/standalone mods, and tells the player to move the stale `.bak` files aside manually (and
move/switch off the separate loader, or reinstall/repair Kiln's `dinput8.dll` on Runtime if a separate loader occupies
`dinput8.dll`) before verifying once. Right after Steam Verify restores clean live files, any waiting `steam-verify`
history record still marks **Done**, and Doctor emits a non-blocking `Warning` (`Advice`, `staleBackupAfterVerify`)
warning that the remaining stale `.bak` files and separate loader can re-break the files on the next start. Doctor never
deletes or modifies `.bak` files or third-party loaders automatically, and the pre-Play quick check skips this full-scan
sweep to stay light.

(0.2.0-dev.33.13) Steam's check is offered once per loop. When the history holds a `steam-verify` record that is
`Waiting` or `Done` and a live data file was written after that record's time, the mismatch came back after Steam's
check: another loader or tool rewrites the files at every start. Then `game-data-not-steam` is a `Warning` with `Advice`
steps (`reason` `verifyLoop`; the mismatch it replaces stays in `mismatch`), in the full scan and the quick check alike,
so neither Fix nor the check before Play opens Steam's check again. The stale-backup loop details above stay in it: on
the page the steps then name the stale `.bak` files and keep each loader's own action (Runtime for a `dinput8.dll`
loader, the chain file for a chained one) and the modified-EML note. The launcher words them in the player's language
from the values `staleLoadersRuntime`, `staleLoadersMove`, `staleLoadersChain`, `staleLoadersEmfChain` and
`modifiedEml` (without any of the first four, it shows the backend's steps). The newest such record counts, however old: a
client's record stays `Waiting` on disk (only a scan shows it `Done`). Files not written since the request (Steam has
not started yet, or its check was called off) still get `steam-verify`. A check called off and then a start whose other
loader rewrote the files also reads as the loop; its steps still end with verifying once in Steam. A tool that restores
the files with their old modification times looks untouched and gets `steam-verify` as before.

With the [Embervale Toolkit](../engines.md#the-embervale-toolkit) in the game folder, `game-data-not-steam` adds that
its Tweaks and Creations can change these files (they patch `enshrouded.kfc` and `enshrouded.kfc_resources`). It calls
them the likely cause, for a player who uses them, only when the live files differ in size or content and Kiln knows of
no other writer there: no switched-on EML or ShroudForge mod in the profile, no loader that writes them, no ShroudForge
ownership or pass that explains the files, and no file that is still kiln-eml's last output. Even then it says that Kiln
cannot tell who wrote them. What it advises: switch them off in the toolkit, or let Steam check the files, which takes
them out. It also says that the message can come back when they are installed again: the finding stays away only with a
clean copy next to the game, and Kiln makes that copy only at a start with an EML or ShroudForge mod on. The finding's
values `toolkit` (`certain` or `probably`), `toolkitFile`, `toolkitSign` and `toolkitWriter` (`likely` or `also`) let
the launcher word it. It is not added after Steam's check restored clean files, nor when both files are proven to be
Steam's and kiln-eml's.

Before Play every loader DLL and header this check reads, whoever asks for it (who owns the files, whether another
loader rewrites them, which route ShroudForge's mods take), is read within the check's time (`loader_read::within`). Out
of time, or when a file that shows who wrote the data cannot be read, it gives no finding about the data files, since
the steps depend on that answer; when only the look for the toolkit runs out of time, nothing is said about the toolkit.

### One EML file left after an update

Steam can install a new `enshrouded.kfc` and leave the modded `enshrouded.kfc_resources` beside it.
Open **Doctor** and select **Fix**. Review the file names before confirming. Doctor lists the active
profile's enabled EML and ShroudForge mods. A failed EML preparation also names the mods that could not load.

Doctor offers `repair-eml` only if the installed Steam manifests verify the size and SHA-1 of the live file
that will stay **and** the other file's `.bak` copy. Kiln's completed EML receipt must match the size and
SHA-256 of the file being replaced. A legacy cache cannot establish ownership, and hosted ShroudForge's
`enshrouded.kfc.prepared.json` hashes only the first and last 1 MiB of `enshrouded.kfc_resources`, which
cannot establish whole-file ownership of a 200+ MiB archive. When ShroudForge wrote the resource file or proof
is missing, Doctor warns before Play and on the Doctor page, names all affected EML and ShroudForge mods, and
offers **Verify integrity of game files** in Steam, then start through Kiln.

On confirmation, Doctor rechecks the plan under the game and archive writer locks, copies the verified
backup to a staging file, keeps the displaced file in `kiln/doctor/backups/<record id>/files/` and checks
the resulting pair against Steam again. It rolls back on failure, including failure to save the repair
record. A collision leaves the conflicting file in place and identifies the backup folder. There is no
Undo button for reintroducing a mixed pair. Both working backups and the seal stay in place. The next EML
start handles the new baseline.

When the matching [OnBoot snapshot](../modding/boot-snapshot.md) exists, the preview also lists that
cache folder. Doctor moves it to the same repair backup so the next launch that needs it rebuilds it.
The snapshot key covers the executable and the archive version. It cannot reveal whether an earlier
cook read mixed resources. Doctor leaves a game already repaired outside Kiln and other builds' keys alone.

### Verification through Steam

After confirmation, Kiln records a request and uses Play's desktop opener for `steam://validate/1203620`.
Steam may replace changed files. Kiln cannot undo that. An opener error is recorded as failed. A successful
handoff only means the request was sent. While a request is waiting, the page checks every 15 seconds.
An idle scan with a positive file match displays **Done**. Read-only scans leave the stored request and the
support report at `waiting`, so a later scan without evidence can display **Waiting for Steam** again.

### Mixed loader packages and chained companions

Launcher preview (`library::detect` / `library::detect_for_game`) and Kiln Doctor (`doctor::scan` / `doctor::quick`) share one component inventory (`kiln_manage::mixed_inventory`). Files are classified by binary/manifest evidence and installed ownership rather than archive or mod names:

- **Mixed replacement layouts** (e.g. a replacement `dinput8.dll` shipped or installed alongside a coupled input proxy such as `xinput1_4.dll`, with optional stock EML `dbghelp.dll` and `mods/`): before any writes, preview explains the `dinput8.dll` collision and why skipping `dinput8.dll` leaves the paired component incomplete, and blocks partial editor imports while leaving known independent Kiln/EMF mods visible and preserving non-mod user folders such as `blueprints/`.
- **Clean chained companions** (`dinput8-chain.ini` referencing a companion DLL without replacing `dinput8.dll`): dependencies are grouped as a single native component without triggering a `dinput8.dll` replacement conflict.
- **After Kiln repair**: once Kiln restores its own `dinput8.dll` (and moves or chains the displaced file, handling case variants such as `DINPUT8.DLL` without duplicating files), `kiln-files` clears while `mixed-components` reports a non-blocking `Warning` distinguishing Kiln's restored loader health from unverified editor chaining compatibility (whether the displaced DLL is listed under `[chain]` or `[late]` in `kiln/chain.ini`). Repair alone does not establish that an editor works through chaining.
- **Unresolved proxy names and missing companions**: an unrelated binary or non-DLL under a proxy/loader name (such as `dbghelp.dll` without recognized loader markers) is reported as unresolved and left untouched rather than mistaken for a stock loader. Missing companions in `dinput8-chain.ini` or custom PE imports are flagged as incomplete while honoring `kiln/.install.json` and `kiln/state/game-files.json` receipt ownership.
- **Quick check before Play**: keeps its 4 steps; the bounded mixed-component check runs inside the Kiln-files step only when `dinput8.dll` is replaced or case-colliding, surfacing blocking collisions from each DLL's markers and imports without reading archives, hashing files, or searching DLLs for each other's names.
- **Preservation**: rollback, repair, and uninstall honor receipts and current file identity, leaving player creations (`blueprints/`) and other installers' files (`dxgi.dll`, `xinput1_4.dll`, `dbghelp.dll`) untouched.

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
accepts only Doctor's own actions. The preview fingerprint includes the installation, relevant file evidence,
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

`doctor_quick(gameId)` runs before every prepare in `launchWithPreflight`, after any unverified-build question.
Profile and Play once starts show all applicable problems and warnings. Vanilla and no-mods starts show only
game-data problems. This also covers Deck Home and a modpack's Launch.

- Compare sizes with the current Steam list. When the live resources differ and a same-size backup looks
  usable, compare the two header versions. If they differ, if the tags match and
  `enshrouded.kfc.baseline.json` lists a different header SHA-1, or if the version comparison is inconclusive,
  check the backup header's SHA-1 (up to 16 MiB), as the full scan does: a backup header that is Steam's shows
  nothing (0.2.0-dev.33.13; before, another tag alone was a warning the Doctor page then did not have). Differing
  tags on a larger header still count as a stale backup. When current-start `eml.json` and PE inspection positively
  identify an active standalone EML writer without `#306` mixed-pair or stale-backup evidence (checking header
  versions first, and confirming bounded digests up to 16 MiB only when sizes match or version checks are
  inconclusive), the quick check surfaces the same non-looping `Advice` warning as the full scan. The quick check
  never hashes the resources file and skips `startup-loader-ual` and `incomplete-emf-mods`. Missing Steam evidence
  or a failure on an earlier start cannot trigger the data warning. An active Steam update or inability to confirm
  the game is closed skips the check.
- Check for missing relative chain entries, missing installed files and a replaced or case-colliding `dinput8.dll` (running the bounded mixed-component check only when `dinput8.dll` is replaced or case-colliding).
- On Windows, last, inspect local proxy DLLs and relative chain entries against enabled profile kinds (with no mod
  of a loader Kiln hosts and no ShroudForge drop-ins, nothing is read). The check does not enumerate mod folders,
  hash DLLs or read archives. Under Wine and Proton only the full page considers previous loader activity.
- (0.2.0-dev.33.28) A loader DLL is told by the same markers as on the Doctor page, over the whole file: a marker
  can be anywhere in it. Files up to 64 MiB are read (EML's own `dbghelp.dll` is 20.6 MB, ShroudForge's 10.7 MB;
  before, everything over 8 MiB was passed over without a word), 1 MiB at a time, and not again while unchanged.
  What the launcher already classified is not read at all, and counts before any file is read. A bigger file, a link, a
  locked file, one that changes while it is read, a chain line with a full path, or a profile, receipt (both up to 2 MiB)
  or chain file that cannot be read is named under `skipped`.

The quick result has no repair token. **Fix** cancels this start and opens `/doctor?fix=<finding>&game=<id>`.
Only a successful fresh scan of the same game can open a repair confirmation. On Deck this switches to the
desktop view without changing the preferred UI. **Cancel** drops this start. **Play anyway** continues through
the normal launch checks, including required mod warnings. When every finding shown has only steps (`Advice`, such as
`verifyLoop`), the button is **Open Kiln Doctor** instead of Fix: it opens the page at the first finding and its steps,
never a confirm.

(0.2.0-dev.33.13) Each quick-check finding has a `fingerprint`: the SHA-256 of its id, level, repair token and
values, taken before the token is cleared (the page's findings have none). **Play anyway** remembers the shown
fingerprints per game in the launcher's `localStorage` (`kiln.doctor.playAnyway`, at most 32 per game and 16 games).
Later starts do not ask about an unchanged finding. A changed data file size, another history record, or any other
value is a new fingerprint and asks at once. A complete quick check (in time, nothing skipped) forgets answers whose
finding is gone, so the same state coming back later asks again. Cancel, Fix, a missing dialog host and findings
without a fingerprint are never remembered. The Doctor page lists every finding as before.

The worker has a cooperative 500 ms budget: a check usually takes some tens of milliseconds, the rest is room to
read a large loader once from a slow disk (100 ms before 0.2.0-dev.33.28). When it runs out, what was found is
shown: no finding is built from a part of the chain file, the receipt's file list or the mixed-component inventory, and
none about the data files when the EML loader that wrote them could not be read in time (what helps depends on it). Past
the budget no further loader file is opened. What can hold the worker a little longer is a system call that hangs, the
hash of a header (up to 16 MiB), and the launcher's own loader scan where a check needs it (ShroudForge drop-ins only, or
a data mismatch that came back after Steam's check).
What was not looked at is under `skipped`, `timedOut` is set, and no remembered Play anyway is forgotten. The UI
waits at most 1 s for the command, so a slow filesystem call can finish in the background. Missing hosts, errors,
panics, stale results and no answer in time let Play continue. The worker writes a result line to `launcher.log`,
for example `doctor: quick check before Play in client-steam: chain-missing (6 ms)`. It says `no problems` only
when everything was looked at, else `nothing found` or `incomplete` with the reasons. The recorded duration covers the Rust
check, excluding IPC and game lookup. Debug fixture measurements on Windows were 9 ms first and 7 ms median
over five repeats (9.4 MB header, 64 MiB resources, 40 installed files, 25 mods).

## Restore the game's data

The recovery for archive files another loader left in the game folder (see [engines](../engines.md), "Restore the
game's data") is on the Doctor page since 0.2.0-dev.33. It was on Logs, Engines, which now shows a pointer with
**Open Kiln Doctor** when the last start reported unproven data. It runs only when the player selects **Check the
game's data** or asks to check again. A fresh request refreshes the plan, recovery history and applicable base
evidence. Focus and reconnect events do not trigger the check. Confirmation of Steam verification belongs to the
displayed plan fingerprint. The move into `kiln/eml/displaced/` and **Undo move** use the existing writer lock,
journal and no-overwrite checks. The Doctor scan and Play never request this recovery plan.

## Servers on this PC

`doctor_servers()` checks local SteamCMD servers with a folder and the `kilnctl` or `windows` runner. It reads
`steamapps/appmanifest_2278520.acf` and searches `depotcache` and `steamapps/depotcache` under the server,
SteamCMD program and Steam roots. A match requires the named depots, consistent IDs, a stable fully installed
app record without an update error, and a usable list including the executable and both game-data files.
The check compares nonzero file sizes. It lists up to 20 differences and counts the rest. Missing evidence
gives **Can't compare** unless the program is missing or the installation record shows an unfinished update.
On a normal scan, nonempty modded game data can coexist with a matching pair of backups.

`doctor_server_repair(serverId, token)` runs `app_update 2278520 validate` through the same task as **Update game**.

- The repair locks the server's history, the canonical folder shared with local launcher starts and updates,
  and the game's Kiln lock if installed. The folder lock works even without Kiln and across alias server IDs.
  The launcher checks the instance and the running process under lock and again before SteamCMD. Stopping a
  server needs its own confirmation. Starting a process outside the launcher bypasses the folder lock.
- The preview covers the folder, server identity, app record, full differences and the sizes and SHA-256 hashes
  of Kiln's files outside `kiln/`. An unsafe receipt blocks repair. Exclusive copies go to
  `<launcher data>/doctor/servers/<id>/<record id>/files/`. Doctor verifies both sides and rechecks the plan.
  Unused copies are removed on preflight failure. A provisional record protects the backup location if a run
  stops unexpectedly. Copies made for attempted validations remain available for manual recovery.
- **No server Undo** is offered. SteamCMD can replace the game's data. The next modded start must verify the
  base before rebuilding it. Doctor leaves mod backups and player data alone. As with **Update game**, it does
  not reinstall Kiln. The page points to **Install Kiln** if files went missing or changed.
- A completion message for this app, no reported failure and matching live sizes are required for **Done**.
  Matching backups alone cannot prove success. Incomplete comparisons show **Waiting** until a later check of
  this stopped server can confirm the match. Errors and remaining mismatches give **Failed**.

The server activity shows progress. Up to 50 records live in `<launcher data>/doctor/servers/<id>.json`.
An unreadable history blocks repair. Rented and remote servers are excluded.

## Windows settings (administrator)

`doctor_admin_scan(gameId)` reads the 64-bit HKLM view without elevation. A missing value and a failed read
are different outcomes. The launcher runs its own exe as `--kiln-doctor-elevated <choice> <hex-plan>` through
`ShellExecuteExW` with `runas`. A declined prompt returns `declined` with nothing changed. There is no plan file.
The helper runs before normal startup. It requires the exact argument count, an explicit matching choice
(`fix`, `undo` or one protection action ID), and a strictly parsed plan of at most 8 KiB before hex encoding.
It serializes registry operations, derives entries from its allowlist and live registry, checks the complete set
against the preview, and verifies both the Undo record and every write. Exit codes are 0 for done, 2 for refused,
3 for invalid input, 4 for failure and 5 for incomplete rollback or record cleanup.

| Action | Registry (HKLM) | What the fix does | Lowers a protection? | Undo |
|---|---|---|---|---|
| `ifeo-debugger` | `SOFTWARE\Microsoft\Windows NT\CurrentVersion\Image File Execution Options\enshrouded.exe` `Debugger` (and `UseFilter` subkeys whose `FilterFullPath` is this game's exe) | Removes the value | No | Writes the old value back |
| `ifeo-verifier` | Same keys: `VerifierDlls`, `GlobalFlag` bit 0x100 | Removes `VerifierDlls`; clears bit 0x100 (the value goes when nothing is left) | No | Old values back |
| `appcompat-layer` | `SOFTWARE\Microsoft\Windows NT\CurrentVersion\AppCompatFlags\Layers`, values named by the game's exes (`enshrouded.exe`, `enshrouded_server.exe`), `<game>\shroudforge\shroudforge.exe` or `kiln-launcher.exe` | Removes elevation layers (`RUNASADMIN`, `RUNASHIGHEST`, `ELEVATECREATEPROCESS`) and compatibility modes; display and other flags stay | No | Old values back (a record from a helper before 0.2.0-dev.33.17, which cleared only `enshrouded.exe`'s value and kept `RUNASHIGHEST` and `ELEVATECREATEPROCESS`, is checked against that older rule) |
| `knowndlls-dinput8` | `SYSTEM\CurrentControlSet\Control\Session Manager\KnownDLLs`, `DINPUT8` or `dinput8.dll` with data `dinput8.dll` | Removes it (Windows' default; takes effect after a restart) | **Yes**, for every program | The value back |
| `mitigation-prefer-system32` | IFEO `enshrouded.exe` `MitigationOptions` (QWORD or binary) with "Prefer System32 images" always on | Clears those two bits; other mitigations stay | **Yes**, for `enshrouded.exe` only | Old data back |

Nothing else is written: no other key, no antivirus or Defender setting. Undo records live in
`HKLM\SOFTWARE\Kiln\Doctor\Undo\<request>` (value `record`: each changed value before and after). Undo is another
elevated run bound to the previewed record digest. It verifies the target, allowed transition and post-fix values
including absence before restoring the exact prior data. It removes the record on success. KnownDLLs changes
and their Undo need a Windows restart.

IFEO and compatibility-layer fixes use the normal confirmation. The two that lower a protection have their own
confirmation: what is lowered, for which programs, why, and a box the player ticks. They are never offered together
with other fixes. **Keep the protection** is remembered in `<launcher data>/doctor/choices.json`; the finding then
shows quietly with **Show the fix again**. A security trade-off is the player's choice. The Windows settings are not exposed over MCP. The helper is the launcher exe in the player's own folder, so
the prompt names a program the player installed, with the same trust as the launcher.

## Integration

- `crates/kiln-manage/src/doctor/` contains the checks, Steam reader, transaction code and fixture tests.
- `doctor/quick.rs`, `doctor/server.rs` and `doctor/admin.rs` (with `admin/win.rs`, the registry behind a trait and
  the elevated helper) hold the 0.2.0-dev.33 additions, with fake registry and temporary HKCU tests. Tests never write HKLM.
- The launcher uses `commands/doctor.rs`, `doctor_quick.rs`, `doctor_server.rs`, `doctor_admin.rs`, `DoctorPage.tsx`
  and `pages/doctor/` (the restore, server and Windows sections). The quick check's dialog is in
  `SfiWarningDialog.tsx`. The Doctor page and MCP confirmation strings are localized. Quick checks, server validation,
  data recovery and Windows actions have no new MCP tools.
- [MCP](mcp.md) exposes the read-only scan and two destructive tools. Each write needs `confirm: true` and
  the player's Yes. A popup that cannot display a complete name or list refuses the request.
- The [support report](support-report.md) includes a redacted summary of known repairs. It omits the private
  snapshots, filenames, free text and errors from the history attachment.

## Not covered

Doctor does not check the system-wide exploit protection setting, or servers on rented or remote hosts.
