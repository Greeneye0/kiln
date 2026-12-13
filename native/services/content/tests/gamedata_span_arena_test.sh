#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# Template span arena overflow manager and hooks (gamedata_span_arena.{h,cpp}, #272): ASan/UBSan + TSan.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
: "${KILN_OUT:?set KILN_OUT to the build directory}"
out=$KILN_OUT/content-tests
mkdir -p "$out"
"${CXX:-c++}" -std=c++20 -O1 -g -Wall -Wextra -pthread -fsanitize=address,undefined \
    -fno-sanitize-recover=all -I"$here/host" -I"$here/../../../core/abi" \
    "$here/gamedata_span_arena_test.cpp" -o "$out/gamedata-span-arena-test"
"$out/gamedata-span-arena-test"
"${CXX:-c++}" -std=c++20 -O1 -g -Wall -Wextra -pthread -fsanitize=thread \
    -I"$here/host" -I"$here/../../../core/abi" \
    "$here/gamedata_span_arena_test.cpp" -o "$out/gamedata-span-arena-tsan"
"$out/gamedata-span-arena-tsan"
