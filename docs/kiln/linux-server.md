# Running an Enshrouded dedicated server on Linux (no Steam client)

The server is a Windows program, so it runs under Wine. Kiln does not need Proton's launcher or the Steam client.

## Choice of Wine
| Runner | What it is | Use |
|---|---|---|
| **GE-Proton's bundled wine** (default) | `GE-Proton*/files/bin/wine`, called directly; no `proton` script, no Steam folder needed | Pinned, self-contained build (wine 11.0 staging in GE-Proton 11-11) with ntsync and fsync; the same Wine on every host |
| distro wine-staging | `/usr/bin/wine` (11.20 on Arch at the time of writing) | Works the same; version moves with the distro. No fsync: slow with players online without `/dev/ntsync` |
| full Proton launcher | `proton run` with `STEAM_COMPAT_*` set | Only for A/B checks; needs the Steam client folder |

A dedicated server renders nothing, so Proton's extras (DXVK, vkd3d, game fixes, Steam runtime) bring nothing.
Measured on the same install and world (probe only, 10 s windows): plain wine step p50 0.73 ms / p99 1.09 ms,
Proton p50 0.74 ms / p99 1.31 ms. Both step the empty server's world at 24.5 Hz, which is the game's own pace without
players; with a player online it aims for 60.

## Install and prefix
```sh
steamcmd +@sSteamCmdForcePlatformType windows +force_install_dir <dir> +login anonymous +app_update 2278520 validate +quit
export WINEPREFIX=<prefix> WINEDEBUG=-all WINEDLLOVERRIDES="mshtml=;dinput8=n,b" WINEFSYNC=1
export PROTON_DISABLE_LSTEAMCLIENT=1   # GE-Proton without Steam on the machine
unset DISPLAY WAYLAND_DISPLAY
wine wineboot -i
wine reg add 'HKCU\Software\Wine\Drivers' /v Graphics /d null /f   # headless: null display driver
```
- `dinput8=n,b` loads Kiln's proxy from the server folder.
- **Do not disable `mscoree`.** Under Wine, the .NET runtime opens assemblies through the loader, which routes .NET
  images via `mscoree`; with `mscoree=` every managed load fails with `0x8007007E` (module not found).
- `mshtml=` stops Wine offering to install Gecko.
- **On a machine without Steam, GE-Proton 11 needs `PROTON_DISABLE_LSTEAMCLIENT=1`.** Otherwise it looks for Steam's Linux
  library (`~/.steam/sdk64/steamclient.so`) and the server ends with `No SteamClient023`. With the variable the server uses
  the `steamclient64.dll` in its own folder, which SteamCMD installs. The Docker image sets it, and so does `kilnctl` since
  0.2.0-dev.33.34 when that library is missing; with an older `kilnctl` put it into the instance's `[env]`.
- **Use GE-Proton 11** (11-11 is the one we test) or a distro's Wine 10 or later. GE-Proton 10 does not start the current
  server: 10-25 and 10-34 end after a few seconds with `Failed to initialize Steamworks system`, with and without Steam's
  Linux library, because their bridge to Steam is older than the Steam version the game asks for.
