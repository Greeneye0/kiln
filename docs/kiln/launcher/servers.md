# Servers in the Kiln Launcher

Dedicated servers the launcher lists, installs, runs and administers. Code: `crates/kiln-manage/src/server/**`,
`src/admin/**`, `src/modpack.rs`; Tauri commands `launcher/src-tauri/src/commands/{server,admin,modpack}.rs`; pages
`launcher/src/pages/servers/**`. Contracts: [contracts.md](contracts.md) sections 4, 7, 9;
admin transport: [admin-protocol.md](admin-protocol.md).

## Build & features (since 0.2.0-dev.32.15)

A dedicated server's overview shows one **Build & features** panel: verification status, how many capabilities are off,
and an expandable list of readable feature names and Kiln's reasons. While the server runs it sits at the top of the
overview; while it starts, at the top of the start's column, above the stages. Both read one selection of the current
run's report, and an expanded list scrolls with the page, so the numbers and the console stay within reach. In
0.2.0-dev.32.15 and 32.16, a server with the web panel mod (Kilnwarden) gained another copy of the panel each time the overview
updated, each older copy frozen at its old counts: the panel and **Open web panel** had the same React key. Since
0.2.0-dev.32.17 the panel has no key and the page shows one. Real gaps come first, then the separate waiting-for-session
count. Since 0.2.0-dev.33.22 a collapsed **Not in this version** group follows for `unavailable` rows with reason
`reserved`. They stay out of the off count. **Client features (normal on a dedicated server)** groups wrong-side
rows and, in legacy reports, known missing client-only services. Both groups leave **Verified** unchanged.
Missing server services, unknown reasons and real symbol gaps still count as off, even when their names start
with `ui.`. On a verified build these gaps give **Verified with holds**. The panel leaves build policy unchanged.

For local servers, `server_status.build` checks the executable now against the installed build records, even when
stopped. `server_status.capabilities` reads `kiln/state/capabilities.json` only when `boot.json` belongs to the running
server and both reports give the same process, executable, side, core version and boolean `exe.verified`.
The run must match by boot id since 0.2.0-dev.32.17 or by write time with older Kiln. A missing file or a stale
report means an unknown count, never zero off. After an update an old boot cannot certify the new executable. A local
start/restart also discards the cached previous run: until a new boot and its paired snapshot arrive, the panel says
Kiln has not reported this run's features. Windows checks the server PID; Linux does not compare a Linux PID with a
Wine PID (the backend checks process start and file time). Since 0.2.0-dev.32.17 `boot.json` has `bootStarted`, the
boot's start to the millisecond, so a run that starts within the same second as the launcher's Start or Restart is
shown. An older Kiln writes `started` and `written` to the second only: a run of it that starts within that second, and
whose `bootMs` cannot prove it started after it, stays unknown for that run rather than risk showing the previous one.
Remote SSH and rented hosts do not currently supply this snapshot or executable check, so their overview leaves the
panel out (it could only say "unknown") and never reuses a local server's report. See [capabilities](../services/caps.md#launcher-display-since-020-dev3215)
for the count's meaning and the source schemas.

