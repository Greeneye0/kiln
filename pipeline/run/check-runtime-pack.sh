#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# A finished folder has no pin. Recover it from what will be served, independent of the tool and the programs.
set -euo pipefail
source pipeline/run/runtime-version.sh
deb=$(launcher linux _amd64.deb)
name=${deb##*/kiln-launcher_}
name=${name%_amd64.deb}
base=$PIPE_IN/release/runtime/kiln-runtime-$version
packs=("$PIPE_IN"/release/runtime/kiln-runtime-*.tar.zst)
[[ ${#packs[@]} == 1 && ${packs[0]} == "$base.tar.zst" ]] || { echo "expected just $base.tar.zst"; exit 1; }
pin=$PIPE_OUT/kiln-runtime-pin.json
files=(--zip "$base.zip" --pack "$base.tar.zst")
python3 -I tools/release/lib/runtimepack.py check --derive "$pin" --release "$name" --version "$version" "${files[@]}"
"$PIPE_DEP/runtime-pack-tool/runtime-pack" check --pin "$pin" "${files[@]}"
