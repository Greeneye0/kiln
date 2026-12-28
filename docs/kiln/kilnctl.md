# kilnctl: the Linux server runner

`kilnctl` installs, prepares and runs Enshrouded dedicated servers (with or without Kiln) under Wine on Linux. It does
the same steps as the lab script (`tools/lab/lab.sh`), with checks, as one binary and
a systemd user unit. The runner decisions are in [linux-server.md](linux-server.md): GE-Proton's bundled wine called
directly (default) or distro wine, no `proton` script, no Steam client, SteamCMD for the game files, null graphics
driver, ntsync or fsync.

Source: `runner/kilnctl` (Rust, MIT, a member of the root Cargo workspace next to `crates/kiln-manage` and the
launcher backend). Units: `runner/systemd/`. The reusable logic lives in `crates/kiln-manage`
(instance files `server::instance`, Wine `wine`, the game side `server::game`, /proc `server::procs`, the runner
`server::run`, SteamCMD `server::steamcmd`, the console channel `control`, paths/time `util`); kilnctl keeps thin
shims with the same CLI, the same messages and the same 34 tests ([launcher/core.md](launcher/core.md)).

## Build and install
```sh
cargo build --release -p kilnctl                                    # target/release/kilnctl ($CARGO_TARGET_DIR if set)
cargo install --path runner/kilnctl --root ~/.local                  # ~/.local/bin/kilnctl (the units expect it there)
```
Runtime needs: `steamcmd`, GE-Proton (in a Steam `compatibilitytools.d` folder, or anywhere with `wine = "ge:/path"`)
or distro wine, `python3` (for the sigdb check in `update`), coreutils `cp`/`tail`, GNU `tar`, and `systemctl` for
the unit integration (sha256 is computed in-process).

## When Kiln cannot tell whether the game is closed

Since 1.0, a command that needs the game closed stops if Kiln cannot see running programs.
This applies on macOS and when Linux cannot read its process list. Close Enshrouded and
local servers first. Then repeat just that command with `--game-closed`.

```sh
kilnctl status myserver
# After checking that the game and server are closed
kilnctl --game-closed install myserver
```

The flag never overrides a running game that Kiln can see. You can still list servers and
read their status without it. Status returns 4 when Kiln cannot tell whether the program
is running. This check adds no support for starting the game on a Mac.

## Quick start
```sh
kilnctl init myserver --dir ~/srv/enshrouded/myserver --port 15637      # writes ~/.config/kiln/instances/myserver.toml
kilnctl install myserver                    # SteamCMD (add --reflink-from <existing install> on btrfs/XFS: seconds)
kilnctl prefix myserver                     # wineboot -i + Graphics=null, verified
kilnctl deploy myserver                     # Kiln via tools/deploy-server.sh (policy from the instance file)
kilnctl preflight myserver                  # all checks; exit 1 on a failure
kilnctl start myserver                      # background; returns when the world runs
kilnctl status myserver
kilnctl stop myserver                       # SIGINT, save, wineserver -w
```
For a server that should stay up: install the systemd unit (below) and use `systemctl --user enable --now kiln@myserver`.

## Instance file
`~/.config/kiln/instances/<name>.toml` (`$XDG_CONFIG_HOME` respected). Names: 1-48 of `[a-z0-9_-]`, starting with a
letter or digit; they double as systemd instance names. `init` writes every key with a comment; only `dir` is
required.

