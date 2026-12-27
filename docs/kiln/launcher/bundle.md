# Kiln runtime bundles and the installer

The runtime bundle is how Kiln reaches a game folder outside the repository: the launcher, `kilnctl deploy --bundle`
and `kilnctl client install` all install the same zip with `kiln_manage::install`. kilnctl also takes the bundle
unpacked into a folder ("The unpacked folder", below). Format contract: contracts.md 5.6 and 5.7
(`schema/kiln-runtime.schema.json`, `schema/install-receipt.schema.json`).

## Building one
```sh
tools/package/package.sh [--out dist] [--no-build]      # = stage.sh + kilnctl bundle create (+ verify)
tools/package/stage.sh <stage dir> [--no-build] [--allow-missing]  # build (like deploy-server.sh) and lay the components out
kilnctl bundle create <stage dir> --out dist [--git SHA] [--epoch S]
kilnctl bundle verify dist/kiln-runtime-*.zip
tools/package/parity.sh dist/kiln-runtime-*.zip [--samples]   # bundle install == deploy-server.sh tree (diff -r)
tools/package/fetch-dotnet.sh [--check]                 # the pinned .NET runtime in .cache/dotnet-win-x64/
```
`KILN_OUT` (default `.out/package`) holds the build. The zip is
`kiln-runtime-<VERSION>+<yyyymmdd>.<git>.zip`; `<yyyymmdd>` and every entry time come from the commit time
(`SOURCE_DATE_EPOCH`, default `git log -1 --format=%ct`), `<git>` from `KILN_GIT` / `git rev-parse --short=7 HEAD`.
Entries are sorted bytewise, deflate level 6, mode 0644, Unix "made by", no extra fields: the same staging folder
gives a byte-identical zip (checked: two runs, same sha256). A dirty tree still says the HEAD commit (package.sh warns).

### The staging folder
```
<stage>/kiln-runtime.json          the manifest without files[] (+ "config": ["kiln/kiln.json"])
<stage>/<component>/<game-relative path>
```
`kilnctl bundle create` walks every component folder, hashes the files (sha256, size), marks the `config` ones and
writes `files[]` sorted by path. A path in two components, an unknown component folder, a symlink or an unsafe name
is an error, and so are two paths Windows would take for one (they differ only in case, or one file is a folder of
another path): every reader of a manifest refuses them (`bundle::validate`).

