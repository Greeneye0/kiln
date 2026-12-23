#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# kiln.content: how many creature templates and action sequences are left (creature_room.h): reading, counting, lines,
# warning. On the host.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
: "${KILN_OUT:?set KILN_OUT to the build directory}"
out=$KILN_OUT/content-tests
mkdir -p "$out"
echo "== creature-room-test (host)"
"${CXX:-c++}" -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined -fno-sanitize-recover=all \
    -I"$here/../../../third_party" "$here/creature_room_test.cpp" -o "$out/creature-room-test"
"$out/creature-room-test" "$here/creature_room_warnings.txt"
