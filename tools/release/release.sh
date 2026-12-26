#!/usr/bin/env bash
# Builds a complete Kiln release folder from a clean export of one commit, checks it, and stops: publishing is a
# separate, manual step (tools/release/github-draft.sh, tools/release/publish.sh; docs/kiln/launcher/releasing.md).
#   tools/release/release.sh VERSION [--beta N] [--commit REV] [--out DIR] [--work DIR] [--notes FILE] [--worktree]
#                            [--to-publish] [--launcher-only] [--resume] [--preflight-only]
# --to-publish: this folder is the one that goes to players. Only its launchers send the usage counts
#   (launcher/src-tauri/src/usage_counts.rs); without it, and in every test build by hand, they send nothing, and
#   README.txt says so (publish.sh warns). A trial run is a build of a commit too and cannot be told from the real one, so
#   it is said here. Refused with --worktree and --host-build. Added later with --resume it builds the launchers again.
# --launcher-only: a quick fix that ships only the launchers, the runtime, kilnctl and the server pack: no SDK
#   packages, kiln CLI, VS Code extension, sample mods, modding site or NuGet feed (mod authors keep the previous
#   release's SDK). The release checks need the SDK, so it implies --no-checks; the API record is not promoted.
#                                    [--skip-windows] [--no-checks] [--force] [--host-build] [--no-nexus]
# --preflight-only: run the preflight and stop; nothing is built, --out is not touched, a build in --work stays
#   resumable. The preflight is what can stop a release late, done first (every run does it, before compiling anything):
#   the roadmap entry, the release notes (--notes FILE exists and is not empty), VERSION, a stable release's
#   prerequisites (below), KILN_API_BASELINE, the API
#   gate, the agent API index, and the doc gate: the managed projects with a PublicAPI record built for their XML docs
#   (as pack.sh builds the SDK's assemblies) in <work>/preflight from an export of their own, then
#   tools/docs-site/build.sh --gate-only with KILN_DOCS_STRICT=1, the names the assemble step's docs build stops on.
# --resume: go on with a run that stopped (a failure, Ctrl-C, a crash) in the same --work, with the same command. Every
#   stage that finished is stamped (<work>/stamps/STAGE.json: the commit, the run's options and environment, a digest of
#   each output; tools/release/lib/resume.py). The stages up to the first one whose stamp no longer holds are reused and
#   every stage from that one on is built again: no stamp (it never finished), other options, an output missing or
#   changed. With a new --commit (a fix committed after the failure) the export is brought to it file by file, and a
#   stamped stage is also built again when a path that changed between the two commits is an input of it or of a stage
#   before it (resume.py's list; a path the list does not know rebuilds everything); the folder and its checks always
#   are. The plan (reused, built again, why) is printed before the build. A reused stage's files keep the commit they
#   were built from (their build stamp); README.txt names both commits. kiln-win1 jobs (KILN_BUILD_REMOTE) that
#   finished for this very commit are reused, others start again. A stage that was cut off (not a clean failure) has
#   its intermediate build folders removed first. Not with --worktree. Without --resume a run starts from nothing.
#   (docs/kiln/launcher/releasing.md, "The preflight, and resuming a build")
# VERSION: X.Y.Z (stable) or X.Y.Z-dev.N (dev) for this tree's VERSION (tools/release/version.sh prints one). A release
#   needs its entry in the roadmap source (tools/release/roadmap/roadmap.json, checked with roadmap.py check before the
#   build; publish.sh ships it to frostdev.io/kiln/roadmap): a missing one stops here, a test build only warns.
# --beta N (or --channel beta --beta N): test build N of VERSION for the beta channel (docs/kiln/launcher/releasing.md,
#   "Test builds", "Cutting a beta"): the launcher keeps VERSION and has the channel and N baked in
#   (KILN_LAUNCHER_CHANNEL=beta, KILN_LAUNCHER_BETA=N); its files are named and signed for the build id
#   VERSION+beta.N; the folder is kiln-VERSION-beta.N with only updates/frostdev.io/beta/latest.json and
#   updates/github/latest.json (for updates-beta), never a dev or stable manifest. No Nexus Mods build, no Nexus dry
#   run, no API record promotion; github-draft.sh and publish.sh know such a folder by its manifest. A test build of a
#   release (X.Y.Z) packs its SDK as X.Y.Z-beta.N, and its build stamps end ".beta.N" (KILN_BUILD_BETA).
# --channel dev|stable: must fit VERSION (the channel always follows it); a release also writes the beta channel's
#   manifest (the release is the newest build a tester can have too; publish.sh moves it only when no newer test build
#   is out).
# --commit: what to build (default HEAD); exported with `git archive`, so uncommitted work never gets in.
# --worktree: test runs only: export the working tree (tracked and untracked, not ignored) instead of a commit. It needs
#   an explicit --out that is not a release folder (~/Kiln-release/kiln-*, ~/Kiln-release; e.g. ~/Kiln-release/trial/
#   kiln-VERSION), else it is refused before anything is done; its README.txt says "a test build", the Nexus dry run
#   is skipped, and github-draft.sh, publish.sh and nexus.py --publish refuse such a folder (not built from a commit).
# --out: the release folder (default ~/Kiln-release/kiln-VERSION). --work: build dir (default <repo>/.out/release-work;
#   a fixed path, so later runs reuse the compiler caches). --notes: release notes (Markdown); default: the commit
#   subjects since the previous v* tag.
# Linux files (the launcher's AppImage, deb and rpm, kilnctl, kiln) are compiled and bundled in a Docker container,
#   Ubuntu 22.04 (glibc 2.35; tools/release/linux-build/), so they run on older distros and the Steam Deck: a build on
#   this machine needs its own, newer glibc. Cargo's Linux target dir: KILN_GLIBC_DIR (default <repo>/.out/glibc)/cargo.
# --host-build: quick local tests only: build the Linux files on this machine instead (fast, no Docker). They run only
#   on distros with this machine's glibc or newer; the glibc check fails, and such a folder must never be published.
# --no-nexus: skip the Nexus Mods dry run at the end (test builds).
#
# The folder: README.txt, RELEASE-NOTES.md, SHA256SUMS, LICENSE, CREDITS.md, THIRD-PARTY-NOTICES.txt,
#   linux/    the AppImage (+ .sig, the updater signature), .deb, .rpm
#   windows/  the NSIS setup (+ .sig)
#   runtime/  kiln-runtime-VERSION.zip, kiln-runtime-VERSION.tar.zst (the same runtime, as the launchers of linux/ and
#             windows/ download it), kilnctl, kilnctl.exe, INSTALL-RUNTIME.txt, kiln-server-VERSION.zip (the server
#             pack: the server components as a flat zip to unzip into a server folder, lib/serverpack.py), and the
#             systemd units for kilnctl (kiln@.service, kiln-backup@.service, kiln-backup@.timer,
#             kiln-control@.service)
#   sdk/      Kiln.Sdk, Kiln.Api, Kiln.Templates nupkgs, kiln, kiln.exe (the CLI), the VS Code extension .vsix;
#             kiln-mcp-data-VERSION.zip (the data of `kiln mcp`, the Kiln MCP server: docs/kiln/modding/mcp.md);
#             tools/debug-inspect/ (kiln debug's Windows helper + manifest, next to kiln) and kiln-debug-inspect-VERSION.zip;
#             library-check/ (Kiln.LibraryCheck[.exe] + manifest, next to kiln/kiln.exe) and kiln-library-check-VERSION.zip;
#             feed/: the nupkgs as a static NuGet v3 feed (lib/feed.py; its URLs: KILN_FEED_URL, default this folder on
#             frostdev.io); api/: the modding site and API reference (tools/docs-site/build.sh, when the export has it).
#             Both are built only: publish.sh uploads them with --sdk-site, github-draft.sh never. A test build's whole
#             sdk/ stays out unless publish.sh --sdk-site, which checks it first (lib/beta_sdk.py)
#   samples/  sample mods as zips (Library > import)
#   updates/  latest.json per source and channel: frostdev.io/<channel>/latest.json, github/latest.json
#   source/   kiln-VERSION-src.tar.gz
#   nexus/    the Nexus Mods build of the launcher: the same launcher without its self-update (Nexus Mods does not allow
#             programs that update themselves): linux/ AppImage + deb, windows/ setup, README.txt; no .sig, no
#             manifest. Only nexus.py uploads it; github-draft.sh and publish.sh leave it out.
# Signing: the updater key ~/.config/kiln-release/updater.key (+ updater.key.password); Windows Authenticode only when
#   ~/.config/kiln-release/authenticode.env exists (tools/release/authenticode.sh). Neither is ever printed.
#   On a rented machine (tools/release/remote-build.sh) this script finds no key: KILN_SIGN_RELAY names the folder where it
#   asks the PC for each signature.
#   Other people's files in the Windows setups (Python's, NSIS's plugins) are signed once per version of theirs and kept
#   (lib/signed-once.sh); a run asks for all of them together. KILN_SIGN_ONCE=0: each one for every setup, as before.
# Checks it runs on its own output (all of them; it fails at the end when one failed): SHA256SUMS, the updater
#   signatures against the launcher's built-in key, the AppImage's --selftest on a private display, the NSIS setup
#   installed silently under Wine + --selftest (both for the Nexus build too, which must say distribution nexus), the
#   Nexus builds holding none of the self-update (feeds, updater key, plugin) and the direct ones all of it, the deb's
#   control and files, the rpm's files, `kilnctl bundle verify`,
#   kilnctl/kiln --version (Windows builds under Wine), every Linux ELF (in the AppImage, deb and rpm too) needing no
#   glibc symbol version above 2.35, the server pack (only the server components, no .exe, the runtime's bytes, rebuilt
#   byte-identically) and the systemd units, kilnctl/kiln/the AppImage started on a clean Ubuntu 22.04 (a throwaway
#   container: --selftest and the launcher's window),a mod from the packed templates built against the packed SDK,
#   the NuGet feed against the nupkgs, the API reference's index.html (when built), the vsix's files, Authenticode signatures (when signed), every plugin DLL in the runtime's manifest (lib/plugins.py), and a scan of every file and archive for game data, home
#   paths, keys, passwords and tokens.
# The API gate (tools/release/api-gate.sh), before any build: no shipped public API removed since the previous v* tag,
#   new API only with a raised Kiln.Mods.ApiVersion; after a release whose checks passed, the Unshipped.txt lines move
#   into Shipped.txt in the working tree (to commit). The builds get the full version (VERSION in the export).
# The agent API index (agent/skills/kiln-modding/references/api-index/, tools/docs-site/api_index.py), before the export: regenerated
#   from the checked-out tree (its PublicAPI record, the XML docs of the doc gate's build in $work/api-index, KILN_API_XML=DIR to use
#   docs built elsewhere, and managed/api-history.tsv) in the release form: --release-api with the commit's mod API, so the lines
#   this release ships carry it (a plain checkout shows them `upcoming`: Codex R4-09). A release exports a commit, so when the index
#   changed the release stops at once and says to commit it; run again then. After the promote below it is generated once more
#   from the same XML docs, in the plain form (the ledger has the release's rows then), and goes into the same closing commit as
#   the API record and the ledger. Test builds (--beta, --worktree, --launcher-only) skip both.
# The stage/bundle gate (tools/release/test_stage_bundle.py), right after kilnctl is built: stage.sh's sigdb/regmap step
#   and every component's manifest entry judged by this run's real `kilnctl bundle create` before the long stage
#   (tools/check.sh runs the same gate, with the real kilnctl only when one is built); a skipped kilnctl case fails it.
# The doc gate: the API reference build (tools/docs-site/build.sh, in the preflight; the assemble step takes its site) runs with KILN_DOCS_STRICT=1: a public name with no XML
#   summary fails the release (undocumented-baseline.txt names none). tools/check.sh holds it current in every commit (stage `docs`),
#   and the preflight runs the same gate (--preflight-only above). KILN_DOCS_ONCE=0: the index and
#   the gate each compile the documented projects and the site is built in the assemble step, as before.
# The API index and the doc gate run beside the first compiles (log: $work/gates.log); when one of them is red the run stops at
#   its next step, and never makes the folder. KILN_GATES_BACKGROUND=0: they run first, before the export, as before.
# KILN_API_BASELINE: the last full release's Kiln.Api .nupkg (or it unzipped) for pack.sh's API compat gate; unset: a loud
#   warning, at the start and in the closing text, and the release goes on. Not for a stable release, below.
# A stable release (a full build of a commit that ships the stable mod API, or of a 1.x version; lib/release_guard.py,
#   releasing.md "A stable release and the release before it"): the preflight stops it unless the release tags were
#   fetched and confirmed with origin, the previous non-beta release is in the selected commit's history (the gate and
#   the notes start there), KILN_API_BASELINE is the last full release's Kiln.Api package (the checked copy in
#   <work>/preflight/release-guard goes to pack.sh), and the commit's registries pass its own registrygen.
#   Keep README.txt and SHA256SUMS of intervening launcher-only patches in kiln-<version>/ beside --out. Each is
#   still checked by both API gates and registrygen. Test builds (--worktree, --beta) and --launcher-only (no SDK)
#   keep the rules above.
# Builds run one at a time (they share Cargo's build directory); KILN_RELEASE_NICE=1 runs them at the lowest priority.
# The sample mods build in one MSBuild run (the shared projects once, the samples side by side), zipped one by one; when
#   that run fails, each sample builds alone as before and a failing one is left out.
# KILN_BUILD_REMOTE=win1: the sample mods build on kiln-win1 (ssh kiln-win1, the owner's Windows PC; lib/remote-win1.sh)
#   while this machine builds the rest, and come back as output folders that are zipped here like a local build's. Same
#   .NET SDK version there; nothing signed or secret goes there. A failed or unreachable win1 means a local build of the
#   samples (noted in the log), never a missing sample. Off by default. With KILN_BUILD_REMOTE_NATIVE=1 as well, the native Windows DLLs build there too
#   (lib/remote-win1-native.sh: the same clang-cl/lld-link release and this machine's xwin CRT/SDK, the same path maps; the
#   DLLs equal this machine's but for the PDB id) and the runtime stage builds only the rest (KILN_NATIVE_PREBUILT).
# The Windows launcher builds (direct, Nexus) run beside the Linux ones once the notices are complete (their frontend in
#   launcher/dist-windows); KILN_RELEASE_SERIAL_LAUNCHERS=1 runs them one after the other.
# The direct Linux launcher is compiled once: its AppImage is only packed again when the notices are complete.
#   KILN_LAUNCHER_COMPILE_ONCE=0 compiles it again there, as before.
# The Windows setups store the runtime zip as it is; KILN_SETUP_STORE_RUNTIME=0 compresses it a second time, as before
#   (tools/launcher/build-windows.sh; the setup is then about 2.5 % smaller and takes about 100 s longer to pack).
# NuGet: the builds restore into a private package cache, $work/nuget-packages (KILN_RELEASE_NUGET_PACKAGES), never
#   ~/.nuget/packages: a trial run of a version leaves no kiln.* packages of it behind for later local builds.
# One run at a time per work folder and per KILN_GLIBC_DIR (lib/run-locks.sh): each run holds <work>/.release.lock and
#   KILN_GLIBC_DIR/.release.lock until it ends, and a second run on either stops at once, before it changes anything,
#   naming the lock and the run that holds it. Two releases at once need their own --work and KILN_GLIBC_DIR.
# The export's files get the time of the export (after the source tarball, which keeps the commit's): a reused cargo
#   folder then rebuilds the workspace crates every run instead of keeping another commit's build. kilnctl, kiln and
#   kiln-eml-inspect (Linux) are copied into <work>/linux-bin right after their build; the rest of the run takes them there.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
repo=$(cd "$here/../.." && pwd)
lib=$here/lib
source "$here/linux-build/paths.sh"

cmdline="$*"
version="" commit=HEAD out="" work="" notes="" worktree=0 skip_windows=0 checks=1 force=0 host_build=0 nexus=1 beta="" want_channel="" launcher_only=0
resume=0 preflight_only=0 to_publish=0
while (($#)); do
  case $1 in
    --resume) resume=1; shift ;;
    --to-publish) to_publish=1; shift ;;
    --preflight-only) preflight_only=1; shift ;;
    --commit) commit=$2; shift 2 ;;
    --out) out=$2; shift 2 ;;
    --work) work=$2; shift 2 ;;
    --notes) notes=$(realpath "$2"); shift 2 ;;
    --worktree) worktree=1; shift ;;
    --skip-windows) skip_windows=1; shift ;;
    --no-checks) checks=0; shift ;;
    --launcher-only) launcher_only=1; checks=0; shift ;;
    --force) force=1; shift ;;
    --host-build) host_build=1; shift ;;
    --no-nexus) nexus=0; shift ;;
    --beta) beta=$2; shift 2 ;;
    --channel) want_channel=$2; shift 2 ;;
    -h|--help) sed -n '2,/^set -euo/p' "$0" | sed '$d; s/^# \{0,1\}//'; exit 0 ;;
    -*) echo "unknown option $1" >&2; exit 2 ;;
    *) [[ -z $version ]] || { echo "one version only" >&2; exit 2; }; version=$1; shift ;;
  esac
done
[[ -n $version ]] || { echo "usage: $0 VERSION [options] (tools/release/version.sh dev|stable prints one)" >&2; exit 2; }
if ((to_publish && (worktree || host_build))); then
  echo "release: --to-publish is for the build that goes to players: never with --worktree or --host-build" >&2
  exit 2
fi
# KILN_PIPE_STAGES: a word that nobody reads, or checks without the engine that does them, is said here and not after the build
for w in ${KILN_PIPE_STAGES:-}; do
  [[ $w == files || (($w == checks || $w == gate) && -x $repo/tools/pipe/pipe) ]] || {
    echo "release: KILN_PIPE_STAGES: '$w' is not understood here (the words: files; checks and gate, when the checkout has tools/pipe)" >&2; exit 2; }
done
[[ " ${KILN_PIPE_STAGES:-} " != *" gate "* || " $KILN_PIPE_STAGES " == *" checks "* ]] || {
  echo "release: KILN_PIPE_STAGES: the word gate goes with checks" >&2; exit 2; }
# the labs run the game, mods and the last release as this user, and Wine shows them the whole disk: not where the keys are
[[ " ${KILN_PIPE_STAGES:-} " != *" gate "* || -n ${KILN_SIGN_RELAY:-} ]] || {
  echo "release: KILN_PIPE_STAGES: the word gate is for a machine without the release's keys (remote-build.sh). For a folder that was built here:" \
    "tools/pipe/pipe run release-gate --input release=DIR, on another machine" >&2; exit 2; }
# a stamp names the commit a stage was built from; a working tree has none to compare with
if ((resume && worktree)); then
  echo "release: --resume needs a commit: a --worktree test build is not resumable (run it again without --resume)" >&2
  exit 2
