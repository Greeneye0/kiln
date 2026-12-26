#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# The Windows setups of a release. Tauri asks for a signature while it packs, but the keys are on another machine. So every file is signed
# before the setup is made, and the sign command that Tauri gets only puts it in place (setup-sign.py): by its bytes, never by its name.
#   setup.sh parts           unsigned/plugins, unsigned/python: NSIS's plugins and Python's programs, the same for every release
#   setup.sh uninstallers    unsigned/{direct,nexus}/uninstall.exe. NSIS makes an uninstaller while it packs, with its plugins inside: it takes
#                            their signed ones (sign-setup-parts), and an empty file for the program, the runtime and the notices, whose
#                            names it knows but not their bytes. So it is made and signed long before the launcher is compiled
#   setup.sh programs        unsigned/{direct,nexus}/kiln-launcher.exe: the launchers as a setup holds them (Tauri writes the kind of package in)
#   setup.sh direct|nexus    setup.exe, which has no signature itself yet (sign-setup-direct, sign-setup-nexus)
# (A test build uses only the direct ones, and both are made all the same: a step has the same files in every release.)
# An uninstaller or launcher that comes out with other bytes than the ones that were signed ends the last step: nothing gets in unsigned.
set -euo pipefail
sign=(python3 "$PIPE_SRC/pipeline/run/setup-sign.py")
launcher_path() {
  local from=rust-stamped-windows-signed
  [[ $1 != direct ]] || from=rust-direct-windows-signed
  echo "$PIPE_DEP/$from/$1/kiln-launcher.exe"
}
if [[ $1 == programs ]]; then
  for kind in direct nexus; do "${sign[@]}" mark "$(launcher_path "$kind")" "$PIPE_OUT/unsigned/$kind/kiln-launcher.exe"; done
  exit
fi

[[ $1 == parts ]] && env=runtime-env.sh || env=pack-env.sh
. "pipeline/run/$env"
cd "$src"
install -D -m 644 "$PIPE_DEP"/fetch-python-win/*.zip .cache/python-win-x64/python.zip
python=$(tools/package/fetch-python.sh --print-root)   # it takes this zip only with the pinned sum, and downloads nothing
if [[ $1 == parts ]]; then
  mkdir -p "$PIPE_OUT"/unsigned/{plugins/additional,python} "$work/tools"
  tar -xf "$PIPE_DEP/fetch-pack-tools/files.tar" -C "$work/tools" nsis_tauri_utils.dll
  # the ones that Tauri wants signed; the last step stops at one that is missing here
  cp "$NSIS_PATH"/Plugins/x86-unicode/{NSISdl,StartMenu,System,nsDialogs}.dll "$PIPE_OUT/unsigned/plugins/"
  cp "$work/tools/nsis_tauri_utils.dll" "$PIPE_OUT/unsigned/plugins/additional/"
  cp "$python"/*.exe "$python"/*.dll "$PIPE_OUT/unsigned/python/"
  exit
fi

steady "$python"/*
export KILN_SETUP_LOG=$work/signed.txt KILN_SETUP_SIGNED=$PIPE_DEP
mkdir -p "$work/bin"
printf '#!/bin/sh\nexec python3 %s makensis %s "$@"\n' "$src/pipeline/run/setup-sign.py" "$(command -v makensis)" >"$work/bin/makensis"
chmod +x "$work/bin/makensis"
export PATH=$work/bin:$PATH
build() { # direct|nexus WORD PROGRAM NOTICES RUNTIME: the setup, $made. WORD is setup-sign.py's
  local kind=$1 word=$2 program=$3 args=()
  local bundle=none
  if [[ $kind == nexus ]]; then
    args=(--nexus)
    runtime "$5"
    bundle=$pack/kiln-runtime.zip
  fi
  export KILN_SETUP_KIND=$kind
  : >"$KILN_SETUP_LOG"
  args+=(--config "$(python3 -c 'import json, sys; print(json.dumps({"bundle": {"windows": {"signCommand": {"cmd": "python3", "args": [*sys.argv[1:], "%1"]}}}}))' "$src/pipeline/run/setup-sign.py" "$word")")
  tools/launcher/build-windows.sh --runtime "$bundle" --python "$python" --version "$version" --config "$(beside "$4")" --bundle-only "$program" "${args[@]}"
  made=$(one "the $kind setup that Tauri made" "$KILN_OUT"/bundles/windows*/kiln-launcher-setup.exe)
}
if [[ $1 == uninstallers ]]; then
  printf '__TAURI_BUNDLE_TYPE_VAR_UNK' >"$work/kiln-launcher.exe"
  : >"$work/none"
  for kind in direct nexus; do
    KILN_SETUP_UNINSTALLER=$PIPE_OUT/unsigned/$kind/uninstall.exe build $kind uninstaller "$work/kiln-launcher.exe" "$work/none" "$work/none"
    [[ -s $PIPE_OUT/unsigned/$kind/uninstall.exe ]] || { echo "setup: Tauri asked for no signature of an uninstaller: did its installer template change (@tauri-apps/cli in launcher/bun.lock)?" >&2; exit 1; }
    rm -r "$KILN_OUT/bundles"
  done
  exit
fi

kind=$1
bundle=none
if [[ $kind == nexus ]]; then bundle=$(one "the runtime zip" "$PIPE_DEP"/runtime-zip/release/runtime/kiln-runtime-*.zip); fi
build "$kind" setup "$(launcher_path "$kind")" "$PIPE_DEP/notices-final/release/THIRD-PARTY-NOTICES.txt" "$bundle"
"${sign[@]}" all "$kind"
cp "$made" "$PIPE_OUT/setup.exe"
