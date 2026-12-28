#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# 33.41: a refused item keeps its stacks as one whose mod is missing does (refused_items_test.cpp: first_world_items_test.cpp's
# game, the real registration, registry back-end, store and kiln.gamedata over a fake
# game), on the host, ASan/UBSan.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
: "${KILN_OUT:?set KILN_OUT to the build directory}"
out=$KILN_OUT/content-tests/refused-items
mkdir -p "$out"
. "$here/regmap_fixture.sh"
regmap=$(regmap_fixture "$out")
echo "== refused-items-test (host)"
# The parts of the real files no case reaches need globals without instrumentation, so the linker can drop them.
flags=(-std=c++20 -O1 -g -Wall -Wextra -Wno-unused-function -Wno-unused-parameter -Wno-unused-variable -Wno-unused-but-set-variable
       -Wno-type-limits -Wno-missing-field-initializers -D__fastcall= -DKILN_CONTENT_GAMEDATA -DKILN_REGMAP_DIR="\"$regmap\""
       -ffunction-sections -fdata-sections -fsanitize=address,undefined -fno-sanitize-recover=undefined --param=asan-globals=0
       -I"$here/host" -I"$here/.." -I"$here/../../../core/abi" -I"$here/../../../third_party")
src=("$here/refused_items_test.cpp" "$here"/../{registry_live,store,gamedata_packs,gamedata_walk,gamedata_res,gear}.cpp
     "$here"/../registry/{ir,compose,saves,formulas,regmap,report,live_table}.cpp)
pids=() objs=()
for f in "${src[@]}"; do
    o=$out/$(basename "$f" .cpp).o
    g++ "${flags[@]}" -c "$f" -o "$o" & pids+=($!)
    objs+=("$o")
done
bad=0
for p in "${pids[@]}"; do wait "$p" || bad=1; done
[ "$bad" = 0 ]
g++ -fsanitize=address,undefined "${objs[@]}" -Wl,--gc-sections -o "$out/refused-items-test"
ASAN_OPTIONS=detect_leaks=0 "$out/refused-items-test"
