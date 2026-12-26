#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# The Rust programs for one system: kilnctl, kiln, the direct launcher and the Nexus Mods one, each a few lines with Kiln's
# version and commit, linked with the libraries that rust.sh made.
#   rust-stamped.sh linux|windows
# Leaves cli/, direct/ and nexus/ with the programs as they are compiled, unsigned and in no package, for Windows with their PDBs.
. pipeline/run/rust-env.sh
crates "$PIPE_DEP/fetch-rust-crates/crates.tar"
python3 pipeline/run/rust-stubs.py only
version=$(tools/release/version.sh build)
[[ -z ${KILN_RELEASE_VERSION:-} ]] || export KILN_SDK_VERSION=$version   # the SDK packages that come out with it
cp -r "$PIPE_DEP/launcher-web/dist" launcher/dist
libraries=$(brought "rust-$system*/target.tar.zst")
take "$PIPE_DEP/rust-deps-$system/target.tar.zst" "$libraries"

keep_program() { # folder name: what the last compile made
  local pdb=${2//-/_}.pdb
  mkdir -p "$PIPE_OUT/$1"
  cp "$made/$2$x" "$PIPE_OUT/$1/$2$x"
  if [[ $system == windows ]]; then cp "$made/$pdb" "$PIPE_OUT/$1/$pdb"; fi
  rm -f "$made/$2$x" "$made/$pdb"   # both launchers have this name: the second is never the first one again
  # the likeliest mistake of a compile in parts is an old number. This finds a version that is not there at all; that each program
  # was compiled here, from this VERSION, is asked below, and tools/release/checks.sh asks the finished files what they say
  grep -aqF -- "$version" "$PIPE_OUT/$1/$2$x" || { echo "rust-stamped: $1/$2$x does not hold the version $version" >&2; exit 1; }
}
config() { # what Tauri's command line hands to the compile: the release's version, for the Nexus Mods launcher also its config
  python3 -c 'import json, sys; c = {}; [c.update(json.load(open(f))) for f in sys.argv[2:]]; print(json.dumps({**c, "version": sys.argv[1]}))' "$version" "$@"
}
compile "${programs[@]}"
keep_program cli kilnctl
keep_program cli kiln
TAURI_CONFIG=$(config) compile "${direct[@]}"
keep_program direct kiln-launcher
TAURI_CONFIG=$(config launcher/src-tauri/tauri.nexus.conf.json) compile "${nexus[@]}"
keep_program nexus kiln-launcher
if [[ $system == linux ]]; then
  for p in kilnctl kiln; do
    said=$("$PIPE_OUT/cli/$p" --version)
    [[ $said == "$p $version" ]] || { echo "rust-stamped: $p --version says '$said', this build is $version" >&2; exit 1; }
  done
fi
compiled kilnctl=1 kiln-cli=1 kiln-launcher=2
