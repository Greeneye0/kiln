#!/usr/bin/env bash
# Builds the Kiln Launcher for Linux: AppImage + deb.
#   tools/launcher/build-linux.sh [--debug] [--bundles appimage,deb] [--runtime ZIP|none] [--version V] [--features F]
#                                 [--config JSON|FILE]... [--nexus] [--bundle-only PROGRAM]
# --runtime: the Kiln runtime to ship (shipped-runtime.sh). Default: built from this tree. A release's direct launcher
#   ships none: KILN_LAUNCHER_RUNTIME_PIN names the kiln-runtime-pin.json of the one it downloads (src-tauri/build.rs).
# --version: the launcher's version (a release: tools/release/version.sh); default the crate's (VERSION).
# --features: cargo features (QA builds: dev-eval, update-test-feeds). --config: more Tauri config to merge, in order.
# --nexus: the Nexus Mods build: no self-update at all (cargo --no-default-features drops the self-update feature and
#   tauri-plugin-updater, and every other default feature is turned back on; src-tauri/tauri.nexus.conf.json drops the
#   updater key from the config). Output in bundles/linux-nexus/. docs/kiln/launcher/releasing.md, "The two builds".
# --bundle-only: compiles nothing: packs PROGRAM, the kiln-launcher an earlier run of this script made with the same
#   options, again (a release: the AppImage once more when its notices are complete). The files a package ships beside
#   the program are not part of the program, so other notices need no new one.
# Output: $KILN_OUT/bundles/linux/ (KILN_OUT defaults to .out/launcher; cargo target $KILN_OUT/cargo).
# Needs: bun, cargo, the WebKitGTK dev packages; Tauri's AppImage tools (linuxdeploy) are cached in ~/.cache/tauri.
set -euo pipefail
here=$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)
repo=$(cd "$here/../.." && pwd)
export KILN_OUT=${KILN_OUT:-$repo/.out/launcher}
export CARGO_TARGET_DIR=${CARGO_TARGET_DIR:-$KILN_OUT/cargo}
source "$here/shipped-runtime.sh"
bundles=appimage,deb
profile=()
runtime=
extra=()
nexus=0
features=
program=
while (($#)); do
  case $1 in
    --debug) profile=(--debug); shift ;;
    --bundles) bundles=$2; shift 2 ;;
    --runtime) runtime=$2; shift 2 ;;
    --version) extra+=(--config "{\"version\":\"$2\"}"); shift 2 ;;
    --features) features+=" $2"; extra+=(--features "$2"); shift 2 ;;
    --config) extra+=(--config "$2"); shift 2 ;;
    --nexus) nexus=1; shift ;;
    --bundle-only) program=$2; shift 2 ;;
    *) echo "unknown argument: $1" >&2; exit 2 ;;
  esac
done
if [[ -n $program ]]; then
  [[ -f $program ]] || { echo "--bundle-only: no program at $program" >&2; exit 2; }
  # Tauri writes the kind of package over this mark, and only warns when it is not there: the launcher would then not
  # know how to update itself
  grep -aq __TAURI_BUNDLE_TYPE_VAR_UNK "$program" || {
    echo "--bundle-only: $program is not a launcher as it was compiled (no free mark for the kind of package): build without --bundle-only" >&2; exit 2; }
  program=$(realpath "$program")
fi
# the Nexus Mods build: no self-update feature (no updater plugin, no feeds) and no updater key in the config; its
# config goes last, so nothing passed before can put the key back
runner_args=()
variant=linux
if ((nexus)); then
  [[ $features == *update-test-feeds* || $features == *self-update* || $features == *tauri-plugin-updater* ]] && { echo "--nexus has no self-update: drop --features $features" >&2; exit 2; }
  extra+=(--config "$repo/launcher/src-tauri/tauri.nexus.conf.json")
  runner_args=(-- --no-default-features)
  keep=$(nexus_features)
  [[ -n $keep ]] && runner_args+=(--features "$keep")
  variant=linux-nexus
fi
resources=$(shipped_runtime_resources "$runtime")
# the front end of the Nexus Mods build leaves the installing of mod updates out (launcher/vite.config.ts)
export KILN_NEXUS_BUILD=$nexus
cd "$repo/launcher"
[[ -d node_modules ]] || bun install --frozen-lockfile
# AppImage: linuxdeploy runs as an AppImage itself; without FUSE it can extract and run
export APPIMAGE_EXTRACT_AND_RUN=${APPIMAGE_EXTRACT_AND_RUN:-1}
export NO_STRIP=${NO_STRIP:-true}
# Tauri reuses these paths across distributions. Copy only packages from this invocation.
kind=release; ((${#profile[@]})) && kind=debug
rm -rf "$CARGO_TARGET_DIR/$kind/bundle"
# tauri-build also puts the resources beside the binary: a build without a runtime leaves no earlier one there
if [[ $runtime == none ]]; then rm -rf "$CARGO_TARGET_DIR/$kind/runtime"; fi
config="{\"bundle\":{\"resources\":$resources}}"
if [[ -n $program ]]; then
  # (install puts a new file there: Cargo's own copy of the program is a hard link to that name)
  install -D -m 755 "$program" "$CARGO_TARGET_DIR/$kind/kiln-launcher"
  bun x tauri bundle "${profile[@]}" --bundles "$bundles" --config "$config" "${extra[@]}"
else
  bun x tauri build "${profile[@]}" --bundles "$bundles" --config "$config" "${extra[@]}" "${runner_args[@]}"
fi
out=$KILN_OUT/bundles/$variant
mkdir -p "$out"
# only the kinds this invocation built: release.sh rebuilds the AppImage alone (with its notices) and keeps the deb
for k in ${bundles//,/ }; do
  case $k in
    appimage) rm -f "$out/"*.AppImage "$out/"*.AppImage.sig ;;
    deb) rm -f "$out/"*.deb ;;
    rpm) rm -f "$out/"*.rpm ;;
  esac
done
for f in "$CARGO_TARGET_DIR/$kind/bundle/appimage/"*.AppImage "$CARGO_TARGET_DIR/$kind/bundle/deb/"*.deb "$CARGO_TARGET_DIR/$kind/bundle/rpm/"*.rpm; do
  [[ -f $f ]] && cp -f "$f" "$out/" && echo "-> $out/$(basename "$f") ($(du -h "$f" | cut -f1))"
done
cp -f "$CARGO_TARGET_DIR/$kind/kiln-launcher" "$out/" && echo "-> $out/kiln-launcher"
