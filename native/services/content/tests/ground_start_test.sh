#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# Template ground-start override (ground_start.{h,cpp}, gamedata_span_arena.cpp, gamedata_clones.cpp, DESIGN.md 4.5):
# ASan/UBSan + TSan for unit/detour, ASan/UBSan for gamedata_clones integration.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
: "${KILN_OUT:?set KILN_OUT to the build directory}"
out=$KILN_OUT/content-tests
mkdir -p "$out"

echo "== ground-start-test (unit+detour, ASan/UBSan)"
"${CXX:-c++}" -std=c++20 -O1 -g -Wall -Wextra -pthread -fsanitize=address,undefined \
    -fno-sanitize-recover=all -I"$here/host" -I"$here/../../../core/abi" \
    "$here/ground_start_test.cpp" -o "$out/ground-start-test"
ASAN_OPTIONS=detect_leaks=0 "$out/ground-start-test"

echo "== ground-start-test (unit+detour, TSan)"
"${CXX:-c++}" -std=c++20 -O1 -g -Wall -Wextra -pthread -fsanitize=thread \
    -I"$here/host" -I"$here/../../../core/abi" \
    "$here/ground_start_test.cpp" -o "$out/ground-start-tsan"
"$out/ground-start-tsan"

echo "== ground-start-test (clones, ASan/UBSan)"
"${CXX:-c++}" -std=c++20 -O1 -g -Wall -Wextra -Wno-unused-function -Wno-unused-parameter -Wno-missing-field-initializers -D__fastcall= \
    -DGROUND_START_CLONES_MODE -ffunction-sections -fdata-sections -fsanitize=address,undefined \
    -fno-sanitize-recover=undefined \
    -I"$here/host" -I"$here/.." -I"$here/../../../core/abi" -I"$here/../../../third_party" \
    "$here/ground_start_test.cpp" -Wl,--gc-sections -o "$out/ground-start-clones-test"
ASAN_OPTIONS=detect_leaks=0 "$out/ground-start-clones-test"
