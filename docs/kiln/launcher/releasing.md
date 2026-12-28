# Releasing Kiln, and the launcher's self-update

A Kiln release is one folder with everything for players, server owners and mod authors, built from one commit.
The launcher in it comes in two builds from the same source: the direct build (frostdev.io, GitHub Releases) updates
itself from frostdev.io, with GitHub Releases as the backup; the Nexus Mods build has no self-update at all ("The two
builds" below).

## The two builds: direct and Nexus Mods
Nexus Mods does not allow programs that update themselves (or download and replace their own files). The launcher on
the Kiln page there (Enshrouded mod 301) is therefore its own build, made by `release.sh` from the same export, with
the same runtime and notices. It carries its runtime and never downloads one:

| | direct (`linux/`, `windows/`) | Nexus Mods (`nexus/linux/`, `nexus/windows/`) |
|---|---|---|
| Where | frostdev.io, GitHub Releases | Nexus Mods only (`nexus.py`); never GitHub or frostdev.io |
| Cargo feature `self-update` (default) | on | off (`--no-default-features`) |
| `tauri-plugin-updater`, `src/selfupdate/` (crate `kiln-launcher-update`) | linked | not linked |
| Update feeds (frostdev.io, GitHub `updates-dev` / `latest`) | in the binary | not in the binary |
| Kiln's runtime (feature `runtime-fetch`, default; [bundle.md](bundle.md#the-runtime-a-direct-launcher-downloads)) | not in the app: the release's pin is, and that runtime is downloaded when a player installs Kiln | in the app; no pin, no address and no download code |
| Updater key (`plugins.updater` in the config) | `tauri.conf.json` | removed by `tauri.nexus.conf.json` (`"updater": null`) |
| `.sig` files, `latest.json` | yes | none |
| `app_info.distribution`, `--selftest` | `direct` | `nexus` |
| Installing mod updates (crate `kiln-mod-updates`, on with `self-update`; [catalog.md](catalog.md#updating-your-mods)) | Update, Update all, Undo, updates that install themselves, a server's mods | not compiled in: the notice that a mod has an update, and a link to its page |
| `update_*` commands | the self-update | phase `disabled`; `update_install`/`update_restart` reject `unsupported`; no network |
| Game-start count (0.2.0-dev.32.3: one `GET https://frostdev.io/kiln/game-start/<channel>`, agent `kiln-launcher`, per game start; [app.md](app.md), "What the launcher sends") | yes | yes, the same request (nothing in it tells the builds apart; not an update feed: no `/kiln/updates/`, no updater agent) |
| UI | the Update word and notice, Settings > Updates, About's Check now, Deck Settings' Launcher updates | none of it: Settings, About and Deck Settings show one line, "New versions: Nexus Mods", a link to the Kiln page (opened in the browser, nothing fetched) |

- **The switch:** `launcher/src-tauri/Cargo.toml` feature `self-update` (`default`) of the program `kiln-launcher`:
  `src/main.rs` and `src/this_program.rs`, a few lines. With it the program links the crate `kiln-launcher-update`
  (`src/selfupdate/`) and hands it to the launcher's library; `src/distribution.rs` turns that into the distribution
  (`direct` with it, `nexus` without). `tools/launcher/build-linux.sh --nexus` and
  `build-windows.sh --nexus` build without it and without `runtime-fetch` (`tauri build ... -- --no-default-features`) and merge
  `src-tauri/tauri.nexus.conf.json` last; their files go to `$KILN_OUT/bundles/{linux,windows}-nexus/`.
  Plain Cargo builds without `self-update` also remove `plugins.updater` and disable updater artifacts in
  `build.rs`, including any updater config supplied through `TAURI_CONFIG`. Building the Nexus overlay with
  `self-update` enabled is refused. Packaging wrappers clear old bundle output before each build.
- **One library for both.** Cargo builds `kiln-launcher-lib` once. The program supplies its version, channel, beta
  number, commit and capabilities through `src/program.rs`. The direct program links `kiln-launcher-update` for
  `SelfUpdate` and `ModUpdates`, with `kiln-mod-updates` handling installs and Undo. It also links
  `kiln-launcher-runtime` for `PairedRuntime`, with `kiln-runtime-fetch` checking the pin and downloading the bundle.
  The Nexus Mods program links none of these four crates. The shared library can still check for mod updates,
  use a runtime on disk and remove old runtimes.
  `python3 -I tools/launcher/test_one_library.py` compares the library's dependencies and features in both programs
  for Linux and Windows. It also checks which crates only the direct program links.
- **Nothing else updates the launcher:** the only code that downloads or replaces the launcher is `src/selfupdate/`.
  The direct build's runtime download (`kiln_runtime_fetch::runtime_fetch`) fetches the runtime it was built with, never the
  launcher.
  The other network use, the server modpack download (`kiln_manage::modpack::download`, after the player's explicit
  consent), fetches mods, never the launcher. So does the Nexus Mods catalog (`kiln_manage::nexus`, [catalog.md](catalog.md)):
  it downloads only mod files the user picks (Add, Update, a Mod Manager Download link), in both builds, and refuses
  the Kiln page's own files (mod 301). kilnctl and `kiln` (the SDK CLI) have no self-update: nothing in them
  downloads or replaces their own binary, and neither links an HTTP client (kiln-manage without its `http` feature).
  Their only network use is through other programs: kilnctl's `update` runs SteamCMD for the game server, `kiln build`
  runs `dotnet` (NuGet restore).
- **A Nexus user** gets new versions from the Files tab: the AppImage is replaced, the .deb installed, the setup run
  over the old install (the same app id and data folder as the direct build, so either replaces the other). Its
  README (`nexus/README.txt`, in the Nexus zips) says so and lists the files' SHA256.

## Nexus capability and OAuth registration

`KILN_NEXUS_ENABLED` is a compiled backend capability shared by the app, release preflight and public selftest
metadata. Omit it or use `1` to enable Nexus. Use `0` to ship with the entire Nexus system disabled. Every other
value is rejected, including empty strings and `false`. This switch is separate from the direct/Nexus distribution
and its updater policy; other launcher features remain available.

A disabled official build needs no OAuth registration. It hides catalog/navigation/account/settings controls in
both desktop and Deck, refuses all `nexus_*` IPC commands, and stops catalog/API/download/refresh/storage/handler
work before side effects. Direct `nxm://` invocations exit without forwarding, queueing or networking. The base
Tauri packaging configuration has no deep-link plugin or automatic nxm association: ownership is only acquired by
the runtime handler opt-in, which disabled builds refuse. A disabled build still removes Kiln's own leftovers from
0.2.0-dev.19 at every start: the stored personal API key, and the nxm registration (the manager before Kiln gets the
links back; another program's handler is never changed). Your OAuth sign-in is not touched. Details:
[catalog.md](catalog.md), "Leftovers of older builds". `tools/test-nexus-disabled.sh` runs the disabled-build tests
(`release.sh` runs it as a check when `KILN_NEXUS_ENABLED=0`).

For an enabled official build, obtain Nexus approval and set/export `KILN_NEXUS_OAUTH_CLIENT_ID` and
`KILN_NEXUS_OAUTH_REDIRECT_URI` from that registration. The callback must be the exact approved
`http://127.0.0.1:<port>/<path>` URI. No client secret, personal-key fallback or another app's registration is used.
`release.sh` forwards the capability flag and both public registration values to the Linux container and exports
them for host/Windows builds. `launcher/src-tauri/build.rs` shares runtime validation and refuses enabled official
builds without complete valid public registration. Ordinary unconfigured development builds remain supported.

`--selftest` reports `releaseBuild` and `nexusOAuth: {enabled, configured, clientId, redirectUri}` from the compiled
backend. Disabled builds report false/false/null/null and require no provider or token-store access. Release report
checks require the reported capability to match `KILN_NEXUS_ENABLED` and, for enabled variants, the exact public
client ID and redirect URI supplied for the release. Keep those expected environment values set when running
standalone AppImage, Windows or clean-Linux startup checks. A configured
selftest cannot establish Nexus approval: approval, confirmed scopes/API compatibility, and real consent/API/
refresh/sign-out/keyring evidence on Windows and Linux/Deck are release gates only when Nexus is enabled. Shipping
the disabled variant is authorized while that approval is pending.

## Versions
`VERSION` holds the version being worked on, for example `0.2.0-dev`. Releases take their version from it:

| Release | Version | Made with |
|---|---|---|
| dev | `X.Y.Z-dev.N`, N = a build number that only grows | `tools/release/version.sh dev [N]` (default N: the commit count of HEAD) |
| stable | `X.Y.Z` | `tools/release/version.sh stable` |

Semver orders them as numbers: `0.2.0-dev.9 < 0.2.0-dev.10 < 0.2.0 < 0.2.1-dev.11`. Build metadata (`+...`) is never
part of a release version (the updater ignores it). After a stable release, raise `VERSION` (for example to
`0.2.1-dev`), or the next dev builds sort below the release. A plain build (`tools/launcher/build-*.sh` without
`--version`) is `VERSION` itself, which is older than every dev release of that version.

The runtime keeps its own version, `<version>+<yyyymmdd>.<commit>` (bundle.md). In a release folder its zip is named
after the release: `runtime/kiln-runtime-<release version>.zip`.

The runtime's `<version>` is `VERSION` only when `VERSION` is a release's own: a release build exports it as the release
version (`release.sh` writes it into the export before anything is built), and that is what every part stamps. A local
build of a committed tree, whose `VERSION` is the working version (`0.2.0-dev`, below every release), stamps **the current
release plus `.local`** (`0.2.0-dev.32.37.local`; `tools/release/version.sh build`), so a mod's `"kiln":
">=0.2.0-dev.32.36"` accepts it (docs/kiln/building-on-linux.md, "What version a local build reports"). "Current" is the
`**Current:** Kiln X, ...` line of `agent/skills/kiln-modding/references/versions.md`. It names the release the tree's
code is for, so **move it to the next release when that release's cycle starts**: the commit that raises the mod API for it
(`tools/release/api-gate.sh bump-api`, then the versions row it asks for) sets it, as 0.2.0-dev.32.37's did, and the
release's docs commit sets it at the latest. Until it moves, local builds keep naming the release before (32.36.local
satisfies a `>=0.2.0-dev.32.37` floor no more than 32.36 does). When the line names a stable release (`Kiln 1.0.0`) and
`VERSION` is still `1.0.0-dev`, a local build is the next patch's working version, `1.0.1-dev`: the same as after `VERSION`
is raised. Keep the line's form, `**Current:** Kiln <X.Y.Z-dev.N>` or `<X.Y.Z>`
at the start of a line followed by a comma or a space: a line that is missing or not a release of `VERSION`'s
X.Y.Z leaves local builds at `VERSION` itself (`0.2.0-dev`, never a broken string) and every build says so in a warning
(`version.sh build` and CMake on stderr, cargo, MSBuild); `tools/release/test_version.py` and Kiln.Host.Tests'
`LocalBuildVersionTests` fail on such a tree. A release build never reads the line: its `VERSION` is the release's own.
The launcher's own self-update version is not affected.

### Test builds (the beta channel, 0.2.0-dev.29 on)
A test build of the next release must sort **below** that release and **above** the one before it, so that a tester is
offered the final build when it is out. Semver cannot say that with a pre-release suffix: `0.2.0-dev.29-beta.1` and
`0.2.0-dev.29.beta.1` both sort above `0.2.0-dev.29` (an identifier more, or `29-beta` as text against `29`), and
`0.2.0-dev.29-beta.1` even sorts above `0.2.0-dev.30` (a text identifier outranks a number). So a test build keeps the
version of the release it leads to and carries its **beta number** outside the precedence:

| What | A test build (beta 3 of 0.2.0-dev.29) | The final build |
|---|---|---|
| The launcher's version (Tauri, the bundles, `VERSION` in the export, the runtime's `0.2.0-dev.29+<date>.<commit>`) | `0.2.0-dev.29` | `0.2.0-dev.29` |
| Baked in at build time (`KILN_LAUNCHER_CHANNEL`, `KILN_LAUNCHER_BETA`; `build.rs`) | channel `beta`, beta `3` | none (the channel follows the version: dev) |
| The build's id: the manifest's `version`, the version its updater signature is made for | `0.2.0-dev.29+beta.3` | `0.2.0-dev.29` |
| The manifest's `kiln` object | `"channel": "beta", "beta": 3` | `"channel": "dev"` |
| Name of the folder, the files, the tag, the download path | `0.2.0-dev.29-beta.3` (`kiln-0.2.0-dev.29-beta.3/`, `v0.2.0-dev.29-beta.3`) | `0.2.0-dev.29` |

The beta number sits in the id as build metadata (`+beta.3`): semver's precedence ignores it, so the updater's order
is ours (`selfupdate/feed.rs`, `Build`): **newer version; or the same version with a higher beta number; or the same
version as a final build** (a final build is above all its test builds). Any other build metadata still never decides.
The updater's signature check (`requireSignedVersion`) compares the whole id, build metadata included (semver equality),
so a test build's file can never be offered as another test build or as the final, nor the other way round. Tauri's
bundler accepts only a numeric build number in the app version (the NSIS installer's file version), which is why the
launcher itself keeps the plain version and the beta number is baked in. `Channel::of_build` of a test build is beta
(baked in), never guessed from the version.

| Running | Channel | Offered |
|---|---|---|
| release 0.2.0-dev.28 | Release (dev) | 0.2.0-dev.29 when it is out; never a test build |
| release 0.2.0-dev.28 | Beta | beta 1 of 0.2.0-dev.29 (newer version) |
| beta 1 of 0.2.0-dev.29 | Beta | beta 2 (same version, higher beta number) |
| beta 2 of 0.2.0-dev.29 | Beta or Release | the final 0.2.0-dev.29 (same version, final) |
| the final 0.2.0-dev.29 | Beta | beta 1 of 0.2.0-dev.30; never a late beta of 0.2.0-dev.29 |
| beta 2 of 0.2.0-dev.29 | Release, with "Switch back to the release" | 0.2.0-dev.28 (lower: only as the switch the player started) |

## The self-update
Direct builds only (the Nexus Mods build has none, above).
- **Sources, in order:** frostdev.io, then GitHub Releases.

  | Channel | In the UI | frostdev.io | GitHub |
  |---|---|---|---|
  | stable | "Stable (none yet)", only where chosen | `https://frostdev.io/kiln/updates/stable/latest.json` | `https://github.com/Kiln-Team/kiln/releases/latest/download/latest.json` |
  | dev | "Release" | `https://frostdev.io/kiln/updates/dev/latest.json` | `https://github.com/Kiln-Team/kiln/releases/download/updates-dev/latest.json` |
  | beta (0.2.0-dev.29) | "Beta (test builds)" | `https://frostdev.io/kiln/updates/beta/latest.json` | `https://github.com/Kiln-Team/kiln/releases/download/updates-beta/latest.json` |

  GitHub's "latest" release skips pre-releases, so the dev channel has a fixed pre-release, `updates-dev`, whose
  `latest.json` each dev release replaces; the beta channel has its own, `updates-beta`. Files:
  `https://frostdev.io/kiln/downloads/<name>/<path in the release folder>` and the GitHub release `v<name>` (`<name>`:
  the version, or for a test build `X.Y.Z-dev.N-beta.B`, "Test builds" below).
  Every public release up to now is a dev build (`X.Y.Z-dev.N`): dev is the release line players have, so the UI calls
  it "Release" until a stable release exists (`STABLE_RELEASED` in `launcher/src/api/channel.ts`; flip it with the first
  stable release, then stable is "Release" and dev "Dev builds"). The stored values (`updateChannel` in settings.json)
  stay `stable`, `dev` and `beta`; a launcher before dev.29 reads `beta` as no choice and follows its own channel.
- **The stored "Release" at the first stable release:** a 33.x launcher stores its "Release" choice as `"dev"`. The first
  launcher built with `STABLE_RELEASED = true` reads a stored `"dev"` from before it as `"stable"`, once
  (`launcher/src-tauri/src/channel_move.rs`: it rewrites `updateChannel` before the window can read it, and sets
  `releaseChannelMoved` in settings.json). Every later choice is kept, "Dev builds" too; `"stable"`, `"beta"` and no
  choice are as before. `launcher.log` says so once. The backend reads `STABLE_RELEASED` from the same line of
  `channel.ts` at build time (`build.rs`), so one edit flips both. A 33.x launcher a player goes back to reads
  `"stable"` as its stable line, which has the 1.0 releases; if it saves settings, `releaseChannelMoved` is dropped, and
  the next 1.0 start reads a `"dev"` as Release again.
- **Fallback:** each source is tried with its own updater (`launcher/src-tauri/src/selfupdate/`). A check takes the
  first source that answers. A download falls back to GitHub when anything fails on frostdev.io: no manifest
  (network, 404, invalid JSON), the download, the signature, or the sha256 the manifest lists. `launcher.log` says
  which source failed and why; the launcher itself shows only "Update failed" when no source worked.
- **Signatures:** Tauri's updater (minisign, Ed25519). Every file is checked against the public key built into the
  launcher (`plugins.updater.pubkey` in `tauri.conf.json`), and with `requireSignedVersion` the version in the
  signature must equal the version the manifest announces, so an old signed file cannot be offered under a new
  number. A file that fails is never installed, whichever source served it.
- **Channels:** Settings > Updates > Channel (Release, Beta (test builds)). Without a choice, a build follows its own
  channel: a dev build follows dev, a stable build stable, a test build beta (baked in). Stable never offers a
  pre-release; dev offers both, whichever is newer, and never a test build; beta offers test builds and releases, by
  the order of "Test builds" above. An update is never a downgrade.
- **Switching (0.2.0-dev.29):** choosing Beta on a release build, or Release on a test build, opens a dialog that says
  what happens (worlds played with a test build may not load the same way on the release; servers and players must run
  the same build) and switches now: `update_switch` saves nothing itself (the UI saved `updateChannel` first), downloads
  the channel's newest build from the same sources in the same order, with the same signature, signed-version, sha256
  and size checks, puts it in place and offers Restart now. To the beta it takes only a newer build; back to the release
  line any other build, **also an older one**: the only way the launcher ever goes down, and only as the switch the
  player started (never a background check, never Update), never to a build other than the one the channel's manifest
  names (`feed::switch_accepts`). The Beta mark in the header (and under the logo on the Deck) names the test build and
  is one click back. A .deb, .rpm or development build gets the download page; the Nexus Mods build shows only where
  test builds are (the download page, a launcher that updates itself) and calls no update command.
- **Checks:** 8 s after the start and every 6 hours while the launcher runs (Settings > Updates > "Check
  automatically", on by default), and Check now in Settings and About. A check is one GET of a small JSON file: no
  ids, no version in the URL, no cookies, nothing else (the request carries the HTTP library's User-Agent). The
  frostdev.io locations keep no access log.
- **Installs:** the AppImage (Linux) is replaced in place, and the new version starts on Restart now. The NSIS install
  (Windows) runs the verified installer on Restart now (passive mode: it shows progress, closes the launcher and opens
  the new one). A .deb or .rpm install, a development build or an unpacked AppImage can't replace itself: the notice
  links to the download page instead. An AppImage in a folder the user can't write to counts as unpacked.
- **Windows temp folder:** the updater writes the installer to `%TEMP%\Kiln Launcher-<version>-updater-<random>\` and
  exits while it runs, so the folder stays. The next start removes folders with exactly that name shape, 20 s after
  the start and only when no update of its own is downloading or waiting; a folder still in use stays for the start
  after (`selfupdate/cleanup.rs`).
- The header shows **Update**, **Updating**, **Restart** or **Updated**. The offer has Skip and Update
  (Download for an install that cannot update itself). A progress bar tracks the download.
  When the update is ready, the update bar shows the five-second restart countdown or explains why the launcher is
  waiting. Select **Restart** in the header for details. The details open automatically only when the bar is hidden.
  **Later** on the bar or closing the details stops the countdown. If the game is running or Pack Studio or an editor
  has unsaved work, the launcher waits for the player to restart it (`shell/updateApply.ts`, `shell/unsaved.ts`). A start of the game under
  way (Play pressed, the warning before Play, Steam asked and no game yet) and a running task are waited for, then the
  countdown starts. Restart is held while the game starts, and `update_restart` refuses then too (a start this launcher
  tracks that has no game process yet), also for a channel switch's Restart now and the Deck's. A running game does not
  hold a manual Restart: the next launcher's own install waits for the game to close. A channel switch keeps its own
  dialog and its Restart now.
- **After an update:** `<data>/update.json` remembers it, and the next start shows "Updated to <version>". The
  launcher brings a runtime (a direct build downloads it first, also while the game runs): when it is newer than the
  game's, it goes into the game by itself while the game is closed
  (0.2.0-dev.30.5; the ordinary install with its backup and refusals, the parts the game has, a toast "Kiln <x>
  installed. It came with the launcher update to <version>."), once per update and game, and the notice goes. Only the
  shipped runtime (`update_status` `shippedRuntime`) goes in by itself; any other offer (a newer bundle in the Library)
  stays Update game. While the game runs the notice
  shows "Update game" held with "Close the game first" and says the runtime goes in when the game closes, which it then
  does. A failed install keeps "Update game" (one automatic try per start). Updating the launcher while the game runs is
  fine. The backend answers the window's first `update_status` only once the self-update read update.json (it waits up
  to 10 s, once: when the start-up steps never run, later statuses answer at once), and the shipped runtime's import at
  the start sends fresh game statuses and the update status, so the notice and its runtime are
  there from the start (a player on 0.2.0-dev.30.3 got a notice without Update game until a poll his unfocused window
  never sent).
  Play says it too (0.2.0-dev.31.12, after HTR's feedback on 31.9: a launcher update whose Kiln had not gone into the
  game showed only a small orange "update ready" by the Kiln fact): while the game's Kiln is older than the launcher's
  (`InstallState.upgradeAvailable`), a banner says "This game has Kiln <x>; this launcher has Kiln <y>." with Update
  game, the notice's own install (`updateGame` in `shell/runtimeChange.ts`; a click counts as the update's one try by
  itself, and a failed install of that Kiln in the session counts too, also one clicked before the update status
  answered). It holds Update game with "Close the game first." while the game runs (and while it starts, Steam updates
  it or another runtime change runs), says a failed install's reason with Send to support (one strip, not two), and
  goes once the Kiln is in (by itself or by the click). Right after an install the cached status offers nothing until
  the backend's next status says what is on offer: the newest bundle in the Library made the banner offer a test
  build's Kiln to a release build for a moment. The Nexus build shows it as well: it ships
  the runtime, only the self-update is gone, so the banner is how its players hear that the game's Kiln is behind.
- **The game's Kiln after a switch back (0.2.0-dev.29):** a newer Kiln in the game than the launcher's own is left as it
  is and offers nothing (as before), with one exception: a test build of the launcher writes `kiln-launcher <version>
  beta <n>` as the receipt's installer, and when such a game meets a launcher that is no test build and ships an older
  Kiln, `InstallState.switchBack` names both (`kiln_manage::install::switch_back`). The Play page says "This game has
  Kiln <x> from a test build; Play puts this launcher's Kiln <y> in first", "Updated to" offers Update game, and the
  next Play (not a vanilla start) installs it first through the ordinary install: the same receipt and backups, the same
  refusals (the game running, Steam updating, a folder that is not Kiln's). When that fails, the start goes on with the
  Kiln the game has and says why. A launcher that has to download that Kiln first shows it as the game's runtime change,
  and its Cancel starts the game with the Kiln it has. A test build itself keeps whatever the game has and offers its own newer Kiln as an
  update. A release launcher offers only its shipped runtime as an ordinary update, even when a newer test runtime is cached. Other cached bundles remain selectable on Runtime. An unbundled release offers no automatic runtime update. The first switch back of all goes to 0.2.0-dev.28, which has none of this: its Play keeps the beta's Kiln in
  the game until the player installs dev.28's on Runtime (a dev.28 launcher with a dev.29 Kiln in the game is the case
  testers should report on).

### Going back from the beta (0.2.0-dev.29)
What a test build writes that a release build reads, and what the release does with it. "dev.28" is the release a
first tester goes back to; the same rules hold for any release from dev.29 on, which also knows test builds. The copy
(`<data>/snapshots/before-beta/`, `launcher/src-tauri/src/snapshot.rs`) is taken at the first start of a test build
after a release build, before settings, profiles, kept-version recovery, updater state or background watchers may write. Capture, startup recovery and restore hold the data-folder lock exclusively. Close another launcher using that folder before continuing. Restore keeps the lock through restart handoff or blocked recovery, and returns to shared access if the operation returns to the original session. Ordinary starts of the same build still share the folder when no startup work is needed. Every copied file is flushed before the staged folder is published; the build marker is written last. A failed copy or marker holds the launcher behind a blocking notice listing the reason and omitted files. The player may quit, or explicitly continue without a restore copy; that decision and its reasons are recorded in the marker and shown by the switch dialog. A completed copy survives a failed marker write and is reused, never replaced with beta-modified files. A switch back offers to put a whole copy back ("Put back my profiles
and settings from before the beta"), at Restart now, before the release starts. No file a test build of dev.29 writes
has a new format number, and no file the release reads became strict (checked against `2301cc5f`, the dev.28 release:
`git diff 2301cc5f -- crates/kiln-manage/src launcher/src-tauri/src` adds `deny_unknown_fields` only to files that are
new in dev.29), so the release reads all of it; the copy is there for what the player changed in the beta (and for later
test builds that do change a format).

From dev.29 onward, Clean up and ordinary removal count saved pre-beta profiles as package users, named `<profile> (before beta)`, until that snapshot is replaced. Restore checks every saved profile's Library references before replacing any files, including on interrupted-restore recovery. Missing packages must be reimported first. Dev.28 cannot protect these saved references during cleanup. Keep those packages if you use that legacy launcher before returning to the beta.

| File | Written by | What the release (dev.28) does with what the test build wrote | In the copy |
|---|---|---|---|
| `<data>/settings.json` | launcher | reads it: unknown keys are ignored (`keepVersions`), `updateChannel: "beta"` reads as no choice (it follows its own channel, dev); its next save drops `keepVersions` (a test build then uses the default, 1) | yes |
| `<data>/update.json` | self-update | reads it (format 1): `updated` names the switch (`from` a build id with `+beta.<n>`), so its start says "Updated to <version>" | no (the switch writes it for the release) |
| `<data>/profiles/<pid>/meta.json` | profiles | reads it: format 1, the same struct since dev.28 (a test build writes it durably, same shape); a mod version taken in the beta is an ordinary Library version | yes |
| `<data>/profiles/<pid>/config/`, `data/` | the mods (their settings) | the mods' own files; left as they are | no |
| Library entries `library/<kind>/<id>/<version>+<hash8>/` and their records | library | reads them (unchanged format); a version kept for a roll back is one more version there, and its Clean up may remove it (a test build then forgets it) | no (mods stay) |
| `library/kiln-kept.json`, `library/kiln-kept/` | kept versions (new in dev.29) | does not read them; back on a test build, a kept entry that is gone is forgotten, a half-done change is finished or undone (`kept::recover`) | no. The live journal and its settings folders stay together. Old copies and restore stages also skip this journal |
| `<data>/installs/*.json`, `<data>/runtime/*.zip` | games, shipped runtimes | read as before; both launchers' runtimes stay in the list | no |
| `<data>/state/launcher-build.json`, `<data>/snapshots/before-beta/` | dev.29 (new) | does not read them | (the copy itself) |
| `<game>/kiln/.install.json` (receipt) | install | reads it (format 1); its installer says `kiln-launcher <v> beta <n>` | no: Play installs the release's Kiln (dev.29 on; dev.28: Runtime) |
| `<game>/kiln/profile.json`, `chain.ini` | activation | written again for the active profile at every Play, by whichever launcher plays | no |
| `<game>/kiln/state/placement-journal.json` | placement (new in dev.29) | does not read it; back on a test build, recovery moves or deletes nothing a journal names without proving it | no |
| `<game>/kiln/kiln.json` | Kiln settings | the runtime in the game reads it; the launcher edits keys by path and keeps the others (not checked by a test here) | no |
| `<game>/kiln/config/compat-rules.json` (rules the player wrote) | the player | a `before` rule (new in dev.29) is reported as an error and skipped; the rules Kiln ships come with its runtime | no |
| World saves and Kiln's data beside them | the game, mods | the game's: a world played with a test build may not load the same way on the release (the dialogs say so); the Saves page keeps backups | no |

Tests: `launcher/src-tauri/src/snapshot/tests.rs` (`cargo test -p kiln-launcher-lib snapshot`): a data folder in dev.28's
formats, a test build's own writes (settings, a profile save, a new profile, kept versions, a mod), dev.28's settings
reader and channel rule on the result, a second test build keeping the first copy, the restore byte for byte with
what the beta added left in place, a new copy after a switch back, no copy for a release build or an empty folder,
and a changed `snapshot.json` with textual traversal paths. Restore also rejects existing symlinks below the data root; concurrent path swaps are not covered by that test. Interrupted restores keep a flushed staging set and journal under `snapshots/restore-beta/`; a launcher from dev.29 onward completes the entire restore before writers start. Dev.28 ignores this inert directory: if it is launched manually after an interruption it may see a mixture of old and restored files. Quit it and start the beta again to finish recovery before editing profiles or settings.

### Manifest (`latest.json`)
Tauri's static format, plus fields the updater ignores:
```json
{
  "version": "0.2.0-dev.42",
  "notes": "the first lines of RELEASE-NOTES.md",
  "pub_date": "2026-11-06T12:00:00Z",
  "platforms": {
    "linux-x86_64-appimage": { "url": "…/linux/kiln-launcher_0.2.0-dev.42_amd64.AppImage", "signature": "<.sig>", "sha256": "…", "size": 183500800 },
    "linux-x86_64": { "same as linux-x86_64-appimage" },
    "windows-x86_64-nsis": { "url": "…/windows/kiln-launcher_0.2.0-dev.42_x64-setup.exe", "signature": "…", "sha256": "…", "size": 98566144 },
    "windows-x86_64": { "same as windows-x86_64-nsis" }
  },
  "kiln": { "format": 1, "channel": "dev", "page": "https://frostdev.io/kiln", "runtime": "0.2.0-dev+20261106.0f1ffa6" }
}
```
A test build's manifest (`updates/frostdev.io/beta/latest.json`, `updates/github/latest.json`) has the build id as its
`version` (`0.2.0-dev.29+beta.3`, the version its files are signed for), files named after `0.2.0-dev.29-beta.3`, and
`"kiln": { "format": 1, "channel": "beta", "beta": 3, ... }` (`launcher/src-tauri/src/selfupdate/testdata/beta/latest.json`).
`tools/release/lib/release.py manifest` writes it; `launcher/src-tauri/src/selfupdate/testdata/latest.json` is the
example the tests read.

## Keys
- **Updater key** (minisign): `~/.config/kiln-release/updater.key`, its password in `updater.key.password` (both
  `chmod 600`, never in a repository, never printed). The public key is `updater.key.pub` and is in
  `tauri.conf.json`. **Back the folder up** (a password manager or an offline copy): without the private key, no
  installed launcher can be updated again; they would need a manual download of a launcher with a new key.
- **Authenticode (optional):** Windows files are signed when `~/.config/kiln-release/authenticode.env` exists (Azure
  Artifact Signing, formerly Trusted Signing, through jsign). Keys:

  | Key | What |
  |---|---|
  | `AZURE_SIGNING_ENDPOINT` | the account's region endpoint, e.g. `https://weu.codesigning.azure.net` |
  | `AZURE_SIGNING_ACCOUNT` | the Artifact Signing account name |
  | `AZURE_SIGNING_PROFILE` | the certificate profile name |
  | `AZURE_TENANT_ID`, `AZURE_CLIENT_ID`, `AZURE_CLIENT_SECRET` | an Entra app registration with the "Artifact Signing Certificate Profile Signer" role on the profile |
  | `JSIGN` | optional: the path to `jsign.jar` (run with java) when there is no `jsign` command |

  It needs jsign (and osslsigncode for the check). Timestamps come from `http://timestamp.acs.microsoft.com`. Signed:
  the launcher exe (before NSIS packs it, through `bundle.windows.signCommand`), the NSIS uninstaller and setup,
  `kilnctl.exe`, `kiln.exe`, and the runtime's own PE files (`dinput8.dll`, `kiln-core.dll`, services, plugins, Kiln's
  assemblies, the sample and admin mods); never the bundled .NET runtime. Signing happens before the updater
  signatures and SHA256SUMS. Without the file the build prints "Windows files unsigned", and README.txt explains the
  SmartScreen warning.

  Tauri also has Python's programs and DLLs and NSIS's plugins signed, one by one and again for each setup: 32 of the 41
  single calls of 0.2.0-dev.33.33. They stay the same bytes until their version changes, so each is signed once and kept in
  `~/.cache/kiln-release/signed/<of the account and profile>/` under its SHA-256 before and after
  (`lib/signed-once.sh`): release.sh has the missing ones signed in one call, and Tauri's calls find them there. Before each
  use the kept file has to have its SHA-256, a signature that verifies, a timestamp (the account's certificates last three
  days, the timestamp keeps the signature good after that) and the signer of the account's last signature; else it goes and
  the file is signed again. The folder can be deleted at any time: do so when signatures of the account were revoked, since
  osslsigncode does not ask for revocations. Kiln's own files are signed every time. `KILN_SIGN_ONCE=0`: every file for
  every setup, as before. Test: `python3 -I tools/release/test_signed_once.py`.

## The release folder
`tools/release/release.sh VERSION` exports the commit with `git archive` (uncommitted work never gets in), builds
everything (`KILN_RELEASE_NICE=1`: at the lowest priority), signs, writes the manifests and checks the result:
```
kiln-<version>/
  README.txt  RELEASE-NOTES.md  SHA256SUMS  LICENSE  CREDITS.md  THIRD-PARTY-NOTICES.txt
  linux/     kiln-launcher_<v>_amd64.AppImage (+ .sig), kiln-launcher_<v>_amd64.deb, kiln-launcher-<v>.x86_64.rpm
  windows/   kiln-launcher_<v>_x64-setup.exe (+ .sig)
  runtime/   kiln-runtime-<v>.zip, kiln-runtime-<v>.tar.zst (the same runtime, as the direct launchers download it),
             kilnctl, kilnctl.exe, INSTALL-RUNTIME.txt, kiln-server-<v>.zip (the server pack),
             kiln@.service, kiln-backup@.service, kiln-backup@.timer (kilnctl's systemd units, from runner/systemd/)
  sdk/       Kiln.Api, Kiln.Sdk, Kiln.Templates .<v>.nupkg (the release's version: NuGet never re-fetches a version), kiln, kiln.exe, kiln-vscode-<x>.vsix
  samples/   <mod>-<version>.zip for each sample that builds
  updates/   frostdev.io/<channel>/latest.json, github/latest.json
  source/    kiln-<v>-src.tar.gz
  nexus/     the Nexus Mods build (no self-update; only nexus.py uploads it): README.txt,
             linux/kiln-launcher_<v>_amd64.AppImage, linux/kiln-launcher_<v>_amd64.deb, windows/kiln-launcher_<v>_x64-setup.exe
```
**The runtime's files and where the launchers look for them.** The direct launchers hold the addresses of this release's
runtime zip and `.tar.zst`, made from the release's name ([bundle.md](bundle.md#the-runtime-a-direct-launcher-downloads)). Both files
must be at both addresses before such a launcher is offered, and must stay there, unchanged, as long as anyone uses that
launcher:
- `https://frostdev.io/kiln/downloads/<name>/runtime/`: publish.sh puts the folder there under the release's name
  (`kiln-<name>`, a test build's with `-beta.<n>`);
- `https://github.com/Kiln-Team/kiln/releases/download/v<name>/`: github-draft.sh puts both on the draft of the tag
  `v<name>`. A draft's files cannot be downloaded: this address works once publish.sh has published the release.

publish.sh sees to the order. It stops before it uploads anything when the draft does not hold both files whole (size, and the
SHA-256 GitHub makes). Then: the upload to frostdev.io; both files must answer there with their whole size; the draft is
published; both must answer on GitHub too (it asks for up to a minute, GitHub may need a moment); and only then the manifests
move, on frostdev.io and on GitHub. Wherever it stops before that, no launcher was offered (a stable release is the exception
GitHub makes: its "latest" manifest is there the moment the release is published, with both files in that same release and
already checked on frostdev.io).

**After a stop, run the same command again.** A release that is published already is taken as it is, and each channel moves to
it unless one of its two manifests names a newer build by now: that channel stays, and the run says so. When a manifest cannot
be read, nothing is changed. When github-draft.sh stopped during its upload, it says how to delete that draft; then run it again.

The file names carry the Kiln version without `-beta.<n>`.

The runtime has no XML docs (`<assembly>.xml`): editors read them, and mod authors get them with the SDK. The managed PDBs
stay in, for the line numbers of crash reports.

The server pack (`tools/release/lib/serverpack.py build`, [../dedicated-servers.md](../dedicated-servers.md)) is the
runtime zip's server components as a flat zip with `KILN-SERVER-README.txt` (template
`tools/release/templates/KILN-SERVER-README.txt`) at its root: unzipped into a server folder, it is a working install,
for rented hosts with only FTP or a file manager. Its components are the ones `kilnctl deploy --bundle` installs: those
of `kiln-runtime.json` with `server` in `sides` and `default: true` (also the default when omitted), plus what they
require (0.2.0-dev.17: core, sigdb-server, admin; a runtime that adds default server components, such as eml or
shroudforge, puts them in too).
Every file keeps its manifest path and is checked against the manifest's size and sha256; `kiln-runtime.json` stays
out. Unsafe Windows names, case collisions, file/directory conflicts and special entries are refused. Input ZIPs
are limited to 512 MiB compressed, 16 MiB of central-directory metadata, 10,000 entries, a 4 MiB manifest,
256 MiB per file and 1 GiB expanded in total; ZIP64, encryption and compression other than stored/deflate are refused.
Paths may have at most 32 parts, each at most 255 UTF-16 code units.
Deterministic like the runtime zip: sorted entries, one time from `SOURCE_DATE_EPOCH`, deflate 6, mode 0644. On
dev.17: 380 files, 117 MB unpacked, 50 MB zipped; unzipped, it equals `kilnctl bundle install`'s tree file for file
(only the receipt and the empty standard folders, which Kiln makes at boot, differ).
SHA256SUMS lists every file, nexus/ included; README.txt's file list leaves nexus/ out (it describes what GitHub and
frostdev.io get). The Nexus build is never signed for the updater and has no manifest.

**The setups store the runtime.** The Kiln runtime in a Windows setup is a zip already. The setup keeps it as it is and
compresses the other files (LZMA, file by file) instead of running LZMA over everything: packing took 64 s instead of
162 s for 0.2.0-dev.33.32, and the setup grew by 2.4 %. Tauri has no setting for this;
`tools/launcher/nsis-store-runtime/makensis` changes the script Tauri wrote and stops when a new Tauri writes it another
way. `KILN_SETUP_STORE_RUNTIME=0`: as before. Test: `python3 -I tools/release/test_setup_store.py`.

THIRD-PARTY-NOTICES.txt comes from the build: the Rust crates of the launcher, kilnctl and kiln (cargo metadata, both
platforms), the npm production dependencies of the launcher and the VS Code extension, the NuGet packages of the
shipped projects, `native/third_party`, the fonts, `licenses/`, the .NET runtime's notices, and the system libraries
inside the AppImage (owners and licences from the system's package manager). The host generates the base notices;
the container appends only its AppImage library notices, preserving the host's NuGet licences. The AppImage and
later launcher builds include the appended notices; the initial deb/rpm and runtime zip have the base notices
(`kiln/THIRD-PARTY-NOTICES.txt` in the runtime). For the AppImage with the complete notices the direct Linux launcher is
packed again, not compiled again: the notices are a file beside the program (`tools/launcher/build-linux.sh
--bundle-only`; `KILN_LAUNCHER_COMPILE_ONCE=0` compiles it a second time, as before, and so does a run that has no program
it can pack; `build-windows.sh` has the same option; test:
`python3 -I tools/release/test_launcher_once.py`).

The checks (all run; the script fails at the end if one failed): SHA256SUMS; the updater signatures against the
launcher's built-in key and version; the AppImage's `--selftest` on a private X display; the NSIS setup installed
silently under Wine into a scratch prefix, then `--selftest` (both also for the Nexus build, in its own folders and
prefix; each report must name its distribution, `direct` or `nexus`); `release.py updater --absent` on the Nexus
build: its AppImage (unpacked), its deb, the exe inside its setup (7z) and the exe the setup installed under Wine
hold none of the update feeds, the updater key (base64 and decoded), the marks of installing mod updates, or updater
plugin signatures (in every native binary, including renamed files), and nexus/ holds no `.sig`. The marks
(`release.py` `MOD_UPDATES`) are a file, a key or a command for each part of the feature, none of them a text a player
reads. The scan reads the runtime the package carries too, so a mark has to be a name nothing else in Kiln has. Every
launcher executable must contain the compiled distribution marker `KILN-LAUNCHER-DISTRIBUTION:nexus:self-update=0`; the direct build's marker is rejected even
when no feed string survived optimization. The same scan looks for the runtime: the Nexus build must hold this release's
runtime zip, the marker `KILN-LAUNCHER-RUNTIME:carried`, no pin and no runtime address; each direct launcher must hold
`KILN-LAUNCHER-RUNTIME:fetch`, exactly this release's pin, and no runtime. Uninspectable archives, excessive nesting and external symlinks fail
the check. `release.py updater --present` requires the direct marker, all feeds, the public key and every mark of
installing mod updates in each launcher executable; plugin panic-path strings are an additional absence check, not required evidence in an
optimized direct build. The front end is packed compressed into the binary, where that scan cannot read it, so it is
checked as each build is made: `release.py frontend <dist> --absent` after a Nexus build and `--present` after a direct
one (the English sentences of installing mod updates, `modInstall` in `en.json`, and the names its screens ask for
them by, which show a screen that came in without its words; `launcher/vite.config.ts` leaves them
and their screens out of the Nexus build, which `build-linux.sh` and `build-windows.sh --nexus` ask for with
`KILN_NEXUS_BUILD=1`). The deb's control fields and files (both builds); the rpm's files;
`kilnctl bundle verify`; the runtime's download (`runtime-pack check`, and `runtimepack.py check` without Kiln's code: the pin
names the folder's two files and where they are published, and the `.tar.zst` gives the zip back byte for byte); the server pack (`serverpack.py check`: only the server components, no .exe file, each file the runtime's
bytes at its manifest path, safe names, sorted, one time, and a second build byte-identical) and the systemd units
(the source's bytes); `kilnctl`/`kiln --version`, the Windows builds under Wine (both, and every `--selftest` report, must
name this release: the version is linked into each program's main, so a stale one shows here); every Linux ELF file (the
AppImage unpacked with unsquashfs, the deb's and rpm's files, kilnctl, kiln, and nested zip/tar/compressed archives) needing no
glibc requirement above 2.35 (`objdump -p` version references, including ABI markers; definitions do not count;
`release.py glibc`, see "Linux builds"); kilnctl, kiln and the
AppImage started on a clean Ubuntu 22.04 in a throwaway container (`start-test.sh`: `--selftest`, then the launcher's
window on Xvfb, a screenshot in `<work>/checks/start-ubuntu22/screen.png`, and the Nexus AppImage separately in
`<work>/checks/start-ubuntu22-nexus/`); a mod made with `dotnet new
kiln-mod` from the packed templates, built against the packed SDK from the folder (a scratch NuGet cache); the vsix's
files; the Authenticode signatures (when signed); and a scan inside every file and archive (AppImage, deb, rpm,
setup, zips, nupkgs, vsix, tarball) for game data, home paths, keys, the key's password, credentials and tokens.

**The checks side by side.** With `KILN_PIPE_STAGES=checks` the stage `checks` runs them as steps of `tools/pipe` (its README; the
steps are in `pipeline/checks/release.toml`), each as soon as the machine has room for it, instead of one after another; without the
word nothing changes. The lines in the log are the same, plus two: every Rust program (also the launcher's, in each of its builds) was
built with the Rust that its own part pins, and ShroudForge's pinned commit is public and named by the runtime, the source archive and
the notices. The scan is stricter than the old one: it opens archives by their content, at any depth, and one that it cannot open is a
FAIL. What each check printed is in `<work>/release.log`, indented; the engine's files are in `<work>/pipe`. The clean Ubuntu 22.04 is an
image with its packages in it (`linux-build/start-image.sh`, built once per machine), so a release installs nothing. Builds that are no
ordinary release (`--worktree`, `--beta`, `--skip-windows`, unsigned, another feed address, sources that are not the commit's) take
the old way by themselves and say why. So does every 1.0 build for now: the steps don't check yet the runtime that its direct
launchers download, nor the pin of it in them. With the word `files` too (`KILN_PIPE_STAGES="checks files"`) a check begins as soon as the stage
that makes its files is done, beside the build ("Files that come early" below).

A FAIL line ends with the word for what is no plain red: `[INFRA]` (the machine or the network), `[UNSURE]` (red and then green, or it
could not decide), `[NOT RUN]`, `[BROKEN]`. Each of them stops the release like a red check. `--resume` runs the checks again: after
`[INFRA]` or an engine that was cut off only the open ones, else all. To look into a run, and to let an `[UNSURE]` pass that you have looked at
(nothing else can be accepted, and only for these very files; its PASS line then says who and why):

```
export PIPE_STORE=<work>/pipe/store PIPE_RUNS=<work>/pipe/runs
tools/pipe/pipe status                                           # or: pipe log STEP
tools/pipe/pipe accept STEP --reason "what you saw"              # then release.sh ... --resume
```

**The labs on real servers.** With the word `gate` too (`KILN_PIPE_STAGES="checks files gate"`) the release's own files have to pass the labs
`labs/gate-*` (`labs/README.md`, "The gate of a release"; the steps are in `pipeline/checks/gate.toml`): servers with this Kiln, one per lab,
side by side. With `files` they begin when the runtime is finished, beside the rest of the build, and get their processor time before it. Their
lines follow the checks' lines and stop the release in the same way. They run the game, mods and the last release's programs, so only on a machine that has no
key: `release.sh` refuses the word anywhere else. A red lab is played on the last released Kiln as well: `FAIL` means that one does it right.
`[INFRA]` means that both are red, so it is the machine or the lab: `pipe run release-gate --input release=DIR` on another machine tells. `[UNSURE]` needs
somebody's word, as above, with the gate's own journals (below).

The labs play on the newest build of the game that this Kiln has a record of. A machine without it takes it from `KILN_LAB_GAME`, else from Steam, and Steam has only its
present one. So around a game update: the first release for the new build is held against a last release that does not know it. What that one says there proves nothing,
`gate-start` says `UNVERIFIED (policy any)` and is `[UNSURE]`; look at the lab's log and accept it. A release that does not know the new build yet needs a folder with the old one in
`KILN_LAB_GAME`.

```
export PIPE_STORE=<work>/pipe/store PIPE_RUNS=<work>/pipe/gate-runs
tools/pipe/pipe accept 'gate-lab/labs/gate-start/scenario.toml' --reason "what you saw"
```

The gate also updates the last release to this one (`gate-self-update*`): the last released launcher, on a clean Ubuntu without a network, finds the staged
manifests at their real addresses (a server in the container answers for frostdev.io and github.com), gets the word "Update" and does the rest by
itself, up to its Kiln in the game; once more with frostdev.io away; `kilnctl` puts this runtime over the last one in a server's folder, on Linux and under Wine; and this setup
installs over the last one under Wine. The launcher's window on Windows is not looked at: Wine has no WebView2. These begin when the files they read are finished, the launcher's when the whole
folder is. The container is a third kept image (`linux-build/start-image.sh --update`).

What a lab that was not green left behind is in `<work>/checks/gate/` (after a build on a rented machine in `<work>/remote/gate/`): `gate-start/`, a red try of
it that was followed by a green one in `gate-start/red-1/`, and in `early/` what the run beside the build left when the labs were played again on the finished folder. The machine gets the game's
server by itself, from Steam or from the folder that `KILN_LAB_GAME` names there. **After a release** `pipeline/run/last-release.py --set <release folder>` makes it the one that the
next is held against; until that is committed, the line "the last release that a new one is held against is the newest one" is red.

The same on any finished release folder, without a build:

```
tools/pipe/pipe run release-checks --input release=DIR           # KILN_NEXUS_ENABLED as in the build; --only check-scan: one of them
tools/pipe/pipe run release-gate --input release=DIR             # the labs on real servers
tools/pipe/pipe log check-scan-rest                              # what it printed
```

Release builds keep build paths out of the binaries (`--remap-path-prefix` for Rust, `-ffile-prefix-map` and
`/pdbaltpath` for the native DLLs, `ContinuousIntegrationBuild` for .NET, `KILN_RELEASE_BUILD` for the "tree this
was built from" defaults of kilnctl and kiln). The native PDBs hold the build machine's paths, so the release runtime
ships without them; the script keeps them in `<work>/symbols/` for crash reports of that build. A dev release has no
rpm: rpm versions can't hold the `-` of `X.Y.Z-dev.N`.

Builds reuse `<repo>/.out/release-work` (`--work`): a fixed export path keeps the compiler caches warm. Pinned
downloads (the .NET runtime, netcoredbg) are cached in `~/.cache/kiln-release`.

**One run per work folder and per `KILN_GLIBC_DIR`.** A run holds `<work>/.release.lock` and
`KILN_GLIBC_DIR/.release.lock` (not with `--host-build`, which builds Linux in the work folder) from its start until
it ends, however it ends (`flock` on an open file, `tools/release/lib/run-locks.sh`). A second run on either stops at
once, before it removes or writes anything (the `--force` removal of `--out` included), with exit 1 and a line naming
the lock and the run holding it (pid, release, out folder, start time), e.g. `release: another release builds in
KILN_GLIBC_DIR=... (its lock: .../.release.lock; held by: pid 4242 release 0.2.0-dev.30.7, out ..., since ...)`. Two
releases at once (a trial beside a release) need their own `--work` and their own `KILN_GLIBC_DIR`. Why: the
0.2.0-dev.30 T1b trial shared `KILN_GLIBC_DIR` with another run and shipped the kilnctl that run built minutes later in
the same cargo folder. A build the run started and left behind keeps the lock open; when the run named in the file is
gone, the message says so (`fuser -v <lock>` finds the process). The lock files stay; an unheld one is harmless.
Other users of a `KILN_GLIBC_DIR` (`linux-build/run.sh` by hand, a client test build) take no lock: give them
another folder while a release runs.

**Fresh file times and the run's own Linux CLIs.** `git archive` gives every exported file the commit's time, and Cargo
counts a crate as built when none of its inputs is newer than its last build, so a reused cargo folder
(`<work>/cargo`, `KILN_GLIBC_DIR/cargo`) that last built a later commit kept that commit's code for an older export.
After the source tarballs (which keep the commit's time) every file of the export gets the time of the export: each
run rebuilds the workspace crates (crates.io dependencies are not judged by file times), slower but right for a
release. (A `--resume` with a new commit gives the time of now only to the files that changed: "The preflight, and
resuming a build".)
kilnctl, kiln and kiln-eml-inspect (Linux) are copied into `<work>/linux-bin` right after their build, kilnctl.exe and
kiln.exe into `<work>/win-bin` (and signed there); the runtime bundle, the stage, the folder and the checks take those
copies, never the cargo target folder. Tests:
`python3 -I tools/release/test_release_locks.py` (a second run refused on a held work folder or `KILN_GLIBC_DIR`,
before anything is changed; the file times; Cargo keeping an older-dated change and rebuilding it after the reset).

## The preflight, and resuming a build
32.14's build was lost three times: the roadmap check failed after it had started, the doc gate in the assemble step
stopped on 8 undocumented enum members after everything had compiled, and the desktop crashed half way. Each time the
work folder went and the release built again from nothing. Two things prevent that now.

**The preflight.** Everything that can stop a release and needs no build of the release runs first, before the export
and any compile, with the same messages as before: the roadmap entry (`roadmap.py check`), the release notes (`--notes
FILE` must exist and not be empty; a first line other than `# Kiln <name>` and a missing `--notes` while
`docs/kiln/release-notes/<version>.md` exists are warnings), ShroudForge's source with the submodules inside it
(`lib/sf-source.sh --check`; a new worktree has none), `VERSION` in the commit, for a stable release the release
before it with its SDK and its registries ("A stable release and the release before it" below), the API gate and
`KILN_API_BASELINE`, the agent API index, and the doc gate: the managed projects with a `PublicAPI.Shipped.txt` (the
SDK's assemblies) are built for their XML docs as `pack.sh` builds them, from an export of their own in
`<work>/preflight`. That one build serves the index and the doc gate. The gate is the modding site's own strict build
(`tools/docs-site/build.sh`, `KILN_DOCS_STRICT=1`) into `<work>/preflight/site`, and the assemble step copies that site
into the folder when its stamp (`docs-site`: this commit, every byte) holds, else builds it there. With `--preflight-only`
only the gate runs (`--gate-only`). `KILN_DOCS_ONCE=0`: the index and the gate each have a build of their own and the site
is built in the assemble step, as before.

The index and the doc gate take five minutes, and no compile needs them: in a full run they go on in the background, beside
the first compiles (log: `<work>/gates.log`, taken into the release's log when they have ended). When one of them is red,
its message shows at once and the run stops at its next step; the release's folder is never made before both have passed.
However a run stops, it ends what it had running beside it (the gates, the Windows launchers, the SDK) with every process
those had started.
`--preflight-only` and `KILN_GATES_BACKGROUND=0` run them first, before the export, as before.

`tools/release/release.sh $V --notes docs/kiln/release-notes/$V.md --preflight-only` runs the preflight alone: it needs
no updater key, takes no `KILN_GLIBC_DIR` lock, leaves `--out` alone and does not touch a build in `--work` that
`--resume` could go on with (its log: `<work>/preflight.log`).

**Resuming.** `release.sh` runs in stages, and stamps each one when it finished. After a failure, Ctrl-C or a crash, the
same command with `--resume` (same `--work`) goes on: the stages up to the first one whose stamp does not hold are
reused, that one and every later one are built again. It prints the plan first:
```
== resume plan for 1a2b3c4 (reuse: stamped and unchanged; run: built again, and why)
  reuse  cook-tools            built from 1a2b3c4
  reuse  cli                   built from 1a2b3c4
  reuse  runtime               built from 1a2b3c4
  run    launcher-linux        interrupted (it started and never finished)
  run    launcher-windows      after launcher-linux
  ...
```
and the closing text counts the stages reused and built. Without `--resume` a run starts from nothing (the stamps,
`<work>/out` and the export go, as before). `--resume` with `--worktree` is refused: a working tree has no commit to
compare with.

| Stage | Makes (its stamped outputs) | Its own inputs (tools/release/lib/resume.py `STAGES`) |
|---|---|---|
| cook-tools | `<work>/cook-helpers` (soundcook's helper, Linux and Windows, signed) | tools/soundcook, native/third_party, native/cmake/clang-cl-xwin.cmake, fetch-python.sh, authenticode.sh |
| cli | `<work>/linux-bin/{kilnctl,kiln,runtime-pack}`, `<work>/win-bin/{kilnctl,kiln}.exe` (signed) | Cargo.toml/.lock, VERSION, crates, runner/kilnctl, templates, schema, what the crates embed (launcher/src/i18n and data, native/core/gates, the cook tools, ...) |
| eml-inspect | `<work>/linux-bin/kiln-eml-inspect` | gpl/kiln-eml |
| runtime | `<work>/dist` (the runtime zip, its `.tar.zst` and the pin), `<work>/stage`, `<work>/symbols`, the runtime's notices | native, managed, mods, gpl, third_party, sigdb, regmap, runtime, services, tests, licenses, LICENSE, CREDITS.md, tools/package, sigport, typegen, emf, registrygen, notices.py, plugins.py |
| launcher-linux | the notices with the AppImage's libraries, the program as compiled, the deb, the rpm | launcher, branding, tools/launcher, tools/winres, lib/release.py |
| launcher-windows | the setups (direct, Nexus) | lib/signed-once.sh |
| launcher-linux-final | the AppImage with the complete notices, the Nexus AppImage and deb | (the stages above) |
| sdk | `$KILN_OUT/nuget`, `$KILN_OUT/mdk-stage`, the vsix | tools/vscode, apicompat.sh, apicompat-report |
| samples | `<work>/samples` | lib/sample-outdirs.proj, lib/remote-win1.sh |
| folder | `--out`: assemble (modding site, MCP bundle, feed), notes, updater signatures, manifests, README.txt, SHA256SUMS | docs, agent, tools/docs-site, the release-only scripts (`RELEASE_ONLY`) |
| checks | (the results, when all passed) | |

A stage may read anything an earlier one made, so the order alone carries those dependencies: when a stage runs again,
every later one does too. The stages that run beside each other (the SDK and the Windows launchers beside the Linux
launcher) are marked started before they are forked; when the run stops before they are done they are killed and built
again.

A stamp, `<work>/stamps/<stage>.json`, is written after the stage's last command succeeded, to a temporary name and
then renamed (so only a finished stage has one): `format`, `stage`, `commit` (the full hash it was built from), `key`
and `outputs` (each output file or folder with a digest of every byte, its files' names and executable bits; symlinks as
their target), `data` (the samples left out, the checks' results) and `finished`. The key (`<work>/stamps/key`) is what
changes a stage's files besides its inputs: the version and name, build id, channel, `--launcher-only`,
`--skip-windows`, `--host-build`, the Nexus build, signing, the Linux build image's id, `KILN_GLIBC_DIR`, `rustc
--version` (the pinned toolchain), `dotnet --version`, `KILN_LAUNCHER_*`, `KILN_NEXUS_*`, `KILN_API_BASELINE`,
`KILN_SF_CACHE`, `NO_STRIP`, `NSIS_PATH`, `CC`, `CXX`, `XWIN_ROOT`, `XWIN_CACHE_DIR`, an overlay's digest, the
Authenticode settings' digest (never their contents), and `tooling`: `commit` when the checkout's `tools/release` is
the commit's, else a digest of the difference (the release scripts run from the checkout, not the export). Unset and
explicitly empty environment values are distinct. The SDK's key adds a digest of `KILN_API_BASELINE`, so replacing a
baseline at the same path reruns the compatibility gate (for a stable release that is the checked copy, which every run
makes anew from the baseline it is given). The folder's key adds `--out`, the notes' digest, the feed's
address, and digests of the MCP bundle's external wiki pages and known problems. Input roots that are symlinks are
resolved before hashing their contents. A stage's own key also has the switches that decide how it makes its files
(`stage_keys` in release.sh: `KILN_LAUNCHER_COMPILE_ONCE` and the like). `KILN_BUILD_REMOTE*` is not in it: kiln-win1
builds the same files, and neither is `KILN_GATES_BACKGROUND`, which changes none. Nor is `KILN_ONE_SOLUTION` (`0`: the
runtime's and the SDK's managed projects, and `Kiln.Game`'s variants, build one after another instead of in one call;
`tools/package/one_solution.py`): both ways give the same files. So `--resume` keeps a finished runtime or SDK as it was
built: to build one the other way, start without `--resume`. While a stage runs it has `<stage>.started`; a failure
through `die` turns it into `<stage>.failed`.

A stamp does not hold, and the stage and every later one are built again, when:
- there is none: the stage never finished (`interrupted`, `failed in the run before`, `not built yet`);
- the key differs (`other options or environment: rust, signing`);
- an output is missing or is not the bytes that were stamped (`output missing: P`, `output changed since it was
  stamped: P`): a half-written copy, a file damaged or replaced since. Nothing half-written is taken: the stamp names
  the digest, and the files a stage wrote before it was cut off have no stamp at all;
- with another commit: a path that changed between the stamp's commit and this one is an input of the stage or of a
  stage before it (`inputs changed since 1a2b3c4: managed/Kiln.Api/Mods.cs`). A path no stage lists and that is not
  release-only rebuilds everything (`... in no stage's input list: everything is rebuilt`); so do `release.sh`,
  `resume.py`, the Linux build image's files and `version.sh`. The folder and its checks are made again for any other
  commit.

A stage cut off (it has `.started`: a signal, a crash) may have left a half-written file where an incremental build
takes it for done, so its intermediate build folders go before it runs again: the cook tools' `$KILN_OUT/soundcook`; the
runtime's whole `$KILN_OUT` (every later stage is built again anyway; the netcoredbg download is put back); the SDK's
and the samples' `$KILN_OUT/dotnet`. A clean failure (`.failed`) leaves its build folders consistent: they stay, and
the build goes on from them. Cargo, CMake and MSBuild then rebuild what changed. When the plan reuses nothing (another
version, toolchain or option, an export made anew), `$KILN_OUT` starts empty as in a run without `--resume`, so no
file of another build is taken. `--out` is this work folder's own
(`<work>/stamps/out`), so `--resume` needs no `--force` for it; the folder stage empties it before it writes it.

**A fix commit.** The usual case: the build stopped on something that needs a change in the repository. Commit it and
run `release.sh $V --commit <the fix> --resume` (or the default `--commit HEAD`). The export in `<work>/src` is
brought from the commit it holds to the new one file by file: a pristine export of the new commit is made beside it,
the paths `git diff --name-only` lists are copied from it (or removed) and get the time of now, the rest keep theirs,
so the incremental builds see exactly the change. The source tarball is made again from the pristine export. A sync
cut off is redone (`<work>/stamps/export.pending` names its paths until the export is stamped again). Stable full
builds start with a fresh export after an interrupted sync or if the cached managed sources, schemas, kiln-manage
sources, native ABI headers, core sources, native registry sources or ApiCompat tools differ from their export
stamp. This includes the generated game function headers that ship in Kiln.Sdk. An intact sync keeps ShroudForge's export when its pin
is unchanged. Then the plan above decides per stage. A fix in `docs/` or the release
notes builds the folder and the checks again and nothing else (about 15 of 32.13's 52 minutes); a doc comment in
`managed/` is an input of the runtime, so the cook tools, kilnctl/kiln and the archive inspector are reused and the rest
is built (which is why the preflight checks the doc comments before any of it).

**The commit in the files.** A reused stage keeps the commit it was built from: its files carry that commit's build stamp
(`KILN_GIT`, `SOURCE_DATE_EPOCH`: kilnctl's and kiln's version, the runtime zip's manifest, the launchers), and that is
the truth: nothing is restamped. It is reused only when the paths that differ between the two commits are provably
outside its inputs and those of every stage before it, so its files are the bytes the new commit would build, but for
those stamps. README.txt names both: `Built 2026-12-04 from commit 9f8e7d6; its stages cook-tools, cli, runtime as built
at 1a2b3c4, since none of their inputs changed (stable channel).` (never `from commit` for the older one: github-draft.sh,
publish.sh and nexus.py read that as the release's commit). The folder always names the new commit: README.txt, the
notes, the source tarball, the MCP bundle and the manifests' date. Signing follows the files: Authenticode is applied in
the stage that builds a file (the cook helper, the CLIs, the runtime's DLLs, the setups), so a rebuilt file is signed
again and a reused one keeps its signature, which still matches its bytes; the updater signatures are made in the folder
stage, so for every commit.

**Always run** (not stamped: cheap, or the check is the point): the preflight's gates (the agent API index and the doc
gate are reused only for the very commit that passed them, stamps `api-index` and `preflight-docs`; a stable release's
comparison with the release before it runs on every run, `--resume` too), the environment
and the pinned downloads, the Linux build image (Docker's cache makes it a second), `bun install` and `npm ci`, the
pinned Python's check, the stage/bundle gate, the sample projects' output folders, the name check, the Nexus dry run.
The API record's promote runs once per commit (stamp `api-record`): a resumed run after it says so and does not run it
on the already promoted files.

**kiln-win1** (`KILN_BUILD_REMOTE=win1`): its sample and native jobs are stamped too (`win1-samples`, `win1-native`):
when one starts (its folder emptied, with the commit and key) and again when it is collected. The job's script writes
`ok` last, so a resumed run at the same commit and key takes a job that finished, collected or not; a job that did not
finish, or of another commit, starts again. Only for a stage the plan builds: a reused runtime starts no native job.

When a stage reads a new path (a new `include_str!`, a new folder stage.sh packs), add it to its stage's list in
`resume.py`: a missed input is a stale release. `test_resume.py` checks every file a Rust crate embeds
(`include_str!`, `include_bytes!`, build.rs's `rerun-if-changed`) is an input of its crate's stage or an earlier one.
Tests: `python3 -I tools/release/test_resume.py` (the stamps, half-written and damaged outputs, the plan with a scratch
git repository's changed paths, the export sync, the preflight's place before any compile, release.sh's stage glue and
its new options' first checks; nothing is built).

### A stable release and the release before it

A full build needs the previous release whenever the selected commit ships a stable mod API or the product version
is 1.x or later. A 1.x product must carry a stable mod API. Test runs (`--worktree`, `--beta`), `--launcher-only`
and releases still on both a 0.x product and a 0.x API keep their existing checks. For example, a missing
`KILN_API_BASELINE` still gives a warning on a 0.x release.

For a stable release, set `KILN_API_BASELINE` to the last full release's `sdk/Kiln.Api.<version>.nupkg` or the
directory containing its extracted `Kiln.Api.nuspec`. The NuGet packages folder's lowercase spelling works too.
Keep the original input outside the work folder. Leave `KILN_RELEASE_OVERLAY` unset so the build uses the
sources that passed preflight.

1. **Find the predecessor.** The release script fetches tags and confirms the advertised tag objects with
   `git ls-remote` on origin. It uses the API history's version order for `vX.Y.Z` and `vX.Y.Z-dev.N[.M]`.
   It ignores beta tags and local-only tags. The most recent earlier release must be a distinct ancestor
   of the selected commit. The 1.0.0 cut can use the final 0.x release. Later versions require a stable API
   predecessor. Preflight stops for a newer published version, a conflicting tag for this version or a ledger
   entry showing a missing later release. A stable hotfix may follow its own X.Y line while a higher dev
   version is out on a separate branch. The branches must share a stable release on that line. Publish that
   hotfix with `--no-dev-channel`. The default notes use the resolved predecessor commit.

   A `--launcher-only` quick fix has a tag and runtime but no SDK. Keep its original `README.txt` and
   `SHA256SUMS` in `kiln-<version>/` beside the new output folder (by default under `~/Kiln-release/`).
   With a custom `--out`, put those trusted files beside that folder in the same layout, including for
   `--preflight-only`. Do this for each quick fix since the last full release. Preflight checks the notice,
   version, commit, README checksum and absence of SDK entries. Missing evidence leaves the requirement for
   that tag's own SDK in place. Both source API gates and the registry check run against the last full
   release and each intervening quick fix. The guard checks the API history recorded by those quick fixes
   as well as the candidate, so a reverted ledger cannot hide an intervening release they recorded.

2. **Check the SDK.** Preflight copies the input to `<work>/preflight/release-guard/api-baseline/`. It verifies the
   package identity, unique paths and the complete set of reference assemblies from the last full release's
   projects, including Kiln.Testing, Kiln.Game and the services. The metadata reader runs offline with the .NET 10
   SDK and its installed .NET reference pack. It checks each assembly name and version and reads the actual
   `Kiln.Mods.ApiVersion`, `Kiln.Build` and `Kiln.BuildCreated` from Kiln.Api. For an SDK reused on
   `--resume`, the original build commit must be available and all SDK inputs must agree under the resume
   rules. If that commit is outside the release's ancestry, keep the release folder with its checksums and
   the original `README.txt` naming the reused `sdk` stage and commit. In a release folder,
   `SHA256SUMS` must list the package exactly once and match the copied bytes. This also covers the
   `sdk/feed/flatcontainer/` copy, the flat assets staged by `github-draft.sh` with their own checksums,
   and both sides of a package symlink. If you download individual GitHub assets, keep `SHA256SUMS`
   beside the package with its original filename. Preflight checks the matching entry even without
   `latest.json`. Keep `README.txt` as well for a reused SDK built on another branch.
   When present, `README.txt` must match its checksum and identify
   the release and commit. The GitHub manifest (`updates/github/latest.json` or the staged `latest.json`)
   must name the same release when present. A beta can carry the same
   NuGet version as the final build. The guard rejects beta folders and test builds identified by those files.
   A standalone package or extracted directory has no independent release checksum or channel evidence.
   Supply a trusted copy from the last full release.
3. **Check the registries.** The selected commit's `registrygen.py --check --baseline-dir` runs on the export
   of that commit against `schema/registry` exported from each resolved predecessor commit. The guard clears
   `KILN_REGISTRY_BASELINE` and `KILN_REGISTRY_BASELINE_DIR` for this comparison.

Every `--resume` repeats these checks. The SDK stage fingerprints the checked copy and `pack.sh` reads it.
Replacing the input at the same path changes the fingerprint on the next run if the contents changed.
The independent compatibility gate in `pack.sh` still excludes Kiln.Game from the binary comparison.

Run `python3 -I tools/release/test_release_guard.py` with the .NET 10 SDK for isolated repositories, tiny compiled
reference fixtures and `release.sh --preflight-only` against a local origin.

### Building on a rented machine
`tools/release/remote-build.sh` runs the whole build on hz2 (16 processor cores of its own) and leaves this PC with
copying, signing and reading. The options and the environment are release.sh's, all four paths under `/mnt/`:

```
KILN_GLIBC_DIR=... KILN_API_BASELINE=... KILN_SITE_DIR=... KILN_NEXUS_ENABLED=0 \
  tools/release/remote-build.sh $V --to-publish --commit REV --out DIR --work DIR --notes FILE [--preflight-only | --resume]
tools/release/remote-verify.sh $V --commit REV --out DIR --work DIR --last DIR    # the last release's folder
```

`--to-publish`, `--beta N` and `--channel` are release.sh's: a test build is `$V --beta $B --to-publish` with
`--out .../kiln-$V-beta.$B` (`--notes` can be left out), and remote-verify.sh takes the same `--beta $B`. publish.sh,
with `--sdk-site` too, and github-draft.sh run on this PC on the fetched folder, as for a build made here. Not on the rented machine:
`--launcher-only`, `--worktree`, `--host-build`, `--skip-windows` and `--no-checks`.

A stable release's preflight runs there too, against the tags the machine fetches from origin. remote-build.sh sends it the
package of `KILN_API_BASELINE` with its release's README.txt, SHA256SUMS and manifest, and the same three of each
`kiln-*/` folder beside `--out` (launcher-only fixes since).

REV is the checkout's HEAD, or a commit under it when only `tools/release/` and this page changed since. The folder is
`DIR.unchecked` until every check on the PC has passed, so a folder at `--out` is whole and good; `<work>/remote/result` says how
the run ended (`rc=0 ...`). remote-verify.sh only reads: run it before publishing. `KILN_REMOTE_HOLD=FILE` makes a file for the
length of the build, for tools that start jobs on the machine by themselves and look for it. `KILN_PIPE_STAGES` goes along: with `checks`
(above, "The checks side by side") the PC sends the two images of the start test too, with `files` the files come and are checked here
while the build runs ("Files that come early" below).

- **No key leaves the PC.** release.sh there has none; `authenticode.sh sign` and the updater step put a request into a
  folder (`lib/sign-relay.sh`), and `lib/sign_relay.py` on the PC fetches the file, checks it, signs it and sends it
  back over one SSH connection. Signing everything at the end is not possible: the direct launchers hold the hashes of the signed
  runtime they download, the Nexus ones hold that runtime, `kiln` holds the signed soundcook helper, and version.json files
  name signed files' hashes.
- **What it signs is a closed list**, by path and with a count per run: the PE files the last release's runtime has (the
  folder of `KILN_API_BASELINE`), `kiln.exe`, `kilnctl.exe`, the soundcook helper, the library checker, the launcher with
  its setup and uninstaller; Python's files and the NSIS plugins only when their bytes are those of the PC's copies. The
  updater key signs this version's (or test build's) AppImage and a setup this run signed, once each. Anything else is refused and the build
  stops; a run in which something was refused fails even when the build went on. The PC judges the names before it fetches
  anything, and checks and signs its own copy. What it cannot judge is the code inside Kiln's own files: they are what the
  machine built, so nobody else may have access to it. A
  runtime with a **new** DLL or program needs its path named: `KILN_REMOTE_SIGN_NEW="kiln/plugins/x/kiln-x.dll"`.
  `remote-build.sh` looks before anything is sent: a native service or plugin, a managed service or a game build's
  `Kiln.Game` that the last release's runtime does not have stops it at once, with the setting to give. A new file that
  `tools/package/stage.sh` takes by its own name (the loaders' and helpers') is still found only at signing.
- **Other people's files are signed once per version of theirs** ("Keys" above): the machine asks for Python's files and the
  NSIS plugins together, once per run, and the PC answers with its kept ones when it has them. The PC takes no signed file
  from the machine, and sends a kept one only when it is the asked file but for its signature. The machine's own copies are
  one run's: they go before the next run asks.
- **Nothing is signed while another job runs there.** From the start of the build the script holds every slot of the
  machine; jobs that were there first are waited for, never stopped. `<work>/remote/signed.jsonl` lists each signed file with
  its SHA-256 before and after.
- **The same files as here.** `lib/remote-vm.sh` installs this PC's versions of LLVM, .NET, CMake, ninja and Rust (sums in
  the script; remote-build.sh stops when the PC has another version), and NSIS, cargo-xwin, the MSVC CRT/SDK and the Linux
  build image are the PC's own copies. The home folder, `--work` and `KILN_GLIBC_DIR` have the PC's paths there, since
  some of them end up in files. `lib/compare_release.py A B` compares two release folders file by file (the direct
  launchers' programs differ between two signed builds: the hashes of the signed runtime are in them).
- **Afterwards, on the PC:** that the fetched folder is byte for byte the one the build stamped, SHA256SUMS, the updater signatures, the Authenticode signatures, that every signed file in the
  folder is in the list above, the scan for secrets (with the real ones, which the machine cannot know), the API record and the
  Nexus dry run. For a test build of a release, instead of the last two: whether its SDK holds a word of the private list, which
  is on this PC only.
- When it stops half-way, the same command with `--resume` goes on, as long as the machine lives (it is deleted when nothing
  has used it for about half an hour). After a change of the signing settings or keys `--resume` is refused. `--preflight-only` is an ordinary job and signs nothing.

Tests: `python3 -I tools/release/test_remote_release.py` (what the relay signs and refuses, a test build's names, a request's
whole way, no signature beside another job, the options, what is sent of the releases before, and that an old, changed or partly fetched folder is not taken),
`python3 -I tools/release/test_remote_build_relay.py` (the relay's settings file holds each path as it is, quotes and backslashes included).

### Files that come early
`KILN_PIPE_STAGES` with the word `files` (`"checks files"` for a release; the default is neither). The result is the same folder, checked by
the same checks with the same lines; only the waiting at the end is gone. Leave the word out to go back, also for a `--resume`: what
an earlier run gave out does no harm and what it fetched is used.

- **On the machine that builds** (`lib/early-files.sh`): when a stage is stamped, or taken from the run before, its files are copied to
  `<work>/early/release` under their final names, and then listed. Copies, because a later stage may write into its own file again. The
  finished folder is compared with what was given out: another file there is no early file any more.
- **The checks there** (with `checks`) are one run of `tools/pipe` beside the build. `deps = ["stage:runtime"]` in `pipeline/checks/release.toml` says
  which stages a check needs; one without it waits for the whole folder, and one that names too few is found by
  `tools/pipe/tests/test_release_switch.py`. Until the last stage they have half the cores at the lowest priority.
- **On the PC** (`lib/remote-early.sh`, `lib/early_files.py`): each file comes when it is listed, over a connection beside the one of the
  signing. It has its name in `<out>.unchecked` only once its SHA-256 is the listed one; until then it lies in `<out>.unchecked.arriving`,
  where a transfer that was cut goes on. The checks of `pipeline/checks/pc.toml` run on it then, at the lowest priority; systemd holds all of
  them together to 4 cores (`KILN_REMOTE_CHECK_CORES`) and 8 GB. The final comparison with the folder that the build stamped stays as it was.
- **An early answer counts only for the folder that is published:** on both sides the finished folder must be, file for file and byte for byte,
  the one that the last stage listed. Otherwise the checks run again on the finished folder, and the log names the file.
- **The updater signatures** are made over the copy that is here already, when it is the file that the machine asks for. What comes from the
  machine instead must have the asked SHA-256 too.
- **While a game runs** the files come with 2500 KB/s (`KILN_REMOTE_GAME_KBPS`), the signing goes on, and the checks stand still: they run in
  scopes named `kiln-build-*`, which the game watcher freezes. Time in which a step stood still does not count for its limit. The same holds when
  files and checks come after the build because something went wrong.
- **It never ends a release.** When something does not work out (a full disk, a machine that does not answer for ten minutes, an engine that
  crashed or was stopped, a check that could not decide), the log says what it was, and the files and checks come after the build as they do
  without the word. A red check is no such thing: it was red twice, the second time without the build beside it, and it is red.
- **`--resume`** gives the finished stages out at once. What is here already is not fetched again, and a check that passed on the same files is
  not run again, on either side; the search for the PC's secrets runs again when the secrets are other ones. What was red runs again.

`<work>/remote/early.log` says when each stage came, `<work>/remote/early/checks.txt` what the checks here did; on the machine it is
`<work>/early/checks.txt`. Tests: `python3 -I tools/release/test_early_files.py`.

## Linux builds (the Ubuntu 22.04 container)
Every Linux ELF file of a release (the launcher's AppImage, deb and rpm, `kilnctl`, `kiln`) is compiled and bundled
in a Docker container, Ubuntu 22.04 with glibc 2.35 (`tools/release/linux-build/`). Why: a Linux binary needs the
glibc it was linked against or newer, and the AppImage also carries the build system's own libraries (WebKitGTK,
GTK, sqlite, ...). Built on a rolling distro, everything needs that distro's brand-new glibc: 0.2.0-dev.13, built on
Arch with glibc 2.44, failed on a Steam Deck with ``/usr/lib/libm.so.6: version `GLIBC_2.44' not found (required by
.../usr/lib/libsqlite3.so.0)``, and its AppImage, deb, kilnctl and kiln needed 2.44, 2.39, 2.39 and 2.39. Ubuntu
22.04 provides WebKitGTK 4.1 (which Tauri 2 needs) and the release's glibc baseline. This addresses the glibc floor
on SteamOS and newer distributions; other desktop libraries and package dependencies still have to be present.
The release check `release.py glibc` fails any scanned Linux file that needs a newer symbol version. It scans both
direct and Nexus artifacts, follows internal file links, rejects external/dangling links, and fails if an archive
cannot be inspected or exceeds the nesting limit (32). Source, Windows and update-manifest folders are excluded.

- **What runs where:** in the container: `cargo build` of kilnctl and kiln, `tools/launcher/build-linux.sh` (the
  Tauri CLI under bun, the web build, cargo, linuxdeploy with `APPIMAGE_EXTRACT_AND_RUN=1`, so no FUSE), and
  `notices.py` for the AppImage's libraries (their owners and licences come from the container's dpkg database).
  On the host: everything else, Windows included (cargo-xwin, NSIS, the runtime DLLs), the updater signatures and the
  checks (the start test in its own throwaway container). The updater key never enters the container: release.sh signs the finished AppImage on the host, as before.
- **The container:** `tools/release/linux-build/run.sh` runs a command in it as the calling user (files stay yours),
  with `--cap-drop ALL`, the export, the work folder and `tools/release` mounted at their own paths (tools/release
  read-only). Mounts/cache/output paths overlapping `~/.config/kiln-release` (including resolved key links) are refused;
  no host HOME or signing environment is passed. Its HOME, CARGO_HOME and cargo
  target dir live in `KILN_GLIBC_DIR` (default `<repo>/.out/glibc`: `home/` holds Tauri's downloaded AppImage tools,
  `cargo-home/` the crates, `cargo/` the Linux build), separate from the host's own cargo builds, so later runs are
  incremental. One release at a time per `KILN_GLIBC_DIR` (its `.release.lock`, see "The release folder"). Symlinked host directories retain their requested paths inside the container; commands and compiler
  flags preserve spaces. Run as the release owner, not root. The wrapper removes its container on failure or a
  catchable signal. Caches and build/log evidence stay for reuse; the unpacked notices scratch directory is removed.
  It needs ~3 GB, the image ~2.4 GB of Docker's disk; on the build machine `.out/glibc` is a link to `/mnt/Dongus/kiln-glibc`, off the root
  disk. A shell in it: `tools/release/linux-build/run.sh --mount "$PWD" -- bash`.
- **The image:** `tools/release/linux-build/Dockerfile`: `ubuntu:22.04` pinned by digest, Tauri's Linux packages
  from the fixed `APT_SNAPSHOT` timestamp ([Ubuntu snapshot service](https://snapshot.ubuntu.com/)),
  Rust (rustup-init checked by sha256, one pinned toolchain) and bun (checked by sha256, at the host's version).
  The image's `RUST_VERSION` is the release's Rust version: release.sh reads it and builds everything the host builds
  (the Windows files; with `--host-build` the Linux files too) with that same toolchain, by setting
  `RUSTUP_TOOLCHAIN`. It stops before building anything when the host has no such toolchain or it lacks the
  `x86_64-pc-windows-msvc` target, and prints the `rustup` command that installs it. On a machine without rustup the
  distribution's `rustc` must be exactly that version and have that target's standard library (release.sh asks
  `rustc --print target-libdir` and looks for `libstd` there), or it stops the same way. (rustup's `stable` moved during
  0.2.0-dev.26's first build and stopped it halfway; a version number cannot move.) `KILN_RELEASE_RUST=<x.y.z>`
  builds the host's files with another version, for a trial build.
  `tools/release/linux-build/image.sh` prints its tag, `kiln-linux-build:<first 12 hex of the Dockerfile's sha256>`,
  and builds it when missing (a few minutes; release.sh does this itself). Editing the Dockerfile makes a new tag.
  A release records and uses one immutable image ID for all its Linux commands, on `linux/amd64`; old images are
  retained so another release can still use them. Remove unused images manually when no builds need them.
  - **Update security packages:** advance `APT_SNAPSHOT` and rebuild before a stable release, especially for the
    WebKitGTK shipped in the AppImage. `image.sh --rebuild` disables the layer cache but keeps the pinned snapshot;
    it does not fetch newer apt packages. These pins fix the image inputs, not byte-for-byte reproducibility of an
    entire release (Tauri's downloaded bundling tools and persistent caches are separate inputs).
  - **Raise Rust or bun:** change `RUST_VERSION` and install that toolchain on the host
    (`rustup toolchain install <v> --profile minimal --target x86_64-pc-windows-msvc`); for rustup itself
    `RUSTUP_VERSION` + `RUSTUP_SHA256` (from
    `https://static.rust-lang.org/rustup/archive/<v>/x86_64-unknown-linux-gnu/rustup-init.sha256`), or `BUN_VERSION`
    + `BUN_SHA256` (the release's `SHASUMS256.txt`). **Move the base** (a newer `ubuntu:22.04` build):
    `docker pull ubuntu:22.04 && docker inspect --format '{{index .RepoDigests 0}}' ubuntu:22.04` and put the digest in
    `FROM`. A newer Ubuntu raises the glibc floor: change `glibc_max` in release.sh with it, deliberately.
- **`--host-build`** (`release.sh VERSION --host-build`): builds the Linux files on the host instead, with no Docker,
  for quick local tests of the release script. Such a build needs the host's glibc; the glibc check fails for it and
  the folder must never be published.
- **Checking a build by hand:** `python3 tools/release/lib/release.py glibc <release folder>` prints the newest glibc
  version each Linux file needs. `tools/release/linux-build/start-test.sh <release folder> [--distro ubuntu22|arch2024]`
  starts it on a clean older system in a throwaway container: `ubuntu22` is `ubuntu:22.04` (glibc 2.35, the floor),
  `arch2024` an Arch Linux of 2024-01-01 (glibc 2.38, `/usr/lib` like SteamOS). It runs kilnctl and kiln
  `--version` on the bare image, unpacks the AppImage with `--appimage-extract`, lists the libraries it expects from
  the system (X11, xcb, EGL/GLX, gbm, drm, wayland-client, fontconfig, freetype, harfbuzz, fribidi, expat: what every
  desktop has and AppImages leave out), installs a minimal desktop (Xvfb, Mesa, fontconfig, a font, dbus), runs
  `--selftest` as a normal user (`--distribution nexus` selects the Nexus AppImage and checks its report; the version the
  report must name is the one of `runtime/kiln-runtime-<version>.zip`, or `--kiln-version`), then the
  launcher itself on the Xvfb display, and saves a screenshot (`screen.png`),
  the window tree and the launcher's log in `--out` (default `./start-test-<distro>`). The release is mounted read-only;
  `--out` must be empty and outside it and is never recursively deleted. All results belong to the caller (mode 700
  on the result directory); a failed run retains diagnostics. The test requires successful CLI exits, a passing JSON
  selftest report, and a viewable Kiln window both before and after the wait, plus a saved screen. The screenshot
  still needs visual review; a mapped window alone does not prove every UI action works. It needs network (apt/pacman).
  Ubuntu uses the digest-pinned base and current apt packages for this smoke test; Arch uses its dated image tag and
  archive packages, with package signature verification enabled. The startup environment is not the build image.
  release.sh runs it for `ubuntu22` for both distributions as separate checks. Rendering is Mesa's llvmpipe, named with `GALLIUM_DRIVER` (with no
  GPU, the Mesa of 2024-01 tries zink, which fails, and its Xvfb and GL clients crash: a container artefact).

## The cook tools and the bundled Python

A mod with a cook recipe is cooked on each machine from that machine's game files, by Python tools
(`tools/{animcook,impact,kfc,modelcook,soundcook}`). Nothing of them is a separate download:

- **The tools are inside `kiln`, `kiln.exe` and the launcher.** `crates/kiln-manage/build.rs` embeds their sources and
  data files (no tests, labs, samples or C sources) when the `cooktools` feature is on (`full` has it, and kiln-cli
  asks for it). At first use they are unpacked into `<data folder>/cooktools/<hash of the copy>/`
  (`kiln_manage::cooktools`). A release build (`KILN_RELEASE_BUILD=1`) stops when a tool is missing.
- **soundcook's helper** (`kiln-soundcook`: decoding OGG, MP3 and FLAC, resampling) is embedded the same way, per
  target, from the folder `KILN_COOK_HELPERS` names. release.sh builds it for Linux in the build container (so it
  needs the same glibc as the other Linux files) and for Windows with clang-cl and xwin, signs the Windows one when
  signing is on, and sets the variable for every cargo build. A release build stops without it.
- **Python on Windows: the launcher brings its own.** `tools/package/fetch-python.sh` holds the pin: python.org's
  embeddable package for Windows x64, one version, by sha256. release.sh seeds it from `.cache/python-win-x64/` when
  it is there, else the script downloads it; a file with another hash stops the release and nothing of it is kept.
  `tools/launcher/build-windows.sh` puts the unpacked package into the bundle as `python/` (`--python DIR|none`
  overrides; a release build refuses `none`). The launcher runs `python/python.exe` from its own folder: nothing is
  installed, and a Python the player has is neither used nor changed. Its licence ships in `python/LICENSE.txt` and
  in THIRD-PARTY-NOTICES.txt.
- **Python on Linux: the system's `python3`**, 3.10 or newer. Python 3.14 reads the game's zstd archives by itself;
  an older one uses the system's libzstd through ctypes, or the `zstandard` package. `cooktools::locate` asks a
  candidate for both before it uses it, and its error says in one sentence what to install.
- `kiln` on Windows (the SDK's `kiln.exe`, for modders and server operators) has no Python of its own: it takes
  `KILN_PYTHON`, a `python\python.exe` beside itself, then `python3` or `python` on `PATH`. The Microsoft Store's
  placeholders in `WindowsApps` (App Installer's `python.exe` / `python3.exe` on a PC without Python, which answer
  with a pointer to the Store) are passed over without a word; a Python installed from the Store answers and is used.
  When none is usable, the error ends with the easiest way: python.org's embeddable 3.14 unpacked into that
  `python` folder, or `KILN_PYTHON`.

**To raise the pinned Python:** take the new version and the SHA-256 of "Windows embeddable package (64-bit)" from that
release's page on python.org, put both into `tools/package/fetch-python.sh` (`VERSION`, `SHA256`), run the script once
(it downloads, verifies, unpacks and checks that the package has `_zstd.pyd`: the cook tools need 3.14 or newer here),
then `python3 -m unittest tools/release/test_cooktools.py`. The release's check "kiln cooks a made-up game with the
cook tools it carries" runs the Linux `kiln` of the release folder with no checkout.

**Not checked by any test here:** the bundled Python actually cooking on Windows (the release's Wine checks run
`kiln.exe --version` and the launcher's `--selftest` only).

## Steps
One-time setup (frostdev.io):
1. On the VPS: `sudo mkdir -p /opt/frostdev-downloads/kiln/{updates,downloads}` and give the deploy user write access.
2. Install the `/kiln/updates/` and `/kiln/downloads/` locations from the site repository's
   `ops/public-site.nginx.conf` into the frostdev.io server block, then `nginx -t` and reload.
3. The Kiln page says "no downloads until it is": change it to link `https://frostdev.io/kiln/downloads/<version>/`
   (or the GitHub release) when you publish; that is a site change and deploy of its own.

Each release:
1. Commit and push the release commit (`main`). For a stable release, `VERSION` is `X.Y.Z-dev`.
2. `V=$(tools/release/version.sh dev)` (or `stable`).
3. `tools/release/release.sh $V --to-publish --notes docs/kiln/release-notes/$V.md --preflight-only` (a few minutes: the roadmap,
   the notes, the API gate, the agent API index and the doc gate, nothing built; for a stable release
   `KILN_API_BASELINE=<the last full release folder>/sdk/Kiln.Api.<its version>.nupkg` is required: "A stable release and
   the release before it"), then the same without
   `--preflight-only` → `~/Kiln-release/kiln-$V/`. All checks must say PASS. Read README.txt and RELEASE-NOTES.md, try
   the AppImage and the setup. When the build stops (a failure, a crash), fix what it says, commit if the fix is in the
   repository, and run the same command with `--resume`: it reuses what is done ("The preflight, and resuming a
   build").
4. `tools/release/github-draft.sh ~/Kiln-release/kiln-$V` → a draft release `v$V` with the files (flat names, its own
   SHA256SUMS). Check it on GitHub.
5. `tools/release/publish.sh ~/Kiln-release/kiln-$V --host <the web server's ssh name>`: it asks twice: to upload the files to
   frostdev.io, then to publish the draft and offer it (the manifests on frostdev.io, `updates-dev` on GitHub). No launcher is
   offered before the second yes. Launchers on that channel see it at their next check. Then the
   roadmap ("The roadmap" below): `roadmap.py ship $V`, the commit command for the source (run it), and
   `roadmap.py deploy` of the site checkout in `KILN_SITE_DIR` (default `~/Work/frostdev.io`). A roadmap failure
   prints `WARNING: ROADMAP NOT UPDATED` and the retry commands; the release itself stays published.
6. After a stable release: raise `VERSION` to the next `-dev` version.
7. The website's download page (`https://frostdev.io/kiln/download`, with the stable links `/kiln/download/windows`,
   `/linux`, `/deb`, `/server`, `/runtime`) lists every file of the release with its size and SHA-256. In the site
   repository: `node scripts/kiln-release-data.mjs ~/Kiln-release/kiln-$V --verify`, commit
   `src/data/kilnRelease.json`, deploy. Do it after step 5, so the files are there when the page names them.
8. Nexus Mods (optional): `python3 -I tools/release/nexus.py ~/Kiln-release/kiln-$V` shows what would go up (a dry
   run, GET calls only; release.sh runs it at the end when the key is there), then add `--publish` to upload. It
   uploads the Nexus build (nexus/), never the direct one. When an upload fails half way (a storage error), run it
   again with `--only` naming the kinds that are still missing: a kind that went up must not be uploaded twice.

### Publishing with `pipe`

`pipe` (`tools/pipe/README.md`, "A release") does steps 4, 5 and 7 as steps that look first, do only what is missing and are read back, so each command can be
started again after a break. What a person decides about a release is one file beside its notes, `docs/kiln/release-notes/$V.toml`
(`tools/release/release.example.toml`); hosts, folders and logins are in a private file that `KILN_RELEASE_PRIVATE` names (`tools/release/private.example.toml`).

1. `tools/pipe/pipe plan release:$V` before the build: is the data in order, what would be done, what can nobody take back.
2. After the build: `pipe run server-image --input release=DIR` makes the image folder, and `pipe run publish-ask --input release=DIR` asks every service once and changes nothing.
3. `pipe run release:$V --input release=DIR --input image=DIR --input symbols=DIR`: the checks, the receipt, and everything that nobody is offered yet. It ends with the `go` command.
4. `pipe go $V --receipt ID` publishes exactly the files of that receipt. `pipe status $V` says how far it is and what is open.
5. `pipe hold $V --reason "..."` stops it until `--lift`, as long as no channel names the release. `pipe undo $V` takes it back and says what can't be taken back.

The steps that publish start only through these commands: `pipe run publish`, or one of its steps by name, is refused, since nobody would have said go or signed off.
Publish one release with `publish.sh` or with `pipe`, not with both. `publish.sh` stays as it is until a release went out with `pipe`.

### The roadmap
Every release, minor patches (0.2.0-dev.29.N) and majors (0.2.0-dev.30) alike, moves on
<https://frostdev.io/kiln/roadmap>. Its source is `tools/release/roadmap/roadmap.json` in this repository (the site's
`src/data/kilnRoadmap.json` byte for byte; format and editorial rules in `tools/release/roadmap/README.md`).
1. **Before the build:** the release's entry is the first `upcoming` one (`"status": "next"`), with what ships, in
   player words. `release.sh $V` runs `roadmap.py check $V` before it builds anything: no entry, or another unreleased
   entry before it, stops a final build; a test build (`--beta`, `--worktree`) only warns. Release-notes bullets the
   entry doesn't seem to mention are warnings.
2. **At publish:** after the GitHub release and the frostdev.io downloads, `publish.sh` runs
   `roadmap.py ship $V` (released, dated with the GitHub publish time in New York; the next entry becomes `next`),
   prints the commit command for the source (commit it on the release branch, push it with the release), then
   `roadmap.py deploy "$KILN_SITE_DIR" --version $V` (`--yes` when publish.sh has it): in the site checkout it refuses
   a dirty tree, pulls origin main, stops unless the live revision (`ssh loothing-vps readlink
   /opt/frostdev-public/current`) is origin/main, writes the data (nothing to do when unchanged), runs `npm ci`,
   `npm run check`, `npm run build`, commits "Kiln roadmap: $V released", pushes, runs `ops/deploy.sh` and checks the
   page shows $V as released. `publish.sh --dry-run` runs the check and prints the ship and deploy commands.
3. **When it fails** (live site ahead of origin, a dirty checkout, a build error, GitHub without a date): the release is
   out regardless and publish.sh exits with the release's status; the closing `WARNING: ROADMAP NOT UPDATED` names the
   commands. By hand: `python3 -I tools/release/roadmap.py ship $V [--date YYYY-MM-DD]`, commit the source,
   `python3 -I tools/release/roadmap.py deploy ~/Work/frostdev.io --version $V --dry-run`, then without `--dry-run`. A
   deploy that failed after its push is retried by the same command (it deploys undeployed roadmap-only commits).
4. **Test builds** never touch the roadmap. The page has no "in beta" field: the next minor patch's `note` says it in
   words when wanted, edited by hand.

**Which site.** With nothing set, all of this works on frostdev.io. `KILN_SITE_DIR` alone names another checkout of it. To
publish to another site, set all four, in the environment or in `~/.config/kiln-release/site.env`
(`tools/release/lib/site-env.sh` has the rules):

    KILN_SITE_DIR=~/Work/example-site              # its checkout (or the site's folder in a larger repository)
    KILN_SITE_ORIGIN=https://site.example          # its Kiln pages: ORIGIN/roadmap, ORIGIN/announcements/<release>
    KILN_SITE_LIVE_HOST=web1                       # its server, as ssh knows it
    KILN_SITE_LIVE_LINK=/srv/site/current          # its live link there

`release.sh` and `publish.sh` stop before they do anything when the set is incomplete, a value is empty or malformed, or the
checkout is not that site's; `publish.sh` also when the site's live revision can't be read or is a preview build. Downloads,
update feeds, the API reference and the hosted MCP server stay where they are. By hand: `python3 -I
tools/release/roadmap.py where CHECKOUT --live` checks the same and changes nothing; roadmap.py reads the environment only,
not site.env.

Tests: `python3 -I tools/release/test_roadmap.py` (offline; git, ssh, npm and curl stubbed).

### The API history ledger
`managed/api-history.tsv` says which release first shipped every public API entry, and the mod API version of that
release. The agent API index and the "Since mod API 0.2.x" lines of the API reference read it. Tab-separated, one header
line, Unix newlines, sorted by `kind`, `project`, `entry`:

| Column | Holds |
|---|---|
| `kind` | `managed` or `native` |
| `project` | the assembly (`Kiln.Blocks`); native: the header under `native/core/abi` (`services/kiln_stations.h`) |
| `entry` | the exact line of `PublicAPI.Shipped.txt` / `PublicAPI.Unshipped.txt`; native: `<header>:<Table>:<row>`, a function-pointer row of a `Kiln*Api` struct |
| `release` | `0.2.0-dev.30.5` (`<=0.2.0-dev.26`: that release or an earlier one) |
| `mod_api` | `Kiln.Mods.ApiVersion` at that release, `0.2.14` (`<=0.2.1`) |

The record starts at the first release tag that has it: PublicAPI files at 0.2.0-dev.26, the native headers at
0.2.0-dev.10, so what stood there then is `<=`. Lines still in `PublicAPI.Unshipped.txt` have no row: they get
theirs when `promote` moves them. A beta tag is no release, and a line's row is never removed: a member made
experimental or forwarded keeps the row of its old line, and the new line (`[KILNX001]...`, `... (forwarded,
contained in ...)`) has its own, dated by the change. The `const Kiln.Mods.ApiVersion = "..."` line is not in the ledger
(every bump rewrites it).

- `tools/release/api-gate.sh promote --if-same-as <commit> --release $V` (release.sh does this after good checks) moves
  the lines and appends their rows, plus every native row of the released commit's headers that has none. Commit
  `managed/api-history.tsv` with the moved PublicAPI files, as release.sh's closing text says. Without `--release` the
  name is the release tag on the commit, else promote refuses.
- `tools/release/api-gate.sh history --check` exits 1 unless the ledger equals what the release tags say (no missing,
  extra or wrong row; needs the tags: `git fetch --tags`), is in canonical order and format, and has a row for every
  line of every `PublicAPI.Shipped.txt`. Rows of a release with no tag yet (promoted, waiting for its tag) are accepted
  when the record has their entries.
- `history --seed` writes the whole ledger from the tags (a few seconds, the same file every time); `history --append
  --release $V [--mod-api X.Y.Z]` adds the rows of a promote that did not run.

Tests: `python3 -I tools/release/test_apihistory.py`.

### The Gate's switch API (dev.32)
A mod is built for the Gate (its relative edits stack on the value beneath) when its manifest says `"gate": 1`, or its
`kilnBuild.api`, or a data-only mod's `apiVersion` floor, is at or above the Gate's switch API (DESIGN 3.3). Every
release before the Gate keeps its mods at generation 0 only while its mod API stays below the switch.

- **Checklist: the Gate switch API must equal dev.32 final's mod API** (the first release that ships the Gate). When a
  release without the Gate (a 31.x) takes that mod API first, move the switch past it before dev.32 final ships.
- It is written in six places that move together: `native/services/content/tests/gate_generation_cases.json`
  (`switchApi`, with the cases at and around it), `managed/Kiln.Host/GateGeneration.cs` (`SwitchApi`),
  `native/services/content/registry/stage_generation.h` (`kSwitchApi`), `crates/kiln-manage/src/manifest.rs`
  (`GATE_SWITCH_API`), `schema/kiln.mod.schema.json` (`kilnBuild.api`'s text) and `docs/kiln/modding/manifest.md`
  ("Built for the Gate"). `tools/gate/gate_check.py` (check.sh's
  gate stage) fails while they disagree and names the switch on its OK line; the three readers' tests run the cases.

### The agent API index, the doc gate and the drift checks
Three generated or gated things follow the public API from `tools/check.sh` to the release, so a gap stops at the commit
that makes it, and the release only repeats the check.

**The agent API index** (`agent/skills/kiln-modding/references/api-index/`, `tools/docs-site/api_index.py`) is generated from
the PublicAPI record, the XML docs of a Release build and the ledger above, and committed.
- `tools/check.sh` stage `index` regenerates it in memory from the build it made and fails when the committed copy
  differs (a changed API line, doc comment or ledger row makes it stale). The fix is the command the failure prints:
  `python3 -I tools/docs-site/api_index.py --xml <KILN_OUT>/dotnet/bin`, then commit.
- A line still in `PublicAPI.Unshipped.txt` (a native row without a ledger row) shows `upcoming`. Only the release that
  ships it may show its mod API, and the tree alone can't say which release that is (a branch that merged a tagged release
  before its promote commit has that release's mod API and lines of its own), so the generator takes it as an input:
  `--release-api X.Y.Z`, the commit's `Kiln.Mods.ApiVersion`. Until that release is promoted, its unshipped lines then
  carry X.Y.Z, and `INDEX.md` says it is the release form. `--check` compares with the form the committed `INDEX.md` names
  while the tree's mod API is that one, so `tools/check.sh` passes on a release commit too.
- `release.sh` runs the generator in its preflight, before the export (step "agent API index"), with `--release-api` and
  the mod API of the commit it builds (a `--resume` of the same commit takes the earlier run's pass). A release builds a commit, so when the index was out of date the release stops at once, says so, and
  wants the regenerated files committed (`skill: regenerate the API index`) before it runs again. After the checks,
  `promote` moves the Unshipped lines and appends their ledger rows; release.sh then regenerates the index once more from
  the same XML docs, in the plain form (the ledger has the release's rows now: the same marks, without the release form's
  line), and the closing text lists the API record, `managed/api-history.tsv` and the index as one commit (`api: ship the
  API of <version>`). Test builds (`--beta`, `--worktree`, `--launcher-only`) skip both runs and export the committed index.

**The doc gate**: every public type and member has an XML summary, a positional record has a documented property for each
parameter, and `undocumented-baseline.txt` is empty.
- `tools/check.sh` stage `docs` runs `tools/docs-site/record_params.py` (the compiler's CS1591 never asks for the
  properties of `record Pair(int Left, int Right)`; each needs a `<param name="Left">` on the record) and
  `tools/docs-site/build.sh --gate-only` (docfx metadata over the build's DLLs and XML docs, then `undocumented.py`
  strict). It takes about a minute and installs the docfx tool into `$KILN_OUT/tools` on first use (NuGet);
  `tools/check.sh --no-docfx` leaves the docfx half out when offline, and the last line says so.
- `release.sh` builds the modding site with `KILN_DOCS_STRICT=1`: `tools/docs-site/build.sh` fails before `docfx build` on a
  name that has no summary and is not in `tools/docs-site/undocumented-baseline.txt`. The baseline names nothing (it had
  4,777 names at dev.24): write the doc comment, do not add the name. `KILN_DOCS_STRICT=0` makes the gate a warning, only
  for looking at a tree that has gaps. That build runs in the preflight and beside the first compiles ("The preflight" above): a gap
  stops the release early, not after an hour (`--preflight-only` runs the gate alone).
- Not gaps (left out by `undocumented.py`, as the compiler leaves them out): a record's `Equals`, `GetHashCode`,
  `ToString`, `==`, `Deconstruct` and copy constructor, a delegate's constructor and `Invoke`/`BeginInvoke`/`EndInvoke`, the
  generated `Kiln.Ecs` types. Experimental (`[KILNX...]`) members are checked like any other.
- Tests: `python3 -I tools/docs-site/test_undocumented.py`, `test_record_params.py` and `test_build.py`; the release's side
  (one build, beside the first compiles; a gap stops it; whose site the folder gets): `python3 -I tools/release/test_release_gates.py`.

**The drift checks** (`tools/docs-site/drift.py`, `tools/check.sh` stage `drift`, a second or two, no build) hold the docs and
the skill to the code:
- `names`: every `Type.Member` in backticks (and in a C# code fence) of `agent/skills/kiln-modding/**` and `docs/kiln/**`
  is public API: a member, nested type or enum value of the type, an inherited member, a C# 14 `extension(...)` member or a
  classic extension method. Release notes, generated pages, schema pages and the `*-plan.md` design plans are not read.
- `versions`: a "since 0.2.0-dev.N", "dev.N+" or "mod API 0.2.N" mark before (or after) a backticked name must not be earlier
  than the ledger's first release of that name; a name still in `PublicAPI.Unshipped.txt` is later than every release.
- `facts`: `SKILL.md`, `references/setup.md` and `references/api*.md` pin no build or mod API older than the current
  `Kiln.Mods.ApiVersion` (`Kiln.Sdk/<version>`, a version on a "this release" line, "(0.2.N on dev.X)"), and
  `references/versions.md` has a row for the current mod API and for every mod API from its first row on.
- `map`: every repository page and sample `references/docs-map.md` names exists, every wiki page it names exists in
  frostdev.io's `src/content/kiln-wiki` (`$KILN_WIKI_DIR`; skipped when that folder is not there), and the skill's relative
  links, `#anchors` and `docs/kiln/...` pages resolve.
- A false positive (a sample name, a csproj name, a placeholder, a deliberate "do not do this" or "there is no such member"
  text) goes into `tools/docs-site/drift-allow.txt`, four tab-separated cells: check, name, file glob, reason. A real
  mistake is fixed in the text. An entry that matches nothing any more fails the check.
- `python3 -I tools/docs-site/drift.py [names|versions|facts|map] [--warn <check>]` runs it by hand;
  `python3 -I tools/docs-site/test_drift.py` tests it (`KILN_DRIFT_REAL=1` runs it over this tree too).

**The status page** `docs/kiln/status.generated.md` (`tools/docs-site/status-tables.py`) is the one generated page that
cannot be made from the repository: it reads the `kiln/state/capabilities.json` of a booted server (and a client boot) and
the `client-checks.json` ledger, which only a running Kiln writes. After a release's lab run, regenerate it from those
files (the command is in the page's own header) and commit it; release.sh's closing text names the step.

### Cutting a beta (a test build for the Discord testers)
A test build is a release folder of its own, built from a pushed commit like a release, that moves only the beta
channel. Nothing of it announces a release: no Nexus Mods build or upload, no notes page or download page entry, no
dev or stable manifest, no `updates-dev`, never GitHub's "latest", no API record promotion, and no SDK upload unless
asked (`publish.sh --sdk-site`, "A test build's SDK" below).
1. Commit and push. `VERSION` stays `X.Y.Z-dev`; the test build carries the version of the release it leads to:
   `V=$(tools/release/version.sh dev)` (the number the final build will have, or the one planned for it) and the next
   beta number `B` (1 for the first test build of `V`, then 2, ...; never reuse one).
2. `tools/release/release.sh $V --beta $B --to-publish` → `~/Kiln-release/kiln-$V-beta.$B/`. All checks must say PASS (a test
   build's checks: the folder has no nexus/ and only the beta channel's manifests, its files are signed for
   `$V+beta.$B`). The launcher has `KILN_LAUNCHER_CHANNEL=beta`, `KILN_LAUNCHER_BETA=$B` baked in (`build.rs`); its
   README.txt and RELEASE-NOTES.md say "test build". Try the AppImage: the header says "Beta $B".
3. `tools/release/github-draft.sh ~/Kiln-release/kiln-$V-beta.$B` → a draft pre-release `v$V-beta.$B` ("Kiln $V beta
   $B (test build)"), without the SDK files and the samples. `--dry-run` shows the command and the staged files.
4. `tools/release/publish.sh ~/Kiln-release/kiln-$V-beta.$B --host <the web server's ssh name>` (try `--dry-run`
   first: it prints every remote command and runs none): `downloads/$V-beta.$B/` and `updates/beta/latest.json` on
   frostdev.io, the draft published as a pre-release, the `updates-beta` pointer (created the first time). It refuses
   `--nexus` and a folder with another channel's manifest. For a test build of a release (1.0.0), add `--sdk-site` to
   publish its SDK ("A test build's SDK" below).
5. Tell the testers (the owner's channel on Discord; nothing in the tooling announces). Launchers following the beta
   see it at their next check.
6. **The first beta** (test build 1 of 0.2.0-dev.29): players on 0.2.0-dev.28 have no Beta choice, so the first beta is
   a download link: `https://frostdev.io/kiln/downloads/0.2.0-dev.29-beta.1/` (or the GitHub pre-release). Installed
   by hand over 0.2.0-dev.28 (the AppImage replaced, the setup run), it stays on the beta channel by itself (baked in),
   takes the copy from before the beta at its first start, and can switch back to the release in one click. From
   0.2.0-dev.29 on, the switch is in every launcher: Settings > Updates > Channel.
7. **The final build:** `release.sh $V --to-publish` as always. It also writes `updates/frostdev.io/beta/latest.json`, and
   publish.sh moves the beta channel to it only after reading and comparing both frostdev.io and GitHub beta manifests. A newer build on either host, an unreadable manifest or an invalid version preserves both beta pointers and produces a closing warning; the release itself still publishes. `--no-beta-channel` always preserves Beta. `--force-beta-channel` explicitly overrides missing/newer live evidence (unless `--no-beta-channel` is also supplied). These checks precede either pointer update; they do not serialize concurrent publishing processes.
8. **A bad test build:** publish the next beta number. Testers on the bad one are offered it; a switch back to the
   release always works.

Tests: `python3 -I tools/release/test_beta.py` (the build order, beta manifests, release.sh's `--beta`/`--channel`
handling, github-draft.sh and publish.sh dry runs on made-up folders signed with a throwaway key: a test build moves
only the beta channel and publishes no SDK unless asked, a release moves dev and beta, a file signed for another build
is refused), `python3 -I tools/release/test_beta_sdk.py` (a test build's SDK), `tools/release/e2e-update.sh --only beta`
(below).

#### A test build's SDK (1.0.0 on)
Mod authors build and test against a release while it is in beta. `release.sh 1.0.0 --beta N` packs the SDK as
`1.0.0-beta.N`: every `Kiln.*` package, their dependencies on each other, the templates' default, the examples and
`kiln` (the CLI) all carry that version, never plain `1.0.0`, so no NuGet cache ever holds a beta's package under the
release's number. The build stamp of Kiln.Api and the runtime bundle's version end `.beta.N`
(`1.0.0+20261222.0f0a3f6.beta.2`, `KILN_BUILD_BETA`), which a mod built with it records as `kilnBuild`. Such a mod
loads on later betas and on 1.0.0; kiln.log and the launcher's mod row say "built with 1.0.0 beta N; build it again for
1.0.0" (or "for beta M"), and if it fails on a missing or changed member, that is named as the likely reason.

`publish.sh --sdk-site` uploads the beta's whole `sdk/` to `downloads/1.0.0-beta.N/sdk/` and nowhere else. `/kiln/api/`,
the hosted MCP server's data, the roadmap and the site, the templates' default of the release and the API record stay as
they are; nothing goes to nuget.org, GitHub or Nexus Mods. Before anything is uploaded it refuses:
- a package, dependency, template default, example, build stamp or runtime version that is not the beta's own
  (`lib/beta_sdk.py versions`; release.sh's checks run it too);
- a word of the **private list** in a file name or in the content of anything in `sdk/` and `samples/`, archives opened
  (`lib/beta_sdk.py words`; the programs `sdk/kiln`, `kiln.exe` and `tools/`, which every release ships, are not
  searched). A hit is named by file and by the list's line number. release.sh warns about one at build time;
- no list;
- another SDK already under this number on the server (`lib/beta_sdk.py same`): one number is never two SDKs, because
  an author's NuGet cache keeps the first. A rerun of the same files goes on; anything else is beta `N+1`.

The private list is the release owner's own file, **never in the repository**: `~/.config/kiln-release/private-words.txt`,
or the file `KILN_PRIVATE_WORDS` names. One term a line, any case, whole words; a space or `-` in a term matches any run
of spaces, `-` or `_`, and a plural "s" matches. `#` starts a comment; `!phrase` allows that phrase, so a term inside it
does not count. `=term` matches only with the capitals as written: for a name that is also ordinary words, which the
SDK's own pages and code may use in the ordinary sense.

How a mod author uses a beta's feed and goes back: [mdk.md](../modding/mdk.md#a-test-builds-sdk).

**The build that goes to players: `--to-publish`.** A trial run of a commit is built by the same command as the
release, so nothing in it tells the two apart. Say it: `release.sh $V ... --to-publish` for the folder that will be
published, a test build for the beta channel (`--beta N`) included. Only the launchers of such a folder send the usage
counts ([app.md](app.md), "What the launcher sends"). Without the option they send nothing, README.txt says so, and
publish.sh warns: publishing such a folder harms nobody, the counts are only missing. It is refused with `--worktree`
and `--host-build`. A trial that turns out good becomes the release with the same command plus `--resume --to-publish`,
which builds the launchers and everything after them again. Tests: `python3 -I tools/release/test_worktree_guard.py`.

**Trial runs of the working tree.** `--worktree` builds the working tree (uncommitted and untracked files too)
instead of a commit, for test runs only: it needs an explicit `--out` that is not a release folder
(`tools/release/release.sh $V --worktree --out ~/Kiln-release/trial/kiln-$V --no-nexus`); without one, or with
`~/Kiln-release/kiln-*` or `~/Kiln-release` itself, release.sh stops before doing anything. Its README.txt says "a test build", it skips the Nexus dry
run, and github-draft.sh, publish.sh and `nexus.py --publish` refuse such a folder (its README.txt names no commit).
A release is always built from a commit: no `--worktree` (0.2.0-dev.28's real run had it, and its README.txt had to be
corrected by hand). Tests: `python3 -I tools/release/test_worktree_guard.py`.

**Trial runs and the NuGet cache.** NuGet keeps a package by id and version for good and never looks at its source
again. release.sh therefore restores into a private package cache, `<work>/nuget-packages` (or
`KILN_RELEASE_NUGET_PACKAGES`), never `~/.nuget/packages`, and removes the `kiln.*` packages of the version it builds
from that cache when it starts; its template check uses a scratch cache of its own. Anything else you build against a
release folder's packages, such as a mod tried against a trial's `sdk/` feed, needs the same care: a trial of
`0.2.0-dev.N` that reaches `~/.nuget/packages` leaves `kiln.*` `0.2.0-dev.N` there, and every later local build that
names that version (a mod on `Kiln.Sdk/0.2.0-dev.N`) restores the trial's packages instead of the published ones. Build
such a mod with a private cache (`NUGET_PACKAGES=$PWD/.nuget-trial dotnet build`), or give the trial another version
(`tools/release/version.sh dev 9999`). To clear a cache that already holds a trial's packages:
`rm -rf ~/.nuget/packages/kiln.*/0.2.0-dev.N` (`dotnet nuget locals global-packages --list` prints the folder).

github-draft.sh stages only linux/ and windows/ (the direct build) of the launchers, plus the runtime files: the server
pack as `kiln-server-<v>.zip`, and the systemd units as one `kiln-systemd-units-<v>.tar.gz` (GitHub replaces the `@`
in asset names, which template units need); publish.sh uploads the folder to frostdev.io
without nexus/ or updates/ (manifests are published separately), with a SHA256SUMS that lists the download files.

A hotfix stable release while a newer dev build is out: `publish.sh --no-dev-channel`, so dev users keep the newer
build. A bad release: publish a fixed, higher version; launchers never go back by themselves.

## Nexus Mods
`tools/release/nexus.py RELEASE_DIR` puts a release on the Kiln page (Enshrouded, mod 301; API v3, stdlib Python,
run it with `python3 -I`). Without `--publish` it is a dry run: it reads the page and its files and prints every
upload, file, version and changelog it would make. With `--publish` it does them. It never changes the page's
publishing status.

| File (kind) | Category | Name on Nexus | In the zip |
|---|---|---|---|
| `launcher-windows` | main | Kiln Launcher (Windows) | the Nexus build's NSIS setup (`nexus/windows/`), `nexus/README.txt` |
| `launcher-linux` | main | Kiln Launcher (Linux) | the Nexus build's AppImage (executable bit kept), `nexus/README.txt` |
| `launcher-deb` | optional | Kiln Launcher (Linux .deb) | the Nexus build's .deb, `nexus/README.txt` (the page description offers it) |
| `runtime` | optional | Kiln runtime (manual install) | the runtime bundle unpacked in `kiln-runtime-<v>/` (never the zip, below), kilnctl, kilnctl.exe, the Nexus `INSTALL-RUNTIME.txt` (`tools/release/templates/INSTALL-RUNTIME-nexus.txt`, its commands on the folder), the systemd units |
| `server` | optional | Kiln server pack | `runtime/kiln-server-<v>.zip` itself, not wrapped in another zip (it is the archive owners unzip into the server folder); skipped for a release folder without it, refused with `--only server` |
| `sdk` | optional | Kiln SDK (mod authors) | the nupkgs, kiln, kiln.exe, the vsix, kiln debug's Windows helper as `tools/debug-inspect/` (unpacked from `sdk/`, never `kiln-debug-inspect-<v>.zip`), `nexus/README.txt`; never `kiln-mcp-data-<v>.zip` (below) |

- **The launchers are always the Nexus build** (no self-update; "The two builds"). A release folder without nexus/ is
  refused for the launcher and SDK kinds. The zips carry `nexus/README.txt` (no self-update; new versions from the
  Files tab), never the folder's README.txt, which describes the self-update.
  Before any upload, `nexus.py` inspects each completed launcher zip with the same distribution-marker and updater
  scan as the release checks. A direct build copied into nexus/, missing identity or an unreadable package is refused.
- **Older versions:** a launcher's new version is created with `archive_existing_file: true`, so the version it
  replaces moves to the archived files (the runtime and SDK keep the default, false). The API has nothing else for
  older versions: no endpoint changes a version's category, hides or deletes it (`PUT /mod-files/{id}` only renames
  a file, `/mod-file-versions/move` and `move-to-new-mod-file` only reorder or regroup versions, quarantine is for
  Nexus moderation services). Versions uploaded before the Nexus build (0.2.0-dev.10 to dev.14 had the self-update)
  are archived or deleted by hand on the page (Files > Manage).

- Nexus takes archives (the API speaks of "the archive being uploaded" and repacks archives), so every file goes up
  as a zip, `kiln-<kind>-<version>.zip` (the runtime: `kiln-runtime-standalone-<version>.zip`), made in `RELEASE_DIR.nexus/`.
- **No archive inside an archive.** Nexus cannot scan one and holds the file in review: 0.2.0-dev.30.8's runtime file,
  which carried `kiln-runtime-<v>.zip` inside, stayed in review while every other file was available. So the runtime
  file holds the bundle unpacked: every entry of `runtime/kiln-runtime-<v>.zip` at the same name below
  `kiln-runtime-<v>/`, each checked against its `kiln-runtime.json` while it is copied (listed, size, sha256, nothing
  unlisted or missing, safe names, no links), modes by `bundle::executable` (the archive inspector 0755, the rest 0644;
  a zip whose modes say otherwise is refused). kilnctl takes that folder wherever it takes the zip
  ([bundle.md](bundle.md), "The unpacked folder"); the file's `INSTALL-RUNTIME.txt` is the Nexus template filled with
  the version and the runtime's version (from the checkout nexus.py runs in, like the description), while GitHub and
  frostdev.io keep the zip and `runtime/INSTALL-RUNTIME.txt`. A runtime folder needs the kilnctl of 0.2.0-dev.30.9 or
  later beside it: an older kilnctl takes only the zip, so nexus.py builds no runtime file for a release whose kilnctl
  or kilnctl.exe lacks the words its folder verify prints ("the folder holds nothing else"; re-uploading
  0.2.0-dev.30.8's runtime file is refused). Before any upload, and in the dry run, every zip is refused when an entry is an archive
  itself, by its name (`.zip`, `.7z`, `.rar`, `.tar`, `.tar.<compression>`, `.tgz`, `.gz`; not
  `System.Formats.Tar.dll`) or by its first bytes under any other name (zip, 7z, rar, gzip, xz, bzip2, zstd, cab, lz4,
  tar). `.nupkg` and `.vsix` are zips Nexus takes (the SDK file has always carried them and is available), and the
  launcher's `.deb`, setup `.exe` and AppImage are fine too, so none of them counts. The server pack is the archive
  itself and goes up as it is (its entries are checked the same way). The SDK file (0.2.0-dev.32's was refused for
  the two zips in `sdk/`) carries kiln debug's helper as the folder its zip is made from, `sdk/tools/debug-inspect/`,
  where `kiln` looks next to itself, and leaves `kiln-mcp-data-<v>.zip` out: `kiln mcp` downloads it from frostdev.io
  into the data folder's cache on first use ([mcp.md](../modding/mcp.md)); GitHub and frostdev.io keep both zips. An
  `sdk/` with the helper's zip but not its folder is refused.
- Uploads up to 100 MiB go in one part with their MD5 (`md5` in `POST /uploads`, `Content-MD5` on the `PUT`); larger
  ones use `POST /uploads/multipart` (S3 parts, their ETags, `CompleteMultipartUpload`). Then `finalise`, and the
  upload is polled until it is `available`.
- The first release creates the files (`POST /mod-files`); later releases add versions (`POST /mod-files/{id}/versions`).
  The file ids are kept in `~/.config/kiln-release/nexus-state.json`; without it, a file of the same name on the page
  is reused. The changelog goes to `POST /mods/{id}/changelogs` (the release notes). A version is uploaded once.
  What a run has put up is kept there too: when it broke off, run the same command again, and it goes on where it stopped.
  If the answer to a `POST` was lost, the page's number of versions tells whether it landed. A page that does not show it
  yet is asked again after ten minutes, and a number that fits neither stops the run for a person to look.
- The main files carry `update_mod_version`, so the page's version field (it says "1.0" until the first upload)
  becomes the release version. The API can't set that field on its own.
- `--sync-description` compares the page's description with `docs/kiln/launcher/nexus-description.bbcode` (the site
  stores line breaks as `<br />`; those are ignored); with `--publish` it replaces it (`PATCH /mods/{id}`, an
  experimental endpoint). The file is the one in the checkout nexus.py runs in (or `--description FILE`), not the
  release folder's: run it from a checkout at the release commit. A text that does not name the release's version
  (a text naming 0.2.0-dev.29.17 does not count for 0.2.0-dev.29.1) is refused before any API call (0.2.0-dev.29.2's
  first sync put 29.1's text up).
- The key: `NEXUS_API_KEY` in `~/.config/kiln-release/nexus.env` (chmod 600). It is sent only to the API host (over
  https), never to the storage URLs the uploads go to, and never printed or written.
- `--only launcher-linux,runtime` limits the files. Tests: `python3 -I tools/release/test_nexus.py` (a local mock of the
  API and storage: single part, multipart, polling, new file and new version, a file found by name, the description,
  the dry run, a missing key; the launchers taken from nexus/ with its README, `archive_existing_file` on the
  launchers' new versions only, a folder without nexus/ refused, the server pack uploaded as it is; the runtime file
  with the bundle as a folder that matches its manifest, no nested archive, a runtime zip that breaks its manifest
  refused, a zip with an archive inside never uploaded, also one renamed, no runtime file with a kilnctl that takes
  only the zip; the SDK file with the debug helper's folder and without the two zips, the helper's zip without its
  folder refused).
  `python3 -I tools/release/test_serverpack.py`: the server pack builder (only the server components, no .exe file, an
  .exe it has no rule for stopping the build, manifest paths and bytes, deterministic, safe names, tampered or unlisted
  files refused), also against the published dev.17 runtime zip when it is there (`KILN_SERVERPACK_RUNTIME`).
  `python3 -I tools/release/test_runtime_pack.py`: the runtime's download and its pin (the format, names and addresses,
  tampered files, the scan of a direct and a Nexus launcher, the folder's files).
  `python3 -I tools/release/test_linux_release.py` also checks the updater scanner and upload gate offline, using
  generated throwaway public keys (no release credentials, sockets or Docker daemon).

## Testing the self-update
- The Nexus build: `cargo test -p kiln-launcher-lib` (the library alone is the Nexus build: no self-update; the `update_*`
  commands answer `disabled` and refuse to install), `cargo test -p kiln-launcher --no-default-features` (the program: no
  updater key in its config, `--selftest` says `nexus`), `bun x playwright test tests/nexus.spec.ts` (browser mock `?dist=nexus`:
  no update word, notice, settings or Check now in the desktop and Deck UI, no `update_*` call, the "New versions:
  Nexus Mods" link in Settings, About and Deck Settings; the direct build unchanged), and the release checks above.
- `cargo test -p kiln-launcher-update`: source order and fallback, manifest parsing, versions and channels, bad and
  wrong-version signatures, sha256, install kinds (.deb is manual), against local HTTP servers with the real updater
  plugin on a mock app and a throwaway key (`selfupdate/testdata/`).
- `bun x playwright test tests/update.spec.ts` (launcher/, browser mock): the notice, skip, a .deb install, the game
  running, a failed download, Settings and About. `window.__kilnUpdateMock` drives it (`src/api/mockUpdate.ts`).
- `tools/release/e2e-update.sh`: two real AppImages (`0.2.0-dev.1001`, `0.2.0-dev.1002`) built with the QA features
  `dev-eval,update-test-feeds`, signed with a key made for the test, served by two local HTTP servers; scenarios:
  frostdev.io serves it, frostdev.io is down, frostdev.io serves a changed file, both serve a changed file. Each runs
  on its own X display with its own HOME, data dir and dbus session. `--only beta` (dev.29): a third AppImage, test
  build 1 of `0.2.0-dev.1003` (baked beta, signed for `0.2.0-dev.1003+beta.1`), on the feeds' beta channel: the
  release build chooses Beta in Settings, switches and restarts into the test build (the copy from before the beta is
  taken), then the Beta mark switches back to the older release with the copy put back; the AppImage's sha256 and the
  settings are checked at each step. It runs no game process.
- `bun x playwright test tests/beta.spec.ts` (browser mock): the channel names, both switches (Cancel, Switch now,
  Restart now, the restore choice), nothing to switch to, an install that cannot replace itself, the Beta mark, the
  Deck's Channel row and mark, the Play page's notices, and the Nexus build's link to the download page.
- Test feeds: debug builds and builds with the `update-test-feeds` feature read `KILN_UPDATE_FEEDS`
  (`name=url;name=url`, `{channel}` in the URL) and take it only when every URL is on the loopback interface. Release
  builds never read it. Plain http needs `plugins.updater.dangerousInsecureTransportProtocol` in a QA build's config.

### Beta rollback floor and startup commands
A published beta bakes `KILN_LAUNCHER_BASE_RELEASE`, derived from the same previous non-beta release tag used for notes/API checks. A missing or invalid tag stops the beta cut. The manifest's `kiln.baseRelease` is informational; the binary's baked value is authoritative. A downward switch refuses builds below this floor; a local beta without a floor links to downloads instead. The newer acceptable release advertised by the two feeds is the only version eligible for download; verification failure never falls back to a lower version.

`snapshot_status` returns `{phase, reasons, canContinue, holders, noAnswer}` while data writers are held (phase `elsewhere`: another launcher holds the data folder, never a beta copy problem; app.md "Kiln Launcher is already running"); `snapshot_continue` records an explicit opt-out after a failed first-beta copy. Recovery of an existing restore journal cannot be skipped. `UpdateStatus.restoreRequested` is the accepted backend choice, retained when the dialog closes; `beforeBetaWarning` lists a recorded opt-out's reasons. The dialogs tell beta users to install its game runtime when the launcher offers it after the restart (Play's channel notice has a Runtime button; the Deck's Home has Update Kiln), and explicitly explain the manual runtime reinstall for dev.28.

A planned switch records an intent, not proof that the release ran. A release from dev.29 onward acknowledges its actual start before any writer runs; only then may the next beta capture a new copy. Dev.28 cannot acknowledge this marker, so re-entering Beta after it conservatively retains the earlier complete copy (the restore choice displays its original date). This also prevents a canceled Windows installer followed by a different beta from replacing the original copy with beta data.