fi
# --worktree only in a run that is plainly a test: an explicit --out that is not a release folder (~/Kiln-release/kiln-*,
# the default --out, or ~/Kiln-release itself), checked before anything else is done. A real run passed it once
# (0.2.0-dev.28) and its README.txt said "a test build".
if ((worktree)); then
  releases=$(realpath -m "$HOME/Kiln-release")
  if [[ -z $out ]]; then
    echo "release: --worktree is for test runs only and needs --out DIR, not a release folder (e.g. --out $releases/trial/kiln-$version): a test build of the working tree, never published. A release builds a commit: drop --worktree" >&2
    exit 2
  fi
  # Keep the spelling too: a release folder may itself be a symlink to storage elsewhere.
  for candidate in "$(realpath -ms -- "$out")" "$(realpath -m -- "$out")"; do
    case $candidate in
      "$HOME/Kiln-release"|"$HOME/Kiln-release"/kiln-*|"$releases"|"$releases"/kiln-*) echo "release: --worktree is for test runs only: --out $out is a release folder ($releases/kiln-*); give a test folder (e.g. $releases/trial/kiln-$version), or drop --worktree for a release" >&2; exit 2 ;;
    esac
  done
fi
"$here/version.sh" check "$version"
case $version in *-*) channel=dev ;; *) channel=stable ;; esac
# a test build (--beta N): name = the folder's, the files', the tag's and the download path's; build_id = what its
# files are signed for and its manifest announces; the launcher itself keeps $version (releasing.md, "Test builds")
case $want_channel in
  ""|beta) ;;
  dev|stable) [[ $want_channel == "$channel" ]] || { echo "release: --channel $want_channel does not fit $version (a $channel version)" >&2; exit 2; } ;;
  *) echo "release: --channel is stable, dev or beta, not '$want_channel'" >&2; exit 2 ;;
esac
[[ $want_channel != beta || -n $beta ]] || { echo "release: --channel beta needs --beta N (the test build's number)" >&2; exit 2; }
[[ -z $beta || $want_channel == "" || $want_channel == beta ]] || { echo "release: --beta is for the beta channel" >&2; exit 2; }
name=$version build_id=$version
if [[ -n $beta ]]; then
  [[ $beta =~ ^[1-9][0-9]{0,8}$ ]] || { echo "release: --beta takes the test build's number (1, 2, ...), not '$beta'" >&2; exit 2; }
  channel=beta name=$version-beta.$beta build_id=$version+beta.$beta nexus=0
fi
# baked into the launcher by build.rs (empty: the channel follows the version); never inherited from the caller
export KILN_LAUNCHER_CHANNEL=${beta:+beta} KILN_LAUNCHER_BETA=$beta KILN_LAUNCHER_BASE_RELEASE=""
# the runtime the direct launchers download (4. below makes its pin); never inherited either
unset KILN_LAUNCHER_RUNTIME_PIN
# The SDK packages carry the release's version. A test build of a release (X.Y.Z with --beta N) packs them as X.Y.Z-beta.N,
# so they never take the release's number (NuGet keeps the first package it sees of an id and version), and
# KILN_BUILD_BETA ends the build stamp of Kiln.Api and of the runtime bundle with ".beta.N", which a mod built with the
# beta records (publish.sh --sdk-site uploads such an SDK; releasing.md, "A test build's SDK"). A dev release's test
# build (X.Y.Z-dev.N) is as before. Never inherited.
sdk_release=$version beta_sdk=""
unset KILN_BUILD_BETA
if [[ -n $beta && $version != *-* ]]; then sdk_release=$name beta_sdk=1; export KILN_BUILD_BETA=$beta; fi
# the Nexus Mods build: never for a test build (test builds go to frostdev.io and GitHub only)
nexus_build=1
[[ $channel == beta ]] && nexus_build=0
out=$(realpath -m "${out:-$HOME/Kiln-release/kiln-$name}")
work=$(realpath -m "${work:-$repo/.out/release-work}")
(( $(id -u) != 0 )) || { echo "release: run as the release owner, not root" >&2; exit 1; }
safe_dir "$out"
safe_dir "$work"
disjoint_dirs "$out" "$work"
for d in "$out" "$work"; do
  [[ $repo != "$d" && $repo != "$d/"* ]] || { echo "release: directory contains the repository: $d" >&2; exit 2; }
done
if ((!host_build)); then
  glibc=$(realpath -ms "${KILN_GLIBC_DIR:-$repo/.out/glibc}")
  safe_dir "$glibc"
  disjoint_dirs "$glibc" "$work"
  disjoint_dirs "$glibc" "$out"
fi
key=$HOME/.config/kiln-release/updater.key
unset KILN_AUTHENTICODE_CA   # (authenticode.sh verify: a release is held against the root in the repository, whatever this shell has)
# (the preflight alone signs nothing)
# (KILN_SIGN_RELAY: this runs on a rented machine, without any key; the PC signs: remote-build.sh, lib/sign-relay.sh)
((preflight_only)) || [[ -n ${KILN_SIGN_RELAY:-} ]] || [[ -f $key && -f $key.password ]] || { echo "no updater key at $key (+ .password): see releasing.md" >&2; exit 1; }
# ---------------------------------------------------------------- preflight, part 1 (nothing written yet)
# KILN_SITE_DIR (the site checkout the MCP data bundle reads): the environment, else ~/.config/kiln-release/site.env. One
# that is not a checkout of its site stops here: the MCP data would lack the wiki pages, or hold the wrong ones
source "$lib/site-env.sh"
load_site_env
check_site_env "$here/roadmap.py"
# The roadmap (tools/release/roadmap.py, releasing.md "The roadmap"): a release needs its entry on frostdev.io/kiln/roadmap
# (the first upcoming one in tools/release/roadmap/roadmap.json), which publish.sh moves to the released ones. Checked
# before anything is built; a test build (--beta, --worktree) only warns.
if [[ $channel == beta ]] || ((worktree)); then
  python3 -I "$here/roadmap.py" check "$version" ||
    echo "WARNING: the roadmap has no usable entry for $version (above); a test build goes on, the release will not" >&2
else
  python3 -I "$here/roadmap.py" check "$version" ||
    { echo "release: $version cannot ship without its roadmap entry (above): add it to tools/release/roadmap/roadmap.json (tools/release/roadmap/README.md), commit, and build again" >&2; exit 1; }
fi
# The release notes (--notes FILE): copied into the folder at the assemble step, near the end; a missing or empty file
# stops the run here. Without --notes the folder gets the commit subjects since the previous release.
if [[ -n $notes ]]; then
  [[ -f $notes && -r $notes && -s $notes ]] ||
    { echo "release: the release notes --notes $notes are missing or empty: write them (docs/kiln/release-notes/$version.md) before the build" >&2; exit 1; }
  [[ $(head -1 "$notes") == "# Kiln $name" ]] ||
    echo "WARNING: $notes does not start with '# Kiln $name' (RELEASE-NOTES.md and the manifests' notes take it as it is)" >&2
elif [[ $channel != beta ]] && ((!worktree)) && [[ -f $repo/docs/kiln/release-notes/$version.md ]]; then
  echo "WARNING: no --notes: the release notes will be the commit subjects since the last release, though docs/kiln/release-notes/$version.md exists (--notes $repo/docs/kiln/release-notes/$version.md)" >&2
fi
# One release at a time per work folder and per Linux build folder (KILN_GLIBC_DIR), taken before anything is removed
# or written (the --force removal of $out below included): two runs sharing one swap each other's files (the
# 0.2.0-dev.30 T1b trial shipped the kilnctl another run built minutes later in the same KILN_GLIBC_DIR/cargo). Held
# until this run ends (lib/run-locks.sh). The preflight alone builds nothing in KILN_GLIBC_DIR.
source "$lib/run-locks.sh"
lock_info="release $name, out $out, since $(date -u +%Y-%m-%dT%H:%M:%SZ)"
((preflight_only)) && lock_info="release $name, preflight only, since $(date -u +%Y-%m-%dT%H:%M:%SZ)"
release_lock "$work" "another release runs in the work folder $work: wait for it, or give this one its own --work" "$lock_info" || exit 1
if ((!host_build)) && ((!preflight_only)); then
  release_lock "$glibc" "another release builds in KILN_GLIBC_DIR=$glibc: wait for it, or give this one its own KILN_GLIBC_DIR" "$lock_info" || exit 1
fi
# ShroudForge's source (the fork and the submodules inside it): a new worktree has none of it, and the export below would
# stop on that only after the preflight's builds. After the locks, so a second run is told of the first one whatever its
# worktree holds, and before anything is removed. (--worktree builds HEAD's pin, as the export does.)
sfref=$commit
((worktree)) && sfref=HEAD
sfpin=$(git -C "$repo" ls-tree "$sfref" third_party/shroudforge | awk '$2 == "commit" {print $3}') ||
  { echo "release: no commit $sfref in $repo" >&2; exit 1; }
if [[ -n $sfpin ]]; then
  "$lib/sf-source.sh" --check "$repo/third_party/shroudforge" "$sfpin" ||
    { echo "release: ShroudForge's source at $sfpin is not all here: git -C $repo submodule update --init --recursive third_party/shroudforge" >&2; exit 1; }
fi
# The stamps of the stages (lib/resume.py): a run without --resume starts from nothing; <work>/stamps/out names the
# folder this work folder builds, which --resume may find half made (the folder stage empties it when it runs again).
stamps=$work/stamps
if ((!preflight_only)) && [[ -e $out && -n $(ls -A "$out" 2>/dev/null) ]]; then
  if ((resume)) && [[ $(cat "$stamps/out" 2>/dev/null) == "$out" ]]; then
    : # this work folder's own (half made) release folder
  else
    ((force)) || { echo "$out is not empty (use --force to replace it)" >&2; exit 1; }
    rm -rf "$out"
  fi
fi
if ((preflight_only)); then mkdir -p "$work"; else mkdir -p "$out" "$work"; fi
if ((!preflight_only)); then
  ((resume)) || rm -rf -- "$stamps"
  mkdir -p "$stamps"
  printf '%s\n' "$out" >"$stamps/out"
