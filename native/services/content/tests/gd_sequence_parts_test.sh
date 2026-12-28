#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# Which parts of a sequence a data pack's and a server's document mean (gd_sequence_parts_test.cpp: the real gamedata_res.cpp,
# gamedata_walk.cpp, gamedata_packs.cpp and store.cpp over made-up types and sequences), on the host, with ASan/UBSan.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
: "${KILN_OUT:?set KILN_OUT to the build directory}"
out=$KILN_OUT/content-tests
mkdir -p "$out"
echo "== gd-sequence-parts-test (host)"
g++ -std=c++20 -O1 -g -Wall -Wextra -Wno-unused-function -Wno-unused-parameter -Wno-missing-field-initializers -D__fastcall= \
    -DKILN_CONTENT_GAMEDATA -ffunction-sections -fdata-sections -fsanitize=address,undefined -fno-sanitize-recover=undefined \
    -I"$here/host" -I"$here/.." -I"$here/../../../core/abi" -I"$here/../../../third_party" "$here/gd_sequence_parts_test.cpp" \
    "$here/../gamedata_res.cpp" "$here/../store.cpp" -Wl,--gc-sections -pthread -o "$out/gd-sequence-parts-test"
ASAN_OPTIONS=detect_leaks=0 "$out/gd-sequence-parts-test"
