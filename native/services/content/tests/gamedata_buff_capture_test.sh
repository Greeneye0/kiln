#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# kiln.content gamedata: explicitly-saved buff clone capture (gamedata_buff_capture.h + gamedata_clones.cpp):
# explicit-save rule (Def.fields, registry layers, clone-of-a-clone, live withdrawal, placeholders/orphans),
# filtered BuffTypeCollectionResource header, CaptureSwapState, >16 saved Buffs policy/capture agreement, TSan,
# plus end-to-end integration over real gamedata_clones.cpp / gamedata_packs.cpp / gamedata_walk.cpp.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
: "${KILN_OUT:?set KILN_OUT to the build directory}"
out=$KILN_OUT/content-tests
mkdir -p "$out"
echo "== gamedata-buff-capture-test (host ASan/UBSan)"
"${CXX:-c++}" -std=c++20 -O1 -g -Wall -Wextra -D__fastcall= -pthread -ffunction-sections -fdata-sections -fsanitize=address,undefined -fno-sanitize-recover=all \
    -I"$here/host" -I"$here/../../../core/abi" -I"$here/../../../third_party" \
    "$here/gamedata_buff_capture_test.cpp" -Wl,--gc-sections -o "$out/gamedata-buff-capture-test"
"$out/gamedata-buff-capture-test"
echo "== gamedata-buff-capture-test (host TSan)"
"${CXX:-c++}" -std=c++20 -O1 -g -Wall -Wextra -D__fastcall= -pthread -ffunction-sections -fdata-sections -fsanitize=thread \
    -I"$here/host" -I"$here/../../../core/abi" -I"$here/../../../third_party" \
    "$here/gamedata_buff_capture_test.cpp" -Wl,--gc-sections -o "$out/gamedata-buff-capture-tsan"
"$out/gamedata-buff-capture-tsan"
echo "== gamedata-buff-capture-clones-test (host end-to-end ASan/UBSan)"
"${CXX:-c++}" -std=c++20 -O1 -g -Wall -Wextra -Wno-unused-function -Wno-unused-parameter -Wno-missing-field-initializers -D__fastcall= \
    -ffunction-sections -fdata-sections -fsanitize=address,undefined -fno-sanitize-recover=undefined \
    -I"$here/host" -I"$here/.." -I"$here/../../../core/abi" -I"$here/../../../third_party" \
    -DKILN_CONTENT_GAMEDATA=1 "$here/../store.cpp" "$here/gamedata_buff_capture_clones_test.cpp" \
    "$here/../gamedata_bootstruct.cpp" \
    "$here/../gamedata_walk.cpp" \
    "$here/../gamedata_packs.cpp" \
    -Wl,--gc-sections -o "$out/gamedata-buff-capture-clones-test"
ASAN_OPTIONS=detect_leaks=0 "$out/gamedata-buff-capture-clones-test"
