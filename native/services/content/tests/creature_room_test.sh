#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# kiln.content: how many creature templates and action sequences are left (creature_room.h): reading, counting, lines,
# warning (creature_room_test.cpp), and the reader over whole worlds, both lists bigger included (creature_room_world_test.cpp:
# the real gamedata_creature_room.cpp; paths it does not take are discarded at link time). On the host.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
: "${KILN_OUT:?set KILN_OUT to the build directory}"
out=$KILN_OUT/content-tests
mkdir -p "$out"
echo "== creature-room-test (host)"
"${CXX:-c++}" -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined -fno-sanitize-recover=all \
    -I"$here/../../../third_party" "$here/creature_room_test.cpp" -o "$out/creature-room-test"
"$out/creature-room-test" "$here/creature_room_warnings.txt"
echo "== creature-room-world-test (host)"
"${CXX:-c++}" -std=c++20 -O1 -g -Wall -Wextra -D__fastcall= -ffunction-sections -fdata-sections -fsanitize=address,undefined \
    -fno-sanitize-recover=undefined -I"$here/host" -I"$here/../../../core/abi" -I"$here/../../../third_party" \
    "$here/creature_room_world_test.cpp" -Wl,--gc-sections -o "$out/creature-room-world-test"
"$out/creature-room-world-test"
