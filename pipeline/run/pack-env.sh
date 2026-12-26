# shellcheck shell=bash
# SPDX-License-Identifier: MIT
# What the steps that pack the launcher share (launcher-packages.sh, setup.sh): sourced, not run. Tauri's bundler as today's
# tools/launcher/build-linux.sh and build-windows.sh use it, --bundle-only: they pack a program that is there and compile nothing.
#   - its own packages come from fetch-launcher-bun, and what it would download while it packs from fetch-pack-tools (pack-tools.txt)
#   - it asks cargo for the names in the manifests, so the workspace is here with an empty file for each source (rust-stubs.py), and KILN_RUST
#     says which cargo of the build image answers. Either would do: nothing is compiled
#   - what goes in beside the program lies in $pack under a fixed name with a fixed time: the same files give the same package
. pipeline/run/runtime-env.sh
export KILN_RUST=linux
export SOURCE_DATE_EPOCH=${SOURCE_DATE_EPOCH:-1577836800}   # a step without a stamp: any fixed day
version=${KILN_RELEASE_VERSION:-$("$src/tools/release/version.sh" build)}
name=${KILN_RELEASE_NAME:-$version}
pack=$work/pack
mkdir -p "$pack" "$work/tools"
python3 "$src/pipeline/run/bun-packages.py" install "$src/launcher" "$PIPE_DEP/fetch-launcher-bun/bun.tar"
(cd "$src" && python3 pipeline/run/rust-stubs.py write >/dev/null)
tar -xf "$PIPE_DEP/fetch-pack-tools/files.tar" -C "$work/tools"
tauri=$HOME/.cache/tauri
install -D -m 755 -t "$tauri" "$work"/tools/{AppRun-x86_64,linuxdeploy-07333c6-x86_64.AppImage,linuxdeploy-plugin-appimage.AppImage}
install -D -m 644 -t "$tauri/NSIS/Plugins/x86-unicode/additional" "$work/tools/nsis_tauri_utils.dll"
install -m 644 "${NSIS_PATH:?}/NSIS.exe" "$tauri/NSIS/"   # by this file Tauri sees that its NSIS is there and the right one; it runs the makensis on PATH
export LDAI_RUNTIME_FILE=$work/tools/appimage-runtime-x86_64   # else the plugin downloads the newest one at every pack

steady() { touch -h -d "@$SOURCE_DATE_EPOCH" "$@"; }

# The files beside the program, for Tauri: NOTICES becomes THIRD-PARTY-NOTICES.txt
beside() { # NOTICES
  install -m 644 "$1" "$pack/THIRD-PARTY-NOTICES.txt"
  install -m 644 "$src/LICENSE" "$pack/LICENSE.txt"
  steady "$pack"/*.txt
  python3 -c 'import json, sys; print(json.dumps({"bundle": {"resources": {f"{sys.argv[1]}/{n}": n for n in ("THIRD-PARTY-NOTICES.txt", "LICENSE.txt")}}}))' "$pack"
}

# The runtime that the launcher ships, always under this name
runtime() { # ZIP
  install -m 644 "$1" "$pack/kiln-runtime.zip"
  steady "$pack/kiln-runtime.zip"
}

one() { # what, FILE...: exactly one file that is there
  [[ $# == 2 && -f $2 ]] || { echo "$1: there must be exactly one, there is: ${*:2}" >&2; exit 1; }
  printf '%s\n' "$2"
}
