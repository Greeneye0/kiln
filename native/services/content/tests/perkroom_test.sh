#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# kiln.content gamedata: the perk room, the world's perk id map that Kiln grows (perkroom_test.cpp), on the host.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
: "${KILN_OUT:?set KILN_OUT to the build directory}"
out=$KILN_OUT/content-tests
mkdir -p "$out"
echo "== perkroom-test (host)"
g++ -std=c++20 -O1 -g -Wall -Wextra -Wno-unused-function -D__fastcall= -ffunction-sections -fdata-sections \
    -fsanitize=address,undefined -fno-sanitize-recover=undefined -I"$here/host" -I"$here/../../../core/abi" \
    -I"$here/../../../third_party" "$here/perkroom_test.cpp" -Wl,--gc-sections -o "$out/perkroom-test"
"$out/perkroom-test"
