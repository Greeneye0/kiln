#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# 33.24: kiln.gamedata's resource reads and the config vocabulary's refresh stop when a world stops and when the process exit
# begins, and resume in the next world (gamedata_res_lifecycle_test.cpp), with host fakes, ASan/UBSan.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
: "${KILN_OUT:?set KILN_OUT to the build directory}"
out=$KILN_OUT/content-tests
mkdir -p "$out"
echo "== gamedata-res-lifecycle-test (host)"
flags=(-std=c++20 -O1 -g -Wall -Wextra -Wno-unused-function -Wno-missing-field-initializers -D__fastcall= -ffunction-sections
    -fdata-sections -fsanitize=address,undefined -I"$here/host" -I"$here/.." -I"$here/../../../core/abi" -I"$here/../../../third_party")
# The API-table and walker code this test does not call needs global instrumentation off so the linker can drop it.
g++ "${flags[@]}" --param=asan-globals=0 -c "$here/gamedata_res_lifecycle_test.cpp" -o "$out/gamedata-res-lifecycle-test.o"
g++ "${flags[@]}" -c "$here/../gamedata_res.cpp" -o "$out/gamedata-res-lifecycle-res.o"
g++ "${flags[@]}" --param=asan-globals=0 -c "$here/../gamedata_walk.cpp" -o "$out/gamedata-res-lifecycle-walk.o"
g++ -fsanitize=address,undefined "$out/gamedata-res-lifecycle-test.o" "$out/gamedata-res-lifecycle-res.o" \
    "$out/gamedata-res-lifecycle-walk.o" -Wl,--gc-sections -o "$out/gamedata-res-lifecycle-test"
"$out/gamedata-res-lifecycle-test"
