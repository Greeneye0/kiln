#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# kiln.content gamedata: the 128-row player Buff slot room (gamedata_buff_slots.h) over a byte-exact 472-byte
# BuffContainer model with canaries, BuffTypeCollectionResource, all 9 hook semantics, Capture and refusal ring:
# ASan/UBSan + TSan.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
: "${KILN_OUT:?set KILN_OUT to the build directory}"
out=$KILN_OUT/content-tests
mkdir -p "$out"
echo "== gamedata-buff-slots-test (host)"
"${CXX:-c++}" -std=c++20 -O1 -g -Wall -Wextra -D__fastcall= -pthread -ffunction-sections -fdata-sections -fsanitize=address,undefined -fno-sanitize-recover=all \
    -I"$here/host" -I"$here/../../../core/abi" -I"$here/../../../third_party" \
    "$here/gamedata_buff_slots_test.cpp" -Wl,--gc-sections -o "$out/gamedata-buff-slots-test"
"$out/gamedata-buff-slots-test"
"${CXX:-c++}" -std=c++20 -O1 -g -Wall -Wextra -D__fastcall= -pthread -ffunction-sections -fdata-sections -fsanitize=thread \
    -I"$here/host" -I"$here/../../../core/abi" -I"$here/../../../third_party" \
    "$here/gamedata_buff_slots_test.cpp" -Wl,--gc-sections -o "$out/gamedata-buff-slots-tsan"
"$out/gamedata-buff-slots-tsan"