fi
mkdir -p "$stamps"
remote_pid="" gates_pid=""
# end_tree PID...: ends processes and all they started, so none of them works on in $work (or holds the run's locks) after the
# run. They are stopped first, until no new one shows up; then asked to end, and killed after 5 seconds.
tree_of() {
  local p
  echo "$1"
  # (of every thread: dotnet starts its programs from others than the first)
  for p in $(cat "/proc/$1/task/"*/children 2>/dev/null); do tree_of "$p"; done
}
end_tree() {
  local p i seen=0 all=()
  (($#)) || return 0
  while mapfile -t all < <(for p in "$@"; do tree_of "$p"; done); kill -STOP "${all[@]}" 2>/dev/null || true; ((${#all[@]} != seen)); do
    seen=${#all[@]}
  done
  kill "${all[@]}" 2>/dev/null || true
  kill -CONT "${all[@]}" 2>/dev/null || true
  for ((i = 0; i < 50; i++)); do
    for p in "${all[@]}"; do
      # (Z: it has ended, and its parent has not looked yet)
      if [[ $(sed -n 's/^State:[[:space:]]*\(.\).*/\1/p' "/proc/$p/status" 2>/dev/null) == [!Z] ]]; then sleep 0.1; continue 2; fi
    done
    return 0
  done
  kill -9 "${all[@]}" 2>/dev/null || true
}
cleanup_release() {
  # the jobs that work beside the run (kiln-win1's builds, the Windows launchers, the SDK, the gates, the early checks), when it stops before
  # they are collected
  end_tree ${remote_pid:-} ${native_pid:-} ${win_pid:-} ${sdk_pid:-} ${gates_pid:-} ${early_pid:-} ${early_gate_pid:-}
  rm -rf -- "$work/appimage-root"
}
trap cleanup_release EXIT
trap 'exit 130' INT
trap 'exit 143' TERM
trap 'exit 129' HUP
log=$work/release.log
# a resumed run adds to the log of the run it goes on with; the preflight alone keeps its own
if ((preflight_only)); then log=$work/preflight.log; : >"$log"
elif ((resume)); then printf '\n######## resumed %s: %s\n' "$(date -u +%Y-%m-%dT%H:%M:%SZ)" "$cmdline" >>"$log"
else : >"$log"; fi
# KILN_RELEASE_NICE=1: build at the lowest CPU and IO priority (on a machine someone is using)
if [[ ${KILN_RELEASE_NICE:-} == 1 ]]; then low() { nice -n 19 ionice -c 3 "$@"; }; else low() { "$@"; }; fi
t0=$(date +%s)
step() { gates_seen; printf '\n== %s (%ss)\n' "$*" $(($(date +%s) - t0)) | tee -a "$log"; }
note() { echo "$*" | tee -a "$log"; }
# cur_stage: the stage this shell builds (stage_run). A failure through die marks it failed (<stage>.failed: its build
# folders are consistent); one that cuts the run off (a signal, a crash) leaves <stage>.started, and --resume then
# removes the stage's intermediate build folders before it builds it again.
cur_stage=""
resume_py() { python3 -I "$lib/resume.py" "$@"; }
die() {
  echo "release: $*" | tee -a "$log" >&2
  if [[ -n $cur_stage ]]; then resume_py fail --work "$work" --stage "$cur_stage" || true; fi
  exit 1
}
quiet() { "$@" >>"$log" 2>&1 || { tail -40 "$log" >&2; die "failed: $*"; }; }
# gates_seen [wait]: once the API index and the doc gate in the background (gates_pid) have ended, takes their log into $log and
# stops the run when they were red. Every step looks; wait: waits for them. Only in the run's own shell, not in a job of it.
gates_seen() {
  [[ -n $gates_pid && $BASHPID == "$$" ]] || return 0
  if [[ ${1:-} != wait ]] && jobs -rp | grep -qx "$gates_pid"; then return 0; fi
  local rc=0
  wait "$gates_pid" || rc=$?
  gates_pid=""
  cat "$work/gates.log" >>"$log"
  ((rc == 0)) || { tail -40 "$work/gates.log" >&2; die "the API index or the doc gate stopped the release (above; log: $work/gates.log)"; }
  note "the API index and the doc gate: passed"
}

# ---------------------------------------------------------------- the commit
if ((worktree)); then
  sha=$(git -C "$repo" rev-parse --short=7 HEAD)
  full=""
  export KILN_GIT=$sha
  export SOURCE_DATE_EPOCH=$(date +%s)
  built_from="the working tree at $sha (a test build, not a release)"
else
  full=$(git -C "$repo" rev-parse --verify "$commit^{commit}") || die "no commit $commit in $repo"
  export KILN_GIT=${full:0:7}
  export SOURCE_DATE_EPOCH=$(git -C "$repo" log -1 --format=%ct "$full")
  built_from="commit $KILN_GIT"
fi
# A private NuGet package cache for every build of the release: pack.sh's Kiln.TestKit restores this version's Kiln.Api
# from its local feed, and NuGet keeps a package by id and version for good, so in ~/.nuget/packages a trial run would
# shadow the published packages of the same version in every later local build. Third-party packages stay for the next
# run; this version's kiln.* packages in it go first (a trial's packages of the same version are not this build's; a
# resumed run's SDK packages are restored again from the feed it made). KILN_RELEASE_NUGET_PACKAGES: another folder.
export NUGET_PACKAGES=${KILN_RELEASE_NUGET_PACKAGES:-$work/nuget-packages}
mkdir -p "$NUGET_PACKAGES" && rm -rf -- "$NUGET_PACKAGES"/kiln.*/"${sdk_release,,}"
note "NuGet package cache: $NUGET_PACKAGES (private: ~/.nuget/packages gets none of this release's kiln.* $sdk_release packages)"
# export_tree DIR: DIR (emptied) gets the files of the commit (git archive), or of the working tree with --worktree
# (tracked and untracked, not ignored; regular files only)
export_tree() {
  rm -rf -- "$1" && mkdir -p "$1"
  if ((worktree)); then
    (cd "$repo" && git ls-files -z -co --exclude-standard | python3 -c '
import os, sys
for p in sys.stdin.buffer.read().split(b"\0"):
    if p and os.path.isfile(p) and not os.path.islink(p): sys.stdout.buffer.write(p + b"\0")' | tar --null -T - -cf -) | tar -xf - -C "$1"
  else
    git -C "$repo" archive --format=tar "$full" | tar -xf - -C "$1"
  fi
}
# a stamp's key (lib/resume.py): what a stage's files depend on besides its inputs
preflight_key=$stamps/preflight.key
printf 'version=%s\nlauncher_only=%s\n' "$version" "$launcher_only" >"$preflight_key"

# ---------------------------------------------------------------- 0. preflight, part 2
# What could stop the release late, before anything is compiled: VERSION, the API gate, KILN_API_BASELINE, the agent
# API index, the doc gate (the roadmap and the notes are checked above). --preflight-only stops after it.
step "preflight"
# VERSION in the commit must be this release's (the export's VERSION is the full release version from here on)
if ((worktree)); then committed_version=$(cat "$repo/VERSION"); else committed_version=$(git -C "$repo" show "$full:VERSION"); fi
[[ $(sed 's/[-+].*//' <<<"$committed_version") == "${version%%-*}" ]] || die "VERSION in the export is $committed_version, not for $version"
# The API gate (tools/release/api-gate.sh), before any build: no line of a PublicAPI.Shipped.txt removed since the
# previous v* release, and new API only with a raised API version (Kiln.Mods.ApiVersion), so a mod can ask for it.
previous_release() {
  local ref=$1 channel=$2
  [[ $channel == beta ]] || ref=$ref^
  git -C "$repo" describe --tags --abbrev=0 --match 'v*' --exclude 'v*-beta.*' "$ref" 2>/dev/null || true
}
tags_fetched=0
if ((worktree)); then
  gate_new=(--worktree)
  prev=$(git -C "$repo" describe --tags --abbrev=0 --match 'v*' --exclude 'v*-beta.*' HEAD 2>/dev/null || true)
else
  # GitHub makes the v* tags when a release is published: fetch them, or the gate and the notes start too early
  if git -C "$repo" fetch -q --tags origin 2>/dev/null; then tags_fetched=1
  else note "release: could not fetch tags; the API gate and the notes may start too early"; fi
  gate_new=("$full")
  # a test build's tag (v<version>-beta.<n>) is no release: the gate and the notes start at the release before
  prev=$(previous_release "$full" "$channel")
fi
if [[ $channel == beta ]]; then
  KILN_LAUNCHER_BASE_RELEASE=$(python3 "$lib/release.py" beta-floor "$prev" "$build_id") || die "cannot determine the release this beta is cut over; fetch release tags first"
  export KILN_LAUNCHER_BASE_RELEASE
fi
# A stable release (lib/release_guard.py; releasing.md, "A stable release and the release before it"): a full build of a
# commit that ships the stable mod API (the API gate's 1.0 rule applies to it) or of a 1.x version. It is compared with
# the release right before it, and every comparison must run, where a 0.x release only warns: the release tags fetched
# from origin, the release before it found among them (the highest non-beta release tag below $version, in the
# commit's history, not git describe's nearest tag), KILN_API_BASELINE set to the last full release's Kiln.Api package (its
# version, assemblies and mod API checked, and copied: pack.sh reads the copy), and the commit's registries held to that
# release's (the commit's own registrygen on export_tree's export of it, against the tag's schema/registry). The API gate
# below and the default notes use that resolved commit. Test builds (--worktree, --beta) and --launcher-only keep
# their existing rules.
stable_release=0 stable_why="" gate_old=$prev
if ((!worktree)) && [[ $channel != beta ]] && ((!launcher_only)); then
  stable_why=$(python3 -I "$lib/release_guard.py" applies --repo "$repo" --commit "$full" --version "$version") \
    || die "cannot tell whether $KILN_GIT ships the stable API (above)"
  if [[ $stable_why == stable:* ]]; then stable_release=1; fi
fi
if ((stable_release)); then
  step "stable release: the release before it, its SDK and its registries (${stable_why#stable: })"
  guard=$work/preflight/release-guard guard_ok=1
  rm -f -- "$guard/result"
  [[ -z ${KILN_RELEASE_OVERLAY:-} ]] || die "KILN_RELEASE_OVERLAY would replace the checked export of a stable release"
  ((tags_fetched)) || die "a stable release needs the release tags of origin, and git fetch --tags origin failed: without them the release before this one cannot be confirmed (fetch them, then run again)"
  export_tree "$guard/candidate"
  python3 -I "$lib/release_guard.py" check --origin --releases "$(dirname "$out")" --repo "$repo" \
    --commit "$full" --version "$version" --previous "$prev" --baseline "${KILN_API_BASELINE:-}" --candidate "$guard/candidate" --work "$guard" 2>&1 | tee -a "$log" || guard_ok=0
  rm -rf -- "$guard/candidate"
  ((guard_ok)) || die "a stable release is compared with the release before it, and that cannot be done as it is (above)"
  prev=$(sed -n 's/^previous=//p' "$guard/result")
  gate_old=$(sed -n 's/^previous_commit=//p' "$guard/result")
  unset KILN_API_GATE_REPO  # api-gate.sh must use the same repository and the resolved commits
  stable_baseline=$(sed -n 's/^api_baseline=//p' "$guard/result")
  [[ -n $prev && -n $gate_old && -e $stable_baseline ]] || die "the stable release check left no result in $guard/result"
  note "KILN_API_BASELINE: the checked copy $stable_baseline of ${KILN_API_BASELINE:-} (pack.sh reads the copy)"
  export KILN_API_BASELINE=$stable_baseline
fi
compare_public_api() {
  local prev=$1 gate_old=$2
  step "API gate: the public API since $prev"
  "$here/api-gate.sh" removed "$gate_old" "${gate_new[@]}" 2>&1 | tee -a "$log" || die "shipped API was removed since $prev (above): the mod API is additive"
  "$here/api-gate.sh" version-rule "$gate_old" "${gate_new[@]}" 2>&1 | tee -a "$log" || die "new API needs a higher API version (above)"
}
if [[ -z $prev ]]; then
  note "WARNING: no previous v* tag: the API gate has nothing to compare with (removed API and the API version are not checked)"
else
  compare_public_api "$prev" "$gate_old"
  if ((stable_release)); then
    # A launcher-only release has a runtime but no package. Also protect the previous full SDK release.
    while read -r prior revision; do
      if [[ $prior == also_compare=* ]]; then compare_public_api "${prior#also_compare=}" "$revision"; fi
    done <"$guard/result"
  fi
fi
# The API compat gate in pack.sh (tools/release/apicompat.sh) compares the SDK's assemblies with the last release's:
# KILN_API_BASELINE, a folder (an unzipped Kiln.Api.<ver>.nupkg) or that .nupkg. A wrong one stops here, not an hour
# later in pack.sh; none is a loud warning (pack.sh's own runs under quiet, into the log only) and the release goes on.
api_compat=1
if [[ -n ${KILN_API_BASELINE:-} ]]; then
  b=$(realpath -m -- "$KILN_API_BASELINE")
  if [[ -d $b ]]; then
    [[ -n $(find "$b" -name Kiln.Api.dll -type f -print -quit) ]] || die "KILN_API_BASELINE=$b holds no Kiln.Api.dll (an unzipped Kiln.Api.<ver>.nupkg of the last release)"
  elif [[ -f $b && $b == *.nupkg ]]; then
    python3 -I -c 'import sys, zipfile; sys.exit(0 if any(n.endswith("/Kiln.Api.dll") for n in zipfile.ZipFile(sys.argv[1]).namelist()) else 1)' "$b" 2>/dev/null \
      || die "KILN_API_BASELINE=$b is not a Kiln.Api .nupkg holding Kiln.Api.dll"
  else
    die "KILN_API_BASELINE=$b does not exist or is neither a folder nor a .nupkg"
  fi
  export KILN_API_BASELINE=$b
  note "API compat gate: pack.sh compares the SDK's assemblies with $b"
else
  api_compat=0
  note "WARNING: ****************************************************************************************"
  note "WARNING: KILN_API_BASELINE is not set: pack.sh's API compat gate will NOT run."
  note "WARNING: Nothing compares this release's SDK assemblies (Kiln.Api, Kiln.Testing, the services) with the last"
  note "WARNING: release's: a removed or changed public member would ship unnoticed (the PublicAPI record gate above"
  note "WARNING: still ran). Set KILN_API_BASELINE to the last release's Kiln.Api.<ver>.nupkg, or to it unzipped."
  note "WARNING: ****************************************************************************************"
fi

# ---------------------------------------------------------------- the agent API index
# Generated before the export so the export carries it. A release exports a commit: the index has to be committed, so a release
# whose index changed stops here (the files are regenerated in the working tree: commit them, then run again). Only when the
# checkout has the released commit's API inputs (the same commit, or one that only adds release tools), all committed; a test
# build, a launcher-only build and --commit of a revision with another API export the committed index as it is (tools/check.sh's
# `index` stage holds it current in every commit). --resume of the same commit takes the earlier run's word for it (stamp
# api-index); its XML build stays in $work/api-index for the second run below.
# This part decides (index_gate, docs_gate); run_gates below does the work.
api_index=$repo/agent/skills/kiln-modding/references/api-index api_index_xml="" index_gate=0 docs_gate=0
# The API index and the doc gate read one build of the documented projects, and the doc gate builds the modding site that the
# folder gets. KILN_DOCS_ONCE=0: a build for each of them and the site built in the assemble step, as before. (So too when
# KILN_RELEASE_OVERLAY brings another tools/docs-site: it is copied over the export only later.)
docs_once=1
if [[ ${KILN_DOCS_ONCE:-} == 0 || -e ${KILN_RELEASE_OVERLAY:-$work/no-overlay}/tools/docs-site ]]; then docs_once=0; fi
docs_site=$work/preflight/site
if ((!launcher_only)) && ((!worktree)) && [[ $channel != beta ]] && [[ -f $repo/tools/docs-site/api_index.py ]]; then
  api_inputs=(managed native/core/abi crates/sfi/kiln-abi agent/skills/kiln-modding tools/docs-site/api_index.py)
  if ! git -C "$repo" diff --quiet "$full" HEAD -- "${api_inputs[@]}"; then
    note "API index: the checkout's API inputs are not those of $commit: not regenerated, the committed index is exported"
  elif ! git -C "$repo" diff --quiet HEAD -- "${api_inputs[@]}"; then
    die "the working tree has uncommitted changes in the API inputs or the agent API index (git status): a release builds a commit, commit them first"
  elif ((resume)) && resume_py check --work "$work" --stage api-index --commit "$full" --key "$preflight_key"; then
    api_index_xml=${KILN_API_XML:-$work/api-index/artifacts/bin}
    note "API index: current (checked for $KILN_GIT by the run before: reused)"
  else
    api_index_xml=${KILN_API_XML:-$work/api-index/artifacts/bin}
    index_gate=1
  fi
fi

# ---------------------------------------------------------------- the doc gate, early
# A public type or member with no XML summary stops the release (KILN_DOCS_STRICT=1). Found early here: the
# managed projects with a PublicAPI record
# (the SDK's assemblies: Kiln.Api, Kiln.Testing, Kiln.Game, Kiln.TestKit, the services) built for their XML docs as
# pack.sh builds them (GenerateDocumentationFile), then tools/docs-site/build.sh over their DLLs and XML docs: the modding
# site, which the assemble step takes, or with --preflight-only just the gate in it (--gate-only: docfx metadata, then
# undocumented.py strict, the same messages), as tools/check.sh's stage `docs` does. In
# <work>/preflight, from an export of its own: a --preflight-only run never touches a build that --resume could go on
# with. --resume of the same commit reuses a gate that passed (stamp preflight-docs) and its site (docs-site).
if ((!launcher_only)) && { ((worktree)) && [[ -f $repo/tools/docs-site/build.sh ]] || { ((!worktree)) && git -C "$repo" cat-file -e "$full:tools/docs-site/build.sh" 2>/dev/null; }; }; then
  if ((resume)) && resume_py check --work "$work" --stage preflight-docs --commit "$full" --key "$preflight_key"; then
    note "doc gate: passed for $KILN_GIT in the run before (reused)"
  else
    docs_gate=1
  fi
else
  note "doc gate: no modding site in this build (--launcher-only, or no tools/docs-site/build.sh): nothing to check"
fi
# the documented projects' build, its DLLs and XML docs in $ds
pf=$work/preflight ds=$work/preflight/docstage docs_out=$work/preflight/dotnet site_args=(--gate-only)
if ((docs_once)); then docs_out=$work/api-index/artifacts; fi   # where the index and remote-build.sh look for the XML docs
# the whole site only for a run that ships it: the names that have no docs stop both alike
if ((docs_once && !preflight_only)); then site_args=("$docs_site"); fi
compile_docs() {
  step "the SDK assemblies' XML docs (for the $( ((docs_once && index_gate)) && echo 'API index and the ')doc gate)"
  # nothing of an earlier run: a build that was cut off, or a project that is gone since
  if ((docs_once)); then rm -rf -- "$docs_out"; fi
  resume_py begin --work "$work" --stage preflight-docs
  cur_stage=preflight-docs
  export_tree "$pf/src"
  (cd "$pf/src" && find . -type f -printf '%P\0') >"$pf/src-files"   # for the site's guide pages, as $work/src-files
  # newer than any earlier build in $docs_out (the export has the commit's times; lib/run-locks.sh)
  fresh_mtimes "$pf/src" "$(date +%s)" || die "cannot set the preflight export's file times ($pf/src)"
  mapfile -t pf_gated < <(find "$pf/src/managed" -name PublicAPI.Shipped.txt -not -path '*/bin/*' -not -path '*/obj/*' | LC_ALL=C sort)
  ((${#pf_gated[@]})) || die "doc gate: no managed project in $commit has a PublicAPI.Shipped.txt"
  pf_projects=()
  for f in "${pf_gated[@]}"; do
    p=("${f%/*}"/*.csproj)
    [[ ${#p[@]} == 1 && -f ${p[0]} ]] || die "doc gate: ${f%/*} has a PublicAPI.Shipped.txt but not exactly one .csproj"
    pf_projects+=("${p[0]}")
  done
  { echo '<Solution>'
    for p in "${pf_projects[@]}"; do echo "  <Project Path=\"$(realpath --relative-to="$pf" "$p")\" />"; done
    echo '</Solution>'; } >"$pf/gated.slnx"
  quiet low dotnet build "$pf/gated.slnx" -c Release --artifacts-path "$docs_out" -v q -nologo \
    -p:ShouldUnsetParentConfigurationAndPlatform=false -p:GenerateDocumentationFile=true -p:KilnPackNoWarn='CS1591%3BCS1573'
  noxml=()
  rm -rf "$ds" && mkdir -p "$ds"
  for p in "${pf_projects[@]}"; do
    n=$(basename "$p" .csproj) d=$docs_out/bin/$(basename "$p" .csproj)/release
    if [[ ! -f $d/$n.dll || ! -f $d/$n.xml ]]; then noxml+=("$n"); continue; fi
    # with the DLLs it needs, which docfx looks into, as in pack.sh's stage (but Kiln.TestKit's: it has a stage of its own there)
    if ((docs_once)) && [[ $n != Kiln.TestKit ]]; then
      for f in "$d"/*.dll; do [[ -e $ds/${f##*/} ]] || cp "$f" "$ds/"; done
    fi
    cp "$d/$n.dll" "$d/$n.xml" "$ds/"
  done
  # Kiln.Host only lets docfx resolve Kiln.TestKit's references (docfx.json leaves it out of the reference)
  if [[ -f $docs_out/bin/Kiln.Host/release/Kiln.Host.dll ]]; then cp "$docs_out/bin/Kiln.Host/release/Kiln.Host.dll" "$ds/"; fi
  if ((${#noxml[@]})); then
    note "WARNING: doc gate: no XML docs for ${noxml[*]} (not judged here)"
    site_args=(--gate-only)   # a site without them is not the release's
  fi
}
check_api_index() {
  step "agent API index"
  # the release form: the mod API this release ships (its unshipped lines carry it; Codex R4-09)
  api_release=$("$here/api-gate.sh" api-version "$full") || die "no mod API in $full's managed/Kiln.Api/Mods.cs"
  if [[ -n ${KILN_API_XML:-} ]] || ((docs_once && docs_gate)); then
    quiet low python3 -I "$repo/tools/docs-site/api_index.py" --xml "$api_index_xml" --release-api "$api_release"
  else
    quiet low python3 -I "$repo/tools/docs-site/api_index.py" --build-dir "$work/api-index" --release-api "$api_release"
  fi
  if [[ -n $(git -C "$repo" status --porcelain -- "$api_index") ]]; then
    git -C "$repo" status --short -- "$api_index" | head -20 | tee -a "$log"
    die "the agent API index was out of date and is regenerated in $repo (above): commit it, new and removed parts included (git -C $repo add -A -- agent/skills/kiln-modding/references/api-index && git -C $repo commit -m 'skill: regenerate the API index' -- agent/skills/kiln-modding/references/api-index) and run the release again"
  fi
  resume_py done --work "$work" --stage api-index --commit "$full" --key "$preflight_key" || die "cannot stamp the API index check"
  note "API index: current"
}
check_docs() {
  step "doc gate: tools/docs-site/build.sh$([[ ${site_args[0]} == --gate-only ]] && echo " --gate-only" || echo ", the modding site"), KILN_DOCS_STRICT=1"
  rm -rf "$docs_site"
  if ! KILN_OUT="$pf/out" KILN_DOCS_STAGE="$ds" KILN_DOCS_STRICT=1 KILN_DOCS_TRACKED="$pf/src-files" KILN_SDK_VERSION="$version" \
      low "$pf/src/tools/docs-site/build.sh" "${site_args[@]}" >"$pf/docs-gate.log" 2>&1; then
    cat "$pf/docs-gate.log" >>"$log"
    if grep -q '^undocumented: [0-9]' "$pf/docs-gate.log"; then
      sed -n '/^undocumented: [0-9]/,/^KILN_DOCS_STRICT/p' "$pf/docs-gate.log" >&2
      die "the doc gate failed (above): the release's docs build stops on these names; write their doc comments, commit, and run again"
    fi
    tail -15 "$pf/docs-gate.log" >&2
    die "the doc gate or the modding site could not be built (above; log $pf/docs-gate.log)"
  fi
  grep '^undocumented: ' "$pf/docs-gate.log" | tee -a "$log"
  resume_py done --work "$work" --stage preflight-docs --commit "$full" --key "$preflight_key" || die "cannot stamp the doc gate"
  if [[ ${site_args[0]} != --gate-only ]]; then
    resume_py done --work "$work" --stage docs-site --commit "$full" --key "$preflight_key" "$docs_site" || die "cannot stamp the modding site"
  fi
  cur_stage=""
}
run_gates() {
  local log=$log
  if [[ ${1:-} == bg ]]; then log=$work/gates.log; : >"$log"; fi
  if ((docs_gate && docs_once)); then compile_docs; fi
  if ((index_gate)); then check_api_index; fi
  if ((docs_gate && !docs_once)); then compile_docs; fi
  if ((docs_gate)); then check_docs; fi
}
# Beside the first compiles, which need nothing of them; gates_seen (above) collects them. KILN_GATES_BACKGROUND=0: here, as before.
if ((!preflight_only && (index_gate || docs_gate))) && [[ ${KILN_GATES_BACKGROUND:-} != 0 ]]; then
  run_gates bg & gates_pid=$!
  note "preflight: passed but for the API index and the doc gate, which run beside the build (log: $work/gates.log) ($(($(date +%s) - t0))s)"
else
  run_gates
  note "preflight: passed ($(($(date +%s) - t0))s)"
fi
if ((preflight_only)); then
  note "--preflight-only: nothing built (log: $log)"
  exit 0
fi

# ---------------------------------------------------------------- 1. export
# The export of the commit in $work/src. A run builds it anew (export_mode full); --resume keeps the one its stamp names
# (reuse), or brings it from that commit to this one file by file (sync: the files that changed are copied from a new
# export and get the time of now, the rest keep theirs, so incremental builds see exactly the change; lib/resume.py).
src=$work/src
overlay_sum=""
if [[ -n ${KILN_RELEASE_OVERLAY:-} ]]; then
  [[ -d $KILN_RELEASE_OVERLAY ]] || die "KILN_RELEASE_OVERLAY=$KILN_RELEASE_OVERLAY is no folder"
  overlay_sum=$(resume_py digest "$(realpath -e -- "$KILN_RELEASE_OVERLAY")") || die "cannot read KILN_RELEASE_OVERLAY=$KILN_RELEASE_OVERLAY"
fi
export_key=$stamps/export.key
printf 'version=%s\nsrc=%s\noverlay=%s\n' "$version" "$src" "$overlay_sum" >"$export_key"
# A stable preflight checked a fresh export. Before reusing or syncing the build tree, verify its
# API, registry and comparison inputs too. Older stamps covered only the tarballs and file list.
guarded_sources=()
if ((stable_release)); then
  # registrygen also verifies the native descriptors and game function headers packed in Kiln.Sdk.
  printf 'guarded_sources=2\n' >>"$export_key"
  guarded_sources=("$src/managed" "$src/schema" "$src/crates/kiln-manage/src"
                   "$src/native/core/abi" "$src/native/core/src" "$src/native/services/content/registry"
                   "$src/tools/release/apicompat.sh" "$src/tools/release/apicompat-report")
fi
export_mode=full export_from=""
# export-base normally allows an interrupted sync to restart without validating the stamp.
if ((resume)) && { ((!stable_release)) || [[ ! -e $stamps/export.pending ]]; }; then
  export_from=$(resume_py export-base --work "$work" --key "$export_key") || die "cannot read the export's stamp"
  if [[ $export_from == "$full" ]]; then export_mode=reuse; elif [[ -n $export_from ]]; then export_mode=sync; fi
fi
# source_tarball PARENT: the source as exported (PARENT/src), before any build writes into it
source_tarball() {
  tar --sort=name --owner=0 --group=0 --numeric-owner --mode='u=rwX,go=rX' --mtime="@$SOURCE_DATE_EPOCH" -C "$1" \
    --transform "s|^src|kiln-$version|" -czf "$work/source/kiln-$version-src.tar.gz" src
}
case $export_mode in
  reuse) step "export: $src holds $KILN_GIT already (stamped by the run before: reused)" ;;
  sync)
    step "export: $src from ${export_from:0:7} to $KILN_GIT (only the changed files)"
    export_tree "$work/src-next/src"
    resume_py sync --work "$work" --repo "$repo" --src "$src" --pristine "$work/src-next/src" --base "$export_from" \
      --commit "$full" --key "$export_key" >"$work/src-sync.txt" || die "cannot bring $src to $KILN_GIT"
    note "export: $(grep -c . "$work/src-sync.txt" || true) paths changed since ${export_from:0:7} ($work/src-sync.txt)"
    rm -f "$work"/source/kiln-*-src.tar.gz
    source_tarball "$work/src-next"
    (cd "$work/src-next/src" && find . -type f -printf '%P\0') > "$work/src-files"
    rm -rf "$work/src-next"
    ;;
  full)
    step "export $( ((worktree)) && echo "working tree" || echo "$commit") to $src"
    export_tree "$src"
    ((worktree)) && note "working tree of $sha (with uncommitted and untracked files): a test build, never a release"
    # the source as exported, before any build writes into it
    mkdir -p "$work/source"
    rm -f "$work"/source/*.tar.gz
    source_tarball "$work"
    # the exported files (NUL-separated): the modding site's guide stages these pages and checks its links against them,
    # since the export has no .git (tools/docs-site/stage-guide.py, KILN_DOCS_TRACKED)
    (cd "$src" && find . -type f -printf '%P\0') > "$work/src-files"
    ;;
esac
# KILN_RELEASE_OVERLAY=DIR (trial builds of build-script changes only): DIR's files are copied over the export after
# the source tarball, so a trial builds one commit's sources (and stamps) with newer tools/package or tools/launcher
# scripts, for a byte-by-byte comparison with a build of that commit. The folder says so; never publish it.
if [[ -n ${KILN_RELEASE_OVERLAY:-} ]]; then
  [[ $export_mode == reuse ]] || cp -a "$KILN_RELEASE_OVERLAY"/. "$src"/
  built_from="$built_from with build scripts from $KILN_RELEASE_OVERLAY (a test build, not a release)"
  note "WARNING: KILN_RELEASE_OVERLAY: $(cd "$KILN_RELEASE_OVERLAY" && find . -type f | sed 's,^\./,,' | tr '\n' ' ')copied over the export: a test build, never publish it"
fi
# The full release version in the builds: native/CMakeLists.txt (kiln_version.h: the core's and the proxy's version),
# managed/KilnVersion.props (the assemblies' informational version and Kiln.Api's Kiln.Build stamp) and
# tools/package/stage.sh (kiln-runtime.json, so the runtime zip's name) read the export's VERSION. Written after the
# source tarball and the check above: the tarball keeps VERSION as committed. (Only when it differs: a resumed export
# keeps the file and its time, so the builds that read it are not redone for nothing.)
[[ $(cat "$src/VERSION" 2>/dev/null) == "$version" ]] || printf '%s\n' "$version" >"$src/VERSION"
export KilnVersion=$version
# ShroudForge's runtime (submodule third_party/shroudforge, a GPL-3 component): git archive leaves submodules out, so
# export the fork at the pinned commit with its own submodules, ship that as its corresponding source, and build from it.
# A resumed export keeps the one it has when it is of this pin (KILN-SOURCE-COMMIT) and its tarball is there.
sfpin=$(git -C "$repo" ls-tree "${full:-HEAD}" third_party/shroudforge | awk '$2 == "commit" {print $3}')
if [[ -d $src/gpl/kiln-eml && -z $sfpin ]]; then die "release has no pinned ShroudForge submodule"; fi
# A release always builds the exported pin, regardless of a developer override.
unset KILN_SHROUDFORGE_SRC
if [[ -n $sfpin ]]; then
  sf_tar=$work/source/shroudforge-kiln-${sfpin:0:12}-src.tar.gz
  if [[ $export_mode == full || ! -s $sf_tar || $(cat "$src/third_party/shroudforge/KILN-SOURCE-COMMIT" 2>/dev/null) != "frostdev-ops/shroudforge $sfpin" ]]; then
    if [[ $export_mode != full ]]; then
      rm -rf -- "$src/third_party/shroudforge" "$work"/source/shroudforge-kiln-*-src.tar.gz && mkdir -p "$src/third_party/shroudforge"
    fi
    "$lib/sf-source.sh" "$repo/third_party/shroudforge" "$sfpin" "$sf_tar" \
      "$src/third_party/shroudforge" >>"$log" 2>&1 || die "cannot export ShroudForge's source at $sfpin (git submodule update --init --recursive third_party/shroudforge)"
    # (a full export gets the time of now below, all of it)
    if [[ $export_mode != full ]]; then fresh_mtimes "$src/third_party/shroudforge" "$(date +%s)" || die "cannot set ShroudForge's file times"; fi
  fi
  note "ShroudForge runtime source: source/shroudforge-kiln-${sfpin:0:12}-src.tar.gz"
fi
date_iso=$(date -u -d "@$SOURCE_DATE_EPOCH" +%Y-%m-%d)
# git archive gives every exported file the commit's time, and Cargo counts a crate as built when no input is newer than
# its last build: a reused target folder ($work/cargo, KILN_GLIBC_DIR/cargo) that last built a later commit would keep
# that commit's code. The whole export (ShroudForge's and an overlay's files too) gets the time of now instead, newer
# than any earlier build; the source tarballs above keep the commit's (lib/run-locks.sh, fresh_mtimes). A synced export
# gave the time of now to the files it changed.
if [[ $export_mode == full ]]; then
  fresh_mtimes "$src" "$(date +%s)" || die "cannot set the export's file times ($src)"
fi
if [[ $export_mode != reuse ]] && ((!worktree)); then
  resume_py done --work "$work" --stage export --commit "$full" --key "$export_key" -- "$work/source" "$work/src-files" "${guarded_sources[@]}" \
    || die "cannot stamp the export"
fi

# ---------------------------------------------------------------- 2. environment
export KILN_OUT=$work/out CARGO_TARGET_DIR=$work/cargo
# the SDK packages carry the release's version, or the test build's (managed/Kiln.Sdk/pack.sh), and kiln (the CLI) is
# built knowing it
export KILN_SDK_VERSION=$sdk_release
# the build folder of the run (its intermediate files): new for a run, kept by --resume (the stages it reuses made their
# files there; a stage that was cut off has its own removed below, once the plan names it)
((resume)) || rm -rf "$KILN_OUT"
mkdir -p "$KILN_OUT"
# no build paths in the binaries: the home folder and the export become neutral prefixes; KILN_RELEASE_BUILD drops
# the "tree this was built from" defaults of kilnctl and kiln
unset RUSTFLAGS
export CARGO_ENCODED_RUSTFLAGS="--remap-path-prefix=$work=/build/work"$'\x1f'"--remap-path-prefix=$HOME=/build"$'\x1f'"--remap-path-prefix=$src=/kiln" KILN_RELEASE_BUILD=1
# Only a launcher that is built to be published sends the usage counts (launcher/src-tauri/src/usage_counts.rs):
# --to-publish. Never inherited.
unset KILN_LAUNCHER_RELEASED
if ((to_publish)); then export KILN_LAUNCHER_RELEASED=1; fi
# Public, Nexus-approved desktop registration, shared by the direct/Nexus Linux and Windows builds.
# Launcher build.rs rejects official builds without valid values; approval/live-provider proof remains manual.
export KILN_NEXUS_ENABLED KILN_NEXUS_OAUTH_CLIENT_ID KILN_NEXUS_OAUTH_REDIRECT_URI
export ContinuousIntegrationBuild=true DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1 NO_STRIP=${NO_STRIP:-true}
# Rust: one toolchain for everything this machine builds (the Windows cross-builds; with --host-build the Linux files
# too): the version the Linux build image has (linux-build/Dockerfile, RUST_VERSION). rustup's `stable` can move while
# a release builds: 0.2.0-dev.26's first build stopped with "not applicable to the 'stable' toolchain" when it did. A
# version number cannot move. KILN_RELEASE_RUST names another version for a trial build.
pin_rust() {
  local target=$1 want
  want=${KILN_RELEASE_RUST:-$(sed -n 's/^ARG RUST_VERSION=//p' "$here/linux-build/Dockerfile")}
  [[ $want =~ ^[0-9]+\.[0-9]+\.[0-9]+$ ]] \
    || die "no Rust version to build with: '$want' (ARG RUST_VERSION in tools/release/linux-build/Dockerfile, or KILN_RELEASE_RUST)"
  if command -v rustup >/dev/null 2>&1; then
    rustup run "$want" rustc --version >/dev/null 2>&1 \
      || die "Rust $want is not installed here: rustup toolchain install $want --profile minimal --target $target"
    rustup target list --toolchain "$want" --installed 2>/dev/null | grep -qx "$target" \
      || die "Rust $want has no $target target here: rustup target add --toolchain $want $target"
    export RUSTUP_TOOLCHAIN=$want
  else
    [[ $(rustc --version 2>/dev/null) == "rustc $want "* ]] \
      || die "rustc here is '$(rustc --version 2>&1 | head -1)', but the release builds with Rust $want (install rustup, or that version)"
    # Without rustup nothing lists the installed targets: ask rustc where that target's library would be, and look.
    local lib
    lib=$(rustc --print target-libdir --target "$target" 2>/dev/null) || lib=
    [[ -n $lib ]] && compgen -G "$lib/libstd-*.rlib" >/dev/null \
      || die "rustc $want here has no $target library (looked in '${lib:-nowhere: rustc does not know the target}'): install that target for it, or use rustup (rustup toolchain install $want --profile minimal --target $target)"
  fi
  note "Rust $want for the files built on this machine (the Linux build image has the same)"
}
pin_rust x86_64-pc-windows-msvc
cache=${KILN_RELEASE_CACHE:-$HOME/.cache/kiln-release}
mkdir -p "$cache"
# pinned downloads (each script checks its hash): .NET for the runtime, netcoredbg for the vsix; reused when cached
seed() { # name, destination, candidates...
  local name=$1 dest=$2; shift 2
  if [[ ! -f $cache/$name ]]; then for c in "$@"; do [[ -f $c ]] && { cp "$c" "$cache/$name"; break; }; done; fi
  if [[ -f $cache/$name ]]; then mkdir -p "$(dirname "$dest")" && cp "$cache/$name" "$dest"; fi
}
seed dotnet-runtime-win-x64.zip "$src/.cache/dotnet-win-x64/runtime.zip" "$repo/.cache/dotnet-win-x64/runtime.zip"
# the Python the Windows launcher ships for the cook tools (tools/package/fetch-python.sh checks its sha256)
pyv=$(sed -n 's/^VERSION=\(.*\)$/\1/p' "$src/tools/package/fetch-python.sh")
seed "python-$pyv-embed-amd64.zip" "$src/.cache/python-win-x64/python.zip" "$repo/.cache/python-win-x64/python.zip"
nc=$(sed -n 's/^const VERSION = "\(.*\)";/\1/p' "$src/tools/vscode/scripts/fetch-netcoredbg.mjs")
seed "netcoredbg-$nc-win64.zip" "$KILN_OUT/vscode/netcoredbg/$nc/netcoredbg-win64.zip" "$repo"/.out/*/netcoredbg/"$nc"/netcoredbg-win64.zip
signing=0
if "$here/authenticode.sh" available; then signing=1; note "Authenticode: signing Windows files"; else note "Windows files unsigned (no authenticode.env)"; fi
# The Windows launcher builds (Tauri's NSIS bundler, on this machine) need makensis, and a signed setup also NSIS's own
# plugins: Tauri copies them from $NSIS_PATH, else /usr/share/nsis (tools/launcher/build-windows.sh looks beside makensis
# too). Checked here, before an hour of building, not at the bundle step.
if ((!skip_windows)); then
  makensis=$(command -v makensis) || die "the Windows setup needs makensis (NSIS) on PATH"
  if ((signing)) && [[ -z ${NSIS_PATH:-} && ! -d /usr/share/nsis/Plugins/x86-unicode ]]; then
    nsis_root=$(dirname "$(dirname "$(readlink -f "$makensis")")")
    for d in "$nsis_root/share/nsis" "$nsis_root"; do
      if [[ -d $d/Plugins/x86-unicode ]]; then export NSIS_PATH=$d; break; fi
    done
    [[ -n ${NSIS_PATH:-} ]] || die "a signed Windows setup needs NSIS's plugins (Plugins/x86-unicode): none in /usr/share/nsis or beside $makensis; set NSIS_PATH to the NSIS folder that has them"
  fi
  ((signing)) && note "NSIS plugins for the signed setup: ${NSIS_PATH:-/usr/share/nsis}"
fi
# Tauri keeps its NSIS toolset in $XDG_CACHE_HOME/tauri/NSIS (else ~/.cache) and, on Linux, removes and rebuilds it on
# every Windows build (it checks for an NSIS.exe it never puts there), so two builds sharing it race. Each run's Windows
# builds get their own cache folder in its work folder; cargo-xwin's MSVC CRT/SDK cache (large, downloaded once) stays
# the shared one.
win_env=(env XDG_CACHE_HOME="$work/xdg-cache" XWIN_CACHE_DIR="${XWIN_CACHE_DIR:-${XDG_CACHE_HOME:-$HOME/.cache}/cargo-xwin}")
sign_pe() { if ((signing)); then "$here/authenticode.sh" sign "$@" | tee -a "$log"; fi; }
# linux COMMAND...: runs a Linux build command (cargo, build-linux.sh, notices.py for the AppImage) where the Linux files
# are built: the Ubuntu 22.04 container (tools/release/linux-build/run.sh; $src, $work and tools/release mounted at
# their own paths), or this machine with --host-build. $lin_target is its cargo target dir. The updater key never goes
# into the container: the finished AppImage is signed on this machine (8. below).
glibc_max=2.35
if ((host_build)); then
  lin_target=$CARGO_TARGET_DIR
  linux() { low "$@"; }
  note "--host-build: the Linux files are built on this machine (glibc $(ldd --version | sed -n '1s/.* //p')): NOT portable, never publish this folder"
else
  export KILN_GLIBC_DIR=$glibc
  lin_target=$glibc/cargo
  # the container's crate cache shows as /build/.cargo, like the host's ~/.cargo under the /build prefix above
  lin_rustflags="$CARGO_ENCODED_RUSTFLAGS"$'\x1f'"--remap-path-prefix=$glibc/cargo-home=/build/.cargo"
  linux() {
    local nice=()
    [[ ${KILN_RELEASE_NICE:-} == 1 ]] && nice=(--nice)
    CARGO_TARGET_DIR=$lin_target CARGO_ENCODED_RUSTFLAGS=$lin_rustflags "$here/linux-build/run.sh" "${nice[@]}" \
      --mount "$src" --mount "$work" --ro "$here" \
      --env KILN_GIT --env SOURCE_DATE_EPOCH --env KILN_OUT --env CARGO_TARGET_DIR --env KILN_SDK_VERSION --env CARGO_ENCODED_RUSTFLAGS \
      --env KILN_NEXUS_ENABLED --env KILN_NEXUS_OAUTH_CLIENT_ID --env KILN_NEXUS_OAUTH_REDIRECT_URI \
      --env KILN_RELEASE_BUILD --env KILN_LAUNCHER_RELEASED --env KILN_COOK_HELPERS --env ContinuousIntegrationBuild --env NO_STRIP \
      --env KILN_LAUNCHER_CHANNEL --env KILN_LAUNCHER_BETA --env KILN_LAUNCHER_BASE_RELEASE --env KILN_BUILD_BETA -- "$@"
  }
  step "Linux build image (Ubuntu 22.04, glibc $glibc_max)"
  image=$("$here/linux-build/image.sh" 2>>"$log") || { tail -40 "$log" >&2; die "the Linux build image did not build"; }
  KILN_LINUX_IMAGE=$(docker image inspect --format '{{.Id}}' "$image")
  export KILN_LINUX_IMAGE
  note "Linux files: built in $image ($KILN_LINUX_IMAGE); cargo target $lin_target"
fi

# ---------------------------------------------------------------- the stages: stamps and the resume plan
# Each stage below runs inside `if stage_run NAME; then ... stage_done NAME OUTPUT...; fi` (lib/resume.py; releasing.md,
# "The preflight, and resuming a build"). The plan says which run: all of them without --resume; with it, those from
# the first stage whose stamp does not hold. The key: what changes a stage's files besides its input paths. tooling:
# the release scripts run from this checkout, not the export: "commit" when tools/release is the commit's, else a
# digest of the difference.
tooling=commit
if ((!worktree)) && { ! git -C "$repo" diff --quiet "$full" -- tools/release || [[ -n $(git -C "$repo" ls-files -o --exclude-standard -- tools/release) ]]; }; then
  tooling=$({ git -C "$repo" diff "$full" -- tools/release; (cd "$repo" && git ls-files -o --exclude-standard -z -- tools/release | xargs -0 -r sha256sum); } | sha256sum | cut -c1-16)
fi
{
  printf 'version=%s\nname=%s\nbuild_id=%s\nchannel=%s\n' "$version" "$name" "$build_id" "$channel"
  printf 'launcher_only=%s\nskip_windows=%s\nhost_build=%s\nnexus_build=%s\nsigning=%s\n' "$launcher_only" "$skip_windows" "$host_build" "$nexus_build" "$signing"
  if ((signing)) && [[ -n ${KILN_SIGN_RELAY:-} ]]; then
    printf 'signing_identity=%s\n' "${KILN_SIGN_RELAY_IDENTITY:?whose signatures these are}"
  elif ((signing)); then
    signing_sum=$(resume_py digest "$(realpath -e -- "${KILN_AUTHENTICODE_ENV:-$HOME/.config/kiln-release/authenticode.env}")") \
      || die "cannot fingerprint the Authenticode settings"
    printf 'signing_identity=%s\n' "$signing_sum"
  fi
  printf 'image=%s\nglibc=%s\nrust=%s\ndotnet=%s\ntooling=%s\noverlay=%s\n' "${KILN_LINUX_IMAGE:-}" "${glibc:-}" \
    "$(rustc --version 2>/dev/null)" "$(cd "$src" && dotnet --version 2>/dev/null)" "$tooling" "$overlay_sum"
  for v in KILN_LAUNCHER_CHANNEL KILN_LAUNCHER_BETA KILN_LAUNCHER_BASE_RELEASE KILN_NEXUS_ENABLED KILN_NEXUS_OAUTH_CLIENT_ID \
      KILN_NEXUS_OAUTH_REDIRECT_URI KILN_API_BASELINE KILN_SF_CACHE NO_STRIP NSIS_PATH CC CXX XWIN_ROOT XWIN_CACHE_DIR; do
    # Unset and empty differ for compiled capabilities (notably KILN_NEXUS_ENABLED).
    if [[ -v $v ]]; then printf '%s=%s\n' "$v" "${!v}"; else printf '%s_unset=1\n' "$v"; fi
  done
} >"$stamps/key"
# External inputs are content-addressed too: replacing a baseline or updating the site's wiki at the same path must
# not reuse an earlier API gate or MCP bundle. The folder's output path is part of its identity, not just its contents.
notes_sum="" baseline_sum="" site_sum=""
[[ -n $notes ]] && notes_sum=$(resume_py digest "$notes")
if [[ -n ${KILN_API_BASELINE:-} ]]; then
  baseline_sum=$(resume_py digest "$KILN_API_BASELINE") || die "cannot fingerprint KILN_API_BASELINE"
fi
mcp_site=${KILN_SITE_DIR:-$HOME/Work/frostdev.io}
if ((!launcher_only)) && [[ -d $mcp_site/src/content/kiln-wiki ]]; then
  site_sum=$(resume_py digest "$(realpath -e -- "$mcp_site/src/content/kiln-wiki")") || die "cannot fingerprint the MCP wiki pages"
  if [[ -f $mcp_site/public/kiln/known-issues.json ]]; then
    site_sum+=";$(resume_py digest "$(realpath -e -- "$mcp_site/public/kiln/known-issues.json")")" || die "cannot fingerprint the MCP known problems"
  fi
fi
feed_url=${KILN_FEED_URL:-https://frostdev.io/kiln/downloads/$name/sdk/feed/}
# (--to-publish is baked into the launchers: they and what follows are built again when it changes)
stage_keys=(--stage-key "launcher-linux:to_publish=$to_publish" --stage-key "sdk:baseline=$baseline_sum" --stage-key "folder:notes=$notes_sum"
            --stage-key "folder:feed=$feed_url" --stage-key "folder:out=$out" --stage-key "folder:site=$site_sum")
# the switches that decide how a stage makes its files (0: off, anything else is on)
stage_keys+=(--stage-key "launcher-linux-final:compile_once=$([[ ${KILN_LAUNCHER_COMPILE_ONCE:-} == 0 ]] || echo 1)")
stage_keys+=(--stage-key "launcher-windows:store_runtime=$([[ ${KILN_SETUP_STORE_RUNTIME:-} == 0 ]] || echo 1)")
stage_keys+=(--stage-key "launcher-windows:sign_once=$([[ ${KILN_SIGN_ONCE:-} == 0 ]] || echo 1)")
stage_keys+=(--stage-key "folder:docs_once=$docs_once")
# checks that passed without the labs are not done when the labs are asked for (without the word their key is what it always was)
[[ " ${KILN_PIPE_STAGES:-} " != *" gate "* ]] || stage_keys+=(--stage-key "checks:gate=1")
order=(cook-tools cli)
[[ -f $src/gpl/kiln-eml/kiln-eml/src/kiln_eml_inspect.rs ]] && order+=(eml-inspect)
order+=(runtime launcher-linux)
((skip_windows)) || order+=(launcher-windows)
order+=(launcher-linux-final)
((launcher_only)) || order+=(sdk samples)
order+=(folder)
((checks)) && order+=(checks)
plan_args=()
((resume)) && plan_args+=(--resume)
[[ $export_mode == full ]] && ((resume)) && plan_args+=(--all "the export was made anew")
resume_py plan --work "$work" --repo "$repo" --commit "$full" --key "$stamps/key" "${stage_keys[@]}" \
  --order "$(IFS=,; echo "${order[*]}")" "${plan_args[@]}" >"$stamps/plan.tsv" || die "cannot plan the stages (lib/resume.py)"
declare -A plan=() plan_from=()
reused=() rebuilt=()
((resume)) && step "resume plan for $KILN_GIT (reuse: stamped and unchanged; run: built again, and why)"
while IFS=$'\t' read -r action st from why; do
  plan[$st]=$action plan_from[$st]=$from
  if [[ $action == reuse ]]; then reused+=("$st"); why="built from ${from:0:7}"; else rebuilt+=("$st"); fi
  if ((resume)); then printf '  %-6s %-21s %s\n' "$action" "$st" "$why" | tee -a "$log"; fi
done <"$stamps/plan.tsv"
((resume)) || note "stages: ${order[*]} (each is stamped when it finishes: --resume goes on from them)"
# A stage cut off in the run before (<stage>.started: a signal, a crash) may have left a half-written file in its build
# folders that an incremental build would take as done: those folders go, as in a new run. (A clean failure, through
# die, leaves <stage>.failed and its build folders are consistent.) The runtime's are most of $KILN_OUT: every later stage
# is built again too, and the stages before it keep their files outside $KILN_OUT.
# Nothing to reuse (another version, toolchain or option; an export made anew): the build folder goes, as in a run
# without --resume, so no file of another build is taken.
if ((resume)) && ((${#reused[@]} == 0)); then
  rm -rf -- "$KILN_OUT" && mkdir -p "$KILN_OUT"
  seed "netcoredbg-$nc-win64.zip" "$KILN_OUT/vscode/netcoredbg/$nc/netcoredbg-win64.zip"
  note "resume: no stage to reuse: the build folder $KILN_OUT starts empty, as in a new run"
elif ((resume)); then
  while read -r st; do
    case $st in
      cook-tools) rm -rf -- "$KILN_OUT/soundcook" ;;
      runtime) rm -rf -- "$KILN_OUT" && mkdir -p "$KILN_OUT"
               seed "netcoredbg-$nc-win64.zip" "$KILN_OUT/vscode/netcoredbg/$nc/netcoredbg-win64.zip" ;;
      sdk) rm -rf -- "$KILN_OUT/dotnet" "$KILN_OUT/library-check" "$KILN_OUT/library-check-dotnet" ;;
      samples) rm -rf -- "$KILN_OUT/dotnet" ;;
      *) continue ;;
    esac
    note "resume: $st was cut off in the run before: its intermediate build files are removed"
  done < <(resume_py interrupted --work "$work")
fi
# stage_run NAME: 0 when the plan builds the stage (marked started; die marks it failed), else says it is reused
stage_run() {
  if [[ ${plan[$1]:-run} == run ]]; then
    resume_py begin --work "$work" --stage "$1" || die "cannot mark $1 started"
    cur_stage=$1
    return 0
  fi
  printf '\n== %s: reused, built from %s (%ss)\n' "$1" "${plan_from[$1]:0:7}" $(($(date +%s) - t0)) | tee -a "$log"
  early_stage "$1"
  return 1
}
# stage_done NAME [--data K=V]... [--] OUTPUT...: the stage finished; its outputs (files, folders) are what it made
stage_done() {
  local st=$1; shift
  resume_py done --work "$work" --stage "$st" --commit "$full" --key "$stamps/key" "${stage_keys[@]}" "$@" \
    || die "cannot stamp $st (lib/resume.py)"
  [[ $cur_stage != "$st" ]] || cur_stage=""
  early_stage "$st"
}
# KILN_PIPE_STAGES with the word files: a stage's files are given out when it is done, to the PC and to the checks
early_pid="" early_gate_pid=""
early_stage() { :; }
if [[ " ${KILN_PIPE_STAGES:-} " == *" files "* ]]; then
  # shellcheck source=lib/early-files.sh
  source "$lib/early-files.sh"
  early_begin
  early_stage export
  if ((checks)) && [[ " $KILN_PIPE_STAGES " == *" checks "* && ${plan[checks]:-run} == run ]]; then
    # shellcheck source=lib/pipe-checks.sh
    source "$lib/pipe-checks.sh"
    pipe_checks_early
  fi
fi

# ---------------------------------------------------------------- sample mods: projects, output folders, kiln-win1
# The sample projects zipped from their output folders (a sample on Kiln.Sdk packs itself, below) and each one's
# OutDir, in one MSBuild run (lib/sample-outdirs.proj). With KILN_BUILD_REMOTE=win1 they build there from now on.
remote=${KILN_BUILD_REMOTE:-}
[[ -z $remote || $remote == win1 ]] || die "KILN_BUILD_REMOTE=$remote: the only remote builder is win1"
# kiln-win1's jobs are stamped too (win1-samples, win1-native): when one starts, with the commit and key it builds and
# no files (its folder emptied first), and when it is collected, with its folder. Its script writes RWORK/ok last, so a
# resumed run at the same commit and key takes a job that finished (collected or not) instead of starting it again; a
# job that did not finish, or of another commit, starts anew. Only for a stage the plan builds.
remote_reuse() { # JOB RWORK: 0 when RWORK holds a finished job of this commit and key
  [[ -f $2/ok ]] && resume_py check --work "$work" --stage "$1" --commit "$full" --key "$stamps/key"
}
remote_begin() { # JOB RWORK
  { resume_py begin --work "$work" --stage "$1" && rm -rf -- "$2" && mkdir -p "$2" \
    && resume_py done --work "$work" --stage "$1" --commit "$full" --key "$stamps/key"; } || die "cannot stamp the kiln-win1 job $1"
}
remote_done() { # JOB RWORK: collected
  resume_py done --work "$work" --stage "$1" --commit "$full" --key "$stamps/key" -- "$2" || die "cannot stamp the kiln-win1 job $1"
}
samples_tsv=$work/samples-outdirs.tsv
: >"$samples_tsv"
remote_samples=""
if ((!launcher_only)) && [[ ${plan[samples]:-} == run ]]; then
  : >"$work/samples-projects.txt"
  for proj in "$src"/mods/samples/*/*.csproj; do grep -q 'Sdk="Kiln.Sdk' "$proj" || printf '%s\n' "$proj" >>"$work/samples-projects.txt"; done
  if [[ -s $work/samples-projects.txt ]]; then
    dotnet msbuild "$here/lib/sample-outdirs.proj" -nologo -t:Show -p:KilnSampleList="$work/samples-projects.txt" \
      -p:ArtifactsPath="$KILN_OUT/dotnet" 2>>"$log" | awk -F'|' '/KILN-OUTDIR\|/ {print $2 "\t" $3}' >"$samples_tsv" \
      || die "cannot read the sample projects' output folders (lib/sample-outdirs.proj; log: $log)"
    [[ $(wc -l <"$samples_tsv") == $(wc -l <"$work/samples-projects.txt") ]] \
      || die "the sample projects' output folders: $(wc -l <"$samples_tsv") of $(wc -l <"$work/samples-projects.txt") (lib/sample-outdirs.proj)"
    while IFS=$'\t' read -r proj o; do
      [[ $o == "$KILN_OUT/dotnet/"* ]] || die "$proj: unexpected output folder '$o'"
    done <"$samples_tsv"
  fi
  if [[ $remote == win1 && -s $samples_tsv ]]; then
    if remote_reuse win1-samples "$work/remote-win1"; then
      remote_samples=reused
      note "sample mods: kiln-win1's build of this commit, from the run before, is taken ($work/remote-win1)"
    else
      step "sample mods: building on kiln-win1 meanwhile (lib/remote-win1.sh; log $work/remote-win1.log)"
      remote_begin win1-samples "$work/remote-win1"
      "$lib/remote-win1.sh" samples "$src" "$work/remote-win1" "$samples_tsv" >"$work/remote-win1.log" 2>&1 &
      remote_pid=$!
    fi
  fi
fi
# KILN_BUILD_REMOTE_NATIVE=1 (with KILN_BUILD_REMOTE=win1): the native Windows DLLs (CMake targets) on kiln-win1 too, with the same clang-cl, lld-link and xwin CRT/SDK as here
# (lib/remote-win1-native.sh): collected before the runtime stage, which then builds only what they leave out.
unset KILN_NATIVE_PREBUILT
native_pid="" remote_native=""
if [[ $remote == win1 && ${KILN_BUILD_REMOTE_NATIVE:-} == 1 && ${plan[runtime]:-} == run ]]; then
  if remote_reuse win1-native "$work/remote-win1-native"; then
    remote_native=reused
    note "native DLLs: kiln-win1's build of this commit, from the run before, is taken ($work/remote-win1-native)"
  else
    step "native DLLs: building on kiln-win1 meanwhile (lib/remote-win1-native.sh; log $work/remote-win1-native.log)"
    remote_begin win1-native "$work/remote-win1-native"
    RELEASE_WORK=$work "$lib/remote-win1-native.sh" "$src" "$work/remote-win1-native" >"$work/remote-win1-native.log" 2>&1 &
    native_pid=$!
  fi
fi

# ---------------------------------------------------------------- 3. dependencies, command-line tools
step "dependencies (bun, npm)"
(cd "$src/launcher" && quiet low bun install --frozen-lockfile)
(cd "$src/tools/vscode" && quiet low npm ci --no-audit --no-fund)
# The cook tools ship inside kiln and the launcher (kiln_manage::cooktools: crates/kiln-manage/build.rs embeds them,
# and soundcook's native helper for the target, from KILN_COOK_HELPERS; a release build stops without it). The Linux
# helper is built where the other Linux files are (their glibc), the Windows one with clang-cl and xwin like the
# native services. The Python the Windows launcher brings is fetched and verified here, before anything is built on it
# (every run: it checks what is there).
export KILN_COOK_HELPERS=$work/cook-helpers
if stage_run cook-tools; then
  step "the cook tools' helper (Linux, Windows)"
  rm -rf "$KILN_COOK_HELPERS" && mkdir -p "$KILN_COOK_HELPERS"
  (cd "$src" && quiet linux bash tools/soundcook/native/build.sh)
  cp "$KILN_OUT/soundcook/bin/kiln-soundcook" "$KILN_COOK_HELPERS/kiln-soundcook"
  (cd "$src" && quiet low bash tools/soundcook/native/build.sh --windows)
  cp "$KILN_OUT/soundcook/win/bin/kiln-soundcook.exe" "$KILN_COOK_HELPERS/kiln-soundcook.exe"
  sign_pe "$KILN_COOK_HELPERS/kiln-soundcook.exe"
  stage_done cook-tools -- "$KILN_COOK_HELPERS"
fi
if ((!skip_windows)); then step "the pinned Python (Windows launcher)"; quiet "$src/tools/package/fetch-python.sh"; fi
# Python's programs and DLLs and NSIS's plugins, which Tauri signs one by one in every setup (its nsis bundler: the
# resources named .exe or .dll, NSIS_PLUGIN_FILES): signed together here, in copies, and found by authenticode.sh then.
# (nsis_tauri_utils.dll is not here yet: Tauri fetches it while it packs. It is kept from its first signature on.)
if ((signing && !skip_windows)) && [[ ${KILN_SIGN_ONCE:-} != 0 && ${plan[launcher-windows]:-run} == run ]]; then
  step "Authenticode: Python's files and NSIS's plugins"
  # on a rented machine they are kept in this run's own folder; the PC keeps its own and sends the machine what it asks for.
  # Never a folder of an earlier run: it may have been a comparison build with another certificate.
  [[ -z ${KILN_SIGN_RELAY:-} ]] || export KILN_SIGNED_ONCE=$work/signed-once/kept
  rm -rf "$work/signed-once" && mkdir -p "$work/signed-once/new"
  find "$src/.cache/python-win-x64/root" -maxdepth 1 -type f \( -name '*.dll' -o -name '*.exe' \) -exec cp -t "$work/signed-once/new" {} +
  for f in NSISdl StartMenu System nsDialogs; do
    f=${NSIS_PATH:-/usr/share/nsis}/Plugins/x86-unicode/$f.dll
    if [[ -f $f ]]; then cp "$f" "$work/signed-once/new/"; fi
  done
  "$here/authenticode.sh" sign-once "$work/signed-once/new/"* | tee -a "$log"
fi
# this run's own copies of the CLIs, taken right after their build: the runtime bundle, the folder and the checks use
# these, never the cargo target folder (KILN_GLIBC_DIR/cargo can be shared with other builds). The Windows ones are
# signed here, in their copies (the cargo target keeps cargo's files).
linux_bin=$work/linux-bin win_bin=$work/win-bin
win=x86_64-pc-windows-msvc
if stage_run cli; then
  step "kilnctl and kiln (Linux, Windows)"
  (cd "$src" && quiet linux cargo build --release --locked -p kilnctl -p kiln-cli)
  # the tool that makes the runtime's download and its pin (4. below; not shipped): built alone, so that its cargo
  # features never reach kilnctl and kiln
  (cd "$src" && quiet linux cargo build --release --locked -p kiln-manage --features runtime-pack --example runtime-pack)
  (cd "$src" && quiet low cargo xwin build --release --locked -p kilnctl -p kiln-cli --target $win)
  rm -rf "$linux_bin" "$win_bin" && mkdir -p "$linux_bin" "$win_bin"
  install -m 755 "$lin_target/release/examples/runtime-pack" "$linux_bin/runtime-pack"
  for f in kilnctl kiln; do
    [[ -s $lin_target/release/$f ]] || die "no $f in $lin_target/release after the build"
    install -m 755 "$lin_target/release/$f" "$linux_bin/$f"
    [[ -s $CARGO_TARGET_DIR/$win/release/$f.exe ]] || die "no $f.exe in $CARGO_TARGET_DIR/$win/release after the build"
    install -m 644 "$CARGO_TARGET_DIR/$win/release/$f.exe" "$win_bin/$f.exe"
  done
  ((skip_windows)) || sign_pe "$win_bin/kilnctl.exe" "$win_bin/kiln.exe"
  stage_done cli -- "$linux_bin/kilnctl" "$linux_bin/kiln" "$linux_bin/runtime-pack" "$win_bin/kilnctl.exe" "$win_bin/kiln.exe"
fi
kilnctl=$linux_bin/kilnctl
# the stage/bundle gate with this run's kilnctl (tools/check.sh runs it without one unless a kilnctl is built): stage.sh's
# sigdb/regmap step and every component's manifest entry, judged by the real kilnctl bundle create before the long stage
# (every run: a second)
step "stage/bundle gate (kilnctl bundle create)"
gate_log=$work/stage-bundle-gate.log
gate_rc=0
KILNCTL=$kilnctl python3 -I "$src/tools/release/test_stage_bundle.py" >"$gate_log" 2>&1 || gate_rc=$?
cat "$gate_log" >>"$log"
((gate_rc == 0)) || { grep -E -A14 '^(FAIL|ERROR):' "$gate_log" | head -50 >&2
  die "the stage/bundle gate failed: kilnctl bundle create would refuse the stage (tools/release/test_stage_bundle.py)"; }
! grep -q 'skipped=' "$gate_log" || die "the stage/bundle gate skipped kilnctl bundle create although KILNCTL=$kilnctl"
# kiln-eml's archive inspector for Linux (component eml, kiln/tools/eml-inspect/linux-x86_64/) is built where the other
# Linux files are, for their glibc; the stage takes it from KILN_EML_INSPECT_LINUX (its Windows .exe builds in the stage)
if [[ -f $src/gpl/kiln-eml/kiln-eml/src/kiln_eml_inspect.rs ]]; then
  if stage_run eml-inspect; then
    step "kiln-eml's archive inspector (Linux)"
    (cd "$src/gpl/kiln-eml" && quiet linux cargo build --release --locked -p kiln-eml --bin kiln-eml-inspect)
    [[ -s $lin_target/release/kiln-eml-inspect ]] || die "no kiln-eml-inspect in $lin_target/release"
    install -m 755 "$lin_target/release/kiln-eml-inspect" "$linux_bin/kiln-eml-inspect"
    stage_done eml-inspect -- "$linux_bin/kiln-eml-inspect"
  fi
  export KILN_EML_INSPECT_LINUX=$linux_bin/kiln-eml-inspect
fi

# ---------------------------------------------------------------- 4. runtime
stage=$work/stage
notices=$work/notices/THIRD-PARTY-NOTICES.txt
# the notices as the runtime stage writes them: the Linux launcher's stage appends the AppImage's libraries to $notices,
# starting from this copy each time it runs
runtime_notices=$work/notices/THIRD-PARTY-NOTICES.runtime.txt
if stage_run runtime; then
step "runtime: native + managed build, stage"
if [[ -n $native_pid ]]; then
  nrc=0; wait "$native_pid" || nrc=$?
  native_pid=""
  cat "$work/remote-win1-native.log" >>"$log"
  if ((nrc == 0)) && [[ -f $work/remote-win1-native/ok ]]; then
    remote_done win1-native "$work/remote-win1-native"
    export KILN_NATIVE_PREBUILT=$work/remote-win1-native/bin
    note "native DLLs: built on kiln-win1 ($(grep -o 'build rc=0, [0-9]* s' "$work/remote-win1-native.log" || true)); the stage builds what they leave out"
  else
    note "native DLLs: the kiln-win1 build failed (exit $nrc, $work/remote-win1-native.log): building them here"
  fi
elif [[ $remote_native == reused ]]; then
  remote_done win1-native "$work/remote-win1-native"
  export KILN_NATIVE_PREBUILT=$work/remote-win1-native/bin
fi
# the native DLLs name their PDB without a path (/pdbaltpath); the PDBs themselves hold the build machine's paths, so
# they stay out of the release and go to $work/symbols (keep them for crash reports of this build)
CFLAGS="/clang:-ffile-prefix-map=\"$work=/build/work\" /clang:-ffile-prefix-map=\"$HOME=/build\" /clang:-ffile-prefix-map=\"$src=/kiln\"" \
  CXXFLAGS="/clang:-ffile-prefix-map=\"$work=/build/work\" /clang:-ffile-prefix-map=\"$HOME=/build\" /clang:-ffile-prefix-map=\"$src=/kiln\"" LDFLAGS="/pdbaltpath:%_PDB%" \
  quiet low "$src/tools/package/stage.sh" "$stage"
rm -rf "$work/symbols" && mkdir -p "$work/symbols"
while IFS= read -r -d '' pdb; do
  dll=${pdb%.pdb}.dll
  [[ -f $dll ]] && python3 -c 'import sys; d=open(sys.argv[1],"rb").read(); sys.exit(0 if b"RSDS" in d and b"LLD" in d else 1)' "$dll" || continue
  rel=${pdb#"$stage"/}
  mkdir -p "$work/symbols/$(dirname "$rel")"
  mv "$pdb" "$work/symbols/$rel"
done < <(find "$stage" -name '*.pdb' -print0)
note "native symbols (PDBs) kept out of the release: $(find "$work/symbols" -name '*.pdb' | wc -l) in $work/symbols"
# The assemblies' XML docs stay out of the runtime too: editors read them, and mod authors get them with the SDK (its
# nupkgs, the modding site). The managed PDBs stay in: a crash report's line numbers come from them.
xml_docs=0
while IFS= read -r -d '' xml; do
  [[ -f ${xml%.xml}.dll ]] && grep -q '<doc>' "$xml" || continue
  rm -- "$xml"
  xml_docs=$((xml_docs + 1))
done < <(find "$stage" -type f -name '*.xml' -print0)
note "XML docs kept out of the runtime: $xml_docs files"
step "third-party notices"
mapfile -t assets < <(find "$KILN_OUT/dotnet/obj" -name project.assets.json -not -path '*Tests*' 2>/dev/null | sort)
nuget_args=()
for a in "${assets[@]}"; do nuget_args+=(--nuget-assets "$a"); done
# Enshwick's loader (component enshwick, MIT): its licence and crates come from the pinned checkout it was built from
ew_version=$stage/enshwick/kiln/plugins/enshwick/enshwick.tag
[[ -s $ew_version ]] || die "Enshwick loader has no provenance for THIRD-PARTY-NOTICES: $ew_version"
mapfile -t ew_pin < "$ew_version"
[[ ${#ew_pin[@]} == 2 && ${ew_pin[0]} =~ ^[A-Za-z0-9._-]+$ && ${ew_pin[1]} =~ ^[0-9a-f]{40}$ ]] \
  || die "invalid Enshwick loader provenance: $ew_version"
ew_src=$KILN_OUT/runtime-src/enshwick-${ew_pin[0]}
[[ $(git -C "$ew_src" rev-parse HEAD 2>/dev/null) == "${ew_pin[1]}" ]] || die "Enshwick's checkout $ew_src is not the commit the loader was built from"
ew_status=$(git -C "$ew_src" -c core.fsmonitor=false status --porcelain --untracked-files=all --ignored) \
  || die "cannot verify Enshwick's source for notices: $ew_src"
[[ -z $ew_status ]] || die "Enshwick's source changed since the loader build: $ew_src"
nuget_args+=(--enshwick-src "$ew_src")
# the Windows launcher's Python, when this release builds the Windows files
if ((!skip_windows)); then nuget_args+=(--python-root "$src/.cache/python-win-x64/root"); fi
python3 "$lib/notices.py" --src "$src" --out "$notices" --version "$version" --dotnet-root "$src/.cache/dotnet-win-x64/root" \
  "${nuget_args[@]}" | tee -a "$log"
if [[ -f $stage/eml/kiln/plugins/kiln-eml.dll ]]; then
  what=kiln-eml; [[ -d $stage/eml/kiln/tools/eml-inspect ]] && what="kiln-eml and its archive inspector (kiln/tools/eml-inspect)"
  printf '\n%s corresponding source: source/kiln-%s-src.tar.gz, directory gpl/kiln-eml/.\n' "$what" "$version" >>"$notices"
fi
if [[ -d $stage/shroudforge/kiln/plugins/shroudforge ]]; then
  # the GPL-3 component's notice; its own licences ship in kiln/plugins/shroudforge/LICENSES
  { printf '\n%s\n' "ShroudForge runtime (component \"shroudforge\", kiln/plugins/shroudforge/)"
    cat "$stage/shroudforge/kiln/plugins/shroudforge/NOTICE.txt"
    for license in "$stage/shroudforge/kiln/plugins/shroudforge/LICENSES/"*; do
      printf '\n--- %s\n' "$(basename "$license")"
      cat "$license"
    done
    printf 'Corresponding source: source/shroudforge-kiln-%s-src.tar.gz in this release, and\nhttps://github.com/frostdev-ops/shroudforge at commit %s.\n' "${sfpin:0:12}" "$sfpin"; } >>"$notices"
fi
if [[ -d $stage/emf/kiln/plugins/emf-lua ]]; then
  el=$stage/emf/kiln/plugins/emf-lua
  { printf '\nEMF Lua host (component "emf", kiln/plugins/emf-lua/)\n'
    cat "$el/SOURCE.txt"
    for license in EMF-LICENSE.txt Lua-LICENSE.txt; do
      printf '\n--- %s\n' "$license"
      cat "$el/$license"
    done; } >>"$notices"
fi
install -m 644 "$notices" "$stage/core/kiln/THIRD-PARTY-NOTICES.txt"
install -m 644 "$src/LICENSE" "$stage/core/kiln/LICENSE.txt"
if ((signing)); then
  mapfile -t pes < <(find "$stage" -type f \( -iname '*.dll' -o -iname '*.exe' \) -not -path '*/kiln/dotnet/*' | sort)
  step "Authenticode: ${#pes[@]} runtime files"
  sign_pe "${pes[@]}"
fi
# kiln-eml's archive inspector: each version.json binds its helper's SHA-256 (the launcher and kilnctl refuse a helper
# that does not match), and signing changed the Windows one. Written again for the files as they ship, then the sfi
# component and the inspector are checked once more.
if [[ -d $stage/eml/kiln/tools/eml-inspect && -f $src/tools/sfi/sfi_stage.py ]]; then
  for d in "$stage"/eml/kiln/tools/eml-inspect/*/; do
    python3 -I "$src/tools/sfi/sfi_stage.py" version "$src" "${d%/}" "$(basename "$d")" || die "kiln-eml's archive inspector: cannot write $d/version.json"
  done
  if ! python3 -I "$src/tools/sfi/sfi_stage.py" check "$src" "$stage" 2>&1 | tee -a "$log"; then
    die "the sfi component or kiln-eml's archive inspector is incomplete after signing (see above)"
  fi
fi
step "runtime bundle"
rm -rf "$work/dist" && mkdir -p "$work/dist"
quiet "$kilnctl" bundle create "$stage" --out "$work/dist" --git "$KILN_GIT" --epoch "$SOURCE_DATE_EPOCH"
runtime_zip=$(ls "$work"/dist/kiln-runtime-*.zip)
# Kiln is the universal loader: every compatibility plugin (native/plugins/*, kiln-eml, the ShroudForge runtime,
# Enshwick's loader) must be in the runtime, in a default component for both sides; a missing one stops the release
if ! python3 -I "$lib/plugins.py" check --src "$src" "$runtime_zip" 2>&1 | tee -a "$log"; then
  die "the runtime misses plugins (see above)"
fi
# what the direct launchers download: the same runtime as a .tar.zst, proven to give this very zip back, and the pin of
# both (kiln_manage::runtime_pack) that is baked into those launchers
step "runtime download (.tar.zst) and its pin"
quiet "$linux_bin/runtime-pack" make "$runtime_zip" --release "$name" --out "$work/dist"
install -m 644 "$notices" "$runtime_notices"
stage_done runtime -- "$work/dist" "$stage" "$work/symbols" "$runtime_notices"
fi
runtime_zip=$(ls "$work"/dist/kiln-runtime-*.zip)
runtime_version=$(basename "$runtime_zip" .zip); runtime_version=${runtime_version#kiln-runtime-}
runtime_pack=$work/dist/kiln-runtime-$version.tar.zst
runtime_pin=$work/dist/kiln-runtime-pin.json
[[ -s $runtime_pack && -s $runtime_pin ]] || die "the runtime's download or its pin is missing in $work/dist"
note "runtime $runtime_version ($(du -h "$runtime_zip" | cut -f1) zip, $(du -h "$runtime_pack" | cut -f1) download)"

# ---------------------------------------------------------------- 5. launcher
resources() { python3 -c 'import json,sys; print(json.dumps({"bundle":{"resources":{sys.argv[1]:"THIRD-PARTY-NOTICES.txt",sys.argv[2]:"LICENSE.txt"}}}))' "$1" "$src/LICENSE"; }
lin=$KILN_OUT/bundles/linux
# the direct Linux launcher as compiled: launcher-linux-final packs it again and compiles nothing. A copy of its own: the
# Nexus build puts its program in the same place of the cargo folder.
lin_program=$work/launcher-program/kiln-launcher
# Two kinds of launcher. The direct ones (frostdev.io, GitHub) carry no runtime: the release's pin is baked in
# (KILN_LAUNCHER_RUNTIME_PIN, launcher/src-tauri/build.rs; set by `env` in front of those builds only, inside the
# container too) and they download that runtime when a player installs Kiln.
# The Nexus Mods ones carry the runtime and get no pin: nothing in them downloads it.
direct=(env "KILN_LAUNCHER_RUNTIME_PIN=$runtime_pin")
if stage_run launcher-linux; then
step "launcher: Linux"
# the notices as the runtime stage wrote them: the AppImage's libraries are added to them below
install -m 644 "$runtime_notices" "$notices"
# rpm versions can't hold "-": a dev build (X.Y.Z-dev.N) has no rpm
bundles=appimage,deb
[[ $channel == stable ]] && bundles+=,rpm
rm -rf "$lin_target/release/bundle" "$lin"
if ! (cd "$src" && linux "${direct[@]}" tools/launcher/build-linux.sh --bundles $bundles --runtime none --version "$version" \
    --config "$(resources "$notices")" >>"$log" 2>&1); then
  [[ $bundles == *,rpm ]] || die "the Linux launcher build failed (see $log)"
  note "the build with rpm failed; building AppImage and deb only"
  bundles=appimage,deb
  (cd "$src" && quiet linux "${direct[@]}" tools/launcher/build-linux.sh --bundles $bundles --runtime none --version "$version" --config "$(resources "$notices")")
fi
appimage=$(ls -t "$lin"/*.AppImage | head -1)
# the AppImage carries system libraries (GTK, WebKitGTK, ...): add them to the notices, then rebundle the AppImage.
# notices.py runs where the AppImage was built: the owners and licences come from that system's package database.
step "notices for the AppImage's bundled libraries"
rm -rf "$work/appimage-root" && mkdir -p "$work/appimage-root"
unsquashfs -q -n -o "$(python3 "$lib/release.py" offset "$appimage")" -d "$work/appimage-root/r" "$appimage" >/dev/null
(cd "$src" && linux python3 "$lib/notices.py" --src "$src" --out "$notices" \
  --append-appimage --appimage-root "$work/appimage-root/r") | tee -a "$log"
rm -rf "$work/appimage-root"
# the front end is packed compressed into the binary, where the check of the packages cannot read it: checked here
quiet python3 "$lib/release.py" frontend "$src/launcher/dist" --present
install -D -m 755 "$lin/kiln-launcher" "$lin_program"
# its files: the notices, the program, the deb and the rpm (the AppImage is made again with the notices, in launcher-linux-final)
mapfile -t made < <(ls "$lin"/*.deb "$lin"/*.rpm 2>/dev/null)
stage_done launcher-linux -- "$notices" "$lin_program" "${made[@]}"
fi
# The SDK packages and the VS Code extension (dotnet, node; nothing the launchers build or read) are made beside the
# launcher builds, into their own log, and collected before the sample mods (which share the dotnet artifacts folder).
# KILN_RELEASE_SERIAL_LAUNCHERS=1: in their place below, as before. (A stage in the background is marked started here:
# when the run stops before it is done, it is killed and --resume builds it again.)
sdk_pid=""
sdk_and_vsix() {
  local log=$work/sdk.log
  [[ ${1:-} == bg ]] && : >"$log"
  step "SDK packages"
  quiet low "$src/managed/Kiln.Sdk/pack.sh"
  step "VS Code extension"
  rm -f "$KILN_OUT"/vscode/kiln-vscode-*.vsix
  (cd "$src/tools/vscode" && KILN_OUT="$KILN_OUT/vscode" quiet low node scripts/package.mjs)
  step "Kiln.LibraryCheck companion"
  local lc_args=()
  if ((skip_windows)); then lc_args=(--skip-windows); fi
  # A changed SDK input or a stale stamp reruns this stage on --resume.
  # Rebuild only its scratch output. Standalone staging refuses to overwrite.
  rm -rf -- "${KILN_OUT:?}/library-check" "$KILN_OUT/library-check-dotnet"
  quiet low "$src/tools/package/library-check.sh" build "$KILN_OUT/library-check" \
    --version "$version" --artifacts "$KILN_OUT/library-check-dotnet" "${lc_args[@]}"
  stage_done sdk -- "$KILN_OUT/nuget" "$KILN_OUT/mdk-stage" "$KILN_OUT/library-check" "$KILN_OUT"/vscode/kiln-vscode-*.vsix
}
if ((!launcher_only)) && [[ ${KILN_RELEASE_SERIAL_LAUNCHERS:-} != 1 ]] && stage_run sdk; then
  sdk_and_vsix bg & sdk_pid=$!
  cur_stage=""
  note "SDK packages and the VS Code extension: made beside the launcher builds (log: $work/sdk.log)"
fi
# The Windows launcher builds (direct, then Nexus) run beside the Linux ones from here on: their Cargo target and bundle
# folders are their own (the Linux files build in the container, in $lin_target), and their frontend goes to its own
# folder, launcher/dist-windows, so the two Vite runs never write the same files. They have the notices complete.
# KILN_RELEASE_SERIAL_LAUNCHERS=1: one after the other, as before. Their log: $work/launcher-windows.log, then $log.
# (kilnctl.exe and kiln.exe are signed with the command-line tools, in their copies in $work/win-bin.)
setup="" nexus_setup="" win_pid=""
win_dist='{"build":{"beforeBuildCommand":"bun run build:web --outDir dist-windows","frontendDist":"../dist-windows"}}'
windows_launchers() {
  local log=$work/launcher-windows.log made
  : >"$log"
  step "launcher: Windows (NSIS)"
  wargs=(--version "$version" --config "$(resources "$notices")" --config "$win_dist")
  ((signing)) && wargs+=(--config "{\"bundle\":{\"windows\":{\"signCommand\":{\"cmd\":\"$here/authenticode.sh\",\"args\":[\"sign\",\"%1\"]}}}}")
  rm -rf "$CARGO_TARGET_DIR/$win/release/bundle" "$KILN_OUT/bundles/windows" "$KILN_OUT/bundles/windows-nexus"
  (cd "$src" && quiet low "${win_env[@]}" "${direct[@]}" tools/launcher/build-windows.sh --runtime none "${wargs[@]}")
  quiet python3 "$lib/release.py" frontend "$src/launcher/dist-windows" --present
  made=("$KILN_OUT/bundles/windows/kiln-launcher-setup.exe")
  if ((nexus_build)); then
    step "launcher: Nexus Mods build, Windows (no self-update)"
    rm -rf "$CARGO_TARGET_DIR/$win/release/bundle"
    (cd "$src" && quiet low "${win_env[@]}" tools/launcher/build-windows.sh --nexus --runtime "$runtime_zip" "${wargs[@]}")
    quiet python3 "$lib/release.py" frontend "$src/launcher/dist-windows" --absent
    made+=("$KILN_OUT/bundles/windows-nexus/kiln-launcher-setup.exe")
  fi
  stage_done launcher-windows -- "${made[@]}"
}
if ((!skip_windows)) && stage_run launcher-windows; then
  if [[ ${KILN_RELEASE_SERIAL_LAUNCHERS:-} == 1 ]]; then
    windows_launchers
    cat "$work/launcher-windows.log" >>"$log"
  else
    windows_launchers & win_pid=$!
    cur_stage=""
    note "launcher: the Windows builds run beside the Linux ones (log: $work/launcher-windows.log)"
  fi
fi
# the AppImage again, with the complete notices; and the Nexus Mods build: the same launcher and notices, with the
# runtime in it and without the self-update. Nexus Mods does not allow programs that update themselves, so it has no self-update feature
# (cargo --no-default-features: no updater plugin, no update feeds) and no updater key in its config
# (launcher/src-tauri/tauri.nexus.conf.json); it is never signed for the updater and has no manifest. The bundle
# folders are emptied first: the direct build's files must not be taken.
if stage_run launcher-linux-final; then
step "launcher: Linux, the AppImage with the complete notices"
once=(--bundle-only "$lin_program")
if [[ ${KILN_LAUNCHER_COMPILE_ONCE:-} == 0 ]]; then once=()
# a build stamped by an older release.sh kept no program, a pack that failed may have left Tauri's mark for the kind of
# package written over (build-linux.sh), and an older commit's build-linux.sh cannot pack alone
elif [[ ! -f $lin_program ]] || ! grep -aq __TAURI_BUNDLE_TYPE_VAR_UNK "$lin_program" \
    || ! grep -q -- '--bundle-only)' "$src/tools/launcher/build-linux.sh"; then
  once=()
  note "launcher: no program to pack again: the AppImage's launcher is compiled a second time"
fi
(cd "$src" && quiet linux "${direct[@]}" tools/launcher/build-linux.sh --bundles appimage --runtime none --version "$version" --config "$(resources "$notices")" "${once[@]}")
# compiled again: its pages are checked here too (a program only packed again was checked where it was compiled)
((${#once[@]})) || quiet python3 "$lib/release.py" frontend "$src/launcher/dist" --present
made=("$(ls -t "$lin"/*.AppImage | head -1)")
if ((nexus_build)); then
step "launcher: Nexus Mods build, Linux (no self-update)"
rm -rf "$lin_target/release/bundle" "$KILN_OUT/bundles/linux-nexus"
# no test build in the Nexus build (KILN_LAUNCHER_CHANNEL is empty here: test builds have no Nexus build)
(cd "$src" && quiet linux tools/launcher/build-linux.sh --nexus --bundles appimage,deb --runtime "$runtime_zip" --version "$version" \
  --config "$(resources "$notices")")
quiet python3 "$lib/release.py" frontend "$src/launcher/dist" --absent
made+=("$(ls -t "$KILN_OUT"/bundles/linux-nexus/*.AppImage | head -1)" "$(ls -t "$KILN_OUT"/bundles/linux-nexus/*.deb | head -1)")
fi
stage_done launcher-linux-final -- "${made[@]}"
fi
appimage=$(ls -t "$lin"/*.AppImage | head -1)
deb=$(ls -t "$lin"/*.deb | head -1)
rpm=$(ls -t "$lin"/*.rpm 2>/dev/null | head -1 || true)
nexus_appimage="" nexus_deb=""
if ((nexus_build)); then
  nexus_appimage=$(ls -t "$KILN_OUT"/bundles/linux-nexus/*.AppImage | head -1)
  nexus_deb=$(ls -t "$KILN_OUT"/bundles/linux-nexus/*.deb | head -1)
fi
if [[ -n $win_pid ]]; then
  wrc=0; wait "$win_pid" || wrc=$?
  win_pid=""
  cat "$work/launcher-windows.log" >>"$log"
  ((wrc == 0)) || { tail -40 "$work/launcher-windows.log" >&2; die "the Windows launcher builds failed (log: $work/launcher-windows.log)"; }
  note "launcher: the Windows builds are done"
fi
if ((!skip_windows)); then
  setup=$KILN_OUT/bundles/windows/kiln-launcher-setup.exe
  ((nexus_build)) && nexus_setup=$KILN_OUT/bundles/windows-nexus/kiln-launcher-setup.exe
fi


# ---------------------------------------------------------------- 6. SDK, VS Code, samples
sdk_version="" vsix=""
skipped_samples=() not_mods=()
if ((launcher_only)); then
  note "--launcher-only: no SDK packages, VS Code extension, sample mods, modding site or feed (mod authors keep the previous release's SDK)"
else
if [[ -n $sdk_pid ]]; then
  sdk_rc=0; wait "$sdk_pid" || sdk_rc=$?
  sdk_pid=""
  cat "$work/sdk.log" >>"$log"
  ((sdk_rc == 0)) || { tail -40 "$work/sdk.log" >&2; die "the SDK packages or the VS Code extension failed (log: $work/sdk.log)"; }
elif [[ ${KILN_RELEASE_SERIAL_LAUNCHERS:-} == 1 ]] && stage_run sdk; then
  sdk_and_vsix
fi
sdk_version=$KILN_SDK_VERSION
vsix=$(ls -t "$KILN_OUT"/vscode/kiln-vscode-*.vsix | head -1)
if stage_run samples; then
step "sample mods"
rm -rf "$work/samples" && mkdir -p "$work/samples"
skipped_samples=() not_mods=()
# a sample on Kiln.Sdk packs itself (KilnPack); an older one builds its output folder (a deployable mod folder), which
# is zipped the way KilnPack does: <id>-<version>.zip holding <id>/, without the shared Kiln.* assemblies, *.deps.json
# and cooked game files. zip_mod_folder FOLDER: 2 when it holds no kiln.mod.json (a library or test project of a sample,
# SampleLib.Api), 3 when it holds test assemblies.
zip_mod_folder() {
  [ -f "$1/kiln.mod.json" ] || return 2
  python3 - "$1" "$work/samples" <<'PY'
import json, os, re, sys, zipfile
o, dest = sys.argv[1:]
text = re.sub(r"^\s*//.*$", "", open(os.path.join(o, "kiln.mod.json"), encoding="utf-8").read(), flags=re.M)
m = json.loads(re.sub(r",(\s*[}\]])", r"\1", text))
mid, ver = m["id"], m.get("version", "0.0.0")
# test frameworks never ship in a mod: a sample whose output has them is a build mistake (see the -o note above)
test_files = sorted(n for _, _, files in os.walk(o) for n in files
                    if re.match(r"(xunit|Microsoft\.TestPlatform|Microsoft\.VisualStudio\.TestPlatform|Kiln\.TestKit|testhost)", n, re.I))
if test_files:
    print(f"release: sample {mid}: test assemblies in its output: {' '.join(test_files)}", file=sys.stderr)
    sys.exit(3)
with zipfile.ZipFile(os.path.join(dest, f"{mid}-{ver}.zip"), "w", zipfile.ZIP_DEFLATED) as z:
    for d, _, files in os.walk(o):
        for n in sorted(files):
            rel = os.path.relpath(os.path.join(d, n), o).replace(os.sep, "/")
            if (n.startswith("Kiln.") and n != "Kiln.Admin.dll") or n.endswith((".deps.json", ".runtimeconfig.json")) or rel.startswith("assets/cooked/"):
                continue
            z.write(os.path.join(d, n), f"{mid}/{rel}")
PY
}
# The project's own output folder, not `-o`: -o is a global property, so every project the build references writes
# there too (in repository mode a Blocks sample references the bake, Kiln.Sdk.Bake with Kiln.TestKit, and xunit's
# assemblies ended up in 21 sample zips of the 0.2.0-dev.30 trial). Emptied first: the work folder is reused.
declare -A sample_out=()
while IFS=$'\t' read -r proj o; do sample_out[$proj]=${o%/}; done <"$samples_tsv"
pack_folder() { # project: builds it alone, then zips its output folder
  local proj=$1 o=${sample_out[$1]:-}
  [[ -n $o ]] || return 1
  rm -rf "$o"
  low dotnet build "$proj" -c Release --artifacts-path "$KILN_OUT/dotnet" -v q -nologo >>"$log" 2>&1 || return 1
  zip_mod_folder "$o"
}
# the output folders to zip: kiln-win1's (KILN_BUILD_REMOTE=win1), else one local build of every sample
declare -A sample_built=()
if [[ -n $remote_pid ]]; then
  rrc=0; wait "$remote_pid" || rrc=$?
  remote_pid=""
  cat "$work/remote-win1.log" >>"$log"
  if ((rrc == 0)) && [[ -f $work/remote-win1/ok ]]; then
    remote_done win1-samples "$work/remote-win1"
    for proj in "${!sample_out[@]}"; do sample_built[$proj]=$work/remote-win1/out/${sample_out[$proj]#"$KILN_OUT/dotnet/"}; done
    note "sample mods: built on kiln-win1 ($(grep -o 'dotnet build rc=0 in [0-9]* s' "$work/remote-win1.log" || true))"
  else
    note "sample mods: the kiln-win1 build failed (exit $rrc, $work/remote-win1.log): building them here"
  fi
elif [[ $remote_samples == reused ]]; then
  remote_done win1-samples "$work/remote-win1"
  for proj in "${!sample_out[@]}"; do sample_built[$proj]=$work/remote-win1/out/${sample_out[$proj]#"$KILN_OUT/dotnet/"}; done
fi
if ((!${#sample_built[@]})) && [[ -s $samples_tsv ]]; then
  for proj in "${!sample_out[@]}"; do rm -rf "${sample_out[$proj]}"; done
  printf '<Solution>\n' >"$work/samples.slnx"
  while IFS=$'\t' read -r proj o; do printf '  <Project Path="%s" />\n' "$proj" >>"$work/samples.slnx"; done <"$samples_tsv"
  printf '</Solution>\n' >>"$work/samples.slnx"
  if low dotnet build "$work/samples.slnx" -c Release --artifacts-path "$KILN_OUT/dotnet" -v q -nologo >>"$log" 2>&1; then
    for proj in "${!sample_out[@]}"; do sample_built[$proj]=${sample_out[$proj]}; done
  else
    note "sample mods: the one build of all samples failed: building each alone (the failing ones are left out)"
  fi
fi
# (the loop's variable is not `name`: that is the release's name, used for the files and links below)
for proj in "$src"/mods/samples/*/*.csproj; do
  sample=$(basename "$proj" .csproj)
  if grep -q 'Sdk="Kiln.Sdk' "$proj"; then
    low dotnet build "$proj" -c Release --artifacts-path "$KILN_OUT/dotnet" -v q -nologo -t:KilnPack \
      -p:KilnPackageOutputPath="$work/samples/" >>"$log" 2>&1 || skipped_samples+=("$sample")
  else
    rc=0
    if [[ -n ${sample_built[$proj]:-} ]]; then zip_mod_folder "${sample_built[$proj]}" 2>>"$log" || rc=$?
    else pack_folder "$proj" 2>>"$log" || rc=$?; fi
    ((rc == 2)) && not_mods+=("$sample")
    ((rc == 1)) && skipped_samples+=("$sample")
    ((rc == 3)) && die "sample $sample: test assemblies in its zip's files (log: $log)"
  fi
done
note "sample mods: $(ls "$work"/samples/*.zip 2>/dev/null | wc -l) zips"
((${#not_mods[@]})) && note "sample projects that are no mod (no kiln.mod.json, not zipped): ${not_mods[*]}"
((${#skipped_samples[@]})) && note "samples that did not build (left out): ${skipped_samples[*]}"
stage_done samples --data "skipped=${skipped_samples[*]}" --data "not_mods=${not_mods[*]}" -- "$work/samples"
else
  skipped=$(resume_py get --work "$work" --stage samples skipped 2>/dev/null || true)
  [[ -n $skipped ]] && note "samples that did not build (left out, in the run that built them): $skipped"
fi
:
fi
[[ $name == "$version" || $name == "$version-beta.$beta" ]] || die "the release's name changed to '$name' during the build (a step overwrote it)"

# ---------------------------------------------------------------- 7. the folder
# a test build's launcher files carry its name (kiln-launcher_0.2.0-dev.29-beta.3_amd64.AppImage): a tester sees which
A=kiln-launcher_${name}_amd64.AppImage D=kiln-launcher_${name}_amd64.deb R=kiln-launcher-${name}.x86_64.rpm S=kiln-launcher_${name}_x64-setup.exe
# the files the updater signs (8. below; the checks verify them)
updater_files=("$out/linux/$A")
[[ -n $setup ]] && updater_files+=("$out/windows/$S")
# The folder names this commit (README.txt, the notes, the source tarball, the MCP bundle, the manifests): it is made
# again for any other commit, so the updater signatures are too. A stage reused from the build of an older commit keeps
# that commit's build stamp in its files: README.txt says which (lib/resume.py; never "from commit" for the older one,
# which github-draft.sh, publish.sh and nexus.py read as the release's commit).
declare -A older=()
for st in "${reused[@]}"; do
  [[ ${plan_from[$st]} == "$full" ]] || older[${plan_from[$st]:0:7}]+="${older[${plan_from[$st]:0:7}]:+, }$st"
done
for c in "${!older[@]}"; do
  built_from="$built_from; its stages ${older[$c]} as built at $c, since none of their inputs changed"
done
gates_seen wait   # no folder, and nothing signed for the updater, without them
early_stage preflight
if stage_run folder; then
step "assemble $out"
# the folder is made whole: whatever a run before left in it goes
find "$out" -mindepth 1 -maxdepth 1 -exec rm -rf -- {} +
mkdir -p "$out"/{linux,windows,runtime,updates,source}
((launcher_only)) || mkdir -p "$out"/{sdk,samples}
cp "$appimage" "$out/linux/$A" && chmod 755 "$out/linux/$A"
cp "$deb" "$out/linux/$D"
[[ -n $rpm ]] && cp "$rpm" "$out/linux/$R"
[[ -n $setup ]] && cp "$setup" "$out/windows/$S"
cp "$runtime_zip" "$out/runtime/kiln-runtime-$version.zip"
cp "$runtime_pack" "$out/runtime/kiln-runtime-$version.tar.zst"
# the server pack: the components kilnctl deploy --bundle installs on a server (without .exe files, which rented hosts
# block), as a flat zip a rented host's owner
# unzips into the server folder over FTP (docs/kiln/dedicated-servers.md); deterministic, like the runtime zip
python3 "$lib/serverpack.py" build "$out/runtime/kiln-runtime-$version.zip" --out "$out/runtime/kiln-server-$version.zip" \
  --readme "$here/templates/KILN-SERVER-README.txt" --version "$version" --epoch "$SOURCE_DATE_EPOCH" | tee -a "$log"
# kilnctl's systemd user units (docs/kiln/kilnctl.md "systemd"), next to kilnctl
install -m 644 "$src"/runner/systemd/*.service "$src"/runner/systemd/*.timer "$out/runtime/"
install -m 755 "$linux_bin/kilnctl" "$out/runtime/kilnctl"
if ((!skip_windows)); then
  install -m 644 "$win_bin/kilnctl.exe" "$out/runtime/kilnctl.exe"
fi
if ((!launcher_only)); then
install -m 755 "$linux_bin/kiln" "$out/sdk/kiln"
((skip_windows)) || install -m 644 "$win_bin/kiln.exe" "$out/sdk/kiln.exe"
# the Kiln MCP server's data bundle (docs/kiln/modding/mcp.md): the API index and history, the skill, the docs and release
# notes, the schemas, the roadmap, and from the frostdev.io checkout ($KILN_SITE_DIR, default ~/Work/frostdev.io, when it is
# there) the wiki pages and the known problems. `kiln mcp` finds it next to kiln; publish.sh hands it to the hosted server.
mcp_site=${KILN_SITE_DIR:-$HOME/Work/frostdev.io}
mcp_args=(mcp bundle --repo "$src" --version "$name" --out "$out/sdk/kiln-mcp-data-$name.zip")
if [[ -d $mcp_site/src/content/kiln-wiki ]]; then mcp_args+=(--site "$mcp_site"); else note "MCP data bundle: no frostdev.io checkout at $mcp_site: no wiki pages or known problems in it"; fi
quiet env -u KILN_REPO KILN_GIT="${full:-$KILN_GIT}" "$linux_bin/kiln" "${mcp_args[@]}"
note "MCP data bundle: sdk/kiln-mcp-data-$name.zip"
# kiln debug's Windows side (the signed kiln.exe as tools/debug-inspect/win-x64/kiln.exe with its manifest, next to
# sdk/kiln; and the same as kiln-debug-inspect-VERSION.zip for a kiln downloaded on its own): lib/debug-inspect.sh
((skip_windows)) || quiet "$lib/debug-inspect.sh" "$win_bin/kiln.exe" "$out/sdk" "$version"
# offline trusted metadata checker (Kiln.LibraryCheck[.exe] + Kiln.Host/Api/Blocks + manifest.json next to
# sdk/kiln and sdk/kiln.exe; and kiln-library-check-VERSION.zip for a standalone kiln): tools/package/library-check.sh
rm -rf "$out/sdk/library-check" && cp -a "$KILN_OUT/library-check" "$out/sdk/library-check"
if ((signing)) && ((!skip_windows)); then
  mapfile -t lc_pes < <(find "$out/sdk/library-check" -maxdepth 1 -type f \( -iname '*.dll' -o -iname '*.exe' \) | sort)
  ((${#lc_pes[@]})) && sign_pe "${lc_pes[@]}"
fi
lc_fin_args=()
if ((skip_windows)); then lc_fin_args=(--platforms linux-x86_64); fi
quiet "$src/tools/package/library-check.sh" finalize "$out/sdk" "$version" "${lc_fin_args[@]}"
for f in "$KILN_OUT"/nuget/*."$sdk_version".nupkg; do cp "$f" "$out/sdk/"; done
# Editable source projects use the packed SDK version, which can differ from
# the runtime version on the file name. Keep them out of installable samples.
quiet python3 -I "$src/mods/samples/Community/Local/export.py" \
  "$out/sdk/Kiln.Sdk.$sdk_version.nupkg" "$out/sdk/kiln-library-examples-$version.zip"
cp "$vsix" "$out/sdk/"
# the modding site (guide + API reference, DocFX) in sdk/api/, when the export has its build script
if ((docs_once)) && resume_py check --work "$work" --stage docs-site --commit "$full" --key "$preflight_key"; then
  note "modding site: the one the doc gate built and checked"
  cp -a "$docs_site" "$out/sdk/api"
elif [[ -f $src/tools/docs-site/build.sh ]]; then
  export KILN_DOCS_TRACKED=$work/src-files
  # strict: a public type or member without an XML summary (undocumented.py against undocumented-baseline.txt, which names
  # none) stops the release here; the same gate runs in tools/check.sh (stage `docs`), so it is found before the release
  export KILN_DOCS_STRICT=1
  quiet low "$src/tools/docs-site/build.sh" "$out/sdk/api"   # the modding site: guide + API reference (DocFX)
else
  note "no tools/docs-site/build.sh in the export: the API reference (sdk/api/) is left out"
fi
# the SDK's nupkgs as a static NuGet v3 feed in sdk/feed/ (lib/feed.py), for dotnet new install and a mod's
# nuget.config once the folder is served: its index names absolute URLs, by default where publish.sh would put it
# (downloads/<version>/sdk/feed/, $feed_url above); publish.sh uploads sdk/feed/ (and sdk/api/) only with --sdk-site
python3 -I "$lib/feed.py" build --out "$out/sdk/feed" --base-url "$feed_url" "$out/sdk" | tee -a "$log"
cp "$work"/samples/*.zip "$out/samples/" 2>/dev/null || true
fi
cp "$src/LICENSE" "$src/CREDITS.md" "$notices" "$out/"
cp "$work/source/"*.tar.gz "$out/source/"
# the Nexus Mods build (nexus.py uploads these; never GitHub or frostdev.io); none for a test build
if ((nexus_build)); then
  mkdir -p "$out/nexus/linux"
  cp "$nexus_appimage" "$out/nexus/linux/$A" && chmod 755 "$out/nexus/linux/$A"
  cp "$nexus_deb" "$out/nexus/linux/$D"
  [[ -n $nexus_setup ]] && mkdir -p "$out/nexus/windows" && cp "$nexus_setup" "$out/nexus/windows/$S"
fi

# release notes
if [[ -n $notes ]]; then cp "$notes" "$out/RELEASE-NOTES.md"; else
  {
    echo "# Kiln $name"
    echo
    [[ $channel == beta ]] && { echo "Test build $beta of $version, for the beta channel: for testers, not a release."; echo; }
    if ((worktree)); then echo "Test build of the working tree at $KILN_GIT."; else
      # The same predecessor used by the API gate, pinned to its commit for a stable release.
      echo "Changes since ${prev:-the start of the project}:"
      echo
      git -C "$repo" log --no-merges -n 60 --format='- %s' ${gate_old:+"$gate_old.."}"$full"
    fi
  } >"$out/RELEASE-NOTES.md"
fi
# the manifest's notes: the first lines of RELEASE-NOTES.md after its title
short=$work/notes-short.txt
# (awk reads the whole file: with `head`, a writer still busy when head leaves dies of SIGPIPE, and pipefail ends the
# release there; the notes of 0.2.0-dev.27 were long enough for that)
sed '1{/^# /d}' "$out/RELEASE-NOTES.md" | sed '/./,$!d' | awk 'NR <= 12' >"$short"

# ---------------------------------------------------------------- 8. updater signatures, manifests
step "updater signatures"
pass_file=$key.password
for f in "${updater_files[@]}"; do
  if [[ -n ${KILN_SIGN_RELAY:-} ]]; then
    (source "$lib/sign-relay.sh" && relay_sign updater "$f") 2>&1 | tee -a "$log" || die "the PC did not sign $f"
    [[ -s $f.sig ]] || die "no $f.sig from the PC"
    note "signed $(basename "$f") (on the PC)"
    continue
  fi
  (set +x; cd "$src/launcher" && TAURI_SIGNING_PRIVATE_KEY_PASSWORD="$(cat "$pass_file")" \
    bun x tauri signer sign -f "$key" --app-version "$build_id" "$f" >/dev/null 2>&1) || die "signing $f failed"
  note "signed $(basename "$f")"
done
step "update manifests"
fd=https://frostdev.io/kiln/downloads/$name
gh=https://github.com/frostdev-ops/kiln/releases/download/v$name
manifest() { # base-url layout(folders|flat) out channel
  local base=$1 flat=$2 dest=$3 ch=$4 e=() b=()
  [[ $channel == beta ]] && b=(--beta "$beta" --base-release "$KILN_LAUNCHER_BASE_RELEASE")
  local la="linux/$A" ws="windows/$S"
  [[ $flat == flat ]] && la=$A ws=$S
  e+=(--entry "linux-x86_64-appimage,linux-x86_64=$base/$la|$out/linux/$A.sig|$out/linux/$A")
  [[ -n $setup ]] && e+=(--entry "windows-x86_64-nsis,windows-x86_64=$base/$ws|$out/windows/$S.sig|$out/windows/$S")
  python3 "$lib/release.py" manifest --version "$build_id" --channel "$ch" "${b[@]}" --notes "$short" --runtime "$runtime_version" \
    --date "$(date -u -d "@$SOURCE_DATE_EPOCH" +%Y-%m-%dT%H:%M:%SZ)" "${e[@]}" --out "$dest"
}
# a test build writes the beta channel's manifests only: never dev or stable
manifest "$fd" folders "$out/updates/frostdev.io/$channel/latest.json" "$channel"
manifest "$gh" flat "$out/updates/github/latest.json" "$channel"
if [[ $channel == stable ]]; then
  # a release is also the newest build of the dev channel (dev builds of the next version replace it)
  manifest "$fd" folders "$out/updates/frostdev.io/dev/latest.json" dev
fi
if [[ $channel != beta ]]; then
  # ...and of the beta channel: a tester is offered the final build (publish.sh moves the beta channel to it only when
  # no newer test build is out)
  manifest "$fd" folders "$out/updates/frostdev.io/beta/latest.json" beta
fi

# ---------------------------------------------------------------- 9. README, sums
step "README.txt, INSTALL-RUNTIME.txt, SHA256SUMS"
smart="           Windows SmartScreen may warn that the publisher is unknown: the setup program is not code-signed yet.
           Choose More info > Run anyway, after checking its SHA256 below."
((signing)) && smart="           The setup program is code-signed (Authenticode)."
rpm_line=""
[[ -n $rpm ]] && rpm_line=$'\n'"           or linux/$R (Fedora, openSUSE)"
fill() { # template out: @KEY@ from the R_KEY variables
  R_RUNTIME_FILE_VERSION=$version R_VERSION=$name R_CHANNEL=$channel R_DATE=$date_iso R_SOURCE="$built_from" R_RUNTIME_VERSION=$runtime_version R_TESTBUILD=$testbuild \
  R_SDK_VERSION=$sdk_version R_APPIMAGE=$A R_DEB=$D R_SETUP=$S R_VSIX=$(basename "$vsix") R_RPM_LINE=$rpm_line \
  R_SMARTSCREEN=$smart R_RULE=$(printf '=%.0s' $(seq 1 $((5 + ${#name})))) python3 - "$1" "$2" <<'PY'
import os, sys
t = open(sys.argv[1], encoding="utf-8").read()
for k, v in os.environ.items():
    if k.startswith("R_"):
        t = t.replace("@" + k[2:] + "@", v)
open(sys.argv[2], "w", encoding="utf-8").write(t)
PY
}
# a test build says so at the top of README.txt
testbuild=""
[[ $channel == beta ]] && testbuild="
This is test build $beta of $version, for the beta channel: for testers, not a release. In the launcher, Settings >
Updates > Channel switches back to the release (also Beta $beta in the header). A world played with a test build may
not load the same way on the release; servers and players must run the same build to play together.
"
[[ -n $beta_sdk ]] && ((!launcher_only)) && testbuild+="
Mod authors: this test build's SDK is $sdk_version. A mod built with it says so; build it again with the release's SDK.
"
((to_publish)) || testbuild+="
Built without --to-publish: the launchers of this folder send no usage counts.
"
fill "$here/templates/INSTALL-RUNTIME.txt" "$out/runtime/INSTALL-RUNTIME.txt"
# the Nexus build's README (in its Nexus zips): no self-update; the files' SHA256 in it (the zips carry no SHA256SUMS)
export R_NEXUS_SUMS
if ((nexus_build)); then
  R_NEXUS_SUMS=$(cd "$out/nexus" && for f in linux/* windows/*; do [[ -f $f ]] && printf '  %s  %s\n' "$(sha256sum <"$f" | cut -d' ' -f1)" "${f#*/}"; done; true)
  fill "$here/templates/README-nexus.txt" "$out/nexus/README.txt"
fi
unset R_NEXUS_SUMS
fill "$here/templates/README.txt" "$out/README.txt.tmp"
if ((launcher_only)); then  # no sdk/ or samples/ in this release: the README says so instead of listing them
  python3 - "$out/README.txt.tmp" <<'PY'
import re, sys
p = sys.argv[1]
t = open(p, encoding="utf-8").read()
t2 = re.sub(r"Mod authors:\n(?:  sdk/.*\n|  samples/.*\n)+",
            "Mod authors:\n  This quick fix ships the launcher and the runtime only: keep the SDK of the release before it\n", t)
t2 = re.sub(r"\n  Use the SDK from a folder:.*\n.*dotnet new kiln-mod.*\n", "\n", t2)
assert t2 != t, "README: no Mod authors block to replace"
open(p, "w", encoding="utf-8").write(t2)
PY
fi
# the file list: the downloads, not nexus/ (its own README) or sdk/api/ and sdk/feed/ (built, not published by default)
python3 - "$out" <<'PY'
import os, sys
root = sys.argv[1]
def row(rel, s):
    return f"  {rel:<64} {s / 1048576:8.1f} MB" if s >= 1048576 else f"  {rel:<64} {s / 1024:8.1f} KB"
rows = []
for d, dirs, files in os.walk(root):
    dirs.sort()
    reld = os.path.relpath(d, root).replace(os.sep, "/")
    if reld == "sdk":
        dirs[:] = [n for n in dirs if n not in ("api", "feed")]
    for n in sorted(files):
        rel = os.path.relpath(os.path.join(d, n), root)
        if rel in ("README.txt.tmp", "SHA256SUMS") or rel.startswith("nexus" + os.sep):
            continue
        rows.append(row(rel, os.path.getsize(os.path.join(d, n))))
rows.append(f"  {'README.txt':<64}")
rows.append(f"  {'SHA256SUMS':<64}")
t = open(os.path.join(root, "README.txt.tmp"), encoding="utf-8").read().replace("@FILES@", "\n".join(rows))
open(os.path.join(root, "README.txt"), "w", encoding="utf-8").write(t)
os.remove(os.path.join(root, "README.txt.tmp"))
PY
python3 "$lib/release.py" sums "$out"
stage_done folder -- "$out"
fi

# ---------------------------------------------------------------- 10. checks
results=()
check() { # title command...
  # The local is not called name: the checks (check_mcp_bundle) read the release's $name, which a local of that name
  # would shadow (bash scopes locals dynamically); 0.2.0-dev.31.31's bundle check failed that way.
  local check_title=$1; shift
  if "$@" >>"$log" 2>&1; then results+=("PASS  $check_title"); else results+=("FAIL  $check_title (see $log)"); fi
}
# No pipe into grep -q here: grep leaves at the first FAIL, a printf that is still writing then dies of it, and with pipefail that reads
# as "no FAIL".
any_failed() {
  local r
  for r in "${results[@]}"; do [[ $r != FAIL* ]] || return 0; done
  return 1
}
if ((checks)); then
  if stage_run checks; then
    step "checks"
    if [[ " ${KILN_PIPE_STAGES:-} " == *" checks "* ]]; then
      # shellcheck source=lib/pipe-checks.sh
      source "$lib/pipe-checks.sh"
      pipe_checks
    else
      # shellcheck source=checks.sh
      source "$here/checks.sh"
      run_checks
    fi
    ((${#results[@]})) || results=("FAIL  no check ran (see $log)")
    printf '%s\n' "${results[@]}" | tee -a "$log"
    # stamped when every check passed (with the results, for a resumed run to show); a failed one runs again
    if any_failed; then resume_py fail --work "$work" --stage checks || true; cur_stage=""
    else stage_done checks --data "results=$(printf '%s\n' "${results[@]}")"; fi
  else
    mapfile -t results < <(resume_py get --work "$work" --stage checks results)
    ((${#results[@]})) || results=("FAIL  the run before left no results of its checks (see $log)")
    printf '%s\n' "${results[@]}" | tee -a "$log"
  fi
fi

# The API record: what this release added is shipped now, so its Unshipped.txt lines move into Shipped.txt in the
# repository's working tree (not committed: the closing text says so). Only after a release whose checks all ran and
# passed, never for a test build, and only while the working tree's API files are the released commit's.
api_moved=0
if ((worktree)); then
  note "API record: a test build of the working tree; the Unshipped.txt lines stay"
elif [[ $channel == beta ]]; then
  note "API record: a test build ($name) ships no API; the Unshipped.txt lines stay for the release"
elif ((!checks)) || any_failed; then
  note "API record: not promoted (the checks failed or did not run); after a good release run tools/release/api-gate.sh promote --release $version"
elif resume_py check --work "$work" --stage api-record --commit "$full" --key "$stamps/key"; then
  # promoted by the run this one resumes: the working tree's API files are no longer the commit's, as they should be
  note "API record: promoted by the run before (the Unshipped.txt lines are in Shipped.txt already)"
  api_moved=$(git -C "$repo" status --porcelain -- ':(glob)managed/**/PublicAPI.*.txt' managed/api-history.tsv "$api_index" | wc -l)
else
  step "API record: Unshipped.txt lines into Shipped.txt"
  if "$here/api-gate.sh" promote --if-same-as "$full" --release "$version" 2>&1 | tee -a "$log"; then
    resume_py done --work "$work" --stage api-record --commit "$full" --key "$stamps/key" || true
    # the index again, with the ledger's new rows, in the plain form: the same lines and marks as the release form, without its
    # INDEX.md line (the closing commit holds the plain form again)
    if [[ -n $api_index_xml ]]; then
      python3 -I "$repo/tools/docs-site/api_index.py" --xml "$api_index_xml" >>"$log" 2>&1 ||
        note "API index: not regenerated after the promote (see the log); run python3 -I tools/docs-site/api_index.py --xml $api_index_xml"
    fi
    api_moved=$(git -C "$repo" status --porcelain -- ':(glob)managed/**/PublicAPI.*.txt' managed/api-history.tsv "$api_index" | wc -l)
  else
    note "API record: not promoted (above); the release itself is fine"
  fi
fi

# Nexus Mods: what would go up (GET calls only); the upload itself is publish.sh --nexus or nexus.py --publish. Never
# for a test build of the working tree (nothing of it goes up)
if ((nexus)) && ((!worktree)) && [[ -f $HOME/.config/kiln-release/nexus.env ]]; then
  step "Nexus Mods (dry run)"
  python3 -I "$here/nexus.py" "$out" --work "$work/nexus" | tee -a "$log" || note "the Nexus dry run failed (the release is fine)"
fi

# the closing text: what to do next, never a publish step for a test build of the working tree
if ((worktree)); then
  closing="Test build ${name:-$version} of the working tree is in $out (log: $log). It is never published: github-draft.sh,
publish.sh and nexus.py --publish refuse it. A release builds a commit: tools/release/release.sh $version (no --worktree)."
elif [[ ${channel:-} == beta ]]; then
  closing="Test build $beta of $version (beta channel) is in $out (log: $log). Nothing is published.
Next (by hand, see docs/kiln/launcher/releasing.md, \"Cutting a beta\"):
  tools/release/github-draft.sh $out        a DRAFT GitHub pre-release v$name (no SDK files)
  tools/release/publish.sh $out --host H    frostdev.io downloads/$name and updates/beta, the updates-beta pointer;
                                            never the dev or stable channel, never Nexus Mods"
  [[ -z ${beta_sdk:-} ]] || ((${launcher_only:-0})) || closing+="
  ... publish.sh $out --host H --sdk-site    its SDK too ($name), under downloads/$name/sdk/ only; it needs the list of
                                            private words (releasing.md, \"A test build's SDK\"): a hit is refused"
else
  closing="Release $version is in $out (log: $log). Nothing is published.
Next (by hand, see docs/kiln/launcher/releasing.md):
  tools/release/github-draft.sh $out        a DRAFT GitHub release with the files (needs the commit pushed)
  tools/release/publish.sh $out             publish: the GitHub release, the dev and beta channel pointers, frostdev.io,
                                            then the roadmap: $version as released on frostdev.io/kiln/roadmap
  python3 -I tools/release/nexus.py $out    Nexus Mods (dry run; --publish uploads): the nexus/ build, no self-update
  python3 -I tools/docs-site/status-tables.py --server <game>/kiln/state/capabilities.json --checks <game>/kiln/state/client-checks.json \\
      -o docs/kiln/status.generated.md      the status page, from the state files of this release's lab run (a build boots no game)"
fi
step "done"
if ((resume)); then
  note "resumed: ${#reused[@]} stage(s) reused (${reused[*]:-none}), ${#rebuilt[@]} built (${rebuilt[*]:-none})"
fi
du -sh "$out" | tee -a "$log"
# sdk/api/ and sdk/feed/ (many files each) as one row each in this local build listing only
(cd "$out" && find . -type f -not -path './sdk/api/*' -not -path './sdk/feed/*' | sort | while read -r f; do printf '%10s  %s\n' "$(du -h "$f" | cut -f1)" "${f#./}"; done
  for d in sdk/api sdk/feed; do [[ -d $d ]] && printf '%10s  %s/ (%s files)\n' "$(du -sh "$d" | cut -f1)" "$d" "$(find "$d" -type f | wc -l)"; done; true) | tee -a "$log"
cat <<EOF | tee -a "$log"

$closing
EOF
if ((!api_compat)); then
  note "WARNING: the SDK was NOT compared with the last release (KILN_API_BASELINE was not set): see the warning at the start."
fi
if ((api_moved)); then
  cat <<EOF | tee -a "$log"
  The API record: $api_moved file(s) changed in $repo (this release's API moved from Unshipped.txt into Shipped.txt, its rows
  went into the API history ledger, and the agent API index is generated from them). Commit them (add -A: a new or
  removed index part is a new or deleted file, which a commit with paths alone leaves out):
  git -C "$repo" add -A -- agent/skills/kiln-modding/references/api-index &&
    git -C "$repo" commit -m "api: ship the API of $version" -- ':(glob)managed/**/PublicAPI.*.txt' managed/api-history.tsv agent/skills/kiln-modding/references/api-index
EOF
fi
if any_failed; then exit 1; fi