## Kinds of server (`ServerInstance.runner`)
| Runner | What | Start | Stop |
|---|---|---|---|
| `kilnctl` (Linux) | a kilnctl instance file (`~/.config/kiln/instances/<id>.toml`), Wine (pinned GE-Proton) with its own prefix `<dir>.pfx`, a SteamCMD install | Wine in its own session (`setsid`), output appended to kilnctl's run log (the capture file) | `systemctl --user stop kiln@<id>` when that unit runs, else SIGINT, the save, `wineserver -w` (SIGKILL + `wineserver -k` after the stop timeout) |
| `steam` | a server the Steam client installed (found in the Steam libraries, `source: "steam"` until imported) | Linux: without Steam, the Proton build's own wine in Steam's Proton prefix (below); Windows: like `windows` | SIGINT (Windows: like `windows`); **refused while players are online** (A2S, else the admin `players` op) |
| `windows` | the exe, on Windows | the exe with `CREATE_NO_WINDOW`, output into the capture file | Ctrl-C into the server's console (AttachConsole + GenerateConsoleCtrlEvent; the game saves and exits), else the admin `save_now` op, then TerminateProcess |
| `remote` | another machine over SSH (`remote {host, port?, dir, instance?}`) | `ssh <host> kilnctl start <instance>` | `ssh <host> kilnctl stop <instance>` |
| `rented` (0.2.0-dev.31.33) | a server at a game host, reached only through its file access: SFTP, FTPS or FTP ([Rented servers](#rented-servers)) | refused: the host's panel | refused: the host's panel |
| `control` (0.2.0-dev.33.2) | a Kiln server image or kilnctl daemon on another machine, reached through its password-protected control port ([Remote Kiln servers](#remote-kiln-servers-control-port)) | `host.start` over the port (its page); refused in kiln-manage | `host.stop` over the port, with a countdown; refused in kiln-manage |

A start returns when the game log says `LoadEcsScene to Run` (or fails: the process vanished, 10 min timeout). kilnctl
and the launcher manage the same kilnctl instances; `kilnctl status <id>` and the launcher agree.

## Start stages

`kiln://task` carries an optional `stage` alongside `progress` and `message`. A local start reports these stages in order.

| Stage | What happens |
|---|---|
| `preparing` | Check the instance and prepare its active profile when required. |
| `wine` | Resolve the Wine or Proton runner and prepare its prefix as needed. Only where a Wine runs the server (kilnctl, a Steam install on Linux): a Windows server and a Steam install on Windows skip it. |
| `process` | The runner has spawned (the start message includes its PID) and the process has written no log yet. |
| `world` | The process writes its log (the game's, or Kiln's from inside it): wait for the readiness line while reporting game-log progress. |
| `running` | The server has reported that its world is ready. |

A restart starts with `stopping` and then follows the start stages. An SSH start reports `preparing` before the
command and `running` when remote `kilnctl start` succeeds.

A start ends on either readiness sign: the game log's `LoadEcsScene to Run`, or Kiln's own
`tick: server world 0x… started` in `kiln/logs/kiln.log`, which can reach disk well before the game flushes its log.
`ServerStatus.state` reads both too (kiln.log only when written since the server process started: Kiln renames the
last run's log when it starts), so a start that ended on Kiln's line does not read as starting again afterwards.

The new-server wizard's Try again sends `server_create` again with `resume: true`: a create that failed half way
left the server listed (its instance file is written first), and a resumed create finishes that server in the same
folder (it keeps the instance file and runs the copy, SteamCMD, the config and the prefix again). It is refused for a
server in another folder, one that runs, and anything a create does not make (a Steam library install, a remote
server).

`ServerStatus.lastStartS` is the last successful local start's elapsed time from spawn to readiness in whole seconds.
The launcher writes it atomically to `<state>/<id>.run.start.json` beside the capture log, using the same instance
name as the log. Failed and canceled starts preserve the previous value. The field is available while the server is
stopped and can seed a time estimate during the next world load. It is `null` before a measurement is available and
for remote servers.

**No window, ever**: the server's output shows only in the launcher. Every
local start sends the server's stdout and stderr into its capture file and gives it no terminal, so Wine gives it a
console without a window; the server runs in its own session and outlives the launcher. No Wine process the launcher
or kilnctl starts (the server, `wineboot`, `reg`) can reach a display: `DISPLAY` is unset and `WAYLAND_DISPLAY` names
a socket that does not exist (`kiln-no-display`). Unset is not enough: libwayland then connects to
`$XDG_RUNTIME_DIR/wayland-0`, the desktop's compositor (measured: two connections from a server start in a prefix
without `Graphics=null`), so a console, message box or crash dialog would open on the desktop. The server runs fine
without any display (measured, GE-Proton 11-11).

**Steam installs** (`server::proton`, Linux). Steam's Play button (and `steam://`) runs the server through Proton's
`steam.exe`, which gives every console program a console window (a Steam-started server shows one, titled
`S:\steamapps\common\EnshroudedServer\enshrouded_server.exe`). The launcher starts it itself, with what Steam would
use, read-only from Steam's files (never writes Steam's configuration or the prefix's registry):
- the Proton build: the app's mapping in `config/config.vdf` (`CompatToolMapping/2278520`), else the default mapping
  (app 0), else the build named in the prefix's `config_info`; looked up in `compatibilitytools.d` (folder or
  registered name) and Valve's `steamapps/common/Proton*`;
- the prefix `<library>/steamapps/compatdata/2278520/pfx` (missing: "start it once from Steam"); refused when Proton
  would upgrade it first (`<compatdata>/version` differs from the build's `CURRENT_PREFIX_VERSION`);
- the launch options (`userdata/*/config/localconfig.vdf`): `VAR=value` words before `%command%` are the environment
  (`WINEDLLOVERRIDES` is added to Kiln's `mshtml=;dinput8=n,b`; `WINEPREFIX`, `DISPLAY`, `LD_PRELOAD` are left out),
  words after it are arguments, wrappers (`gamemoderun`) are left out; all noted in the console.
The server then runs under `<build>/files/bin/wine` like a kilnctl instance, with fsync as Proton's own script has it
(since 0.2.0-dev.33.34; `PROTON_NO_FSYNC=1` or `WINEFSYNC=0` in the launch options turns it off); without `steam.exe` it loads the
`steamclient64.dll` next to it, like a SteamCMD install. Valve's own Proton builds are made for Steam's runtime
container; their wine is run directly too (works for GE-Proton; untested for Valve's).

**Where servers come from** (`instance::list`): kilnctl instance files, then launcher records `<data>/servers/<id>.json`
(steam/windows/remote servers, renamed entries), then Steam installs nobody recorded (ids `steam`, `steam-2`, ...).

**New server** (`server_create`, Linux): writes the kilnctl instance file (the same text as `kilnctl init`, wine pinned
to the newest GE-Proton), copies the game files with `cp -a --reflink=always` from `reflinkFrom` when given (free on
btrfs/XFS; config, saves, logs, Kiln and dinput8.dll are not copied), runs `steamcmd +app_update 2278520 validate`
(progress from its `progress:` lines), writes `enshrouded_server.json` (name, port), creates the prefix (`wineboot -i`,
`Graphics=null`). Kiln goes in afterwards with `server_deploy` (a runtime bundle through `kiln_manage::install`).
**Import** (`server_import`): a Steam library folder becomes a steam record; any other folder a kilnctl instance.
**Duplicate** (1.0.0; `server_duplicate_plan`, `server_duplicate`; `kiln_manage::server::duplicate`): a second server from
one on this PC, to try mods on. The same game files, Kiln version, mods, their settings and the server's settings, in a
folder of its own.
- Its own: name, id, folder, ports, backup folder, Wine prefix (made at its first start), install id, server id, control
  key, and a new password for every player group that had one. If the first server uses a launcher profile, the copy
  gets a copy of that profile; where that can't be made, the result says so. Tokens, keys, passwords and the fixed server
  id in that profile's settings are emptied too and named (`profile config/<file> <key>`).
- Left out, and named in the result: the data folders of Kiln.Admin, Kiln.Network and Kilnwarden, and any token, key or
  password in a settings file (the value is empty in the copy). Kilnwarden has to be set up again there. A secret a mod
  keeps inside its own folder under `kiln/mods` is not looked for.
- The world is off at first: a test server without it can't be mistaken for the real one, and the copy is small. With
  it, a running server's world comes from its last whole save: the files are copied between two looks that find nothing
  written, and every world file of the copy is checked.
- Room: on btrfs and XFS both servers share the unchanged files and the copy takes almost none. Elsewhere it is a full
  copy (no hard links: a change on one server would change the other). The free space is checked before.
- The first server is only read; its own start and update wait until the copy is made. The copy is built beside its place
  and moved there in one step, and listed last. A failure or Cancel deletes everything made until then.
**Remove** forgets the server; `deleteFiles` also deletes its folder and its own prefix and backups (never a Steam install,
never while it runs). Only backups with this server's complete name go, even in its default backup folder.
A custom prefix or one shared with another server stays. If another server keeps its world or other files in this
server's folder, nothing is deleted and the error names that server. Removal also stops if deleting a folder would
take part of another world, a custom prefix or files to keep in a backup folder inside it.

## Supervision: restarts, crash restarts, the update before a restart (0.2.0-dev.31.31)

What it covers: scheduled backups with a number to keep, daily restarts, crash recovery, an
own SteamCMD location and a game update on restart. The schedules themselves (backups every N hours or at times with
keep-K, daily restarts with in-game warnings) are Kilnwarden's (the web panel mod: its Schedules and Supervision pages);
Kiln provides what brings a server back and the settings Kilnwarden reads and writes. Code:
`crates/kiln-manage/src/server/supervise.rs` (the decisions and the driver), `launcher/src-tauri/src/supervise.rs` (the
launcher), `runner/kilnctl/src/supervise.rs` (`kilnctl supervise`), Kiln.Admin's `Ops.Supervisor.cs` and `Ops.Restart.cs`.

**What a supervisor does.** It starts the server with `KILN_RUN_ID` (this run) and `KILN_RESTART=<its name>` in its
environment, then looks every few seconds:
- **A restart someone asked for** (Kiln.Admin's `server_restart`: a Kilnwarden restart schedule, its Restart button):
  the server counts down in chat, saves, writes `kiln/data/kiln-admin/restart.json` with this run's id and exits 0; the
  supervisor starts it again.
- **A crash**: the process is gone with none of the signs of a stop (no stop asked for through the supervisor, no marker
  of this run, no `Trigger gameflow shutdown` in the game log and no `lifecycle: the game began its shutdown` in kiln.log
  since the run started). The supervisor starts it again and links the newest `kiln/crash-reports/` file written during
  the run. A server that dies before its world ran, on a start the supervisor did not make, is a failed start (that
  start's own error), not a crash.
- **Never after a deliberate stop.** The launcher's Stop, Restart, Update the game, Install Kiln and Remove, and Ctrl-C in
  `kilnctl supervise`, say so before they stop the server; a stop from anywhere else that lets the game save (kilnctl,
  Steam, a console's Ctrl-C) logs the game's shutdown line. Either wins over a marker and a crash, and calls off a
  restart that waits for its backoff.
- **Backoff and limit**, for every restart the supervisor makes (requested or after a crash), so nothing loops: it waits
  10 s, then 30 s, then 60 s (the last wait repeats); after 3 restarts in 10 minutes it gives up and says why
  ("restarted 3 times in 10 minutes: not again until it is started by hand"). A start by hand ends the give-up.
- **The update before a restart**: when the marker says `"update": true` (`server_restart {update: true}`, Kilnwarden's
  "Update the game first") or `supervisor.json` says `updateOnRestart`, SteamCMD updates the game first (`app_update
  2278520` without `validate`: only what changed). A Steam install is left to Steam. A failed update is logged and the
  build there starts.

**The files** (Kiln.Admin's data folder `kiln/data/kiln-admin/`):
- `supervisor.json` (format 1): `crashRestart {enabled (default true), limit (1-10, default 3), windowMinutes (1-1440,
  default 10), backoffSeconds (1-8 waits of 0-3600 s, default [10, 30, 60])}`, `updateOnRestart` (default false).
  Kiln.Admin's `supervisor_set` writes it (Kilnwarden's Supervision page); a hand edit works too. A file that can't be
  used (not JSON, out of range) counts as the defaults, and the state file says why. It never names a program or a path.
- `supervisor-state.json` (format 1), written by the supervisor: `via` ("launcher", "supervise", "kilnctl"), `runId`,
  `pid`, `heartbeat` (rewritten at least every 20 s while it watches), `phase` ("running", "waiting", "restarting",
  "stopped", "gaveUp"), `nextRestart`, `gaveUp`, `restartsInWindow`, the settings in use, `steamcmd` (the program it
  runs), `lastExit {at, kind: stopped|restart|crash|failedStart|elsewhere, why, report?}`, `lastRestart`, `lastUpdate`
  and its last 30 log lines. Kiln.Admin returns it with `supervisor_get`, and counts a restart as supported for a
  launcher or supervise run only while this file names the run and its heartbeat is younger than 60 s
  ([admin-protocol.md](admin-protocol.md) section 11).

**SteamCMD location.** Settings > Game & Kiln > SteamCMD (`settings.json` `steamcmdPath`): the
program, or the folder that holds it (steamcmd.exe on Windows, steamcmd.sh or steamcmd elsewhere; the Windows SteamCMD is
refused on Linux, where it would run under Wine). It is checked when it is saved and never run then; empty: `steamcmd` on
PATH, as before. It is used for New server, Update the game and the update before a restart. kilnctl has its own:
the instance key `steamcmd = "<path>"`, and `kilnctl supervise --steamcmd <path>`. Only these set it: nothing a server
or a web panel says changes which program the launcher or kilnctl runs (Kilnwarden shows it read-only).

**What runs where.**

| Where the server runs | Requested restarts (and the update first) | Crash restarts | While |
|---|---|---|---|
| Started by the Kiln Launcher (Windows or Linux) | the launcher | the launcher, with supervisor.json's backoff and limit | **only while the launcher runs**: closing its window quits it unless **Keep running in the tray when closed** is on (0.2.0-dev.32.9); a quit launcher leaves the servers running, unsupervised (Kiln.Admin then says "restart: unknown"). A launcher started again takes over the servers its earlier run started that still run (by their run record, below) |
| kilnctl's systemd unit (Linux, 24/7) | `kilnctl run` exits 75, the unit starts it again; `kilnctl run` runs SteamCMD first when asked | systemd: `Restart=on-failure`, 15 s, at most 5 starts in 10 minutes (the unit's numbers; supervisor.json's are not used) | always (the unit) |
| A plain Windows dedicated server | `kilnctl supervise <server folder>` | `kilnctl supervise`, with supervisor.json's backoff and limit | while `kilnctl supervise` runs (below) |
| A rented host or a container | the host decides; with `KILN_RESTART=host` (a container with `restart: unless-stopped`) Kiln.Admin says "supported" | the host's own | the host |

The launcher supervises the local servers it starts (kilnctl instances, Steam installs, Windows servers), never a
remote one (that machine's kilnctl does), and never a kilnctl instance whose `kiln@` unit is active (systemd does).

**After a launcher restart (0.2.0-dev.32.14).** A start records the server's process once it is there
(`kiln_manage::server::adopt`): `<id>.run.proc.json` beside the capture file (`~/.local/state/kiln/` on Linux,
`%LOCALAPPDATA%\Kiln\state\` on Windows) with the pid, the program's path, the process start (`linux:<boot id>:<start
ticks>` from /proc, `windows:<creation time>` from GetProcessTimes), the run id and who supervises it. A launcher started
again (after its self-update, a crash or a quit) takes a running server back only while all three still match, so a pid
the system gave to another process is never taken; console, status, Stop and the supervision then work as before the
restart. Before a self-update's restart or installer, and on exit, the launcher checks its supervised servers' records
(`Supervised::leaving`: a missing record is recreated only with positive process run provenance). A server started by
0.2.0-dev.32.13 or earlier has no record: on Linux its `supervisor-state.json` counts only when it names the pid, its
heartbeat is no older than the process, and the process's initial `KILN_RUN_ID` and `KILN_RESTART` match. Windows cannot
prove legacy ownership through its limited-query process API, so these older runs show the notice instead. A corrupt
or mismatching record never falls back to the legacy heuristic. A stop that ended the run, and Remove, drop the record.
Concurrent writers use separate exclusively created temporary files and atomic replacement, never a shared temp file.

When a server process runs from the folder that the launcher cannot plainly call its own run, `ServerStatus.stillRunning`
says why: `noRecord` (no record names it: started from Steam, by hand or by an older launcher), `otherProcess` (the
recorded run ended and another process runs), `rights` (Windows: it runs with rights this launcher does not have, i.e. it
was started while the launcher ran as administrator) or `hidden` (Windows does not let this launcher read its program).
The server's pages then show a notice with **Stop** (the normal stop) and **Keep running** (`server_keep_running`: that
process is the server's run from then on, without supervision; refused when another process runs by then). A Start is
refused with the same words while any server process runs from the folder: nothing is blocked silently. A process whose
program the launcher may not read no longer reads as "not running" on Windows. When the system refuses a stop (Ctrl-C
and the end need rights the launcher lacks), the launcher asks Kiln.Admin to save and stop the server from inside
(`server_restart` with no countdown, by "Kiln Launcher (Stop)"); this requires the native process identity and its
loopback TCP listener's OS-reported owner to match. A shared file bridge is never used for this destructive fallback.
Without a verifiable Kiln.Admin endpoint the error says how to stop it (start the launcher as administrator once, or
end enshrouded_server.exe in Task Manager). Every local stop holds the original process (a Linux pidfd or Windows
process handle) and rechecks its exact identity before signalling, force-ending, or asking Kiln.Admin to save/stop.
An unreadable identity is never signalled on the strength of a recorded pid alone. A server that kilnctl's systemd unit
runs gets no notice.

(0.2.0-dev.32.17) When Kiln is in the folder of a running launcher-managed local server but this run never loaded it,
`ServerStatus.kilnSilent` says so (`run::kiln_silent_of`): Kiln's `dinput8.dll` writes `kiln/logs/proxy.log` first thing in
every start, and this run left none (nor a `boot.json` or Kiln.Admin endpoint) once a fresh log says its world runs or
45 s passed. The run record must say this start expected Kiln: `KILN_DISABLE=1` starts are not warned about. Older
records and starts outside the manager have unknown intent and do not trigger the warning. It
names the pid, the installed Kiln, the process start, the last `proxy.log`'s time and, on Windows, whether the server
process and the launcher have Windows' "prefer system images" rule. The server's pages then show "Kiln did not load on
this server" with **Repair** (stop, `server_deploy` of the installed version's bundle, else the newest for servers, and
start again), and a support report gets the finding `server-kiln-silent`. The Servers list's ··· menu offers **Reinstall
Kiln** for a server on the newest Kiln (the same version again), where its **Update Kiln** used to stay greyed out.

(1.0.0) When a running local server has loaded mods that defined new building or terrain materials while it ran,
`ServerStatus.pendingMaterials` (`kiln_manage::server::pending_materials`) reports their count and mods (`id`, display
`name` when known, `count`): `kiln/data/worldtables/pending/<mod>/<block>.json` entries (`buildingMaterials` or
`terrainMaterials`) whose `(mod, block)` is not in this start's `kiln/data/worldtables/status.json` `materials` or
`refused` (nor unchanged boot `errors`) and whose mod is loaded in a fresh `kiln/state/mods.json`. Absent when none
wait, while stopped/starting, when `status.json` or `mods.json` is missing, stale, unreadable, or `off`, and for
remote/rented servers. The server's pages show a "Restart needed" banner with the count, mod names and the page's own
**Restart** button (`PendingMaterialsNotice.tsx`).

Windows' "prefer system images" rule (the image-load mitigation PreferSystem32Images) makes the loader take a DLL from
System32 before the exe's folder, and every process passes it on to the processes it starts; a creation attribute cannot
turn it off for a child. A launcher that inherited it (from its installer, started by a program that had it) would start
every server with Windows' own `dinput8.dll`: the server runs vanilla and writes no `proxy.log`. This mechanism was
reproduced on win1 with a stand-in server. A player reopening the launcher before his successful start is consistent
with it, but his failed process's policy was not recorded. Such a launcher (launcher.log says so
once at its start: `windows: this launcher has Windows' "prefer system images" rule ...`) starts a Windows server as a
child of the desktop's shell, Explorer, which has no such rule (`run::spawn_windowless`, PROC_THREAD_ATTRIBUTE_PARENT_PROCESS:
the server's rule, token and job come from Explorer; only its stdin and output handles are passed). The shell must
have the same user, session and integrity as the launcher; otherwise no handles are copied into it and the usual
start is used, with a warning. An elevated launcher is never silently downgraded to a non-elevated Explorer. Without a usable
shell the start goes as before and its task says Kiln may not load and to open the launcher again from the Start menu.

**A plain Windows server: `kilnctl supervise`.** `kilnctl.exe` is in the runtime package:

    kilnctl supervise "D:\EnshroudedServer" [--steamcmd "C:\steamcmd\steamcmd.exe"]

It starts the server without a window (its output in `%LOCALAPPDATA%\Kiln\state\<id>.run.log`, the id from the folder's
name), stays in its console and restarts the server as above; Ctrl-C stops the server with its save and ends.
Closing the window ends only the supervisor (the server keeps running unsupervised). To have it start with Windows,
add a Task Scheduler entry by hand (Kiln installs none):
- Task Scheduler > Create Task. General: "Run only when user is logged on" (it needs a console), name it.
- Triggers: At log on (or At startup, with "Run whether user is logged on or not": then it runs without a visible
  console and is stopped from Task Scheduler, which ends the server without its save: prefer At log on).
- Actions: Start a program, `C:\path\to\kilnctl.exe`, arguments `supervise "D:\EnshroudedServer"` (and
  `--steamcmd ...`).
- Settings: untick "Stop the task if it runs longer than 3 days".

## Console
`kiln_manage::server::console`, component `ServerConsole.tsx` (on the server's Overview).
- **Capture file** `<state>/<id>.run.log` (`$XDG_STATE_HOME/kiln`; Windows `%LOCALAPPDATA%\Kiln\state`): the file
  `kilnctl start` already writes. Each start appends a marker (`---- kiln-launcher start <id> at <time>`, kilnctl's
  `---- kilnctl start ...`) and `kiln-launcher: ...` notes (what ran, Proton build, launch options); a start rotates a
  file over 8 MiB to `.old`. The console shows the last run (up to 5000 lines, `truncated` when cut).
- **Reattach**: the server writes into the file, not into the launcher; a reopened launcher reads it again.
- **Levels**: the game prints every line of `logs/enshrouded_server.log` to stdout without its `[I|W|E time]` prefix
  (stdout = the game log + Wine/Steam lines, in lockstep, not buffered); a captured line takes the level of the same
  text in the game log. Wine's `err:`/`warn:`/`fixme:` lines and `wine: ...` are known by prefix; the launcher's and
  kilnctl's lines are `meta`.
- **Source**: `capture` while the capture is no more than a minute older than the game log; else `gamelog` (the
  server was started by Steam, systemd or by hand: its game log, levels from the prefixes); `none` before any output.
  A follower re-checks every 2 s and sends a `reset` when the source changes.
- **Commands**: the command line (`kiln>`) runs Kiln commands over the server's shared admin session (`admin_call` op
  `command_run`) while Kiln.Admin is connected, with Tab completion (`command_complete`), history, "run as" a player
  and the command list (`commands_describe`); mounted only while the server runs.
- Tauri (contract additions): `server_console_open(serverId, maxLines: number | null)` ->
  `{subscription, serverId, source, path, lines: {text, level}[], truncated}`; `server_console_close(subscription)`;
  event `kiln://console {subscription, serverId, reset, source, path, truncated, lines}` (lines in batches of up to
  2000, every 0.5 s; `reset`: the lines replace the view). At most 16 open consoles (the oldest is closed). Remote
  servers: `unsupported`.

## Pages (`/servers/:id/...`)
One grouped list per server replaces the server tabs and the admin tabs (`launcher/src/shell/serverNav.ts`): Run
(Overview, Logs, Tick stats), World (Players, Map, Zones, Spawn, Creatures, Combat, World), Data (Items, Game data,
Content, Permissions), Files (Settings, Configs, Mods, Backups, Saves, Modpack, Crashes). The layout
(`ServerLayout.tsx`) shows the server's name (a button: change server), its live sentence (state, uptime, players, the
admin connection) and Start or Restart and Stop; Update the game, Install Kiln (Update Kiln once the folder has Kiln:
`ServerStatus.installed` or a running Kiln), the admin transport and Remove sit in its `···` menu (Install Kiln only for
local servers). It holds the shared admin session while the server runs. (0.2.0-dev.32.25; `pages/servers/ServerFolder.tsx`) Under the live sentence, the server's folder: the path
in mono, shortened in the middle (the whole path on hover), with Open folder and Copy path; a remote or rented server
shows its host and the folder there, with Copy. Overview shows it too, labelled, and the `···` menu and the server
list's right-click menu have Open folder for a server on this PC.
- **overview, "Join at"** (1.0.0; `server_join`, `kiln_manage::server::join`; `pages/servers/ServerJoin.tsx`): for a
  server on this PC, what players type into the game's "Search by IPv4": `127.0.0.1` for this PC, the IPv4 addresses of
  the home network (the adapter's name where there are several), VPN addresses marked as such, and the UDP query port,
  each with a copy button. Adapters of virtual machines and containers are left out. When `ip` in
  `enshrouded_server.json` names one address, only that one is listed. Friends from outside need the public address and
  the forwarded port; the launcher asks no outside service for that address and shows it only when an adapter of this PC
  has it. The addresses are read again every 30 seconds.
- **overview**: the Console (above) and an aside: step p99 over the last minutes (tick stats), steps per second, max
  step, run by, port, admin endpoint, policy, game and Kiln versions, pid. A local server without Kiln gets a banner
  above them, "Kiln isn't installed" with Install Kiln (the same dialog as the menu; held, with "Stop the server to
  install it.", while it runs). The install's toast adds "N changed files kept in backups" when it replaced Kiln files
  changed by hand. While the server runs with a web panel mod enabled, "Open web panel" (`admin_open_web_panel`)
  opens it in the browser, signed in as the owner. The mod is Kilnwarden (`kilnwarden`) or, before its rename, Kiln
  Web Admin (`kiln-webadmin`, the 0.1.0 test builds; launchers 0.2.0-dev.31.2 to 31.13 know only this id); with both
  enabled the button is the same (Kilnwarden stays off by itself and says so in kiln.log, and the old copy's panel
  opens). `pages/servers/webPanelMod.ts`. (0.2.0-dev.31.19) When Kilnwarden names its own address on the internet
  (hosted access `https://<name>.kiln.nexus`, Kilnwarden 0.1.4) and the launcher's quick check of it passes, the panel
  opens there; the status says so, with "Open on this computer instead" beside it. When the check fails it opens on this
  computer and the status says why ("didn't answer in time", "isn't ready for the launcher's sign-in").
  (0.2.0-dev.31.20) Under the buttons, the server's "Always open the web panel on this computer" switch (off by default;
  kept in the launcher's data folder, `web-panel-settings.json`, for local and remote servers): while it is on, Open web
  panel opens the panel on this computer and never checks the hosted address. Its one line says why someone would want
  it: hosted addresses go through frostdev.io's relay (encrypted end to end), and this computer's address only works
  from this computer.
- **logs**: the shared LogsFor (kiln.log, the game log, proxy.log, mod logs). **ticks**: the tick stats.
- **settings**: `enshrouded_server.json`: name, slots, port, chat, preset, every difficulty setting (the game's
  ranges, minutes stored as nanoseconds), user groups (passwords unique, permissions, reserved
  slots), bans. Validated; only the values that change are written, every other byte stays (layout, `4.000000`, unknown
  keys, a BOM, line ends). Refused while the server runs (the game rewrites the file). (0.2.0-dev.32.2) Rights go under
  the game's own keys (`canKickBan`, `canAccessInventories`, `canEditWorld`, `canEditBase`, `canExtendBase`); Kiln up to
  0.2.0-dev.32.1 wrote `CanKickBan`.., which the game never read (it then used its defaults: canEditWorld on, the rest
  off). Such a key alone is shown under the game's key and moved there by the next save of the groups or local start;
  beside the game's key the game's wins, the page asks the player to check each group's rights, and the next save of
  the groups drops the old key. A save sends of each group only what changed on the page (the file keeps the rest, a
  hand edit included); it is refused when a key it changes is written twice in the file, or when a group the page read
  is gone from the file.
- **configs**: while the server runs, the live configs (admin ops `config_list`, `config_set`, `config_reload`: Kiln
  checks each change and applies it at once, except entries marked Restart); while it is stopped, the shared
  ConfigEditor on `{server: id}` (offline JSONC edits). (0.2.0-dev.32.37, [server-locked-settings.md](../server-locked-settings.md))
  A switch in the page header, "Settings" | "Locked for players" (`?view=locks` opens the second), picks the view. **Locked
  for players** is the server owner's choice of which mod settings joined players take from the server: a Lock all
  switch, then a switch per mod, per config and per setting (a switch that covers some locks is the third look,
  `aria-checked="mixed"`, and a click on it locks), the author's `[Personal]` and `[Synced]` hints as small words, a filter
  box, every switch saves at once with a toast. The rules are the server's `kiln/config/locked-settings.json`
  (`{lockAll, lock[], unlock[]}`): a running server answers the admin op `config_locks` and takes a switch as `config_set`
  on its config `locked-settings` (`lockAll`, `unlock`, `lock`, one call per changed list; Kiln applies them at once and
  sends the new locks to the players who are connected); a stopped server has no admin, so the launcher builds the page from
  the files (`pages/servers/ServerConfigLocks.tsx`: `config_list` + `config_read` of every Kiln schema snapshot, with
  `config_read` of `locked-settings.json`, which is no rules when the file is missing) and writes the same three paths with
  its own `config_set` (the file is made when it is missing, comments kept); they apply at the next start. The decision of
  each setting is `src/admin/configLocks.ts` `decide`, the same table as Kiln's `ConfigLocks.Decide`
  (`unit/config-locks.test.ts` and `managed/tests/Kiln.Api.Tests/ConfigLocksTests.cs`). **Use my settings**: a dedicated
  server never runs a mod's client part, so a client config (Kiln Auto Loot's) is only files there. For a mod the server
  has, the page lists the player's own client configs of their active profile that the server lacks ("Not on the server:
  players keep their own") or has only as defaults, each with **Use my settings**, which is `config_copy` (profile to
  server: the values file and its schema snapshot, never over an existing values file). Local servers only (a rented or
  remote server's folder is not on this PC); the launcher's host seam `AdminHost.useOwnSettings`
  (`pages/servers/ownSettings.ts`) hands it to the same page that runs in Kilnwarden, which has none.
- **mods** (0.2.0-dev.32.25;
  `pages/servers/ServerModsPage.tsx`, `ServerModsPanes.tsx`, `serverModsModel.ts`, `serverModsFlows.ts`,
  `kiln_manage::server::{manage, effects}`). Two panes:
  - **The server's mods**: one table of every mod in the server folder the page knows (`kiln/mods/*` folders and `.kiln`
    packages, `kiln/native/*`, the engines' mods, switched-off ones under `kiln/disabled/`) and what the running Kiln
    says about each (admin op `mods`: state, tick cost, faults): icon, name and id, version, a `.kiln` badge, the kind
    when it is not Kiln, "Client only" for a mod made for the game client, and the warnings below as badges ("Skill
    costs", "Changes characters"). The flame switches a mod on or off for the next start (`server_mod_enable`: an empty
    `.disabled` file, or the package or engine copy moved into `kiln/disabled/<kind>/`). Clicking a row opens its facts
    below the list (`mod_reload`, `mod_unload`, `mod_load`, `mod_test` while the server runs; Close hides them, so the
    list keeps the room). Rows have checkboxes: the picked ones are switched on or off, removed, or dragged together.
  - **The Library**: the Library's mods with icons, a search and the version a server would get (`defaultVersion`, the
    server copy of a download that has both). Each says what it is to this server: nothing (not there yet: Add), "On
    the server", "On the server: <version>" with Update when the row's version is an update for the server's (since
    0.2.0-dev.33.2 a real newer-than, as the update check decides an update: `serverModUpdates.ts` `isNewer`, semantic
    version precedence, a pre-release below its release, build metadata not compared, as
    `kiln_manage::updates::github_select::compare`; a version that is not a semantic version is never newer; before,
    any other version had Update), "On the server: <version>" alone when the server's is newer or the same version,
    can't be ordered, or is a copy put there by hand that can't be told to be this mod (its menu still has Use
    <version> and Add another version...), or "Not needed on a server" (made for the game client only, or a
    package for Enshrouded ModLoader; these sort last and can't be dragged). Plugin DLLs and XHL mods are not
    listed (a server folder does not take them from here); EMF mods are, since 0.2.0-dev.33.40. Under the search (0.2.0-dev.32.37), while its mods run in
    more than one place, the side filter of the main list ([app.md](app.md#the-list-of-every-mod-play), "Filter"), with
    one chip more: **All**, **Server + Both** (what a dedicated server loads: the mods for the server only and the ones
    for both), **Server**, **Both**, **Client** and, while one has no known side, **Unknown**, each with how many of
    what the search leaves it holds (`components/SideChips.tsx`, `serverModsModel.ts` `librarySide`). A row's side is
    the one of the copy the row would add, so a download with a client and a server copy counts as the server copy's.
    Add picked adds the picked rows shown. The choice starts at All for each server.
  - **Drag in and out.** A Library mod dragged onto the server's pane goes on the server (a new one, or an update of
    the one there); a server mod dragged onto the Library comes off it. Picked rows go together. The drag is the page's
    own (pointer events, 5 px before it starts, so a click stays a click; Esc drops it): the desktop window's file drop
    is HTML drag and drop, which the Windows webview does not give pages for in-page drags. Files dropped from the
    desktop still go through the Add mods dialog below.
  - **Add / Update** (Library row, its button or menu: Add to <server>, Add another version..., Show in Library) and
    **Update to...** (server row menu) go through `server_mods_check` (the add's plan for Library entries: where each goes,
    `new`/`update`/`same`/`refused`, `live`, `byHand`, `effects`), then `server_mods_add`. "Update to..." and "another
    version" pick from the Library's versions as cards (version, when it came in, its side, the server's own marked).
    A copy put there by hand with that id is replaced only after a yes (`AddOptions.replaceByHand`), into the
    launcher's backups as a removal is (the result's `backup`); so are the other copies of a Kiln id (a folder and a
    `.kiln` of the same id, `alsoReplaces`). A running server loads a Kiln mod at once; a change that needs it stopped
    (an engine mod, a native mod's update) asks first (it disconnects the players), then runs as one flow: stop,
    change, start again (flow kind `mods`).
  - **Remove** (row menu, the picked rows' Remove, a drag out) never deletes: `server_mods_remove` moves each mod
    (folder, `.kiln` on or off, native or engine copy) into `<data>/backups/server-mods/<server>-<time>/`
    (`backup.json` + `files/<its path in the server folder>`), and the toast has **Undo** for 20 s
    (`server_mods_undo`; `server_mods_backups` lists them). The mod's settings and data (`kiln/config`, `kiln/data`)
    stay on the server. A running server unloads a Kiln mod first (`mod_unload`); when it can't let go of one,
    Kiln.Admin stages the removal for the next start (`update_remove`; Undo cancels it with `update_cancel`). A native
    or engine mod needs the server stopped: the toast offers "Stop, remove and start". A removed Kiln entry's staged
    update, rollback request, kept earlier version, probation and attempts go into the same backup, and a staged
    install of the same id is canceled when no copy is left (docs/kiln/staged-updates.md). A removal that stops part
    way keeps the record of what went into its backup (the error names it), so Undo puts that back too; Undo leaves in
    the backup whatever it can't put back because its place on the server is taken again (a mod, or a kept earlier
    version of it), with a note, and the backup stays until all of it is back. A copy put there by hand
    is removed after a yes (`RemoveOptions.byHand`). **Kiln.Admin** can't be removed or switched off (its menu items
    are greyed with the reason: it runs the launcher's live pages and Kiln's updates on the server and comes and goes
    with Kiln); neither can the files Kiln's receipt lists, and neither is replaced by a Library copy of it (an add of
    one is refused: "part of Kiln").
  - **`.kiln` packages** are mods like folders: listed, switched, updated, removed and put back. A folder and a
    package of one id on the server is a conflict: Kiln loads the folder (`folderConflict`, the row says "Folder
    wins"), and a banner over the list offers "Remove the package" (into the backups, with Undo).
  - **Right-click** on a server row (or its `...`): Switch on/off, Update to..., Remove, Show in files (the mod's file
    or folder selected in the file manager), Copy path, Copy id, Open its settings (Configs with its file picked),
    Open its log (Logs, Mods tab, its log picked), and while the server runs Reload, Unload, Load (or Try again for a
    failed one). On a Library row: Add to <server>, Add another version..., Show in Library, Open folder (when the mod is on
    the server and the server is on this PC) and Open library copy (always). Since 0.2.0-dev.32.37 **Open folder** on a
    Library row opens the mod's copy in the server's mods folder (`libraryRowFolders` in `serverModsModel.ts`:
    `kiln/mods/<id>`, `kiln/native/<id>`, an engine's folder, `kiln/disabled/...` for one that is switched off). A mod that
    is not on the server, and every mod of a rented server, has Open library copy only, and its tooltip says why ("...: it
    is not on this server" / "...: this server's files are not on this PC"). There is no Open game folder here: the
    server's own folder is the one on the page's head and Overview (Open folder, Copy path).
  - **Use a Crucible code** (header, 0.2.0-dev.32.37; shown while Crucible is on; `pages/servers/ServerCrucibleCode.tsx`):
    a Crucible pack on this server from its code, not only from a `.kilnpack` file. The code (or a share or kiln://
    link) is the dialog's one text field, filled in from the clipboard as Got a code? does (Paste too). Open reads the
    pack and downloads what the Library lacks of its server part (`crucible_server_preview`; a client-only mod is never
    downloaded for a server): the pack, its creator, version and Crucible's checks, what goes on and what comes off
    the server (mods that change skill costs marked), the settings files it writes into `kiln/config` and its game
    settings, the server's Kiln when it is too old for the pack (with **Update Kiln**; the pack stays off) or not known,
    then "I trust {creator}'s pack". Put on the server is Pack Studio's "Put on a server" flow
    (`pages/servers/serverPackPut.tsx`, shared by both): the asks first (taking off a mod that changes skill costs,
    adding one that changes characters, replacing a copy put there by hand), a running server as one flow (stop, put
    on, start again, after "Stop {server} to put the pack on?"), then `crucible_server_put`: the server's mods become
    the pack's server part (the launcher's others into its backups, the toast's Undo), its settings and game settings
    written ([crucible.md](crucible.md), "A Crucible code put on a server"). A dropped `.kilnpack` still only adds its
    server mods (below).
  - **Match a profile...** (header): the player's profiles as cards, then `server_mods_match` (`manage::match_plan`):
    what goes on (adds and updates of the profile's enabled mods a server runs), what comes off (the server's mods not
    in the profile, or off in it; never Kiln.Admin), and as notes what is there already, what players only need, and
    what can't go on a server. Each change is a row with a switch; Apply runs the ticked ones (removals into the
    backups with Undo, then the adds). When the server runs and a change needs it stopped (a native or engine mod), Apply
    asks first ("Stop, apply, start again": players are disconnected until it is back), then runs the change as one
    flow; Cancel changes nothing. A server-only mod (Kilnwarden and the like:
    profiles for players rarely have it) starts unticked when it would come off.
  - **Updating** (direct builds): the rows' **Update**, **Update all** above the list, what waits for a restart and
    what the last start loaded, and the server's automatic switch ([catalog.md](catalog.md), "On a server";
    `src/modInstall/Server.tsx`). The marks below are what a build without it shows, and what such a build's rows keep
    for a mod the update itself has nothing to say about.
  - **Update marks** (0.2.0-dev.33.2; `pages/servers/serverModUpdates.ts`, `ServerModsPanes.tsx`
    `ServerUpdateMark`/`ServerUpdateLine`): a server mod with a newer version gets a mark beside its version, the way the
    main list marks a mod. Nothing new asks a provider: the marks read the main list's one update result
    ([catalog.md](catalog.md), "Update notices"), offline until **Check for updates** (header: the main list's check,
    words, toast and timing; the daily check, when Settings has it on, covers servers too). A server mod is checked
    through the Library entry it is the same mod as, by id and source, never by name (`libraryMatch`): the entry its
    sync receipt names, or for a copy put there by hand the entry of its own manifest id (a Kiln or native mod). A copy
    put there by hand whose id is made from a name (an engine mod's folder or manifest name) or whose manifest can't be
    read matches nothing, so another mod of the same name is never offered; its facts say "Not checked for updates:
    this copy was put there by hand, so Kiln can't tell if it's the same mod as the one in your Library". A mod in both
    is checked once; a server mod with no Library entry has no source the check trusts and its facts say "Not checked
    for updates: this mod isn't in your Library". When
    the result lacks an entry the server's mods need (the Library gained it since the last read), the page reads it
    again once, offline. The mark names the newest version known:
    - in the Library, an update for the server's copy (`isNewer` above, with `kiln_manage::semver`'s parsing: a major,
      minor or patch above a C# int is no semantic version either; versions that can't be ordered get no mark, so a
      mark never offers a downgrade; a version made for the game client only is none): "Update <version>", which puts
      it on through the add above (its asks: a copy put there by hand, a mod that changes characters; a stop when one
      is needed);
    - only online: the main list's notice (a link to its page; a Crucible pack's dialog installs it into the Library),
      and the facts say "Get <version> into your Library first, then update the server from here". A new upload of a
      version the Library has keeps its notice (the Library has the number, not the new bytes), as on the main list.
    A `.kiln` that a folder of the same id beats has no mark (it doesn't load; the folder's row has it).
    One change at a time per server (`serverModsModel.ts` `useModsActing`/`oneAtATime`): while an Update, Add,
    removal, switch, match or a dropped file's Install is under way on a server (its check, its asks, the copy or the
    stop, change and start flow, a rented server's plan), that server's marks and buttons wait, and a second one meanwhile says "Wait for the
    server's current action to finish." The lock is kept outside the page, so it holds when the page is built again
    (the server starts or stops on the way, the player opens another server and comes back), and it never holds up
    another server. It goes on every way out: done, failed or cancelled. A rented server's page is built per server,
    so a plan under way on one never shows on another.
    The header says how many have one ("2 mods have an update"); the selected mod's facts have an Updates line (the
    Library's newer version with Update, the online one, "Up to date" only when the check's answer covers the
    server's copy, else the check's own word or "Update unknown"). An online notice holds for the Library copy the
    check looked at and a server copy at or before it; where the check's versions are not the Library's (Nexus Mods
    numbers its uploads its own way) or can't be ordered, a server copy after it or beside it gets none. Kiln.Admin
    has no mark (it comes with Kiln).
    An update that replaces a copy which changes characters when players join asks first also when the new version's
    manifest no longer says so (`withReplaced`), on every way a newer version goes on: the mark, the Library pane,
    Update to..., Add another version, a drag, a dropped file (the plan's row says it; a rented server asks before the
    plan) and Match a profile, where such an update starts unticked with the copy's words, as an add of such a mod
    does. It reads the server's mods as they are when the update is checked (Match a profile: when the dialog opened,
    and the button waits for the first read), never only the page's last list. The backend does the same from the
    server's files whoever asks (`add::with_replaced`, 0.2.0-dev.33.2: the check, the add, a drop's plan, Match a
    profile's plan and `manage::exact`, so a Crucible pack put on a server and the launcher's MCP tools
    `server_mods_add` / `server_mods_sync` ask too), so a copy that changed since a list was read still asks. A change that needs the server stopped
    while another of its flows runs (a start, a stop, a restart, an update, from any page) says "Wait for the server's
    current action to finish." instead of doing nothing. Per server kind: a server on this PC, or its folder on another PC
    through a shared path, updates through `server_mods_add`; a rented server's Update is one plan (`rented_plan`,
    written on the player's yes); a server reached over SSH shows the marks with what to do ("copy <version> into its
    mods folder there").
  - **What a change does to players' characters** (`server::effects`). Why: removing a mod that makes skills cheaper can
    reset players' talent trees at their next join. Each server mod and each
    add's plan carries `effects`:
    - `skillCosts`: the mod changes what skill nodes cost: a data pack's `skills` section with `costs`
      (`{"skills": {"0x4475e8dd": {"costs": 0}}}`), a `skills` registry edit of `cost`, or code that sets
      `PlayerRules.SkillCost` (Kiln.Rules), edits a skill node's `Cost` through the registry (`SkillNodeEntry`), or
      edits the skills' `costs`; read from its JSON and DLLs (a `.kiln`'s
      entries, never extracted). Removing or switching off such a mod asks first: "Players whose skill trees rely on
      this mod's cheaper skills lose the skill levels they can no longer pay for when they next join. The points come
      back. If the server runs a Kiln older than 1.0, the game resets their whole tree instead."
      ([what a Kiln 1.0 server does](../services/skills.md#a-tree-over-its-skill-points-since-100)) "Keep the mod" is
      the first button; with other mods in the change, "Keep <mod>, remove the rest".
    - `changesCharacters`: the mod changes characters (or, since 0.2.0-dev.32.27, the world) when players join; the
      text is what it does. The mod says so itself with `joinEffects` in its `kiln.mod.json`
      ([manifest.md](../modding/manifest.md#joineffects), 0.2.0-dev.32.27), read from its folder or from inside its
      `.kiln`: `changesCharacters` is its `description` (the English text, or "It changes the characters of the
      players who join." / "It changes the world when players join." when it gave none), `changesCharactersIn` the
      same text in the other languages it wrote (tag as written -> text; the page shows the language of the launcher,
      then its main language, then English), `changesWorldOnly: true` when it declares `world` and not `characters`
      (the asks then say the world: "{name} changes the world when players join", the badge "Changes the world").
      For a mod whose manifest has no `joinEffects` a short built-in list answers, `effects::CHANGES_CHARACTERS`:
      `kiln-kindred-flame` (Kindred Flame merges the world's shared progression into each joining character); the
      manifest's own words come first. Adding or switching on such a mod says what it does and asks first; with other
      mods in the change, "Add only the others". Adding a mod that raises skill costs asks nothing (the
      skill-cost ask is for taking such a mod away or switching it off).
    The backend checks the same on the mod's files (`server_mods_add`, `server_mods_remove` and `server_mod_enable`
    (`manage::switch`: off for skill costs, on for characters; a switch that changes nothing asks nothing) refuse with
    `consent_required`, detail `{byHand, skillCosts: [{id, name, where}], changesCharacters: [{id, name, what, whatIn?, world?}]}`,
    until the options say yes), so a list that changed since the page read it still asks. In Match a profile both are warning rows under their change,
    and those rows start unticked. A rented server asks the same before its plan.
  - The page's head shows the server's folder (above): where the mods are.
  - **Add mods: drag and drop** (0.2.0-dev.31.31; `pages/servers/ServerModsDrop.tsx`, `serverAddMods.ts`,
    `kiln_manage::server::add`). Archives, folders and DLLs dropped anywhere on the page (or picked with "Add mods",
    desktop app only) go to this server, not to the game: the page is marked `data-drop`, so the window's own drop
    (which adds to the game's profile) leaves it alone, and the veil says "Drop to add, into <server>'s folder". The
    Add mods dialog runs `server_mods_plan`: the Library's import and kind detection, the same as a window drop
    (`library::import`; a modpack file goes its own way, below), then one row per mod
    (kind and id; when one download holds a game copy and a dedicated-server copy, the server gets the server copy,
    `library::side_fit`) with where it goes, relative to the server folder, and what happens:

    | Kind | Goes to |
    |---|---|
    | Kiln | `kiln/mods/<id>` |
    | native | `kiln/native/<id>` |
    | EMF (since 0.2.0-dev.33.40) | `emf/mods/<id>` |
    | EML | `kiln/eml/mods/<id>` |
    | ShroudForge | ShroudForge's mods folder (`mods/<id>`, `sfi_routing`) |
    | Shrouded Engine Tweaks | `shrouded_engine_tweaks/mods/<id>` |
    | Enshwick, Flame, Shroudtopia | `mods/<id>` |
    | Greeneye, shroudlink, Ember | `greeneye/<id>`, `shroudlink_mods/<id>`, `ember/mods/<id>` |
    | a switched-off engine mod's update | `kiln/disabled/<kind>/<id>` (it stays off) |

    `new`, `update` (the launcher's copy of another version: "Replaces 1.1.0"; a switched-off copy stays off), `same`
    (this exact copy is there), or `refused` with the reason: made for the game client only (the manifest's side
    `client`; a DLL dropped without a native.json counts as one), a package for Enshrouded ModLoader (client only), a
    Kiln plugin DLL (not placed on servers from here), an XHL companion (a profile places those), a
    folder put there by hand with that name, another mod's folder, or an engine folder changed on the server.
    Nothing in the server folder changes until Install.
  - While the server runs, each mod that goes in says how the server takes it (`live`): `hot`, a Kiln mod, loaded
    now (`mod_load`, or `mod_reload` for an update); `restart`, a new native mod, placed now and loaded at the next
    start (the result's toast has Restart); `stop`, an engine mod (engine plugins read their files directly) or a
    native mod's update (its DLL is loaded), which must not change while the server runs. With a `stop` mod the
    install is one flow, as a running server's Kiln update is: stop, install (`server_mods_add`), start again (flow
    kind `mods`, in the server's activity and the Recent list).
  - `server_mods_add` installs the confirmed entries (`control::sync_add`): each copy is checked against the Library
    entry's kdh1 first, staged next to the target, then swapped in (a `.disabled` flag is kept), and gets
    `.kiln-source.json` (`{format, library: {kind, id, version, hash}, synced, by}`, how the page tells the launcher's
    copies from ones put there by hand); nothing else in the folder changes. The plan is checked again first: one
    refused entry, or a `stop` entry while the server runs, refuses the whole list and nothing is written. (Up to
    0.2.0-dev.32.25 the page also had "Sync from the library", which made the folder the profile's; Match a profile
    replaces it, with every change shown and ticked first. `server_mods_sync` stays as a command, and since
    0.2.0-dev.32.25 goes through `server::manage::exact` as a pack does: no plain delete, asks first, Undo.)
  - The player's own profile: a mod players need (`clients: "mod"`) is offered as "Also add <mod> to <profile>"
    (on by default: players need it to join), and a client-only mod as "Add <mod> to <profile> instead" (off by
    default). Both use `library_add_to_profile` on the game's active profile, with the drop's game copy
    (`profileEntry`); without an active profile the dialog says to load one on Play.
  - **A modpack dropped on a server** (0.2.0-dev.32.3): only the server's
    part of the pack goes on. A Crucible pack (`.kilnpack`, format 2) brings the mods a server runs: those its index does not mark
    `env.server: "unsupported"`, optional ones as the pack has them by default, and only those go into the Library.
    They join the plan as any dropped mod (rows marked with the pack, `pack`), so every refusal above applies, and the
    install is the same addition (`server_mods_add`: never removes the server's other mods; not Pack Studio's
    publish to a server, `pack::install_server`, which makes the launcher's mods on the server exactly the pack's).
  - **A pack put on a server** (Pack Studio's "Put on a server", `pack::install_server`; 0.2.0-dev.32.25): it now backs
    up and asks, as this page does. The launcher's mods the pack leaves out come off through the same removal
    (`server::manage::exact` → `remove`): into the launcher's backups with an Undo record, Kiln.Admin's staged state of
    them with them, Kiln.Admin and Kiln's own files never; copies put there by hand stay. Before anything changes, the
    dialog's preview lists what goes on and what comes off (mods that change skill costs marked), and the change asks:
    taking off a mod that changes skill costs ("Keep <mod>, put the pack on" first: a declined removal stays on the
    server), adding a mod that changes characters or the world when players join (a mod's `joinEffects`; kiln-kindred-flame), replacing a copy put there by
    hand, and stopping a running server (a flow: stop, put on, start). Without the yes the backend refuses with
    `consent_required`. The result toast has Undo for the mods that came off. A pack whose change needs none of these
    goes on as before. The players' side
    is the pack itself: no "Add to my profile" offer for a pack's mods. A server's modpack for its players (a `.zip`
    with a format-1 `kiln-modpack.json`) brings the mods it carries the same way. Per pack the dialog shows (`packs`,
    `packSkipped`):
    - what stays off the server, grouped, each mod with its icon and name (the id on hover): client-side mods
      ("players install these with the pack": `env.server` unsupported), mods that can't go on a server (refused
      by the plan: the manifest's side `client`, XHL, another tool's package; with the reason), mods not in this
      file, optional mods the pack has off;
    - "This pack file was made for players" when mods a server runs are missing from the file (Crucible's download
      assembles a pack for game clients and leaves out server-only mods; a format-1 modpack only ever holds what
      players need): get the server pack from its author, or make it in Pack Studio;
    - what a drop does not apply (`notApplied`): the pack's game settings, its config files (overrides for both sides
      and the server) and its own data changes (the pack layer, `pack.<id>`). Only the mods go on the server; the
      players' modpack is not built either (Modpack page). In the code this is one function (`server::add`
      `pack_extras`), the seam for a later "also apply its server settings" choice.
    An unpacked modpack folder is left out ("drop the modpack's file itself"); a pack that can't be read (not a zip,
    a newer format, a hash that does not match) is left out with the reason and the rest of the drop goes on. A
    rented server gets the same plan (`rented_drop_plan`); a remote SSH server stays refused as below.
  - A remote server has no folder here: the page says so (its SSH host) and the drop changes nothing. With
    Kilnwarden running there (the live mods list), "Open web panel" opens its panel, whose Mods page takes dropped
    zips from Kilnwarden 0.1.5 on (staged for the next start); without it, copy the mods into its `kiln/mods` there.
- **backups**: Kiln.Saves backups (`kiln/backups/<stamp>-<name>/`, made with the admin op `backup_create` while the
  server runs: consistent, right after a save) and kilnctl tarballs (`<backup_dir>/<id>-savegame-<stamp>.tar.gz`,
  savegame + kiln/data, made when the server is stopped or has no admin). Restore when stopped: the backup is unpacked
  and checked first; then the current save, Kiln's records of the world and every other file of `kiln/data` the backup
  replaces move to `<backup_dir>/before-restore-<stamp>/`, all of it or nothing. Since 0.2.0-dev.33.31 that folder is on
  the list too ("before restore") and is restored the same way, and a restore that a power cut or a closed Kiln cut short
  is taken back: the next start through the launcher or `kilnctl`, restore, backup, update or world reset first puts back
  what was there and says so, and what is in its place by then goes to a `before-restore` folder of its own. A world whose
  save files changed after the cut (the server was started without Kiln, or files were changed by hand) stays as it is, and
  so does one Kiln cannot tell about (by the files' contents): the line then names the `before-restore` folder on the list
  with what was there before the restore. The exception is a new world the game made because it found none, saved for ten
  minutes at most: that one gives way to the world from before. (`<server folder>/.kiln-restore.json` is
  there while a restore moves files. If what it put aside cannot be found, the start is refused and says which disk or
  folder is missing, unless the world's files changed since.) The records are exchanged with the save,
  also when the backup lacks them: `kiln/data/worlds`, and with a tarball `worldtables/worlds`, `kiln.build/regions`,
  `kiln.build/transient`, `kiln.terrain` and `spawn` too. A Kiln.Saves backup does not include `kiln.build/transient` or
  `spawn` (use a stopped-server tarball when those must travel); restoring one leaves them as they are and says so. While running, a Kiln.Saves backup is staged
  for the next start (`backup_restore`); tarballs need a stopped server. Steam servers keep tarballs in
  `<data>/backups/servers/<id>/`, never inside the Steam library. Since 0.2.0-dev.32.9 a third kind, marked "before
  mods off": `<backup_dir>/<id>-before-mods-off/<stamp>/`, made by a start whose world loads without Kiln's mods
  ([dedicated-servers.md](../dedicated-servers.md#a-start-without-kilns-mods-backs-up-the-world-first-020-dev329)).
  It is restored only with the server stopped, file by file and all or nothing, after a backup of what it replaces
  (listed as `before-restore-<stamp>`); since 1.0 it also carries `kiln.build/transient` and `spawn` under `worldFiles`
  (setting replaced or extra live files aside as `<name>.before-restore-<stamp>`, while older backups without
  `worldFiles` leave them alone and say so). Since 0.2.0-dev.32.14 a fourth, marked "before a new game version":
  `<server>/kiln/backups/new-build/<stamp>-<build>/`, made by Kiln's core at the first start of a server build it has no
  verified record of, whoever started the server
  ([dedicated-servers.md](../dedicated-servers.md#a-new-game-versions-first-start-backs-up-the-world-first-020-dev3214)),
  restored the same way (what it replaces is listed as `new-build-before-restore-<stamp>`). Since 0.2.0-dev.33.23 a fifth,
  marked "safety copy for mod content": in the same folder, made by Kiln's core before the first save of a world that was
  loaded without things from mods it was saved with
  ([dedicated-servers.md](../dedicated-servers.md#a-world-that-misses-a-mod-is-copied-first-020-dev3323)), restored the same way.
- **Reset world** (0.2.0-dev.32.37, for modpack testing): World > World rules has a "Reset the world" card, there
  while the server is stopped too (`admin/pages/WorldResetCard.tsx` through `AdminHost.useWorldReset`,
  [admin-pages.md](admin-pages.md)). The dialog names the server, says what happens in order and asks for the server's
  name. "Start the server again afterwards" is on by default. The launcher stops a running server first, which
  disconnects its players. Then `server_world_reset` backs up the save folder and `kiln/data` in a kilnctl tarball.
  For a reset this includes temporary files. Kiln checks the archive's file list and compares the world's files
  with their hashes from before the backup. If the save folder changed, a file changed, the server started again
  or Kiln could not read the server config, the reset stops before deleting the world.

  Kiln clears the save folder and its world records in `kiln/data` (`worlds`, `worldtables/worlds`, `kiln.build/regions`
  and `kiln.terrain`). It keeps the folders and leaves the server's other files alone. The next start makes a fresh
  world. The notice names the backup and links to Backups, where you can restore it with the server stopped.
  If you chose to leave the server stopped, the notice also offers Start.

  Kiln also stops if there is no world yet, a backup or its check fails, a backup or restore holds the save lock, or
  `saveDirectory` points at the server folder, one of its parents, a drive or file-system root, a home folder or one
  that holds it, a folder inside the server's `kiln/` or `mods/`, the backup folder (kilnctl's `backup_dir`) or one that
  holds it (the reset would delete its own backup), or a folder that holds `enshrouded_server.exe`,
  `enshrouded_server.json` or `kiln/` (a server folder is never deleted); also when the savegame folder, one of Kiln's
  world folders or `kiln/data` is a link or junction (the tarball would hold the link, not the world). A link inside the
  savegame folder is deleted as a link. Its target stays. Each world folder is first moved into the
  backup folder (`.world-reset-<stamp>/`, one rename each, Kiln's records before the save) and an empty one made in its
  place, then deleted there. The next reset clears any folders left there by an interrupted reset.
  If a folder cannot move (another disk, a file held open), Kiln empties it in place. After an interruption,
  restore the backup before you start the server. A rented server's page
  says its host's panel resets the world (with Open the host's panel when its address is set; the launcher writes only
  `kiln/` and `mods/` there); a remote server's card says to do it on that machine. Not offered to the AI assistants
  (destructive).
- **modpack**: [modpacks.md](modpacks.md). (0.2.0-dev.32.37) Above it, **Pack code for players**
  (`pages/servers/ServerPlayersPack.tsx`; a server on this PC, while Crucible is on): one Crucible code that installs
  everything a player needs to join, so players install it and join with every mod and setting in place. The card lists
  the pack as mod tiles with icons: **From the server** (the server's switched-on mods from the Library; "server only"
  for one players don't need) and **For players only** (client-only mods the owner adds with **Add mods**, a picker of
  the Library as ticked rows with icons, client-only mods first and a filter, never typed ids; an X takes one out),
  what is left out and why (a mod put there by hand: add it from the Library to share it), and the settings files that
  go with it (every setting of the pack's mods in `kiln/config`, client configs too, as the players' defaults whether
  locked or not; `-server` files, the lock rules and the files of a mod only the server runs for servers only, the files
  of a mod picked for players for players only; the ones left out with the reason) and the game settings. **Pack name**:
  what players see on Crucible ("Server pack" when empty; the server's own name is never put in by itself). **Make a
  pack code** shares it link-only (`crucible_share_server`) and copies the code; the card then shows the link and the
  code with Copy, and "The server changed since the code was made" (mods or settings) with **Update the pack**, the same
  code's next version ([crucible.md](crucible.md), "A server's pack for its players").

  **Nothing private goes with it** (review, the privacy page's "no personal data in packs"): the pack is public to anyone
  with its code. What it carries is chosen by allow-list first (the settings files of the pack's own mods; of
  `enshrouded_server.json` only `gameSettings`, and of those only the settings the game has, each with a value of its
  kind: never the server's name, password, ports, user groups or bans), then every value is checked against a
  deny-list (`kiln_manage::server::players_pack::private_leaf`): keys that name a secret (the pack build's secret scan),
  an address, a host, a port, a ban or allow list, admins, moderators, owners, players' or accounts' ids, an e-mail,
  phone, MOTD or server name (text, lists and objects under them; numbers only for ports, passwords, PINs and ids, so
  `maxAdmins: 3` and `banOnKick: true` stay), and values shaped like a secret (tokens, Discord webhooks, Steam ids), an
  IP address (not 0.0.0.0 or 127.x) or an e-mail address, under any key. Such a key is left out of its file and listed
  under "Left out" as "looks private" (the file's other keys travel); a file whose keys cannot be told apart (a key
  with a dot in its name, a file that is not JSON or INI) is left out whole.

  **A rented server** has the same card on its page (`RentedServer.tsx`): its mods are the launcher's copy of its mod
  folders (read when the page opens), its settings are read over its connection, never written there
  (`rented_players_settings`, `kiln_manage::rented::ops::players_settings`: every file of `kiln/config`, at most 256 KB
  each, 2000 files and 16 MB in all, links not followed, and the `gameSettings` of its `enshrouded_server.json`; only
  `gameSettings` of that file is kept on this PC, in the server's rented folder `players-settings/`). The card says when
  they were last read, with **Read the settings**; **Make a pack code** reads them again first, so the pack has the
  server's settings as they are now. Without a kept password the read asks for it as the page's other actions do.
- **admin/**: the admin pages over `AdminHub` ([admin-pages.md](admin-pages.md)).

## Rented servers

A server at a game host (GTXGaming, G-Portal, HostHavok, Apex, Bisect and the like) that the host runs, and that the
player reaches only through the file access the host gives: SFTP (Pterodactyl-based panels, often port 2022), FTPS with
explicit TLS (`AUTH TLS`, usually port 21), FTPS with implicit TLS (usually 990), or plain FTP. Since 0.2.0-dev.31.33. Code: `crates/kiln-manage/src/rented/**` (feature `rented`), records in
`crates/kiln-manage/src/server/rented.rs`; commands `launcher/src-tauri/src/commands/rented.rs`; pages
`launcher/src/pages/servers/{RentedLink,RentedServer}.tsx`, `rentedApi.ts`.

**Linking** (Servers, "Link a rented server"): a name, the connection type, host, port (the type's default until the
player types another), user name, password (SFTP: or an OpenSSH key file and its passphrase), and the game folder as the
host's file manager shows it (`/` when the login starts there, an absolute path, or one relative to the login's folder).
Optional: the host panel's address (shown as a button) and a speed limit in KiB/s. Plain FTP needs the player's
"I understand" (the password and files travel unencrypted). Link tries the connection first and says when the folder
shows neither `enshrouded_server.exe` nor `enshrouded_server.json` (Link anyway). Reading a linked FTP/FTPS server
requires the game folder and, in it, `enshrouded_server.exe` or Kiln's record of a server start there
(`kiln/state/boot.json` with side `server`: Kiln writes it only beside the running server's own .exe), for hosts whose
login hides the .exe (G-Portal, 0.2.0-dev.32.24). A Kiln receipt alone is not enough. A missing optional mod folder
does not stop the read.
The record: `<data>/servers/<id>.json` (runner `rented`, no folder) and
`<data>/servers/rented/<id>/connection.json` (`RentedSpec`: host, port, protocol, user, auth kind and key path, dir,
pin, plainOk, limitKib, panelUrl), never the password.

**The password** goes to the system keyring with "Keep the password" (Linux: the Secret Service through `secret-tool`,
attributes `application=kiln-launcher service=kiln-rented server=<id>`, the secret on its standard input; Windows:
Credential Manager, `Kiln Launcher/rented/<id>`). Off, or without a keyring, it stays in the launcher's memory until it
closes, and the page asks for it again (`auth_failed` with `detail.needSecret`). It is never written to a file or a log;
removing the server forgets it.

**Keys and certificates** (trust on first use, as ssh's known_hosts, but Kiln's own pins; a changed host, port or
protocol drops the pin, a changed login does not: the key is the server's): an SFTP host key is always
checked against the pinned `SHA256:` fingerprint. An FTPS certificate a public CA vouches for (the roots rustls ships)
passes; one nobody vouches for (self-signed, as many game hosts' FTP servers use, expired, made for another name) fails
the connection with `consent_required` and `detail.trust` {kind, fingerprint, what, reason, was}. The page shows the
fingerprint and the reason; Trust pins it (`rented_trust`, or the spec's `pin` while linking). A pinned key or
certificate passes by its fingerprint only; any other one, also one a CA vouches for, is refused again with the one
trusted before (`was`), and the page says to ask the host first. A certificate a CA vouches for is not pinned (they
are replaced every few months): if one is later replaced by a self-signed one, the page shows it as "not known yet",
not as "changed". The kept password goes only to the host, port, protocol and login it was kept for: a test of an
edited connection asks for it again.

**What the launcher writes there.** Inside `kiln/`, `mods/` and (since 0.2.0-dev.33.40) `emf/mods/<id>/` only, plus
the game folder's `dinput8.dll` while Kiln is
installed (`rented::transport::may_write`). It deletes only what it renamed to a `.kiln-up-`, `.kiln-old-` or `.kiln-rm-`
name first, and a mod's `.disabled` switch (`may_delete`): nothing live is ever deleted by its own name. The one
exception (0.2.0-dev.32.18): putting back a change on a host that refuses the `.kiln-rm-` name, what that same change
uploaded under its own name inside `kiln/`, `mods/` or `emf/mods/<id>/` (the journal's `Stored` step: nothing was there before it) is
deleted under that name (`may_delete_stored`); never in the game folder itself. Engine mods
whose server folder is elsewhere (Shrouded Engine Tweaks', GreenEye's, Shroudlink's, Ember's) are
refused with the reason; place those by hand. Before 0.2.0-dev.33.40 EMF mods were left out too.

**Mods that run at start** (`"boot": true`) on a rented server can read the game's data then. Nobody can run
`kiln boot-snapshot` there, and a Kiln of 0.2.0-dev.33.34 or newer on the server needs no snapshot (it reads the game's
own files; [../modding/boot-snapshot.md](../modding/boot-snapshot.md)). When a change puts such a mod on a server with an
older Kiln and no snapshot in `kiln/data/boot-gamedata`, the plan warns, names the mods and the server's version, and can
be written all the same (`Plan.bootOldKiln`). The manifest does not say whether a mod reads game data at start, so the
warning says "if"; it is not shown when Kiln's version on the server is unknown.

**How a change works** (no second copy of the Mods page's logic):
1. A pull brings the mirror `<data>/servers/rented/<id>/mirror` to the host's state: `kiln/mods`, `kiln/native`,
   `kiln/eml/mods`, `kiln/disabled`, `kiln/kept-mod-files`, `mods`, and the single files `kiln/.install.json`,
   `kiln/state/server-library.json`, `boot.json`, `mods.json`, `kiln/kiln.json`, `dinput8.dll` and Kilnwarden's
   `launcher-endpoint.json`. Only files whose size or listed time changed are fetched again (an FTP server without
   MLSD lists times to the minute only: a change of the same size within the same minute by someone else is not seen
   until the next one; what the launcher itself just wrote is always fetched again). Links on the host are never
   followed: SFTP asks without following them, FTP's Unix listing (`ls -l`) says which entries are links, also on
   servers whose MLSD gives a link the type of what it points to; removing a mod folder with a link in it removes the
   link only.
2. The plan: the mirror is copied aside (its times kept), and the Mods page's own code runs on it as on a server on this
   PC: `server::add::add` (a drop's confirmed entries, the Library's copies and markers), `control::set_enabled`,
   `control::remove_folder` (one folder, hand-placed ones too: the backup keeps a copy), or a backup put back.
   `rented::plan::diff` compares the two in whole units (`kiln/mods/<x>`, `kiln/disabled/<kind>/<x>`, the engine
   receipt): add, replace, remove, move (an engine mod switched off or on), switch on or off. Anything else is refused.
   The player sees the list, the upload size and the notes; nothing on the host has changed.
3. Write (`rented_apply`, the plan's id): the host must still list what the plan was made from (else: review again).
   A backup of every unit the plan replaces or removes goes to `<data>/backups/rented/<id>/<stamp>-<plan>/` first
   (Backups of changes: Put back plans it again). Then the push: every new or changed unit uploaded beside its place as
   `.kiln-up-<r>-<name>` (each file's size checked); then renames only, each written to the local journal before it
   runs: the old unit to `.kiln-old-`, the new one into place; a removed one to `.kiln-rm-`; the engine receipt last. A
   failed step puts every earlier one back, in reverse ("Nothing on the server changed"). Putting a step back looks at
   the host first, so a step the journal names but that never ran (the launcher stopped between the two) or one put
   back already is left as it is, and a staged copy that was swapped in and moved back is deleted with the others. Then
   the parked trees are deleted; files a running Windows server keeps open stay listed and go at the next change. A
   launcher that stopped in the middle finds the journal at the next connection: a swap that did not finish is put
   back; once the swap is done, only the cleanup is finished. Putting back takes back whatever stands where the change
   put a unit, so a put-back still to finish (the connection broke during it) says not to start the server or upload
   those files by hand until it has (0.2.0-dev.32.18): a copy uploaded by hand meanwhile would be taken back too.
   A host that refuses a temporary name (the STOR of a `.kiln-up-` copy, or the RNTO into place, answered 550/553;
   0.2.0-dev.32.18, a G-Portal server) gets that unit, and every one after it, uploaded under its own name in the swap
   instead, journaled too (`Stored`: put back by moving it to a `.kiln-rm-` name and deleting that; the game folder's
   `dinput8.dll` is parked in `kiln/`). A host that refuses the `.kiln-rm-` name too gets the same fallback when the
   change is put back: inside `kiln/` and `mods/` the unit is deleted under its own name; the game folder's
   `dinput8.dll` is never deleted or parked beside itself: when the change moved an old copy aside, that copy is
   written back over it (downloaded, then uploaded whole under its own name), and a new one with no old copy stays
   ("Every step was put back except dinput8.dll: …"; the error's detail lists it as `kept`). A refused RNTO into place
   comes out of the journal at once (the host answered: nothing moved), so a file that appeared there meanwhile ("550
   exists") ends the change, put back, and is left alone. The server's `<data>/servers/rented/<id>/host.json`
   (`rented::quirks`) remembers a host that refuses temporary names once a file whose temporary name it refused went
   up under its own name (a file refused under both names, or a race like the one above, teaches nothing): its later
   changes upload every unit that way from the start, and a Kiln plan's notes say to stop the server first. It is
   learned again after a launcher update (`learnedBy`: what another launcher version learned is not used), so the first
   change after an update offers temporary names again; a host that still refuses them costs one refused upload, which
   falls back at once. A connection changed to another host, port or protocol forgets it (as it forgets the pinned
   key); removing the server forgets it too.
4. The mirror is pulled again. The plan's notes say to restart the server from the host's panel; native and engine
   mods, and Kiln, need the server stopped there first (the plan's "The server is stopped in my host's panel").

**Kiln itself** (`rented::kiln`, `rented_kiln_plan`): from a runtime bundle on the Runtime page, the components the
installer picks for a server (`install::resolve_components`: the receipt's, plus new defaults), without any `.exe`
(rented hosts refuse them, a server never runs them: the server pack leaves them out too). Only files that differ from
the receipt go up; config files only when missing. A server unzipped by hand (no receipt) gets every file, and its
`kiln/dotnet`, `kiln/host`, `kiln/services`, `kiln/sigdb` end up exactly the new version's. Each new file is uploaded to
`kiln/.kiln-up-<r>/`, then, journaled: each old file moved to a backup folder under a temporary name in
`kiln/backups/` (renames only), the new one moved into place, `dinput8.dll` second to last, the receipt
`kiln/.install.json` last; the journal records that these steps may move `dinput8.dll`, so putting them back after an
interruption may too. Once all are in, the backup gets its name `kiln/backups/rented-<stamp>-<r>/` (a failed install
leaves none), and the two newest such backups are kept. On a host that refuses a temporary name (step 3 above), that
file and the ones after it go up under their own names in the swap, in the same order; a file the host refuses under
its own name too ends the install, put back whole, with the file and the FTP step named ("The server refused
kiln/plugins/…: upload the server pack by hand, or ask your host"). The check before the write compares the host's listing with
the plan's listing, so hosts whose listing has minutes only (vsftpd) compare alike. Another loader's `dinput8.dll` (ShroudForge, EMF, ...) is never replaced:
the page says to install Kiln by hand from the server pack's KILN-SERVER-README.txt.

**Transfers.** One connection at a time. Passive FTP only (EPSV, else PASV), data connections only to the address the
control connection reached (a PASV reply's address is ignored), binary, the data connections resuming the control
connection's TLS session (vsftpd's `require_ssl_reuse`, FileZilla Server's session resumption). Listings: MLSD where the
server has it, else `LIST -a`/`LIST` in the Unix or DOS form, and the dot names the mod logic reads asked for by name
on servers that hide them. An upload or download that breaks off goes on where the host's copy stopped (REST/APPE,
SFTP offsets) after a reconnect (a host that refuses to go on with a staged copy gets it again whole, and so does an
SFTP server that no longer has exactly those bytes once the file is open: Pterodactyl's empties every file it opens to
write, 0.2.0-dev.33.30); a transfer or
listing is tried up to 6 times with pauses of 2, 5, 10, 20 and 40 s once a data connection of the session went through
(SFTP: always), anything else 3 times with 1 and 3 s (6 once the host then limited the session, and every operation 6
times from the start of a session whose server the host limited last time); FTP's 421, 425, 426, 450 and 451 answers
count as "try again". A host whose very first data connection never opens (passive ports blocked: a setup problem, not
a limit to wait out) gets the 3 ordinary tries, so a status read or a connection test shows its error in about 50 s
instead of about 3 minutes. A data connection that fails
(a time-out, or 421/425/426: G-Portal's one passive port stopped answering after a few hundred quick files) makes the
FTP client leave a gap between data connections from then on: 500 ms, doubled at each further failure, at most 4 s;
`host.json` keeps it and the server's next session starts at half of it (a session none of whose data connections went
through teaches no gap: what was kept only halves). FTP's stream mode cannot carry two files on
one data connection (FileZilla opens one per file too); FileZilla gets through such hosts by trying a failed file
again after a pause and moving failed files to its "Failed transfers" list. A login is never tried again by a retry, whatever the answer (hosts lock accounts after failed tries):
a refused one asks for the password; over SFTP the server's methods are asked first, so the password is sent once
(as a password, or as the answer to a prompt). The speed limit caps both directions.

**Files an older launcher left damaged** (`rented::mend`, 0.2.0-dev.33.30). Up to 0.2.0-dev.33.29 a broken SFTP upload
went on at the offset there too: the file has its size, zeros up to where the first try broke off, and the right bytes
after that. Kiln's own files (over one write, 32 KB) whose receipt says they stay are looked at (their first 4 KB) at
the first Kiln plan of a server and whenever the version that is there is installed again; those that begin with zeros
are sent again, and `host.json`'s `whole` keeps that none was found. Mods: every plan except a backup put back compares
the mirror's copies the launcher placed (its markers and the receipt) with the Library's; one that is the Library's
with zeros at its beginning goes up again with that change, and the plan names it. Files placed or changed by hand are
never among them, and a server that says it is OpenSSH (which keeps the bytes) is not asked about Kiln's files.

**A game folder that isn't there** (0.2.0-dev.33.30): Pterodactyl's server answers a listing of a missing folder with
the general failure, so such an answer is followed by one stat, and "no such file" there means the folder is missing.
When the game folder itself is missing, the page says so, nothing is planned and the last copy of the players' settings
stays; an interrupted change waits in its journal then, and while the game folder is empty.

**The page's errors** say what was being done (0.2.0-dev.32.18): "Could not reach the server" only when the
connection itself failed (`network`, `timeout`); otherwise "The server's files could not be read" (a status read),
"The change could not be planned" (a plan, a drop's first step), "The change was not written" (a write, whatever the
cause), and "The key was not saved" (Trust: it only saves the record on this PC). The message under it is the backend's.

**No process control.** Start, Stop and Restart are refused for a rented server (`run::refuse_rented`); its status is
`unknown`. The page links the host's panel when the player gave it, and names Kilnwarden when it is installed there,
with a button to its own address when its `launcher-endpoint.json` has an https `public` one.

**Per host** (generic: check your host's panel):
- Panels built on Pterodactyl (and its forks) give SFTP, usually on port 2022, with the panel's user name (often
  `name.serverid`) and password; the game folder is `/`.
- Hosts that give FTP usually name it in the panel's "FTP access" or "File access" page, with port 21 and a user name
  of their own. Try FTPS (explicit) first: most offer it with a self-signed certificate, which the launcher shows to
  be trusted once. Plain FTP only when the host has nothing else.
- Hosts that refuse `.exe` uploads: Kiln's install leaves them out, as the server pack does.
- Hosts that refuse some file names or limit connections (G-Portal: one STOR answered 550 permission denied, data
  connections on its passive port timing out): the launcher uploads under the final names and paces its data
  connections, as above; a file the host refuses under its own name is named in the error, with the server pack as the
  way around.
- Some hosts keep files open while the server runs (Windows hosts): stop the server in the panel before a Kiln update,
  a native mod or an engine mod. Kiln loads Kiln mods from memory, so their DLLs are not held open, and their folders
  can usually be swapped while the server runs (they load at the next start); whether a Windows host allows the folder
  rename then has not been seen yet. If it refuses, the change is put back and the plan says so: stop the server first.

Tests: `crates/kiln-manage/src/rented/tests.rs` and the modules' own (a fake host: scope, resumes, plans, push, rollback,
journal, leftovers), `tests/rented.rs` (the whole flow on a folder host, Kiln from a bundle), `tests/rented_live.rs`
against local SFTP (password, key), FTPS explicit and implicit and FTP servers (`tools/rented-test/run.sh`: Debian's
openssh-server and vsftpd in a container on 127.0.0.1, removed after), `tests/rented_ftp.rs` (a small FTP server in
the test on 127.0.0.1: one passive port, a name filter, refused data connections and a passive port that stops
answering, each counted rather than timed; no Docker), `tests/rented_wings.rs` (a small SFTP server in the test that
answers as Pterodactyl's does), `launcher/unit/rented.test.ts`,
`launcher/tests/rented-server.spec.ts`.

## Remote Kiln servers (control port)

0.2.0-dev.33.2. The protocol and the server side are in [control-port.md](control-port.md); this is the launcher's
half. Code: `crates/kiln-manage/src/control/client.rs` (feature `control-client`), the record
`crates/kiln-manage/src/server/control_record.rs`, the WebSocket link in `crates/kiln-manage/src/admin/client.rs`
(`Transport::Ws`); commands `launcher/src-tauri/src/commands/control.rs`; pages
`launcher/src/pages/servers/{ControlLink,ControlServer,ControlCards}.tsx`, `controlApi.ts`.

**Linking** (Servers, "Link a remote Kiln server"): an address (`host[:port]`, port 15637 by default; a pasted
`host:port` or `[v6]:port` is split), a login (`owner` by default), a password, "Keep the password" and an optional name
(empty: the server's own name from its WebSocket `hello`, else the host). Connect (`control_probe`) opens TLS 1.3
without a pin and reads `/v1/health`: the dialog shows the key's whole pin (`sha256//<base64 SPKI>`, in groups of four:
not a short fingerprint, whose few bytes a made-up key could match) and the port's state, and says where the host
sees the pin (next to the password in the server's log, or `kilnctl control status`). Nothing secret goes out. The
login name follows the port's rule (1 to 64 of `A-Z a-z 0-9 . _ -`, not starting with `.` or `-`; checked before
anything connects: the port answers 400 to another). A name the server gives is made fit (control characters out, at
most 64 characters for the list, 256 in the record), so it never fails a link that signed in. "Sign in and link" (`control_add`) signs in **to that pin** (a different key stops before any login
message), reads `host.status`, then writes the record: `<data>/servers/<id>.json` (runner `control`, no folder) and
`<data>/servers/control/<id>/connection.json` (`ControlSpec`: host, port, user, pin, and the salt and KDF of the last
good sign-in, the server's own name). The password goes to the keyring (`rented::secret::control_store()`: Linux
`secret-tool` with `service kiln-control`, Windows Credential Manager `Kiln Launcher/control/<id>`; a failure there
names the Windows error code) or this launcher's memory, never a file. A keyring that refuses keeps it in memory for
this run instead of failing the link, and the page says so wherever a password is kept: the link and edit dialogs, the
password prompt, "Trust it and sign in" with a typed password (`control_trust` answers `{spec, secret}`), and a new
password for one's own login (`control_set_password` answers `memory` when the keyring kept the old one and refused
the new one).

**Signing in.** One signed-in client per server, in memory (`commands/control.rs`), and one sign-in at a time per
server: the page's parallel calls and the hub wait for it and share its session (each sign-in is an Argon2id of 64 MiB,
and the port keeps at most 32 sessions per login). Calls that waited for a sign-in that failed get its error instead of
each trying again (with a wrong kept password every try would count toward the port's wait). A sign-in the player asked
for (a typed password, a trusted key, an edited connection) always runs, under the same gate. A call that fails drops
only its own client. The launcher keeps at most 8 connections to one server open at once, shared by every client of
that server and the list's look (the port allows a login 16); a call past that waits for a place, at most 30 s. At most
4 of them are not signed in yet (connecting, or waiting for their first answer; the port takes 16 such from one address,
so a page load, the list's look and the hub stay well under it, and so do two or three launchers behind one NAT). A
request the port refused with 503 `full` (it closes the connection; no place to sign it in: the server is full for
logins that are not owners, or this login holds its 16 elsewhere) did nothing and is tried again on a new connection
after 1 s and 3 s; then a click says the server is full, and the page's reads (the status, the cards) keep asking
after 2, 5, 10, 20 s and then every 30 s, showing "The server is full right now ... Trying again" instead of an error.
An op the port answered 503 `busy` (ops in flight: 64 per login, 192 for the logins that are not owners; a host's task
under way) keeps its connection and did nothing: it goes again on that connection after 0.5 s and 1.5 s, and the
hub's ops over the WebSocket the same way on their socket. An upload's `busy` (64 uploads waiting for an op) is not
tried again. Every connection does a full
TLS 1.3 handshake (no session resumption) whose certificate must have the record's pin, and the handshake's signature
is checked against that key; each address the name resolves to is tried in turn. The login is the SCRAM-Argon2id of control-port.md section 3 on one connection: start, the
client's floor (channel binding, KDF at least m 64 MiB, t 3, a salt of at least 16 bytes) before any Argon2id, the
proof bound to that connection's exporter, the server's signature checked before the session is used. A session the
server ended (`auth_required`: idle, its age, a daemon restart) is signed in again from the kept password, once per
call. A sign-in with the kept password that the port refuses is tried once more before the page asks for the password
(a busy port drops its oldest waiting login and answers it `auth_failed`, as it does a wrong password); a typed one is
not. A connection the server closed before it answered (under load it lets connections go that have not signed in) is
opened again after 0.5 s and 1.5 s: logins, the probe, the list's look, ops, downloads, and an upload before its file
went out. Errors the page reads:
- no kept password, or a password the server refused: `auth_failed` with `detail.needSecret` (the page's password
  prompt, `control_secret`, which signs in first and keeps the password only then);
- a changed key: `consent_required` with `detail.{pin, was}` (the page shows both; "Trust it and sign in",
  `control_trust`, signs in to the new pin with the kept password, or with the one the prompt just took when none is
  kept, and keeps the pin, and that password, only after that worked);
- every other refusal keeps the port's code in `detail.portCode` (and `retryAfter` for 429); an op answered
  `{ok: false}` with a 200 is a refusal too.

The page says these in plain words, with the backend's sentence under them (`controlProblem`): no answer, too slow,
not a control port, the port's wait (429 with `Retry-After`, in seconds, or in minutes from 2 minutes on: failed
sign-ins, too many under way or started from one address or network; the page does not retry by itself), the server
full (after the launcher waited and tried again), busy (503, after the launcher tried again), a clash with the server's state (409), the 256 logins or tokens a server keeps (409 `refused`), an upload
the port stopped while it went out (under 16 KiB a minute, or broken off), an upload whose login was signed out on the
way (its login removed, its password changed, its session ended: the server kept nothing and the launcher does not
send it again by itself), a download cut on the way (the part file stays; trying again resumes it) and signed out
(`auth_required`). The audit list is newest first by time (the port can write a held-back line after newer ones); next
to a line it says the failed sign-ins the port did not write one by one (`suppressed`) and that caller's own refused
calls and sign-ins left out (`unlisted`), and shows the args on one line as the port cut them (whole on hover). Ops
share one kept-alive
connection, not reused once it has been idle 8 s (the daemon closes one idle 10 s); one the server let go anyway is
opened again once.

**The page** (`ControlServer.tsx`, cards in `ControlCards.tsx`) asks `host.status` every 5 s:
- status (state, held by whom, game build and players, Kiln, image or kilnctl, the signed-in login and role, the last
  exit) with Start, Restart and Stop for operators; Restart and Stop pick a countdown (now, 30 s, 1, 2, 5 min; 1 min
  by default while players are online) and an optional notice;
- Admin pages (the hub over the port's WebSocket, below), Updates (Check is `host.update{dryRun}`, then Update Kiln
  and the game), Logs (game, Kiln; kilnctl's run log for operators and the owner; the manager's for the owner, as the
  port's `logs` area rule has it; 200, 1000 or 5000 lines);
- Mods: each with its origin (host's mods folder, on the server, modpack, Kilnwarden, Kiln) and, when it can't change,
  why; on/off, remove (moved aside on the server), put back, Add from Library (cards to tick; each entry packed: a
  plugin's DLL, a `.kiln`, else a zip of its folder under its id, uploaded, `host.mods_add`), Add a file
  (`.kiln`, `.zip`, `.dll`); a change offers Restart;
- Backups: list (a failed read says so, not "no backups"), back up now, restore (type the server's name; the server
  makes a safety backup and, while up, counts down), download (resumed with `Range` after a break; a 416, or a 206
  from another offset, starts over), import (upload, `host.backup_import`), delete (owner);
- Settings: name, slots, preset, voice and text chat; keys the host's environment sets are disabled and marked;
- Access (owner): logins with roles (picked from cards; names by the port's login rule), tokens (any name of 1 to 64
  characters without control characters, unique: a name in use is said as such; shown once, with a `curl
  --pinnedpubkey` example for the server's address), remove, recent changes (`host.audit`); "Change my password" for
  every role. A made password is 24 characters of `23456789abcdefghjkmnpqrstuvwxyz` (the server's own alphabet, about
  119 bits) in groups of four. A password is never sent: the launcher makes the verifier (`scram::new_verifier`) and
  sends `host.user_add` / `host.user_set_verifier`; one's own new password replaces the kept one where it was kept
  (keyring or memory). A failed read of logins or tokens shows as an error.
- Connection: address, login, pin, where the password is kept; Edit signs in to the changed connection first
  (`control_update`; another login needs its password).

Long ops answer `{task}`; `control_task` follows `host.task_get` once a second (progress, stage, message) until `done`,
`held` (a toast says so: an unverified game build) or `failed`. Uploads stream from disk with their SHA-256
(`Kiln-Sha256`) and progress, then run the op with `{upload}`.

**Admin pages through the hub.** `admin_connect` for a `control` server gives the hub a connector that opens
`/v1/kap` (signed in again as needed): KAP frames, one per WebSocket text message. The link (`Inner::Ws`) has one I/O
thread that owns the TLS socket: reads with a 20 ms timeout, sends what callers queued on its channel between reads,
WebSocket pings when quiet (the `ready.limits` interval), and closes on silence past the idle limit. `bye{game_up}` or
`bye{game_down}` closes the link with `retry`: the hub reconnects, re-subscribes and gets the new `ready` (Kiln.Admin's
ops appear when the game is up). Close codes 4401 (signed out) and 1008 end the link with `retry`: the connector signs
in again from the kept password. A changed key or a refused password stops the hub's retries (they would not fix
themselves); the page asks. Closing answers the server's close and waits at most 2 s before it cuts the socket. The
session's transport is `ws`.

**Refused for this kind** (`kiln_manage`): start, stop and restart outside the port (`run::refuse_rented` says to use
the server's page), Kiln installs from the Runtime page (the image or kilnctl updates Kiln), create, import, world
reset, the players' pack, and deleting files: removing the server forgets its record, kept password and session only
(`server_remove` with `deleteFiles` is refused). kiln-manage's own status is `unknown` (it does not sign in); the
launcher's `server_status` reads the port's `/v1/health` to the pinned key instead (no login, nothing audited; kept
4 s, 20 s when nothing answers): running, starting, stopping, stopped (a hold too). No answer, a changed key or an
update under way is `unknown`, and the list shows "Open it to see" (the page says why). The A2S query is not used for
these rows.

## Admin sessions
`AdminHub` (`kiln_manage::admin::hub`, held in a process-wide OnceLock by `commands/admin.rs`): one session per server,
its id stable across reconnects. `admin_connect(serverId, transport)` returns the existing session when there is one.
Transports: `tcp` (endpoint.json + admin-token on this machine), `file` (the file bridge; state.json polled into
`state` pushes), `ssh` (remote: endpoint and token over `ssh cat`, then a `ssh -N -L` tunnel), `auto` (local: tcp, else
the file bridge when its state.json is fresh; remote: ssh; an auth failure never falls back). An `auto` session on
the file bridge keeps looking at endpoint.json: when Kiln.Admin answers a handshake there (the server was still
starting, or another mod answers the bridge folder too), the session closes with `retry` and comes back on tcp. The
lists of a `state` push (`players`, `deaths`, `combatDeaths`) reach the pages as arrays whoever wrote them: the
Emberwatch Lua mod writes an empty one as `{}`. Events, as
`kiln://admin {session, serverId, event}`: `push {topic, seq, data}`, `ready {transport, ops, topics}` after every
(re)connect, `closed {reason, retry}` (`retry: true`: the hub reconnects with backoff 1, 2, 4 ... 30 s and re-subscribes
every topic; `false`: final, after admin_disconnect or an auth failure), `error {message}`. `admin_call` errors:
`not_found` (no such session), `admin_unavailable` (reconnecting), `op_failed` with the op's text and
`detail {op, transport, kapCode}`, `busy`, `timeout`.

## Tests
- "Join at" and Duplicate (1.0.0): `cargo test -p kiln-manage --all-features --lib -- server::join server::duplicate`,
  `bun test unit/server-duplicate.test.ts`, Playwright `tests/server-join.spec.ts` and `tests/server-duplicate.spec.ts`
  (mock).
- After a launcher restart (0.2.0-dev.32.14): `cargo test -p kiln-manage --features server,admin --lib server::adopt`
  (adoption by pid, program and start against a fake process table: a reused pid, another folder, a 32.13 state file,
  rights, Keep running), `server::tests::` `a_server_the_launcher_started_is_its_own_again_after_a_restart`,
  `a_server_running_from_the_folder_without_a_record_is_said_plainly`,
  `an_earlier_launchers_run_is_taken_back_only_when_it_started_before_the_heartbeat`,
  `another_process_in_the_recorded_runs_place_and_keep_running` and
  `a_launcher_leaving_records_the_run_it_started_for_the_next_one` (Linux: a forked child named like the server in a
  scratch folder, never a real server), `proc::tests::windows_finds_own_exe_by_image_path` (Windows: the record's facts
  on a helper process), `bun test unit/server-still-running.test.tsx` (the notice).
- Supervision: `cargo test -p kiln-manage --lib server::supervise` (restarts on the marker and after crashes, one
  backoff and limit for both, never after a deliberate stop or a stop that logged the shutdown, a Restart whose stop and
  start end between two looks, a failed start, systemd's servers, the update request, the settings and state files, the
  SteamCMD location checks), `server::run::restart_tests` (`kilnctl run` updates before its exit 75 when asked); the
  launcher's `cargo test --lib supervise`; Kiln.Admin.Tests' `SupervisorTests.cs` (restart support from the heartbeat,
  supervisor_get/set, backup_delete's checks); Playwright `tests/steamcmd-setting.spec.ts` (the Settings row, mock).
- `cargo test -p kiln-manage --all-features --lib admin:: modpack server::`: KAP client against an in-process mock
  (handshake, wrong token, impostor server mac, concurrent calls, pushes, pings, hub reconnect + re-subscribe, file
  bridge fallback), modpack build determinism / verify / tamper refusal / download, settings validation, A2S parsing,
  ssh quoting.
- Ignored lab tests: `KILN_LAB=<lab> ... -- --ignored lab_` (the client against a real Kiln.Admin, TCP vs file bridge;
  offline required[] equals the server's), `KILN_SSH_HOST=<alias> ... lab_ssh_tunnel` (a real tunnel), and
  `server::tests::lab_instance_lifecycle` (create with reflink + SteamCMD, start, A2S, refusals while running, stop,
  settings edit, backup; run the test binary directly with `XDG_CONFIG_HOME`, `XDG_STATE_HOME`, `KILN_DATA_DIR` pointing
  at scratch folders, since mise's cargo shim reads its trust store from `XDG_STATE_HOME`).
- Drag and drop onto a server: `cargo test -p kiln-manage --features full --test server_add` (each kind into its server
  folder, refusals, a running server's needs, a two-copy download, remote servers; modpacks: a .kilnpack's server mods
  only with the rest listed, a pack made for players, a format-1 modpack, an unreadable pack), `bun test
  unit/server-dragdrop.test.tsx` (the drop zone, the plan's rows and choices, a pack's section),
  `tests/server-dragdrop.spec.ts` (the page on the mock, a .kilnpack drop).
- The Mods page's panes (0.2.0-dev.32.25): `cargo test -p kiln-manage --features full --test server_mods_manage`
  (removal into the backups and Undo for folders, `.kiln` on and off, native and engine mods, by-hand copies, a Kiln
  entry's staged state, Kiln.Admin and receipt files refused, the skill-cost and character asks, match a profile),
  `--test server_add` (by-hand replace, the other copies of an id), `--features full,rented --test rented` (a rented
  `change`), `--lib server::effects`; `bun test unit/server-mods-panes.test.ts` (the Library's states, paths, the asks,
  Match a profile's defaults); `tests/server-mods-panes.spec.ts` (drag in and out with Undo, right-click menus, the
  skill-cost and character asks, Match a profile's warning rows, the server folder, a rented server's ask).
- `tools/nettest/kaptest.py --lab <lab>`: the server side of KAP/1 (37 checks), including every op over TCP against
  the file bridge.
- Console and windowless starts: unit tests `server::console::`, `server::proton::`; ignored lab tests
  `server::tests::lab_console_windowless` (`KILN_TEST_SERVER_ID=<id>` with the scratch `XDG_*`/`KILN_DATA_DIR`, and
  `KILN_STEAM_ROOTS=<fake Steam root>` for a steam copy: start, capture from the marker, game-log levels, follow
  through the stop) and, cross-built, `server::tests_windows::lab_windows_windowless` (`cargo xwin test ... --no-run`,
  then the exe under Wine with `KILN_TEST_SERVER_DIR='Z:\...'`: CREATE_NO_WINDOW start, capture, Ctrl-C stop).
