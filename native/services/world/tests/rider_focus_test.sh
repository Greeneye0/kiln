#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# A seated player's focus follows their body (rider_focus.cpp) over the real dispatcher, with kiln.world.area's kept
# areas (area.cpp) on the same observer list, under ASan/UBSan. No game.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
core=$here/../../../core
out=${KILN_OUT:-/tmp/kiln-rider-focus}/rider-focus-test
mkdir -p "$out"
cxx=${CXX:-g++}
inc=(-I"$core/abi" -I"$core/src" -I"$core/../third_party")
san=(-fsanitize=address,undefined -fno-sanitize-recover=undefined)
"$cxx" -std=c++20 -O1 -g -Wall -Wextra -Wno-unused-function -pthread "${san[@]}" "${inc[@]}" \
    -c "$core/src/services/game_functions_core.cpp" -o "$out/game_functions_core.o"
# windows.h: the rules tests' stand-in (area.cpp includes it)
"$cxx" -std=c++20 -O1 -g -Wall -Wextra -Wno-unused-function -pthread "${san[@]}" "${inc[@]}" \
    -I"$here/../../rules/tests/stubs" "$here/rider_focus_test.cpp" "$here/../rider_focus.cpp" "$here/../rider_pairs.cpp" \
    "$here/../area.cpp" "$out/game_functions_core.o" -o "$out/rider-focus-test"
"$out/rider-focus-test"
"$out/rider-focus-test" boards