- Wine 9 gives .NET no way to interrupt a thread that only computes, so one long loop in a mod's task stops the server at
  the next garbage collection; `kiln.log` then says at the start `clr: Wine: this Wine is too old ...`. Since
  0.2.0-dev.33.27 Kiln handles this on newer versions ([a long loop](modding/tasks.md#a-long-loop)).
- Kiln starts .NET without AVX-512 under Wine (since 0.2.0-dev.33.27, whatever `DOTNET_EnableAVX512` says). Wine does not
  carry those registers when a garbage collection stops a thread, and calculations then went on with wrong values. The
  game's own code is not affected.
- Another tool's `dbghelp.dll` in the server folder: since 0.2.0-dev.33.40 Kiln's C# mods should start with it there.
  Before, .NET stopped with `0x8007013d`, because that file lacks functions that Wine takes from it. `kiln.log` and the
  support report name such a file. Not tried with a real tool's file yet.
- **Fast sync, ntsync or fsync.** With players online the game's threads wake each other thousands of times a second. Wine
  hands that to the kernel in one of two ways. Without either the server is slow: 10 to 30 steps a second with one player
  in our tests, instead of up to 60.
  - ntsync: Linux 6.14 or newer, with `/dev/ntsync` open to the server's user. Wine takes it by itself.
  - fsync: Linux 5.16 or newer, a writable `/dev/shm`, and GE-Proton. Wine takes it only when `WINEFSYNC=1` is set, which `kilnctl` and the Docker
    image do since 0.2.0-dev.33.34. Set it yourself when you start Wine by hand, for `wine` and every other program you run
    in the prefix: older GE-Protons refuse to join a running server that has the other setting.

  `kilnctl preflight` and `kilnctl status` say which one is used. A server that starts while something else still runs in
  its prefix takes that program's setting; its log then says what to end.

## Start / stop
- Start: `cd <dir> && wine ./enshrouded_server.exe` (foreground; logs in `<dir>/logs/`). The world reaches
  `LoadEcsScene to Run` in ~15 s on a fresh world.
- Stop: SIGINT to the `enshrouded_server.exe` process, then `wineserver -w`. The server saves and exits in ~12 s.
- The [`kilnctl`](kilnctl.md) runner and its systemd unit (`runner/systemd/kiln@.service`) wrap the same steps.

## Lab base (`~/srv/enshrouded/lab2`)
`tools/lab/lab.sh new` reflinks its game files from `~/srv/enshrouded/lab2`, a vanilla SteamCMD install (anonymous).
A new lab listens on this machine only (`127.0.0.1`): a client on this machine joins it by `127.0.0.1` and the lab's
query port (Join > Dedicated server > Search by IPv4), not by the machine's network address or the server list. For a
client on another machine, make it with `KILN_LAB_IP=0.0.0.0`. `lab.sh new` and `lab.sh status` say the address.
When the game updates, update lab2 so that every new lab gets the new build. `tools/lab-update-base` (in the wave
tools, `/mnt/Dongus/kiln-wave/tools/lab-update-base`) does it all:
```sh
/mnt/Dongus/kiln-wave/tools/lab-update-base --check   # the base's build and Steam's current one (kiln-steam-watch), changes nothing
/mnt/Dongus/kiln-wave/tools/lab-update-base           # keep the old exe, update a reflinked copy, validate, swap it in
```
It keeps the old exe first (the next `sigport port` needs it: `~/.local/state/kiln/exe-cache/<sha>.exe` and its `.kfc`),
updates a reflinked copy of lab2 with SteamCMD (anonymous, the steam watcher's private HOME, under its lock), and only then
swaps it in; the old base stays as `lab2.old-<date>-<build>` (rollback: move it back to `lab2`). It never touches the owner's
Steam install, running labs or any process. [kilnctl's cache cleanup](sigport.md#exe-cache) leaves these pairs and
manual copies alone. It only removes older server copies with a matching receipt of its own. By hand, the same steps:
```sh
sha=$(sha256sum ~/srv/enshrouded/lab2/enshrouded_server.exe | cut -d' ' -f1)
cp -n --reflink=auto ~/srv/enshrouded/lab2/enshrouded_server.exe ~/.local/state/kiln/exe-cache/$sha.exe
cp -n --reflink=auto ~/srv/enshrouded/lab2/enshrouded_server.kfc ~/.local/state/kiln/exe-cache/$sha.kfc
cp -a --reflink=always ~/srv/enshrouded/lab2 ~/srv/enshrouded/lab2.new
steamcmd +@sSteamCmdForcePlatformType windows +force_install_dir ~/srv/enshrouded/lab2.new +login anonymous \
  +app_update 2278520 validate +quit                                  # ends with "Success! App '2278520' fully installed."
mv ~/srv/enshrouded/lab2 ~/srv/enshrouded/lab2.old-$(date +%Y%m%d) && mv ~/srv/enshrouded/lab2.new ~/srv/enshrouded/lab2
```
**When `app_update` fails with `state is 0x6`** (content_log: `Depot 2278521, Manifest ...: 'Access Denied'`): Steam no
longer serves the installed build's depot manifest anonymously, so a delta update from it can't start. Seed the copy with
the current build's app manifest from the steam watcher's install, then validate again:
```sh
cp /mnt/Dongus/kiln-wave/sfi/out/steam/server-<build>/steamapps/appmanifest_2278520.acf ~/srv/enshrouded/lab2.new/steamapps/
steamcmd +@sSteamCmdForcePlatformType windows +force_install_dir ~/srv/enshrouded/lab2.new +login anonymous \
  +app_info_update 1 +app_update 2278520 validate +quit
```
(`tools/lab-update-base` falls back to this on its own; it needs the watcher to have fetched the new build, which it does.)
Then check that Kiln has the new exe's records (`sigdb/builds/server/<sha>.json`; missing ones are a release/port task)
and prove one lab: `lab.sh new`, deploy, `tools/labstart`, and look for `sigdb: N/N symbols` in its kiln.log. (The deploy of a
fresh worktree fetches the private .NET runtime into `.cache/dotnet-win-x64` itself, before it builds: it needs the network
once; `tools/package/fetch-dotnet.sh --check` says whether it is there. `lab.sh new` and `start` name a missing lab base, Wine
prefix or GE-Proton before they make or start anything. The lab's Kiln reports `<current release>.local`, for example
`0.2.0-dev.32.37.local`: [building-on-linux.md](building-on-linux.md#what-version-a-local-build-reports).)
Labs that already exist keep their build (recreate them, `lab.sh rm` + `lab.sh new`, to move them). lab2's `kiln/`,
`dinput8.dll`, `savegame/` and `logs/` are not game files; SteamCMD leaves them alone and `lab.sh new` skips them.

| Date | Build (Steam) | `enshrouded_server.exe` sha256 | Notes |
|---|---|---|---|
| 2026-11-03 | 26404334 (svn 1285601) | `c5c9fe50…` | first install; exe kept in `~/.local/state/kiln/exe-cache/` |
| 2026-11-04 | 26430253 (svn 1287369) | `f0d824be…` | SteamCMD update (only `enshrouded_server.exe` and `enshrouded_server.kfc` changed); keep the old pair for A/B labs (replace both files in a new lab) |
| 2026-12-11 | 27235125 (svn 1321983) | `41bef056…` | SteamCMD validate with the app-manifest seed (the delta from 26430253 was refused: `Access Denied`); old base kept as `lab2.old-20261211`; a Kiln 0.2.0-dev.32.37 lab resolved 1192/1193 symbols (the miss: SET's `set/Hit.health_copy`, [set.md](set.md)) |

lab2 was not updated for 27054986 (Patch #2, 2026-12-01): that build went into a separate lab root,
`~/srv/enshrouded/gu27054986-root`, so lab2 stayed on 26430253 until 2026-12-11.