### Components (what stage.sh writes)
| Component | Sides | Default | Files |
|---|---|---|---|
| `core` | server, client | yes | `dinput8.dll`, `kiln/kiln-core.{dll,pdb}`, `kiln/services/*.{dll,pdb}`, `kiln/host/Kiln.*`, `kiln/dotnet/**` (pinned .NET 10.0.14 win-x64), `kiln/kiln.json` (config), `kiln/compat-rules.json` (Kiln's shipped compat rules, `native/core/compat-rules.json`; not config: every update replaces it, the player's own rules live in `<configDir>`), Kiln's plugins other than kiln-emf and kiln-greeneye |
| `sigdb-server` | server | yes | `kiln/sigdb/server.json`, `server.d/*.json`, `builds/server/*.json`, `mods/server/*.json`, `engine/server/*.json` (kiln.engine's exact-build profiles, read at start; no compiled fallback since 0.2.0-dev.32.15) |
| `sigdb-client` | client | yes | `kiln/sigdb/client.json`, `client.d/*.json` (`tools/sigport/sides.py compose client`), `builds/client/*.json`, `mods/client/*.json`, `engine/client/*.json` (as on the server) |
| `admin` | server (client: optional) | server only (`sides: ["server"]`, `optionalSides: ["client"]`) | `kiln/mods/kiln-admin/{Kiln.Admin.dll,.pdb,kiln.mod.json}`. Optional on a game client since 0.2.0-dev.32.37: see "Kiln mods in runtime parts" |
| `emf` | server, client | yes | `kiln/plugins/kiln-emf.{dll,pdb}` and `kiln/plugins/emf-lua/` (source-built Lua host, manifest, licenses and source pointer) |
| `eml` | server, client | yes | `kiln/plugins/kiln-eml.dll` (GPL-3.0, `gpl/kiln-eml`) + `kiln-eml.LICENSE.txt`, `kiln-eml.NOTICE.txt` |
| `shroudforge` | server, client | yes | `kiln/plugins/shroudforge/**`: ShroudForge's runtime (GPL-3.0, `third_party/shroudforge`), its notice, source pointer and licences; `profiles/enshrouded/<side>/` also gets `sigdb/engine/<side>/*.json` of both sides over the fork's catalog (one profile per exe, stage.sh checks) |
| `enshwick` | server, client | yes | `kiln/plugins/enshwick/{enshwick.dll,enshwick.tag,LICENSE.txt}`: Enshwick's own loader (MIT), built from the pinned tag and commit by `native/plugins/enshwick/tools/build-runtime.sh` (`enshwick.tag`: that tag, then the commit); kiln-enshwick runs it when the game has no `mods/enshwick/enshwick.dll` |
| `greeneye` | server, client | yes | `kiln/plugins/kiln-greeneye.{dll,pdb}`: runs Greeneye Loader mods. Its own part so players can leave it out (some antivirus tools flag the DLL; Kiln works without it). Bundles before it had the DLL in `core`: an update moves it into this part (a new default), turning the part off removes the file, and updates keep it off (`runtime.deselected`) |
| `samples` | server | no | `kiln/mods/hello/`, `kiln/plugins/kiln-native-hello.dll` |

A component's `default` holds on every side in its `sides`. `optionalSides` (0.2.0-dev.32.37) names more sides on which
it is offered but never installed by itself: the player ticks it, or the launcher adds it for a mod that needs it
(`RuntimeComponent::is_for` / `is_default_for`; Kiln.Admin's staged updates; `serverpack.py` takes only `sides`). It must
not repeat a side of `sides` (`bundle::validate`). The two lists are kept apart on purpose: a reader from before the field
(a launcher, kilnctl or Kiln.Admin of 32.36 or older given a newer runtime zip) sees only `sides`, so the component stays
exactly what it was there, and the admin part never lands on a client by default. The launcher's `BundlePart` gives the
union as `sides` and the component's own `sides` as `defaultSides` (`isDefault`, launcher/src/shell/parts.ts).

Kiln runs every engine's mods, so every compatibility plugin is installed by default on both sides: the
`native/plugins/*` plugins (in `core`, kiln-emf in `emf`, kiln-greeneye in `greeneye`), kiln-eml, the ShroudForge runtime and Enshwick's loader.
stage.sh stops, naming the part, when any of them (or a service, Kiln.Admin, Kiln.Game, the samples) fails to build;
`--allow-missing` (local dev staging only, refused when `KILN_RELEASE_BUILD=1`) warns and leaves it out instead.
`tools/release/lib/plugins.py check` checks that a stage or a runtime zip holds every plugin file in a default
component for both sides; stage.sh runs it, release.sh runs it right after `bundle create` and again in its checks.

The rsync filters are deploy-server.sh's (services `*.dll|*.pdb`, host `Kiln.*`, mod folders without the shared
`Kiln.*`, `*.deps.json`, `*.runtimeconfig.json` except the entry assembly and exports), except that lab-only services
stay out of the bundle: `kiln-labbot` (bot players on lab servers) is deployed to labs only. Other mod folders in
`$KILN_OUT/mods` are not bundled (stage.sh warns). `abi` comes from `KILN_ABI_VERSION`, `api` from
`Kiln.Mods.ApiVersion`, `profileReader` from `KILN_PROFILE_READER` (`native/core/src/profile.h`: the profile.json
forms the core reads; the launcher writes Copy mode's `../mods/` and `../greeneye/` paths only for a runtime that
declares 2 or more), `dotnet` from the runtime folder, `builds` from the verified records in `sigdb/builds/`.

### The .NET runtime
`fetch-dotnet.sh` pins `dotnet-runtime-10.0.14-win-x64.zip` by the sha512 Microsoft publishes in
`builds.dotnet.microsoft.com/dotnet/release-metadata/10.0/releases.json`. A cached `runtime.zip` with that hash is used
as it is; otherwise it downloads from `builds.dotnet.microsoft.com` and checks the hash. `root/` is the unpacked zip
(what deploy-server.sh, client.sh and stage.sh copy).

### EMF's Lua host
`tools/package/stage.sh` and `tools/deploy-server.sh` build `emf-lua` (`native/plugins/emf/lua`) and stage `bin/emf-lua/`
(`lua.dll` 1.45.0 and `mod.json`) with `EMF-LICENSE.txt`, `Lua-LICENSE.txt` and `SOURCE.txt` into `kiln/plugins/emf-lua/`.
The host is not a game drop-in and does not install EMF's own loader or any script mod. `tools/package/stage-emf-lua.py`
is deprecated and kept only for `KILN_EMF_LUA_ARCHIVE` test comparisons against the pinned EMF 0.6.23 archive.

## Installing (kiln_manage::install)
`install(dirs, game, bundle, options, progress)`, `bundle` a zip or an unpacked folder; the CLI: `kilnctl bundle install`,
`kilnctl client install`, `kilnctl deploy <instance> --bundle`.
1. The folder has the side's exe (`enshrouded.exe` client, `enshrouded_server.exe` server).
2. Refuse while the game runs (`proc::find_game`: Wine comm + argv[0]/cwd, Windows image path) with `game_running`,
   and while Steam updates or validates it (`appmanifest_<app>.acf` StateFlags in the recorded library, in
   `<lib>/steamapps/common/<dir>/../../`, or in the folder for SteamCMD installs) with `steam_updating`.
   An update Steam has only queued does not count; it holds while Steam downloads, checks or applies one
   (`steam::is_updating`).
3. `bundle::verify`: every entry's size and sha256, no entry outside `files[]`, no `..`/absolute/backslash/drive
   names, no symlink entries (a folder: no link, FIFO or other special file either).
4. Components (`install::resolve_components`), plus what they `require`; the selection must include `dinput8.dll`:
   - `options.components` (the player's explicit choice, `--components`): exactly those. The bundle's defaults for
     the side that it leaves out are recorded as turned off in the receipt's `runtime.deselected`. Except `greeneye`:
     `core` brought kiln-greeneye.dll until it became a part of its own, so a list that names `core` but not
     `greeneye` keeps it, unless `options.without` (`--without`; the launcher sends the parts the player unticked and
     "Install without GreenEye support" sends `greeneye`) names it or `runtime.deselected` already has it.
   - `options.without` and no list: the automatic choice below less those parts and the parts that require them,
     recorded as turned off (`kilnctl bundle install --without greeneye`).
   - `options.add` (0.2.0-dev.32.37): parts added to whichever choice this is, with what they require; they stop
     counting as turned off. Play sends the parts a switched-on mod needs ("Kiln mods in runtime parts").
   - none, no receipt: the defaults of the side.
   - none, a receipt (update, reinstall, rollback, `deploy --bundle`): the installed components the bundle still has
     for the side, plus every default of the bundle not in `runtime.deselected`. So a component that is new, or
     became a default, goes in on the next update unless the player turned it off; a component the bundle lacks
     (rollback) is left out, not an error.
   - `runtime.deselected` carries over (opt-outs of components a bundle lacks too, so a rollback and the next
     update keep them off). An explicit choice keeps earlier opt-outs of unselected parts even when they are now
     optional or on the other side. Requirements take precedence for the current install; an automatic update
     does not erase the opt-out, so the part stays off again when no longer required. `deploy --bundle --samples`
     adds samples to the automatic selection under the install lock; it does not replace the player's selection.
     A receipt without `deselected` (written before 0.2.0-dev.19) holds a plain list that records no
     choice: nothing counts as turned off, so the defaults it lacks go in. The 0.2.0-dev.18 update froze every
     player's earlier list this way (the launcher and the installer passed the receipt's list back as the choice)
     and skipped eml, shroudforge and enshwick.
5. Stage the planned files into `kiln/.staging-<random>/new/` (hash checked while writing). Stale `.staging-*`
   folders of an interrupted install are deleted first.
6. `dinput8.dll` by `pe::classify_proxy`:

   | Found | Action | `replaced[]` |
   |---|---|---|
   | nothing | - | - |
   | our previous install (receipt sha256) | replaced like every receipt file | - |
   | another Kiln proxy | backed up, replaced | `kiln`, `replaced` |
   | ShroudForge | refused (`refused`) unless `switch_from_shroudforge`; then `dbghelp.dll`, `dinput8.dll`, `winmm.dll` are backed up and moved away, never chained | `shroudforge`/`file`, `backed-up` |
   | EMF's loader / an unknown proxy | backed up, moved to `kiln/chain/<emf\|unknown>-dinput8.dll` (`-2`, `-3` ... when taken by other bytes), `chain.ini [chain]` line added | `emf`/`unknown`, `chained`, `chainPath` |
   | a Wine builtin copied into the folder | backed up and removed, not chained | `file`, `backed-up` |
   | not a 64-bit DLL | refused | - |
7. Every other file. A path the previous receipt lists is ours (a hand-edited one is copied to the backup before it
   is overwritten, but it is no original). Every other path that already exists is recorded: the bundle's exact bytes
   or a config file (`kiln/kiln.json`, installed only when missing) as `adopted` (left in place, no backup), other
   bytes backed up as `replaced`. Backups go to `kiln/backups/install-<yyyymmddThhmmssZ>/<path>`, mirrored to
   `<data>/backups/install/<installId>/`. A Kiln folder deployed by deploy-server.sh or client.sh is thus adopted
   file by file, and uninstall gives it back unchanged.
8. Files move into place (rename from staging; the previous file waits in `staging/previous/`), `dinput8.dll` last.
   Any failure undoes every step in reverse (files, moved proxies, chain lines); the backups stay. When the undo itself
   cannot put everything back, the error says what is left and where, is never `canceled`, and has `detail.halfInstalled: true`:
   the game has neither the Kiln it had nor the new one whole. The install marks the folder (`kiln/.install.changing`, with
   the receipt's SHA-256 as it began) before its first change and removes the mark when it ends whole or is undone whole,
   so a launcher closed or crashed meanwhile leaves the same state. Until an install goes through (a receipt written since),
   every start with Kiln and every start of a local server there is refused with `refused` and `detail.halfInstalled`
   (vanilla still starts), `InstallState.halfInstalled` is set and Runtime offers Repair (a server's refusal names the
   server's own Install Kiln or Update Kiln instead, and kilnctl's deploy for a kilnctl instance). A kilnctl instance's `kilnctl run`
   refuses too, so `kilnctl start`, the `kiln@` unit and its restarts, the control port and the Docker image do (kilnctl
   names `kilnctl deploy <name> --bundle <zip>`; the Docker image installs Kiln again at its next start, the receipt's
   version when the update feed cannot be reached, its release is older or `UPDATE_ON_START=false`, never an older one). A start without Kiln
   (`KILN_DISABLE=1`, as Vanilla) is not refused.
   An install that fails or is canceled over such a folder says `detail.halfInstalled` too: undone, the folder is as the
   earlier one left it. The game's own start from Steam's library, without the launcher, does not read the mark.
9. Upgrade: an `adopted` file the new bundle changes is backed up first and its record becomes `replaced`. Files of the
   previous receipt that the new bundle no longer has are deleted only when unchanged (empty folders below `kiln/` go
   too); an adopted one stays, a replaced one gets its original back; changed ones stay and are reported.
10. The standard folders (`kiln/{host,mods,plugins,services,logs,control,data}`, `kiln/sigdb/builds/<side>`,
    `kiln/sigdb/<side>.d`) exist, as deploy-server.sh creates them.
11. The receipt `kiln/.install.json`, last and atomic. `installId` = the previous receipt's, else the install's
    path-derived UUID (`game::install_id_for`), so a folder's id does not change; `installed` stays, `updated` is set
    on upgrades, `replaced[]` accumulates (the oldest record per path is the original). Then
    `<data>/installs/<installId>.json` (`game::write_record`).

`status` reports the receipt, the current proxy class, the files changed since (size mismatch, else sha256 cached by
size+mtime per process; a missing file counts), `missingFiles` (since 0.2.0-dev.29.18: the changed files that are not
in the folder at all, such as a DLL an antivirus removed; Runtime offers Repair, the same bundle again, for them) and
a newer bundle in `<data>/runtime/` for the side.

## Kiln mods in runtime parts
A part installs a Kiln mod when its files hold `kiln/mods/<folder>/kiln.mod.json` (`runtime_parts::folders`): today the
`admin` part, Kiln.Admin (`kiln/mods/kiln-admin`, `side: "server"`). Kiln.Host loads the kiln/mods folders the install
receipt lists whether or not the profile has Kiln drop-ins on (they are Kiln's, not the player's drop-ins:
Kiln.Host's Mods.cs `DropinFolders` and `RuntimeModFolders`; `runtime_parts::owned`), so on a game client it runs only while the client
hosts its own world (a solo game included), like every server mod (docs/kiln/client.md, "Mods and sides"), and never in
the menu or in another player's world.

**Which side gets it.** A dedicated server gets the admin part by default. A game client did not get it at all before
0.2.0-dev.32.37 (`sides: ["server"]`); since then it is offered on a client but not installed by itself
(`optionalSides: ["client"]`): Kiln.Admin opens a KAP/1 listener on 127.0.0.1 only (a free port, HMAC handshake keyed by
`kiln/data/kiln-admin/admin-token`; a loopback listener brings no firewall prompt), writes a file bridge under the game
folder (`shroudforge/exports/emberwatch`) and its state about once a second, and most players never need any of it.
Its staged updates are refused on a client (`update_stage`/`update_remove`/`update_rollback`: `Staging.ServerOnly`). Nothing in Kiln's runtime needs Kiln.Admin: Kiln's own chat commands (`/creative`, `/build`, `/noclip` ...) are its
services'. What needs it is a mod that depends on `kiln-admin`, Kilnwarden first (its panel and its in-game window,
"Set up hosted access" included). Kiln.Admin also brings `/team` and the admin pages' zones, protected bases, PvP,
spawners and raids to a world that runs it.

**How a client host gets it.** The launcher adds the part when a switched-on mod needs it, not the player:
- `profile_resolve` with a game (`resolve_preview_in`) lists the parts the game lacks that a switched-on Kiln mod needs
  in `ResolvePreview.runtimeParts` (`runtime_parts::needed`: a dependency that is not optional, of a switched-on mod or of
  a part's mod needed that way, that no switched-on mod provides; the part must be in the game's installed bundle in
  `<data>/runtime/` and be for the game's side; a client whose server mods do not start with its world, kiln.json
  `mods.hosted: false`, needs none for its server mods). The part's mod counts as there in the preview, so the Library no
  longer says "Needs kiln-admin *" for Kilnwarden on a client.
- Play (`partsFirst`, launcher/src/shell/play.ts, after a switch back and before the start's other steps) installs the
  game's own Kiln version again with `InstallOptions.add` = those parts: the ordinary install from the zip already in
  `<data>/runtime/` (no download, so offline too, and a Nexus launcher that never updates itself works the same), its
  receipt, backup and refusals. A notice says it while it runs and when it is done. When it fails, the start stops with
  the reason (the mods that need the part would otherwise start half set up).
- The Runtime page's install dialog lists the part as optional on a client; ticking it there works as well, and updates
  keep it (it is in the receipt).

**Drop-ins count too.** Kiln.Host resolves kiln/mods drop-ins together with the profile's mods (Kiln.Host's `BootCandidates`, managed/Kiln.Host/BootPhase.cs),
so the preview with a game does as well: each `kiln/mods/<folder>` with a kiln.mod.json, no `.disabled`, an id the profile
does not list, that Kiln.Host loads (every such folder while the profile has Kiln drop-ins on; with them off, only the
receipt's own) is a candidate that can provide a dependency, and goes through the same resolver, so a drop-in out of a
dependency's range or for another API fails it as in the game.
Drop-ins and parts' mods are never rows of the preview (`kiln.order`, `kiln.rejected` and `withWorld` leave them out).
A `.kiln` package in kiln/mods is not read by the preview (its manifest is inside the zip).

**A hand copy of a part's folder.** The runtime owns only what its receipt lists (steps 7 and 9): an update or Repair
deletes a receipt file the new bundle no longer has (when unchanged), and never touches anything else. So a
`kiln/mods/kiln-admin` that was copied into a client by hand (from a server pack, or left by a source-built install
script) is not the runtime's: Repair leaves it, and it keeps loading (it is a drop-in) whatever Kiln version it came
from. The found scan marks it (`FoundMod.partCopy`: the part's name, when the receipt does not have that part and the
folder's kiln.mod.json says the part's mod id), and the Library's game-folder row says "Kiln's admin part, copied in by
hand" with what that means, instead of only "Loads from the game folder". When the part is installed (Play for a mod
that needs it, or Runtime), step 7 takes the folder over like any existing file: the bundle's bytes are adopted, other
bytes are backed up (`<data>/backups/install/...`) and replaced by this Kiln's; files of the copy the bundle does not
have stay. A folder there that holds another mod (another id in its kiln.mod.json, or files without a readable id) is the
player's own: the install is refused with `conflict`, naming the folder and the id, and nothing in it changes
(`runtime_parts::refuse_foreign_folders`). Once installed, the part's folder is Kiln's: the found scan leaves it out.

Tests: `crates/kiln-manage/tests/runtime_parts.rs` (defaults per side, `optionalSides` validation, an older reader's
view, Kilnwarden on a client host through Play's install, an optional dependency, `mods.hosted: false`, game-folder
drop-ins as providers, the installed part with Kiln drop-ins off, a hand copy named, left by Repair and replaced by the
part, a player's own mod in the folder refused, the core's version), launcher/unit/runtime-admin-part.test.ts,
Kiln.Host.Tests `Kiln_components_follow_kilnctls_upgrade_rule` and `Dropins_false_still_loads_the_runtimes_own_part_mods`.

## The core's version
`kiln/kiln-core.dll` carries `KilnCore/1 <version>` (native/core/src/core_version.h: `kVersion` is the marker's tail, so every
use keeps it in the DLL), as `dinput8.dll` carries `KilnProxy/2 <version>`. `status` reports it as
`InstallState.coreVersion` (`pe::core_version`; for a core from before the marker, the receipt's version less its
`+build` metadata while the file is the receipt's), and Runtime's load chain shows it for kiln-core.dll. Before 0.2.0-dev.32.37 that step showed the last
start's `boot.json` version: right after an update that had not been started yet it read "Kiln 0.2.0-dev.32.32" beside
"Kiln proxy 0.2.0-dev.32.36", which looked like a stale core (a mod author's report on 32.36; the 32.36 runtime's core
says 0.2.0-dev.32.36). Now the last start's version appears only when it differs ("Kiln X (the last start ran Y)"), and
a proxy and a core of different versions in the game turn the step red with a banner that offers Repair (build metadata
does not count: `install::versions_differ`, the launcher's `coreStep`, so a local build's `0.2.0-dev.32.37.local` markers
against its `0.2.0-dev.32.37.local+<date>.<git>` receipt are no mismatch; a local build is the current release plus `.local`,
docs/kiln/building-on-linux.md). `tools/release/lib/plugins.py check` (release.sh and checks.sh, on
the runtime zip) fails a runtime whose proxy or core marker is missing or is not the manifest's `kiln` version (the
bundle's `version` without its `+build` metadata); a stage folder, which has no `version` yet, is not held to it. The
server pack and the Docker images are built from that zip's bytes (`serverpack.py` checks every file's sha256 against
the manifest), so the check covers them too.

## The unpacked folder
A folder with `kiln-runtime.json` at its root is a bundle too: what unzipping the bundle gives. The Nexus Mods runtime file
carries it as `kiln-runtime-<version>/` (`tools/release/nexus.py`; Nexus cannot scan an archive inside an archive and
held 0.2.0-dev.30.8's runtime file, which had the zip inside, in review). `bundle::read`, `verify` and `extract`, so
`install`, take either form through one set of checks (`Source`: the zip's entries or the folder's names, walked without
following links):
- every file `files[]` lists is there, with its size and sha256, read through the same checked copy (staging checks
  them again while writing);
- nothing else is in it but `kiln-runtime.json` (empty folders are fine, as a zip's folder entries are). Files a system
  or file manager adds (`.DS_Store`, `._*`, `__MACOSX/`, `Thumbs.db`, `ehthumbs.db`, `desktop.ini`) are refused like
  every other unlisted file, with a message that says what they are: a check that let some names through would let them
  through anywhere, and deleting one is easy;
- `safe_rel_path` (the zip-slip guard) for every name; a name that is not UTF-8 is refused;
- a link (file or folder, also one swapped in after the check: each file is opened without following one, the folders
  on its way are checked again) or a FIFO, socket or device is refused, never opened;
- file modes are never read, as a zip's are not: the archive inspector (`bundle::executable`) gets 0755 when staged.

The receipt is the zip's, files and `replaced[]` alike, and uninstall restores the same, except `runtime.sha256`: the
sha256 of the bundle zip, absent for a folder (there is no zip; `kiln-runtime.json` pins every file). The launcher
keeps zips in `<data>/runtime/`: `bundle::import` refuses a folder (`unsupported`) and `list` skips one named like a zip.
Tests: `crates/kiln-manage/tests/bundle_folder.rs` (a good folder, a missing file, other bytes, an extra file and OS
leftovers, links and a FIFO, unsafe names and a manifest path out of the folder, install and uninstall from the folder
equal to the zip's, import refused).

## Uninstall and rollback
`uninstall` (refused while running/updating): checks first that every original (the oldest `replaced[]` record per
path, `adopted` ones excepted) can come back from its chain file or backup with the recorded sha256; then deletes the
receipt's unchanged non-config files that were not there before (adopted files stay), removes the `[chain]` lines it added, puts the originals back (a displaced proxy is moved back,
others copied from the backup) and verifies each sha256, removes the receipt. `kiln/` stays (mods, configs, data,
logs, backups). `rollback(version)` installs a bundle from `<data>/runtime/` with the player's parts (step 4, no
explicit choice). `status` lists `missingParts`: parts absent from the receipt that reinstalling the installed bundle
(when it is in `<data>/runtime/`) adds: defaults not turned off and transitive requirements, including optional or
turned-off parts required by another selected part. Runtime shows them and offers Reinstall.

## Verified
- Two `bundle create` runs: byte-identical zip (365 files, 205 MB unpacked).
- parity.sh: 344 files equal to deploy-server.sh's tree (348 with samples, admin and emf present).
- `kilnctl deploy mylab --bundle`: a lab boots (`boot complete`, verified build, SimStep hooked,
  kiln-admin loaded, world Run).
- Client copy with EMF's real loader: chain entry, backup, receipt; upgrade (obsolete file gone, edited kiln.json
  kept, same installId); uninstall: byte-identical folder outside `kiln/`. The receipts, `kiln-runtime.json`,
  `profile.json`, native state and generated `native.json` validate against `schema/*.schema.json` (ajv).
- The 0.2.0-dev.30.8 runtime as nexus.py lays it out for Nexus (`kiln-runtime-<v>/`): `kilnctl bundle verify` passes
  on the folder and the zip; `deploy --bundle`, `bundle install` (a server folder) and `client install` from each into
  scratch folders gave the same trees (633, 633 and 648 files, the archive inspector 0755) and receipts (but
  `runtime.sha256`), and uninstall gave every folder back as it was.
- Tests: `crates/kiln-manage/tests/install.rs` (determinism, tamper, zip-slip, EMF/unknown/Kiln/ShroudForge/not-DLL,
  upgrade, uninstall, rollback, steam_updating, game_running, a pre-deployed identical kiln/ tree adopted and given
  back byte-identically, also across an upgrade), Linux and Windows (cargo xwin + Wine).

## The bundle a launcher ships
A launcher and its runtime belong together, one to one. A release's direct launchers (frostdev.io, GitHub) carry no
runtime: they download theirs ("The runtime a direct launcher downloads", below). The Nexus Mods launchers carry it and
never download one.

`tools/launcher/build-{linux,windows}.sh` put one bundle in the app's resources as `runtime/kiln-runtime.zip`: `--runtime ZIP`, or one
built from the tree with `tools/package/package.sh`; `--runtime none` ships none. At start a launcher that carries one copies it into
`<data>/runtime/` unless that version is already there (`bundle::import_shipped`), so Play's **Install Kiln** works with no download.
A launcher update with a newer bundle shows **Update** on Runtime. A dropped zip still works, for rollback or a test build.

## The runtime a direct launcher downloads
Cargo feature `runtime-fetch` (a default of the launcher, off in the Nexus build together with `self-update`:
`tools/launcher/shipped-runtime.sh` `nexus_features`). Without it the download code, the addresses and the pin are not
compiled in.

**The pin** (`kiln-runtime-pin.json`, `kiln_runtime_fetch::runtime_pack::RuntimePin`) is made from the finished runtime zip and
baked into the launcher by `launcher/src-tauri/build.rs` (`KILN_LAUNCHER_RUNTIME_PIN=<file>`). It never changes after that,
and the launcher asks no server which runtime is the newest. It holds two identities:
- `release`: the release's name (`0.2.0-dev.33.21`, a test build `0.2.0-dev.33.21-beta.2`), which is where the files are;
- `version`: the bundle's whole version with its build metadata (`<kiln>+<yyyymmdd>.<git>`), which says which runtime it
  is. Two builds of one Kiln version are equal in SemVer precedence and are still different runtimes.

With them: size and SHA-256 of the zip, of the `.tar.zst` and of `kiln-runtime.json`; the addresses of both files; and
what the manifest says without its file list (`about`: parts, sides, known game builds), so the launcher offers the
runtime before it is there exactly as it does afterwards. `build.rs` refuses a pin of another release or version, a
release build of a direct launcher without one, a pin in a launcher without the feature, and a pin beside a carried runtime.
A developer's build without a pin downloads nothing and takes the zips the player adds.

**The download** (`kiln-runtime-<v>.tar.zst`, `cargo run -p kiln-runtime-fetch --example runtime-pack -- make
ZIP --release NAME --out DIR`) holds the bundle's files as they are, `kiln-runtime.json` first and the rest in the zip's
order, as one tar in one zstd frame. The launcher makes the zip again from it (the entry order, times and deflate level
are fixed, "Building one") and the result must have the published zip's size and SHA-256. A PC where it differs downloads the
zip itself. So what lands in `<data>/runtime/` is always the published zip, and everything after that (install, rollback,
repair) is the same as with a zip added by hand. `tools/release/lib/runtimepack.py` checks the format on its own, without Kiln's code.

**Getting it** (`kiln_runtime_fetch::runtime_fetch`):
1. Files come from `https://frostdev.io/kiln/downloads/<release>/runtime/<file>`, then from
   `https://github.com/frostdev-ops/kiln/releases/download/v<release>/<file>`: the pack from both, then the zip from both.
   The launcher's network rules apply (`kiln_manage::net::Policy`): only these hosts and GitHub's file hosts, https, no
   credential.
2. An interrupted download goes on where it stopped, also at the other address and after a restart of the launcher
   (`Range`; a server that answers with the whole file starts it over). A file is used only with the pinned size and SHA-256.
3. One launcher downloads at a time per data folder. A second request waits and takes what the first one brought.
4. Until the checked zip is moved into `<data>/runtime/` in one rename, everything is in `<data>/runtime/.download/`:
   canceling, a failure or a crash changes no bundle and no game folder. A launcher that was closed at any moment goes on
   from there at its next try. On Windows a rename waits up to five seconds for an antivirus that reads the new file.
5. Right before each install the paired runtime is read and checked again, every byte. A file that only has its name is not
   it: it is downloaded again. An earlier download of Kiln's own is replaced; any other file goes to `<data>/runtime/replaced/`.
   The paired runtime is always the file at its own path, never another zip there that says it is the same version.
6. The check gives the install the manifest it found (`InstallOptions.checked`, never over the API). The install opens the
   file again, and when it holds another manifest by then, it stops before anything is changed (`hash_mismatch`); every file
   it takes out is checked against that manifest as always. The same for a local server's install and a rented server's plan.
7. Cancel ends it at once, also while the connection gives nothing (`Cancelable`: each request runs on a thread of its own).
   What arrived is kept.
8. What stopped it is said with what to do, and as a reason the window says in the player's language: `detail.runtimeFile`
   `{why, …}` with `why` one of `offline` (the Runtime page has the file to get by hand), `stopped` (the connection broke;
   what arrived is kept), `unavailable` (a server sent something else), `full`, `unwritable` (room, permission, antivirus),
   `gone` (an antivirus took it), `inTheWay` (a file or link where a folder belongs), `wrongFile` (a zip added by hand that is
   not it) and `changed` (6.). The system's own words are in `detail.system`.

**When** (`launcher/src-tauri/src/pair.rs`): when the player installs, updates, rolls back or repairs with it, and once after a
start when a game or server that has Kiln is offered it (after a launcher update, or after going back from a test build). The
second one also runs while the game runs. The runtime goes into a game only while the game is closed. Play waits for it in one
case, after going back from a test build ([releasing.md](releasing.md)): there **Cancel**, in the tasks or on the Deck's Kiln
screen, starts the game with the Kiln it has. It never starts a game whose install stopped halfway and could not put every
file back (`detail.halfInstalled`): the start ends, and Runtime says that Kiln must be installed or repaired first. The
backend refuses every start with Kiln of such a game as well (step 8 above), also after the launcher was restarted. When Play
adds a part of Kiln a mod needs and the game's runtime has to be downloaded again for it, Cancel ends the start.

**By hand, offline:** the launcher's Runtime page names the zip. A zip that says it is the paired version must be that very file
(`hash_mismatch` otherwise); every other version imports as before.

**Cleaning up:** after a download succeeded, earlier downloads go that nothing uses. Only files noted in
`<data>/runtime/fetched.json` when Kiln downloaded them are looked at, and only while size, time and SHA-256 are still the ones
noted. Kept: the paired runtime, the two newest versions of each side, every version a known game, local server or rented server's copy
has (by its receipt, or the launcher's copy of it when the game's folder is not there), and what an install uses right now. When
one of those cannot be read, nothing is removed: also when it is only the record of a server (`servers/<id>.json`, a
kilnctl `<name>.toml`; `runtime_fetch::unread_server`), because nobody knows then which runtime that server has. Versions are compared without regard to case, as Windows compares file
names. Notes a newer launcher wrote in another format are left as they are, and nothing is removed by them. **A zip the player imported is never removed** by this, whatever its name or version, also
when Kiln had downloaded the same file before: the import takes the note away. Bundles an earlier launcher brought have no note
and stay too. The player removes those on the Runtime page ([Remove old runtimes](app.md#remove-old-runtimes)), by the same rule
of what is in use (`kiln_manage::runtime_cleanup`).

Tests: `cargo test -p kiln-runtime-fetch --all-features --test runtime_fetch` (a fake transport; the small release in
`crates/kiln-runtime-fetch/tests/fixtures/runtime-pack/` is shared with the launcher and release checks),
`cargo test -p kiln-launcher-runtime`, `cargo test -p kiln-launcher-lib pair`,
`bun x playwright test tests/runtime-download.spec.ts`, `python3 -I tools/release/test_runtime_pack.py`.