| Key | Default | Meaning |
|---|---|---|
| `dir` | (required) | Server folder (the one with `enshrouded_server.exe`) |
| `prefix` | `<dir>.pfx` | Wine prefix of this instance; each instance has its own |
| `wine` | `"ge"` | `"ge"` newest GE-Proton; `"ge:GE-Proton11-11-x86_64"` that one (a name or a GE folder path); `"system"` wine + wineserver on `PATH`; or a path to a wine binary (its `wineserver` next to it), a GE folder or a wine `bin/` folder. `init --wine ge` pins the newest installed GE-Proton (`ge:<name>`), so installing a newer GE-Proton never swaps the Wine under an existing prefix |
| `query_port` | `15637` | UDP query port; must equal `queryPort` in `enshrouded_server.json` (preflight fails otherwise) |
| `backup_dir` | `<dir>.backups` | Savegame tars |
| `require_ntsync` | | Read and ignored since 0.2.0-dev.33.34: a server starts with ntsync, with fsync or, with a warning, with neither |
| `stop_timeout` | `90` | Seconds `stop` (and `run` after its launcher exits) wait for the save; 10-900. Since 0.2.0-dev.33.35 a server with Kiln that hangs after a save proven to be on disk is ended earlier ([below](#a-stop-that-hangs)) |
| `[kiln] source` | the tree kilnctl was built from | Kiln checkout: `tools/deploy-server.sh`, `sigdb/`, `tools/sigport/sigdb_check.py` |
| `[kiln] build` | `<source>/native/build` | Kiln build output (`KILN_OUT`) that `deploy` lays out |
| `[kiln] policy` | `"ask"` | Written to `kiln/kiln.json` on deploy. Servers warn and continue under `"ask"`. Use `"verified-only"` with `policy_explicit = true` to stay idle on an unverified build, or `"any"` for labs. New instances created with `--policy verified-only` set the marker, and deploy writes `server.policy` in `kiln.json`. Older unmarked defaults use `"ask"`. Keep the marker when editing an instance's policy to explicitly replace its existing override. |
| `[kiln] samples` | `false` | Also deploy the sample mod and native plugin |
| `steamcmd` | none | (0.2.0-dev.31.31) The SteamCMD for `install`, `update` and the update before a restart: an absolute path (or `~/...`) to steamcmd.sh / steamcmd, or the folder that holds it; checked (never run) when kilnctl reads the file; none: `steamcmd` on PATH. Put it above `[kiln]` and `[env]` |
| `control_port` | none | (0.2.0-dev.33.3) The control port's TCP port (1024-65535), written by `kilnctl control enable` and removed by `disable`. `kilnctl run` passes it to the game as `KILN_CONTROL_PORT`. Put it above `[kiln]` and `[env]` |
| `[env]` | empty | Extra variables for every Wine call (`WINEDEBUG`, `KILN_DISABLE = "1"`, ...) |

Refused at load time: relative paths, `dir == prefix`, a `dir`/`prefix` inside a Steam client library
(`steamapps/common`, `steamapps/compatdata`: kilnctl manages its own SteamCMD install and never the client's or the
live server's), ports below 1024, `[env] WINEPREFIX`, and any `WINEDLLOVERRIDES` that takes Wine's builtin `mscoree`
away (`mscoree=`, `mscoree=d`, `mscoree=n`, `*=n`).

## What every Wine call gets
```
WINEPREFIX=<prefix>  WINEDEBUG=-all  WINEDLLOVERRIDES="mshtml=;dinput8=n,b"  WINEFSYNC=1  KILN_INSTANCE=<name>   (+ [env])
unset: DISPLAY WAYLAND_DISPLAY WINESERVER WINELOADER WINEDLLPATH WINEARCH STEAM_COMPAT_DATA_PATH
       STEAM_COMPAT_CLIENT_INSTALL_PATH KILN_DISABLE (inherited values; [env] may set KILN_DISABLE)
```
`dinput8=n,b` loads Kiln's proxy; `mshtml=` stops the Gecko prompt. Never disable `mscoree`: under Wine the .NET
runtime opens assemblies through it, and every managed load then fails with `0x8007007E`. Unsetting `DISPLAY` and
`WAYLAND_DISPLAY` matters under systemd too: the user manager often carries the desktop's display variables.

`WINEFSYNC` (since 0.2.0-dev.33.34) is `0` where this system can't do fsync ([linux-server.md](linux-server.md#install-and-prefix)).
`PROTON_DISABLE_LSTEAMCLIENT=1` is added where `~/.steam/sdk64/steamclient.so` is missing, so that a machine without Steam
can run the server.
A call beside a running `wineserver` of the prefix takes that one's setting instead, because GE-Proton 9 and 10 refuse any
other. A start first waits up to 10 seconds for a `wineserver` that an earlier run left; it never ends one, since other
programs may use it.

## Commands
| Command | What it does |
|---|---|
| `init <name> --dir D [--port N] [--wine ge\|system\|PATH] [--prefix P] [--backup-dir B] [--policy ask\|verified-only\|any] [--samples] [--kiln-source S] [--kiln-build B] [--force]` | Validates and writes the instance file (refuses to overwrite without `--force`). Does not touch `D` |
| `install <name> [--reflink-from DIR]` | `steamcmd +@sSteamCmdForcePlatformType windows +force_install_dir D +login anonymous +app_update 2278520 validate +quit`. Success = SteamCMD's `Success! App '2278520'` line (its exit status is unreliable). `--reflink-from` first runs `cp -a --reflink=always` of everything in `DIR` except `kiln savegame logs dinput8.dll enshrouded_server.json backup` (refused when the target already has the exe), so SteamCMD only validates. Then writes `enshrouded_server.json` if missing (see below) |
| `prefix <name>` | `wine wineboot -i`, `wine reg add HKCU\Software\Wine\Drivers /v Graphics /d null /f`, `wineserver -w`, then checks `system.reg`, `user.reg`, `drive_c/windows/system32` and `"Graphics"="null"`. Re-running updates an existing prefix |
| `deploy <name> [--from KILN_OUT] [--samples] [--build]` | Runs `tools/deploy-server.sh <dir> --no-build` with `KILN_OUT` (the one definition of the layout). `--build` lets the script build first. On a fresh folder it passes `--policy`; on an existing `kiln/kiln.json` it only changes the `policy` value, so hand edits (`log_level`, `clr`, ...) survive |
| `preflight <name>` | The checks below; prints one line each; exit 1 on any failure (systemd's `ExecStartPre`) |
| `control serve\|enable\|disable\|password\|users\|tokens\|status` | (Linux) The control port that the launcher on another PC uses: [Control port](#control-port) |
| `cmd <name\|server folder> [--as SOURCE] [--complete] [--json] [--timeout S] <line...>` | Runs a command line on the running server as the console and prints its output ([commands.md](commands.md)). The words of the line are joined with spaces. `--as`: run it as `console`, `remote:<name>[:user]`, `steam:<SteamID64>[:name]` or `player:<name>`. `--complete`: print completions of the line instead. `--json`: the raw result. `--timeout` (default 15 s). Exit 0 all lines ran, 1 a line failed, 2 no answer in time or a command still runs |
| `run <name>` | Foreground server (systemd's `ExecStart`); see "Process model". Since 0.2.0-dev.32.9 a start whose world loads without Kiln's mods (policy `verified-only` on an unverified build, no `kiln/sigdb/server.json`, or `kiln/` without `dinput8.dll` or `kiln/kiln-core.dll`) backs up the savegame folder and Kiln's world records to `<backup_dir>/<name>-before-mods-off/<UTC stamp>/` first and logs where (no new copy when the world is unchanged since the newest one); a failed backup exits 1 before Wine starts, with the folder and the ways out in the line ([dedicated-servers.md](dedicated-servers.md#a-start-without-kilns-mods-backs-up-the-world-first-020-dev329)). An install that stopped in the folder and could not put every file back, or was closed meanwhile (`kiln/.install.changing`, [bundle.md](launcher/bundle.md) "Installing" step 8), exits 1 before Wine starts: `kilnctl deploy <name> --bundle <zip>` installs Kiln again. A start without Kiln (`KILN_DISABLE = "1"` in the instance's `[env]`, the Docker image's `KILN_ENABLE=false`) loads none of it and goes on |
| `start <name> [--systemd] [--timeout S]` | Preflight, then `kilnctl run` detached (`setsid`, output appended to `~/.local/state/kiln/<name>.run.log`, rotated at 8 MB); waits for `LoadEcsScene to Run` in the game log written after the start (default 300 s, excluding mod cooking). `--systemd` starts `kiln@<name>` instead and waits the same way. Already running: says so, exit 0. (0.2.0-dev.32.15) Before the preflight, when Kiln is installed: one build pack sync, as `build-packs`, bounded at 5 s to reach frostdev.io and 30 s in all (a failure is one line; the start goes on) |
| `build-packs <name>` | (0.2.0-dev.32.15) Reads the build pack index on frostdev.io and keeps the instance's server folder in step with it: removes withdrawn packs and packs for another Kiln, installs the newest pack for the server exe when the instance's Kiln has no verified record of it, lands its engine profile ([build-packs.md](build-packs.md)). One line per step; exit 0 when the index was read or none is published yet (404). Needs the `crucible` https client |
| `stop <name> [--timeout S]` | If `kiln@<name>` is active: `systemctl --user stop` (so `Restart=on-failure` does not bring it back). Otherwise SIGINT to the server, wait up to `stop_timeout`, `wineserver -w`. Reports whether a save was written during the stop. On timeout: SIGKILL + `wineserver -k`, exit 1. Since 0.2.0-dev.33.35 a game that hangs after its save is ended with "the world is saved (...)" and exit 0 ([A stop that hangs](#a-stop-that-hangs)) |
| `status <name>` | Install/build id, prefix, wine version, pid, uptime, world state (last `Switching state` line), UDP bound, the sync Wine uses (`sync`: ntsync, fsync or neither, read from the running process), unit state, Kiln policy and its build line from `kiln.log`, the registry edits that wait for a restart (since 0.2.0-dev.31.17: `registry  2 registry edits wait for a restart: <mod> balance.levelCap, ...` from `kiln/state/registry.json`'s `RestartRequired` rows, `kiln_manage::registry_restart`), the Gate's line (since 0.2.0-dev.32: `gate      12 holds (3 mods), 2 old-SDK layers below new ones, 0 drifted`, from registry.json's Gate members; absent before the Gate), save, backups. Stopped: `Last stop: the world is saved (...)` when the game hung after its save (0.2.0-dev.33.35). Exit 0 running, 3 stopped |
| `logs <name> [-n N] [-f] [--kiln\|--run]` | Game log (CRs stripped), `kiln/logs/kiln.log`, or the detached runner's output. `-n` (`--lines`, default 40) lines, `-f` (`--follow`) keeps printing new ones |
| `supervise <server folder> [--steamcmd PATH]` | (0.2.0-dev.31.31, Windows) A plain dedicated server's supervisor: starts the server without a window, then starts it again after a restart Kiln.Admin asked for or a crash, with the backoff and limit of its `kiln/data/kiln-admin/supervisor.json`, SteamCMD first when asked; Ctrl-C stops the server with its save. On Linux the unit `kiln@<name>` does this. [launcher/servers.md](launcher/servers.md) "Supervision" (and the Task Scheduler entry) |
| `backup <name>` | `tar -czf <backup_dir>/<name>-savegame-<UTC stamp>.tar.gz` of the save folder (`saveDirectory`). While the server runs, a tar that sees the save change (GNU tar exit 1) is retried up to 3 times |
| `update <name> [--no-start] [--timeout S]` | Stop (if running; remembers whether systemd ran it), back up, `steamcmd ... validate`, then `tools/sigport/sigdb_check.py` on the new exe with the deployed definitions: build id and exe sha256 before/after, symbols/constants that fail, features on and OFF, and what the policy does with this build. Starts again the same way it was running. On a new build without a verified record (Kiln deployed): `sigport port` from the cached old exe, the lab gate, and the verified record only when the port is complete, the definitions need no change and the gate is green, then the registry proof (docs/kiln/sigport.md). `--dry-run [--new-exe E] [--old E]`, `--no-port`, `--no-gate`, `--no-mark` |
| `port <name> [--old E] [--new E] [--defs T] [--no-gate] [--mark]` | Port the symbols to the instance's exe and boot the lab gate; `--mark` writes the record on green. `port` and `update` also take the lab gate's options of `gate` below (`--tests`, `--gate-port`, `--gate-boot-timeout`, `--gate-test-timeout`, `--gate-instance-mods`) |
| `gate <name> [--baseline] [--tests a,b] [--gate-port N] [--gate-boot-timeout S] [--gate-test-timeout S] [--gate-instance-mods]` | Boot `<name>-gate` (copy of the instance, policy any, self tests) and compare with the baseline (both timeouts default to 300 s; `--gate-instance-mods` also runs the instance's own mods and native plugins in the copy); with `registry-proof-test` among the tests (the default) the copy gets the registry proof's request file and produces its lab evidence. `gate lab <name> ...` is the same command by its explicit name (for an instance called `status`, `conflicts`, `show`, `holds` or `lab`) |
| `gate status [<name>] [--dir D] [--json]` | The Gate (0.2.0-dev.32): when its report was read, active holds and the mods holding, once writes still journaled, raw entries, each world's turn (step, turns, queued, applied, clamped, refused, dropped, the last and longest turn and hold pass in µs, the hold lag, journal size and drops, the game's own changes, frame reads over budget), what became of removed mods' values (reverted, kept, drifted, parked, dropped, released, pending, uncertain), same-turn lines, best-effort loaders and the old-SDK layers below new ones. `--json`: registry.json's Gate members as they are. Reads `kiln/state/registry.json` only (its Gate members are written at each report and again while a world runs when they changed, at most once a minute since 0.2.0-dev.32.37) |
| `gate conflicts [<name>] [--dir D] [--definitions] [--instance] [--removals] [--events] [--raw] [--loaders] [--assets] [--declared]` | Who touches what, the launcher's Conflicts page as text (no flag: every section): definition fields where old-SDK layers lie below new-SDK layers (each writer with its generation and value; a `"base": "game"` op with the game's value it computed on and what it would have given stacked), live values (each instance field's holds and one-time writes: owner, kind, cadence, generation, keys, keep or revert), removed mods' outcomes, event kinds and actions (writes, overrides, calls, old APIs' noted calls), raw entries (kind, owner, class, the Kiln field a place is), hosted and outside loaders, the asset registry (who serves each asset with a layer, its conflict lines), declared registries |
| `gate show <ref> [<name>] [--dir D] [--live]` | One field (`creatureState[e:12.3].health`, `items[game:wood].maxStack`, `worldState.time`): with the server instance running (or `--live` for a folder or client), one key's journal through the control folder (Kiln.Host `gate show <ref>`, kiln.gate journal_json: the value before the first mod's write, Kiln's last value, every writer and hold with its cadence and removal choice, the game's own changes); otherwise, or when the game does not answer in 10 s, registry.json's rows for that field (a definition field's writer chain, an instance field's aggregated row). Not read: the last save's Gate bundle (kiln.saves `gate/<registry>`) |
| `gate holds [<name>] [--dir D] [--mod ID]` | Every held field (pin, at least, at most, range) with its owner, keys, generation, cadence and what happens when the mod is removed; `--mod`: that mod's only |
| `regproof [<name>] [--side server\|client] [--tree T] [--new-exe E] [--old-exe E] [--new-refl F] [--old-refl F] [--record F] [--ids F] [--prev-ids F] [--evidence P]... [--game-build N] [--steam-build N] [--out D] [--accept ROW]... [--first-build] [--mark [--replace]] [--mirror R --server-exe E\|--server-refl F [--archive G] [--client-offline P]] [--carry-from R]` | The registry proof of a game build: reflection diff, formula checks, the lab's round trip, values diff, alias check; writes the regmap record candidate (verified only when every step is green) into `--out`, keeps a verified proof's id table and values export, and with `--mark` puts a verified record into the instance's `kiln/regmap/<side>/` (`--replace`: over a verified one, kept as `.json.bak`). Exit 0 = verified. `--mark` needs an instance name. Use `--mirror` without a name or `--mark`. Without an instance: `--tree` and the files (`--new-refl`, `--old-refl`, `--record`, `--ids`, `--prev-ids`); `--carry-from R` (with `--tree` and `--out`, without a name, `--mark`, `--first-build` or `--accept`) carries exact layouts from a proven record, and all writes stay held for a lab unless `--evidence` or `--mirror` is given; `--side client --mirror <server record> --server-exe E`: the client record mirrored from the server lab proof, no client run; a client-local row (side client, joinedClient localOnly) is never mirrored: `--archive <client game folder>` (only read) makes the offline client proof of the client-local rows in `<out>/client-offline/` (the client's own resources copied from its archive; a host harness, Linux, no game process, runs Kiln's real boot writer on them for boot rows and a live row's conversion lifted out of its binder for live rows; only pure conversions in `live_conv.h`/`kOffline` that the binder itself calls are provable, and unlifted live rows stay unproven; live proofs do not cover the stage mapping gate, store layering/rollback, or runtime entry lookup; `--client-offline P` judges an earlier one against the exact exe, regmap/common, reflection dump and archive), proven rows carry `"provenance": {"<row>": "client-offline"}` ([sigport.md](sigport.md#the-registry-proof-kilnctl-regproof), [regmap/README.md](../../regmap/README.md); a new registry: [adding-a-registry.md](adding-a-registry.md)) |
| `registry status [<name>] [--dir D]` | The registry plan the last start ran on, the previous (last good) plan, the rollback at the last start and a rollback request waiting for the next one. Reads `kiln/state/registry.json` and `kiln/data/content/registry/` only |
| `registry rollback [<name>] [--dir D] [--to HASH] [--dry-run] [--clear] [--real]` | Starts the next boot (and every boot after it, until `--clear`) on the previous registry plan: the last one a world started on without a refused edit (registry.json `plan.previous`), or `--to` another kept plan. Prints the plan's mods and every value that changes back (current plan's value -> the plan's; "no registry edit" where the plan has none), then writes `kiln/data/content/registry/rollback.json`; `--dry-run` writes nothing, `--clear` removes the request. Never touches saves. The start refuses the plan whole and runs the mods' current edits when one of its mods is not loaded at the plan's version, one of its edits is refused on that build, or it would change what saves hold against the plan it rolls away from (a narrower item level range, a shorter build-zone list; a lower max stack where Kiln's stack guard is not available) (registry.json `rollback`, [registries README](modding/registries/README.md#plans-and-rollback)). `<name>`: a server instance; `--dir`: a server or client folder (inside a Steam library with `--real`); neither: the client Steam knows (`--real` to write) |
| `registry replay [<name>\|--dir D] [--opt-in MOD\|--opt-out MOD] [--real]` | Effect replay of ShroudForge and EML packages, opt-in per package. Kiln records each package's effect on the registry; an opted-in package is replayed from that record after a game update when its Lua no longer runs. `MOD`: `shroudforge:<id>`, `eml:<id>`, or an `<id>` the last start names once. Without `--opt-in`/`--opt-out`: what the opt-in file holds and what the last start did with each package. A folder inside a Steam library needs `--real` to write |
| `list` | Instances, ports, running or not |
| `report [<name>\|--dir D] [--out FILE\|--print\|--contents] [--exclude PATH]...` | A support report of an instance, a server or client folder, or (neither) the client Steam knows: one zip (`./kiln-report-<date>.zip`) with kiln.log, kiln.prev.log (the session before), proxy.log, the state files, the profile, chain.ini, the receipt, listings of the folder and `summary.txt` with findings; home folder, user and machine names, Steam ids and IP addresses replaced. Prints the short summary. `--print`: summary.txt to the terminal, no zip. `--contents`: each file the report would hold, its size and what was replaced in it, no zip. `--exclude PATH` (repeatable) leaves out another mod's own file (its path in the zip, such as `game/BuildingTools.log`), or `other-mods` for all of them; Kiln's own logs, settings and listings always stay in. Only reads ([launcher/support-report.md](launcher/support-report.md)) |
| `deploy <name> --bundle BUNDLE [--samples]` | Installs a runtime bundle (its zip, or the folder it was unpacked to, below) instead of running deploy-server.sh: `kiln_manage::install` with the default server components, including `cooktools` (`--samples` adds `samples`), receipt `kiln/.install.json`, then the instance's policy in `kiln/kiln.json` (in place). The tree equals deploy-server.sh's (tools/package/parity.sh) |
| `bundle create STAGE [--out DIR] [--git SHA] [--epoch S]` | Zips a staging folder (`tools/package/stage.sh`) into `kiln-runtime-<VERSION>+<yyyymmdd>.<git>.zip`, deterministically (defaults: the source tree's HEAD and its commit time), then verifies it |
| `bundle verify BUNDLE` | Every entry against `kiln-runtime.json` (size, sha256, no extra or unsafe entries, no links); prints the components and verified builds. `BUNDLE`: the zip or the folder it was unpacked to (below) |
| `bundle install BUNDLE --dir D [--components a,b] [--without c,d] [--switch-from-shroudforge] [--real]` | Install or upgrade into a game folder (client or server by its exe); a folder inside a Steam library needs `--real`. `--without` leaves those parts out on purpose and keeps them out on later upgrades (`--without greeneye`: no GreenEye support, for an antivirus that flags kiln-greeneye.dll); a `--components` list that names `core` but not `greeneye` keeps GreenEye support, as such lists did when `core` brought it |
| `bundle uninstall --dir D [--real]` | Removes the bundle's unchanged files, restores what it replaced byte-identically, keeps `kiln/` |
| `client status [--dir D]` | The client Kiln sees (default: the Steam client, read-only): proxy class, receipt, chain.ini, active profile, running, play-once pending, Steam launch options and the `WINEDLLOVERRIDES` advice, the last `state/boot.json`. Exit 0 running, 3 not |
| `client install BUNDLE`, `client uninstall` `[--dir D] [--real]` | `bundle install/uninstall` for the client; without `--dir` the Steam client folder, which needs `--real`. `client install` takes `--components`, `--without` and `--switch-from-shroudforge` as `bundle install` does |
| `client activate PROFILE \| --deactivate [--dir D] [--real]` | Profile activation: `kiln/profile.json`, chain.ini `[profile]`, `<configDir>/native.json` (Z: or copy mode) |
| `client play-once vanilla\|no-mods\|profile\|clear [--profile P] [--dir D] [--real]` | Writes `kiln/play-once.ini` for the next start (profile: also `kiln/profile.once.json` + `kiln/chain/once.ini`). Never starts the game and never touches Steam's config |
| `tick-compare BEFORE AFTER [--json]` | The before/after tick-cost report of two `tick-stats.jsonl` files (T12, below): per-world step time (the whole step, Pre + game step + Post, and the game step alone) and steps over budget, per-mod Pre/Post time (mean, p99, max) and share of the step, and per-mod task CPU/wall time, apply time and deferred items from the `tasks` section (T4) when a file has one. Text tables by default; `--json` prints one JSON document (`{ok, before, after, worlds, mods, tasks, notes}`). Malformed lines are skipped and counted; a mod or world of one file only is reported as such. Reads only the two files |
| `library import PATH...`, `library list [KIND]` | The launcher's content-addressed mod library (`$KILN_DATA_DIR`, else `~/.local/share/kiln`); `list` marks an earlier version an update kept "(kept for a roll back)" |
| `library take-over kind:id[@version]` | Uses the changed files of an entry that was edited in its Library folder (the newest version by default). `library list` marks such an entry "(changed on disk)" |
| `library rollback P kind:id[@version]` | (dev.29) Puts the earlier version an update kept back into profile P (the newest kept one unless named), as the launcher's "Roll back to" does; the version rolled away from is kept. Saves the profile only: the game's `kiln/profile.json` and the mod's settings in the game folder follow at its next activation ([launcher/catalog.md](launcher/catalog.md), "Rolling back an update") |
| `library remove kind:id[@version]... [--all-versions] [--force] [--settings]` | (dev.33) Takes versions out of the Library, as the launcher's "Remove" does; profiles and game folders are left as they are. Without `@version` the entry's newest version that is not kept for a roll back; `--all-versions` the whole entry, kept versions included. Two builds of one version: name one as `library list` shows its folder (`kind:id@<version>+<hash8>`). Refused while a profile, a game's active profile or a play-once file names one (`--force` goes past them, says which they were and leaves the profile's entry behind, to be dropped with `profile remove`), and refused even with `--force` while a detected client runs or a running server may read that version. A version that also names another build's folder is ambiguous and refused. On a Mac, close the game and local servers first and use `--game-closed`. `--settings` takes the mod's settings too once its last version has gone, a copy of them into `<data>/backups/mod-settings/`; some mods store saved progress in them. Exit 1 when any version stayed |
| `library replace-dll native:ID FILE --profile P [--confirm]` | (dev.29) Makes a new Library build of a native DLL mod with one DLL swapped, as the launcher's "Replace DLL…" does; the build before it is kept for a roll back. `--confirm` accepts the two questions (another file name; another kind of DLL). Saves the profile only: the game folder follows at the profile's next activation ([launcher/catalog.md](launcher/catalog.md), "Replace DLL…") |
| `pack build\|verify\|install\|update\|diff\|undo\|uninstall\|list\|server ...` | Crucible packs (`.kilnpack`): build one from a launcher profile, check one, install it as an instance, update an instance (three-way merge of its settings, `--resolve PATH#KEY=pack\|mine`), undo, remove, put a pack's server part on a server folder ([launcher/crucible.md](launcher/crucible.md)). `install`, `update` and `server` need `--yes`: a pack runs code from other people |
| `profile create NAME [--copy-from P]`, `profile add P kind:id[@version]... [--disabled]`, `profile show P [--side S]` | Launcher profiles. `show` prints the resolved load order. First adds can include an installed [settings companion](modding/manifest.md#settings-for-a-gameplay-mod-settingsfor) or its gameplay mod. `--disabled` adds only the named entries. Paired updates keep disabled entries off. Add a single entry explicitly to switch it on. |
| `profile list`, `profile delete P` | (dev.33) The profiles with their mods by kind, when each changed and the games it is active on; `delete` moves the profile's folder (its mods' settings, and its own worlds and characters when it has them) to `<data>/backups/profiles/<id>-<date>/` and leaves the Library as it is. A known game or local server with the profile active blocks deletion. So do a pending play-once start, its profile file while the client is running, and isolated saves still active in the game. If the process check is unavailable, close the game and local servers first and repeat the command with `--game-closed`. A pack's profile goes as with `pack uninstall` |
| `profile enable\|disable P kind:id...`, `profile remove P kind:id...` | (dev.33) Switches mods of a profile on or off, or drops them from it; the Library keeps its copies either way (`library remove` takes those). They go by the profile's own list, so a mod whose Library copy is gone can still be switched off or dropped; an `@version` has to be the one listed. Only the mods named: the launcher's switch also moves a paired [settings companion](modding/manifest.md#settings-for-a-gameplay-mod-settingsfor), here it is named too. Switching one on clears its companion opt-out, as an explicit `add` does, and so does dropping it. Like `add` they save the profile only: the game's `kiln/profile.json` and the mods' settings in the game folder follow at the profile's next activation (`client activate P`) |
| `cook [--dir D] [--real] [--mod ID]`, `cook --check [--dir D]` | [Prepare assets](#cooking-without-the-launcher) for enabled mods in the active client profile, or list what needs cooking and why. |

### Cooking without the launcher

The [launcher](launcher/app.md#cooking-mods) prepares models, animations and sounds in the background.
Without it, run `kilnctl client activate PROFILE --real`, then `kilnctl cook --real` with the game closed.
For a copy outside Steam, use `--dir "path to the client"` in place of `--real` on both commands.
Activation names the mods that need a cook. A cook applies pending changes to the active profile first.
Use `--mod ID` to cook one enabled mod again. If a mod fails, the others still run and the command exits 1.

`kilnctl cook --check` reads the profile already in the game folder. Activate edits before checking.
It starts no tools and needs no `--real`. Exit 0 means nothing is due, 1 means a cook is due and 2 means the check failed.

A cook needs Python 3.10 or later with zstd support (built in from 3.14, otherwise `zstandard` or libzstd).
Releases unpack the tools under `<data>/cooktools/` on first use. On macOS, Kiln cannot tell if the game is running.

**Server starts are automatic.** `kilnctl run` checks the server folder after the backup, before Wine starts.
This covers `start`, systemd, Docker and a start through SSH on the remote machine. On Windows, `kilnctl supervise`
does the same on each start. The server uses its own mods and profile. A current cook starts no tools. A long cook
writes the mod name, its number and elapsed time to stderr or the journal every 30 seconds. The world timeout pauses during preparation and while Kiln reports a cook inside the server. A 10-minute cook is one start of the `Type=exec` unit, which has no watchdog.

A failed cook warns and the server starts with the files available. An unchanged failure costs no second cook.
See [server mods and manual retries](dedicated-servers.md#mods-on-the-server). A build without the `cook` feature
omits the client command and activation note. It warns on server starts with recipes, as does a missing Python
when a cook is due.

### Runtime bundles: the zip or its folder
Every command that takes a runtime bundle (`bundle verify`, `bundle install`, `client install`, `deploy --bundle`)
takes its zip or the folder it was unpacked to: a folder is a bundle when `kiln-runtime.json` is at its root. The Nexus
Mods runtime file carries the bundle that way (`kiln-runtime-<version>/` next to kilnctl), because Nexus cannot scan an
archive inside an archive; GitHub and frostdev.io keep the zip. The folder is held to the zip's rules
(`kiln_manage::bundle`, one set of checks for both): every listed file there with its size and sha256 (read through
the same checked copy), nothing the manifest does not list, no unsafe name (the zip-slip guard), no link and no FIFO or
other special file, and its file modes are never read (the archive inspector is installed 0755 as from the zip). Files
a system or file manager adds (`.DS_Store`, `._*`, `__MACOSX/`, `Thumbs.db`, `ehthumbs.db`, `desktop.ini`) are
refused like any other unlisted file; the message says what they are. Installing the folder gives the same files,
`replaced[]` and uninstall as the zip; only the receipt's `runtime.sha256` (the zip's sha256) is left out, as there is
no zip.

### Measuring a task change (tick-compare, T12)

`tick-compare` answers one question: did moving a mod's work into Kiln tasks (or any change judged by tick cost)
actually make the step cheaper? It compares two `kiln/logs/tick-stats.jsonl` files; the arithmetic lives in
`kiln_manage::tick_compare`, this command only prints it.

```sh
kilnctl tick-compare before.jsonl after.jsonl            # text tables
kilnctl tick-compare before.jsonl after.jsonl --json     # one JSON document, for scripts
```

**Run a fair pair.** The two files must be the same world doing the same work, or the comparison measures the
route, not the change:

1. Same save, same mod list and versions except the change under test, same instance settings. Note the player
   count and anything else that loads the world (viewers, other mods' events).
2. Same route: script or rehearse a loop the world repeats (a walk, a farm cycle, an idle-at-base stretch), and
   run the same loop for both files. Start recording after the world has settled (a minute after the world runs),
   not during loading, chunk generation or a first-visit scan.
3. About 10 minutes per run (about 10 tick-stats windows; a window is ~60 s). Longer is better; the two runs do
   not need the same length — the report compares rates and per-step means, and says how many windows and steps
   each side has. Copy `tick-stats.jsonl` away after the first run, before the next start: Kiln starts the file
   afresh each time the game or server starts.
4. Run both shapes this feature serves: a dedicated server (`kilnctl start`, no `world` field in its lines) and
   a hosting client (the game client hosting a world; its `"world":"server"` lines). Both are judged against
   16.7 ms, a step's time at the 60 steps a second a server makes with players. An empty dedicated server waits
   40.9 ms between steps (24.5 a second): a pause, not a budget. The lines hold no player count, so look at the
   steps a second the report gives for each side (`rate` in `--json`): about 24.5 means a run without players. A
   report made before 0.2.0-dev.33.35 judged a dedicated server against 40.9 ms, so its over-budget numbers do
   not compare with a new one's. A client file also carries `client`/`prediction` worlds; they are reported per
   world, without a budget, and only its server world judges the hosted game.
5. Read the whole step first (Pre + the game's step + Post: did its mean, max and over-budget windows move?), then
   the mod (its Pre/Post mean and share of the step should fall by about what its `tasks` CPU gained), then
   `tasks` (CPU/wall per window, longest segment, apply time and deferred items: work deferred every window is
   work the tick still waits on in instalments). The game's step alone is listed too; a mod's work does not run
   in it, so it should not move much.

**What the numbers are.** One line is one ~60 s window and holds only window summaries (p50/p99/max of Pre, the
game's step and Post, `{max, total, over50}` per subscriber, and the window's worst step taken apart), never
per-step samples, so the report is exact where the file is and says so where it is not. The budget judges the
whole step, Pre + the game's step + Post, since every mod's Pre/Post handler runs inside it. A mod's mean is
`total/steps` and its max is the longest call; the whole step's max is the window's worst step (`worst`) and
its mean is the steps-weighted mean of the windows' Pre, step and Post p50s added; the game step's mean is the
same over its p50 alone and its p99 is the worst window's p99; a mod's p99 is the p99 of its per-window means
and its share is its mean over the whole step's mean. Over-budget steps are a lower bound (windows whose worst
step is over the budget, and the least steps that must be over it from the p99s of Pre, the step and Post)
because the exact count is not in the file. The `--json` document
carries the same caveats in its `notes`. `pre_parts` lists only the eight slowest Pre subscribers per window,
so a Pre mod missing from a window was not among them (or has no Pre subscriber), not necessarily idle; compare
its Pre over several windows, not one. Files of 0.2.0-dev.33.28 and later also give, per world, the longest garbage
collection pause in a window's worst step (`worst.gcMs`) and the prediction world's `rollbacks` per second. The `tasks` section (T4) does not exist on `main` yet: files without it
report their mods and worlds as before and note the section as absent, per file.

### Preflight checks
| Check | Fails when |
|---|---|
| wine | the runner does not resolve (no GE-Proton, no wine on PATH, missing `wineserver`) |
| sync | never; a warning when Wine can use neither ntsync (`/dev/ntsync`) nor fsync (`futex_waitv`): the server will be slow with players online |
| exe | `enshrouded_server.exe` is missing or not a PE file |
| prefix | the prefix is incomplete or Graphics is not `null` |
| process | a server already runs in this prefix, or any server runs in this folder with another prefix |
| port | the UDP query port is bound (names the owning process when it is yours) or cannot be bound; warns when another instance file uses the same port |
| config | `enshrouded_server.json` is missing (the game would come up on 15637), not valid JSON (comments, trailing commas and the byte order mark that Notepad writes are read), has no numeric `queryPort`, or its `queryPort` differs from the instance; warns on `slotCount` outside 1-16 |
| env | the effective `WINEDLLOVERRIDES` takes builtin `mscoree` away |
| kiln | half-deployed (proxy without `kiln/` or the reverse), required files missing (`kiln-core.dll`, `sigdb/server.json`, `kiln.json`, `host/Kiln.Host.dll`, `host/Kiln.Api.dll`, `dotnet/host/fxr`, `dotnet/shared/Microsoft.NETCore.App`), invalid JSON in `kiln.json`/sigdb files, an unknown policy, or `dinput8` not native-first. Warnings: not deployed (vanilla), `kiln.json` policy differs from the instance, deployed binaries differ from `[kiln] build`, a broken mod folder, and an unverified build (Kiln warns and continues unless the policy is `verified-only`) |

### enshrouded_server.json
`install` writes one when the folder has none, before anything can start the game (without it the game creates a
default config on UDP 15637, which may be another server's port): name `Kiln <name>`, `./savegame`, `./logs`,
`0.0.0.0`, the instance's `queryPort`, 16 slots, preset `Default`, and the game's four user groups (Admin, Friend,
Guest, Visitor with the presets' permissions) with random 16-character passwords. The game completes it on the first
start (adds `gameSettings`). kilnctl never edits an existing file; change the port in both places.

## Process model
- `run` starts `<wine> ./enshrouded_server.exe` in the server folder, stdin `/dev/null`, in its own process group, with
  `SIGTTOU` ignored (so Wine writing terminal escapes from the background cannot stop it).
- GE-Proton's wine runs `start.exe /exec`, which spawns the server as a separate process that is reparented to the
  nearest subreaper (the systemd user manager); distro wine runs the server in the launched process. Either way the
  server is found in `/proc` by name (`enshrouded_serv`, or argv[0] ending in `enshrouded_server.exe`) and the
  `WINEPREFIX` in its environment. Every instance has its own prefix, so this never matches another server; the live
  server runs in a Proton prefix under `steamapps/compatdata`.
- SIGINT, SIGTERM and SIGHUP to `kilnctl run` become **one** SIGINT to the server (more signals are logged and
  ignored). The game logs `Trigger gameflow shutdown, exit: Ctrl_C`, saves and exits with status 0. A Ctrl-C in a
  terminal reaches only kilnctl's process group, so the server gets it once, not twice. A stop requested before the
  server process exists is sent to it when it appears (after 10 s without one, to the launcher's process group).
- After the launcher exits, `run` waits for the server process (up to `stop_timeout`), then `wineserver -w` (30 s,
  then `wineserver -k`, since 0.2.0-dev.33.35 not when another server runs in the prefix by then), and exits with the launcher's status (128 + signal when killed). A crashed server gives a
  non-zero status, which `Restart=on-failure` acts on.
- **A server that is gone while its launcher stays (0.2.0-dev.33.35).** Wine's launcher ends together with the server. When
  Wine's own server process (`wineserver`) has died it can't, and `run` waited for ever. Now `run` ends the launcher 2 s
  after both are gone (10 s after it ended a game that hung), then the helpers Wine left: only Wine's own programs, only this
  run's (`KILN_RUN_ID`), only while no wineserver runs. It exits 0 when the save is proven as [below](#a-stop-that-hangs),
  else with the launcher's status. It never follows a server another `kilnctl run` started in the prefix.
- **Restarts asked for by an admin tool (0.2.0-dev.30.9).** `run` gives the server `KILN_RUN_ID` (a new id per run)
  and, when it is a systemd unit's main process (`SYSTEMD_EXEC_PID` is its pid, or `INVOCATION_ID` is set on older
  systemd), `KILN_RESTART=kilnctl`; Kiln.Admin then tells admin tools that a restart comes back. Kiln.Admin's
  `server_restart` saves, writes `kiln/data/kiln-admin/restart.json` (with that run id) and stops the server like a
  Ctrl-C. After the server has exited, `run` reads that file and deletes it; when it is this run's (same `runId`,
  written after the run started) and the server exited 0, `run` exits **75**, which the unit counts as a clean exit
  that restarts anyway (`SuccessExitStatus=75`, `RestartForceExitStatus=75`, below). Any other marker (another run's, an old one, not JSON) is deleted and changes nothing; one left
  from an earlier run is also deleted before the server starts. Admin protocol: docs/kiln/launcher/admin-protocol.md
  section 11.
- **The update before a restart (0.2.0-dev.31.31).** When the marker says `"update": true` (`server_restart {update:
  true}`, a Kilnwarden restart schedule's "Update the game first") or `kiln/data/kiln-admin/supervisor.json` says
  `updateOnRestart`, `run` runs SteamCMD (`app_update 2278520` without `validate`, the instance's `steamcmd`) after the
  server has exited and before its exit 75; a failed update is logged and the unit starts the build there. Unlike
  `kilnctl update` it does not port Kiln's symbols or boot the lab gate. As a unit's main process `run` also writes
  `kiln/data/kiln-admin/supervisor-state.json` (`via: "kilnctl"`, the run, the last exit and update) for admin tools;
  crash restarts stay systemd's (below), `supervisor.json`'s crash-restart numbers are not used here.

### A stop that hangs
On Linux a server now and then saves its world and then hangs while it takes Steam down (the last line of its log is
`start destruction step Init_Steamworks`). Why is not known yet. Until 0.2.0-dev.33.34 `kilnctl stop` ended it after
`stop_timeout` with "the save may be incomplete" and exit 1. Since 0.2.0-dev.33.35 `kilnctl stop`, `kilnctl run`, the server
image and the Kiln Launcher look whether the save is on disk. It counts as saved only when all of this is true, and only
what was logged since the start (`run`) or since this stop (`stop`, the launcher) counts:
- The game left its `Shutdown` state, which ends when no save is pending or running, in under 9 s (it gives up after 10 s),
  and logged no failed save.
- `kiln.log` says that Kiln.Saves saw the shutdown's own save, and its last world write names the file, revision and time
  that are on disk now. So a server without Kiln is never told to be saved here.
- The world file is whole: it is as long as its header says, the directory at its end is there and points into it, and the
  system reports no error when it puts the file on the disk.
- The mods' data of exactly this save is there (`kiln/data/worlds/<world>/manifests/`; Kiln writes one for every save).

The time that passed never counts as proof. With the proof, Kiln says *the world is saved (world0.ksd, revision 18, 41.9
KB, 2026-12-25 09:14:20Z). The game then hung while shutting down, so Kiln ended it*, and `stop` and `run` exit 0 (`run`
exits 75 when an admin tool asked for a restart), so neither systemd nor a restart script takes it for a crash. `status` and
the support report show it as "Last stop" until the next start. Without the proof everything is as before: the full
`stop_timeout`, the warning, exit 1.

**How long it waits.** With the proof, until Kiln has looked 30 times, at least a second apart, and each time nothing was
written: no byte by the game, no change in the logs, the saves and their backups, `kiln/state` and `kiln/backups`. And only
while the game is in that one step. The game's saves and the mods' `OnUnload` come before it; after it come only the exit
steps of Kiln and of native plugins, and these can't run while the step hangs (a native plugin that saves its own files only
there doesn't get to it in such a hang, whoever ends the game). A game that hangs anywhere else gets the full
`stop_timeout`; after that the same proof decides between "the world is saved" and the warning. The launcher ends a server
of a Steam install only in the first case, as before.

## systemd (user units)
Files in `runner/systemd/`:
- `kiln@.service`: `ExecStartPre=%h/.local/bin/kilnctl preflight %i`, `ExecStart=%h/.local/bin/kilnctl run %i`,
  `Type=exec`, `KillSignal=SIGINT`, `KillMode=mixed` (only kilnctl gets SIGINT; whatever is left after it exits is
  SIGKILLed), `TimeoutStopSec=90`, `Restart=on-failure`, `RestartSec=15`, at most 5 starts in 10 minutes, and
  `RestartPreventExitStatus=1 2 3`: exit status 1 (kiln.boot stopped the start, 0x4B01), 2 (the NPC roster cannot be
  held, 0x4B02) and 3 (the mods' NPCs and quests could not be built at all, 0x4B03) mean the mod list cannot run, so
  the unit stays down until it is fixed (`kilnctl run` passes the server's status on; Wine gives the low byte).
  Exit status 75 is `kilnctl run`'s own: an admin tool asked for a restart (Process model, above).
  `SuccessExitStatus=75` makes it a clean exit (no failed state, no `OnFailure=` hooks), and `RestartForceExitStatus=75`
  restarts the server after 15 s anyway. These restarts still count toward the 5 starts in 10 minutes.
- `kiln-backup@.service` + `kiln-backup@.timer`: `kilnctl backup %i` daily (randomised by 30 min, `Persistent=true`).

- `kiln-control@.service`: `kilnctl control serve %i`, the control port (below); `kilnctl control enable` writes and
  starts it.

A release ships the four units next to kilnctl (`runtime/`; on GitHub as `kiln-systemd-units-<version>.tar.gz`):
install those with `install -Dm644 -t ~/.config/systemd/user kiln@.service kiln-backup@.service kiln-backup@.timer`
(and `kiln-control@.service`, or let `kilnctl control enable` write it)
and kilnctl with `install -Dm755 kilnctl ~/.local/bin/kilnctl`; [dedicated-servers.md](dedicated-servers.md) walks server
owners through it. From a checkout (nothing of this is done for you):
```sh
cargo install --path runner/kilnctl --root ~/.local
install -Dm644 -t ~/.config/systemd/user runner/systemd/kiln@.service runner/systemd/kiln-backup@.service runner/systemd/kiln-backup@.timer
systemctl --user daemon-reload
systemctl --user enable --now kiln@myserver                 # start now and at login
systemctl --user enable --now kiln-backup@myserver.timer    # optional daily backup
loginctl enable-linger "$USER"                              # optional: run without a login session, start at boot
journalctl --user -u kiln@myserver -f                       # kilnctl's lines + the game's console output
```
If kilnctl lives elsewhere, change the two paths in the unit (or add a drop-in with an empty `ExecStart=` and new
`ExecStartPre=`/`ExecStart=` lines).

With the unit active, `kilnctl stop`/`update` go through `systemctl --user stop`/`start`, and `kilnctl status` shows
the unit state. `kilnctl start --systemd <name>` starts the unit and waits for the world. Without lingering, user units
stop at logout, and so does a server started detached with `kilnctl start` from a terminal session.

A failing preflight fails the start (`ExecStart` never runs); `Restart=on-failure` retries it every 15 s until the
start limit.

## Control port
(0.2.0-dev.33.3) The control port lets the launcher run this server from another machine: start, stop, restart,
update, mods, settings, backups and logs, plus Kiln.Admin's ops while the game runs. It uses a password and a pinned
certificate, with no SSH. The design is [launcher/control-port.md](launcher/control-port.md); Linux only.

```sh
kilnctl control enable myserver [--port 15637] [--bind 0.0.0.0] [--no-start]
```
- Prints the owner login's password and the certificate pin **once**. Write them down, or change the password from the
  launcher.
- Sets `control_port` in the instance file (default: the instance's `control_port`, else its query port; the game's
  query port is UDP, the control port TCP, so the same number is fine).
- Installs `~/.config/systemd/user/kiln-control@.service` and runs `systemctl --user enable --now
  kiln-control@myserver`.
- The game gets `KILN_CONTROL_PORT` at its next start (`kilnctl stop`/`start`).
- Open the TCP port in the firewall for other machines. Run it again to change the port or the bind (the daemon is
  restarted); the logins stay.

The other subcommands:

| Command | What |
|---|---|
| `kilnctl control serve <name>` | The daemon in the foreground (what the unit runs); `--host docker [--state DIR]` is the Docker image's (`/data`, its manager socket) |
| `kilnctl control disable <name>` | Stops and disables the unit and removes `control_port`; the logins and the TLS key stay. When systemd cannot stop a unit that runs, it fails and keeps `control_port` |
| `kilnctl control password <name>` | A new owner password, printed once. It stops the unit (when it is active, starting, reloading or waiting to restart), writes, and starts it again; every owner session ends |
| `kilnctl control users [<name>] [--state DIR]` | The logins: name, role, last change |
| `kilnctl control tokens [<name>] [--state DIR]` | The script tokens: id, name, role, last use (never the token) |
| `kilnctl control status <name>` | The port and bind, the unit's state, the certificate pin (of the certificate Kiln made; a host's own `KILN_CONTROL_TLS_CERT` has its own), the number of logins and tokens; exit 3 when the unit is not active |

The unit `kiln-control@.service`:
- `ExecStart=%h/.local/bin/kilnctl control serve %i`. `enable` writes the path of the kilnctl that ran it instead; a
  path with spaces or quotes is refused.
- `Restart=always`, `RestartSec=5`, `KillSignal=SIGTERM`, `TimeoutStopSec=20`, `UMask=0077`.
- It is separate from `kiln@<name>`, so the port keeps answering while the game is stopped or updating.

How the daemon runs the server:
- start and stop: `systemctl --user start|stop kiln@<name>` when that unit is loaded, else `kilnctl start|stop`.
- A Stop from the port holds the server: `held.json` in the state folder, until a Start.
- Restart while up: Kiln.Admin's `server_restart` (exit 75; the unit starts it again).
- Update: `kilnctl update`.
- Backups: kilnctl's.
- Mods: the launcher's server mod code on the server folder.

The environment can override the port and the rest (`KILN_CONTROL_PORT`, `KILN_CONTROL_BIND`,
`KILN_CONTROL_PASSWORD`/`_FILE`, `KILN_CONTROL_TLS_CERT`/`_KEY`, `KILN_CONTROL_PROXY_FROM`; set them in a drop-in for
the unit). A value that does not parse stops the daemon at start. A password from the environment is never printed.

## Updates and Kiln
Only a server that was running restarts. A server already stopping under systemd stays stopped, as does any
server updated with `--no-start`. If the backup fails, kilnctl tries to restart a server it took offline.
If SteamCMD fails, kilnctl first checks the original exe hash and the identity, size
and timestamps of the files in the server's top folder. A change, an incomplete check or an unreadable updated
exe leaves the server stopped. Run `kilnctl update <name>` again to validate the installation, then
`kilnctl start <name>` after it succeeds. A failed restart is reported alongside the original error.

`kilnctl update` [caches the exe](sigport.md#exe-cache) of a verified build before SteamCMD runs. For a new
unverified build it tries to port Kiln's symbols (`tools/sigport/port.py`). A verified record requires an
eligible port, unchanged definitions and a green lab gate. Otherwise check the port's `NEXT.txt` and
`symbols.patch`. On restart the default `ask` policy warns and continues with mods. With `verified-only`,
Kiln stays idle on an unverified build. Record a gate baseline once with `kilnctl gate <name> --baseline`.

`NEXT.txt` also lists the port's descriptor reviews (`sig needs review: <symbol>: was [...], is [...]`, from
sigport's report): a described game function whose code reads other argument positions on the new build, or whose
descriptor the core would refuse there. They do not stop a mark, and a review line turns nothing off by itself: only
a descriptor the core refuses on the new build keeps that function's typed hooks and calls off (its `sig/<symbol>`
row) until it is fixed; review the others before relying on them ([sigport.md](sigport.md#descriptors-across-a-port)).

### The registry proof
After the gate, `update` and `port` prove the registry mapping on the new build (`kilnctl regproof` runs it on its own):
the old and new exe's reflection diffed per regmap row, the gear formulas checked against the lab, the lab's round-trip
suites (`registry-roundtrip`, live and boot generations) and values exports (`registry-values`) found by content in the
gate copy's and the instance's `kiln/data/content/registry/proof/`, the values diffed with each base's origin, the ids
checked against the previous build's. The regmap record is verified only when every step ran green; a field the lab gave
no evidence for is `unproven` (kept off, with its reason), one the build changed is `changed`. Missing registry samples
never fail the sigdb build gate or block its build mark. The producer's candidate regmap is deployed only in the gate
copy; the source instance stays unchanged, and an element row stays unproven until its list row is proven. Id tables and values
exports are kept per build in `$KILN_REGMAP_IDS` (default `~/.local/state/kiln/regmap-ids/`), never in the repository
(kilnctl refuses an output or maintainer folder inside a Kiln tree; tables harvested from data folders are kept apart, in
`<side>/harvested/`). The old build is the newest cached exe with a verified regmap record. `--first-build` waives the
previous build where the side has none yet; `--accept <registry.field>` takes a reflection change a human reviewed;
`--mark --replace` replaces a verified record. Formats: [regmap/README.md](../../regmap/README.md).

## Files kilnctl writes
| Path | What |
|---|---|
| `~/.config/kiln/instances/<name>.toml` | `init` |
| `<dir>/` game files, `<dir>/enshrouded_server.json` (only if missing) | `install` |
| `<prefix>/` | `prefix` |
| `<dir>/dinput8.dll`, `<dir>/kiln/` | `deploy` (through `tools/deploy-server.sh`), `deploy --bundle` / `bundle install` (+ `kiln/.install.json`, `kiln/backups/install-<ts>/`, `kiln/chain/`) |
| `<data>/installs/`, `<data>/library/`, `<data>/profiles/`, `<data>/backups/install/` | `bundle`, `client`, `library`, `profile` (`<data>` = `$KILN_DATA_DIR` or `~/.local/share/kiln`) |
| `<client>/kiln/profile.json`, `play-once.ini`, `profile.once.json`, `chain.ini`, `chain/once.ini` | `client activate`, `client play-once` |
| `<data>/cooktools/`, `<game>/kiln/state/cooked.json`, `<game>/kiln/state/cook-receipts/`, prepared assets in the folders the game loads | `cook` and local server starts |
| `<server>/kiln/state/server-cook.json` | Local server cook progress and warnings |
| `<backup_dir>/<name>-savegame-*.tar.gz` | `backup`, `update` (never pruned) |
| `<backup_dir>/<name>-before-mods-off/<UTC stamp>/` (+ `backup.json`, `starts.json`) | `run`, before a start without Kiln's mods (0.2.0-dev.32.9): the savegame folder (`savegame/`) and Kiln's world records (`kiln-worlds/`, `kiln-worldtables/`, `kiln-build-regions/`, `kiln-terrain/`), `backup.json` `withoutMods` `unverified`, `safe-idle` or `vanilla`; 10 kept, among them the first one since the last start with mods (`starts.json` `lastWithMods`), never deleted; a world unchanged since the newest one is not copied again |
| `~/.local/state/kiln/<name>.run.log`, `<name>.sigdb.json` | `start` (detached runner output), `update` |
| `~/.local/state/kiln/control/<name>/`: `auth.json` (0600: logins' verifiers, tokens' hashes), `tls-key.pem` (0600), `tls-cert.pem`, `audit.jsonl`, `uploads/`, `serve.json` (the bind), `held.json` | `control enable`, `control password`, the control port's daemon |
| `~/.config/systemd/user/kiln-control@.service` | `control enable` |
| `~/.local/state/kiln/regproof/<name>/<sha12>-<time>/` | `regproof`, `update`, `port`: the proof's report, `NEXT.txt`, step reports, values changelog, the record candidate (`--out` instead) |
| `~/.local/state/kiln/regmap-ids/<side>/ids-*.json`, `values-*.json`, `harvested/ids-*.json` (`$KILN_REGMAP_IDS`) | `regproof`, `update`, `port`: a verified proof's id table and values export per game build (never overwritten), tables harvested from data folders (game names: outside any repository) |
| `<dir>/kiln/regmap/server/<sha>.json`, `<dir>/kiln/data/content/registry/ids-server-<sha>.json` | `regproof --mark` / `update` (a verified record), the new build's id table when the instance runs it |
| `<dir>/kiln/data/content/registry/rollback.json` | `registry rollback` (removed by `registry rollback --clear`); the plans beside it are kiln.content's (it keeps the ones a start or a pending rollback needs and the newest 10 others, and removes the rest at the end of a successful start: [registries README](modding/registries/README.md#plans-and-rollback)) |

Restore a backup with the server stopped: `tar -xzf <backup> -C <dir>` (replaces `savegame/`).

A restore from the launcher that was cut short (`<dir>/.kiln-restore.json` is still there) is taken back by the next `run`,
`backup` or `update`, which say so (0.2.0-dev.33.31). When the world's save files changed since (the server ran without
kilnctl, or files were changed by hand), or Kiln cannot tell, the world stays as it is, and the line says which
`<backup_dir>/before-restore-<stamp>` holds the one from before the restore.

## Verified
- `cargo test -p kilnctl`: the same 34 tests by name; `--help` of the root and all 16 earlier subcommands
  byte-identical (only `deploy` gained `--bundle`, the root lists the new commands).
- `tools/package/stage.sh` + `kilnctl bundle create` twice: byte-identical zips (365 files). `tools/package/parity.sh`:
  bundle install == deploy-server.sh tree (`diff -r`, 344 files; 348 with `--samples`).
- `kilnctl deploy mylab --bundle <zip>` into a lab: `boot complete`, the build verified, SimStep hooked,
  kiln-admin loaded, the world reached Run.
- `client install/uninstall` on a client copy with EMF's loader as dinput8.dll: chained as `kiln/chain/emf-dinput8.dll`,
  backup + receipt; an upgrade bundle; uninstall left the folder byte-identical to before (outside `kiln/`).

## Verified: a full run
Instance `kilnctl-test` (`~/srv/enshrouded/kilnctl-test`, UDP 25760, GE-Proton11-11, policy `any`), Kiln from
`native/build`:
- `install --reflink-from ~/srv/enshrouded/lab2`: 28 entries reflinked in 0.2 s; SteamCMD validate and
  `Success! App '2278520' fully installed.` in 17 s total (build 26404334).
- `prefix`: 13.5 s (`ntsync: up and running.`). `deploy`: 0.8 s. `preflight`: all ok.
- `start`: world up after 14 s (`Switching state from LoadEcsScene to Run`); `kiln.log` `boot complete`,
  `SimStep hooked`, first server-world step; `status`: UDP 25760 bound, ntsync in use.
- `stop`: `Trigger gameflow shutdown, exit: Ctrl_C`, server gone after 3.8 s, wineserver after 4.0 s, `world0.ksd`
  written; runner exit status 0.
- Transient unit (`systemd-run --user --unit=kiln@kilnctl-test` with the unit's settings): preflight in
  `ExecStartPre`, every Wine process in the unit's cgroup; SIGKILL of the server: exit 1, `auto-restart`, back up
  after 15 s (`NRestarts=1`); `kilnctl stop` used `systemctl --user stop`: SIGINT forwarded once, save written, exit 0,
  unit stopped in 1.3 s. A second unit on the same port failed in `ExecStartPre` (`UDP 25760 is in use`).
- Ctrl-C in a pty (`script`): one `Ctrl_C` in the game log, exit 0. SIGTERM to `kilnctl run`: same.
- `update` while running: stop, backup, validate, sigdb (60/60 symbols, 139/139 constants; OFF: `items.transaction`,
  matching Kiln's own `feature items.transaction unavailable`), start; 34 s.
- `wine = "system"` (wine-11.20 Staging) with its own prefix: up in 15 s, ntsync in use, Kiln boots, clean stop.
- `cargo test`: parsing and config logic (instance files, wine specs, overrides, /proc parsers, server json,
  log watching, timestamps, sigdb report).
